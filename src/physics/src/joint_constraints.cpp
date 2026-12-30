#include "joint_constraints.h"

#include <algorithm>
#include <array>
#include <cfloat>
#include <cmath>
#include <limits>
#include <string>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Physics/Collision/Shape/Shape.h>
#include <Jolt/Physics/Constraints/DistanceConstraint.h>
#include <Jolt/Physics/Constraints/FixedConstraint.h>
#include <Jolt/Physics/Constraints/HingeConstraint.h>
#include <Jolt/Physics/Constraints/SixDOFConstraint.h>
#endif

namespace atlantis::physics::detail {

namespace {

constexpr float kPi = 3.14159265358979323846f;
constexpr float kMinAxisLenSq = 1e-10f;
constexpr float kLimitEps = 1e-4f;

[[nodiscard]] bool isFinite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool isFinite4(const std::array<float, 4>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]) && std::isfinite(v[3]);
}

[[nodiscard]] bool tryNormalize3(const std::array<float, 3>& v, std::array<float, 3>& out) noexcept {
  if (!isFinite3(v)) return false;
  const float lenSq = v[0] * v[0] + v[1] * v[1] + v[2] * v[2];
  if (!(lenSq > kMinAxisLenSq)) return false;
  const float inv = 1.0f / std::sqrt(lenSq);
  out = {v[0] * inv, v[1] * inv, v[2] * inv};
  return true;
}

[[nodiscard]] bool tryResolveOrthonormalPair(const std::array<float, 3>& rawAxis,
                                             const std::array<float, 3>& rawNormal,
                                             std::array<float, 3>& outAxis,
                                             std::array<float, 3>& outNormal) noexcept {
  if (!tryNormalize3(rawAxis, outAxis)) return false;
  if (!isFinite3(rawNormal)) return false;
  const float nLenSq = rawNormal[0] * rawNormal[0] + rawNormal[1] * rawNormal[1] + rawNormal[2] * rawNormal[2];
  std::array<float, 3> cand{};
  if (nLenSq > kMinAxisLenSq) {
    // Gram-Schmidt orthogonalize user-supplied normal against primary axis.
    const float dot = rawNormal[0] * outAxis[0] + rawNormal[1] * outAxis[1] + rawNormal[2] * outAxis[2];
    cand = {rawNormal[0] - dot * outAxis[0], rawNormal[1] - dot * outAxis[1], rawNormal[2] - dot * outAxis[2]};
    if (!tryNormalize3(cand, outNormal)) return false;
    return true;
  }
  // Pick a deterministic perpendicular vector when normal is omitted (zero).
  const std::array<float, 3> ref = (std::fabs(outAxis[0]) < 0.9f) ? std::array<float, 3>{1.0f, 0.0f, 0.0f}
                                                                  : std::array<float, 3>{0.0f, 1.0f, 0.0f};
  cand = {
      outAxis[1] * ref[2] - outAxis[2] * ref[1],
      outAxis[2] * ref[0] - outAxis[0] * ref[2],
      outAxis[0] * ref[1] - outAxis[1] * ref[0],
  };
  return tryNormalize3(cand, outNormal);
}

[[nodiscard]] bool isValidSpringMode(JointSpringMode m) noexcept {
  return m == JointSpringMode::FrequencyAndDamping || m == JointSpringMode::StiffnessAndDamping ||
         m == JointSpringMode::MassNormalizedStiffnessAndDamping;
}

[[nodiscard]] bool isValidMotorState(JointMotorState s) noexcept {
  return s == JointMotorState::Off || s == JointMotorState::Velocity || s == JointMotorState::Position ||
         s == JointMotorState::PositionAndVelocity;
}

#if ATLANTIS_PHYSICS_HAS_JOLT

[[nodiscard]] JPH::ESpringMode toJoltSpringMode(JointSpringMode m) noexcept {
  switch (m) {
    case JointSpringMode::StiffnessAndDamping:
      return JPH::ESpringMode::StiffnessAndDamping;
    case JointSpringMode::MassNormalizedStiffnessAndDamping:
      return JPH::ESpringMode::MassNormalizedStiffnessAndDamping;
    case JointSpringMode::FrequencyAndDamping:
    default:
      return JPH::ESpringMode::FrequencyAndDamping;
  }
}

[[nodiscard]] JPH::EMotorState toJoltMotorState(JointMotorState s) noexcept {
  switch (s) {
    case JointMotorState::Velocity:
      return JPH::EMotorState::Velocity;
    case JointMotorState::Position:
      return JPH::EMotorState::Position;
    case JointMotorState::PositionAndVelocity:
      return JPH::EMotorState::PositionAndVelocity;
    case JointMotorState::Off:
    default:
      return JPH::EMotorState::Off;
  }
}

[[nodiscard]] JPH::Vec3 toComLocalPoint(const std::array<float, 3>& entityLocal,
                                        const JPH::Body& body,
                                        bool bodyIsWorld) noexcept {
  const JPH::Vec3 p(entityLocal[0], entityLocal[1], entityLocal[2]);
  if (bodyIsWorld) return p;
  const JPH::Shape* shape = body.GetShape();
  return shape != nullptr ? (p - shape->GetCenterOfMass()) : p;
}

[[nodiscard]] JPH::RVec3 toWorldPointFromEntityLocal(const std::array<float, 3>& entityLocal,
                                                     const JPH::Body& body,
                                                     bool bodyIsWorld) noexcept {
  const JPH::Vec3 p(entityLocal[0], entityLocal[1], entityLocal[2]);
  if (bodyIsWorld) return JPH::RVec3(p);
  return body.GetWorldTransform() * p;
}

[[nodiscard]] JPH::MotorSettings buildMotorSettings(JointSpringMode mode,
                                                    float frequency,
                                                    float damping,
                                                    float maxForce,
                                                    float maxTorque) noexcept {
  JPH::MotorSettings ms(toJoltSpringMode(mode), frequency, damping);
  if (maxForce > 0.0f) ms.SetForceLimit(maxForce);
  if (maxTorque > 0.0f) ms.SetTorqueLimit(maxTorque);
  return ms;
}

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace

Result<bool, PhysicsError> validateJointCreateDesc(const JointCreateDesc& desc) {
  using R = Result<bool, PhysicsError>;
  if (desc.kind != JointKind::Fixed && desc.kind != JointKind::Hinge && desc.kind != JointKind::Distance &&
      desc.kind != JointKind::SixDOF) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown JointKind."});
  }
  if (desc.space != JointSpace::LocalToEntity && desc.space != JointSpace::WorldSpace) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown JointSpace."});
  }
  if (!isValidSpringMode(desc.springMode)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown JointSpringMode."});
  }
  if (!isFinite3(desc.anchorA) || !isFinite3(desc.anchorB)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint anchor positions must be finite."});
  }
  if (!std::isfinite(desc.breakForce) || desc.breakForce < 0.0f || !std::isfinite(desc.breakTorque) ||
      desc.breakTorque < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint breakForce and breakTorque must be >= 0."});
  }
  if (!std::isfinite(desc.motorFrequency) || desc.motorFrequency < 0.0f || !std::isfinite(desc.motorDamping) ||
      desc.motorDamping < 0.0f || !std::isfinite(desc.motorMaxForce) || desc.motorMaxForce < 0.0f ||
      !std::isfinite(desc.motorMaxTorque) || desc.motorMaxTorque < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint motor parameters must be finite and >= 0."});
  }
  for (int i = 0; i < 3; ++i) {
    if (!std::isfinite(desc.springFrequency[i]) || desc.springFrequency[i] < 0.0f ||
        !std::isfinite(desc.springDamping[i]) || desc.springDamping[i] < 0.0f) {
      return R::Err(
          PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint spring frequency and damping must be finite and >= 0."});
    }
  }
  for (int i = 0; i < 6; ++i) {
    if (!std::isfinite(desc.maxFriction[i]) || desc.maxFriction[i] < 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint maxFriction entries must be finite and >= 0."});
    }
  }

  std::array<float, 3> axA{}, nrmA{}, axB{}, nrmB{};
  if (desc.kind == JointKind::Fixed) {
    const bool autoDetect = (desc.flags & toMask(JointCreateFlags::AutoDetectAnchor)) != 0u;
    if (!autoDetect) {
      if (!tryResolveOrthonormalPair(desc.axisA, desc.normalA, axA, nrmA) ||
          !tryResolveOrthonormalPair(desc.axisB, desc.normalB, axB, nrmB)) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Fixed joint axis/normal frames must be finite, non-zero, and non-collinear."});
      }
    }
  } else if (desc.kind == JointKind::Hinge) {
    if (!tryResolveOrthonormalPair(desc.axisA, desc.normalA, axA, nrmA) ||
        !tryResolveOrthonormalPair(desc.axisB, desc.normalB, axB, nrmB)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Hinge joint axis/normal vectors must be finite, non-zero, and non-collinear."});
    }
    const float lo = desc.limitsMin[0];
    const float hi = desc.limitsMax[0];
    if (!std::isfinite(lo) || !std::isfinite(hi)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Hinge limits must be finite."});
    }
    if (lo > 0.0f || lo < -kPi - kLimitEps || hi < 0.0f || hi > kPi + kLimitEps || lo > hi) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Hinge limits must satisfy -pi <= limitsMin <= 0 <= limitsMax <= pi."});
    }
    if (lo == hi && desc.springFrequency[0] <= 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Hinge limitsMin == limitsMax requires soft springFrequency > 0 (or use Fixed)."});
    }
  } else if (desc.kind == JointKind::Distance) {
    const float lo = desc.limitsMin[0];
    const float hi = desc.limitsMax[0];
    if (!std::isfinite(lo) || !std::isfinite(hi)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Distance joint min/max distance must be finite."});
    }
    if ((lo >= 0.0f || hi >= 0.0f) && (lo < 0.0f || hi < 0.0f || lo > hi)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Distance joint min/max must both be < 0 (auto) or satisfy 0 <= min <= max."});
    }
  } else if (desc.kind == JointKind::SixDOF) {
    if (!tryResolveOrthonormalPair(desc.axisA, desc.normalA, axA, nrmA) ||
        !tryResolveOrthonormalPair(desc.axisB, desc.normalB, axB, nrmB)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "SixDOF joint axis/normal frames must be finite, non-zero, and non-collinear."});
    }
    for (int i = 0; i < 6; ++i) {
      if (std::isnan(desc.limitsMin[i]) || std::isnan(desc.limitsMax[i])) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "SixDOF joint limits must not be NaN."});
      }
    }
  }
  return R::Ok(true);
}

Result<bool, PhysicsError> validateJointControlInput(const JointControlInput& ctrl, JointKind kind) {
  using R = Result<bool, PhysicsError>;
  if ((ctrl.flags & toMask(JointControlFlags::SetMotor)) != 0u) {
    const int count = (kind == JointKind::SixDOF) ? 6 : 1;
    for (int i = 0; i < count; ++i) {
      if (!isValidMotorState(ctrl.motorStates[i])) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Invalid JointMotorState."});
      }
    }
    if (!isFinite3(ctrl.targetLinearVelocity) || !isFinite3(ctrl.targetPosition) ||
        !isFinite3(ctrl.targetAngularVelocity) || !std::isfinite(ctrl.targetAngularScalar) ||
        !std::isfinite(ctrl.motorMaxTorqueOrForce) || ctrl.motorMaxTorqueOrForce < 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint motor targets must be finite."});
    }
    if (kind == JointKind::SixDOF) {
      const bool rotPosMotor = ctrl.motorStates[3] == JointMotorState::Position ||
                               ctrl.motorStates[3] == JointMotorState::PositionAndVelocity ||
                               ctrl.motorStates[4] == JointMotorState::Position ||
                               ctrl.motorStates[4] == JointMotorState::PositionAndVelocity ||
                               ctrl.motorStates[5] == JointMotorState::Position ||
                               ctrl.motorStates[5] == JointMotorState::PositionAndVelocity;
      if (rotPosMotor) {
        if (!isFinite4(ctrl.targetOrientation)) {
          return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "SixDOF targetOrientation must be finite."});
        }
        const float qLenSq = ctrl.targetOrientation[0] * ctrl.targetOrientation[0] +
                             ctrl.targetOrientation[1] * ctrl.targetOrientation[1] +
                             ctrl.targetOrientation[2] * ctrl.targetOrientation[2] +
                             ctrl.targetOrientation[3] * ctrl.targetOrientation[3];
        if (!(qLenSq > kMinAxisLenSq)) {
          return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "SixDOF targetOrientation must be non-zero."});
        }
      }
    }
  }
  if ((ctrl.flags & toMask(JointControlFlags::SetLimits)) != 0u) {
    if (!std::isfinite(ctrl.limitMin) || !std::isfinite(ctrl.limitMax)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint limitMin/limitMax must be finite."});
    }
    if (kind == JointKind::Hinge) {
      if (ctrl.limitMin > 0.0f || ctrl.limitMin < -kPi - kLimitEps || ctrl.limitMax < 0.0f ||
          ctrl.limitMax > kPi + kLimitEps || ctrl.limitMin > ctrl.limitMax) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Hinge SetLimits requires -pi <= limitMin <= 0 <= limitMax <= pi."});
      }
    } else if (kind == JointKind::Distance) {
      if (ctrl.limitMin < 0.0f || ctrl.limitMax < ctrl.limitMin) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Distance SetLimits requires 0 <= limitMin <= limitMax."});
      }
    }
  }
  if ((ctrl.flags & toMask(JointControlFlags::SetSpring)) != 0u) {
    if (!isValidSpringMode(ctrl.springMode) || !std::isfinite(ctrl.springFrequency) || ctrl.springFrequency < 0.0f ||
        !std::isfinite(ctrl.springDamping) || ctrl.springDamping < 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint SetSpring parameters must be finite >= 0."});
    }
  }
  if ((ctrl.flags & toMask(JointControlFlags::SetFriction)) != 0u) {
    if (!std::isfinite(ctrl.maxFrictionScalar) || ctrl.maxFrictionScalar < 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint maxFriction must be finite >= 0."});
    }
  }
  return R::Ok(true);
}

#if ATLANTIS_PHYSICS_HAS_JOLT

Result<JPH::Ref<JPH::TwoBodyConstraint>, PhysicsError> createJoltTwoBodyConstraint(
    const JointCreateDesc& desc,
    JPH::Body& bodyA,
    bool bodyAIsWorld,
    JPH::Body& bodyB,
    std::uint32_t constraintPriority) {
  using R = Result<JPH::Ref<JPH::TwoBodyConstraint>, PhysicsError>;
  const bool enabled = (desc.flags & toMask(JointCreateFlags::Enabled)) != 0u;
  const bool isWorldSpace = (desc.space == JointSpace::WorldSpace);
  const JPH::EConstraintSpace joltSpace =
      isWorldSpace ? JPH::EConstraintSpace::WorldSpace : JPH::EConstraintSpace::LocalToBodyCOM;

  std::array<float, 3> axA{1.0f, 0.0f, 0.0f}, nrmA{0.0f, 1.0f, 0.0f};
  std::array<float, 3> axB{1.0f, 0.0f, 0.0f}, nrmB{0.0f, 1.0f, 0.0f};
  (void)tryResolveOrthonormalPair(desc.axisA, desc.normalA, axA, nrmA);
  (void)tryResolveOrthonormalPair(desc.axisB, desc.normalB, axB, nrmB);

  const JPH::RVec3 p1 =
      isWorldSpace ? JPH::RVec3(desc.anchorA[0], desc.anchorA[1], desc.anchorA[2])
                   : JPH::RVec3(toComLocalPoint(desc.anchorA, bodyA, bodyAIsWorld));
  const JPH::RVec3 p2 =
      isWorldSpace ? JPH::RVec3(desc.anchorB[0], desc.anchorB[1], desc.anchorB[2])
                   : JPH::RVec3(toComLocalPoint(desc.anchorB, bodyB, /*bodyIsWorld=*/false));

  auto configureBase = [&](JPH::ConstraintSettings& s) {
    s.mEnabled = enabled;
    s.mConstraintPriority = constraintPriority;
    s.mNumVelocityStepsOverride = desc.velocityStepsOverride;
    s.mNumPositionStepsOverride = desc.positionStepsOverride;
  };

  if (desc.kind == JointKind::Fixed) {
    JPH::FixedConstraintSettings s;
    configureBase(s);
    const bool autoDetect = (desc.flags & toMask(JointCreateFlags::AutoDetectAnchor)) != 0u;
    if (autoDetect) {
      s.mSpace = JPH::EConstraintSpace::WorldSpace;
      s.mAutoDetectPoint = true;
    } else {
      s.mSpace = joltSpace;
      s.mAutoDetectPoint = false;
      s.mPoint1 = p1;
      s.mAxisX1 = JPH::Vec3(axA[0], axA[1], axA[2]);
      s.mAxisY1 = JPH::Vec3(nrmA[0], nrmA[1], nrmA[2]);
      s.mPoint2 = p2;
      s.mAxisX2 = JPH::Vec3(axB[0], axB[1], axB[2]);
      s.mAxisY2 = JPH::Vec3(nrmB[0], nrmB[1], nrmB[2]);
    }
    JPH::Ref<JPH::TwoBodyConstraint> c = s.Create(bodyA, bodyB);
    return R::Ok(c);
  }

  if (desc.kind == JointKind::Hinge) {
    JPH::HingeConstraintSettings s;
    configureBase(s);
    s.mSpace = joltSpace;
    s.mPoint1 = p1;
    s.mHingeAxis1 = JPH::Vec3(axA[0], axA[1], axA[2]);
    s.mNormalAxis1 = JPH::Vec3(nrmA[0], nrmA[1], nrmA[2]);
    s.mPoint2 = p2;
    s.mHingeAxis2 = JPH::Vec3(axB[0], axB[1], axB[2]);
    s.mNormalAxis2 = JPH::Vec3(nrmB[0], nrmB[1], nrmB[2]);
    s.mLimitsMin = std::clamp(desc.limitsMin[0], -JPH::JPH_PI, 0.0f);
    s.mLimitsMax = std::clamp(desc.limitsMax[0], 0.0f, JPH::JPH_PI);
    s.mLimitsSpringSettings =
        JPH::SpringSettings(toJoltSpringMode(desc.springMode), desc.springFrequency[0], desc.springDamping[0]);
    s.mMaxFrictionTorque = desc.maxFriction[0];
    s.mMotorSettings = buildMotorSettings(desc.springMode, desc.motorFrequency, desc.motorDamping, desc.motorMaxForce,
                                          desc.motorMaxTorque);
    JPH::Ref<JPH::TwoBodyConstraint> c = s.Create(bodyA, bodyB);
    return R::Ok(c);
  }

  if (desc.kind == JointKind::Distance) {
    JPH::DistanceConstraintSettings s;
    configureBase(s);
    s.mSpace = joltSpace;
    s.mPoint1 = p1;
    s.mPoint2 = p2;
    if (desc.limitsMin[0] < 0.0f && desc.limitsMax[0] < 0.0f) {
      // Compute initial world separation explicitly so auto-detect works identically in LocalToEntity & WorldSpace.
      const JPH::RVec3 w1 = isWorldSpace ? p1 : toWorldPointFromEntityLocal(desc.anchorA, bodyA, bodyAIsWorld);
      const JPH::RVec3 w2 = isWorldSpace ? p2 : toWorldPointFromEntityLocal(desc.anchorB, bodyB, false);
      const float initialDist = static_cast<float>((w2 - w1).Length());
      s.mMinDistance = initialDist;
      s.mMaxDistance = initialDist;
    } else {
      s.mMinDistance = desc.limitsMin[0];
      s.mMaxDistance = desc.limitsMax[0];
    }
    s.mLimitsSpringSettings =
        JPH::SpringSettings(toJoltSpringMode(desc.springMode), desc.springFrequency[0], desc.springDamping[0]);
    JPH::Ref<JPH::TwoBodyConstraint> c = s.Create(bodyA, bodyB);
    return R::Ok(c);
  }

  // SixDOF
  JPH::SixDOFConstraintSettings s;
  configureBase(s);
  s.mSpace = joltSpace;
  s.mPosition1 = p1;
  s.mAxisX1 = JPH::Vec3(axA[0], axA[1], axA[2]);
  s.mAxisY1 = JPH::Vec3(nrmA[0], nrmA[1], nrmA[2]);
  s.mPosition2 = p2;
  s.mAxisX2 = JPH::Vec3(axB[0], axB[1], axB[2]);
  s.mAxisY2 = JPH::Vec3(nrmB[0], nrmB[1], nrmB[2]);
  s.mSwingType =
      ((desc.flags & toMask(JointCreateFlags::SwingPyramid)) != 0u) ? JPH::ESwingType::Pyramid : JPH::ESwingType::Cone;
  for (int i = 0; i < 6; ++i) {
    const auto axis = static_cast<JPH::SixDOFConstraintSettings::EAxis>(i);
    const float lo = desc.limitsMin[i];
    const float hi = desc.limitsMax[i];
    if (lo > hi) {
      s.MakeFixedAxis(axis);
    } else if (lo <= -1e30f && hi >= 1e30f) {
      s.MakeFreeAxis(axis);
    } else {
      s.SetLimitedAxis(axis, lo, hi);
    }
    s.mMaxFriction[i] = desc.maxFriction[i];
    s.mMotorSettings[i] = buildMotorSettings(desc.springMode, desc.motorFrequency, desc.motorDamping,
                                             desc.motorMaxForce, desc.motorMaxTorque);
  }
  for (int i = 0; i < 3; ++i) {
    s.mLimitsSpringSettings[i] =
        JPH::SpringSettings(toJoltSpringMode(desc.springMode), desc.springFrequency[i], desc.springDamping[i]);
  }
  JPH::Ref<JPH::TwoBodyConstraint> c = s.Create(bodyA, bodyB);
  return R::Ok(c);
}

void applyJoltJointControl(JPH::TwoBodyConstraint& constraint, JointKind kind, const JointControlInput& ctrl) {
  if ((ctrl.flags & toMask(JointControlFlags::SetEnabled)) != 0u) {
    constraint.SetEnabled((ctrl.flags & toMask(JointControlFlags::EnabledValue)) != 0u);
  }

  if (kind == JointKind::Hinge) {
    auto& h = static_cast<JPH::HingeConstraint&>(constraint);
    if ((ctrl.flags & toMask(JointControlFlags::SetSpring)) != 0u) {
      h.SetLimitsSpringSettings(
          JPH::SpringSettings(toJoltSpringMode(ctrl.springMode), ctrl.springFrequency, ctrl.springDamping));
    }
    if ((ctrl.flags & toMask(JointControlFlags::SetLimits)) != 0u) {
      h.SetLimits(std::clamp(ctrl.limitMin, -JPH::JPH_PI, 0.0f), std::clamp(ctrl.limitMax, 0.0f, JPH::JPH_PI));
    }
    if ((ctrl.flags & toMask(JointControlFlags::SetFriction)) != 0u) {
      h.SetMaxFrictionTorque(ctrl.maxFrictionScalar);
    }
    if ((ctrl.flags & toMask(JointControlFlags::SetMotor)) != 0u) {
      if (ctrl.motorMaxTorqueOrForce > 0.0f) {
        h.GetMotorSettings().SetTorqueLimit(ctrl.motorMaxTorqueOrForce);
      }
      const JPH::EMotorState ms = toJoltMotorState(ctrl.motorStates[0]);
      h.SetMotorState(ms);
      if (ms == JPH::EMotorState::Velocity) {
        h.SetTargetAngularVelocity(ctrl.targetAngularScalar);
      } else if (ms == JPH::EMotorState::Position) {
        h.SetTargetAngle(ctrl.targetAngularScalar);
      } else if (ms == JPH::EMotorState::PositionAndVelocity) {
        h.SetTargetAngle(ctrl.targetAngularScalar);
        h.SetTargetAngularVelocity(ctrl.targetAngularVelocity[0]);
      }
    }
  } else if (kind == JointKind::Distance) {
    auto& d = static_cast<JPH::DistanceConstraint&>(constraint);
    if ((ctrl.flags & toMask(JointControlFlags::SetLimits)) != 0u) {
      d.SetDistance(ctrl.limitMin, ctrl.limitMax);
    }
    if ((ctrl.flags & toMask(JointControlFlags::SetSpring)) != 0u) {
      d.SetLimitsSpringSettings(
          JPH::SpringSettings(toJoltSpringMode(ctrl.springMode), ctrl.springFrequency, ctrl.springDamping));
    }
  } else if (kind == JointKind::SixDOF) {
    auto& s = static_cast<JPH::SixDOFConstraint&>(constraint);
    if ((ctrl.flags & toMask(JointControlFlags::SetSpring)) != 0u) {
      const JPH::SpringSettings ss(toJoltSpringMode(ctrl.springMode), ctrl.springFrequency, ctrl.springDamping);
      for (int i = 0; i < 3; ++i) {
        s.SetLimitsSpringSettings(static_cast<JPH::SixDOFConstraint::EAxis>(i), ss);
      }
    }
    if ((ctrl.flags & toMask(JointControlFlags::SetFriction)) != 0u) {
      for (int i = 0; i < 6; ++i) {
        s.SetMaxFriction(static_cast<JPH::SixDOFConstraint::EAxis>(i), ctrl.maxFrictionScalar);
      }
    }
    if ((ctrl.flags & toMask(JointControlFlags::SetMotor)) != 0u) {
      for (int i = 0; i < 6; ++i) {
        const auto axis = static_cast<JPH::SixDOFConstraint::EAxis>(i);
        if (ctrl.motorMaxTorqueOrForce > 0.0f) {
          if (i < 3) {
            s.GetMotorSettings(axis).SetForceLimit(ctrl.motorMaxTorqueOrForce);
          } else {
            s.GetMotorSettings(axis).SetTorqueLimit(ctrl.motorMaxTorqueOrForce);
          }
        }
        s.SetMotorState(axis, toJoltMotorState(ctrl.motorStates[i]));
      }
      s.SetTargetVelocityCS(
          JPH::Vec3(ctrl.targetLinearVelocity[0], ctrl.targetLinearVelocity[1], ctrl.targetLinearVelocity[2]));
      s.SetTargetPositionCS(JPH::Vec3(ctrl.targetPosition[0], ctrl.targetPosition[1], ctrl.targetPosition[2]));
      s.SetTargetAngularVelocityCS(
          JPH::Vec3(ctrl.targetAngularVelocity[0], ctrl.targetAngularVelocity[1], ctrl.targetAngularVelocity[2]));
      const float qLen = std::sqrt(ctrl.targetOrientation[0] * ctrl.targetOrientation[0] +
                                   ctrl.targetOrientation[1] * ctrl.targetOrientation[1] +
                                   ctrl.targetOrientation[2] * ctrl.targetOrientation[2] +
                                   ctrl.targetOrientation[3] * ctrl.targetOrientation[3]);
      if (qLen > 1e-6f) {
        const float inv = 1.0f / qLen;
        s.SetTargetOrientationCS(JPH::Quat(ctrl.targetOrientation[0] * inv, ctrl.targetOrientation[1] * inv,
                                           ctrl.targetOrientation[2] * inv, ctrl.targetOrientation[3] * inv));
      }
    }
  }
}

bool evaluateJoltJointStateAndBreak(JPH::TwoBodyConstraint& constraint,
                                    JointKind kind,
                                    float fixedDt,
                                    float breakForce,
                                    float breakTorque,
                                    bool& ioBroken,
                                    JointState& ioState) {
  const float invDt = (fixedDt > 0.0f) ? (1.0f / fixedDt) : 0.0f;
  const JPH::Body* b1 = constraint.GetBody1();
  const JPH::Body* b2 = constraint.GetBody2();
  const JPH::RMat44 m1 = (b1 != nullptr) ? (b1->GetCenterOfMassTransform() * constraint.GetConstraintToBody1Matrix())
                                         : JPH::RMat44::sIdentity();
  const JPH::RMat44 m2 = (b2 != nullptr) ? (b2->GetCenterOfMassTransform() * constraint.GetConstraintToBody2Matrix())
                                         : JPH::RMat44::sIdentity();

  ioState.currentDistance = static_cast<float>((m2.GetTranslation() - m1.GetTranslation()).Length());
  ioState.currentAngle = 0.0f;

  float linearImpulse = 0.0f;
  float angularImpulse = 0.0f;
  std::uint32_t flags = 0u;

  if (kind == JointKind::Fixed) {
    const auto& f = static_cast<const JPH::FixedConstraint&>(constraint);
    linearImpulse = f.GetTotalLambdaPosition().Length();
    angularImpulse = f.GetTotalLambdaRotation().Length();
  } else if (kind == JointKind::Hinge) {
    const auto& h = static_cast<const JPH::HingeConstraint&>(constraint);
    ioState.currentAngle = h.GetCurrentAngle();
    linearImpulse = h.GetTotalLambdaPosition().Length();
    const JPH::Vector<2> r = h.GetTotalLambdaRotation();
    const float rl = h.GetTotalLambdaRotationLimits();
    const float rm = h.GetTotalLambdaMotor();
    angularImpulse = std::sqrt(r[0] * r[0] + r[1] * r[1] + rl * rl + rm * rm);
    if (h.GetMotorState() != JPH::EMotorState::Off) flags |= toMask(JointStateFlags::MotorActive);
    if (h.HasLimits()) {
      if (ioState.currentAngle <= h.GetLimitsMin() + 1e-3f) flags |= toMask(JointStateFlags::AtMinLimit);
      if (ioState.currentAngle >= h.GetLimitsMax() - 1e-3f) flags |= toMask(JointStateFlags::AtMaxLimit);
    }
  } else if (kind == JointKind::Distance) {
    const auto& d = static_cast<const JPH::DistanceConstraint&>(constraint);
    linearImpulse = std::fabs(d.GetTotalLambdaPosition());
    if (ioState.currentDistance <= d.GetMinDistance() + 1e-3f) flags |= toMask(JointStateFlags::AtMinLimit);
    if (ioState.currentDistance >= d.GetMaxDistance() - 1e-3f) flags |= toMask(JointStateFlags::AtMaxLimit);
  } else if (kind == JointKind::SixDOF) {
    const auto& s = static_cast<const JPH::SixDOFConstraint&>(constraint);
    const JPH::Vec3 lp = s.GetTotalLambdaPosition() + s.GetTotalLambdaMotorTranslation();
    const JPH::Vec3 lr = s.GetTotalLambdaRotation() + s.GetTotalLambdaMotorRotation();
    linearImpulse = lp.Length();
    angularImpulse = lr.Length();
    const JPH::Quat q = s.GetRotationInConstraintSpace();
    ioState.currentAngle = q.GetRotationAngle(JPH::Vec3::sAxisX());
    for (int i = 0; i < 6; ++i) {
      if (s.GetMotorState(static_cast<JPH::SixDOFConstraint::EAxis>(i)) != JPH::EMotorState::Off) {
        flags |= toMask(JointStateFlags::MotorActive);
        break;
      }
    }
  }

  ioState.appliedForce = linearImpulse * invDt;
  ioState.appliedTorque = angularImpulse * invDt;

  bool brokeNow = false;
  if (!ioBroken && constraint.GetEnabled()) {
    const bool forceExceeded = (breakForce > 0.0f) && (ioState.appliedForce > breakForce);
    const bool torqueExceeded = (breakTorque > 0.0f) && (ioState.appliedTorque > breakTorque);
    if (forceExceeded || torqueExceeded) {
      constraint.SetEnabled(false);
      ioBroken = true;
      brokeNow = true;
    }
  }

  if (constraint.GetEnabled()) flags |= toMask(JointStateFlags::Enabled);
  if (ioBroken) flags |= toMask(JointStateFlags::Broken);
  if (brokeNow) flags |= toMask(JointStateFlags::JustBroke);
  ioState.flags = flags;
  return brokeNow;
}

void appendJointDebugWireframe(const JPH::TwoBodyConstraint& constraint,
                               JointKind kind,
                               bool broken,
                               std::uint32_t maxTotalSegments,
                               std::vector<DebugLineSegment>& outSegments) {
  auto push = [&](const JPH::RVec3& a, const JPH::RVec3& b, const std::array<float, 4>& col) {
    if (outSegments.size() >= maxTotalSegments) return;
    outSegments.push_back(DebugLineSegment{
        {static_cast<float>(a.GetX()), static_cast<float>(a.GetY()), static_cast<float>(a.GetZ())},
        {static_cast<float>(b.GetX()), static_cast<float>(b.GetY()), static_cast<float>(b.GetZ())},
        col,
    });
  };

  const JPH::Body* b1 = constraint.GetBody1();
  const JPH::Body* b2 = constraint.GetBody2();
  const JPH::RMat44 m1 = (b1 != nullptr) ? (b1->GetCenterOfMassTransform() * constraint.GetConstraintToBody1Matrix())
                                         : JPH::RMat44::sIdentity();
  const JPH::RMat44 m2 = (b2 != nullptr) ? (b2->GetCenterOfMassTransform() * constraint.GetConstraintToBody2Matrix())
                                         : JPH::RMat44::sIdentity();
  const JPH::RVec3 p1 = m1.GetTranslation();
  const JPH::RVec3 p2 = m2.GetTranslation();

  const std::array<float, 4> colorMain = broken ? std::array<float, 4>{0.95f, 0.2f, 0.2f, 1.0f}
                                                : (constraint.GetEnabled() ? std::array<float, 4>{1.0f, 0.78f, 0.15f, 1.0f}
                                                                           : std::array<float, 4>{0.5f, 0.5f, 0.55f, 1.0f});
  constexpr float kCross = 0.08f;
  push(p1 - JPH::Vec3(kCross, 0.0f, 0.0f), p1 + JPH::Vec3(kCross, 0.0f, 0.0f), colorMain);
  push(p1 - JPH::Vec3(0.0f, kCross, 0.0f), p1 + JPH::Vec3(0.0f, kCross, 0.0f), colorMain);
  push(p1 - JPH::Vec3(0.0f, 0.0f, kCross), p1 + JPH::Vec3(0.0f, 0.0f, kCross), colorMain);
  push(p1, p2, colorMain);

  if (kind == JointKind::Hinge) {
    const auto& h = static_cast<const JPH::HingeConstraint&>(constraint);
    const JPH::Vec3 axis = (b1 != nullptr)
                               ? (b1->GetRotation() * h.GetLocalSpaceHingeAxis1()).NormalizedOr(JPH::Vec3::sAxisY())
                               : JPH::Vec3::sAxisY();
    const JPH::Vec3 nrm = (b1 != nullptr)
                              ? (b1->GetRotation() * h.GetLocalSpaceNormalAxis1()).NormalizedOr(JPH::Vec3::sAxisX())
                              : JPH::Vec3::sAxisX();
    const std::array<float, 4> axisColor = broken ? colorMain : std::array<float, 4>{0.2f, 0.9f, 1.0f, 1.0f};
    push(p1 - axis * 0.25f, p1 + axis * 0.35f, axisColor);
    if (h.HasLimits()) {
      constexpr int kSteps = 12;
      constexpr float kArcRadius = 0.35f;
      const float lo = h.GetLimitsMin();
      const float hi = h.GetLimitsMax();
      JPH::RVec3 prev = p1 + (JPH::Quat::sRotation(axis, lo) * nrm) * kArcRadius;
      push(p1, prev, colorMain);
      for (int i = 1; i <= kSteps; ++i) {
        const float t = static_cast<float>(i) / static_cast<float>(kSteps);
        const float a = lo + (hi - lo) * t;
        const JPH::RVec3 cur = p1 + (JPH::Quat::sRotation(axis, a) * nrm) * kArcRadius;
        push(prev, cur, colorMain);
        prev = cur;
      }
      push(p1, prev, colorMain);
    }
  }
}

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace atlantis::physics::detail
