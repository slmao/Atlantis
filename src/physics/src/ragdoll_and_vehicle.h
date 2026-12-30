#pragma once

#include <atlantis/physics/physics_types.h>
#include <atlantis/result.h>

#include <cstdint>
#include <functional>
#include <vector>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Jolt.h>
#include <Jolt/Physics/Body/Body.h>
#include <Jolt/Physics/Body/BodyFilter.h>
#include <Jolt/Physics/Collision/GroupFilter.h>
#include <Jolt/Physics/PhysicsSystem.h>
#include <Jolt/Physics/Ragdoll/Ragdoll.h>
#include <Jolt/Physics/Vehicle/VehicleCollisionTester.h>
#include <Jolt/Physics/Vehicle/VehicleConstraint.h>
#endif

namespace atlantis::physics::detail {

[[nodiscard]] Result<bool, PhysicsError> validateRagdollCreateDesc(const RagdollCreateDesc& desc);
[[nodiscard]] Result<bool, PhysicsError> validateRagdollControlInput(const RagdollControlInput& ctrl,
                                                                     std::uint32_t partCount);
[[nodiscard]] Result<bool, PhysicsError> validateVehicleCreateDesc(const VehicleCreateDesc& desc);
[[nodiscard]] Result<bool, PhysicsError> validateVehicleControlInput(const VehicleControlInput& ctrl);

#if ATLANTIS_PHYSICS_HAS_JOLT

[[nodiscard]] Result<JPH::Ref<JPH::RagdollSettings>, PhysicsError> buildJoltRagdollSettings(
    const RagdollCreateDesc& desc,
    JPH::ObjectLayer movingLayer,
    const JPH::GroupFilter* groupFilter,
    std::uint32_t baseConstraintPriority);

void applyJoltRagdollModeAndPose(JPH::Ragdoll& ragdoll,
                                 JPH::PhysicsSystem& system,
                                 RagdollMode& ioMode,
                                 bool& ioInPhysicsSystem,
                                 const RagdollControlInput& ctrl,
                                 std::vector<RagdollPartPose>& ioTargetPoses);

void snapshotJoltRagdollPoses(const JPH::Ragdoll& ragdoll,
                              const JPH::PhysicsSystem& system,
                              bool inPhysicsSystem,
                              RagdollHandle handle,
                              const std::vector<EntityRef>& partEntities,
                              std::vector<RagdollPartState>& outStates);

void appendRagdollJointDebugWireframe(const JPH::Ragdoll& ragdoll,
                                      std::uint32_t maxSegments,
                                      std::vector<DebugLineSegment>& outSegments);

struct BuiltJoltVehicle {
  JPH::Ref<JPH::VehicleConstraint> constraint;
  JPH::Ref<JPH::VehicleCollisionTester> collisionTester;
};

[[nodiscard]] Result<BuiltJoltVehicle, PhysicsError> buildJoltVehicleConstraint(
    const VehicleCreateDesc& desc,
    JPH::Body& chassisBody,
    JPH::ObjectLayer movingLayer,
    const JPH::BodyFilter* wheelBodyFilter,
    std::uint32_t constraintPriority);

void applyJoltVehicleControl(JPH::VehicleConstraint& constraint,
                             JPH::PhysicsSystem& system,
                             const VehicleControlInput& ctrl);

using ResolveContactEntityFn = std::function<EntityRef(JPH::BodyID)>;

void snapshotJoltVehicleState(const JPH::VehicleConstraint& constraint,
                              VehicleHandle handle,
                              BodyHandle chassisHandle,
                              EntityRef chassisEntity,
                              std::uint32_t tagId,
                              const std::vector<EntityRef>& wheelEntities,
                              const ResolveContactEntityFn& resolveContactEntity,
                              VehicleState& outState,
                              std::vector<VehicleWheelState>& outWheels);

void appendVehicleDebugWireframe(const JPH::VehicleConstraint& constraint,
                                 std::uint32_t maxSegments,
                                 std::vector<DebugLineSegment>& outSegments);

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace atlantis::physics::detail
