#include <atlantis/runtime/vfx_evaluator.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>

namespace atlantis::runtime {
namespace {

constexpr float kTwoPi = 6.28318530718f;
constexpr std::uint64_t kFixedRateScale = 1000000ULL;
constexpr std::uint64_t kNsPerSecond = 1000000000ULL;
constexpr std::uint32_t kRibbonMaxSampleIntervalTicks = 2U;

[[nodiscard]] float clamp01(float v) noexcept {
  return v < 0.0f ? 0.0f : (v > 1.0f ? 1.0f : v);
}

[[nodiscard]] float lerpFloat(float a, float b, float t) noexcept {
  return a + (b - a) * t;
}

[[nodiscard]] float distance3(const std::array<float, 3>& a, const std::array<float, 3>& b) noexcept {
  const float dx = a[0] - b[0];
  const float dy = a[1] - b[1];
  const float dz = a[2] - b[2];
  return std::sqrt(dx * dx + dy * dy + dz * dz);
}

[[nodiscard]] std::array<float, 3> normalizeOrUp(const std::array<float, 3>& v) noexcept {
  const float lenSq = v[0] * v[0] + v[1] * v[1] + v[2] * v[2];
  if (!std::isfinite(lenSq) || lenSq <= 1e-8f) return {0.0f, 1.0f, 0.0f};
  const float inv = 1.0f / std::sqrt(lenSq);
  return {v[0] * inv, v[1] * inv, v[2] * inv};
}

void buildBasis(const std::array<float, 3>& upIn, std::array<float, 3>& rightOut, std::array<float, 3>& upOut,
                std::array<float, 3>& forwardOut) noexcept {
  upOut = normalizeOrUp(upIn);
  if (upOut[1] > 0.9999f) {
    rightOut = {1.0f, 0.0f, 0.0f};
    upOut = {0.0f, 1.0f, 0.0f};
    forwardOut = {0.0f, 0.0f, 1.0f};
    return;
  }
  const std::array<float, 3> ref = (std::fabs(upOut[1]) < 0.99f) ? std::array<float, 3>{0.0f, 1.0f, 0.0f}
                                                                  : std::array<float, 3>{1.0f, 0.0f, 0.0f};
  rightOut = {
      ref[1] * upOut[2] - ref[2] * upOut[1],
      ref[2] * upOut[0] - ref[0] * upOut[2],
      ref[0] * upOut[1] - ref[1] * upOut[0],
  };
  const float rLen = std::sqrt(rightOut[0] * rightOut[0] + rightOut[1] * rightOut[1] + rightOut[2] * rightOut[2]);
  if (rLen > 1e-6f) {
    rightOut[0] /= rLen;
    rightOut[1] /= rLen;
    rightOut[2] /= rLen;
  } else {
    rightOut = {1.0f, 0.0f, 0.0f};
  }
  forwardOut = {
      upOut[1] * rightOut[2] - upOut[2] * rightOut[1],
      upOut[2] * rightOut[0] - upOut[0] * rightOut[2],
      upOut[0] * rightOut[1] - upOut[1] * rightOut[0],
  };
}

[[nodiscard]] std::array<float, 3> transformVector(const std::array<float, 3>& local,
                                                   const std::array<float, 3>& right,
                                                   const std::array<float, 3>& up,
                                                   const std::array<float, 3>& forward, float scale) noexcept {
  return {
      (right[0] * local[0] + up[0] * local[1] + forward[0] * local[2]) * scale,
      (right[1] * local[0] + up[1] * local[1] + forward[1] * local[2]) * scale,
      (right[2] * local[0] + up[2] * local[1] + forward[2] * local[2]) * scale,
  };
}

[[nodiscard]] float sampleScalarLut(const std::array<float, asset_system::kVfxCurveSampleCount>& lut,
                                    float u) noexcept {
  const float clamped = clamp01(u);
  const float scaled = clamped * static_cast<float>(asset_system::kVfxCurveSampleCount - 1U);
  const std::size_t idx0 = static_cast<std::size_t>(scaled);
  const std::size_t idx1 = std::min(idx0 + 1U, asset_system::kVfxCurveSampleCount - 1U);
  const float frac = scaled - static_cast<float>(idx0);
  return lerpFloat(lut[idx0], lut[idx1], frac);
}

[[nodiscard]] std::array<float, 4> sampleColorLut(const std::array<float, asset_system::kVfxCurveSampleCount * 4U>& lut,
                                                  float u) noexcept {
  const float clamped = clamp01(u);
  const float scaled = clamped * static_cast<float>(asset_system::kVfxCurveSampleCount - 1U);
  const std::size_t idx0 = static_cast<std::size_t>(scaled);
  const std::size_t idx1 = std::min(idx0 + 1U, asset_system::kVfxCurveSampleCount - 1U);
  const float frac = scaled - static_cast<float>(idx0);
  return {
      lerpFloat(lut[idx0 * 4U + 0U], lut[idx1 * 4U + 0U], frac),
      lerpFloat(lut[idx0 * 4U + 1U], lut[idx1 * 4U + 1U], frac),
      lerpFloat(lut[idx0 * 4U + 2U], lut[idx1 * 4U + 2U], frac),
      lerpFloat(lut[idx0 * 4U + 3U], lut[idx1 * 4U + 3U], frac),
  };
}

[[nodiscard]] std::array<float, 4> quatFromAxisAngle(const std::array<float, 3>& axis, float angleRad) noexcept {
  const float half = 0.5f * angleRad;
  const float s = std::sin(half);
  const float c = std::cos(half);
  return {axis[0] * s, axis[1] * s, axis[2] * s, c};
}

[[nodiscard]] float latticeHash3D(std::int32_t ix, std::int32_t iy, std::int32_t iz, std::uint32_t ch) noexcept {
  const std::uint32_t h = vfxHash32((static_cast<std::uint32_t>(ix) * 374761393U) ^
                                    (static_cast<std::uint32_t>(iy) * 668265263U) ^
                                    (static_cast<std::uint32_t>(iz) * 2147483647U) ^
                                    (ch * 1597334677U));
  return static_cast<float>(h & 0x00FFFFFFU) / 16777216.0f * 2.0f - 1.0f;
}

[[nodiscard]] float valueNoise3D(float x, float y, float z, std::uint32_t ch) noexcept {
  const float fxFloor = std::floor(x);
  const float fyFloor = std::floor(y);
  const float fzFloor = std::floor(z);
  const auto ix = static_cast<std::int32_t>(fxFloor);
  const auto iy = static_cast<std::int32_t>(fyFloor);
  const auto iz = static_cast<std::int32_t>(fzFloor);
  const float fx = x - fxFloor;
  const float fy = y - fyFloor;
  const float fz = z - fzFloor;
  const float ux = fx * fx * (3.0f - 2.0f * fx);
  const float uy = fy * fy * (3.0f - 2.0f * fy);
  const float uz = fz * fz * (3.0f - 2.0f * fz);

  const float c000 = latticeHash3D(ix, iy, iz, ch);
  const float c100 = latticeHash3D(ix + 1, iy, iz, ch);
  const float c010 = latticeHash3D(ix, iy + 1, iz, ch);
  const float c110 = latticeHash3D(ix + 1, iy + 1, iz, ch);
  const float c001 = latticeHash3D(ix, iy, iz + 1, ch);
  const float c101 = latticeHash3D(ix + 1, iy, iz + 1, ch);
  const float c011 = latticeHash3D(ix, iy + 1, iz + 1, ch);
  const float c111 = latticeHash3D(ix + 1, iy + 1, iz + 1, ch);

  const float x00 = lerpFloat(c000, c100, ux);
  const float x10 = lerpFloat(c010, c110, ux);
  const float x01 = lerpFloat(c001, c101, ux);
  const float x11 = lerpFloat(c011, c111, ux);
  const float y0 = lerpFloat(x00, x10, uy);
  const float y1 = lerpFloat(x01, x11, uy);
  return lerpFloat(y0, y1, uz);
}

[[nodiscard]] float potentialComponent(float x, float y, float z, std::uint32_t ch) noexcept {
  if (ch == 0U) return valueNoise3D(x, y, z, 0U);
  if (ch == 1U) return valueNoise3D(x + 31.7f, y - 17.3f, z + 11.1f, 1U);
  return valueNoise3D(x - 19.4f, y + 43.2f, z - 29.8f, 2U);
}

}  // namespace

std::uint32_t vfxHash32(std::uint32_t x) noexcept {
  x ^= x >> 16U;
  x *= 0x7FEB352DU;
  x ^= x >> 15U;
  x *= 0x846CA68BU;
  x ^= x >> 16U;
  return x;
}

float vfxRandom01(std::uint32_t instanceSeed, std::uint32_t emitterHash, std::uint32_t birthSeq,
                  std::uint32_t moduleTag, std::uint32_t channel) noexcept {
  const std::uint32_t s = instanceSeed ^ (emitterHash * 219833771U) ^ (birthSeq * 197782961U) ^
                          (moduleTag * 2654435761U) ^ (channel * 374761393U);
  return static_cast<float>(vfxHash32(s) & 0x00FFFFFFU) / 16777216.0f;
}

std::array<float, 3> vfxCurlNoise3D(const std::array<float, 3>& position, float frequency,
                                    float scrollTime) noexcept {
  constexpr float kEps = 0.05f;
  constexpr float kInv2Eps = 10.0f;
  const float x = position[0] * frequency;
  const float y = position[1] * frequency + scrollTime;
  const float z = position[2] * frequency;

  const float dPz_dy = (potentialComponent(x, y + kEps, z, 2U) - potentialComponent(x, y - kEps, z, 2U)) * kInv2Eps;
  const float dPy_dz = (potentialComponent(x, y, z + kEps, 1U) - potentialComponent(x, y, z - kEps, 1U)) * kInv2Eps;
  const float dPx_dz = (potentialComponent(x, y, z + kEps, 0U) - potentialComponent(x, y, z - kEps, 0U)) * kInv2Eps;
  const float dPz_dx = (potentialComponent(x + kEps, y, z, 2U) - potentialComponent(x - kEps, y, z, 2U)) * kInv2Eps;
  const float dPy_dx = (potentialComponent(x + kEps, y, z, 1U) - potentialComponent(x - kEps, y, z, 1U)) * kInv2Eps;
  const float dPx_dy = (potentialComponent(x, y + kEps, z, 0U) - potentialComponent(x, y - kEps, z, 0U)) * kInv2Eps;

  return {dPz_dy - dPy_dz, dPx_dz - dPz_dx, dPy_dx - dPx_dy};
}

VfxEvaluator::VfxEvaluator(std::uint32_t maxWorldParticles)
    : maxWorldParticles_(std::max<std::uint32_t>(1U, maxWorldParticles)) {}

void VfxEvaluator::setMaxWorldParticles(std::uint32_t limit) noexcept {
  maxWorldParticles_ = std::max<std::uint32_t>(1U, limit);
}

void VfxEvaluator::setSceneGeneration(std::uint64_t sceneGeneration) noexcept {
  sceneGeneration_ = sceneGeneration == 0U ? 1U : sceneGeneration;
  clearAll();
}

void VfxEvaluator::clearAll() noexcept {
  for (auto& slot : slots_) {
    if (slot.occupied) {
      slot.occupied = false;
      slot.program = nullptr;
      slot.emitters.clear();
      slot.slotGeneration = slot.slotGeneration == 0xFFFFU ? 1U : static_cast<std::uint16_t>(slot.slotGeneration + 1U);
    }
  }
  activeInstanceCount_ = 0U;
  rationalAccumulator_ = 0U;
  snapshot_.activeInstances = 0U;
  snapshot_.activeEmitters = 0U;
  snapshot_.liveParticles = 0U;
  snapshot_.cpuLiveParticles = 0U;
  snapshot_.gpuEstimatedLiveParticles = 0U;
  snapshot_.liveRibbonPoints = 0U;
  snapshot_.hasSoftVfx = false;
  snapshot_.hasGpuComputeVfx = false;
  snapshot_.worldBoundsMin = {0.0f, 0.0f, 0.0f};
  snapshot_.worldBoundsMax = {0.0f, 0.0f, 0.0f};
  snapshot_.particles.clear();
  snapshot_.ribbons.clear();
  snapshot_.gpuEmitters.clear();
}

std::uint64_t VfxEvaluator::encodeHandle(std::uint64_t sceneGen, std::uint16_t slotIndex,
                                         std::uint16_t slotGen) noexcept {
  const std::uint64_t sg = (sceneGen & 0xFFFFFFFFULL) == 0ULL ? 1ULL : (sceneGen & 0xFFFFFFFFULL);
  return (sg << 32U) | (static_cast<std::uint64_t>(slotGen) << 16U) | static_cast<std::uint64_t>(slotIndex);
}

VfxEvaluator::InstanceSlot* VfxEvaluator::resolveHandle(std::uint64_t handle) noexcept {
  if (handle == 0U) return nullptr;
  const std::uint64_t sg = handle >> 32U;
  const std::uint64_t currentSg = (sceneGeneration_ & 0xFFFFFFFFULL) == 0ULL ? 1ULL : (sceneGeneration_ & 0xFFFFFFFFULL);
  if (sg != currentSg) return nullptr;
  const std::uint16_t slotIndex = static_cast<std::uint16_t>(handle & 0xFFFFU);
  const std::uint16_t slotGen = static_cast<std::uint16_t>((handle >> 16U) & 0xFFFFU);
  if (slotIndex >= kMaxInstances) return nullptr;
  auto& slot = slots_[slotIndex];
  if (!slot.occupied || slot.slotGeneration != slotGen) return nullptr;
  return &slot;
}

const VfxEvaluator::InstanceSlot* VfxEvaluator::resolveHandle(std::uint64_t handle) const noexcept {
  if (handle == 0U) return nullptr;
  const std::uint64_t sg = handle >> 32U;
  const std::uint64_t currentSg = (sceneGeneration_ & 0xFFFFFFFFULL) == 0ULL ? 1ULL : (sceneGeneration_ & 0xFFFFFFFFULL);
  if (sg != currentSg) return nullptr;
  const std::uint16_t slotIndex = static_cast<std::uint16_t>(handle & 0xFFFFU);
  const std::uint16_t slotGen = static_cast<std::uint16_t>((handle >> 16U) & 0xFFFFU);
  if (slotIndex >= kMaxInstances) return nullptr;
  const auto& slot = slots_[slotIndex];
  if (!slot.occupied || slot.slotGeneration != slotGen) return nullptr;
  return &slot;
}

std::optional<std::uint64_t> VfxEvaluator::spawnInstance(const asset_system::VfxProgram* program,
                                                         std::uint32_t programKey, const VfxTransform& transform,
                                                         bool looping, std::uint32_t seedOverride,
                                                         bool useSeedOverride) {
  if (program == nullptr || program->emitters.empty()) return std::nullopt;
  for (float v : transform.position) {
    if (!std::isfinite(v)) return std::nullopt;
  }
  for (float v : transform.normal) {
    if (!std::isfinite(v)) return std::nullopt;
  }
  if (!std::isfinite(transform.scale) || transform.scale <= 0.0f) return std::nullopt;

  for (std::uint16_t i = 0U; i < kMaxInstances; ++i) {
    auto& slot = slots_[i];
    if (slot.occupied) continue;
    slot.occupied = true;
    slot.orderId = nextOrderId_++;
    slot.programKey = programKey;
    slot.program = program;
    slot.seed = useSeedOverride ? seedOverride : program->defaultSeed;
    slot.transform = transform;
    slot.transform.normal = normalizeOrUp(transform.normal);
    slot.state = VfxInstanceState::Playing;
    slot.forceLooping = looping;
    slot.hasEvaluatedTick0 = false;
    slot.instanceTick = 0U;
    slot.intensityOverride = 1.0f;
    slot.tintOverride = {1.0f, 1.0f, 1.0f};
    for (const auto& param : program->parameters) {
      if (param.id == "intensity" && param.type == asset_system::VfxParameterType::Float) {
        slot.intensityOverride = param.defaultValue[0];
      } else if (param.id == "tint" && param.type == asset_system::VfxParameterType::LinearRgb) {
        slot.tintOverride = {param.defaultValue[0], param.defaultValue[1], param.defaultValue[2]};
      }
    }
    slot.emitters.clear();
    slot.emitters.resize(program->emitters.size());
    for (std::size_t e = 0U; e < program->emitters.size(); ++e) {
      if (program->emitters[e].renderMode == asset_system::VfxRenderMode::Ribbon) {
        slot.emitters[e].ribbonPoints.reserve(program->emitters[e].ribbonMaxPoints);
      } else {
        slot.emitters[e].particles.reserve(std::min<std::uint32_t>(program->emitters[e].capacity, 128U));
      }
    }
    ++activeInstanceCount_;
    return encodeHandle(sceneGeneration_, i, slot.slotGeneration);
  }
  return std::nullopt;
}

bool VfxEvaluator::isHandleAlive(std::uint64_t handle) const noexcept {
  return resolveHandle(handle) != nullptr;
}

bool VfxEvaluator::stop(std::uint64_t handle, VfxStopMode mode) {
  auto* slot = resolveHandle(handle);
  if (slot == nullptr) return false;
  if (mode == VfxStopMode::Drain) {
    slot->state = VfxInstanceState::Draining;
    return true;
  }
  slot->occupied = false;
  slot->program = nullptr;
  slot->emitters.clear();
  slot->slotGeneration = slot->slotGeneration == 0xFFFFU ? 1U : static_cast<std::uint16_t>(slot->slotGeneration + 1U);
  if (activeInstanceCount_ > 0U) --activeInstanceCount_;
  rebuildSnapshot();
  return true;
}

bool VfxEvaluator::setPaused(std::uint64_t handle, bool paused) noexcept {
  auto* slot = resolveHandle(handle);
  if (slot == nullptr) return false;
  if (slot->state == VfxInstanceState::Draining) return true;
  slot->state = paused ? VfxInstanceState::Paused : VfxInstanceState::Playing;
  return true;
}

bool VfxEvaluator::setTransform(std::uint64_t handle, const VfxTransform& transform) noexcept {
  auto* slot = resolveHandle(handle);
  if (slot == nullptr) return false;
  for (float v : transform.position) {
    if (!std::isfinite(v)) return false;
  }
  for (float v : transform.normal) {
    if (!std::isfinite(v)) return false;
  }
  if (!std::isfinite(transform.scale) || transform.scale <= 0.0f) return false;
  slot->transform = transform;
  slot->transform.normal = normalizeOrUp(transform.normal);
  return true;
}

bool VfxEvaluator::setFloatParam(std::uint64_t handle, std::string_view paramId, float value) noexcept {
  auto* slot = resolveHandle(handle);
  if (slot == nullptr || slot->program == nullptr || !std::isfinite(value)) return false;
  for (const auto& param : slot->program->parameters) {
    if (param.id == paramId && param.type == asset_system::VfxParameterType::Float) {
      const float clamped = std::clamp(value, param.minValue, param.maxValue);
      if (paramId == "intensity") slot->intensityOverride = clamped;
      return true;
    }
  }
  return false;
}

bool VfxEvaluator::setColorParam(std::uint64_t handle, std::string_view paramId,
                                 const std::array<float, 3>& linearRgb) noexcept {
  auto* slot = resolveHandle(handle);
  if (slot == nullptr || slot->program == nullptr) return false;
  for (float v : linearRgb) {
    if (!std::isfinite(v) || v < 0.0f) return false;
  }
  for (const auto& param : slot->program->parameters) {
    if (param.id == paramId && param.type == asset_system::VfxParameterType::LinearRgb) {
      if (paramId == "tint") {
        slot->tintOverride = {
            std::clamp(linearRgb[0], param.minValue, param.maxValue),
            std::clamp(linearRgb[1], param.minValue, param.maxValue),
            std::clamp(linearRgb[2], param.minValue, param.maxValue),
        };
      }
      return true;
    }
  }
  return false;
}

void VfxEvaluator::invalidateProgram(std::uint32_t programKey) noexcept {
  for (auto& slot : slots_) {
    if (slot.occupied && slot.programKey == programKey) {
      slot.occupied = false;
      slot.program = nullptr;
      slot.emitters.clear();
      slot.slotGeneration = slot.slotGeneration == 0xFFFFU ? 1U : static_cast<std::uint16_t>(slot.slotGeneration + 1U);
      if (activeInstanceCount_ > 0U) --activeInstanceCount_;
    }
  }
  rebuildSnapshot();
}

void VfxEvaluator::resetInstancesForProgram(std::uint32_t programKey,
                                            const asset_system::VfxProgram* updatedProgram) noexcept {
  if (updatedProgram == nullptr || updatedProgram->emitters.empty()) {
    invalidateProgram(programKey);
    return;
  }
  for (auto& slot : slots_) {
    if (!slot.occupied || slot.programKey != programKey) continue;
    slot.program = updatedProgram;
    slot.hasEvaluatedTick0 = false;
    slot.instanceTick = 0U;
    if (slot.state == VfxInstanceState::Draining) {
      slot.state = VfxInstanceState::Playing;
    }
    slot.intensityOverride = 1.0f;
    slot.tintOverride = {1.0f, 1.0f, 1.0f};
    for (const auto& param : updatedProgram->parameters) {
      if (param.id == "intensity" && param.type == asset_system::VfxParameterType::Float) {
        slot.intensityOverride = param.defaultValue[0];
      } else if (param.id == "tint" && param.type == asset_system::VfxParameterType::LinearRgb) {
        slot.tintOverride = {param.defaultValue[0], param.defaultValue[1], param.defaultValue[2]};
      }
    }
    slot.emitters.clear();
    slot.emitters.resize(updatedProgram->emitters.size());
    for (std::size_t e = 0U; e < updatedProgram->emitters.size(); ++e) {
      slot.emitters[e].gpuNeedsReset = true;
      if (updatedProgram->emitters[e].renderMode == asset_system::VfxRenderMode::Ribbon) {
        slot.emitters[e].ribbonPoints.reserve(updatedProgram->emitters[e].ribbonMaxPoints);
      } else {
        slot.emitters[e].particles.reserve(std::min<std::uint32_t>(updatedProgram->emitters[e].capacity, 128U));
      }
    }
  }
  rebuildSnapshot();
}

void VfxEvaluator::stepInstanceTick(InstanceSlot& inst, std::uint32_t& worldLiveCount) {
  if (inst.state == VfxInstanceState::Paused || inst.program == nullptr) return;

  const auto& prog = *inst.program;
  const std::uint32_t t = inst.hasEvaluatedTick0 ? (inst.instanceTick + 1U) : 0U;
  inst.instanceTick = t;
  inst.hasEvaluatedTick0 = true;

  const float dt = 1.0f / static_cast<float>(prog.tickHz);
  std::array<float, 3> right{}, up{}, forward{};
  buildBasis(inst.transform.normal, right, up, forward);

  std::uint32_t instanceLive = 0U;
  bool allEmittersFinished = true;

  struct SubEmitEvent {
    std::uint32_t targetEmitterIndex = 0U;
    std::uint32_t spawnCount = 0U;
    std::uint8_t depth = 0U;
    std::array<float, 3> originWorldPos{};
    std::array<float, 3> parentWorldVel{};
    std::array<float, 4> parentColor{1.0f, 1.0f, 1.0f, 1.0f};
    float inheritVelocity = 0.0f;
    bool inheritColor = false;
  };
  std::vector<SubEmitEvent> pendingSubEmits;

  const auto toWorldPos = [&](const std::array<float, 3>& p, asset_system::VfxSimulationSpace space) noexcept {
    if (space == asset_system::VfxSimulationSpace::World) return p;
    const auto wp = transformVector(p, right, up, forward, inst.transform.scale);
    return std::array<float, 3>{
        inst.transform.position[0] + wp[0],
        inst.transform.position[1] + wp[1],
        inst.transform.position[2] + wp[2],
    };
  };
  const auto toWorldVel = [&](const std::array<float, 3>& v, asset_system::VfxSimulationSpace space) noexcept {
    if (space == asset_system::VfxSimulationSpace::World) return v;
    return transformVector(v, right, up, forward, inst.transform.scale);
  };
  const auto enqueueSubEmitRules = [&](std::size_t sourceEmitterIdx, const LiveParticle& parentPt,
                                       asset_system::VfxSubEmitterTrigger trigger) {
    if (parentPt.depth >= asset_system::kVfxMaxSubEmitterDepth) return;
    const auto& srcEm = prog.emitters[sourceEmitterIdx];
    if (srcEm.subEmitters.empty()) return;
    const std::uint32_t srcHash =
        srcEm.stableHash != 0U ? srcEm.stableHash : asset_system::computeVfxStableHash(srcEm.id);
    const std::uint32_t modTag = (trigger == asset_system::VfxSubEmitterTrigger::OnDeath)   ? 6U
                                 : (trigger == asset_system::VfxSubEmitterTrigger::OnBirth) ? 7U
                                                                                            : 8U;
    const auto pWorldPos = toWorldPos(parentPt.position, srcEm.space);
    const auto pWorldVel = toWorldVel(parentPt.velocity, srcEm.space);
    for (std::uint32_t rIdx = 0U; rIdx < static_cast<std::uint32_t>(srcEm.subEmitters.size()); ++rIdx) {
      const auto& rule = srcEm.subEmitters[rIdx];
      if (rule.trigger != trigger || rule.spawnCount == 0U) continue;
      if (rule.targetEmitterIndex >= prog.emitters.size()) continue;
      const auto& tgtEm = prog.emitters[rule.targetEmitterIndex];
      if (!tgtEm.enabled || tgtEm.renderMode == asset_system::VfxRenderMode::Ribbon) continue;
      if (rule.probability <= 0.0f) continue;
      if (rule.probability < 1.0f &&
          vfxRandom01(inst.seed, srcHash, parentPt.birthSeq, modTag, rIdx) > rule.probability) {
        continue;
      }
      pendingSubEmits.push_back(SubEmitEvent{
          .targetEmitterIndex = rule.targetEmitterIndex,
          .spawnCount = rule.spawnCount,
          .depth = static_cast<std::uint8_t>(parentPt.depth + 1U),
          .originWorldPos = pWorldPos,
          .parentWorldVel = pWorldVel,
          .parentColor = parentPt.baseColor,
          .inheritVelocity = rule.inheritVelocity,
          .inheritColor = rule.inheritColor,
      });
    }
  };

  const auto spawnOneParticle = [&](std::size_t emitterIdx, std::uint8_t depth,
                                    const SubEmitEvent* subEvent) -> bool {
    const auto& em = prog.emitters[emitterIdx];
    auto& rt = inst.emitters[emitterIdx];
    const std::uint32_t eHash = em.stableHash != 0U ? em.stableHash : asset_system::computeVfxStableHash(em.id);
    const std::uint32_t birthSeq = rt.nextBirthSeq++;
    if (rt.particles.size() >= em.capacity || worldLiveCount >= maxWorldParticles_) {
      ++spawnRejected_;
      return false;
    }

    const float rAz = vfxRandom01(inst.seed, eHash, birthSeq, 1U, 0U);
    const float rTilt = vfxRandom01(inst.seed, eHash, birthSeq, 1U, 1U);
    const float rRad = vfxRandom01(inst.seed, eHash, birthSeq, 1U, 2U);
    const float rSpd = vfxRandom01(inst.seed, eHash, birthSeq, 2U, 0U);
    const float rLife = vfxRandom01(inst.seed, eHash, birthSeq, 3U, 0U);
    const float rSize = vfxRandom01(inst.seed, eHash, birthSeq, 4U, 0U);
    const float rRot = vfxRandom01(inst.seed, eHash, birthSeq, 5U, 0U);
    const float rAng = vfxRandom01(inst.seed, eHash, birthSeq, 5U, 1U);

    const float azimuth = rAz * kTwoPi;
    const float tilt = lerpFloat(em.tiltMinRadians, em.tiltMaxRadians, rTilt);
    const float cosTilt = std::cos(tilt);
    const float sinTilt = std::sin(tilt);
    const std::array<float, 3> localDir{std::cos(azimuth) * cosTilt, sinTilt, std::sin(azimuth) * cosTilt};

    std::array<float, 3> localPos = em.localOffset;
    if (em.emitShape == asset_system::VfxEmitShape::Sphere && em.shapeRadius > 0.0f) {
      const float rad = em.shapeRadius * std::cbrt(rRad);
      localPos[0] += localDir[0] * rad;
      localPos[1] += localDir[1] * rad;
      localPos[2] += localDir[2] * rad;
    } else if (em.emitShape == asset_system::VfxEmitShape::Cone && em.shapeRadius > 0.0f) {
      const float rad = em.shapeRadius * std::sqrt(rRad);
      localPos[0] += std::cos(azimuth) * rad;
      localPos[2] += std::sin(azimuth) * rad;
    }

    const float speed = lerpFloat(em.speedMin, em.speedMax, rSpd);
    const std::array<float, 3> localVel{localDir[0] * speed, localDir[1] * speed, localDir[2] * speed};

    LiveParticle pt{};
    if (subEvent == nullptr) {
      if (em.space == asset_system::VfxSimulationSpace::World) {
        const auto wp = transformVector(localPos, right, up, forward, inst.transform.scale);
        pt.position = {
            inst.transform.position[0] + wp[0],
            inst.transform.position[1] + wp[1],
            inst.transform.position[2] + wp[2],
        };
        pt.velocity = transformVector(localVel, right, up, forward, inst.transform.scale);
      } else {
        pt.position = localPos;
        pt.velocity = localVel;
      }
      pt.baseColor = em.baseColorRgba;
    } else {
      if (em.space == asset_system::VfxSimulationSpace::World) {
        const auto wp = transformVector(localPos, right, up, forward, inst.transform.scale);
        const auto wv = transformVector(localVel, right, up, forward, inst.transform.scale);
        pt.position = {
            subEvent->originWorldPos[0] + wp[0],
            subEvent->originWorldPos[1] + wp[1],
            subEvent->originWorldPos[2] + wp[2],
        };
        pt.velocity = {
            wv[0] + subEvent->parentWorldVel[0] * subEvent->inheritVelocity,
            wv[1] + subEvent->parentWorldVel[1] * subEvent->inheritVelocity,
            wv[2] + subEvent->parentWorldVel[2] * subEvent->inheritVelocity,
        };
      } else {
        const float invScale = inst.transform.scale > 1e-6f ? (1.0f / inst.transform.scale) : 1.0f;
        const std::array<float, 3> rel{
            subEvent->originWorldPos[0] - inst.transform.position[0],
            subEvent->originWorldPos[1] - inst.transform.position[1],
            subEvent->originWorldPos[2] - inst.transform.position[2],
        };
        const std::array<float, 3> originLocal{
            (rel[0] * right[0] + rel[1] * right[1] + rel[2] * right[2]) * invScale,
            (rel[0] * up[0] + rel[1] * up[1] + rel[2] * up[2]) * invScale,
            (rel[0] * forward[0] + rel[1] * forward[1] + rel[2] * forward[2]) * invScale,
        };
        const std::array<float, 3> pVelLocal{
            (subEvent->parentWorldVel[0] * right[0] + subEvent->parentWorldVel[1] * right[1] +
             subEvent->parentWorldVel[2] * right[2]) *
                invScale,
            (subEvent->parentWorldVel[0] * up[0] + subEvent->parentWorldVel[1] * up[1] +
             subEvent->parentWorldVel[2] * up[2]) *
                invScale,
            (subEvent->parentWorldVel[0] * forward[0] + subEvent->parentWorldVel[1] * forward[1] +
             subEvent->parentWorldVel[2] * forward[2]) *
                invScale,
        };
        pt.position = {originLocal[0] + localPos[0], originLocal[1] + localPos[1], originLocal[2] + localPos[2]};
        pt.velocity = {
            localVel[0] + pVelLocal[0] * subEvent->inheritVelocity,
            localVel[1] + pVelLocal[1] * subEvent->inheritVelocity,
            localVel[2] + pVelLocal[2] * subEvent->inheritVelocity,
        };
      }
      pt.baseColor = em.baseColorRgba;
      if (subEvent->inheritColor) {
        pt.baseColor[0] *= subEvent->parentColor[0];
        pt.baseColor[1] *= subEvent->parentColor[1];
        pt.baseColor[2] *= subEvent->parentColor[2];
      }
    }

    pt.birthTick = t;
    const std::uint32_t lifeSpan = em.lifeTicksMax - em.lifeTicksMin;
    pt.lifeTicks = em.lifeTicksMin +
                   (lifeSpan == 0U ? 0U : static_cast<std::uint32_t>(rLife * static_cast<float>(lifeSpan + 1U)) % (lifeSpan + 1U));
    pt.lifeTicks = std::max<std::uint32_t>(1U, pt.lifeTicks);
    pt.birthSeq = birthSeq;
    pt.baseSize = lerpFloat(em.sizeMin, em.sizeMax, rSize) * inst.transform.scale;
    pt.rotation = lerpFloat(em.rotationMinRadians, em.rotationMaxRadians, rRot);
    pt.angularVelocity = lerpFloat(em.angularVelocityMin, em.angularVelocityMax, rAng);
    const float spinLenSq = em.spinAxis[0] * em.spinAxis[0] + em.spinAxis[1] * em.spinAxis[1] +
                            em.spinAxis[2] * em.spinAxis[2];
    if (spinLenSq > 1e-6f) {
      const float invSpin = 1.0f / std::sqrt(spinLenSq);
      pt.tumbleAxis = {em.spinAxis[0] * invSpin, em.spinAxis[1] * invSpin, em.spinAxis[2] * invSpin};
    } else {
      const float rAxAz = vfxRandom01(inst.seed, eHash, birthSeq, 5U, 2U) * kTwoPi;
      const float rAxZ = vfxRandom01(inst.seed, eHash, birthSeq, 5U, 3U) * 2.0f - 1.0f;
      const float rAxXy = std::sqrt(std::max(0.0f, 1.0f - rAxZ * rAxZ));
      pt.tumbleAxis = {std::cos(rAxAz) * rAxXy, rAxZ, std::sin(rAxAz) * rAxXy};
    }
    pt.orientation = quatFromAxisAngle(pt.tumbleAxis, pt.rotation);
    pt.depth = depth;

    rt.particles.push_back(pt);
    ++worldLiveCount;
    if (subEvent != nullptr) {
      ++subEmitterSpawns_;
    }
    enqueueSubEmitRules(emitterIdx, pt, asset_system::VfxSubEmitterTrigger::OnBirth);
    return true;
  };

  for (std::size_t eIdx = 0U; eIdx < prog.emitters.size(); ++eIdx) {
    const auto& em = prog.emitters[eIdx];
    auto& rt = inst.emitters[eIdx];

    if (em.renderMode == asset_system::VfxRenderMode::Ribbon) {
      // 1. Cull expired ribbon points while preserving chronological order.
      std::size_t rWrite = 0U;
      for (std::size_t i = 0U; i < rt.ribbonPoints.size(); ++i) {
        const auto& rp = rt.ribbonPoints[i];
        if (rp.birthTick + rp.lifeTicks <= t) continue;
        if (rWrite != i) rt.ribbonPoints[rWrite] = rp;
        ++rWrite;
      }
      rt.ribbonPoints.resize(rWrite);

      // 2. Sample new trail point along emitter anchor while Playing & within emission window.
      if (!em.enabled || inst.state == VfxInstanceState::Draining) {
        rt.emissionFinished = true;
      } else if (t >= em.startTick) {
        const std::uint32_t elapsed = t - em.startTick;
        const std::uint32_t effectiveLoops = inst.forceLooping ? 0U : em.loopCount;
        const std::uint32_t period = std::max<std::uint32_t>(1U, em.loopPeriodTicks);
        const std::uint32_t loopIdx = effectiveLoops == 1U ? 0U : (elapsed / period);
        const bool inWindow = (effectiveLoops == 0U) ||
                              (effectiveLoops == 1U && (em.emitDurationTicks == 0U || elapsed < em.emitDurationTicks)) ||
                              (effectiveLoops > 1U && loopIdx < effectiveLoops);

        if (inWindow) {
          std::array<float, 3> anchor = em.localOffset;
          if (em.space == asset_system::VfxSimulationSpace::World) {
            const auto wp = transformVector(em.localOffset, right, up, forward, inst.transform.scale);
            anchor = {
                inst.transform.position[0] + wp[0],
                inst.transform.position[1] + wp[1],
                inst.transform.position[2] + wp[2],
            };
          }
          const std::uint32_t pointLife = std::max<std::uint32_t>(1U, em.lifeTicksMin);
          if (rt.ribbonPoints.empty()) {
            rt.ribbonPoints.push_back(LiveRibbonPoint{
                .position = anchor,
                .cumulativeArcLength = 0.0f,
                .birthTick = t,
                .lifeTicks = pointLife,
                .segmentId = rt.nextRibbonSegmentId,
            });
            rt.lastRibbonSampleTick = t;
            rt.hasRibbonSample = true;
          } else {
            const auto& back = rt.ribbonPoints.back();
            const float dist = distance3(anchor, back.position);
            if (em.ribbonTeleportDist > 0.0f && dist >= em.ribbonTeleportDist) {
              // Teleport break: start a disconnected ribbon strip cleanly without stretching a line.
              ++rt.nextRibbonSegmentId;
              rt.ribbonPoints.push_back(LiveRibbonPoint{
                  .position = anchor,
                  .cumulativeArcLength = 0.0f,
                  .birthTick = t,
                  .lifeTicks = pointLife,
                  .segmentId = rt.nextRibbonSegmentId,
              });
              rt.lastRibbonSampleTick = t;
            } else if (dist >= em.ribbonMinSegmentDist ||
                       (dist > 1e-4f && (t - rt.lastRibbonSampleTick) >= kRibbonMaxSampleIntervalTicks)) {
              rt.ribbonPoints.push_back(LiveRibbonPoint{
                  .position = anchor,
                  .cumulativeArcLength = back.cumulativeArcLength + dist,
                  .birthTick = t,
                  .lifeTicks = pointLife,
                  .segmentId = back.segmentId,
              });
              rt.lastRibbonSampleTick = t;
            } else if (dist > 1e-4f && rt.ribbonPoints.size() == 1U) {
              rt.ribbonPoints.push_back(LiveRibbonPoint{
                  .position = anchor,
                  .cumulativeArcLength = back.cumulativeArcLength + dist,
                  .birthTick = t,
                  .lifeTicks = pointLife,
                  .segmentId = back.segmentId,
              });
              rt.lastRibbonSampleTick = t;
            }
          }
          if (rt.ribbonPoints.size() > em.ribbonMaxPoints) {
            const std::size_t excess = rt.ribbonPoints.size() - em.ribbonMaxPoints;
            rt.ribbonPoints.erase(rt.ribbonPoints.begin(), rt.ribbonPoints.begin() + static_cast<std::ptrdiff_t>(excess));
          }
          rt.emissionFinished = false;
        } else {
          rt.emissionFinished = true;
        }
      } else {
        rt.emissionFinished = false;
      }

      if (!rt.emissionFinished) allEmittersFinished = false;
      instanceLive += static_cast<std::uint32_t>(rt.ribbonPoints.size());
      continue;
    }

    // Spec 0291 R4: GPU Compute emitter offload path (tracks lifecycle & spawn deltas in O(1) without CPU particles).
    if (offloadGpuComputeToDevice_ && em.simulationTier == asset_system::VfxSimulationTier::GpuCompute) {
      ++rt.gpuPendingTicks;
      std::uint32_t toSpawn = 0U;
      if (!em.enabled || em.triggeredOnly || inst.state == VfxInstanceState::Draining) {
        rt.emissionFinished = true;
      } else if (t >= em.startTick) {
        const std::uint32_t elapsed = t - em.startTick;
        const std::uint32_t effectiveLoops = inst.forceLooping ? 0U : em.loopCount;
        const std::uint32_t period = std::max<std::uint32_t>(1U, em.loopPeriodTicks);
        const std::uint32_t loopIdx = effectiveLoops == 1U ? 0U : (elapsed / period);
        const std::uint32_t cycleTick = effectiveLoops == 1U ? elapsed : (elapsed % period);
        const bool inLoopBudget = (effectiveLoops == 0U) || (loopIdx < effectiveLoops);

        if (inLoopBudget) {
          if (em.burstCount > 0U && cycleTick == 0U) {
            toSpawn += em.burstCount;
          }
          if (em.ratePerSecond > 0.0f && em.emitDurationTicks > 0U && cycleTick < em.emitDurationTicks) {
            const double perTick = static_cast<double>(em.ratePerSecond) / static_cast<double>(prog.tickHz);
            rt.rateAccumulatorFixed +=
                static_cast<std::uint64_t>(std::llround(perTick * static_cast<double>(kFixedRateScale)));
            const std::uint32_t rateSpawn = static_cast<std::uint32_t>(rt.rateAccumulatorFixed / kFixedRateScale);
            rt.rateAccumulatorFixed %= kFixedRateScale;
            toSpawn += rateSpawn;
          }
        }

        if (effectiveLoops == 1U) {
          const std::uint32_t maxEmitTick =
              (em.ratePerSecond > 0.0f && em.emitDurationTicks > 0U) ? (em.emitDurationTicks - 1U) : 0U;
          rt.emissionFinished = (elapsed > maxEmitTick);
        } else if (effectiveLoops > 1U) {
          rt.emissionFinished = (loopIdx >= effectiveLoops);
        } else {
          rt.emissionFinished = false;
        }
      } else {
        rt.emissionFinished = false;
      }

      if (toSpawn > 0U) {
        rt.gpuPendingSpawnCount += toSpawn;
        rt.gpuHasSpawned = true;
        rt.gpuTicksSinceLastSpawn = 0U;
        rt.gpuEstimatedLive = std::min(em.capacity, rt.gpuEstimatedLive + toSpawn);
      } else if (rt.gpuHasSpawned) {
        ++rt.gpuTicksSinceLastSpawn;
        if (rt.gpuTicksSinceLastSpawn >= em.lifeTicksMax) {
          rt.gpuEstimatedLive = 0U;
        }
      }

      if (!rt.emissionFinished) allEmittersFinished = false;
      instanceLive += rt.gpuEstimatedLive;
      continue;
    }

    // 1. Cull particles dead on or before tick t: alive on [birthTick, birthTick + lifeTicks).
    std::size_t write = 0U;
    for (std::size_t i = 0U; i < rt.particles.size(); ++i) {
      const auto& pt = rt.particles[i];
      if (pt.birthTick + pt.lifeTicks <= t) {
        enqueueSubEmitRules(eIdx, pt, asset_system::VfxSubEmitterTrigger::OnDeath);
        if (worldLiveCount > 0U) --worldLiveCount;
        continue;
      }
      if (write != i) rt.particles[write] = pt;
      ++write;
    }
    rt.particles.resize(write);

    // 2. Advance surviving old particles by 1 fixed tick (forces, drag, tumble, analytic plane collision).
    const float dragFactor = em.drag > 0.0f ? std::exp(-em.drag * dt) : 1.0f;
    const float scrollTime = (static_cast<float>(t) * dt) * em.turbulenceScrollSpeed;
    const bool hasTurbulence = em.turbulenceStrength > 0.0f;
    const bool hasVortex = (em.vortexStrength != 0.0f) || (em.vortexPull != 0.0f);
    std::array<float, 3> vortexCenter = em.localOffset;
    std::array<float, 3> vortexAxis{0.0f, 1.0f, 0.0f};
    if (hasVortex && em.space == asset_system::VfxSimulationSpace::World) {
      const auto wp = transformVector(em.localOffset, right, up, forward, inst.transform.scale);
      vortexCenter = {
          inst.transform.position[0] + wp[0],
          inst.transform.position[1] + wp[1],
          inst.transform.position[2] + wp[2],
      };
      vortexAxis = up;
    }

    std::size_t postWrite = 0U;
    for (std::size_t i = 0U; i < rt.particles.size(); ++i) {
      auto pt = rt.particles[i];
      pt.velocity[0] += em.gravity[0] * dt;
      pt.velocity[1] += (em.gravity[1] + em.buoyancy) * dt;
      pt.velocity[2] += em.gravity[2] * dt;

      if (hasTurbulence) {
        const auto curl = vfxCurlNoise3D(pt.position, em.turbulenceFrequency, scrollTime);
        pt.velocity[0] += curl[0] * em.turbulenceStrength * dt;
        pt.velocity[1] += curl[1] * em.turbulenceStrength * dt;
        pt.velocity[2] += curl[2] * em.turbulenceStrength * dt;
      }

      if (hasVortex) {
        const std::array<float, 3> rel{
            pt.position[0] - vortexCenter[0],
            pt.position[1] - vortexCenter[1],
            pt.position[2] - vortexCenter[2],
        };
        const float axial = rel[0] * vortexAxis[0] + rel[1] * vortexAxis[1] + rel[2] * vortexAxis[2];
        const std::array<float, 3> rad{
            rel[0] - vortexAxis[0] * axial,
            rel[1] - vortexAxis[1] * axial,
            rel[2] - vortexAxis[2] * axial,
        };
        const float r = std::sqrt(rad[0] * rad[0] + rad[1] * rad[1] + rad[2] * rad[2]);
        if (r > 1e-4f) {
          const float invR = 1.0f / r;
          const std::array<float, 3> rHat{rad[0] * invR, rad[1] * invR, rad[2] * invR};
          const std::array<float, 3> tang{
              vortexAxis[1] * rHat[2] - vortexAxis[2] * rHat[1],
              vortexAxis[2] * rHat[0] - vortexAxis[0] * rHat[2],
              vortexAxis[0] * rHat[1] - vortexAxis[1] * rHat[0],
          };
          const float coreAtten = r / (r + 0.25f);
          const float swirl = em.vortexStrength * coreAtten * dt;
          const float pull = em.vortexPull * coreAtten * dt;
          pt.velocity[0] += tang[0] * swirl - rHat[0] * pull;
          pt.velocity[1] += tang[1] * swirl - rHat[1] * pull;
          pt.velocity[2] += tang[2] * swirl - rHat[2] * pull;
        }
      }

      pt.velocity[0] *= dragFactor;
      pt.velocity[1] *= dragFactor;
      pt.velocity[2] *= dragFactor;
      pt.position[0] += pt.velocity[0] * dt;
      pt.position[1] += pt.velocity[1] * dt;
      pt.position[2] += pt.velocity[2] * dt;
      pt.rotation += pt.angularVelocity * dt;
      if (em.renderMode == asset_system::VfxRenderMode::Mesh) {
        pt.orientation = quatFromAxisAngle(pt.tumbleAxis, pt.rotation);
      }

      bool killedByCollision = false;
      if (em.collisionMode != asset_system::VfxCollisionMode::None) {
        std::array<float, 3> wPos = toWorldPos(pt.position, em.space);
        std::array<float, 3> wVel = toWorldVel(pt.velocity, em.space);
        const float floorY = em.collisionPlaneY + em.collisionRadius;
        if (wPos[1] <= floorY && wVel[1] < 0.0f) {
          const float impactVy = -wVel[1];
          ++collisionEvents_;
          if (em.collisionMode == asset_system::VfxCollisionMode::Kill) {
            wPos[1] = floorY;
            if (em.space == asset_system::VfxSimulationSpace::World) pt.position = wPos;
            enqueueSubEmitRules(eIdx, pt, asset_system::VfxSubEmitterTrigger::OnCollision);
            killedByCollision = true;
          } else {
            wPos[1] = floorY;
            const float tangKeep = 1.0f - em.collisionFriction;
            float newVy = impactVy * em.collisionBounce;
            if (newVy < 0.15f) newVy = 0.0f;
            wVel[0] *= tangKeep;
            wVel[1] = newVy;
            wVel[2] *= tangKeep;
            pt.angularVelocity *= tangKeep;
            if (em.space == asset_system::VfxSimulationSpace::World) {
              pt.position = wPos;
              pt.velocity = wVel;
            } else {
              const float invScale = inst.transform.scale > 1e-6f ? (1.0f / inst.transform.scale) : 1.0f;
              const std::array<float, 3> relP{
                  wPos[0] - inst.transform.position[0],
                  wPos[1] - inst.transform.position[1],
                  wPos[2] - inst.transform.position[2],
              };
              pt.position = {
                  (relP[0] * right[0] + relP[1] * right[1] + relP[2] * right[2]) * invScale,
                  (relP[0] * up[0] + relP[1] * up[1] + relP[2] * up[2]) * invScale,
                  (relP[0] * forward[0] + relP[1] * forward[1] + relP[2] * forward[2]) * invScale,
              };
              pt.velocity = {
                  (wVel[0] * right[0] + wVel[1] * right[1] + wVel[2] * right[2]) * invScale,
                  (wVel[0] * up[0] + wVel[1] * up[1] + wVel[2] * up[2]) * invScale,
                  (wVel[0] * forward[0] + wVel[1] * forward[1] + wVel[2] * forward[2]) * invScale,
              };
            }
            if (impactVy >= 0.45f) {
              enqueueSubEmitRules(eIdx, pt, asset_system::VfxSubEmitterTrigger::OnCollision);
            }
          }
        }
      }

      if (killedByCollision) {
        if (worldLiveCount > 0U) --worldLiveCount;
        continue;
      }
      rt.particles[postWrite++] = pt;
    }
    rt.particles.resize(postWrite);

    // 3. Spawn new particles for tick t at age 0 (only while Playing, enabled, and not triggeredOnly).
    if (!em.enabled || em.triggeredOnly || inst.state == VfxInstanceState::Draining) {
      rt.emissionFinished = true;
    } else if (t >= em.startTick) {
      const std::uint32_t elapsed = t - em.startTick;
      const std::uint32_t effectiveLoops = inst.forceLooping ? 0U : em.loopCount;
      const std::uint32_t period = std::max<std::uint32_t>(1U, em.loopPeriodTicks);
      const std::uint32_t loopIdx = effectiveLoops == 1U ? 0U : (elapsed / period);
      const std::uint32_t cycleTick = effectiveLoops == 1U ? elapsed : (elapsed % period);
      const bool inLoopBudget = (effectiveLoops == 0U) || (loopIdx < effectiveLoops);

      std::uint32_t toSpawn = 0U;
      if (inLoopBudget) {
        if (em.burstCount > 0U && cycleTick == 0U) {
          toSpawn += em.burstCount;
        }
        if (em.ratePerSecond > 0.0f && em.emitDurationTicks > 0U && cycleTick < em.emitDurationTicks) {
          const double perTick = static_cast<double>(em.ratePerSecond) / static_cast<double>(prog.tickHz);
          rt.rateAccumulatorFixed += static_cast<std::uint64_t>(std::llround(perTick * static_cast<double>(kFixedRateScale)));
          const std::uint32_t rateSpawn = static_cast<std::uint32_t>(rt.rateAccumulatorFixed / kFixedRateScale);
          rt.rateAccumulatorFixed %= kFixedRateScale;
          toSpawn += rateSpawn;
        }
      }

      if (effectiveLoops == 1U) {
        const std::uint32_t maxEmitTick =
            (em.ratePerSecond > 0.0f && em.emitDurationTicks > 0U) ? (em.emitDurationTicks - 1U) : 0U;
        rt.emissionFinished = (elapsed > maxEmitTick);
      } else if (effectiveLoops > 1U) {
        rt.emissionFinished = (loopIdx >= effectiveLoops);
      } else {
        rt.emissionFinished = false;
      }

      for (std::uint32_t s = 0U; s < toSpawn; ++s) {
        static_cast<void>(spawnOneParticle(eIdx, 0U, nullptr));
      }
    } else {
      rt.emissionFinished = false;
    }

    if (!rt.emissionFinished) allEmittersFinished = false;
  }

  // 4. Drain bounded FIFO sub-emitter events deterministically (depth <= kVfxMaxSubEmitterDepth guarantees termination).
  for (std::size_t qIdx = 0U; qIdx < pendingSubEmits.size(); ++qIdx) {
    const SubEmitEvent ev = pendingSubEmits[qIdx];
    for (std::uint32_t s = 0U; s < ev.spawnCount; ++s) {
      static_cast<void>(spawnOneParticle(ev.targetEmitterIndex, ev.depth, &ev));
    }
  }

  for (std::size_t eIdx = 0U; eIdx < prog.emitters.size(); ++eIdx) {
    if (prog.emitters[eIdx].renderMode != asset_system::VfxRenderMode::Ribbon) {
      instanceLive += static_cast<std::uint32_t>(inst.emitters[eIdx].particles.size());
    }
  }

  if (allEmittersFinished && instanceLive == 0U) {
    inst.occupied = false;
    inst.program = nullptr;
    inst.emitters.clear();
    inst.slotGeneration = inst.slotGeneration == 0xFFFFU ? 1U : static_cast<std::uint16_t>(inst.slotGeneration + 1U);
    if (activeInstanceCount_ > 0U) --activeInstanceCount_;
  }
}

void VfxEvaluator::stepOneTick() {
  std::uint32_t worldLiveCount = 0U;
  for (const auto& slot : slots_) {
    if (!slot.occupied) continue;
    for (const auto& rt : slot.emitters) {
      worldLiveCount += static_cast<std::uint32_t>(rt.particles.size());
    }
  }

  for (auto& slot : slots_) {
    if (!slot.occupied) continue;
    stepInstanceTick(slot, worldLiveCount);
  }
  ++totalTicksStepped_;

  std::uint32_t liveNow = 0U;
  for (const auto& slot : slots_) {
    if (!slot.occupied) continue;
    for (const auto& rt : slot.emitters) {
      liveNow += static_cast<std::uint32_t>(rt.particles.size()) + rt.gpuEstimatedLive;
    }
  }
  peakLiveParticles_ = std::max(peakLiveParticles_, liveNow);
  cumulativeParticleTicks_ += liveNow;
}

void VfxEvaluator::stepExactTicks(std::uint32_t tickCount) {
  for (std::uint32_t i = 0U; i < tickCount; ++i) {
    stepOneTick();
  }
  rebuildSnapshot();
}

std::uint32_t VfxEvaluator::stepFixedSeconds(double deltaSeconds) {
  if (!std::isfinite(deltaSeconds) || deltaSeconds <= 0.0) {
    return 0U;
  }
  const double clamped = std::min(deltaSeconds, 0.5);
  const std::uint64_t addNs = static_cast<std::uint64_t>(std::llround(clamped * static_cast<double>(kNsPerSecond)));
  rationalAccumulator_ += addNs * kBaselineTickHz;
  std::uint32_t ticks = static_cast<std::uint32_t>(rationalAccumulator_ / kNsPerSecond);
  rationalAccumulator_ %= kNsPerSecond;
  if (ticks > kMaxSubstepsPerCall) {
    ticks = kMaxSubstepsPerCall;
  }
  if (ticks > 0U) {
    stepExactTicks(ticks);
  }
  return ticks;
}

void VfxEvaluator::consumeGpuDispatchDeltas() noexcept {
  for (auto& slot : slots_) {
    if (!slot.occupied) continue;
    for (auto& rt : slot.emitters) {
      if (rt.gpuPendingSpawnCount > 0U) {
        rt.gpuSpawnCursor += rt.gpuPendingSpawnCount;
        rt.gpuPendingSpawnCount = 0U;
      }
      rt.gpuPendingTicks = 0U;
      rt.gpuNeedsReset = false;
    }
  }
  for (auto& g : snapshot_.gpuEmitters) {
    g.spawnBegin += g.pendingSpawnCount;
    g.pendingSpawnCount = 0U;
    g.pendingTicks = 0U;
    g.needsReset = false;
  }
}

void VfxEvaluator::fallbackGpuEmittersToCpu() {
  offloadGpuComputeToDevice_ = false;
  for (auto& slot : slots_) {
    if (!slot.occupied || slot.program == nullptr) continue;
    const auto& prog = *slot.program;
    bool hasGpuEmitter = false;
    for (const auto& em : prog.emitters) {
      if (em.simulationTier == asset_system::VfxSimulationTier::GpuCompute) {
        hasGpuEmitter = true;
        break;
      }
    }
    if (!hasGpuEmitter) continue;

    if (!slot.hasEvaluatedTick0) {
      for (std::size_t eIdx = 0U; eIdx < prog.emitters.size(); ++eIdx) {
        if (prog.emitters[eIdx].simulationTier == asset_system::VfxSimulationTier::GpuCompute) {
          slot.emitters[eIdx] = EmitterRuntime{};
        }
      }
      continue;
    }

    VfxEvaluator replay(maxWorldParticles_);
    replay.setOffloadGpuComputeToDevice(false);
    const auto replayHandle = replay.spawnInstance(slot.program, slot.programKey, slot.transform, slot.forceLooping,
                                                   slot.seed, true);
    if (!replayHandle.has_value()) continue;
    const std::uint32_t replayTicks = std::min<std::uint32_t>(slot.instanceTick + 1U, 120U);
    replay.stepExactTicks(replayTicks);
    const auto* replayedSlot = replay.resolveHandle(*replayHandle);
    const std::uint32_t tickShift =
        (replayedSlot != nullptr && slot.instanceTick > replayedSlot->instanceTick)
            ? (slot.instanceTick - replayedSlot->instanceTick)
            : 0U;
    for (std::size_t eIdx = 0U; eIdx < prog.emitters.size(); ++eIdx) {
      if (prog.emitters[eIdx].simulationTier != asset_system::VfxSimulationTier::GpuCompute) continue;
      if (replayedSlot != nullptr && eIdx < replayedSlot->emitters.size()) {
        slot.emitters[eIdx] = replayedSlot->emitters[eIdx];
        if (tickShift > 0U) {
          for (auto& pt : slot.emitters[eIdx].particles) {
            pt.birthTick += tickShift;
          }
        }
      } else {
        slot.emitters[eIdx] = EmitterRuntime{};
        slot.emitters[eIdx].emissionFinished = true;
      }
      slot.emitters[eIdx].gpuEstimatedLive = 0U;
      slot.emitters[eIdx].gpuPendingSpawnCount = 0U;
      slot.emitters[eIdx].gpuPendingTicks = 0U;
      slot.emitters[eIdx].gpuNeedsReset = false;
      slot.emitters[eIdx].gpuHasSpawned = false;
    }
  }
  rebuildSnapshot();
}

void VfxEvaluator::rebuildSnapshot() {
  snapshot_.totalTicksStepped = totalTicksStepped_;
  snapshot_.activeInstances = activeInstanceCount_;
  snapshot_.activeEmitters = 0U;
  snapshot_.liveParticles = 0U;
  snapshot_.cpuLiveParticles = 0U;
  snapshot_.gpuEstimatedLiveParticles = 0U;
  snapshot_.liveRibbonPoints = 0U;
  snapshot_.peakLiveParticles = peakLiveParticles_;
  snapshot_.spawnRejected = spawnRejected_;
  snapshot_.subEmitterSpawns = subEmitterSpawns_;
  snapshot_.collisionEvents = collisionEvents_;
  snapshot_.cumulativeParticleTicks = cumulativeParticleTicks_;
  snapshot_.hasSoftVfx = false;
  snapshot_.hasGpuComputeVfx = false;
  snapshot_.particles.clear();
  snapshot_.ribbons.clear();
  snapshot_.gpuEmitters.clear();

  bool hasBounds = false;
  std::array<float, 3> bMin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> bMax{0.0f, 0.0f, 0.0f};
  auto growBounds = [&](const std::array<float, 3>& center, float halfExtent) {
    if (!hasBounds) {
      bMin = {center[0] - halfExtent, center[1] - halfExtent, center[2] - halfExtent};
      bMax = {center[0] + halfExtent, center[1] + halfExtent, center[2] + halfExtent};
      hasBounds = true;
    } else {
      for (std::size_t a = 0U; a < 3U; ++a) {
        bMin[a] = std::min(bMin[a], center[a] - halfExtent);
        bMax[a] = std::max(bMax[a], center[a] + halfExtent);
      }
    }
  };

  for (std::size_t slotIdx = 0U; slotIdx < slots_.size(); ++slotIdx) {
    const auto& slot = slots_[slotIdx];
    if (!slot.occupied || slot.program == nullptr) continue;
    const auto& prog = *slot.program;
    const std::uint64_t instHandle =
        encodeHandle(sceneGeneration_, static_cast<std::uint16_t>(slotIdx), slot.slotGeneration);
    std::array<float, 3> right{}, up{}, forward{};
    buildBasis(slot.transform.normal, right, up, forward);

    for (std::size_t eIdx = 0U; eIdx < prog.emitters.size(); ++eIdx) {
      const auto& em = prog.emitters[eIdx];
      const auto& rt = slot.emitters[eIdx];

      const float instIntensity =
          em.hdrIntensity * (em.intensityParamWeight > 0.0f ? lerpFloat(1.0f, slot.intensityOverride, clamp01(em.intensityParamWeight)) : 1.0f);
      const float tintW = clamp01(em.tintParamWeight);
      const std::array<float, 3> instTint{
          lerpFloat(1.0f, slot.tintOverride[0], tintW),
          lerpFloat(1.0f, slot.tintOverride[1], tintW),
          lerpFloat(1.0f, slot.tintOverride[2], tintW),
      };

      if (offloadGpuComputeToDevice_ && em.simulationTier == asset_system::VfxSimulationTier::GpuCompute) {
        if (rt.gpuEstimatedLive > 0U || rt.gpuPendingSpawnCount > 0U) {
          ++snapshot_.activeEmitters;
          snapshot_.gpuEstimatedLiveParticles += rt.gpuEstimatedLive;
          snapshot_.hasGpuComputeVfx = true;
          snapshot_.gpuEmitters.push_back(VfxSnapshotGpuEmitter{
              .instanceHandle = instHandle,
              .programHandle = slot.programKey,
              .instanceOrderId = slot.orderId,
              .emitterIndex = static_cast<std::uint32_t>(eIdx),
              .emitter = &em,
              .transform = slot.transform,
              .seed = slot.seed ^ em.stableHash,
              .tickHz = prog.tickHz,
              .instanceTick = slot.instanceTick,
              .spawnBegin = rt.gpuSpawnCursor,
              .pendingSpawnCount = rt.gpuPendingSpawnCount,
              .pendingTicks = rt.gpuPendingTicks,
              .estimatedLiveParticles = rt.gpuEstimatedLive,
              .needsReset = rt.gpuNeedsReset,
              .tintedBaseColorRgba = {
                  em.baseColorRgba[0] * instTint[0],
                  em.baseColorRgba[1] * instTint[1],
                  em.baseColorRgba[2] * instTint[2],
                  em.baseColorRgba[3],
              },
              .effectiveHdrIntensity = instIntensity,
          });
          growBounds(slot.transform.position, 4.0f * std::max(1.0f, slot.transform.scale));
        }
        continue;
      }

      if (em.renderMode == asset_system::VfxRenderMode::Ribbon) {
        if (!rt.ribbonPoints.empty()) ++snapshot_.activeEmitters;
        snapshot_.liveRibbonPoints += static_cast<std::uint32_t>(rt.ribbonPoints.size());
        const float invTile = 1.0f / std::max(1e-4f, em.ribbonUvTileLength);

        std::size_t cursor = 0U;
        while (cursor < rt.ribbonPoints.size()) {
          const std::uint32_t segId = rt.ribbonPoints[cursor].segmentId;
          std::size_t segEnd = cursor + 1U;
          while (segEnd < rt.ribbonPoints.size() && rt.ribbonPoints[segEnd].segmentId == segId) {
            ++segEnd;
          }
          if (segEnd - cursor >= 2U) {
            VfxSnapshotRibbon strip{};
            strip.blendMode = em.blendMode;
            strip.softFadeMeters = em.softFadeMeters;
            strip.lightingInfluence = em.lightingInfluence;
            strip.fogInfluence = em.fogInfluence;
            strip.textureSlotIndex = em.textureSlotIndex;
            strip.instanceOrderId = slot.orderId;
            strip.emitterIndex = static_cast<std::uint32_t>(eIdx);
            strip.segmentId = segId;
            strip.points.reserve(segEnd - cursor);
            if (em.softFadeMeters > 1e-4f) snapshot_.hasSoftVfx = true;

            for (std::size_t k = cursor; k < segEnd; ++k) {
              const auto& rp = rt.ribbonPoints[k];
              const std::uint32_t ageTicks = slot.instanceTick >= rp.birthTick ? (slot.instanceTick - rp.birthTick) : 0U;
              const float normAge = clamp01(static_cast<float>(ageTicks) / static_cast<float>(std::max<std::uint32_t>(1U, rp.lifeTicks)));
              const float sizeMul = sampleScalarLut(em.sizeOverLifeLut, normAge);
              const auto colorMul = sampleColorLut(em.colorOverLifeLut, normAge);

              std::array<float, 3> worldPos = rp.position;
              if (em.space == asset_system::VfxSimulationSpace::Local) {
                const auto wp = transformVector(rp.position, right, up, forward, slot.transform.scale);
                worldPos = {
                    slot.transform.position[0] + wp[0],
                    slot.transform.position[1] + wp[1],
                    slot.transform.position[2] + wp[2],
                };
              }
              const float width = std::max(1e-4f, em.ribbonWidth * slot.transform.scale * sizeMul);
              VfxSnapshotRibbonPoint sp{};
              sp.position = worldPos;
              sp.width = width;
              sp.arcLengthU = rp.cumulativeArcLength * invTile;
              sp.rgb = {
                  em.baseColorRgba[0] * colorMul[0] * instTint[0] * instIntensity,
                  em.baseColorRgba[1] * colorMul[1] * instTint[1] * instIntensity,
                  em.baseColorRgba[2] * colorMul[2] * instTint[2] * instIntensity,
              };
              sp.alpha = clamp01(em.baseColorRgba[3] * colorMul[3]);
              strip.points.push_back(sp);
              growBounds(worldPos, 0.5f * width);
            }
            snapshot_.ribbons.push_back(std::move(strip));
          }
          cursor = segEnd;
        }
        continue;
      }

      if (!rt.particles.empty()) ++snapshot_.activeEmitters;
      const std::uint32_t totalFrames =
          static_cast<std::uint32_t>(em.flipbookCols) * static_cast<std::uint32_t>(em.flipbookRows);
      const float uvScaleX = 1.0f / static_cast<float>(em.flipbookCols);
      const float uvScaleY = 1.0f / static_cast<float>(em.flipbookRows);

      for (const auto& pt : rt.particles) {
        const std::uint32_t ageTicks = slot.instanceTick >= pt.birthTick ? (slot.instanceTick - pt.birthTick) : 0U;
        const float normAge = clamp01(static_cast<float>(ageTicks) / static_cast<float>(std::max<std::uint32_t>(1U, pt.lifeTicks)));
        const float sizeMul = sampleScalarLut(em.sizeOverLifeLut, normAge);
        const auto colorMul = sampleColorLut(em.colorOverLifeLut, normAge);

        std::array<float, 3> worldCenter = pt.position;
        std::array<float, 3> worldVel = pt.velocity;
        if (em.space == asset_system::VfxSimulationSpace::Local) {
          const auto wp = transformVector(pt.position, right, up, forward, slot.transform.scale);
          worldCenter = {
              slot.transform.position[0] + wp[0],
              slot.transform.position[1] + wp[1],
              slot.transform.position[2] + wp[2],
          };
          worldVel = transformVector(pt.velocity, right, up, forward, slot.transform.scale);
        }

        const float baseSize = std::max(1e-4f, pt.baseSize * sizeMul);
        float width = baseSize;
        float height = baseSize;
        if (em.renderMode == asset_system::VfxRenderMode::StretchedBillboard) {
          const float speed = std::sqrt(worldVel[0] * worldVel[0] + worldVel[1] * worldVel[1] + worldVel[2] * worldVel[2]);
          width = std::max(em.stretchMinLength * slot.transform.scale, baseSize + speed * em.stretchFactor);
          height = baseSize;
        }

        std::uint32_t frameIdx = 0U;
        std::uint32_t nextFrameIdx = 0U;
        float blendFrac = 0.0f;
        if (totalFrames > 1U) {
          if (em.flipbookFps > 0.0f) {
            const float ageSec = static_cast<float>(ageTicks) / static_cast<float>(prog.tickHz);
            const float exact = ageSec * em.flipbookFps;
            const float floored = std::floor(exact);
            frameIdx = static_cast<std::uint32_t>(floored) % totalFrames;
            nextFrameIdx = (frameIdx + 1U) % totalFrames;
            blendFrac = em.flipbookBlend ? clamp01(exact - floored) : 0.0f;
          } else if (em.flipbookBlend) {
            const float exact = normAge * static_cast<float>(totalFrames - 1U);
            const float floored = std::floor(exact);
            frameIdx = std::min(totalFrames - 1U, static_cast<std::uint32_t>(floored));
            nextFrameIdx = std::min(totalFrames - 1U, frameIdx + 1U);
            blendFrac = frameIdx < nextFrameIdx ? clamp01(exact - floored) : 0.0f;
          } else {
            frameIdx = std::min(totalFrames - 1U, static_cast<std::uint32_t>(normAge * static_cast<float>(totalFrames)));
            nextFrameIdx = frameIdx;
          }
        }
        const std::uint32_t col = frameIdx % em.flipbookCols;
        const std::uint32_t row = frameIdx / em.flipbookCols;
        const std::uint32_t nextCol = nextFrameIdx % em.flipbookCols;
        const std::uint32_t nextRow = nextFrameIdx / em.flipbookCols;

        VfxSnapshotParticle sp{};
        sp.center = worldCenter;
        sp.velocity = worldVel;
        sp.width = width;
        sp.height = height;
        sp.rotation = pt.rotation;
        sp.rgb = {
            pt.baseColor[0] * colorMul[0] * instTint[0] * instIntensity,
            pt.baseColor[1] * colorMul[1] * instTint[1] * instIntensity,
            pt.baseColor[2] * colorMul[2] * instTint[2] * instIntensity,
        };
        sp.alpha = clamp01(pt.baseColor[3] * colorMul[3]);
        sp.uvRect = {static_cast<float>(col) * uvScaleX, static_cast<float>(row) * uvScaleY, uvScaleX, uvScaleY};
        sp.nextUvOffset = {static_cast<float>(nextCol) * uvScaleX, static_cast<float>(nextRow) * uvScaleY};
        sp.flipbookBlendFactor = blendFrac;
        sp.softFadeMeters = em.softFadeMeters;
        sp.lightingInfluence = em.lightingInfluence;
        sp.fogInfluence = em.fogInfluence;
        sp.orientation = pt.orientation;
        sp.meshScale = em.meshScale;
        sp.renderMode = em.renderMode;
        sp.blendMode = em.blendMode;
        sp.proceduralShape = em.proceduralShape;
        sp.meshShape = em.meshShape;
        sp.customMeshAssetGuid = em.customMeshAssetGuid;
        sp.textureSlotIndex = em.textureSlotIndex;
        sp.instanceOrderId = slot.orderId;
        sp.emitterIndex = static_cast<std::uint32_t>(eIdx);
        sp.birthSeq = pt.birthSeq;
        if (em.softFadeMeters > 1e-4f) snapshot_.hasSoftVfx = true;
        snapshot_.particles.push_back(sp);

        growBounds(worldCenter, 0.5f * std::max(width, height));
      }
    }
  }

  snapshot_.liveParticles = static_cast<std::uint32_t>(snapshot_.particles.size());
  snapshot_.cpuLiveParticles = snapshot_.liveParticles;
  snapshot_.worldBoundsMin = bMin;
  snapshot_.worldBoundsMax = bMax;
}

VfxSimulationSnapshot VfxEvaluator::evaluateProgramAtTick(const asset_system::VfxProgram& program,
                                                          std::uint32_t targetTick, const VfxTransform& transform,
                                                          std::optional<std::uint32_t> seedOverride) {
  VfxEvaluator eval;
  const auto handle = eval.spawnInstance(&program, 1U, transform, false,
                                         seedOverride.value_or(program.defaultSeed), seedOverride.has_value());
  if (!handle.has_value()) return {};
  eval.stepExactTicks(targetTick + 1U);
  return eval.snapshot();
}

std::uint64_t VfxEvaluator::computeEmitterTrajectoryHash(const VfxSimulationSnapshot& snapshot,
                                                         std::uint32_t emitterIndex) noexcept {
  std::uint64_t hash = 14695981039346656037ULL;
  auto mixBytes = [&](const void* ptr, std::size_t n) {
    const auto* bytes = static_cast<const std::uint8_t*>(ptr);
    for (std::size_t i = 0U; i < n; ++i) {
      hash ^= bytes[i];
      hash *= 1099511628211ULL;
    }
  };
  for (const auto& p : snapshot.particles) {
    if (p.emitterIndex != emitterIndex) continue;
    mixBytes(&p.birthSeq, sizeof(p.birthSeq));
    mixBytes(p.center.data(), sizeof(p.center));
    mixBytes(p.velocity.data(), sizeof(p.velocity));
    mixBytes(&p.width, sizeof(p.width));
    mixBytes(&p.height, sizeof(p.height));
    mixBytes(p.rgb.data(), sizeof(p.rgb));
    mixBytes(&p.alpha, sizeof(p.alpha));
  }
  return hash;
}

}  // namespace atlantis::runtime
