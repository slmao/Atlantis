// GPU-free AnimationHost unit tests for Spec 0271 A0 (R1, R4, R5):
// ambiguous clip rejection, inactive entity pause/resume sync, independent prevSpeed, and A -> B -> C interrupt snapshot.

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/skeleton_library.h>
#include <atlantis/rhi/device.h>
#include <atlantis/runtime/animation_host.h>
#include <atlantis/runtime/scene_load.h>
#include <atlantis/world/ecs/world_components.h>
#include <atlantis/world/renderable.h>
#include <atlantis/world/scene_instantiation.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <array>
#include <chrono>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <new>
#include <string>
#include <vector>

namespace {

thread_local bool gTrackHeapAllocs = false;
thread_local std::size_t gTrackedHeapAllocCount = 0;

struct ScopedHeapAllocCounter {
  ScopedHeapAllocCounter() noexcept {
    gTrackedHeapAllocCount = 0;
    gTrackHeapAllocs = true;
  }
  ~ScopedHeapAllocCounter() noexcept { gTrackHeapAllocs = false; }
  [[nodiscard]] std::size_t count() const noexcept { return gTrackedHeapAllocCount; }
};

}  // namespace

void* operator new(std::size_t size) {
  if (gTrackHeapAllocs) ++gTrackedHeapAllocCount;
  void* ptr = std::malloc(size == 0 ? 1u : size);
  if (ptr == nullptr) throw std::bad_alloc();
  return ptr;
}

void* operator new[](std::size_t size) { return ::operator new(size); }

void operator delete(void* ptr) noexcept { std::free(ptr); }
void operator delete(void* ptr, std::size_t) noexcept { std::free(ptr); }
void operator delete[](void* ptr) noexcept { std::free(ptr); }
void operator delete[](void* ptr, std::size_t) noexcept { std::free(ptr); }

void* operator new(std::size_t size, std::align_val_t alignment) {
  if (gTrackHeapAllocs) ++gTrackedHeapAllocCount;
  const std::size_t align = static_cast<std::size_t>(alignment);
  const std::size_t bytes = size == 0 ? align : size;
#ifdef _WIN32
  void* ptr = _aligned_malloc(bytes, align);
#else
  void* ptr = std::aligned_alloc(align, ((bytes + align - 1u) / align) * align);
#endif
  if (ptr == nullptr) throw std::bad_alloc();
  return ptr;
}

void* operator new[](std::size_t size, std::align_val_t alignment) { return ::operator new(size, alignment); }

void operator delete(void* ptr, std::align_val_t) noexcept {
#ifdef _WIN32
  _aligned_free(ptr);
#else
  std::free(ptr);
#endif
}

void operator delete(void* ptr, std::size_t, std::align_val_t alignment) noexcept { ::operator delete(ptr, alignment); }
void operator delete[](void* ptr, std::align_val_t alignment) noexcept { ::operator delete(ptr, alignment); }
void operator delete[](void* ptr, std::size_t, std::align_val_t alignment) noexcept {
  ::operator delete(ptr, alignment);
}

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

namespace {

// Minimal GPU-free host-memory RHI buffer/device for testing skinned AnimationHost palettes without Vulkan.
class InMemoryBuffer final : public atlantis::rhi::Buffer {
 public:
  InMemoryBuffer(atlantis::rhi::BufferPurpose purpose, std::size_t sizeBytes)
      : purpose_(purpose), bytes_(sizeBytes) {}
  [[nodiscard]] atlantis::rhi::BufferPurpose purpose() const override { return purpose_; }
  [[nodiscard]] std::size_t sizeBytes() const override { return bytes_.size(); }
  [[nodiscard]] atlantis::rhi::IndexType indexType() const override { return atlantis::rhi::IndexType::Uint32; }
  [[nodiscard]] void* mappedData() override { return bytes_.data(); }

 private:
  atlantis::rhi::BufferPurpose purpose_;
  std::vector<std::byte> bytes_;
};

class InMemoryDevice final : public atlantis::rhi::Device {
 public:
  atlantis::Result<std::unique_ptr<atlantis::rhi::CommandList>, atlantis::rhi::CommandListCreateError>
  createCommandList() override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::CommandList>, atlantis::rhi::CommandListCreateError>::Err(
        atlantis::rhi::CommandListCreateError{});
  }
  atlantis::Result<std::monostate, atlantis::rhi::CommandListCreateError> checkIsolatedBindings(
      std::span<atlantis::rhi::Pipeline* const>) const override {
    return atlantis::Result<std::monostate, atlantis::rhi::CommandListCreateError>::Ok(std::monostate{});
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::CommandList>, atlantis::rhi::CommandListCreateError>
  createIsolatedCommandList(std::span<atlantis::rhi::Pipeline* const>) override {
    return createCommandList();
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::SubmissionSignal>, atlantis::rhi::SubmitError> submit(
      std::unique_ptr<atlantis::rhi::CommandList>, const atlantis::rhi::RenderTarget&) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::SubmissionSignal>, atlantis::rhi::SubmitError>::Err(
        atlantis::rhi::SubmitError{});
  }
  atlantis::Result<std::monostate, atlantis::rhi::SubmitError> waitIdle() override {
    return atlantis::Result<std::monostate, atlantis::rhi::SubmitError>::Ok(std::monostate{});
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::Buffer>, atlantis::rhi::BufferCreateError> createBuffer(
      const atlantis::rhi::BufferCreateParams& params) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::Buffer>, atlantis::rhi::BufferCreateError>::Ok(
        std::make_unique<InMemoryBuffer>(params.purpose, params.sizeBytes));
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::Texture>, atlantis::rhi::TextureCreateError> createTexture(
      const atlantis::rhi::TextureCreateParams&) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::Texture>, atlantis::rhi::TextureCreateError>::Err(
        atlantis::rhi::TextureCreateError{});
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::Pipeline>, atlantis::rhi::PipelineCreateError> createPipeline(
      const atlantis::rhi::PipelineCreateParams&) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::Pipeline>, atlantis::rhi::PipelineCreateError>::Err(
        atlantis::rhi::PipelineCreateError{});
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::OffscreenTarget>, atlantis::rhi::OffscreenTargetCreateError>
  createOffscreenTarget(const atlantis::rhi::OffscreenTargetCreateParams&) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::OffscreenTarget>, atlantis::rhi::OffscreenTargetCreateError>::Err(
        atlantis::rhi::OffscreenTargetCreateError{});
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::SampledTexture>, atlantis::rhi::SampledTextureCreateError>
  createSampledTexture(const atlantis::rhi::SampledTextureCreateParams&) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::SampledTexture>, atlantis::rhi::SampledTextureCreateError>::Err(
        atlantis::rhi::SampledTextureCreateError{});
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::Sampler>, atlantis::rhi::SamplerCreateError> createSampler(
      const atlantis::rhi::SamplerCreateParams&) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::Sampler>, atlantis::rhi::SamplerCreateError>::Err(
        atlantis::rhi::SamplerCreateError{});
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::HdrColorTarget>, atlantis::rhi::HdrColorTargetCreateError>
  createHdrColorTarget(const atlantis::rhi::HdrColorTargetCreateParams&) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::HdrColorTarget>, atlantis::rhi::HdrColorTargetCreateError>::Err(
        atlantis::rhi::HdrColorTargetCreateError{});
  }
  atlantis::Result<std::unique_ptr<atlantis::rhi::ShadowMap>, atlantis::rhi::ShadowMapCreateError> createShadowMap(
      const atlantis::rhi::ShadowMapCreateParams&) override {
    return atlantis::Result<std::unique_ptr<atlantis::rhi::ShadowMap>, atlantis::rhi::ShadowMapCreateError>::Err(
        atlantis::rhi::ShadowMapCreateError{});
  }
};

[[nodiscard]] as::SkinAssetData makeTwoJointTestSkin(as::AssetId meshAsset) {
  as::SkinAssetData skin;
  skin.meshAssetId = meshAsset;
  skin.joints.push_back(as::SkinJoint{.name = "Root", .parentIndex = -1});
  skin.joints.push_back(as::SkinJoint{.name = "Tip", .parentIndex = 0});
  skin.vertices.push_back(as::SkinVertexInfluence{.joints = {1, 0, 0, 0}, .weights = {1.0f, 0.0f, 0.0f, 0.0f}});
  return skin;
}

[[nodiscard]] as::AnimationClip makeSkinJoint1MoveXClip(std::string name, float duration, float startX, float endX) {
  return as::AnimationClip{
      .name = std::move(name),
      .durationSeconds = duration,
      .channels = {as::AnimationChannel{
          .targetKind = as::AnimationTargetKind::SkinJoint,
          .targetJointIndex = 1u,
          .property = as::AnimationProperty::Translation,
          .interpolation = as::AnimationInterpolation::Linear,
          .times = {0.0f, duration},
          .values = {startX, 0.0f, 0.0f, endX, 0.0f, 0.0f},
      }},
  };
}

[[nodiscard]] float readSkinJointTx(const rt::AnimationHost& host, ecs::EntityId entity, std::uint32_t jointIdx) {
  const auto binding = host.skinBindingForEntity(entity);
  REQUIRE(binding.skinBuffer != nullptr);
  REQUIRE(host.jointPaletteBuffer() != nullptr);
  const auto* mapped = static_cast<const rt::SkinMatrix3x4*>(host.jointPaletteBuffer()->mappedData());
  REQUIRE(mapped != nullptr);
  return mapped[binding.jointPaletteOffset + jointIdx].row0[3];
}

}  // namespace

TEST_CASE("AnimationHost N01: preview and multi-part socket poses stay synchronized with GPU skin palette",
          "[runtime][animation][n01]") {
  InMemoryDevice device;
  constexpr as::AssetId kBodyMesh = 31001u;
  constexpr as::AssetId kPartMesh = 31002u;
  constexpr as::AssetId kRemappedMesh = 31003u;

  as::AnimationClipSet bodyClips;
  bodyClips.clips.push_back(makeSkinJoint1MoveXClip("Move", 20.0f, 0.0f, 20.0f));  // Tip X(t) = t

  as::SkinAssetData remappedSkin;
  remappedSkin.meshAssetId = kRemappedMesh;
  // Swapped joint array order: joint 0 is Tip (child of Root @ idx 1), matching canonical path "Root/Tip"
  // while forcing non-shared remapped palette evaluation (partToPrimaryJoint = [1, 0]).
  remappedSkin.joints.push_back(as::SkinJoint{.name = "Tip", .parentIndex = 1});
  remappedSkin.joints.push_back(as::SkinJoint{.name = "Root", .parentIndex = -1});
  remappedSkin.vertices.push_back(as::SkinVertexInfluence{.joints = {0, 0, 0, 0}, .weights = {1.0f, 0.0f, 0.0f, 0.0f}});

  rt::AnimationHost host;
  host.registerMeshResource(kBodyMesh, makeTwoJointTestSkin(kBodyMesh), std::nullopt, std::move(bodyClips));
  host.registerClipIds(kBodyMesh, {"clip_move"});
  host.registerMeshResource(kPartMesh, makeTwoJointTestSkin(kPartMesh), std::nullopt, {});
  host.registerMeshResource(kRemappedMesh, std::move(remappedSkin), std::nullopt, {});

  world::BakedScene scene;
  const ecs::EntityId hero = scene.world.createEntity();
  const as::EntityGuid heroGuid = makeGuid(3101u);
  REQUIRE(scene.world.add<world::Transform>(hero, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(hero, world::WorldMatrix{}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(hero, world::Renderable{kBodyMesh, std::nullopt}).isOk());

  rt::AnimationSocketDesc heroSock{};
  heroSock.entity = heroGuid;
  heroSock.socketName = "TipSock";
  heroSock.jointIndex = 1u;
  REQUIRE(host.setSocket(scene, heroSock, hero));

  // 1. Gameplay at t=7 -> both skin and socket are 7.
  REQUIRE(host.playAnimation(scene, device, heroGuid, "Move", true, 1.0f, 0.0f, hero));
  host.stepAnimations(scene, 7.0f);
  REQUIRE(host.prepareGpuPalette(device) != nullptr);
  CHECK(readSkinJointTx(host, hero, 1u) == Catch::Approx(7.0f).margin(1e-4f));
  auto sBefore = host.evaluateSocketWorldPose(scene, heroGuid, "TipSock", hero);
  REQUIRE(sBefore.has_value());
  CHECK(sBefore->transform.localPosition.x == Catch::Approx(7.0f).margin(1e-4f));

  // 2. Preview at t=15 -> socket must be 15 BOTH before and after prepareGpuPalette (never revert to stale 7).
  const auto pv = host.sampleClipPreview(scene, device, rt::PreviewSampleRequest{
      .entityGuid = heroGuid, .resolvedEntity = hero, .clipId = "clip_move",
      .absoluteTimeSeconds = 15.0f, .sessionId = 9u, .documentRevision = 1u, .requestSeq = 1u,
  });
  REQUIRE(pv.ok);
  auto sPvBefore = host.evaluateSocketWorldPose(scene, heroGuid, "TipSock", hero);
  REQUIRE(sPvBefore.has_value());
  CHECK(sPvBefore->transform.localPosition.x == Catch::Approx(15.0f).margin(1e-4f));

  REQUIRE(host.prepareGpuPalette(device) != nullptr);
  CHECK(readSkinJointTx(host, hero, 1u) == Catch::Approx(15.0f).margin(1e-4f));
  auto sPvAfter = host.evaluateSocketWorldPose(scene, heroGuid, "TipSock", hero);
  REQUIRE(sPvAfter.has_value());
  CHECK(sPvAfter->transform.localPosition.x == Catch::Approx(15.0f).margin(1e-4f));

  // 3. Clearing preview restores both skin and socket cleanly to 7.
  host.clearClipPreview(scene, hero);
  REQUIRE(host.prepareGpuPalette(device) != nullptr);
  CHECK(readSkinJointTx(host, hero, 1u) == Catch::Approx(7.0f).margin(1e-4f));
  auto sRestored = host.evaluateSocketWorldPose(scene, heroGuid, "TipSock", hero);
  REQUIRE(sRestored.has_value());
  CHECK(sRestored->transform.localPosition.x == Catch::Approx(7.0f).margin(1e-4f));

  // 4. Multi-part root driving shared part AND remapped part keeps both skin matrices and child sockets synchronized at 5.
  const ecs::EntityId rigRoot = scene.world.createEntity();
  const ecs::EntityId partBody = scene.world.createEntity();
  const ecs::EntityId partArmor = scene.world.createEntity();
  const ecs::EntityId partCape = scene.world.createEntity();
  for (const ecs::EntityId id : {rigRoot, partBody, partArmor, partCape}) {
    REQUIRE(scene.world.add<world::Transform>(id, world::Transform{}).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(id, world::WorldMatrix{}).isOk());
  }
  REQUIRE(scene.world.add<world::Renderable>(partBody, world::Renderable{kBodyMesh, std::nullopt}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(partArmor, world::Renderable{kPartMesh, std::nullopt}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(partCape, world::Renderable{kRemappedMesh, std::nullopt}).isOk());

  const std::array<ecs::EntityId, 3> rigParts{partBody, partArmor, partCape};
  REQUIRE(host.bindCharacterRig(scene, rigRoot, rigParts));

  const as::EntityGuid rootGuid = makeGuid(3102u);
  const as::EntityGuid armorGuid = makeGuid(3103u);
  const as::EntityGuid capeGuid = makeGuid(3104u);
  REQUIRE(host.setSocket(scene, rt::AnimationSocketDesc{.entity = armorGuid, .socketName = "ArmorSock", .jointIndex = 1u}, partArmor));
  REQUIRE(host.setSocket(scene, rt::AnimationSocketDesc{.entity = capeGuid, .socketName = "CapeSock", .jointIndex = 0u}, partCape));

  REQUIRE(host.playAnimation(scene, device, rootGuid, "Move", true, 1.0f, 0.0f, rigRoot));
  host.stepAnimations(scene, 5.0f);

  // Before prepareGpuPalette: part sockets must already reflect root's X=5 pose (not bind pose 0).
  auto armorBefore = host.evaluateSocketWorldPose(scene, armorGuid, "ArmorSock", partArmor);
  auto capeBefore = host.evaluateSocketWorldPose(scene, capeGuid, "CapeSock", partCape);
  REQUIRE(armorBefore.has_value());
  REQUIRE(capeBefore.has_value());
  CHECK(armorBefore->transform.localPosition.x == Catch::Approx(5.0f).margin(1e-4f));
  CHECK(capeBefore->transform.localPosition.x == Catch::Approx(5.0f).margin(1e-4f));

  // After prepareGpuPalette: skin matrices and cached part sockets match at X=5.
  REQUIRE(host.prepareGpuPalette(device) != nullptr);
  CHECK(readSkinJointTx(host, partArmor, 1u) == Catch::Approx(5.0f).margin(1e-4f));
  CHECK(readSkinJointTx(host, partCape, 0u) == Catch::Approx(5.0f).margin(1e-4f));
  auto armorAfter = host.evaluateSocketWorldPose(scene, armorGuid, "ArmorSock", partArmor);
  auto capeAfter = host.evaluateSocketWorldPose(scene, capeGuid, "CapeSock", partCape);
  REQUIRE(armorAfter.has_value());
  REQUIRE(capeAfter.has_value());
  CHECK(armorAfter->transform.localPosition.x == Catch::Approx(5.0f).margin(1e-4f));
  CHECK(capeAfter->transform.localPosition.x == Catch::Approx(5.0f).margin(1e-4f));
}

TEST_CASE("AnimationHost N02: single owning rig root, socket cycle rejection, and frame-1 topological sync",
          "[runtime][animation][n02]") {
  // 1. collectSceneRigCandidates assigns a renderable part ONLY to its nearest non-Renderable ancestor.
  const as::AssetGuid sceneGuid = as::parseAssetGuid("32000000-0000-4000-8000-000000000001").value();
  const as::AssetGuid meshGuid = as::parseAssetGuid("32000000-0000-4000-8000-000000000002").value();
  const as::EntityGuid outerGuid = makeGuid(3201u);
  const as::EntityGuid innerGuid = makeGuid(3202u);
  const as::EntityGuid partGuid = makeGuid(3203u);
  const std::string sceneSrc =
      "atlantis_scene_source_version: 7\n"
      "node_count: 3\n"
      "active_camera: none\n"
      "node: node_id=1 guid=" + as::toString(outerGuid) + " parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0\n"
      "node: node_id=2 guid=" + as::toString(innerGuid) + " parent=1 position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0\n"
      "node: node_id=3 guid=" + as::toString(partGuid) + " parent=2 position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=" +
      as::toString(meshGuid) + "\n";
  const auto cooked = as::cookSceneSource(sceneSrc, sceneGuid);
  REQUIRE(cooked.isOk());
  const auto decoded = as::decodeScene(cooked.value());
  REQUIRE(decoded.isOk());
  const auto candidates = rt::collectSceneRigCandidates(decoded.value());
  REQUIRE(candidates.size() == 1u);
  CHECK(candidates[0].rootGuid == innerGuid);
  REQUIRE(candidates[0].partGuids.size() == 1u);
  CHECK(candidates[0].partGuids[0] == partGuid);

  // 2. bindCharacterRig refuses dual ownership so part pose never depends on animation start order.
  InMemoryDevice device;
  constexpr as::AssetId kPartMesh = 32010u;
  as::AnimationClipSet set;
  set.clips.push_back(makeSkinJoint1MoveXClip("Five", 1.0f, 5.0f, 5.0f));
  set.clips.push_back(makeSkinJoint1MoveXClip("Ten", 1.0f, 10.0f, 10.0f));

  auto runOrder = [&](bool playOuterFirst) -> float {
    rt::AnimationHost host;
    host.registerMeshResource(kPartMesh, makeTwoJointTestSkin(kPartMesh), std::nullopt, set);
    world::BakedScene scene;
    const ecs::EntityId outer = scene.world.createEntity();
    const ecs::EntityId inner = scene.world.createEntity();
    const ecs::EntityId part = scene.world.createEntity();
    for (const ecs::EntityId id : {outer, inner, part}) {
      REQUIRE(scene.world.add<world::Transform>(id, world::Transform{}).isOk());
      REQUIRE(scene.world.add<world::WorldMatrix>(id, world::WorldMatrix{}).isOk());
    }
    REQUIRE(scene.world.add<world::Renderable>(part, world::Renderable{kPartMesh, std::nullopt}).isOk());

    const std::array<ecs::EntityId, 1> parts{part};
    REQUIRE(host.bindCharacterRig(scene, inner, parts));
    CHECK_FALSE(host.bindCharacterRig(scene, outer, parts));  // Already owned by inner!

    if (playOuterFirst) {
      CHECK_FALSE(host.playAnimation(scene, device, outerGuid, "Ten", true, 1.0f, 0.0f, outer));
      REQUIRE(host.playAnimation(scene, device, innerGuid, "Five", true, 1.0f, 0.0f, inner));
    } else {
      REQUIRE(host.playAnimation(scene, device, innerGuid, "Five", true, 1.0f, 0.0f, inner));
      CHECK_FALSE(host.playAnimation(scene, device, outerGuid, "Ten", true, 1.0f, 0.0f, outer));
    }
    REQUIRE(host.prepareGpuPalette(device) != nullptr);
    return readSkinJointTx(host, part, 1u);
  };
  CHECK(runOrder(true) == Catch::Approx(5.0f).margin(1e-4f));
  CHECK(runOrder(false) == Catch::Approx(5.0f).margin(1e-4f));

  // 3. Nested socket chain A -> B -> C settles on frame 1 and rejects 2-node and 3-node cycles.
  rt::AnimationHost sockHost;
  sockHost.registerMeshResource(kPartMesh, makeTwoJointTestSkin(kPartMesh), std::nullopt, {});
  world::BakedScene sockScene;
  const ecs::EntityId entA = sockScene.world.createEntity();
  const ecs::EntityId entB = sockScene.world.createEntity();
  const ecs::EntityId entC = sockScene.world.createEntity();
  for (const ecs::EntityId id : {entA, entB, entC}) {
    REQUIRE(sockScene.world.add<world::Transform>(id, world::Transform{}).isOk());
    REQUIRE(sockScene.world.add<world::WorldMatrix>(id, world::WorldMatrix{}).isOk());
    REQUIRE(sockScene.world.add<world::Renderable>(id, world::Renderable{kPartMesh, std::nullopt}).isOk());
  }
  const as::EntityGuid gA = makeGuid(3211u);
  const as::EntityGuid gB = makeGuid(3212u);
  const as::EntityGuid gC = makeGuid(3213u);

  rt::AnimationSocketDesc sA{.entity = gA, .socketName = "Out", .jointIndex = 0u};
  sA.localOffset.translation = {1.0f, 0.0f, 0.0f};
  rt::AnimationSocketDesc sB{.entity = gB, .socketName = "Out", .jointIndex = 0u};
  sB.localOffset.translation = {1.0f, 0.0f, 0.0f};
  rt::AnimationSocketDesc sC{.entity = gC, .socketName = "Out", .jointIndex = 0u};
  sC.localOffset.translation = {1.0f, 0.0f, 0.0f};
  REQUIRE(sockHost.setSocket(sockScene, sA, entA));
  REQUIRE(sockHost.setSocket(sockScene, sB, entB));
  REQUIRE(sockHost.setSocket(sockScene, sC, entC));

  // Attach C -> B first, then B -> A to ensure insertion order cannot defeat topological sync.
  REQUIRE(sockHost.attachEntityToSocket(sockScene, gB, "Out", gC, entB, entC));
  REQUIRE(sockHost.attachEntityToSocket(sockScene, gA, "Out", gB, entA, entB));

  // Reject both 2-node (A -> B) and 3-node (A -> C) cycles cleanly.
  CHECK_FALSE(sockHost.attachEntityToSocket(sockScene, gB, "Out", gA, entB, entA));
  CHECK_FALSE(sockHost.attachEntityToSocket(sockScene, gC, "Out", gA, entC, entA));

  // Frame 1 sync must immediately place B at X=1 and C at X=2, and remain stable across subsequent frames.
  sockHost.syncSocketAttachments(sockScene);
  CHECK(sockScene.world.get<world::Transform>(entA).value().localPosition.x == Catch::Approx(0.0f).margin(1e-4f));
  CHECK(sockScene.world.get<world::Transform>(entB).value().localPosition.x == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(sockScene.world.get<world::Transform>(entC).value().localPosition.x == Catch::Approx(2.0f).margin(1e-4f));

  for (int f = 0; f < 4; ++f) sockHost.syncSocketAttachments(sockScene);
  CHECK(sockScene.world.get<world::Transform>(entA).value().localPosition.x == Catch::Approx(0.0f).margin(1e-4f));
  CHECK(sockScene.world.get<world::Transform>(entB).value().localPosition.x == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(sockScene.world.get<world::Transform>(entC).value().localPosition.x == Catch::Approx(2.0f).margin(1e-4f));
}

TEST_CASE("AnimationHost N03: rigid multi-sample pose submission blends weights accurately",
          "[runtime][animation][n03]") {
  constexpr as::AssetId kDoorMesh = 33001u;
  const as::EntityGuid doorGuid = makeGuid(3301u);
  ecs::EntityId door{};
  world::BakedScene scene = makeSingleEntityScene(kDoorMesh, door);

  as::AnimationClipSet set;
  set.clips.push_back(makeRigidMoveXClip("Pos5", 1.0f, 5.0f, 5.0f));
  set.clips.push_back(makeRigidMoveXClip("Pos10", 1.0f, 10.0f, 10.0f));

  rt::AnimationHost host;
  host.registerMeshResource(kDoorMesh, std::nullopt, std::nullopt, std::move(set));
  auto* unusedDevice = reinterpret_cast<atlantis::rhi::Device*>(0x10);
  const std::array<std::optional<ecs::EntityId>, 1> resolved{door};

  auto submitBlend = [&](float w0, float w1) {
    rt::AnimationPoseCommand cmd{};
    cmd.entity = doorGuid;
    cmd.sampleCount = 2u;
    cmd.samples[0] = rt::AnimationPoseSample{.clipIndex = 0u, .timeSeconds = 0.0f, .weight = w0, .looping = false};
    cmd.samples[1] = rt::AnimationPoseSample{.clipIndex = 1u, .timeSeconds = 0.0f, .weight = w1, .looping = false};
    const std::array<rt::AnimationPoseCommand, 1> batch{cmd};
    REQUIRE(host.submitAnimationPoses(scene, *unusedDevice, batch, resolved));
  };

  submitBlend(0.5f, 0.5f);
  CHECK(scene.world.get<world::Transform>(door).value().localPosition.x == Catch::Approx(7.5f).margin(1e-4f));

  submitBlend(0.0f, 1.0f);
  CHECK(scene.world.get<world::Transform>(door).value().localPosition.x == Catch::Approx(10.0f).margin(1e-4f));

  submitBlend(0.25f, 0.75f);
  CHECK(scene.world.get<world::Transform>(door).value().localPosition.x == Catch::Approx(8.75f).margin(1e-4f));
}

TEST_CASE("AnimationHost A6 R4: active CPU workload matrix (1 hero, 64x13-part 0-alloc, 1K crowd + socketed hero)",
          "[runtime][animation][a6][t01]") {
  auto makeBenchSkin = [](as::AssetId meshAsset) {
    as::SkinAssetData skin;
    skin.meshAssetId = meshAsset;
    skin.joints.push_back(as::SkinJoint{.name = "Hips", .parentIndex = -1, .bindTranslation = {0.0f, 1.0f, 0.0f}});
    skin.joints.push_back(as::SkinJoint{.name = "Spine", .parentIndex = 0, .bindTranslation = {0.0f, 0.4f, 0.0f}});
    skin.joints.push_back(as::SkinJoint{.name = "Arm", .parentIndex = 1, .bindTranslation = {0.3f, 0.1f, 0.0f}});
    skin.joints.push_back(as::SkinJoint{.name = "Hand", .parentIndex = 2, .bindTranslation = {0.2f, 0.0f, 0.0f}});
    skin.vertices.push_back(as::SkinVertexInfluence{.joints = {3, 0, 0, 0}, .weights = {1.0f, 0.0f, 0.0f, 0.0f}});
    return skin;
  };
  auto makeBenchClips = []() {
    as::AnimationClipSet set;
    set.clips.push_back(as::AnimationClip{
        .name = "Run", .durationSeconds = 1.0f,
        .channels = {as::AnimationChannel{
            .targetKind = as::AnimationTargetKind::SkinJoint, .targetJointIndex = 3u,
            .property = as::AnimationProperty::Translation, .interpolation = as::AnimationInterpolation::Linear,
            .times = {0.0f, 1.0f}, .values = {0.2f, 0.0f, 0.0f, 2.2f, 0.0f, 0.0f}}}});
    set.clips.push_back(as::AnimationClip{
        .name = "Wave", .durationSeconds = 1.0f,
        .channels = {as::AnimationChannel{
            .targetKind = as::AnimationTargetKind::SkinJoint, .targetJointIndex = 3u,
            .property = as::AnimationProperty::Translation, .interpolation = as::AnimationInterpolation::Linear,
            .times = {0.0f, 1.0f}, .values = {0.2f, 0.5f, 0.0f, 0.2f, 2.5f, 0.0f}}}});
    return set;
  };

  // Tier 1: 1 dynamic layered socketed hero + prop tracking over 60 ticks.
  {
    InMemoryDevice device;
    constexpr as::AssetId kHeroMesh = 28310u;
    world::BakedScene scene;
    rt::AnimationHost host;
    host.registerMeshResource(kHeroMesh, makeBenchSkin(kHeroMesh), std::nullopt, makeBenchClips());
    REQUIRE(host.setBoneMask(1u, std::array<float, 4>{0.0f, 0.0f, 1.0f, 1.0f}));

    const ecs::EntityId hero = scene.world.createEntity();
    const as::EntityGuid heroGuid = makeGuid(2831u);
    REQUIRE(scene.world.add<world::Transform>(hero, world::Transform{}).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(hero, world::WorldMatrix{}).isOk());
    REQUIRE(scene.world.add<world::Renderable>(hero, world::Renderable{kHeroMesh, std::nullopt}).isOk());

    const ecs::EntityId prop = scene.world.createEntity();
    const as::EntityGuid propGuid = makeGuid(2832u);
    REQUIRE(scene.world.add<world::Transform>(prop, world::Transform{}).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(prop, world::WorldMatrix{}).isOk());

    REQUIRE(host.setSocket(scene, rt::AnimationSocketDesc{.entity = heroGuid, .socketName = "HandSocket", .jointIndex = 3u}, hero));
    REQUIRE(host.attachEntityToSocket(scene, heroGuid, "HandSocket", propGuid, hero, prop));

    float prevPropX = 0.0f;
    for (int f = 1; f <= 30; ++f) {
      const float t = static_cast<float>(f) / 60.0f;
      rt::AnimationLayeredPoseCommand cmd{};
      cmd.entity = heroGuid;
      cmd.baseSampleCount = 1u;
      cmd.forceDynamicPath = true;
      cmd.baseSamples[0] = rt::AnimationPoseSample{.clipIndex = 0u, .timeSeconds = t, .weight = 1.0f, .looping = true};
      cmd.overlaySampleCount = 1u;
      cmd.overlayMaskId = 1u;
      cmd.overlayWeight = 0.5f;
      cmd.overlaySamples[0] = rt::AnimationPoseSample{.clipIndex = 1u, .timeSeconds = t, .weight = 1.0f, .looping = true};
      const std::array<rt::AnimationLayeredPoseCommand, 1> batch{cmd};
      const std::array<std::optional<ecs::EntityId>, 1> res{hero};
      REQUIRE(host.submitAnimationLayeredPoses(scene, device, batch, res));
      REQUIRE(host.prepareGpuPalette(device) != nullptr);
      host.syncSocketAttachments(scene);
      if (f == 1) prevPropX = scene.world.get<world::Transform>(prop).value().localPosition.x;
    }
    const auto finalProp = scene.world.get<world::Transform>(prop).value();
    CHECK(host.lastEvaluatedPoseCount() == 1u);
    CHECK(host.crowdBakeCount() == 0u);
    CHECK(finalProp.localPosition.x > prevPropX + 0.4f);
    CHECK(finalProp.localPosition.y > 2.0f);
  }

  // Tier 2: 64 x 13-part characters (832 parts) — 0 unhit crowd bakes & 0 steady-state prepareGpuPalette heap allocs.
  {
    InMemoryDevice device;
    constexpr std::uint32_t kChars = 64u;
    constexpr std::uint32_t kParts = 13u;
    constexpr as::AssetId kBaseMesh = 28400u;

    rt::AnimationHost host;
    for (std::uint32_t p = 0; p < kParts; ++p) {
      host.registerMeshResource(kBaseMesh + p, makeBenchSkin(kBaseMesh + p), std::nullopt,
                                p == 0u ? makeBenchClips() : as::AnimationClipSet{});
    }

    world::BakedScene scene;
    std::vector<ecs::EntityId> roots;
    std::vector<ecs::EntityId> firstCharParts;
    roots.reserve(kChars);
    for (std::uint32_t c = 0; c < kChars; ++c) {
      const ecs::EntityId root = scene.world.createEntity();
      REQUIRE(scene.world.add<world::Transform>(root, world::Transform{}).isOk());
      REQUIRE(scene.world.add<world::WorldMatrix>(root, world::WorldMatrix{}).isOk());
      std::array<ecs::EntityId, kParts> parts{};
      for (std::uint32_t p = 0; p < kParts; ++p) {
        const ecs::EntityId pe = scene.world.createEntity();
        REQUIRE(scene.world.add<world::Transform>(pe, world::Transform{}).isOk());
        REQUIRE(scene.world.add<world::WorldMatrix>(pe, world::WorldMatrix{}).isOk());
        REQUIRE(scene.world.add<world::Renderable>(pe, world::Renderable{kBaseMesh + p, std::nullopt}).isOk());
        parts[p] = pe;
      }
      REQUIRE(host.bindCharacterRig(scene, root, parts));
      REQUIRE(host.playAnimation(scene, device, makeGuid(4000u + c), "Run", true, 1.0f, 0.0f, root));
      roots.push_back(root);
      if (c == 0u) firstCharParts.assign(parts.begin(), parts.end());
    }

    // Warmup frames allocate palette buffer and populate partSkinBindings_ buckets once.
    for (int w = 0; w < 2; ++w) {
      host.stepAnimations(scene, 1.0f / 60.0f);
      REQUIRE(host.prepareGpuPalette(device) != nullptr);
    }
    CHECK(host.lastEvaluatedPoseCount() == kChars);
    CHECK(host.lastSharedPalettePartCount() == kChars * kParts);
    CHECK(host.crowdBakeCount() == 0u);

    // Steady state: 3 consecutive frames must execute prepareGpuPalette() with strictly 0 heap allocations.
    for (int f = 0; f < 3; ++f) {
      host.stepAnimations(scene, 1.0f / 60.0f);
      std::size_t allocs = 0;
      {
        ScopedHeapAllocCounter counter;
        REQUIRE(host.prepareGpuPalette(device) != nullptr);
        allocs = counter.count();
      }
      CHECK(allocs == 0u);
      CHECK(host.lastEvaluatedPoseCount() == kChars);
      CHECK(host.crowdBakeCount() == 0u);
    }

    // Unbinding root 0 invalidates its part bindings cleanly on next palette update.
    CHECK(host.skinBindingForEntity(firstCharParts[0]).skinBuffer != nullptr);
    host.unbindCharacterRig(roots[0]);
    REQUIRE(host.prepareGpuPalette(device) != nullptr);
    CHECK(host.skinBindingForEntity(firstCharParts[0]).skinBuffer == nullptr);
  }

  // Tier 3: 1,000 static-crowd-cached animators + 1 dynamic socketed hero sharing the same mesh.
  {
    InMemoryDevice device;
    constexpr as::AssetId kCrowdMesh = 28500u;
    constexpr std::uint32_t kCrowdCount = 1000u;

    rt::AnimationHost host;
    host.registerMeshResource(kCrowdMesh, makeBenchSkin(kCrowdMesh), std::nullopt, makeBenchClips());
    world::BakedScene scene;

    std::vector<rt::PlayAnimationBatchItem> batch;
    std::vector<std::optional<ecs::EntityId>> resolved;
    batch.reserve(kCrowdCount);
    resolved.reserve(kCrowdCount);
    for (std::uint32_t i = 0; i < kCrowdCount; ++i) {
      const ecs::EntityId e = scene.world.createEntity();
      REQUIRE(scene.world.add<world::Transform>(e, world::Transform{}).isOk());
      REQUIRE(scene.world.add<world::WorldMatrix>(e, world::WorldMatrix{}).isOk());
      REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{kCrowdMesh, std::nullopt}).isOk());
      batch.push_back(rt::PlayAnimationBatchItem{
          .entity = makeGuid(5000u + i),
          .clipIndex = 0u,
          .startTimeSeconds = static_cast<float>(i % 60u) / 60.0f,
          .speed = 1.0f,
          .loop = true,
      });
      resolved.push_back(e);
    }
    REQUIRE(host.playAnimationBatch(scene, device, batch, resolved));

    const ecs::EntityId hero = scene.world.createEntity();
    const as::EntityGuid heroGuid = makeGuid(6999u);
    REQUIRE(scene.world.add<world::Transform>(hero, world::Transform{}).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(hero, world::WorldMatrix{}).isOk());
    REQUIRE(scene.world.add<world::Renderable>(hero, world::Renderable{kCrowdMesh, std::nullopt}).isOk());

    const ecs::EntityId prop = scene.world.createEntity();
    const as::EntityGuid propGuid = makeGuid(7000u);
    REQUIRE(scene.world.add<world::Transform>(prop, world::Transform{}).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(prop, world::WorldMatrix{}).isOk());

    REQUIRE(host.setSocket(scene, rt::AnimationSocketDesc{.entity = heroGuid, .socketName = "HandSocket", .jointIndex = 3u}, hero));
    REQUIRE(host.attachEntityToSocket(scene, heroGuid, "HandSocket", propGuid, hero, prop));
    REQUIRE(host.playAnimation(scene, device, heroGuid, "Run", true, 1.0f, 0.0f, hero));

    // Warmup bakes crowd cache once for the 1,000 eligible crowd entities.
    REQUIRE(host.prepareGpuPalette(device) != nullptr);
    host.syncSocketAttachments(scene);
    const float startPropX = scene.world.get<world::Transform>(prop).value().localPosition.x;

    std::vector<double> frameMs;
    frameMs.reserve(20u);
    std::size_t steadyAllocTotal = 0u;
    for (int f = 0; f < 20; ++f) {
      const auto t0 = std::chrono::steady_clock::now();
      host.stepAnimations(scene, 1.0f / 60.0f);
      {
        ScopedHeapAllocCounter counter;
        REQUIRE(host.prepareGpuPalette(device) != nullptr);
        host.syncSocketAttachments(scene);
        steadyAllocTotal += counter.count();
      }
      const auto t1 = std::chrono::steady_clock::now();
      frameMs.push_back(std::chrono::duration<double, std::milli>(t1 - t0).count());
    }
    std::sort(frameMs.begin(), frameMs.end());
    const double p95 = frameMs[(frameMs.size() * 95u) / 100u];
    const float endPropX = scene.world.get<world::Transform>(prop).value().localPosition.x;

    const rt::AnimationHostStats crowdStats = host.stats();
    CHECK(steadyAllocTotal == 0u);
    CHECK(host.crowdBakeCount() == 1u);
    CHECK(host.lastEvaluatedPoseCount() == 1u);
    CHECK(crowdStats.activeRoots == 1u);
    CHECK(crowdStats.crowdCachedEntities == kCrowdCount);
    CHECK(crowdStats.framePoseEvaluations == 1u);
    CHECK(crowdStats.framePoseCacheHits == 1u);
    CHECK(crowdStats.socketOrderRebuilds == 1u);
    CHECK(endPropX > startPropX + 0.5f);
    CHECK(p95 < 25.0);
  }
}

TEST_CASE("AnimationHost Spec 0303 R4: deterministic animlib selection, external appended Celebrate clip, and skeleton remap",
          "[runtime][animation][0303]") {
  namespace fs = std::filesystem;
  const fs::path tmpDir = fs::temp_directory_path() / "atlantis_anim_host_0303_test";
  std::error_code ec;
  fs::remove_all(tmpDir, ec);
  fs::create_directories(tmpDir, ec);
  REQUIRE_FALSE(ec);

  auto writeBytes = [](const fs::path& p, const std::vector<std::byte>& bytes) {
    std::ofstream out(p, std::ios::binary | std::ios::trunc);
    REQUIRE(out.is_open());
    out.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    REQUIRE(out.good());
  };
  auto writeText = [](const fs::path& p, const std::string& text) {
    std::ofstream out(p, std::ios::binary | std::ios::trunc);
    REQUIRE(out.is_open());
    out.write(text.data(), static_cast<std::streamsize>(text.size()));
    REQUIRE(out.good());
  };

  const as::AssetGuid guidA = as::parseAssetGuid("03030000-0000-4000-8000-000000000001").value();
  const as::AssetGuid guidB = as::parseAssetGuid("03030000-0000-4000-8000-000000000002").value();
  const as::AssetId meshIdA = as::assetKey(guidA);
  const as::AssetId meshIdB = as::assetKey(guidB);

  // Two distinct characters in the SAME directory with identical skeleton signature and same clip name "Walk" (1.0s vs 2.0s).
  const as::SkinAssetData skinA = makeTwoJointTestSkin(meshIdA);
  const as::SkinAssetData skinB = makeTwoJointTestSkin(meshIdB);
  const auto encSkinA = as::encodeSkinArtifact(skinA);
  const auto encSkinB = as::encodeSkinArtifact(skinB);
  REQUIRE(encSkinA.isOk());
  REQUIRE(encSkinB.isOk());
  writeBytes(tmpDir / "actor_a.amesh.askin", encSkinA.value());
  writeBytes(tmpDir / "actor_b.amesh.askin", encSkinB.value());

  as::AnimationClipSet baseA;
  baseA.clips.push_back(makeSkinJoint1MoveXClip("Walk", 1.0f, 0.0f, 1.0f));
  as::AnimationClipSet baseB;
  baseB.clips.push_back(makeSkinJoint1MoveXClip("Walk", 2.0f, 0.0f, 4.0f));
  writeBytes(tmpDir / "actor_a.amesh.aanim", as::encodeAnimationArtifact(baseA).value());
  writeBytes(tmpDir / "actor_b.amesh.aanim", as::encodeAnimationArtifact(baseB).value());

  // External appended "Celebrate" clip authored on REORDERED skeleton [Tip(parent=1), Root(parent=-1)], animating joint 0 (Tip -> 1).
  as::AnimationClipSet extCelebrate;
  extCelebrate.clips.push_back(as::AnimationClip{
      .name = "Celebrate",
      .durationSeconds = 0.75f,
      .channels = {as::AnimationChannel{
          .targetKind = as::AnimationTargetKind::SkinJoint,
          .targetJointIndex = 0u,  // Tip in reordered skeleton; must remap to joint 1 on actor_a's [Root, Tip] mesh!
          .property = as::AnimationProperty::Translation,
          .interpolation = as::AnimationInterpolation::Linear,
          .times = {0.0f, 0.75f},
          .values = {0.0f, 0.0f, 0.0f, 9.5f, 0.0f, 0.0f},
      }},
  });
  writeBytes(tmpDir / "actor_a_celebrate.aanim", as::encodeAnimationArtifact(extCelebrate).value());

  as::SkinAssetData reorderedForLib;
  reorderedForLib.joints.push_back(as::SkinJoint{.name = "Tip", .parentIndex = 1});
  reorderedForLib.joints.push_back(as::SkinJoint{.name = "Root", .parentIndex = -1});

  as::AnimationLibraryManifest libA;
  libA.sourceGuid = "0303aaaa-0000-4000-8000-000000000001";
  libA.skeleton = as::buildSkeletonDescriptor("actor_a", reorderedForLib.joints);
  libA.parts.push_back({.meshAssetGuid = as::toString(guidA), .baseName = "actor_a", .compatible = true, .jointRemap = {1, 0}});
  libA.clips.push_back({
      .clipId = "clip_a_walk", .sourceKey = "Walk", .name = "Walk", .durationSeconds = 1.0f,
      .skeletonSignature = libA.skeleton.signature, .channelCount = 1u, .targetKind = "skinned",
      .sourceClipIndex = 0u, .artifactPath = "actor_a.amesh.aanim",
  });
  libA.clips.push_back({
      .clipId = "clip_a_celebrate", .sourceKey = "Celebrate", .name = "Celebrate", .durationSeconds = 0.75f,
      .skeletonSignature = libA.skeleton.signature, .channelCount = 1u, .targetKind = "skinned",
      .sourceClipIndex = 1u, .artifactPath = "actor_a_celebrate.aanim",
  });
  writeText(tmpDir / "actor_a.animlib.json", as::serializeAnimationLibraryManifest(libA));

  as::AnimationLibraryManifest libB;
  libB.sourceGuid = "0303bbbb-0000-4000-8000-000000000002";
  libB.skeleton = as::buildSkeletonDescriptor("actor_b", skinB.joints);
  libB.parts.push_back({.meshAssetGuid = as::toString(guidB), .baseName = "actor_b", .compatible = true, .jointRemap = {0, 1}});
  libB.clips.push_back({
      .clipId = "clip_b_walk", .sourceKey = "Walk", .name = "Walk", .durationSeconds = 2.0f,
      .skeletonSignature = libB.skeleton.signature, .channelCount = 1u, .targetKind = "skinned",
      .sourceClipIndex = 0u, .artifactPath = "actor_b.amesh.aanim",
  });
  writeText(tmpDir / "actor_b.animlib.json", as::serializeAnimationLibraryManifest(libB));

  std::vector<as::AssetCatalogRecord> recs = {
      {.guid = guidA, .assetId = meshIdA, .type = as::CatalogAssetType::Mesh,
       .source = {as::CatalogRoot::Assets, "chars/actor_a.mesh", ""}, .artifact = "actor_a.amesh",
       .metadata = "actor_a.amesh.meta.txt", .artifactSchema = as::kMeshArtifactSchemaVersion, .tool = "test"},
      {.guid = guidB, .assetId = meshIdB, .type = as::CatalogAssetType::Mesh,
       .source = {as::CatalogRoot::Assets, "chars/actor_b.mesh", ""}, .artifact = "actor_b.amesh",
       .metadata = "actor_b.amesh.meta.txt", .artifactSchema = as::kMeshArtifactSchemaVersion, .tool = "test"},
  };
  const fs::path catalogPath = tmpDir / "asset_catalog.txt";
  writeText(catalogPath, as::serializeAssetCatalog(recs));

  InMemoryDevice device;
  auto makeDummyMesh = [&]() {
    auto vb = device.createBuffer({.purpose = atlantis::rhi::BufferPurpose::Vertex,
                                   .sizeBytes = as::kMeshArtifactVertexStrideBytes, .debugName = "vb"});
    auto ib = device.createBuffer({.purpose = atlantis::rhi::BufferPurpose::Index,
                                   .sizeBytes = sizeof(std::uint16_t) * 3u, .debugName = "ib"});
    REQUIRE(vb.isOk());
    REQUIRE(ib.isOk());
    return atlantis::renderer::Mesh(std::move(vb.value()), std::move(ib.value()), 3u);
  };
  std::unordered_map<as::AssetId, atlantis::renderer::Mesh> loadedMeshes;
  loadedMeshes.emplace(meshIdA, makeDummyMesh());
  loadedMeshes.emplace(meshIdB, makeDummyMesh());

  rt::AnimationHost host;
  host.loadForScene(catalogPath.string(), loadedMeshes);

  world::BakedScene scene;
  const ecs::EntityId entA = scene.world.createEntity();
  const ecs::EntityId entB = scene.world.createEntity();
  for (const auto& [e, mId] : std::array{std::pair{entA, meshIdA}, std::pair{entB, meshIdB}}) {
    REQUIRE(scene.world.add<world::Transform>(e, world::Transform{}).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(e, world::WorldMatrix{}).isOk());
    REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{mId, std::nullopt}).isOk());
  }
  const as::EntityGuid entGuidA = makeGuid(30101u);
  const as::EntityGuid entGuidB = makeGuid(30102u);

  // Actor A loaded base "Walk" (1.0s) AND externally appended "Celebrate" (0.75s) with its own SourceGuid + ClipId.
  REQUIRE(host.clipCountForEntity(scene, entGuidA, entA) == 2u);
  const auto infoA0 = host.clipInfoForEntity(scene, entGuidA, 0u, entA);
  const auto infoA1 = host.clipInfoForEntity(scene, entGuidA, 1u, entA);
  REQUIRE(infoA0.has_value());
  REQUIRE(infoA1.has_value());
  CHECK(infoA0->name == "Walk");
  CHECK(infoA0->durationSeconds == Catch::Approx(1.0f));
  CHECK(infoA0->clipId == "clip_a_walk");
  CHECK(infoA0->sourceGuid == libA.sourceGuid);
  CHECK(infoA1->name == "Celebrate");
  CHECK(infoA1->durationSeconds == Catch::Approx(0.75f));
  CHECK(infoA1->clipId == "clip_a_celebrate");
  CHECK(infoA1->sourceGuid == libA.sourceGuid);

  // Actor B in the same directory stayed completely isolated (only its 2.0s "Walk" clip with libB's SourceGuid + ClipId).
  REQUIRE(host.clipCountForEntity(scene, entGuidB, entB) == 1u);
  const auto infoB0 = host.clipInfoForEntity(scene, entGuidB, 0u, entB);
  REQUIRE(infoB0.has_value());
  CHECK(infoB0->name == "Walk");
  CHECK(infoB0->durationSeconds == Catch::Approx(2.0f));
  CHECK(infoB0->clipId == "clip_b_walk");
  CHECK(infoB0->sourceGuid == libB.sourceGuid);

  // Composite (sourceGuid, clipId) lookup rejects mismatched sourceGuid and resolves exact clip index.
  CHECK(host.findClipIndexByIdentity(meshIdA, libA.sourceGuid, "clip_a_celebrate") == std::optional<std::uint32_t>{1u});
  CHECK_FALSE(host.findClipIndexByIdentity(meshIdA, libB.sourceGuid, "clip_a_celebrate").has_value());

  // Playing externally appended "Celebrate" by ClipId evaluates remapped Tip joint (idx 1) to X=9.5 at t=0.75s!
  REQUIRE(host.playAnimationByClipId(scene, device, entGuidA, "clip_a_celebrate", false, 1.0f, 0.0f, entA));
  host.stepAnimations(scene, 0.75f);
  REQUIRE(host.prepareGpuPalette(device) != nullptr);
  CHECK(readSkinJointTx(host, entA, 1u) == Catch::Approx(9.5f).margin(1e-4f));

  fs::remove_all(tmpDir, ec);
}

TEST_CASE("AnimationHost Spec 0311 (Batch 5): unified pose cache, 0-alloc 64x13+64 socket sync, chains, preview & part ownership",
          "[runtime][animation][0311]") {
  auto makeBenchSkin4 = []() {
    as::SkinAssetData skin{};
    const std::array<const char*, 4> names{"Hips", "Spine", "RightArm", "RightHand"};
    for (std::int32_t j = 0; j < 4; ++j) {
      as::SkinJoint sj{};
      sj.name = names[static_cast<std::size_t>(j)];
      sj.parentIndex = j - 1;
      sj.bindTranslation = {0.0f, j == 0 ? 0.0f : 0.4f, 0.0f};
      skin.joints.push_back(sj);
    }
    skin.vertices.push_back(as::SkinVertexInfluence{.joints = {0, 0, 0, 0}, .weights = {1.0f, 0.0f, 0.0f, 0.0f}});
    return skin;
  };
  auto makeBenchClips4 = []() {
    as::AnimationClipSet set;
    set.clips.push_back(as::AnimationClip{
        .name = "Run",
        .durationSeconds = 1.0f,
        .channels = {as::AnimationChannel{
            .targetKind = as::AnimationTargetKind::SkinJoint,
            .targetJointIndex = 3u,
            .property = as::AnimationProperty::Translation,
            .interpolation = as::AnimationInterpolation::Linear,
            .times = {0.0f, 1.0f},
            .values = {0.0f, 0.4f, 0.0f, 2.0f, 0.4f, 0.0f},
        }},
    });
    set.clips.push_back(as::AnimationClip{
        .name = "PreviewClip",
        .durationSeconds = 1.0f,
        .channels = {as::AnimationChannel{
            .targetKind = as::AnimationTargetKind::SkinJoint,
            .targetJointIndex = 3u,
            .property = as::AnimationProperty::Translation,
            .interpolation = as::AnimationInterpolation::Linear,
            .times = {0.0f, 1.0f},
            .values = {6.0f, 0.4f, 0.0f, 8.0f, 0.4f, 0.0f},
        }},
    });
    return set;
  };

  // 1. 64 roots x 13 parts + 64 socketed props: <= 64 primary evals total across syncSocketAttachments + prepareGpuPalette,
  //    strictly 0 heap allocations in both stages on steady frames, and 0 evals on world-move-only frames!
  {
    InMemoryDevice device;
    constexpr std::uint32_t kChars = 64u;
    constexpr std::uint32_t kParts = 13u;
    constexpr as::AssetId kBaseMesh = 30900u;

    rt::AnimationHost host;
    for (std::uint32_t p = 0; p < kParts; ++p) {
      host.registerMeshResource(kBaseMesh + p, makeBenchSkin4(), std::nullopt,
                                p == 0u ? makeBenchClips4() : as::AnimationClipSet{});
    }

    world::BakedScene scene;
    std::vector<ecs::EntityId> roots;
    std::vector<ecs::EntityId> props;
    roots.reserve(kChars);
    props.reserve(kChars);

    for (std::uint32_t c = 0; c < kChars; ++c) {
      const ecs::EntityId root = scene.world.createEntity();
      REQUIRE(scene.world.add<world::Transform>(root, world::Transform{}).isOk());
      REQUIRE(scene.world.add<world::WorldMatrix>(root, world::WorldMatrix{}).isOk());
      std::array<ecs::EntityId, kParts> parts{};
      for (std::uint32_t p = 0; p < kParts; ++p) {
        const ecs::EntityId pe = scene.world.createEntity();
        REQUIRE(scene.world.add<world::Transform>(pe, world::Transform{}).isOk());
        REQUIRE(scene.world.add<world::WorldMatrix>(pe, world::WorldMatrix{}).isOk());
        REQUIRE(scene.world.add<world::Renderable>(pe, world::Renderable{kBaseMesh + p, std::nullopt}).isOk());
        parts[p] = pe;
      }
      REQUIRE(host.bindCharacterRig(scene, root, parts));
      REQUIRE(host.playAnimation(scene, device, makeGuid(30900u + c), "Run", true, 1.0f, 0.0f, root));

      const ecs::EntityId prop = scene.world.createEntity();
      REQUIRE(scene.world.add<world::Transform>(prop, world::Transform{}).isOk());
      REQUIRE(scene.world.add<world::WorldMatrix>(prop, world::WorldMatrix{}).isOk());
      REQUIRE(host.setSocket(scene, rt::AnimationSocketDesc{.entity = makeGuid(30900u + c), .socketName = "Hand", .jointIndex = 3u}, root));
      REQUIRE(host.attachEntityToSocket(scene, makeGuid(30900u + c), "Hand", makeGuid(31900u + c), root, prop));

      roots.push_back(root);
      props.push_back(prop);
    }

    // Warmup frame: builds socketSyncOrder_ once and warms driverPoseCache_ + GPU palette.
    host.beginFrameStats();
    host.syncSocketAttachments(scene);
    REQUIRE(host.prepareGpuPalette(device) != nullptr);
    const rt::AnimationHostStats warmStats = host.stats();
    CHECK(warmStats.activeRoots == kChars);
    CHECK(warmStats.sharedPaletteParts == kChars * kParts);
    CHECK(warmStats.framePoseEvaluations == kChars);
    CHECK(warmStats.framePoseCacheHits == kChars);
    CHECK(warmStats.activeSocketAttachments == kChars);
    CHECK(warmStats.socketOrderRebuilds == 1u);
    CHECK(warmStats.crowdBakeCount == 0u);

    // 3 steady frames matching RuntimeApplication order (syncSocketAttachments -> prepareGpuPalette):
    // must perform <= 64 primary evals total and strictly 0 heap allocations in BOTH stages!
    for (int f = 0; f < 3; ++f) {
      const std::uint64_t evalsBefore = host.stats().totalPoseEvaluations;
      host.stepAnimations(scene, 0.1f);
      std::size_t syncAllocs = 0u;
      std::size_t paletteAllocs = 0u;
      {
        ScopedHeapAllocCounter counter;
        host.beginFrameStats();
        host.syncSocketAttachments(scene);
        syncAllocs = counter.count();
      }
      {
        ScopedHeapAllocCounter counter;
        REQUIRE(host.prepareGpuPalette(device) != nullptr);
        paletteAllocs = counter.count();
      }
      const rt::AnimationHostStats st = host.stats();
      CHECK(syncAllocs == 0u);
      CHECK(paletteAllocs == 0u);
      CHECK((st.totalPoseEvaluations - evalsBefore) == kChars);
      CHECK(st.framePoseEvaluations == kChars);
      CHECK(st.framePoseCacheHits == kChars);
      CHECK(st.socketOrderRebuilds == 1u);
      CHECK(st.crowdBakeCount == 0u);
    }
    const float propXBeforeMove = scene.world.get<world::Transform>(props[0]).value().localPosition.x;
    CHECK(propXBeforeMove == Catch::Approx(0.6f).margin(1e-3f));

    // World-matrix-only frame (poseVersion unchanged): 0 skeleton evals, 0 allocs, props follow +10 X world shift!
    for (ecs::EntityId r : roots) {
      world::WorldMatrix wm{};
      wm.column3[0] = 10.0f;  // column-major translation X = 10.0
      REQUIRE(scene.world.set<world::WorldMatrix>(r, wm).isOk());
    }
    std::size_t moveAllocs = 0u;
    {
      ScopedHeapAllocCounter counter;
      host.beginFrameStats();
      host.syncSocketAttachments(scene);
      REQUIRE(host.prepareGpuPalette(device) != nullptr);
      moveAllocs = counter.count();
    }
    const rt::AnimationHostStats moveStats = host.stats();
    CHECK(moveAllocs == 0u);
    CHECK(moveStats.framePoseEvaluations == 0u);
    CHECK(moveStats.framePoseCacheHits == kChars);
    CHECK(scene.world.get<world::Transform>(props[0]).value().localPosition.x ==
          Catch::Approx(propXBeforeMove + 10.0f).margin(1e-3f));
  }

  // 2. Two props on one root, 2-hop socket chain (Root -> PropA -> PropB), preview override + gameplay return,
  //    explicit invalidatePoseCache(), and driven-part control ownership refusal!
  {
    InMemoryDevice device;
    constexpr as::AssetId kHeroMesh = 30980u;
    rt::AnimationHost host;
    host.registerMeshResource(kHeroMesh, makeBenchSkin4(), std::nullopt, makeBenchClips4());
    host.registerClipIds(kHeroMesh, {"clip_run", "clip_preview"});

    world::BakedScene scene;
    const ecs::EntityId root = scene.world.createEntity();
    const ecs::EntityId partBody = scene.world.createEntity();
    const ecs::EntityId propA = scene.world.createEntity();
    const ecs::EntityId propB = scene.world.createEntity();
    const ecs::EntityId prop2 = scene.world.createEntity();
    for (const ecs::EntityId e : {root, partBody, propA, propB, prop2}) {
      REQUIRE(scene.world.add<world::Transform>(e, world::Transform{}).isOk());
      REQUIRE(scene.world.add<world::WorldMatrix>(e, world::WorldMatrix{}).isOk());
    }
    REQUIRE(scene.world.add<world::Renderable>(partBody, world::Renderable{kHeroMesh, std::nullopt}).isOk());
    REQUIRE(scene.world.add<world::Renderable>(propA, world::Renderable{kHeroMesh, std::nullopt}).isOk());

    const std::array<ecs::EntityId, 1> rigParts{partBody};
    REQUIRE(host.bindCharacterRig(scene, root, rigParts));

    const as::EntityGuid rootGuid = makeGuid(32901u);
    const as::EntityGuid partGuid = makeGuid(32902u);
    const as::EntityGuid propAGuid = makeGuid(32903u);
    const as::EntityGuid propBGuid = makeGuid(32904u);
    const as::EntityGuid prop2Guid = makeGuid(32905u);

    // Driven-part control ownership: direct playback/pose/stop/preview on rig-owned partBody MUST be refused!
    CHECK_FALSE(host.playAnimation(scene, device, partGuid, "Run", true, 1.0f, 0.0f, partBody));
    CHECK_FALSE(host.playAnimationByClipId(scene, device, partGuid, "clip_run", true, 1.0f, 0.0f, partBody));
    const std::array<rt::PlayAnimationBatchItem, 1> badBatch{rt::PlayAnimationBatchItem{.entity = partGuid, .clipIndex = 0u}};
    const std::array<std::optional<ecs::EntityId>, 1> badRes{partBody};
    CHECK_FALSE(host.playAnimationBatch(scene, device, badBatch, badRes));
    rt::AnimationPoseCommand badPose{.entity = partGuid, .sampleCount = 1u};
    badPose.samples[0] = {.clipIndex = 0u, .timeSeconds = 0.2f, .weight = 1.0f, .looping = true};
    CHECK_FALSE(host.submitAnimationPoses(scene, device, std::span<const rt::AnimationPoseCommand>(&badPose, 1u), badRes));
    rt::AnimationLayeredPoseCommand badLayered{.entity = partGuid, .baseSampleCount = 1u};
    badLayered.baseSamples[0] = {.clipIndex = 0u, .timeSeconds = 0.2f, .weight = 1.0f, .looping = true};
    CHECK_FALSE(host.submitAnimationLayeredPoses(
        scene, device, std::span<const rt::AnimationLayeredPoseCommand>(&badLayered, 1u), badRes));
    CHECK_FALSE(host.stopAnimation(scene, partGuid, partBody));
    CHECK_FALSE(host.sampleClipPreview(scene, device, rt::PreviewSampleRequest{
        .entityGuid = partGuid, .resolvedEntity = partBody, .clipId = "clip_preview", .absoluteTimeSeconds = 0.5f,
        .sessionId = 1u, .documentRevision = 1u, .requestSeq = 1u,
    }).ok);

    // Driving the owning root succeeds; mount 2 props on root/part + nested propB on propA!
    REQUIRE(host.playAnimation(scene, device, rootGuid, "Run", true, 1.0f, 0.0f, root));
    REQUIRE(host.setSocket(scene, rt::AnimationSocketDesc{.entity = rootGuid, .socketName = "RightHand", .jointIndex = 3u}, root));
    rt::AnimationSocketDesc s2{.entity = partGuid, .socketName = "ArmorBadge", .jointIndex = 3u};
    s2.localOffset.translation = {0.5f, 0.0f, 0.0f};
    REQUIRE(host.setSocket(scene, s2, partBody));
    rt::AnimationSocketDesc sPropA{.entity = propAGuid, .socketName = "Tip", .jointIndex = 0u};
    sPropA.localOffset.translation = {1.0f, 0.0f, 0.0f};
    REQUIRE(host.setSocket(scene, sPropA, propA));

    REQUIRE(host.attachEntityToSocket(scene, rootGuid, "RightHand", propAGuid, root, propA));
    REQUIRE(host.attachEntityToSocket(scene, partGuid, "ArmorBadge", prop2Guid, partBody, prop2));
    REQUIRE(host.attachEntityToSocket(scene, propAGuid, "Tip", propBGuid, propA, propB));

    // Step to t=0.5s (Run joint 3 X = 1.0): PropA = 1.0, Prop2 = 1.5, PropB (nested on PropA) = 2.0!
    host.stepAnimations(scene, 0.5f);
    host.beginFrameStats();
    host.syncSocketAttachments(scene);
    REQUIRE(host.prepareGpuPalette(device) != nullptr);
    CHECK(scene.world.get<world::Transform>(propA).value().localPosition.x == Catch::Approx(1.0f).margin(1e-3f));
    CHECK(scene.world.get<world::Transform>(prop2).value().localPosition.x == Catch::Approx(1.5f).margin(1e-3f));
    CHECK(scene.world.get<world::Transform>(propB).value().localPosition.x == Catch::Approx(2.0f).margin(1e-3f));
    // Root evaluated ONCE (shared by PropA, Prop2 on partBody, and prepareGpuPalette), PropA static bind evaluated once.
    CHECK(host.stats().framePoseEvaluations == 2u);
    CHECK(host.stats().framePoseCacheHits >= 2u);

    // Steady frame with 2 props + 2-hop chain must allocate 0 bytes!
    host.stepAnimations(scene, 0.25f);  // t=0.75s -> Run X=1.5
    std::size_t chainAllocs = 0u;
    {
      ScopedHeapAllocCounter counter;
      host.beginFrameStats();
      host.syncSocketAttachments(scene);
      REQUIRE(host.prepareGpuPalette(device) != nullptr);
      chainAllocs = counter.count();
    }
    CHECK(chainAllocs == 0u);
    CHECK(scene.world.get<world::Transform>(propA).value().localPosition.x == Catch::Approx(1.5f).margin(1e-3f));
    CHECK(scene.world.get<world::Transform>(propB).value().localPosition.x == Catch::Approx(2.5f).margin(1e-3f));

    // Preview override replaces both skin & attached props; clearClipPreview returns cleanly to gameplay pose!
    host.beginFrameStats();
    const rt::PreviewSampleOutcome pvOut = host.sampleClipPreview(scene, device, rt::PreviewSampleRequest{
        .entityGuid = rootGuid, .resolvedEntity = root, .clipId = "clip_preview", .absoluteTimeSeconds = 0.5f,
        .looping = false, .sessionId = 7u, .documentRevision = 1u, .requestSeq = 1u,
    });
    REQUIRE(pvOut.ok);
    const std::uint32_t evalsAfterSample = host.stats().framePoseEvaluations;
    host.syncSocketAttachments(scene);
    REQUIRE(host.prepareGpuPalette(device) != nullptr);
    CHECK(host.stats().framePoseEvaluations == evalsAfterSample);  // Reused preview cache with 0 extra evals!
    CHECK(scene.world.get<world::Transform>(propA).value().localPosition.x == Catch::Approx(7.0f).margin(1e-3f));
    CHECK(scene.world.get<world::Transform>(propB).value().localPosition.x == Catch::Approx(8.0f).margin(1e-3f));

    host.clearClipPreview(scene, root);
    host.beginFrameStats();
    host.syncSocketAttachments(scene);
    REQUIRE(host.prepareGpuPalette(device) != nullptr);
    CHECK(scene.world.get<world::Transform>(propA).value().localPosition.x == Catch::Approx(1.5f).margin(1e-3f));
    CHECK(scene.world.get<world::Transform>(propB).value().localPosition.x == Catch::Approx(2.5f).margin(1e-3f));

    // Explicit invalidatePoseCache() forces fresh re-evaluation on next query (ready for future physics/IK writers).
    host.beginFrameStats();
    host.invalidatePoseCache(partBody);  // Invalidating a part invalidates its owning rig root!
    host.syncSocketAttachments(scene);
    REQUIRE(host.prepareGpuPalette(device) != nullptr);
    CHECK(host.stats().framePoseEvaluations == 1u);
    CHECK(host.stats().framePoseCacheHits >= 2u);
  }
}

TEST_CASE("AnimationHost composes rigid-body child animations with live parent WorldMatrix",
          "[runtime][animation_host][rigid_parent]") {
  InMemoryDevice device;
  constexpr as::AssetId kRigidMesh = 29100u;
  as::AnimationClipSet set;
  set.clips.push_back(makeRigidMoveXClip("Slide", 2.0f, 0.0f, 4.0f));  // local X = 2*t

  rt::AnimationHost host;
  host.registerMeshResource(kRigidMesh, std::nullopt, std::nullopt, std::move(set));

  world::BakedScene scene;
  const as::EntityGuid parentGuid = makeGuid(9101u);
  const as::EntityGuid childGuid = makeGuid(9102u);
  auto created = ecs::createEntities(scene.world, std::array<as::EntityGuid, 2>{parentGuid, childGuid});
  REQUIRE(created.isOk());
  scene.entities = std::move(created.value());
  const ecs::EntityId parent = scene.entities.find(parentGuid).value();
  const ecs::EntityId child = scene.entities.find(childGuid).value();

  // Parent at (30, -3.5, 20) rotated +90 deg around Y (local +X maps to world -Z).
  world::Transform parentTr{};
  parentTr.localPosition = {30.0f, -3.5f, 20.0f};
  parentTr.localEulerAnglesRadians = {0.0f, 1.57079632679f, 0.0f};
  const std::array<float, 16> parentWm = {
      0.0f, 0.0f, -1.0f, 0.0f,
      0.0f, 1.0f,  0.0f, 0.0f,
      1.0f, 0.0f,  0.0f, 0.0f,
      30.0f, -3.5f, 20.0f, 1.0f,
  };
  REQUIRE(scene.world.add<world::Transform>(parent, parentTr).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(parent, world::toWorldMatrix(parentWm)).isOk());
  REQUIRE(scene.world.add<world::Transform>(child, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(child, world::toWorldMatrix(parentWm)).isOk());
  REQUIRE(scene.world.add<world::Renderable>(child, world::Renderable{kRigidMesh, std::nullopt}).isOk());

  const std::array<rt::SceneNodeParentLink, 1> links{rt::SceneNodeParentLink{childGuid, parentGuid}};
  host.registerSceneHierarchy(scene, links);

  // 1. Pose submission at t=1.0s -> local X = +2.0 -> rotated +90 deg Y -> world (30, -3.5, 18.0).
  const rt::AnimationPoseCommand poseCmd{
      .entity = childGuid,
      .sampleCount = 1u,
      .samples = {rt::AnimationPoseSample{.clipIndex = 0u, .timeSeconds = 1.0f, .weight = 1.0f, .looping = true}},
  };
  REQUIRE(host.submitAnimationPoses(scene, device, std::span<const rt::AnimationPoseCommand>(&poseCmd, 1u)));
  auto wm = world::toColumnMajor(scene.world.get<world::WorldMatrix>(child).value());
  CHECK(wm[12] == Catch::Approx(30.0f).margin(1e-3f));
  CHECK(wm[13] == Catch::Approx(-3.5f).margin(1e-3f));
  CHECK(wm[14] == Catch::Approx(18.0f).margin(1e-3f));

  // 2. Parent moves vertically (e.g. tide rising to -2.4m) while child holds pose -> syncSocketAttachments composes cleanly with 0 allocs!
  std::array<float, 16> raisedWm = parentWm;
  raisedWm[13] = -2.4f;
  parentTr.localPosition.y = -2.4f;
  REQUIRE(scene.world.set<world::Transform>(parent, parentTr).isOk());
  REQUIRE(scene.world.set<world::WorldMatrix>(parent, world::toWorldMatrix(raisedWm)).isOk());
  {
    ScopedHeapAllocCounter counter;
    host.syncSocketAttachments(scene);
    CHECK(counter.count() == 0u);
  }
  wm = world::toColumnMajor(scene.world.get<world::WorldMatrix>(child).value());
  CHECK(wm[12] == Catch::Approx(30.0f).margin(1e-3f));
  CHECK(wm[13] == Catch::Approx(-2.4f).margin(1e-3f));
  CHECK(wm[14] == Catch::Approx(18.0f).margin(1e-3f));
}

TEST_CASE("Spec 0332 R2: AnimationHost dual-half prevJointPaletteOffset advance, pause sync, rig parts & zero allocs",
          "[runtime][animation_host][motion_vectors]") {
  InMemoryDevice device;
  constexpr as::AssetId kPrimaryMesh = 33201u;
  constexpr as::AssetId kPartMesh = 33202u;

  as::SkinAssetData skin;
  as::SkinJoint j0{};
  j0.name = "Root";
  j0.parentIndex = -1;
  as::SkinJoint j1{};
  j1.name = "Tip";
  j1.parentIndex = 0;
  skin.joints = {j0, j1};
  skin.vertices.push_back(as::SkinVertexInfluence{.joints = {1, 0, 0, 0}, .weights = {1.0f, 0.0f, 0.0f, 0.0f}});

  as::AnimationClipSet clips;
  clips.clips.push_back(as::AnimationClip{
      .name = "Run",
      .durationSeconds = 1.0f,
      .channels = {as::AnimationChannel{
          .targetKind = as::AnimationTargetKind::SkinJoint,
          .targetJointIndex = 1u,
          .property = as::AnimationProperty::Translation,
          .interpolation = as::AnimationInterpolation::Linear,
          .times = {0.0f, 1.0f},
          .values = {0.0f, 0.0f, 0.0f, 2.0f, 0.0f, 0.0f},
      }},
  });

  rt::AnimationHost host;
  host.registerMeshResource(kPrimaryMesh, skin, std::nullopt, clips);
  host.registerMeshResource(kPartMesh, skin, std::nullopt, {});

  world::BakedScene scene;
  const as::EntityGuid rootGuid = makeGuid(33210u);
  const as::EntityGuid partGuid = makeGuid(33211u);
  auto created = ecs::createEntities(scene.world, std::array<as::EntityGuid, 2>{rootGuid, partGuid});
  REQUIRE(created.isOk());
  scene.entities = std::move(created.value());
  const ecs::EntityId root = scene.entities.find(rootGuid).value();
  const ecs::EntityId part = scene.entities.find(partGuid).value();

  REQUIRE(scene.world.add<world::Transform>(root, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(root, world::WorldMatrix{}).isOk());
  REQUIRE(scene.world.add<world::Transform>(part, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(part, world::WorldMatrix{}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(root, world::Renderable{kPrimaryMesh, std::nullopt}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(part, world::Renderable{kPartMesh, std::nullopt}).isOk());

  const std::array<ecs::EntityId, 1> rigParts{part};
  REQUIRE(host.bindCharacterRig(scene, root, rigParts));
  REQUIRE(host.playAnimation(scene, device, rootGuid, "Run", true, 1.0f, 0.0f, root));

  // Frame 0 (first allocation): history invalidated -> prev == curr.
  auto* buf = host.prepareGpuPalette(device);
  REQUIRE(buf != nullptr);
  const auto b0 = host.skinBindingForEntity(root);
  const auto p0 = host.skinBindingForEntity(part);
  REQUIRE(b0.skinBuffer != nullptr);
  REQUIRE(p0.skinBuffer != nullptr);
  CHECK(b0.prevJointPaletteOffset == b0.jointPaletteOffset);
  CHECK(p0.prevJointPaletteOffset == p0.jointPaletteOffset);

  // Frame 1 (advance): flips dynamic half -> prev points to Frame 0's exact untouched matrices, curr != prev!
  host.stepAnimations(scene, 0.25f);
  std::size_t steadyAllocs = 0u;
  {
    ScopedHeapAllocCounter counter;
    REQUIRE(host.prepareGpuPalette(device) == buf);
    steadyAllocs = counter.count();
  }
  CHECK(steadyAllocs == 0u);
  const auto b1 = host.skinBindingForEntity(root);
  const auto p1 = host.skinBindingForEntity(part);
  CHECK(b1.prevJointPaletteOffset == b0.jointPaletteOffset);
  CHECK(b1.jointPaletteOffset != b1.prevJointPaletteOffset);
  CHECK(p1.prevJointPaletteOffset == p0.jointPaletteOffset);
  CHECK(p1.jointPaletteOffset == b1.jointPaletteOffset);

  // Verify Frame 0 matrix still resides intact at b1.prevJointPaletteOffset while Frame 1 resides at b1.jointPaletteOffset.
  const auto* mats = static_cast<const rt::SkinMatrix3x4*>(buf->mappedData());
  REQUIRE(mats != nullptr);
  CHECK(mats[b1.prevJointPaletteOffset + 1u].row0[3] == Catch::Approx(0.0f).margin(1e-3f));
  CHECK(mats[b1.jointPaletteOffset + 1u].row0[3] == Catch::Approx(0.5f).margin(1e-3f));

  // Frame 2 (paused, no stepAnimations): prepareGpuPalette syncs prev == curr so paused character emits zero velocity!
  REQUIRE(host.prepareGpuPalette(device) == buf);
  const auto b2 = host.skinBindingForEntity(root);
  const auto p2 = host.skinBindingForEntity(part);
  CHECK(b2.prevJointPaletteOffset == b2.jointPaletteOffset);
  CHECK(p2.prevJointPaletteOffset == p2.jointPaletteOffset);
}
