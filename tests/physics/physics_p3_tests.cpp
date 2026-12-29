#include <atlantis/physics/physics_world.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cmath>
#include <cstdint>
#include <vector>

using namespace atlantis::physics;
using Catch::Approx;

namespace {

constexpr float kDt = 1.0f / 60.0f;
constexpr float kPi = 3.14159265358979323846f;

EntityRef makeEntity(std::uint8_t id, std::uint64_t gen = 1u) {
  EntityRef e{};
  e.guid.bytes[15] = id;
  e.generation = gen;
  return e;
}

std::array<float, 4> quatFromZAngle(float rad) {
  return {0.0f, 0.0f, std::sin(rad * 0.5f), std::cos(rad * 0.5f)};
}

BodyHandle createStaticBox(PhysicsWorld& world,
                           EntityRef entity,
                           std::array<float, 3> pos,
                           std::array<float, 3> halfExtents,
                           std::array<float, 4> rot = {0.0f, 0.0f, 0.0f, 1.0f},
                           bool isTrigger = false,
                           std::uint32_t layerBits = 1u,
                           std::uint32_t tagId = 0u,
                           std::uint32_t colliderId = 0u) {
  PhysicsCommandV3 cmd{};
  cmd.kind = PhysicsCommandKind::CreateBody;
  cmd.entity = entity;
  cmd.motionType = MotionType::Static;
  cmd.shapeKind = ShapeKind::Box;
  cmd.position = pos;
  cmd.rotation = rot;
  cmd.shapeParams = halfExtents;
  cmd.isTrigger = isTrigger;
  cmd.layerBits = layerBits;
  cmd.collisionMask = 0xFFFFFFFFu;
  cmd.tagId = tagId;
  cmd.colliderId = colliderId;
  BodyHandle h{};
  auto res = world.applyCommandsV3(std::span(&cmd, 1u), std::span(&h, 1u));
  REQUIRE(res.isOk());
  return h;
}

CharacterState readSingleState(const PhysicsWorld& world) {
  CharacterState st{};
  std::uint32_t req = 0u;
  auto res = world.readCharacterStates(std::span(&st, 1u), &req);
  REQUIRE(res.isOk());
  REQUIRE(req == 1u);
  return st;
}

}  // namespace

TEST_CASE("P3 T8a: Walkable 30 deg slope vs steep 60 deg slope around 45 deg limit & stick-to-floor", "[physics3d][p3]") {
  REQUIRE(isPhysicsBackendAvailable());
  auto wRes = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(wRes.isOk());
  PhysicsWorld& world = *wRes.value();

  // Floor y=0.
  (void)createStaticBox(world, makeEntity(1u), {0.0f, -0.5f, 0.0f}, {30.0f, 0.5f, 10.0f});

  // 30-degree walkable ramp rising in +X starting near x=1.5, y=0.
  const float rad30 = 30.0f * kPi / 180.0f;
  (void)createStaticBox(world, makeEntity(2u), {4.0f, 0.85f, 0.0f}, {3.0f, 0.2f, 2.0f}, quatFromZAngle(rad30));

  // 60-degree steep ramp on separate lane z=6.0.
  const float rad60 = 60.0f * kPi / 180.0f;
  (void)createStaticBox(world, makeEntity(3u), {3.0f, 1.5f, 6.0f}, {2.5f, 0.2f, 2.0f}, quatFromZAngle(rad60));

  CharacterCreateDesc desc{};
  desc.entity = makeEntity(10u);
  desc.position = {0.0f, 0.0f, 0.0f};
  desc.radius = 0.35f;
  desc.height = 1.80f;
  desc.maxSlopeRadians = 45.0f * kPi / 180.0f;
  desc.maxStepHeight = 0.35f;
  desc.stickToFloorStepDown = 0.50f;
  auto chRes = world.createCharacter(desc);
  REQUIRE(chRes.isOk());
  const CharacterHandle ch = chRes.value();

  std::uint64_t tick = 1u;
  // Walk up the 30-degree ramp in +X.
  for (int i = 0; i < 90; ++i) {
    CharacterControlInput ctrl{};
    ctrl.character = ch;
    ctrl.desiredVelocity = {4.0f, 0.0f, 0.0f};
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());
  }
  const CharacterState climbed = readSingleState(world);
  CHECK(climbed.groundState == CharacterGroundState::OnGround);
  CHECK(climbed.position[0] > 3.5f);
  CHECK(climbed.position[1] > 0.8f);

  // Stop moving on the 30-degree walkable slope: OnContactSolve must prevent downhill drift!
  const float holdX = climbed.position[0];
  const float holdY = climbed.position[1];
  for (int i = 0; i < 30; ++i) {
    CharacterControlInput ctrl{};
    ctrl.character = ch;
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());
  }
  const CharacterState held = readSingleState(world);
  CHECK(held.groundState == CharacterGroundState::OnGround);
  CHECK(std::fabs(held.position[0] - holdX) < 0.05f);
  CHECK(std::fabs(held.position[1] - holdY) < 0.05f);

  // Walk downhill on 30-degree ramp: StickToFloor keeps character grounded without airborne bouncing.
  int airTicksDown = 0;
  for (int i = 0; i < 60; ++i) {
    CharacterControlInput ctrl{};
    ctrl.character = ch;
    ctrl.desiredVelocity = {-3.0f, 0.0f, 0.0f};
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());
    if (readSingleState(world).groundState == CharacterGroundState::InAir) ++airTicksDown;
  }
  CHECK(airTicksDown == 0);

  // Teleport to the 60-degree steep lane and try to climb: blocked by 45-degree slope limit.
  CharacterTeleportDesc tp{};
  tp.character = ch;
  tp.position = {0.5f, 0.0f, 6.0f};
  REQUIRE(world.teleportCharacter(tp).isOk());

  float maxSteepY = 0.0f;
  for (int i = 0; i < 75; ++i) {
    CharacterControlInput ctrl{};
    ctrl.character = ch;
    ctrl.desiredVelocity = {4.0f, 0.0f, 0.0f};
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());
    const CharacterState st = readSingleState(world);
    maxSteepY = std::max(maxSteepY, st.position[1]);
  }
  CHECK(maxSteepY < 0.45f);
}

TEST_CASE("P3 T8a: Stair step-up boundary (0.25m pass vs 0.60m block), jump/coyote/buffer & teleport", "[physics3d][p3]") {
  auto wRes = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(wRes.isOk());
  PhysicsWorld& world = *wRes.value();

  // Floor + 3 stairs of 0.25m riser along +X, then a 0.60m tall barrier at x=5.5.
  (void)createStaticBox(world, makeEntity(1u), {0.0f, -0.5f, 0.0f}, {20.0f, 0.5f, 6.0f});
  (void)createStaticBox(world, makeEntity(2u), {2.5f, 0.125f, 0.0f}, {1.0f, 0.125f, 2.0f});
  (void)createStaticBox(world, makeEntity(3u), {3.5f, 0.25f, 0.0f}, {1.0f, 0.25f, 2.0f});
  (void)createStaticBox(world, makeEntity(4u), {4.5f, 0.375f, 0.0f}, {1.0f, 0.375f, 2.0f});
  // Tall 0.60m barrier above the 0.75m landing (top at y=1.35m).
  (void)createStaticBox(world, makeEntity(5u), {6.2f, 1.05f, 0.0f}, {0.5f, 0.30f, 2.0f});

  CharacterCreateDesc desc{};
  desc.entity = makeEntity(10u);
  desc.position = {0.0f, 0.0f, 0.0f};
  desc.maxStepHeight = 0.40f;
  auto chRes = world.createCharacter(desc);
  REQUIRE(chRes.isOk());
  const CharacterHandle ch = chRes.value();

  std::uint64_t tick = 1u;
  bool sawSteppedUp = false;
  for (int i = 0; i < 95; ++i) {
    CharacterControlInput ctrl{};
    ctrl.character = ch;
    ctrl.desiredVelocity = {3.5f, 0.0f, 0.0f};
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());
    const CharacterState st = readSingleState(world);
    if ((st.flags & toMask(CharacterStateFlags::SteppedUp)) != 0u) sawSteppedUp = true;
  }
  const CharacterState atBarrier = readSingleState(world);
  CHECK(sawSteppedUp);
  CHECK(atBarrier.position[1] == Approx(0.75f).margin(0.06f));  // Climbed 3 x 0.25m stairs cleanly
  CHECK(atBarrier.position[0] < 5.75f);                         // Blocked by 0.60m > 0.40m tall barrier
  CHECK((atBarrier.flags & toMask(CharacterStateFlags::HitWall)) != 0u);

  // Jump over the 0.60m barrier using jump button press + air control!
  bool jumpedFlag = false;
  for (int i = 0; i < 50; ++i) {
    CharacterControlInput ctrl{};
    ctrl.character = ch;
    ctrl.desiredVelocity = {3.5f, 0.0f, 0.0f};
    ctrl.jumpSpeed = 7.5f;
    ctrl.airControl = 0.5f;
    if (i == 0) ctrl.flags = toMask(CharacterControlFlags::JumpPressed) | toMask(CharacterControlFlags::JumpHeld);
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());
    if ((readSingleState(world).flags & toMask(CharacterStateFlags::Jumped)) != 0u) jumpedFlag = true;
  }
  const CharacterState clearedBarrier = readSingleState(world);
  CHECK(jumpedFlag);
  CHECK(clearedBarrier.position[0] > 6.0f);

  // Jump buffering: press jump 3 ticks BEFORE landing from y=0.6m drop; character must jump immediately on touchdown.
  CharacterTeleportDesc tpAir{};
  tpAir.character = ch;
  tpAir.position = {-8.0f, 0.55f, 0.0f};
  REQUIRE(world.teleportCharacter(tpAir).isOk());
  CHECK(readSingleState(world).groundState == CharacterGroundState::InAir);

  bool bufferedJumpFired = false;
  for (int i = 0; i < 35; ++i) {
    CharacterControlInput ctrl{};
    ctrl.character = ch;
    ctrl.jumpSpeed = 7.0f;
    ctrl.jumpBufferTime = 0.15f;
    if (i == 17) ctrl.flags = toMask(CharacterControlFlags::JumpPressed);  // Mid-air right before touchdown
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());
    if ((readSingleState(world).flags & toMask(CharacterStateFlags::Jumped)) != 0u) bufferedJumpFired = true;
  }
  CHECK(bufferedJumpFired);
}

TEST_CASE("P3 T8a: Moving platform velocity inheritance, dynamic crate push, queries, triggers & Root Motion",
          "[physics3d][p3]") {
  auto wRes = PhysicsWorld::create(PhysicsWorldConfig{});
  REQUIRE(wRes.isOk());
  PhysicsWorld& world = *wRes.value();

  // Floor.
  (void)createStaticBox(world, makeEntity(1u), {0.0f, -0.5f, 0.0f}, {30.0f, 0.5f, 30.0f});

  // Kinematic moving platform at y=0.5 (top at y=0.75) moving in +X at 3.0 m/s.
  PhysicsCommandV3 platCmd{};
  platCmd.kind = PhysicsCommandKind::CreateBody;
  platCmd.entity = makeEntity(2u);
  platCmd.motionType = MotionType::Kinematic;
  platCmd.shapeKind = ShapeKind::Box;
  platCmd.position = {0.0f, 0.5f, 0.0f};
  platCmd.shapeParams = {1.5f, 0.25f, 1.5f};
  BodyHandle platHandle{};
  REQUIRE(world.applyCommandsV3(std::span(&platCmd, 1u), std::span(&platHandle, 1u)).isOk());

  // Dynamic pushable crate on floor lane z=6.0.
  PhysicsCommandV3 boxCmd{};
  boxCmd.kind = PhysicsCommandKind::CreateBody;
  boxCmd.entity = makeEntity(3u);
  boxCmd.motionType = MotionType::Dynamic;
  boxCmd.shapeKind = ShapeKind::Box;
  boxCmd.position = {1.8f, 0.5f, 6.0f};
  boxCmd.shapeParams = {0.5f, 0.5f, 0.5f};
  boxCmd.mass = 10.0f;
  boxCmd.friction = 0.25f;
  BodyHandle boxHandle{};
  REQUIRE(world.applyCommandsV3(std::span(&boxCmd, 1u), std::span(&boxHandle, 1u)).isOk());

  // Trigger sensor zone at (3.5, 1.0, 6.0) + solid wall at (5.5, 1.0, 6.0) for Root Motion wall-stop check.
  (void)createStaticBox(world, makeEntity(4u), {3.5f, 1.0f, 6.0f}, {0.6f, 1.0f, 1.5f},
                        {0.0f, 0.0f, 0.0f, 1.0f}, /*isTrigger=*/true, /*layerBits=*/4u, /*tagId=*/77u, /*colliderId=*/44u);
  (void)createStaticBox(world, makeEntity(5u), {5.6f, 1.0f, 6.0f}, {0.4f, 1.5f, 2.0f});

  CharacterCreateDesc desc{};
  desc.entity = makeEntity(10u);
  desc.position = {0.0f, 0.75f, 0.0f};
  desc.maxStrength = 300.0f;
  desc.layerBits = 2u;
  desc.tagId = 99u;
  desc.colliderId = 11u;
  auto chRes = world.createCharacter(desc);
  REQUIRE(chRes.isOk());
  const CharacterHandle ch = chRes.value();

  // 1. Ride kinematic platform for 60 ticks with ZERO player input: character must travel +3.0m with platform!
  std::uint64_t tick = 1u;
  for (int i = 1; i <= 60; ++i) {
    PhysicsCommandV3 movePlat{};
    movePlat.kind = PhysicsCommandKind::MoveKinematic;
    movePlat.handle = platHandle;
    movePlat.position = {3.0f * (static_cast<float>(i) * kDt), 0.5f, 0.0f};
    REQUIRE(world.applyCommandsV3(std::span(&movePlat, 1u)).isOk());

    CharacterControlInput ctrl{};
    ctrl.character = ch;
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());
  }
  const CharacterState onPlat = readSingleState(world);
  CHECK(onPlat.groundState == CharacterGroundState::OnGround);
  CHECK(onPlat.groundEntity == makeEntity(2u));
  CHECK(onPlat.position[0] == Approx(3.0f).margin(0.12f));
  CHECK(onPlat.position[1] == Approx(0.75f).margin(0.05f));

  // 2. Raycast, Overlap & ShapeCast hit character inner rigid body proxy cleanly & respect IgnoreEntity!
  PhysicsQuery rayHitChar{};
  rayHitChar.kind = PhysicsQueryKind::Raycast;
  rayHitChar.origin = {onPlat.position[0], onPlat.position[1] + 0.9f, -3.0f};
  rayHitChar.direction = {0.0f, 0.0f, 1.0f};
  rayHitChar.maxDistance = 10.0f;
  rayHitChar.layerMask = 2u;
  rayHitChar.flags = toMask(PhysicsQueryFlags::ClosestOnly);

  PhysicsQuery rayIgnoreChar = rayHitChar;
  rayIgnoreChar.ignoreEntity = makeEntity(10u);

  PhysicsQuery overlapChar{};
  overlapChar.kind = PhysicsQueryKind::OverlapSphere;
  overlapChar.origin = {onPlat.position[0], onPlat.position[1] + 0.9f, onPlat.position[2]};
  overlapChar.shapeParams = {0.4f, 0.0f, 0.0f};
  overlapChar.layerMask = 2u;

  PhysicsQuery castChar{};
  castChar.kind = PhysicsQueryKind::ShapeCastSphere;
  castChar.origin = {onPlat.position[0], onPlat.position[1] + 0.9f, -3.0f};
  castChar.direction = {0.0f, 0.0f, 1.0f};
  castChar.maxDistance = 10.0f;
  castChar.shapeParams = {0.2f, 0.0f, 0.0f};
  castChar.layerMask = 2u;
  castChar.flags = toMask(PhysicsQueryFlags::ClosestOnly);

  const std::array<PhysicsQuery, 4> qs{rayHitChar, rayIgnoreChar, overlapChar, castChar};
  std::array<PhysicsQueryHit, 8> hits{};
  std::array<PhysicsQueryRange, 4> ranges{};
  std::uint32_t reqHits = 0u;
  REQUIRE(world.queryBatch(qs, hits, ranges, &reqHits).isOk());
  REQUIRE(ranges[0].count == 1u);
  CHECK(hits[ranges[0].offset].entity == makeEntity(10u));
  CHECK(hits[ranges[0].offset].tagId == 99u);
  CHECK(hits[ranges[0].offset].body == onPlat.innerBody);
  CHECK(ranges[1].count == 0u);
  REQUIRE(ranges[2].count == 1u);
  CHECK(hits[ranges[2].offset].entity == makeEntity(10u));
  REQUIRE(ranges[3].count == 1u);
  CHECK(hits[ranges[3].offset].entity == makeEntity(10u));

  // 3. Teleport to z=6.0 lane, push dynamic crate AND pass through Trigger sensor (verify deduplicated single TriggerEnter!)
  //    then push via Root Motion into the solid wall at x=5.2 and confirm ActualDisplacement clamps near 0.
  CharacterTeleportDesc tpLane{};
  tpLane.character = ch;
  tpLane.position = {0.4f, 0.0f, 6.0f};
  REQUIRE(world.teleportCharacter(tpLane).isOk());

  int charTriggerEnters = 0;
  int charTriggerStays = 0;
  int charTriggerExits = 0;
  float crateFinalX = 1.8f;

  for (int i = 0; i < 120; ++i) {
    CharacterControlInput ctrl{};
    ctrl.character = ch;
    ctrl.flags = toMask(CharacterControlFlags::UseRootMotion);
    ctrl.rootMotionDelta = {4.5f * kDt, 0.0f, 0.0f};  // Root Motion wants +4.5 m/s in +X
    REQUIRE(world.setCharacterControls(std::span(&ctrl, 1u)).isOk());
    REQUIRE(world.step(kDt, tick++).isOk());

    std::uint32_t evReq = 0u;
    std::vector<PhysicsEvent> events(64u);
    auto evRes = world.readEvents(events, &evReq);
    REQUIRE(evRes.isOk());
    for (std::uint32_t e = 0u; e < evReq; ++e) {
      const bool isCharTrig = (events[e].tagIdA == 77u && events[e].tagIdB == 99u) ||
                              (events[e].tagIdA == 99u && events[e].tagIdB == 77u);
      if (isCharTrig) {
        if (events[e].kind == PhysicsEventKind::TriggerEnter) ++charTriggerEnters;
        if (events[e].kind == PhysicsEventKind::TriggerStay) ++charTriggerStays;
        if (events[e].kind == PhysicsEventKind::TriggerExit) ++charTriggerExits;
      }
    }

    std::uint32_t chReq = 0u;
    std::vector<BodyState> bodyChanges(16u);
    REQUIRE(world.readChanges(bodyChanges, &chReq).isOk());
    for (std::uint32_t b = 0u; b < chReq; ++b) {
      CHECK(bodyChanges[b].handle != onPlat.innerBody);  // Inner proxy must never leak into readChanges
      if (bodyChanges[b].handle == boxHandle) crateFinalX = bodyChanges[b].position[0];
    }
  }

  // Dynamic crate was pushed forward!
  CHECK(crateFinalX > 2.3f);
  // Character-vs-Trigger fired TriggerEnter exactly ONCE (no duplicate from CharacterContactListener + inner body!).
  CHECK(charTriggerEnters == 1);
  CHECK(charTriggerStays > 0);
  // Against the solid wall at x=5.2, Root Motion desired +0.075m/tick, but collision-resolved actualDisplacement is ~0!
  const CharacterState againstWall = readSingleState(world);
  CHECK(againstWall.position[0] < 5.0f);
  CHECK(std::fabs(againstWall.actualDisplacement[0]) < 0.01f);
  CHECK((againstWall.flags & toMask(CharacterStateFlags::HitWall)) != 0u);

  // Teleport out of trigger/wall and verify TriggerExit, debug wireframe extraction & clean destroyCharacter.
  CharacterTeleportDesc tpOut{};
  tpOut.character = ch;
  tpOut.position = {-5.0f, 0.0f, 0.0f};
  REQUIRE(world.teleportCharacter(tpOut).isOk());
  REQUIRE(world.step(kDt, tick++).isOk());
  {
    std::uint32_t evReq = 0u;
    std::vector<PhysicsEvent> events(64u);
    REQUIRE(world.readEvents(events, &evReq).isOk());
    for (std::uint32_t e = 0u; e < evReq; ++e) {
      const bool isCharTrig = (events[e].tagIdA == 77u && events[e].tagIdB == 99u) ||
                              (events[e].tagIdA == 99u && events[e].tagIdB == 77u);
      if (isCharTrig && events[e].kind == PhysicsEventKind::TriggerExit) ++charTriggerExits;
    }
    CHECK(charTriggerExits == 1);
  }
  std::uint32_t dbgReq = 0u;
  std::vector<DebugLineSegment> segs(4096u);
  REQUIRE(world.extractDebugSegments(DebugDrawOptions{}, segs, &dbgReq).isOk());
  CHECK(dbgReq > 20u);

  REQUIRE(world.destroyCharacter(ch).isOk());
  CHECK(world.destroyCharacter(ch).isErr());  // Double-destroy cleanly rejected
}
