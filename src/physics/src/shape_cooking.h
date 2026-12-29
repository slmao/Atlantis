#pragma once

#include <atlantis/physics/physics_types.h>
#include <atlantis/result.h>

#include <array>
#include <cstdint>
#include <span>
#include <vector>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Jolt.h>
#include <Jolt/Physics/Collision/Shape/Shape.h>
#endif

namespace atlantis::physics::detail {

inline constexpr std::size_t kShapeBlobHeaderBytes = 104u;
inline constexpr std::uint32_t kShapeBlobSchemaVersion = 1u;
inline constexpr std::uint32_t kShapeBlobFlagDynamicCompatible = 1u << 0;

[[nodiscard]] bool isValidPositiveScaleForShape(ShapeKind kind, const std::array<float, 3>& scale) noexcept;

#if ATLANTIS_PHYSICS_HAS_JOLT

[[nodiscard]] Result<JPH::ShapeRefC, PhysicsError> restoreJoltShapeFromBlob(
    std::span<const std::uint8_t> blob, ShapeBlobInfo* outInfo = nullptr);

[[nodiscard]] Result<JPH::ShapeRefC, PhysicsError> wrapShapeWithScaleAndLocalCenter(
    const JPH::Shape* baseShape,
    ShapeKind kind,
    const std::array<float, 3>& localCenter,
    const std::array<float, 3>& scale);

void appendJoltShapeWireframe(const JPH::Shape* shape,
                              const JPH::RMat44& comWorldTransform,
                              const JPH::Vec3& scale,
                              const std::array<float, 4>& color,
                              std::uint32_t maxTotalSegments,
                              std::vector<DebugLineSegment>& outSegments);

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace atlantis::physics::detail
