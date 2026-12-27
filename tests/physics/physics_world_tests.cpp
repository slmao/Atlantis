#include <atlantis/physics/physics_world.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cmath>
#include <cstdint>
#include <limits>
#include <vector>

namespace {

using namespace atlantis::physics;

[[nodiscard]] EntityRef makeEntity(std::uint8_t tag, std::uint64_t gen = 1u) {
  EntityRef ref{};
  ref.guid.bytes[0] = 0x34u;
  ref.guid.bytes[15] = tag;
  ref.generation = gen;
  return ref;
}

[[nodiscard]] PhysicsCommand makeStaticBox(const std::array<float, 3>& pos,
                                           const std::array<float, 3>& halfExtents,
                                           EntityRef entity) {
  PhysicsCommand cmd{};
  cmd.kind = PhysicsCommandKind::CreateBoxBody;
  cmd.motionType = MotionType::Static;
  cmd.position = pos;
  cmd.halfExtents = halfExtents;
  cmd.entity = entity;
  return cmd;
}

[[nodiscard]] PhysicsCommand makeDynamicBox(const std::array<float, 3>& pos,
                                            const std::array<float, 3>& halfExtents,
                                            float mass,
                                            EntityRef entity) {
  PhysicsCommand cmd{};
  cmd.kind = PhysicsCommandKind::CreateBoxBody;
  cmd.motionType = MotionType::Dynamic;
  cmd.position = pos;
  cmd.halfExtents = halfExtents;
  cmd.mass = mass;
  cmd.entity = entity;
  return cmd;
}

}  // namespace

TEST_CASE("T1: 1m box drops from y=5m onto y=0 floor and rests at y=0.50 +/- 0.02m", "[physics][T1]") {
  REQUIRE(isPhysicsBackendAvailable());

  PhysicsWorldConfig cfg{};
  auto created = PhysicsWorld::create(cfg);
  REQUIRE(created.isOk());
  auto& world = *created.value();

  // Floor top face at y = 0.0 (center y = -0.5, half-height = 0.5).
  std::array<PhysicsCommand, 2> cmds = {
      makeStaticBox({0.0f, -0.5f, 0.0f}, {20.0f, 0.5f, 20.0f}, makeEntity(1u)),
      makeDynamicBox({0.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(2u)),
  };
  std::array<BodyHandle, 2> handles{};
  auto applied = world.applyCommands(cmds, handles);
  REQUIRE(applied.isOk());
  REQUIRE(handles[0].isValid());
  REQUIRE(handles[1].isValid());
  REQUIRE(handles[0].worldId == world.worldId());
  REQUIRE(handles[1].worldId == world.worldId());

  constexpr float kDt = 1.0f / 60.0f;
  BodyState lastCube{};
  bool sawCube = false;
  bool sawJustSlept = false;
  std::vector<BodyState> buf(8);

  for (std::uint64_t tick = 1u; tick <= 600u; ++tick) {
    auto stepRes = world.step(kDt, tick);
    REQUIRE(stepRes.isOk());
    std::uint32_t required = 0u;
    auto readRes = world.readChanges(buf, &required);
    REQUIRE(readRes.isOk());
    REQUIRE(readRes.value() == required);
    for (std::uint32_t i = 0u; i < readRes.value(); ++i) {
      if (buf[i].handle == handles[1]) {
        lastCube = buf[i];
        sawCube = true;
        if ((buf[i].flags & toMask(BodyStateFlags::JustSlept)) != 0u) sawJustSlept = true;
      }
    }
  }

  REQUIRE(sawCube);
  REQUIRE(sawJustSlept);
  CHECK(lastCube.entity == makeEntity(2u));
  CHECK(lastCube.position[1] == Catch::Approx(0.50f).margin(0.02f));
  CHECK(std::fabs(lastCube.linearVelocity[0]) < 0.05f);
  CHECK(std::fabs(lastCube.linearVelocity[1]) < 0.05f);
  CHECK(std::fabs(lastCube.linearVelocity[2]) < 0.05f);
  CHECK((lastCube.flags & toMask(BodyStateFlags::IsSleeping)) != 0u);
}

TEST_CASE("T1: 2kg zero-gravity zero-damping body receives 4 N*s impulse -> 2.0 m/s", "[physics][T1]") {
  REQUIRE(isPhysicsBackendAvailable());

  PhysicsWorldConfig cfg{};
  cfg.gravity = {0.0f, 0.0f, 0.0f};
  auto created = PhysicsWorld::create(cfg);
  REQUIRE(created.isOk());
  auto& world = *created.value();

  PhysicsCommand boxCmd = makeDynamicBox({0.0f, 0.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 2.0f, makeEntity(10u));
  boxCmd.linearDamping = 0.0f;
  boxCmd.angularDamping = 0.0f;
  boxCmd.allowSleep = false;

  std::array<BodyHandle, 1> handles{};
  REQUIRE(world.applyCommands(std::span<const PhysicsCommand>(&boxCmd, 1u), handles).isOk());

  PhysicsCommand impulseCmd{};
  impulseCmd.kind = PhysicsCommandKind::AddImpulse;
  impulseCmd.handle = handles[0];
  impulseCmd.impulse = {4.0f, 0.0f, 0.0f};
  REQUIRE(world.applyCommands(std::span<const PhysicsCommand>(&impulseCmd, 1u)).isOk());

  constexpr float kDt = 1.0f / 60.0f;
  REQUIRE(world.step(kDt, 1u).isOk());

  std::array<BodyState, 4> states{};
  auto readRes = world.readChanges(states);
  REQUIRE(readRes.isOk());
  REQUIRE(readRes.value() == 1u);
  CHECK(states[0].linearVelocity[0] == Catch::Approx(2.0f).margin(1e-4f));
  CHECK(states[0].linearVelocity[1] == Catch::Approx(0.0f).margin(1e-4f));
  CHECK(states[0].linearVelocity[2] == Catch::Approx(0.0f).margin(1e-4f));
  CHECK(states[0].position[0] == Catch::Approx(2.0f * kDt).margin(1e-4f));
}

TEST_CASE("T2: Dual interleaved worlds, 100 create/destroy cycles, atomic failures, buffer reread", "[physics][T2]") {
  REQUIRE(isPhysicsBackendAvailable());

  // 100 consecutive create/destroy cycles verify clean ref-counted Factory/type teardown & re-init.
  for (int iter = 0; iter < 100; ++iter) {
    PhysicsWorldConfig smallCfg{};
    smallCfg.maxBodies = 8u;
    smallCfg.maxBodyPairs = 64u;
    smallCfg.maxContactConstraints = 64u;
    smallCfg.tempAllocatorBytes = 256u * 1024u;
    auto w = PhysicsWorld::create(smallCfg);
    REQUIRE(w.isOk());
    PhysicsCommand c = makeDynamicBox({0.0f, 2.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(1u));
    REQUIRE(w.value()->applyCommands(std::span<const PhysicsCommand>(&c, 1u)).isOk());
    REQUIRE(w.value()->step(1.0f / 60.0f, 1u).isOk());
  }

  // Dual interleaved worlds with strict handle cross-world isolation.
  PhysicsWorldConfig cfgA{};
  cfgA.maxBodies = 4u;
  cfgA.maxBodyPairs = 64u;
  cfgA.maxContactConstraints = 64u;
  cfgA.tempAllocatorBytes = 1024u * 1024u;
  PhysicsWorldConfig cfgB = cfgA;
  cfgB.gravity = {0.0f, -20.0f, 0.0f};

  auto resA = PhysicsWorld::create(cfgA);
  auto resB = PhysicsWorld::create(cfgB);
  REQUIRE(resA.isOk());
  REQUIRE(resB.isOk());
  auto& worldA = *resA.value();
  auto& worldB = *resB.value();
  REQUIRE(worldA.worldId() != worldB.worldId());

  PhysicsCommand dynA = makeDynamicBox({0.0f, 10.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(1u));
  PhysicsCommand dynB = makeDynamicBox({0.0f, 10.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(2u));
  BodyHandle handleA{};
  BodyHandle handleB{};
  REQUIRE(worldA.applyCommands(std::span<const PhysicsCommand>(&dynA, 1u), std::span<BodyHandle>(&handleA, 1u)).isOk());
  REQUIRE(worldB.applyCommands(std::span<const PhysicsCommand>(&dynB, 1u), std::span<BodyHandle>(&handleB, 1u)).isOk());

  // Cross-world handle must be rejected without polluting worldA.
  PhysicsCommand badCrossWorld{};
  badCrossWorld.kind = PhysicsCommandKind::DestroyBody;
  badCrossWorld.handle = handleB;
  std::uint32_t failedIdx = 99u;
  auto crossErr = worldA.applyCommands(std::span<const PhysicsCommand>(&badCrossWorld, 1u), {}, &failedIdx);
  REQUIRE(crossErr.isErr());
  CHECK(crossErr.error().code == PhysicsErrorCode::NotFound);
  CHECK(failedIdx == 0u);
  CHECK(worldA.stats().liveBodies == 1u);

  // Atomic batch failure: valid command 0 + NaN command 1 -> zero partial mutation.
  PhysicsCommand badNaN = makeDynamicBox({std::numeric_limits<float>::quiet_NaN(), 0.0f, 0.0f},
                                         {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(3u));
  std::array<PhysicsCommand, 2> mixedBatch = {
      makeDynamicBox({1.0f, 2.0f, 3.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(4u)),
      badNaN,
  };
  auto nanErr = worldA.applyCommands(mixedBatch, {}, &failedIdx);
  REQUIRE(nanErr.isErr());
  CHECK(nanErr.error().code == PhysicsErrorCode::InvalidArgument);
  CHECK(failedIdx == 1u);
  CHECK(worldA.stats().liveBodies == 1u);

  // Non-unit scale rejected in P0.
  PhysicsCommand badScale = makeDynamicBox({0.0f, 2.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(5u));
  badScale.scale = {2.0f, 1.0f, 1.0f};
  auto scaleErr = worldA.applyCommands(std::span<const PhysicsCommand>(&badScale, 1u), {}, &failedIdx);
  REQUIRE(scaleErr.isErr());
  CHECK(scaleErr.error().code == PhysicsErrorCode::InvalidArgument);

  // Capacity exhaustion rejected atomically with exact index.
  std::array<PhysicsCommand, 4> overCap = {
      makeDynamicBox({1.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(6u)),
      makeDynamicBox({3.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(7u)),
      makeDynamicBox({5.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(8u)),
      makeDynamicBox({7.0f, 5.0f, 0.0f}, {0.5f, 0.5f, 0.5f}, 1.0f, makeEntity(9u)),
  };
  auto capErr = worldA.applyCommands(overCap, {}, &failedIdx);
  REQUIRE(capErr.isErr());
  CHECK(capErr.error().code == PhysicsErrorCode::CapacityExceeded);
  CHECK(failedIdx == 3u);
  CHECK(worldA.stats().liveBodies == 1u);

  // Step both worlds independently and verify different gravities produce different velocities.
  REQUIRE(worldA.step(1.0f / 60.0f, 1u).isOk());
  REQUIRE(worldB.step(1.0f / 60.0f, 1u).isOk());

  // Duplicate tick must be refused.
  auto dupTick = worldA.step(1.0f / 60.0f, 1u);
  REQUIRE(dupTick.isErr());
  CHECK(dupTick.error().code == PhysicsErrorCode::Refused);

  // Buffer-too-small readChanges reports required without re-simulating; subsequent reread succeeds identically.
  std::uint32_t required = 0u;
  auto smallRead = worldA.readChanges({}, &required);
  REQUIRE(smallRead.isErr());
  CHECK(smallRead.error().code == PhysicsErrorCode::BufferTooSmall);
  CHECK(required == 1u);
  CHECK(worldA.stats().stepCount == 1u);

  BodyState stA{};
  BodyState stB{};
  REQUIRE(worldA.readChanges(std::span<BodyState>(&stA, 1u), &required).isOk());
  REQUIRE(worldB.readChanges(std::span<BodyState>(&stB, 1u), &required).isOk());
  CHECK(stB.linearVelocity[1] < stA.linearVelocity[1] - 0.1f);

  // Destroy handleA, then duplicate destroy must fail with NotFound.
  PhysicsCommand destroyA{};
  destroyA.kind = PhysicsCommandKind::DestroyBody;
  destroyA.handle = handleA;
  REQUIRE(worldA.applyCommands(std::span<const PhysicsCommand>(&destroyA, 1u)).isOk());
  CHECK(worldA.stats().liveBodies == 0u);
  auto dupDestroy = worldA.applyCommands(std::span<const PhysicsCommand>(&destroyA, 1u), {}, &failedIdx);
  REQUIRE(dupDestroy.isErr());
  CHECK(dupDestroy.error().code == PhysicsErrorCode::NotFound);
  CHECK(failedIdx == 0u);

  // Teleport with clearVelocity resets velocity cleanly.
  PhysicsCommand tp{};
  tp.kind = PhysicsCommandKind::Teleport;
  tp.handle = handleB;
  tp.position = {3.0f, 4.0f, 5.0f};
  tp.clearVelocity = true;
  REQUIRE(worldB.applyCommands(std::span<const PhysicsCommand>(&tp, 1u)).isOk());
  REQUIRE(worldB.step(1.0f / 60.0f, 2u).isOk());
  REQUIRE(worldB.readChanges(std::span<BodyState>(&stB, 1u)).isOk());
  CHECK(stB.position[0] == Catch::Approx(3.0f).margin(1e-3f));
  CHECK(stB.position[2] == Catch::Approx(5.0f).margin(1e-3f));
  CHECK((stB.flags & toMask(BodyStateFlags::Teleported)) != 0u);
}
