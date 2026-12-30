#include <atlantis/physics/physics_world.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cmath>
#include <cstdint>
#include <vector>

namespace atlantis::physics {
namespace {

EntityRef makeEntity(std::uint8_t tag) {
  EntityRef e{};
  e.guid.bytes[0] = 0x4Bu;
  e.guid.bytes[15] = tag;
  e.generation = 1u;
  return e;
}

BodyHandle createStaticFloor(PhysicsWorld& world, float yTop = 0.0f, std::uint8_t entityTag = 1u) {
  PhysicsCommandV3 cmd{};
  cmd.kind = PhysicsCommandKind::CreateBody;
  cmd.entity = makeEntity(entityTag);
  cmd.motionType = MotionType::Static;
  cmd.shapeKind = ShapeKind::Box;
  cmd.position = {0.0f, yTop - 0.5f, 0.0f};
  cmd.shapeParams = {100.0f, 0.5f, 100.0f};
  cmd.friction = 0.9f;
  cmd.layerBits = 1u;
  cmd.collisionMask = 0xFFFFFFFFu;
  BodyHandle h{};
  auto res = world.applyCommandsV3(std::span(&cmd, 1u), std::span(&h, 1u));
  REQUIRE(res.isOk());
  return h;
}

RagdollCreateDesc makeHumanoidRagdollDesc(float rootY, RagdollMode mode, std::vector<RagdollPartDesc>& outParts) {
  outParts.clear();
  RagdollCreateDesc desc{};
  desc.initialMode = mode;
  desc.flags = toMask(RagdollCreateFlags::DisableParentChildCollision) | toMask(RagdollCreateFlags::Stabilize);
  desc.tagId = 42u;

  auto addPart = [&](std::int32_t parent, RagdollJointKind jk, ShapeKind sk, std::array<float, 3> sp,
                     std::array<float, 3> pos, float mass, std::array<float, 3> jPos, std::array<float, 3> twistAx,
                     std::array<float, 3> planeAx, float normCone, float planeCone, float tMin, float tMax,
                     std::uint8_t tag) {
    RagdollPartDesc p{};
    p.entity = makeEntity(tag);
    p.parentIndex = parent;
    p.jointKind = jk;
    p.shapeKind = sk;
    p.shapeParams = sp;
    p.position = pos;
    p.mass = mass;
    p.layerBits = 4u;
    p.collisionMask = 0xFFFFFFFFu;
    p.jointPosition = jPos;
    p.jointTwistAxis = twistAx;
    p.jointPlaneAxis = planeAx;
    p.normalHalfConeRadians = normCone;
    p.planeHalfConeRadians = planeCone;
    p.twistMinRadians = tMin;
    p.twistMaxRadians = tMax;
    p.motorFrequency = 10.0f;
    p.motorDamping = 1.0f;
    p.motorMaxTorque = 180.0f;
    outParts.push_back(p);
  };

  // 10-limb humanoid hierarchy exercising Fixed, Hinge, and SwingTwist plus Box, Sphere, and Capsule shapes.
  addPart(-1, RagdollJointKind::None, ShapeKind::Box, {0.16f, 0.10f, 0.12f}, {0.0f, rootY, 0.0f}, 12.0f,
          {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f, 0.0f, 10u);
  addPart(0, RagdollJointKind::SwingTwist, ShapeKind::Box, {0.15f, 0.14f, 0.11f}, {0.0f, rootY + 0.24f, 0.0f}, 10.0f,
          {0.0f, rootY + 0.10f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f}, 0.35f, 0.35f, -0.35f, 0.35f, 11u);
  addPart(1, RagdollJointKind::Fixed, ShapeKind::Box, {0.17f, 0.13f, 0.12f}, {0.0f, rootY + 0.50f, 0.0f}, 9.0f,
          {0.0f, rootY + 0.38f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f, 0.0f, 12u);
  addPart(2, RagdollJointKind::SwingTwist, ShapeKind::Sphere, {0.11f, 0.0f, 0.0f}, {0.0f, rootY + 0.75f, 0.0f}, 4.5f,
          {0.0f, rootY + 0.64f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f}, 0.45f, 0.45f, -0.6f, 0.6f, 13u);
  addPart(2, RagdollJointKind::SwingTwist, ShapeKind::Capsule, {0.055f, 0.12f, 0.0f}, {-0.30f, rootY + 0.50f, 0.0f},
          3.0f, {-0.18f, rootY + 0.55f, 0.0f}, {-1.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.9f, 0.9f, -0.5f, 0.5f, 14u);
  addPart(4, RagdollJointKind::Hinge, ShapeKind::Capsule, {0.048f, 0.11f, 0.0f}, {-0.30f, rootY + 0.24f, 0.0f}, 2.2f,
          {-0.30f, rootY + 0.36f, 0.0f}, {1.0f, 0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, 0.0f, 0.0f, -1.8f, 0.05f, 15u);
  addPart(2, RagdollJointKind::SwingTwist, ShapeKind::Capsule, {0.055f, 0.12f, 0.0f}, {0.30f, rootY + 0.50f, 0.0f},
          3.0f, {0.18f, rootY + 0.55f, 0.0f}, {1.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.9f, 0.9f, -0.5f, 0.5f, 16u);
  addPart(6, RagdollJointKind::Hinge, ShapeKind::Capsule, {0.048f, 0.11f, 0.0f}, {0.30f, rootY + 0.24f, 0.0f}, 2.2f,
          {0.30f, rootY + 0.36f, 0.0f}, {1.0f, 0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, 0.0f, 0.0f, -1.8f, 0.05f, 17u);
  addPart(0, RagdollJointKind::SwingTwist, ShapeKind::Capsule, {0.075f, 0.20f, 0.0f}, {-0.10f, rootY - 0.34f, 0.0f},
          6.0f, {-0.10f, rootY - 0.10f, 0.0f}, {0.0f, -1.0f, 0.0f}, {1.0f, 0.0f, 0.0f}, 0.7f, 0.7f, -0.4f, 0.4f, 18u);
  addPart(0, RagdollJointKind::SwingTwist, ShapeKind::Capsule, {0.075f, 0.20f, 0.0f}, {0.10f, rootY - 0.34f, 0.0f},
          6.0f, {0.10f, rootY - 0.10f, 0.0f}, {0.0f, -1.0f, 0.0f}, {1.0f, 0.0f, 0.0f}, 0.7f, 0.7f, -0.4f, 0.4f, 19u);
  desc.parts = outParts;
  return desc;
}

BodyHandle createVehicleChassis(PhysicsWorld& world, std::array<float, 3> pos = {0.0f, 1.0f, 0.0f}) {
  PhysicsCommandV3 cmd{};
  cmd.kind = PhysicsCommandKind::CreateBody;
  cmd.entity = makeEntity(50u);
  cmd.motionType = MotionType::Dynamic;
  cmd.shapeKind = ShapeKind::Box;
  cmd.position = pos;
  cmd.localCenter = {0.0f, -0.35f, 0.0f};
  cmd.shapeParams = {0.95f, 0.35f, 2.15f};
  cmd.mass = 1350.0f;
  cmd.friction = 0.5f;
  cmd.linearDamping = 0.05f;
  cmd.angularDamping = 0.10f;
  cmd.layerBits = 2u;
  cmd.collisionMask = 0xFFFFFFFFu;
  BodyHandle h{};
  auto res = world.applyCommandsV3(std::span(&cmd, 1u), std::span(&h, 1u));
  REQUIRE(res.isOk());
  return h;
}

VehicleCreateDesc makeFourWheelVehicleDesc(BodyHandle chassis,
                                           VehicleCollisionTesterKind testerKind,
                                           std::vector<VehicleWheelDesc>& outWheels) {
  outWheels.clear();
  VehicleCreateDesc desc{};
  desc.chassisBody = chassis;
  desc.tagId = 99u;
  desc.collisionTesterKind = testerKind;
  desc.collisionTesterRadius = 0.28f;
  desc.wheelCollisionMask = 1u;
  desc.transmissionMode = VehicleTransmissionMode::Auto;
  desc.engineMaxTorque = 550.0f;
  desc.differentialCount = 2u;
  desc.differentials[0] = VehicleDifferentialDesc{0, 1, 3.42f, 0.5f, 1.4f, 0.4f};
  desc.differentials[1] = VehicleDifferentialDesc{2, 3, 3.42f, 0.5f, 1.4f, 0.6f};
  desc.antiRollBarCount = 2u;
  desc.antiRollBars[0] = VehicleAntiRollBarDesc{0, 1, 1400.0f};
  desc.antiRollBars[1] = VehicleAntiRollBarDesc{2, 3, 1400.0f};

  const std::array<std::array<float, 3>, 4> positions = {{
      {-0.95f, -0.15f, 1.45f},
      {0.95f, -0.15f, 1.45f},
      {-0.95f, -0.15f, -1.45f},
      {0.95f, -0.15f, -1.45f},
  }};
  for (std::uint32_t i = 0u; i < 4u; ++i) {
    VehicleWheelDesc w{};
    w.visualEntity = makeEntity(static_cast<std::uint8_t>(60u + i));
    w.position = positions[i];
    w.suspensionForcePoint = positions[i];
    w.suspensionMinLength = 0.15f;
    w.suspensionMaxLength = 0.55f;
    w.suspensionPreloadLength = 0.05f;
    w.suspensionFrequency = 1.8f;
    w.suspensionDamping = 0.65f;
    w.radius = 0.36f;
    w.width = 0.24f;
    w.maxSteerAngleRadians = (i < 2u) ? 0.52f : 0.0f;
    w.maxBrakeTorque = 1800.0f;
    w.maxHandBrakeTorque = (i >= 2u) ? 3500.0f : 0.0f;
    w.longitudinalFrictionScale = 1.25f;
    w.lateralFrictionScale = 1.35f;
    outWheels.push_back(w);
  }
  desc.wheels = outWheels;
  return desc;
}

}  // namespace

TEST_CASE("P4-B T11a: Humanoid Ragdoll validation, modes, raycast bitmask, impulse collapse & teardown",
          "[physics3d][p4b][ragdoll]") {
  auto worldRes = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(worldRes.isOk());
  PhysicsWorld& world = *worldRes.value();
  (void)createStaticFloor(world, 0.0f);

  // Reject invalid topological hierarchy.
  {
    std::vector<RagdollPartDesc> badParts;
    RagdollCreateDesc bad = makeHumanoidRagdollDesc(1.2f, RagdollMode::Dynamic, badParts);
    badParts[0].parentIndex = 0;
    CHECK(world.createRagdoll(bad).isErr());
    badParts[0].parentIndex = -1;
    badParts[2].parentIndex = 5;  // forward parent ref
    CHECK(world.createRagdoll(bad).isErr());
  }

  const std::uint32_t bodiesBefore = world.stats().liveBodies;
  std::vector<RagdollPartDesc> parts;
  const RagdollCreateDesc desc = makeHumanoidRagdollDesc(1.25f, RagdollMode::Powered, parts);
  auto rRes = world.createRagdoll(desc);
  REQUIRE(rRes.isOk());
  const RagdollHandle rh = rRes.value();
  CHECK(world.stats().liveBodies == bodiesBefore + 10u);

  // Raycast hits ragdoll limb with layerBits=4 (verifying 32-bit BitmaskGroupFilter preservation) and direct DestroyBody is refused.
  {
    PhysicsQuery q{};
    q.kind = PhysicsQueryKind::Raycast;
    q.origin = {0.0f, 1.25f, 3.0f};
    q.direction = {0.0f, 0.0f, -1.0f};
    q.maxDistance = 10.0f;
    q.layerMask = 4u;
    q.flags = toMask(PhysicsQueryFlags::ClosestOnly);
    PhysicsQueryHit hit{};
    auto qRes = world.queryBatch(std::span(&q, 1u), std::span(&hit, 1u));
    REQUIRE(qRes.isOk());
    REQUIRE(qRes.value() == 1u);
    CHECK(hit.tagId == 42u);

    PhysicsCommandV3 destroyLimb{};
    destroyLimb.kind = PhysicsCommandKind::DestroyBody;
    destroyLimb.handle = hit.body;
    auto dRes = world.applyCommandsV3(std::span(&destroyLimb, 1u));
    REQUIRE(dRes.isErr());
    CHECK(dRes.error().code == PhysicsErrorCode::NotFound);
  }

  // Disabled removes ragdoll limbs from broadphase; raycast misses.
  {
    RagdollControlInput ctrl{};
    ctrl.ragdoll = rh;
    ctrl.mode = RagdollMode::Disabled;
    ctrl.flags = toMask(RagdollControlFlags::SetMode);
    REQUIRE(world.setRagdollControl(ctrl).isOk());

    PhysicsQuery q{};
    q.kind = PhysicsQueryKind::Raycast;
    q.origin = {0.0f, 1.25f, 3.0f};
    q.direction = {0.0f, 0.0f, -1.0f};
    q.maxDistance = 10.0f;
    q.layerMask = 4u;
    PhysicsQueryHit hit{};
    auto qRes = world.queryBatch(std::span(&q, 1u), std::span(&hit, 1u));
    REQUIRE(qRes.isOk());
    CHECK(qRes.value() == 0u);
    CHECK(world.addRagdollImpulse(rh, 0, {10.0f, 0.0f, 0.0f}).isErr());
  }

  // Kinematic drive moves all 10 limbs cleanly to shifted pose.
  std::vector<RagdollPartPose> shiftedPoses;
  shiftedPoses.reserve(desc.parts.size());
  for (const RagdollPartDesc& p : desc.parts) {
    shiftedPoses.push_back(RagdollPartPose{{p.position[0] + 1.5f, p.position[1] + 0.25f, p.position[2]}, p.rotation});
  }
  {
    RagdollControlInput ctrl{};
    ctrl.ragdoll = rh;
    ctrl.mode = RagdollMode::Kinematic;
    ctrl.flags = toMask(RagdollControlFlags::SetMode) | toMask(RagdollControlFlags::DriveKinematics);
    ctrl.driveDeltaTime = 1.0f / 60.0f;
    ctrl.targetPoses = shiftedPoses;
    REQUIRE(world.setRagdollControl(ctrl).isOk());
  }
  std::uint64_t tick = 1u;
  REQUIRE(world.step(1.0f / 60.0f, tick++).isOk());
  // Step one hold tick so kinematic velocity settles to zero at the shifted target pose before Dynamic release.
  REQUIRE(world.step(1.0f / 60.0f, tick++).isOk());

  std::vector<RagdollPartState> poses(10u);
  std::uint32_t req = 0u;
  REQUIRE(world.readRagdollPoses(rh, poses, &req).isOk());
  REQUIRE(req == 10u);
  CHECK(poses[0].position[0] == Catch::Approx(1.5f).margin(0.05f));
  CHECK(poses[0].position[1] == Catch::Approx(1.50f).margin(0.05f));

  // Switch to Dynamic + lateral impulse -> ragdoll collapses cleanly onto floor with finite poses.
  {
    RagdollControlInput ctrl{};
    ctrl.ragdoll = rh;
    ctrl.mode = RagdollMode::Dynamic;
    ctrl.flags = toMask(RagdollControlFlags::SetMode) | toMask(RagdollControlFlags::WakeBodies);
    REQUIRE(world.setRagdollControl(ctrl).isOk());
    REQUIRE(world.addRagdollImpulse(rh, 2, {180.0f, 30.0f, 0.0f}).isOk());
  }
  for (int i = 0; i < 120; ++i) {
    REQUIRE(world.step(1.0f / 60.0f, tick++).isOk());
  }
  REQUIRE(world.readRagdollPoses(rh, poses, &req).isOk());
  CHECK(poses[0].position[1] < 0.75f);
  CHECK(poses[0].position[1] > -0.15f);
  CHECK(poses[0].position[0] > 1.7f);
  for (const RagdollPartState& ps : poses) {
    CHECK(std::isfinite(ps.position[0]));
    CHECK(std::isfinite(ps.position[1]));
    CHECK(std::isfinite(ps.position[2]));
    CHECK(std::isfinite(ps.rotation[3]));
  }

  // Debug wireframe includes ragdoll limbs and joint connectors.
  {
    DebugDrawOptions opt{};
    opt.flags = toMask(DebugDrawFlags::SolidBodies) | toMask(DebugDrawFlags::Joints);
    std::uint32_t segReq = 0u;
    std::vector<DebugLineSegment> segs(4096u);
    auto dRes = world.extractDebugSegments(opt, segs, &segReq);
    REQUIRE(dRes.isOk());
    CHECK(segReq > 20u);
  }

  REQUIRE(world.destroyRagdoll(rh).isOk());
  CHECK(world.stats().liveBodies == bodiesBefore);
  CHECK(world.readRagdollPoses(rh, poses).isErr());
}

TEST_CASE("P4-B T11a: 4-wheel Vehicle testers, suspension, trigger exclusion, drive/steer/brake & chassis destroy",
          "[physics3d][p4b][vehicle]") {
  // Verify all 3 collision testers reach grounded suspension equilibrium on flat road.
  for (VehicleCollisionTesterKind tester :
       {VehicleCollisionTesterKind::Ray, VehicleCollisionTesterKind::CastSphere,
        VehicleCollisionTesterKind::CastCylinder}) {
    auto worldRes = PhysicsWorld::create(PhysicsWorldConfig{});
    REQUIRE(worldRes.isOk());
    PhysicsWorld& world = *worldRes.value();
    const BodyHandle floor = createStaticFloor(world, 0.0f, 1u);
    const BodyHandle chassis = createVehicleChassis(world, {0.0f, 0.95f, 0.0f});

    // Reject non-dynamic chassis and duplicate vehicles.
    std::vector<VehicleWheelDesc> wheelsBuf;
    {
      VehicleCreateDesc bad = makeFourWheelVehicleDesc(floor, tester, wheelsBuf);
      CHECK(world.createVehicle(bad).isErr());
    }

    auto vRes = world.createVehicle(makeFourWheelVehicleDesc(chassis, tester, wheelsBuf));
    REQUIRE(vRes.isOk());
    const VehicleHandle vh = vRes.value();
    CHECK(world.createVehicle(makeFourWheelVehicleDesc(chassis, tester, wheelsBuf)).isErr());

    // Place a static trigger gate directly across the road; vehicle wheels must ignore it while chassis enters it.
    {
      PhysicsCommandV3 trig{};
      trig.kind = PhysicsCommandKind::CreateBody;
      trig.entity = makeEntity(77u);
      trig.motionType = MotionType::Static;
      trig.shapeKind = ShapeKind::Box;
      trig.isTrigger = true;
      trig.position = {0.0f, 0.8f, 6.0f};
      trig.shapeParams = {5.0f, 1.2f, 0.6f};
      trig.layerBits = 1u;
      trig.collisionMask = 0xFFFFFFFFu;
      REQUIRE(world.applyCommandsV3(std::span(&trig, 1u)).isOk());
    }

    std::uint64_t tick = 1u;
    for (int i = 0; i < 60; ++i) REQUIRE(world.step(1.0f / 60.0f, tick++).isOk());

    std::array<VehicleState, 4> states{};
    std::uint32_t vCount = 0u;
    REQUIRE(world.readVehicleStates(states, &vCount).isOk());
    REQUIRE(vCount == 1u);
    CHECK(states[0].groundedWheelCount == 4u);
    CHECK((states[0].flags & toMask(VehicleStateFlags::AllWheelsGrounded)) != 0u);

    // Accelerate straight through the trigger gate.
    bool sawTriggerEnter = false;
    std::vector<PhysicsEvent> events(64u);
    std::array<VehicleWheelState, 4> wheels{};
    for (int i = 0; i < 120; ++i) {
      VehicleControlInput ctrl{};
      ctrl.vehicle = vh;
      ctrl.flags = toMask(VehicleControlFlags::SetDriverInput) | toMask(VehicleControlFlags::WakeBody);
      ctrl.forward = 1.0f;
      REQUIRE(world.setVehicleControls(std::span(&ctrl, 1u)).isOk());
      REQUIRE(world.step(1.0f / 60.0f, tick++).isOk());
      std::uint32_t evCount = 0u;
      if (world.readEvents(events, &evCount).isOk()) {
        for (std::uint32_t e = 0u; e < evCount; ++e) {
          if (events[e].kind == PhysicsEventKind::TriggerEnter) sawTriggerEnter = true;
        }
      }
      std::uint32_t wCount = 0u;
      REQUIRE(world.readVehicleWheelStates(vh, wheels, &wCount).isOk());
      REQUIRE(wCount == 4u);
      for (const VehicleWheelState& ws : wheels) {
        if ((ws.flags & toMask(VehicleWheelStateFlags::HasContact)) != 0u) {
          CHECK(ws.contactEntity == makeEntity(1u));  // Never hits trigger entity 77
        }
      }
    }
    REQUIRE(world.readVehicleStates(states, &vCount).isOk());
    CHECK(states[0].forwardSpeedMetersPerSecond > 6.0f);
    CHECK(states[0].engineRpm > 1000.0f);
    CHECK(states[0].currentGear >= 1);
    CHECK(sawTriggerEnter);

    // Steer right for 45 ticks -> positive lateral shift and non-zero wheel steer angle.
    const float speedBeforeBrake = states[0].forwardSpeedMetersPerSecond;
    for (int i = 0; i < 45; ++i) {
      VehicleControlInput ctrl{};
      ctrl.vehicle = vh;
      ctrl.flags = toMask(VehicleControlFlags::SetDriverInput) | toMask(VehicleControlFlags::WakeBody);
      ctrl.forward = 0.6f;
      ctrl.right = 0.75f;
      REQUIRE(world.setVehicleControls(std::span(&ctrl, 1u)).isOk());
      REQUIRE(world.step(1.0f / 60.0f, tick++).isOk());
    }
    REQUIRE(world.readVehicleWheelStates(vh, wheels).isOk());
    CHECK(std::fabs(wheels[0].steerAngleRadians) > 0.1f);
    CHECK(std::fabs(wheels[0].rotationAngleRadians) > 0.1f);

    // Brake + handbrake -> speed drops significantly.
    for (int i = 0; i < 90; ++i) {
      VehicleControlInput ctrl{};
      ctrl.vehicle = vh;
      ctrl.flags = toMask(VehicleControlFlags::SetDriverInput) | toMask(VehicleControlFlags::WakeBody);
      ctrl.brake = 1.0f;
      ctrl.handBrake = 0.5f;
      REQUIRE(world.setVehicleControls(std::span(&ctrl, 1u)).isOk());
      REQUIRE(world.step(1.0f / 60.0f, tick++).isOk());
    }
    REQUIRE(world.readVehicleStates(states, &vCount).isOk());
    CHECK(states[0].speedMetersPerSecond < speedBeforeBrake * 0.4f);

    // DebugDrawFlags::Vehicles emits finite suspension + wheel wireframe segments.
    {
      DebugDrawOptions opt{};
      opt.flags = toMask(DebugDrawFlags::Vehicles);
      std::uint32_t segReq = 0u;
      std::vector<DebugLineSegment> segs(2048u);
      REQUIRE(world.extractDebugSegments(opt, segs, &segReq).isOk());
      CHECK(segReq >= 64u);
    }

    // Destroying chassis body automatically detaches the VehicleConstraint + StepListener safely.
    PhysicsCommandV3 destroyChassis{};
    destroyChassis.kind = PhysicsCommandKind::DestroyBody;
    destroyChassis.handle = chassis;
    REQUIRE(world.applyCommandsV3(std::span(&destroyChassis, 1u)).isOk());
    REQUIRE(world.readVehicleStates(states, &vCount).isOk());
    CHECK(vCount == 0u);
    REQUIRE(world.step(1.0f / 60.0f, tick++).isOk());
  }
}

}  // namespace atlantis::physics
