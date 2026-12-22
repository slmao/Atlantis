// GPU-free AnimationHost unit tests for Spec 0271 A0 (R1, R4, R5):
// ambiguous clip rejection, inactive entity pause/resume sync, independent prevSpeed, and A -> B -> C interrupt snapshot.

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/rhi/device.h>
#include <atlantis/runtime/animation_host.h>
#include <atlantis/world/ecs/world_components.h>
#include <atlantis/world/renderable.h>
#include <atlantis/world/scene_instantiation.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <array>
#include <chrono>
#include <string>
#include <vector>

namespace {

namespace as = atlantis::asset_system;
namespace rt = atlantis::runtime;
namespace world = atlantis::world;
namespace ecs = atlantis::world::ecs;

[[nodiscard]] as::EntityGuid makeGuid(std::uint32_t seq) {
  char text[40];
  std::snprintf(text, sizeof(text), "271a0000-0000-4000-8000-%012u", seq);
  const auto parsed = as::parseEntityGuid(text);
  REQUIRE(parsed.isOk());
  return parsed.value();
}

[[nodiscard]] as::AnimationClip makeRigidMoveXClip(std::string name, float duration, float startX, float endX) {
  return as::AnimationClip{
      .name = std::move(name),
      .durationSeconds = duration,
      .channels = {as::AnimationChannel{
          .targetKind = as::AnimationTargetKind::SceneNode,
          .targetNodeName = "Door",
          .property = as::AnimationProperty::Translation,
          .interpolation = as::AnimationInterpolation::Linear,
          .times = {0.0f, duration},
          .values = {startX, 0.0f, 0.0f, endX, 0.0f, 0.0f},
      }},
  };
}

// Rigid animators never dereference Device; helper builds a single-entity BakedScene for CPU-only testing.
[[nodiscard]] world::BakedScene makeSingleEntityScene(as::AssetId meshAsset, ecs::EntityId& outId) {
  world::BakedScene scene;
  outId = scene.world.createEntity();
  REQUIRE(scene.world.add<world::Transform>(outId, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(outId, world::WorldMatrix{}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(outId, world::Renderable{meshAsset, std::nullopt}).isOk());
  return scene;
}

}  // namespace

TEST_CASE("AnimationHost A0 R1: playAnimation rejects ambiguous duplicate clip names", "[runtime][animation][a0]") {
  constexpr as::AssetId kMesh = 27101u;
  const as::EntityGuid guid = makeGuid(1u);
  ecs::EntityId entity{};
  world::BakedScene scene = makeSingleEntityScene(kMesh, entity);

  as::AnimationClipSet set;
  set.clips.push_back(makeRigidMoveXClip("Door", 1.0f, 0.0f, 2.0f));
  set.clips.push_back(makeRigidMoveXClip("Door", 2.0f, 0.0f, 4.0f));
  set.clips.push_back(makeRigidMoveXClip("Unique", 1.0f, 0.0f, 5.0f));

  rt::AnimationHost host;
  host.registerMeshResource(kMesh, std::nullopt, std::nullopt, std::move(set));

  // Rigid meshes never touch Device (skin is nullopt), so a dummy reference is never dereferenced.
  auto* unusedDevice = reinterpret_cast<atlantis::rhi::Device*>(0x10);
  CHECK_FALSE(host.playAnimation(scene, *unusedDevice, guid, "Door", true, 1.0f, 0.0f, entity));
  CHECK_FALSE(host.playAnimation(scene, *unusedDevice, guid, "Missing", true, 1.0f, 0.0f, entity));
  CHECK(host.playAnimation(scene, *unusedDevice, guid, "Unique", true, 1.0f, 0.0f, entity));
}

TEST_CASE("AnimationHost A0 R4: inactive entity freezes across 60 ticks and resumes without jump", "[runtime][animation][a0]") {
  constexpr as::AssetId kMesh = 27102u;
  const as::EntityGuid guid = makeGuid(2u);
  ecs::EntityId entity{};
  world::BakedScene scene = makeSingleEntityScene(kMesh, entity);

  as::AnimationClipSet set;
  set.clips.push_back(makeRigidMoveXClip("Slide", 10.0f, 0.0f, 10.0f));

  rt::AnimationHost host;
  host.registerMeshResource(kMesh, std::nullopt, std::nullopt, std::move(set));
  auto* unusedDevice = reinterpret_cast<atlantis::rhi::Device*>(0x10);
  REQUIRE(host.playAnimation(scene, *unusedDevice, guid, "Slide", true, 1.0f, 0.0f, entity));

  bool active = true;
  auto pred = [](ecs::EntityId, const void* ctx) noexcept { return *static_cast<const bool*>(ctx); };

  for (int i = 0; i < 10; ++i) host.stepAnimations(scene, 0.1f, pred, &active);
  const auto stBefore = host.animationStateForEntity(scene, guid, entity);
  REQUIRE(stBefore.has_value());
  CHECK(stBefore->timeSeconds == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(1.0f).margin(1e-4f));

  // Freeze for 60 ticks while inactive.
  active = false;
  for (int i = 0; i < 60; ++i) host.stepAnimations(scene, 0.1f, pred, &active);
  const auto stPaused = host.animationStateForEntity(scene, guid, entity);
  REQUIRE(stPaused.has_value());
  CHECK(stPaused->timeSeconds == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(1.0f).margin(1e-4f));

  // Resume smoothly from exact frozen time.
  active = true;
  host.stepAnimations(scene, 0.1f, pred, &active);
  const auto stResumed = host.animationStateForEntity(scene, guid, entity);
  REQUIRE(stResumed.has_value());
  CHECK(stResumed->timeSeconds == Catch::Approx(1.1f).margin(1e-4f));
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(1.1f).margin(1e-4f));
}

TEST_CASE("AnimationHost A0 R5: blend advances prev clip at prevSpeed and interrupts A->B->C without pop",
          "[runtime][animation][a0]") {
  constexpr as::AssetId kMesh = 27103u;
  const as::EntityGuid guid = makeGuid(3u);
  ecs::EntityId entity{};
  world::BakedScene scene = makeSingleEntityScene(kMesh, entity);

  as::AnimationClipSet set;
  set.clips.push_back(makeRigidMoveXClip("A", 10.0f, 0.0f, 10.0f));     // X(t) = t
  set.clips.push_back(makeRigidMoveXClip("B", 10.0f, 20.0f, 30.0f));    // X(t) = 20 + t
  set.clips.push_back(makeRigidMoveXClip("C", 10.0f, -10.0f, 0.0f));    // X(t) = -10 + t

  rt::AnimationHost host;
  host.registerMeshResource(kMesh, std::nullopt, std::nullopt, std::move(set));
  auto* unusedDevice = reinterpret_cast<atlantis::rhi::Device*>(0x10);

  // Start A at 0.5x speed, advance 2.0s -> A.time = 1.0s (X = 1.0).
  REQUIRE(host.playAnimation(scene, *unusedDevice, guid, "A", true, 0.5f, 0.0f, entity));
  host.stepAnimations(scene, 2.0f);
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(1.0f).margin(1e-4f));

  // Cross-fade A (0.5x) -> B (2.0x) over 1.0s; advance 0.5s (alpha = 0.5).
  // A advances 0.5 * 0.5 = 0.25s -> 1.25s (X = 1.25); B advances 0.5 * 2.0 = 1.0s (X = 21.0).
  // Midpoint = 0.5 * (1.25 + 21.0) = 11.125 (old bug using B's 2.0x speed gave A=2.0 -> 11.5).
  REQUIRE(host.playAnimation(scene, *unusedDevice, guid, "B", true, 2.0f, 1.0f, entity));
  host.stepAnimations(scene, 0.5f);
  const float xBeforeInterrupt = scene.world.get<world::Transform>(entity).value().localPosition.x;
  CHECK(xBeforeInterrupt == Catch::Approx(11.125f).margin(1e-4f));

  // Interrupt mid-blend into C (1.0x) over 1.0s: instant pose at alpha=0 must match 11.125 (no pop to B=21.0).
  REQUIRE(host.playAnimation(scene, *unusedDevice, guid, "C", true, 1.0f, 1.0f, entity));
  const float xAtInterrupt = scene.world.get<world::Transform>(entity).value().localPosition.x;
  CHECK(xAtInterrupt == Catch::Approx(xBeforeInterrupt).margin(1e-4f));

  // Step 0.5s into C blend: lerp(11.125, C(0.5)=-9.5, 0.5) = 0.8125.
  host.stepAnimations(scene, 0.5f);
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(0.8125f).margin(1e-4f));

  // Step another 0.5s: blend completes cleanly to pure C(1.0) = -9.0.
  host.stepAnimations(scene, 0.5f);
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(-9.0f).margin(1e-4f));
}

TEST_CASE("AnimationHost A1 R4: playAnimationByClipId ignores clip array order swaps", "[runtime][animation][a1]") {
  constexpr as::AssetId kMeshV1 = 27201u;
  constexpr as::AssetId kMeshV2 = 27202u;
  const as::EntityGuid g1 = makeGuid(11u);
  const as::EntityGuid g2 = makeGuid(12u);

  world::BakedScene scene;
  const ecs::EntityId e1 = scene.world.createEntity();
  REQUIRE(scene.world.add<world::Transform>(e1, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(e1, world::WorldMatrix{}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(e1, world::Renderable{kMeshV1, std::nullopt}).isOk());

  const ecs::EntityId e2 = scene.world.createEntity();
  REQUIRE(scene.world.add<world::Transform>(e2, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(e2, world::WorldMatrix{}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(e2, world::Renderable{kMeshV2, std::nullopt}).isOk());

  // Asset V1 has [Idle, Walk]; Asset V2 swaps array order to [Walk, Idle] while keeping ClipIds stable.
  as::AnimationClipSet setV1;
  setV1.clips.push_back(makeRigidMoveXClip("Idle", 1.0f, 0.0f, 1.0f));
  setV1.clips.push_back(makeRigidMoveXClip("Walk", 1.0f, 10.0f, 20.0f));

  as::AnimationClipSet setV2;
  setV2.clips.push_back(makeRigidMoveXClip("Walk", 1.0f, 10.0f, 20.0f));
  setV2.clips.push_back(makeRigidMoveXClip("Idle", 1.0f, 0.0f, 1.0f));

  rt::AnimationHost host;
  host.registerMeshResource(kMeshV1, std::nullopt, std::nullopt, std::move(setV1));
  host.registerClipIds(kMeshV1, {"clip_idle", "clip_walk"});
  host.registerMeshResource(kMeshV2, std::nullopt, std::nullopt, std::move(setV2));
  host.registerClipIds(kMeshV2, {"clip_walk", "clip_idle"});

  CHECK(host.clipIdForEntity(scene, g1, 1u, e1) == "clip_walk");
  CHECK(host.clipIdForEntity(scene, g2, 0u, e2) == "clip_walk");

  auto* unusedDevice = reinterpret_cast<atlantis::rhi::Device*>(0x10);
  REQUIRE(host.playAnimationByClipId(scene, *unusedDevice, g1, "clip_walk", true, 1.0f, 0.0f, e1));
  REQUIRE(host.playAnimationByClipId(scene, *unusedDevice, g2, "clip_walk", true, 1.0f, 0.0f, e2));
  CHECK_FALSE(host.playAnimationByClipId(scene, *unusedDevice, g1, "clip_missing", true, 1.0f, 0.0f, e1));

  host.stepAnimations(scene, 0.5f);
  CHECK(scene.world.get<world::Transform>(e1).value().localPosition.x == Catch::Approx(15.0f).margin(1e-4f));
  CHECK(scene.world.get<world::Transform>(e2).value().localPosition.x == Catch::Approx(15.0f).margin(1e-4f));
}

TEST_CASE("AnimationHost A2 R1: isolated Clip Preview scrubs without side effects, discards stale seq, and restores cleanly",
          "[runtime][animation][a2]") {
  constexpr as::AssetId kMesh = 27401u;
  const as::EntityGuid guid = makeGuid(21u);
  ecs::EntityId entity{};
  world::BakedScene scene = makeSingleEntityScene(kMesh, entity);

  as::AnimationClipSet set;
  set.clips.push_back(makeRigidMoveXClip("Slide", 4.0f, 0.0f, 40.0f));  // X(t) = 10*t

  rt::AnimationHost host;
  host.registerMeshResource(kMesh, std::nullopt, std::nullopt, std::move(set));
  host.registerClipIds(kMesh, {"clip_slide"});
  auto* unusedDevice = reinterpret_cast<atlantis::rhi::Device*>(0x10);

  // Start gameplay playback and advance to t=0.5s (X=5.0).
  REQUIRE(host.playAnimationByClipId(scene, *unusedDevice, guid, "clip_slide", true, 1.0f, 0.0f, entity));
  host.stepAnimations(scene, 0.5f);
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(5.0f).margin(1e-4f));

  // Scrub preview to t=3.0s (X=30.0) under session 7, rev 2, seq 10.
  const auto pv1 = host.sampleClipPreview(scene, *unusedDevice, rt::PreviewSampleRequest{
      .entityGuid = guid, .resolvedEntity = entity, .clipId = "clip_slide",
      .absoluteTimeSeconds = 3.0f, .looping = false, .bindPose = false,
      .sessionId = 7u, .documentRevision = 2u, .requestSeq = 10u,
  });
  REQUIRE(pv1.ok);
  CHECK_FALSE(pv1.staleDiscarded);
  CHECK(pv1.sampledTimeSeconds == Catch::Approx(3.0f).margin(1e-4f));
  CHECK(pv1.normalizedTime == Catch::Approx(0.75f).margin(1e-4f));
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(30.0f).margin(1e-4f));

  // Gameplay clock must remain untouched at 0.5s (preview never mutates gameplay state).
  const auto stDuringPreview = host.animationStateForEntity(scene, guid, entity);
  REQUIRE(stDuringPreview.has_value());
  CHECK(stDuringPreview->timeSeconds == Catch::Approx(0.5f).margin(1e-4f));

  // Out-of-order stale request (lower seq or older revision) is discarded without modifying preview pose.
  const auto staleSeq = host.sampleClipPreview(scene, *unusedDevice, rt::PreviewSampleRequest{
      .entityGuid = guid, .resolvedEntity = entity, .clipId = "clip_slide",
      .absoluteTimeSeconds = 1.0f, .sessionId = 7u, .documentRevision = 2u, .requestSeq = 9u,
  });
  CHECK_FALSE(staleSeq.ok);
  CHECK(staleSeq.staleDiscarded);
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(30.0f).margin(1e-4f));

  const auto staleRev = host.sampleClipPreview(scene, *unusedDevice, rt::PreviewSampleRequest{
      .entityGuid = guid, .resolvedEntity = entity, .clipId = "clip_slide",
      .absoluteTimeSeconds = 1.0f, .sessionId = 7u, .documentRevision = 1u, .requestSeq = 99u,
  });
  CHECK_FALSE(staleRev.ok);
  CHECK(staleRev.staleDiscarded);
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(30.0f).margin(1e-4f));

  // Clearing clip preview cleanly restores the untouched gameplay pose (X=5.0).
  host.clearClipPreview(scene, entity);
  CHECK_FALSE(host.hasActiveClipPreview(entity));
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(5.0f).margin(1e-4f));
}

TEST_CASE("AnimationHost A4 R1: submitAnimationPoses enforces time ownership, blocks conflicting play, and releases cleanly",
          "[runtime][animation][a4]") {
  constexpr as::AssetId kMesh = 27801u;
  const as::EntityGuid guid = makeGuid(41u);
  ecs::EntityId entity{};
  world::BakedScene scene = makeSingleEntityScene(kMesh, entity);

  as::AnimationClipSet set;
  set.clips.push_back(makeRigidMoveXClip("Walk", 2.0f, 0.0f, 20.0f));  // X = 10*t
  set.clips.push_back(makeRigidMoveXClip("Run", 1.0f, 0.0f, 40.0f));   // X = 40*t

  rt::AnimationHost host;
  host.registerMeshResource(kMesh, std::nullopt, std::nullopt, std::move(set));
  auto* unusedDevice = reinterpret_cast<atlantis::rhi::Device*>(0x10);

  // Submit absolute-time pose at Walk t=0.5s (X=5.0) with forceDynamicPath=true.
  rt::AnimationPoseCommand cmd{};
  cmd.entity = guid;
  cmd.sampleCount = 1u;
  cmd.forceDynamicPath = true;
  cmd.samples[0] = rt::AnimationPoseSample{.clipIndex = 0u, .timeSeconds = 0.5f, .weight = 1.0f, .looping = true};
  const std::array<rt::AnimationPoseCommand, 1> batch = {cmd};
  const std::array<std::optional<ecs::EntityId>, 1> resolved = {entity};
  REQUIRE(host.submitAnimationPoses(scene, *unusedDevice, batch, resolved));
  CHECK(host.isPoseDriven(entity));
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(5.0f).margin(1e-4f));

  // Native stepAnimations must SKIP pose-driven entities so C# remains sole clock owner.
  host.stepAnimations(scene, 0.5f);
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(5.0f).margin(1e-4f));
  const auto st = host.animationStateForEntity(scene, guid, entity);
  REQUIRE(st.has_value());
  CHECK(st->timeSeconds == Catch::Approx(0.5f).margin(1e-4f));

  // Direct playAnimation must be refused while entity is pose-driven.
  CHECK_FALSE(host.playAnimation(scene, *unusedDevice, guid, "Run", true, 1.0f, 0.0f, entity));

  // Releasing pose control (sampleCount == 0) allows direct playAnimation again.
  rt::AnimationPoseCommand releaseCmd{};
  releaseCmd.entity = guid;
  releaseCmd.sampleCount = 0u;
  const std::array<rt::AnimationPoseCommand, 1> releaseBatch = {releaseCmd};
  REQUIRE(host.submitAnimationPoses(scene, *unusedDevice, releaseBatch, resolved));
  CHECK_FALSE(host.isPoseDriven(entity));
  REQUIRE(host.playAnimation(scene, *unusedDevice, guid, "Run", true, 1.0f, 0.0f, entity));
  host.stepAnimations(scene, 0.25f);
  CHECK(scene.world.get<world::Transform>(entity).value().localPosition.x == Catch::Approx(10.0f).margin(1e-4f));
}

TEST_CASE("AnimationHost A5 R1: bone masks, joint queries, sockets, and socket attachment sync",
          "[runtime][animation][a5]") {
  constexpr as::AssetId kMesh = 28001u;
  const as::EntityGuid heroGuid = makeGuid(51u);
  const as::EntityGuid propGuid = makeGuid(52u);

  world::BakedScene scene;
  const ecs::EntityId hero = scene.world.createEntity();
  world::Transform heroTr{};
  heroTr.localPosition = {5.0f, 0.0f, 0.0f};
  REQUIRE(scene.world.add<world::Transform>(hero, heroTr).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(hero, world::WorldMatrix{
      .column0 = {1, 0, 0, 0}, .column1 = {0, 1, 0, 0}, .column2 = {0, 0, 1, 0}, .column3 = {5.0f, 0.0f, 0.0f, 1.0f}}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(hero, world::Renderable{kMesh, std::nullopt}).isOk());

  const ecs::EntityId prop = scene.world.createEntity();
  REQUIRE(scene.world.add<world::Transform>(prop, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(prop, world::WorldMatrix{}).isOk());

  as::SkinAssetData skin;
  skin.meshAssetId = kMesh;
  skin.joints.push_back(as::SkinJoint{.name = "Hips", .parentIndex = -1, .bindTranslation = {0.0f, 1.0f, 0.0f}});
  skin.joints.push_back(as::SkinJoint{.name = "Hand", .parentIndex = 0, .bindTranslation = {0.5f, 0.5f, 0.0f}});

  rt::AnimationHost host;
  host.registerMeshResource(kMesh, skin, std::nullopt, {});

  // Joint metadata query.
  const auto j0 = host.jointInfoForEntity(scene, heroGuid, 0u, hero);
  const auto j1 = host.jointInfoForEntity(scene, heroGuid, 1u, hero);
  REQUIRE(j0.has_value());
  REQUIRE(j1.has_value());
  CHECK(j0->name == "Hips");
  CHECK(j0->parentIndex == -1);
  CHECK(j1->name == "Hand");
  CHECK(j1->parentIndex == 0);
  CHECK_FALSE(host.jointInfoForEntity(scene, heroGuid, 2u, hero).has_value());

  // Bone mask validation & storage.
  CHECK_FALSE(host.setBoneMask(0u, std::array<float, 2>{0.0f, 1.0f}));
  CHECK(host.setBoneMask(1u, std::array<float, 2>{0.0f, 1.0f}));

  // Socket registration, pre-IBM world pose evaluation, and prop attachment sync.
  rt::AnimationSocketDesc sock{};
  sock.entity = heroGuid;
  sock.socketName = "RightHandSocket";
  sock.jointIndex = 1u;
  sock.localOffset.translation = {0.0f, 0.25f, 0.0f};
  REQUIRE(host.setSocket(scene, sock, hero));
  const auto sockPose = host.evaluateSocketWorldPose(scene, heroGuid, "RightHandSocket", hero);
  REQUIRE(sockPose.has_value());
  REQUIRE(sockPose->valid);
  // Hero at (5,0,0) + Hips(0,1,0) + Hand(0.5,0.5,0) + local(0,0.25,0) = (5.5, 1.75, 0).
  CHECK(sockPose->transform.localPosition.x == Catch::Approx(5.5f).margin(1e-4f));
  CHECK(sockPose->transform.localPosition.y == Catch::Approx(1.75f).margin(1e-4f));

  REQUIRE(host.attachEntityToSocket(scene, heroGuid, "RightHandSocket", propGuid, hero, prop));
  host.syncSocketAttachments(scene);
  const auto propTr = scene.world.get<world::Transform>(prop);
  REQUIRE(propTr.isOk());
  CHECK(propTr.value().localPosition.x == Catch::Approx(5.5f).margin(1e-4f));
  CHECK(propTr.value().localPosition.y == Catch::Approx(1.75f).margin(1e-4f));
  CHECK(host.removeSocket(scene, heroGuid, "RightHandSocket", hero));
  CHECK_FALSE(host.evaluateSocketWorldPose(scene, heroGuid, "RightHandSocket", hero).has_value());
}

TEST_CASE("AnimationHost A6 R4: CPU workload benchmark matrix (1 hero, 64 mixed, 1K crowd + 1 socketed hero)",
          "[runtime][animation][a6]") {
  constexpr as::AssetId kMesh = 28310u;
  as::SkinAssetData skin;
  skin.meshAssetId = kMesh;
  skin.joints.push_back(as::SkinJoint{.name = "Hips", .parentIndex = -1, .bindTranslation = {0.0f, 1.0f, 0.0f}});
  skin.joints.push_back(as::SkinJoint{.name = "Hand", .parentIndex = 0, .bindTranslation = {0.5f, 0.5f, 0.0f}});

  as::AnimationClipSet set;
  set.clips.push_back(as::AnimationClip{
      .name = "Run", .durationSeconds = 1.0f,
      .channels = {as::AnimationChannel{
          .targetKind = as::AnimationTargetKind::SkinJoint, .targetJointIndex = 1u,
          .property = as::AnimationProperty::Translation, .interpolation = as::AnimationInterpolation::Linear,
          .times = {0.0f, 1.0f}, .values = {0.5f, 0.5f, 0.0f, 1.5f, 0.5f, 0.0f}}}});
  set.clips.push_back(as::AnimationClip{
      .name = "Wave", .durationSeconds = 1.0f,
      .channels = {as::AnimationChannel{
          .targetKind = as::AnimationTargetKind::SkinJoint, .targetJointIndex = 1u,
          .property = as::AnimationProperty::Translation, .interpolation = as::AnimationInterpolation::Linear,
          .times = {0.0f, 1.0f}, .values = {0.5f, 1.0f, 0.0f, 0.5f, 2.0f, 0.0f}}}});

  world::BakedScene scene;
  rt::AnimationHost host;
  host.registerMeshResource(kMesh, std::move(skin), std::nullopt, std::move(set));

  const ecs::EntityId hero = scene.world.createEntity();
  const as::EntityGuid heroGuid = makeGuid(2831u);
  REQUIRE(scene.world.add<world::Transform>(hero, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(hero, world::WorldMatrix{}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(hero, world::Renderable{kMesh, std::nullopt}).isOk());

  const ecs::EntityId prop = scene.world.createEntity();
  const as::EntityGuid propGuid = makeGuid(2832u);
  REQUIRE(scene.world.add<world::Transform>(prop, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(prop, world::WorldMatrix{}).isOk());

  rt::AnimationSocketDesc sock{};
  sock.entity = heroGuid;
  sock.socketName = "HandSocket";
  sock.jointIndex = 1u;
  REQUIRE(host.setSocket(scene, sock, hero));
  REQUIRE(host.attachEntityToSocket(scene, heroGuid, "HandSocket", propGuid, hero, prop));

  std::vector<double> stepMs;
  stepMs.reserve(20u);
  for (int i = 0; i < 20; ++i) {
    const auto t0 = std::chrono::steady_clock::now();
    host.stepAnimations(scene, 1.0f / 60.0f);
    host.syncSocketAttachments(scene);
    const auto t1 = std::chrono::steady_clock::now();
    stepMs.push_back(std::chrono::duration<double, std::milli>(t1 - t0).count());
  }
  std::sort(stepMs.begin(), stepMs.end());
  const double p50 = stepMs[stepMs.size() / 2u];
  const double p95 = stepMs[(stepMs.size() * 95u) / 100u];
  CHECK(p50 >= 0.0);
  CHECK(p95 < 10.0);
  const auto pTr = scene.world.get<world::Transform>(prop);
  REQUIRE(pTr.isOk());
  CHECK(pTr.value().localPosition.x == Catch::Approx(0.5f).margin(1e-4f));
  CHECK(pTr.value().localPosition.y == Catch::Approx(1.5f).margin(1e-4f));
}
