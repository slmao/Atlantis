#include <atlantis/runtime/water_host.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/frustum_culling.h>
#include <atlantis/renderer/planar_reflection.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>
#include <numeric>

namespace atlantis::runtime {

namespace {

[[nodiscard]] std::vector<std::uint32_t> loadSpirvWords(const std::string& path) {
  if (path.empty()) return {};
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in) return {};
  const auto bytes = in.tellg();
  if (bytes <= 0 || (bytes % 4) != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4u);
  in.seekg(0, std::ios::beg);
  if (!in.read(reinterpret_cast<char*>(words.data()), bytes)) return {};
  return words;
}

[[nodiscard]] bool finite2(const std::array<float, 2>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]);
}

[[nodiscard]] bool finite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool nonNegFinite3(const std::array<float, 3>& v) noexcept {
  return finite3(v) && v[0] >= 0.0f && v[1] >= 0.0f && v[2] >= 0.0f;
}

[[nodiscard]] std::uint8_t quantizeUnit(float v) noexcept {
  const float c = std::clamp(v, 0.0f, 1.0f);
  return static_cast<std::uint8_t>(std::lround(c * 255.0f));
}

// Periodic integer-grid hash in [0, 1] for seamlessly tileable multi-octave ripple synthesis.
[[nodiscard]] float tileHash2D(int ix, int iy, int period, std::uint32_t seed) noexcept {
  const int wx = ((ix % period) + period) % period;
  const int wy = ((iy % period) + period) % period;
  std::uint32_t h = static_cast<std::uint32_t>(wx) * 374761393u + static_cast<std::uint32_t>(wy) * 668265263u + seed * 1442695041u;
  h = (h ^ (h >> 13u)) * 1274126177u;
  h ^= (h >> 16u);
  return static_cast<float>(h & 0x00FFFFFFu) * (1.0f / 16777215.0f);
}

[[nodiscard]] float tileValueNoise(float u, float v, int period, std::uint32_t seed) noexcept {
  const float fx = u * static_cast<float>(period);
  const float fy = v * static_cast<float>(period);
  const int ix = static_cast<int>(std::floor(fx));
  const int iy = static_cast<int>(std::floor(fy));
  const float tx = fx - static_cast<float>(ix);
  const float ty = fy - static_cast<float>(iy);
  // Quintic C2 smoothstep prevents directional grid creases when differentiated into normals.
  const float sx = tx * tx * tx * (tx * (tx * 6.0f - 15.0f) + 10.0f);
  const float sy = ty * ty * ty * (ty * (ty * 6.0f - 15.0f) + 10.0f);
  const float a = tileHash2D(ix, iy, period, seed);
  const float b = tileHash2D(ix + 1, iy, period, seed);
  const float c = tileHash2D(ix, iy + 1, period, seed);
  const float d = tileHash2D(ix + 1, iy + 1, period, seed);
  return (a + (b - a) * sx) + ((c + (d - c) * sx) - (a + (b - a) * sx)) * sy;
}

// Deterministic isotropic tileable 256x256 micro-ripple normal map via 5-octave periodic C2 fBM.
[[nodiscard]] std::vector<std::uint8_t> generateDefaultRippleNormalMap(std::uint32_t dim) {
  struct Octave {
    int period;
    float amp;
    std::uint32_t seed;
  };
  constexpr std::array<Octave, 5> kOctaves{{
      {4, 0.40f, 11u},
      {8, 0.27f, 29u},
      {16, 0.17f, 53u},
      {32, 0.10f, 97u},
      {64, 0.06f, 151u},
  }};

  std::vector<float> height(static_cast<std::size_t>(dim) * dim, 0.0f);
  const float invDim = 1.0f / static_cast<float>(dim);
  for (std::uint32_t y = 0u; y < dim; ++y) {
    const float v = (static_cast<float>(y) + 0.5f) * invDim;
    for (std::uint32_t x = 0u; x < dim; ++x) {
      const float u = (static_cast<float>(x) + 0.5f) * invDim;
      // Mild domain warp breaks axis-aligned value-noise contours while preserving exact [0, 1) periodicity.
      const float wu = u + (tileValueNoise(u, v, 4, 211u) - 0.5f) * 0.09f;
      const float wv = v + (tileValueNoise(u, v, 4, 307u) - 0.5f) * 0.09f;
      float h = 0.0f;
      for (const Octave& o : kOctaves) {
        h += (tileValueNoise(wu, wv, o.period, o.seed) - 0.5f) * o.amp;
      }
      height[static_cast<std::size_t>(y) * dim + x] = h;
    }
  }

  std::vector<std::uint8_t> pixels(static_cast<std::size_t>(dim) * dim * 4u);
  const float gradScale = static_cast<float>(dim) * 0.045f;
  for (std::uint32_t y = 0u; y < dim; ++y) {
    const std::uint32_t ym = (y + dim - 1u) % dim;
    const std::uint32_t yp = (y + 1u) % dim;
    for (std::uint32_t x = 0u; x < dim; ++x) {
      const std::uint32_t xm = (x + dim - 1u) % dim;
      const std::uint32_t xp = (x + 1u) % dim;
      const float dhdx = height[static_cast<std::size_t>(y) * dim + xp] - height[static_cast<std::size_t>(y) * dim + xm];
      const float dhdy = height[static_cast<std::size_t>(yp) * dim + x] - height[static_cast<std::size_t>(ym) * dim + x];
      const float sx = -dhdx * gradScale;
      const float sy = -dhdy * gradScale;
      const float invLen = 1.0f / std::sqrt(sx * sx + sy * sy + 1.0f);
      const std::size_t off = (static_cast<std::size_t>(y) * dim + x) * 4u;
      pixels[off + 0u] = quantizeUnit(sx * invLen * 0.5f + 0.5f);
      pixels[off + 1u] = quantizeUnit(sy * invLen * 0.5f + 0.5f);
      pixels[off + 2u] = quantizeUnit(invLen * 0.5f + 0.5f);
      pixels[off + 3u] = 255u;
    }
  }
  return pixels;
}

[[nodiscard]] std::uint32_t computeMipCount(std::uint32_t w, std::uint32_t h) noexcept {
  std::uint32_t mips = 1u;
  std::uint32_t d = std::max(w, h);
  while (d > 1u) {
    d >>= 1u;
    ++mips;
  }
  return mips;
}

// Downsamples RGBA8 linear texture by 2x (renormalizing XYZ when requested for tangent-space normal maps).
[[nodiscard]] std::vector<std::uint8_t> downsampleRgba8Box(std::span<const std::uint8_t> src, std::uint32_t srcW,
                                                           std::uint32_t srcH, std::uint32_t dstW, std::uint32_t dstH,
                                                           bool renormalizeNormals) {
  std::vector<std::uint8_t> dst(static_cast<std::size_t>(dstW) * dstH * 4u);
  for (std::uint32_t y = 0u; y < dstH; ++y) {
    const std::uint32_t sy0 = std::min(y * 2u, srcH - 1u);
    const std::uint32_t sy1 = std::min(sy0 + 1u, srcH - 1u);
    for (std::uint32_t x = 0u; x < dstW; ++x) {
      const std::uint32_t sx0 = std::min(x * 2u, srcW - 1u);
      const std::uint32_t sx1 = std::min(sx0 + 1u, srcW - 1u);
      const std::array<std::size_t, 4> offs{{
          (static_cast<std::size_t>(sy0) * srcW + sx0) * 4u,
          (static_cast<std::size_t>(sy0) * srcW + sx1) * 4u,
          (static_cast<std::size_t>(sy1) * srcW + sx0) * 4u,
          (static_cast<std::size_t>(sy1) * srcW + sx1) * 4u,
      }};
      std::array<float, 4> avg{0.0f, 0.0f, 0.0f, 0.0f};
      for (const std::size_t o : offs) {
        for (std::size_t c = 0u; c < 4u; ++c) avg[c] += static_cast<float>(src[o + c]) * (1.0f / 1020.0f);
      }
      const std::size_t dstOff = (static_cast<std::size_t>(y) * dstW + x) * 4u;
      if (renormalizeNormals) {
        const float nx = avg[0] * 2.0f - 1.0f;
        const float ny = avg[1] * 2.0f - 1.0f;
        const float nz = std::max(avg[2] * 2.0f - 1.0f, 0.05f);
        const float len = std::sqrt(nx * nx + ny * ny + nz * nz);
        const float inv = len > 1e-5f ? (1.0f / len) : 1.0f;
        dst[dstOff + 0u] = quantizeUnit(nx * inv * 0.5f + 0.5f);
        dst[dstOff + 1u] = quantizeUnit(ny * inv * 0.5f + 0.5f);
        dst[dstOff + 2u] = quantizeUnit(nz * inv * 0.5f + 0.5f);
        dst[dstOff + 3u] = quantizeUnit(avg[3]);
      } else {
        for (std::size_t c = 0u; c < 4u; ++c) dst[dstOff + c] = quantizeUnit(avg[c]);
      }
    }
  }
  return dst;
}

}  // namespace

void WaterHost::setShaderPaths(std::string waterVertexSpirvPath, std::string waterFragmentSpirvPath,
                               std::string copyVertexSpirvPath, std::string copyFragmentSpirvPath,
                               std::string waterGiFragmentSpirvPath) {
  waterVertexSpirvPath_ = std::move(waterVertexSpirvPath);
  waterFragmentSpirvPath_ = std::move(waterFragmentSpirvPath);
  waterGiFragmentSpirvPath_ = std::move(waterGiFragmentSpirvPath);
  copyVertexSpirvPath_ = std::move(copyVertexSpirvPath);
  copyFragmentSpirvPath_ = std::move(copyFragmentSpirvPath);
  initFailed_ = false;
}

std::optional<std::uint32_t> WaterHost::registerTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                             std::span<const std::uint8_t> rgbaPixels,
                                                             bool generateMips) {
  if (width == 0u || height == 0u || width > kMaxTextureDim || height > kMaxTextureDim) return std::nullopt;
  const std::size_t expectedBytes = static_cast<std::size_t>(width) * static_cast<std::size_t>(height) * 4u;
  if (rgbaPixels.size() != expectedBytes) return std::nullopt;

  for (std::uint32_t i = 0u; i < kMaxTextures; ++i) {
    TextureSlot& slot = textureSlots_[i];
    if (slot.occupied) continue;
    slot.occupied = true;
    slot.generateMips = generateMips;
    slot.width = width;
    slot.height = height;
    slot.pendingPixels.assign(rgbaPixels.begin(), rgbaPixels.end());
    slot.gpuTexture.reset();
    return encodeHandle(i, slot.generation);
  }
  return std::nullopt;
}

bool WaterHost::releaseTexture(std::uint32_t handle, atlantis::rhi::Device* device) {
  if (!isValidTextureHandle(handle)) return false;
  TextureSlot& slot = textureSlots_[handleIndex(handle)];
  if (slot.gpuTexture) {
    if (device != nullptr) {
      static_cast<void>(device->waitIdle());
      slot.gpuTexture.reset();
    } else {
      retiredTextures_.push_back(std::move(slot.gpuTexture));
    }
  }
  slot.occupied = false;
  slot.width = 0u;
  slot.height = 0u;
  slot.pendingPixels.clear();
  slot.generation = (slot.generation >= 0xFFEu) ? 1u : (slot.generation + 1u);
  return true;
}

bool WaterHost::isValidTextureHandle(std::uint32_t handle) const noexcept {
  if (handle == 0u) return false;
  const std::uint32_t idx = handleIndex(handle);
  const std::uint32_t gen = handleGeneration(handle);
  if (idx >= kMaxTextures || gen == 0u) return false;
  const TextureSlot& slot = textureSlots_[idx];
  return slot.occupied && slot.generation == gen;
}

std::uint32_t WaterHost::liveTextureCount() const noexcept {
  std::uint32_t count = 0u;
  for (const TextureSlot& slot : textureSlots_) {
    if (slot.occupied) ++count;
  }
  return count;
}

bool WaterHost::setWaterSurfaces(std::span<const WaterSurfaceCommand> commands) {
  if (commands.size() > kMaxWaterSurfaces) return false;
  for (const WaterSurfaceCommand& cmd : commands) {
    if (!finite3(cmd.position) || !finite3(cmd.eulerRadians) || !finite2(cmd.halfExtents)) return false;
    if (cmd.halfExtents[0] <= 0.0f || cmd.halfExtents[1] <= 0.0f) return false;
    if (!nonNegFinite3(cmd.shallowColor) || !nonNegFinite3(cmd.deepColor) || !nonNegFinite3(cmd.foamColor)) {
      return false;
    }
    if (!std::isfinite(cmd.shallowDepthMeters) || cmd.shallowDepthMeters < 0.0f) return false;
    if (!std::isfinite(cmd.maxOpacity) || cmd.maxOpacity < 0.0f || cmd.maxOpacity > 1.0f) return false;
    if (!std::isfinite(cmd.foamIntensity) || cmd.foamIntensity < 0.0f) return false;
    if (!std::isfinite(cmd.depthAbsorption) || cmd.depthAbsorption < 0.0f) return false;
    if (!std::isfinite(cmd.foamDepthMeters) || cmd.foamDepthMeters < 0.0f) return false;
    if (!std::isfinite(cmd.foamScale) || cmd.foamScale < 0.0f) return false;
    if (!std::isfinite(cmd.shoreWashSpeed)) return false;
    if (!std::isfinite(cmd.waveScale) || cmd.waveScale < 0.0f) return false;
    if (!std::isfinite(cmd.waveStrength) || cmd.waveStrength < 0.0f) return false;
    if (!std::isfinite(cmd.waveSpeed)) return false;
    if (!std::isfinite(cmd.vertexWaveAmplitude) || cmd.vertexWaveAmplitude < 0.0f) return false;
    if (!finite2(cmd.flowDirection)) return false;
    if (!std::isfinite(cmd.refractionStrength) || cmd.refractionStrength < 0.0f) return false;
    if (!std::isfinite(cmd.fresnelBias) || cmd.fresnelBias < 0.0f || cmd.fresnelBias > 1.0f) return false;
    if (!std::isfinite(cmd.roughness) || cmd.roughness < 0.0f || cmd.roughness > 1.0f) return false;
    if (!std::isfinite(cmd.sunSpecularStrength) || cmd.sunSpecularStrength < 0.0f) return false;
    if (!std::isfinite(cmd.timeSeconds)) return false;
    if (!std::isfinite(cmd.edgeFadeDepth) || cmd.edgeFadeDepth < 0.0f) return false;
    if (!std::isfinite(cmd.reflectionStrength) || cmd.reflectionStrength < 0.0f || cmd.reflectionStrength > 1.0f) {
      return false;
    }
    if (!std::isfinite(cmd.reflectionMaxDistance) || cmd.reflectionMaxDistance <= 0.0f) return false;
    if (!std::isfinite(cmd.reflectionThickness) || cmd.reflectionThickness <= 0.0f) return false;
    if (!std::isfinite(cmd.reflectionDistortion) || cmd.reflectionDistortion < 0.0f ||
        cmd.reflectionDistortion > 1.0f) {
      return false;
    }
    if (!std::isfinite(cmd.normalMapScale) || cmd.normalMapScale <= 0.0f) return false;
    if (!std::isfinite(cmd.normalMapStrength) || cmd.normalMapStrength < 0.0f || cmd.normalMapStrength > 2.0f) {
      return false;
    }
    if (!std::isfinite(cmd.normalDetailScale) || cmd.normalDetailScale <= 0.0f) return false;
    if (!std::isfinite(cmd.normalFlowSpeed)) return false;
    if (cmd.normalMapTextureHandle != 0u && !isValidTextureHandle(cmd.normalMapTextureHandle)) return false;
    if (cmd.flowMapTextureHandle != 0u && !isValidTextureHandle(cmd.flowMapTextureHandle)) return false;
    if (!std::isfinite(cmd.flowMapStrength) || cmd.flowMapStrength < 0.0f) return false;
    if (!std::isfinite(cmd.flowCycleSpeed) || cmd.flowCycleSpeed <= 0.0f) return false;
    if (!std::isfinite(cmd.flowFoamBoost) || cmd.flowFoamBoost < 0.0f) return false;
    if (!std::isfinite(cmd.planarReflectionStrength) || cmd.planarReflectionStrength < 0.0f ||
        cmd.planarReflectionStrength > 1.0f) {
      return false;
    }
    if (!std::isfinite(cmd.planarReflectionDistortion) || cmd.planarReflectionDistortion < 0.0f ||
        cmd.planarReflectionDistortion > 0.25f) {
      return false;
    }
    if (!std::isfinite(cmd.wetnessHeightMeters) || cmd.wetnessHeightMeters < 0.0f) return false;
    if (!std::isfinite(cmd.wetnessDarkening) || cmd.wetnessDarkening < 0.0f || cmd.wetnessDarkening > 0.85f) {
      return false;
    }
    if (!std::isfinite(cmd.wetnessRoughnessCap) || cmd.wetnessRoughnessCap < 0.04f || cmd.wetnessRoughnessCap > 1.0f) {
      return false;
    }
    if (!std::isfinite(cmd.causticsStrength) || cmd.causticsStrength < 0.0f) return false;
    if (!std::isfinite(cmd.causticsScale) || cmd.causticsScale <= 0.0f) return false;
  }
  commands_.assign(commands.begin(), commands.end());
  return true;
}

void WaterHost::clearWaterSurfaces() noexcept { commands_.clear(); }

void WaterHost::composeSurfaceTransform(const std::array<float, 3>& position,
                                        const std::array<float, 3>& eulerRadians,
                                        const std::array<float, 2>& halfExtents,
                                        std::array<float, 16>& outSurfaceToWorld) noexcept {
  const float cx = std::cos(eulerRadians[0]);
  const float sx = std::sin(eulerRadians[0]);
  const float cy = std::cos(eulerRadians[1]);
  const float sy = std::sin(eulerRadians[1]);
  const float cz = std::cos(eulerRadians[2]);
  const float sz = std::sin(eulerRadians[2]);

  const float r00 = cy * cz + sy * sx * sz;
  const float r10 = cx * sz;
  const float r20 = -sy * cz + cy * sx * sz;

  const float r01 = -cy * sz + sy * sx * cz;
  const float r11 = cx * cz;
  const float r21 = sy * sz + cy * sx * cz;

  const float r02 = sy * cx;
  const float r12 = -sx;
  const float r22 = cy * cx;

  const float sx2 = 2.0f * halfExtents[0];
  const float sz2 = 2.0f * halfExtents[1];

  outSurfaceToWorld = {
      r00 * sx2,   r10 * sx2,   r20 * sx2,   0.0f,
      r01,         r11,         r21,         0.0f,
      r02 * sz2,   r12 * sz2,   r22 * sz2,   0.0f,
      position[0], position[1], position[2], 1.0f,
  };
}

PreparedWaterCpuData WaterHost::buildPreparedBatches(
    const std::optional<std::array<float, 16>>& primaryFrustumClip, float rainRippleIntensity) const {
  PreparedWaterCpuData out;
  if (commands_.empty()) return out;

  std::vector<std::size_t> order(commands_.size());
  std::iota(order.begin(), order.end(), 0u);
  std::stable_sort(order.begin(), order.end(), [&](std::size_t a, std::size_t b) {
    return commands_[a].sortOrder < commands_[b].sortOrder;
  });

  out.records.reserve(order.size());
  for (const std::size_t idx : order) {
    const WaterSurfaceCommand& cmd = commands_[idx];
    std::array<float, 16> surfaceToWorld{};
    composeSurfaceTransform(cmd.position, cmd.eulerRadians, cmd.halfExtents, surfaceToWorld);
    if (primaryFrustumClip.has_value()) {
      const float padY = std::max(cmd.vertexWaveAmplitude, 0.05f);
      const atlantis::renderer::MeshLocalBounds localBounds{
          .minimum = {-0.5f, -padY, -0.5f},
          .maximum = {+0.5f, +padY, +0.5f},
      };
      if (!atlantis::renderer::overlapsViewFrustum(*primaryFrustumClip, surfaceToWorld, localBounds)) {
        continue;
      }
    }

    atlantis::renderer::WaterSurfaceGpuRecord rec{};
    rec.surfaceToWorld = surfaceToWorld;
    rec.shallowColorAndDepth = {cmd.shallowColor[0], cmd.shallowColor[1], cmd.shallowColor[2], cmd.shallowDepthMeters};
    rec.deepColorAndOpacity = {cmd.deepColor[0], cmd.deepColor[1], cmd.deepColor[2], cmd.maxOpacity};
    rec.foamColorAndIntensity = {cmd.foamColor[0], cmd.foamColor[1], cmd.foamColor[2], cmd.foamIntensity};
    rec.absorptionAndFoam = {cmd.depthAbsorption, cmd.foamDepthMeters, cmd.foamScale, cmd.shoreWashSpeed};
    rec.waveParams = {cmd.waveScale, cmd.waveStrength, cmd.waveSpeed, cmd.vertexWaveAmplitude};
    rec.flowAndOptics = {cmd.flowDirection[0], cmd.flowDirection[1], cmd.refractionStrength, cmd.fresnelBias};
    rec.lightingAndTime = {cmd.roughness, cmd.sunSpecularStrength, cmd.timeSeconds, cmd.edgeFadeDepth};
    rec.reflectionParams = {cmd.reflectionStrength, cmd.reflectionMaxDistance, cmd.reflectionThickness,
                            cmd.reflectionDistortion};
    rec.normalMapParams = {cmd.normalMapScale, cmd.normalMapStrength, cmd.normalDetailScale, cmd.normalFlowSpeed};
    rec.flowMapParams = {cmd.flowMapStrength, cmd.flowCycleSpeed, cmd.flowFoamBoost, cmd.causticsStrength};
    const float clampedRain = std::isfinite(rainRippleIntensity) ? std::clamp(rainRippleIntensity, 0.0f, 2.0f) : 0.0f;
    rec.planarAndCausticsParams = {cmd.planarReflectionStrength, cmd.planarReflectionDistortion, cmd.causticsScale,
                                   clampedRain};
    const auto recIndex = static_cast<std::uint32_t>(out.records.size());
    out.records.push_back(rec);

    if (!out.batches.empty() && out.batches.back().normalMapTextureHandle == cmd.normalMapTextureHandle &&
        out.batches.back().flowMapTextureHandle == cmd.flowMapTextureHandle) {
      ++out.batches.back().instanceCount;
    } else {
      out.batches.push_back(PreparedWaterBatchPlan{
          .firstInstance = recIndex,
          .instanceCount = 1u,
          .normalMapTextureHandle = cmd.normalMapTextureHandle,
          .flowMapTextureHandle = cmd.flowMapTextureHandle,
      });
    }
  }
  return out;
}

std::vector<atlantis::renderer::WaterSurfaceGpuRecord> WaterHost::buildPreparedRecords(
    const std::optional<std::array<float, 16>>& primaryFrustumClip, float rainRippleIntensity) const {
  return buildPreparedBatches(primaryFrustumClip, rainRippleIntensity).records;
}

std::optional<atlantis::renderer::WaterPlanarRequest> WaterHost::primaryPlanarRequest() const noexcept {
  const WaterSurfaceCommand* best = nullptr;
  for (const WaterSurfaceCommand& cmd : commands_) {
    if (cmd.planarReflectionStrength <= 0.0f) continue;
    if (std::abs(cmd.eulerRadians[0]) >= 0.05f || std::abs(cmd.eulerRadians[2]) >= 0.05f) continue;
    if (best == nullptr || cmd.sortOrder < best->sortOrder) best = &cmd;
  }
  if (best == nullptr) return std::nullopt;

  atlantis::renderer::WaterPlanarRequest req{};
  // CCW +Y-facing unit quad matching waterSurfaceGridVertices().
  req.surface.triangle = {{{-0.5f, 0.0f, -0.5f}, {-0.5f, 0.0f, 0.5f}, {0.5f, 0.0f, 0.5f}}};
  req.surface.minimum = {-0.5f, 0.0f, -0.5f};
  req.surface.maximum = {0.5f, 0.0f, 0.5f};
  composeSurfaceTransform(best->position, best->eulerRadians, best->halfExtents, req.surfaceToWorld);
  req.waterLevelY = best->position[1];
  return req;
}

atlantis::renderer::ViewWaterWetnessSettings WaterHost::primaryWetnessState() const noexcept {
  const WaterSurfaceCommand* best = nullptr;
  for (const WaterSurfaceCommand& cmd : commands_) {
    if (cmd.wetnessHeightMeters <= 0.0f) continue;
    if (best == nullptr || cmd.sortOrder < best->sortOrder) best = &cmd;
  }
  if (best == nullptr) return {};

  std::array<float, 16> m{};
  composeSurfaceTransform(best->position, best->eulerRadians, best->halfExtents, m);
  const float rx = std::abs(m[0]) * 0.5f + std::abs(m[8]) * 0.5f;
  const float rz = std::abs(m[2]) * 0.5f + std::abs(m[10]) * 0.5f;
  return atlantis::renderer::ViewWaterWetnessSettings{
      .waterLevelY = best->position[1],
      .heightMeters = best->wetnessHeightMeters,
      .darkening = best->wetnessDarkening,
      .roughnessCap = best->wetnessRoughnessCap,
      .minX = best->position[0] - rx,
      .minZ = best->position[2] - rz,
      .maxX = best->position[0] + rx,
      .maxZ = best->position[2] + rz,
  };
}

bool WaterHost::uploadLinearTexture(atlantis::rhi::Device& device, std::uint32_t width, std::uint32_t height,
                                    std::span<const std::uint8_t> rgbaPixels, bool generateMips,
                                    bool renormalizeNormals, const char* debugName,
                                    std::unique_ptr<atlantis::rhi::SampledTexture>& outTexture) {
  (void)debugName;  // ATL_DEBUG_NAME drops debugName when ATLANTIS_GPU_MARKERS=OFF (Android).
  const std::uint32_t mipCount = generateMips ? computeMipCount(width, height) : 1u;
  std::vector<std::vector<std::uint8_t>> mipData;
  mipData.reserve(mipCount);
  mipData.emplace_back(rgbaPixels.begin(), rgbaPixels.end());
  std::uint32_t mw = width;
  std::uint32_t mh = height;
  for (std::uint32_t level = 1u; level < mipCount; ++level) {
    const std::uint32_t nw = std::max(1u, mw >> 1u);
    const std::uint32_t nh = std::max(1u, mh >> 1u);
    mipData.push_back(downsampleRgba8Box(mipData.back(), mw, mh, nw, nh, renormalizeNormals));
    mw = nw;
    mh = nh;
  }

  std::size_t totalBytes = 0u;
  std::vector<atlantis::rhi::SampledTextureUploadRegion> regions;
  regions.reserve(mipCount);
  mw = width;
  mh = height;
  for (std::uint32_t level = 0u; level < mipCount; ++level) {
    regions.push_back(atlantis::rhi::SampledTextureUploadRegion{
        .bufferOffsetBytes = totalBytes,
        .mipLevel = level,
        .arrayLayer = 0u,
        .extent = {mw, mh},
    });
    totalBytes += mipData[level].size();
    mw = std::max(1u, mw >> 1u);
    mh = std::max(1u, mh >> 1u);
  }

  auto tex = device.createSampledTexture({
      .extent = {width, height},
      .format = atlantis::rhi::SampledTextureFormat::Rgba8Unorm,
      .mipLevelCount = mipCount,
      .debugName = ATL_DEBUG_NAME(debugName),
  });
  auto staging = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Staging,
      .sizeBytes = totalBytes,
      .debugName = ATL_DEBUG_NAME("water_tex_staging"),
  });
  auto uploadTarget = device.createOffscreenTarget({
      .extent = {1u, 1u},
      .debugName = ATL_DEBUG_NAME("water_tex_upload_target"),
  });
  auto cmd = device.createCommandList();
  if (tex.isErr() || staging.isErr() || uploadTarget.isErr() || cmd.isErr()) return false;

  auto* dst = static_cast<std::uint8_t*>(staging.value()->mappedData());
  for (std::uint32_t level = 0u; level < mipCount; ++level) {
    std::memcpy(dst + regions[level].bufferOffsetBytes, mipData[level].data(), mipData[level].size());
  }
  auto borrowedTarget = uploadTarget.value()->acquireTarget();
  if (borrowedTarget.isErr()) return false;

  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("water-tex-upload");
  const auto pass = builder.declarePass("water-tex-upload");
  builder.writes(pass, res, atlantis::rhi::ResourceState::TransferDestination);
  atlantis::rhi::Buffer& stagingRef = *staging.value();
  atlantis::rhi::SampledTexture& destRef = *tex.value();
  builder.setExecute(pass, [&stagingRef, &destRef, &regions](atlantis::rhi::CommandList& c) {
    c.copyBufferToTexture(stagingRef, destRef, regions);
  });
  auto compiled = builder.compile();
  if (compiled.isErr()) return false;
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .sampledTexture = &destRef,
                                    .finalState = atlantis::rhi::ResourceState::ShaderRead}},
                                  *cmd.value());
  if (device.submit(std::move(cmd.value()), *borrowedTarget.value()).isErr() || device.waitIdle().isErr()) {
    return false;
  }
  outTexture = std::move(tex.value());
  return true;
}

bool WaterHost::ensurePipelinePools(atlantis::rhi::Device& device, std::size_t batchCount) {
  const std::size_t target = std::max<std::size_t>(batchCount, 1u);
  while (waterPipelines_.size() < target) {
    auto pipe = device.createPipeline({
        .vertexShader = {waterVertexSpirv_.data(), waterVertexSpirv_.size()},
        .fragmentShader = {waterFragmentSpirv_.data(), waterFragmentSpirv_.size()},
        .vertexInputLayout = atlantis::renderer::waterSurfaceVertexInputLayout(),
        .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(atlantis::renderer::WaterSurfacePushConstants),
        .sampledTextureBindingCount = 6u,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .colorBlendMode = atlantis::rhi::ColorBlendMode::AlphaBlend,
        .cullMode = atlantis::rhi::CullMode::None,
        .hasVertexStorageBuffer = true,
        .fragmentStorageBufferCount = 1u,
        .debugName = ATL_DEBUG_NAME("pipeline:water_surface"),
    });
    if (pipe.isErr()) return false;
    waterPipelines_.push_back(std::move(pipe.value()));
  }
  if (!waterGiFragmentSpirv_.empty()) {
    while (waterGiPipelines_.size() < target) {
      auto giPipe = device.createPipeline({
          .vertexShader = {waterVertexSpirv_.data(), waterVertexSpirv_.size()},
          .fragmentShader = {waterGiFragmentSpirv_.data(), waterGiFragmentSpirv_.size()},
          .vertexInputLayout = atlantis::renderer::waterSurfaceVertexInputLayout(),
          .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
          .pushConstantSizeBytes = sizeof(atlantis::renderer::WaterSurfacePushConstants),
          .sampledTextureBindingCount = 6u,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = false,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .colorBlendMode = atlantis::rhi::ColorBlendMode::AlphaBlend,
          .cullMode = atlantis::rhi::CullMode::None,
          .hasVertexStorageBuffer = true,
          .fragmentStorageBufferCount = 3u,
          .debugName = ATL_DEBUG_NAME("pipeline:water_surface_gi"),
      });
      if (giPipe.isErr()) break;
      waterGiPipelines_.push_back(std::move(giPipe.value()));
    }
  }
  return true;
}

bool WaterHost::ensureBaseGpuResources(atlantis::rhi::Device& device) {
  if (!waterPipelines_.empty()) return true;

  waterVertexSpirv_ = loadSpirvWords(waterVertexSpirvPath_);
  waterFragmentSpirv_ = loadSpirvWords(waterFragmentSpirvPath_);
  waterGiFragmentSpirv_ = loadSpirvWords(waterGiFragmentSpirvPath_);
  const std::vector<std::uint32_t> copyVert = loadSpirvWords(copyVertexSpirvPath_);
  const std::vector<std::uint32_t> copyFrag = loadSpirvWords(copyFragmentSpirvPath_);
  if (waterVertexSpirv_.empty() || waterFragmentSpirv_.empty() || copyVert.empty() || copyFrag.empty()) {
    ATLANTIS_LOG_WARN("WaterHost: water_surface or copy SPIR-V missing; water surfaces disabled");
    initFailed_ = true;
    return false;
  }

  auto lin = device.createSampler({
      .filter = atlantis::rhi::Filter::Linear,
      .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
      .debugName = ATL_DEBUG_NAME("water_linear_sampler"),
  });
  auto repLin = device.createSampler({
      .filter = atlantis::rhi::Filter::Linear,
      .addressMode = atlantis::rhi::AddressMode::Repeat,
      .mipFilter = atlantis::rhi::MipFilter::Linear,
      .maxLod = 12.0f,
      .debugName = ATL_DEBUG_NAME("water_repeat_linear_sampler"),
  });
  auto near = device.createSampler({
      .filter = atlantis::rhi::Filter::Nearest,
      .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
      .debugName = ATL_DEBUG_NAME("water_nearest_sampler"),
  });
  if (lin.isErr() || repLin.isErr() || near.isErr()) {
    initFailed_ = true;
    return false;
  }

  const std::vector<float> gridVerts = atlantis::renderer::waterSurfaceGridVertices();
  const std::vector<std::uint16_t> gridIndices = atlantis::renderer::waterSurfaceGridIndices();
  auto vb = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Vertex,
      .sizeBytes = gridVerts.size() * sizeof(float),
      .debugName = ATL_DEBUG_NAME("water_grid_vb"),
  });
  auto ib = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Index,
      .sizeBytes = gridIndices.size() * sizeof(std::uint16_t),
      .indexType = atlantis::rhi::IndexType::Uint16,
      .debugName = ATL_DEBUG_NAME("water_grid_ib"),
  });
  auto ssbo = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Storage,
      .sizeBytes = static_cast<std::size_t>(kMaxWaterSurfaces) * sizeof(atlantis::renderer::WaterSurfaceGpuRecord),
      .debugName = ATL_DEBUG_NAME("water_surface_instances"),
  });
  if (vb.isErr() || ib.isErr() || ssbo.isErr()) {
    initFailed_ = true;
    return false;
  }
  std::memcpy(vb.value()->mappedData(), gridVerts.data(), gridVerts.size() * sizeof(float));
  std::memcpy(ib.value()->mappedData(), gridIndices.data(), gridIndices.size() * sizeof(std::uint16_t));

  const atlantis::rhi::VertexInputLayout fullscreenLayout{
      sizeof(float) * 2u, {{0u, 0u, atlantis::rhi::VertexAttributeFormat::Float2}}};
  const std::array<atlantis::rhi::SpecializationConstant, 1> exactLoadSpec{
      atlantis::rhi::SpecializationConstant{.constantId = 0u, .value = 1u}};

  auto copyPipe = device.createPipeline({
      .vertexShader = {copyVert.data(), copyVert.size()},
      .fragmentShader = {copyFrag.data(), copyFrag.size()},
      .vertexInputLayout = fullscreenLayout,
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 1u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .fragmentSpecializationConstants = exactLoadSpec,
      .debugName = ATL_DEBUG_NAME("pipeline:water_surface_copy"),
  });
  auto blendCopyPipe = device.createPipeline({
      .vertexShader = {copyVert.data(), copyVert.size()},
      .fragmentShader = {copyFrag.data(), copyFrag.size()},
      .vertexInputLayout = fullscreenLayout,
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 1u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = true,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .fragmentSpecializationConstants = exactLoadSpec,
      .debugName = ATL_DEBUG_NAME("pipeline:water_surface_blend_copy"),
  });
  if (copyPipe.isErr() || blendCopyPipe.isErr()) {
    initFailed_ = true;
    return false;
  }

  auto fallbackCube = device.createSampledTexture({
      .extent = {1u, 1u},
      .format = atlantis::rhi::SampledTextureFormat::Rgba8Unorm,
      .dimension = atlantis::rhi::SampledTextureDimension::TextureCube,
      .mipLevelCount = 1u,
      .debugName = ATL_DEBUG_NAME("water_fallback_env_cube"),
  });
  constexpr std::size_t kFallbackCubeBytes = 6u * 4u;
  auto cubeStaging = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Staging,
      .sizeBytes = kFallbackCubeBytes,
      .debugName = ATL_DEBUG_NAME("water_fallback_env_cube_staging"),
  });
  auto uploadTarget = device.createOffscreenTarget({
      .extent = {1u, 1u},
      .debugName = ATL_DEBUG_NAME("water_fallback_cube_upload_target"),
  });
  auto uploadCmd = device.createCommandList();
  if (fallbackCube.isErr() || cubeStaging.isErr() || uploadTarget.isErr() || uploadCmd.isErr()) {
    initFailed_ = true;
    return false;
  }
  std::memset(cubeStaging.value()->mappedData(), 0, kFallbackCubeBytes);
  auto borrowedUploadTarget = uploadTarget.value()->acquireTarget();
  if (borrowedUploadTarget.isErr()) {
    initFailed_ = true;
    return false;
  }
  std::array<atlantis::rhi::SampledTextureUploadRegion, 6> cubeRegions{};
  for (std::uint32_t face = 0u; face < 6u; ++face) {
    cubeRegions[face] = atlantis::rhi::SampledTextureUploadRegion{
        .bufferOffsetBytes = static_cast<std::size_t>(face) * 4u,
        .mipLevel = 0u,
        .arrayLayer = face,
        .extent = {1u, 1u},
    };
  }
  atlantis::render_graph::RenderGraphBuilder cubeBuilder;
  const auto cubeRes = cubeBuilder.declareResource("water-fallback-cube-upload");
  const auto cubePass = cubeBuilder.declarePass("water-fallback-cube-upload");
  cubeBuilder.writes(cubePass, cubeRes, atlantis::rhi::ResourceState::TransferDestination);
  atlantis::rhi::Buffer& cubeStagingRef = *cubeStaging.value();
  atlantis::rhi::SampledTexture& cubeDestRef = *fallbackCube.value();
  cubeBuilder.setExecute(cubePass, [&cubeStagingRef, &cubeDestRef, cubeRegions](atlantis::rhi::CommandList& cmd) {
    cmd.copyBufferToTexture(cubeStagingRef, cubeDestRef, cubeRegions);
  });
  auto cubeCompiled = cubeBuilder.compile();
  if (cubeCompiled.isErr()) {
    initFailed_ = true;
    return false;
  }
  atlantis::render_graph::execute(cubeCompiled.value(),
                                  {{.resource = cubeCompiled.value().resourceAt(0),
                                    .sampledTexture = &cubeDestRef,
                                    .finalState = atlantis::rhi::ResourceState::ShaderRead}},
                                  *uploadCmd.value());
  if (device.submit(std::move(uploadCmd.value()), *borrowedUploadTarget.value()).isErr() || device.waitIdle().isErr()) {
    initFailed_ = true;
    return false;
  }

  const std::vector<std::uint8_t> ripplePixels = generateDefaultRippleNormalMap(256u);
  const std::array<std::uint8_t, 4> neutralFlow{128u, 128u, 0u, 255u};
  std::unique_ptr<atlantis::rhi::SampledTexture> defaultNormal;
  std::unique_ptr<atlantis::rhi::SampledTexture> defaultFlow;
  if (!uploadLinearTexture(device, 256u, 256u, ripplePixels, true, true, "water_default_ripple_normal", defaultNormal) ||
      !uploadLinearTexture(device, 1u, 1u, neutralFlow, false, false, "water_default_flow", defaultFlow)) {
    initFailed_ = true;
    return false;
  }

  if (!ensurePipelinePools(device, 1u)) {
    initFailed_ = true;
    return false;
  }

  linearSampler_ = std::move(lin.value());
  repeatLinearSampler_ = std::move(repLin.value());
  nearestSampler_ = std::move(near.value());
  fallbackEnvironmentCube_ = std::move(fallbackCube.value());
  defaultNormalMap_ = std::move(defaultNormal);
  defaultFlowMap_ = std::move(defaultFlow);
  gridVertexBuffer_ = std::move(vb.value());
  gridIndexBuffer_ = std::move(ib.value());
  instanceBuffer_ = std::move(ssbo.value());
  copyPipeline_ = std::move(copyPipe.value());
  blendCopyPipeline_ = std::move(blendCopyPipe.value());
  return true;
}

bool WaterHost::ensureTargets(atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent,
                              bool needBlendContinuation) {
  const bool extentChanged = targetExtent_.width != extent.width || targetExtent_.height != extent.height;
  if (extentChanged) {
    if (waterHdrTarget_ || blendContinuationTarget_) {
      static_cast<void>(device.waitIdle());
      waterHdrTarget_.reset();
      blendContinuationTarget_.reset();
    }
    targetExtent_ = extent;
  }
  if (!waterHdrTarget_) {
    auto hdr = device.createHdrColorTarget({
        .extent = extent,
        .format = atlantis::rhi::HdrFormat::Rgba16Float,
        .debugName = ATL_DEBUG_NAME("water_surface_hdr"),
    });
    if (hdr.isErr()) return false;
    waterHdrTarget_ = std::move(hdr.value());
  }
  if (needBlendContinuation && !blendContinuationTarget_) {
    auto cont = device.createHdrColorTarget({
        .extent = extent,
        .format = atlantis::rhi::HdrFormat::Rgba16Float,
        .debugName = ATL_DEBUG_NAME("water_surface_blend_hdr"),
    });
    if (cont.isErr()) return false;
    blendContinuationTarget_ = std::move(cont.value());
  }
  return true;
}

std::optional<atlantis::renderer::WaterSurfacesInput> WaterHost::prepareForFrame(
    atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, const std::array<float, 16>& cameraView,
    const std::array<float, 16>& cameraProjection, const std::optional<std::array<float, 16>>& primaryFrustumClip,
    bool needBlendContinuation, atlantis::rhi::HdrColorTarget* externalTransientHdr,
    const std::array<float, 4>& planarScreenToUv, float rainRippleIntensity) {
  if (!retiredTextures_.empty()) {
    static_cast<void>(device.waitIdle());
    retiredTextures_.clear();
  }
  if (commands_.empty() || initFailed_ || extent.width == 0u || extent.height == 0u) return std::nullopt;

  const PreparedWaterCpuData cpu = buildPreparedBatches(primaryFrustumClip, rainRippleIntensity);
  if (cpu.records.empty()) return std::nullopt;

  if (!ensureBaseGpuResources(device)) return std::nullopt;
  if (!ensurePipelinePools(device, cpu.batches.size())) return std::nullopt;
  if (externalTransientHdr == nullptr && !ensureTargets(device, extent, needBlendContinuation)) return std::nullopt;

  // Upload any lazily registered linear RGBA8 textures referenced by active batches.
  for (const PreparedWaterBatchPlan& plan : cpu.batches) {
    for (const std::uint32_t handle : {plan.normalMapTextureHandle, plan.flowMapTextureHandle}) {
      if (handle == 0u || !isValidTextureHandle(handle)) continue;
      TextureSlot& slot = textureSlots_[handleIndex(handle)];
      if (!slot.gpuTexture && !slot.pendingPixels.empty()) {
        const bool isNormal = (handle == plan.normalMapTextureHandle);
        if (!uploadLinearTexture(device, slot.width, slot.height, slot.pendingPixels, slot.generateMips, isNormal,
                                 "water_user_texture", slot.gpuTexture)) {
          return std::nullopt;
        }
        slot.pendingPixels.clear();
      }
    }
  }

  std::memcpy(instanceBuffer_->mappedData(), cpu.records.data(),
              cpu.records.size() * sizeof(atlantis::renderer::WaterSurfaceGpuRecord));

  scratchBatches_.clear();
  scratchBatches_.reserve(cpu.batches.size());
  for (std::size_t i = 0u; i < cpu.batches.size(); ++i) {
    const PreparedWaterBatchPlan& plan = cpu.batches[i];
    const atlantis::rhi::SampledTexture* normalTex = defaultNormalMap_.get();
    if (plan.normalMapTextureHandle != 0u && isValidTextureHandle(plan.normalMapTextureHandle)) {
      if (const auto& t = textureSlots_[handleIndex(plan.normalMapTextureHandle)].gpuTexture) normalTex = t.get();
    }
    const atlantis::rhi::SampledTexture* flowTex = defaultFlowMap_.get();
    if (plan.flowMapTextureHandle != 0u && isValidTextureHandle(plan.flowMapTextureHandle)) {
      if (const auto& t = textureSlots_[handleIndex(plan.flowMapTextureHandle)].gpuTexture) flowTex = t.get();
    }
    scratchBatches_.push_back(atlantis::renderer::WaterSurfaceBatch{
        .firstInstance = plan.firstInstance,
        .instanceCount = plan.instanceCount,
        .pipeline = waterPipelines_[i].get(),
        .giPipeline = i < waterGiPipelines_.size() ? waterGiPipelines_[i].get() : nullptr,
        .normalMap = normalTex,
        .flowMap = flowTex,
    });
  }

  atlantis::renderer::WaterSurfacePushConstants push{};
  push.inverseRelativeProjection = atlantis::renderer::inverseRelativeProjection(cameraView, cameraProjection);
  push.inverseExtent = {1.0f / static_cast<float>(extent.width), 1.0f / static_cast<float>(extent.height)};
  push.firstInstance = 0u;
  push.flags = 0u;
  push.planarScreenToUv = planarScreenToUv;

  atlantis::rhi::HdrColorTarget* hdrPtr = externalTransientHdr != nullptr ? externalTransientHdr : waterHdrTarget_.get();
  atlantis::rhi::HdrColorTarget* contPtr =
      needBlendContinuation ? (externalTransientHdr != nullptr ? externalTransientHdr : blendContinuationTarget_.get())
                            : nullptr;
  return atlantis::renderer::WaterSurfacesInput{
      .hdrTarget = *hdrPtr,
      .blendContinuation = contPtr,
      .copyPipeline = *copyPipeline_,
      .blendCopyPipeline = needBlendContinuation ? blendCopyPipeline_.get() : nullptr,
      .waterPipeline = *waterPipelines_[0],
      .linearSampler = *linearSampler_,
      .depthSampler = *nearestSampler_,
      .gridVertexBuffer = *gridVertexBuffer_,
      .gridIndexBuffer = *gridIndexBuffer_,
      .instanceStorageBuffer = *instanceBuffer_,
      .fallbackEnvironmentCube = fallbackEnvironmentCube_.get(),
      .fallbackEnvironmentSampler = linearSampler_.get(),
      .pushConstants = push,
      .instanceCount = static_cast<std::uint32_t>(cpu.records.size()),
      .waterGiPipeline = waterGiPipelines_.empty() ? nullptr : waterGiPipelines_[0].get(),
      .repeatLinearSampler = repeatLinearSampler_.get(),
      .defaultNormalMap = defaultNormalMap_.get(),
      .defaultFlowMap = defaultFlowMap_.get(),
      .fallbackPlanarTexture = defaultFlowMap_.get(),
      .batches = scratchBatches_,
  };
}

void WaterHost::releaseGpuResources(atlantis::rhi::Device* device) noexcept {
  if (device != nullptr) static_cast<void>(device->waitIdle());
  blendContinuationTarget_.reset();
  waterHdrTarget_.reset();
  waterGiPipelines_.clear();
  waterPipelines_.clear();
  blendCopyPipeline_.reset();
  copyPipeline_.reset();
  instanceBuffer_.reset();
  gridIndexBuffer_.reset();
  gridVertexBuffer_.reset();
  retiredTextures_.clear();
  for (TextureSlot& slot : textureSlots_) {
    slot.gpuTexture.reset();
  }
  defaultFlowMap_.reset();
  defaultNormalMap_.reset();
  fallbackEnvironmentCube_.reset();
  nearestSampler_.reset();
  repeatLinearSampler_.reset();
  linearSampler_.reset();
  targetExtent_ = {};
  initFailed_ = false;
}

}  // namespace atlantis::runtime
