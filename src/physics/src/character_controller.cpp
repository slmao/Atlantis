#include "character_controller.h"

#include "shape_cooking.h"

#include <algorithm>
#include <cmath>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Physics/Collision/Shape/CapsuleShape.h>
#include <Jolt/Physics/Collision/Shape/RotatedTranslatedShape.h>
#endif

namespace atlantis::physics::detail {

namespace {

constexpr float kMinCylinderHalfHeight = 0.01f;
constexpr float kInnerShapeScaleFraction = 0.9f;
constexpr float kMaxAllowedSlopeRadians = 1.55334303f;  // 89 deg

[[nodiscard]] bool isFinite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool isFinite4(const std::array<float, 4>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]) && std::isfinite(v[3]);
}

[[nodiscard]] bool hasNonZeroQuat(const std::array<float, 4>& q) noexcept {
  if (!isFinite4(q)) return false;
  const double lenSq = static_cast<double>(q[0]) * q[0] + static_cast<double>(q[1]) * q[1] +
                       static_cast<double>(q[2]) * q[2] + static_cast<double>(q[3]) * q[3];
  return lenSq > 1e-12;
}

}  // namespace

Result<bool, PhysicsError> validateCharacterCreateDesc(const CharacterCreateDesc& desc) {
  using R = Result<bool, PhysicsError>;
  if (!isFinite3(desc.position)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character position must be finite."});
  }
  if (!hasNonZeroQuat(desc.rotation)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character rotation must be a finite non-zero quaternion."});
  }
  if (!std::isfinite(desc.radius) || !(desc.radius > 0.0f)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character radius must be finite and > 0."});
  }
  const float minHeight = 2.0f * (desc.radius + kMinCylinderHalfHeight);
  if (!std::isfinite(desc.height) || desc.height < minHeight) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Character height must be finite and >= 2 * (radius + 0.01)."});
  }
  if (!std::isfinite(desc.mass) || !(desc.mass > 0.0f)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character mass must be finite and > 0."});
  }
  if (!std::isfinite(desc.maxStrength) || desc.maxStrength < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character maxStrength must be finite and >= 0."});
  }
  if (!std::isfinite(desc.maxSlopeRadians) || !(desc.maxSlopeRadians > 0.0f) ||
      desc.maxSlopeRadians > kMaxAllowedSlopeRadians) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Character maxSlopeRadians must be in (0, 89 deg]."});
  }
  if (!std::isfinite(desc.maxStepHeight) || desc.maxStepHeight < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character maxStepHeight must be finite and >= 0."});
  }
  if (!std::isfinite(desc.stickToFloorStepDown) || desc.stickToFloorStepDown < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Character stickToFloorStepDown must be finite and >= 0."});
  }
  if (!std::isfinite(desc.characterPadding) || desc.characterPadding < 0.0f || desc.characterPadding > 0.25f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Character padding must be finite and in [0, 0.25]."});
  }
  if (!std::isfinite(desc.predictiveContactDistance) || desc.predictiveContactDistance < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Character predictiveContactDistance must be finite and >= 0."});
  }
  if (!std::isfinite(desc.penetrationRecoverySpeed) || desc.penetrationRecoverySpeed < 0.0f ||
      desc.penetrationRecoverySpeed > 1.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Character penetrationRecoverySpeed must be in [0, 1]."});
  }
  if (desc.layerBits == 0u) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character layerBits must be non-zero."});
  }
  constexpr std::uint32_t kKnownFlags = toMask(CharacterCreateFlags::EnableInnerBody) |
                                        toMask(CharacterCreateFlags::EnhancedInternalEdgeRemoval) |
                                        toMask(CharacterCreateFlags::InheritGroundVelocity) |
                                        toMask(CharacterCreateFlags::PushDynamicBodies) |
                                        toMask(CharacterCreateFlags::SyncTransformToWorld);
  if ((desc.flags & ~kKnownFlags) != 0u) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character create flags contain unknown bits."});
  }
  return R::Ok(true);
}

Result<bool, PhysicsError> validateCharacterControlInput(const CharacterControlInput& ctrl) {
  using R = Result<bool, PhysicsError>;
  if (!ctrl.character.isValid()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "CharacterControlInput handle is invalid."});
  }
  if (!isFinite3(ctrl.desiredVelocity)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character desiredVelocity must be finite."});
  }
  if (!isFinite3(ctrl.rootMotionDelta)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character rootMotionDelta must be finite."});
  }
  const bool applyRot = (ctrl.flags & toMask(CharacterControlFlags::ApplyRotation)) != 0u;
  if (applyRot && !hasNonZeroQuat(ctrl.facingRotation)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Character facingRotation must be finite non-zero when ApplyRotation is set."});
  }
  if (!std::isfinite(ctrl.gravityFactor)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character gravityFactor must be finite."});
  }
  if (!std::isfinite(ctrl.airControl) || ctrl.airControl < 0.0f || ctrl.airControl > 1.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character airControl must be in [0, 1]."});
  }
  if (!std::isfinite(ctrl.jumpSpeed) || ctrl.jumpSpeed < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character jumpSpeed must be finite and >= 0."});
  }
  if (!std::isfinite(ctrl.coyoteTime) || ctrl.coyoteTime < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character coyoteTime must be finite and >= 0."});
  }
  if (!std::isfinite(ctrl.jumpBufferTime) || ctrl.jumpBufferTime < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character jumpBufferTime must be finite and >= 0."});
  }
  constexpr std::uint32_t kKnownFlags = toMask(CharacterControlFlags::JumpPressed) |
                                        toMask(CharacterControlFlags::JumpHeld) |
                                        toMask(CharacterControlFlags::UseRootMotion) |
                                        toMask(CharacterControlFlags::RootMotionIncludeY) |
                                        toMask(CharacterControlFlags::ApplyRotation) |
                                        toMask(CharacterControlFlags::DisableStepUp) |
                                        toMask(CharacterControlFlags::DisableStickToFloor) |
                                        toMask(CharacterControlFlags::OverrideVerticalVelocity);
  if ((ctrl.flags & ~kKnownFlags) != 0u) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character control flags contain unknown bits."});
  }
  return R::Ok(true);
}

Result<bool, PhysicsError> validateCharacterTeleportDesc(const CharacterTeleportDesc& teleport) {
  using R = Result<bool, PhysicsError>;
  if (!teleport.character.isValid()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "CharacterTeleportDesc handle is invalid."});
  }
  if (!isFinite3(teleport.position)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character teleport position must be finite."});
  }
  if (!isFinite3(teleport.linearVelocity)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character teleport linearVelocity must be finite."});
  }
  const bool applyRot = (teleport.flags & toMask(CharacterTeleportFlags::ApplyRotation)) != 0u;
  if (applyRot && !hasNonZeroQuat(teleport.rotation)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Character teleport rotation must be finite non-zero when ApplyRotation is set."});
  }
  constexpr std::uint32_t kKnownFlags = toMask(CharacterTeleportFlags::ClearVelocity) |
                                        toMask(CharacterTeleportFlags::ApplyRotation) |
                                        toMask(CharacterTeleportFlags::ResetTimers);
  if ((teleport.flags & ~kKnownFlags) != 0u) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Character teleport flags contain unknown bits."});
  }
  return R::Ok(true);
}

#if ATLANTIS_PHYSICS_HAS_JOLT

Result<CharacterCapsuleShapes, PhysicsError> createFeetAnchoredCapsuleShapes(float radius, float height) {
  using R = Result<CharacterCapsuleShapes, PhysicsError>;
  const float halfHeight = std::max(kMinCylinderHalfHeight, (height - 2.0f * radius) * 0.5f);
  const float centerY = halfHeight + radius;

  JPH::CapsuleShapeSettings outerCap(halfHeight, radius);
  outerCap.SetEmbedded();
  const auto outerCapRes = outerCap.Create();
  if (outerCapRes.HasError()) {
    return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                               std::string("Outer character capsule creation failed: ") + outerCapRes.GetError().c_str()});
  }
  JPH::RotatedTranslatedShapeSettings outerRt(JPH::Vec3(0.0f, centerY, 0.0f), JPH::Quat::sIdentity(), outerCapRes.Get());
  outerRt.SetEmbedded();
  const auto outerRtRes = outerRt.Create();
  if (outerRtRes.HasError()) {
    return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                               std::string("Outer character RotatedTranslatedShape failed: ") +
                                   outerRtRes.GetError().c_str()});
  }

  const float innerHalfHeight = std::max(0.005f, halfHeight * kInnerShapeScaleFraction);
  const float innerRadius = std::max(0.005f, radius * kInnerShapeScaleFraction);
  JPH::CapsuleShapeSettings innerCap(innerHalfHeight, innerRadius);
  innerCap.SetEmbedded();
  const auto innerCapRes = innerCap.Create();
  if (innerCapRes.HasError()) {
    return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                               std::string("Inner character capsule creation failed: ") + innerCapRes.GetError().c_str()});
  }
  JPH::RotatedTranslatedShapeSettings innerRt(JPH::Vec3(0.0f, centerY, 0.0f), JPH::Quat::sIdentity(), innerCapRes.Get());
  innerRt.SetEmbedded();
  const auto innerRtRes = innerRt.Create();
  if (innerRtRes.HasError()) {
    return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                               std::string("Inner character RotatedTranslatedShape failed: ") +
                                   innerRtRes.GetError().c_str()});
  }

  return R::Ok(CharacterCapsuleShapes{outerRtRes.Get(), innerRtRes.Get()});
}

CharacterGroundState toAtlantisGroundState(JPH::CharacterBase::EGroundState state) noexcept {
  switch (state) {
    case JPH::CharacterBase::EGroundState::OnGround:
      return CharacterGroundState::OnGround;
    case JPH::CharacterBase::EGroundState::OnSteepGround:
      return CharacterGroundState::OnSteepGround;
    case JPH::CharacterBase::EGroundState::NotSupported:
      return CharacterGroundState::NotSupported;
    case JPH::CharacterBase::EGroundState::InAir:
      return CharacterGroundState::InAir;
  }
  return CharacterGroundState::InAir;
}

void appendCharacterDebugWireframe(const JPH::CharacterVirtual& character,
                                   float radius,
                                   float height,
                                   std::uint32_t maxTotalSegments,
                                   std::vector<DebugLineSegment>& outSegments) {
  (void)radius;
  (void)height;
  const JPH::Shape* shape = character.GetShape();
  if (shape == nullptr || outSegments.size() >= maxTotalSegments) return;

  constexpr std::array<float, 4> kGroundedColor = {0.10f, 0.96f, 0.86f, 1.00f};
  constexpr std::array<float, 4> kSteepColor = {1.00f, 0.56f, 0.14f, 1.00f};
  constexpr std::array<float, 4> kAirColor = {1.00f, 0.90f, 0.20f, 1.00f};
  constexpr std::array<float, 4> kNormalColor = {0.35f, 1.00f, 0.35f, 1.00f};

  std::array<float, 4> color = kAirColor;
  const auto gs = character.GetGroundState();
  if (gs == JPH::CharacterBase::EGroundState::OnGround) {
    color = kGroundedColor;
  } else if (gs == JPH::CharacterBase::EGroundState::OnSteepGround) {
    color = kSteepColor;
  }

  appendJoltShapeWireframe(shape, character.GetCenterOfMassTransform(), JPH::Vec3::sOne(), color, maxTotalSegments,
                           outSegments);

  if (character.IsSupported() && outSegments.size() + 1u <= maxTotalSegments) {
    const JPH::RVec3 gp = character.GetGroundPosition();
    const JPH::Vec3 gn = character.GetGroundNormal();
    constexpr float kNormalLen = 0.40f;
    const std::array<float, 3> a{static_cast<float>(gp.GetX()), static_cast<float>(gp.GetY()),
                                 static_cast<float>(gp.GetZ())};
    const std::array<float, 3> b{a[0] + gn.GetX() * kNormalLen, a[1] + gn.GetY() * kNormalLen,
                                 a[2] + gn.GetZ() * kNormalLen};
    outSegments.push_back(DebugLineSegment{a, b, kNormalColor});
  }
}

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace atlantis::physics::detail
