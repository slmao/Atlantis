#pragma once

#include <atlantis/physics/physics_types.h>
#include <atlantis/result.h>

#include <array>
#include <cstdint>
#include <vector>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Jolt.h>
#include <Jolt/Physics/Character/CharacterVirtual.h>
#include <Jolt/Physics/Collision/Shape/Shape.h>
#endif

namespace atlantis::physics::detail {

[[nodiscard]] Result<bool, PhysicsError> validateCharacterCreateDesc(const CharacterCreateDesc& desc);
[[nodiscard]] Result<bool, PhysicsError> validateCharacterControlInput(const CharacterControlInput& ctrl);
[[nodiscard]] Result<bool, PhysicsError> validateCharacterTeleportDesc(const CharacterTeleportDesc& teleport);

#if ATLANTIS_PHYSICS_HAS_JOLT

struct CharacterCapsuleShapes {
  JPH::ShapeRefC outerShape;
  JPH::ShapeRefC innerShape;
};

// Builds feet-anchored outer capsule (bottom at y=0) and 0.9x inner proxy capsule (ADR 0388 D1).
[[nodiscard]] Result<CharacterCapsuleShapes, PhysicsError> createFeetAnchoredCapsuleShapes(
    float radius, float height);

[[nodiscard]] CharacterGroundState toAtlantisGroundState(JPH::CharacterBase::EGroundState state) noexcept;

void appendCharacterDebugWireframe(const JPH::CharacterVirtual& character,
                                   float radius,
                                   float height,
                                   std::uint32_t maxTotalSegments,
                                   std::vector<DebugLineSegment>& outSegments);

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace atlantis::physics::detail
