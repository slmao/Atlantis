#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/load_texture.h>
#include <atlantis/profile_recorder.h>
#include <atlantis/cli/command.h>
#include <atlantis/cli/invocation.h>
#include <atlantis/connection/json.h>
#include <atlantis/connection/text.h>
#include <atlantis/remote/remote_client.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/remote/remote_server.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/exit_reason.h>
#include <atlantis/runtime/runtime_application.h>
#include <atlantis/runtime/runtime_control_host.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/schema.h>
#include <atlantis/world/access/runtime_world_access.h>
#include <atlantis/world/light.h>
#include <atlantis/world/renderable.h>
#include <atlantis/world/ecs/world_components.h>
#include <atlantis/world/scene_instantiation.h>
#include <atlantis/world/transform.h>
#include <atlantis/world/world_matrix.h>

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <memory>
#include <optional>
#include <random>
#include <span>
#include <sstream>
#include <string>
#include <string_view>
#include <tuple>
#include <utility>
#include <variant>
#include <vector>

#include <catch2/catch_test_macros.hpp>

#include "png_codec.h"
#include "../../src/runtime/editor_attachment.h"
#include "vulkan_debug_utils.h"  // Plan 0059 M5: the debug-name observer
#include "../../src/runtime/benchmark_run.h"
#include "../../src/runtime/benchmark_variants.h"
#include "../../src/runtime/src/mesh_preview.h"
#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/planar_reflection.h>

// Plan 0013 Section D10: links Atlantis::RuntimeHost directly (never
// atlantis_runtime, which this test does not invoke as a subprocess) and
// reuses RuntimeApplication's own public API exactly as main.cpp does,
// with a bounded loop instead of an unbounded one. No CLI flag, no
// environment variable, no test-only constructor parameter is added to
// RuntimeApplication, BootstrapConfig, or atlantis_runtime's own
// main.cpp -- the bounded, deterministic exit comes purely from calling
// the already-public shutdown() method after a fixed number of
// runFrame() calls.
//
// This is the first gpu-labeled test in this repository that creates a
// real, visible OS window during an automated ctest run -- every prior
// GPU-required test is offscreen-only. Disclosed, deliberate consequence
// of Spec 0013's own approved design.

using atlantis::runtime::BootstrapConfig;
using atlantis::runtime::createRuntimeApplication;
using atlantis::runtime::FrameLightingData;
using atlantis::runtime::RuntimeApplication;
using atlantis::runtime::RuntimeExitReason;
using atlantis::runtime::RuntimeSmokeTestAccess;  // Plan 0056 M6/M7
using atlantis::world::BakedScene;
using atlantis::world::Light;
using atlantis::world::LightKind;
using atlantis::world::Transform;
using atlantis::world::WorldMatrix;
namespace ecs = atlantis::world::ecs;

// Plan 0014 Section D-Step 6: the one narrowly-scoped friend
// RuntimeApplication declares for this test only (see
// runtime_application.h's own comment) -- reads world_'s own
// renderableEntities() count, no new public API. Plan 0015 Section
// D2/D10: world_ is std::optional<World>; runFrame() has already run
// by the time this is called (below), so it is guaranteed populated.
//
// Plan 0022 Section M3: extends this same, already-existing,
// already-approved friend struct with two more narrow accessors --
// never a new friend declaration, never a new public API on
// RuntimeApplication itself (runtime_application.h's own `friend struct
// RuntimeSmokeTestAccess;` is already generic; granting this struct one
// more static method needs no header change at all). `worldAccess()`
// exposes the running app's Runtime World operation boundary (Spec 0052,
// Plan 0052 P9/P10), so the test edits the live Runtime World exactly as a
// client does -- commands submitted between frames, applied by runFrame(),
// observed as events -- never through the scene's ECS directly, never a
// second, test-private instance, and never a duplicated scene-load or
// frame-loop path. `lightingPayloadBytes()` reads the real
// `cameraBuffer_`'s own mapped bytes directly -- a host-visible,
// host-coherent read the app's own real frame writes into every frame
// (Spec 0022's own confirmed HOST_COHERENT contract) -- so this is a
// safe, ordinary CPU read of memory the app already owns and keeps
// current, not a new synchronization primitive.
namespace atlantis::runtime {

// Independently pins the real byte offset runtime_application.cpp's own
// construction establishes (createBuffer()'s own sizeof(float) * 32 +
// sizeof(FrameLightingData) size, and the cameraData + 32 write) --
// derived here from first principles (two 4x4 float matrices: view,
// then projection), not copied from that file's own expression, so a
// real drift between the two fails to *compile* here, not silently
// reads the wrong bytes.
constexpr std::size_t kLightingByteOffset = 2 * 16 * sizeof(float);  // 2 matrices, 16 floats each
static_assert(kLightingByteOffset == 128);
static_assert(kLightingByteOffset == sizeof(float) * 32, "must match runtime_application.cpp's own real offset");
// Plan 0027 Milestone 9 fix: 304 is FrameLightingData's own end offset,
// not cameraBuffer_'s own total size any more -- the buffer grew to 592
// bytes (the light-space tail, ADR-0072 D-1/P5), unaffected here since
// CameraMatrices/FrameLightingData/CameraWorldPositionData themselves
// stay byte-for-byte unmodified.
// Plan 0040 M1 window: 304 -> 2224 (4 -> 64 point lights); the shader
// side catches up in Milestone 2.
static_assert(kLightingByteOffset + sizeof(FrameLightingData) == 2224);

// Plan 0023 Milestone 2 (ADR-0062's own Accepted Amendment): independently
// pins the new tail region's own real byte offset -- derived here from
// first principles (the same 128-byte camera region plus
// FrameLightingData's own real sizeof), not copied from
// runtime_application.cpp's own `cameraData + 32 + 44` expression, so a
// real drift between the two fails to *compile* here.
constexpr std::size_t kCameraWorldPositionByteOffset = kLightingByteOffset + sizeof(FrameLightingData);
static_assert(kCameraWorldPositionByteOffset == 2224);
// Plan 0027 Milestone 9 fix: 320 is CameraWorldPositionData's own end
// offset, not cameraBuffer_'s own total size any more -- see the
// identical note on kLightingByteOffset's own static_assert above.
// Plan 0040 M1: 320 -> 2240.
static_assert(kCameraWorldPositionByteOffset + sizeof(CameraWorldPositionData) == 2240);

struct RuntimeSmokeTestAccess {
  static std::size_t renderableEntityCount(RuntimeApplication& app) {
    return collectRenderables(*app.scene_).size();
  }

  static void enableMarqueePolicyFixture(RuntimeApplication& app) { app.viewportVisibilityEnabled_ = true; }

  static connection::ViewportRectangleRequest fullMarquee(const RuntimeApplication& app) {
    const auto camera = collectActiveCamera(*app.scene_);
    REQUIRE(camera);
    REQUIRE(app.liveView_.lastSeenExtent);
    const auto extent = *app.liveView_.lastSeenExtent;
    return {app.visibilityStamp(), {camera->worldMatrix, camera->camera.fovYRadians,
             camera->camera.nearZ, camera->camera.farZ}, extent.width, extent.height,
            {0, 0, extent.width - 1, extent.height - 1}};
  }

  static void replaceMarqueeFixtureHandle(RuntimeApplication& app, const asset_system::EntityGuid& guid) {
    auto& world = app.scene_->world;
    const auto before = app.scene_->entities.find(guid);
    REQUIRE(before);
    const auto mesh = world.get<atlantis::world::Renderable>(*before);
    const auto matrix = world.get<atlantis::world::WorldMatrix>(*before);
    REQUIRE(mesh.isOk());
    REQUIRE(matrix.isOk());
    REQUIRE(world.destroyEntity(*before).isOk());
    const auto after = world.createEntity();
    REQUIRE(after != *before);
    REQUIRE(world.add(after, mesh.value()).isOk());
    REQUIRE(world.add(after, matrix.value()).isOk());
  }

  static void giveMarqueeFixtureNodes(RuntimeApplication& app, std::size_t count) {
    std::vector<asset_system::EntityGuid> guids(count);
    for (std::size_t i = 0; i < count; ++i) {
      auto& bytes = guids[i].bytes;
      bytes[0] = std::byte{0x15};
      bytes[14] = static_cast<std::byte>((i >> 8) & 0xff);
      bytes[15] = static_cast<std::byte>(i & 0xff);
    }
    auto created = world::ecs::createEntities(app.scene_->world, guids);
    REQUIRE(created.isOk());
    app.scene_->entities = std::move(created.value());
  }

  // Plan 0028 Milestone 2: one GPU Mesh/Material resource per distinct
  // AssetId, regardless of how many entities reference it -- reads the
  // same private maps runFrame()'s own DrawItem loop already uses.
  static std::size_t meshResourceMapSize(const RuntimeApplication& app) { return app.meshResourceMap_.size(); }
  static std::size_t materialResourceMapSize(const RuntimeApplication& app) { return app.materialResourceMap_.size(); }

  static bool hasMesh(const RuntimeApplication& app, atlantis::asset_system::AssetId mesh) {
    return app.meshResourceMap_.contains(mesh);
  }
  static bool hasIncompletePreview(const RuntimeApplication& app) { return static_cast<bool>(app.incompleteMeshPreview_); }
  static connection::assets::MeshPreviewResult failPreviewCompletion(
      RuntimeApplication& app, const BootstrapConfig& config, const atlantis::asset_system::StaticMeshAssetData& mesh,
      const atlantis::asset_system::AssetGuid& guid) {
    return app.previewMeshWithCompletion(config, guid, mesh, [](atlantis::rhi::Device&) {
      return atlantis::Result<std::monostate, atlantis::rhi::SubmitError>::Err(atlantis::rhi::SubmitError::DeviceLost);
    });
  }
  static connection::assets::MeshMaterialPreviewResult failPairPreviewCompletion(
      RuntimeApplication& app, const BootstrapConfig& config, const asset_system::AssetGuid& meshGuid,
      const asset_system::AssetGuid& materialGuid, const asset_system::StaticMeshAssetData& mesh,
      const asset_system::MaterialAssetData& material, const asset_system::TextureAssetData& texture,
      const asset_system::TextureAssetData* normal, const asset_system::TextureAssetData* emissive,
      const asset_system::TextureAssetData* packed, const asset_system::TextureAssetData* occlusion) {
    return app.previewMeshMaterialWithCompletion(config, meshGuid, materialGuid, mesh, material, texture,
        [](rhi::Device&) { return Result<std::monostate, rhi::SubmitError>::Err(rhi::SubmitError::DeviceLost); },
        normal, emissive, packed, occlusion, true);
  }

  [[nodiscard]] static atlantis::world::access::RuntimeWorldAccess& worldAccess(RuntimeApplication& app) {
    return *app.worldAccess_;
  }

  // ADR-0134 D2 (ADR-0123 D2's amendments): whether the frame gates this
  // material's entities on checkInvertibleNormalTransform() (LitTextured,
  // PbrDirectLit), as runFrame()'s extraction reads materialDataMap_.
  [[nodiscard]] static bool normalGatedMaterial(const RuntimeApplication& app,
                                                   atlantis::asset_system::AssetId material) {
    const auto it = app.materialDataMap_.find(material);
    return it != app.materialDataMap_.end() &&
           (it->second.kind == atlantis::asset_system::MaterialKind::LitTextured ||
            it->second.kind == atlantis::asset_system::MaterialKind::PbrDirectLit);
  }

  // Plan 0044 Milestone 1: the three bloom Pipelines, built at startup when
  // the bloom shader paths are set; sceneWantsBloom_ from the active camera.
  [[nodiscard]] static bool hasBloomPipelines(const RuntimeApplication& app) {
    return app.renderPipeline_ && app.renderPipeline_->hasBloomPipelines();
  }
  [[nodiscard]] static bool sceneWantsBloom(const RuntimeApplication& app) { return app.sceneWantsBloom_; }
  // Plan 0044 M2: the twelve bloom targets, built in the resize branch.
  [[nodiscard]] static bool hasBloomTargets(const RuntimeApplication& app) {
    return app.liveView_.bloomTargets.has_value();
  }

  [[nodiscard]] static FrameLightingData lightingPayloadBytes(const RuntimeApplication& app) {
    const auto* cameraBytes = static_cast<const std::byte*>(app.cameraBuffer_->mappedData());
    FrameLightingData lighting{};
    std::memcpy(&lighting, cameraBytes + kLightingByteOffset, sizeof(FrameLightingData));
    return lighting;
  }

  // Plan 0056 M6: the overlay frame's targets, and a test-only readback of
  // the Viewport target (left in ShaderRead by the frame) between frames.
  [[nodiscard]] static std::optional<atlantis::rhi::Extent2D> lastSeenExtent(const RuntimeApplication& app) {
    return app.liveView_.lastSeenExtent;
  }
  [[nodiscard]] static atlantis::rhi::Extent2D depthExtent(const RuntimeApplication& app) {
    return app.liveView_.depthTexture->extent();
  }
  [[nodiscard]] static atlantis::rhi::Extent2D viewportTargetExtent(const RuntimeApplication& app) {
    return app.overlayViewportTarget_->extent();
  }
  struct Readback {
    atlantis::rhi::Extent2D extent;
    atlantis::rhi::Format format = atlantis::rhi::Format::Unknown;
    std::vector<std::uint8_t> pixels;
  };
  [[nodiscard]] static Readback readViewport(RuntimeApplication& app) {
    return readTarget(app, *app.overlayViewportTarget_);
  }
  [[nodiscard]] static Readback readTarget(RuntimeApplication& app, rhi::RenderTarget& target) {
    using atlantis::rhi::ResourceState;
    REQUIRE(app.device_->waitIdle().isOk());
    Readback out{target.extent(), target.format(), {}};
    const std::size_t bytes = static_cast<std::size_t>(out.extent.width) * out.extent.height * 4;
    auto buffer = app.device_->createBuffer({.purpose = atlantis::rhi::BufferPurpose::Readback, .sizeBytes = bytes});
    auto commandList = app.device_->createCommandList();
    REQUIRE(buffer.isOk());
    REQUIRE(commandList.isOk());
    atlantis::render_graph::RenderGraphBuilder builder;
    const auto resource = builder.declareResource("viewport-readback");
    const auto pass = builder.declarePass("viewport-readback");
    builder.writes(pass, resource, ResourceState::TransferSource);
    atlantis::rhi::Buffer& readback = *buffer.value();
    builder.setExecute(pass, [&target, &readback](atlantis::rhi::CommandList& cmd) {
      cmd.copyRenderTargetToBuffer(target, readback);
    });
    auto compiled = builder.compile();
    REQUIRE(compiled.isOk());
    atlantis::render_graph::execute(compiled.value(),
                                    {{.resource = compiled.value().resourceAt(0),
                                      .target = &target,
                                      .incomingState = ResourceState::ShaderRead,
                                      .finalState = std::nullopt}},
                                    *commandList.value());
    REQUIRE(app.device_->submit(std::move(commandList.value()), target).isOk());
    REQUIRE(app.device_->waitIdle().isOk());
    const auto* pixels = static_cast<const std::uint8_t*>(readback.mappedData());
    out.pixels.assign(pixels, pixels + bytes);
    return out;
  }

#ifdef ATLANTIS_DEFERRED_FRAME
  [[nodiscard]] static connection::ViewportCamera enableTemporalCamera(RuntimeApplication& app) {
    const auto camera = collectActiveCamera(*app.scene_);
    REQUIRE(camera);
    REQUIRE(app.scene_->activeCamera);
    auto settings = camera->camera;
    settings.temporalAntialiasing = true;
    REQUIRE(app.scene_->world.set(*app.scene_->activeCamera, settings).isOk());
    return {camera->worldMatrix, settings.fovYRadians, settings.nearZ, settings.farZ};
  }

  static void disableTemporalCamera(RuntimeApplication& app) {
    const auto camera = collectActiveCamera(*app.scene_);
    REQUIRE(camera);
    auto settings = camera->camera;
    settings.temporalAntialiasing = false;
    REQUIRE(app.scene_->world.set(*app.scene_->activeCamera, settings).isOk());
  }

  static void setCameraExposureEv(RuntimeApplication& app, float exposureEv) {
    const auto camera = collectActiveCamera(*app.scene_);
    REQUIRE(camera);
    REQUIRE(app.scene_->activeCamera);
    auto settings = camera->camera;
    settings.exposureCompensationEv = exposureEv;
    REQUIRE(app.scene_->world.set(*app.scene_->activeCamera, settings).isOk());
  }

  static void enableDepthOfField(RuntimeApplication& app) {
    const auto camera = collectActiveCamera(*app.scene_);
    REQUIRE(camera);
    auto settings = camera->camera;
    settings.depthOfField.mode = world::DepthOfFieldSwitch::On;
    REQUIRE(app.scene_->world.set(*app.scene_->activeCamera, settings).isOk());
  }

  static void checkDeferredDepthOfField(const RuntimeApplication& app) {
    REQUIRE(app.liveView_.depthOfField.color);
    REQUIRE(app.liveView_.depthTexture->isSampleable());
    CHECK(app.liveView_.depthOfField.colorBytes > 0);
    CHECK(app.liveView_.depthOfField.depthBytes == 0);
    CHECK_FALSE(app.liveView_.depthOfField.continuation);
    CHECK(app.liveView_.deferredLiveBytes <= renderer::kDeferredPeakBudget);
  }

  static void setDiffuseGiCamera(RuntimeApplication& app, bool enable) {
    auto settings = collectActiveCamera(*app.scene_)->camera;
    settings.screenSpaceDiffuseGi = enable;
    REQUIRE(app.scene_->activeCamera);
    REQUIRE(app.scene_->world.set(*app.scene_->activeCamera, settings).isOk());
  }

  static void setAmbientOcclusionCamera(RuntimeApplication& app, bool enable,
                                        atlantis::world::CameraAmbientOcclusion params = {}) {
    auto settings = collectActiveCamera(*app.scene_)->camera;
    settings.ambientOcclusion = enable;
    settings.ambientOcclusionParams = params;
    REQUIRE(app.scene_->activeCamera);
    REQUIRE(app.scene_->world.set(*app.scene_->activeCamera, settings).isOk());
  }

  static void setRenderPath(RuntimeApplication& app, RenderPath path) {
    app.renderPathRequest_ = path;
    ++app.sceneGeneration_;
  }

  [[nodiscard]] static std::uint64_t sceneGeneration(const RuntimeApplication& app) { return app.sceneGeneration_; }

  [[nodiscard]] static bool hasActiveDeferredResolve(const RuntimeApplication& app) {
    return app.liveView_.deferredLive.resolve != nullptr;
  }

  [[nodiscard]] static std::optional<connection::MaterialDiagnosticTarget> findFirstMetallicIblTarget(
      const RuntimeApplication& app, const asset_system::AssetCatalog& catalog) {
    for (const auto& [guid, entity] : app.scene_->entities.entries()) {
      const auto renderable = app.scene_->world.get<world::Renderable>(entity);
      if (!renderable.isOk() || !renderable.value().materialAsset.has_value()) continue;
      const auto matId = *renderable.value().materialAsset;
      const auto matIt = app.materialDataMap_.find(matId);
      if (matIt == app.materialDataMap_.end() || matIt->second.metallicFactor < 0.5f) continue;
      const auto* meshRec = catalog.find(renderable.value().meshAsset);
      const auto* matRec = catalog.find(matId);
      if (meshRec != nullptr && matRec != nullptr) {
        return connection::MaterialDiagnosticTarget{guid, meshRec->guid, matRec->guid};
      }
    }
    return std::nullopt;
  }

  static void checkDeferredDiffuseGi(const RuntimeApplication& app) {
    REQUIRE(app.liveView_.deferredLive.resolve);
    REQUIRE(app.liveView_.deferredLive.gi.trace[0]);
    REQUIRE(app.liveView_.deferredLive.gi.trace[1]);
    REQUIRE(app.liveView_.deferredLive.gi.composition);
    REQUIRE(app.liveView_.depthTexture->isSampleable());
    CHECK(app.liveView_.deferredLive.gi.bytes > 0);
    CHECK(app.liveView_.deferredLive.gi.bytes <= renderer::kDeferredGiBudget);
    CHECK_FALSE(app.liveView_.diffuseGi.images[0]);
  }

  [[nodiscard]] static auto deferredGiStamp(const RuntimeApplication& app) {
    const auto& gi = app.liveView_.deferredLive.gi;
    return std::tuple{gi.trace[0].get(), gi.trace[1].get(), gi.next, gi.frameIndex, gi.valid, gi.bytes};
  }

  static void bumpSceneGeneration(RuntimeApplication& app) { ++app.sceneGeneration_; }

  static void checkDeferredGiBudgetAndIsolation(RuntimeApplication& app) {
    renderer::DeferredGiResources liveGi;
    constexpr rhi::Extent2D giExtent{320, 180};
    const auto full = app.renderPipeline_->prepareDeferredGi(liveGi, giExtent, renderer::kDeferredGiBudget, false, false);
    REQUIRE(liveGi.trace[0]);
    REQUIRE(liveGi.trace[1]);
    REQUIRE(liveGi.linearSampler);
    CHECK(full == liveGi.bytes);
    CHECK(full <= renderer::kDeferredGiBudget);

    renderer::DeferredGiResources isolatedGi;
    const auto isolatedBytes =
        app.renderPipeline_->prepareDeferredGi(isolatedGi, giExtent, renderer::kDeferredGiBudget, false, true);
    REQUIRE(isolatedGi.trace[0]);
    CHECK_FALSE(isolatedGi.trace[1]);
    CHECK(isolatedBytes == isolatedGi.bytes);
    CHECK(isolatedBytes < full);

    renderer::DeferredGiResources refusedGi;
    const auto partial = app.renderPipeline_->prepareDeferredGi(refusedGi, giExtent, full - 1, false, false);
    CHECK(partial > 0);
    CHECK(partial < full);
    CHECK(refusedGi.refusal == "ssgi-budget");
    CHECK(refusedGi.bytes == 0);
    CHECK_FALSE(refusedGi.trace[0]);
    CHECK_FALSE(refusedGi.trace[1]);
    CHECK_FALSE(refusedGi.composition);
  }

  [[nodiscard]] static bool hasActiveForwardDiffuseGi(const RuntimeApplication& app) {
    return app.liveView_.diffuseGi.images[0] != nullptr && app.liveView_.diffuseGi.images[3] != nullptr;
  }

  [[nodiscard]] static std::uint64_t deferredAoBytes(const RuntimeApplication& app) {
    return app.liveView_.deferredLive.ao.allocationBytes;
  }

  [[nodiscard]] static Readback readDeferredAoFull(RuntimeApplication& app) {
    auto& ao = app.liveView_.deferredLive.ao;
    REQUIRE(ao.fullTarget != nullptr);
    const std::uint32_t lastSlot = (ao.deferredFullRes && ao.historyTarget) ? (1U - ao.next) : 0U;
    auto& target = (lastSlot == 1U && ao.historyTarget) ? *ao.historyTarget : *ao.fullTarget;
    auto out = readTarget(app, target);
    ao.initialized[lastSlot] = false;
    ao.valid = false;
    ao.frameIndex = 0;
    return out;
  }

  [[nodiscard]] static auto deferredAoStamp(const RuntimeApplication& app) {
    const auto& ao = app.liveView_.deferredLive.ao;
    return std::tuple{ao.fullTarget.get(), ao.historyTarget.get(), ao.next, ao.frameIndex, ao.valid,
                      ao.deferredFullRes, ao.allocationBytes};
  }

  static void checkDeferredAoBudgetAndIsolation(RuntimeApplication& app) {
    constexpr rhi::Extent2D aoExtent{320, 180};
    constexpr std::uint64_t kMainBudget = 27ULL * 1024 * 1024;
    constexpr std::uint64_t kFilteredBudget = 38ULL * 1024 * 1024;

    renderer::AmbientOcclusionResources liveAo;
    const auto liveRefusal = app.renderPipeline_->prepareDeferredAmbientOcclusionTargets(
        liveAo, aoExtent, false, false, &kMainBudget);
    CHECK(liveRefusal.empty());
    REQUIRE(liveAo.halfTarget);
    REQUIRE(liveAo.fullTarget);
    REQUIRE(liveAo.historyTarget);
    REQUIRE(liveAo.deferredEvaluatePipeline);
    REQUIRE(liveAo.deferredResolvePipeline);
    REQUIRE(liveAo.linearSampler);
    CHECK(liveAo.deferredFullRes);
    CHECK(liveAo.allocationBytes > 0);
    CHECK(liveAo.allocationBytes <= kMainBudget);
    const std::uint64_t fullBytes = liveAo.allocationBytes;
    liveAo.retire();

    renderer::AmbientOcclusionResources isolatedAo;
    const auto isoRefusal = app.renderPipeline_->prepareDeferredAmbientOcclusionTargets(
        isolatedAo, aoExtent, false, true, &kMainBudget);
    CHECK(isoRefusal.empty());
    REQUIRE(isolatedAo.halfTarget);
    REQUIRE(isolatedAo.fullTarget);
    CHECK_FALSE(isolatedAo.historyTarget);
    CHECK(isolatedAo.deferredFullRes);
    CHECK(isolatedAo.allocationBytes > 0);
    CHECK(isolatedAo.allocationBytes < fullBytes);
    isolatedAo.retire();

    renderer::AmbientOcclusionResources filteredAo;
    const auto filtRefusal = app.renderPipeline_->prepareDeferredAmbientOcclusionTargets(
        filteredAo, aoExtent, true, false, &kFilteredBudget);
    CHECK(filtRefusal.empty());
    REQUIRE(filteredAo.depth);
    REQUIRE(filteredAo.historyTarget);
    CHECK(filteredAo.allocationBytes > fullBytes);
    CHECK(filteredAo.allocationBytes <= kFilteredBudget);
    filteredAo.retire();

    renderer::AmbientOcclusionResources refusedAo;
    const std::uint64_t tooSmall = fullBytes - 1;
    const auto budgetRefusal = app.renderPipeline_->prepareDeferredAmbientOcclusionTargets(
        refusedAo, aoExtent, false, false, &tooSmall);
    CHECK(budgetRefusal == "ao-budget");
    CHECK_FALSE(refusedAo.halfImage);
    CHECK_FALSE(refusedAo.fullImage);
    CHECK_FALSE(refusedAo.historyImage);
    CHECK_FALSE(refusedAo.halfTarget);
    CHECK_FALSE(refusedAo.fullTarget);
    CHECK_FALSE(refusedAo.historyTarget);
  }

  [[nodiscard]] static renderer::DeferredAoDepth deferredAoDepthMode(const RuntimeApplication& app) {
    return app.liveView_.deferredAoDraws.depthMode;
  }

  [[nodiscard]] static bool hasDeferredAoFilteredDepth(const RuntimeApplication& app) {
    return app.liveView_.deferredLive.ao.depth != nullptr;
  }

  [[nodiscard]] static std::size_t deferredAoDepthCasterCount(const RuntimeApplication& app) {
    return app.liveView_.deferredAoDraws.depthCasters.size();
  }

  static std::size_t setPbrMaterialsAlphaMode(RuntimeApplication& app, asset_system::MaterialAlphaMode mode,
                                              float alphaCutoff, float alphaScale,
                                              std::optional<asset_system::AssetId> skipMaterial = std::nullopt) {
    REQUIRE(app.device_->waitIdle().isOk());
    std::size_t updated = 0;
    for (auto& [id, data] : app.materialDataMap_) {
      if (data.kind != asset_system::MaterialKind::PbrDirectLit) continue;
      if (data.alphaMode == asset_system::MaterialAlphaMode::Blend) continue;
      if (skipMaterial && id == *skipMaterial) continue;
      data.alphaMode = mode;
      data.alphaCutoff = alphaCutoff;
      data.baseColorFactor[3] = alphaScale;
      ++updated;
    }
    REQUIRE(app.renderPipeline_->restoreForwardMaterials(app.liveView_));
    app.liveView_.deferredLive.retire();
    app.liveView_.deferredKey = {};
    app.materialResourceMap_.clear();
    app.samplerResourceMap_.clear();
    ++app.sceneGeneration_;
    return updated;
  }

  [[nodiscard]] static std::optional<asset_system::AssetId> findGroundMaterialId(const RuntimeApplication& app) {
    for (const auto& [guid, entity] : app.scene_->entities.entries()) {
      const auto transform = app.scene_->world.get<world::Transform>(entity);
      const auto renderable = app.scene_->world.get<world::Renderable>(entity);
      if (!transform.isOk() || !renderable.isOk() || !renderable.value().materialAsset) continue;
      if (std::abs(transform.value().localPosition.y) < 1e-3f) return renderable.value().materialAsset;
    }
    return std::nullopt;
  }

  static void setDirectionalLightCascadeDistance(RuntimeApplication& app, float distance) {
    bool found = false;
    for (const auto& [guid, entity] : app.scene_->entities.entries()) {
      auto light = app.scene_->world.get<world::Light>(entity);
      if (!light.isOk() || light.value().kind != world::LightKind::Directional) continue;
      auto updated = light.value();
      updated.shadowCascadeDistance = distance;
      REQUIRE(app.scene_->world.set(entity, updated).isOk());
      found = true;
    }
    REQUIRE(found);
    ++app.sceneGeneration_;
  }

  static void setDirectionalLightShadowPcf(RuntimeApplication& app, bool enabled) {
    bool found = false;
    for (const auto& [guid, entity] : app.scene_->entities.entries()) {
      auto light = app.scene_->world.get<world::Light>(entity);
      if (!light.isOk() || light.value().kind != world::LightKind::Directional) continue;
      auto updated = light.value();
      updated.shadowPcf = enabled;
      REQUIRE(app.scene_->world.set(entity, updated).isOk());
      found = true;
    }
    REQUIRE(found);
    ++app.sceneGeneration_;
  }

  static void setDirectionalLightEulerRotation(RuntimeApplication& app, float pitch, float yaw, float roll) {
    bool found = false;
    for (const auto& [guid, entity] : app.scene_->entities.entries()) {
      auto light = app.scene_->world.get<world::Light>(entity);
      if (!light.isOk() || light.value().kind != world::LightKind::Directional) continue;
      auto tf = app.scene_->world.get<world::Transform>(entity);
      REQUIRE(tf.isOk());
      auto updated = tf.value();
      updated.localEulerAnglesRadians = {pitch, yaw, roll};
      REQUIRE(app.scene_->world.set(entity, updated).isOk());
      found = true;
    }
    REQUIRE(found);
    ++app.sceneGeneration_;
  }

  static void translateAllEntities(RuntimeApplication& app, float dx, float dy, float dz) {
    for (const auto& [guid, entity] : app.scene_->entities.entries()) {
      if (auto tf = app.scene_->world.get<world::Transform>(entity); tf.isOk()) {
        auto updated = tf.value();
        updated.localPosition.x += dx;
        updated.localPosition.y += dy;
        updated.localPosition.z += dz;
        REQUIRE(app.scene_->world.set(entity, updated).isOk());
      }
      if (auto wm = app.scene_->world.get<world::WorldMatrix>(entity); wm.isOk()) {
        auto updated = wm.value();
        updated.column3[0] += dx;
        updated.column3[1] += dy;
        updated.column3[2] += dz;
        REQUIRE(app.scene_->world.set(entity, updated).isOk());
      }
    }
    ++app.sceneGeneration_;
  }

  [[nodiscard]] static bool hasDirectionalCascadeAtlas(const RuntimeApplication& app) {
    return app.liveView_.directionalCascadeAtlas != nullptr;
  }

  [[nodiscard]] static std::size_t maskShadowCasterPipelineCount(const RuntimeApplication& app) {
    return app.liveView_.maskShadowCasters.size();
  }

  [[nodiscard]] static asset_system::EntityGuid activeCameraGuid(const RuntimeApplication& app) {
    REQUIRE(app.scene_->activeCamera.has_value());
    for (const auto& [guid, entity] : app.scene_->entities.entries()) {
      if (entity == *app.scene_->activeCamera) return guid;
    }
    FAIL("active camera entity has no GUID");
    return {};
  }

  static void checkGiPipelineFallback(RuntimeApplication& app, const std::filesystem::path&) {
    const auto original = app.renderPipeline_->shaders().artifacts;
    app.renderPipeline_->shaders().artifacts.erase("deferred/ssgi_trace");
    app.renderPipeline_->shaders().artifacts.erase("deferred/ssgi_compose");
    app.renderPipeline_->shaders().artifacts.erase("deferred/ssgi_compose_ao");
    setDiffuseGiCamera(app, true);
    const auto pose = enableTemporalCamera(app);
    app.setControlViewportCamera(pose);
    app.runFrame();
    REQUIRE(app.shouldContinue());
    REQUIRE(app.liveView_.deferredLive.resolve);
    CHECK(app.liveView_.deferredLive.gi.refusal == "ssgi-pipeline");
    CHECK_FALSE(app.liveView_.deferredLive.gi.trace[0]);
    CHECK_FALSE(app.liveView_.deferredLive.gi.trace[1]);
    CHECK(app.liveView_.deferredLive.gi.bytes == 0);
    CHECK_FALSE(app.liveView_.diffuseGi.images[0]);
    CHECK(app.liveView_.temporal.valid);
    CHECK_FALSE(app.liveView_.temporal.diffuseGi);
    app.renderPipeline_->shaders().artifacts = original;
    ++app.sceneGeneration_;
    app.runFrame();
    REQUIRE(app.shouldContinue());
    checkDeferredDiffuseGi(app);
    CHECK(app.liveView_.temporal.valid);
    CHECK(app.liveView_.temporal.diffuseGi);
    CHECK(app.liveView_.temporal.sample == 0);
  }

  [[nodiscard]] static auto historyStamp(const RuntimeApplication& app) {
    REQUIRE(app.liveView_.deferredLive.resolve);
    REQUIRE(app.liveView_.temporal.valid);
    return std::tuple{app.liveView_.temporal.history[0].get(), app.liveView_.temporal.history[1].get(),
                      app.liveView_.temporal.previousClip, app.liveView_.temporal.sample, app.liveView_.temporal.next};
  }

  [[nodiscard]] static auto captureAtExtent(RuntimeApplication& app, const std::string& output, rhi::Extent2D extent) {
    // Exercise the isolated transaction at a different size without resizing
    // the live viewport or assigning a different temporal context.
    const auto liveExtent = app.liveView_.lastSeenExtent;
    app.liveView_.lastSeenExtent = extent;
    auto captured = app.captureImage(output);
    app.liveView_.lastSeenExtent = liveExtent;
    return captured;
  }

  static void refuseIsolatedAllocation(RuntimeApplication& app, const std::string& output) {
    const auto room = app.liveView_.deferredLiveBytes;
    app.liveView_.deferredLiveBytes = (app.liveView_.deferredLive.gi.trace[0] ||
                                       app.liveView_.planarResources.allocationBytes())
                                          ? renderer::kDeferredExtendedPeakBudget
                                          : renderer::kDeferredPeakBudget;
    const auto result = app.captureImage(output);
    app.liveView_.deferredLiveBytes = room;
    REQUIRE(result.isErr());
  }

  [[nodiscard]] static Readback drawHeadlessDeferredFixture(const BootstrapConfig& config,
                                                            bool expectDeferred, bool requestAo = false,
                                                            bool requestTaa = false, bool requestDof = false) {
    constexpr rhi::Extent2D extent{320, 180};
    constexpr auto format = rhi::Format::Rgba8Unorm;
    // Keep the platform session inactive. Use the same Runtime initialization
    // and Deferred preparation with an offscreen RenderGraph target.
    RuntimeApplication app;
    app.lifecycle_.beginInitializing();
    REQUIRE(app.initializeSteps(config).isOk());
    REQUIRE_FALSE(app.platformSession_.isActive());
    const auto camera = collectActiveCamera(*app.scene_);
    REQUIRE(camera);
    const auto matrices = extractCameraMatrices(camera->worldMatrix, camera->camera.fovYRadians,
                                                 camera->camera.nearZ, camera->camera.farZ, 320.0F / 180.0F);
    REQUIRE(matrices.isOk());
    auto renderables = collectRenderables(*app.scene_);
    for (auto& renderable : renderables) renderable.renderable.materialAsset.reset();
    const auto items = app.assembleCaptureDrawItems(renderables);
    REQUIRE_FALSE(items.empty());

    auto depth = app.device_->createTexture({.extent = extent});
    auto hdr = app.device_->createHdrColorTarget({.extent = extent});
    auto offscreen = app.device_->createOffscreenTarget({.extent = extent, .format = format, .sampled = true});
    REQUIRE(depth.isOk());
    REQUIRE(hdr.isOk());
    REQUIRE(offscreen.isOk());
    app.liveView_.depthTexture = std::move(depth.value());
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto output = app.renderPipeline_->createOutputTransformPipeline(format);
    REQUIRE(output);

    auto cameraSettings = camera->camera;
    cameraSettings.ambientOcclusion = requestAo;
    cameraSettings.temporalAntialiasing = requestTaa;
    if (requestDof) {
      cameraSettings.depthOfField.mode = world::DepthOfFieldSwitch::On;
      cameraSettings.depthOfField.focusDistance = 1000.0F;
    }
    const auto camPos = extractCameraWorldPosition(camera->worldMatrix);
    const auto camState = RuntimeApplication::toRendererCameraState(matrices.value(), camera->worldMatrix, camPos);
    const auto makeEffects = [&](const world::Camera& settings) {
      return RuntimeApplication::toRendererEffects(settings, nullptr, app.blackSkyBackground_);
    };
    bool fatalRestore = false;
    const bool useDeferred = app.renderPathRequest_ == RenderPath::Deferred &&
        app.renderPipeline_->prepareDeferredLive(app.liveView_, makeEffects(cameraSettings), extent, items, 0, false,
                                                 false, camState, app.sceneGeneration_, fatalRestore);
    REQUIRE_FALSE(fatalRestore);
    REQUIRE(useDeferred == expectDeferred);
    CHECK_FALSE(app.liveView_.deferredLive.ao.halfImage);
    REQUIRE_FALSE(app.liveView_.deferredLive.blend);
    REQUIRE_FALSE(app.liveView_.deferredLive.copy);
    std::optional<renderer::TemporalAntialiasingInput> temporal;
    if (requestTaa) {
      REQUIRE(app.liveView_.temporal.history[0]);
      REQUIRE(app.liveView_.temporal.history[1]);
      CHECK_FALSE(app.liveView_.temporal.composition);
      CHECK_FALSE(app.liveView_.temporal.valid);
      CHECK(app.liveView_.temporal.sample == 0);
      CHECK(app.liveView_.temporal.historyBytes > 0);
      REQUIRE(app.liveView_.depthTexture->isSampleable());
      temporal.emplace(app.renderPipeline_->temporalInput(app.liveView_.temporal, camState));
    }
    std::optional<renderer::DepthOfFieldInput> dof;
    if (requestDof) {
      checkDeferredDepthOfField(app);
      const auto prepared = app.renderPipeline_->prepareDepthOfField(
          app.liveView_.depthOfField, app.liveView_.depthTexture, extent, makeEffects(cameraSettings).depthOfField,
          camState, items, true);
      REQUIRE(prepared);
      dof.emplace(*prepared);
    }
    std::optional<renderer::DeferredFrameInput> deferred;
    if (useDeferred) {
      auto& view = app.liveView_.deferredLive;
      deferred.emplace(renderer::DeferredFrameInput{
          {view.records[0].get(), view.records[1].get(), view.records[2].get()},
          *view.resolve, *view.sampler,
          {renderer::inverseRelativeProjection(matrices.value().view, matrices.value().projection),
           {1.0F / 320.0F, 1.0F / 180.0F}},
          nullptr, nullptr, true});
    }

    auto* uniforms = static_cast<float*>(app.cameraBuffer_->mappedData());
    std::memset(uniforms, 0, kCameraUniformBufferSizeBytes);
    std::copy(matrices.value().view.begin(), matrices.value().view.end(), uniforms);
    std::copy(matrices.value().projection.begin(), matrices.value().projection.end(), uniforms + 16);
    auto commands = app.device_->createCommandList();
    REQUIRE(commands.isOk());
    auto& color = *target.value();
    app.renderPipeline_->renderer().drawFrame(*commands.value(), color, *app.liveView_.depthTexture,
        *app.cameraBuffer_, items, rhi::ResourceState::ShaderRead, *hdr.value(),
        app.renderPipeline_->fullscreenTriangleVertexBuffer(), app.renderPipeline_->fullscreenTriangleIndexBuffer(),
        *output, app.renderPipeline_->outputTransformSampler(), camera->camera.exposureCompensationEv, nullptr, nullptr,
        app.renderPipeline_->shadowMap(), app.renderPipeline_->shadowMapSampler(),
        app.renderPipeline_->shadowCastPipeline(), app.renderPipeline_->shadowLightSpaceBuffer(), {}, std::nullopt,
        nullptr, nullptr, nullptr, nullptr, nullptr, temporal ? &*temporal : nullptr, nullptr, nullptr,
        dof ? &*dof : nullptr, deferred ? &*deferred : nullptr);
    REQUIRE(app.device_->submit(std::move(commands.value()), color).isOk());
    REQUIRE(app.device_->waitIdle().isOk());
    CHECK_FALSE(app.windowHandle());
    auto captured = readTarget(app, color);
    if (useDeferred && !requestAo && !requestTaa && !requestDof) {
      renderer::DeferredGiResources gi;
      constexpr rhi::Extent2D giExtent{320, 180};
      const auto full = app.renderPipeline_->prepareDeferredGi(gi, giExtent, renderer::kDeferredGiBudget, false, false);
      REQUIRE(gi.trace[0]);
      REQUIRE(gi.trace[1]);
      CHECK(full == gi.bytes);
      gi = {};
      const auto partial = app.renderPipeline_->prepareDeferredGi(gi, giExtent, full - 1, false, false);
      CHECK(partial > 0);
      CHECK(partial < full);
      CHECK(gi.refusal == "ssgi-budget");
      CHECK(gi.bytes == 0);
      CHECK_FALSE(gi.trace[0]);
      CHECK_FALSE(gi.trace[1]);
      CHECK_FALSE(gi.composition);
      CHECK_FALSE(gi.tracePipeline);
    }
    if (requestDof) {
      auto gather = std::move(app.renderPipeline_->depthOfFieldGatherPipeline());
      const auto savedArtifacts = app.renderPipeline_->shaders().artifacts;
      app.renderPipeline_->shaders().artifacts.erase("depth_of_field");
      ++app.sceneGeneration_;
      CHECK_FALSE(app.renderPipeline_->prepareDeferredLive(app.liveView_, makeEffects(cameraSettings), extent, items, 0,
                                                           false, false, camState, app.sceneGeneration_, fatalRestore));
      CHECK_FALSE(app.liveView_.depthOfField.color);
      CHECK_FALSE(app.liveView_.deferredLive.records[0]);
      CHECK_FALSE(app.liveView_.temporal.history[0]);
      CHECK_FALSE(app.fallbackMaterial_->deferredPipeline());
      REQUIRE(app.liveView_.depthTexture->isSampleable());
      CHECK(app.liveView_.deferredFallbackDepthBytes > 0);
      app.renderPipeline_->shaders().artifacts = savedArtifacts;
      app.renderPipeline_->depthOfFieldGatherPipeline() = std::move(gather);
      ++app.sceneGeneration_;
      REQUIRE(app.renderPipeline_->prepareDeferredLive(app.liveView_, makeEffects(cameraSettings), extent, items, 0,
                                                       false, false, camState, app.sceneGeneration_, fatalRestore));
      checkDeferredDepthOfField(app);
      CHECK_FALSE(app.liveView_.temporal.valid);
    }
    if (requestTaa && !requestDof) {
      const auto candidateWithOneHistory =
          app.liveView_.deferredLive.imageBytes + app.liveView_.temporal.historyBytes / 2;
      cameraSettings.screenSpaceDiffuseGi = true;
      cameraSettings.depthOfField.mode = world::DepthOfFieldSwitch::On;
      app.liveView_.temporal.valid = true;
      app.liveView_.temporal.sample = 7;
      CHECK_FALSE(app.renderPipeline_->prepareDeferredLive(app.liveView_, makeEffects(cameraSettings), extent, items, 0,
                                                           false, false, camState, app.sceneGeneration_, fatalRestore));
      CHECK_FALSE(app.liveView_.temporal.valid);
      CHECK(app.liveView_.temporal.sample == 0);
      CHECK_FALSE(app.liveView_.temporal.history[0]);
      CHECK_FALSE(app.liveView_.temporal.history[1]);
      CHECK_FALSE(app.fallbackMaterial_->deferredPipeline());

      // Leave enough room for the Deferred attachments and the first history.
      const auto ordinaryDepth = app.liveView_.ordinaryDepthBytes;
      app.liveView_.ordinaryDepthBytes = renderer::kDeferredPeakBudget - candidateWithOneHistory;
      cameraSettings.screenSpaceDiffuseGi = false;
      cameraSettings.depthOfField.mode = world::DepthOfFieldSwitch::Off;
      CHECK_FALSE(app.renderPipeline_->prepareDeferredLive(app.liveView_, makeEffects(cameraSettings), extent, items, 0,
                                                           false, false, camState, app.sceneGeneration_, fatalRestore));
      CHECK_FALSE(app.liveView_.deferredLive.resolve);
      CHECK_FALSE(app.liveView_.temporal.history[0]);
      CHECK_FALSE(app.liveView_.temporal.history[1]);
      CHECK_FALSE(app.fallbackMaterial_->deferredPipeline());

      app.liveView_.ordinaryDepthBytes = ordinaryDepth;
      ++app.sceneGeneration_;
      REQUIRE(app.renderPipeline_->prepareDeferredLive(app.liveView_, makeEffects(cameraSettings), extent, items, 0,
                                                       false, false, camState, app.sceneGeneration_, fatalRestore));
      CHECK_FALSE(app.liveView_.temporal.valid);
      CHECK(app.liveView_.temporal.sample == 0);
      CHECK(app.fallbackMaterial_->deferredPipeline());
    }
    return captured;
  }
#endif

  // Plan 0055 M3: the camera view and projection the frame wrote, the
  // uniform's first 32 floats.
  [[nodiscard]] static std::array<float, 32> cameraMatrixFloats(const RuntimeApplication& app) {
    std::array<float, 32> floats{};
    std::memcpy(floats.data(), app.cameraBuffer_->mappedData(), sizeof(floats));
    return floats;
  }
};
}  // namespace atlantis::runtime

namespace {

// The ATLANTIS_RUNTIME_*_GUID definitions are generated from the committed
// catalog source at configure time (Plan 0047 P15).
[[nodiscard]] atlantis::asset_system::AssetGuid sceneGuidFromDefinition(const char* text) {
  auto parsed = atlantis::asset_system::parseAssetGuid(text);
  REQUIRE(parsed.isOk());
  return parsed.value();
}

// The windowed smoke config, as main.cpp populates it. Plan 0044 M2
// follow-up: shared by the bloom smoke TEST_CASE below, which swaps only
// the scene paths.
[[nodiscard]] BootstrapConfig buildSmokeConfig() {
  BootstrapConfig config;
  config.applicationName = "Atlantis Runtime GPU Smoke Test";
  config.vertexShaderSpirvPath = std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.spv";
  config.vertexShaderReflectionPath = std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.refl.json";
  config.fragmentShaderSpirvPath = std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.frag.spv";
  config.fragmentShaderReflectionPath = std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.frag.refl.json";
  config.assetArtifactPath = ATLANTIS_RUNTIME_ASSET_ARTIFACT_PATH;
  config.assetMetadataPath = ATLANTIS_RUNTIME_ASSET_METADATA_PATH;
  // Plan 0015 Section D11: the real, loaded scene path -- replaces the
  // former hardcoded six-entity validation scene.
  config.assetCatalogPath = ATLANTIS_ASSET_CATALOG_PATH;
  config.sceneAsset = sceneGuidFromDefinition(ATLANTIS_RUNTIME_SCENE_GUID);
  // Plan 0018 Section P10: mirrors main.cpp's own identical population
  // of the second, MaterialKind::UnlitTextured built-in shader pair.
  config.unlitTexturedVertexShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.spv";
  config.unlitTexturedVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.refl.json";
  config.unlitTexturedFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.spv";
  config.unlitTexturedFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.refl.json";
  // Plan 0019 Section P6/P11: mirrors main.cpp's own identical
  // population of the third, MaterialKind::LitTextured built-in shader
  // pair.
  config.litTexturedVertexShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.vert.spv";
  config.litTexturedVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.vert.refl.json";
  config.litTexturedFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.frag.spv";
  config.litTexturedFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.frag.refl.json";
  // Plan 0023 Milestone 5: mirrors main.cpp's own identical population
  // of the fourth, MaterialKind::PbrDirectLit built-in shader pair.
  config.pbrDirectLitVertexShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.vert.spv";
  config.pbrDirectLitVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.vert.refl.json";
  config.pbrDirectLitFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.frag.spv";
  config.pbrDirectLitFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.frag.refl.json";
  // Plan 0029 Section P15: mirrors main.cpp's own identical population
  // of the fifth, normal-map MaterialKind::PbrDirectLit built-in shader
  // pair -- unconditionally required.
  config.pbrDirectLitNormalMapVertexShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_SHADER_DIR) + "/pbr_direct_lit_normal_map.vert.spv";
  config.pbrDirectLitNormalMapVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_SHADER_DIR) +
      "/pbr_direct_lit_normal_map.vert.refl.json";
  config.pbrDirectLitNormalMapFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_SHADER_DIR) + "/pbr_direct_lit_normal_map.frag.spv";
  config.pbrDirectLitNormalMapFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_SHADER_DIR) +
      "/pbr_direct_lit_normal_map.frag.refl.json";
  // Plan 0028 Milestone 2: mirrors main.cpp's own identical population --
  // the default scene now configures an environment (sky + IBL), which
  // this TEST_CASE's own config previously left unset.
  config.environmentArtifactPath = ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH;
  config.environmentMetadataPath = ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH;
  config.pbrIblVertexShaderSpirvPath = std::string(ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR) + "/pbr_ibl.vert.spv";
  config.pbrIblVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR) + "/pbr_ibl.vert.refl.json";
  config.pbrIblFragmentShaderSpirvPath = std::string(ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR) + "/pbr_ibl.frag.spv";
  config.pbrIblFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR) + "/pbr_ibl.frag.refl.json";
  // Plan 0029 Section P15: mirrors main.cpp's own identical population
  // of the normal-map IBL PBR pair -- required in exactly the same
  // environment-configured case as pbrIbl above.
  config.pbrIblNormalMapVertexShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.vert.spv";
  config.pbrIblNormalMapVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.vert.refl.json";
  config.pbrIblNormalMapFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.frag.spv";
  config.pbrIblNormalMapFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.frag.refl.json";
  config.skyVertexShaderSpirvPath = std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.vert.spv";
  config.skyVertexShaderReflectionPath = std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.vert.refl.json";
  config.skyFragmentShaderSpirvPath = std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.frag.spv";
  config.skyFragmentShaderReflectionPath = std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.frag.refl.json";
  // Plan 0024 Milestone 6/7: mirrors main.cpp's own identical
  // population of the two output-transform shader pairs.
  config.outputTransformUnormVertexShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR) + "/output_transform_unorm.vert.spv";
  config.outputTransformUnormVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR) + "/output_transform_unorm.vert.refl.json";
  config.outputTransformUnormFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR) + "/output_transform_unorm.frag.spv";
  config.outputTransformUnormFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR) + "/output_transform_unorm.frag.refl.json";
  config.outputTransformSrgbVertexShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR) + "/output_transform_srgb.vert.spv";
  config.outputTransformSrgbVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR) + "/output_transform_srgb.vert.refl.json";
  config.outputTransformSrgbFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR) + "/output_transform_srgb.frag.spv";
  config.outputTransformSrgbFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR) + "/output_transform_srgb.frag.refl.json";
  // Plan 0027 Milestone 8 (ADR-0072 D-1): the shadow-casting shader pair
  // -- unconditionally required (mirrors main.cpp's own identical
  // population).
  config.shadowCastVertexShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.spv";
  config.shadowCastVertexShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.refl.json";
  config.shadowCastFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.frag.spv";
  config.shadowCastFragmentShaderReflectionPath =
      std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.frag.refl.json";
  // Plan 0044 Milestone 1 (P9): the three bloom shader pairs, as main.cpp
  // sets them -- so the Runtime's bloom Pipelines are created here, under
  // Validation Layers, even when the scene does not turn bloom on.
  config.bloomDownsampleVertexShaderSpirvPath = std::string(ATLANTIS_RUNTIME_BLOOM_DOWNSAMPLE_SHADER_DIR) + "/bloom_downsample.vert.spv";
  config.bloomDownsampleVertexShaderReflectionPath = std::string(ATLANTIS_RUNTIME_BLOOM_DOWNSAMPLE_SHADER_DIR) + "/bloom_downsample.vert.refl.json";
  config.bloomDownsampleFragmentShaderSpirvPath = std::string(ATLANTIS_RUNTIME_BLOOM_DOWNSAMPLE_SHADER_DIR) + "/bloom_downsample.frag.spv";
  config.bloomDownsampleFragmentShaderReflectionPath = std::string(ATLANTIS_RUNTIME_BLOOM_DOWNSAMPLE_SHADER_DIR) + "/bloom_downsample.frag.refl.json";
  config.bloomUpsampleVertexShaderSpirvPath = std::string(ATLANTIS_RUNTIME_BLOOM_UPSAMPLE_SHADER_DIR) + "/bloom_upsample.vert.spv";
  config.bloomUpsampleVertexShaderReflectionPath = std::string(ATLANTIS_RUNTIME_BLOOM_UPSAMPLE_SHADER_DIR) + "/bloom_upsample.vert.refl.json";
  config.bloomUpsampleFragmentShaderSpirvPath = std::string(ATLANTIS_RUNTIME_BLOOM_UPSAMPLE_SHADER_DIR) + "/bloom_upsample.frag.spv";
  config.bloomUpsampleFragmentShaderReflectionPath = std::string(ATLANTIS_RUNTIME_BLOOM_UPSAMPLE_SHADER_DIR) + "/bloom_upsample.frag.refl.json";
  config.bloomCompositeVertexShaderSpirvPath = std::string(ATLANTIS_RUNTIME_BLOOM_COMPOSITE_SHADER_DIR) + "/bloom_composite.vert.spv";
  config.bloomCompositeVertexShaderReflectionPath = std::string(ATLANTIS_RUNTIME_BLOOM_COMPOSITE_SHADER_DIR) + "/bloom_composite.vert.refl.json";
  config.bloomCompositeFragmentShaderSpirvPath = std::string(ATLANTIS_RUNTIME_BLOOM_COMPOSITE_SHADER_DIR) + "/bloom_composite.frag.spv";
  config.bloomCompositeFragmentShaderReflectionPath = std::string(ATLANTIS_RUNTIME_BLOOM_COMPOSITE_SHADER_DIR) + "/bloom_composite.frag.refl.json";
  config.enableValidationLayers = true;
  return config;
}

}  // namespace

#ifdef ATLANTIS_DEFERRED_FRAME
TEST_CASE("Runtime Bootstrap renders its Deferred fallback-material view without a platform window",
          "[runtime][gpu][headless][deferred]") {
  using atlantis::runtime::RenderPath;
  auto config = buildSmokeConfig();
  config.renderPath = RenderPath::Forward;
  const auto forward = RuntimeSmokeTestAccess::drawHeadlessDeferredFixture(config, false);
  config.renderPath = RenderPath::Deferred;
  config.deferredShaderDirectory =
      (std::filesystem::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  const auto deferred = RuntimeSmokeTestAccess::drawHeadlessDeferredFixture(config, true);
  REQUIRE(deferred.pixels.size() == forward.pixels.size());
  bool drewSurface = false;
  int maxRgbDifference = 0;
  for (std::size_t index = 0; index < forward.pixels.size(); index += 4) {
    for (std::size_t channel = 0; channel < 3; ++channel) {
      drewSurface |= forward.pixels[index + channel] != forward.pixels[channel];
      const int error = std::abs(int{forward.pixels[index + channel]} - int{deferred.pixels[index + channel]});
      maxRgbDifference = std::max(maxRgbDifference, error);
    }
  }
  CHECK(drewSurface);
  CHECK(maxRgbDifference <= 1);

  const auto aoWithoutReceiver = RuntimeSmokeTestAccess::drawHeadlessDeferredFixture(config, true, true);
  CHECK(std::ranges::equal(aoWithoutReceiver.pixels, deferred.pixels));
  const auto taaCold = RuntimeSmokeTestAccess::drawHeadlessDeferredFixture(config, true, true, true);
  // This compares the image's RGB. Capture and viewport presentation treat
  // scene color as opaque, including when a temporal HDR history supplies it.
  REQUIRE(taaCold.pixels.size() == deferred.pixels.size());
  std::size_t changedRgb = 0;
  for (std::size_t index = 0; index < taaCold.pixels.size(); ++index) {
    if (index % 4 != 3 && taaCold.pixels[index] != deferred.pixels[index]) ++changedRgb;
  }
  CHECK(changedRgb == 0);
  const auto dofCold = RuntimeSmokeTestAccess::drawHeadlessDeferredFixture(config, true, true, true, true);
  CHECK(std::ranges::equal(dofCold.pixels, taaCold.pixels));

  config.deferredShaderDirectory =
      (std::filesystem::path(config.deferredShaderDirectory) / "withheld").string();
  const auto refused = RuntimeSmokeTestAccess::drawHeadlessDeferredFixture(config, false);
  CHECK(std::ranges::equal(refused.pixels, forward.pixels));
}
#endif

TEST_CASE("Runtime constructs a window and completes real windowed acquire/draw/submit/present frames",
          "[runtime][gpu]") {
  BootstrapConfig config = buildSmokeConfig();

  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  // Plan 0044 Milestone 1: the bloom Pipelines exist; the scene does not
  // turn bloom on, so no bloom targets are built.
  CHECK(atlantis::runtime::RuntimeSmokeTestAccess::hasBloomPipelines(app));
  CHECK_FALSE(atlantis::runtime::RuntimeSmokeTestAccess::sceneWantsBloom(app));

  // Matches this repository's own existing kCycleCount precedent
  // (frame_execution_demo, headless_rendering_demo,
  // image_regression_gpu_tests).
  constexpr int kSmokeTestFrameCount = 3;
  for (int i = 0; i < kSmokeTestFrameCount && app.shouldContinue(); ++i) {
    app.runFrame();
  }
  REQUIRE(app.shouldContinue());  // did not fail during those frames

  // Plan 0028 Milestone 2: exactly 6 DrawItems reach Renderer::drawFrame()
  // on a successful frame -- integrated_showcase_demo_scene.scene.txt
  // declares 6 Renderable nodes (one ground plus five spheres). Vulkan
  // Validation Layers reporting zero warnings/errors for the full
  // multi-item span is this test's own existing crash-on-validation-hit
  // mechanism (enableValidationLayers = true above), unchanged: reaching
  // this REQUIRE at all already proves no validation hit aborted the
  // process.
  REQUIRE(atlantis::runtime::RuntimeSmokeTestAccess::renderableEntityCount(app) == 6);

  // One GPU Mesh resource per distinct meshAsset (pbr_sphere,
  // ground_plane) and one GPU Material resource per distinct
  // materialAsset (the four PBR materials), regardless of the 6 entities
  // referencing them.
  REQUIRE(atlantis::runtime::RuntimeSmokeTestAccess::meshResourceMapSize(app) == 2);
  REQUIRE(atlantis::runtime::RuntimeSmokeTestAccess::materialResourceMapSize(app) == 4);

  // Plan 0022 Section M3: real, direct, byte-level proof that
  // RuntimeApplication::runFrame() itself -- not only the structurally
  // identical LightingDemoFixture path -- executes the Lighting write on
  // a genuine, later windowed frame, through the real windowed acquire/
  // Presentation Step 0/submit/present path, not a fabricated or
  // separately-orchestrated one. Deliberately extends this same
  // TEST_CASE's own already-running app/window, reusing the exact same
  // Platform session and RuntimeApplication lifecycle the 3-frame loop
  // above already established, rather than constructing a second,
  // separate windowed RuntimeApplication in a sibling TEST_CASE: this
  // executable's own pre-existing, out-of-scope Platform limitation
  // (same-process multiple windowed initialize()/shutdown() cycles,
  // found and explicitly disclosed as unrelated during an earlier,
  // separate Spec's own final review) makes two independent windowed
  // lifecycles inside one process unreliable -- confirmed directly: an
  // earlier draft of this test as its own separate TEST_CASE passed in
  // isolation but crashed the process when run together with the
  // TEST_CASE above. Extending the same lifecycle avoids that
  // pre-existing issue entirely, without attempting to fix it (out of
  // this Plan's own approved scope).
  //
  // Test-safety note (Human Review's own explicit requirement): this
  // extension never writes into cameraBuffer_'s own mapped bytes
  // directly, and never calls any new or unapproved synchronization API.
  // It only edits the real, running app's own baked Runtime World through
  // the ECS's public createEntity()/add()/set()/destroyEntity() between
  // ordinary app.runFrame() calls (Plan 0051 P9: Spec 0022's surviving
  // contract, its Correction 2026-10-06) -- and only ever
  // *reads* cameraBuffer_'s own bytes (via lightingPayloadBytes()), never
  // writes them.
  //
  // The precise host/device concurrency argument (HOST_COHERENT alone
  // does not settle this -- it only makes a write visible without an
  // explicit flush, it says nothing about read/read concurrency, which
  // needs its own argument): lightingPayloadBytes() is called only after
  // a runFrame() call has already returned. At that point, that same
  // frame's own real write into cameraBuffer_ (inside runFrame() itself)
  // has already completed on the CPU side -- ordinary sequential
  // execution, not a synchronization claim. Whether that frame's own
  // *GPU* work (which reads cameraBuffer_ via the shader's uniform
  // binding) has *also* finished executing by then is a separate
  // question this test does not need to answer, because it does not
  // matter: this test only ever *reads* cameraBuffer_'s bytes, never
  // writes them, so at worst this is a host read concurrent with a GPU
  // read of the identical bytes -- a read/read pair, which is never a
  // data race in any memory model, coherent or not (only a read/write or
  // write/write pair is). No new wait, no new synchronization primitive,
  // is needed for this test to be safe. Every further frame below goes
  // through the exact same acquireNextTarget()/Step 0/updateTransforms()/submit()/
  // present() sequence the 3 frames above already did -- nothing here
  // bypasses or reorders it.
  using atlantis::runtime::RuntimeSmokeTestAccess;

  // The real, default integrated_showcase_demo_scene.scene.txt declares
  // one Directional light node and zero Point lights -- this test adds
  // its own Point light below and checks it coexists with the scene's
  // own Directional one, not that no light is present yet.
  const FrameLightingData beforeAnyLight = RuntimeSmokeTestAccess::lightingPayloadBytes(app);
  REQUIRE(beforeAnyLight.directionalLightCount == 1);
  REQUIRE(beforeAnyLight.pointLightCount == 0);

  // Plan 0052 P10 (Spec 0052 ruling Q5 H-a; Spec 0022's surviving contract,
  // Correction 2026-10-06): the live edits go through the Runtime World's
  // operation boundary, as any client's would -- submitted between frames,
  // applied by the next runFrame()'s first statement, observed as events.
  // The new light gets its Light before its WorldMatrix (Correction J1:
  // Light{} is Directional, and only a Light + WorldMatrix holder counts
  // toward the light limits).
  namespace access = atlantis::world::access;
  access::RuntimeWorldAccess& boundary = RuntimeSmokeTestAccess::worldAccess(app);
  const auto lightType = ecs::componentTypeId<Light>();
  const auto matrixType = ecs::componentTypeId<WorldMatrix>();
  const auto lightField = [](std::string_view name) { return atlantis::schema::fieldId("world::Light", name); };
  const auto column3 = atlantis::schema::fieldId("world::WorldMatrix", "column3");
  const auto newLight = atlantis::asset_system::parseEntityGuid("52005200-0000-4000-8000-000000000001").value();
  // Plan 0053 M5 (Spec 0053 ruling Q6, C2): the nine commands that build the
  // light are one transaction, applied all or nothing by the same first
  // statement of runFrame(); committed, they emit the same nine events.
  const access::TransactionTicket creation = boundary.submitTransaction({
      access::CreateEntity{newLight},
      access::AddComponent{newLight, lightType},
      access::SetProperty{{newLight, lightType, lightField("kind")}, access::EnumValue{1}},  // Point
      access::SetProperty{{newLight, lightType, lightField("color")}, std::array<float, 3>{0.2f, 0.4f, 0.9f}},
      access::SetProperty{{newLight, lightType, lightField("intensity")}, 2.5f},
      access::SetProperty{{newLight, lightType, lightField("range")}, 5.0f},
      access::AddComponent{newLight, ecs::componentTypeId<Transform>()},
      access::AddComponent{newLight, matrixType},
      access::SetProperty{{newLight, matrixType, column3}, std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}},
  });
  REQUIRE(creation.count == 9);

  // The next real windowed frame -- a real acquire/Step 0/submit/present
  // cycle, identical in shape to the 3 frames above -- applies and
  // publishes them.
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(boundary.drainFailures().empty());
  const std::vector<access::Event> addedEvents = boundary.drainEvents();
  REQUIRE(addedEvents.size() == 9);  // one per command, in order
  CHECK(addedEvents.front() == access::Event{access::EntityCreated{newLight}});
  CHECK(addedEvents.back() ==
        access::Event{access::PropertyChanged{{newLight, matrixType, column3},
                                              std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}}});
  const FrameLightingData afterLightAdded = RuntimeSmokeTestAccess::lightingPayloadBytes(app);
  CHECK(afterLightAdded.directionalLightCount == 1);
  CHECK(afterLightAdded.pointLightCount == 1);
  CHECK(afterLightAdded.pointLights[0].position[0] == 1.0f);
  CHECK(afterLightAdded.pointLights[0].position[1] == 1.0f);
  CHECK(afterLightAdded.pointLights[0].position[2] == 1.0f);
  CHECK(afterLightAdded.pointLights[0].color[0] == 0.2f);
  CHECK(afterLightAdded.pointLights[0].color[1] == 0.4f);
  CHECK(afterLightAdded.pointLights[0].color[2] == 0.9f);
  CHECK(afterLightAdded.pointLights[0].intensity == 2.5f);

  // A world-matrix edit alone is seen by the next frame's collection.
  boundary.submit(
      access::SetProperty{{newLight, matrixType, column3}, std::array<float, 4>{-2.0f, 3.0f, 0.5f, 1.0f}});
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(boundary.drainEvents().size() == 1);
  const FrameLightingData afterTransformMoved = RuntimeSmokeTestAccess::lightingPayloadBytes(app);
  CHECK(afterTransformMoved.pointLightCount == 1);
  CHECK(afterTransformMoved.pointLights[0].position[0] == -2.0f);
  CHECK(afterTransformMoved.pointLights[0].position[1] == 3.0f);
  CHECK(afterTransformMoved.pointLights[0].position[2] == 0.5f);

  // Light entity removal is seen by the next frame, and the freed slot is
  // zeroed.
  boundary.submit(access::DestroyEntity{newLight});
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(boundary.drainEvents() == std::vector<access::Event>{access::EntityDestroyed{newLight}});
  CHECK(boundary.drainFailures().empty());
  const FrameLightingData afterLightRemoved = RuntimeSmokeTestAccess::lightingPayloadBytes(app);
  CHECK(afterLightRemoved.directionalLightCount == 1);
  CHECK(afterLightRemoved.pointLightCount == 0);
  CHECK(afterLightRemoved.pointLights[0].intensity == 0.0f);

  const RuntimeExitReason reason = app.shutdown();
  REQUIRE(reason == RuntimeExitReason::Success);
}

// Plan 0044 Milestone 2 item 3: the full Runtime bloom path -- a scene
// whose active camera turns bloom on (bloom_demo, bloom=0.8 1.0), so the
// Runtime builds the twelve bloom targets in its resize branch and hands
// drawFrame() a BloomInput from the camera every frame, through the real
// windowed acquire/submit/present path, under fatal Validation Layers. A
// separate TEST_CASE: catch_discover_tests runs each in its own process,
// so the same-process multiple-windowed-lifecycle limitation noted above
// does not apply under ctest.
TEST_CASE("Runtime renders real windowed frames with bloom on when the scene's camera turns it on",
          "[runtime][gpu][bloom]") {
  BootstrapConfig config = buildSmokeConfig();
  config.assetCatalogPath = ATLANTIS_ASSET_CATALOG_PATH;
  config.sceneAsset = sceneGuidFromDefinition(ATLANTIS_RUNTIME_BLOOM_SCENE_GUID);

  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  CHECK(atlantis::runtime::RuntimeSmokeTestAccess::hasBloomPipelines(app));
  CHECK(atlantis::runtime::RuntimeSmokeTestAccess::sceneWantsBloom(app));

  constexpr int kSmokeTestFrameCount = 3;
  for (int i = 0; i < kSmokeTestFrameCount && app.shouldContinue(); ++i) {
    app.runFrame();
  }
  REQUIRE(app.shouldContinue());  // no frame failed; no validation hit aborted
  CHECK(atlantis::runtime::RuntimeSmokeTestAccess::hasBloomTargets(app));

  const RuntimeExitReason reason = app.shutdown();
  REQUIRE(reason == RuntimeExitReason::Success);
}

// Plan 0054 M5 (Spec 0054 R11, the north star): CLI -> Connection -> World API
// -> ECS -> render extraction -> Renderer, on the running default scene, under
// fatal Validation Layers. The CLI holds only its connection (opened through
// RuntimeApplication::openConnection()); the test reads the frame's lighting
// bytes through the existing smoke friend. The default scene's one light is
// Directional, 0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea, intensity 3, and
// extraction copies Light::intensity verbatim (scene_extraction.cpp).
TEST_CASE("Runtime: a CLI `entity set` on the default scene's light reaches the next frame's lighting",
          "[runtime][gpu][connection]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const FrameLightingData before = atlantis::runtime::RuntimeSmokeTestAccess::lightingPayloadBytes(app);
  REQUIRE(before.directionalLightCount == 1);
  CHECK(before.directionalLights[0].intensity == 3.0f);

  // Declared after `app`, so destroyed before it (the endpoint CHECKs this).
  const auto connection = app.openConnection();
  std::ostringstream out;
  atlantis::cli::Commands commands(*connection, out);
  const std::string light = "0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea";
  REQUIRE(commands.run("entity set " + light + " Light.intensity 6") == atlantis::cli::Outcome::Submitted);

  // The next real windowed frame applies the command first, then renders it.
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const FrameLightingData after = atlantis::runtime::RuntimeSmokeTestAccess::lightingPayloadBytes(app);
  REQUIRE(after.directionalLightCount == 1);
  CHECK(after.directionalLights[0].intensity == 6.0f);
  // Nothing else about the light moved.
  CHECK(std::memcmp(before.directionalLights[0].direction, after.directionalLights[0].direction,
                    sizeof(before.directionalLights[0].direction)) == 0);
  CHECK(std::memcmp(before.directionalLights[0].color, after.directionalLights[0].color,
                    sizeof(before.directionalLights[0].color)) == 0);
  CHECK(commands.reportPending() == atlantis::cli::Outcome::Done);
  CHECK(out.str() == "ok " + light + " Light.intensity = 6\n");

  const RuntimeExitReason reason = app.shutdown();
  REQUIRE(reason == RuntimeExitReason::Success);
}

// Plan 0055 M3 (Spec 0055 R3; P8, ruling Q2 C1): the frame data a step
// reports is the frame just drawn -- its lighting block and camera matrices
// as the frame wrote them to the camera uniform (read through the smoke
// friend), and its draw-item count -- before and after an edit applies.
TEST_CASE("Runtime: captureFrameData() equals the frame just drawn", "[runtime][gpu][control]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  CHECK(app.captureFrameData().error() == atlantis::connection::ControlError::NotRendering);  // nothing drawn yet

  const auto equalsFrame = [&](const atlantis::connection::FrameData& data) {
    const FrameLightingData lighting = atlantis::runtime::RuntimeSmokeTestAccess::lightingPayloadBytes(app);
    REQUIRE(data.directionalLights.size() == lighting.directionalLightCount);
    REQUIRE(data.pointLights.size() == lighting.pointLightCount);
    for (std::size_t i = 0; i < data.directionalLights.size(); ++i) {
      const auto& gpu = lighting.directionalLights[i];
      CHECK(std::memcmp(data.directionalLights[i].direction.data(), gpu.direction, sizeof(gpu.direction)) == 0);
      CHECK(std::memcmp(data.directionalLights[i].color.data(), gpu.color, sizeof(gpu.color)) == 0);
      CHECK(std::memcmp(&data.directionalLights[i].intensity, &gpu.intensity, sizeof(float)) == 0);
    }
    for (std::size_t i = 0; i < data.pointLights.size(); ++i) {
      const auto& gpu = lighting.pointLights[i];
      CHECK(std::memcmp(data.pointLights[i].position.data(), gpu.position, sizeof(gpu.position)) == 0);
      CHECK(std::memcmp(data.pointLights[i].color.data(), gpu.color, sizeof(gpu.color)) == 0);
      CHECK(std::memcmp(&data.pointLights[i].intensity, &gpu.intensity, sizeof(float)) == 0);
      CHECK(std::memcmp(&data.pointLights[i].range, &gpu.range, sizeof(float)) == 0);
    }
    const std::array<float, 32> camera = atlantis::runtime::RuntimeSmokeTestAccess::cameraMatrixFloats(app);
    CHECK(std::memcmp(data.view.data(), camera.data(), sizeof(float) * 16) == 0);
    CHECK(std::memcmp(data.projection.data(), camera.data() + 16, sizeof(float) * 16) == 0);
    // integrated_showcase_demo: six Renderables, all drawn (see the smoke test above).
    CHECK(data.drawItemCount == 6);
  };

  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto before = app.captureFrameData();
  REQUIRE(before.isOk());
  equalsFrame(before.value());
  REQUIRE(before.value().directionalLights.size() == 1);
  CHECK(before.value().directionalLights[0].intensity == 3.0f);
  CHECK(before.value().exposureCompensationEv == 0.0f);

  {
    const auto connection = app.openConnection();
    const auto light = atlantis::asset_system::parseEntityGuid("0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea").value();
    connection->submit(atlantis::world::access::SetProperty{
        {light, atlantis::world::ecs::componentTypeId<atlantis::world::Light>(),
         atlantis::schema::fieldId("world::Light", "intensity")},
        6.0f});
    const auto camera = atlantis::asset_system::parseEntityGuid("49cb0605-ee2a-4a3b-a0e7-2e1139d11828").value();
    connection->submit(atlantis::world::access::SetProperty{
        {camera, atlantis::world::ecs::componentTypeId<atlantis::world::Camera>(),
         atlantis::schema::fieldId("world::Camera", "exposureCompensationEv")},
        -1.25f});
    auto viewport = app.viewportNavigation({});
    REQUIRE(viewport.isOk());
    viewport.value().sceneCamera.fovYRadians = 0.8f;
    app.setControlViewportCamera(viewport.value().sceneCamera);
    app.runFrame();
    REQUIRE(app.shouldContinue());
    const auto after = app.captureFrameData();
    REQUIRE(after.isOk());
    equalsFrame(after.value());
    CHECK(after.value().directionalLights[0].intensity == 6.0f);
    CHECK(after.value().exposureCompensationEv == -1.25f);
    CHECK(after.value().projection != before.value().projection);
  }

  const RuntimeExitReason reason = app.shutdown();
  REQUIRE(reason == RuntimeExitReason::Success);
}

// Plan 0055 M4 (Spec 0055 R3, ruling Q2 P-a; ADR-0106 D4): on the running
// default scene, under fatal Validation Layers, with the control driving the
// frames as atlantis_runtime's loop does: paused, submitted commands stay
// pending across frames (no event, the frame's lighting unchanged); a step of
// n applies exactly n frames' worth (one command submitted before each); once
// resumed, every frame applies again.
TEST_CASE("Runtime: pause holds command application; step n applies exactly n frames; resume restores it",
          "[runtime][gpu][control]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  atlantis::runtime::RuntimeControlHost::Options options;
  options.recordDiagnostics = false;
  atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app), options);
  const auto frame = [&] {
    control.beforeFrame();
    app.runFrame();
    control.afterFrame();
    REQUIRE(app.shouldContinue());
  };
  const auto intensity = [&] {
    return atlantis::runtime::RuntimeSmokeTestAccess::lightingPayloadBytes(app).directionalLights[0].intensity;
  };
  frame();
  REQUIRE(intensity() == 3.0f);

  const auto connection = app.openConnection();
  const auto light = atlantis::asset_system::parseEntityGuid("0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea").value();
  const atlantis::world::access::PropertyAddress address{
      light, atlantis::world::ecs::componentTypeId<atlantis::world::Light>(),
      atlantis::schema::fieldId("world::Light", "intensity")};
  const auto changes = connection->subscribe(atlantis::connection::EventFilter{});
  const auto set = [&](float value) { connection->submit(atlantis::world::access::SetProperty{address, value}); };

  control.pause();
  set(4.0f);
  frame();
  frame();
  frame();
  CHECK(intensity() == 3.0f);  // held: the command is still pending
  CHECK(connection->drainEvents(changes).value().empty());
  CHECK(connection->getProperty(address).value() == atlantis::world::access::PropertyValue(3.0f));

  int completed = 0;
  control.step(atlantis::connection::StepRequest{2, std::nullopt},
               [&](const atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>& r) {
                 REQUIRE(r.isOk());
                 CHECK(r.value().data.directionalLights[0].intensity == 5.0f);
                 ++completed;
               });
  frame();  // released: applies 4
  CHECK(intensity() == 4.0f);
  set(5.0f);
  frame();  // released: applies 5; the step completes
  CHECK(intensity() == 5.0f);
  CHECK(completed == 1);
  set(6.0f);
  frame();
  frame();  // held again
  CHECK(intensity() == 5.0f);
  CHECK(connection->drainEvents(changes).value().size() == 2);  // exactly the two released applications

  control.resume();
  frame();
  CHECK(intensity() == 6.0f);
  set(7.0f);
  frame();
  CHECK(intensity() == 7.0f);
}

// Plan 0055 M5 (Spec 0055 R3, R8; P8, ruling Q2 C2): a captured image is the
// world the last frame drew, rendered once more offscreen at the
// presentation's extent -- deterministic (two captures of an unchanged world
// are byte-identical), sensitive (an intensity edit changes it), a decodable
// RGBA PNG, and what a step with an image path reports -- under fatal
// Validation Layers.
TEST_CASE("Runtime: a capture is a deterministic, edit-sensitive PNG of the frame at the presentation extent",
          "[runtime][gpu][control][capture]") {
  namespace fs = std::filesystem;
  const fs::path dir = fs::temp_directory_path() / "atlantis_capture_tests" / std::to_string(std::random_device{}());
  fs::create_directories(dir);
  const auto bytes = [](const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  CHECK(app.captureImage((dir / "none.png").string()).error() == atlantis::connection::ControlError::NotRendering);

  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto first = app.captureImage((dir / "a.png").string());
  REQUIRE(first.isOk());
  const auto second = app.captureImage((dir / "b.png").string());
  REQUIRE(second.isOk());
  CHECK(first.value().width > 0);
  CHECK(first.value().height > 0);
  CHECK(second.value() == atlantis::connection::CapturedImage{(dir / "b.png").string(), first.value().width,
                                                              first.value().height});
  const std::string a = bytes(dir / "a.png");
  REQUIRE(a.size() > 8);
  const bool identical = a == bytes(dir / "b.png");  // compared as a bool: Catch must not print PNG bytes
  CHECK(identical);  // determinism
  const auto decoded = atlantis::image_regression::decodePng(dir / "a.png");
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().pixels.width == first.value().width);
  CHECK(decoded.value().pixels.height == first.value().height);

  // The frame loop goes on after a capture.
  app.runFrame();
  REQUIRE(app.shouldContinue());

  {
    const auto connection = app.openConnection();
    const auto light = atlantis::asset_system::parseEntityGuid("0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea").value();
    connection->submit(atlantis::world::access::SetProperty{
        {light, atlantis::world::ecs::componentTypeId<atlantis::world::Light>(),
         atlantis::schema::fieldId("world::Light", "intensity")},
        6.0f});
    atlantis::runtime::RuntimeControlHost::Options options;
    options.recordDiagnostics = false;
    atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app),
                                                  options);
    std::optional<atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>> report;
    control.step(atlantis::connection::StepRequest{1, (dir / "c.png").string()},
                 [&](atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError> r) {
                   report = std::move(r);
                 });
    control.beforeFrame();
    app.runFrame();
    control.afterFrame();
    REQUIRE(app.shouldContinue());
    REQUIRE(report.has_value());
    REQUIRE(report->isOk());
    CHECK(report->value().data.directionalLights[0].intensity == 6.0f);
    REQUIRE(report->value().image.has_value());
    CHECK(report->value().image->path == (dir / "c.png").string());
    const bool changed = bytes(dir / "c.png") != a;
    CHECK(changed);  // sensitivity
  }

  const RuntimeExitReason reason = app.shutdown();
  REQUIRE(reason == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}

TEST_CASE("Runtime previews a nonresident mesh between ordinary window frames", "[runtime][gpu][preview]") {
  namespace as = atlantis::asset_system;
  namespace ac = atlantis::connection::assets;
  namespace fs = std::filesystem;
  const auto dir = fs::temp_directory_path() / ("atlantis_preview_frames_" + std::to_string(std::random_device{}()));
  fs::create_directories(dir);
  const BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  const auto guid = as::parseAssetGuid("58e57a64-ad60-4925-b6d6-6561540e8476").value();  // off-origin quad
  const auto catalog = as::loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(catalog.isOk());
  const auto* record = catalog.value().find(guid);
  REQUIRE(record);
  REQUIRE_FALSE(RuntimeSmokeTestAccess::hasMesh(app, record->assetId));
  const auto materialGuid = as::parseAssetGuid("1542b95d-74b5-48ba-82be-eddbe2843129").value();
  const auto* materialRecord = catalog.value().find(materialGuid);
  REQUIRE(materialRecord);
  const auto material = as::loadPreviewMaterialAsset(*materialRecord);
  REQUIRE(material.isOk());
  const auto* textureRecord = catalog.value().find(material.value().textureAsset);
  REQUIRE(textureRecord);
  const auto texture = as::loadPreviewBaseColorTexture(*textureRecord);
  REQUIRE(texture.isOk());

  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto before = app.captureFrameData();
  REQUIRE(before.isOk());
  const auto generation = app.sceneGeneration();
  REQUIRE(app.captureImage((dir / "before.png").string()).isOk());
  for (int i = 0; i < 3; ++i) {
    app.runFrame();  // ordinary submission can still be in flight when preview records
    REQUIRE(app.shouldContinue());
    auto mesh = as::loadStaticMeshPreviewAsset(*record);
    REQUIRE(mesh.isOk());
    auto shaderConfig = config;
    if (i == 0) shaderConfig.outputTransformUnormVertexShaderSpirvPath.clear();
    const auto preview = app.previewMesh(shaderConfig, guid, mesh.value());
    const auto pair = app.previewMeshMaterial(shaderConfig, guid, materialGuid, mesh.value(),
                                               material.value(), texture.value());
    if (i == 0) {
      REQUIRE(preview.isErr());
      CHECK(preview.error() == ac::PreviewError::RenderFailed);
      REQUIRE(pair.isErr());
      CHECK(pair.error() == ac::MeshMaterialPreviewError::RenderFailed);
    } else {
      REQUIRE(preview.isOk());
      CHECK(preview.value().guid == guid);
      CHECK(preview.value().width == ac::kPreviewDimension);
      CHECK(preview.value().height == ac::kPreviewDimension);
      CHECK_FALSE(preview.value().png.empty());
      CHECK(preview.value().png.size() <= ac::kPreviewPngMaxBytes);
      REQUIRE(pair.isOk());
      CHECK(pair.value().meshGuid == guid);
      CHECK(pair.value().materialGuid == materialGuid);
      CHECK(pair.value().png != preview.value().png);
    }
    CHECK(app.shouldContinue());
    CHECK_FALSE(RuntimeSmokeTestAccess::hasIncompletePreview(app));
  }
  CHECK_FALSE(RuntimeSmokeTestAccess::hasMesh(app, record->assetId));
  CHECK(app.sceneGeneration() == generation);
  app.runFrame();
  const auto after = app.captureFrameData();
  REQUIRE(after.isOk());
  CHECK(after.value() == before.value());
  REQUIRE(app.captureImage((dir / "after.png").string()).isOk());
  const auto beforeImage = atlantis::image_regression::decodePng(dir / "before.png");
  const auto afterImage = atlantis::image_regression::decodePng(dir / "after.png");
  REQUIRE(beforeImage.isOk());
  REQUIRE(afterImage.isOk());
  const bool identical = beforeImage.value().pixels.rgba8 == afterImage.value().pixels.rgba8;
  CHECK(identical);
  CHECK(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}

TEST_CASE("Runtime retains pair upload and draw resources through its terminal drain", "[runtime][gpu][preview-pair]") {
  namespace as = atlantis::asset_system;
  namespace ac = atlantis::connection::assets;
  auto config = buildSmokeConfig();
  config.previewStudioArtifactPath = config.environmentArtifactPath;
  config.previewStudioMetadataPath = config.environmentMetadataPath;
  config.pbrIblOcclusionNormalPackedFragmentShaderSpirvPath =
      std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map_occlusion_packed.frag.spv";
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  const auto meshGuid = as::parseAssetGuid("58e57a64-ad60-4925-b6d6-6561540e8476").value();
  const auto materialGuid = as::parseAssetGuid("1542b95d-74b5-48ba-82be-eddbe2843129").value();
  const auto catalog = as::loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(catalog.isOk());
  const auto* meshRecord = catalog.value().find(meshGuid);
  const auto* materialRecord = catalog.value().find(materialGuid);
  REQUIRE(meshRecord);
  REQUIRE(materialRecord);
  const auto mesh = as::loadStaticMeshPreviewAsset(*meshRecord);
  const auto material = as::loadPreviewMaterialAsset(*materialRecord);
  REQUIRE(mesh.isOk());
  REQUIRE(material.isOk());
  const auto* textureRecord = catalog.value().find(material.value().textureAsset);
  REQUIRE(textureRecord);
  const auto texture = as::loadPreviewBaseColorTexture(*textureRecord);
  REQUIRE(texture.isOk());
  const auto normalGuid = as::parseAssetGuid("5e99757a-d524-4aaf-b665-0d308aa7ae99").value();
  const auto* normalRecord = catalog.value().find(normalGuid);
  REQUIRE(normalRecord);
  const auto normal = as::loadPreviewBaseColorTexture(*normalRecord);
  REQUIRE(normal.isOk());
  auto mapped = material.value();
  mapped.normalMapTexture = normalRecord->assetId;
  mapped.emissiveTexture = as::assetKey(materialGuid);
  mapped.emissiveFactor[0] = 0.5f;
  mapped.metallicRoughnessMap = as::assetKey(materialGuid) + 1;
  mapped.occlusionMap = as::assetKey(materialGuid) + 2;
  auto packed = normal.value();
  packed.width = packed.height = packed.mipCount = 1;
  packed.pixelBytes.assign({0, 128, 180, 255});
  auto occlusion = packed;
  occlusion.pixelBytes.assign({192, 0, 0, 255});
  app.runFrame();
  REQUIRE(app.shouldContinue());
  auto badStudio = config;
  badStudio.previewStudioArtifactPath.clear();
  CHECK(app.previewMeshMaterial(badStudio, meshGuid, materialGuid, mesh.value(), mapped, texture.value(),
                                &normal.value(), &texture.value(), &packed, &occlusion, true).isErr());
  CHECK_FALSE(RuntimeSmokeTestAccess::hasIncompletePreview(app));
  CHECK(app.previewMeshMaterial(config, meshGuid, materialGuid, mesh.value(), mapped, texture.value(),
                                &normal.value(), &texture.value(), &packed, &occlusion, true).isOk());
  CHECK_FALSE(RuntimeSmokeTestAccess::hasIncompletePreview(app));
  const auto failed = RuntimeSmokeTestAccess::failPairPreviewCompletion(
      app, config, meshGuid, materialGuid, mesh.value(), mapped, texture.value(), &normal.value(), &texture.value(),
      &packed, &occlusion);
  CHECK(failed.error() == ac::MeshMaterialPreviewError::Unavailable);
  CHECK_FALSE(app.shouldContinue());
  CHECK(RuntimeSmokeTestAccess::hasIncompletePreview(app));
  CHECK(app.previewMeshMaterial(config, meshGuid, materialGuid, mesh.value(), material.value(), texture.value()).error() ==
        ac::MeshMaterialPreviewError::Unavailable);
  CHECK(app.previewMesh(config, meshGuid, mesh.value()).error() == ac::PreviewError::Unavailable);
  CHECK(app.shutdown() == RuntimeExitReason::UnrecoverableRuntimeError);
  CHECK_FALSE(RuntimeSmokeTestAccess::hasIncompletePreview(app));
}

TEST_CASE("Runtime retains unconfirmed preview resources through its terminal drain", "[runtime][gpu][preview]") {
  namespace as = atlantis::asset_system;
  namespace ac = atlantis::connection::assets;
  const BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  const auto guid = as::parseAssetGuid("58e57a64-ad60-4925-b6d6-6561540e8476").value();
  const auto catalog = as::loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(catalog.isOk());
  const auto* record = catalog.value().find(guid);
  REQUIRE(record);
  const auto mesh = as::loadStaticMeshPreviewAsset(*record);
  REQUIRE(mesh.isOk());
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto failed = RuntimeSmokeTestAccess::failPreviewCompletion(app, config, mesh.value(), guid);
  REQUIRE(failed.isErr());
  CHECK(failed.error() == ac::PreviewError::Unavailable);
  CHECK_FALSE(app.shouldContinue());
  CHECK_FALSE(app.meshPreviewAvailable());
  CHECK(app.previewMesh(config, guid, mesh.value()).error() == ac::PreviewError::Unavailable);
  CHECK(RuntimeSmokeTestAccess::hasIncompletePreview(app));
  // The injected completion failure left a real Vulkan submission undrained.
  // Shutdown now uses the real wait and releases its scratch before the Device.
  CHECK(app.shutdown() == RuntimeExitReason::UnrecoverableRuntimeError);
  CHECK_FALSE(RuntimeSmokeTestAccess::hasIncompletePreview(app));
}

// Plan 0055 M7 (Spec 0055 R8, ruling Q7 A-a; J4): the north star in one
// process, every link public -- the `atlantis` command layer and its JSON,
// over a RemoteConnection and RemoteControl on a real loopback socket, to a
// RemoteServer polled after each frame of a windowed RuntimeApplication whose
// RuntimeControlHost drives its frames, exactly as atlantis_runtime --listen
// runs them. The client's waits run those frames (J4). Under fatal
// Validation Layers.
namespace {

namespace json = atlantis::connection::json;

class NorthStarBatch final : public atlantis::cli::QueryBatch {
 public:
  explicit NorthStarBatch(atlantis::remote::RemoteSession& session) : session_(session) {}
  std::vector<atlantis::Result<std::vector<atlantis::schema::TypeId>, atlantis::world::access::AccessError>>
  listComponents(std::span<const atlantis::asset_system::EntityGuid> entities) override {
    return session_.listComponents(entities);
  }
  std::vector<atlantis::Result<atlantis::world::access::PropertyValue, atlantis::world::access::AccessError>>
  getProperties(std::span<const atlantis::world::access::PropertyAddress> addresses) override {
    return session_.getProperties(addresses);
  }

 private:
  atlantis::remote::RemoteSession& session_;
};

// The attached Runtime and a `--json` command line against it.
struct Attached {
  explicit Attached(RuntimeApplication& application)
      : app(application), control(atlantis::runtime::RuntimeControlHost::forApplication(app), options()) {
    auto listening = atlantis::remote::RemoteServer::listen(
        0, atlantis::remote::generateToken(), app.sceneGuid(), [this] { return app.openConnection(); }, &control);
    REQUIRE(listening.isOk());
    server = std::move(listening.value());
    atlantis::remote::RemoteOptions remoteOptions;
    remoteOptions.whileWaiting = [this] {
      control.beforeFrame();
      app.runFrame();
      control.afterFrame();
      server->poll();
    };
    auto connected = atlantis::remote::connectRemote(server->session(), remoteOptions);
    REQUIRE(connected.isOk());
    session = std::move(connected.value());
    batch = std::make_unique<NorthStarBatch>(*session);
    atlantis::cli::InvocationOptions invocationOptions;
    invocationOptions.json = true;
    invocation = std::make_unique<atlantis::cli::Invocation>(session->connection(), &session->control(), batch.get(),
                                                             out, err, invocationOptions);
  }

  static atlantis::runtime::RuntimeControlHost::Options options() {
    atlantis::runtime::RuntimeControlHost::Options o;
    o.recordDiagnostics = false;  // Core's sink stays the test process's
    return o;
  }

  // One command; its envelope, which must say ok.
  json::Value run(const std::vector<std::string>& command) {
    out.str({});
    err.str({});
    INFO(command[0] << " " << (command.size() > 1 ? command[1] : ""));
    REQUIRE(invocation->run(command) == 0);
    auto envelope = json::parse(out.str());
    REQUIRE(envelope.isOk());
    CHECK(envelope.value().find("ok")->asBool());
    REQUIRE_FALSE(session->failure().has_value());
    return *envelope.value().find("result");
  }

  RuntimeApplication& app;
  atlantis::runtime::RuntimeControlHost control;
  std::unique_ptr<atlantis::remote::RemoteServer> server;
  std::unique_ptr<atlantis::remote::RemoteSession> session;
  std::unique_ptr<NorthStarBatch> batch;
  std::ostringstream out;
  std::ostringstream err;
  std::unique_ptr<atlantis::cli::Invocation> invocation;
};

[[nodiscard]] float asFloat(const json::Value& value) {
  float out = 0.0f;
  REQUIRE(value.toFloat(out));
  return out;
}

// Finds the light by its kind, reads its intensity, sets it to `to`, pauses,
// steps one frame with an image, and checks the frame data and the image.
// Returns the light's GUID.
// `imageChanges`: whether the light can change the image at all -- false for
// a light (and its range) outside the scene camera's view.
void runNorthStar(RuntimeApplication& app, std::string_view kind, std::string_view expectedGuid, float from, float to,
                  const std::optional<std::array<float, 3>>& pointPosition, bool imageChanges = true) {
  namespace fs = std::filesystem;
  const fs::path dir = fs::temp_directory_path() / "atlantis_north_star" / std::to_string(std::random_device{}());
  fs::create_directories(dir);
  Attached attached(app);

  // Find: entity list --with Light --where Light.kind=<kind>
  const json::Value found = attached.run(
      {"entity", "list", "--with", "Light", "--where", "Light.kind=" + std::string(kind)});
  std::vector<std::string> guids;
  for (const json::Value& entry : found.asArray()) guids.push_back(entry.find("guid")->asString());
  REQUIRE(std::find(guids.begin(), guids.end(), std::string(expectedGuid)) != guids.end());
  const std::string guid(expectedGuid);

  // Read.
  CHECK(asFloat(*attached.run({"property", "get", guid, "Light.intensity"}).find("value")) == from);

  // The pre-edit image.
  attached.run({"runtime", "pause"});
  const json::Value beforeStep =
      attached.run({"runtime", "step", "--capture", (dir / "before.png").string()});
  CHECK(beforeStep.find("applied")->asBool());

  // Modify: a write while paused stays pending until the step.
  const json::Value set = attached.run({"property", "set", guid, "Light.intensity", std::to_string(to)});
  CHECK(set.find("outcome")->find("pending")->asBool());
  CHECK(asFloat(*attached.run({"property", "get", guid, "Light.intensity"}).find("value")) == from);

  // Step and capture.
  const json::Value stepped = attached.run({"runtime", "step", "--capture", (dir / "after.png").string()});
  const json::Value& frameData = *stepped.find("capture")->find("frameData");
  if (pointPosition) {
    bool matched = false;
    for (const json::Value& light : frameData.find("pointLights")->asArray()) {
      const auto& position = light.find("position")->asArray();
      if (std::fabs(asFloat(position[0]) - (*pointPosition)[0]) < 1e-3f &&
          std::fabs(asFloat(position[1]) - (*pointPosition)[1]) < 1e-3f &&
          std::fabs(asFloat(position[2]) - (*pointPosition)[2]) < 1e-3f) {
        CHECK(asFloat(*light.find("intensity")) == to);  // exactly
        matched = true;
      }
    }
    CHECK(matched);
  } else {
    REQUIRE(frameData.find("directionalLights")->asArray().size() == 1);
    CHECK(asFloat(*frameData.find("directionalLights")->asArray()[0].find("intensity")) == to);  // exactly
  }
  CHECK(asFloat(*attached.run({"property", "get", guid, "Light.intensity"}).find("value")) == to);

  // The image changed.
  const auto bytes = [](const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };
  const std::string before = bytes(dir / "before.png");
  REQUIRE(before.size() > 8);
  const bool changed = bytes(dir / "after.png") != before;  // a bool: Catch must not print PNG bytes
  if (imageChanges) {
    CHECK(changed);
  } else {
    WARN("image changed: " << (changed ? "yes" : "no (the light is outside the camera's view)"));
  }
  attached.run({"runtime", "resume"});
  std::error_code ec;
  fs::remove_all(dir, ec);
}

}  // namespace

TEST_CASE("Runtime: the north star in process -- the default scene's Directional light, 3 to 6",
          "[runtime][gpu][north_star]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  app.runFrame();
  REQUIRE(app.shouldContinue());
  runNorthStar(app, "Directional", "0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea", 3.0f, 6.0f, std::nullopt);
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Runtime: the north star in process -- Bistro's point light 6b63b12c, 12 to 24",
          "[runtime][gpu][north_star][bistro]") {
#if !defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
  SKIP("Bistro content is not present (the content-gated build step was not declared)");
#else
  BootstrapConfig config = buildSmokeConfig();
  config.sceneAsset = atlantis::asset_system::deriveAssetGuid(
      sceneGuidFromDefinition(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID), "scene");
  // As atlantis_runtime's `bistro` entry: lit by its own lights only.
  config.environmentArtifactPath.clear();
  config.environmentMetadataPath.clear();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  app.runFrame();
  REQUIRE(app.shouldContinue());
  // Spec 0055 R8's light, exactly: found, read (12), set (24), stepped and
  // captured, its frame data 24 exactly. It and its 6 m range lie about 106
  // degrees off the scene camera's axis (camera at (-18.358, 1.7, 15.084), pitch
  // 0.1424, yaw -1.0472, since Spec 0067's Correction; about 82 degrees from
  // the earlier pose), outside the view, so no pixel can change (verified from
  // both poses: even 2000 leaves the capture byte-identical) -- reported as a
  // deviation in the implementing PR.
  runNorthStar(app, "Point", "6b63b12c-9cde-4ae2-8391-c0b4cefadb7d", 12.0f, 24.0f,
               std::array<float, 3>{-39.615f, 3.255f, -5.032f}, /*imageChanges=*/false);
  // The same chain on a point light in view (the cafe's, overlay node 59)
  // shows the next frame's image change on Bistro.
  runNorthStar(app, "Point", "425c3b17-dcac-4148-831c-22a454829357", 4.5f, 9.0f,
               std::array<float, 3>{-7.966f, 3.42f, 9.084f});
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
#endif
}

// --- Plan 0056 M6 (Spec 0056 R4; P6, P7, ADR-0108 D3/D4): the frame with an
// overlay attached, under fatal Validation Layers. ------------------------------

namespace {

[[nodiscard]] atlantis::runtime::OverlayShaderPaths overlayShaders() {
  static const std::string vertex = std::string(ATLANTIS_RUNTIME_EDITOR_UI_SHADER_DIR) + "/editor_ui.vert.spv";
  static const std::string fragment = std::string(ATLANTIS_RUNTIME_EDITOR_UI_SHADER_DIR) + "/editor_ui.frag.spv";
  return {vertex, fragment};
}

// A FrameOverlay with a settable Viewport size, an empty UI and a 1x1 atlas.
class FakeOverlay final : public atlantis::runtime::FrameOverlay {
 public:
  void onPlatformEvent(const atlantis::platform::PlatformEvent&) override { ++events; }
  [[nodiscard]] atlantis::rhi::Extent2D viewportExtent() const override { return extent; }
  [[nodiscard]] const atlantis::renderer::UiDrawList& drawList() const override { return list; }
  [[nodiscard]] atlantis::runtime::FontAtlasPixels fontAtlas() const override { return {1, 1, atlas}; }
  [[nodiscard]] std::optional<atlantis::runtime::ViewportCameraOverride> viewportCamera() const override {
    return camera;
  }

  atlantis::rhi::Extent2D extent{320, 200};
  std::optional<atlantis::runtime::ViewportCameraOverride> camera;  // Plan 0062 M2
  atlantis::renderer::UiDrawList list;
  std::array<std::uint8_t, 4> atlas{255, 255, 255, 255};
  int events = 0;
};

}  // namespace

#ifdef ATLANTIS_DEFERRED_FRAME
TEST_CASE("Deferred TAA and DoF captures preserve live history and the next viewport frame", "[runtime][gpu][deferred][taa][dof][capture]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  const auto dir = fs::temp_directory_path() / "atlantis_deferred_taa" / std::to_string(std::random_device{}());
  fs::create_directories(dir);
  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {960, 540};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());
  RuntimeSmokeTestAccess::enableDepthOfField(app);
  const auto frameAfter = [&](bool capture) {
    RuntimeSmokeTestAccess::disableTemporalCamera(app);
    app.runFrame();
    auto pose = RuntimeSmokeTestAccess::enableTemporalCamera(app);
    app.setControlViewportCamera(pose);
    for (int i = 0; i < 5; ++i) app.runFrame();
    REQUIRE(app.shouldContinue());
    for (unsigned axis = 0; axis < 3; ++axis) pose.worldMatrix[12 + axis] += pose.worldMatrix[axis] * 0.04F;
    app.setControlViewportCamera(pose);
    app.runFrame();
    const auto stamp = RuntimeSmokeTestAccess::historyStamp(app);
    RuntimeSmokeTestAccess::checkDeferredDepthOfField(app);
    if (capture) {
      const auto isolated = RuntimeSmokeTestAccess::captureAtExtent(app, (dir / "cold.png").string(), {691, 343});
      REQUIRE(isolated.isOk());
      CHECK(isolated.value().width == 691);
      CHECK(isolated.value().height == 343);
      CHECK(RuntimeSmokeTestAccess::historyStamp(app) == stamp);
      RuntimeSmokeTestAccess::refuseIsolatedAllocation(app, (dir / "refused.png").string());
      CHECK(RuntimeSmokeTestAccess::historyStamp(app) == stamp);
    }
    app.runFrame();
    REQUIRE(app.shouldContinue());
    const auto next = RuntimeSmokeTestAccess::historyStamp(app);
    CHECK(std::get<3>(next) > std::get<3>(stamp));
    return RuntimeSmokeTestAccess::readViewport(app).pixels;
  };
  const auto uncaptured = frameAfter(false);
  const auto captured = frameAfter(true);
  CHECK(std::ranges::equal(uncaptured, captured));
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}
#if defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
TEST_CASE("Deferred SSGI cold captures preserve live temporal history", "[runtime][gpu][deferred][ssgi][capture]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.sceneAsset = atlantis::asset_system::deriveAssetGuid(
      sceneGuidFromDefinition(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID), "scene");
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  const auto dir = fs::temp_directory_path() / "atlantis_deferred_ssgi" / std::to_string(std::random_device{}());
  fs::create_directories(dir);
  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {960, 540};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());
  RuntimeSmokeTestAccess::checkGiPipelineFallback(app, dir / "withheld-gi");
  const auto viewport = [&](bool capture) {
    RuntimeSmokeTestAccess::setDiffuseGiCamera(app, false);
    RuntimeSmokeTestAccess::disableTemporalCamera(app);
    app.runFrame();
    RuntimeSmokeTestAccess::setDiffuseGiCamera(app, true);
    auto pose = RuntimeSmokeTestAccess::enableTemporalCamera(app);
    app.setControlViewportCamera(pose);
    for (int i = 0; i < 5; ++i) app.runFrame();
    REQUIRE(app.shouldContinue());
    RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);
    const auto stamp = RuntimeSmokeTestAccess::historyStamp(app);
    if (capture) {
      const auto result = RuntimeSmokeTestAccess::captureAtExtent(app, (dir / "cold.png").string(), {691, 343});
      REQUIRE(result.isOk());
      CHECK(result.value().width == 691);
      CHECK(result.value().height == 343);
      CHECK(RuntimeSmokeTestAccess::historyStamp(app) == stamp);
      RuntimeSmokeTestAccess::refuseIsolatedAllocation(app, (dir / "refused.png").string());
      CHECK(RuntimeSmokeTestAccess::historyStamp(app) == stamp);
    }
    app.runFrame();
    REQUIRE(app.shouldContinue());
    CHECK(std::get<3>(RuntimeSmokeTestAccess::historyStamp(app)) > std::get<3>(stamp));
    return RuntimeSmokeTestAccess::readViewport(app).pixels;
  };
  const auto without = viewport(false);
  const auto with = viewport(true);
  CHECK(std::ranges::equal(without, with));
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code cleanup;
  fs::remove_all(dir, cleanup);
}
#endif
TEST_CASE("Spec 0212 R3: Forward and Deferred IBL parity, AO, SSGI, and OmitEnvironmentSpecular under Fatal VVL",
          "[runtime][gpu][deferred][pbr][ibl][spec0212]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  const auto dir = fs::temp_directory_path() / "atlantis_spec0212_r3" / std::to_string(std::random_device{}());
  fs::create_directories(dir);

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  // 1. Forward pass first (before materials are switched to Deferred pipelines):
  //    capture Forward IBL (AO off), Forward IBL + AO, and kOmitEnvironmentSpecular isolation.
  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Forward);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto forwardIbl = RuntimeSmokeTestAccess::readViewport(app);

  // kOmitEnvironmentSpecular additive specular isolation on a metallic IBL sphere.
  const auto diagPose = RuntimeSmokeTestAccess::enableTemporalCamera(app);
  RuntimeSmokeTestAccess::disableTemporalCamera(app);
  auto catalogResult = atlantis::asset_system::loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(catalogResult.isOk());
  const auto target = RuntimeSmokeTestAccess::findFirstMetallicIblTarget(app, catalogResult.value());
  REQUIRE(target.has_value());
  atlantis::connection::MetallicEnvironmentDiagnosticRequest diagReq{};
  diagReq.generation = RuntimeSmokeTestAccess::sceneGeneration(app);
  diagReq.camera = diagPose;
  diagReq.extent = {320, 180};
  diagReq.target = *target;
  diagReq.paths = {(dir / "normal.png").string(), (dir / "no_env_spec.png").string(), (dir / "metallic.png").string()};
  const auto diagShaderDir = fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "metallic_environment_diagnostic";
  const auto diagResult = app.captureMetallicEnvironmentDiagnostic(diagReq, catalogResult.value(), config, diagShaderDir);
  REQUIRE(diagResult.isOk());
  CHECK(diagResult.value().usesEnvironmentSpecular);

  const auto normalImg = atlantis::image_regression::decodePng(dir / "normal.png");
  const auto quietImg = atlantis::image_regression::decodePng(dir / "no_env_spec.png");
  REQUIRE(normalImg.isOk());
  REQUIRE(quietImg.isOk());
  REQUIRE(normalImg.value().pixels.rgba8.size() == quietImg.value().pixels.rgba8.size());
  std::size_t strictlyBrighter = 0;
  std::size_t unexpectedDarkening = 0;
  for (std::size_t i = 0; i < normalImg.value().pixels.rgba8.size(); i += 4) {
    bool brighter = false;
    for (std::size_t c = 0; c < 3; ++c) {
      const int withSpec = normalImg.value().pixels.rgba8[i + c];
      const int withoutSpec = quietImg.value().pixels.rgba8[i + c];
      if (withoutSpec > withSpec + 1) ++unexpectedDarkening;
      if (withSpec > withoutSpec + 8) brighter = true;
    }
    if (brighter) ++strictlyBrighter;
  }
  CHECK(unexpectedDarkening == 0);
  CHECK(strictlyBrighter > 50);

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto forwardAo = RuntimeSmokeTestAccess::readViewport(app);

  // 2. Switch once to Deferred and compare IBL (AO off) and IBL + AO against Forward.
  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Deferred);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  const auto deferredIbl = RuntimeSmokeTestAccess::readViewport(app);
  REQUIRE(deferredIbl.pixels.size() == forwardIbl.pixels.size());

  bool drewSurface = false;
  double sumIblDiff = 0.0;
  std::size_t over2Ibl = 0;
  int maxIblDiff = 0;
  const std::size_t pixelCount = forwardIbl.pixels.size() / 4;
  for (std::size_t i = 0; i < forwardIbl.pixels.size(); i += 4) {
    int pxMax = 0;
    for (std::size_t c = 0; c < 3; ++c) {
      drewSurface |= forwardIbl.pixels[i + c] != forwardIbl.pixels[c];
      const int d = std::abs(int{forwardIbl.pixels[i + c]} - int{deferredIbl.pixels[i + c]});
      sumIblDiff += d;
      pxMax = std::max(pxMax, d);
    }
    if (pxMax > 2) ++over2Ibl;
    maxIblDiff = std::max(maxIblDiff, pxMax);
  }
  const double meanIblDiff = sumIblDiff / static_cast<double>(pixelCount * 3);
  const double over2IblPct = 100.0 * static_cast<double>(over2Ibl) / static_cast<double>(pixelCount);
  INFO("Forward vs Deferred IBL (AO off): meanAbsDiff=" << meanIblDiff << " over2Pct=" << over2IblPct
       << "% maxDiff=" << maxIblDiff);
  CHECK(drewSurface);
  CHECK(meanIblDiff < 0.15);
  CHECK(over2IblPct < 0.5);

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  const auto deferredAo = RuntimeSmokeTestAccess::readViewport(app);
  REQUIRE(deferredAo.pixels.size() == forwardAo.pixels.size());
  double sumAoDiff = 0.0;
  std::size_t over2Ao = 0;
  int maxAoDiff = 0;
  for (std::size_t i = 0; i < forwardAo.pixels.size(); i += 4) {
    int pxMax = 0;
    for (std::size_t c = 0; c < 3; ++c) {
      const int d = std::abs(int{forwardAo.pixels[i + c]} - int{deferredAo.pixels[i + c]});
      sumAoDiff += d;
      pxMax = std::max(pxMax, d);
    }
    if (pxMax > 2) ++over2Ao;
    maxAoDiff = std::max(maxAoDiff, pxMax);
  }
  const double meanAoDiff = sumAoDiff / static_cast<double>(pixelCount * 3);
  const double over2AoPct = 100.0 * static_cast<double>(over2Ao) / static_cast<double>(pixelCount);
  INFO("Forward vs Deferred IBL+AO: meanAbsDiff=" << meanAoDiff << " over2Pct=" << over2AoPct
       << "% maxDiff=" << maxAoDiff);
  CHECK(meanAoDiff < 0.25);
  CHECK(over2AoPct < 1.0);

  // 3. Deferred SSGI with environment (7-sampler & 8-sampler deferred/ssgi_compose* binding DFG LUT).
  const auto pose = RuntimeSmokeTestAccess::enableTemporalCamera(app);
  app.setControlViewportCamera(pose);
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, true);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  for (int i = 0; i < 3; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
  for (int i = 0; i < 3; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}

TEST_CASE("Spec 0212 R3: Deferred SSGI without environment binds DFG fallback cleanly under Fatal VVL",
          "[runtime][gpu][deferred][ssgi][pbr][spec0212]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.environmentArtifactPath.clear();
  config.environmentMetadataPath.clear();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  const auto pose = RuntimeSmokeTestAccess::enableTemporalCamera(app);
  app.setControlViewportCamera(pose);
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, true);

  // AO off: deferred/ssgi_compose slot 7 binds opaqueProbe->records[0] fallback.
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  for (int i = 0; i < 3; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);
  const auto noAoPixels = RuntimeSmokeTestAccess::readViewport(app);
  bool nonZeroNoAo = false;
  for (std::size_t i = 0; i < noAoPixels.pixels.size(); i += 4) {
    nonZeroNoAo |= (noAoPixels.pixels[i] != 0 || noAoPixels.pixels[i + 1] != 0 || noAoPixels.pixels[i + 2] != 0);
  }
  CHECK(nonZeroNoAo);

  // AO on: deferred/ssgi_compose_ao slot 8 binds opaqueProbe->records[0] fallback.
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
  for (int i = 0; i < 3; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);
  const auto withAoPixels = RuntimeSmokeTestAccess::readViewport(app);
  bool nonZeroWithAo = false;
  for (std::size_t i = 0; i < withAoPixels.pixels.size(); i += 4) {
    nonZeroWithAo |=
        (withAoPixels.pixels[i] != 0 || withAoPixels.pixels[i + 1] != 0 || withAoPixels.pixels[i + 2] != 0);
  }
  CHECK(nonZeroWithAo);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Spec 0214 R1/R2: Dual-scale GTAO neutrality, concave occlusion, and multi-bounce AO under Fatal VVL",
          "[runtime][gpu][deferred][ao][pbr][spec0214]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Deferred);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  const auto aoOff = RuntimeSmokeTestAccess::readViewport(app);

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  CHECK(RuntimeSmokeTestAccess::deferredAoBytes(app) > 0);
  CHECK(RuntimeSmokeTestAccess::deferredAoBytes(app) <= atlantis::renderer::kDeferredSettledBudget);

  const auto aoFull = RuntimeSmokeTestAccess::readDeferredAoFull(app);
  const auto aoOn = RuntimeSmokeTestAccess::readViewport(app);
  REQUIRE(aoFull.extent.width == 640);
  REQUIRE(aoFull.extent.height == 360);
  REQUIRE(aoOn.pixels.size() == aoOff.pixels.size());

  // 1. Sky rows stay untouched (vis == 255 and zero viewport diff).
  int skyMinVis = 255;
  int skyMaxViewportDiff = 0;
  for (std::uint32_t y = 0; y < 20; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      skyMinVis = std::min(skyMinVis, int{aoFull.pixels[idx]});
      for (std::size_t c = 0; c < 3; ++c) {
        skyMaxViewportDiff = std::max(skyMaxViewportDiff, std::abs(int{aoOff.pixels[idx + c]} - int{aoOn.pixels[idx + c]}));
      }
    }
  }
  CHECK(skyMinVis == 255);
  CHECK(skyMaxViewportDiff == 0);

  // 2. Exposed open surfaces stay neutral (>= 248) while concave contact crevices occlude (<= 210).
  std::size_t neutralSurfacePixels = 0;
  std::size_t occludedPixels = 0;
  int minVis = 255;
  std::size_t darkenedViewportPixels = 0;
  std::size_t anomalousBrightening = 0;
  for (std::uint32_t y = 180; y < 360; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      const int vis = aoFull.pixels[idx];
      minVis = std::min(minVis, vis);
      if (vis >= 248) ++neutralSurfacePixels;
      if (vis <= 210) ++occludedPixels;
      int sumOff = int{aoOff.pixels[idx]} + int{aoOff.pixels[idx + 1]} + int{aoOff.pixels[idx + 2]};
      int sumOn = int{aoOn.pixels[idx]} + int{aoOn.pixels[idx + 1]} + int{aoOn.pixels[idx + 2]};
      if (sumOn + 6 < sumOff) ++darkenedViewportPixels;
      if (sumOn > sumOff + 6) ++anomalousBrightening;
    }
  }
  INFO("Dual-scale GTAO: minVis=" << minVis << " neutralSurfacePixels=" << neutralSurfacePixels
       << " occludedPixels=" << occludedPixels << " darkenedViewportPixels=" << darkenedViewportPixels
       << " anomalousBrightening=" << anomalousBrightening);
  CHECK(neutralSurfacePixels > 20000);
  CHECK(occludedPixels > 500);
  CHECK(minVis <= 175);
  CHECK(darkenedViewportPixels > 500);
  CHECK(anomalousBrightening == 0);

  // 3. R2 Multi-bounce diffuse AO albedo monotonicity (pure IBL):
  //    Zero the directional light so floor lighting is pure diffuse IBL on the
  //    red/white textured dielectric floor. On occluded red-checker pixels
  //    (same pixel => identical geometric aoVis), the high-albedo red channel
  //    must retain a strictly higher linear visibility ratio than the dark G/B
  //    channels (Jimenez cubic multi-bounce > single-bounce scalar AO).
  {
    const auto connection = app.openConnection();
    std::ostringstream out;
    atlantis::cli::Commands commands(*connection, out);
    REQUIRE(commands.run("entity set 0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea Light.intensity 0") ==
            atlantis::cli::Outcome::Submitted);
    RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
    app.runFrame();
    app.runFrame();
    REQUIRE(app.shouldContinue());
    const auto iblOff = RuntimeSmokeTestAccess::readViewport(app);

    RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
    app.runFrame();
    app.runFrame();
    REQUIRE(app.shouldContinue());
    const auto iblOn = RuntimeSmokeTestAccess::readViewport(app);
    const auto iblAo = RuntimeSmokeTestAccess::readDeferredAoFull(app);

    auto srgbToLinear = [](int u8) {
      const double s = static_cast<double>(u8) / 255.0;
      return s <= 0.04045 ? (s / 12.92) : std::pow((s + 0.055) / 1.055, 2.4);
    };
    double sumHiRatio = 0.0;
    double sumLoRatio = 0.0;
    std::size_t sampleCount = 0;
    for (std::uint32_t y = 180; y < 360; ++y) {
      for (std::uint32_t x = 0; x < 640; ++x) {
        const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
        const int vis = iblAo.pixels[idx];
        if (vis > 205 || vis < 40) continue;
        // Format-agnostic across BGRA8/RGBA8: pick highest-albedo vs lowest-albedo channel on occluded chromatic pixels.
        int hiC = 0;
        int loC = 0;
        for (int c = 1; c < 3; ++c) {
          if (iblOff.pixels[idx + c] > iblOff.pixels[idx + hiC]) hiC = c;
          if (iblOff.pixels[idx + c] < iblOff.pixels[idx + loC]) loC = c;
        }
        const int hiOff = iblOff.pixels[idx + hiC];
        const int loOff = iblOff.pixels[idx + loC];
        const int hiOn = iblOn.pixels[idx + hiC];
        const int loOn = iblOn.pixels[idx + loC];
        if (hiOff >= 60 && loOff >= 8 && hiOff >= loOff + 25) {
          sumHiRatio += srgbToLinear(hiOn) / srgbToLinear(hiOff);
          sumLoRatio += srgbToLinear(loOn) / srgbToLinear(loOff);
          ++sampleCount;
        }
      }
    }
    REQUIRE(sampleCount > 20);
    const double meanHiRatio = sumHiRatio / static_cast<double>(sampleCount);
    const double meanLoRatio = sumLoRatio / static_cast<double>(sampleCount);
    INFO("Multi-bounce AO pure-IBL chromatic samples=" << sampleCount << " meanHiRatio=" << meanHiRatio
         << " meanLoRatio=" << meanLoRatio);
    CHECK(meanHiRatio > meanLoRatio + 0.04);
  }

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Spec 0224 R3/R4: Authorable HDRP GTAO intensity monotonicity, radius reach, and sky invariance under Fatal VVL",
          "[runtime][gpu][deferred][ao][spec0224]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Deferred);
  const auto captureAo = [&](float intensity, float radius, float maxRadiusPx) {
    RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true, {intensity, radius, maxRadiusPx});
    app.runFrame();
    app.runFrame();
    REQUIRE(app.shouldContinue());
    REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
    return std::pair{RuntimeSmokeTestAccess::readDeferredAoFull(app), RuntimeSmokeTestAccess::readViewport(app)};
  };

  const auto [aoLow, vpLow] = captureAo(0.5f, 2.5f, 80.0f);
  const auto [aoHigh, vpHigh] = captureAo(2.0f, 2.5f, 80.0f);
  const auto [aoSmallR, vpSmallR] = captureAo(1.0f, 0.25f, 80.0f);
  const auto [aoLargeR, vpLargeR] = captureAo(1.0f, 4.0f, 80.0f);
  REQUIRE(aoLow.extent.width == 640);
  REQUIRE(aoLow.extent.height == 360);

  // Sky rows stay 255 across all parameter sets.
  for (const auto* ao : {&aoLow, &aoHigh, &aoSmallR, &aoLargeR}) {
    int skyMin = 255;
    for (std::uint32_t y = 0; y < 20; ++y) {
      for (std::uint32_t x = 0; x < 640; ++x) {
        skyMin = std::min(skyMin, int{ao->pixels[(static_cast<std::size_t>(y) * 640 + x) * 4]});
      }
    }
    CHECK(skyMin == 255);
  }

  // Intensity monotonicity: intensity=2.0 strictly darkens occluded crevices vs intensity=0.5.
  double sumLow = 0.0;
  double sumHigh = 0.0;
  std::size_t creviceCount = 0;
  std::size_t invertedCount = 0;
  double sumSmallR = 0.0;
  double sumLargeR = 0.0;
  std::size_t smallROcc = 0;
  std::size_t largeROcc = 0;
  std::size_t vpDarkened = 0;
  std::size_t vpBrightened = 0;
  for (std::uint32_t y = 180; y < 360; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      const int vLow = aoLow.pixels[idx];
      const int vHigh = aoHigh.pixels[idx];
      if (vLow < 245) {
        sumLow += vLow;
        sumHigh += vHigh;
        ++creviceCount;
        if (vHigh > vLow + 2) ++invertedCount;
      }
      const int sLow = int{vpLow.pixels[idx]} + int{vpLow.pixels[idx + 1]} + int{vpLow.pixels[idx + 2]};
      const int sHigh = int{vpHigh.pixels[idx]} + int{vpHigh.pixels[idx + 1]} + int{vpHigh.pixels[idx + 2]};
      if (sHigh + 6 < sLow) ++vpDarkened;
      if (sHigh > sLow + 6) ++vpBrightened;

      const int vSR = aoSmallR.pixels[idx];
      const int vLR = aoLargeR.pixels[idx];
      sumSmallR += vSR;
      sumLargeR += vLR;
      if (vSR <= 230) ++smallROcc;
      if (vLR <= 230) ++largeROcc;
    }
  }
  REQUIRE(creviceCount > 500);
  const double meanLow = sumLow / static_cast<double>(creviceCount);
  const double meanHigh = sumHigh / static_cast<double>(creviceCount);
  INFO("Spec 0224 intensity: crevices=" << creviceCount << " meanLow=" << meanLow << " meanHigh=" << meanHigh
       << " inverted=" << invertedCount << " vpDarkened=" << vpDarkened << " vpBrightened=" << vpBrightened
       << " radius: smallROcc=" << smallROcc << " largeROcc=" << largeROcc
       << " meanSmallR=" << (sumSmallR / (180.0 * 640.0)) << " meanLargeR=" << (sumLargeR / (180.0 * 640.0)));
  CHECK(meanHigh < meanLow - 15.0);
  CHECK(invertedCount == 0);
  CHECK(vpDarkened > 300);
  CHECK(vpBrightened == 0);
  CHECK(largeROcc > smallROcc);
  CHECK(sumLargeR < sumSmallR);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Spec 0228 R1/R2/R3: Deferred Mask surfaces reuse Main depth and receive/cast alpha-tested AO under Fatal VVL",
          "[runtime][gpu][deferred][ao][mask][spec0228]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Deferred);
  const auto groundMat = RuntimeSmokeTestAccess::findGroundMaterialId(app);
  REQUIRE(groundMat.has_value());

  // 1. Convert all opaque PbrDirectLit materials to Mask (alpha=1.0 >= cutoff 0.5).
  REQUIRE(RuntimeSmokeTestAccess::setPbrMaterialsAlphaMode(
              app, atlantis::asset_system::MaterialAlphaMode::Mask, 0.5f, 1.0f) >= 4);

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  const auto aoOff = RuntimeSmokeTestAccess::readViewport(app);

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true, {1.63f, 2.5f, 80.0f});
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  // R2: DeferredAoDepth::Main selected, zero ao_camera_depth target or casters.
  CHECK(RuntimeSmokeTestAccess::deferredAoDepthMode(app) == atlantis::renderer::DeferredAoDepth::Main);
  CHECK_FALSE(RuntimeSmokeTestAccess::hasDeferredAoFilteredDepth(app));
  CHECK(RuntimeSmokeTestAccess::deferredAoDepthCasterCount(app) == 0);

  const auto aoSolid = RuntimeSmokeTestAccess::readDeferredAoFull(app);
  const auto vpSolid = RuntimeSmokeTestAccess::readViewport(app);
  REQUIRE(aoSolid.extent.width == 640);
  REQUIRE(aoSolid.extent.height == 360);

  int minVis = 255;
  std::size_t solidOccluded = 0;
  std::size_t solidRightOccluded = 0;
  std::size_t vpDarkened = 0;
  std::size_t vpBrightened = 0;
  for (std::uint32_t y = 180; y < 360; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      const int vis = aoSolid.pixels[idx];
      minVis = std::min(minVis, vis);
      if (vis <= 210) {
        ++solidOccluded;
        if (x >= 320) ++solidRightOccluded;
      }
      const int sOff = int{aoOff.pixels[idx]} + int{aoOff.pixels[idx + 1]} + int{aoOff.pixels[idx + 2]};
      const int sOn = int{vpSolid.pixels[idx]} + int{vpSolid.pixels[idx + 1]} + int{vpSolid.pixels[idx + 2]};
      if (sOn + 6 < sOff) ++vpDarkened;
      if (sOn > sOff + 6) ++vpBrightened;
    }
  }
  INFO("Spec 0228 Mask AO: minVis=" << minVis << " solidOccluded=" << solidOccluded
       << " vpDarkened=" << vpDarkened << " vpBrightened=" << vpBrightened);
  CHECK(minVis <= 190);
  CHECK(solidOccluded > 500);
  CHECK(vpDarkened > 300);
  CHECK(vpBrightened == 0);

  // R3: Turning AO back off restores aoOff identically.
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const bool restoredIdentical = (RuntimeSmokeTestAccess::readViewport(app).pixels == aoOff.pixels);
  CHECK(restoredIdentical);

  // 2. Discard non-ground Mask sphere fragments (alpha=0.25 < cutoff 0.5): must still use Main depth
  //    and stop casting AO onto the floor (proving alpha-tested discard is respected in deferred_depth).
  REQUIRE(RuntimeSmokeTestAccess::setPbrMaterialsAlphaMode(
              app, atlantis::asset_system::MaterialAlphaMode::Mask, 0.5f, 0.25f, groundMat) >= 3);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true, {1.63f, 2.5f, 80.0f});
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(RuntimeSmokeTestAccess::deferredAoDepthMode(app) == atlantis::renderer::DeferredAoDepth::Main);
  CHECK_FALSE(RuntimeSmokeTestAccess::hasDeferredAoFilteredDepth(app));
  const auto aoDiscarded = RuntimeSmokeTestAccess::readDeferredAoFull(app);
  std::size_t discardedOccluded = 0;
  std::size_t discardedRightOccluded = 0;
  for (std::uint32_t y = 180; y < 360; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      if (aoDiscarded.pixels[idx] <= 210) {
        ++discardedOccluded;
        if (x >= 320) ++discardedRightOccluded;
      }
    }
  }
  // node_id=2 (closest front-left sphere, x < 320) shares groundMat and remains solid;
  // discarding the 4 other spheres removes almost all right-half occlusion and >40% total occlusion.
  INFO("Spec 0228 Discarded Mask AO: solidOccluded=" << solidOccluded << " discardedOccluded=" << discardedOccluded
       << " solidRight=" << solidRightOccluded << " discardedRight=" << discardedRightOccluded);
  CHECK(discardedOccluded * 5 < solidOccluded * 3);
  CHECK(solidRightOccluded > 500);
  CHECK(discardedRightOccluded * 4 < solidRightOccluded);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Spec 0230 R3/R4: Cascaded directional shadows cover >32 m receivers, cast multi-texture Mask shadows, "
          "and support diagnostic capture under Fatal VVL",
          "[runtime][gpu][deferred][forward][shadow][mask][spec0230]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  // Shift the whole scene +50 m along X so every caster and receiver sits well outside
  // the legacy origin-centered 16 m directional shadow box [-8, +8].
  RuntimeSmokeTestAccess::translateAllEntities(app, 50.0f, 0.0f, 0.0f);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, false);

  auto countDarkenedGround = [](const RuntimeSmokeTestAccess::Readback& bright,
                                const RuntimeSmokeTestAccess::Readback& darker) {
    REQUIRE(bright.pixels.size() == darker.pixels.size());
    std::size_t darkened = 0;
    for (std::uint32_t y = 180; y < 360; ++y) {
      for (std::uint32_t x = 0; x < 640; ++x) {
        const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
        const int sb = int{bright.pixels[idx]} + int{bright.pixels[idx + 1]} + int{bright.pixels[idx + 2]};
        const int sd = int{darker.pixels[idx]} + int{darker.pixels[idx + 1]} + int{darker.pixels[idx + 2]};
        if (sd + 18 < sb) ++darkened;
      }
    }
    return darkened;
  };

  // 1. Forward distant >32 m receiver under Fatal VVL: legacy (distance=0) misses shadow; cascades (distance=150) cast shadow.
  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Forward);
  RuntimeSmokeTestAccess::setDirectionalLightCascadeDistance(app, 0.0f);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK_FALSE(RuntimeSmokeTestAccess::hasDirectionalCascadeAtlas(app));
  CHECK(RuntimeSmokeTestAccess::lightingPayloadBytes(app).directionalShadowCascadeCount == 0);
  const auto fwdLegacyFar = RuntimeSmokeTestAccess::readViewport(app);

  RuntimeSmokeTestAccess::setDirectionalLightCascadeDistance(app, 150.0f);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(RuntimeSmokeTestAccess::hasDirectionalCascadeAtlas(app));
  CHECK(RuntimeSmokeTestAccess::lightingPayloadBytes(app).directionalShadowCascadeCount == 4);
  const auto fwdCsmFar = RuntimeSmokeTestAccess::readViewport(app);
  const std::size_t fwdShadowedPixels = countDarkenedGround(fwdLegacyFar, fwdCsmFar);
  INFO("Spec 0230 Forward distant >32 m shadowed pixels: " << fwdShadowedPixels);
  CHECK(fwdShadowedPixels > 500);

  // 2. Deferred distant >32 m receiver: legacy (distance=0) misses shadow; cascades (distance=150) cast shadow.
  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Deferred);
  RuntimeSmokeTestAccess::setDirectionalLightCascadeDistance(app, 0.0f);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  CHECK(RuntimeSmokeTestAccess::lightingPayloadBytes(app).directionalShadowCascadeCount == 0);
  const auto defLegacyFar = RuntimeSmokeTestAccess::readViewport(app);

  RuntimeSmokeTestAccess::setDirectionalLightCascadeDistance(app, 150.0f);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  CHECK(RuntimeSmokeTestAccess::hasDirectionalCascadeAtlas(app));
  CHECK(RuntimeSmokeTestAccess::lightingPayloadBytes(app).directionalShadowCascadeCount == 4);
  const auto defCsmFar = RuntimeSmokeTestAccess::readViewport(app);
  const std::size_t defShadowedPixels = countDarkenedGround(defLegacyFar, defCsmFar);
  INFO("Spec 0230 Deferred distant >32 m shadowed pixels: " << defShadowedPixels);
  CHECK(defShadowedPixels > 500);

  // 3. Multi-texture alpha-tested Mask shadow casters (Deferred + Fatal VVL):
  //    alphaScale=1.0 >= cutoff 0.5 casts shadows across >=2 cached per-texture pipelines;
  //    alphaScale=0.25 < cutoff 0.5 discards all caster texels so sunlight passes through onto the floor.
  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Deferred);
  const auto groundMat = RuntimeSmokeTestAccess::findGroundMaterialId(app);
  REQUIRE(groundMat.has_value());
  REQUIRE(RuntimeSmokeTestAccess::setPbrMaterialsAlphaMode(
              app, atlantis::asset_system::MaterialAlphaMode::Mask, 0.5f, 1.0f, groundMat) >= 3);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(RuntimeSmokeTestAccess::maskShadowCasterPipelineCount(app) >= 2);
  const auto defMaskOpaque = RuntimeSmokeTestAccess::readViewport(app);
  const std::size_t maskOpaqueShadowed = countDarkenedGround(defLegacyFar, defMaskOpaque);
  INFO("Spec 0230 Mask opaque shadowed pixels: " << maskOpaqueShadowed
       << " cached pipelines: " << RuntimeSmokeTestAccess::maskShadowCasterPipelineCount(app));
  CHECK(maskOpaqueShadowed > 500);

  // 4. captureDirectionalShadowDiagnostic with cascades + active Mask casters under Fatal VVL.
  {
    const fs::path dir = fs::temp_directory_path() / "atlantis_spec0230_diag" / std::to_string(std::random_device{}());
    fs::create_directories(dir);
    const auto pose = app.activeCameraPose();
    REQUIRE(pose.has_value());
    atlantis::connection::DirectionalShadowDiagnosticRequest req{};
    req.generation = RuntimeSmokeTestAccess::sceneGeneration(app);
    req.camera = {pose->worldMatrix, pose->camera.fovYRadians, pose->camera.nearZ, pose->camera.farZ};
    req.extent = {320, 180};
    req.paths = {(dir / "shadowed.png").string(), (dir / "unshadowed.png").string()};
    const auto diag =
        app.captureDirectionalShadowDiagnostic(req, RuntimeSmokeTestAccess::activeCameraGuid(app), config);
    REQUIRE(diag.isOk());
    const auto shadowedPng = atlantis::image_regression::decodePng(dir / "shadowed.png");
    const auto unshadowedPng = atlantis::image_regression::decodePng(dir / "unshadowed.png");
    REQUIRE(shadowedPng.isOk());
    REQUIRE(unshadowedPng.isOk());
    std::size_t diagDarkened = 0;
    const auto& sp = shadowedPng.value().pixels.rgba8;
    const auto& up = unshadowedPng.value().pixels.rgba8;
    REQUIRE(sp.size() == up.size());
    for (std::size_t i = 0; i < sp.size(); i += 4) {
      const int ss = int{sp[i]} + int{sp[i + 1]} + int{sp[i + 2]};
      const int us = int{up[i]} + int{up[i + 1]} + int{up[i + 2]};
      if (ss + 18 < us) ++diagDarkened;
    }
    INFO("Spec 0230 diagnostic darkened pixels: " << diagDarkened);
    CHECK(diagDarkened > 100);
    std::error_code ec;
    fs::remove_all(dir, ec);
  }

  REQUIRE(RuntimeSmokeTestAccess::setPbrMaterialsAlphaMode(
              app, atlantis::asset_system::MaterialAlphaMode::Mask, 0.5f, 0.25f, groundMat) >= 3);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto defMaskDiscarded = RuntimeSmokeTestAccess::readViewport(app);
  const std::size_t maskDiscardedShadowed = countDarkenedGround(defLegacyFar, defMaskDiscarded);
  std::size_t shadowLiftedPixels = 0;
  for (std::uint32_t y = 180; y < 360; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      const int sLeg = int{defLegacyFar.pixels[idx]} + int{defLegacyFar.pixels[idx + 1]} + int{defLegacyFar.pixels[idx + 2]};
      const int sOpq = int{defMaskOpaque.pixels[idx]} + int{defMaskOpaque.pixels[idx + 1]} + int{defMaskOpaque.pixels[idx + 2]};
      const int sDis =
          int{defMaskDiscarded.pixels[idx]} + int{defMaskDiscarded.pixels[idx + 1]} + int{defMaskDiscarded.pixels[idx + 2]};
      if (sOpq + 18 < sLeg && sDis > sOpq + 18) ++shadowLiftedPixels;
    }
  }
  INFO("Spec 0230 Mask discarded shadowed pixels: " << maskDiscardedShadowed << " vs opaque: " << maskOpaqueShadowed
       << " shadowLiftedPixels: " << shadowLiftedPixels);
  CHECK(maskDiscardedShadowed * 2 < maskOpaqueShadowed);
  CHECK(shadowLiftedPixels > 2000);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Spec 0239 R1-R5: CSM 5x5 Tent GatherRed PCF and uniform-flow RPB deliver smooth penumbras, "
          "grazing-angle acne immunity, Forward/Deferred parity, and hard-shadow fallback under Fatal VVL",
          "[runtime][gpu][deferred][forward][shadow][spec0239]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  // Shift +50 m along X so legacy distance=0 gives an exact unshadowed reference while distance=150 uses 4-cascade CSM.
  RuntimeSmokeTestAccess::translateAllEntities(app, 50.0f, 0.0f, 0.0f);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, false);

  auto rgbSum = [](const RuntimeSmokeTestAccess::Readback& rb, std::uint32_t x, std::uint32_t y) -> int {
    const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
    return int{rb.pixels[idx]} + int{rb.pixels[idx + 1]} + int{rb.pixels[idx + 2]};
  };

  auto countPenumbra = [&](const RuntimeSmokeTestAccess::Readback& unshadowed,
                           const RuntimeSmokeTestAccess::Readback& candidate) {
    // Count ground pixels darkened strictly in the intermediate penumbra band (15%..85% of local drop).
    std::size_t penumbra = 0;
    std::size_t deepShadow = 0;
    for (std::uint32_t y = 180; y < 360; ++y) {
      for (std::uint32_t x = 0; x < 640; ++x) {
        const int u = rgbSum(unshadowed, x, y);
        const int c = rgbSum(candidate, x, y);
        const int drop = u - c;
        if (drop > 6 && drop < 45) ++penumbra;
        if (drop >= 45) ++deepShadow;
      }
    }
    return std::pair{penumbra, deepShadow};
  };

  auto renderMode = [&](atlantis::runtime::RenderPath path, float dist, bool pcf) {
    RuntimeSmokeTestAccess::setRenderPath(app, path);
    RuntimeSmokeTestAccess::setDirectionalLightCascadeDistance(app, dist);
    RuntimeSmokeTestAccess::setDirectionalLightShadowPcf(app, pcf);
    app.runFrame();
    app.runFrame();
    REQUIRE(app.shouldContinue());
    if (path == atlantis::runtime::RenderPath::Deferred) {
      REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
    }
    return RuntimeSmokeTestAccess::readViewport(app);
  };

  // 1. Forward then Deferred 5x5 Tent CSM vs hard CSM (shadowPcf=false) & unshadowed baseline.
  const auto fwdUnshadowed = renderMode(atlantis::runtime::RenderPath::Forward, 0.0f, true);
  const auto fwdHard = renderMode(atlantis::runtime::RenderPath::Forward, 150.0f, false);
  const auto fwdSoft = renderMode(atlantis::runtime::RenderPath::Forward, 150.0f, true);
  const auto defUnshadowed = renderMode(atlantis::runtime::RenderPath::Deferred, 0.0f, true);
  const auto defHard = renderMode(atlantis::runtime::RenderPath::Deferred, 150.0f, false);
  const auto defSoft = renderMode(atlantis::runtime::RenderPath::Deferred, 150.0f, true);

  const auto [defHardPen, defHardDeep] = countPenumbra(defUnshadowed, defHard);
  const auto [defSoftPen, defSoftDeep] = countPenumbra(defUnshadowed, defSoft);
  const auto [fwdHardPen, fwdHardDeep] = countPenumbra(fwdUnshadowed, fwdHard);
  const auto [fwdSoftPen, fwdSoftDeep] = countPenumbra(fwdUnshadowed, fwdSoft);

  INFO("Spec 0239 Deferred penumbra/deep: hard=" << defHardPen << "/" << defHardDeep
       << " soft=" << defSoftPen << "/" << defSoftDeep);
  INFO("Spec 0239 Forward  penumbra/deep: hard=" << fwdHardPen << "/" << fwdHardDeep
       << " soft=" << fwdSoftPen << "/" << fwdSoftDeep);
  CHECK(defSoftDeep > 300);
  CHECK(fwdSoftDeep > 300);
  // 5x5 Tent PCF produces a noticeably wider smooth penumbra transition than hard shadowPcf=false.
  CHECK(defSoftPen > defHardPen + 80);
  CHECK(fwdSoftPen > fwdHardPen + 80);

  // Forward vs Deferred soft CSM parity.
  double fwdDefMae = 0.0;
  for (std::size_t i = 0; i < defSoft.pixels.size(); i += 4) {
    fwdDefMae += std::abs(int{defSoft.pixels[i]} - int{fwdSoft.pixels[i]}) +
                 std::abs(int{defSoft.pixels[i + 1]} - int{fwdSoft.pixels[i + 1]}) +
                 std::abs(int{defSoft.pixels[i + 2]} - int{fwdSoft.pixels[i + 2]});
  }
  fwdDefMae /= static_cast<double>(defSoft.pixels.size() / 4 * 3);
  INFO("Spec 0239 Forward vs Deferred soft CSM MAE: " << fwdDefMae);
  CHECK(fwdDefMae < 2.5);

  // 2. Grazing-angle light (~20 deg elevation, high sinTheta) where wide flat 5x5 PCF without RPB suffers severe acne:
  //    verify unoccluded ground pixels outside caster shadow match unshadowed reference (acne-free).
  RuntimeSmokeTestAccess::setDirectionalLightEulerRotation(app, -0.35f, 0.55f, 0.0f);
  const auto grazeUnshadowed = renderMode(atlantis::runtime::RenderPath::Deferred, 0.0f, true);
  const auto grazeSoft = renderMode(atlantis::runtime::RenderPath::Deferred, 150.0f, true);
  std::size_t grazeShadowed = 0;
  std::size_t grazeOpenLit = 0;
  std::size_t grazeAcne = 0;
  // Far-left ground strip (x < 90, y in [220, 340]) sits in open sunlight away from the centered casters.
  for (std::uint32_t y = 220; y < 340; ++y) {
    for (std::uint32_t x = 10; x < 90; ++x) {
      const int u = rgbSum(grazeUnshadowed, x, y);
      const int c = rgbSum(grazeSoft, x, y);
      if (u > 60) {
        ++grazeOpenLit;
        if (u - c > 9) ++grazeAcne;
      }
    }
  }
  for (std::uint32_t y = 180; y < 360; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      if (rgbSum(grazeUnshadowed, x, y) - rgbSum(grazeSoft, x, y) > 18) ++grazeShadowed;
    }
  }
  INFO("Spec 0239 Grazing-angle openLit=" << grazeOpenLit << " acne=" << grazeAcne
       << " totalShadowed=" << grazeShadowed);
  CHECK(grazeOpenLit > 1000);
  CHECK(grazeAcne * 50 < grazeOpenLit);  // < 2% deviation on open lit grazing ground
  CHECK(grazeShadowed > 500);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Spec 0214 R3: 2D physical SSGI executes cleanly with visible response on Forward and Deferred paths",
          "[runtime][gpu][deferred][forward][ssgi][spec0214]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  const auto pose = RuntimeSmokeTestAccess::enableTemporalCamera(app);
  app.setControlViewportCamera(pose);

  auto measureGiEffect = [](const RuntimeSmokeTestAccess::Readback& off, const RuntimeSmokeTestAccess::Readback& on) {
    REQUIRE(off.pixels.size() == on.pixels.size());
    int skyMaxDiff = 0;
    std::size_t changedSurface = 0;
    double sumSurfaceDiff = 0.0;
    std::size_t surfaceCount = 0;
    bool nonZeroOn = false;
    for (std::uint32_t y = 0; y < 360; ++y) {
      for (std::uint32_t x = 0; x < 640; ++x) {
        const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
        nonZeroOn |= (on.pixels[idx] != 0 || on.pixels[idx + 1] != 0 || on.pixels[idx + 2] != 0);
        int pxMax = 0;
        for (std::size_t c = 0; c < 3; ++c) {
          const int d = std::abs(int{off.pixels[idx + c]} - int{on.pixels[idx + c]});
          pxMax = std::max(pxMax, d);
          if (y >= 120) sumSurfaceDiff += d;
        }
        if (y < 20) {
          skyMaxDiff = std::max(skyMaxDiff, pxMax);
        } else if (y >= 120) {
          ++surfaceCount;
          if (pxMax >= 2) ++changedSurface;
        }
      }
    }
    const double meanSurfaceDiff = sumSurfaceDiff / static_cast<double>(surfaceCount * 3);
    return std::tuple{nonZeroOn, skyMaxDiff, changedSurface, meanSurfaceDiff};
  };

  // 1. Forward 2D physical SSGI (AO off and AO on) under Fatal VVL.
  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Forward);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, false);
  for (int i = 0; i < 3; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto fwdNoGi = RuntimeSmokeTestAccess::readViewport(app);

  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, true);
  for (int i = 0; i < 4; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(RuntimeSmokeTestAccess::hasActiveForwardDiffuseGi(app));
  const auto fwdGiNoAo = RuntimeSmokeTestAccess::readViewport(app);
  {
    const auto [nonZero, skyMaxDiff, changedSurface, meanSurfaceDiff] = measureGiEffect(fwdNoGi, fwdGiNoAo);
    INFO("Forward 2D SSGI (AO off): skyMaxDiff=" << skyMaxDiff << " changedSurface=" << changedSurface
         << " meanSurfaceDiff=" << meanSurfaceDiff);
    CHECK(nonZero);
    CHECK(skyMaxDiff <= 1);
    CHECK(changedSurface > 500);
    CHECK(meanSurfaceDiff > 0.05);
  }

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
  for (int i = 0; i < 4; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(RuntimeSmokeTestAccess::hasActiveForwardDiffuseGi(app));
  const auto fwdGiAo = RuntimeSmokeTestAccess::readViewport(app);
  {
    bool nonZero = false;
    for (std::size_t i = 0; i < fwdGiAo.pixels.size(); i += 4) {
      nonZero |= (fwdGiAo.pixels[i] != 0 || fwdGiAo.pixels[i + 1] != 0 || fwdGiAo.pixels[i + 2] != 0);
    }
    CHECK(nonZero);
  }

  // 2. Deferred 2D physical SSGI (AO off and AO on) under Fatal VVL.
  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Deferred);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, false);
  for (int i = 0; i < 3; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(RuntimeSmokeTestAccess::hasActiveDeferredResolve(app));
  const auto defNoGi = RuntimeSmokeTestAccess::readViewport(app);

  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, true);
  for (int i = 0; i < 4; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);
  const auto defGiNoAo = RuntimeSmokeTestAccess::readViewport(app);
  {
    const auto [nonZero, skyMaxDiff, changedSurface, meanSurfaceDiff] = measureGiEffect(defNoGi, defGiNoAo);
    INFO("Deferred 2D SSGI (AO off): skyMaxDiff=" << skyMaxDiff << " changedSurface=" << changedSurface
         << " meanSurfaceDiff=" << meanSurfaceDiff);
    CHECK(nonZero);
    CHECK(skyMaxDiff == 0);
    CHECK(changedSurface > 500);
    CHECK(meanSurfaceDiff > 0.05);
  }

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
  for (int i = 0; i < 4; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);
  const auto defGiAo = RuntimeSmokeTestAccess::readViewport(app);
  {
    bool nonZero = false;
    for (std::size_t i = 0; i < defGiAo.pixels.size(); i += 4) {
      nonZero |= (defGiAo.pixels[i] != 0 || defGiAo.pixels[i + 1] != 0 || defGiAo.pixels[i + 2] != 0);
    }
    CHECK(nonZero);
  }

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Spec 0246 R1-R5: Deferred multi-bounce temporal SSGI ping-pong, convergence, reset, capture isolation, and budget under Fatal VVL",
          "[runtime][gpu][deferred][ssgi][spec0246]") {
  static_assert(sizeof(atlantis::renderer::DeferredDiffuseGiConstants) == 112);
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  const auto dir = fs::temp_directory_path() / "atlantis_spec0246_ssgi" / std::to_string(std::random_device{}());
  fs::create_directories(dir);

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  // 1. Live dual-slot vs isolated single-slot allocation and atomic budget refusal (R1, R2).
  RuntimeSmokeTestAccess::checkDeferredGiBudgetAndIsolation(app);

  auto frameMeanDiff = [](const RuntimeSmokeTestAccess::Readback& a, const RuntimeSmokeTestAccess::Readback& b) {
    REQUIRE(a.pixels.size() == b.pixels.size());
    double sum = 0.0;
    for (std::size_t i = 0; i < a.pixels.size(); i += 4) {
      for (std::size_t c = 0; c < 3; ++c) {
        sum += std::abs(int{a.pixels[i + c]} - int{b.pixels[i + c]});
      }
    }
    return sum / static_cast<double>((a.pixels.size() / 4) * 3);
  };

  // 2. Baseline Deferred + TAA with SSGI Off.
  const auto pose = RuntimeSmokeTestAccess::enableTemporalCamera(app);
  app.setControlViewportCamera(pose);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, false);
  for (int i = 0; i < 4; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto offImg = RuntimeSmokeTestAccess::readViewport(app);

  // 3. Enable Deferred multi-bounce temporal SSGI: verify ping-pong flip, convergence, and sky invariance (R1-R4).
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, true);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);
  const auto stamp1 = RuntimeSmokeTestAccess::deferredGiStamp(app);
  CHECK(std::get<2>(stamp1) == 1U);
  CHECK(std::get<3>(stamp1) == 1U);
  CHECK(std::get<4>(stamp1));
  const auto frame1 = RuntimeSmokeTestAccess::readViewport(app);

  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto stamp2 = RuntimeSmokeTestAccess::deferredGiStamp(app);
  CHECK(std::get<2>(stamp2) == 0U);
  CHECK(std::get<3>(stamp2) == 2U);
  const auto frame2 = RuntimeSmokeTestAccess::readViewport(app);

  for (int i = 2; i < 15; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto frame15 = RuntimeSmokeTestAccess::readViewport(app);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto stamp16 = RuntimeSmokeTestAccess::deferredGiStamp(app);
  CHECK(std::get<3>(stamp16) == 16U);
  CHECK(std::get<4>(stamp16));
  const auto frame16 = RuntimeSmokeTestAccess::readViewport(app);

  int skyMaxDiff = 0;
  std::size_t changedSurface = 0;
  for (std::uint32_t y = 0; y < 360; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      int pxMax = 0;
      for (std::size_t c = 0; c < 3; ++c) {
        pxMax = std::max(pxMax, std::abs(int{offImg.pixels[idx + c]} - int{frame16.pixels[idx + c]}));
      }
      if (y < 20) {
        skyMaxDiff = std::max(skyMaxDiff, pxMax);
      } else if (y >= 120 && pxMax >= 2) {
        ++changedSurface;
      }
    }
  }
  const double earlyDelta = frameMeanDiff(frame1, frame2);
  const double lateDelta = frameMeanDiff(frame15, frame16);
  INFO("Spec 0246 temporal SSGI: skyMaxDiff=" << skyMaxDiff << " changedSurface=" << changedSurface
       << " earlyDelta=" << earlyDelta << " lateDelta=" << lateDelta);
  CHECK(skyMaxDiff == 0);
  CHECK(changedSurface > 500);
  CHECK(lateDelta <= earlyDelta + 0.05);

  // 4. Cold capture leaves live ping-pong GI history bit-identically untouched (R1).
  const auto captureResult = app.captureImage((dir / "cold_ssgi.png").string());
  REQUIRE(captureResult.isOk());
  CHECK(RuntimeSmokeTestAccess::deferredGiStamp(app) == stamp16);

  // 5. Scene generation cut resets GI frameIndex to 0 before trace -> 1 after commit (R1, R4).
  RuntimeSmokeTestAccess::bumpSceneGeneration(app);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto afterCut = RuntimeSmokeTestAccess::deferredGiStamp(app);
  CHECK(std::get<3>(afterCut) == 1U);
  CHECK(std::get<4>(afterCut));

  // 6. AO-on composition and TAA-off single-bounce temporal fallback run cleanly under Fatal VVL (R3, R4).
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true);
  for (int i = 0; i < 4; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);

  RuntimeSmokeTestAccess::disableTemporalCamera(app);
  for (int i = 0; i < 4; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  RuntimeSmokeTestAccess::checkDeferredDiffuseGi(app);
  const auto noTaaStamp = RuntimeSmokeTestAccess::deferredGiStamp(app);
  CHECK(std::get<3>(noTaaStamp) >= 4U);
  CHECK(std::get<4>(noTaaStamp));

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}

TEST_CASE("Spec 0248 R1-R5: Deferred full-res temporal GTAO ping-pong, convergence, invalidation, capture isolation, "
          "and budget under Fatal VVL",
          "[runtime][gpu][deferred][ao][spec0248]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  const auto dir = fs::temp_directory_path() / "atlantis_spec0248_gtao" / std::to_string(std::random_device{}());
  fs::create_directories(dir);

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  // 1. Live 3-target vs isolated 2-target allocation, Filtered budget, and atomic refusal (R2).
  RuntimeSmokeTestAccess::checkDeferredAoBudgetAndIsolation(app);

  auto frameMeanDiff = [](const RuntimeSmokeTestAccess::Readback& a, const RuntimeSmokeTestAccess::Readback& b) {
    REQUIRE(a.pixels.size() == b.pixels.size());
    double sum = 0.0;
    for (std::size_t i = 0; i < a.pixels.size(); i += 4) {
      for (std::size_t c = 0; c < 3; ++c) {
        sum += std::abs(int{a.pixels[i + c]} - int{b.pixels[i + c]});
      }
    }
    return sum / static_cast<double>((a.pixels.size() / 4) * 3);
  };

  // 2. Baseline Deferred AO Off.
  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Deferred);
  RuntimeSmokeTestAccess::setDiffuseGiCamera(app, false);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto offImg = RuntimeSmokeTestAccess::readViewport(app);

  // 3. Enable Deferred full-res temporal GTAO: verify ping-pong flip, convergence, and sky invariance (R1-R4).
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true, {1.63f, 2.5f, 80.0f});
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto stamp1 = RuntimeSmokeTestAccess::deferredAoStamp(app);
  REQUIRE(std::get<0>(stamp1) != nullptr);
  REQUIRE(std::get<1>(stamp1) != nullptr);
  CHECK(std::get<2>(stamp1) == 1U);
  CHECK(std::get<3>(stamp1) == 1U);
  CHECK(std::get<4>(stamp1));
  CHECK(std::get<5>(stamp1));
  CHECK(std::get<6>(stamp1) <= 27ULL * 1024 * 1024);
  const auto frame1 = RuntimeSmokeTestAccess::readViewport(app);

  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto stamp2 = RuntimeSmokeTestAccess::deferredAoStamp(app);
  CHECK(std::get<2>(stamp2) == 0U);
  CHECK(std::get<3>(stamp2) == 2U);
  const auto frame2 = RuntimeSmokeTestAccess::readViewport(app);

  for (int i = 2; i < 7; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto frame7 = RuntimeSmokeTestAccess::readViewport(app);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto stamp8 = RuntimeSmokeTestAccess::deferredAoStamp(app);
  CHECK(std::get<3>(stamp8) == 8U);
  CHECK(std::get<4>(stamp8));
  const auto frame8 = RuntimeSmokeTestAccess::readViewport(app);

  const double earlyDelta = frameMeanDiff(frame1, frame2);
  const double lateDelta = frameMeanDiff(frame7, frame8);
  int skyMaxDiff = 0;
  std::size_t darkened = 0;
  std::size_t brightened = 0;
  for (std::uint32_t y = 0; y < 360; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      if (y < 20) {
        for (std::size_t c = 0; c < 3; ++c) {
          skyMaxDiff = std::max(skyMaxDiff, std::abs(int{offImg.pixels[idx + c]} - int{frame8.pixels[idx + c]}));
        }
      } else if (y >= 180) {
        const int sOff = int{offImg.pixels[idx]} + int{offImg.pixels[idx + 1]} + int{offImg.pixels[idx + 2]};
        const int sOn = int{frame8.pixels[idx]} + int{frame8.pixels[idx + 1]} + int{frame8.pixels[idx + 2]};
        if (sOn + 6 < sOff) ++darkened;
        if (sOn > sOff + 6) ++brightened;
      }
    }
  }
  INFO("Spec 0248 temporal GTAO: earlyDelta=" << earlyDelta << " lateDelta=" << lateDelta
       << " skyMaxDiff=" << skyMaxDiff << " darkened=" << darkened << " brightened=" << brightened);
  CHECK(skyMaxDiff == 0);
  CHECK(darkened > 500);
  CHECK(brightened == 0);
  CHECK(lateDelta <= earlyDelta + 0.15);

  // 4. Cold capture leaves live ping-pong AO history bit-identically untouched (R2).
  const auto captureResult = app.captureImage((dir / "cold_gtao.png").string());
  REQUIRE(captureResult.isOk());
  CHECK(RuntimeSmokeTestAccess::deferredAoStamp(app) == stamp8);

  // 5. Intensity edit preserves history while taking immediate effect; radius edit and scene cut reset history (R2, R4).
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true, {2.5f, 2.5f, 80.0f});
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto afterIntensity = RuntimeSmokeTestAccess::deferredAoStamp(app);
  CHECK(std::get<3>(afterIntensity) == 9U);
  CHECK(std::get<4>(afterIntensity));

  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true, {1.63f, 0.8f, 80.0f});
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto afterRadius = RuntimeSmokeTestAccess::deferredAoStamp(app);
  CHECK(std::get<3>(afterRadius) == 1U);
  CHECK(std::get<4>(afterRadius));

  RuntimeSmokeTestAccess::bumpSceneGeneration(app);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto afterSceneCut = RuntimeSmokeTestAccess::deferredAoStamp(app);
  CHECK(std::get<3>(afterSceneCut) == 1U);
  CHECK(std::get<4>(afterSceneCut));

  // 6. Disabling AO invalidates history; Forward AO stays clean under Fatal VVL (R2, R5).
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, false);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto afterDisable = RuntimeSmokeTestAccess::deferredAoStamp(app);
  CHECK_FALSE(std::get<4>(afterDisable));
  CHECK(std::get<3>(afterDisable) == 0U);

  RuntimeSmokeTestAccess::setRenderPath(app, atlantis::runtime::RenderPath::Forward);
  RuntimeSmokeTestAccess::setAmbientOcclusionCamera(app, true, {1.63f, 2.5f, 80.0f});
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto forwardImg = RuntimeSmokeTestAccess::readViewport(app);
  CHECK(forwardImg.pixels.size() == offImg.pixels.size());

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}

TEST_CASE("Spec 0234 R1-R5: Exposure-normalized perceptual variance TAA converges cleanly across EVs under Fatal VVL",
          "[runtime][gpu][deferred][taa][spec0234]") {
  namespace fs = std::filesystem;
  auto config = buildSmokeConfig();
  config.renderPath = atlantis::runtime::RenderPath::Deferred;
  config.deferredShaderDirectory =
      (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  const auto dir = fs::temp_directory_path() / "atlantis_spec0234_taa" / std::to_string(std::random_device{}());
  fs::create_directories(dir);

  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  auto app = std::move(result.value());
  FakeOverlay overlay;
  overlay.extent = {640, 360};
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());

  auto meanLuma = [](const RuntimeSmokeTestAccess::Readback& img, std::uint32_t yBegin, std::uint32_t yEnd) {
    double sum = 0.0;
    std::size_t count = 0;
    for (std::uint32_t y = yBegin; y < yEnd; ++y) {
      for (std::uint32_t x = 0; x < 640; ++x) {
        const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
        sum += 0.2126 * img.pixels[idx] + 0.7152 * img.pixels[idx + 1] + 0.0722 * img.pixels[idx + 2];
        ++count;
      }
    }
    return sum / static_cast<double>(count);
  };

  // 1. Baseline TAA Off at 0 EV.
  RuntimeSmokeTestAccess::disableTemporalCamera(app);
  RuntimeSmokeTestAccess::setCameraExposureEv(app, 0.0F);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto off0 = RuntimeSmokeTestAccess::readViewport(app);

  // 2. TAA On across 8 full-pixel Halton phases at 0 EV: open sky stays passthrough and history advances.
  const auto pose = RuntimeSmokeTestAccess::enableTemporalCamera(app);
  app.setControlViewportCamera(pose);
  for (int i = 0; i < 8; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto on0 = RuntimeSmokeTestAccess::readViewport(app);
  const auto stamp0 = RuntimeSmokeTestAccess::historyStamp(app);
  CHECK(std::get<3>(stamp0) >= 7U);

  int openSkyMaxDiff = 0;
  for (std::uint32_t y = 0; y < 20; ++y) {
    for (std::uint32_t x = 0; x < 640; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * 640 + x) * 4;
      for (std::size_t c = 0; c < 3; ++c) {
        openSkyMaxDiff = std::max(openSkyMaxDiff, std::abs(int{off0.pixels[idx + c]} - int{on0.pixels[idx + c]}));
      }
    }
  }
  CHECK(openSkyMaxDiff <= 1);
  const double luma0 = meanLuma(on0, 120, 360);
  CHECK(luma0 > 5.0);

  // 3. Cold capture preserves live temporal history cleanly.
  const auto isolated = RuntimeSmokeTestAccess::captureAtExtent(app, (dir / "cold.png").string(), {640, 360});
  REQUIRE(isolated.isOk());
  CHECK(RuntimeSmokeTestAccess::historyStamp(app) == stamp0);

  // 4. High (+7 EV) and low (-2 EV) exposure scale cleanly without NaN/inversion under exposure-normalized Karis.
  RuntimeSmokeTestAccess::setCameraExposureEv(app, 7.0F);
  for (int i = 0; i < 8; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto onPlus7 = RuntimeSmokeTestAccess::readViewport(app);
  const double lumaPlus7 = meanLuma(onPlus7, 120, 360);
  CHECK(lumaPlus7 > luma0 + 20.0);

  RuntimeSmokeTestAccess::setCameraExposureEv(app, -2.0F);
  for (int i = 0; i < 8; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto onMinus2 = RuntimeSmokeTestAccess::readViewport(app);
  const double lumaMinus2 = meanLuma(onMinus2, 120, 360);
  CHECK(lumaMinus2 > 0.5);
  CHECK(lumaMinus2 < luma0 - 5.0);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}
#endif

TEST_CASE("Runtime with an editor attached: the Viewport target holds exactly what a capture of the frame shows",
          "[runtime][gpu][editor]") {
  namespace fs = std::filesystem;
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  atlantis::runtime::RuntimeControlHost::Options options;
  options.recordDiagnostics = false;
  atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app), options);
  atlantis::runtime::EditorAttachment editor(app, control);
  REQUIRE(app.attachOverlay(editor, overlayShaders()).isOk());
  CHECK(app.attachOverlay(editor, overlayShaders()).error() == atlantis::runtime::OverlayAttachError::AlreadyAttached);
  for (int i = 0; i < 4; ++i) {
    app.runFrame();
    editor.update();
  }
  app.runFrame();
  REQUIRE(app.shouldContinue());

  // The scene is rendered at the editor's Viewport panel size.
  const auto panel = editor.editor().viewportSize();
  REQUIRE(panel.width > 0);
  const atlantis::rhi::Extent2D viewportExtent = RuntimeSmokeTestAccess::viewportTargetExtent(app);
  CHECK(viewportExtent == atlantis::rhi::Extent2D{panel.width, panel.height});
  CHECK(RuntimeSmokeTestAccess::lastSeenExtent(app) == viewportExtent);
  CHECK(RuntimeSmokeTestAccess::depthExtent(app) == viewportExtent);
  CHECK_FALSE(editor.drawList().commands.empty());

  // The Viewport target, read back, equals a capture of the same world at the
  // same size (the Spec 0055 offscreen path), byte for byte.
  const auto viewport = RuntimeSmokeTestAccess::readViewport(app);
  const fs::path dir = fs::temp_directory_path() / "atlantis_editor_tests" / std::to_string(std::random_device{}());
  fs::create_directories(dir);
  const auto captured = app.captureImage((dir / "viewport.png").string());
  REQUIRE(captured.isOk());
  CHECK(captured.value().width == viewport.extent.width);
  CHECK(captured.value().height == viewport.extent.height);
  const auto decoded = atlantis::image_regression::decodePng(dir / "viewport.png");
  REQUIRE(decoded.isOk());
  const bool bgra = viewport.format == atlantis::rhi::Format::Bgra8Unorm ||
                    viewport.format == atlantis::rhi::Format::Bgra8Srgb;
  std::size_t mismatches = 0;
  const auto& png = decoded.value().pixels.rgba8;
  REQUIRE(png.size() == viewport.pixels.size());
  for (std::size_t i = 0; i < viewport.pixels.size(); i += 4) {
    const std::uint8_t r = viewport.pixels[i + (bgra ? 2 : 0)];
    const std::uint8_t g = viewport.pixels[i + 1];
    const std::uint8_t b = viewport.pixels[i + (bgra ? 0 : 2)];
    if (png[i] != r || png[i + 1] != g || png[i + 2] != b) ++mismatches;
  }
  CHECK(mismatches == 0);

  // The frame loop goes on; detaching restores the plain frame at the window's extent.
  app.runFrame();
  editor.update();
  app.detachOverlay();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK_FALSE(RuntimeSmokeTestAccess::lastSeenExtent(app) == viewportExtent);
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}

TEST_CASE("Runtime with an overlay attached: resizing the Viewport recreates the scene's targets at its size",
          "[runtime][gpu][editor]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  FakeOverlay overlay;
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(overlay.events > 0);  // the pump's events reach the overlay
  CHECK(RuntimeSmokeTestAccess::viewportTargetExtent(app) == atlantis::rhi::Extent2D{320, 200});
  CHECK(RuntimeSmokeTestAccess::depthExtent(app) == atlantis::rhi::Extent2D{320, 200});
  overlay.extent = {200, 120};
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(RuntimeSmokeTestAccess::viewportTargetExtent(app) == atlantis::rhi::Extent2D{200, 120});
  CHECK(RuntimeSmokeTestAccess::depthExtent(app) == atlantis::rhi::Extent2D{200, 120});
  CHECK(RuntimeSmokeTestAccess::lastSeenExtent(app) == atlantis::rhi::Extent2D{200, 120});
  overlay.extent = {0, 0};  // a collapsed panel renders at 1x1
  app.runFrame();
  CHECK(RuntimeSmokeTestAccess::viewportTargetExtent(app) == atlantis::rhi::Extent2D{1, 1});
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);  // shutdown() detaches
}

// --- Plan 0062 M2 (Spec 0062 R3, R9; ADR-0123 D1, D3; ruling Q3 F-a): the
// Viewport rendered from an overlay's camera, under fatal Validation Layers. ----

TEST_CASE("Runtime with an overlay camera: the Viewport is drawn from it, and frame data and captures follow it",
          "[runtime][gpu][editor][camera]") {
  namespace fs = std::filesystem;
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  FakeOverlay overlay;
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto scenePose = app.activeCameraPose();
  REQUIRE(scenePose.has_value());
  const float aspect = 320.0f / 200.0f;
  const auto sceneData = app.captureFrameData();
  REQUIRE(sceneData.isOk());
  const auto sceneImage = RuntimeSmokeTestAccess::readViewport(app);

  // The scene camera's own pose and lens, supplied: byte for byte the same frame.
  atlantis::runtime::ViewportCameraOverride same{scenePose->worldMatrix, scenePose->camera.fovYRadians,
                                                 scenePose->camera.nearZ, scenePose->camera.farZ};
  overlay.camera = same;
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(app.captureFrameData().value() == sceneData.value());
  const auto sameImage = RuntimeSmokeTestAccess::readViewport(app);
  CHECK((sameImage.pixels == sceneImage.pixels));

  // Another camera: moved back and up, a narrower lens.
  atlantis::runtime::ViewportCameraOverride other = same;
  other.worldMatrix[12] += 1.5f;
  other.worldMatrix[13] += 1.0f;
  other.worldMatrix[14] += 3.0f;
  other.fovYRadians = 0.8f;
  other.nearZ = 0.2f;
  other.farZ = 60.0f;
  overlay.camera = other;
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto expected = atlantis::runtime::extractCameraMatrices(other.worldMatrix, other.fovYRadians, other.nearZ,
                                                                 other.farZ, aspect);
  REQUIRE(expected.isOk());
  const std::array<float, 32> written = RuntimeSmokeTestAccess::cameraMatrixFloats(app);  // the frame's camera block
  CHECK(std::equal(written.begin(), written.begin() + 16, expected.value().view.begin()));
  CHECK(std::equal(written.begin() + 16, written.end(), expected.value().projection.begin()));
  const auto otherData = app.captureFrameData();
  REQUIRE(otherData.isOk());
  CHECK(otherData.value().view == expected.value().view);
  CHECK(otherData.value().projection == expected.value().projection);
  CHECK(otherData.value().directionalLights == sceneData.value().directionalLights);
  const auto otherImage = RuntimeSmokeTestAccess::readViewport(app);
  CHECK_FALSE((otherImage.pixels == sceneImage.pixels));
  CHECK(app.activeCameraPose()->worldMatrix == scenePose->worldMatrix);  // the World's camera is untouched

  // A capture renders the camera drawn: it equals the Viewport target.
  const fs::path dir = fs::temp_directory_path() / "atlantis_editor_tests" / std::to_string(std::random_device{}());
  fs::create_directories(dir);
  const auto captured = app.captureImage((dir / "override.png").string());
  REQUIRE(captured.isOk());
  const auto decoded = atlantis::image_regression::decodePng(dir / "override.png");
  REQUIRE(decoded.isOk());
  const bool bgra = otherImage.format == atlantis::rhi::Format::Bgra8Unorm ||
                    otherImage.format == atlantis::rhi::Format::Bgra8Srgb;
  const auto& png = decoded.value().pixels.rgba8;
  REQUIRE(png.size() == otherImage.pixels.size());
  std::size_t mismatches = 0;
  for (std::size_t i = 0; i < otherImage.pixels.size(); i += 4) {
    if (png[i] != otherImage.pixels[i + (bgra ? 2 : 0)] || png[i + 1] != otherImage.pixels[i + 1] ||
        png[i + 2] != otherImage.pixels[i + (bgra ? 0 : 2)]) {
      ++mismatches;
    }
  }
  CHECK(mismatches == 0);

  // An unusable camera (looking straight up; then a near plane of zero) is
  // ignored: the scene's camera is drawn and the frame goes on.
  atlantis::runtime::ViewportCameraOverride up = same;
  up.worldMatrix = {1, 0, 0, 0, 0, 0, -1, 0, 0, -1, 0, 0, 0, 1, 0, 1};
  overlay.camera = up;
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(app.captureFrameData().value() == sceneData.value());
  atlantis::runtime::ViewportCameraOverride zeroNear = other;
  zeroNear.nearZ = 0.0f;
  overlay.camera = zeroNear;
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(app.captureFrameData().value() == sceneData.value());

  // No camera: the scene's again.
  overlay.camera.reset();
  app.runFrame();
  CHECK(app.captureFrameData().value() == sceneData.value());
  CHECK((RuntimeSmokeTestAccess::readViewport(app).pixels == sceneImage.pixels));
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}

// --- Plan 0062 M3 (Spec 0062 R4, R6, R9; ruling Q4 G-a; ADR-0123 D2): pick
// geometry exists only when the configuration asks for it. -----------------------

namespace {

// The ray from the active camera's eye toward the first Renderable's origin;
// `target` is that entity.
[[nodiscard]] atlantis::runtime::PickRay rayAtFirstRenderable(RuntimeApplication& app,
                                                              atlantis::asset_system::EntityGuid& target) {
  auto connection = app.openConnection();
  const auto* renderable = atlantis::connection::text::findType(connection->schema(), "Renderable");
  const auto* worldMatrix = atlantis::connection::text::findType(connection->schema(), "WorldMatrix");
  REQUIRE(renderable != nullptr);
  REQUIRE(worldMatrix != nullptr);
  std::array<float, 4> at{};
  bool found = false;
  for (const auto& entity : connection->listEntities()) {
    if (connection->getProperty({entity, renderable->id, renderable->fields[0].id}).isErr()) continue;
    at = std::get<std::array<float, 4>>(connection->getProperty({entity, worldMatrix->id, worldMatrix->fields[3].id}).value());
    target = entity;
    found = true;
    break;
  }
  REQUIRE(found);
  const auto pose = app.activeCameraPose();
  REQUIRE(pose.has_value());
  const std::array<float, 3> eye{pose->worldMatrix[12], pose->worldMatrix[13], pose->worldMatrix[14]};
  std::array<float, 3> direction{at[0] - eye[0], at[1] - eye[1], at[2] - eye[2]};
  const float length = std::sqrt(direction[0] * direction[0] + direction[1] * direction[1] + direction[2] * direction[2]);
  for (float& d : direction) d /= length;
  return atlantis::runtime::PickRay{eye, direction};
}

}  // namespace

// Each in its own TEST_CASE: one application per process.
TEST_CASE("Runtime keeps no pick geometry by default", "[runtime][gpu][editor][picking]") {
  BootstrapConfig config = buildSmokeConfig();  // retainPickGeometry is off by default
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  app.runFrame();
  atlantis::asset_system::EntityGuid target;
  const auto ray = rayAtFirstRenderable(app, target);
  CHECK_FALSE(app.pickRenderable(ray).has_value());
  CHECK_FALSE(app.renderableLocalBounds(target).has_value());
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Runtime under retainPickGeometry picks a Renderable and answers its bounds",
          "[runtime][gpu][editor][picking]") {
  BootstrapConfig config = buildSmokeConfig();
  config.retainPickGeometry = true;
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  app.runFrame();
  atlantis::asset_system::EntityGuid target;
  const auto ray = rayAtFirstRenderable(app, target);
  const auto hit = app.pickRenderable(ray);
  REQUIRE(hit.has_value());
  CHECK(hit->distance > 0.0f);
  const auto bounds = app.renderableLocalBounds(hit->entity);
  REQUIRE(bounds.has_value());
  for (std::size_t axis = 0; axis < 3; ++axis) CHECK(bounds->min[axis] <= bounds->max[axis]);
  CHECK(app.renderableLocalBounds(target).has_value());
  // Straight up from high above the scene: nothing.
  CHECK_FALSE(app.pickRenderable(atlantis::runtime::PickRay{{0.0f, 1.0e4f, 0.0f}, {0.0f, 1.0f, 0.0f}}).has_value());
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("hosted marquee applies isolation and refuses an oversized bake",
          "[runtime][gpu][editor][marquee]") {
  namespace c = atlantis::connection;
  BootstrapConfig config = buildSmokeConfig();
  config.retainPickGeometry = true;
  auto result = createRuntimeApplication(config);
  REQUIRE(result.isOk());
  RuntimeApplication app = std::move(result.value());
  RuntimeSmokeTestAccess::enableMarqueePolicyFixture(app);
  app.runFrame();
  auto box = RuntimeSmokeTestAccess::fullMarquee(app);
  REQUIRE(box.valid());
  const auto initial = app.pickViewportRectangle(box);
  REQUIRE(initial.isOk());
  REQUIRE_FALSE(initial.value().nodes.empty());
  const auto kept = initial.value().nodes.front();
  const auto filtered = app.setViewportVisibility(box.stamp, c::ViewportPolicy{{}, {}, std::vector{kept}});
  REQUIRE(filtered.isOk());
  box.stamp = filtered.value().stamp;
  const auto early = app.pickViewportRectangle(box);
  REQUIRE(early.isErr());
  CHECK(early.error().code == c::ViewportVisibilityError::NotPresented);
  app.runFrame();
  const auto isolated = app.pickViewportRectangle(box);
  REQUIRE(isolated.isOk());
  CHECK(isolated.value().nodes == std::vector{kept});
  const auto restored = app.setViewportVisibility(box.stamp, std::nullopt);
  REQUIRE(restored.isOk());
  box.stamp = restored.value().stamp;
  app.runFrame();
  RuntimeSmokeTestAccess::replaceMarqueeFixtureHandle(app, kept);
  const auto changed = app.pickViewportRectangle(box);
  REQUIRE(changed.isOk());
  CHECK(std::ranges::find(changed.value().nodes, kept) == changed.value().nodes.end());
  CHECK(changed.value().nodes.size() + 1 == initial.value().nodes.size());
  RuntimeSmokeTestAccess::giveMarqueeFixtureNodes(app, c::kViewportRectangleScanLimit);
  const auto exact = app.pickViewportRectangle(box);
  REQUIRE(exact.isOk());
  CHECK(exact.value().nodes.empty());
  RuntimeSmokeTestAccess::giveMarqueeFixtureNodes(app, c::kViewportRectangleScanLimit + 1);
  const auto over = app.pickViewportRectangle(box);
  REQUIRE(over.isErr());
  CHECK(over.error().code == c::ViewportVisibilityError::ScanBudgetExceeded);
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

// ADR-0123 D2's amendments (2026-10-25, 2026-10-26) and ADR-0134 D2: the
// service picks what the frame draws, by the frame's own predicate. A lit
// entity at a non-uniform scale is now drawn and picked (it was skipped and
// unpickable before Spec 0067); one at a degenerate world matrix is neither.
TEST_CASE("Runtime picks only what the frame draws: a non-uniformly scaled lit entity is drawn and picked, a "
          "degenerate one neither",
          "[runtime][gpu][editor][picking]") {
  namespace access = atlantis::world::access;
  BootstrapConfig config = buildSmokeConfig();
  config.retainPickGeometry = true;
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  app.runFrame();
  access::RuntimeWorldAccess& boundary = RuntimeSmokeTestAccess::worldAccess(app);
  const auto matrixType = ecs::componentTypeId<WorldMatrix>();
  const auto column = [](int k) { return atlantis::schema::fieldId("world::WorldMatrix", "column" + std::to_string(k)); };
  const auto materialField = atlantis::schema::fieldId("world::Renderable", "materialAsset");
  const auto renderableType = ecs::componentTypeId<atlantis::world::Renderable>();

  // Whatever the ray at the first Renderable meets first is H, the entity behind.
  atlantis::asset_system::EntityGuid target;
  const auto ray = rayAtFirstRenderable(app, target);
  const auto original = app.pickRenderable(ray);
  REQUIRE(original.has_value());

  const auto drawnNow = [&app]() {
    const auto frame = app.captureFrameData();
    REQUIRE(frame.isOk());
    return frame.value().drawItemCount;
  };
  const std::uint64_t allDrawn = drawnNow();

  // A: another entity whose material the frame gates on the degenerate test.
  std::optional<atlantis::asset_system::EntityGuid> mover;
  for (const auto& entity : boundary.listEntities()) {
    if (entity == original->entity) continue;
    const auto material = boundary.getProperty({entity, renderableType, materialField});
    if (material.isErr()) continue;
    const auto* id = std::get_if<std::uint64_t>(&material.value());
    if (id != nullptr && RuntimeSmokeTestAccess::normalGatedMaterial(app, atlantis::asset_system::AssetId{*id})) {
      mover = entity;
      break;
    }
  }
  REQUIRE(mover.has_value());
  const auto bounds = app.renderableLocalBounds(*mover);
  REQUIRE(bounds.has_value());
  std::array<float, 3> centre{};
  for (std::size_t axis = 0; axis < 3; ++axis) centre[axis] = 0.5f * (bounds->min[axis] + bounds->max[axis]);

  // Puts A's local-bounds centre at `at`, scaled (sx, sy, sz), and applies it with one frame.
  const auto place = [&](std::array<float, 3> at, float sx, float sy, float sz) {
    const access::TransactionTicket ticket = boundary.submitTransaction({
        access::SetProperty{{*mover, matrixType, column(0)}, std::array<float, 4>{sx, 0.0f, 0.0f, 0.0f}},
        access::SetProperty{{*mover, matrixType, column(1)}, std::array<float, 4>{0.0f, sy, 0.0f, 0.0f}},
        access::SetProperty{{*mover, matrixType, column(2)}, std::array<float, 4>{0.0f, 0.0f, sz, 0.0f}},
        access::SetProperty{{*mover, matrixType, column(3)},
                            std::array<float, 4>{at[0] - centre[0] * sx, at[1] - centre[1] * sy, at[2] - centre[2] * sz, 1.0f}},
    });
    REQUIRE(ticket.count == 4);
    app.runFrame();
    REQUIRE(app.shouldContinue());
    REQUIRE(boundary.drainFailures().empty());
    (void)boundary.drainEvents();
  };

  // A halfway along the ray, in front of H.
  const float half = 0.5f * original->distance;
  const std::array<float, 3> between{ray.origin[0] + ray.direction[0] * half, ray.origin[1] + ray.direction[1] * half,
                                     ray.origin[2] + ray.direction[2] * half};
  // Conformal (uniform scale): drawn, so it is what the ray hits first.
  place(between, 0.5f, 0.5f, 0.5f);
  CHECK(drawnNow() == allDrawn);
  const auto conformalHit = app.pickRenderable(ray);
  REQUIRE(conformalHit.has_value());
  CHECK(conformalHit->entity == *mover);
  CHECK(conformalHit->distance < original->distance);
  // Non-uniform scale: drawn since Spec 0067, so it is still what the ray hits
  // first (before Spec 0067 the frame skipped it and the ray passed to H).
  place(between, 0.5f, 1.0f, 0.5f);
  CHECK(drawnNow() == allDrawn);
  const auto nonUniformHit = app.pickRenderable(ray);
  REQUIRE(nonUniformHit.has_value());
  CHECK(nonUniformHit->entity == *mover);
  CHECK(nonUniformHit->distance < original->distance);
  // Degenerate (a zero column): the frame skips it, so the ray passes it and
  // hits H behind, as before A moved.
  place(between, 0.5f, 0.0f, 0.5f);
  CHECK(drawnNow() == allDrawn - 1);
  const auto skippedHit = app.pickRenderable(ray);
  REQUIRE(skippedHit.has_value());
  CHECK(skippedHit->entity == original->entity);
  CHECK(std::abs(skippedHit->distance - original->distance) <= 1.0e-4f * original->distance);

  // A ray that meets nothing but A, far above the scene: A at a non-uniform
  // scale is hit, a degenerate A is not.
  const std::array<float, 3> aloft{0.0f, 500.0f, 0.0f};
  const atlantis::runtime::PickRay alone{{0.0f, 500.0f, 50.0f}, {0.0f, 0.0f, -1.0f}};
  place(aloft, 0.5f, 1.0f, 0.5f);
  const auto aloneHit = app.pickRenderable(alone);
  REQUIRE(aloneHit.has_value());
  CHECK(aloneHit->entity == *mover);
  place(aloft, 0.5f, 0.0f, 0.5f);
  CHECK_FALSE(app.pickRenderable(alone).has_value());
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

// --- Plan 0064 M2 (Spec 0064; ADR-0128 D1-D3): the Viewport camera and the
// ray-cast through RuntimeControl -- what Atlantis Editor App drives over the
// wire. Each in its own TEST_CASE: one application per process. ---------------

TEST_CASE("Runtime under a control camera: the frame is drawn from it; clearing it restores the scene's frame",
          "[runtime][gpu][control][camera]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  atlantis::runtime::RuntimeControlHost::Options options;
  options.recordDiagnostics = false;
  atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app), options);
  const auto frame = [&] {
    control.beforeFrame();
    app.runFrame();
    control.afterFrame();
    REQUIRE(app.shouldContinue());
  };
  frame();
  frame();
  const auto scenePose = app.activeCameraPose();
  REQUIRE(scenePose.has_value());
  const auto sceneData = app.captureFrameData();
  REQUIRE(sceneData.isOk());
  const auto extent = app.presentationExtent();
  REQUIRE(extent.has_value());
  const float aspect = static_cast<float>(extent->width) / static_cast<float>(extent->height);

  // The scene camera's own pose and lens, supplied: the same frame.
  atlantis::connection::ViewportCamera same{scenePose->worldMatrix, scenePose->camera.fovYRadians,
                                            scenePose->camera.nearZ, scenePose->camera.farZ};
  control.setViewportCamera(same);
  frame();
  CHECK(app.captureFrameData().value() == sceneData.value());

  // Another camera: the frame's view and projection are its own.
  atlantis::connection::ViewportCamera other = same;
  other.worldMatrix[12] += 1.5f;
  other.worldMatrix[13] += 1.0f;
  other.worldMatrix[14] += 3.0f;
  other.fovYRadians = 0.8f;
  other.nearZ = 0.2f;
  other.farZ = 60.0f;
  control.setViewportCamera(other);
  frame();
  const auto expected = atlantis::runtime::extractCameraMatrices(other.worldMatrix, other.fovYRadians, other.nearZ,
                                                                 other.farZ, aspect);
  REQUIRE(expected.isOk());
  const std::array<float, 32> written = RuntimeSmokeTestAccess::cameraMatrixFloats(app);  // the frame's camera block
  CHECK(std::equal(written.begin(), written.begin() + 16, expected.value().view.begin()));
  CHECK(std::equal(written.begin() + 16, written.end(), expected.value().projection.begin()));
  const auto otherData = app.captureFrameData();
  REQUIRE(otherData.isOk());
  CHECK(otherData.value().view == expected.value().view);
  CHECK(otherData.value().projection == expected.value().projection);
  CHECK(otherData.value().directionalLights == sceneData.value().directionalLights);
  CHECK(app.activeCameraPose()->worldMatrix == scenePose->worldMatrix);  // the World's camera is untouched

  // An unusable camera (a near plane of zero) is ignored: the scene's camera.
  atlantis::connection::ViewportCamera zeroNear = other;
  zeroNear.nearZ = 0.0f;
  control.setViewportCamera(zeroNear);
  frame();
  CHECK(app.captureFrameData().value() == sceneData.value());

  // Cleared: the scene's camera again, byte for byte.
  control.setViewportCamera(other);
  frame();
  control.setViewportCamera(std::nullopt);
  frame();
  CHECK(app.captureFrameData().value() == sceneData.value());
  const std::array<float, 32> restored = RuntimeSmokeTestAccess::cameraMatrixFloats(app);
  CHECK(std::equal(restored.begin(), restored.begin() + 16, sceneData.value().view.begin()));
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Runtime with an overlay camera and a control camera: the overlay's wins",
          "[runtime][gpu][control][camera][editor]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  FakeOverlay overlay;
  REQUIRE(app.attachOverlay(overlay, overlayShaders()).isOk());
  atlantis::runtime::RuntimeControlHost::Options options;
  options.recordDiagnostics = false;
  atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app), options);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto scenePose = app.activeCameraPose();
  REQUIRE(scenePose.has_value());
  const float aspect = 320.0f / 200.0f;
  atlantis::runtime::ViewportCameraOverride overlayCamera{scenePose->worldMatrix, 0.9f, 0.1f, 80.0f};
  overlayCamera.worldMatrix[14] += 2.0f;
  atlantis::connection::ViewportCamera controlCamera{scenePose->worldMatrix, 0.6f, 0.3f, 40.0f};
  controlCamera.worldMatrix[12] -= 2.0f;
  overlay.camera = overlayCamera;
  control.setViewportCamera(controlCamera);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto expected = atlantis::runtime::extractCameraMatrices(overlayCamera.worldMatrix, overlayCamera.fovYRadians,
                                                                 overlayCamera.nearZ, overlayCamera.farZ, aspect);
  REQUIRE(expected.isOk());
  const auto data = app.captureFrameData();
  REQUIRE(data.isOk());
  CHECK(data.value().view == expected.value().view);
  CHECK(data.value().projection == expected.value().projection);
  // The overlay lets go: the control camera is drawn.
  overlay.camera.reset();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto fromControl = atlantis::runtime::extractCameraMatrices(
      controlCamera.worldMatrix, controlCamera.fovYRadians, controlCamera.nearZ, controlCamera.farZ, aspect);
  REQUIRE(fromControl.isOk());
  CHECK(app.captureFrameData().value().view == fromControl.value().view);
  CHECK(app.captureFrameData().value().projection == fromControl.value().projection);
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Runtime: RuntimeControl::raycast() and the CLI's `runtime raycast` are pickRenderable()",
          "[runtime][gpu][control][picking]") {
  BootstrapConfig config = buildSmokeConfig();
  config.retainPickGeometry = true;  // as `--listen` sets it
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  app.runFrame();
  Attached attached(app);
  atlantis::asset_system::EntityGuid target;
  const auto ray = rayAtFirstRenderable(app, target);
  const auto picked = app.pickRenderable(ray);
  REQUIRE(picked.has_value());
  // In process, through the control host.
  const auto cast = attached.control.raycast(atlantis::connection::Ray{ray.origin, ray.direction});
  REQUIRE(cast.isOk());
  REQUIRE(cast.value().has_value());
  CHECK(cast.value()->entity == picked->entity);
  CHECK(cast.value()->distance == picked->distance);
  const auto miss = attached.control.raycast(atlantis::connection::Ray{{0.0f, 1.0e4f, 0.0f}, {0.0f, 1.0f, 0.0f}});
  REQUIRE(miss.isOk());
  CHECK_FALSE(miss.value().has_value());
  // Over the wire, through the CLI (which renormalizes the direction, so the
  // distance agrees to rounding).
  const auto number = [](float v) {
    char text[32];
    std::snprintf(text, sizeof text, "%.9g", static_cast<double>(v));
    return std::string(text);
  };
  const json::Value result = attached.run({"runtime", "raycast", "--origin", number(ray.origin[0]), number(ray.origin[1]),
                                           number(ray.origin[2]), "--direction", number(ray.direction[0]),
                                           number(ray.direction[1]), number(ray.direction[2])});
  const json::Value* hit = result.find("hit");
  REQUIRE(hit != nullptr);
  REQUIRE(hit->find("guid") != nullptr);
  CHECK(hit->find("guid")->asString() == atlantis::asset_system::toString(picked->entity));
  CHECK(std::abs(asFloat(*hit->find("distance")) - picked->distance) <= 1.0e-4f * std::max(1.0f, picked->distance));
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Runtime without pick geometry answers RuntimeControl::raycast() with NoGeometry",
          "[runtime][gpu][control][picking]") {
  BootstrapConfig config = buildSmokeConfig();  // as `--listen --no-pick-geometry` leaves it
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  atlantis::runtime::RuntimeControlHost::Options options;
  options.recordDiagnostics = false;
  atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app), options);
  app.runFrame();
  CHECK_FALSE(app.retainsPickGeometry());
  const auto cast = control.raycast(atlantis::connection::Ray{{0.0f, 1.0f, 5.0f}, {0.0f, 0.0f, -1.0f}});
  REQUIRE(cast.isErr());
  CHECK(cast.error() == atlantis::connection::ControlError::NoGeometry);
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

// --- Plan 0056 M7 (Spec 0056 north star, ruling Q8): the editor drives the
// World through its own model actions -- the calls its view makes on a click
// (M5 covers the clicks) -- with the editor attached to the frame, under fatal
// Validation Layers. -------------------------------------------------------------

namespace {

// An application with the editor attached and the control host the
// executable creates for it; frame() is atlantis_runtime's loop body.
struct EditorHost {
  explicit EditorHost(RuntimeApplication& application)
      : app(application),
        control(atlantis::runtime::RuntimeControlHost::forApplication(application), [] {
          atlantis::runtime::RuntimeControlHost::Options options;
          options.recordDiagnostics = false;
          return options;
        }()),
        editor(application, control) {
    REQUIRE(app.attachOverlay(editor, overlayShaders()).isOk());
  }
  ~EditorHost() { app.detachOverlay(); }
  EditorHost(const EditorHost&) = delete;
  EditorHost& operator=(const EditorHost&) = delete;

  void frame() {
    control.beforeFrame();
    app.runFrame();
    control.afterFrame();
    editor.update();
    REQUIRE(app.shouldContinue());
  }

  RuntimeApplication& app;
  atlantis::runtime::RuntimeControlHost control;
  atlantis::runtime::EditorAttachment editor;
};

[[nodiscard]] std::size_t inspectorField(atlantis::editor::Editor& editor, std::string_view path) {
  const auto& fields = editor.inspector().fields();
  for (std::size_t i = 0; i < fields.size(); ++i) {
    if (fields[i].path == path) return i;
  }
  FAIL("no Inspector field " << path);
  return 0;
}

// The light's intensity in the frame data just drawn: the directional light,
// or the point light at `pointPosition`.
[[nodiscard]] float frameIntensity(RuntimeApplication& app, const std::optional<std::array<float, 3>>& pointPosition) {
  const auto data = app.captureFrameData();
  REQUIRE(data.isOk());
  if (!pointPosition) {
    REQUIRE(data.value().directionalLights.size() == 1);
    return data.value().directionalLights[0].intensity;
  }
  for (const auto& light : data.value().pointLights) {
    if (std::fabs(light.position[0] - (*pointPosition)[0]) < 1e-3f &&
        std::fabs(light.position[1] - (*pointPosition)[1]) < 1e-3f &&
        std::fabs(light.position[2] - (*pointPosition)[2]) < 1e-3f) {
      return light.intensity;
    }
  }
  FAIL("no point light at the expected position");
  return 0.0f;
}

// Select in the Hierarchy -> the generated Inspector shows Light.intensity =
// `from` -> commit `to` -> the next frame's frame data has `to` exactly and the
// Viewport image changed; then pause holds a further edit across three frames
// and one step applies it.
void runEditorNorthStar(EditorHost& host, std::string_view guidText, float from, float to,
                        const std::optional<std::array<float, 3>>& pointPosition, bool imageChanges = true) {
  atlantis::editor::Editor& editor = host.editor.editor();
  const auto guid = atlantis::asset_system::parseEntityGuid(guidText).value();
  editor.hierarchy().select(guid);
  host.frame();  // the editor's frame takes up the selection
  REQUIRE(editor.inspector().subject() == guid);
  const std::size_t intensity = inspectorField(editor, "Light.intensity");
  REQUIRE(editor.inspector().fields()[intensity].value == atlantis::world::access::PropertyValue{from});
  CHECK(editor.inspector().fields()[intensity].editable);
  CHECK(frameIntensity(host.app, pointPosition) == from);
  const auto before = RuntimeSmokeTestAccess::readViewport(host.app);

  (void)editor.inspector().commit(intensity, to);  // the field's edit, completed
  host.frame();
  CHECK(frameIntensity(host.app, pointPosition) == to);  // exactly
  CHECK(editor.inspector().fields()[intensity].value == atlantis::world::access::PropertyValue{to});
  REQUIRE(editor.inspector().outcome(intensity).has_value());
  CHECK(editor.inspector().outcome(intensity)->status == atlantis::editor::EditStatus::Applied);
  const auto after = RuntimeSmokeTestAccess::readViewport(host.app);
  REQUIRE(after.extent == before.extent);
  const bool changed = after.pixels != before.pixels;  // a bool: Catch must not print the pixels
  if (imageChanges) {
    CHECK(changed);
  } else {
    WARN("Viewport changed: " << (changed ? "yes" : "no (the light is outside the camera's view)"));
  }

  // Pause (the toolbar's Pause calls RuntimeControl::pause()): a further edit
  // is held across three frames; Step applies it.
  host.control.pause();
  (void)editor.inspector().commit(intensity, from);
  for (int i = 0; i < 3; ++i) host.frame();
  CHECK(frameIntensity(host.app, pointPosition) == to);
  CHECK(editor.inspector().outcome(intensity)->status == atlantis::editor::EditStatus::Pending);
  host.control.step(atlantis::connection::StepRequest{1, std::nullopt}, [](auto) {});
  host.frame();
  CHECK(frameIntensity(host.app, pointPosition) == from);
  CHECK(editor.inspector().outcome(intensity)->status == atlantis::editor::EditStatus::Applied);
  host.control.resume();
  host.frame();
}

}  // namespace

TEST_CASE("Editor north star: the default scene's Directional light, 3 to 6, through the editor",
          "[runtime][gpu][editor][north_star]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  {
    EditorHost host(app);
    for (int i = 0; i < 3; ++i) host.frame();
    runEditorNorthStar(host, "0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea", 3.0f, 6.0f, std::nullopt);
  }
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Editor north star: Bistro's point light 6b63b12c 12 to 24, and the cafe light's image change",
          "[runtime][gpu][editor][north_star][bistro]") {
#if !defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
  SKIP("Bistro content is not present (the content-gated build step was not declared)");
#else
  BootstrapConfig config = buildSmokeConfig();
  config.sceneAsset = atlantis::asset_system::deriveAssetGuid(
      sceneGuidFromDefinition(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID), "scene");
  config.environmentArtifactPath.clear();
  config.environmentMetadataPath.clear();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  {
    EditorHost host(app);
    for (int i = 0; i < 3; ++i) host.frame();
    // 6b63b12c lies outside the camera's view (the Spec 0055 Correction
    // 2026-10-08): exact in frame data; the in-view cafe light 425c3b17
    // shows the Viewport's image change.
    runEditorNorthStar(host, "6b63b12c-9cde-4ae2-8391-c0b4cefadb7d", 12.0f, 24.0f,
                       std::array<float, 3>{-39.615f, 3.255f, -5.032f}, /*imageChanges=*/false);
    runEditorNorthStar(host, "425c3b17-dcac-4148-831c-22a454829357", 4.5f, 9.0f,
                       std::array<float, 3>{-7.966f, 3.42f, 9.084f});
  }
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
#endif
}

// --- Plan 0062 M6 (Spec 0062 north star; R1-R7): the editor camera, a click
// that picks through the host, selection sync, the bounds box, a snapped Local
// rotation and F, end to end with the editor attached, under fatal Validation
// Layers. Input reaches the editor as Platform events, injected after each
// frame's own pump so the window's real pointer cannot interleave. ---------------

namespace {

namespace platform = atlantis::platform;

// One atlantis_runtime loop iteration, with `events` delivered to the editor
// after the frame's own Platform pump.
void frameWith(EditorHost& host, const std::vector<platform::PlatformEvent>& events) {
  host.control.beforeFrame();
  host.app.runFrame();
  host.control.afterFrame();
  for (const platform::PlatformEvent& event : events) host.editor.onPlatformEvent(event);
  host.editor.update();
  REQUIRE(host.app.shouldContinue());
}

[[nodiscard]] atlantis::editor::PixelRect viewportRect(atlantis::editor::Editor& editor) {
  const auto image = editor.widgetRect("viewport");
  REQUIRE(image.has_value());
  return {static_cast<float>(image->x), static_cast<float>(image->y), static_cast<float>(image->width),
          static_cast<float>(image->height)};
}

[[nodiscard]] atlantis::editor::CameraMatrices viewportMatrices(atlantis::editor::Editor& editor) {
  const auto rect = viewportRect(editor);
  const auto matrices = editor.camera().matrices(rect.width / rect.height);
  REQUIRE(matrices.has_value());
  return *matrices;
}

// Whether the UI draws anything in the selection colour (the bounds box; no
// Gizmo drag is in progress).
[[nodiscard]] bool drawsSelectionColour(const atlantis::renderer::UiDrawList& list) {
  for (const auto& v : list.vertices) {
    if (std::fabs(v.r - 250.0f / 255.0f) < 1e-3f && std::fabs(v.g - 220.0f / 255.0f) < 1e-3f &&
        std::fabs(v.b - 60.0f / 255.0f) < 1e-3f) {
      return true;
    }
  }
  return false;
}

// The first Renderable (in GUID order) whose bounds centre, clicked, picks
// itself: the "known cube" of the north star, chosen by geometry.
struct Target {
  atlantis::asset_system::EntityGuid entity;
  std::array<float, 3> center{};
  std::array<float, 2> pixel{};
};

[[nodiscard]] Target findClickableRenderable(EditorHost& host) {
  atlantis::editor::Editor& editor = host.editor.editor();
  auto connection = host.app.openConnection();
  const auto* renderable = atlantis::connection::text::findType(connection->schema(), "Renderable");
  const auto* worldMatrix = atlantis::connection::text::findType(connection->schema(), "WorldMatrix");
  REQUIRE(renderable != nullptr);
  REQUIRE(worldMatrix != nullptr);
  const auto rect = viewportRect(editor);
  const auto camera = viewportMatrices(editor);
  for (const auto& entity : connection->listEntities()) {
    if (connection->getProperty({entity, renderable->id, renderable->fields[0].id}).isErr()) continue;
    const auto bounds = host.app.renderableLocalBounds(entity);
    if (!bounds.has_value()) continue;
    atlantis::editor::MatrixColumns m{};
    for (std::size_t k = 0; k < 4; ++k) {
      m[k] = std::get<std::array<float, 4>>(connection->getProperty({entity, worldMatrix->id, worldMatrix->fields[k].id}).value());
    }
    const std::array<float, 3> local{(bounds->min[0] + bounds->max[0]) * 0.5f, (bounds->min[1] + bounds->max[1]) * 0.5f,
                                     (bounds->min[2] + bounds->max[2]) * 0.5f};
    const std::array<float, 3> center{m[0][0] * local[0] + m[1][0] * local[1] + m[2][0] * local[2] + m[3][0],
                                      m[0][1] * local[0] + m[1][1] * local[1] + m[2][1] * local[2] + m[3][1],
                                      m[0][2] * local[0] + m[1][2] * local[1] + m[2][2] * local[2] + m[3][2]};
    const auto pixel = atlantis::editor::pixelOf(camera, rect, center);
    if (!pixel.has_value() || (*pixel)[0] < rect.x + 30.0f || (*pixel)[0] > rect.x + rect.width - 30.0f ||
        (*pixel)[1] < rect.y + 30.0f || (*pixel)[1] > rect.y + rect.height - 30.0f) {
      continue;
    }
    const auto ray = atlantis::editor::rayThroughPixel(camera, rect, (*pixel)[0], (*pixel)[1]);
    const auto hit = host.app.pickRenderable(atlantis::runtime::PickRay{ray.origin, ray.direction});
    if (hit.has_value() && hit->entity == entity) return Target{entity, center, *pixel};
  }
  FAIL("no Renderable picks itself at its projected centre");
  return {};
}

}  // namespace

TEST_CASE("Editor E1 north star: orbit, click a mesh, selection sync, bounds, snapped Local rotation, F",
          "[runtime][gpu][editor][north_star]") {
  BootstrapConfig config = buildSmokeConfig();
  config.retainPickGeometry = true;  // as `--editor` sets it
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  {
    EditorHost host(app);
    atlantis::editor::Editor& editor = host.editor.editor();
    for (int i = 0; i < 3; ++i) host.frame();

    // The editor camera starts from the scene camera: the image is the scene camera's, byte for byte.
    REQUIRE(editor.camera().mode() == atlantis::editor::ViewportCameraMode::Editor);
    REQUIRE(editor.viewportCamera().has_value());
    const auto editorImage = RuntimeSmokeTestAccess::readViewport(app);
    editor.camera().setMode(atlantis::editor::ViewportCameraMode::Scene);
    host.frame();
    host.frame();
    CHECK((RuntimeSmokeTestAccess::readViewport(app).pixels == editorImage.pixels));
    editor.camera().setMode(atlantis::editor::ViewportCameraMode::Editor);

    // Orbit with Alt + left drag on the image (scripted Platform input).
    const auto rect = viewportRect(editor);
    const float startX = rect.x + rect.width * 0.5f;
    const float startY = rect.y + rect.height * 0.5f;
    const auto sceneData = app.captureFrameData();
    REQUIRE(sceneData.isOk());
    const auto scenePose = app.activeCameraPose();
    REQUIRE(scenePose.has_value());
    frameWith(host, {platform::PointerMoved{startX, startY}});
    frameWith(host, {platform::KeyChanged{platform::Key::LeftAlt, true, {false, false, true}}});
    frameWith(host, {platform::PointerButtonChanged{platform::PointerButton::Left, true, startX, startY}});
    frameWith(host, {platform::PointerMoved{startX + 40.0f, startY - 10.0f}});
    frameWith(host, {platform::PointerButtonChanged{platform::PointerButton::Left, false, startX + 40.0f, startY - 10.0f}});
    frameWith(host, {platform::KeyChanged{platform::Key::LeftAlt, false, {}}});
    host.frame();
    CHECK_FALSE(editor.hierarchy().selection().has_value());  // an orbit does not pick
    const auto orbited = app.captureFrameData();
    REQUIRE(orbited.isOk());
    CHECK_FALSE(orbited.value().view == sceneData.value().view);  // the frame draws the editor camera (ruling Q3, F-a)
    CHECK(app.activeCameraPose()->worldMatrix == scenePose->worldMatrix);  // the World's camera is untouched
    CHECK_FALSE(drawsSelectionColour(host.editor.drawList()));

    // Click a mesh: the host answers by the next frame; the Hierarchy, the
    // Inspector and the Gizmo follow, and the bounds box is drawn.
    const Target target = findClickableRenderable(host);
    const float px = target.pixel[0];
    const float py = target.pixel[1];
    frameWith(host, {platform::PointerMoved{px, py}});
    frameWith(host, {platform::PointerButtonChanged{platform::PointerButton::Left, true, px, py}});
    frameWith(host, {platform::PointerButtonChanged{platform::PointerButton::Left, false, px, py}});
    host.frame();  // the answer arrives
    host.frame();  // and the bounds for the new selection
    REQUIRE(editor.hierarchy().selection() == target.entity);
    CHECK(editor.inspector().subject() == target.entity);
    CHECK(editor.gizmo().subject() == target.entity);
    CHECK(editor.gizmo().available());
    CHECK(drawsSelectionColour(host.editor.drawList()));

    // Local space, a Rotate drag with snapping: 0.3 rad snaps to exactly one 15 degree step.
    auto& gizmo = editor.gizmo();
    const auto before = atlantis::editor::decompose(*gizmo.matrix());
    REQUIRE(before.has_value());
    gizmo.setSpace(atlantis::editor::GizmoSpace::Local);
    gizmo.setMode(atlantis::editor::GizmoMode::Rotate);
    gizmo.setSnap(true);
    gizmo.beginDrag(atlantis::editor::GizmoAxis::Y);
    gizmo.dragTo(0.3f);
    gizmo.endDrag();
    gizmo.setSnap(false);
    REQUIRE(gizmo.flush().has_value());  // the release's final value, as the editor's frame flushes it
    host.frame();                          // applied by the next frame
    const auto after = atlantis::editor::decompose(*gizmo.matrix());
    REQUIRE(after.has_value());
    // R_before^T * R_after is a rotation about the local y by the step: its
    // (x, x) and (z, x) entries are cos and -sin of the step.
    float cosine = 0.0f;
    float sine = 0.0f;
    for (std::size_t i = 0; i < 3; ++i) {
      cosine += before->rotation[0 + i] * after->rotation[0 + i];
      sine += before->rotation[6 + i] * after->rotation[0 + i];
    }
    CHECK(std::fabs(std::atan2(-sine, cosine) - atlantis::editor::kRotateSnapRadians) < 1e-5f);
    for (std::size_t i = 0; i < 3; ++i) CHECK(std::fabs(before->translation[i] - after->translation[i]) < 1e-6f);

    // F frames the selection: its bounds centre comes to the Viewport's centre.
    frameWith(host, {platform::PointerMoved{startX, startY}});
    frameWith(host, {platform::KeyChanged{platform::Key::F, true, {}}});
    frameWith(host, {platform::KeyChanged{platform::Key::F, false, {}}});
    const auto framed = viewportMatrices(editor);
    const auto pivot = editor.camera().editor().pivot();
    const auto ndc = atlantis::editor::projectToNdc(framed, pivot);
    REQUIRE(ndc.has_value());
    CHECK(std::fabs((*ndc)[0]) < 1e-3f);
    CHECK(std::fabs((*ndc)[1]) < 1e-3f);
    const auto bounds = app.renderableLocalBounds(target.entity);
    REQUIRE(bounds.has_value());
    const auto& m = *gizmo.matrix();
    const std::array<float, 3> local{(bounds->min[0] + bounds->max[0]) * 0.5f, (bounds->min[1] + bounds->max[1]) * 0.5f,
                                     (bounds->min[2] + bounds->max[2]) * 0.5f};
    for (std::size_t i = 0; i < 3; ++i) {
      const float world = m[0][i] * local[0] + m[1][i] * local[1] + m[2][i] * local[2] + m[3][i];
      CHECK(std::fabs(pivot[i] - world) < 1e-3f);
    }
  }
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Editor E1 on Bistro: a click at the Viewport's centre picks an entity; the pick time is reported",
          "[runtime][gpu][editor][north_star][bistro]") {
#if !defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
  SKIP("Bistro content is not present (the content-gated build step was not declared)");
#else
  BootstrapConfig config = buildSmokeConfig();
  config.sceneAsset = atlantis::asset_system::deriveAssetGuid(
      sceneGuidFromDefinition(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID), "scene");
  config.environmentArtifactPath.clear();
  config.environmentMetadataPath.clear();
  config.retainPickGeometry = true;
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  {
    EditorHost host(app);
    atlantis::editor::Editor& editor = host.editor.editor();
    for (int i = 0; i < 3; ++i) host.frame();
    const auto rect = viewportRect(editor);
    const float cx = rect.x + rect.width * 0.5f;
    const float cy = rect.y + rect.height * 0.5f;
    frameWith(host, {platform::PointerMoved{cx, cy}});
    frameWith(host, {platform::PointerButtonChanged{platform::PointerButton::Left, true, cx, cy}});
    frameWith(host, {platform::PointerButtonChanged{platform::PointerButton::Left, false, cx, cy}});
    host.frame();
    REQUIRE(editor.hierarchy().selection().has_value());
    WARN("Bistro centre click selected " << atlantis::asset_system::toString(*editor.hierarchy().selection()));

    // The host's pick time over a 16 x 9 grid of rays through the Viewport
    // (Spec 0062 Non-functional: reported, never a verdict).
    const auto camera = viewportMatrices(editor);
    double worst = 0.0;
    double total = 0.0;
    int hits = 0;
    for (int row = 0; row < 9; ++row) {
      for (int column = 0; column < 16; ++column) {
        const float x = rect.x + (static_cast<float>(column) + 0.5f) * rect.width / 16.0f;
        const float y = rect.y + (static_cast<float>(row) + 0.5f) * rect.height / 9.0f;
        const auto ray = atlantis::editor::rayThroughPixel(camera, rect, x, y);
        const auto begin = std::chrono::steady_clock::now();
        const auto hit = app.pickRenderable(atlantis::runtime::PickRay{ray.origin, ray.direction});
        const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - begin).count();
        worst = std::max(worst, ms);
        total += ms;
        if (hit.has_value()) ++hits;
      }
    }
    WARN("Bistro pickRenderable(): worst " << worst << " ms, mean " << total / 144.0 << " ms over 144 rays, " << hits
                                           << " hits");

    // ADR-0134 D2 (ADR-0123 D2's amendments): how many Renderables the frame
    // skips for a degenerate world matrix, so pickRenderable() skips them
    // too (reported, never a verdict).
    namespace access = atlantis::world::access;
    access::RuntimeWorldAccess& boundary = RuntimeSmokeTestAccess::worldAccess(app);
    const auto renderableType = ecs::componentTypeId<atlantis::world::Renderable>();
    const auto materialField = atlantis::schema::fieldId("world::Renderable", "materialAsset");
    const auto matrixType = ecs::componentTypeId<WorldMatrix>();
    std::size_t renderables = 0;
    std::size_t skipped = 0;
    for (const auto& entity : boundary.listEntities()) {
      const auto material = boundary.getProperty({entity, renderableType, materialField});
      if (material.isErr()) continue;
      ++renderables;
      const auto* id = std::get_if<std::uint64_t>(&material.value());
      if (id == nullptr || !RuntimeSmokeTestAccess::normalGatedMaterial(app, atlantis::asset_system::AssetId{*id})) {
        continue;
      }
      atlantis::runtime::Mat4 matrix{};
      bool complete = true;
      for (int k = 0; k < 4 && complete; ++k) {
        const auto value = boundary.getProperty(
            {entity, matrixType, atlantis::schema::fieldId("world::WorldMatrix", "column" + std::to_string(k))});
        const auto* columnValue = value.isOk() ? std::get_if<std::array<float, 4>>(&value.value()) : nullptr;
        if (columnValue == nullptr) {
          complete = false;
        } else {
          std::memcpy(matrix.data() + k * 4, columnValue->data(), sizeof(float) * 4);
        }
      }
      if (complete && atlantis::runtime::checkInvertibleNormalTransform(matrix).isErr()) ++skipped;
    }
    WARN("Bistro: " << skipped << " of " << renderables
                    << " Renderables are skipped by the frame for a degenerate world matrix, so not pickable");
  }
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
#endif
}

// --- Plan 0063 M5 (Spec 0063 north star; R1-R6, R9): a 30-frame Gizmo drag
// undone and redone by Ctrl+Z / Ctrl+Y with the editor attached, under fatal
// Validation Layers; then a light's edit, undo and a new edit; then another
// client's write refusing an undo. --------------------------------------------------

namespace {

// Ctrl+<key> (Shift too when asked) as Platform key events, one per frame.
void chordWith(EditorHost& host, platform::Key key, bool shift = false) {
  const platform::KeyModifiers held{true, shift, false};
  frameWith(host, {platform::KeyChanged{platform::Key::LeftCtrl, true, held}});
  frameWith(host, {platform::KeyChanged{key, true, held}});
  frameWith(host, {platform::KeyChanged{key, false, held}});
  frameWith(host, {platform::KeyChanged{platform::Key::LeftCtrl, false, {}}});
}

[[nodiscard]] atlantis::editor::MatrixColumns worldMatrixOf(RuntimeApplication& app, const atlantis::asset_system::EntityGuid& entity) {
  auto connection = app.openConnection();
  const auto* worldMatrix = atlantis::connection::text::findType(connection->schema(), "WorldMatrix");
  REQUIRE(worldMatrix != nullptr);
  atlantis::editor::MatrixColumns m{};
  for (std::size_t k = 0; k < 4; ++k) {
    m[k] = std::get<std::array<float, 4>>(connection->getProperty({entity, worldMatrix->id, worldMatrix->fields[k].id}).value());
  }
  return m;
}

}  // namespace

TEST_CASE("Editor E2 north star: a 30-frame drag undone and redone exactly; edit, undo, new edit; a refused undo",
          "[runtime][gpu][editor][north_star][history]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  {
    EditorHost host(app);
    atlantis::editor::Editor& editor = host.editor.editor();
    for (int i = 0; i < 3; ++i) host.frame();

    // The first Renderable the editor lists.
    std::optional<atlantis::asset_system::EntityGuid> mesh;
    for (const auto& row : editor.hierarchy().rows()) {
      if (editor.hierarchy().componentNames(row).find("Renderable") != std::string::npos) {
        mesh = row.entity;
        break;
      }
    }
    REQUIRE(mesh.has_value());
    editor.hierarchy().select(*mesh);
    host.frame();
    REQUIRE(editor.gizmo().available());
    const auto start = worldMatrixOf(app, *mesh);
    const auto imageBefore = RuntimeSmokeTestAccess::readViewport(app);

    // A 30-frame drag: 30 preview transactions, then the release.
    auto& gizmo = editor.gizmo();
    gizmo.beginDrag(atlantis::editor::GizmoAxis::X);
    for (int i = 1; i <= 30; ++i) {
      gizmo.dragTo(0.02f * static_cast<float>(i));
      host.frame();
    }
    gizmo.endDrag();
    for (int i = 0; i < 3; ++i) host.frame();
    const auto dropped = worldMatrixOf(app, *mesh);
    REQUIRE_FALSE(dropped == start);
    REQUIRE(editor.history().undoDepth() == 1);
    const auto imageDropped = RuntimeSmokeTestAccess::readViewport(app);
    CHECK_FALSE((imageDropped.pixels == imageBefore.pixels));

    // Ctrl+Z: one transaction back -- bit-exact, and the image as before the drag.
    chordWith(host, platform::Key::Z);
    for (int i = 0; i < 2; ++i) host.frame();
    CHECK(worldMatrixOf(app, *mesh) == start);
    CHECK((RuntimeSmokeTestAccess::readViewport(app).pixels == imageBefore.pixels));
    // Ctrl+Y: the drop again.
    chordWith(host, platform::Key::Y);
    for (int i = 0; i < 2; ++i) host.frame();
    CHECK(worldMatrixOf(app, *mesh) == dropped);
    CHECK((RuntimeSmokeTestAccess::readViewport(app).pixels == imageDropped.pixels));

    // The directional light: 3 -> 6, undo -> 3, a new edit -> 4 (redo cleared).
    const auto sun = atlantis::asset_system::parseEntityGuid("0b2c1db2-43ab-4eb1-af89-1a9ae5ef89ea").value();
    editor.hierarchy().select(sun);
    host.frame();
    const std::size_t intensity = inspectorField(editor, "Light.intensity");
    REQUIRE(frameIntensity(app, std::nullopt) == 3.0f);
    (void)editor.inspector().commit(intensity, 6.0f);
    for (int i = 0; i < 2; ++i) host.frame();
    CHECK(frameIntensity(app, std::nullopt) == 6.0f);
    chordWith(host, platform::Key::Z);
    for (int i = 0; i < 2; ++i) host.frame();
    CHECK(frameIntensity(app, std::nullopt) == 3.0f);
    CHECK(editor.history().canRedo());
    (void)editor.inspector().commit(intensity, 4.0f);
    for (int i = 0; i < 2; ++i) host.frame();
    CHECK(frameIntensity(app, std::nullopt) == 4.0f);
    CHECK(editor.history().redoDepth() == 0);

    // Another client writes 5: the next undo is refused and writes nothing.
    auto other = app.openConnection();
    const auto* light = atlantis::connection::text::findType(other->schema(), "Light");
    REQUIRE(light != nullptr);
    const auto field = atlantis::connection::text::parsePath(other->schema(), "Light.intensity").value().leaf->id;
    (void)other->submit(atlantis::world::access::SetProperty{{sun, light->id, field}, 5.0f});
    host.frame();
    chordWith(host, platform::Key::Z);
    for (int i = 0; i < 2; ++i) host.frame();
    CHECK(frameIntensity(app, std::nullopt) == 5.0f);
    CHECK(editor.history().notice().find("changed elsewhere") != std::string::npos);
  }
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

// Plan 0059 M5 (Spec 0059 R5, ADR-0115 D5): the Runtime names the GPU objects
// it creates and the frame's command list, so a capture shows them by name.
// Vulkan has no call to read a name back; the backend's debug-utils wrapper
// reports every name it is asked to set to a process-wide test observer.
TEST_CASE("Runtime gives its GPU objects and its frame's command list stable names",
          "[runtime][gpu][debug_names]") {
  std::vector<std::pair<VkObjectType, std::string>> names;
  atlantis::vulkan_backend::detail::DebugUtilsObserver observer;
  observer.onName = [&names](VkObjectType type, std::string_view name) { names.emplace_back(type, std::string(name)); };
  atlantis::vulkan_backend::detail::setGlobalDebugUtilsObserverForTesting(&observer);

  BootstrapConfig config = buildSmokeConfig();
  config.sceneAsset = sceneGuidFromDefinition(ATLANTIS_RUNTIME_BLOOM_SCENE_GUID);
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  for (int i = 0; i < 3 && app.shouldContinue(); ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  atlantis::vulkan_backend::detail::setGlobalDebugUtilsObserverForTesting(nullptr);

  const auto has = [&names](VkObjectType type, const std::string& name) {
    for (const auto& [t, n] : names) {
      if (t == type && n == name) return true;
    }
    return false;
  };
  const auto hasPrefix = [&names](const std::string& prefix) {
    for (const auto& [t, n] : names) {
      if (n.rfind(prefix, 0) == 0) return true;
    }
    return false;
  };
#if defined(ATLANTIS_GPU_MARKERS)
  CHECK(has(VK_OBJECT_TYPE_BUFFER, "camera_uniform"));
  CHECK(has(VK_OBJECT_TYPE_BUFFER, "fullscreen_triangle_vb"));
  CHECK(has(VK_OBJECT_TYPE_BUFFER, "shadow_light_space_uniform"));
  CHECK(has(VK_OBJECT_TYPE_IMAGE, "shadow_map"));
  CHECK(has(VK_OBJECT_TYPE_IMAGE, "depth"));
  CHECK(has(VK_OBJECT_TYPE_IMAGE, "hdr_color"));
  CHECK(has(VK_OBJECT_TYPE_IMAGE, "bloom_d1"));
  CHECK(has(VK_OBJECT_TYPE_IMAGE, "bloom_u1"));
  CHECK(has(VK_OBJECT_TYPE_IMAGE, "bloom_composite"));
  CHECK(has(VK_OBJECT_TYPE_SAMPLER, "bloom_sampler"));
  CHECK(has(VK_OBJECT_TYPE_PIPELINE, "pipeline:shadow_cast"));
  CHECK(has(VK_OBJECT_TYPE_PIPELINE, "pipeline:output_transform"));
  CHECK(has(VK_OBJECT_TYPE_PIPELINE, "pipeline:bloom_0"));
  CHECK(has(VK_OBJECT_TYPE_COMMAND_BUFFER, "frame"));
  CHECK(hasPrefix("mesh:"));
  CHECK(hasPrefix("pipeline:material:"));
  CHECK(hasPrefix("texture:"));
  CHECK(hasPrefix("sampler:"));
  // A scene resource's name is "<kind>:<16 lowercase hex digits>".
  for (const auto& [type, name] : names) {
    if (name.rfind("mesh:", 0) == 0 && name.find('/') == std::string::npos) {
      CHECK(name.size() == 5 + 16);
    }
  }
#else
  CHECK(names.empty());
#endif
}

// Plan 0059 M7 (Spec 0059 R3, R4, R6): a recorded Runtime frame carries every zone
// of the Zone map, every counter-set key the Runtime and the backend produce, and
// the GPU regions of its passes -- on the default scene, under fatal validation.
#if defined(ATLANTIS_PROFILING)
TEST_CASE("Runtime: a profiled frame carries every Zone-map zone, counter and pass region",
          "[runtime][gpu][profile]") {
  namespace profile = atlantis::profile;
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());

  const auto zoneCount = [](const profile::FrameRecord& record, const char* name) {
    return record.zoneCount[profile::internName(name)];
  };
  const auto counter = [](const profile::FrameRecord& record, const char* name) {
    return record.counter[profile::internName(name)];
  };

  profile::startRecording();
  const std::uint64_t firstFrame = profile::currentFrameId() + 1;
  app.runFrame();
  REQUIRE(app.shouldContinue());

  // The first frame realizes the scene's materials: the one-off stall and upload.
  // (Read now: the recorder keeps only the last few frames.)
  profile::FrameRecord first;
  REQUIRE(profile::readFrame(firstFrame, first));
  CHECK(first.presented);
  CHECK(zoneCount(first, "WaitIdle") > 0);
  CHECK(counter(first, "materials_realized") == 4.0);
  CHECK(counter(first, "upload_bytes") > 0.0);

  constexpr int kFrames = 6;
  for (int i = 1; i < kFrames && app.shouldContinue(); ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  profile::stopRecording();

  // A later frame whose GPU results have arrived (they come one frame late).
  profile::FrameRecord steady;
  bool found = false;
  for (std::uint64_t id = firstFrame + 2; id + 1 < firstFrame + kFrames; ++id) {
    if (profile::readFrame(id, steady) && steady.presented && steady.gpuDelivered) {
      found = true;
      break;
    }
  }
  REQUIRE(found);

  for (const char* zone : {"Frame", "World", "Runtime", "Acquire", "RenderExtraction", "Renderer", "RenderGraph",
                           "Submit", "Present", "WaitPreviousGpu", "RecordPass:shadow", "RecordPass:draw",
                           "RecordPass:output_transform"}) {
    INFO(zone);
    CHECK(zoneCount(steady, zone) > 0);
  }
  CHECK(zoneCount(steady, "WaitIdle") == 0);  // not a realization frame
  CHECK(steady.zoneNs[profile::internName("Frame")] > 0);

  CHECK(counter(steady, "renderables_total") == 6.0);  // integrated_showcase_demo: one ground plane, five spheres
  CHECK(counter(steady, "renderables_drawn") == 6.0);
  CHECK(counter(steady, "renderables_culled") == 0.0);  // there is no culling
  CHECK(counter(steady, "lights_directional") >= 1.0);
  CHECK(counter(steady, "uniform_write_bytes") > 0.0);
  CHECK(counter(steady, "draw_calls") >= 12.0);  // six shadow-pass draws and six main-pass draws
  CHECK(counter(steady, "triangles") > 0.0);
  CHECK(counter(steady, "pipeline_binds") > 0.0);
  CHECK(counter(steady, "vertex_buffer_binds") > 0.0);
  CHECK(counter(steady, "index_buffer_binds") > 0.0);
  CHECK(counter(steady, "descriptor_set_binds") > 0.0);
  CHECK(counter(steady, "descriptor_writes") > 0.0);
  CHECK(counter(steady, "push_constants") > 0.0);

  // GPU regions: the passes (depth 0) and the draw pass's Opaque segment (depth 1).
  bool shadow = false, draw = false, outputTransform = false, opaque = false;
  for (std::uint32_t i = 0; i < steady.regionCount; ++i) {
    const std::string_view name = profile::nameOf(steady.regions[i].name);
    if (name == "shadow") shadow = true;
    if (name == "draw") draw = true;
    if (name == "output_transform") outputTransform = true;
    if (name == "Opaque") {
      opaque = true;
      CHECK(steady.regions[i].depth == 1);
    }
    CHECK(steady.regions[i].endNs >= steady.regions[i].beginNs);
  }
  CHECK(shadow);
  CHECK(draw);
  CHECK(outputTransform);
  CHECK(opaque);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Runtime: frustum culling culls off-screen primary renderables while preserving directional shadow casters",
          "[runtime][gpu][profile][frustum_culling]") {
  namespace profile = atlantis::profile;
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  atlantis::runtime::RuntimeControlHost::Options options;
  options.recordDiagnostics = false;
  atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app), options);

  const auto frame = [&] {
    control.beforeFrame();
    app.runFrame();
    control.afterFrame();
    REQUIRE(app.shouldContinue());
  };

  frame();
  const auto pose = app.activeCameraPose();
  REQUIRE(pose.has_value());
  // Place the camera far behind the origin looking further down -Z so all 6
  // integrated_showcase_demo renderables are behind the primary near plane
  // while remaining inside the directional shadow volume.
  atlantis::connection::ViewportCamera away{pose->worldMatrix, pose->camera.fovYRadians, pose->camera.nearZ,
                                            pose->camera.farZ};
  away.worldMatrix = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 2, -500, 1};
  control.setViewportCamera(away);

  profile::startRecording();
  const std::uint64_t startFrame = profile::currentFrameId() + 1;
  for (int i = 0; i < 4; ++i) frame();
  profile::stopRecording();

  profile::FrameRecord steady;
  bool found = false;
  for (std::uint64_t id = startFrame + 1; id < startFrame + 4; ++id) {
    if (profile::readFrame(id, steady) && steady.presented) {
      found = true;
      break;
    }
  }
  REQUIRE(found);
  const auto counter = [](const profile::FrameRecord& record, const char* name) {
    return record.counter[profile::internName(name)];
  };
  CHECK(counter(steady, "renderables_total") == 6.0);
  CHECK(counter(steady, "renderables_drawn") == 0.0);
  CHECK(counter(steady, "renderables_culled") == 6.0);
  // Directional shadow casters are culled against the shadow frustum only:
  // all 6 scene renderables still cast shadows (+ sky + output_transform),
  // while the 6 primary-pass draws are culled.
  CHECK(counter(steady, "draw_calls") >= 6.0);
  CHECK(counter(steady, "draw_calls") < 12.0);

  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}
#endif

// ---------------------------------------------------------------------------
// Plan 0059 M9 (Spec 0059 R8, R9; ADR-0117 D1-D4): the benchmark. The variants on
// the real Bistro scene (content-gated), and a whole `--benchmark` run on the
// default scene. Each in its own TEST_CASE: catch_discover_tests runs every case
// in its own process, and a process creates one window lifecycle.
// ---------------------------------------------------------------------------

namespace {

namespace bench = atlantis::runtime::benchmark;

#if defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
// A Bistro application, three frames in, and the variant submitted and applied;
// returns the application's own view of the lights after the edit.
struct VariantRun {
  std::size_t pointLightsBefore = 0;
  std::size_t pointLightsAfter = 0;
  float fogBefore = 0.0f;
  float bloomBefore = 0.0f;
  std::string problem;
  std::size_t commands = 0;
};

[[nodiscard]] VariantRun runBistroVariant(atlantis::runtime::cli::BenchmarkVariant variant) {
  namespace cli = atlantis::runtime::cli;
  BootstrapConfig config = buildSmokeConfig();
  config.sceneAsset = atlantis::asset_system::deriveAssetGuid(
      sceneGuidFromDefinition(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID), "scene");
  config.environmentArtifactPath.clear();
  config.environmentMetadataPath.clear();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  auto connection = app.openConnection();
  for (int i = 0; i < 2; ++i) app.runFrame();

  VariantRun out;
  const auto before = app.captureFrameData();
  REQUIRE(before.isOk());
  out.pointLightsBefore = before.value().pointLights.size();
  const auto schema = connection->schema();
  const auto fog = atlantis::connection::text::parsePath(schema, "Camera.fog.density");
  const auto bloom = atlantis::connection::text::parsePath(schema, "Camera.bloom.strength");
  REQUIRE(fog.isOk());
  REQUIRE(bloom.isOk());
  for (const auto& entity : connection->listEntities()) {
    const auto components = connection->listComponents(entity);
    if (!components.isOk() ||
        std::find(components.value().begin(), components.value().end(), fog.value().component) ==
            components.value().end()) {
      continue;
    }
    const auto f = connection->getProperty({entity, fog.value().component, fog.value().leaf->id});
    const auto b = connection->getProperty({entity, bloom.value().component, bloom.value().leaf->id});
    if (f.isOk()) out.fogBefore = std::get<float>(f.value());
    if (b.isOk()) out.bloomBefore = std::get<float>(b.value());
  }

  const auto edit = bench::submitVariant(*connection, variant);
  REQUIRE(edit.isOk());
  out.commands = edit.value().commands;
  app.runFrame();  // the edit applies at this frame's start
  out.problem = bench::verifyVariant(*connection, variant);
  const auto after = app.captureFrameData();
  REQUIRE(after.isOk());
  out.pointLightsAfter = after.value().pointLights.size();
  connection.reset();
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  return out;
}
#endif

}  // namespace

TEST_CASE("Benchmark variant no-point-lights removes every point light of Bistro", "[runtime][gpu][benchmark][bistro]") {
#if !defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
  SKIP("Bistro content is not present (the content-gated build step was not declared)");
#else
  const VariantRun run = runBistroVariant(atlantis::runtime::cli::BenchmarkVariant::NoPointLights);
  CHECK(run.pointLightsBefore == 59);
  CHECK(run.commands == 59);
  CHECK(run.problem.empty());
  CHECK(run.pointLightsAfter == 0);  // the lighting block really has none, not zero-intensity ones
#endif
}

TEST_CASE("Benchmark variant no-fog zeroes the camera's fog density on Bistro", "[runtime][gpu][benchmark][bistro]") {
#if !defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
  SKIP("Bistro content is not present (the content-gated build step was not declared)");
#else
  const VariantRun run = runBistroVariant(atlantis::runtime::cli::BenchmarkVariant::NoFog);
  CHECK(run.fogBefore > 0.0f);
  CHECK(run.commands == 1);
  CHECK(run.problem.empty());
  CHECK(run.pointLightsAfter == run.pointLightsBefore);  // nothing else changed
#endif
}

TEST_CASE("Benchmark variant no-bloom zeroes the camera's bloom strength on Bistro",
          "[runtime][gpu][benchmark][bistro]") {
#if !defined(ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID)
  SKIP("Bistro content is not present (the content-gated build step was not declared)");
#else
  const VariantRun run = runBistroVariant(atlantis::runtime::cli::BenchmarkVariant::NoBloom);
  CHECK(run.bloomBefore > 0.0f);
  CHECK(run.commands == 1);
  CHECK(run.problem.empty());
#endif
}

TEST_CASE("Benchmark: a whole run on the default scene writes a valid document, or says the build cannot",
          "[runtime][gpu][benchmark]") {
  namespace cli = atlantis::runtime::cli;
  const std::filesystem::path output = std::filesystem::temp_directory_path() / "atlantis_benchmark_smoke.json";
  std::filesystem::remove(output);

  cli::BenchmarkRequest request;
  request.sceneName = "integrated_showcase_demo";
  request.warmup = 3;
  request.frames = 12;
  request.width = 1280;
  request.height = 720;
  request.series = true;
  request.outputPath = output.string();
  const int code = bench::runBenchmark(request, buildSmokeConfig());

#if defined(ATLANTIS_PROFILING)
  REQUIRE(code == bench::kExitOk);
  std::ifstream in(output, std::ios::binary);
  const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  in.close();  // the file must be closed before it is removed below
  const auto parsed = atlantis::connection::json::parse(text);
  REQUIRE(parsed.isOk());
  const auto& doc = parsed.value();
  CHECK(doc.find("schema")->asString() == "atlantis.benchmark/1");
  CHECK(std::stoi(doc.find("frames")->find("measured")->numberText()) == 12);
  CHECK(std::stoi(doc.find("frames")->find("discarded")->numberText()) >= 3);
  // The window really was the requested size.
  CHECK(std::stoi(doc.find("settings")->find("resolution")->find("width")->numberText()) == 1280);
  CHECK(std::stoi(doc.find("settings")->find("resolution")->find("height")->numberText()) == 720);
  CHECK(doc.find("settings")->find("variant")->asString() == "baseline");
  const auto* metrics = doc.find("metrics");
  REQUIRE(metrics != nullptr);
  for (const char* key : {"frame_ms", "cpu_ms", "cpu_active_ms", "draw_calls", "triangles", "descriptor_writes"}) {
    INFO(key);
    REQUIRE(metrics->find(key) != nullptr);
    CHECK(metrics->find(key)->find("p50") != nullptr);  // available, with statistics
  }
  CHECK(std::stod(metrics->find("draw_calls")->find("p50")->numberText()) >= 12.0);
  if (metrics->find("gpu_busy_ms")->find("p50") != nullptr) {
    CHECK(std::stod(metrics->find("passes")->find("draw")->find("gpu_ms")->find("p50")->numberText()) > 0.0);
  }
  CHECK(doc.find("series")->find("frame_ms")->asArray().size() == 12);
  CHECK(doc.find("meta")->find("build")->find("profiling")->asBool());
  std::filesystem::remove(output);
#else
  CHECK(code == bench::kExitEnvironment);  // a build without profiling refuses, with the documented code
  CHECK_FALSE(std::filesystem::exists(output));
#endif
}

// Plan 0059 M9 (ADR-0117 D1, D5): the real executable. stdout is exactly one JSON
// document -- logs go to stderr -- and the exit codes are the documented ones.
#if defined(_WIN32) && defined(ATLANTIS_RUNTIME_EXECUTABLE)
TEST_CASE("atlantis_runtime --benchmark: stdout is exactly one JSON document, and the exit codes are as documented",
          "[runtime][gpu][benchmark][process]") {
  namespace fs = std::filesystem;
  const fs::path dir = fs::temp_directory_path() / "atlantis_benchmark_process_test";
  fs::create_directories(dir);
  // cmd.exe strips one outer pair of quotes, so the whole command is quoted once more.
  const auto run = [&](const std::string& args, const fs::path& stdoutFile) {
    const std::string command = "\"\"" + std::string(ATLANTIS_RUNTIME_EXECUTABLE) + "\" " + args + " > \"" +
                                stdoutFile.string() + "\" 2> NUL\"";
    return std::system(command.c_str());
  };
  const auto read = [](const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  const fs::path ok = dir / "ok.json";
  const int code = run("--benchmark integrated_showcase_demo --warmup 3 --frames 10 --resolution 1280x720 --json", ok);
#if defined(ATLANTIS_PROFILING)
  CHECK(code == 0);
  const auto parsed = atlantis::connection::json::parse(read(ok));  // a log line on stdout would fail this
  CHECK(parsed.isOk());
  if (parsed.isOk()) CHECK(parsed.value().find("schema")->asString() == "atlantis.benchmark/1");
#else
  CHECK(code == 3);
  CHECK(read(ok).empty());
#endif

  const fs::path absent = dir / "absent.txt";
  CHECK(run("--benchmark no_such_scene", absent) == 3);
  CHECK(read(absent).empty());

  const fs::path usage = dir / "usage.txt";
  CHECK(run("--benchmark integrated_showcase_demo --frames 0", usage) == 1);
  CHECK(run("--benchmark integrated_showcase_demo --listen 0", usage) == 1);
  fs::remove_all(dir);
}
#endif

// --- Plan 0066 M4 (Spec 0066 R3-R5; ADR-0132 D4; ADR-0133 D5): the Viewport
// overlay at the Runtime's named place, under fatal Validation Layers. Each in
// its own TEST_CASE: one application per process. Positions are projected with
// the camera the frame draws from, so the checks follow the scene's camera. ----

namespace {

[[nodiscard]] atlantis::runtime::ViewportOverlayShaderPaths viewportOverlayShaders() {
  return {ATLANTIS_RUNTIME_VIEWPORT_OVERLAY_SHADER_DIR, ATLANTIS_RUNTIME_SELECTION_MASK_SHADER_DIR,
          ATLANTIS_RUNTIME_SELECTION_OUTLINE_SHADER_DIR};
}

// A point `distance` in front of a camera at `world` (column-major), `right` units to its right.
[[nodiscard]] std::array<float, 3> inFrontOf(const atlantis::runtime::Mat4& world, float distance, float right = 0.0f) {
  return {world[12] - world[8] * distance + world[0] * right, world[13] - world[9] * distance + world[1] * right,
          world[14] - world[10] * distance + world[2] * right};
}

// The pixel `p` projects to under `camera` on an `extent` target (the Vulkan viewport: NDC -1 is the top row).
[[nodiscard]] std::array<std::uint32_t, 2> pixelOf(const atlantis::runtime::CameraMatrices& camera,
                                                   const std::array<float, 3>& p, atlantis::rhi::Extent2D extent) {
  const auto apply = [](const atlantis::runtime::Mat4& m, const std::array<float, 4>& v) {
    std::array<float, 4> r{};
    for (std::size_t row = 0; row < 4; ++row) {
      for (std::size_t column = 0; column < 4; ++column) r[row] += m[column * 4 + row] * v[column];
    }
    return r;
  };
  const auto clip = apply(camera.projection, apply(camera.view, {p[0], p[1], p[2], 1.0f}));
  const float x = (clip[0] / clip[3] * 0.5f + 0.5f) * static_cast<float>(extent.width);
  const float y = (clip[1] / clip[3] * 0.5f + 0.5f) * static_cast<float>(extent.height);
  REQUIRE((x >= 0.0f && y >= 0.0f && x < static_cast<float>(extent.width) && y < static_cast<float>(extent.height)));
  return {static_cast<std::uint32_t>(x), static_cast<std::uint32_t>(y)};
}

// One on-top point of `sizePixels`, in `rgba`.
[[nodiscard]] atlantis::connection::ViewportOverlay pointOverlay(const std::array<float, 3>& at,
                                                                 const atlantis::connection::OverlayColor& rgba,
                                                                 float sizePixels = 24.0f) {
  atlantis::connection::ViewportOverlay overlay;
  overlay.groups.emplace_back();
  overlay.groups[0].points.push_back(
      atlantis::connection::OverlayPoint{at, rgba, atlantis::connection::OverlayDepth::OnTop, sizePixels});
  return overlay;
}

constexpr atlantis::connection::OverlayColor kOverlayRed{1.0f, 0.0f, 0.0f, 1.0f};
constexpr atlantis::connection::OverlayColor kOverlayGreen{0.0f, 1.0f, 0.0f, 1.0f};

// An RGB pixel of a decoded PNG (RGBA).
[[nodiscard]] std::array<std::uint8_t, 3> pngPixel(const atlantis::image_regression::DecodedPng& png, std::uint32_t x,
                                                   std::uint32_t y) {
  const std::size_t i = (static_cast<std::size_t>(y) * png.pixels.width + x) * 4;
  return {png.pixels.rgba8[i], png.pixels.rgba8[i + 1], png.pixels.rgba8[i + 2]};
}
[[nodiscard]] bool isRed(const std::array<std::uint8_t, 3>& p) { return p[0] >= 250 && p[1] <= 5 && p[2] <= 5; }
[[nodiscard]] bool isGreen(const std::array<std::uint8_t, 3>& p) { return p[0] <= 5 && p[1] >= 250 && p[2] <= 5; }

}  // namespace

TEST_CASE("Runtime with a Viewport overlay: frames and plain captures are unchanged; a capture shows only its own",
          "[runtime][gpu][control][overlay]") {
  namespace fs = std::filesystem;
  const fs::path dir = fs::temp_directory_path() / "atlantis_overlay_tests" / std::to_string(std::random_device{}());
  fs::create_directories(dir);
  const auto bytes = [](const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  atlantis::runtime::RuntimeControlHost::Options options;
  options.recordDiagnostics = false;
  atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app), options);
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto sceneData = app.captureFrameData();
  REQUIRE(sceneData.isOk());
  REQUIRE(app.captureImage((dir / "before.png").string()).isOk());

  // The window draws the union; frame data and a capture without the requester's overlay do not change.
  const auto pose = app.activeCameraPose();
  REQUIRE(pose.has_value());
  const std::array<float, 3> centre = inFrontOf(pose->worldMatrix, 2.0f);
  app.enableViewportOverlay(viewportOverlayShaders());
  const atlantis::connection::ViewportOverlay own = pointOverlay(centre, kOverlayRed);
  REQUIRE(control.setViewportOverlay(own).isOk());
  for (int i = 0; i < 2; ++i) app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(app.captureFrameData().value() == sceneData.value());
  REQUIRE(app.captureImage((dir / "plain.png").string()).isOk());
  const bool unchanged = bytes(dir / "before.png") == bytes(dir / "plain.png");  // a bool: Catch must not print PNGs
  CHECK(unchanged);

  // With the requester's own overlay: it shows, where the frame's camera puts it.
  const auto shown = app.captureImage((dir / "own.png").string(), own);
  REQUIRE(shown.isOk());
  const atlantis::rhi::Extent2D extent{shown.value().width, shown.value().height};
  const float aspect = static_cast<float>(extent.width) / static_cast<float>(extent.height);
  const auto sceneCamera = atlantis::runtime::extractCameraMatrices(pose->worldMatrix, pose->camera.fovYRadians,
                                                                    pose->camera.nearZ, pose->camera.farZ, aspect);
  REQUIRE(sceneCamera.isOk());
  const auto at = pixelOf(sceneCamera.value(), centre, extent);
  const auto ownPng = atlantis::image_regression::decodePng(dir / "own.png");
  const auto plainPng = atlantis::image_regression::decodePng(dir / "plain.png");
  REQUIRE(ownPng.isOk());
  REQUIRE(plainPng.isOk());
  CHECK(isRed(pngPixel(ownPng.value(), at[0], at[1])));
  CHECK_FALSE(isRed(pngPixel(plainPng.value(), at[0], at[1])));

  // Under the control camera, the overlay is drawn from that camera.
  atlantis::connection::ViewportCamera moved{pose->worldMatrix, pose->camera.fovYRadians, pose->camera.nearZ,
                                             pose->camera.farZ};
  moved.worldMatrix[12] += 0.5f;
  moved.worldMatrix[13] += 0.25f;
  control.setViewportCamera(moved);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const std::array<float, 3> movedCentre = inFrontOf(moved.worldMatrix, 2.0f, 0.3f);
  REQUIRE(app.captureImage((dir / "moved.png").string(), pointOverlay(movedCentre, kOverlayGreen)).isOk());
  const auto movedCamera = atlantis::runtime::extractCameraMatrices(moved.worldMatrix, moved.fovYRadians, moved.nearZ,
                                                                    moved.farZ, aspect);
  REQUIRE(movedCamera.isOk());
  const auto movedAt = pixelOf(movedCamera.value(), movedCentre, extent);
  const auto movedPng = atlantis::image_regression::decodePng(dir / "moved.png");
  REQUIRE(movedPng.isOk());
  CHECK(isGreen(pngPixel(movedPng.value(), movedAt[0], movedAt[1])));

  // Cleared: the frame goes on as before.
  control.setViewportCamera(std::nullopt);
  REQUIRE(control.setViewportOverlay(std::nullopt).isOk());
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}

TEST_CASE("Runtime with a Viewport overlay under --editor: drawn into the Viewport target; a stale selection draws "
          "nothing",
          "[runtime][gpu][editor][overlay]") {
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  FakeOverlay editor;
  REQUIRE(app.attachOverlay(editor, overlayShaders()).isOk());
  app.enableViewportOverlay(viewportOverlayShaders());
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto baseline = RuntimeSmokeTestAccess::readViewport(app);
  const auto rgb = [](const auto& readback, std::uint32_t x, std::uint32_t y) {
    const bool bgra =
        readback.format == atlantis::rhi::Format::Bgra8Unorm || readback.format == atlantis::rhi::Format::Bgra8Srgb;
    const std::size_t i = (static_cast<std::size_t>(y) * readback.extent.width + x) * 4;
    return std::array<std::uint8_t, 3>{readback.pixels[i + (bgra ? 2 : 0)], readback.pixels[i + 1],
                                       readback.pixels[i + (bgra ? 0 : 2)]};
  };
  const auto outlinePixels = [&rgb](const auto& readback) {
    const auto& c = atlantis::renderer::kSelectionOutlineColor;
    const auto close = [](std::uint8_t v, float e) { return std::abs(static_cast<float>(v) - e * 255.0f) <= 3.0f; };
    std::size_t count = 0;
    for (std::uint32_t y = 0; y < readback.extent.height; ++y) {
      for (std::uint32_t x = 0; x < readback.extent.width; ++x) {
        const auto p = rgb(readback, x, y);
        if (close(p[0], c[0]) && close(p[1], c[1]) && close(p[2], c[2])) ++count;
      }
    }
    return count;
  };

  // An unknown entity selected: nothing drawn.
  atlantis::connection::ViewportOverlay unknown;
  unknown.selection = {atlantis::asset_system::parseEntityGuid("58005800-0000-4000-8000-0000000000ee").value()};
  app.setViewportOverlay(unknown);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK((RuntimeSmokeTestAccess::readViewport(app).pixels == baseline.pixels));

  // A point in front of the camera: in the Viewport target, where the frame's camera puts it.
  const auto pose = app.activeCameraPose();
  REQUIRE(pose.has_value());
  const std::array<float, 3> centre = inFrontOf(pose->worldMatrix, 2.0f);
  app.setViewportOverlay(pointOverlay(centre, kOverlayRed));
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto withPoint = RuntimeSmokeTestAccess::readViewport(app);
  const float aspect = static_cast<float>(withPoint.extent.width) / static_cast<float>(withPoint.extent.height);
  const auto camera = atlantis::runtime::extractCameraMatrices(pose->worldMatrix, pose->camera.fovYRadians,
                                                               pose->camera.nearZ, pose->camera.farZ, aspect);
  REQUIRE(camera.isOk());
  const auto at = pixelOf(camera.value(), centre, withPoint.extent);
  CHECK(isRed(rgb(withPoint, at[0], at[1])));
  CHECK_FALSE(isRed(rgb(baseline, at[0], at[1])));

  // A Renderable selected: its outline appears.
  atlantis::asset_system::EntityGuid selected;
  static_cast<void>(rayAtFirstRenderable(app, selected));
  atlantis::connection::ViewportOverlay selection;
  selection.selection = {selected};
  app.setViewportOverlay(selection);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(outlinePixels(RuntimeSmokeTestAccess::readViewport(app)) > outlinePixels(baseline) + 16);

  // Destroyed while selected: the selection draws nothing.
  {
    auto connection = app.openConnection();
    connection->submit(atlantis::world::access::DestroyEntity{selected});
    app.runFrame();
  }
  REQUIRE(app.shouldContinue());
  app.setViewportOverlay(std::nullopt);
  app.runFrame();
  const auto afterDestroy = RuntimeSmokeTestAccess::readViewport(app);
  app.setViewportOverlay(selection);
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK((RuntimeSmokeTestAccess::readViewport(app).pixels == afterDestroy.pixels));

  app.detachOverlay();
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
}

TEST_CASE("Runtime over loopback: two clients' overlays; each capture shows only its own; a disconnect removes its own",
          "[runtime][gpu][remote][overlay]") {
  namespace fs = std::filesystem;
  const fs::path dir = fs::temp_directory_path() / "atlantis_overlay_tests" / std::to_string(std::random_device{}());
  fs::create_directories(dir);
  BootstrapConfig config = buildSmokeConfig();
  auto appResult = createRuntimeApplication(config);
  REQUIRE(appResult.isOk());
  RuntimeApplication app = std::move(appResult.value());
  app.enableViewportOverlay(viewportOverlayShaders());
  atlantis::runtime::RuntimeControlHost::Options options;
  options.recordDiagnostics = false;
  atlantis::runtime::RuntimeControlHost control(atlantis::runtime::RuntimeControlHost::forApplication(app), options);
  auto listening = atlantis::remote::RemoteServer::listen(
      0, atlantis::remote::generateToken(), app.sceneGuid(), [&app] { return app.openConnection(); }, &control);
  REQUIRE(listening.isOk());
  std::unique_ptr<atlantis::remote::RemoteServer> server = std::move(listening.value());
  atlantis::remote::RemoteOptions remoteOptions;
  remoteOptions.whileWaiting = [&] {
    control.beforeFrame();
    app.runFrame();
    control.afterFrame();
    server->poll();
  };
  auto a = atlantis::remote::connectRemote(server->session(), remoteOptions);
  auto b = atlantis::remote::connectRemote(server->session(), remoteOptions);
  REQUIRE(a.isOk());
  REQUIRE(b.isOk());
  app.runFrame();
  REQUIRE(app.shouldContinue());

  const auto pose = app.activeCameraPose();
  REQUIRE(pose.has_value());
  const std::array<float, 3> aAt = inFrontOf(pose->worldMatrix, 2.0f, -0.3f);
  const std::array<float, 3> bAt = inFrontOf(pose->worldMatrix, 2.0f, 0.3f);
  REQUIRE(a.value()->control().setViewportOverlay(pointOverlay(aAt, kOverlayRed)).isOk());
  REQUIRE(b.value()->control().setViewportOverlay(pointOverlay(bAt, kOverlayGreen)).isOk());
  REQUIRE(control.viewportOverlay().has_value());
  CHECK(control.viewportOverlay()->groups.size() == 2);  // the union of both

  const auto capture = [&](atlantis::remote::RemoteSession& session, const char* name, bool withOverlay) {
    atlantis::connection::StepRequest request{1, (dir / name).string()};
    request.withOverlay = withOverlay;
    std::optional<atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>> report;
    session.control().step(
        request, [&](atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError> r) {
          report = std::move(r);
        });
    REQUIRE(report.has_value());
    REQUIRE(report->isOk());
    REQUIRE(report->value().image.has_value());
    auto png = atlantis::image_regression::decodePng(dir / name);
    REQUIRE(png.isOk());
    return std::move(png.value());
  };
  const auto aOwn = capture(*a.value(), "a.png", true);
  const auto bOwn = capture(*b.value(), "b.png", true);
  const auto neither = capture(*a.value(), "none.png", false);
  const atlantis::rhi::Extent2D extent{aOwn.pixels.width, aOwn.pixels.height};
  const float aspect = static_cast<float>(extent.width) / static_cast<float>(extent.height);
  const auto camera = atlantis::runtime::extractCameraMatrices(pose->worldMatrix, pose->camera.fovYRadians,
                                                               pose->camera.nearZ, pose->camera.farZ, aspect);
  REQUIRE(camera.isOk());
  const auto aPixel = pixelOf(camera.value(), aAt, extent);
  const auto bPixel = pixelOf(camera.value(), bAt, extent);
  CHECK(isRed(pngPixel(aOwn, aPixel[0], aPixel[1])));
  CHECK_FALSE(isGreen(pngPixel(aOwn, bPixel[0], bPixel[1])));  // never another client's
  CHECK(isGreen(pngPixel(bOwn, bPixel[0], bPixel[1])));
  CHECK_FALSE(isRed(pngPixel(bOwn, aPixel[0], aPixel[1])));
  CHECK_FALSE(isRed(pngPixel(neither, aPixel[0], aPixel[1])));  // without withOverlay: neither
  CHECK_FALSE(isGreen(pngPixel(neither, bPixel[0], bPixel[1])));

  // B goes: only its own overlay goes with it.
  b.value().reset();
  for (int i = 0; i < 20 && control.viewportOverlay().has_value() && control.viewportOverlay()->groups.size() != 1;
       ++i) {
    app.runFrame();
    server->poll();
  }
  REQUIRE(control.viewportOverlay().has_value());
  CHECK(control.viewportOverlay()->groups.size() == 1);
  CHECK(control.viewportOverlay()->groups[0].points[0].color == kOverlayRed);

  a.value().reset();
  server.reset();
  REQUIRE(app.shutdown() == RuntimeExitReason::Success);
  std::error_code ec;
  fs::remove_all(dir, ec);
}
