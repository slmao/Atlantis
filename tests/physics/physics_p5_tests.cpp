#include <atlantis/physics/physics_batch.h>
#include <atlantis/physics/physics_world.h>

#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <sstream>
#include <string>
#include <vector>

using namespace atlantis::physics;

namespace {

constexpr float kDt = 1.0f / 60.0f;

PhysicsGuid makeGuid(std::uint32_t id) noexcept {
  PhysicsGuid g{};
  g.bytes[0] = 0x36u;
  g.bytes[1] = 0x10u;
  g.bytes[12] = static_cast<std::uint8_t>((id >> 24u) & 0xFFu);
  g.bytes[13] = static_cast<std::uint8_t>((id >> 16u) & 0xFFu);
  g.bytes[14] = static_cast<std::uint8_t>((id >> 8u) & 0xFFu);
  g.bytes[15] = static_cast<std::uint8_t>(id & 0xFFu);
  return g;
}

EntityRef makeEntity(std::uint32_t id) noexcept { return EntityRef{makeGuid(id), 1u}; }

PhysicsCommandV2 makeBoxCmd(std::uint32_t id,
                            MotionType motion,
                            std::array<float, 3> pos,
                            std::array<float, 3> halfExtents,
                            float mass = 1.0f,
                            bool isTrigger = false) noexcept {
  PhysicsCommandV2 c{};
  c.kind = PhysicsCommandKind::CreateBody;
  c.entity = makeEntity(id);
  c.motionType = motion;
  c.shapeKind = ShapeKind::Box;
  c.motionQuality = MotionQuality::Discrete;
  c.allowSleep = true;
  c.enabled = true;
  c.isTrigger = isTrigger;
  c.layerBits = 1u;
  c.collisionMask = 0xFFFFFFFFu;
  c.tagId = id;
  c.colliderId = 1u;
  c.mass = mass;
  c.gravityFactor = 1.0f;
  c.friction = 0.6f;
  c.restitution = 0.1f;
  c.linearDamping = 0.05f;
  c.angularDamping = 0.05f;
  c.position = pos;
  c.rotation = {0.0f, 0.0f, 0.0f, 1.0f};
  c.shapeParams = halfExtents;
  c.scale = {1.0f, 1.0f, 1.0f};
  return c;
}

struct MultiFeatureSceneHandles {
  BodyHandle floor{};
  BodyHandle platform{};
  BodyHandle trigger{};
  BodyHandle doorBody{};
  BodyHandle crateA{};
  BodyHandle crateB{};
  BodyHandle chassis{};
  CharacterHandle character{};
  JointHandle breakJoint{};
  JointHandle hingeJoint{};
  RagdollHandle ragdoll{};
  VehicleHandle vehicle{};
};

MultiFeatureSceneHandles buildCanonicalScene(PhysicsWorld& world) {
  MultiFeatureSceneHandles h{};
  std::vector<PhysicsCommandV2> cmds;
  // 1. Wide static road floor at y=0 (top surface y=0).
  cmds.push_back(makeBoxCmd(1u, MotionType::Static, {0.0f, -0.5f, 0.0f}, {80.0f, 0.5f, 80.0f}, 0.0f));
  // 2. Kinematic moving platform for character.
  cmds.push_back(makeBoxCmd(2u, MotionType::Kinematic, {-10.0f, 0.25f, 0.0f}, {2.0f, 0.25f, 2.0f}, 0.0f));
  // 3. Trigger gate at z = +8 along vehicle path.
  cmds.push_back(makeBoxCmd(3u, MotionType::Static, {0.0f, 1.0f, 8.0f}, {3.0f, 1.5f, 0.8f}, 0.0f, /*isTrigger=*/true));
  // 4. World-anchored hinge door panel.
  cmds.push_back(makeBoxCmd(4u, MotionType::Dynamic, {10.0f, 1.5f, 0.0f}, {0.8f, 1.0f, 0.1f}, 8.0f));
  // 5-6. Breakable fixed-joint crate pair + striker box.
  cmds.push_back(makeBoxCmd(5u, MotionType::Static, {15.0f, 3.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 0.0f));
  cmds.push_back(makeBoxCmd(6u, MotionType::Dynamic, {15.0f, 2.0f, 0.0f}, {0.4f, 0.4f, 0.4f}, 5.0f));
  // 7. 4-wheel vehicle chassis at (0, 1.1, 0).
  PhysicsCommandV2 chassisCmd = makeBoxCmd(7u, MotionType::Dynamic, {0.0f, 1.1f, 0.0f}, {0.9f, 0.35f, 2.0f}, 1200.0f);
  chassisCmd.allowSleep = false;
  cmds.push_back(chassisCmd);
  // 8-13. Small dynamic 2x3 box stack at (-4, *, 6) with rotated top sphere/capsule.
  for (std::uint32_t i = 0u; i < 6u; ++i) {
    const float x = -4.0f + static_cast<float>(i % 2u) * 1.1f;
    const float y = 0.6f + static_cast<float>(i / 2u) * 1.05f;
    PhysicsCommandV2 c = makeBoxCmd(10u + i, MotionType::Dynamic, {x, y, 6.0f}, {0.45f, 0.45f, 0.45f}, 2.0f);
    if (i == 4u) {
      c.shapeKind = ShapeKind::Sphere;
      c.shapeParams = {0.45f, 0.0f, 0.0f};
    } else if (i == 5u) {
      c.shapeKind = ShapeKind::Capsule;
      c.shapeParams = {0.3f, 0.35f, 0.0f};
    }
    cmds.push_back(c);
  }

  std::vector<BodyHandle> handles(cmds.size());
  auto res = world.applyCommandsV2(cmds, handles);
  REQUIRE(res.isOk());
  h.floor = handles[0];
  h.platform = handles[1];
  h.trigger = handles[2];
  h.doorBody = handles[3];
  h.crateA = handles[4];
  h.crateB = handles[5];
  h.chassis = handles[6];

  // World-anchored motorized Hinge door (zero bodyA -> JPH::Body::sFixedToWorld).
  JointCreateDesc hinge{};
  hinge.kind = JointKind::Hinge;
  hinge.bodyB = h.doorBody;
  hinge.anchorA = {9.2f, 1.5f, 0.0f};
  hinge.anchorB = {-0.8f, 0.0f, 0.0f};
  hinge.axisA = {0.0f, 1.0f, 0.0f};
  hinge.axisB = {0.0f, 1.0f, 0.0f};
  hinge.normalA = {1.0f, 0.0f, 0.0f};
  hinge.normalB = {1.0f, 0.0f, 0.0f};
  hinge.limitsMin[0] = -0.2f;
  hinge.limitsMax[0] = 1.6f;
  hinge.flags = toMask(JointCreateFlags::Default);
  auto hingeRes = world.createJoint(hinge);
  REQUIRE(hingeRes.isOk());
  h.hingeJoint = hingeRes.value();

  // Breakable Fixed latch holding crateB under crateA.
  JointCreateDesc fix{};
  fix.kind = JointKind::Fixed;
  fix.bodyA = h.crateA;
  fix.bodyB = h.crateB;
  fix.anchorA = {0.0f, -0.5f, 0.0f};
  fix.anchorB = {0.0f, 0.5f, 0.0f};
  fix.breakForce = 250.0f;
  fix.flags = toMask(JointCreateFlags::Default);
  auto fixRes = world.createJoint(fix);
  REQUIRE(fixRes.isOk());
  h.breakJoint = fixRes.value();

  // CharacterVirtual standing on moving platform.
  CharacterCreateDesc ch{};
  ch.entity = makeEntity(50u);
  ch.position = {-10.0f, 0.52f, 0.0f};
  ch.radius = 0.35f;
  ch.height = 1.8f;
  auto chRes = world.createCharacter(ch);
  REQUIRE(chRes.isOk());
  h.character = chRes.value();

  // 4-part articulated Ragdoll standing at (6, 0.9, 6).
  std::vector<RagdollPartDesc> parts(4u);
  parts[0].parentIndex = -1;
  parts[0].entity = makeEntity(60u);
  parts[0].position = {6.0f, 0.95f, 6.0f};
  parts[0].shapeKind = ShapeKind::Box;
  parts[0].shapeParams = {0.22f, 0.14f, 0.14f};
  parts[0].mass = 14.0f;
  parts[1].parentIndex = 0;
  parts[1].entity = makeEntity(61u);
  parts[1].position = {6.0f, 1.35f, 6.0f};
  parts[1].shapeKind = ShapeKind::Box;
  parts[1].shapeParams = {0.20f, 0.24f, 0.13f};
  parts[1].mass = 18.0f;
  parts[1].jointKind = RagdollJointKind::SwingTwist;
  parts[1].jointPosition = {6.0f, 1.12f, 6.0f};
  parts[2].parentIndex = 1;
  parts[2].entity = makeEntity(62u);
  parts[2].position = {6.0f, 1.75f, 6.0f};
  parts[2].shapeKind = ShapeKind::Sphere;
  parts[2].shapeParams = {0.14f, 0.0f, 0.0f};
  parts[2].mass = 4.5f;
  parts[2].jointKind = RagdollJointKind::SwingTwist;
  parts[2].jointPosition = {6.0f, 1.60f, 6.0f};
  parts[3].parentIndex = 0;
  parts[3].entity = makeEntity(63u);
  parts[3].position = {6.0f, 0.45f, 6.0f};
  parts[3].shapeKind = ShapeKind::Capsule;
  parts[3].shapeParams = {0.11f, 0.26f, 0.0f};
  parts[3].mass = 10.0f;
  parts[3].jointKind = RagdollJointKind::Hinge;
  parts[3].jointPosition = {6.0f, 0.80f, 6.0f};

  RagdollCreateDesc ragDesc{};
  ragDesc.initialMode = RagdollMode::Powered;
  ragDesc.parts = parts;
  auto ragRes = world.createRagdoll(ragDesc);
  REQUIRE(ragRes.isOk());
  h.ragdoll = ragRes.value();

  // 4-wheel Vehicle attached to chassis.
  std::array<VehicleWheelDesc, 4> wheels{};
  const std::array<std::array<float, 3>, 4> wPos = {
      std::array<float, 3>{-0.85f, -0.1f, 1.35f},
      std::array<float, 3>{0.85f, -0.1f, 1.35f},
      std::array<float, 3>{-0.85f, -0.1f, -1.35f},
      std::array<float, 3>{0.85f, -0.1f, -1.35f},
  };
  for (std::uint32_t i = 0u; i < 4u; ++i) {
    wheels[i].visualEntity = makeEntity(70u + i);
    wheels[i].position = wPos[i];
    wheels[i].radius = 0.36f;
    wheels[i].width = 0.24f;
    wheels[i].suspensionMinLength = 0.15f;
    wheels[i].suspensionMaxLength = 0.45f;
    wheels[i].suspensionFrequency = 2.0f;
    wheels[i].suspensionDamping = 0.65f;
    wheels[i].maxSteerAngleRadians = (i < 2u) ? 0.45f : 0.0f;
    wheels[i].maxBrakeTorque = 1500.0f;
    wheels[i].maxHandBrakeTorque = (i >= 2u) ? 4000.0f : 0.0f;
  }
  VehicleCreateDesc veh{};
  veh.chassisBody = h.chassis;
  veh.collisionTesterKind = VehicleCollisionTesterKind::CastCylinder;
  veh.differentialCount = 1u;
  veh.differentials[0] = VehicleDifferentialDesc{2, 3, 3.42f, 0.5f, 1.4f, 1.0f};
  veh.antiRollBarCount = 2u;
  veh.antiRollBars[0] = VehicleAntiRollBarDesc{0, 1, 1000.0f};
  veh.antiRollBars[1] = VehicleAntiRollBarDesc{2, 3, 1000.0f};
  veh.wheels = wheels;
  auto vehRes = world.createVehicle(veh);
  REQUIRE(vehRes.isOk());
  h.vehicle = vehRes.value();

  return h;
}

void applyCanonicalTickInput(PhysicsWorld& world, const MultiFeatureSceneHandles& h, std::uint64_t tick) {
  // Pure binary-exact algebraic triangle wave along Z (avoids compiler libm std::sin 1-ULP drift across MSVC/glibc).
  const std::uint64_t cycle = tick % 128u;
  const float tri = (cycle <= 64u) ? (static_cast<float>(cycle) * 0.03125f - 1.0f)
                                   : (3.0f - static_cast<float>(cycle) * 0.03125f);
  const float platZ = tri * 2.0f;
  PhysicsCommandV2 movePlat{};
  movePlat.kind = PhysicsCommandKind::MoveKinematic;
  movePlat.handle = h.platform;
  movePlat.position = {-10.0f, 0.25f, platZ};
  movePlat.rotation = {0.0f, 0.0f, 0.0f, 1.0f};
  REQUIRE(world.applyCommandsV2(std::span<const PhysicsCommandV2>(&movePlat, 1u)).isOk());

  // Character stands on moving platform and jumps at tick 95.
  CharacterControlInput chCtrl{};
  chCtrl.character = h.character;
  chCtrl.desiredVelocity = {0.0f, 0.0f, (tick >= 40u && tick < 90u) ? 1.0f : 0.0f};
  if (tick == 95u) chCtrl.flags |= toMask(CharacterControlFlags::JumpPressed);
  REQUIRE(world.setCharacterControls(std::span<const CharacterControlInput>(&chCtrl, 1u)).isOk());

  // Drive motorized hinge door open then close.
  JointControlInput jCtrl{};
  jCtrl.joint = h.hingeJoint;
  jCtrl.flags = toMask(JointControlFlags::SetMotor) | toMask(JointControlFlags::WakeBodies);
  jCtrl.motorStates[0] = JointMotorState::Velocity;
  jCtrl.targetAngularScalar = (tick < 110u) ? 1.2f : -0.8f;
  jCtrl.motorMaxTorqueOrForce = 40.0f;
  REQUIRE(world.setJointControls(std::span<const JointControlInput>(&jCtrl, 1u)).isOk());

  // Snap breakable joint at tick 105 with strong impulse on crateB.
  if (tick == 105u) {
    PhysicsCommandV2 imp{};
    imp.kind = PhysicsCommandKind::AddImpulse;
    imp.handle = h.crateB;
    imp.vectorParam = {0.0f, -60.0f, 0.0f};
    REQUIRE(world.applyCommandsV2(std::span<const PhysicsCommandV2>(&imp, 1u)).isOk());
  }

  // Switch ragdoll to Dynamic & apply collapse impulse at tick 110.
  if (tick == 110u) {
    RagdollControlInput rCtrl{};
    rCtrl.ragdoll = h.ragdoll;
    rCtrl.mode = RagdollMode::Dynamic;
    rCtrl.flags = toMask(RagdollControlFlags::SetMode) | toMask(RagdollControlFlags::WakeBodies);
    REQUIRE(world.setRagdollControl(rCtrl).isOk());
    REQUIRE(world.addRagdollImpulse(h.ragdoll, 1, {35.0f, 8.0f, 15.0f}).isOk());
  }

  // Accelerate vehicle straight through trigger gate then steer slightly.
  VehicleControlInput vCtrl{};
  vCtrl.vehicle = h.vehicle;
  vCtrl.forward = (tick >= 10u && tick < 200u) ? 0.85f : 0.0f;
  vCtrl.right = (tick >= 120u && tick < 170u) ? 0.25f : 0.0f;
  vCtrl.brake = (tick >= 200u) ? 0.8f : 0.0f;
  REQUIRE(world.setVehicleControls(std::span<const VehicleControlInput>(&vCtrl, 1u)).isOk());
}

std::string hex64(std::uint64_t v) {
  std::ostringstream oss;
  oss << "0x" << std::hex << std::setfill('0') << std::setw(16) << v;
  return oss.str();
}

std::uint64_t parseJsonHexField(const std::string& json, const std::string& key) {
  const std::string needle = "\"" + key + "\"";
  const auto kPos = json.find(needle);
  REQUIRE(kPos != std::string::npos);
  const auto q1 = json.find('"', json.find(':', kPos));
  REQUIRE(q1 != std::string::npos);
  const auto q2 = json.find('"', q1 + 1u);
  REQUIRE(q2 != std::string::npos);
  const std::string val = json.substr(q1 + 1u, q2 - q1 - 1u);
  return std::stoull(val, nullptr, 16);
}

}  // namespace

TEST_CASE("P5 T12a: WorkerThreadCount validation, 0T vs 4T bit-exact parity & 1000-box ST/MT benchmark",
          "[physics][p5]") {
  // Invalid worker count > 16 refused atomically.
  PhysicsWorldConfig badCfg{};
  badCfg.workerThreadCount = 17u;
  auto badRes = PhysicsWorld::create(badCfg);
  REQUIRE(!badRes.isOk());
  REQUIRE(badRes.error().code == PhysicsErrorCode::InvalidArgument);

  // Auto worker count resolves deterministically within [1, 16].
  PhysicsWorldConfig autoCfg{};
  autoCfg.workerThreadCount = kAutoPhysicsWorkerThreads;
  auto autoWorld = PhysicsWorld::create(autoCfg);
  REQUIRE(autoWorld.isOk());
  const PhysicsDeterminismInfo autoInfo = autoWorld.value()->getDeterminismInfo();
  REQUIRE(autoInfo.workerThreadCount >= 1u);
  REQUIRE(autoInfo.workerThreadCount <= kMaxPhysicsWorkerThreads);
  REQUIRE(autoInfo.joltVersionMajor == 5u);
  REQUIRE(autoInfo.joltVersionMinor == 7u);
  REQUIRE(autoInfo.crossPlatformDeterministic);
  REQUIRE(!autoInfo.doublePrecision);
  REQUIRE(autoInfo.joltCommitSha == "cf16769bb0ede9c45d57d06068ff0689e9702f5c");

  // 0T vs 4T bit-exact parity on the full multi-feature canonical scene.
  PhysicsWorldConfig cfg0{};
  cfg0.workerThreadCount = 0u;
  PhysicsWorldConfig cfg4{};
  cfg4.workerThreadCount = 4u;
  auto w0 = PhysicsWorld::create(cfg0);
  auto w4 = PhysicsWorld::create(cfg4);
  REQUIRE(w0.isOk());
  REQUIRE(w4.isOk());
  REQUIRE(w0.value()->getDeterminismInfo().workerThreadCount == 0u);
  REQUIRE(w4.value()->getDeterminismInfo().workerThreadCount == 4u);

  const auto h0 = buildCanonicalScene(*w0.value());
  const auto h4 = buildCanonicalScene(*w4.value());
  for (std::uint64_t tick = 1u; tick <= 180u; ++tick) {
    applyCanonicalTickInput(*w0.value(), h0, tick);
    applyCanonicalTickInput(*w4.value(), h4, tick);
    REQUIRE(w0.value()->step(kDt, tick).isOk());
    REQUIRE(w4.value()->step(kDt, tick).isOk());
    if (tick % 30u == 0u) {
      auto d0 = w0.value()->computeStateDigest();
      auto d4 = w4.value()->computeStateDigest();
      REQUIRE(d0.isOk());
      REQUIRE(d4.isOk());
      INFO("tick=" << tick << " d0=" << hex64(d0.value()) << " d4=" << hex64(d4.value()));
      REQUIRE(d0.value() == d4.value());
    }
  }

  // 1,000-box active stack collapse: verify 0T vs 4T bit-exact digest AND report timing telemetry.
  const auto run1000Boxes = [](std::uint32_t workers, double& outP50Ms, double& outTotalMs) -> std::uint64_t {
    PhysicsWorldConfig cfg{};
    cfg.maxBodies = 2048u;
    cfg.maxBodyPairs = 32768u;
    cfg.maxContactConstraints = 32768u;
    cfg.tempAllocatorBytes = 16u * 1024u * 1024u;
    cfg.workerThreadCount = workers;
    auto wr = PhysicsWorld::create(cfg);
    REQUIRE(wr.isOk());
    PhysicsWorld& w = *wr.value();

    std::vector<PhysicsCommandV2> cmds;
    cmds.reserve(1001u);
    cmds.push_back(makeBoxCmd(1u, MotionType::Static, {0.0f, -0.5f, 0.0f}, {60.0f, 0.5f, 60.0f}, 0.0f));
    for (std::uint32_t i = 0u; i < 1000u; ++i) {
      const std::uint32_t gx = i % 10u;
      const std::uint32_t gz = (i / 10u) % 10u;
      const std::uint32_t gy = i / 100u;
      cmds.push_back(makeBoxCmd(100u + i, MotionType::Dynamic,
                                {(static_cast<float>(gx) - 4.5f) * 1.15f, 0.6f + static_cast<float>(gy) * 1.08f,
                                 (static_cast<float>(gz) - 4.5f) * 1.15f},
                                {0.48f, 0.48f, 0.48f}, 1.0f));
    }
    REQUIRE(w.applyCommandsV2(cmds).isOk());

    std::vector<double> stepMs;
    stepMs.reserve(60u);
    const auto tStart = std::chrono::steady_clock::now();
    for (std::uint64_t tick = 1u; tick <= 60u; ++tick) {
      const auto t0 = std::chrono::steady_clock::now();
      REQUIRE(w.step(kDt, tick).isOk());
      const auto t1 = std::chrono::steady_clock::now();
      stepMs.push_back(std::chrono::duration<double, std::milli>(t1 - t0).count());
    }
    const auto tEnd = std::chrono::steady_clock::now();
    std::sort(stepMs.begin(), stepMs.end());
    outP50Ms = stepMs[stepMs.size() / 2u];
    outTotalMs = std::chrono::duration<double, std::milli>(tEnd - tStart).count();
    auto d = w.computeStateDigest();
    REQUIRE(d.isOk());
    return d.value();
  };

  double p50_0t = 0.0, tot_0t = 0.0, p50_4t = 0.0, tot_4t = 0.0;
  const std::uint64_t d1000_0 = run1000Boxes(0u, p50_0t, tot_0t);
  const std::uint64_t d1000_4 = run1000Boxes(4u, p50_4t, tot_4t);
  INFO("1000-box 60t: 0T p50=" << p50_0t << "ms total=" << tot_0t << "ms, 4T p50=" << p50_4t << "ms total=" << tot_4t
                              << "ms");
  REQUIRE(d1000_0 == d1000_4);
}

TEST_CASE("P5 T12a: APSN v1 snapshot save/restore bit-exact rollback & atomic corruption/topology refusal",
          "[physics][p5]") {
  PhysicsWorldConfig cfg{};
  auto wr = PhysicsWorld::create(cfg);
  REQUIRE(wr.isOk());
  PhysicsWorld& w = *wr.value();
  const auto h = buildCanonicalScene(w);

  // Step ticks 1..80 (before joint break at 105, jump at 95, ragdoll collapse at 110).
  for (std::uint64_t tick = 1u; tick <= 80u; ++tick) {
    applyCanonicalTickInput(w, h, tick);
    REQUIRE(w.step(kDt, tick).isOk());
  }

  // Size query with empty span -> BufferTooSmall + exact required bytes.
  std::uint32_t reqBytes = 0u;
  auto szRes = w.saveSnapshot({}, &reqBytes);
  REQUIRE(!szRes.isOk());
  REQUIRE(szRes.error().code == PhysicsErrorCode::BufferTooSmall);
  REQUIRE(reqBytes > 64u);

  std::vector<std::uint8_t> snap80(reqBytes);
  auto saveRes = w.saveSnapshot(snap80, &reqBytes);
  REQUIRE(saveRes.isOk());
  REQUIRE(saveRes.value() == reqBytes);

  auto infoRes = inspectSnapshot(snap80);
  REQUIRE(infoRes.isOk());
  REQUIRE(infoRes.value().formatVersion == kSnapshotFormatVersion);
  REQUIRE(infoRes.value().formatVersion == 2u);
  REQUIRE(infoRes.value().hasStepped);
  REQUIRE(infoRes.value().stepCount == 80u);
  REQUIRE(infoRes.value().lastTickIndex == 80u);

  // Continue reference run 81..180, recording digests and events at every tick.
  std::vector<std::uint64_t> refDigests;
  std::vector<std::vector<PhysicsEvent>> refEvents;
  for (std::uint64_t tick = 81u; tick <= 180u; ++tick) {
    applyCanonicalTickInput(w, h, tick);
    REQUIRE(w.step(kDt, tick).isOk());
    auto d = w.computeStateDigest();
    REQUIRE(d.isOk());
    refDigests.push_back(d.value());
    std::uint32_t evReq = 0u;
    (void)w.readEvents({}, &evReq);
    std::vector<PhysicsEvent> evs(evReq);
    if (evReq > 0u) REQUIRE(w.readEvents(evs, &evReq).isOk());
    refEvents.push_back(std::move(evs));
  }

  // Confirm breakable joint actually broke in the reference run (so restore genuinely un-breaks it!).
  std::uint32_t jReq = 0u;
  (void)w.readJointStates({}, &jReq);
  std::vector<JointState> jStates(jReq);
  REQUIRE(w.readJointStates(jStates, &jReq).isOk());
  bool foundBroken = false;
  for (const JointState& js : jStates) {
    if (js.joint == h.breakJoint && (js.flags & toMask(JointStateFlags::Broken)) != 0u) foundBroken = true;
  }
  REQUIRE(foundBroken);

  // Corrupt / truncated snapshot checks must fail atomically without mutating live world.
  const std::uint64_t preCorruptDigest = w.computeStateDigest().value();
  std::vector<std::uint8_t> truncated(snap80.begin(), snap80.begin() + 32);
  REQUIRE(!w.restoreSnapshot(truncated).isOk());
  std::vector<std::uint8_t> flipped = snap80;
  flipped.back() ^= 0x5Au;
  REQUIRE(!w.restoreSnapshot(flipped).isOk());
  REQUIRE(w.computeStateDigest().value() == preCorruptDigest);

  // Mutate world wildly (disable body, switch ragdoll to Disabled, push vehicle sideways) before restoring snap80.
  PhysicsCommandV2 disableCmd{};
  disableCmd.kind = PhysicsCommandKind::SetBodyEnabled;
  disableCmd.handle = h.doorBody;
  disableCmd.enabled = false;
  REQUIRE(w.applyCommandsV2(std::span<const PhysicsCommandV2>(&disableCmd, 1u)).isOk());
  RagdollControlInput disRag{};
  disRag.ragdoll = h.ragdoll;
  disRag.mode = RagdollMode::Disabled;
  disRag.flags = toMask(RagdollControlFlags::SetMode);
  REQUIRE(w.setRagdollControl(disRag).isOk());
  REQUIRE(w.step(kDt, 181u).isOk());

  // Restore snapshot at tick 80 and replay ticks 81..180: every digest AND event must match bit-for-bit!
  REQUIRE(w.restoreSnapshot(snap80).isOk());
  REQUIRE(w.stats().stepCount == 80u);
  std::uint32_t postRestoreEvReq = 0u;
  auto postEvRes = w.readEvents({}, &postRestoreEvReq);
  REQUIRE(postEvRes.isOk());
  REQUIRE(postRestoreEvReq == 0u);

  for (std::uint64_t tick = 81u; tick <= 180u; ++tick) {
    applyCanonicalTickInput(w, h, tick);
    REQUIRE(w.step(kDt, tick).isOk());
    const std::size_t idx = static_cast<std::size_t>(tick - 81u);
    auto d = w.computeStateDigest();
    REQUIRE(d.isOk());
    INFO("tick=" << tick << " expected=" << hex64(refDigests[idx]) << " got=" << hex64(d.value()));
    REQUIRE(d.value() == refDigests[idx]);

    std::uint32_t evReq = 0u;
    (void)w.readEvents({}, &evReq);
    REQUIRE(evReq == refEvents[idx].size());
  }

  // Topology mismatch check: adding an extra body changes topologyHash -> restoreSnapshot(snap80) must refuse cleanly.
  PhysicsCommandV2 extraBox = makeBoxCmd(999u, MotionType::Dynamic, {30.0f, 5.0f, 30.0f}, {0.5f, 0.5f, 0.5f}, 1.0f);
  REQUIRE(w.applyCommandsV2(std::span<const PhysicsCommandV2>(&extraBox, 1u)).isOk());
  auto topoFail = w.restoreSnapshot(snap80);
  REQUIRE(!topoFail.isOk());
  REQUIRE(topoFail.error().code == PhysicsErrorCode::InvalidArgument);
}

TEST_CASE("P5 T12a: PhysicsWorldBatch 24-world parallel stepping, activeMask & broadcast snapshot reset",
          "[physics][p5]") {
  constexpr std::uint32_t kWorlds = 24u;
  PhysicsBatchConfig cfgSeq{};
  cfgSeq.worldCount = kWorlds;
  cfgSeq.batchWorkerThreads = 0u;
  cfgSeq.worldConfig.maxBodies = 512u;
  cfgSeq.worldConfig.tempAllocatorBytes = 2u * 1024u * 1024u;

  PhysicsBatchConfig cfgPar = cfgSeq;
  cfgPar.batchWorkerThreads = 4u;

  auto batchSeqRes = PhysicsWorldBatch::create(cfgSeq);
  auto batchParRes = PhysicsWorldBatch::create(cfgPar);
  REQUIRE(batchSeqRes.isOk());
  REQUIRE(batchParRes.isOk());
  PhysicsWorldBatch& bSeq = *batchSeqRes.value();
  PhysicsWorldBatch& bPar = *batchParRes.value();
  REQUIRE(bSeq.worldCount() == kWorlds);
  REQUIRE(bSeq.workerThreadCount() == 0u);
  REQUIRE(bPar.workerThreadCount() == 4u);

  // Build identical initial scene in all worlds of both batches, save ONE template snapshot from world 0.
  std::vector<BodyHandle> seqActors(kWorlds);
  std::vector<BodyHandle> parActors(kWorlds);
  for (std::uint32_t i = 0u; i < kWorlds; ++i) {
    std::array<PhysicsCommandV2, 2> initCmds = {
        makeBoxCmd(1u, MotionType::Static, {0.0f, -0.5f, 0.0f}, {20.0f, 0.5f, 20.0f}, 0.0f),
        makeBoxCmd(2u, MotionType::Dynamic, {0.0f, 2.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 2.0f),
    };
    std::array<BodyHandle, 2> hs{};
    REQUIRE(bSeq.world(i)->applyCommandsV2(initCmds, hs).isOk());
    seqActors[i] = hs[1];
    REQUIRE(bPar.world(i)->applyCommandsV2(initCmds, hs).isOk());
    parActors[i] = hs[1];
  }

  std::uint32_t snapReq = 0u;
  (void)bSeq.world(0)->saveSnapshot({}, &snapReq);
  std::vector<std::uint8_t> templateSnap(snapReq);
  REQUIRE(bSeq.world(0)->saveSnapshot(templateSnap, &snapReq).isOk());

  const auto runRollout = [](PhysicsWorldBatch& batch, const std::vector<BodyHandle>& actors) -> std::vector<std::uint64_t> {
    std::vector<std::uint8_t> mask(kWorlds, 1u);
    for (std::uint64_t tick = 1u; tick <= 120u; ++tick) {
      for (std::uint32_t i = 0u; i < kWorlds; ++i) {
        mask[i] = ((tick > 60u && (i % 2u) == 1u) ? 0u : 1u);
        if (tick == 10u && mask[i] != 0u) {
          PhysicsCommandV2 imp{};
          imp.kind = PhysicsCommandKind::AddImpulse;
          imp.handle = actors[i];
          imp.vectorParam = {static_cast<float>(i) * 0.6f - 6.0f, 5.0f, static_cast<float>(i % 5u) - 2.0f};
          REQUIRE(batch.world(i)->applyCommandsV2(std::span<const PhysicsCommandV2>(&imp, 1u)).isOk());
        }
      }
      auto stepped = batch.stepBatch(kDt, tick, mask);
      REQUIRE(stepped.isOk());
      REQUIRE(stepped.value() == (tick > 60u ? kWorlds / 2u : kWorlds));
    }
    std::vector<std::uint64_t> digests(kWorlds, 0u);
    REQUIRE(batch.computeDigests(digests).isOk());
    return digests;
  };

  const auto seqDigests1 = runRollout(bSeq, seqActors);
  const auto parDigests1 = runRollout(bPar, parActors);
  for (std::uint32_t i = 0u; i < kWorlds; ++i) {
    REQUIRE(seqDigests1[i] == parDigests1[i]);
  }
  // Distinct per-world impulses must yield distinct trajectories across worlds.
  REQUIRE(seqDigests1[0] != seqDigests1[1]);

  // Parallel broadcast snapshot restore resets ALL 24 worlds back to tick 0 identically!
  const std::array<std::span<const std::uint8_t>, 1> broadcast = {templateSnap};
  auto rstSeq = bSeq.restoreSnapshots(broadcast);
  auto rstPar = bPar.restoreSnapshots(broadcast);
  REQUIRE(rstSeq.isOk());
  REQUIRE(rstPar.isOk());
  REQUIRE(rstSeq.value() == kWorlds);
  REQUIRE(rstPar.value() == kWorlds);

  const auto seqDigests2 = runRollout(bSeq, seqActors);
  const auto parDigests2 = runRollout(bPar, parActors);
  for (std::uint32_t i = 0u; i < kWorlds; ++i) {
    REQUIRE(seqDigests2[i] == seqDigests1[i]);
    REQUIRE(parDigests2[i] == parDigests1[i]);
  }
}

TEST_CASE("P5 T12a: PhysicsWorldBatch restoreSnapshots pre-validates all world topologies atomically (0T & 4T)",
          "[physics][p5]") {
  for (std::uint32_t workers : {0u, 4u}) {
    for (std::uint32_t badIdx : {0u, 3u}) {
      constexpr std::uint32_t kCount = 4u;
      PhysicsBatchConfig cfg{};
      cfg.worldCount = kCount;
      cfg.batchWorkerThreads = workers;
      cfg.worldConfig.maxBodies = 64u;
      cfg.worldConfig.tempAllocatorBytes = 1024u * 1024u;
      auto bRes = PhysicsWorldBatch::create(cfg);
      REQUIRE(bRes.isOk());
      PhysicsWorldBatch& batch = *bRes.value();

      const std::uint32_t goodIdx = (badIdx == 0u) ? 1u : 0u;
      for (std::uint32_t i = 0u; i < kCount; ++i) {
        if (i == badIdx) continue;  // leave badIdx empty so topologyHash mismatches template!
        std::array<PhysicsCommandV2, 2> initCmds = {
            makeBoxCmd(1u, MotionType::Static, {0.0f, -0.5f, 0.0f}, {20.0f, 0.5f, 20.0f}, 0.0f),
            makeBoxCmd(2u, MotionType::Dynamic, {0.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 2.0f),
        };
        std::array<BodyHandle, 2> hs{};
        REQUIRE(batch.world(i)->applyCommandsV2(initCmds, hs).isOk());
      }

      REQUIRE(batch.stepBatch(kDt, 1u).isOk());
      std::uint32_t req = 0u;
      (void)batch.world(goodIdx)->saveSnapshot({}, &req);
      std::vector<std::uint8_t> tick1Snap(req);
      REQUIRE(batch.world(goodIdx)->saveSnapshot(tick1Snap, &req).isOk());

      for (std::uint64_t t = 2u; t <= 30u; ++t) {
        REQUIRE(batch.stepBatch(kDt, t).isOk());
      }
      std::vector<std::uint64_t> digestsBefore(kCount, 0u);
      REQUIRE(batch.computeDigests(digestsBefore).isOk());

      // Broadcast restore must reject before mutating ANY world!
      const std::array<std::span<const std::uint8_t>, 1> broadcast = {tick1Snap};
      auto rBroadcast = batch.restoreSnapshots(broadcast);
      REQUIRE_FALSE(rBroadcast.isOk());
      CHECK(rBroadcast.error().code == PhysicsErrorCode::InvalidArgument);

      // Per-world restore with one mismatched world must also reject atomically!
      std::array<std::span<const std::uint8_t>, kCount> perWorld{tick1Snap, tick1Snap, tick1Snap, tick1Snap};
      auto rPerWorld = batch.restoreSnapshots(perWorld);
      REQUIRE_FALSE(rPerWorld.isOk());
      CHECK(rPerWorld.error().code == PhysicsErrorCode::InvalidArgument);

      std::vector<std::uint64_t> digestsAfter(kCount, 0u);
      REQUIRE(batch.computeDigests(digestsAfter).isOk());
      for (std::uint32_t i = 0u; i < kCount; ++i) {
        CHECK(batch.world(i)->stats().stepCount == 30u);
        CHECK(digestsAfter[i] == digestsBefore[i]);
      }
      // All worlds remain cleanly steppable at tick 31.
      auto s31 = batch.stepBatch(kDt, 31u);
      REQUIRE(s31.isOk());
      CHECK(s31.value() == kCount);
    }
  }
}

TEST_CASE("P5 T12c: Cross-platform 240-tick multi-feature canonical determinism golden (0T & 4T)",
          "[physics][p5][determinism]") {
  const std::filesystem::path goldenPath =
      std::filesystem::path{ATLANTIS_PHYSICS_TESTS_DIR} / "cross_platform_determinism_golden.json";
  REQUIRE(std::filesystem::exists(goldenPath));
  std::ifstream in(goldenPath);
  std::stringstream buf;
  buf << in.rdbuf();
  const std::string goldenJson = buf.str();

  const std::array<std::uint64_t, 4> expected = {
      parseJsonHexField(goldenJson, "tick_60"),
      parseJsonHexField(goldenJson, "tick_120"),
      parseJsonHexField(goldenJson, "tick_180"),
      parseJsonHexField(goldenJson, "tick_240"),
  };

  for (std::uint32_t workers : {0u, 4u}) {
    PhysicsWorldConfig cfg{};
    cfg.workerThreadCount = workers;
    auto wr = PhysicsWorld::create(cfg);
    REQUIRE(wr.isOk());
    PhysicsWorld& w = *wr.value();
    const auto h = buildCanonicalScene(w);

    std::array<std::uint64_t, 4> observed{};
    for (std::uint64_t tick = 1u; tick <= 240u; ++tick) {
      applyCanonicalTickInput(w, h, tick);
      REQUIRE(w.step(kDt, tick).isOk());
      if (tick == 60u) observed[0] = w.computeStateDigest().value();
      if (tick == 120u) observed[1] = w.computeStateDigest().value();
      if (tick == 180u) observed[2] = w.computeStateDigest().value();
      if (tick == 240u) observed[3] = w.computeStateDigest().value();
    }

    const PhysicsDeterminismInfo info = w.getDeterminismInfo();
    INFO("compiler=" << info.compilerId << " arch=" << info.targetArch << " cfg=" << info.buildConfig
                     << " workers=" << info.workerThreadCount << " tick_60=" << hex64(observed[0])
                     << " tick_120=" << hex64(observed[1]) << " tick_180=" << hex64(observed[2])
                     << " tick_240=" << hex64(observed[3]));
    for (std::size_t i = 0u; i < 4u; ++i) {
      REQUIRE(observed[i] == expected[i]);
    }
  }
}

TEST_CASE("Spec 0364 T13c: APSN v2 immutable geometry & binding topology validation", "[physics][p5][spec0364]") {
  const auto saveAll = [](PhysicsWorld& w) -> std::vector<std::uint8_t> {
    std::uint32_t req = 0u;
    auto sz = w.saveSnapshot({}, &req);
    REQUIRE(!sz.isOk());
    REQUIRE(sz.error().code == PhysicsErrorCode::BufferTooSmall);
    std::vector<std::uint8_t> buf(req);
    auto ok = w.saveSnapshot(buf, &req);
    REQUIRE(ok.isOk());
    REQUIRE(ok.value() == req);
    return buf;
  };
  const auto makeV3Box = [](std::uint32_t id, std::array<float, 3> pos, std::array<float, 3> halfExtents,
                            std::array<float, 3> localCenter = {0.0f, 0.0f, 0.0f},
                            std::array<float, 3> scale = {1.0f, 1.0f, 1.0f},
                            ShapeKind kind = ShapeKind::Box,
                            ShapeHandle shape = {}) noexcept {
    PhysicsCommandV3 c{};
    c.kind = PhysicsCommandKind::CreateBody;
    c.entity = makeEntity(id);
    c.shapeHandle = shape;
    c.motionType = MotionType::Dynamic;
    c.shapeKind = kind;
    c.allowSleep = true;
    c.enabled = true;
    c.layerBits = 1u;
    c.collisionMask = 0xFFFFFFFFu;
    c.mass = 2.0f;
    c.gravityFactor = 1.0f;
    c.friction = 0.5f;
    c.position = pos;
    c.rotation = {0.0f, 0.0f, 0.0f, 1.0f};
    c.localCenter = localCenter;
    c.shapeParams = halfExtents;
    c.scale = scale;
    return c;
  };
  const auto makeCookedHull = [](float half) -> std::vector<std::uint8_t> {
    const std::array<float, 24> verts = {
        -half, -half, -half,  half, -half, -half, -half,  half, -half,  half,  half, -half,
        -half, -half,  half,  half, -half,  half, -half,  half,  half,  half,  half,  half,
    };
    ShapeCookDesc desc{};
    desc.kind = ShapeKind::ConvexHull;
    desc.verticesXyz = verts;
    auto blob = cookShapeToBlob(desc);
    REQUIRE(blob.isOk());
    return std::move(blob.value());
  };

  // 1. Box half-extents mismatch (0.5 vs 1.5), ShapeKind (Box vs Sphere), localCenter & scale must refuse atomically.
  {
    auto wa = PhysicsWorld::create(PhysicsWorldConfig{});
    auto wb = PhysicsWorld::create(PhysicsWorldConfig{});
    auto wc = PhysicsWorld::create(PhysicsWorldConfig{});
    auto wd = PhysicsWorld::create(PhysicsWorldConfig{});
    auto we = PhysicsWorld::create(PhysicsWorldConfig{});
    auto wf = PhysicsWorld::create(PhysicsWorldConfig{});
    REQUIRE((wa.isOk() && wb.isOk() && wc.isOk() && wd.isOk() && we.isOk() && wf.isOk()));

    const PhysicsCommandV3 baseCmd = makeV3Box(1u, {0.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f});
    const PhysicsCommandV3 bigBox = makeV3Box(1u, {0.0f, 10.0f, 0.0f}, {1.5f, 1.5f, 1.5f});
    const PhysicsCommandV3 sphereCmd = makeV3Box(1u, {0.0f, 10.0f, 0.0f}, {0.5f, 0.0f, 0.0f},
                                                 {0.0f, 0.0f, 0.0f}, {1.0f, 1.0f, 1.0f}, ShapeKind::Sphere);
    const PhysicsCommandV3 offsetCmd = makeV3Box(1u, {0.0f, 10.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, {0.0f, 0.25f, 0.0f});
    const PhysicsCommandV3 scaledCmd = makeV3Box(1u, {0.0f, 10.0f, 0.0f}, {0.5f, 0.5f, 0.5f},
                                                 {0.0f, 0.0f, 0.0f}, {1.5f, 1.0f, 1.0f});
    const PhysicsCommandV3 diffPoseSameGeom = makeV3Box(1u, {4.0f, 18.0f, -3.0f}, {0.5f, 0.5f, 0.5f});

    REQUIRE(wa.value()->applyCommandsV3(std::span<const PhysicsCommandV3>(&baseCmd, 1u)).isOk());
    REQUIRE(wb.value()->applyCommandsV3(std::span<const PhysicsCommandV3>(&bigBox, 1u)).isOk());
    REQUIRE(wc.value()->applyCommandsV3(std::span<const PhysicsCommandV3>(&sphereCmd, 1u)).isOk());
    REQUIRE(wd.value()->applyCommandsV3(std::span<const PhysicsCommandV3>(&offsetCmd, 1u)).isOk());
    REQUIRE(we.value()->applyCommandsV3(std::span<const PhysicsCommandV3>(&scaledCmd, 1u)).isOk());
    REQUIRE(wf.value()->applyCommandsV3(std::span<const PhysicsCommandV3>(&diffPoseSameGeom, 1u)).isOk());

    for (PhysicsWorld* w : {wa.value().get(), wb.value().get(), wc.value().get(), wd.value().get(), we.value().get(),
                            wf.value().get()}) {
      REQUIRE(w->step(kDt, 1u).isOk());
    }
    const std::vector<std::uint8_t> snapA = saveAll(*wa.value());

    for (PhysicsWorld* badTarget : {wb.value().get(), wc.value().get(), wd.value().get(), we.value().get()}) {
      const std::uint64_t digestBefore = badTarget->computeStateDigest().value();
      auto res = badTarget->restoreSnapshot(snapA);
      REQUIRE(!res.isOk());
      CHECK(res.error().code == PhysicsErrorCode::InvalidArgument);
      CHECK(badTarget->computeStateDigest().value() == digestBefore);
    }

    // Identical geometry with different initial pose/velocity must succeed cleanly!
    REQUIRE(wf.value()->step(kDt, 2u).isOk());
    REQUIRE(wf.value()->restoreSnapshot(snapA).isOk());
    CHECK(wf.value()->computeStateDigest().value() == wa.value()->computeStateDigest().value());

    // Synthetic APSN v1 header (patch u16 formatVersion bytes [4..5] from 2 to 1; [6..7] is u16 headerSize=64).
    std::vector<std::uint8_t> v1Blob = snapA;
    v1Blob[4] = 1u;
    v1Blob[5] = 0u;
    auto inspectV1 = inspectSnapshot(v1Blob);
    REQUIRE(!inspectV1.isOk());
    CHECK(inspectV1.error().code == PhysicsErrorCode::InvalidArgument);
    CHECK(inspectV1.error().message.find("formatVersion") != std::string::npos);

    const std::uint64_t wfDigestBefore = wf.value()->computeStateDigest().value();
    auto restoreV1 = wf.value()->restoreSnapshot(v1Blob);
    REQUIRE(!restoreV1.isOk());
    CHECK(restoreV1.error().code == PhysicsErrorCode::InvalidArgument);
    CHECK(restoreV1.error().message.find("formatVersion") != std::string::npos);
    CHECK(wf.value()->computeStateDigest().value() == wfDigestBefore);
  }

  // 2. Cooked .aphysshape content mismatch (0.5m hull vs 1.5m hull) must refuse atomically.
  {
    auto wa = PhysicsWorld::create(PhysicsWorldConfig{});
    auto wb = PhysicsWorld::create(PhysicsWorldConfig{});
    REQUIRE((wa.isOk() && wb.isOk()));
    const auto hullSmall = makeCookedHull(0.5f);
    const auto hullLarge = makeCookedHull(1.5f);
    auto sA = wa.value()->createShapeFromBlob(hullSmall);
    auto sB = wb.value()->createShapeFromBlob(hullLarge);
    REQUIRE((sA.isOk() && sB.isOk()));

    const PhysicsCommandV3 cA = makeV3Box(1u, {0.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, {0.0f, 0.0f, 0.0f},
                                          {1.0f, 1.0f, 1.0f}, ShapeKind::ConvexHull, sA.value());
    const PhysicsCommandV3 cB = makeV3Box(1u, {0.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, {0.0f, 0.0f, 0.0f},
                                          {1.0f, 1.0f, 1.0f}, ShapeKind::ConvexHull, sB.value());
    REQUIRE(wa.value()->applyCommandsV3(std::span<const PhysicsCommandV3>(&cA, 1u)).isOk());
    REQUIRE(wb.value()->applyCommandsV3(std::span<const PhysicsCommandV3>(&cB, 1u)).isOk());
    REQUIRE(wa.value()->step(kDt, 1u).isOk());
    REQUIRE(wb.value()->step(kDt, 1u).isOk());

    const auto snap = saveAll(*wa.value());
    const std::uint64_t digestBefore = wb.value()->computeStateDigest().value();
    auto res = wb.value()->restoreSnapshot(snap);
    REQUIRE(!res.isOk());
    CHECK(res.error().code == PhysicsErrorCode::InvalidArgument);
    CHECK(wb.value()->computeStateDigest().value() == digestBefore);
  }

  // 3. CharacterVirtual capsule radius/height mismatch must refuse atomically.
  {
    auto wa = PhysicsWorld::create(PhysicsWorldConfig{});
    auto wb = PhysicsWorld::create(PhysicsWorldConfig{});
    REQUIRE((wa.isOk() && wb.isOk()));
    CharacterCreateDesc chA{};
    chA.entity = makeEntity(10u);
    chA.position = {0.0f, 2.0f, 0.0f};
    chA.radius = 0.35f;
    chA.height = 1.8f;
    CharacterCreateDesc chB = chA;
    chB.radius = 0.55f;
    REQUIRE(wa.value()->createCharacter(chA).isOk());
    REQUIRE(wb.value()->createCharacter(chB).isOk());
    REQUIRE(wa.value()->step(kDt, 1u).isOk());
    REQUIRE(wb.value()->step(kDt, 1u).isOk());

    const auto snap = saveAll(*wa.value());
    const std::uint64_t digestBefore = wb.value()->computeStateDigest().value();
    auto res = wb.value()->restoreSnapshot(snap);
    REQUIRE(!res.isOk());
    CHECK(res.error().code == PhysicsErrorCode::InvalidArgument);
    CHECK(wb.value()->computeStateDigest().value() == digestBefore);
  }

  // 4. Joint binding & vehicle configuration mismatch must refuse atomically.
  {
    auto wa = PhysicsWorld::create(PhysicsWorldConfig{});
    auto wb = PhysicsWorld::create(PhysicsWorldConfig{});
    REQUIRE((wa.isOk() && wb.isOk()));
    const auto makeJointScene = [&](PhysicsWorld& w, float breakForce) {
      std::array<PhysicsCommandV2, 2> cmds = {
          makeBoxCmd(1u, MotionType::Static, {0.0f, 3.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 0.0f),
          makeBoxCmd(2u, MotionType::Dynamic, {0.0f, 2.0f, 0.0f}, {0.4f, 0.4f, 0.4f}, 5.0f),
      };
      std::array<BodyHandle, 2> hs{};
      REQUIRE(w.applyCommandsV2(cmds, hs).isOk());
      JointCreateDesc j{};
      j.kind = JointKind::Fixed;
      j.bodyA = hs[0];
      j.bodyB = hs[1];
      j.anchorA = {0.0f, -0.5f, 0.0f};
      j.anchorB = {0.0f, 0.4f, 0.0f};
      j.breakForce = breakForce;
      j.flags = toMask(JointCreateFlags::Default);
      REQUIRE(w.createJoint(j).isOk());
    };
    makeJointScene(*wa.value(), 250.0f);
    makeJointScene(*wb.value(), 900.0f);
    REQUIRE(wa.value()->step(kDt, 1u).isOk());
    REQUIRE(wb.value()->step(kDt, 1u).isOk());

    const auto snap = saveAll(*wa.value());
    const std::uint64_t digestBefore = wb.value()->computeStateDigest().value();
    auto res = wb.value()->restoreSnapshot(snap);
    REQUIRE(!res.isOk());
    CHECK(res.error().code == PhysicsErrorCode::InvalidArgument);
    CHECK(wb.value()->computeStateDigest().value() == digestBefore);
  }
  {
    auto wa = PhysicsWorld::create(PhysicsWorldConfig{});
    auto wb = PhysicsWorld::create(PhysicsWorldConfig{});
    REQUIRE((wa.isOk() && wb.isOk()));
    const auto makeVehicleScene = [&](PhysicsWorld& w, float wheelRadius) {
      PhysicsCommandV2 chassis = makeBoxCmd(1u, MotionType::Dynamic, {0.0f, 1.2f, 0.0f}, {0.9f, 0.35f, 2.0f}, 1200.0f);
      std::array<BodyHandle, 1> hs{};
      REQUIRE(w.applyCommandsV2(std::span<const PhysicsCommandV2>(&chassis, 1u), hs).isOk());
      std::array<VehicleWheelDesc, 2> wheels{};
      wheels[0].position = {-0.8f, -0.1f, 1.0f};
      wheels[1].position = {0.8f, -0.1f, 1.0f};
      for (auto& wh : wheels) {
        wh.radius = wheelRadius;
        wh.width = 0.24f;
        wh.suspensionMinLength = 0.15f;
        wh.suspensionMaxLength = 0.45f;
      }
      VehicleCreateDesc v{};
      v.chassisBody = hs[0];
      v.wheels = wheels;
      REQUIRE(w.createVehicle(v).isOk());
    };
    makeVehicleScene(*wa.value(), 0.36f);
    makeVehicleScene(*wb.value(), 0.55f);
    REQUIRE(wa.value()->step(kDt, 1u).isOk());
    REQUIRE(wb.value()->step(kDt, 1u).isOk());

    const auto snap = saveAll(*wa.value());
    const std::uint64_t digestBefore = wb.value()->computeStateDigest().value();
    auto res = wb.value()->restoreSnapshot(snap);
    REQUIRE(!res.isOk());
    CHECK(res.error().code == PhysicsErrorCode::InvalidArgument);
    CHECK(wb.value()->computeStateDigest().value() == digestBefore);
  }

  // 5. Batch broadcast restore must atomically refuse when one world differs in box size (0.5 vs 1.5).
  {
    PhysicsBatchConfig cfg{};
    cfg.worldCount = 2u;
    cfg.batchWorkerThreads = 2u;
    cfg.worldConfig.maxBodies = 32u;
    cfg.worldConfig.tempAllocatorBytes = 1024u * 1024u;
    auto bRes = PhysicsWorldBatch::create(cfg);
    REQUIRE(bRes.isOk());
    PhysicsWorldBatch& batch = *bRes.value();

    const PhysicsCommandV2 c0 = makeBoxCmd(1u, MotionType::Dynamic, {0.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 2.0f);
    const PhysicsCommandV2 c1 = makeBoxCmd(1u, MotionType::Dynamic, {0.0f, 10.0f, 0.0f}, {1.5f, 1.5f, 1.5f}, 2.0f);
    REQUIRE(batch.world(0)->applyCommandsV2(std::span<const PhysicsCommandV2>(&c0, 1u)).isOk());
    REQUIRE(batch.world(1)->applyCommandsV2(std::span<const PhysicsCommandV2>(&c1, 1u)).isOk());
    REQUIRE(batch.stepBatch(kDt, 1u).isOk());
    const auto snap0 = saveAll(*batch.world(0));
    REQUIRE(batch.stepBatch(kDt, 2u).isOk());

    std::array<std::uint64_t, 2> beforeDigests{};
    REQUIRE(batch.computeDigests(beforeDigests).isOk());
    const std::array<std::span<const std::uint8_t>, 1> broadcast = {snap0};
    auto r = batch.restoreSnapshots(broadcast);
    REQUIRE(!r.isOk());
    CHECK(r.error().code == PhysicsErrorCode::InvalidArgument);
    std::array<std::uint64_t, 2> afterDigests{};
    REQUIRE(batch.computeDigests(afterDigests).isOk());
    CHECK(afterDigests[0] == beforeDigests[0]);
    CHECK(afterDigests[1] == beforeDigests[1]);
  }
}
