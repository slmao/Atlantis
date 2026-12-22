#include <atlantis/renderer/mesh_lod.h>

#include <algorithm>
#include <cmath>

namespace atlantis::renderer {

float computeProjectedScreenHeight(const std::optional<MeshLocalBounds>& localBounds,
                                   const std::array<float, 16>& objectToWorld,
                                   const std::array<float, 3>& cameraWorldPosition,
                                   float projectionYScale,
                                   float boundingRadiusOverride) noexcept {
  std::array<float, 3> localCenter{0.0f, 0.0f, 0.0f};
  float localRadius = 1.0f;
  if (localBounds.has_value()) {
    const auto& mn = localBounds->minimum;
    const auto& mx = localBounds->maximum;
    localCenter = {
        (mn[0] + mx[0]) * 0.5f,
        (mn[1] + mx[1]) * 0.5f,
        (mn[2] + mx[2]) * 0.5f,
    };
    const float hx = (mx[0] - mn[0]) * 0.5f;
    const float hy = (mx[1] - mn[1]) * 0.5f;
    const float hz = (mx[2] - mn[2]) * 0.5f;
    localRadius = std::sqrt(hx * hx + hy * hy + hz * hz);
  }
  if (std::isfinite(boundingRadiusOverride) && boundingRadiusOverride > 0.0f) {
    localRadius = boundingRadiusOverride;
  }

  const float wx = objectToWorld[0] * localCenter[0] + objectToWorld[4] * localCenter[1] +
                   objectToWorld[8] * localCenter[2] + objectToWorld[12];
  const float wy = objectToWorld[1] * localCenter[0] + objectToWorld[5] * localCenter[1] +
                   objectToWorld[9] * localCenter[2] + objectToWorld[13];
  const float wz = objectToWorld[2] * localCenter[0] + objectToWorld[6] * localCenter[1] +
                   objectToWorld[10] * localCenter[2] + objectToWorld[14];

  const float sx2 = objectToWorld[0] * objectToWorld[0] + objectToWorld[1] * objectToWorld[1] +
                    objectToWorld[2] * objectToWorld[2];
  const float sy2 = objectToWorld[4] * objectToWorld[4] + objectToWorld[5] * objectToWorld[5] +
                    objectToWorld[6] * objectToWorld[6];
  const float sz2 = objectToWorld[8] * objectToWorld[8] + objectToWorld[9] * objectToWorld[9] +
                    objectToWorld[10] * objectToWorld[10];
  const float maxScale = std::sqrt(std::max({sx2, sy2, sz2}));
  const float worldRadius = localRadius * maxScale;
  const float absProjY = std::isfinite(projectionYScale) ? std::fabs(projectionYScale) : 1.0f;
  if (!std::isfinite(worldRadius) || worldRadius <= 0.0f) {
    return 1.0f;
  }

  const float dx = wx - cameraWorldPosition[0];
  const float dy = wy - cameraWorldPosition[1];
  const float dz = wz - cameraWorldPosition[2];
  const float dist = std::sqrt(dx * dx + dy * dy + dz * dz);
  if (!std::isfinite(dist) || dist <= worldRadius) {
    return std::clamp(std::max(1.0f, absProjY), 1.0f, 1000.0f);
  }

  const float screenHeight = (worldRadius * absProjY) / std::max(dist, 1e-4f);
  if (!std::isfinite(screenHeight)) return 1.0f;
  return std::clamp(screenHeight, 0.0f, 1000.0f);
}

LodSelectionResult selectMeshLod(const MeshLodGroup& group,
                                 const std::optional<MeshLocalBounds>& localBounds,
                                 const std::array<float, 16>& objectToWorld,
                                 const LodCameraParams& camera,
                                 std::uint8_t* hysteresisSlot,
                                 bool isShadow) noexcept {
  if (group.levelCount == 0U) {
    return {};
  }
  const std::uint32_t count = std::min(group.levelCount, kMaxMeshLodLevels);

  if (camera.forcedLod >= 0) {
    const auto forcedIdx =
        static_cast<std::uint32_t>(std::min<std::int32_t>(camera.forcedLod, static_cast<std::int32_t>(count - 1U)));
    if (!isShadow && hysteresisSlot != nullptr) {
      *hysteresisSlot = static_cast<std::uint8_t>(forcedIdx);
    }
    return LodSelectionResult{
        .mesh = group.levels[forcedIdx].mesh,
        .skinBuffer = group.levels[forcedIdx].skinBuffer,
        .lodIndex = static_cast<std::uint8_t>(forcedIdx),
        .culled = false,
    };
  }

  const float rawHeight = computeProjectedScreenHeight(
      localBounds, objectToWorld, camera.cameraWorldPosition, camera.projectionYScale, group.boundingRadiusOverride);
  const float clampedBias = std::isfinite(camera.lodBias) ? std::clamp(camera.lodBias, -8.0f, 8.0f) : 0.0f;
  const float effectiveHeight = rawHeight * std::exp2(-clampedBias);

  if (std::isfinite(group.cullScreenHeight) && group.cullScreenHeight > 0.0f &&
      effectiveHeight < group.cullScreenHeight) {
    return LodSelectionResult{.mesh = nullptr, .skinBuffer = nullptr, .lodIndex = 0, .culled = true};
  }

  const bool useHysteresis = !isShadow && hysteresisSlot != nullptr && *hysteresisSlot < count &&
                             std::isfinite(group.hysteresis) && group.hysteresis > 0.0f;
  const std::uint32_t prev = useHysteresis ? static_cast<std::uint32_t>(*hysteresisSlot) : 0U;

  std::uint32_t selected = count - 1U;
  for (std::uint32_t i = 0; i < count; ++i) {
    float threshold = group.levels[i].minScreenHeight;
    if (useHysteresis) {
      if (i < prev) {
        threshold += group.hysteresis;
      } else {
        threshold = std::max(0.0f, threshold - group.hysteresis);
      }
    }
    if (effectiveHeight >= threshold) {
      selected = i;
      break;
    }
  }

  if (!isShadow && hysteresisSlot != nullptr) {
    *hysteresisSlot = static_cast<std::uint8_t>(selected);
  }
  if (isShadow && group.shadowLodBias > 0U) {
    selected = std::min(selected + group.shadowLodBias, count - 1U);
  }

  return LodSelectionResult{
      .mesh = group.levels[selected].mesh,
      .skinBuffer = group.levels[selected].skinBuffer,
      .lodIndex = static_cast<std::uint8_t>(selected),
      .culled = false,
  };
}

}  // namespace atlantis::renderer
