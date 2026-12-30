#include "ragdoll_and_vehicle.h"

#include <algorithm>
#include <cmath>
#include <limits>
#include <string>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Physics/Body/BodyInterface.h>
#include <Jolt/Physics/Body/BodyLockMulti.h>
#include <Jolt/Physics/Collision/Shape/BoxShape.h>
#include <Jolt/Physics/Collision/Shape/CapsuleShape.h>
#include <Jolt/Physics/Collision/Shape/SphereShape.h>
#include <Jolt/Physics/Constraints/FixedConstraint.h>
#include <Jolt/Physics/Constraints/HingeConstraint.h>
#include <Jolt/Physics/Constraints/SwingTwistConstraint.h>
#include <Jolt/Physics/Vehicle/WheeledVehicleController.h>
#include <Jolt/Skeleton/Skeleton.h>
#endif

namespace atlantis::physics::detail {

namespace {

constexpr float kPi = 3.14159265358979323846f;
constexpr float kLimitEps = 1e-3f;

[[nodiscard]] bool isFinite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool isFinite4(const std::array<float, 4>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]) && std::isfinite(v[3]);
}

[[nodiscard]] bool tryNormalize3(const std::array<float, 3>& v, std::array<float, 3>& out) noexcept {
  if (!isFinite3(v)) return false;
  const double lenSq = static_cast<double>(v[0]) * v[0] + static_cast<double>(v[1]) * v[1] +
                       static_cast<double>(v[2]) * v[2];
  if (!(lenSq > 1e-12)) return false;
  const double inv = 1.0 / std::sqrt(lenSq);
  out = {static_cast<float>(v[0] * inv), static_cast<float>(v[1] * inv), static_cast<float>(v[2] * inv)};
  return true;
}

[[nodiscard]] bool tryNormalizeQuat(const std::array<float, 4>& q, std::array<float, 4>& out) noexcept {
  if (!isFinite4(q)) return false;
  const double lenSq = static_cast<double>(q[0]) * q[0] + static_cast<double>(q[1]) * q[1] +
                       static_cast<double>(q[2]) * q[2] + static_cast<double>(q[3]) * q[3];
  if (!(lenSq > 1e-12)) return false;
  const double inv = 1.0 / std::sqrt(lenSq);
  out = {static_cast<float>(q[0] * inv), static_cast<float>(q[1] * inv),
         static_cast<float>(q[2] * inv), static_cast<float>(q[3] * inv)};
  return true;
}

[[nodiscard]] bool tryOrthonormalPair(const std::array<float, 3>& primary,
                                      const std::array<float, 3>& secondary,
                                      std::array<float, 3>& outPrimary,
                                      std::array<float, 3>& outSecondary) noexcept {
  if (!tryNormalize3(primary, outPrimary)) return false;
  std::array<float, 3> cand{};
  if (!tryNormalize3(secondary, cand)) {
    const std::array<float, 3> ref =
        (std::fabs(outPrimary[1]) < 0.9f) ? std::array<float, 3>{0.0f, 1.0f, 0.0f}
                                          : std::array<float, 3>{1.0f, 0.0f, 0.0f};
    cand = {outPrimary[1] * ref[2] - outPrimary[2] * ref[1],
            outPrimary[2] * ref[0] - outPrimary[0] * ref[2],
            outPrimary[0] * ref[1] - outPrimary[1] * ref[0]};
  }
  const float d = cand[0] * outPrimary[0] + cand[1] * outPrimary[1] + cand[2] * outPrimary[2];
  const std::array<float, 3> perp = {cand[0] - d * outPrimary[0], cand[1] - d * outPrimary[1],
                                     cand[2] - d * outPrimary[2]};
  return tryNormalize3(perp, outSecondary);
}

[[nodiscard]] bool isValidMode(RagdollMode m) noexcept {
  return m == RagdollMode::Disabled || m == RagdollMode::Kinematic || m == RagdollMode::Powered ||
         m == RagdollMode::Dynamic;
}

#if ATLANTIS_PHYSICS_HAS_JOLT

[[nodiscard]] JPH::ShapeSettings::ShapeResult createLimbShape(ShapeKind kind,
                                                              const std::array<float, 3>& p) {
  switch (kind) {
    case ShapeKind::Box: {
      const float minHalf = std::min({p[0], p[1], p[2]});
      const float convexRadius = std::min(0.05f, minHalf * 0.25f);
      JPH::BoxShapeSettings s(JPH::Vec3(p[0], p[1], p[2]), convexRadius);
      return s.Create();
    }
    case ShapeKind::Sphere: {
      JPH::SphereShapeSettings s(p[0]);
      return s.Create();
    }
    case ShapeKind::Capsule: {
      JPH::CapsuleShapeSettings s(p[1], p[0]);
      return s.Create();
    }
    default: {
      JPH::ShapeSettings::ShapeResult r;
      r.SetError("Unsupported ragdoll limb shape kind.");
      return r;
    }
  }
}

void pushSeg(std::vector<DebugLineSegment>& out,
             std::uint32_t maxSegs,
             const JPH::RVec3& a,
             const JPH::RVec3& b,
             const std::array<float, 4>& color) {
  if (out.size() >= maxSegs) return;
  out.push_back({{static_cast<float>(a.GetX()), static_cast<float>(a.GetY()), static_cast<float>(a.GetZ())},
                 {static_cast<float>(b.GetX()), static_cast<float>(b.GetY()), static_cast<float>(b.GetZ())},
                 color});
}

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace

Result<bool, PhysicsError> validateRagdollCreateDesc(const RagdollCreateDesc& desc) {
  using R = Result<bool, PhysicsError>;
  if (!isValidMode(desc.initialMode)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown RagdollMode."});
  }
  if (desc.parts.empty() || desc.parts.size() > kMaxRagdollParts) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Ragdoll parts count must be in [1, 64]."});
  }
  for (std::size_t i = 0; i < desc.parts.size(); ++i) {
    const RagdollPartDesc& p = desc.parts[i];
    if (i == 0u) {
      if (p.parentIndex != -1) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll root part[0] must have parentIndex == -1."});
      }
    } else {
      if (p.parentIndex < 0 || static_cast<std::size_t>(p.parentIndex) >= i) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll parts must be topologically ordered (0 <= parentIndex < index)."});
      }
      if (p.jointKind != RagdollJointKind::Fixed && p.jointKind != RagdollJointKind::Hinge &&
          p.jointKind != RagdollJointKind::SwingTwist) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Non-root ragdoll part requires Fixed, Hinge, or SwingTwist jointKind."});
      }
    }
    if (p.shapeKind == ShapeKind::Box) {
      if (!isFinite3(p.shapeParams) || p.shapeParams[0] <= 0.0f || p.shapeParams[1] <= 0.0f ||
          p.shapeParams[2] <= 0.0f) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll Box part halfExtents must be positive finite."});
      }
    } else if (p.shapeKind == ShapeKind::Sphere) {
      if (!std::isfinite(p.shapeParams[0]) || p.shapeParams[0] <= 0.0f) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll Sphere part radius must be positive finite."});
      }
    } else if (p.shapeKind == ShapeKind::Capsule) {
      if (!std::isfinite(p.shapeParams[0]) || p.shapeParams[0] <= 0.0f || !std::isfinite(p.shapeParams[1]) ||
          p.shapeParams[1] <= 0.0f) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll Capsule part radius & halfHeight must be positive finite."});
      }
    } else {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Ragdoll part shapeKind must be Box, Sphere, or Capsule."});
    }
    std::array<float, 4> nq{};
    if (!isFinite3(p.position) || !tryNormalizeQuat(p.rotation, nq)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Ragdoll part position/rotation must be finite non-zero."});
    }
    if (!std::isfinite(p.mass) || p.mass <= 0.0f || !std::isfinite(p.friction) || p.friction < 0.0f ||
        !std::isfinite(p.restitution) || p.restitution < 0.0f || !std::isfinite(p.linearDamping) ||
        p.linearDamping < 0.0f || !std::isfinite(p.angularDamping) || p.angularDamping < 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Ragdoll part mass/material/damping must be valid."});
    }
    if (i > 0u) {
      std::array<float, 3> ax{}, pl{};
      if (!isFinite3(p.jointPosition) || !tryOrthonormalPair(p.jointTwistAxis, p.jointPlaneAxis, ax, pl)) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll part jointPosition/axes must be finite and non-collinear."});
      }
      if (!std::isfinite(p.twistMinRadians) || !std::isfinite(p.twistMaxRadians) ||
          p.twistMinRadians < -kPi - kLimitEps || p.twistMinRadians > 0.0f || p.twistMaxRadians < 0.0f ||
          p.twistMaxRadians > kPi + kLimitEps || p.twistMinRadians > p.twistMaxRadians) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll twist/hinge limits must satisfy -pi <= min <= 0 <= max <= pi."});
      }
      if (p.jointKind == RagdollJointKind::SwingTwist) {
        if (!std::isfinite(p.normalHalfConeRadians) || p.normalHalfConeRadians < 0.0f ||
            p.normalHalfConeRadians > kPi + kLimitEps || !std::isfinite(p.planeHalfConeRadians) ||
            p.planeHalfConeRadians < 0.0f || p.planeHalfConeRadians > kPi + kLimitEps) {
          return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                     "Ragdoll SwingTwist half-cone angles must be in [0, pi]."});
        }
      } else if (p.jointKind == RagdollJointKind::Hinge && p.twistMinRadians == p.twistMaxRadians) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll Hinge part requires twistMin < twistMax (or use Fixed)."});
      }
      if (!std::isfinite(p.motorFrequency) || p.motorFrequency < 0.0f || !std::isfinite(p.motorDamping) ||
          p.motorDamping < 0.0f || !std::isfinite(p.motorMaxTorque) || p.motorMaxTorque < 0.0f) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll motor parameters must be finite >= 0."});
      }
    }
  }
  return R::Ok(true);
}

Result<bool, PhysicsError> validateRagdollControlInput(const RagdollControlInput& ctrl, std::uint32_t partCount) {
  using R = Result<bool, PhysicsError>;
  if ((ctrl.flags & toMask(RagdollControlFlags::SetMode)) != 0u && !isValidMode(ctrl.mode)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown RagdollMode."});
  }
  const bool needsPoses = (ctrl.flags & (toMask(RagdollControlFlags::SetPose) |
                                         toMask(RagdollControlFlags::DriveKinematics) |
                                         toMask(RagdollControlFlags::DriveMotors))) != 0u;
  if (needsPoses) {
    if (ctrl.targetPoses.size() != partCount) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Ragdoll control targetPoses count must equal ragdoll part count."});
    }
    for (const RagdollPartPose& pose : ctrl.targetPoses) {
      std::array<float, 4> nq{};
      if (!isFinite3(pose.position) || !tryNormalizeQuat(pose.rotation, nq)) {
        return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                   "Ragdoll target pose position/rotation must be finite non-zero."});
      }
    }
  }
  if ((ctrl.flags & toMask(RagdollControlFlags::DriveKinematics)) != 0u &&
      (!std::isfinite(ctrl.driveDeltaTime) || !(ctrl.driveDeltaTime > 0.0f))) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Ragdoll DriveKinematics requires driveDeltaTime > 0."});
  }
  return R::Ok(true);
}

Result<bool, PhysicsError> validateVehicleCreateDesc(const VehicleCreateDesc& desc) {
  using R = Result<bool, PhysicsError>;
  if (desc.wheels.empty() || desc.wheels.size() > kMaxVehicleWheels) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Vehicle wheels count must be in [1, 16]."});
  }
  if (desc.collisionTesterKind != VehicleCollisionTesterKind::Ray &&
      desc.collisionTesterKind != VehicleCollisionTesterKind::CastSphere &&
      desc.collisionTesterKind != VehicleCollisionTesterKind::CastCylinder) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown VehicleCollisionTesterKind."});
  }
  if (desc.transmissionMode != VehicleTransmissionMode::Auto &&
      desc.transmissionMode != VehicleTransmissionMode::Manual) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown VehicleTransmissionMode."});
  }
  std::array<float, 3> up{}, fwd{};
  if (!tryOrthonormalPair(desc.up, desc.forward, up, fwd)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Vehicle up and forward vectors must be finite and non-collinear."});
  }
  if (!std::isfinite(desc.maxPitchRollAngleRadians) || desc.maxPitchRollAngleRadians <= 0.0f ||
      desc.maxPitchRollAngleRadians > kPi + kLimitEps) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Vehicle maxPitchRollAngleRadians must be in (0, pi]."});
  }
  if (desc.collisionTesterKind == VehicleCollisionTesterKind::CastSphere &&
      (!std::isfinite(desc.collisionTesterRadius) || desc.collisionTesterRadius <= 0.0f)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Vehicle CastSphere collisionTesterRadius must be positive finite."});
  }
  if (!std::isfinite(desc.engineMaxTorque) || desc.engineMaxTorque <= 0.0f || !std::isfinite(desc.engineMinRpm) ||
      desc.engineMinRpm <= 0.0f || !std::isfinite(desc.engineMaxRpm) || desc.engineMaxRpm <= desc.engineMinRpm ||
      !std::isfinite(desc.engineInertia) || desc.engineInertia <= 0.0f || !std::isfinite(desc.engineAngularDamping) ||
      desc.engineAngularDamping < 0.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Vehicle engine parameters are invalid."});
  }
  if (!std::isfinite(desc.shiftDownRpm) || !std::isfinite(desc.shiftUpRpm) || desc.shiftDownRpm < desc.engineMinRpm ||
      desc.shiftUpRpm <= desc.shiftDownRpm || desc.shiftUpRpm > desc.engineMaxRpm ||
      !std::isfinite(desc.clutchStrength) || desc.clutchStrength <= 0.0f || !std::isfinite(desc.switchTime) ||
      desc.switchTime < 0.0f || !std::isfinite(desc.differentialLimitedSlipRatio) ||
      desc.differentialLimitedSlipRatio <= 1.0f) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Vehicle transmission/differential parameters are invalid."});
  }
  if (desc.differentialCount > kMaxVehicleDifferentials) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Vehicle differentialCount must be <= 4."});
  }
  const int wheelCount = static_cast<int>(desc.wheels.size());
  for (std::uint32_t i = 0u; i < desc.differentialCount; ++i) {
    const VehicleDifferentialDesc& d = desc.differentials[i];
    if (d.leftWheel < -1 || d.leftWheel >= wheelCount || d.rightWheel < -1 || d.rightWheel >= wheelCount ||
        (d.leftWheel == -1 && d.rightWheel == -1) ||
        (d.leftWheel >= 0 && d.leftWheel == d.rightWheel)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Vehicle differential wheel indices are out of bounds or identical."});
    }
    if (!std::isfinite(d.differentialRatio) || d.differentialRatio <= 0.0f || !std::isfinite(d.leftRightSplit) ||
        d.leftRightSplit < 0.0f || d.leftRightSplit > 1.0f || !std::isfinite(d.limitedSlipRatio) ||
        d.limitedSlipRatio <= 1.0f || !std::isfinite(d.engineTorqueRatio) || d.engineTorqueRatio < 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Vehicle differential ratios/splits are invalid."});
    }
  }
  if (desc.antiRollBarCount > kMaxVehicleAntiRollBars) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Vehicle antiRollBarCount must be <= 4."});
  }
  for (std::uint32_t i = 0u; i < desc.antiRollBarCount; ++i) {
    const VehicleAntiRollBarDesc& b = desc.antiRollBars[i];
    if (b.leftWheel < 0 || b.leftWheel >= wheelCount || b.rightWheel < 0 || b.rightWheel >= wheelCount ||
        b.leftWheel == b.rightWheel || !std::isfinite(b.stiffness) || b.stiffness < 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Vehicle anti-roll bar parameters are invalid."});
    }
  }
  for (const VehicleWheelDesc& w : desc.wheels) {
    std::array<float, 3> tmp{};
    if (!isFinite3(w.position) || !isFinite3(w.suspensionForcePoint) || !tryNormalize3(w.suspensionDirection, tmp) ||
        !tryNormalize3(w.steeringAxis, tmp) || !tryNormalize3(w.wheelUp, tmp) || !tryNormalize3(w.wheelForward, tmp)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Vehicle wheel position/axes must be finite non-zero."});
    }
    if (!std::isfinite(w.suspensionMinLength) || w.suspensionMinLength < 0.0f || !std::isfinite(w.suspensionMaxLength) ||
        w.suspensionMaxLength < w.suspensionMinLength || !std::isfinite(w.suspensionPreloadLength) ||
        w.suspensionPreloadLength < 0.0f || !std::isfinite(w.suspensionFrequency) || w.suspensionFrequency <= 0.0f ||
        !std::isfinite(w.suspensionDamping) || w.suspensionDamping < 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Vehicle wheel suspension parameters are invalid."});
    }
    if (!std::isfinite(w.radius) || w.radius <= 0.0f || !std::isfinite(w.width) || w.width <= 0.0f ||
        !std::isfinite(w.inertia) || w.inertia <= 0.0f || !std::isfinite(w.angularDamping) || w.angularDamping < 0.0f ||
        !std::isfinite(w.maxSteerAngleRadians) || w.maxSteerAngleRadians < 0.0f ||
        w.maxSteerAngleRadians > kPi * 0.5f + kLimitEps || !std::isfinite(w.maxBrakeTorque) ||
        w.maxBrakeTorque < 0.0f || !std::isfinite(w.maxHandBrakeTorque) || w.maxHandBrakeTorque < 0.0f ||
        !std::isfinite(w.longitudinalFrictionScale) || w.longitudinalFrictionScale <= 0.0f ||
        !std::isfinite(w.lateralFrictionScale) || w.lateralFrictionScale <= 0.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Vehicle wheel tire/brake parameters are invalid."});
    }
  }
  return R::Ok(true);
}

Result<bool, PhysicsError> validateVehicleControlInput(const VehicleControlInput& ctrl) {
  using R = Result<bool, PhysicsError>;
  if ((ctrl.flags & toMask(VehicleControlFlags::SetDriverInput)) != 0u) {
    if (!std::isfinite(ctrl.forward) || !std::isfinite(ctrl.right) || !std::isfinite(ctrl.brake) ||
        !std::isfinite(ctrl.handBrake)) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Vehicle driver inputs must be finite."});
    }
  }
  if ((ctrl.flags & toMask(VehicleControlFlags::SetManualGear)) != 0u) {
    if (ctrl.manualGear < -4 || ctrl.manualGear > 12 || !std::isfinite(ctrl.clutchFriction) ||
        ctrl.clutchFriction < 0.0f || ctrl.clutchFriction > 1.0f) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                                 "Vehicle manual gear or clutch friction is out of bounds."});
    }
  }
  return R::Ok(true);
}

#if ATLANTIS_PHYSICS_HAS_JOLT

Result<JPH::Ref<JPH::RagdollSettings>, PhysicsError> buildJoltRagdollSettings(
    const RagdollCreateDesc& desc,
    JPH::ObjectLayer movingLayer,
    const JPH::GroupFilter* groupFilter,
    std::uint32_t baseConstraintPriority) {
  using R = Result<JPH::Ref<JPH::RagdollSettings>, PhysicsError>;
  JPH::Ref<JPH::Skeleton> skeleton = new JPH::Skeleton();
  for (std::size_t i = 0; i < desc.parts.size(); ++i) {
    skeleton->AddJoint("limb_" + std::to_string(i), desc.parts[i].parentIndex);
  }
  skeleton->CalculateParentJointIndices();

  JPH::Ref<JPH::RagdollSettings> settings = new JPH::RagdollSettings();
  settings->mSkeleton = skeleton;
  settings->mParts.resize(desc.parts.size());

  const JPH::EMotionType initMotion =
      (desc.initialMode == RagdollMode::Kinematic) ? JPH::EMotionType::Kinematic : JPH::EMotionType::Dynamic;

  for (std::size_t i = 0; i < desc.parts.size(); ++i) {
    const RagdollPartDesc& pd = desc.parts[i];
    JPH::ShapeSettings::ShapeResult sRes = createLimbShape(pd.shapeKind, pd.shapeParams);
    if (sRes.HasError()) {
      return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                                 std::string("Ragdoll limb shape failed: ") + sRes.GetError().c_str()});
    }
    std::array<float, 4> nq{};
    (void)tryNormalizeQuat(pd.rotation, nq);

    JPH::RagdollSettings::Part& part = settings->mParts[i];
    part.SetShape(sRes.Get());
    part.mPosition = JPH::RVec3(pd.position[0], pd.position[1], pd.position[2]);
    part.mRotation = JPH::Quat(nq[0], nq[1], nq[2], nq[3]);
    part.mMotionType = initMotion;
    part.mObjectLayer = movingLayer;
    part.mFriction = pd.friction;
    part.mRestitution = pd.restitution;
    part.mLinearDamping = pd.linearDamping;
    part.mAngularDamping = pd.angularDamping;
    part.mOverrideMassProperties = JPH::EOverrideMassProperties::CalculateInertia;
    part.mMassPropertiesOverride.mMass = pd.mass;
    part.mCollisionGroup = JPH::CollisionGroup(groupFilter, pd.layerBits, pd.collisionMask);

    if (i > 0u) {
      std::array<float, 3> ax{}, pl{};
      (void)tryOrthonormalPair(pd.jointTwistAxis, pd.jointPlaneAxis, ax, pl);
      const JPH::RVec3 jPos(pd.jointPosition[0], pd.jointPosition[1], pd.jointPosition[2]);
      const JPH::Vec3 jAx(ax[0], ax[1], ax[2]);
      const JPH::Vec3 jPl(pl[0], pl[1], pl[2]);

      if (pd.jointKind == RagdollJointKind::Fixed) {
        JPH::Ref<JPH::FixedConstraintSettings> c = new JPH::FixedConstraintSettings();
        c->mSpace = JPH::EConstraintSpace::WorldSpace;
        c->mAutoDetectPoint = false;
        c->mPoint1 = jPos;
        c->mPoint2 = jPos;
        c->mAxisX1 = jAx;
        c->mAxisY1 = jPl;
        c->mAxisX2 = jAx;
        c->mAxisY2 = jPl;
        part.mToParent = c;
      } else if (pd.jointKind == RagdollJointKind::Hinge) {
        JPH::Ref<JPH::HingeConstraintSettings> c = new JPH::HingeConstraintSettings();
        c->mSpace = JPH::EConstraintSpace::WorldSpace;
        c->mPoint1 = jPos;
        c->mPoint2 = jPos;
        c->mHingeAxis1 = jAx;
        c->mNormalAxis1 = jPl;
        c->mHingeAxis2 = jAx;
        c->mNormalAxis2 = jPl;
        c->mLimitsMin = std::clamp(pd.twistMinRadians, -JPH::JPH_PI, 0.0f);
        c->mLimitsMax = std::clamp(pd.twistMaxRadians, 0.0f, JPH::JPH_PI);
        c->mMotorSettings = JPH::MotorSettings(pd.motorFrequency, pd.motorDamping);
        if (pd.motorMaxTorque > 0.0f) c->mMotorSettings.SetTorqueLimit(pd.motorMaxTorque);
        part.mToParent = c;
      } else {
        JPH::Ref<JPH::SwingTwistConstraintSettings> c = new JPH::SwingTwistConstraintSettings();
        c->mSpace = JPH::EConstraintSpace::WorldSpace;
        c->mPosition1 = jPos;
        c->mPosition2 = jPos;
        c->mTwistAxis1 = jAx;
        c->mPlaneAxis1 = jPl;
        c->mTwistAxis2 = jAx;
        c->mPlaneAxis2 = jPl;
        c->mNormalHalfConeAngle = std::clamp(pd.normalHalfConeRadians, 0.0f, JPH::JPH_PI);
        c->mPlaneHalfConeAngle = std::clamp(pd.planeHalfConeRadians, 0.0f, JPH::JPH_PI);
        c->mTwistMinAngle = std::clamp(pd.twistMinRadians, -JPH::JPH_PI, 0.0f);
        c->mTwistMaxAngle = std::clamp(pd.twistMaxRadians, 0.0f, JPH::JPH_PI);
        c->mSwingMotorSettings = JPH::MotorSettings(pd.motorFrequency, pd.motorDamping);
        c->mTwistMotorSettings = JPH::MotorSettings(pd.motorFrequency, pd.motorDamping);
        if (pd.motorMaxTorque > 0.0f) {
          c->mSwingMotorSettings.SetTorqueLimit(pd.motorMaxTorque);
          c->mTwistMotorSettings.SetTorqueLimit(pd.motorMaxTorque);
        }
        part.mToParent = c;
      }
    }
  }

  // Stabilize only operates on Dynamic bodies; temporarily ensure Dynamic during stabilization if requested.
  if ((desc.flags & toMask(RagdollCreateFlags::Stabilize)) != 0u) {
    if (initMotion != JPH::EMotionType::Dynamic) {
      for (JPH::RagdollSettings::Part& p : settings->mParts) p.mMotionType = JPH::EMotionType::Dynamic;
    }
    if (!settings->Stabilize()) {
      return R::Err(PhysicsError{PhysicsErrorCode::SimulationError, "Jolt RagdollSettings::Stabilize failed."});
    }
    if (initMotion != JPH::EMotionType::Dynamic) {
      for (JPH::RagdollSettings::Part& p : settings->mParts) p.mMotionType = initMotion;
    }
  }
  settings->CalculateConstraintPriorities(baseConstraintPriority);
  settings->CalculateBodyIndexToConstraintIndex();
  settings->CalculateConstraintIndexToBodyIdxPair();
  return R::Ok(settings);
}

void applyJoltRagdollModeAndPose(JPH::Ragdoll& ragdoll,
                                 JPH::PhysicsSystem& system,
                                 RagdollMode& ioMode,
                                 bool& ioInPhysicsSystem,
                                 const RagdollControlInput& ctrl,
                                 std::vector<RagdollPartPose>& ioTargetPoses) {
  JPH::BodyInterface& bi = system.GetBodyInterfaceNoLock();
  const std::size_t partCount = ragdoll.GetBodyCount();

  const bool modeChanged = (ctrl.flags & toMask(RagdollControlFlags::SetMode)) != 0u && ctrl.mode != ioMode;
  if ((ctrl.flags & toMask(RagdollControlFlags::SetMode)) != 0u) {
    ioMode = ctrl.mode;
  }

  // Manage broadphase/system membership when transitioning to/from Disabled.
  if (ioMode == RagdollMode::Disabled) {
    if (ioInPhysicsSystem) {
      ragdoll.RemoveFromPhysicsSystem(/*inLockBodies=*/false);
      ioInPhysicsSystem = false;
    }
    return;
  }
  if (!ioInPhysicsSystem) {
    ragdoll.AddToPhysicsSystem(JPH::EActivation::Activate, /*inLockBodies=*/false);
    ioInPhysicsSystem = true;
  }

  // Ensure Jolt body motion types match the active mode (Kinematic vs Dynamic for Powered/Dynamic).
  const JPH::EMotionType desiredMotion =
      (ioMode == RagdollMode::Kinematic) ? JPH::EMotionType::Kinematic : JPH::EMotionType::Dynamic;
  if (modeChanged) {
    for (std::size_t i = 0; i < partCount; ++i) {
      const JPH::BodyID bid = ragdoll.GetBodyID(static_cast<int>(i));
      if (bi.GetMotionType(bid) != desiredMotion) {
        bi.SetMotionType(bid, desiredMotion, JPH::EActivation::Activate);
      }
    }
  }

  if (!ctrl.targetPoses.empty()) {
    ioTargetPoses.assign(ctrl.targetPoses.begin(), ctrl.targetPoses.end());
  }

  // Instant SetPose teleport.
  if ((ctrl.flags & toMask(RagdollControlFlags::SetPose)) != 0u && ioTargetPoses.size() == partCount) {
    for (std::size_t i = 0; i < partCount; ++i) {
      std::array<float, 4> nq{};
      (void)tryNormalizeQuat(ioTargetPoses[i].rotation, nq);
      bi.SetPositionAndRotation(ragdoll.GetBodyID(static_cast<int>(i)),
                                JPH::RVec3(ioTargetPoses[i].position[0], ioTargetPoses[i].position[1],
                                           ioTargetPoses[i].position[2]),
                                JPH::Quat(nq[0], nq[1], nq[2], nq[3]), JPH::EActivation::Activate);
      bi.SetLinearAndAngularVelocity(ragdoll.GetBodyID(static_cast<int>(i)), JPH::Vec3::sZero(), JPH::Vec3::sZero());
    }
  }

  if ((ctrl.flags & toMask(RagdollControlFlags::ResetWarmStart)) != 0u) {
    ragdoll.ResetWarmStart();
  }

  // Kinematic drive: MoveKinematic each limb to its target world pose over driveDeltaTime.
  if ((ioMode == RagdollMode::Kinematic || (ctrl.flags & toMask(RagdollControlFlags::DriveKinematics)) != 0u) &&
      ioTargetPoses.size() == partCount && ctrl.driveDeltaTime > 0.0f) {
    for (std::size_t i = 0; i < partCount; ++i) {
      std::array<float, 4> nq{};
      (void)tryNormalizeQuat(ioTargetPoses[i].rotation, nq);
      bi.MoveKinematic(ragdoll.GetBodyID(static_cast<int>(i)),
                       JPH::RVec3(ioTargetPoses[i].position[0], ioTargetPoses[i].position[1],
                                  ioTargetPoses[i].position[2]),
                       JPH::Quat(nq[0], nq[1], nq[2], nq[3]), ctrl.driveDeltaTime);
    }
  }

  // Powered motor drive vs Dynamic limp release (safe across SwingTwist, Hinge, and Fixed without Jolt assert).
  const JPH::RagdollSettings* rSettings = ragdoll.GetRagdollSettings();
  const JPH::Skeleton* skel = rSettings != nullptr ? rSettings->GetSkeleton() : nullptr;
  if (ioMode == RagdollMode::Powered && ioTargetPoses.size() == partCount && skel != nullptr) {
    for (std::size_t i = 1; i < partCount; ++i) {
      const int cIdx = rSettings->GetConstraintIndexForBodyIndex(static_cast<int>(i));
      if (cIdx < 0) continue;
      const int pIdx = skel->GetJoint(static_cast<int>(i)).mParentJointIndex;
      if (pIdx < 0 || static_cast<std::size_t>(pIdx) >= partCount) continue;

      std::array<float, 4> pq{}, cq{};
      (void)tryNormalizeQuat(ioTargetPoses[static_cast<std::size_t>(pIdx)].rotation, pq);
      (void)tryNormalizeQuat(ioTargetPoses[i].rotation, cq);
      const JPH::Quat qParent(pq[0], pq[1], pq[2], pq[3]);
      const JPH::Quat qChild(cq[0], cq[1], cq[2], cq[3]);
      const JPH::Quat qRel = qParent.Conjugated() * qChild;

      JPH::TwoBodyConstraint* c = ragdoll.GetConstraint(cIdx);
      if (c->GetSubType() == JPH::EConstraintSubType::SwingTwist) {
        auto* st = static_cast<JPH::SwingTwistConstraint*>(c);
        st->SetSwingMotorState(JPH::EMotorState::Position);
        st->SetTwistMotorState(JPH::EMotorState::Position);
        st->SetTargetOrientationBS(qRel);
      } else if (c->GetSubType() == JPH::EConstraintSubType::Hinge) {
        auto* h = static_cast<JPH::HingeConstraint*>(c);
        h->SetMotorState(JPH::EMotorState::Position);
        h->SetTargetOrientationBS(qRel);
      }
    }
  } else if (ioMode == RagdollMode::Dynamic || ioMode == RagdollMode::Kinematic) {
    const std::size_t cCount = ragdoll.GetConstraintCount();
    for (std::size_t ci = 0; ci < cCount; ++ci) {
      JPH::TwoBodyConstraint* c = ragdoll.GetConstraint(static_cast<int>(ci));
      if (c->GetSubType() == JPH::EConstraintSubType::SwingTwist) {
        auto* st = static_cast<JPH::SwingTwistConstraint*>(c);
        st->SetSwingMotorState(JPH::EMotorState::Off);
        st->SetTwistMotorState(JPH::EMotorState::Off);
      } else if (c->GetSubType() == JPH::EConstraintSubType::Hinge) {
        auto* h = static_cast<JPH::HingeConstraint*>(c);
        h->SetMotorState(JPH::EMotorState::Off);
      }
    }
  }

  if ((ctrl.flags & toMask(RagdollControlFlags::WakeBodies)) != 0u || modeChanged) {
    ragdoll.Activate(/*inLockBodies=*/false);
  }
}

void snapshotJoltRagdollPoses(const JPH::Ragdoll& ragdoll,
                              const JPH::PhysicsSystem& system,
                              bool inPhysicsSystem,
                              RagdollHandle handle,
                              const std::vector<EntityRef>& partEntities,
                              std::vector<RagdollPartState>& outStates) {
  const std::size_t n = ragdoll.GetBodyCount();
  outStates.resize(n);
  const JPH::BodyLockInterfaceNoLock& bli = system.GetBodyLockInterfaceNoLock();
  for (std::size_t i = 0; i < n; ++i) {
    RagdollPartState& s = outStates[i];
    s = RagdollPartState{};
    s.ragdoll = handle;
    s.partIndex = static_cast<std::uint32_t>(i);
    s.entity = (i < partEntities.size()) ? partEntities[i] : EntityRef{};
    const JPH::Body* body = bli.TryGetBody(ragdoll.GetBodyID(static_cast<int>(i)));
    if (body == nullptr) continue;
    const JPH::RVec3 pos = body->GetPosition();
    const JPH::Quat rot = body->GetRotation();
    const JPH::Vec3 lv = body->GetLinearVelocity();
    const JPH::Vec3 av = body->GetAngularVelocity();
    s.position = {static_cast<float>(pos.GetX()), static_cast<float>(pos.GetY()), static_cast<float>(pos.GetZ())};
    s.rotation = {rot.GetX(), rot.GetY(), rot.GetZ(), rot.GetW()};
    s.linearVelocity = {lv.GetX(), lv.GetY(), lv.GetZ()};
    s.angularVelocity = {av.GetX(), av.GetY(), av.GetZ()};
    s.flags = (body->IsActive() ? 1u : 0u) | (inPhysicsSystem ? 2u : 0u);
  }
}

void appendRagdollJointDebugWireframe(const JPH::Ragdoll& ragdoll,
                                      std::uint32_t maxSegments,
                                      std::vector<DebugLineSegment>& outSegments) {
  constexpr std::array<float, 4> kColorRagdollJoint = {1.00f, 0.56f, 0.14f, 0.95f};
  const std::size_t count = ragdoll.GetConstraintCount();
  for (std::size_t i = 0; i < count && outSegments.size() < maxSegments; ++i) {
    const JPH::TwoBodyConstraint* c = ragdoll.GetConstraint(static_cast<int>(i));
    if (c == nullptr || c->GetBody1() == nullptr || c->GetBody2() == nullptr) continue;
    pushSeg(outSegments, maxSegments, c->GetBody1()->GetPosition(), c->GetBody2()->GetPosition(), kColorRagdollJoint);
  }
}

Result<BuiltJoltVehicle, PhysicsError> buildJoltVehicleConstraint(
    const VehicleCreateDesc& desc,
    JPH::Body& chassisBody,
    JPH::ObjectLayer movingLayer,
    const JPH::BodyFilter* wheelBodyFilter,
    std::uint32_t constraintPriority) {
  using R = Result<BuiltJoltVehicle, PhysicsError>;
  std::array<float, 3> up{}, fwd{};
  (void)tryOrthonormalPair(desc.up, desc.forward, up, fwd);

  JPH::VehicleConstraintSettings vs;
  vs.mEnabled = (desc.flags & toMask(VehicleCreateFlags::Enabled)) != 0u;
  vs.mConstraintPriority = constraintPriority;
  vs.mUp = JPH::Vec3(up[0], up[1], up[2]);
  vs.mForward = JPH::Vec3(fwd[0], fwd[1], fwd[2]);
  vs.mMaxPitchRollAngle = std::clamp(desc.maxPitchRollAngleRadians, 0.05f, JPH::JPH_PI);

  const bool enableForcePt = (desc.flags & toMask(VehicleCreateFlags::EnableSuspensionForcePoint)) != 0u;
  vs.mWheels.reserve(desc.wheels.size());
  for (const VehicleWheelDesc& wd : desc.wheels) {
    std::array<float, 3> sDir{}, sAx{}, wUp{}, wFwd{};
    (void)tryNormalize3(wd.suspensionDirection, sDir);
    (void)tryNormalize3(wd.steeringAxis, sAx);
    (void)tryNormalize3(wd.wheelUp, wUp);
    (void)tryNormalize3(wd.wheelForward, wFwd);

    JPH::Ref<JPH::WheelSettingsWV> w = new JPH::WheelSettingsWV();
    w->mPosition = JPH::Vec3(wd.position[0], wd.position[1], wd.position[2]);
    w->mSuspensionForcePoint =
        JPH::Vec3(wd.suspensionForcePoint[0], wd.suspensionForcePoint[1], wd.suspensionForcePoint[2]);
    w->mEnableSuspensionForcePoint = enableForcePt;
    w->mSuspensionDirection = JPH::Vec3(sDir[0], sDir[1], sDir[2]);
    w->mSteeringAxis = JPH::Vec3(sAx[0], sAx[1], sAx[2]);
    w->mWheelUp = JPH::Vec3(wUp[0], wUp[1], wUp[2]);
    w->mWheelForward = JPH::Vec3(wFwd[0], wFwd[1], wFwd[2]);
    w->mSuspensionMinLength = wd.suspensionMinLength;
    w->mSuspensionMaxLength = wd.suspensionMaxLength;
    w->mSuspensionPreloadLength = wd.suspensionPreloadLength;
    w->mSuspensionSpring = JPH::SpringSettings(JPH::ESpringMode::FrequencyAndDamping, wd.suspensionFrequency,
                                               wd.suspensionDamping);
    w->mRadius = wd.radius;
    w->mWidth = wd.width;
    w->mInertia = wd.inertia;
    w->mAngularDamping = wd.angularDamping;
    w->mMaxSteerAngle = wd.maxSteerAngleRadians;
    w->mMaxBrakeTorque = wd.maxBrakeTorque;
    w->mMaxHandBrakeTorque = wd.maxHandBrakeTorque;
    for (auto& pt : w->mLongitudinalFriction.mPoints) pt.mY *= wd.longitudinalFrictionScale;
    for (auto& pt : w->mLateralFriction.mPoints) pt.mY *= wd.lateralFrictionScale;
    vs.mWheels.push_back(JPH::Ref<JPH::WheelSettings>(w.GetPtr()));
  }

  for (std::uint32_t i = 0u; i < desc.antiRollBarCount; ++i) {
    JPH::VehicleAntiRollBar arb;
    arb.mLeftWheel = desc.antiRollBars[i].leftWheel;
    arb.mRightWheel = desc.antiRollBars[i].rightWheel;
    arb.mStiffness = desc.antiRollBars[i].stiffness;
    vs.mAntiRollBars.push_back(arb);
  }

  JPH::Ref<JPH::WheeledVehicleControllerSettings> ctrl = new JPH::WheeledVehicleControllerSettings();
  ctrl->mEngine.mMaxTorque = desc.engineMaxTorque;
  ctrl->mEngine.mMinRPM = desc.engineMinRpm;
  ctrl->mEngine.mMaxRPM = desc.engineMaxRpm;
  ctrl->mEngine.mInertia = desc.engineInertia;
  ctrl->mEngine.mAngularDamping = desc.engineAngularDamping;
  ctrl->mTransmission.mMode = (desc.transmissionMode == VehicleTransmissionMode::Manual)
                                  ? JPH::ETransmissionMode::Manual
                                  : JPH::ETransmissionMode::Auto;
  ctrl->mTransmission.mShiftUpRPM = desc.shiftUpRpm;
  ctrl->mTransmission.mShiftDownRPM = desc.shiftDownRpm;
  ctrl->mTransmission.mClutchStrength = desc.clutchStrength;
  ctrl->mTransmission.mSwitchTime = desc.switchTime;
  ctrl->mDifferentialLimitedSlipRatio = desc.differentialLimitedSlipRatio;

  if (desc.differentialCount > 0u) {
    ctrl->mDifferentials.resize(desc.differentialCount);
    for (std::uint32_t i = 0u; i < desc.differentialCount; ++i) {
      JPH::VehicleDifferentialSettings& dst = ctrl->mDifferentials[i];
      const VehicleDifferentialDesc& src = desc.differentials[i];
      dst.mLeftWheel = src.leftWheel;
      dst.mRightWheel = src.rightWheel;
      dst.mDifferentialRatio = src.differentialRatio;
      dst.mLeftRightSplit = src.leftRightSplit;
      dst.mLimitedSlipRatio = src.limitedSlipRatio;
      dst.mEngineTorqueRatio = src.engineTorqueRatio;
    }
  } else if (desc.wheels.size() >= 2u) {
    // Default single rear/front differential across first two wheels if none specified.
    ctrl->mDifferentials.resize(1);
    ctrl->mDifferentials[0].mLeftWheel = 0;
    ctrl->mDifferentials[0].mRightWheel = 1;
    ctrl->mDifferentials[0].mEngineTorqueRatio = 1.0f;
  }

  vs.mController = ctrl;

  JPH::Ref<JPH::VehicleConstraint> constraint = new JPH::VehicleConstraint(chassisBody, vs);
  JPH::Ref<JPH::VehicleCollisionTester> tester;
  if (desc.collisionTesterKind == VehicleCollisionTesterKind::Ray) {
    tester = new JPH::VehicleCollisionTesterRay(movingLayer);
  } else if (desc.collisionTesterKind == VehicleCollisionTesterKind::CastSphere) {
    tester = new JPH::VehicleCollisionTesterCastSphere(movingLayer, desc.collisionTesterRadius);
  } else {
    tester = new JPH::VehicleCollisionTesterCastCylinder(movingLayer, 0.1f);
  }
  if (wheelBodyFilter != nullptr) {
    tester->SetBodyFilter(wheelBodyFilter);
  }
  constraint->SetVehicleCollisionTester(tester.GetPtr());
  return R::Ok(BuiltJoltVehicle{constraint, tester});
}

void applyJoltVehicleControl(JPH::VehicleConstraint& constraint,
                             JPH::PhysicsSystem& system,
                             const VehicleControlInput& ctrl) {
  auto* wvc = static_cast<JPH::WheeledVehicleController*>(constraint.GetController());
  if (wvc == nullptr) return;

  if ((ctrl.flags & toMask(VehicleControlFlags::SetDriverInput)) != 0u) {
    const float fwd = std::clamp(ctrl.forward, -1.0f, 1.0f);
    const float right = std::clamp(ctrl.right, -1.0f, 1.0f);
    const float brake = std::clamp(ctrl.brake, 0.0f, 1.0f);
    const float handBrake = std::clamp(ctrl.handBrake, 0.0f, 1.0f);
    wvc->SetDriverInput(fwd, right, brake, handBrake);
    if ((ctrl.flags & toMask(VehicleControlFlags::WakeBody)) != 0u &&
        (std::fabs(fwd) > 1e-4f || std::fabs(right) > 1e-4f || brake > 1e-4f || handBrake > 1e-4f)) {
      if (const JPH::Body* b = constraint.GetVehicleBody()) {
        system.GetBodyInterfaceNoLock().ActivateBody(b->GetID());
      }
    }
  }
  if ((ctrl.flags & toMask(VehicleControlFlags::SetManualGear)) != 0u) {
    wvc->GetTransmission().Set(ctrl.manualGear, std::clamp(ctrl.clutchFriction, 0.0f, 1.0f));
  }
  if ((ctrl.flags & toMask(VehicleControlFlags::WakeBody)) != 0u) {
    if (const JPH::Body* b = constraint.GetVehicleBody()) {
      system.GetBodyInterfaceNoLock().ActivateBody(b->GetID());
    }
  }
}

void snapshotJoltVehicleState(const JPH::VehicleConstraint& constraint,
                              VehicleHandle handle,
                              BodyHandle chassisHandle,
                              EntityRef chassisEntity,
                              std::uint32_t tagId,
                              const std::vector<EntityRef>& wheelEntities,
                              const ResolveContactEntityFn& resolveContactEntity,
                              VehicleState& outState,
                              std::vector<VehicleWheelState>& outWheels) {
  const auto& wheels = constraint.GetWheels();
  const std::uint32_t wheelCount = static_cast<std::uint32_t>(wheels.size());
  outWheels.resize(wheelCount);

  std::uint32_t groundedCount = 0u;
  for (std::uint32_t i = 0u; i < wheelCount; ++i) {
    const auto* w = static_cast<const JPH::WheelWV*>(wheels[i]);
    VehicleWheelState& ws = outWheels[i];
    ws = VehicleWheelState{};
    ws.vehicle = handle;
    ws.wheelIndex = i;
    ws.visualEntity = (i < wheelEntities.size()) ? wheelEntities[i] : EntityRef{};

    // Wheel world transform: cylinder aligned with local X right, Y up (matching Atlantis meshes).
    const JPH::RMat44 wMat = constraint.GetWheelWorldTransform(i, JPH::Vec3::sAxisX(), JPH::Vec3::sAxisY());
    const JPH::RVec3 wPos = wMat.GetTranslation();
    const JPH::Quat wRot = wMat.GetQuaternion();
    ws.worldPosition = {static_cast<float>(wPos.GetX()), static_cast<float>(wPos.GetY()),
                        static_cast<float>(wPos.GetZ())};
    ws.worldRotation = {wRot.GetX(), wRot.GetY(), wRot.GetZ(), wRot.GetW()};
    ws.suspensionLength = w->GetSuspensionLength();
    ws.steerAngleRadians = w->GetSteerAngle();
    ws.rotationAngleRadians = w->GetRotationAngle();
    ws.angularVelocity = w->GetAngularVelocity();
    ws.longitudinalSlip = w->mLongitudinalSlip;
    ws.lateralSlip = w->mLateralSlip;

    if (w->HasHitHardPoint()) ws.flags |= toMask(VehicleWheelStateFlags::HitHardPoint);
    if (w->HasContact()) {
      ws.flags |= toMask(VehicleWheelStateFlags::HasContact);
      ++groundedCount;
      const JPH::RVec3 cp = w->GetContactPosition();
      const JPH::Vec3 cn = w->GetContactNormal();
      ws.contactPoint = {static_cast<float>(cp.GetX()), static_cast<float>(cp.GetY()), static_cast<float>(cp.GetZ())};
      ws.contactNormal = {cn.GetX(), cn.GetY(), cn.GetZ()};
      if (resolveContactEntity) {
        ws.contactEntity = resolveContactEntity(w->GetContactBodyID());
      }
    }
  }

  outState = VehicleState{};
  outState.vehicle = handle;
  outState.chassisBody = chassisHandle;
  outState.chassisEntity = chassisEntity;
  outState.tagId = tagId;
  outState.wheelCount = wheelCount;
  outState.groundedWheelCount = groundedCount;
  if (groundedCount > 0u) outState.flags |= toMask(VehicleStateFlags::AnyWheelGrounded);
  if (wheelCount > 0u && groundedCount == wheelCount) outState.flags |= toMask(VehicleStateFlags::AllWheelsGrounded);

  if (const JPH::Body* body = constraint.GetVehicleBody()) {
    if (body->IsActive()) outState.flags |= toMask(VehicleStateFlags::Active);
    const JPH::Vec3 vel = body->GetLinearVelocity();
    outState.speedMetersPerSecond = vel.Length();
    const JPH::Vec3 worldForward = body->GetRotation() * constraint.GetLocalForward();
    outState.forwardSpeedMetersPerSecond = vel.Dot(worldForward);
  }
  if (const auto* wvc = static_cast<const JPH::WheeledVehicleController*>(constraint.GetController())) {
    outState.engineRpm = wvc->GetEngine().GetCurrentRPM();
    outState.currentGear = wvc->GetTransmission().GetCurrentGear();
  }
}

void appendVehicleDebugWireframe(const JPH::VehicleConstraint& constraint,
                                 std::uint32_t maxSegments,
                                 std::vector<DebugLineSegment>& outSegments) {
  const JPH::Body* body = constraint.GetVehicleBody();
  if (body == nullptr) return;
  const JPH::RMat44 bodyXf = body->GetWorldTransform();

  constexpr std::array<float, 4> kColorStrut = {1.00f, 0.85f, 0.15f, 0.96f};
  constexpr std::array<float, 4> kColorWheelHit = {0.20f, 0.98f, 0.55f, 0.96f};
  constexpr std::array<float, 4> kColorWheelAir = {0.95f, 0.45f, 0.25f, 0.90f};
  constexpr std::array<float, 4> kColorNormal = {0.25f, 0.85f, 1.00f, 0.95f};

  const auto& wheels = constraint.GetWheels();
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(wheels.size()) && outSegments.size() < maxSegments; ++i) {
    const JPH::Wheel* w = wheels[i];
    const JPH::WheelSettings* ws = w->GetSettings();
    const JPH::RVec3 hardPoint = bodyXf * ws->mPosition;
    const JPH::Vec3 suspDirW = bodyXf.Multiply3x3(ws->mSuspensionDirection);
    const JPH::RVec3 wheelCenter = hardPoint + suspDirW * w->GetSuspensionLength();
    pushSeg(outSegments, maxSegments, hardPoint, wheelCenter, kColorStrut);

    const std::array<float, 4>& wCol = w->HasContact() ? kColorWheelHit : kColorWheelAir;
    JPH::Vec3 locFwd, locUp, locRight;
    constraint.GetWheelLocalBasis(w, locFwd, locUp, locRight);
    const JPH::Vec3 wFwd = bodyXf.Multiply3x3(locFwd);
    const JPH::Vec3 wUp = bodyXf.Multiply3x3(locUp);
    const float r = ws->mRadius;
    constexpr int kSteps = 16;
    JPH::RVec3 prev = wheelCenter + wFwd * r;
    for (int s = 1; s <= kSteps && outSegments.size() < maxSegments; ++s) {
      const float a = (2.0f * kPi * static_cast<float>(s)) / static_cast<float>(kSteps);
      const JPH::RVec3 cur = wheelCenter + wFwd * (std::cos(a) * r) + wUp * (std::sin(a) * r);
      pushSeg(outSegments, maxSegments, prev, cur, wCol);
      prev = cur;
    }
    if (w->HasContact() && outSegments.size() < maxSegments) {
      const JPH::RVec3 cp = w->GetContactPosition();
      pushSeg(outSegments, maxSegments, cp, cp + w->GetContactNormal() * 0.35f, kColorNormal);
    }
  }
}

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace atlantis::physics::detail
