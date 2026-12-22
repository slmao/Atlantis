// Regression tests covering Atlantis runtime review fixes A1-A5:
//   A1: Deferred/Forward capture drains GPU before writing shared GPU skin palette buffer.
//   A2: Scene captures (captureFrameData / captureImage) filter inactive meshes and lights identically to runFrame().
//   A3: Non-looping short clips ending mid-cross-fade clear blend state and settle cleanly to pure end-frame pose.
//   A4: Same-scene mesh resource unregistration compacts static crowd palette host/GPU usage without corrupting survivors.
//   A5: Crowd cache retention is decoupled from active-frame usage (16->17->1->17 and 1 playing + 16 stopped).

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/cook.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/device.h>
#include <atlantis/runtime/animation_host.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/runtime_application.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>
#include <atlantis/world/ecs/world_components.h>
#include <atlantis/world/renderable.h>
#include <atlantis/world/scene_instantiation.h>

#include "png_codec.h"

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <random>
#include <string>
#include <vector>

namespace {

namespace as = atlantis::asset_system;
namespace fs = std::filesystem;
namespace rt = atlantis::runtime;
namespace world = atlantis::world;
namespace ecs = atlantis::world::ecs;

[[nodiscard]] as::EntityGuid makeGuid(std::uint32_t group, std::uint32_t seq) {
  char text[40];
  std::snprintf(text, sizeof(text), "251f%04x-0000-4000-8000-%012u", group, seq);
  const auto parsed = as::parseEntityGuid(text);
  REQUIRE(parsed.isOk());
  return parsed.value();
}

[[nodiscard]] as::SkinAssetData makeTwoJointSkin(as::AssetId meshAsset) {
  as::SkinAssetData skin;
  skin.meshAssetId = meshAsset;
  skin.joints.push_back(as::SkinJoint{.name = "Root", .parentIndex = -1});
  as::SkinJoint tip{.name = "Tip", .parentIndex = 0, .bindTranslation = {0.0f, 1.0f, 0.0f}};
  tip.inverseBindMatrix[13] = -1.0f;
  skin.joints.push_back(tip);
  skin.vertices = {
      as::SkinVertexInfluence{{0, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      as::SkinVertexInfluence{{0, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      as::SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      as::SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
  };
  return skin;
}

[[nodiscard]] as::AnimationClip makeLinearTipXClip(std::string name, float duration, float startX, float endX) {
  return as::AnimationClip{
      .name = std::move(name),
      .durationSeconds = duration,
      .channels = {as::AnimationChannel{
          .targetKind = as::AnimationTargetKind::SkinJoint,
          .targetJointIndex = 1,
          .property = as::AnimationProperty::Translation,
          .interpolation = as::AnimationInterpolation::Linear,
          .times = {0.0f, duration},
          .values = {startX, 1.0f, 0.0f, endX, 1.0f, 0.0f},
      }},
  };
}

[[nodiscard]] float readJoint1TranslationX(const rt::AnimationHost& host, ecs::EntityId entity) {
  const auto binding = host.skinBindingForEntity(entity);
  REQUIRE(binding.skinBuffer != nullptr);
  auto* paletteBuf = host.jointPaletteBuffer();
  REQUIRE(paletteBuf != nullptr);
  const auto* mapped = static_cast<const rt::SkinMatrix3x4*>(paletteBuf->mappedData());
  REQUIRE(mapped != nullptr);
  REQUIRE(binding.jointPaletteOffset + 1u < host.jointPaletteCapacityJoints());
  // Row-major 3x4 affine matrix: row0 = [m00, m01, m02, tx].
  return mapped[binding.jointPaletteOffset + 1u].row0[3];
}

[[nodiscard]] std::unique_ptr<atlantis::rhi::Device> createTestVulkanDevice() {
  atlantis::vulkan_backend::DeviceCreateParams params{};
  params.enableValidationLayers = true;
  params.applicationName = "Atlantis Animation Correctness Test";
  auto dev = atlantis::vulkan_backend::createDevice(params);
  REQUIRE(dev.isOk());
  return std::move(dev.value());
}

[[nodiscard]] std::uint8_t maxRgbDiff(const atlantis::image_regression::DecodedPng& a,
                                      const atlantis::image_regression::DecodedPng& b) {
  REQUIRE(a.pixels.width == b.pixels.width);
  REQUIRE(a.pixels.height == b.pixels.height);
  REQUIRE(a.pixels.rgba8.size() == b.pixels.rgba8.size());
  std::uint8_t maxDiff = 0;
  for (std::size_t i = 0; i + 3 < a.pixels.rgba8.size(); i += 4) {
    for (std::size_t c = 0; c < 3; ++c) {
      const int diff = std::abs(static_cast<int>(a.pixels.rgba8[i + c]) - static_cast<int>(b.pixels.rgba8[i + c]));
      maxDiff = std::max(maxDiff, static_cast<std::uint8_t>(diff));
    }
  }
  return maxDiff;
}

}  // namespace

TEST_CASE("AnimationHost A3: non-looping short clip ending mid-cross-fade settles to pure end pose (1 and 17 entities)",
          "[runtime][gpu][animation]") {
  auto device = createTestVulkanDevice();
  const as::AssetId meshAsset = 0x251a3001ULL;

  for (const std::uint32_t entityCount : {1u, 17u}) {
    INFO("entityCount=" << entityCount);
    world::BakedScene scene;
    rt::AnimationHost host;

    as::AnimationClipSet clips;
    clips.clips.push_back(makeLinearTipXClip("Walk", 1.0f, 0.0f, 2.0f));
    clips.clips.push_back(makeLinearTipXClip("Attack", 0.125f, 0.0f, 10.0f));
    host.registerMeshResource(meshAsset, makeTwoJointSkin(meshAsset), std::nullopt, std::move(clips));

    std::vector<ecs::EntityId> entities;
    std::vector<as::EntityGuid> guids;
    entities.reserve(entityCount);
    guids.reserve(entityCount);
    for (std::uint32_t i = 0; i < entityCount; ++i) {
      const ecs::EntityId e = scene.world.createEntity();
      REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{meshAsset, std::nullopt}).isOk());
      entities.push_back(e);
      guids.push_back(makeGuid(0x00a3u, i + 1u));
      REQUIRE(host.playAnimation(scene, *device, guids.back(), "Walk", true, 1.0f, 0.0f, e));
    }
    host.stepAnimations(scene, 0.2f);
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);

    // Case 1: cross-fade from looping Walk to 0.125s non-looping Attack with 0.5s blend, then step 0.125s.
    for (std::uint32_t i = 0; i < entityCount; ++i) {
      REQUIRE(host.playAnimation(scene, *device, guids[i], "Attack", false, 1.0f, 0.5f, entities[i]));
    }
    host.stepAnimations(scene, 0.125f);
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);

    // Step again without issuing a new clip: must NOT remain stuck at ~25% blended pose.
    host.stepAnimations(scene, 0.5f);
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    for (std::uint32_t i = 0; i < entityCount; ++i) {
      const auto st = host.animationStateForEntity(scene, guids[i], entities[i]);
      REQUIRE(st.has_value());
      CHECK_FALSE(st->playing);
      CHECK(st->timeSeconds == Catch::Approx(0.125f).margin(1e-5f));
      CHECK(readJoint1TranslationX(host, entities[i]) == Catch::Approx(10.0f).margin(1e-4f));
    }

    // Case 2: restart Walk, then PlayBatch Attack starting near end (0.10s) with 0.5s blend and step past end in 1 step.
    std::vector<rt::PlayAnimationBatchItem> batch;
    std::vector<std::optional<ecs::EntityId>> resolved;
    batch.reserve(entityCount);
    resolved.reserve(entityCount);
    for (std::uint32_t i = 0; i < entityCount; ++i) {
      REQUIRE(host.playAnimation(scene, *device, guids[i], "Walk", true, 1.0f, 0.0f, entities[i]));
      batch.push_back(rt::PlayAnimationBatchItem{guids[i], 1u, 0.10f, 1.0f, 0.5f, false, true});
      resolved.push_back(entities[i]);
    }
    host.stepAnimations(scene, 0.3f);
    REQUIRE(host.playAnimationBatch(scene, *device, batch, resolved));
    host.stepAnimations(scene, 0.05f);  // crosses 0.125s in one step
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    for (std::uint32_t i = 0; i < entityCount; ++i) {
      const auto st = host.animationStateForEntity(scene, guids[i], entities[i]);
      REQUIRE(st.has_value());
      CHECK_FALSE(st->playing);
      CHECK(readJoint1TranslationX(host, entities[i]) == Catch::Approx(10.0f).margin(1e-4f));
    }
  }
}

TEST_CASE("AnimationHost A4: 100-cycle same-scene mesh eviction reclaims static palette without corrupting survivors",
          "[runtime][gpu][animation]") {
  auto device = createTestVulkanDevice();
  world::BakedScene scene;
  rt::AnimationHost host;

  constexpr std::uint32_t kCrowd = rt::AnimationHost::kCrowdPoseCacheThreshold + 1u;  // 17
  const as::AssetId keepMesh = 0x251a4001ULL;
  as::AnimationClipSet keepClips;
  keepClips.clips.push_back(makeLinearTipXClip("KeepPose", 0.5f, 3.0f, 5.0f));
  host.registerMeshResource(keepMesh, makeTwoJointSkin(keepMesh), std::nullopt, std::move(keepClips));

  std::vector<ecs::EntityId> keepEntities;
  std::vector<as::EntityGuid> keepGuids;
  for (std::uint32_t i = 0; i < kCrowd; ++i) {
    const ecs::EntityId e = scene.world.createEntity();
    REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{keepMesh, std::nullopt}).isOk());
    keepEntities.push_back(e);
    keepGuids.push_back(makeGuid(0x00a4u, i + 1u));
    REQUIRE(host.playAnimation(scene, *device, keepGuids.back(), "KeepPose", true, 1.0f, 0.0f, e));
  }
  host.stepAnimations(scene, 0.25f);  // midway -> X == 4.0
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  const std::size_t keepOnlyStaticJoints = host.staticPaletteJointCount();
  REQUIRE(keepOnlyStaticJoints > 0u);
  REQUIRE(host.crowdCachedMeshCount() == 1u);

  std::uint32_t peakCapAfterWarmup = 0u;
  for (std::uint32_t cycle = 0; cycle < 100u; ++cycle) {
    const as::AssetId tempMesh = 0x251a4100ULL + cycle;
    as::AnimationClipSet tempClips;
    tempClips.clips.push_back(makeLinearTipXClip("TempPose", 0.5f, 20.0f, 30.0f));
    host.registerMeshResource(tempMesh, makeTwoJointSkin(tempMesh), std::nullopt, std::move(tempClips));

    std::vector<ecs::EntityId> tempEntities;
    tempEntities.reserve(kCrowd);
    for (std::uint32_t i = 0; i < kCrowd; ++i) {
      const ecs::EntityId e = scene.world.createEntity();
      REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{tempMesh, std::nullopt}).isOk());
      tempEntities.push_back(e);
      const as::EntityGuid g = makeGuid(0x1000u + cycle, i + 1u);
      REQUIRE(host.playAnimation(scene, *device, g, "TempPose", true, 1.0f, 0.0f, e));
    }
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    CHECK(host.crowdCachedMeshCount() == 2u);
    CHECK(host.staticPaletteJointCount() == keepOnlyStaticJoints * 2u);
    if (cycle == 1u) peakCapAfterWarmup = host.jointPaletteCapacityJoints();
    if (cycle > 1u) CHECK(host.jointPaletteCapacityJoints() == peakCapAfterWarmup);

    // Evict temp mesh and destroy its entities (matching RuntimeApplication mesh eviction).
    for (const ecs::EntityId e : tempEntities) {
      host.removeEntity(e);
      REQUIRE(scene.world.destroyEntity(e).isOk());
    }
    host.unregisterMeshResource(tempMesh);
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    CHECK(host.crowdCachedMeshCount() == 1u);
    CHECK(host.staticPaletteJointCount() == keepOnlyStaticJoints);

    // Surviving keepMesh entities must never read corrupted poses from evicted tempMesh (20..30).
    CHECK(readJoint1TranslationX(host, keepEntities.front()) == Catch::Approx(4.0f).margin(0.2f));
    CHECK(readJoint1TranslationX(host, keepEntities.back()) == Catch::Approx(4.0f).margin(0.2f));
  }
  CHECK(host.jointPaletteCapacityJoints() == peakCapAfterWarmup);
  CHECK(host.crowdBakeCount() == 101u);  // 1 keep + 100 unique temp meshes
}

TEST_CASE("AnimationHost A5: crowd cache retention is decoupled from active usage (16->17->1->17 and 1 playing + 16 stopped)",
          "[runtime][gpu][animation]") {
  auto device = createTestVulkanDevice();
  const as::AssetId meshAsset = 0x251a5001ULL;
  // Off-grid time halfway between 60 Hz sample 0 (t=0, X=0) and sample 1 (t=1/60, X=0.1667): exact continuous X=0.083333.
  constexpr float kMidSampleTime = 0.5f / 60.0f;
  constexpr float kExpectedExactX = kMidSampleTime * 10.0f;

  // Reference: standalone single hero evaluated continuously at kMidSampleTime.
  float referenceSingleHeroX = 0.0f;
  {
    world::BakedScene refScene;
    rt::AnimationHost refHost;
    as::AnimationClipSet clips;
    clips.clips.push_back(makeLinearTipXClip("Slide", 1.0f, 0.0f, 10.0f));
    refHost.registerMeshResource(meshAsset, makeTwoJointSkin(meshAsset), std::nullopt, std::move(clips));
    const ecs::EntityId hero = refScene.world.createEntity();
    REQUIRE(refScene.world.add<world::Renderable>(hero, world::Renderable{meshAsset, std::nullopt}).isOk());
    const as::EntityGuid g = makeGuid(0x00a5u, 1u);
    REQUIRE(refHost.playAnimation(refScene, *device, g, "Slide", true, 1.0f, 0.0f, hero));
    refHost.stepAnimations(refScene, kMidSampleTime);
    REQUIRE(refHost.prepareGpuPalette(*device) != nullptr);
    referenceSingleHeroX = readJoint1TranslationX(refHost, hero);
    CHECK(referenceSingleHeroX == Catch::Approx(kExpectedExactX).margin(1e-5f));
  }

  // Scenario 1: 16 -> 17 -> 1 -> 17 transition.
  {
    world::BakedScene scene;
    rt::AnimationHost host;
    as::AnimationClipSet clips;
    clips.clips.push_back(makeLinearTipXClip("Slide", 1.0f, 0.0f, 10.0f));
    host.registerMeshResource(meshAsset, makeTwoJointSkin(meshAsset), std::nullopt, std::move(clips));

    std::vector<ecs::EntityId> entities;
    std::vector<as::EntityGuid> guids;
    const auto spawnAndPlay = [&](std::uint32_t count) {
      for (std::uint32_t i = 0; i < count; ++i) {
        const ecs::EntityId e = scene.world.createEntity();
        REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{meshAsset, std::nullopt}).isOk());
        const as::EntityGuid g = makeGuid(0x01a5u, static_cast<std::uint32_t>(guids.size() + 1u));
        entities.push_back(e);
        guids.push_back(g);
        const rt::PlayAnimationBatchItem item{g, 0u, kMidSampleTime, 1.0f, 0.0f, true, true};
        const std::optional<ecs::EntityId> optE = e;
        REQUIRE(host.playAnimationBatch(scene, *device, std::span(&item, 1), std::span(&optE, 1)));
      }
    };

    // 16 playing: continuous, not baked.
    spawnAndPlay(16u);
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    CHECK(host.crowdCachedMeshCount() == 0u);
    CHECK(host.crowdBakeCount() == 0u);
    CHECK(readJoint1TranslationX(host, entities.front()) == Catch::Approx(referenceSingleHeroX).margin(1e-5f));

    // 17 playing: bakes once and switches active crowd to 60 Hz cache.
    spawnAndPlay(1u);
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    CHECK(host.crowdCachedMeshCount() == 1u);
    CHECK(host.crowdBakeCount() == 1u);
    const float crowdQuantizedX = readJoint1TranslationX(host, entities.front());
    CHECK(std::fabs(crowdQuantizedX - referenceSingleHeroX) > 0.05f);

    // Drop back to 1 playing: cache stays retained, but hero immediately recovers exact continuous sampling.
    while (entities.size() > 1u) {
      const ecs::EntityId e = entities.back();
      entities.pop_back();
      host.removeEntity(e);
      REQUIRE(scene.world.destroyEntity(e).isOk());
    }
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    CHECK(host.crowdCachedMeshCount() == 1u);
    CHECK(readJoint1TranslationX(host, entities.front()) == Catch::Approx(referenceSingleHeroX).margin(1e-5f));

    // Grow back to 17 playing: reuses retained cache with zero re-bake.
    spawnAndPlay(16u);
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    CHECK(host.crowdBakeCount() == 1u);
  }

  // Scenario 2: 1 playing + 16 stopped -> does NOT trigger crowd cache and preserves exact hero precision.
  {
    world::BakedScene scene;
    rt::AnimationHost host;
    as::AnimationClipSet clips;
    clips.clips.push_back(makeLinearTipXClip("Slide", 1.0f, 0.0f, 10.0f));
    host.registerMeshResource(meshAsset, makeTwoJointSkin(meshAsset), std::nullopt, std::move(clips));

    std::vector<ecs::EntityId> entities;
    std::vector<as::EntityGuid> guids;
    for (std::uint32_t i = 0; i < 17u; ++i) {
      const ecs::EntityId e = scene.world.createEntity();
      REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{meshAsset, std::nullopt}).isOk());
      const as::EntityGuid g = makeGuid(0x02a5u, i + 1u);
      entities.push_back(e);
      guids.push_back(g);
      const rt::PlayAnimationBatchItem item{g, 0u, kMidSampleTime, 1.0f, 0.0f, true, true};
      const std::optional<ecs::EntityId> optE = e;
      REQUIRE(host.playAnimationBatch(scene, *device, std::span(&item, 1), std::span(&optE, 1)));
    }
    for (std::uint32_t i = 1; i < 17u; ++i) {
      REQUIRE(host.stopAnimation(scene, guids[i], entities[i]));
    }
    REQUIRE(host.prepareGpuPalette(*device) != nullptr);
    CHECK(host.crowdCachedMeshCount() == 0u);
    CHECK(readJoint1TranslationX(host, entities.front()) == Catch::Approx(referenceSingleHeroX).margin(1e-5f));
  }
}

void runCaptureCorrectnessCheck(rt::RenderPath renderPath) {
  const std::string tag = (renderPath == rt::RenderPath::Deferred) ? "deferred" : "forward";
  std::random_device rd;
  char suffix[24];
  std::snprintf(suffix, sizeof(suffix), "%08x%08x", rd(), rd());
  const fs::path tmpDir = fs::temp_directory_path() / ("atlantis_anim_cap_fix_" + tag + "_" + std::string(suffix));
  std::error_code ec;
  fs::remove_all(tmpDir, ec);
  REQUIRE(fs::create_directories(tmpDir, ec));
  struct DirCleanup {
    fs::path dir;
    ~DirCleanup() {
      std::error_code rmEc;
      fs::remove_all(dir, rmEc);
    }
  } cleanup{tmpDir};

  const auto writeBytes = [](const fs::path& p, std::span<const std::byte> data) {
    std::ofstream out(p, std::ios::binary);
    REQUIRE(out.is_open());
    out.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    REQUIRE(out.good());
  };
  const auto writeText = [](const fs::path& p, const std::string& text) {
    std::ofstream out(p, std::ios::binary);
    REQUIRE(out.is_open());
    out.write(text.data(), static_cast<std::streamsize>(text.size()));
    REQUIRE(out.good());
  };

  const std::string quadSrc =
      "atlantis_static_mesh_source_version: 3\n"
      "vertex_count: 4\n"
      "index_count: 6\n"
      "vertex: -0.5 0.0 0.0 1.0 0.25 0.2 0.0 0.0 0.0 0.0 1.0\n"
      "vertex: 0.5 0.0 0.0 1.0 0.25 0.2 1.0 0.0 0.0 0.0 1.0\n"
      "vertex: 0.5 1.0 0.0 0.2 0.85 1.0 1.0 1.0 0.0 0.0 1.0\n"
      "vertex: -0.5 1.0 0.0 0.2 0.85 1.0 0.0 1.0 0.0 0.0 1.0\n"
      "index: 0 1 2\n"
      "index: 0 2 3\n";
  const fs::path quadSrcPath = tmpDir / "quad.mesh.txt";
  writeText(quadSrcPath, quadSrc);

  const as::AssetGuid skinMeshGuid = as::parseAssetGuid("251e0000-0000-4000-8000-000000000001").value();
  const as::AssetGuid propMeshGuid = as::parseAssetGuid("251e0000-0000-4000-8000-000000000002").value();
  const as::AssetGuid sceneGuid = as::parseAssetGuid("251e0000-0000-4000-8000-000000000003").value();
  const fs::path skinMeshPath = tmpDir / "hero.amesh";
  const fs::path skinMetaPath = tmpDir / "hero.amesh.meta.txt";
  const fs::path propMeshPath = tmpDir / "prop.amesh";
  const fs::path propMetaPath = tmpDir / "prop.amesh.meta.txt";
  REQUIRE(as::cookStaticMesh(quadSrcPath.string(), "meshes/hero.mesh.txt", skinMeshGuid, skinMeshPath.string(),
                             skinMetaPath.string())
              .isOk());
  REQUIRE(as::cookStaticMesh(quadSrcPath.string(), "meshes/prop.mesh.txt", propMeshGuid, propMeshPath.string(),
                             propMetaPath.string())
              .isOk());

  const auto encodedSkin = as::encodeSkinArtifact(makeTwoJointSkin(as::assetKey(skinMeshGuid)));
  REQUIRE(encodedSkin.isOk());
  writeBytes(fs::path(skinMeshPath.string() + ".askin"), encodedSkin.value());

  as::AnimationClipSet skinClips;
  skinClips.clips.push_back(makeLinearTipXClip("Wave", 1.0f, 0.0f, 1.5f));
  skinClips.clips.push_back(makeLinearTipXClip("Idle", 1.0f, 0.0f, 0.0f));
  const auto encodedClips = as::encodeAnimationArtifact(skinClips);
  REQUIRE(encodedClips.isOk());
  writeBytes(fs::path(skinMeshPath.string() + ".aanim"), encodedClips.value());

  const as::EntityGuid heroGuid = as::parseEntityGuid("251e0000-0000-4000-8000-000000000101").value();
  const as::EntityGuid propGuid = as::parseEntityGuid("251e0000-0000-4000-8000-000000000102").value();
  const as::EntityGuid pointLightGuid = as::parseEntityGuid("251e0000-0000-4000-8000-000000000104").value();

  const std::string sceneSrc =
      "atlantis_scene_source_version: 7\n"
      "node_count: 5\n"
      "active_camera: 5\n"
      "node: node_id=1 guid=251e0000-0000-4000-8000-000000000101 parent=none position=-0.9 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=251e0000-0000-4000-8000-000000000001\n"
      "node: node_id=2 guid=251e0000-0000-4000-8000-000000000102 parent=none position=0.9 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=251e0000-0000-4000-8000-000000000002\n"
      "node: node_id=3 guid=251e0000-0000-4000-8000-000000000103 parent=none position=0.0 3.0 3.0 rotation=-0.5 0.0 0.0 scale=1.0 1.0 1.0 light=directional color=1.0 1.0 1.0 intensity=1.0\n"
      "node: node_id=4 guid=251e0000-0000-4000-8000-000000000104 parent=none position=0.9 0.5 1.2 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 light=point color=0.2 1.0 0.2 intensity=8.0 range=6.0\n"
      "node: node_id=5 guid=251e0000-0000-4000-8000-000000000105 parent=none position=0.0 0.5 3.6 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n";
  const auto cookedScene = as::cookSceneSource(sceneSrc, sceneGuid);
  REQUIRE(cookedScene.isOk());
  const fs::path sceneArtPath = tmpDir / "scene.ascene";
  const fs::path sceneMetaPath = tmpDir / "scene.ascene.meta.txt";
  REQUIRE(as::writeCookedScene(cookedScene.value(), sceneArtPath.string(), sceneMetaPath.string()).isOk());

  const std::vector<as::AssetCatalogRecord> records = {
      as::AssetCatalogRecord{
          .guid = skinMeshGuid,
          .assetId = as::assetKey(skinMeshGuid),
          .type = as::CatalogAssetType::Mesh,
          .source = as::CatalogSourceId{as::CatalogRoot::Assets, "meshes/hero.mesh.txt", ""},
          .artifact = "hero.amesh",
          .metadata = "hero.amesh.meta.txt",
          .artifactSchema = as::kMeshArtifactSchemaVersion,
          .tool = std::string(as::kImporterVersion),
      },
      as::AssetCatalogRecord{
          .guid = propMeshGuid,
          .assetId = as::assetKey(propMeshGuid),
          .type = as::CatalogAssetType::Mesh,
          .source = as::CatalogSourceId{as::CatalogRoot::Assets, "meshes/prop.mesh.txt", ""},
          .artifact = "prop.amesh",
          .metadata = "prop.amesh.meta.txt",
          .artifactSchema = as::kMeshArtifactSchemaVersion,
          .tool = std::string(as::kImporterVersion),
      },
      as::AssetCatalogRecord{
          .guid = sceneGuid,
          .assetId = as::assetKey(sceneGuid),
          .type = as::CatalogAssetType::Scene,
          .source = as::CatalogSourceId{as::CatalogRoot::Assets, "scenes/scene.scene.txt", ""},
          .artifact = "scene.ascene",
          .metadata = "scene.ascene.meta.txt",
          .artifactSchema = as::kSceneArtifactSchemaVersion,
          .tool = std::string(as::kSceneCookerVersion),
      },
  };
  const fs::path catalogPath = tmpDir / "asset_catalog.txt";
  writeText(catalogPath, as::serializeAssetCatalog(records));

  rt::BootstrapConfig cfg{};
  cfg.applicationName = "Atlantis A1+A2 Capture Test (" + tag + ")";
  cfg.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;
  cfg.assetCatalogPath = catalogPath.generic_string();
  cfg.sceneAsset = sceneGuid;
  cfg.environmentArtifactPath = ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH;
  cfg.environmentMetadataPath = ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH;
  cfg.renderPath = renderPath;
  if (renderPath == rt::RenderPath::Deferred) {
    cfg.deferredShaderDirectory = (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  }

  auto appResult = rt::createRuntimeApplication(cfg);
  REQUIRE(appResult.isOk());
  rt::RuntimeApplication app = std::move(appResult.value());

  // Warm up skin palette buffer (no further reallocations), play Wave, and draw initial frame.
  REQUIRE(app.playAnimation(heroGuid, "Wave", true, 1.0f, 0.0f));
  app.runFrame();
  REQUIRE(app.shouldContinue());

  const auto capturePng = [&](const std::string& name) {
    const fs::path outPath = tmpDir / (tag + "_" + name + ".png");
    const auto res = app.captureImage(outPath.string());
    REQUIRE(res.isOk());
    const auto decoded = atlantis::image_regression::decodePng(outPath);
    REQUIRE(decoded.isOk());
    return decoded.value();
  };

  const auto imgT0 = capturePng("t0");

  // A1: Immediately submit normal frame -> advance animation -> capture without intervening runFrame().
  app.runFrame();
  REQUIRE(app.shouldContinue());
  app.stepAnimations(0.55f);
  const auto imgT1Direct = capturePng("t1_direct");
  const auto imgT1Ref = capturePng("t1_ref");
  CHECK(maxRgbDiff(imgT0, imgT1Direct) > 16u);
  CHECK(maxRgbDiff(imgT1Direct, imgT1Ref) == 0u);

  // Cross-fade mid-flight directly before capture as well.
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(app.playAnimation(heroGuid, "Idle", true, 1.0f, 0.5f));
  app.stepAnimations(0.25f);
  const auto imgBlendDirect = capturePng("blend_direct");
  const auto imgBlendRef = capturePng("blend_ref");
  CHECK(maxRgbDiff(imgBlendDirect, imgBlendRef) == 0u);

  // A2: Inactive static mesh, inactive skinned mesh, and inactive point light must be filtered from captureFrameData & captureImage.
  const auto frameDataAll = app.captureFrameData();
  REQUIRE(frameDataAll.isOk());
  CHECK(frameDataAll.value().drawItemCount == 2u);
  CHECK(frameDataAll.value().pointLights.size() == 1u);
  const auto imgActiveAll = capturePng("active_all");

  REQUIRE(app.setEntityActive(propGuid, false, 0u).isOk());
  const auto frameDataNoProp = app.captureFrameData();
  REQUIRE(frameDataNoProp.isOk());
  CHECK(frameDataNoProp.value().drawItemCount == 1u);
  const auto imgNoProp = capturePng("inactive_prop");
  CHECK(maxRgbDiff(imgActiveAll, imgNoProp) > 16u);

  REQUIRE(app.setEntityActive(pointLightGuid, false, 0u).isOk());
  const auto frameDataNoLight = app.captureFrameData();
  REQUIRE(frameDataNoLight.isOk());
  CHECK(frameDataNoLight.value().pointLights.empty());

  REQUIRE(app.setEntityActive(heroGuid, false, 0u).isOk());
  const auto frameDataEmpty = app.captureFrameData();
  REQUIRE(frameDataEmpty.isOk());
  CHECK(frameDataEmpty.value().drawItemCount == 0u);
  const auto imgEmpty = capturePng("inactive_all");
  CHECK(maxRgbDiff(imgNoProp, imgEmpty) > 16u);

  // Re-activating restores draw items, point light, and identical rendered capture.
  REQUIRE(app.setEntityActive(propGuid, true, 0u).isOk());
  REQUIRE(app.setEntityActive(pointLightGuid, true, 0u).isOk());
  REQUIRE(app.setEntityActive(heroGuid, true, 0u).isOk());
  const auto frameDataRestored = app.captureFrameData();
  REQUIRE(frameDataRestored.isOk());
  CHECK(frameDataRestored.value().drawItemCount == 2u);
  CHECK(frameDataRestored.value().pointLights.size() == 1u);
  const auto imgRestored = capturePng("restored_all");
  CHECK(maxRgbDiff(imgActiveAll, imgRestored) == 0u);

  // Spec 0271 A0 R4: stepping 60 ticks while hero is inactive must freeze its animation time and visual pose.
  const auto heroStateBeforePause = app.animationState(heroGuid);
  REQUIRE(heroStateBeforePause.has_value());
  REQUIRE(app.setEntityActive(heroGuid, false, 0u).isOk());
  for (int i = 0; i < 60; ++i) app.stepAnimations(1.0f / 60.0f);
  const auto heroStatePaused = app.animationState(heroGuid);
  REQUIRE(heroStatePaused.has_value());
  CHECK(heroStatePaused->timeSeconds == Catch::Approx(heroStateBeforePause->timeSeconds).margin(1e-5f));
  REQUIRE(app.setEntityActive(heroGuid, true, 0u).isOk());
  const auto imgAfterPauseResume = capturePng("after_pause_resume");
  CHECK(maxRgbDiff(imgActiveAll, imgAfterPauseResume) == 0u);

  // Spec 0285 A6 R4 (Forward + Deferred): masked upper-body overlay + pre-IBM socket prop sync zero-lag capture parity.
  REQUIRE(app.setAnimationBoneMask(1u, std::array<float, 2>{0.0f, 1.0f}));
  rt::AnimationSocketDesc tipSock{};
  tipSock.entity = heroGuid;
  tipSock.socketName = "TipSocket";
  tipSock.jointIndex = 1u;
  tipSock.localOffset.translation = {0.0f, 0.25f, 0.0f};
  REQUIRE(app.setAnimationSocket(tipSock));
  REQUIRE(app.attachEntityToAnimationSocket(heroGuid, "TipSocket", propGuid));

  rt::AnimationLayeredPoseCommand layeredCmd{};
  layeredCmd.entity = heroGuid;
  layeredCmd.baseSampleCount = 1u;
  layeredCmd.baseSamples[0] = rt::AnimationPoseSample{.clipIndex = 1u, .timeSeconds = 0.0f, .weight = 1.0f, .looping = true};  // Idle
  layeredCmd.overlaySampleCount = 1u;
  layeredCmd.overlayMaskId = 1u;
  layeredCmd.overlayWeight = 1.0f;
  layeredCmd.overlaySamples[0] = rt::AnimationPoseSample{.clipIndex = 0u, .timeSeconds = 0.5f, .weight = 1.0f, .looping = true};  // Wave
  REQUIRE(app.submitAnimationLayeredPoses(std::span<const rt::AnimationLayeredPoseCommand>(&layeredCmd, 1u)));

  // Capture immediately without an intervening runFrame(): socket prop & masked overlay must sync with 0-frame lag.
  const auto imgLayeredDirect = capturePng("a6_layered_socket_direct");
  const auto imgLayeredRef = capturePng("a6_layered_socket_ref");
  CHECK(maxRgbDiff(imgLayeredDirect, imgLayeredRef) == 0u);
  const auto sockPose = app.animationSocketPose(heroGuid, "TipSocket");
  REQUIRE(sockPose.has_value());
  REQUIRE(sockPose->valid);
  world::access::BulkTransformValue propSyncedTr{};
  REQUIRE(app.getEntityTransformsBatch(std::span<const as::EntityGuid>(&propGuid, 1u),
                                       std::span<world::access::BulkTransformValue>(&propSyncedTr, 1u)).isOk());
  CHECK(propSyncedTr.localPosition[0] == Catch::Approx(sockPose->transform.localPosition.x).margin(1e-3f));
  CHECK(propSyncedTr.localPosition[1] == Catch::Approx(sockPose->transform.localPosition.y).margin(1e-3f));
  REQUIRE(app.attachEntityToAnimationSocket(as::EntityGuid{}, "", propGuid));

  REQUIRE(app.shutdown() == rt::RuntimeExitReason::Success);
}

TEST_CASE("AnimationHost A0 R5 (GPU): skinned prevSpeed and A->B->C zero-pop interrupt blend",
          "[runtime][gpu][animation][a0]") {
  auto device = createTestVulkanDevice();
  constexpr as::AssetId kMesh = 27105u;
  const as::EntityGuid guid = makeGuid(271u, 5u);

  world::BakedScene scene;
  const ecs::EntityId entity = scene.world.createEntity();
  REQUIRE(scene.world.add<world::Transform>(entity, world::Transform{}).isOk());
  REQUIRE(scene.world.add<world::WorldMatrix>(entity, world::WorldMatrix{}).isOk());
  REQUIRE(scene.world.add<world::Renderable>(entity, world::Renderable{kMesh, std::nullopt}).isOk());

  as::AnimationClipSet set;
  set.clips.push_back(makeLinearTipXClip("A", 4.0f, 0.0f, 4.0f));      // X(t) = t
  set.clips.push_back(makeLinearTipXClip("B", 4.0f, 10.0f, 14.0f));    // X(t) = 10 + t
  set.clips.push_back(makeLinearTipXClip("C", 4.0f, -10.0f, -6.0f));   // X(t) = -10 + t

  rt::AnimationHost host;
  host.registerMeshResource(kMesh, makeTwoJointSkin(kMesh), std::nullopt, std::move(set));

  // A at 0.5x for 2.0s -> A.time = 1.0s (X = 1.0).
  REQUIRE(host.playAnimation(scene, *device, guid, "A", true, 0.5f, 0.0f, entity));
  host.stepAnimations(scene, 2.0f);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(readJoint1TranslationX(host, entity) == Catch::Approx(1.0f).margin(1e-4f));

  // Blend A (0.5x) -> B (2.0x) over 1.0s; advance 0.5s (alpha = 0.5):
  // A advances 0.25s -> 1.25s (X = 1.25), B advances 1.0s (X = 11.0) -> midpoint = 6.125.
  REQUIRE(host.playAnimation(scene, *device, guid, "B", true, 2.0f, 1.0f, entity));
  host.stepAnimations(scene, 0.5f);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  const float xBeforeInterrupt = readJoint1TranslationX(host, entity);
  CHECK(xBeforeInterrupt == Catch::Approx(6.125f).margin(1e-4f));

  // Interrupt A->B mid-blend into C (1.0x) over 1.0s: zero pop at interrupt instant.
  REQUIRE(host.playAnimation(scene, *device, guid, "C", true, 1.0f, 1.0f, entity));
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(readJoint1TranslationX(host, entity) == Catch::Approx(xBeforeInterrupt).margin(1e-4f));

  // Midpoint of frozen -> C: lerp(6.125, C(0.5)=-9.5, 0.5) = -1.6875.
  host.stepAnimations(scene, 0.5f);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(readJoint1TranslationX(host, entity) == Catch::Approx(-1.6875f).margin(1e-4f));

  // End of blend: pure C(1.0) = -9.0.
  host.stepAnimations(scene, 0.5f);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(readJoint1TranslationX(host, entity) == Catch::Approx(-9.0f).margin(1e-4f));

  host.clear();
  (void)device->waitIdle();
}

TEST_CASE("AnimationHost A1 R4 (GPU): two-stage multi-part sharing, Tier-1 reuse, Tier-2 remap, dynamic attach/detach, and ClipId",
          "[runtime][gpu][animation][a1]") {
  auto device = createTestVulkanDevice();
  constexpr as::AssetId kBodyMesh = 27210u;
  constexpr as::AssetId kArmorMesh = 27211u;
  constexpr as::AssetId kCapeMesh = 27212u;
  constexpr as::AssetId kCloakMesh = 27213u;

  const auto bodySkin = makeTwoJointSkin(kBodyMesh);
  const auto armorSkin = makeTwoJointSkin(kArmorMesh);
  const auto cloakSkin = makeTwoJointSkin(kCloakMesh);

  // Tier-2 skin: reversed joint order [Tip (parent 1), Root (parent -1)] + distinct IBM X offset (-0.5).
  as::SkinAssetData capeSkin;
  capeSkin.meshAssetId = kCapeMesh;
  as::SkinJoint capeTip{.name = "Tip", .parentIndex = 1, .bindTranslation = {0.0f, 1.0f, 0.0f}};
  capeTip.inverseBindMatrix[12] = -0.5f;
  capeTip.inverseBindMatrix[13] = -1.0f;
  as::SkinJoint capeRoot{.name = "Root", .parentIndex = -1};
  capeSkin.joints = {capeTip, capeRoot};
  capeSkin.vertices = bodySkin.vertices;

  as::AnimationClipSet set;
  set.clips.push_back(makeLinearTipXClip("Idle", 4.0f, 0.0f, 0.0f));
  set.clips.push_back(makeLinearTipXClip("Walk", 4.0f, 0.0f, 4.0f));

  rt::AnimationHost host;
  host.registerMeshResource(kBodyMesh, bodySkin, std::nullopt, set);
  host.registerClipIds(kBodyMesh, {"clip_idle", "clip_walk"});
  host.registerMeshResource(kArmorMesh, armorSkin, std::nullopt, {});
  host.registerMeshResource(kCapeMesh, capeSkin, std::nullopt, {});
  host.registerMeshResource(kCloakMesh, cloakSkin, std::nullopt, {});

  world::BakedScene scene;
  auto makeEntity = [&](std::optional<as::AssetId> mesh) {
    const ecs::EntityId e = scene.world.createEntity();
    REQUIRE(scene.world.add<world::Transform>(e, world::Transform{}).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(e, world::WorldMatrix{}).isOk());
    if (mesh.has_value()) {
      REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{*mesh, std::nullopt}).isOk());
    }
    return e;
  };

  // Two independent character instances, each driven by a non-Renderable root driving 3 parts.
  const ecs::EntityId root1 = makeEntity(std::nullopt);
  const ecs::EntityId body1 = makeEntity(kBodyMesh);
  const ecs::EntityId armor1 = makeEntity(kArmorMesh);
  const ecs::EntityId cape1 = makeEntity(kCapeMesh);
  const ecs::EntityId cloak1 = makeEntity(kCloakMesh);

  const ecs::EntityId root2 = makeEntity(std::nullopt);
  const ecs::EntityId body2 = makeEntity(kBodyMesh);
  const ecs::EntityId armor2 = makeEntity(kArmorMesh);
  const ecs::EntityId cape2 = makeEntity(kCapeMesh);

  const std::array<ecs::EntityId, 3> parts1{body1, armor1, cape1};
  const std::array<ecs::EntityId, 3> parts2{body2, armor2, cape2};
  REQUIRE(host.bindCharacterRig(scene, root1, parts1));
  REQUIRE(host.bindCharacterRig(scene, root2, parts2));
  CHECK(host.characterRigCount() == 2u);

  const as::EntityGuid gRoot1 = makeGuid(272u, 1u);
  const as::EntityGuid gRoot2 = makeGuid(272u, 2u);
  REQUIRE(host.playAnimationByClipId(scene, *device, gRoot1, "clip_walk", true, 1.0f, 0.0f, root1));
  REQUIRE(host.playAnimationByClipId(scene, *device, gRoot2, "clip_walk", true, 2.0f, 0.0f, root2));

  host.stepAnimations(scene, 1.0f);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);

  // Stage 1 evaluates skeleton pose ONCE per character (2 total, not 6 for 6 parts!).
  CHECK(host.lastEvaluatedPoseCount() == 2u);
  // Tier-1 identical skins (Body + Armor on both characters) share GPU palette slices (4 parts).
  CHECK(host.lastSharedPalettePartCount() == 4u);

  const auto bBody1 = host.skinBindingForEntity(body1);
  const auto bArmor1 = host.skinBindingForEntity(armor1);
  const auto bCape1 = host.skinBindingForEntity(cape1);
  REQUIRE(bBody1.skinBuffer != nullptr);
  REQUIRE(bArmor1.skinBuffer != nullptr);
  REQUIRE(bCape1.skinBuffer != nullptr);
  CHECK(bBody1.jointPaletteOffset == bArmor1.jointPaletteOffset);
  CHECK(bCape1.jointPaletteOffset != bBody1.jointPaletteOffset);

  // Character 1 at t=1.0s (1x speed) -> Tip X = 1.0; Character 2 at t=2.0s (2x speed) -> Tip X = 2.0.
  CHECK(readJoint1TranslationX(host, body1) == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(readJoint1TranslationX(host, armor1) == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(readJoint1TranslationX(host, body2) == Catch::Approx(2.0f).margin(1e-4f));

  // Tier-2 Cape joint 0 is Tip with IBM tx = -0.5, so global(1.0) * IBM(-0.5) => tx = 0.5!
  const auto* mapped = static_cast<const rt::SkinMatrix3x4*>(host.jointPaletteBuffer()->mappedData());
  REQUIRE(mapped != nullptr);
  CHECK(mapped[bCape1.jointPaletteOffset + 0u].row0[3] == Catch::Approx(0.5f).margin(1e-4f));

  // Dynamic part detach + attach must not restart Character 1's animator clock.
  host.removeEntity(armor1);
  CHECK(host.skinBindingForEntity(armor1).skinBuffer == nullptr);
  REQUIRE(host.addCharacterRigPart(scene, root1, cloak1));
  host.stepAnimations(scene, 0.5f);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  const auto st1 = host.animationStateForEntity(scene, gRoot1, root1);
  REQUIRE(st1.has_value());
  CHECK(st1->timeSeconds == Catch::Approx(1.5f).margin(1e-4f));
  CHECK(host.skinBindingForEntity(cloak1).jointPaletteOffset == host.skinBindingForEntity(body1).jointPaletteOffset);
  CHECK(readJoint1TranslationX(host, cloak1) == Catch::Approx(1.5f).margin(1e-4f));

  host.clear();
  (void)device->waitIdle();
}

TEST_CASE("AnimationHost A2 R1 (GPU): isolated skinned multi-part Clip Preview, bindPose, stale filter, and clean restore",
          "[runtime][gpu][animation][a2]") {
  auto device = createTestVulkanDevice();
  constexpr as::AssetId kBodyMesh = 27410u;
  constexpr as::AssetId kArmorMesh = 27411u;

  as::AnimationClipSet set;
  set.clips.push_back(makeLinearTipXClip("Walk", 4.0f, 0.0f, 4.0f));  // Tip X(t) = t

  rt::AnimationHost host;
  host.registerMeshResource(kBodyMesh, makeTwoJointSkin(kBodyMesh), std::nullopt, std::move(set));
  host.registerClipIds(kBodyMesh, {"clip_walk"});
  host.registerMeshResource(kArmorMesh, makeTwoJointSkin(kArmorMesh), std::nullopt, {});

  world::BakedScene scene;
  auto makeEntity = [&](std::optional<as::AssetId> mesh) {
    const ecs::EntityId e = scene.world.createEntity();
    REQUIRE(scene.world.add<world::Transform>(e, world::Transform{}).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(e, world::WorldMatrix{}).isOk());
    if (mesh.has_value()) REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{*mesh, std::nullopt}).isOk());
    return e;
  };

  const ecs::EntityId root = makeEntity(std::nullopt);
  const ecs::EntityId body = makeEntity(kBodyMesh);
  const ecs::EntityId armor = makeEntity(kArmorMesh);
  const std::array<ecs::EntityId, 2> parts{body, armor};
  REQUIRE(host.bindCharacterRig(scene, root, parts));

  const as::EntityGuid gRoot = makeGuid(274u, 1u);
  REQUIRE(host.playAnimationByClipId(scene, *device, gRoot, "clip_walk", true, 1.0f, 0.0f, root));
  host.stepAnimations(scene, 1.0f);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(readJoint1TranslationX(host, body) == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(readJoint1TranslationX(host, armor) == Catch::Approx(1.0f).margin(1e-4f));

  // Scrub preview to t=3.25s -> both parts share single evaluated preview palette at X=3.25, returning joint positions.
  const auto pv = host.sampleClipPreview(scene, *device, rt::PreviewSampleRequest{
      .entityGuid = gRoot, .resolvedEntity = root, .clipId = "clip_walk",
      .absoluteTimeSeconds = 3.25f, .sessionId = 42u, .documentRevision = 3u, .requestSeq = 5u,
  });
  REQUIRE(pv.ok);
  REQUIRE(pv.jointWorldPositions.size() == 2u);
  REQUIRE(pv.jointParents == std::vector<std::int32_t>{-1, 0});
  CHECK(pv.jointWorldPositions[1][0] == Catch::Approx(3.25f).margin(1e-4f));
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(host.lastEvaluatedPoseCount() == 1u);
  CHECK(host.skinBindingForEntity(body).jointPaletteOffset == host.skinBindingForEntity(armor).jointPaletteOffset);
  CHECK(readJoint1TranslationX(host, body) == Catch::Approx(3.25f).margin(1e-4f));

  // Bind-pose toggle evaluates exact bind pose (Tip X=0.0).
  const auto pvBind = host.sampleClipPreview(scene, *device, rt::PreviewSampleRequest{
      .entityGuid = gRoot, .resolvedEntity = root, .bindPose = true,
      .sessionId = 42u, .documentRevision = 3u, .requestSeq = 6u,
  });
  REQUIRE(pvBind.ok);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(readJoint1TranslationX(host, body) == Catch::Approx(0.0f).margin(1e-4f));

  // Gameplay animator clock stayed untouched at t=1.0s; clearing preview restores gameplay GPU palette cleanly.
  CHECK(host.animationStateForEntity(scene, gRoot, root)->timeSeconds == Catch::Approx(1.0f).margin(1e-4f));
  host.clearClipPreview(scene, root);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(readJoint1TranslationX(host, body) == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(readJoint1TranslationX(host, armor) == Catch::Approx(1.0f).margin(1e-4f));

  host.clear();
  (void)device->waitIdle();
}

TEST_CASE("AnimationHost A6 R4 (GPU): 16->17->1->17 crowd threshold and 1 dynamic layered hero + 1000 crowd coexistence",
          "[runtime][gpu][animation][a6]") {
  auto device = createTestVulkanDevice();
  constexpr as::AssetId kSharedMesh = 28301u;

  as::AnimationClipSet set;
  set.clips.push_back(makeLinearTipXClip("Idle", 1.0f, 0.0f, 0.0f));
  set.clips.push_back(makeLinearTipXClip("Run", 1.0f, 0.0f, 4.0f));
  set.clips.push_back(makeLinearTipXClip("Wave", 1.0f, 10.0f, 12.0f));

  rt::AnimationHost host;
  host.registerMeshResource(kSharedMesh, makeTwoJointSkin(kSharedMesh), std::nullopt, std::move(set));
  REQUIRE(host.setBoneMask(7u, std::array<float, 2>{0.0f, 1.0f}));

  world::BakedScene scene;
  auto spawnUnit = [&](std::uint32_t seq, float x) {
    const ecs::EntityId e = scene.world.createEntity();
    world::Transform tr{};
    tr.localPosition = {x, 0.0f, 0.0f};
    REQUIRE(scene.world.add<world::Transform>(e, tr).isOk());
    REQUIRE(scene.world.add<world::WorldMatrix>(e, world::WorldMatrix{
        .column0 = {1, 0, 0, 0}, .column1 = {0, 1, 0, 0}, .column2 = {0, 0, 1, 0}, .column3 = {x, 0.0f, 0.0f, 1.0f}}).isOk());
    REQUIRE(scene.world.add<world::Renderable>(e, world::Renderable{kSharedMesh, std::nullopt}).isOk());
    return std::pair{e, makeGuid(283u, seq)};
  };

  // Phase 1: 16 -> 17 -> 1 -> 17 threshold transitions on shared mesh.
  std::vector<std::pair<ecs::EntityId, as::EntityGuid>> units;
  units.reserve(1001u);
  for (std::uint32_t i = 0; i < 16u; ++i) {
    units.push_back(spawnUnit(i + 1u, static_cast<float>(i)));
    REQUIRE(host.playAnimation(scene, *device, units.back().second, "Run", true, 1.0f, 0.0f, units.back().first));
  }
  host.stepAnimations(scene, 0.25f);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(host.crowdCachedMeshCount() == 0u);

  units.push_back(spawnUnit(17u, 17.0f));
  REQUIRE(host.playAnimation(scene, *device, units.back().second, "Run", true, 1.0f, 0.0f, units.back().first));
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(host.crowdCachedMeshCount() == 1u);

  for (std::uint32_t i = 1u; i < 17u; ++i) {
    host.removeEntity(units[i].first);
    REQUIRE(scene.world.destroyEntity(units[i].first).isOk());
  }
  units.resize(1u);
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);
  CHECK(host.crowdCachedMeshCount() == 1u);

  // Phase 2: 1,000 simple crowd units + 1 dynamic masked-overlay hero with socket on the SAME mesh!
  const auto [hero, heroGuid] = units[0];
  rt::AnimationSocketDesc sock{};
  sock.entity = heroGuid;
  sock.socketName = "HandSocket";
  sock.jointIndex = 1u;
  sock.localOffset.translation = {0.0f, 0.5f, 0.0f};
  REQUIRE(host.setSocket(scene, sock, hero));

  std::vector<rt::PlayAnimationBatchItem> crowdBatch;
  std::vector<std::optional<ecs::EntityId>> crowdResolved;
  crowdBatch.reserve(1000u);
  crowdResolved.reserve(1000u);
  for (std::uint32_t i = 0; i < 1000u; ++i) {
    auto u = spawnUnit(100u + i, static_cast<float>(i % 32));
    units.push_back(u);
    crowdBatch.push_back(rt::PlayAnimationBatchItem{
        .entity = u.second, .clipIndex = 1u, .startTimeSeconds = static_cast<float>(i % 20) * 0.05f,
        .speed = 1.0f, .blendDurationSeconds = 0.0f, .loop = true, .restartIfSameClip = true});
    crowdResolved.push_back(u.first);
  }
  REQUIRE(host.playAnimationBatch(scene, *device, crowdBatch, crowdResolved));

  rt::AnimationLayeredPoseCommand heroCmd{};
  heroCmd.entity = heroGuid;
  heroCmd.baseSampleCount = 1u;
  heroCmd.baseSamples[0] = rt::AnimationPoseSample{.clipIndex = 1u, .timeSeconds = 0.25f, .weight = 1.0f, .looping = true};
  heroCmd.overlaySampleCount = 1u;
  heroCmd.overlayMaskId = 7u;
  heroCmd.overlayWeight = 1.0f;
  heroCmd.overlaySamples[0] = rt::AnimationPoseSample{.clipIndex = 2u, .timeSeconds = 0.5f, .weight = 1.0f, .looping = true};
  REQUIRE(host.submitAnimationLayeredPoses(scene, *device, std::span<const rt::AnimationLayeredPoseCommand>(&heroCmd, 1u),
                                           std::array<std::optional<ecs::EntityId>, 1>{hero}));
  REQUIRE(host.prepareGpuPalette(*device) != nullptr);

  // All 1,000 crowd entities hit the static 60 Hz cache; ONLY the 1 dynamic hero evaluates dynamically!
  CHECK(host.crowdCachedMeshCount() == 1u);
  CHECK(host.lastEvaluatedPoseCount() == 1u);
  CHECK(readJoint1TranslationX(host, hero) == Catch::Approx(11.0f).margin(1e-4f));
  const auto heroSockPose = host.evaluateSocketWorldPose(scene, heroGuid, "HandSocket", hero);
  REQUIRE(heroSockPose.has_value());
  CHECK(heroSockPose->transform.localPosition.x == Catch::Approx(11.0f).margin(1e-4f));
  CHECK(heroSockPose->transform.localPosition.y == Catch::Approx(1.5f).margin(1e-4f));

  host.clear();
  (void)device->waitIdle();
}

TEST_CASE("RuntimeApplication A1+A2 (Forward): capture drains GPU before skin palette and filters inactive entities",
          "[runtime][gpu][capture][animation]") {
  runCaptureCorrectnessCheck(rt::RenderPath::Forward);
}

#ifdef ATLANTIS_DEFERRED_FRAME
TEST_CASE("RuntimeApplication A1+A2 (Deferred): capture drains GPU before skin palette and filters inactive entities",
          "[runtime][gpu][capture][animation]") {
  runCaptureCorrectnessCheck(rt::RenderPath::Deferred);
}
#endif
