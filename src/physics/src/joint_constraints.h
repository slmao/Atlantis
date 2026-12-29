#pragma once

#include <atlantis/physics/physics_types.h>
#include <atlantis/result.h>

#include <cstdint>
#include <vector>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Jolt.h>
#include <Jolt/Physics/Body/Body.h>
#include <Jolt/Physics/Constraints/TwoBodyConstraint.h>
#endif

namespace atlantis::physics::detail {

[[nodiscard]] inline std::uint64_t makeBodyPairKey(std::uint32_t rawIdA, std::uint32_t rawIdB) noexcept {
  const std::uint32_t lo = rawIdA < rawIdB ? rawIdA : rawIdB;
  const std::uint32_t hi = rawIdA < rawIdB ? rawIdB : rawIdA;
  return (static_cast<std::uint64_t>(lo) << 32u) | static_cast<std::uint64_t>(hi);
}

[[nodiscard]] Result<bool, PhysicsError> validateJointCreateDesc(const JointCreateDesc& desc);
[[nodiscard]] Result<bool, PhysicsError> validateJointControlInput(const JointControlInput& ctrl, JointKind kind);

#if ATLANTIS_PHYSICS_HAS_JOLT

[[nodiscard]] Result<JPH::Ref<JPH::TwoBodyConstraint>, PhysicsError> createJoltTwoBodyConstraint(
    const JointCreateDesc& desc,
    JPH::Body& bodyA,
    bool bodyAIsWorld,
    JPH::Body& bodyB,
    std::uint32_t constraintPriority);

void applyJoltJointControl(JPH::TwoBodyConstraint& constraint,
                           JointKind kind,
                           const JointControlInput& ctrl);

// Evaluates current angle/distance/forces and breaks the constraint if force or torque exceeds positive thresholds.
// Returns true iff the joint broke during this step.
[[nodiscard]] bool evaluateJoltJointStateAndBreak(JPH::TwoBodyConstraint& constraint,
                                                  JointKind kind,
                                                  float fixedDt,
                                                  float breakForce,
                                                  float breakTorque,
                                                  bool& ioBroken,
                                                  JointState& ioState);

void appendJointDebugWireframe(const JPH::TwoBodyConstraint& constraint,
                               JointKind kind,
                               bool broken,
                               std::uint32_t maxTotalSegments,
                               std::vector<DebugLineSegment>& outSegments);

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace atlantis::physics::detail
