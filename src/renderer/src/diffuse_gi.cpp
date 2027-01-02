#include <atlantis/renderer/diffuse_gi.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/scene_render_pipeline.h>

#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <optional>
#include <vector>

namespace atlantis::renderer {

namespace {

std::vector<std::uint32_t> readSpirvWords(const std::filesystem::path& path) {
  std::ifstream stream(path, std::ios::binary | std::ios::ate);
  if (!stream) return {};
  const auto size = stream.tellg();
  if (size <= 0 || size % 4 != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size) / 4);
  stream.seekg(0);
  if (!stream.read(reinterpret_cast<char*>(words.data()), size)) return {};
  return words;
}

std::array<float, 16> multiply4x4(const std::array<float, 16>& a, const std::array<float, 16>& b) noexcept {
  std::array<float, 16> out{};
  for (std::size_t col = 0; col < 4; ++col) {
    for (std::size_t row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (std::size_t k = 0; k < 4; ++k) sum += a[k * 4 + row] * b[col * 4 + k];
      out[col * 4 + row] = sum;
    }
  }
  return out;
}

bool invertAffine4x4(const std::array<float, 16>& m, std::array<float, 16>& out) noexcept {
  const float a00 = m[0], a10 = m[1], a20 = m[2];
  const float a01 = m[4], a11 = m[5], a21 = m[6];
  const float a02 = m[8], a12 = m[9], a22 = m[10];
  const float tx = m[12], ty = m[13], tz = m[14];

  const float c00 = a11 * a22 - a12 * a21;
  const float c01 = -(a10 * a22 - a12 * a20);
  const float c02 = a10 * a21 - a11 * a20;
  const float det = a00 * c00 + a01 * c01 + a02 * c02;
  if (!std::isfinite(det) || std::fabs(det) < 1e-8f) return false;

  const float invDet = 1.0f / det;
  const float i00 = c00 * invDet;
  const float i01 = -(a01 * a22 - a02 * a21) * invDet;
  const float i02 = (a01 * a12 - a02 * a11) * invDet;
  const float i10 = c01 * invDet;
  const float i11 = (a00 * a22 - a02 * a20) * invDet;
  const float i12 = -(a00 * a12 - a02 * a10) * invDet;
  const float i20 = c02 * invDet;
  const float i21 = -(a00 * a21 - a01 * a20) * invDet;
  const float i22 = (a00 * a11 - a01 * a10) * invDet;

  out = {
      i00, i10, i20, 0.0f,
      i01, i11, i21, 0.0f,
      i02, i12, i22, 0.0f,
      -(i00 * tx + i01 * ty + i02 * tz),
      -(i10 * tx + i11 * ty + i12 * tz),
      -(i20 * tx + i21 * ty + i22 * tz),
      1.0f,
  };
  return true;
}

void writeAffineRows(const std::array<float, 16>& m, std::array<float, 4>& r0, std::array<float, 4>& r1,
                     std::array<float, 4>& r2) noexcept {
  r0 = {m[0], m[4], m[8], m[12]};
  r1 = {m[1], m[5], m[9], m[13]};
  r2 = {m[2], m[6], m[10], m[14]};
}

}  // namespace

void SurfelDynamicBodyTracker::reset() noexcept {
  prevTransforms_.clear();
  bodyToSlot_.clear();
  std::fill(slots_.begin(), slots_.end(), SlotState{});
  std::fill(gpuTable_.begin(), gpuTable_.end(), SurfelDynamicBodyGpu{});
  tick_ = 0;
  prevMaxActiveSlot_ = 0;
}

std::uint32_t SurfelDynamicBodyTracker::slotForBody(std::uint64_t bodyId) const noexcept {
  if (const auto it = bodyToSlot_.find(bodyId); it != bodyToSlot_.end()) return it->second;
  return 0U;
}

SurfelDynamicBodyUpdateResult SurfelDynamicBodyTracker::update(std::span<const SurfelDynamicBodyInput> inputs,
                                                               const std::array<float, 3>& nearCenter,
                                                               const std::array<float, 3>& nearHalfExtents,
                                                               std::uint64_t sceneGeneration) {
  if (slots_.size() != kSurfelDynamicBodySlots) {
    slots_.assign(kSurfelDynamicBodySlots, SlotState{});
    gpuTable_.assign(kSurfelDynamicBodySlots, SurfelDynamicBodyGpu{});
  }
  SurfelDynamicBodyUpdateResult res{};
  const std::uint32_t oldMax = prevMaxActiveSlot_;
  if (sceneGeneration != lastSceneGeneration_) {
    reset();
    lastSceneGeneration_ = sceneGeneration;
    if (oldMax > 0U) {
      res.bufferDirty = true;
      res.uploadSlotCount = oldMax + 1U;
    }
  }
  ++tick_;

  // Clear 1-frame pulses on all slots; preserve resting active slots until checked below.
  for (std::uint32_t s = 1U; s < kSurfelDynamicBodySlots; ++s) {
    slots_[s].recycledThisFrame = false;
    if (slots_[s].bodyId == 0U) {
      gpuTable_[s] = SurfelDynamicBodyGpu{};
    }
  }
  gpuTable_[0] = SurfelDynamicBodyGpu{};

  const auto writeSlotGpu = [&](std::uint32_t slot, const std::array<float, 16>& delta,
                                const std::array<float, 16>& invCurr, const std::array<float, 3>& bMin,
                                const std::array<float, 3>& bMax, std::uint32_t flags, float moveMag) {
    auto& g = gpuTable_[slot];
    writeAffineRows(delta, g.deltaRow0, g.deltaRow1, g.deltaRow2);
    writeAffineRows(invCurr, g.worldToLocalRow0, g.worldToLocalRow1, g.worldToLocalRow2);
    g.localBoundsMinAndFlags = {bMin[0], bMin[1], bMin[2], std::bit_cast<float>(flags)};
    g.localBoundsMaxAndMoveMag = {bMax[0], bMax[1], bMax[2], moveMag};
  };

  const auto markRecycled = [&](std::uint32_t slot) {
    if (slots_[slot].bodyId != 0U) {
      bodyToSlot_.erase(slots_[slot].bodyId);
      slots_[slot].bodyId = 0U;
    }
    slots_[slot].idleFrames = 0U;
    slots_[slot].recycledThisFrame = true;
    gpuTable_[slot] = SurfelDynamicBodyGpu{};
    gpuTable_[slot].localBoundsMinAndFlags[3] = std::bit_cast<float>(kSurfelBodyFlagRecycled);
  };

  const auto allocSlot = [&]() -> std::uint32_t {
    for (std::uint32_t s = 1U; s < kSurfelDynamicBodySlots; ++s) {
      if (slots_[s].bodyId == 0U && !slots_[s].recycledThisFrame) return s;
    }
    std::uint32_t bestIdle = 0U;
    std::uint32_t bestSlot = 0U;
    for (std::uint32_t s = 1U; s < kSurfelDynamicBodySlots; ++s) {
      if (slots_[s].bodyId != 0U && slots_[s].idleFrames > bestIdle) {
        bestIdle = slots_[s].idleFrames;
        bestSlot = s;
      }
    }
    if (bestSlot != 0U) {
      markRecycled(bestSlot);
    }
    return 0U;  // wait 1 frame so evicted slot's surfels see kSurfelBodyFlagRecycled cleanly
  };

  constexpr std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const float marginX = nearHalfExtents[0] + 2.0f;
  const float marginY = nearHalfExtents[1] + 2.0f;
  const float marginZ = nearHalfExtents[2] + 2.0f;

  for (const auto& in : inputs) {
    if (in.bodyId == 0U) continue;
    const auto slotIt = bodyToSlot_.find(in.bodyId);
    const std::uint32_t existingSlot = (slotIt != bodyToSlot_.end()) ? slotIt->second : 0U;

    // Quick Near-volume AABB check for bodies not yet tracked in a slot.
    const std::array<float, 3> lc{0.5f * (in.localMin[0] + in.localMax[0]),
                                  0.5f * (in.localMin[1] + in.localMax[1]),
                                  0.5f * (in.localMin[2] + in.localMax[2])};
    const float wx = in.objectToWorld[0] * lc[0] + in.objectToWorld[4] * lc[1] + in.objectToWorld[8] * lc[2] + in.objectToWorld[12];
    const float wy = in.objectToWorld[1] * lc[0] + in.objectToWorld[5] * lc[1] + in.objectToWorld[9] * lc[2] + in.objectToWorld[13];
    const float wz = in.objectToWorld[2] * lc[0] + in.objectToWorld[6] * lc[1] + in.objectToWorld[10] * lc[2] + in.objectToWorld[14];
    const bool insideNear = std::fabs(wx - nearCenter[0]) <= marginX && std::fabs(wy - nearCenter[1]) <= marginY &&
                            std::fabs(wz - nearCenter[2]) <= marginZ;
    if (!insideNear && existingSlot == 0U) continue;

    auto prevIt = prevTransforms_.find(in.bodyId);
    if (prevIt == prevTransforms_.end()) {
      prevTransforms_.emplace(in.bodyId, PrevEntry{in.objectToWorld, tick_});
      continue;
    }

    const std::array<float, 16> prevM = prevIt->second.objectToWorld;
    prevIt->second.objectToWorld = in.objectToWorld;
    prevIt->second.lastSeenTick = tick_;

    float maxDiff = 0.0f;
    for (std::size_t i = 0; i < 16; ++i) {
      maxDiff = std::max(maxDiff, std::fabs(in.objectToWorld[i] - prevM[i]));
    }
    const float dx = in.objectToWorld[12] - prevM[12];
    const float dy = in.objectToWorld[13] - prevM[13];
    const float dz = in.objectToWorld[14] - prevM[14];
    const float transDist = std::sqrt(dx * dx + dy * dy + dz * dz);
    const bool moved = (maxDiff > 1e-4f);
    const bool teleported = (transDist > kSurfelDynamicBodyTeleportMeters);

    if (existingSlot != 0U) {
      slots_[existingSlot].lastSeenTick = tick_;
      if (teleported || !insideNear) {
        markRecycled(existingSlot);
        continue;
      }
      std::array<float, 16> invCurr{};
      if (!invertAffine4x4(in.objectToWorld, invCurr)) {
        markRecycled(existingSlot);
        continue;
      }
      if (moved) {
        std::array<float, 16> invPrev{};
        if (!invertAffine4x4(prevM, invPrev)) {
          markRecycled(existingSlot);
          continue;
        }
        const auto delta = multiply4x4(in.objectToWorld, invPrev);
        slots_[existingSlot].idleFrames = 0U;
        writeSlotGpu(existingSlot, delta, invCurr, in.localMin, in.localMax,
                     kSurfelBodyFlagActive | kSurfelBodyFlagMoved, std::max(transDist, maxDiff));
      } else {
        ++slots_[existingSlot].idleFrames;
        if (slots_[existingSlot].idleFrames > kSurfelDynamicBodyIdleFrames) {
          markRecycled(existingSlot);
        } else {
          writeSlotGpu(existingSlot, kIdentity, invCurr, in.localMin, in.localMax, kSurfelBodyFlagActive, 0.0f);
        }
      }
    } else if (moved && !teleported) {
      std::array<float, 16> invPrev{};
      std::array<float, 16> invCurr{};
      if (invertAffine4x4(prevM, invPrev) && invertAffine4x4(in.objectToWorld, invCurr)) {
        const std::uint32_t slot = allocSlot();
        if (slot != 0U) {
          slots_[slot] = SlotState{.bodyId = in.bodyId, .lastSeenTick = tick_, .idleFrames = 0U, .recycledThisFrame = false};
          bodyToSlot_[in.bodyId] = slot;
          const auto delta = multiply4x4(in.objectToWorld, invPrev);
          writeSlotGpu(slot, delta, invCurr, in.localMin, in.localMax,
                       kSurfelBodyFlagActive | kSurfelBodyFlagMoved | kSurfelBodyFlagNewlyPromoted,
                       std::max(transDist, maxDiff));
          res.hasNewlyPromoted = true;
        }
      }
    }
  }

  // Recycle any active body slot whose entity vanished/deactivated this frame.
  for (std::uint32_t s = 1U; s < kSurfelDynamicBodySlots; ++s) {
    if (slots_[s].bodyId != 0U && slots_[s].lastSeenTick != tick_) {
      markRecycled(s);
    }
  }

  // Prune unseen entities from prevTransforms_ so map stays bounded to live draw items.
  for (auto it = prevTransforms_.begin(); it != prevTransforms_.end();) {
    if (it->second.lastSeenTick != tick_) {
      it = prevTransforms_.erase(it);
    } else {
      ++it;
    }
  }

  std::uint32_t maxSlot = 0U;
  for (std::uint32_t s = 1U; s < kSurfelDynamicBodySlots; ++s) {
    if (std::bit_cast<std::uint32_t>(gpuTable_[s].localBoundsMinAndFlags[3]) != 0U) {
      maxSlot = s;
    }
  }
  res.maxActiveSlot = maxSlot;
  if (maxSlot > 0U || prevMaxActiveSlot_ > 0U) {
    res.bufferDirty = true;
    res.uploadSlotCount = std::max(maxSlot, prevMaxActiveSlot_) + 1U;
  }
  prevMaxActiveSlot_ = maxSlot;
  return res;
}

std::uint64_t estimateProbeWorldBudgetBytes(rhi::Extent2D extent, const WorldProbeGridConfig& config,
                                            bool enableScreenProbe, const WorldProbeGridConfig* farConfig,
                                            bool enableSurfel, std::uint32_t maxSurfels,
                                            std::uint32_t maxTileEntries,
                                            std::uint32_t farFieldSlotCount) noexcept {
  const std::uint64_t axisBytes = 16ULL * sizeof(RomaAxisGpu);
  const std::uint64_t paramsBytes = std::uint64_t{kProbeParamsBufferSlots} * sizeof(WorldProbeParamsGpu);
  std::uint64_t surfaceBytes = 0;
  if (config.useSurfaceCache) {
    surfaceBytes = config.columnOffsetsBytes() + config.surfaceStaticBytes() + config.surfaceLitBytes();
  } else {
    surfaceBytes = std::uint64_t{config.maxSurfaceRects} * sizeof(CornellRectGpu) + config.surfaceAtlasBytes();
  }
  std::uint64_t total = config.bomBytes() + config.romaBytes() + 2ULL * config.probeBufferBytes() + axisBytes +
                        surfaceBytes + paramsBytes;
  if (farConfig != nullptr && config.useSurfaceCache && farConfig->useSurfaceCache) {
    total += farConfig->bomBytes() + farConfig->romaBytes() + 2ULL * farConfig->probeBufferBytes() + axisBytes +
             farConfig->columnOffsetsBytes() + farConfig->surfaceStaticBytes() + farConfig->surfaceLitBytes() +
             paramsBytes;
  }
  if (farFieldSlotCount > 0U && config.useSurfaceCache) {
    total += 2ULL * std::uint64_t{farFieldSlotCount} * sizeof(WorldProbeSlotGpu);
  }
  if (enableSurfel && !enableScreenProbe) {
    const std::uint64_t clampedSurfels = std::clamp<std::uint64_t>(maxSurfels, 64ULL, kSurfelMaxCount);
    const std::uint64_t clampedEntries = std::clamp<std::uint64_t>(maxTileEntries, 1024ULL, kSurfelMaxTileEntries);
    const std::uint64_t tilesX = (std::uint64_t{extent.width} + 15ULL) / 16ULL;
    const std::uint64_t tilesY = (std::uint64_t{extent.height} + 15ULL) / 16ULL;
    const std::uint64_t totalTiles = std::max<std::uint64_t>(tilesX * tilesY, 1ULL);
    const std::uint64_t poolBytes = clampedSurfels * sizeof(SurfelGpu);
    const std::uint64_t metaBytes =
        (std::uint64_t{kSurfelMetaHeaderUints} + kSurfelMaxCount + kSurfelMaxUpdates) * sizeof(std::uint32_t);
    const std::uint64_t tileIndexBytes =
        (std::uint64_t{kSurfelIndexHeaderUints} + 2ULL * totalTiles + clampedEntries) * sizeof(std::uint32_t);
    const std::uint64_t tileScratchBytes = (6ULL * totalTiles + 256ULL) * sizeof(std::uint32_t);
    const std::uint64_t rawIrrBytes = clampedSurfels * 2ULL * sizeof(std::uint32_t);
    const std::uint64_t dynBodyBytes = std::uint64_t{kSurfelDynamicBodySlots} * sizeof(SurfelDynamicBodyGpu);
    total += poolBytes + metaBytes + tileIndexBytes + tileScratchBytes + rawIrrBytes + dynBodyBytes +
             sizeof(SurfelParamsGpu);
  } else if (enableScreenProbe) {
    const std::uint64_t tilesX = (std::uint64_t{extent.width} + 15ULL) / 16ULL;
    const std::uint64_t tilesY = (std::uint64_t{extent.height} + 15ULL) / 16ULL;
    total += 3ULL * tilesX * tilesY * sizeof(ScreenProbeAnchorGpu) + sizeof(ScreenProbeParamsGpu);
  }
  return total;
}

bool ProbeWorldGiResources::prepare(rhi::Device& device, const RenderPipelineShaderSet& shaders, rhi::Extent2D ext,
                                    const WorldProbeGridConfig& cfg, unsigned lighting, bool withAo,
                                    std::uint64_t maxBudgetBytes, bool enableScreenProbe, bool isolated,
                                    const WorldProbeGridConfig* farCfg, bool enableSurfel,
                                    std::uint32_t maxSurfels, std::uint32_t maxTileEntries,
                                    bool forwardOnlyMode, std::uint32_t farFieldSlots) {
  retire();
  if (enableScreenProbe && enableSurfel) {
    refusal = "probe-surfel-config";
    return false;
  }
  if (forwardOnlyMode && (enableScreenProbe || enableSurfel)) {
    refusal = "probe-world-config";
    return false;
  }
  if (enableSurfel && !cfg.useSurfaceCache) {
    refusal = "probe-surfel-surface-cache";
    return false;
  }
  config = cfg;
  extent = ext;
  forwardOnly = forwardOnlyMode;
  screenProbeEnabled = enableScreenProbe;
  surfelEnabled = enableSurfel;
  surfelMaxCount = std::clamp(maxSurfels, 64U, kSurfelMaxCount);
  surfelMaxTileEntries = std::clamp(maxTileEntries, 1024U, kSurfelMaxTileEntries);
  useSurfaceCache = cfg.useSurfaceCache;
  farCascadeEnabled = farCfg != nullptr && useSurfaceCache && farCfg->useSurfaceCache;
  if (farCascadeEnabled) farConfig = *farCfg;
  farFieldSlotCount = useSurfaceCache ? farFieldSlots : 0U;
  if (enableScreenProbe || enableSurfel) {
    screenTilesX = (ext.width + 15U) / 16U;
    screenTilesY = (ext.height + 15U) / 16U;
  }

  const auto caps = device.computeCapabilities();
  if (!caps.supported) {
    refusal = enableSurfel ? "probe-surfel-unsupported" : "probe-world-unsupported";
    return false;
  }
  const std::uint32_t minSsbos =
      enableSurfel ? 12U : ((enableScreenProbe && useSurfaceCache) ? 11U : (useSurfaceCache ? 9U : (enableScreenProbe ? 8U : 7U)));
  const std::uint32_t minSamplers =
      (enableScreenProbe && useSurfaceCache) ? 4U : ((enableScreenProbe || enableSurfel) ? 3U : (useSurfaceCache ? 2U : 0U));
  if (caps.maxPerStageDescriptorStorageBuffers < minSsbos || caps.maxPerStageDescriptorSampledImages < minSamplers) {
    refusal = enableSurfel ? "probe-surfel-unsupported"
                           : (enableScreenProbe ? "probe-hybrid-unsupported" : "probe-world-unsupported");
    return false;
  }
  if (cfg.romaResolution != 64U && cfg.romaResolution != 96U && cfg.romaResolution != 128U) {
    refusal = "probe-world-config";
    return false;
  }
  if (farCascadeEnabled &&
      (farConfig.romaResolution != 64U && farConfig.romaResolution != 96U && farConfig.romaResolution != 128U)) {
    refusal = "probe-world-config";
    return false;
  }

  const auto* rotatePath = shaders.findComputeArtifact("diffuse_gi/roma_rotate");
  const auto* lightPath = useSurfaceCache ? shaders.findComputeArtifact("diffuse_gi/light_surfaces") : nullptr;
  const auto* updatePath = shaders.findComputeArtifact(
      useSurfaceCache ? "diffuse_gi/world_probe_update_scene" : "diffuse_gi/world_probe_update");
  const auto* screenPath = enableScreenProbe
                               ? shaders.findComputeArtifact(useSurfaceCache ? "diffuse_gi/screen_probe_update_scene"
                                                                             : "diffuse_gi/screen_probe_update")
                               : nullptr;
  const auto* filterPath = enableScreenProbe ? shaders.findComputeArtifact("diffuse_gi/screen_probe_filter") : nullptr;
  const auto* surfelTileDepthPath = enableSurfel ? shaders.findComputeArtifact("diffuse_gi/surfel_tile_depth") : nullptr;
  const auto* surfelMaintainPath = enableSurfel ? shaders.findComputeArtifact("diffuse_gi/surfel_maintain") : nullptr;
  const auto* surfelPrefixPath = enableSurfel ? shaders.findComputeArtifact("diffuse_gi/surfel_tile_prefix") : nullptr;
  const auto* surfelScatterPath = enableSurfel ? shaders.findComputeArtifact("diffuse_gi/surfel_bin_scatter") : nullptr;
  const auto* surfelSpawnPath = enableSurfel ? shaders.findComputeArtifact("diffuse_gi/surfel_spawn") : nullptr;
  const auto* surfelLightPath = enableSurfel ? shaders.findComputeArtifact("diffuse_gi/surfel_light") : nullptr;
  const auto* surfelFilterPath = enableSurfel ? shaders.findComputeArtifact("diffuse_gi/surfel_spatial_filter") : nullptr;
  const unsigned maskedLighting = lighting & 3U;
  const bool effectiveAo = withAo && ((maskedLighting & 1U) != 0U);
  const unsigned resolveKey = maskedLighting | (effectiveAo ? 4U : 0U);
  const std::string resolveId = "deferred/resolve_gi_" + std::to_string(resolveKey);
  const auto* resolveArt = forwardOnly ? nullptr : shaders.findArtifact(resolveId);
  if (!rotatePath || (useSurfaceCache && !lightPath) || !updatePath ||
      (enableScreenProbe && (!screenPath || !filterPath)) ||
      (enableSurfel &&
       (!surfelTileDepthPath || !surfelMaintainPath || !surfelPrefixPath || !surfelScatterPath || !surfelSpawnPath ||
        !surfelLightPath || !surfelFilterPath)) ||
      (!forwardOnly && !resolveArt)) {
    refusal = enableSurfel ? "probe-surfel-shader" : (enableScreenProbe ? "probe-hybrid-shader" : "probe-world-shader");
    return false;
  }

  const auto rotateWords = readSpirvWords(*rotatePath);
  const auto lightWords = useSurfaceCache ? readSpirvWords(*lightPath) : std::vector<std::uint32_t>{};
  const auto updateWords = readSpirvWords(*updatePath);
  const auto screenWords = enableScreenProbe ? readSpirvWords(*screenPath) : std::vector<std::uint32_t>{};
  const auto filterWords = enableScreenProbe ? readSpirvWords(*filterPath) : std::vector<std::uint32_t>{};
  const auto surfelDepthWords = enableSurfel ? readSpirvWords(*surfelTileDepthPath) : std::vector<std::uint32_t>{};
  const auto surfelMaintainWords = enableSurfel ? readSpirvWords(*surfelMaintainPath) : std::vector<std::uint32_t>{};
  const auto surfelPrefixWords = enableSurfel ? readSpirvWords(*surfelPrefixPath) : std::vector<std::uint32_t>{};
  const auto surfelScatterWords = enableSurfel ? readSpirvWords(*surfelScatterPath) : std::vector<std::uint32_t>{};
  const auto surfelSpawnWords = enableSurfel ? readSpirvWords(*surfelSpawnPath) : std::vector<std::uint32_t>{};
  const auto surfelLightWords = enableSurfel ? readSpirvWords(*surfelLightPath) : std::vector<std::uint32_t>{};
  const auto surfelFilterWords = enableSurfel ? readSpirvWords(*surfelFilterPath) : std::vector<std::uint32_t>{};
  const auto resolveVertWords = forwardOnly ? std::vector<std::uint32_t>{} : readSpirvWords(resolveArt->vertexSpirv);
  const auto resolveFragWords = forwardOnly ? std::vector<std::uint32_t>{} : readSpirvWords(resolveArt->fragmentSpirv);
  if (rotateWords.empty() || (useSurfaceCache && lightWords.empty()) || updateWords.empty() ||
      (enableScreenProbe && (screenWords.empty() || filterWords.empty())) ||
      (enableSurfel &&
       (surfelDepthWords.empty() || surfelMaintainWords.empty() || surfelPrefixWords.empty() ||
        surfelScatterWords.empty() || surfelSpawnWords.empty() || surfelLightWords.empty() ||
        surfelFilterWords.empty())) ||
      (!forwardOnly && (resolveVertWords.empty() || resolveFragWords.empty()))) {
    refusal = enableSurfel ? "probe-surfel-shader" : (enableScreenProbe ? "probe-hybrid-shader" : "probe-world-shader");
    return false;
  }

  const std::array<rhi::ComputeBindingDesc, 3> rotateBindings = {{
      {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
  }};
  auto rotPipe = device.createComputePipeline({
      .computeShader = {.spirvWords = rotateWords.data(), .wordCount = rotateWords.size()},
      .bindings = rotateBindings,
      .pushConstantSizeBytes = sizeof(RomaRotatePush),
      .debugName = ATL_DEBUG_NAME("diffuse_gi_roma_rotate"),
  });

  std::unique_ptr<rhi::ComputePipeline> lgtPipe;
  if (useSurfaceCache) {
    const std::array<rhi::ComputeBindingDesc, 8> lightBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::UniformBuffer},
        {.binding = 1, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 2, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 7, .type = rhi::ComputeDescriptorType::StorageBuffer},
    }};
    auto lr = device.createComputePipeline({
        .computeShader = {.spirvWords = lightWords.data(), .wordCount = lightWords.size()},
        .bindings = lightBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME("diffuse_gi_light_surfaces"),
    });
    if (lr.isErr()) {
      refusal = "probe-world-pipeline";
      return false;
    }
    lgtPipe = std::move(lr.value());
  }

  std::vector<rhi::ComputeBindingDesc> updateBindings;
  if (useSurfaceCache) {
    updateBindings = {
        {.binding = 0, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 7, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 8, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 9, .type = rhi::ComputeDescriptorType::StorageBuffer},
    };
  } else {
    updateBindings = {
        {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
    };
  }
  auto updPipe = device.createComputePipeline({
      .computeShader = {.spirvWords = updateWords.data(), .wordCount = updateWords.size()},
      .bindings = updateBindings,
      .pushConstantSizeBytes = 0,
      .debugName = ATL_DEBUG_NAME(useSurfaceCache ? "diffuse_gi_world_probe_update_scene" : "diffuse_gi_world_probe_update"),
  });

  std::unique_ptr<rhi::ComputePipeline> scrPipe;
  std::unique_ptr<rhi::ComputePipeline> fltPipe;
  if (enableScreenProbe) {
    std::vector<rhi::ComputeBindingDesc> screenBindings;
    if (useSurfaceCache) {
      screenBindings = {
          {.binding = 0, .type = rhi::ComputeDescriptorType::SampledTexture},
          {.binding = 1, .type = rhi::ComputeDescriptorType::SampledTexture},
          {.binding = 2, .type = rhi::ComputeDescriptorType::SampledTexture},
          {.binding = 3, .type = rhi::ComputeDescriptorType::SampledTexture},
          {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 7, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 8, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 9, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 10, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 11, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 12, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 13, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 14, .type = rhi::ComputeDescriptorType::StorageBuffer},
      };
    } else {
      screenBindings = {
          {.binding = 0, .type = rhi::ComputeDescriptorType::SampledTexture},
          {.binding = 1, .type = rhi::ComputeDescriptorType::SampledTexture},
          {.binding = 2, .type = rhi::ComputeDescriptorType::SampledTexture},
          {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 7, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 8, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 9, .type = rhi::ComputeDescriptorType::StorageBuffer},
          {.binding = 10, .type = rhi::ComputeDescriptorType::StorageBuffer},
      };
    }
    auto spRes = device.createComputePipeline({
        .computeShader = {.spirvWords = screenWords.data(), .wordCount = screenWords.size()},
        .bindings = screenBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME(useSurfaceCache ? "diffuse_gi_screen_probe_update_scene" : "diffuse_gi_screen_probe_update"),
    });
    const std::array<rhi::ComputeBindingDesc, 3> filterBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
    }};
    auto fltRes = device.createComputePipeline({
        .computeShader = {.spirvWords = filterWords.data(), .wordCount = filterWords.size()},
        .bindings = filterBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME("diffuse_gi_screen_probe_filter"),
    });
    if (spRes.isErr() || fltRes.isErr()) {
      refusal = "probe-hybrid-pipeline";
      return false;
    }
    scrPipe = std::move(spRes.value());
    fltPipe = std::move(fltRes.value());
  }

  std::unique_ptr<rhi::ComputePipeline> sDepthPipe;
  std::unique_ptr<rhi::ComputePipeline> sMaintPipe;
  std::unique_ptr<rhi::ComputePipeline> sPrefPipe;
  std::unique_ptr<rhi::ComputePipeline> sScatPipe;
  std::unique_ptr<rhi::ComputePipeline> sSpawnPipe;
  std::unique_ptr<rhi::ComputePipeline> sLightPipe;
  std::unique_ptr<rhi::ComputePipeline> sFilterPipe;
  if (enableSurfel) {
    const std::array<rhi::ComputeBindingDesc, 4> depthBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
    }};
    const std::array<rhi::ComputeBindingDesc, 9> maintBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 7, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 8, .type = rhi::ComputeDescriptorType::SampledTexture},
    }};
    const std::array<rhi::ComputeBindingDesc, 4> prefixBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
    }};
    const std::array<rhi::ComputeBindingDesc, 4> scatterBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
    }};
    const std::array<rhi::ComputeBindingDesc, 12> spawnBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 1, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 2, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 7, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 8, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 9, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 10, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 11, .type = rhi::ComputeDescriptorType::SampledTexture},
    }};
    const std::array<rhi::ComputeBindingDesc, 13> lightBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::SampledTexture},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 7, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 8, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 9, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 10, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 11, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 12, .type = rhi::ComputeDescriptorType::StorageBuffer},
    }};
    const std::array<rhi::ComputeBindingDesc, 5> sFilterBindings = {{
        {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
        {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
    }};
    auto rD = device.createComputePipeline({
        .computeShader = {.spirvWords = surfelDepthWords.data(), .wordCount = surfelDepthWords.size()},
        .bindings = depthBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME("diffuse_gi_surfel_tile_depth"),
    });
    auto rM = device.createComputePipeline({
        .computeShader = {.spirvWords = surfelMaintainWords.data(), .wordCount = surfelMaintainWords.size()},
        .bindings = maintBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME("diffuse_gi_surfel_maintain"),
    });
    auto rP = device.createComputePipeline({
        .computeShader = {.spirvWords = surfelPrefixWords.data(), .wordCount = surfelPrefixWords.size()},
        .bindings = prefixBindings,
        .pushConstantSizeBytes = sizeof(SurfelPrefixPush),
        .debugName = ATL_DEBUG_NAME("diffuse_gi_surfel_tile_prefix"),
    });
    auto rS = device.createComputePipeline({
        .computeShader = {.spirvWords = surfelScatterWords.data(), .wordCount = surfelScatterWords.size()},
        .bindings = scatterBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME("diffuse_gi_surfel_bin_scatter"),
    });
    auto rSp = device.createComputePipeline({
        .computeShader = {.spirvWords = surfelSpawnWords.data(), .wordCount = surfelSpawnWords.size()},
        .bindings = spawnBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME("diffuse_gi_surfel_spawn"),
    });
    auto rL = device.createComputePipeline({
        .computeShader = {.spirvWords = surfelLightWords.data(), .wordCount = surfelLightWords.size()},
        .bindings = lightBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME("diffuse_gi_surfel_light"),
    });
    auto rF = device.createComputePipeline({
        .computeShader = {.spirvWords = surfelFilterWords.data(), .wordCount = surfelFilterWords.size()},
        .bindings = sFilterBindings,
        .pushConstantSizeBytes = 0,
        .debugName = ATL_DEBUG_NAME("diffuse_gi_surfel_spatial_filter"),
    });
    if (rD.isErr() || rM.isErr() || rP.isErr() || rS.isErr() || rSp.isErr() || rL.isErr() || rF.isErr()) {
      refusal = "probe-surfel-pipeline";
      return false;
    }
    sDepthPipe = std::move(rD.value());
    sMaintPipe = std::move(rM.value());
    sPrefPipe = std::move(rP.value());
    sScatPipe = std::move(rS.value());
    sSpawnPipe = std::move(rSp.value());
    sLightPipe = std::move(rL.value());
    sFilterPipe = std::move(rF.value());
  }

  std::unique_ptr<rhi::Pipeline> builtResolve;
  if (!forwardOnly) {
    const std::uint32_t resolveSamplers =
        5U + 2U * (maskedLighting & 1U) + ((maskedLighting >> 1U) & 1U) + (effectiveAo ? 1U : 0U);
    auto resPipe = device.createPipeline({
        .vertexShader = {.spirvWords = resolveVertWords.data(), .wordCount = resolveVertWords.size()},
        .fragmentShader = {.spirvWords = resolveFragWords.data(), .wordCount = resolveFragWords.size()},
        .vertexInputLayout = {.strideBytes = 2 * sizeof(float),
                              .attributes = {{.location = 0, .offsetBytes = 0, .format = rhi::VertexAttributeFormat::Float2}}},
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(DeferredFrameConstants),
        .sampledTextureBindingCount = resolveSamplers,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .isolatedBindingsOnly = isolated,
        .fragmentStorageBufferCount = 4U,
        .debugName = ATL_DEBUG_NAME(resolveId),
    });
    if (resPipe.isErr()) {
      refusal = enableSurfel ? "probe-surfel-pipeline"
                             : (enableScreenProbe ? "probe-hybrid-pipeline" : "probe-world-pipeline");
      return false;
    }
    builtResolve = std::move(resPipe.value());
  }

  if (rotPipe.isErr() || updPipe.isErr()) {
    refusal = enableSurfel ? "probe-surfel-pipeline"
                           : (enableScreenProbe ? "probe-hybrid-pipeline" : "probe-world-pipeline");
    return false;
  }
  romaRotatePipeline = std::move(rotPipe.value());
  lightSurfacesPipeline = std::move(lgtPipe);
  worldProbeUpdatePipeline = std::move(updPipe.value());
  screenProbeUpdatePipeline = std::move(scrPipe);
  screenProbeFilterPipeline = std::move(fltPipe);
  surfelTileDepthPipeline = std::move(sDepthPipe);
  surfelMaintainPipeline = std::move(sMaintPipe);
  surfelTilePrefixPipeline = std::move(sPrefPipe);
  surfelBinScatterPipeline = std::move(sScatPipe);
  surfelSpawnPipeline = std::move(sSpawnPipe);
  surfelLightPipeline = std::move(sLightPipe);
  surfelSpatialFilterPipeline = std::move(sFilterPipe);
  resolvePipeline = std::move(builtResolve);

  rhi::AllocationLimit budget{std::min(kDeferredGiBudget, maxBudgetBytes)};
  auto allocBuf = [&](std::unique_ptr<rhi::Buffer>& out, rhi::BufferPurpose purpose, rhi::BufferMemoryUsage mem,
                      std::size_t sizeBytes, std::string_view name) -> std::string_view {
    (void)name;
    auto res = device.createBuffer({.purpose = purpose,
                                    .sizeBytes = std::max<std::size_t>(sizeBytes, 16U),
                                    .memoryUsage = mem,
                                    .debugName = ATL_DEBUG_NAME(name),
                                    .allocation = &budget});
    if (res.isErr()) {
      return res.error() == rhi::BufferCreateError::BudgetExceeded ? "probe-world-budget" : "probe-world-allocation";
    }
    budget.maxBytes -= budget.committedBytes;
    bytes += budget.committedBytes;
    out = std::move(res.value());
    return {};
  };

  std::string_view err = allocBuf(bomBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                                  cfg.bomBytes(), "probe_world_bom");
  if (err.empty()) {
    err = allocBuf(romaBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   cfg.romaBytes(), "probe_world_roma");
  }
  const std::size_t packedProbeBytes =
      cfg.probeBufferBytes() + (farCascadeEnabled ? farConfig.probeBufferBytes() : 0U) +
      std::size_t{farFieldSlotCount} * sizeof(WorldProbeSlotGpu);
  if (err.empty()) {
    err = allocBuf(probeBuffers[0], rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   packedProbeBytes, "probe_world_slots_0");
  }
  if (err.empty()) {
    err = allocBuf(probeBuffers[1], rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   packedProbeBytes, "probe_world_slots_1");
  }
  if (err.empty()) {
    err = allocBuf(axisBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   16U * sizeof(RomaAxisGpu), "probe_world_axes");
  }
  if (err.empty() && !useSurfaceCache) {
    err = allocBuf(surfaceRectBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   std::size_t{cfg.maxSurfaceRects} * sizeof(CornellRectGpu), "probe_world_rects");
    if (err.empty()) {
      err = allocBuf(surfaceAtlasBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                     cfg.surfaceAtlasBytes(), "probe_world_surface_atlas");
    }
  } else if (err.empty() && useSurfaceCache) {
    err = allocBuf(columnOffsetsBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   cfg.columnOffsetsBytes(), "probe_world_col_offsets");
    if (err.empty()) {
      err = allocBuf(surfaceStaticBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     cfg.surfaceStaticBytes(), "probe_world_surface_static");
    }
    if (err.empty()) {
      err = allocBuf(surfaceLitBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     cfg.surfaceLitBytes(), "probe_world_surface_lit");
    }
    if (err.empty()) {
      auto cube = device.createSampledTexture({.extent = {1, 1},
                                               .format = rhi::SampledTextureFormat::Rgba8Unorm,
                                               .dimension = rhi::SampledTextureDimension::TextureCube,
                                               .mipLevelCount = 1,
                                               .debugName = ATL_DEBUG_NAME("probe_world_black_cube")});
      auto smp = device.createSampler({.filter = rhi::Filter::Linear,
                                       .addressMode = rhi::AddressMode::ClampToEdge,
                                       .debugName = ATL_DEBUG_NAME("probe_world_black_cube_sampler")});
      if (cube.isErr() || smp.isErr()) {
        err = "probe-world-allocation";
      } else {
        fallbackBlackCube = std::move(cube.value());
        fallbackCubeSampler = std::move(smp.value());
      }
    }
  }
  if (err.empty()) {
    err = allocBuf(paramsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   std::size_t{kProbeParamsBufferSlots} * sizeof(WorldProbeParamsGpu), "probe_world_params");
    if (err.empty() && paramsBuffer && paramsBuffer->mappedData() != nullptr) {
      std::memset(paramsBuffer->mappedData(), 0, paramsBuffer->sizeBytes());
    }
  }
  if (err.empty() && farCascadeEnabled) {
    err = allocBuf(farBomBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   farConfig.bomBytes(), "probe_world_far_bom");
    if (err.empty()) {
      err = allocBuf(farRomaBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     farConfig.romaBytes(), "probe_world_far_roma");
    }
    if (err.empty()) {
      err = allocBuf(farAxisBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                     16U * sizeof(RomaAxisGpu), "probe_world_far_axes");
    }
    if (err.empty()) {
      err = allocBuf(farColumnOffsetsBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     farConfig.columnOffsetsBytes(), "probe_world_far_col_offsets");
    }
    if (err.empty()) {
      err = allocBuf(farSurfaceStaticBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     farConfig.surfaceStaticBytes(), "probe_world_far_surface_static");
    }
    if (err.empty()) {
      err = allocBuf(farSurfaceLitBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     farConfig.surfaceLitBytes(), "probe_world_far_surface_lit");
    }
    if (err.empty()) {
      err = allocBuf(farParamsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                     std::size_t{kProbeParamsBufferSlots} * sizeof(WorldProbeParamsGpu), "probe_world_far_params");
      if (err.empty() && farParamsBuffer && farParamsBuffer->mappedData() != nullptr) {
        std::memset(farParamsBuffer->mappedData(), 0, farParamsBuffer->sizeBytes());
      }
    }
  }
  if (err.empty() && enableScreenProbe) {
    const std::size_t screenAnchorBytes =
        std::max<std::size_t>(std::size_t{screenTilesX} * screenTilesY * sizeof(ScreenProbeAnchorGpu),
                              sizeof(ScreenProbeAnchorGpu));
    err = allocBuf(screenProbeBuffers[0], rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   screenAnchorBytes, "screen_probe_anchors_0");
    if (err.empty()) {
      err = allocBuf(screenProbeBuffers[1], rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     screenAnchorBytes, "screen_probe_anchors_1");
    }
    if (err.empty()) {
      err = allocBuf(filteredScreenProbeBuffer, rhi::BufferPurpose::StorageReadWrite,
                     rhi::BufferMemoryUsage::DeviceLocal, screenAnchorBytes, "screen_probe_anchors_filtered");
    }
    if (err.empty()) {
      err = allocBuf(screenParamsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                     sizeof(ScreenProbeParamsGpu), "screen_probe_params");
    }
  }
  if (err.empty() && enableSurfel) {
    const std::size_t totalTiles = std::max<std::size_t>(std::size_t{screenTilesX} * screenTilesY, 1U);
    const std::size_t poolBytes = std::size_t{surfelMaxCount} * sizeof(SurfelGpu);
    const std::size_t metaBytes =
        (std::size_t{kSurfelMetaHeaderUints} + kSurfelMaxCount + kSurfelMaxUpdates) * sizeof(std::uint32_t);
    const std::size_t tileIndexBytes =
        (std::size_t{kSurfelIndexHeaderUints} + 2U * totalTiles + surfelMaxTileEntries) * sizeof(std::uint32_t);
    const std::size_t tileScratchBytes = (6U * totalTiles + 256U) * sizeof(std::uint32_t);
    const std::size_t rawIrrBytes = std::size_t{surfelMaxCount} * 2U * sizeof(std::uint32_t);
    err = allocBuf(surfelPoolBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   poolBytes, "surfel_pool");
    if (err.empty()) {
      err = allocBuf(surfelMetaBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     metaBytes, "surfel_meta");
    }
    if (err.empty()) {
      err = allocBuf(surfelTileIndexBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     tileIndexBytes, "surfel_tile_index");
    }
    if (err.empty()) {
      err = allocBuf(surfelTileScratchBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     tileScratchBytes, "surfel_tile_scratch");
    }
    if (err.empty()) {
      err = allocBuf(surfelRawIrrBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                     rawIrrBytes, "surfel_raw_irr");
    }
    if (err.empty()) {
      err = allocBuf(surfelParamsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                     sizeof(SurfelParamsGpu), "surfel_params");
    }
    if (err.empty()) {
      err = allocBuf(surfelDynamicBodiesBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                     std::size_t{kSurfelDynamicBodySlots} * sizeof(SurfelDynamicBodyGpu), "surfel_dynamic_bodies");
    }
  }

  if (!err.empty()) {
    retire();
    refusal = err;
    return false;
  }
  nearStagingBudgetRoom = budget.maxBytes;

  std::memset(axisBuffer->mappedData(), 0, axisBuffer->sizeBytes());
  if (surfaceRectBuffer) std::memset(surfaceRectBuffer->mappedData(), 0, surfaceRectBuffer->sizeBytes());
  if (surfaceAtlasBuffer) std::memset(surfaceAtlasBuffer->mappedData(), 0, surfaceAtlasBuffer->sizeBytes());
  writeParams(makeSceneParams(false, 0.0f, -1.0f));
  if (farCascadeEnabled) {
    std::memset(farAxisBuffer->mappedData(), 0, farAxisBuffer->sizeBytes());
    writeFarParams(makeFarSceneParams(false, 0.0f, -1.0f));
  }
  if (enableScreenProbe) {
    ScreenProbeParamsGpu zeroScreen{};
    zeroScreen.screenAndTiles = {extent.width, extent.height, screenTilesX, screenTilesY};
    zeroScreen.rayAndHistory = {8U, 0U, 0U, lightingVersion};
    zeroScreen.temporalAndFilter = {0.70f, 0.02f, 0.85f, -1.0f};
    zeroScreen.projectionOffsetAndPad = {0.0f, 0.0f, 1.0f, 0.0f};
    writeScreenParams(zeroScreen);
  }
  if (enableSurfel) {
    SurfelParamsGpu zeroSurfel{};
    zeroSurfel.screenAndTiles = {extent.width, extent.height, screenTilesX, screenTilesY};
    zeroSurfel.poolAndBudget = {surfelMaxCount, surfelMaxTileEntries, surfelWarmupUpdates, surfelWarmupUpdates};
    zeroSurfel.frameAndFlags = {0U, lightingVersion, 0U, 1U | 4U};
    zeroSurfel.tuning = {12.5f, 0.08f, 0.60f, 0.26f};
    zeroSurfel.projectionOffsetScale = {0.0f, 0.0f, 1.0f, -1.0f};
    zeroSurfel.lifecycleAndCoverage = {180.0f, 24.0f, 4.0f, 0.0f};
    writeSurfelParams(zeroSurfel);
    if (surfelDynamicBodiesBuffer && surfelDynamicBodiesBuffer->mappedData() != nullptr) {
      std::memset(surfelDynamicBodiesBuffer->mappedData(), 0, surfelDynamicBodiesBuffer->sizeBytes());
    }
  }

  auto cmd = device.createCommandList();
  std::unique_ptr<rhi::Buffer> blackCubeStaging;
  if (useSurfaceCache) {
    auto st = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = 24U});
    if (st.isErr()) {
      retire();
      refusal = "probe-world-init-cmd";
      return false;
    }
    std::memset(st.value()->mappedData(), 0, 24U);
    blackCubeStaging = std::move(st.value());
  }
  if (cmd.isErr()) {
    retire();
    refusal = "probe-world-init-cmd";
    return false;
  }
  render_graph::RenderGraphBuilder g;
  const auto rBom = g.declareResource("init_bom");
  const auto rP0 = g.declareResource("init_probe0");
  const auto rP1 = g.declareResource("init_probe1");
  std::optional<render_graph::ResourceHandle> rCol, rStat, rLit, rCube, rS0, rS1, rSF;
  std::optional<render_graph::ResourceHandle> rFarBom, rFarCol, rFarStat, rFarLit;
  std::optional<render_graph::ResourceHandle> rSurfPool, rSurfMeta, rSurfIdx, rSurfScr, rSurfRaw;
  if (useSurfaceCache) {
    rCol = g.declareResource("init_col");
    rStat = g.declareResource("init_stat");
    rLit = g.declareResource("init_lit");
    rCube = g.declareResource("init_cube");
  }
  if (enableScreenProbe) {
    rS0 = g.declareResource("init_screen0");
    rS1 = g.declareResource("init_screen1");
    rSF = g.declareResource("init_screen_filtered");
  }
  if (farCascadeEnabled) {
    rFarBom = g.declareResource("init_far_bom");
    rFarCol = g.declareResource("init_far_col");
    rFarStat = g.declareResource("init_far_stat");
    rFarLit = g.declareResource("init_far_lit");
  }
  if (enableSurfel) {
    rSurfPool = g.declareResource("init_surfel_pool");
    rSurfMeta = g.declareResource("init_surfel_meta");
    rSurfIdx = g.declareResource("init_surfel_index");
    rSurfScr = g.declareResource("init_surfel_scratch");
    rSurfRaw = g.declareResource("init_surfel_raw_irr");
  }
  const auto pClear = g.declarePass("probe_world_clear");
  g.writes(pClear, rBom, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rP0, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rP1, rhi::ResourceState::TransferDestination);
  if (useSurfaceCache) {
    g.writes(pClear, *rCol, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rStat, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rLit, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rCube, rhi::ResourceState::TransferDestination);
  }
  if (enableScreenProbe) {
    g.writes(pClear, *rS0, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rS1, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rSF, rhi::ResourceState::TransferDestination);
  }
  if (farCascadeEnabled) {
    g.writes(pClear, *rFarBom, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rFarCol, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rFarStat, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rFarLit, rhi::ResourceState::TransferDestination);
  }
  if (enableSurfel) {
    g.writes(pClear, *rSurfPool, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rSurfMeta, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rSurfIdx, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rSurfScr, rhi::ResourceState::TransferDestination);
    g.writes(pClear, *rSurfRaw, rhi::ResourceState::TransferDestination);
  }
  g.setExecute(pClear, [&](rhi::CommandList& c) {
    c.fillBuffer(*bomBuffer, 0, bomBuffer->sizeBytes(), 0U);
    c.fillBuffer(*probeBuffers[0], 0, probeBuffers[0]->sizeBytes(), 0U);
    c.fillBuffer(*probeBuffers[1], 0, probeBuffers[1]->sizeBytes(), 0U);
    if (useSurfaceCache) {
      c.fillBuffer(*columnOffsetsBuffer, 0, columnOffsetsBuffer->sizeBytes(), 0U);
      c.fillBuffer(*surfaceStaticBuffer, 0, surfaceStaticBuffer->sizeBytes(), 0U);
      c.fillBuffer(*surfaceLitBuffer, 0, surfaceLitBuffer->sizeBytes(), 0U);
      std::array<rhi::SampledTextureUploadRegion, 6> regions{};
      for (std::uint32_t layer = 0; layer < 6U; ++layer) {
        regions[layer] = {.bufferOffsetBytes = std::size_t{layer} * 4U,
                          .mipLevel = 0,
                          .arrayLayer = layer,
                          .extent = {1, 1}};
      }
      c.copyBufferToTexture(*blackCubeStaging, *fallbackBlackCube, regions);
    }
    if (enableScreenProbe) {
      c.fillBuffer(*screenProbeBuffers[0], 0, screenProbeBuffers[0]->sizeBytes(), 0U);
      c.fillBuffer(*screenProbeBuffers[1], 0, screenProbeBuffers[1]->sizeBytes(), 0U);
      c.fillBuffer(*filteredScreenProbeBuffer, 0, filteredScreenProbeBuffer->sizeBytes(), 0U);
    }
    if (farCascadeEnabled) {
      c.fillBuffer(*farBomBuffer, 0, farBomBuffer->sizeBytes(), 0U);
      c.fillBuffer(*farColumnOffsetsBuffer, 0, farColumnOffsetsBuffer->sizeBytes(), 0U);
      c.fillBuffer(*farSurfaceStaticBuffer, 0, farSurfaceStaticBuffer->sizeBytes(), 0U);
      c.fillBuffer(*farSurfaceLitBuffer, 0, farSurfaceLitBuffer->sizeBytes(), 0U);
    }
    if (enableSurfel) {
      c.fillBuffer(*surfelPoolBuffer, 0, surfelPoolBuffer->sizeBytes(), 0U);
      c.fillBuffer(*surfelMetaBuffer, 0, surfelMetaBuffer->sizeBytes(), 0U);
      c.fillBuffer(*surfelTileIndexBuffer, 0, surfelTileIndexBuffer->sizeBytes(), 0U);
      c.fillBuffer(*surfelTileScratchBuffer, 0, surfelTileScratchBuffer->sizeBytes(), 0U);
      c.fillBuffer(*surfelRawIrrBuffer, 0, surfelRawIrrBuffer->sizeBytes(), 0U);
    }
  });
  const auto compiled = g.compile();
  if (compiled.isErr()) {
    retire();
    refusal = "probe-world-init-graph";
    return false;
  }
  std::size_t idx = 0;
  std::vector<render_graph::ResourceBinding> bindings = {
      {.resource = compiled.value().resourceAt(idx++),
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = bomBuffer.get()},
      {.resource = compiled.value().resourceAt(idx++),
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = probeBuffers[0].get()},
      {.resource = compiled.value().resourceAt(idx++),
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = probeBuffers[1].get()},
  };
  if (useSurfaceCache) {
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = columnOffsetsBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = surfaceStaticBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = surfaceLitBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .sampledTexture = fallbackBlackCube.get(),
                        .finalState = rhi::ResourceState::ShaderRead});
  }
  if (enableScreenProbe) {
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = screenProbeBuffers[0].get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = screenProbeBuffers[1].get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = filteredScreenProbeBuffer.get()});
  }
  if (farCascadeEnabled) {
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = farBomBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = farColumnOffsetsBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = farSurfaceStaticBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = farSurfaceLitBuffer.get()});
  }
  if (enableSurfel) {
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = surfelPoolBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = surfelMetaBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = surfelTileIndexBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = surfelTileScratchBuffer.get()});
    bindings.push_back({.resource = compiled.value().resourceAt(idx++),
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = surfelRawIrrBuffer.get()});
  }
  render_graph::execute(compiled.value(), bindings, *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    retire();
    refusal = "probe-world-init-submit";
    return false;
  }
  bomUploaded = true;
  probeInitialized = {true, true};
  if (useSurfaceCache) surfaceLitInitialized = true;
  if (enableScreenProbe) {
    screenProbeInitialized = {true, true};
    filteredScreenInitialized = true;
  }
  if (enableSurfel) {
    surfelInitialized = true;
    surfelResetPending = true;
  }
  if (farCascadeEnabled) {
    farBomUploaded = true;
    farSurfaceLitInitialized = true;
    farDirtyAxisMask = 0xFFFFU;
  }
  dirtyAxisMask = 0xFFFFU;
#if defined(ATLANTIS_PROFILING)
  {
    bool useDda = false;
#if defined(_MSC_VER)
    char* val = nullptr;
    std::size_t len = 0;
    if (_dupenv_s(&val, &len, "ATLANTIS_DIFFUSE_GI_TRACE_MODE") == 0 && val != nullptr) {
      useDda = std::string_view(val) == "dda";
      std::free(val);
    }
#else
    if (const char* val = std::getenv("ATLANTIS_DIFFUSE_GI_TRACE_MODE"); val != nullptr) {
      useDda = std::string_view(val) == "dda";
    }
#endif
    if (useDda) traceMode = 1U;
  }
#endif
  return true;
}

bool ProbeWorldGiResources::uploadInitialState(rhi::Device& device, std::span<const std::uint32_t> bomWords,
                                               std::span<const RomaAxisGpu> axes,
                                               std::span<const CornellRectGpu> surfaceRects,
                                               std::span<const std::uint16_t> packedRgba16fAtlas,
                                               std::span<const WorldProbeSlotGpu> initialSlots) {
  if (!ready() || useSurfaceCache) return false;
  if (bomWords.size() * sizeof(std::uint32_t) > bomBuffer->sizeBytes() ||
      axes.size() * sizeof(RomaAxisGpu) > axisBuffer->sizeBytes() ||
      surfaceRects.size() * sizeof(CornellRectGpu) > surfaceRectBuffer->sizeBytes() ||
      packedRgba16fAtlas.size() * sizeof(std::uint16_t) > surfaceAtlasBuffer->sizeBytes() ||
      initialSlots.size() * sizeof(WorldProbeSlotGpu) > probeBuffers[0]->sizeBytes()) {
    return false;
  }

  std::memcpy(axisBuffer->mappedData(), axes.data(), axes.size() * sizeof(RomaAxisGpu));
  if (!surfaceRects.empty()) {
    std::memcpy(surfaceRectBuffer->mappedData(), surfaceRects.data(), surfaceRects.size() * sizeof(CornellRectGpu));
  }
  if (!packedRgba16fAtlas.empty()) {
    std::memcpy(surfaceAtlasBuffer->mappedData(), packedRgba16fAtlas.data(),
                packedRgba16fAtlas.size() * sizeof(std::uint16_t));
  }

  const std::size_t bomBytes = bomWords.size() * sizeof(std::uint32_t);
  const std::size_t slotsBytes = initialSlots.size() * sizeof(WorldProbeSlotGpu);
  auto stagingBom = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = bomBytes});
  auto stagingSlots = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = slotsBytes});
  auto cmd = device.createCommandList();
  if (stagingBom.isErr() || stagingSlots.isErr() || cmd.isErr()) return false;

  std::memcpy(stagingBom.value()->mappedData(), bomWords.data(), bomBytes);
  std::memcpy(stagingSlots.value()->mappedData(), initialSlots.data(), slotsBytes);

  render_graph::RenderGraphBuilder g;
  const auto rBom = g.declareResource("upload_bom");
  const auto rP0 = g.declareResource("upload_probe0");
  const auto rP1 = g.declareResource("upload_probe1");
  const auto pCopy = g.declarePass("probe_world_upload");
  g.writes(pCopy, rBom, rhi::ResourceState::TransferDestination);
  g.writes(pCopy, rP0, rhi::ResourceState::TransferDestination);
  g.writes(pCopy, rP1, rhi::ResourceState::TransferDestination);
  g.setExecute(pCopy, [&](rhi::CommandList& c) {
    c.copyBuffer(*stagingBom.value(), *bomBuffer, bomBytes);
    c.copyBuffer(*stagingSlots.value(), *probeBuffers[0], slotsBytes);
    c.copyBuffer(*stagingSlots.value(), *probeBuffers[1], slotsBytes);
  });
  const auto compiled = g.compile();
  if (compiled.isErr()) return false;
  const std::vector<render_graph::ResourceBinding> bindings = {
      {.resource = compiled.value().resourceAt(0),
       .incomingState = bomUploaded ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = bomBuffer.get()},
      {.resource = compiled.value().resourceAt(1),
       .incomingState = probeInitialized[0] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = probeBuffers[0].get()},
      {.resource = compiled.value().resourceAt(2),
       .incomingState = probeInitialized[1] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = probeBuffers[1].get()},
  };
  render_graph::execute(compiled.value(), bindings, *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) return false;

  bomUploaded = true;
  probeInitialized = {true, true};
  romaInitialized = false;
  dirtyAxisMask = 0xFFFFU;
  next = 0;
  frameIndex = 0;
  return true;
}

bool ProbeWorldGiResources::uploadSceneSurfaceCache(rhi::Device& device, const SceneSurfaceCacheUpload& upload) {
  if (!ready() || !useSurfaceCache || !upload.refusal.empty()) return false;
  const SceneSurfaceCacheUpload* far =
      (farCascadeEnabled && upload.farCascade != nullptr && upload.farCascade->refusal.empty() &&
       !upload.farCascade->bomWords.empty())
          ? upload.farCascade.get()
          : nullptr;
  const FarFieldSkyGiData* ff =
      (farFieldSlotCount > 0U && upload.farField != nullptr && upload.farField->valid()) ? upload.farField.get()
                                                                                         : nullptr;

  const bool farChanged =
      far != nullptr &&
      (!farBomUploaded || farFrameIndex == 0U || farUploadedSceneGeneration != far->sceneGeneration ||
       farUploadedRevision != far->uploadRevision);
  const bool ffChanged =
      ff != nullptr &&
      (!farFieldUploaded || farFieldUploadedSceneGeneration != ff->sceneGeneration ||
       farFieldUploadedRevision != ff->uploadRevision);
  if (ff == nullptr) {
    farFieldUploaded = false;
    farFieldDimX = 0U;
    farFieldDimZ = 0U;
  }
  const bool nearChanged =
      !bomUploaded || frameIndex == 0U || uploadedSceneGeneration != upload.sceneGeneration ||
      uploadedRevision != upload.uploadRevision || (!farChanged && !ffChanged);

  const std::size_t bomBytes = upload.bomWords.size() * sizeof(std::uint32_t);
  const std::size_t colBytes = upload.columnOffsets.size() * sizeof(std::uint32_t);
  const std::size_t statBytes = upload.surfaceStatic.size() * sizeof(SurfaceVoxelStaticGpu);
  const std::size_t slotsBytes = upload.initialSlots.size() * sizeof(WorldProbeSlotGpu);
  const std::size_t nearMaxSlotBytes = config.probeBufferBytes();
  if (nearChanged) {
    if (bomBytes == 0 || bomBytes > bomBuffer->sizeBytes() ||
        upload.axes.size() * sizeof(RomaAxisGpu) > axisBuffer->sizeBytes() ||
        colBytes == 0 || colBytes > columnOffsetsBuffer->sizeBytes() ||
        statBytes > surfaceStaticBuffer->sizeBytes() ||
        slotsBytes == 0 || slotsBytes > nearMaxSlotBytes || slotsBytes > probeBuffers[0]->sizeBytes()) {
      return false;
    }
  }

  std::size_t farBomBytes = 0;
  std::size_t farColBytes = 0;
  std::size_t farStatBytes = 0;
  std::size_t farSlotsBytes = 0;
  const std::size_t farSlotOffsetBytes = nearMaxSlotBytes;
  if (farChanged) {
    farBomBytes = far->bomWords.size() * sizeof(std::uint32_t);
    farColBytes = far->columnOffsets.size() * sizeof(std::uint32_t);
    farStatBytes = far->surfaceStatic.size() * sizeof(SurfaceVoxelStaticGpu);
    farSlotsBytes = far->initialSlots.size() * sizeof(WorldProbeSlotGpu);
    if (farBomBytes == 0 || farBomBytes > farBomBuffer->sizeBytes() ||
        far->axes.size() * sizeof(RomaAxisGpu) > farAxisBuffer->sizeBytes() ||
        farColBytes == 0 || farColBytes > farColumnOffsetsBuffer->sizeBytes() ||
        farStatBytes > farSurfaceStaticBuffer->sizeBytes() ||
        farSlotsBytes == 0 || farSlotOffsetBytes + farSlotsBytes > probeBuffers[0]->sizeBytes()) {
      return false;
    }
  }

  std::size_t ffSlotsBytes = 0;
  const std::size_t ffSlotOffsetBytes = std::size_t{farFieldSlotOffset()} * sizeof(WorldProbeSlotGpu);
  if (ffChanged) {
    const std::uint32_t neededSlots = ff->packedSlotCount();
    ffSlotsBytes = std::size_t{neededSlots} * sizeof(WorldProbeSlotGpu);
    if (neededSlots == 0U || neededSlots > farFieldSlotCount ||
        ffSlotOffsetBytes + ffSlotsBytes > probeBuffers[0]->sizeBytes()) {
      return false;
    }
  }

  auto computeCarryOver = [&](bool uploaded, std::uint32_t frames, std::uint64_t prevGen,
                              const WorldProbeGridConfig& prevCfg, const SceneSurfaceCacheUpload& nextUp,
                              std::array<std::int32_t, 3>& outShift) -> bool {
    const bool sameGrid = uploaded && frames > 0U && nextUp.sceneGeneration == prevGen &&
                          nextUp.config.gridDims == prevCfg.gridDims &&
                          std::abs(nextUp.config.spacing - prevCfg.spacing) <= 1e-4f && probeInitialized[1U - next];
    if (!sameGrid) return false;
    const float invSp = 1.0f / std::max(prevCfg.spacing, 1e-4f);
    const float dxF = (nextUp.config.gridOrigin[0] - prevCfg.gridOrigin[0]) * invSp;
    const float dyF = (nextUp.config.gridOrigin[1] - prevCfg.gridOrigin[1]) * invSp;
    const float dzF = (nextUp.config.gridOrigin[2] - prevCfg.gridOrigin[2]) * invSp;
    const std::int32_t dx = static_cast<std::int32_t>(std::lround(dxF));
    const std::int32_t dy = static_cast<std::int32_t>(std::lround(dyF));
    const std::int32_t dz = static_cast<std::int32_t>(std::lround(dzF));
    if (std::abs(dxF - static_cast<float>(dx)) <= 0.05f && std::abs(dyF - static_cast<float>(dy)) <= 0.05f &&
        std::abs(dzF - static_cast<float>(dz)) <= 0.05f &&
        std::abs(dx) < static_cast<std::int32_t>(prevCfg.gridDims[0]) &&
        std::abs(dy) < static_cast<std::int32_t>(prevCfg.gridDims[1]) &&
        std::abs(dz) < static_cast<std::int32_t>(prevCfg.gridDims[2]) &&
        std::abs(dx) <= 127 && std::abs(dy) <= 127 && std::abs(dz) <= 127) {
      outShift = {dx, dy, dz};
      return true;
    }
    return false;
  };

  std::array<std::int32_t, 3> scrollShift{0, 0, 0};
  const bool nearCarryOver =
      nearChanged && computeCarryOver(bomUploaded, frameIndex, uploadedSceneGeneration, config, upload, scrollShift);
  std::array<std::int32_t, 3> farScrollShift{0, 0, 0};
  const bool farCarryOver =
      farChanged &&
      computeCarryOver(farBomUploaded, farFrameIndex, farUploadedSceneGeneration, farConfig, *far, farScrollShift);

  if ((bomUploaded || farBomUploaded) && device.waitIdle().isErr()) return false;
  if (nearChanged) std::memcpy(axisBuffer->mappedData(), upload.axes.data(), upload.axes.size() * sizeof(RomaAxisGpu));
  if (farChanged) std::memcpy(farAxisBuffer->mappedData(), far->axes.data(), far->axes.size() * sizeof(RomaAxisGpu));

  std::unique_ptr<rhi::Buffer> stBom, stCol, stStat, stSlots;
  std::unique_ptr<rhi::Buffer> stFarBom, stFarCol, stFarStat, stFarSlots, stFarField;
  if (nearChanged) {
    auto b = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = bomBytes});
    auto c = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = colBytes});
    auto s = device.createBuffer(
        {.purpose = rhi::BufferPurpose::Staging, .sizeBytes = std::max<std::size_t>(statBytes, 16U)});
    auto p = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = slotsBytes});
    if (b.isErr() || c.isErr() || s.isErr() || p.isErr()) return false;
    stBom = std::move(b.value());
    stCol = std::move(c.value());
    stStat = std::move(s.value());
    stSlots = std::move(p.value());
    std::memcpy(stBom->mappedData(), upload.bomWords.data(), bomBytes);
    std::memcpy(stCol->mappedData(), upload.columnOffsets.data(), colBytes);
    if (statBytes > 0) std::memcpy(stStat->mappedData(), upload.surfaceStatic.data(), statBytes);
    std::memcpy(stSlots->mappedData(), upload.initialSlots.data(), slotsBytes);
  }
  if (farChanged) {
    auto b = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = farBomBytes});
    auto c = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = farColBytes});
    auto s = device.createBuffer(
        {.purpose = rhi::BufferPurpose::Staging, .sizeBytes = std::max<std::size_t>(farStatBytes, 16U)});
    auto p = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = farSlotsBytes});
    if (b.isErr() || c.isErr() || s.isErr() || p.isErr()) return false;
    stFarBom = std::move(b.value());
    stFarCol = std::move(c.value());
    stFarStat = std::move(s.value());
    stFarSlots = std::move(p.value());
    std::memcpy(stFarBom->mappedData(), far->bomWords.data(), farBomBytes);
    std::memcpy(stFarCol->mappedData(), far->columnOffsets.data(), farColBytes);
    if (farStatBytes > 0) std::memcpy(stFarStat->mappedData(), far->surfaceStatic.data(), farStatBytes);
    std::memcpy(stFarSlots->mappedData(), far->initialSlots.data(), farSlotsBytes);
  }
  if (ffChanged) {
    auto fBuf = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = ffSlotsBytes});
    if (fBuf.isErr()) return false;
    stFarField = std::move(fBuf.value());
    // Pack 32 x 16 B FarFieldCellGpu entries per 576 B WorldProbeSlotGpu (0..15 in irradiance, 16..31 in distanceMoments).
    std::vector<WorldProbeSlotGpu> packedSlots(ff->packedSlotCount());
    for (std::size_t idx = 0; idx < ff->cells.size(); ++idx) {
      auto& slot = packedSlots[idx >> 5U];
      const std::uint32_t local = static_cast<std::uint32_t>(idx & 31U);
      const auto& c = ff->cells[idx];
      if (local < 16U) {
        slot.irradiance[local * 2U] = {c[0], c[1]};
        slot.irradiance[local * 2U + 1U] = {c[2], c[3]};
      } else {
        const std::uint32_t m = (local - 16U) * 4U;
        slot.distanceMoments[m + 0U] = c[0];
        slot.distanceMoments[m + 1U] = c[1];
        slot.distanceMoments[m + 2U] = c[2];
        slot.distanceMoments[m + 3U] = c[3];
      }
    }
    std::memcpy(stFarField->mappedData(), packedSlots.data(), ffSlotsBytes);
  }
  auto cmd = device.createCommandList();
  if (cmd.isErr()) return false;

  const bool needP0 = (nearChanged && (!nearCarryOver || next == 0U)) ||
                      (farChanged && (!farCarryOver || next == 0U)) || ffChanged;
  const bool needP1 = (nearChanged && (!nearCarryOver || next == 1U)) ||
                      (farChanged && (!farCarryOver || next == 1U)) || ffChanged;

  render_graph::RenderGraphBuilder g;
  const auto pCopy = g.declarePass("scene_surface_cache_upload");
  std::vector<rhi::Buffer*> dstBuffers;
  auto addDst = [&](std::string_view name, rhi::Buffer* buf) {
    const auto h = g.declareResource(name);
    g.writes(pCopy, h, rhi::ResourceState::TransferDestination);
    dstBuffers.push_back(buf);
  };
  if (nearChanged) {
    addDst("sc_bom", bomBuffer.get());
    addDst("sc_col", columnOffsetsBuffer.get());
    addDst("sc_stat", surfaceStaticBuffer.get());
    addDst("sc_lit", surfaceLitBuffer.get());
  }
  if (farChanged) {
    addDst("sc_far_bom", farBomBuffer.get());
    addDst("sc_far_col", farColumnOffsetsBuffer.get());
    addDst("sc_far_stat", farSurfaceStaticBuffer.get());
    addDst("sc_far_lit", farSurfaceLitBuffer.get());
  }
  if (needP0) addDst("sc_p0", probeBuffers[0].get());
  if (needP1) addDst("sc_p1", probeBuffers[1].get());

  g.setExecute(pCopy, [&](rhi::CommandList& c) {
    if (nearChanged) {
      c.copyBuffer(*stBom, *bomBuffer, bomBytes);
      c.copyBuffer(*stCol, *columnOffsetsBuffer, colBytes);
      if (statBytes > 0) c.copyBuffer(*stStat, *surfaceStaticBuffer, statBytes);
      c.fillBuffer(*surfaceLitBuffer, 0, surfaceLitBuffer->sizeBytes(), 0U);
      if (nearCarryOver) {
        // Spec 0270 D2: keep prevProbeBuffer (1-next) converged; write fresh slot positions into currProbeBuffer (next).
        c.copyBuffer(*stSlots, *probeBuffers[next], slotsBytes, 0, 0);
      } else {
        c.copyBuffer(*stSlots, *probeBuffers[0], slotsBytes, 0, 0);
        c.copyBuffer(*stSlots, *probeBuffers[1], slotsBytes, 0, 0);
      }
    }
    if (farChanged) {
      c.copyBuffer(*stFarBom, *farBomBuffer, farBomBytes);
      c.copyBuffer(*stFarCol, *farColumnOffsetsBuffer, farColBytes);
      if (farStatBytes > 0) c.copyBuffer(*stFarStat, *farSurfaceStaticBuffer, farStatBytes);
      c.fillBuffer(*farSurfaceLitBuffer, 0, farSurfaceLitBuffer->sizeBytes(), 0U);
      if (farCarryOver) {
        c.copyBuffer(*stFarSlots, *probeBuffers[next], farSlotsBytes, 0, farSlotOffsetBytes);
      } else {
        c.copyBuffer(*stFarSlots, *probeBuffers[0], farSlotsBytes, 0, farSlotOffsetBytes);
        c.copyBuffer(*stFarSlots, *probeBuffers[1], farSlotsBytes, 0, farSlotOffsetBytes);
      }
    }
    if (ffChanged) {
      c.copyBuffer(*stFarField, *probeBuffers[0], ffSlotsBytes, 0, ffSlotOffsetBytes);
      c.copyBuffer(*stFarField, *probeBuffers[1], ffSlotsBytes, 0, ffSlotOffsetBytes);
    }
  });
  const auto compiled = g.compile();
  if (compiled.isErr()) return false;
  std::vector<render_graph::ResourceBinding> bindings;
  bindings.reserve(dstBuffers.size());
  for (std::size_t i = 0; i < dstBuffers.size(); ++i) {
    bindings.push_back({.resource = compiled.value().resourceAt(i),
                        .incomingState = rhi::ResourceState::ComputeShaderRead,
                        .finalState = rhi::ResourceState::ComputeShaderRead,
                        .buffer = dstBuffers[i]});
  }
  render_graph::execute(compiled.value(), bindings, *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) return false;

  probeInitialized = {true, true};
  if (nearChanged) {
    config = upload.config;
    surfaceRecordCount = static_cast<std::uint32_t>(upload.surfaceStatic.size());
    uploadedSceneGeneration = upload.sceneGeneration;
    uploadedRevision = upload.uploadRevision;
    bomUploaded = true;
    surfaceLitInitialized = true;
    romaInitialized = false;
    dirtyAxisMask = 0xFFFFU;
    romaDirtyAabbActive = false;
    pendingNearUpload = {};
    if (nearCarryOver) {
      pendingCarryOverRefresh = true;
      pendingScrollShift = scrollShift;
      worldProbeFastFrames = std::max(worldProbeFastFrames, 4U);
    } else {
      pendingCarryOverRefresh = false;
      pendingScrollShift = {0, 0, 0};
      if (!farCascadeEnabled || !farCarryOver) next = 0;
      frameIndex = 0;
      resetScreenHistory();
      if (surfelEnabled) resetSurfelPool();
    }
  }
  if (farChanged) {
    farConfig = far->config;
    farSurfaceRecordCount = static_cast<std::uint32_t>(far->surfaceStatic.size());
    farUploadedSceneGeneration = far->sceneGeneration;
    farUploadedRevision = far->uploadRevision;
    farBomUploaded = true;
    farSurfaceLitInitialized = true;
    farRomaInitialized = false;
    farDirtyAxisMask = 0xFFFFU;
    if (farCarryOver) {
      farPendingCarryOverRefresh = true;
      farPendingScrollShift = farScrollShift;
    } else {
      farPendingCarryOverRefresh = false;
      farPendingScrollShift = {0, 0, 0};
      farFrameIndex = 0;
    }
  }
  if (ffChanged) {
    farFieldUploaded = true;
    farFieldUploadedSceneGeneration = ff->sceneGeneration;
    farFieldUploadedRevision = ff->uploadRevision;
    farFieldDimX = ff->dimX;
    farFieldDimZ = ff->dimZ;
    farFieldBoundsMinXZ = ff->boundsMinXZ;
    farFieldBoundsMaxXZ = ff->boundsMaxXZ;
    farFieldMinY = ff->minY;
    farFieldMaxY = ff->maxY;
  }
  return true;
}

bool ProbeWorldGiResources::stageInFrameNearUpload(rhi::Device& device, const SceneSurfaceCacheUpload& upload) {
  if (!ready() || !useSurfaceCache || !bomUploaded || uploadedSceneGeneration != upload.sceneGeneration) return false;
  if (upload.config.romaResolution != config.romaResolution || upload.axes.size() != 16U) return false;
  const std::size_t bomBytes = upload.bomWords.size() * sizeof(std::uint32_t);
  const std::size_t colBytes = upload.columnOffsets.size() * sizeof(std::uint32_t);
  const std::size_t statBytes = upload.surfaceStatic.size() * sizeof(SurfaceVoxelStaticGpu);
  const std::size_t slotsBytes = upload.initialSlots.size() * sizeof(WorldProbeSlotGpu);
  if (bomBytes == 0U || bomBytes > bomBuffer->sizeBytes() || colBytes == 0U ||
      colBytes > columnOffsetsBuffer->sizeBytes() || statBytes > surfaceStaticBuffer->sizeBytes() ||
      slotsBytes != config.probeBufferBytes()) {
    return false;
  }

  // Compute integer probe-grid carry-over shift identically to uploadSceneSurfaceCache().
  std::array<std::int32_t, 3> scrollShift{0, 0, 0};
  bool nearCarryOver = false;
  if (frameIndex > 0U && upload.config.gridDims == config.gridDims &&
      std::abs(upload.config.spacing - config.spacing) <= 1e-4f && probeInitialized[1U - next]) {
    const float invSp = 1.0f / std::max(config.spacing, 1e-4f);
    const float dxF = (upload.config.gridOrigin[0] - config.gridOrigin[0]) * invSp;
    const float dyF = (upload.config.gridOrigin[1] - config.gridOrigin[1]) * invSp;
    const float dzF = (upload.config.gridOrigin[2] - config.gridOrigin[2]) * invSp;
    const std::int32_t dx = static_cast<std::int32_t>(std::lround(dxF));
    const std::int32_t dy = static_cast<std::int32_t>(std::lround(dyF));
    const std::int32_t dz = static_cast<std::int32_t>(std::lround(dzF));
    if (std::abs(dxF - static_cast<float>(dx)) <= 0.05f && std::abs(dyF - static_cast<float>(dy)) <= 0.05f &&
        std::abs(dzF - static_cast<float>(dz)) <= 0.05f &&
        std::abs(dx) < static_cast<std::int32_t>(config.gridDims[0]) &&
        std::abs(dy) < static_cast<std::int32_t>(config.gridDims[1]) &&
        std::abs(dz) < static_cast<std::int32_t>(config.gridDims[2]) &&
        std::abs(dx) <= 127 && std::abs(dy) <= 127 && std::abs(dz) <= 127) {
      scrollShift = {dx, dy, dz};
      nearCarryOver = true;
    }
  }

  const std::size_t maxStagingBytes =
      config.bomBytes() + config.columnOffsetsBytes() + config.surfaceStaticBytes() + config.probeBufferBytes();
  if (!nearStagingBuffer) {
    if (maxStagingBytes > nearStagingBudgetRoom) return false;
    rhi::AllocationLimit limit{nearStagingBudgetRoom};
    auto res = device.createBuffer({.purpose = rhi::BufferPurpose::Staging,
                                    .sizeBytes = maxStagingBytes,
                                    .memoryUsage = rhi::BufferMemoryUsage::HostVisible,
                                    .debugName = ATL_DEBUG_NAME("probe_world_near_staging"),
                                    .allocation = &limit});
    if (res.isErr() || res.value()->mappedData() == nullptr) return false;
    nearStagingBuffer = std::move(res.value());
    bytes += limit.committedBytes;
    nearStagingBudgetRoom -= std::min(nearStagingBudgetRoom, limit.committedBytes);
  }

  auto* dst = static_cast<std::byte*>(nearStagingBuffer->mappedData());
  DeferredProbeWorldGiInput::NearUploadInput nu{};
  nu.stagingBuffer = nearStagingBuffer.get();

  const bool sameOrigin = nearCarryOver && scrollShift[0] == 0 && scrollShift[1] == 0 && scrollShift[2] == 0;
  const bool canMaterialOnly = upload.updateKind == SurfaceCacheUpdateKind::MaterialOnly && sameOrigin &&
                               romaInitialized && upload.surfaceStatic.size() == surfaceRecordCount;
  const bool canIncrementalGeom = upload.updateKind == SurfaceCacheUpdateKind::IncrementalGeometry && sameOrigin &&
                                  romaInitialized;

  if (canMaterialOnly) {
    const std::size_t totalRecs = upload.surfaceStatic.size();
    const std::size_t recOff = std::min<std::size_t>(upload.dirtyRecordOffset, totalRecs);
    const std::size_t recCnt =
        (upload.dirtyRecordCount > 0U && recOff + upload.dirtyRecordCount <= totalRecs)
            ? std::size_t{upload.dirtyRecordCount}
            : (totalRecs - recOff);
    if (recCnt > 0U) {
      const std::size_t copyBytes = recCnt * sizeof(SurfaceVoxelStaticGpu);
      std::memcpy(dst, upload.surfaceStatic.data() + recOff, copyBytes);
      nu.surfaceStaticSrcOffset = 0U;
      nu.surfaceStaticDstOffset = recOff * sizeof(SurfaceVoxelStaticGpu);
      nu.surfaceStaticSizeBytes = copyBytes;
    }
    pendingNearUpload = nu;
    config = upload.config;
    uploadedRevision = upload.uploadRevision;
    dirtyAxisMask = 0U;
    romaDirtyAabbActive = false;
    pendingCarryOverRefresh = true;
    pendingScrollShift = {0, 0, 0};
    worldProbeFastFrames = std::max(worldProbeFastFrames, 4U);
    surfelRelightBoostFrames = std::max(surfelRelightBoostFrames, 4U);
    return true;
  }

  // Update axisBuffer before drawFrame() (safe under single-fence frame sync).
  std::memcpy(axisBuffer->mappedData(), upload.axes.data(), upload.axes.size() * sizeof(RomaAxisGpu));
  std::size_t cursor = 0U;
  std::memcpy(dst + cursor, upload.bomWords.data(), bomBytes);
  nu.bomSrcOffset = cursor;
  nu.bomSizeBytes = bomBytes;
  cursor += bomBytes;

  std::memcpy(dst + cursor, upload.columnOffsets.data(), colBytes);
  nu.colOffsetsSrcOffset = cursor;
  nu.colOffsetsSizeBytes = colBytes;
  cursor += colBytes;

  const std::size_t totalRecs = upload.surfaceStatic.size();
  const std::size_t recOff =
      canIncrementalGeom ? std::min<std::size_t>(upload.dirtyRecordOffset, totalRecs) : 0U;
  const std::size_t recCnt = totalRecs - recOff;
  if (recCnt > 0U) {
    const std::size_t copyBytes = recCnt * sizeof(SurfaceVoxelStaticGpu);
    std::memcpy(dst + cursor, upload.surfaceStatic.data() + recOff, copyBytes);
    nu.surfaceStaticSrcOffset = cursor;
    nu.surfaceStaticDstOffset = recOff * sizeof(SurfaceVoxelStaticGpu);
    nu.surfaceStaticSizeBytes = copyBytes;
    cursor += copyBytes;
  }

  std::memcpy(dst + cursor, upload.initialSlots.data(), slotsBytes);
  nu.probesSrcOffset = cursor;
  nu.probesSizeBytes = slotsBytes;
  nu.writeBothProbeBuffers = !nearCarryOver;

  const std::size_t litOff = canIncrementalGeom ? (recOff * sizeof(std::uint32_t)) : 0U;
  if (litOff < surfaceLitBuffer->sizeBytes()) {
    nu.clearSurfaceLit = true;
    nu.clearSurfaceLitOffset = litOff;
    nu.clearSurfaceLitSizeBytes = surfaceLitBuffer->sizeBytes() - litOff;
  }

  pendingNearUpload = nu;
  config = upload.config;
  surfaceRecordCount = static_cast<std::uint32_t>(totalRecs);
  uploadedRevision = upload.uploadRevision;
  surfaceLitInitialized = true;
  dirtyAxisMask = 0xFFFFU;
  if (canIncrementalGeom) {
    // Keep romaInitialized = true so unaffected ROMA words outside dirtyWorldMin/Max stay preserved.
    romaDirtyAabbActive = true;
    romaDirtyMin = upload.dirtyWorldMin;
    romaDirtyMax = upload.dirtyWorldMax;
    pendingCarryOverRefresh = true;
    pendingScrollShift = {0, 0, 0};
    worldProbeFastFrames = std::max(worldProbeFastFrames, 4U);
    surfelRelightBoostFrames = std::max(surfelRelightBoostFrames, 4U);
  } else {
    romaInitialized = false;
    romaDirtyAabbActive = false;
    if (nearCarryOver) {
      pendingCarryOverRefresh = true;
      pendingScrollShift = scrollShift;
      worldProbeFastFrames = std::max(worldProbeFastFrames, 4U);
    } else {
      pendingCarryOverRefresh = false;
      pendingScrollShift = {0, 0, 0};
      if (!farCascadeEnabled) next = 0;
      frameIndex = 0;
      resetScreenHistory();
      if (surfelEnabled) resetSurfelPool();
    }
  }
  return true;
}

void ProbeWorldGiResources::writeParams(const WorldProbeParamsGpu& params) noexcept {
  if (paramsBuffer && paramsBuffer->mappedData() != nullptr) {
    WorldProbeParamsGpu stamped = params;
    std::uint32_t flags = surfelEnabled ? 8U : (screenProbeEnabled ? 1U : 0U);
    if (pendingCarryOverRefresh) flags |= 2U | packProbeScrollShift(pendingScrollShift);
    if (farCascadeEnabled) flags |= 4U;
    if (farFieldUploaded && farFieldDimX >= 4U && farFieldDimZ >= 4U) flags |= kWorldProbeFlagHasFarField;
    if (forwardOnly && forwardDebugBits != 0U) flags |= ((forwardDebugBits & 7U) << kWorldProbeDebugShift);
    stamped.surfaceCacheInfo[3] = flags;
    if (useSurfaceCache) stamped.romaInfo[2] = activeAreaLightCount;
    std::memcpy(paramsBuffer->mappedData(), &stamped, sizeof(stamped));
  }
}

void ProbeWorldGiResources::writeFarParams(const WorldProbeParamsGpu& params) noexcept {
  if (!farCascadeEnabled) return;
  WorldProbeParamsGpu stamped = params;
  std::uint32_t flags = 0U;
  if (farPendingCarryOverRefresh) {
    flags |= 2U | packProbeScrollShift(farPendingCarryOverRefresh ? farPendingScrollShift : std::array<std::int32_t, 3>{});
  }
  if (farFieldUploaded && farFieldDimX >= 4U && farFieldDimZ >= 4U) flags |= kWorldProbeFlagHasFarField;
  stamped.surfaceCacheInfo[3] = flags;
  stamped.romaInfo[2] = activeAreaLightCount;
  stamped.romaInfo[3] = config.totalSlots();
  if (farParamsBuffer && farParamsBuffer->mappedData() != nullptr) {
    std::memcpy(farParamsBuffer->mappedData(), &stamped, sizeof(stamped));
  }
  if (paramsBuffer && paramsBuffer->mappedData() != nullptr &&
      paramsBuffer->sizeBytes() >= 2U * sizeof(WorldProbeParamsGpu)) {
    std::memcpy(static_cast<std::byte*>(paramsBuffer->mappedData()) + sizeof(WorldProbeParamsGpu), &stamped,
                sizeof(stamped));
  }
}

void ProbeWorldGiResources::writeFarFieldParams(const FarFieldLightingInput& lighting, bool hasSkyEnv) noexcept {
  const std::size_t headerOffset = 8U * sizeof(WorldProbeParamsGpu);
  FarFieldSkyGiHeaderGpu hdr{};
  if (farFieldUploaded && farFieldDimX >= 4U && farFieldDimZ >= 4U) {
    const float spanX = std::max(farFieldBoundsMaxXZ[0] - farFieldBoundsMinXZ[0], 1e-3f);
    const float spanZ = std::max(farFieldBoundsMaxXZ[1] - farFieldBoundsMinXZ[1], 1e-3f);
    std::uint32_t flags = kFarFieldFlagActive;
    if (lighting.hasSun && lighting.sunIntensity > 0.0f) flags |= kFarFieldFlagHasSun;
    if (!hasSkyEnv) flags |= kFarFieldFlagBlackSky;
    hdr.boundsMinAndInvSpanXZ = {farFieldBoundsMinXZ[0], farFieldBoundsMinXZ[1], 1.0f / spanX, 1.0f / spanZ};
    hdr.gridDimsAndSlot = {farFieldDimX, farFieldDimZ, farFieldSlotOffset(), flags};
    hdr.heightRangeAndCellSize = {farFieldMinY, farFieldMaxY, spanX / static_cast<float>(farFieldDimX),
                                  spanZ / static_cast<float>(farFieldDimZ)};
    hdr.sunDirAndIntensity = {lighting.toSunDirection[0], lighting.toSunDirection[1], lighting.toSunDirection[2],
                              std::max(lighting.sunIntensity, 0.0f)};
    hdr.sunColorAndBounceScale = {std::max(lighting.sunColor[0], 0.0f), std::max(lighting.sunColor[1], 0.0f),
                                  std::max(lighting.sunColor[2], 0.0f), std::clamp(lighting.bounceScale, 0.0f, 2.0f)};
    hdr.skyIrrAndOccStrength = {
        hasSkyEnv ? std::max(lighting.skyAmbientIrradiance[0], 0.0f) : 0.0f,
        hasSkyEnv ? std::max(lighting.skyAmbientIrradiance[1], 0.0f) : 0.0f,
        hasSkyEnv ? std::max(lighting.skyAmbientIrradiance[2], 0.0f) : 0.0f,
        std::clamp(lighting.skyOcclusionStrength, 0.0f, 1.0f),
    };
  }
  if (paramsBuffer && paramsBuffer->mappedData() != nullptr &&
      paramsBuffer->sizeBytes() >= headerOffset + sizeof(hdr)) {
    std::memcpy(static_cast<std::byte*>(paramsBuffer->mappedData()) + headerOffset, &hdr, sizeof(hdr));
  }
  if (farCascadeEnabled && farParamsBuffer && farParamsBuffer->mappedData() != nullptr &&
      farParamsBuffer->sizeBytes() >= headerOffset + sizeof(hdr)) {
    std::memcpy(static_cast<std::byte*>(farParamsBuffer->mappedData()) + headerOffset, &hdr, sizeof(hdr));
  }
}

void ProbeWorldGiResources::writeAreaLights(std::span<const AreaLightGpu> lights) noexcept {
  const std::uint32_t count = static_cast<std::uint32_t>(std::min<std::size_t>(lights.size(), kMaxAreaLights));
  activeAreaLightCount = count;
  const std::size_t areaOffset = 2U * sizeof(WorldProbeParamsGpu);
  const std::size_t copyBytes = std::size_t{count} * sizeof(AreaLightGpu);
  if (copyBytes == 0U) return;
  if (paramsBuffer && paramsBuffer->mappedData() != nullptr && paramsBuffer->sizeBytes() >= areaOffset + copyBytes) {
    std::memcpy(static_cast<std::byte*>(paramsBuffer->mappedData()) + areaOffset, lights.data(), copyBytes);
  }
  if (farCascadeEnabled && farParamsBuffer && farParamsBuffer->mappedData() != nullptr &&
      farParamsBuffer->sizeBytes() >= areaOffset + copyBytes) {
    std::memcpy(static_cast<std::byte*>(farParamsBuffer->mappedData()) + areaOffset, lights.data(), copyBytes);
  }
}

void ProbeWorldGiResources::writeScreenParams(const ScreenProbeParamsGpu& params) noexcept {
  if (screenParamsBuffer && screenParamsBuffer->mappedData() != nullptr) {
    std::memcpy(screenParamsBuffer->mappedData(), &params, sizeof(params));
  }
}

void ProbeWorldGiResources::writeSurfelParams(const SurfelParamsGpu& params) noexcept {
  if (surfelParamsBuffer && surfelParamsBuffer->mappedData() != nullptr) {
    std::memcpy(surfelParamsBuffer->mappedData(), &params, sizeof(params));
  }
}

void ProbeWorldGiResources::applyLightingChange(DiffuseGiLightingChange change) noexcept {
  dynamicLightingActive = (change == DiffuseGiLightingChange::Continuous);
  if (change == DiffuseGiLightingChange::Step) {
    ++lightingVersion;
    if (lightingVersion == 0U) lightingVersion = 1U;
    surfelRelightBoostFrames = 4U;
    worldProbeFastFrames = 2U;
  }
}

void ProbeWorldGiResources::updateSurfelDynamicBodies(std::span<const DrawItem> drawItems,
                                                      std::uint64_t sceneGeneration) {
  if (!surfelEnabled || !surfelDynamicBodiesBuffer) return;
  surfelDynamicInputsScratch.clear();
  for (const DrawItem& item : drawItems) {
    if (item.dynamicBodyId == 0U || item.skinBuffer != nullptr || item.mesh == nullptr || item.material == nullptr) {
      continue;
    }
    if (item.material->alphaMode() == MaterialAlphaMode::Blend ||
        item.material->alphaMode() == MaterialAlphaMode::Additive) {
      continue;
    }
    const auto& lb = item.mesh->localBounds();
    if (!lb.has_value()) continue;
    surfelDynamicInputsScratch.push_back(SurfelDynamicBodyInput{
        .bodyId = item.dynamicBodyId,
        .objectToWorld = item.objectToWorld,
        .localMin = lb->minimum,
        .localMax = lb->maximum,
    });
  }
  const auto res = surfelDynamicBodies.update(surfelDynamicInputsScratch, config.volumeCenter,
                                              config.effectiveHalfExtents(), sceneGeneration);
  surfelDynamicMaxSlot = res.maxActiveSlot;
  surfelHasNewlyPromotedBodies = res.hasNewlyPromoted;
  if (res.bufferDirty && surfelDynamicBodiesBuffer->mappedData() != nullptr && res.uploadSlotCount > 0U) {
    const auto tableSpan = surfelDynamicBodies.table();
    const std::size_t copyBytes =
        std::min<std::size_t>(res.uploadSlotCount, tableSpan.size()) * sizeof(SurfelDynamicBodyGpu);
    if (copyBytes > 0U) {
      std::memcpy(surfelDynamicBodiesBuffer->mappedData(), tableSpan.data(), copyBytes);
    }
  }
}

SurfelParamsGpu ProbeWorldGiResources::makeSurfelParams(const std::array<float, 16>& view,
                                                        const std::array<float, 16>& projection,
                                                        const std::array<float, 3>& camWorldPos,
                                                        std::uint64_t sceneGeneration, float constantOverride,
                                                        float surfelBlendScale, bool hasMotionVectors) const noexcept {
  const float voxelH = (2.0f * config.maxHalfExtent()) / static_cast<float>(std::max(config.romaResolution, 1U));
  const bool initialWarmup = surfelResetPending || frameIndex < 4U;
  const bool relightBoost = !initialWarmup && surfelRelightBoostFrames > 0U;
  const std::uint32_t warmupCap = std::clamp(surfelWarmupUpdates, 64U, kSurfelMaxUpdates);
  const std::uint32_t maxUpdates =
      (initialWarmup || relightBoost) ? warmupCap
                                      : std::min(std::max(surfelMaxUpdates, 64U), kSurfelMaxUpdates);
  // During Step relight boost, reserve minimal spawn slots (256) so urgent lighting-version updates drain up to 3,840/frame.
  const std::uint32_t priorityBudget =
      initialWarmup ? maxUpdates : (relightBoost ? 512U : ((maxUpdates * 3U) / 4U));
  // ADR 0416 D1 disjointness: whenever rotateBudget > 0, priorityBudget must stay below the [7168..8192) bitmap tail.
  ATLANTIS_CHECK(priorityBudget == maxUpdates || priorityBudget <= kSurfelMaxUpdates - 1024U);
  const std::uint32_t flags = (surfelResetPending ? 1U : 0U) | (surfelFreezeSpawn ? 2U : 0U) |
                              (surfelCosineSupplement ? 4U : 0U) | (dynamicLightingActive ? 8U : 0U) |
                              (surfelHasNewlyPromotedBodies ? 16U : 0U) | (hasMotionVectors ? 32U : 0U) |
                              (static_cast<std::uint32_t>(sceneGeneration & 0xFFULL) << 8U);
  return SurfelParamsGpu{
      .viewProj = multiply4x4(projection, view),
      .viewMatrix = view,
      .projection = {1.0f / projection[0], 1.0f / projection[5], projection[10], projection[14]},
      .camWorldPosAndBias = {camWorldPos[0], camWorldPos[1], camWorldPos[2], 1.5f * voxelH},
      .screenAndTiles = {extent.width, extent.height, screenTilesX, screenTilesY},
      .poolAndBudget = {surfelMaxCount, surfelMaxTileEntries, maxUpdates, priorityBudget},
      .frameAndFlags = {frameIndex, lightingVersion, static_cast<std::uint32_t>(uploadedRevision), flags},
      .tuning = {12.5f, 0.08f, 0.60f, 0.26f},
      .projectionOffsetScale = {projection[8], projection[9], surfelBlendScale, constantOverride},
      .lifecycleAndCoverage = {180.0f, 24.0f, 4.0f, std::bit_cast<float>(surfelDynamicMaxSlot)},
  };
}

WorldProbeParamsGpu ProbeWorldGiResources::makeSceneParams(bool hasSkyEnv, float temporalBlend,
                                                           float constantOverride) const noexcept {
  const auto he = config.effectiveHalfExtents();
  const std::uint32_t stride =
      (pendingCarryOverRefresh || frameIndex < 2U || worldProbeFastFrames > 0U || staggeredStride <= 1U)
          ? 1U
          : staggeredStride;
  std::uint32_t cacheFlags = surfelEnabled ? 8U : (screenProbeEnabled ? 1U : 0U);
  if (pendingCarryOverRefresh) cacheFlags |= 2U | packProbeScrollShift(pendingScrollShift);
  if (farCascadeEnabled) cacheFlags |= 4U;
  if (forwardOnly && forwardDebugBits != 0U) cacheFlags |= ((forwardDebugBits & 7U) << kWorldProbeDebugShift);
  WorldProbeParamsGpu p{};
  p.gridOriginAndSpacing = {config.gridOrigin[0], config.gridOrigin[1], config.gridOrigin[2], config.spacing};
  p.gridDimsAndTotal = {config.gridDims[0], config.gridDims[1], config.gridDims[2], config.totalSlots()};
  p.volumeCenterAndHalf = {config.volumeCenter[0], config.volumeCenter[1], config.volumeCenter[2],
                           config.maxHalfExtent()};
  p.romaInfo = {config.romaResolution, config.wordsPerColumn(), 0U, useSurfaceCache ? 0U : config.surfaceAtlasRes};
  p.probeTuning = {config.dMax, config.momentExponent, config.chebyshevGamma, config.varianceFloor};
  p.biasAndTemporal = {config.normalBias, config.viewBias, temporalBlend, constantOverride};
  p.frameState = {frameIndex, lightingVersion, stride, frameIndex % stride};
  p.volumeHalfExtentsAndBeta = {he[0], he[1], he[2], multiBounceBeta};
  p.surfaceCacheInfo = {surfaceRecordCount, hasSkyEnv ? 1U : 0U, traceMode, cacheFlags};
  return p;
}

WorldProbeParamsGpu ProbeWorldGiResources::makeFarSceneParams(bool hasSkyEnv, float temporalBlend,
                                                              float constantOverride) const noexcept {
  const auto he = farConfig.effectiveHalfExtents();
  const std::uint32_t stride =
      (farPendingCarryOverRefresh || farFrameIndex < 2U || worldProbeFastFrames > 0U || farStaggeredStride <= 1U)
          ? 1U
          : farStaggeredStride;
  std::uint32_t cacheFlags = 0U;
  if (farPendingCarryOverRefresh) cacheFlags |= 2U | packProbeScrollShift(farPendingScrollShift);
  WorldProbeParamsGpu p{};
  p.gridOriginAndSpacing = {farConfig.gridOrigin[0], farConfig.gridOrigin[1], farConfig.gridOrigin[2],
                            farConfig.spacing};
  p.gridDimsAndTotal = {farConfig.gridDims[0], farConfig.gridDims[1], farConfig.gridDims[2], farConfig.totalSlots()};
  p.volumeCenterAndHalf = {farConfig.volumeCenter[0], farConfig.volumeCenter[1], farConfig.volumeCenter[2],
                           farConfig.maxHalfExtent()};
  p.romaInfo = {farConfig.romaResolution, farConfig.wordsPerColumn(), 0U, config.totalSlots()};
  p.probeTuning = {farConfig.dMax, farConfig.momentExponent, farConfig.chebyshevGamma, farConfig.varianceFloor};
  p.biasAndTemporal = {farConfig.normalBias, farConfig.viewBias, temporalBlend, constantOverride};
  p.frameState = {farFrameIndex, lightingVersion, stride, farFrameIndex % stride};
  p.volumeHalfExtentsAndBeta = {he[0], he[1], he[2], multiBounceBeta};
  p.surfaceCacheInfo = {farSurfaceRecordCount, hasSkyEnv ? 1U : 0U, traceMode, cacheFlags};
  return p;
}

ScreenProbeParamsGpu ProbeWorldGiResources::makeScreenParams(const std::array<float, 16>& view,
                                                             const std::array<float, 16>& proj,
                                                             const std::array<float, 3>& camWorldPos, bool historyValid,
                                                             std::uint32_t rayCount, float temporalBlend,
                                                             float constantOverride,
                                                             float screenBlendScale) const noexcept {
  const float voxelH = (2.0f * config.maxHalfExtent()) / static_cast<float>(std::max(config.romaResolution, 1U));
  return ScreenProbeParamsGpu{
      .viewMatrix = view,
      .prevViewProj = hasPreviousViewProj ? previousViewProj : multiply4x4(proj, view),
      .projection = {1.0f / proj[0], 1.0f / proj[5], proj[10], proj[14]},
      .camWorldPosAndBias = {camWorldPos[0], camWorldPos[1], camWorldPos[2], 1.5f * voxelH},
      .screenAndTiles = {extent.width, extent.height, screenTilesX, screenTilesY},
      .rayAndHistory = {rayCount, frameIndex, (historyValid && hasPreviousViewProj) ? 1U : 0U, lightingVersion},
      .temporalAndFilter = {temporalBlend, 0.02f, 0.85f, constantOverride},
      .projectionOffsetAndPad = {proj[8], proj[9], screenBlendScale, 0.0f},
  };
}

bool ProbeWorldGiResources::canEnterReadOnlyDebugFreeze() const noexcept {
  if (!ready() || forwardOnly || screenProbeEnabled) return false;
  if (pendingNearUpload.stagingBuffer != nullptr) return false;
  const std::uint32_t prev = 1U - next;
  if (!probeInitialized[prev]) return false;
  if (surfelEnabled && !surfelInitialized) return false;
  return true;
}

DeferredProbeWorldGiInput ProbeWorldGiResources::makeFrameInput(WorldProbeDebugMode debugMode) noexcept {
  const bool freezeActive = readOnlyDebugFreeze && canEnterReadOnlyDebugFreeze();
  ATLANTIS_CHECK_MSG(!readOnlyDebugFreeze || freezeActive,
                     "readOnlyDebugFreeze requires a converged Deferred ProbeWorld/ProbeSurfel view (ProbeHybrid unsupported)");
  const std::uint32_t curr = next;
  const std::uint32_t prev = 1U - curr;
  const std::uint32_t activeProbeSlot = freezeActive ? prev : curr;
  const bool bindScreenProbe = screenProbeEnabled && !freezeActive;
  const auto he = config.effectiveHalfExtents();
  DeferredProbeWorldGiInput out{
      .romaRotatePipeline = (!freezeActive && dirtyAxisMask != 0U) ? romaRotatePipeline.get() : nullptr,
      .worldProbeUpdatePipeline = *worldProbeUpdatePipeline,
      .resolvePipeline = resolvePipeline.get(),
      .bomBuffer = *bomBuffer,
      .axisBuffer = *axisBuffer,
      .romaBuffer = *romaBuffer,
      .surfaceRectBuffer = surfaceRectBuffer.get(),
      .surfaceAtlasBuffer = surfaceAtlasBuffer.get(),
      .paramsBuffer = *paramsBuffer,
      .prevProbeBuffer = *probeBuffers[prev],
      .currProbeBuffer = *probeBuffers[activeProbeSlot],
      .bomIncoming = rhi::ResourceState::ComputeShaderRead,
      .romaIncoming = romaInitialized ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .prevProbeIncoming = probeInitialized[prev] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .currProbeIncoming =
          probeInitialized[activeProbeSlot] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .rotatePush = RomaRotatePush{config.romaResolution,
                                   config.wordsPerColumn(),
                                   dirtyAxisMask,
                                   1U | (romaDirtyAabbActive ? 2U : 0U),
                                   {he[0], he[1], he[2], 0.0f},
                                   {romaDirtyMin[0], romaDirtyMin[1], romaDirtyMin[2], 0.0f},
                                   {romaDirtyMax[0], romaDirtyMax[1], romaDirtyMax[2], 0.0f}},
      .probeSlotCount = config.totalSlots(),
      .debugMode = debugMode,
      .readOnlyDebugFreeze = freezeActive,
      .screenProbeUpdatePipeline = bindScreenProbe ? screenProbeUpdatePipeline.get() : nullptr,
      .screenProbeFilterPipeline = bindScreenProbe ? screenProbeFilterPipeline.get() : nullptr,
      .screenParamsBuffer = bindScreenProbe ? screenParamsBuffer.get() : nullptr,
      .prevScreenProbeBuffer = bindScreenProbe ? screenProbeBuffers[prev].get() : nullptr,
      .currScreenProbeBuffer = bindScreenProbe ? screenProbeBuffers[curr].get() : nullptr,
      .filteredScreenProbeBuffer = bindScreenProbe ? filteredScreenProbeBuffer.get() : nullptr,
      .prevScreenIncoming =
          screenProbeInitialized[prev] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .currScreenIncoming =
          screenProbeInitialized[curr] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .filteredScreenIncoming =
          filteredScreenInitialized ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .screenTilesX = bindScreenProbe ? screenTilesX : 0U,
      .screenTilesY = bindScreenProbe ? screenTilesY : 0U,
      .useSurfaceCache = useSurfaceCache,
      .lightSurfacesPipeline = (useSurfaceCache && !freezeActive) ? lightSurfacesPipeline.get() : nullptr,
      .columnOffsetsBuffer = useSurfaceCache ? columnOffsetsBuffer.get() : nullptr,
      .surfaceStaticBuffer = useSurfaceCache ? surfaceStaticBuffer.get() : nullptr,
      .surfaceLitBuffer = useSurfaceCache ? surfaceLitBuffer.get() : nullptr,
      .fallbackBlackCube = useSurfaceCache ? fallbackBlackCube.get() : nullptr,
      .fallbackCubeSampler = useSurfaceCache ? fallbackCubeSampler.get() : nullptr,
      .surfaceLitIncoming = surfaceLitInitialized ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .surfaceRecordCount = (useSurfaceCache && !freezeActive) ? surfaceRecordCount : 0U,
      .nearUpload = freezeActive ? DeferredProbeWorldGiInput::NearUploadInput{} : pendingNearUpload,
  };
  if (farCascadeEnabled && !freezeActive) {
    const auto fhe = farConfig.effectiveHalfExtents();
    // Relight Far surface cache on boot/scroll and every 4 frames when staggered (2x faster than 8-frame probe cycle).
    const bool runFarLightThisFrame =
        farFrameIndex < 2U || farPendingCarryOverRefresh || farStaggeredStride <= 1U || ((farFrameIndex % 4U) == 0U);
    out.farCascade = DeferredProbeWorldGiInput::FarCascadeInput{
        .romaRotatePipeline = farDirtyAxisMask != 0U ? romaRotatePipeline.get() : nullptr,
        .bomBuffer = farBomBuffer.get(),
        .axisBuffer = farAxisBuffer.get(),
        .romaBuffer = farRomaBuffer.get(),
        .columnOffsetsBuffer = farColumnOffsetsBuffer.get(),
        .surfaceStaticBuffer = farSurfaceStaticBuffer.get(),
        .surfaceLitBuffer = farSurfaceLitBuffer.get(),
        .paramsBuffer = farParamsBuffer.get(),
        .bomIncoming = rhi::ResourceState::ComputeShaderRead,
        .romaIncoming = farRomaInitialized ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
        .surfaceLitIncoming =
            farSurfaceLitInitialized ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
        .rotatePush = RomaRotatePush{farConfig.romaResolution, farConfig.wordsPerColumn(), farDirtyAxisMask, 1U,
                                     {fhe[0], fhe[1], fhe[2], 0.0f}},
        .probeSlotCount = farConfig.totalSlots(),
        .surfaceRecordCount = runFarLightThisFrame ? farSurfaceRecordCount : 0U,
    };
  }
  if (surfelEnabled) {
    const bool warmup = surfelResetPending || frameIndex < 4U || surfelRelightBoostFrames > 0U;
    const std::uint32_t warmupCap = std::clamp(surfelWarmupUpdates, 64U, kSurfelMaxUpdates);
    const std::uint32_t maxUpdates =
        warmup ? warmupCap : std::min(std::max(surfelMaxUpdates, 64U), kSurfelMaxUpdates);
    const rhi::ResourceState surfelState =
        surfelInitialized ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined;
    out.surfel = DeferredProbeWorldGiInput::SurfelInput{
        .tileDepthPipeline = surfelTileDepthPipeline.get(),
        .maintainPipeline = surfelMaintainPipeline.get(),
        .tilePrefixPipeline = surfelTilePrefixPipeline.get(),
        .binScatterPipeline = surfelBinScatterPipeline.get(),
        .spawnPipeline = surfelSpawnPipeline.get(),
        .lightPipeline = surfelLightPipeline.get(),
        .spatialFilterPipeline = surfelSpatialFilterPipeline.get(),
        .paramsBuffer = surfelParamsBuffer.get(),
        .poolBuffer = surfelPoolBuffer.get(),
        .metaBuffer = surfelMetaBuffer.get(),
        .tileIndexBuffer = surfelTileIndexBuffer.get(),
        .tileScratchBuffer = surfelTileScratchBuffer.get(),
        .rawIrrBuffer = surfelRawIrrBuffer.get(),
        .dynamicBodiesBuffer = surfelDynamicBodiesBuffer.get(),
        .poolIncoming = surfelState,
        .metaIncoming = surfelState,
        .tileIndexIncoming = surfelState,
        .tileScratchIncoming = surfelState,
        .rawIrrIncoming = surfelState,
        .tilesX = screenTilesX,
        .tilesY = screenTilesY,
        .maxSurfels = surfelMaxCount,
        .maxUpdatesPerFrame = maxUpdates,
    };
  }
  return out;
}

void ProbeWorldGiResources::advanceFrame() noexcept {
  if (readOnlyDebugFreeze) return;  // Spec 0385 R7: keep converged ping-pong and frame state intact while frozen.
  pendingNearUpload = {};
  if (dirtyAxisMask != 0U) {
    romaInitialized = true;
    dirtyAxisMask = 0U;
  }
  romaDirtyAabbActive = false;
  if (useSurfaceCache) surfaceLitInitialized = true;
  probeInitialized[next] = true;
  pendingCarryOverRefresh = false;
  pendingScrollShift = {0, 0, 0};
  if (farCascadeEnabled) {
    if (farDirtyAxisMask != 0U) {
      farRomaInitialized = true;
      farDirtyAxisMask = 0U;
    }
    farSurfaceLitInitialized = true;
    farPendingCarryOverRefresh = false;
    farPendingScrollShift = {0, 0, 0};
    ++farFrameIndex;
  }
  if (screenProbeEnabled) {
    screenProbeInitialized[next] = true;
    filteredScreenInitialized = true;
  }
  if (surfelEnabled) {
    surfelInitialized = true;
    surfelResetPending = false;
  }
  if (surfelRelightBoostFrames > 0U) --surfelRelightBoostFrames;
  if (worldProbeFastFrames > 0U) --worldProbeFastFrames;
  dynamicLightingActive = false;
  next = 1U - next;
  ++frameIndex;
}

namespace {

[[nodiscard]] float decodeHalf16Bits(std::uint32_t h) noexcept {
  const std::uint32_t sign = (h & 0x8000U) << 16U;
  const std::uint32_t exp = (h >> 10U) & 0x1FU;
  const std::uint32_t mant = h & 0x03FFU;
  if (exp == 0U) {
    if (mant == 0U) return std::bit_cast<float>(sign);
    const float sub = static_cast<float>(mant) * 5.9604644775390625e-8f;
    return sign != 0U ? -sub : sub;
  }
  return std::bit_cast<float>(sign | ((exp + 112U) << 23U) | (mant << 13U));
}

[[nodiscard]] bool directionStepExceeded(const std::array<float, 3>& a, const std::array<float, 3>& b) noexcept {
  constexpr float kCos5Deg = 0.996194698f;
  const float lenSqA = a[0] * a[0] + a[1] * a[1] + a[2] * a[2];
  const float lenSqB = b[0] * b[0] + b[1] * b[1] + b[2] * b[2];
  if (lenSqA <= 1e-8f || lenSqB <= 1e-8f) return lenSqA != lenSqB;
  const float dot = (a[0] * b[0] + a[1] * b[1] + a[2] * b[2]) / std::sqrt(lenSqA * lenSqB);
  return dot < kCos5Deg;
}

[[nodiscard]] bool radianceStepExceeded(const std::array<float, 3>& cA, float iA,
                                        const std::array<float, 3>& cB, float iB) noexcept {
  const bool onA = iA > 1e-4f && (cA[0] > 1e-4f || cA[1] > 1e-4f || cA[2] > 1e-4f);
  const bool onB = iB > 1e-4f && (cB[0] > 1e-4f || cB[1] > 1e-4f || cB[2] > 1e-4f);
  if (onA != onB) return true;
  if (!onA) return false;
  float maxDiff = 0.0f;
  float maxMag = 1e-3f;
  for (std::size_t c = 0; c < 3; ++c) {
    const float eA = cA[c] * iA;
    const float eB = cB[c] * iB;
    maxDiff = std::max(maxDiff, std::fabs(eB - eA));
    maxMag = std::max(maxMag, std::max(std::fabs(eA), std::fabs(eB)));
  }
  return (maxDiff / maxMag) > 0.25f;
}

[[nodiscard]] bool spotConeStepExceeded(std::uint32_t packedA, std::uint32_t packedB) noexcept {
  constexpr float kRad5Deg = 0.0872664626f;
  const auto decodeCones = [](std::uint32_t p) -> std::pair<float, float> {
    const float cosOuter = std::clamp(decodeHalf16Bits(p & 0xFFFFU), -1.0f, 1.0f);
    const float invSpan = decodeHalf16Bits((p >> 16U) & 0xFFFFU);
    const float cosInner = invSpan > 1e-5f ? std::clamp(cosOuter + 1.0f / invSpan, -1.0f, 1.0f) : cosOuter;
    return {std::acos(cosOuter), std::acos(cosInner)};
  };
  const auto [outerA, innerA] = decodeCones(packedA);
  const auto [outerB, innerB] = decodeCones(packedB);
  return std::fabs(outerB - outerA) > kRad5Deg || std::fabs(innerB - innerA) > kRad5Deg;
}

}  // namespace

DiffuseGiLightingChange classifyDiffuseGiLightingChange(const DiffuseGiLightingSnapshot& prev,
                                                        const DiffuseGiLightingSnapshot& curr) noexcept {
  if (prev.hasSky != curr.hasSky || prev.environmentRevision != curr.environmentRevision ||
      prev.localShadowPointSlot != curr.localShadowPointSlot ||
      prev.directionalCount != curr.directionalCount || prev.localLightCount != curr.localLightCount ||
      prev.areaLightCount != curr.areaLightCount) {
    return DiffuseGiLightingChange::Step;
  }

  bool anyDiff = (prev.areaLightDigest != curr.areaLightDigest);
  if (curr.directionalCount > 0U) {
    if (prev.sunDirection != curr.sunDirection || prev.sunColor != curr.sunColor ||
        prev.sunIntensity != curr.sunIntensity) {
      anyDiff = true;
      if (directionStepExceeded(prev.sunDirection, curr.sunDirection) ||
          radianceStepExceeded(prev.sunColor, prev.sunIntensity, curr.sunColor, curr.sunIntensity)) {
        return DiffuseGiLightingChange::Step;
      }
    }
  }

  const std::uint32_t count = std::min<std::uint32_t>(curr.localLightCount, 64U);
  for (std::uint32_t i = 0; i < count; ++i) {
    const auto& a = prev.localLights[i];
    const auto& b = curr.localLights[i];
    if (a.position == b.position && a.range == b.range && a.color == b.color && a.intensity == b.intensity &&
        a.spotDirection == b.spotDirection && a.packedSpotCones == b.packedSpotCones) {
      continue;
    }
    anyDiff = true;
    if ((a.packedSpotCones == 0U) != (b.packedSpotCones == 0U)) return DiffuseGiLightingChange::Step;
    const float dx = b.position[0] - a.position[0];
    const float dy = b.position[1] - a.position[1];
    const float dz = b.position[2] - a.position[2];
    if (dx * dx + dy * dy + dz * dz > 0.25f) return DiffuseGiLightingChange::Step;
    if (std::fabs(b.range - a.range) / std::max(std::max(a.range, b.range), 0.1f) > 0.25f) {
      return DiffuseGiLightingChange::Step;
    }
    if (radianceStepExceeded(a.color, a.intensity, b.color, b.intensity)) return DiffuseGiLightingChange::Step;
    if (b.packedSpotCones != 0U) {
      if (directionStepExceeded(a.spotDirection, b.spotDirection) ||
          spotConeStepExceeded(a.packedSpotCones, b.packedSpotCones)) {
        return DiffuseGiLightingChange::Step;
      }
    }
  }

  return anyDiff ? DiffuseGiLightingChange::Continuous : DiffuseGiLightingChange::None;
}

}  // namespace atlantis::renderer
