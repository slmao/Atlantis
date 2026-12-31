#include <atlantis/physics/physics_world.h>
#include "contact_reconciler.h"

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cmath>
#include <cstdint>
#include <vector>

using namespace atlantis::physics;

namespace {

constexpr float kFixedDt = 1.0f / 60.0f;
constexpr float kPi = 3.14159265358979323846f;

EntityRef makeEntity(std::uint8_t tag, std::uint64_t gen = 1u) {
  EntityRef e{};
  e.guid.bytes[0] = 0x48u;
  e.guid.bytes[15] = tag;
  e.generation = gen;
  return e;
}

std::array<float, 4> quatAxisY(float radians) {
  return {0.0f, std::sin(radians * 0.5f), 0.0f, std::cos(radians * 0.5f)};
}

std::vector<PhysicsEvent> readAllEvents(const PhysicsWorld& world) {
  std::uint32_t req = 0u;
  std::vector<PhysicsEvent> ev(32u);
  auto r = world.readEvents(ev, &req);
  if (r.isErr() && r.error().code == PhysicsErrorCode::BufferTooSmall) {
    ev.resize(req);
    r = world.readEvents(ev, &req);
  }
  REQUIRE(r.isOk());
  ev.resize(r.value());
  return ev;
}

std::vector<BodyState> readAllChanges(const PhysicsWorld& world) {
  std::uint32_t req = 0u;
  std::vector<BodyState> st(32u);
  auto r = world.readChanges(st, &req);
  if (r.isErr() && r.error().code == PhysicsErrorCode::BufferTooSmall) {
    st.resize(req);
    r = world.readChanges(st, &req);
  }
  REQUIRE(r.isOk());
  st.resize(r.value());
  return st;
}

}  // namespace

TEST_CASE("T6a: Rotated Box, Sphere, Capsule, 1-step AddForce, SetVelocity & gravityFactor", "[physics3d][p1]") {
  REQUIRE(isPhysicsBackendAvailable());
  auto created = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(created.isOk());
  auto& world = *created.value();

  // Floor (y=0 top), Dynamic Sphere, Dynamic Capsule, Dynamic zero-gravity Box for 1-step AddForce.
  std::array<PhysicsCommandV2, 4> cmds{};
  cmds[0].kind = PhysicsCommandKind::CreateBody;
  cmds[0].entity = makeEntity(1u);
  cmds[0].motionType = MotionType::Static;
  cmds[0].shapeKind = ShapeKind::Box;
  cmds[0].position = {0.0f, -0.5f, 0.0f};
  cmds[0].shapeParams = {20.0f, 0.5f, 20.0f};

  cmds[1].kind = PhysicsCommandKind::CreateBody;
  cmds[1].entity = makeEntity(2u);
  cmds[1].motionType = MotionType::Dynamic;
  cmds[1].shapeKind = ShapeKind::Sphere;
  cmds[1].position = {-3.0f, 3.0f, 0.0f};
  cmds[1].shapeParams = {0.5f, 0.0f, 0.0f};
  cmds[1].mass = 1.0f;

  cmds[2].kind = PhysicsCommandKind::CreateBody;
  cmds[2].entity = makeEntity(3u);
  cmds[2].motionType = MotionType::Dynamic;
  cmds[2].shapeKind = ShapeKind::Capsule;
  cmds[2].position = {3.0f, 3.0f, 0.0f};
  cmds[2].shapeParams = {0.4f, 0.6f, 0.0f};  // total height 2*(0.6+0.4)=2.0m -> resting center y ~= 1.0m
  cmds[2].mass = 1.0f;

  cmds[3].kind = PhysicsCommandKind::CreateBody;
  cmds[3].entity = makeEntity(4u);
  cmds[3].motionType = MotionType::Dynamic;
  cmds[3].shapeKind = ShapeKind::Box;
  cmds[3].position = {0.0f, 10.0f, 0.0f};
  cmds[3].rotation = quatAxisY(kPi * 0.25f);
  cmds[3].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[3].mass = 2.0f;
  cmds[3].gravityFactor = 0.0f;
  cmds[3].linearDamping = 0.0f;
  cmds[3].angularDamping = 0.0f;
  cmds[3].allowSleep = false;

  std::array<BodyHandle, 4> handles{};
  REQUIRE(world.applyCommandsV2(cmds, handles).isOk());

  // Apply 1-step force of 120 N on 2 kg body at dt=1/60s -> dv = (120/2)*(1/60) = 1.0 m/s for tick 1 only!
  PhysicsCommandV2 forceCmd{};
  forceCmd.kind = PhysicsCommandKind::AddForce;
  forceCmd.handle = handles[3];
  forceCmd.vectorParam = {120.0f, 0.0f, 0.0f};
  REQUIRE(world.applyCommandsV2(std::span(&forceCmd, 1u)).isOk());
  REQUIRE(world.step(kFixedDt, 1u).isOk());

  auto findState = [](const std::vector<BodyState>& list, const BodyHandle& h) -> const BodyState* {
    for (const auto& s : list) {
      if (s.handle == h) return &s;
    }
    return nullptr;
  };
  auto st1 = readAllChanges(world);
  const BodyState* b1 = findState(st1, handles[3]);
  REQUIRE(b1 != nullptr);
  CHECK(b1->linearVelocity[0] == Catch::Approx(1.0f).margin(0.02f));

  // Tick 2 without AddForce: velocity stays constant at 1.0 m/s (proving force lasted exactly one fixed step).
  REQUIRE(world.step(kFixedDt, 2u).isOk());
  auto st2 = readAllChanges(world);
  const BodyState* b2 = findState(st2, handles[3]);
  REQUIRE(b2 != nullptr);
  CHECK(b2->linearVelocity[0] == Catch::Approx(1.0f).margin(0.02f));

  // SetVelocity overrides linear velocity cleanly.
  PhysicsCommandV2 velCmd{};
  velCmd.kind = PhysicsCommandKind::SetVelocity;
  velCmd.handle = handles[3];
  velCmd.setLinearVelocity = true;
  velCmd.linearVelocity = {0.0f, 0.0f, -3.5f};
  REQUIRE(world.applyCommandsV2(std::span(&velCmd, 1u)).isOk());
  REQUIRE(world.step(kFixedDt, 3u).isOk());
  auto st3 = readAllChanges(world);
  const BodyState* b3 = findState(st3, handles[3]);
  REQUIRE(b3 != nullptr);
  CHECK(b3->linearVelocity[0] == Catch::Approx(0.0f).margin(1e-3f));
  CHECK(b3->linearVelocity[2] == Catch::Approx(-3.5f).margin(0.02f));

  // Step 300 ticks so Sphere and Capsule land and settle on y=0 floor.
  BodyState lastSphere{}, lastCapsule{};
  for (std::uint64_t t = 4u; t <= 300u; ++t) {
    REQUIRE(world.step(kFixedDt, t).isOk());
    for (const auto& s : readAllChanges(world)) {
      if (s.handle == handles[1]) lastSphere = s;
      if (s.handle == handles[2]) lastCapsule = s;
    }
  }
  CHECK(lastSphere.position[1] == Catch::Approx(0.5f).margin(0.02f));
  CHECK(lastCapsule.position[1] == Catch::Approx(1.0f).margin(0.03f));
}

TEST_CASE("T6a: Kinematic MoveKinematic pushes dynamic box and carries moving-platform rider", "[physics3d][p1]") {
  auto created = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(created.isOk());
  auto& world = *created.value();

  std::array<PhysicsCommandV2, 3> cmds{};
  // Static floor
  cmds[0].kind = PhysicsCommandKind::CreateBody;
  cmds[0].entity = makeEntity(10u);
  cmds[0].motionType = MotionType::Static;
  cmds[0].shapeKind = ShapeKind::Box;
  cmds[0].position = {0.0f, -0.5f, 0.0f};
  cmds[0].shapeParams = {30.0f, 0.5f, 30.0f};

  // Kinematic platform (top at y=1.0)
  cmds[1].kind = PhysicsCommandKind::CreateBody;
  cmds[1].entity = makeEntity(11u);
  cmds[1].motionType = MotionType::Kinematic;
  cmds[1].shapeKind = ShapeKind::Box;
  cmds[1].position = {0.0f, 0.5f, 0.0f};
  cmds[1].shapeParams = {2.0f, 0.5f, 2.0f};
  cmds[1].friction = 0.9f;

  // Dynamic rider box resting on top of kinematic platform (center y=1.5)
  cmds[2].kind = PhysicsCommandKind::CreateBody;
  cmds[2].entity = makeEntity(12u);
  cmds[2].motionType = MotionType::Dynamic;
  cmds[2].shapeKind = ShapeKind::Box;
  cmds[2].position = {0.0f, 1.52f, 0.0f};
  cmds[2].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[2].mass = 1.0f;
  cmds[2].friction = 0.9f;

  std::array<BodyHandle, 3> handles{};
  REQUIRE(world.applyCommandsV2(cmds, handles).isOk());

  // Settle box on platform for 30 ticks.
  for (std::uint64_t t = 1u; t <= 30u; ++t) REQUIRE(world.step(kFixedDt, t).isOk());

  // Drive kinematic platform smoothly +3.0 m in +X over 90 ticks via MoveKinematic.
  BodyState riderState{};
  BodyState platformState{};
  for (std::uint64_t t = 31u; t <= 120u; ++t) {
    const float frac = static_cast<float>(t - 30u) / 90.0f;
    PhysicsCommandV2 moveCmd{};
    moveCmd.kind = PhysicsCommandKind::MoveKinematic;
    moveCmd.handle = handles[1];
    moveCmd.position = {3.0f * frac, 0.5f, 0.0f};
    moveCmd.rotation = {0.0f, 0.0f, 0.0f, 1.0f};
    REQUIRE(world.applyCommandsV2(std::span(&moveCmd, 1u)).isOk());
    REQUIRE(world.step(kFixedDt, t).isOk());
    for (const auto& s : readAllChanges(world)) {
      if (s.handle == handles[1]) platformState = s;
      if (s.handle == handles[2]) riderState = s;
    }
  }
  CHECK(platformState.position[0] == Catch::Approx(3.0f).margin(0.05f));
  CHECK(riderState.position[0] > 2.5f);
  CHECK(riderState.position[1] == Catch::Approx(1.5f).margin(0.05f));
}

TEST_CASE("T6a: Full 32-bit bidirectional layer/mask filtering (including upper bits >= 16)", "[physics3d][p1]") {
  auto created = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(created.isOk());
  auto& world = *created.value();

  constexpr std::uint32_t kLayerHighA = 1u << 24;
  constexpr std::uint32_t kLayerHighB = 1u << 28;
  constexpr std::uint32_t kLayerFloor = 1u << 30;

  std::array<PhysicsCommandV2, 3> cmds{};
  // Floor on bit 30 colliding ONLY with bit 24 (NOT bit 28).
  cmds[0].kind = PhysicsCommandKind::CreateBody;
  cmds[0].entity = makeEntity(20u);
  cmds[0].motionType = MotionType::Static;
  cmds[0].shapeKind = ShapeKind::Box;
  cmds[0].position = {0.0f, -0.5f, 0.0f};
  cmds[0].shapeParams = {20.0f, 0.5f, 20.0f};
  cmds[0].layerBits = kLayerFloor;
  cmds[0].collisionMask = kLayerHighA;

  // Box A on bit 24 collides with floor (bit 30) -> stops at y=0.5.
  cmds[1].kind = PhysicsCommandKind::CreateBody;
  cmds[1].entity = makeEntity(21u);
  cmds[1].motionType = MotionType::Dynamic;
  cmds[1].shapeKind = ShapeKind::Box;
  cmds[1].position = {-2.0f, 2.0f, 0.0f};
  cmds[1].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[1].mass = 1.0f;
  cmds[1].layerBits = kLayerHighA;
  cmds[1].collisionMask = kLayerFloor;

  // Box B on bit 28 wants to collide with floor, but floor excludes bit 28 -> asymmetric rejected, passes through!
  cmds[2].kind = PhysicsCommandKind::CreateBody;
  cmds[2].entity = makeEntity(22u);
  cmds[2].motionType = MotionType::Dynamic;
  cmds[2].shapeKind = ShapeKind::Box;
  cmds[2].position = {2.0f, 2.0f, 0.0f};
  cmds[2].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[2].mass = 1.0f;
  cmds[2].layerBits = kLayerHighB;
  cmds[2].collisionMask = kLayerFloor;

  std::array<BodyHandle, 3> handles{};
  REQUIRE(world.applyCommandsV2(cmds, handles).isOk());

  BodyState stateA{}, stateB{};
  for (std::uint64_t t = 1u; t <= 120u; ++t) {
    REQUIRE(world.step(kFixedDt, t).isOk());
    for (const auto& s : readAllChanges(world)) {
      if (s.handle == handles[1]) stateA = s;
      if (s.handle == handles[2]) stateB = s;
    }
  }
  CHECK(stateA.position[1] == Catch::Approx(0.5f).margin(0.02f));
  CHECK(stateB.position[1] < -5.0f);
}

TEST_CASE("T6a: Thin-wall LinearCast CCD prevents fast projectile tunneling", "[physics3d][p1]") {
  PhysicsWorldConfig cfg{};
  cfg.gravity = {0.0f, 0.0f, 0.0f};
  auto created = PhysicsWorld::create(cfg);
  REQUIRE(created.isOk());
  auto& world = *created.value();

  // Thin 0.04m wall centered at x=2.0. Fast sphere (radius 0.1m) at x=0 moving +120 m/s (2.0 m/step!).
  std::array<PhysicsCommandV2, 2> cmds{};
  cmds[0].kind = PhysicsCommandKind::CreateBody;
  cmds[0].entity = makeEntity(30u);
  cmds[0].motionType = MotionType::Static;
  cmds[0].shapeKind = ShapeKind::Box;
  cmds[0].position = {2.0f, 0.0f, 0.0f};
  cmds[0].shapeParams = {0.02f, 5.0f, 5.0f};
  cmds[0].restitution = 0.0f;

  cmds[1].kind = PhysicsCommandKind::CreateBody;
  cmds[1].entity = makeEntity(31u);
  cmds[1].motionType = MotionType::Dynamic;
  cmds[1].shapeKind = ShapeKind::Sphere;
  cmds[1].motionQuality = MotionQuality::LinearCast;
  cmds[1].position = {0.0f, 0.0f, 0.0f};
  cmds[1].shapeParams = {0.1f, 0.0f, 0.0f};
  cmds[1].linearVelocity = {120.0f, 0.0f, 0.0f};
  cmds[1].mass = 1.0f;
  cmds[1].linearDamping = 0.0f;
  cmds[1].restitution = 0.0f;

  std::array<BodyHandle, 2> handles{};
  REQUIRE(world.applyCommandsV2(cmds, handles).isOk());

  bool sawContactEnter = false;
  BodyState bulletState{};
  for (std::uint64_t t = 1u; t <= 10u; ++t) {
    REQUIRE(world.step(kFixedDt, t).isOk());
    for (const auto& s : readAllChanges(world)) {
      if (s.handle == handles[1]) bulletState = s;
    }
    for (const auto& ev : readAllEvents(world)) {
      if (ev.kind == PhysicsEventKind::ContactEnter) sawContactEnter = true;
    }
  }
  CHECK(sawContactEnter);
  CHECK(bulletState.position[0] < 2.0f);
}

TEST_CASE("T6b: Deterministic Raycast/Overlap/ShapeCast equidistant tie-breaking, rotated box, ignore & triggers",
          "[physics3d][p1]") {
  auto created = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(created.isOk());
  auto& world = *created.value();

  // Create two bodies at identical distance x=5.0, inserted in reverse GUID order (tag 0x05 before 0x02),
  // plus a trigger at x=3.0 and a 45-degree rotated box at z=5.0.
  std::array<PhysicsCommandV2, 4> cmds{};
  cmds[0].kind = PhysicsCommandKind::CreateBody;
  cmds[0].entity = makeEntity(0x05u);
  cmds[0].motionType = MotionType::Static;
  cmds[0].shapeKind = ShapeKind::Box;
  cmds[0].position = {5.0f, 0.0f, 0.0f};
  cmds[0].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[0].colliderId = 105u;
  cmds[0].layerBits = 1u << 2;

  cmds[1].kind = PhysicsCommandKind::CreateBody;
  cmds[1].entity = makeEntity(0x02u);
  cmds[1].motionType = MotionType::Static;
  cmds[1].shapeKind = ShapeKind::Box;
  cmds[1].position = {5.0f, 0.0f, 0.0f};
  cmds[1].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[1].colliderId = 102u;
  cmds[1].layerBits = 1u << 2;

  cmds[2].kind = PhysicsCommandKind::CreateBody;
  cmds[2].entity = makeEntity(0x01u);
  cmds[2].motionType = MotionType::Static;
  cmds[2].shapeKind = ShapeKind::Box;
  cmds[2].position = {3.0f, 0.0f, 0.0f};
  cmds[2].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[2].isTrigger = true;
  cmds[2].tagId = 777u;
  cmds[2].layerBits = 1u << 2;

  cmds[3].kind = PhysicsCommandKind::CreateBody;
  cmds[3].entity = makeEntity(0x09u);
  cmds[3].motionType = MotionType::Static;
  cmds[3].shapeKind = ShapeKind::Box;
  cmds[3].position = {0.0f, 0.0f, 5.0f};
  cmds[3].rotation = quatAxisY(kPi * 0.25f);  // corner extends to z = 5.0 - sqrt(2)*0.5 ~= 4.2929
  cmds[3].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[3].layerBits = 1u << 20;

  std::array<BodyHandle, 4> handles{};
  REQUIRE(world.applyCommandsV2(cmds, handles).isOk());

  // 1. Equidistant Raycast excluding triggers -> tag 0x02 MUST beat 0x05 deterministically despite reverse creation order.
  PhysicsQuery ray{};
  ray.kind = PhysicsQueryKind::Raycast;
  ray.origin = {0.0f, 0.0f, 0.0f};
  ray.direction = {1.0f, 0.0f, 0.0f};
  ray.maxDistance = 10.0f;
  ray.layerMask = 1u << 2;
  ray.flags = toMask(PhysicsQueryFlags::IgnoreBackfaces);

  std::array<PhysicsQueryHit, 4> hits{};
  std::array<PhysicsQueryRange, 1> ranges{};
  std::uint32_t req = 0u;
  auto res = world.queryBatch(std::span(&ray, 1u), hits, ranges, &req);
  REQUIRE(res.isOk());
  REQUIRE(res.value() == 2u);
  CHECK(hits[0].entity == makeEntity(0x02u));
  CHECK(hits[1].entity == makeEntity(0x05u));
  CHECK(hits[0].distance == Catch::Approx(4.5f).margin(1e-3f));

  // ClosestOnly returns 0x02 consistently; ignoreEntity(0x02) skips to 0x05.
  PhysicsQuery rayClosest = ray;
  rayClosest.flags |= toMask(PhysicsQueryFlags::ClosestOnly);
  res = world.queryBatch(std::span(&rayClosest, 1u), hits, ranges, &req);
  REQUIRE(res.isOk());
  REQUIRE(res.value() == 1u);
  CHECK(hits[0].entity == makeEntity(0x02u));

  rayClosest.ignoreEntity = makeEntity(0x02u);
  res = world.queryBatch(std::span(&rayClosest, 1u), hits, ranges, &req);
  REQUIRE(res.isOk());
  REQUIRE(res.value() == 1u);
  CHECK(hits[0].entity == makeEntity(0x05u));

  // IncludeTriggers returns trigger at x=3.0 (distance 2.5) first.
  PhysicsQuery rayWithTrig = ray;
  rayWithTrig.flags |= toMask(PhysicsQueryFlags::IncludeTriggers) | toMask(PhysicsQueryFlags::ClosestOnly);
  res = world.queryBatch(std::span(&rayWithTrig, 1u), hits, ranges, &req);
  REQUIRE(res.isOk());
  REQUIRE(res.value() == 1u);
  CHECK(hits[0].entity == makeEntity(0x01u));
  CHECK((hits[0].flags & 1u) == 1u);
  CHECK(hits[0].tagId == 777u);
  CHECK(hits[0].distance == Catch::Approx(2.5f).margin(1e-3f));

  // Rotated box raycast hits rotated corner at ~4.2929m (proves OBB, not axis-aligned AABB!).
  PhysicsQuery rayRot{};
  rayRot.kind = PhysicsQueryKind::Raycast;
  rayRot.origin = {0.0f, 0.0f, 0.0f};
  rayRot.direction = {0.0f, 0.0f, 1.0f};
  rayRot.maxDistance = 10.0f;
  rayRot.layerMask = 1u << 20;
  res = world.queryBatch(std::span(&rayRot, 1u), hits, ranges, &req);
  REQUIRE(res.isOk());
  REQUIRE(res.value() == 1u);
  CHECK(hits[0].distance == Catch::Approx(5.0f - std::sqrt(2.0f) * 0.5f).margin(0.01f));

  // Overlap sphere at x=5.0 returns both solid boxes in deterministic order (0x02 then 0x05) & BufferTooSmall reread.
  PhysicsQuery ov{};
  ov.kind = PhysicsQueryKind::OverlapSphere;
  ov.origin = {5.0f, 0.0f, 0.0f};
  ov.shapeParams = {0.25f, 0.0f, 0.0f};
  ov.layerMask = 1u << 2;
  std::array<PhysicsQueryHit, 1> tinyHits{};
  auto smallRes = world.queryBatch(std::span(&ov, 1u), tinyHits, ranges, &req);
  REQUIRE(smallRes.isErr());
  CHECK(smallRes.error().code == PhysicsErrorCode::BufferTooSmall);
  CHECK(req == 2u);

  res = world.queryBatch(std::span(&ov, 1u), hits, ranges, &req);
  REQUIRE(res.isOk());
  REQUIRE(res.value() == 2u);
  CHECK(hits[0].entity == makeEntity(0x02u));
  CHECK(hits[1].entity == makeEntity(0x05u));

  // ShapeCast sphere along +X hits equidistant pair at distance 5.0 - 0.5 - 0.25 = 4.25m with 0x02 first.
  PhysicsQuery sc{};
  sc.kind = PhysicsQueryKind::ShapeCastSphere;
  sc.origin = {0.0f, 0.0f, 0.0f};
  sc.direction = {1.0f, 0.0f, 0.0f};
  sc.maxDistance = 10.0f;
  sc.shapeParams = {0.25f, 0.0f, 0.0f};
  sc.layerMask = 1u << 2;
  res = world.queryBatch(std::span(&sc, 1u), hits, ranges, &req);
  REQUIRE(res.isOk());
  REQUIRE(res.value() == 2u);
  CHECK(hits[0].entity == makeEntity(0x02u));
  CHECK(hits[0].distance == Catch::Approx(4.25f).margin(0.02f));
}

TEST_CASE("T6b: Trigger enter -> sleep -> stay -> wake/exit, disable/destroy Exit, and same-GUID respawn isolation",
          "[physics3d][p1]") {
  auto created = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(created.isOk());
  auto& world = *created.value();

  // Floor (y=0 top), Static Trigger covering y in [0, 3], Dynamic box dropping inside trigger and sleeping.
  std::array<PhysicsCommandV2, 3> cmds{};
  cmds[0].kind = PhysicsCommandKind::CreateBody;
  cmds[0].entity = makeEntity(40u);
  cmds[0].motionType = MotionType::Static;
  cmds[0].shapeKind = ShapeKind::Box;
  cmds[0].position = {0.0f, -0.5f, 0.0f};
  cmds[0].shapeParams = {10.0f, 0.5f, 10.0f};

  cmds[1].kind = PhysicsCommandKind::CreateBody;
  cmds[1].entity = makeEntity(41u);
  cmds[1].motionType = MotionType::Static;
  cmds[1].shapeKind = ShapeKind::Box;
  cmds[1].position = {0.0f, 1.5f, 0.0f};
  cmds[1].shapeParams = {2.0f, 1.5f, 2.0f};
  cmds[1].isTrigger = true;
  cmds[1].tagId = 9001u;

  cmds[2].kind = PhysicsCommandKind::CreateBody;
  cmds[2].entity = makeEntity(42u, /*gen=*/1u);
  cmds[2].motionType = MotionType::Dynamic;
  cmds[2].shapeKind = ShapeKind::Box;
  cmds[2].position = {0.0f, 4.0f, 0.0f};
  cmds[2].shapeParams = {0.5f, 0.5f, 0.5f};
  cmds[2].mass = 1.0f;
  cmds[2].allowSleep = true;

  std::array<BodyHandle, 3> handles{};
  REQUIRE(world.applyCommandsV2(cmds, handles).isOk());

  int triggerEnters = 0;
  int triggerStays = 0;
  int triggerExits = 0;
  bool sleptInsideTrigger = false;

  std::uint64_t tick = 0u;
  for (tick = 1u; tick <= 240u; ++tick) {
    REQUIRE(world.step(kFixedDt, tick).isOk());
    for (const auto& s : readAllChanges(world)) {
      if (s.handle == handles[2] && (s.flags & toMask(BodyStateFlags::IsSleeping)) != 0u) {
        sleptInsideTrigger = true;
      }
    }
    for (const auto& ev : readAllEvents(world)) {
      if (ev.kind == PhysicsEventKind::TriggerEnter) {
        ++triggerEnters;
        CHECK(ev.tagIdA == 9001u);
        CHECK(ev.entityB == makeEntity(42u, 1u));
      } else if (ev.kind == PhysicsEventKind::TriggerStay) {
        ++triggerStays;
      } else if (ev.kind == PhysicsEventKind::TriggerExit) {
        ++triggerExits;
      }
    }
  }
  // Box fell in, slept inside trigger, MUST have 1 Enter, many Stays (including while sleeping), and 0 false Exits!
  CHECK(sleptInsideTrigger);
  CHECK(triggerEnters == 1);
  CHECK(triggerStays > 100);
  CHECK(triggerExits == 0);

  // Destroy old gen=1 body and respawn SAME GUID with gen=2 inside trigger in the SAME tick!
  // Exit (gen=1) MUST be emitted strictly BEFORE Enter (gen=2) (Spec 0348 R4 / ADR 0382 D3).
  std::array<PhysicsCommandV2, 2> respawn{};
  respawn[0].kind = PhysicsCommandKind::DestroyBody;
  respawn[0].handle = handles[2];

  respawn[1].kind = PhysicsCommandKind::CreateBody;
  respawn[1].entity = makeEntity(42u, /*gen=*/2u);
  respawn[1].motionType = MotionType::Dynamic;
  respawn[1].shapeKind = ShapeKind::Box;
  respawn[1].position = {0.0f, 1.0f, 0.0f};
  respawn[1].shapeParams = {0.5f, 0.5f, 0.5f};
  respawn[1].mass = 1.0f;

  std::array<BodyHandle, 2> respawnHandles{};
  REQUIRE(world.applyCommandsV2(respawn, respawnHandles).isOk());
  REQUIRE(world.step(kFixedDt, ++tick).isOk());

  const auto evRespawn = readAllEvents(world);
  int exitIdx = -1;
  int enterIdx = -1;
  for (int i = 0; i < static_cast<int>(evRespawn.size()); ++i) {
    if (evRespawn[i].kind == PhysicsEventKind::TriggerExit && evRespawn[i].entityB == makeEntity(42u, 1u)) {
      exitIdx = i;
    }
    if (evRespawn[i].kind == PhysicsEventKind::TriggerEnter && evRespawn[i].entityB == makeEntity(42u, 2u)) {
      enterIdx = i;
    }
  }
  REQUIRE(exitIdx >= 0);
  REQUIRE(enterIdx >= 0);
  CHECK(exitIdx < enterIdx);

  // Disable new body -> must emit TriggerExit with gen=2 cleanly.
  PhysicsCommandV2 disableCmd{};
  disableCmd.kind = PhysicsCommandKind::SetBodyEnabled;
  disableCmd.handle = respawnHandles[1];
  disableCmd.enabled = false;
  REQUIRE(world.applyCommandsV2(std::span(&disableCmd, 1u)).isOk());
  REQUIRE(world.step(kFixedDt, ++tick).isOk());

  bool sawGen2Exit = false;
  for (const auto& ev : readAllEvents(world)) {
    if (ev.kind == PhysicsEventKind::TriggerExit && ev.entityB == makeEntity(42u, 2u)) sawGen2Exit = true;
  }
  CHECK(sawGen2Exit);
}

TEST_CASE("T6b: Multi-subshape contact deduplication emits no spurious ContactExit while one sub-shape remains",
          "[physics3d][p1]") {
  detail::ContactTriggerReconciler rec;
  std::unordered_map<std::uint32_t, detail::CachedBodyIdentity> ids;
  ids[10u] = detail::CachedBodyIdentity{BodyHandle{1u, 0u, 1u}, makeEntity(1u), 0u, 1u, false};
  ids[20u] = detail::CachedBodyIdentity{BodyHandle{1u, 1u, 1u}, makeEntity(2u), 0u, 2u, false};

  std::vector<PhysicsEvent> out;
  // Step 1: Two sub-shape pairs (sub 1 & sub 2) enter simultaneously -> exactly ONE ContactEnter (deepest wins).
  std::vector<detail::RawContactSnapshot> step1{
      {10u, 20u, 1u, 1u, {0.0f, 1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.01f, 5.0f},
      {10u, 20u, 2u, 2u, {0.0f, 2.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.05f, 9.0f},
  };
  rec.reconcileStep(ids, {}, step1, {}, {}, out);
  REQUIRE(out.size() == 1u);
  CHECK(out[0].kind == PhysicsEventKind::ContactEnter);
  CHECK(out[0].penetrationDepth == Catch::Approx(0.05f));

  // Step 2: Sub-shape 1 removed while sub-shape 2 persists -> ContactStay only, ZERO spurious ContactExit,
  // and geometry updates to this step's shallower penetration (0.03f instead of stale 0.05f)!
  std::vector<detail::RawContactSnapshot> step2{
      {10u, 20u, 2u, 2u, {1.5f, 2.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.03f, 4.0f},
  };
  std::vector<detail::RawContactRemoval> rem2{{10u, 20u, 1u, 1u}};
  rec.reconcileStep(ids, {}, step2, rem2, {}, out);
  REQUIRE(out.size() == 1u);
  CHECK(out[0].kind == PhysicsEventKind::ContactStay);
  CHECK(out[0].penetrationDepth == Catch::Approx(0.03f));
  CHECK(out[0].contactPoint[0] == Catch::Approx(1.5f));

  // Step 3: Final sub-shape 2 removed -> exactly ONE ContactExit.
  std::vector<detail::RawContactRemoval> rem3{{10u, 20u, 2u, 2u}};
  rec.reconcileStep(ids, {}, {}, rem3, {}, out);
  REQUIRE(out.size() == 1u);
  CHECK(out[0].kind == PhysicsEventKind::ContactExit);
}

TEST_CASE("T6b: ContactStay tracks per-step geometry on deep->shallow sliding, duplicates & 0T/4T/snapshot parity",
          "[physics3d][p1]") {
  // 1. Reconciler unit coverage: deep->shallow update, out-of-order same-step duplicates, and sleeping persistence.
  {
    detail::ContactTriggerReconciler recFwd;
    detail::ContactTriggerReconciler recRev;
    std::unordered_map<std::uint32_t, detail::CachedBodyIdentity> ids;
    ids[10u] = detail::CachedBodyIdentity{BodyHandle{1u, 0u, 1u}, makeEntity(1u), 0u, 1u, false};
    ids[20u] = detail::CachedBodyIdentity{BodyHandle{1u, 1u, 1u}, makeEntity(2u), 0u, 2u, false};

    std::vector<PhysicsEvent> outFwd, outRev;
    // Step 1: initial deep penetration at X = -0.5 with duplicate same-step callback in opposite arrival orders.
    std::vector<detail::RawContactSnapshot> s1Fwd{
        {10u, 20u, 1u, 1u, {-0.5f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.04f, 8.0f},
        {10u, 20u, 1u, 1u, {-0.4f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.01f, 2.0f},
    };
    std::vector<detail::RawContactSnapshot> s1Rev{s1Fwd[1], s1Fwd[0]};
    recFwd.reconcileStep(ids, {}, s1Fwd, {}, {}, outFwd);
    recRev.reconcileStep(ids, {}, s1Rev, {}, {}, outRev);
    REQUIRE(outFwd.size() == 1u);
    REQUIRE(outRev.size() == 1u);
    CHECK(outFwd[0].contactPoint[0] == Catch::Approx(-0.5f));
    CHECK(outFwd[0].penetrationDepth == Catch::Approx(0.04f));
    CHECK(outRev[0].contactPoint[0] == outFwd[0].contactPoint[0]);
    CHECK(outRev[0].penetrationDepth == outFwd[0].penetrationDepth);

    // Step 2: shallower persisted contact at X = +5.25 must overwrite step 1's deeper stale geometry.
    std::vector<detail::RawContactSnapshot> s2Fwd{
        {10u, 20u, 1u, 1u, {5.10f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.002f, 1.0f},
        {10u, 20u, 1u, 1u, {5.25f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, 0.005f, 3.0f},
    };
    std::vector<detail::RawContactSnapshot> s2Rev{s2Fwd[1], s2Fwd[0]};
    recFwd.reconcileStep(ids, {}, s2Fwd, {}, {}, outFwd);
    recRev.reconcileStep(ids, {}, s2Rev, {}, {}, outRev);
    REQUIRE(outFwd.size() == 1u);
    REQUIRE(outRev.size() == 1u);
    CHECK(outFwd[0].kind == PhysicsEventKind::ContactStay);
    CHECK(outFwd[0].contactPoint[0] == Catch::Approx(5.25f));
    CHECK(outFwd[0].penetrationDepth == Catch::Approx(0.005f));
    CHECK(outRev[0].contactPoint[0] == outFwd[0].contactPoint[0]);
    CHECK(outRev[0].penetrationDepth == outFwd[0].penetrationDepth);

    // Step 3: sleeping sub-contact receiving no callback persists cleanly with step 2 geometry.
    recFwd.reconcileStep(ids, {}, {}, {}, {}, outFwd);
    REQUIRE(outFwd.size() == 1u);
    CHECK(outFwd[0].kind == PhysicsEventKind::ContactStay);
    CHECK(outFwd[0].contactPoint[0] == Catch::Approx(5.25f));
  }

  // 2. Live Jolt sliding box (initial 0.04m penetration, friction=0, vx=3 m/s, 120 ticks) across 0T, 4T & snapshot restore.
  const auto runSliding = [](std::uint32_t workers, bool doMidRestore) {
    PhysicsWorldConfig cfg{};
    cfg.workerThreadCount = workers;
    auto wRes = PhysicsWorld::create(cfg);
    REQUIRE(wRes.isOk());
    PhysicsWorld& world = *wRes.value();

    std::array<PhysicsCommandV2, 2> cmds{};
    cmds[0].kind = PhysicsCommandKind::CreateBody;
    cmds[0].entity = makeEntity(101u);
    cmds[0].motionType = MotionType::Static;
    cmds[0].shapeKind = ShapeKind::Box;
    cmds[0].position = {0.0f, -0.5f, 0.0f};
    cmds[0].shapeParams = {50.0f, 0.5f, 50.0f};
    cmds[0].friction = 0.0f;

    cmds[1].kind = PhysicsCommandKind::CreateBody;
    cmds[1].entity = makeEntity(102u);
    cmds[1].motionType = MotionType::Dynamic;
    cmds[1].shapeKind = ShapeKind::Box;
    cmds[1].position = {0.0f, 0.46f, 0.0f};  // 0.04m initial penetration
    cmds[1].shapeParams = {0.5f, 0.5f, 0.5f};
    cmds[1].mass = 2.0f;
    cmds[1].friction = 0.0f;
    cmds[1].linearDamping = 0.0f;
    cmds[1].linearVelocity = {3.0f, 0.0f, 0.0f};

    std::array<BodyHandle, 2> handles{};
    REQUIRE(world.applyCommandsV2(cmds, handles).isOk());

    int enters = 0;
    int stays = 0;
    int exits = 0;
    float finalBoxX = 0.0f;
    float finalContactX = 0.0f;
    std::vector<std::uint8_t> snap;
    for (std::uint64_t t = 1u; t <= 120u; ++t) {
      REQUIRE(world.step(kFixedDt, t).isOk());
      if (doMidRestore && t == 60u) {
        std::uint32_t req = 0u;
        (void)world.saveSnapshot({}, &req);
        snap.resize(req);
        REQUIRE(world.saveSnapshot(snap, &req).isOk());
        for (std::uint64_t k = 61u; k <= 75u; ++k) REQUIRE(world.step(kFixedDt, k).isOk());
        REQUIRE(world.restoreSnapshot(snap).isOk());
      }
      for (const auto& ev : readAllEvents(world)) {
        if (ev.kind == PhysicsEventKind::ContactEnter) ++enters;
        if (ev.kind == PhysicsEventKind::ContactStay) {
          ++stays;
          finalContactX = ev.contactPoint[0];
        }
        if (ev.kind == PhysicsEventKind::ContactExit) ++exits;
      }
      if (t == 120u) {
        std::array<BodyState, 4> states{};
        auto n = world.readChanges(states);
        REQUIRE(n.isOk());
        for (std::uint32_t i = 0u; i < n.value(); ++i) {
          if (states[i].handle == handles[1]) finalBoxX = states[i].position[0];
        }
      }
    }
    return std::tuple{enters, stays, exits, finalBoxX, finalContactX, world.computeStateDigest().value()};
  };

  const auto [en0, st0, ex0, bx0, cx0, dig0] = runSliding(0u, false);
  const auto [en4, st4, ex4, bx4, cx4, dig4] = runSliding(4u, false);
  const auto [enR, stR, exR, bxR, cxR, digR] = runSliding(0u, true);

  CHECK(en0 == 1);
  CHECK(st0 > 60);
  CHECK(ex0 == 0);
  CHECK(bx0 > 5.5f);
  CHECK(std::fabs(bx0 - cx0) < 1.0f);
  CHECK(en4 == en0);
  CHECK(st4 == st0);
  CHECK(ex4 == ex0);
  CHECK(dig4 == dig0);
  CHECK(digR == dig0);
}
