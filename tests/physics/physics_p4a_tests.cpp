#include <atlantis/physics/physics_world.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cmath>
#include <cstdint>
#include <vector>

namespace {

using namespace atlantis::physics;

constexpr float kPi = 3.14159265358979323846f;
constexpr float kDegToRad = kPi / 180.0f;

PhysicsGuid makeGuid(std::uint8_t id) {
  PhysicsGuid g{};
  g.bytes[0] = 0x4Au;
  g.bytes[15] = id;
  return g;
}

PhysicsWorldConfig makeConfig(float gy = -9.81f) {
  PhysicsWorldConfig cfg{};
  cfg.gravity = {0.0f, gy, 0.0f};
  cfg.maxBodies = 128u;
  cfg.maxBodyPairs = 1024u;
  cfg.maxContactConstraints = 1024u;
  cfg.tempAllocatorBytes = 2u * 1024u * 1024u;
  return cfg;
}

PhysicsCommandV3 makeBox(MotionType motion,
                         float x,
                         float y,
                         float z,
                         float hx,
                         float hy,
                         float hz,
                         float mass,
                         std::uint8_t id,
                         std::array<float, 3> localCenter = {0.0f, 0.0f, 0.0f}) {
  PhysicsCommandV3 c{};
  c.kind = PhysicsCommandKind::CreateBody;
  c.entity = EntityRef{makeGuid(id), 1u};
  c.motionType = motion;
  c.shapeKind = ShapeKind::Box;
  c.mass = mass;
  c.position = {x, y, z};
  c.localCenter = localCenter;
  c.shapeParams = {hx, hy, hz};
  c.allowSleep = false;
  c.enabled = true;
  c.layerBits = 1u;
  c.collisionMask = 0xFFFFFFFFu;
  c.tagId = id;
  c.colliderId = 1u;
  return c;
}

}  // namespace

TEST_CASE("P4-A T10a: Fixed weld rigidity, breakable BreakForce snap, collision restore & body-destroy auto-detach",
          "[physics3d][p4a]") {
  REQUIRE(isPhysicsBackendAvailable());
  auto worldRes = PhysicsWorld::create(makeConfig(-9.81f));
  REQUIRE(worldRes.isOk());
  PhysicsWorld& world = *worldRes.value();

  // Floor + static ceiling anchor + dynamic crate hanging immediately below ceiling anchor (overlapping if colliding).
  PhysicsCommandV3 cmds[3] = {
      makeBox(MotionType::Static, 0.0f, -0.5f, 0.0f, 15.0f, 0.5f, 15.0f, 0.0f, 1u),
      makeBox(MotionType::Static, 0.0f, 4.0f, 0.0f, 0.5f, 0.5f, 0.5f, 0.0f, 2u),
      makeBox(MotionType::Dynamic, 0.0f, 3.2f, 0.0f, 0.5f, 0.5f, 0.5f, 2.0f, 3u),
  };
  BodyHandle h[3]{};
  REQUIRE(world.applyCommandsV3(cmds, h).isOk());

  // Static+Static and self-link must be rejected cleanly.
  JointCreateDesc badDesc{};
  badDesc.kind = JointKind::Fixed;
  badDesc.bodyA = h[0];
  badDesc.bodyB = h[1];
  CHECK(world.createJoint(badDesc).isErr());
  badDesc.bodyA = h[2];
  badDesc.bodyB = h[2];
  CHECK(world.createJoint(badDesc).isErr());

  // Weld crate to ceiling anchor with DisableConnectedCollision=ON and BreakForce=80 N (weight is ~19.6 N -> holds!).
  JointCreateDesc fixedDesc{};
  fixedDesc.kind = JointKind::Fixed;
  fixedDesc.flags = toMask(JointCreateFlags::Enabled) | toMask(JointCreateFlags::DisableConnectedCollision) |
                    toMask(JointCreateFlags::AutoDetectAnchor);
  fixedDesc.bodyA = h[1];
  fixedDesc.bodyB = h[2];
  fixedDesc.breakForce = 80.0f;
  fixedDesc.tagId = 401u;
  auto jRes = world.createJoint(fixedDesc);
  REQUIRE(jRes.isOk());
  const JointHandle joint = jRes.value();

  // Step 30 ticks under gravity alone: crate must remain welded around y~3.2 with zero contact between body 2 & 3.
  std::vector<BodyState> states(8);
  std::vector<PhysicsEvent> events(16);
  std::vector<JointState> jStates(4);
  for (std::uint64_t tick = 1u; tick <= 30u; ++tick) {
    REQUIRE(world.step(1.0f / 60.0f, tick).isOk());
    std::uint32_t evReq = 0u;
    auto evRes = world.readEvents(events, &evReq);
    REQUIRE(evRes.isOk());
    for (std::uint32_t i = 0u; i < evRes.value(); ++i) {
      const bool pair23 = (events[i].bodyA == h[1] && events[i].bodyB == h[2]) ||
                          (events[i].bodyA == h[2] && events[i].bodyB == h[1]);
      CHECK_FALSE(pair23);
    }
  }
  std::uint32_t jReq = 0u;
  REQUIRE(world.readJointStates(jStates, &jReq).isOk());
  REQUIRE(jReq == 1u);
  CHECK((jStates[0].flags & toMask(JointStateFlags::Enabled)) != 0u);
  CHECK((jStates[0].flags & toMask(JointStateFlags::Broken)) == 0u);
  CHECK(jStates[0].appliedForce > 10.0f);
  CHECK(jStates[0].appliedForce < 60.0f);

  // Deliver a strong downward impulse (20 N*s -> >1000 N impulse/dt) to snap the Fixed weld.
  PhysicsCommandV3 imp{};
  imp.kind = PhysicsCommandKind::AddImpulse;
  imp.handle = h[2];
  imp.vectorParam = {0.0f, -20.0f, 0.0f};
  REQUIRE(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&imp, 1u)).isOk());

  bool sawJustBroke = false;
  for (std::uint64_t tick = 31u; tick <= 90u; ++tick) {
    REQUIRE(world.step(1.0f / 60.0f, tick).isOk());
    REQUIRE(world.readJointStates(jStates, &jReq).isOk());
    if ((jStates[0].flags & toMask(JointStateFlags::JustBroke)) != 0u) {
      sawJustBroke = true;
      CHECK((jStates[0].flags & toMask(JointStateFlags::Broken)) != 0u);
      CHECK((jStates[0].flags & toMask(JointStateFlags::Enabled)) == 0u);
      CHECK(jStates[0].tagId == 401u);
      CHECK(jStates[0].appliedForce > 80.0f);
    }
  }
  CHECK(sawJustBroke);

  // Crate should have fallen to floor y~0.5 after joint snapped.
  std::uint32_t stReq = 0u;
  auto chRes = world.readChanges(states, &stReq);
  REQUIRE(chRes.isOk());
  float crateY = 99.0f;
  for (std::uint32_t i = 0u; i < chRes.value(); ++i) {
    if (states[i].handle == h[2]) crateY = states[i].position[1];
  }
  CHECK(crateY < 1.2f);

  // Auto-detach safety: create another joint on body h[2], destroy h[2], verify joint is automatically removed & no crash.
  JointCreateDesc j2Desc = fixedDesc;
  j2Desc.breakForce = 0.0f;
  auto j2Res = world.createJoint(j2Desc);
  REQUIRE(j2Res.isOk());
  PhysicsCommandV3 del{};
  del.kind = PhysicsCommandKind::DestroyBody;
  del.handle = h[2];
  REQUIRE(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&del, 1u)).isOk());
  CHECK(world.destroyJoint(j2Res.value()).isErr());
  CHECK(world.destroyJoint(joint).isErr());
  REQUIRE(world.step(1.0f / 60.0f, 91u).isOk());
}

TEST_CASE("P4-A T10a: World-anchored Hinge door limits, LocalCenter COM compensation, motor drive & debug wireframe",
          "[physics3d][p4a]") {
  REQUIRE(isPhysicsBackendAvailable());
  auto worldRes = PhysicsWorld::create(makeConfig(0.0f));
  REQUIRE(worldRes.isOk());
  PhysicsWorld& world = *worldRes.value();

  // Door entity origin is AT the hinge edge (0, 1, 0); collider box center is shifted +0.6 m in X via LocalCenter!
  PhysicsCommandV3 doorCmd = makeBox(MotionType::Dynamic, 0.0f, 1.0f, 0.0f, 0.6f, 1.0f, 0.08f, 15.0f, 10u, {0.6f, 0.0f, 0.0f});
  BodyHandle doorH{};
  REQUIRE(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&doorCmd, 1u), std::span<BodyHandle>(&doorH, 1u)).isOk());

  // Anchor to static world (bodyA = invalid) at Entity Origin (0,0,0) in LocalToEntity space -> must pivot cleanly at (0,1,0)!
  JointCreateDesc hinge{};
  hinge.kind = JointKind::Hinge;
  hinge.space = JointSpace::LocalToEntity;
  hinge.bodyA = BodyHandle{};  // World-anchored via Body::sFixedToWorld
  hinge.bodyB = doorH;
  hinge.anchorA = {0.0f, 1.0f, 0.0f};
  hinge.anchorB = {0.0f, 0.0f, 0.0f};  // Entity origin, NOT COM (+0.6, 0, 0)!
  hinge.axisA = {0.0f, 1.0f, 0.0f};
  hinge.normalA = {1.0f, 0.0f, 0.0f};
  hinge.axisB = {0.0f, 1.0f, 0.0f};
  hinge.normalB = {1.0f, 0.0f, 0.0f};
  hinge.limitsMin[0] = -5.0f * kDegToRad;
  hinge.limitsMax[0] = 90.0f * kDegToRad;
  hinge.motorFrequency = 6.0f;
  hinge.motorDamping = 1.0f;
  hinge.motorMaxTorque = 250.0f;
  hinge.tagId = 402u;

  auto jRes = world.createJoint(hinge);
  REQUIRE(jRes.isOk());
  const JointHandle jh = jRes.value();

  // Drive velocity motor open towards +90 deg limit.
  JointControlInput ctrl{};
  ctrl.joint = jh;
  ctrl.flags = toMask(JointControlFlags::SetMotor) | toMask(JointControlFlags::WakeBodies);
  ctrl.motorStates[0] = JointMotorState::Velocity;
  ctrl.targetAngularScalar = 3.0f;  // +3 rad/s
  REQUIRE(world.setJointControls(std::span<const JointControlInput>(&ctrl, 1u)).isOk());

  for (std::uint64_t tick = 1u; tick <= 60u; ++tick) {
    REQUIRE(world.step(1.0f / 60.0f, tick).isOk());
  }

  JointState st{};
  std::uint32_t jReq = 0u;
  REQUIRE(world.readJointStates(std::span<JointState>(&st, 1u), &jReq).isOk());
  CHECK(st.currentAngle > 80.0f * kDegToRad);
  CHECK(st.currentAngle < 95.0f * kDegToRad);
  CHECK((st.flags & toMask(JointStateFlags::MotorActive)) != 0u);

  // Verify entity origin stayed locked at world pivot (0, 1, 0) thanks to LocalToEntity COM subtraction!
  BodyState bs{};
  std::uint32_t bReq = 0u;
  REQUIRE(world.readChanges(std::span<BodyState>(&bs, 1u), &bReq).isOk());
  CHECK(bs.position[0] == Catch::Approx(0.0f).margin(0.03f));
  CHECK(bs.position[1] == Catch::Approx(1.0f).margin(0.03f));
  CHECK(bs.position[2] == Catch::Approx(0.0f).margin(0.03f));

  // Switch to Position motor driving back to 0 deg closed.
  ctrl.motorStates[0] = JointMotorState::Position;
  ctrl.targetAngularScalar = 0.0f;
  REQUIRE(world.setJointControls(std::span<const JointControlInput>(&ctrl, 1u)).isOk());
  for (std::uint64_t tick = 61u; tick <= 140u; ++tick) {
    REQUIRE(world.step(1.0f / 60.0f, tick).isOk());
  }
  REQUIRE(world.readJointStates(std::span<JointState>(&st, 1u), &jReq).isOk());
  CHECK(std::fabs(st.currentAngle) < 5.0f * kDegToRad);

  // Verify DebugDrawFlags::Joints extracts joint anchor/axis/limit arc segments cleanly.
  DebugDrawOptions dbg{};
  dbg.flags = toMask(DebugDrawFlags::Joints);
  std::uint32_t segReq = 0u;
  CHECK(world.extractDebugSegments(dbg, {}, &segReq).error().code == PhysicsErrorCode::BufferTooSmall);
  REQUIRE(segReq >= 15u);
  std::vector<DebugLineSegment> segs(segReq);
  REQUIRE(world.extractDebugSegments(dbg, segs, &segReq).isOk());
  CHECK(segs.size() == segReq);
}

TEST_CASE("P4-A T10a: Distance damped spring tether and SixDOF sliding/swinging motorized gate",
          "[physics3d][p4a]") {
  REQUIRE(isPhysicsBackendAvailable());
  auto worldRes = PhysicsWorld::create(makeConfig(-9.81f));
  REQUIRE(worldRes.isOk());
  PhysicsWorld& world = *worldRes.value();

  // Body 1: pendulum weight suspended at (0, 2, 0) from world anchor (0, 5, 0) with rest distance 2.0 m spring.
  // Body 2: SixDOF sliding gate at (6, 2, 0) constrained to slide only along +X in [0, 2.5 m] with motor.
  PhysicsCommandV3 cmds[2] = {
      makeBox(MotionType::Dynamic, 0.0f, 2.0f, 0.0f, 0.3f, 0.3f, 0.3f, 2.0f, 20u),
      makeBox(MotionType::Dynamic, 6.0f, 2.0f, 0.0f, 0.5f, 1.0f, 0.2f, 5.0f, 21u),
  };
  BodyHandle h[2]{};
  REQUIRE(world.applyCommandsV3(cmds, h).isOk());

  JointCreateDesc spring{};
  spring.kind = JointKind::Distance;
  spring.space = JointSpace::LocalToEntity;
  spring.bodyA = BodyHandle{};
  spring.bodyB = h[0];
  spring.anchorA = {0.0f, 5.0f, 0.0f};
  spring.anchorB = {0.0f, 0.0f, 0.0f};
  spring.limitsMin[0] = 0.5f;
  spring.limitsMax[0] = 2.0f;
  spring.springMode = JointSpringMode::FrequencyAndDamping;
  spring.springFrequency[0] = 2.5f;
  spring.springDamping[0] = 0.35f;
  auto sRes = world.createJoint(spring);
  REQUIRE(sRes.isOk());

  JointCreateDesc six{};
  six.kind = JointKind::SixDOF;
  six.space = JointSpace::WorldSpace;
  six.bodyA = BodyHandle{};
  six.bodyB = h[1];
  six.anchorA = {6.0f, 2.0f, 0.0f};
  six.anchorB = {6.0f, 2.0f, 0.0f};
  six.axisA = {1.0f, 0.0f, 0.0f};
  six.normalA = {0.0f, 1.0f, 0.0f};
  six.axisB = {1.0f, 0.0f, 0.0f};
  six.normalB = {0.0f, 1.0f, 0.0f};
  // Allow only TranslationX in [0, 2.5 m]; fix TY, TZ, RX, RY, RZ (min > max).
  six.limitsMin = {0.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f};
  six.limitsMax = {2.5f, -1.0f, -1.0f, -1.0f, -1.0f, -1.0f};
  six.motorFrequency = 5.0f;
  six.motorDamping = 1.0f;
  six.motorMaxForce = 300.0f;
  auto sixRes = world.createJoint(six);
  REQUIRE(sixRes.isOk());

  JointControlInput gateCtrl{};
  gateCtrl.joint = sixRes.value();
  gateCtrl.flags = toMask(JointControlFlags::SetMotor) | toMask(JointControlFlags::WakeBodies);
  gateCtrl.motorStates[0] = JointMotorState::Velocity;
  gateCtrl.targetLinearVelocity = {2.0f, 0.0f, 0.0f};
  REQUIRE(world.setJointControls(std::span<const JointControlInput>(&gateCtrl, 1u)).isOk());

  float minDistSeen = 99.0f;
  float maxDistSeen = 0.0f;
  JointState jStates[2]{};
  std::uint32_t jReq = 0u;
  for (std::uint64_t tick = 1u; tick <= 120u; ++tick) {
    REQUIRE(world.step(1.0f / 60.0f, tick).isOk());
    REQUIRE(world.readJointStates(jStates, &jReq).isOk());
    minDistSeen = std::min(minDistSeen, jStates[0].currentDistance);
    maxDistSeen = std::max(maxDistSeen, jStates[0].currentDistance);
  }
  // Pendulum started stretched at 3.0 m (> 2.0 m max) -> spring pulls it up and oscillates cleanly without falling away.
  CHECK(minDistSeen < 2.2f);
  CHECK(maxDistSeen < 3.2f);

  // SixDOF gate slid to +2.5 m along X (x ~ 8.5) while staying locked on Y=2.0, Z=0.0.
  std::vector<BodyState> bStates(4);
  std::uint32_t bReq = 0u;
  REQUIRE(world.readChanges(bStates, &bReq).isOk());
  bool foundGate = false;
  for (std::uint32_t i = 0u; i < bReq; ++i) {
    if (bStates[i].handle == h[1]) {
      foundGate = true;
      CHECK(bStates[i].position[0] > 8.2f);
      CHECK(bStates[i].position[0] < 8.6f);
      CHECK(bStates[i].position[1] == Catch::Approx(2.0f).margin(0.05f));
      CHECK(bStates[i].position[2] == Catch::Approx(0.0f).margin(0.05f));
    }
  }
  CHECK(foundGate);
}
