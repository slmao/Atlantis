#pragma once

#include <atlantis/asset_system/asset_catalog.h>

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/environment_types.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/asset_system/texture_types.h>
#include <atlantis/connection/authoring_connection.h>
#include <atlantis/connection/asset_connection.h>
#include <atlantis/connection/in_process_endpoint.h>
#include <atlantis/connection/runtime_connection.h>
#include <atlantis/connection/runtime_control.h>
#include <atlantis/renderer/bloom.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/result.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/presentation.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>
#include <atlantis/runtime/animation_host.h>
#include <atlantis/runtime/async_asset_loader.h>
#include <atlantis/runtime/audio_host.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/decal_host.h>
#include <atlantis/runtime/vfx_host.h>
#include <atlantis/runtime/hud_host.h>
#include <atlantis/runtime/light_host.h>
#include <atlantis/runtime/lod_host.h>
#include <atlantis/runtime/ui_render_host.h>
#include <atlantis/runtime/water_host.h>
#include <atlantis/runtime/terrain_blend_host.h>
#include <atlantis/runtime/foliage_field_host.h>
#include <atlantis/runtime/wind_host.h>
#include <atlantis/runtime/environment_realization.h>
#include <atlantis/runtime/exit_reason.h>
#include <atlantis/runtime/frame_overlay.h>
#include <atlantis/runtime/init_error.h>
#include <atlantis/runtime/lifecycle_state.h>
#include <atlantis/runtime/platform_session.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/runtime/scene_load.h>
#include <atlantis/world/access/runtime_world_access.h>
#include <atlantis/world/ecs/entity_id.h>
#include <atlantis/world/scene_instantiation.h>
#include <atlantis/world/transform.h>

#include <array>
#include <map>
#include <filesystem>
#include <cstdint>
#include <memory>
#include <optional>
#include <string>
#include <utility>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace atlantis::asset_system {
class StaticMeshAssetData;
}

namespace atlantis::runtime {

namespace detail {
class AsyncDiffuseGiScroller;
}

namespace detail {
struct MaterialDiagnosticBasis;
struct MeshPreviewResources;
struct RenderLookResources;
struct CaptureVariant;
struct PickInstance;

// Frame-thread only. Match the identity selected for drawing, even when
// the current request changed before the presentation result is consumed.
struct PlaytestFrame {
  std::uint64_t owner;
  std::uint64_t intent;
  std::uint64_t generation;
  bool game;
  friend bool operator==(const PlaytestFrame&, const PlaytestFrame&) = default;
};

class PlaytestPresentation {
 public:
  void await(PlaytestFrame frame) { pending_ = frame; }
  void invalidate() { pending_.reset(); }
  [[nodiscard]] std::optional<PlaytestFrame> pending() const noexcept { return pending_; }
  [[nodiscard]] std::optional<std::uint64_t> record(PlaytestFrame drawn, rhi::PresentOutcome outcome) noexcept;

 private:
  std::optional<PlaytestFrame> pending_;
  std::uint64_t marker_ = 0;
};
using PreviewCompletion = atlantis::Result<std::monostate, rhi::SubmitError> (*)(rhi::Device&);
}

// Error taxonomy for RuntimeApplication::switchToCatalogScene (Spec 0215 R1).
enum class SceneSwitchError : std::uint8_t {
  NotFound = 0,
  Busy,
  PreparationFailed,
  DeviceFailed,
};

[[nodiscard]] const char* toString(SceneSwitchError error) noexcept;

// Error taxonomy for RuntimeApplication entity lifecycle operations (Spec 0219 R1).
enum class EntityLifecycleError : std::uint8_t {
  InvalidArgument = 0,
  NotFound,
  Refused,
  RuntimeError,
};

[[nodiscard]] const char* toString(EntityLifecycleError error) noexcept;

// Batched FIFO native lifecycle command payload for O(N) owner execution (Spec 0227 R2).
enum class LifecycleBatchOpKind : std::uint8_t {
  Spawn = 0,
  Destroy = 1,
  SetActive = 2,
  CheckExists = 3,
};

struct LifecycleBatchOp {
  LifecycleBatchOpKind kind = LifecycleBatchOpKind::Spawn;
  atlantis::asset_system::EntityGuid entity{};
  std::uint64_t expectedGeneration = 0;
  atlantis::world::Transform transform{};
  std::optional<atlantis::asset_system::AssetGuid> meshGuid;
  std::optional<atlantis::asset_system::AssetGuid> materialGuid;
  bool active = true;
};

// Batched entity binding & parent hierarchy snapshot for O(1) Live physics writeback (Spec 0364 R1 / C ABI v1.46).
struct EntityBindingStateBatchItem {
  std::uint32_t flags = 0u;  // bit0=exists, bit1=active, bit2=hasParent, bit3=hasParentWorldMatrix
  std::uint64_t generation = 0u;
  atlantis::asset_system::EntityGuid parentGuid{};
  std::array<float, 16> parentWorldColMajor{
      1.0f, 0.0f, 0.0f, 0.0f,
      0.0f, 1.0f, 0.0f, 0.0f,
      0.0f, 0.0f, 1.0f, 0.0f,
      0.0f, 0.0f, 0.0f, 1.0f,
  };
};

// Plan 0066 P4 (ADR-0132 D4; J11): where the Viewport overlay's three compiled
// shader pairs are -- each directory holds <name>.vert.spv and <name>.frag.spv
// (viewport_overlay, selection_mask, selection_outline). Only paths: the
// shaders are loaded at the first non-empty overlay.
struct ViewportOverlayShaderPaths {
  std::string primitivesDirectory;
  std::string maskDirectory;
  std::string outlineDirectory;
};

struct RenderableExtractionInput;  // scene_extraction.h

// Spec 0243 R2 / ADR 0284: plain-data per-frame render telemetry snapshot updated
// at the end of each presented frame (zero heap allocations on query).
struct RenderFrameStats {
  std::uint64_t frameIndex = 0;
  std::uint32_t viewportWidth = 0;
  std::uint32_t viewportHeight = 0;
  atlantis::rhi::PresentMode activePresentMode = atlantis::rhi::PresentMode::Fifo;
  std::uint32_t submittedDrawItems = 0;
  std::uint32_t mainPassDraws = 0;
  std::uint32_t mainPassCulled = 0;
  std::uint32_t shadowPassDraws = 0;
  std::uint32_t shadowPassCulled = 0;
  std::uint32_t uiBatchCount = 0;
  std::uint32_t hudCommandCount = 0;
  std::uint32_t activeDirectionalLights = 0;
  std::uint32_t activePointLights = 0;
  bool gpuTimingSupported = false;
  bool gpuTimingValid = false;
  float cpuFrameMs = 0.0f;
  float cpuRecordSubmitMs = 0.0f;
  float presentWaitMs = 0.0f;
  float gpuFrameMs = 0.0f;
};

// See Plan 0013 Section D4/D6/D7/D8. The composition object: owns
// Platform, Device, Presentation, Mesh, camera Buffer, depth Texture,
// and Material for their whole lifetime, and drives the fixed
// initialization -> windowed frame loop -> shutdown lifecycle. No
// abstract service interface, no DI container, no service locator --
// initializeSteps() calls the real, concrete Platform/RHI/Vulkan
// Backend/Renderer/Shader System/Asset System functions directly, by
// name, exactly as every existing composition root already does.
// Move-constructible, NOT move-assignable (move-assignment is explicitly
// deleted, not merely left implicit -- see the operator='s own comment
// below). Not internally thread-safe; caller-thread-only (ADR-0004).
class RuntimeApplication {
 public:
  RuntimeApplication() = default;
  ~RuntimeApplication();

  RuntimeApplication(const RuntimeApplication&) = delete;
  RuntimeApplication& operator=(const RuntimeApplication&) = delete;
  RuntimeApplication(RuntimeApplication&&) noexcept = default;
  // Move-assignment is deleted (PR #63 review round), not defaulted: a
  // member-wise move-assignment runs in member DECLARATION order, so
  // platformSession_ (declared first) would be assigned -- and its own
  // shutdown-on-active-target logic run -- before device_/presentation_/
  // the GPU resources below it are torn down, closing the window while
  // they are still live. See platform_session.h's own comment.
  RuntimeApplication& operator=(RuntimeApplication&&) = delete;

  // One frame iteration: processEvents(), then (if a Presentation exists
  // and nothing has failed or requested close) acquire/format-check/
  // extent-check/draw/submit/present. Callable only while
  // shouldContinue() -- an ATLANTIS_CHECK guards the precondition.
  void runFrame();

  // Applies pending World commands on the frame thread between frames when not held (Spec 0205).
  void applyPendingWorldCommands();

  // Requests orderly loop termination on the frame thread (Spec 0205).
  void requestClose() noexcept { closeRequested_ = true; }

  // Optional non-owning PlatformEvent observer invoked during runFrame()'s event pump (Spec 0205).
  using PlatformEventCallback = void (*)(const atlantis::platform::PlatformEvent&, void*);
  void setPlatformEventObserver(PlatformEventCallback callback, void* userData) noexcept {
    platformEventObserver_ = callback;
    platformEventUserData_ = userData;
  }

  [[nodiscard]] bool shouldContinue() const noexcept;

  // Spec 0091: explicit between-frame offscreen work. No scene or
  // presentation input. A fatal device failure stops subsequent frames.
  [[nodiscard]] bool meshPreviewAvailable() const noexcept;
  [[nodiscard]] connection::assets::MeshPreviewResult previewMesh(
      const BootstrapConfig& config, const asset_system::AssetGuid& guid, asset_system::StaticMeshAssetData mesh);
  [[nodiscard]] connection::assets::MeshMaterialPreviewResult previewMeshMaterial(
      const BootstrapConfig& config, const asset_system::AssetGuid& meshGuid, const asset_system::AssetGuid& materialGuid,
      const asset_system::StaticMeshAssetData& mesh, const asset_system::MaterialAssetData& material,
      const asset_system::TextureAssetData& texture, const asset_system::TextureAssetData* normal = nullptr,
      const asset_system::TextureAssetData* emissive = nullptr,
      const asset_system::TextureAssetData* packed = nullptr,
      const asset_system::TextureAssetData* occlusion = nullptr, bool studioIbl = false);

  // Spec 0059 / ADR-0117 D2: the extent the scene is rendered at -- the
  // swapchain's, or the Viewport's while an overlay is attached -- as last seen
  // by a frame that reached drawing; empty before the first such frame. Read-only.
  [[nodiscard]] std::optional<atlantis::rhi::Extent2D> presentationExtent() const noexcept {
    if (liveView_.lastSeenExtent.has_value()) return liveView_.lastSeenExtent;
    return headlessOffscreen_ ? std::optional(headlessExtent_) : std::nullopt;
  }

  // Spec 0064 / ADR-0126 D3: the window a frame's Presentation was created on
  // -- borrowed, Platform's (ADR-0011) -- once a frame has seen it; empty
  // before. atlantis_runtime publishes it in the session file in child-window
  // mode. Read-only.
  [[nodiscard]] const std::optional<atlantis::platform::NativeWindowHandle>& windowHandle() const noexcept {
    return windowHandle_;
  }

  // Idempotent: waitIdle() (only if hasEverRun()), then destroys every
  // GPU resource this object owns, in the fixed order (D8). Does NOT
  // touch platformSession_ -- that member's own destructor, guaranteed
  // to run only after every member below it, is the sole place
  // platform::shutdown() is ever called.
  RuntimeExitReason shutdown();

  // Spec 0054 R3 / ADR-0105 D2 (ruling Q7; Plan 0054 P8): opens a client
  // connection to this application's Runtime World -- the only way a client
  // reaches it (ADR-0033). The InProcess endpoint is created at the first call
  // (Spec 0054 Correction 2026-10-07, J1: the application is in its final
  // place by then) and owned here. Frame thread only, between frames;
  // requires a loaded scene. Every connection must be destroyed before this
  // application, and once the endpoint exists this application must not be
  // moved -- both are CHECKed.
  [[nodiscard]] std::unique_ptr<atlantis::connection::RuntimeConnection> openConnection();

  // Spec 0055 R3 (Plan 0055 P8; ADR-0106 D5, ruling Q2 C1): between frames,
  // the extraction output of the frame just run -- its lighting block, camera
  // matrices and draw-item count, recomputed from the baked world with the
  // functions runFrame() uses. Nothing changes the world between frames, so
  // this equals the frame's own. NotRendering until a frame has drawn.
  // Frame thread only.
  [[nodiscard]] atlantis::Result<atlantis::connection::FrameData, atlantis::connection::ControlError>
  captureFrameData();

  // Spec 0055 R3 / ADR-0106 D4 (ruling Q2, P-a; Plan 0055 P7): while held,
  // runFrame() does not apply pending commands -- it still pumps, collects
  // and presents, so the window stays responsive and the same world is shown.
  // Never held unless set: only RuntimeControlHost::beforeFrame() sets it, and
  // the host exists only when atlantis_runtime serves clients (`--listen`).
  // Frame thread only, between frames.
  void setCommandsHeld(bool held) noexcept { commandsHeld_ = held; }

  // Spec 0055 R3/R8 (Plan 0055 P8; ADR-0106 D5, ruling Q2 C2): between
  // frames, an image of the world as the last frame drew it -- rendered once
  // more offscreen at the presentation's extent and format, read back, and
  // written to `path` as PNG. Waits for the GPU to be idle. NotRendering
  // until a frame has drawn; CaptureFailed if the render, readback or write
  // fails. Frame thread only.
  //
  // Plan 0066 P4 (Spec 0066 R5; ADR-0132 D2, D4): `overlay` is the requesting
  // client's own Viewport overlay when its step asked for one
  // (StepRequest::captureOverlay); the image then shows it, and only it. None:
  // the image shows no overlay, whatever the window shows.
  [[nodiscard]] atlantis::Result<atlantis::connection::CapturedImage, atlantis::connection::ControlError>
  captureImage(const std::string& path,
               const std::optional<atlantis::connection::ViewportOverlay>& overlay = std::nullopt);

  // Spec 0243 R1/R2 / ADR 0284: configurable swapchain present mode, opt-in
  // frame GPU timer, and cached zero-alloc per-frame telemetry. Frame thread only.
  void setPreferredPresentMode(atlantis::rhi::PresentMode mode);
  [[nodiscard]] atlantis::rhi::PresentMode activePresentMode() const noexcept;
  void setFrameGpuTimingEnabled(bool enabled) noexcept;
  [[nodiscard]] RenderFrameStats lastRenderStats() const noexcept;
  // Frame thread, between frames. Borrows the active catalog and uses only capture-owned render targets.
  [[nodiscard]] connection::DirectionalShadowDiagnosticResult captureDirectionalShadowDiagnostic(
      const connection::DirectionalShadowDiagnosticRequest& request, asset_system::EntityGuid activeCamera,
      const BootstrapConfig& config);
  [[nodiscard]] connection::NormalRoughnessDiagnosticResult captureNormalRoughnessDiagnostic(
      const connection::NormalRoughnessDiagnosticRequest& request, const asset_system::AssetCatalog& catalog,
      const BootstrapConfig& config, const std::filesystem::path& shaderDirectory);
  [[nodiscard]] connection::MetallicEnvironmentDiagnosticResult captureMetallicEnvironmentDiagnostic(
      const connection::MetallicEnvironmentDiagnosticRequest& request, const asset_system::AssetCatalog& catalog,
      const BootstrapConfig& config, const std::filesystem::path& shaderDirectory);
  [[nodiscard]] connection::GlassBindingPickResult pickGlassMaterialBinding(
      const connection::GlassObservation& observation, const asset_system::AssetCatalog& catalog) const;
  [[nodiscard]] connection::GlassDiagnosticResult captureGlassDiagnostic(
      const connection::GlassDiagnosticRequest& request, const asset_system::AssetCatalog& catalog,
      const BootstrapConfig& config, const std::filesystem::path& shaderDirectory);
  [[nodiscard]] connection::MaterialDiagnosticResult captureMaterialDiagnostic(
      const connection::MaterialDiagnosticRequest& request, const asset_system::AssetCatalog& catalog,
      const BootstrapConfig& config, const std::filesystem::path& shaderDirectory);
  [[nodiscard]] connection::RenderLookCaptureResult captureRenderLook(
      const connection::RenderLookCaptureRequest& request,
      const std::array<asset_system::ValidatedSceneData, 2>& looks, const BootstrapConfig& config);

  // Plan 0062 P3 (Spec 0062 R3; ADR-0123 D1, D3): between frames, the scene's
  // active camera -- its world matrix and Camera component, as the frame reads
  // them (collectActiveCamera(), no draw-item walk) and before any overlay
  // camera is substituted. Empty without a scene or an active camera. Frame
  // thread only.
  [[nodiscard]] std::optional<ActiveCameraInput> activeCameraPose() const;
  [[nodiscard]] connection::PlaytestResult playtestView(const connection::PlaytestRequest&, std::uint64_t owner);
  void forgetPlaytestView(std::uint64_t owner);
  [[nodiscard]] atlantis::connection::ViewportNavigationResult viewportNavigation(
      std::span<const atlantis::asset_system::EntityGuid> targets) const;

  // Plan 0062 P3 (Spec 0062 R4, R6; ADR-0123 D2): the editor's pick services,
  // over the CPU geometry kept when BootstrapConfig::retainPickGeometry was
  // set (empty otherwise). pickRenderable(): the nearest entity with a
  // Renderable and a WorldMatrix that `ray` (world space, unit direction)
  // hits, at its current WorldMatrix, both triangle faces, alpha masks
  // ignored -- of the entities the frame draws: one the frame skips for a
  // degenerate world matrix (a LitTextured- or PbrDirectLit-bound entity
  // failing checkInvertibleNormalTransform(), ADR-0134 D2) is not pickable
  // (ADR-0123 D2, amended 2026-10-25 and 2026-10-26). renderableLocalBounds(): the local bounds of the entity's
  // Renderable mesh. Between frames, frame thread only.
  [[nodiscard]] connection::ViewportVisibilityResult viewportVisibility() const;
  [[nodiscard]] connection::ViewportVisibilityResult setViewportVisibility(
      connection::ViewportStamp stamp, std::optional<connection::ViewportPolicy> policy);
  [[nodiscard]] connection::ViewportPickResult pickViewport(connection::ViewportStamp stamp,
      connection::ViewportPickKind kind, std::span<const connection::Ray> rays) const;

  [[nodiscard]] std::optional<PickHit> pickRenderable(const PickRay& ray) const;
  [[nodiscard]] atlantis::connection::MaterialBindingPickResult pickMaterialBinding(
      const atlantis::connection::MaterialBindingPickRequest& request,
      const atlantis::asset_system::AssetCatalog* catalog) const;
  [[nodiscard]] atlantis::connection::AlignmentFacesResult pickAlignmentFaces(
      std::span<const atlantis::connection::Ray> rays) const;
  // Spec 0064 / ADR-0128 D2: whether the configuration kept pick geometry
  // (BootstrapConfig::retainPickGeometry) -- false means pickRenderable() can
  // answer nothing.
  [[nodiscard]] bool retainsPickGeometry() const noexcept { return pickGeometryRetained_; }
  [[nodiscard]] bool supportsViewportRectanglePick() const noexcept {
    return viewportVisibilityEnabled_ && pickGeometryRetained_;
  }
  [[nodiscard]] connection::ViewportRectangleResult pickViewportRectangle(
      const connection::ViewportRectangleRequest& request);

  // Spec 0064 / ADR-0128 D1: the RuntimeControl's camera -- drawn from the
  // next frame on when no attached overlay supplies one, with ADR-0123 D1's
  // rules (and captures follow it); none restores the active camera. Between
  // frames, frame thread only.
  void setControlViewportCamera(const std::optional<atlantis::connection::ViewportCamera>& camera);

  // Plan 0066 P4 (Spec 0066 R2, R3; ADR-0132 D4; J11): the Viewport overlay.
  // enableViewportOverlay() records where its shaders are -- atlantis_runtime
  // does so when it serves a RuntimeControl -- and loads nothing.
  // setViewportOverlay() takes the union of the clients' overlays (from
  // RuntimeControlHost), drawn from the next frame on, after the scene, into
  // the frame's scene target (the swapchain image, or the Viewport target
  // under --editor); none clears it. The shaders are loaded and the pipelines
  // built at the first frame with a non-empty overlay; a frame without one is
  // unchanged. The selection is resolved each frame through the bake's GUID
  // map: an unknown, destroyed or non-Renderable entity is skipped, silently.
  // Between frames, frame thread only.
  void enableViewportOverlay(ViewportOverlayShaderPaths paths);
  void setViewportOverlay(const std::optional<atlantis::connection::ViewportOverlay>& overlay);
  [[nodiscard]] std::optional<LocalBounds> renderableLocalBounds(const atlantis::asset_system::EntityGuid& entity) const;

  // The loaded scene's catalog GUID (Plan 0047 P17).
  [[nodiscard]] const atlantis::asset_system::AssetGuid& sceneGuid() const noexcept { return sceneGuid_; }

  // Plan 0065 P4 (Spec 0065 R8; ADR-0131 D3-D5): the scene sink. Stores
  // `scene` as the one pending reload -- a newer request replaces an older
  // one (Plan 0065 J5) -- which the next runFrame() that applies commands
  // performs at its swap point, right after them (while a pause holds
  // commands, the reload waits with them: Spec 0065 third Correction), all
  // or nothing: the new scene's assets resolved through the
  // catalog (reusing every one already loaded), baked, swapped in with a new
  // World access that every open connection is re-bound to, and everything
  // the new scene no longer references released. On any failure nothing is
  // swapped, the current World continues and a diagnostic is logged. False
  // (the request refused) only when no scene is loaded. Frame thread only,
  // between frames.
  bool requestSceneReload(atlantis::asset_system::ValidatedSceneData scene);
  // ADR-0144: authoring's tracked handoff; Ok names the displaced pending id.
  // Owns the scene, not the document. Frame thread only; no reentrant callback.
  [[nodiscard]] Result<std::optional<connection::authoring::ApplyId>, std::monostate> requestSceneReload(
      connection::authoring::ApplyId id, atlantis::asset_system::ValidatedSceneData scene);
  struct ReloadResult {
    connection::authoring::ApplyId first;
    Result<std::uint64_t, connection::authoring::ReloadError> second;
    std::optional<connection::authoring::SceneEnvironmentApplyDetail> environmentDetail{};
  };
  [[nodiscard]] bool blackSkyBackground() const noexcept { return blackSkyBackground_; }
  [[nodiscard]] connection::EffectiveSceneEnvironment sceneEnvironment() const noexcept;
  [[nodiscard]] bool hasLookLut(const asset_system::AssetGuid& asset) const;
  [[nodiscard]] bool hasSceneEnvironment(const asset_system::AssetGuid& asset) const;
  // Consumed by the executable host after each frame, before the next request batch.
  [[nodiscard]] std::optional<ReloadResult> takeSceneReloadResult();
  // Orderly composition-root stop, not a client cancellation operation. Refuses
  // later reloads and terminalizes any pending tracked request before teardown.
  void stopSceneReloads();
  // Incremented by every reload that swapped (ADR-0131 D5); 0 for the World
  // this application started with.
  [[nodiscard]] std::uint64_t sceneGeneration() const noexcept { return sceneGeneration_; }

  // Checks catalog membership and atomically switches/reloads a catalog scene between frames (Spec 0215 R1).
  [[nodiscard]] bool hasCatalogScene(const atlantis::asset_system::AssetGuid& targetSceneGuid) const;
  [[nodiscard]] atlantis::Result<std::uint64_t, SceneSwitchError> switchToCatalogScene(
      const atlantis::asset_system::AssetGuid& targetSceneGuid);

  // Runtime entity lifecycle, active state, parent lookup, and monotonic generation controls (Spec 0219 R1, Spec 0350 R4).
  [[nodiscard]] std::optional<std::uint64_t> entityGeneration(
      const atlantis::asset_system::EntityGuid& guid) const noexcept;
  [[nodiscard]] std::optional<bool> isEntityActive(const atlantis::asset_system::EntityGuid& guid) const noexcept;
  [[nodiscard]] std::optional<atlantis::asset_system::EntityGuid> entityParent(
      const atlantis::asset_system::EntityGuid& guid) const noexcept;
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> setEntityActive(
      const atlantis::asset_system::EntityGuid& guid, bool active, std::uint64_t expectedGeneration = 0);
  [[nodiscard]] atlantis::Result<std::uint64_t, EntityLifecycleError> spawnEntity(
      const atlantis::asset_system::EntityGuid& guid, const atlantis::world::Transform& transform,
      std::optional<atlantis::asset_system::AssetGuid> meshGuid = std::nullopt,
      std::optional<atlantis::asset_system::AssetGuid> materialGuid = std::nullopt, bool active = true);
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> destroyEntity(
      const atlantis::asset_system::EntityGuid& guid, std::uint64_t expectedGeneration = 0);
  // Owner-side direct bulk transform, state, and FIFO lifecycle batch paths (Spec 0227 R1-R3).
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> getEntityTransformsBatch(
      std::span<const atlantis::asset_system::EntityGuid> guids,
      std::span<atlantis::world::access::BulkTransformValue> outTransforms) const;
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> setEntityTransformsBatch(
      std::span<const atlantis::asset_system::EntityGuid> guids,
      std::span<const atlantis::world::access::BulkTransformValue> transforms);
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> getEntityStatesBatch(
      std::span<const atlantis::asset_system::EntityGuid> guids, std::span<std::uint8_t> outFlags,
      std::span<atlantis::world::access::BulkTransformValue> outTransforms) const;
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> getEntityBindingStatesBatch(
      std::span<const atlantis::asset_system::EntityGuid> guids,
      std::span<EntityBindingStateBatchItem> outStates) const;
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> executeLifecycleBatch(
      std::span<const LifecycleBatchOp> ops, std::span<std::uint8_t> outApplied);
  [[nodiscard]] std::size_t lastDrawItemCount() const noexcept { return lastDrawItemCount_; }

  // Skeletal skinning & scene-node animation controls (Spec 0211 R3 / Spec 0251 R5).
  [[nodiscard]] std::uint32_t animationClipCount(const atlantis::asset_system::EntityGuid& entityGuid) const noexcept;
  [[nodiscard]] std::optional<RuntimeAnimationClipInfo> animationClipInfo(
      const atlantis::asset_system::EntityGuid& entityGuid, std::uint32_t clipIndex) const;
  [[nodiscard]] bool playAnimation(const atlantis::asset_system::EntityGuid& entityGuid, std::string_view clipName,
                                   bool loop, float speed, float blendDurationSeconds);
  [[nodiscard]] bool playAnimationBatch(std::span<const PlayAnimationBatchItem> items);
  [[nodiscard]] bool submitAnimationPoses(std::span<const AnimationPoseCommand> commands);
  [[nodiscard]] std::optional<AnimationJointInfo> animationJointInfo(
      const atlantis::asset_system::EntityGuid& entityGuid, std::uint32_t jointIndex) const;
  [[nodiscard]] bool setAnimationBoneMask(std::uint32_t maskId, std::span<const float> jointWeights);
  [[nodiscard]] bool submitAnimationLayeredPoses(std::span<const AnimationLayeredPoseCommand> commands);
  [[nodiscard]] bool setAnimationSocket(const AnimationSocketDesc& desc);
  [[nodiscard]] bool removeAnimationSocket(const atlantis::asset_system::EntityGuid& entityGuid,
                                           std::string_view socketName) noexcept;
  [[nodiscard]] std::optional<AnimationSocketPose> animationSocketPose(
      const atlantis::asset_system::EntityGuid& entityGuid, std::string_view socketName);
  [[nodiscard]] bool attachEntityToAnimationSocket(const atlantis::asset_system::EntityGuid& hostEntityGuid,
                                                   std::string_view socketName,
                                                   const atlantis::asset_system::EntityGuid& attachedEntityGuid);
  [[nodiscard]] bool stopAnimation(const atlantis::asset_system::EntityGuid& entityGuid) noexcept;
  void stepAnimations(float deltaSeconds);
  [[nodiscard]] std::optional<RuntimeAnimationState> animationState(
      const atlantis::asset_system::EntityGuid& entityGuid) const noexcept;
  [[nodiscard]] AnimationHostStats animationStats() const noexcept;

  // Two-stage async asset loading, budgeted frame-thread commit, cancel & ref-counted release (Spec 0232 R2).
  [[nodiscard]] atlantis::Result<std::uint64_t, EntityLifecycleError> beginAsyncAssetLoad(
      const atlantis::asset_system::AssetGuid& assetGuid, AsyncAssetKind kind, bool cancelOnSceneSwitch);
  [[nodiscard]] std::uint32_t pumpAsyncAssetLoads(std::uint32_t maxCommits);
  [[nodiscard]] AsyncAssetLoadStatus asyncAssetLoadStatus(std::uint64_t requestId) const noexcept;
  [[nodiscard]] bool cancelAsyncAssetLoad(std::uint64_t requestId);
  [[nodiscard]] bool releaseAsyncAsset(std::uint64_t requestId);
  [[nodiscard]] bool isAssetResident(const atlantis::asset_system::AssetGuid& assetGuid,
                                     AsyncAssetKind kind) const noexcept;

  // 2D HUD overlay and Windows SFX/BGM audio controls (Spec 0213 R1-R2).
  void setHudCommands(std::vector<HudCommand> commands);
  // 8-slot batched 2D UI overlay & safe-area controls (Spec 0238 R4).
  [[nodiscard]] std::optional<std::uint32_t> registerUiTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                    std::span<const std::uint8_t> rgbaPixels,
                                                                    bool nearestFilter = false);
  [[nodiscard]] bool releaseUiTexture(std::uint32_t handle);
  [[nodiscard]] bool submitUiBatches(atlantis::rhi::Extent2D displayExtent,
                                     std::span<const atlantis::renderer::UiVertex> vertices,
                                     std::span<const std::uint32_t> indices,
                                     std::span<const UiSubmittedBatch> batches);
  [[nodiscard]] SafeAreaInsets safeAreaInsets() const noexcept;
  void setSafeAreaInsetsOverride(std::optional<SafeAreaInsets> insets) noexcept;
  // Projected ground & Deferred PBR decals (Spec 0274 / Spec 0352).
  [[nodiscard]] std::optional<std::uint32_t> registerDecalTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                       std::span<const std::uint8_t> rgbaPixels,
                                                                       bool nearestFilter = false,
                                                                       bool linearColorSpace = false);
  [[nodiscard]] bool releaseDecalTexture(std::uint32_t handle);
  [[nodiscard]] bool setProjectedDecals(std::span<const ProjectedDecalCommand> decals);
  void clearProjectedDecals() noexcept;
  [[nodiscard]] std::size_t projectedDecalCount() const noexcept;
  [[nodiscard]] bool setPbrDecals(std::span<const DeferredPbrDecalCommand> decals);
  void clearPbrDecals() noexcept;
  [[nodiscard]] std::size_t pbrDecalCount() const noexcept;
  // Water surfaces (Spec 0281 / 0321 / 0332).
  [[nodiscard]] std::optional<std::uint32_t> registerWaterTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                       std::span<const std::uint8_t> rgbaPixels,
                                                                       bool generateMips = true);
  [[nodiscard]] bool releaseWaterTexture(std::uint32_t handle);
  [[nodiscard]] bool setWaterSurfaces(std::span<const WaterSurfaceCommand> surfaces);
  void clearWaterSurfaces() noexcept;
  [[nodiscard]] std::size_t waterSurfaceCount() const noexcept;
  // Deferred mesh-to-terrain base blending (Spec 0336 R5 / ADR 0370).
  [[nodiscard]] bool setTerrainBaseBlend(const TerrainBaseBlendConfig& config,
                                         std::span<const std::uint8_t> heightMaskRgba8,
                                         std::span<const std::uint8_t> albedoSrgbRgba8);
  void clearTerrainBaseBlend() noexcept;
  [[nodiscard]] bool hasTerrainBaseBlend() const noexcept;
  // GPU-instanced procedural multi-blade foliage scatter (Spec 0341 R4 / ADR 0375).
  [[nodiscard]] bool setFoliageField(const FoliageFieldConfig& config,
                                     std::span<const std::uint8_t> heightMaskRgba8,
                                     std::span<const std::uint8_t> densityRgba8,
                                     std::span<const std::uint8_t> groundAlbedoSrgbRgba8);
  void clearFoliageField() noexcept;
  [[nodiscard]] bool hasFoliageField() const noexcept;
  // Renderer-native MeshLodGroup registry (Spec 0283 R3 / ADR 0320 D3).
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> registerMeshLodGroup(
      const MeshLodGroupRegistration& registration);
  [[nodiscard]] bool unregisterMeshLodGroup(const atlantis::asset_system::AssetGuid& baseMeshGuid);
  [[nodiscard]] bool setGlobalLodBias(float lodBias, std::int32_t forcedLod) noexcept;
  [[nodiscard]] RuntimeLodStats lodStats() const noexcept;
  // Hardware-instanced 3D VFX particle & ribbon host (Spec 0291 R3 / Spec 0292 R5 / Spec 0296 R1 / ADR 0327-0332).
  [[nodiscard]] std::optional<std::uint32_t> registerVfxProgramAvfx(std::span<const std::byte> avfxBytes);
  [[nodiscard]] std::optional<std::uint32_t> registerVfxProgramAsset(const atlantis::asset_system::AssetGuid& assetGuid);
  [[nodiscard]] bool reloadVfxProgramAvfx(std::uint32_t handle, std::span<const std::byte> avfxBytes);
  [[nodiscard]] bool releaseVfxProgram(std::uint32_t handle) noexcept;
  [[nodiscard]] std::optional<std::uint32_t> registerVfxTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                     std::span<const std::uint8_t> rgbaPixels,
                                                                     bool nearestFilter = false);
  [[nodiscard]] bool releaseVfxTexture(std::uint32_t handle);
  [[nodiscard]] bool attachVfxToEntity(std::uint64_t instanceHandle,
                                       const atlantis::asset_system::EntityGuid& entityGuid,
                                       std::array<float, 3> localOffset = {0.0f, 0.0f, 0.0f}, float scale = 1.0f,
                                       bool followRotation = true, bool autoDrainOnDestroy = true);
  [[nodiscard]] bool detachVfxFromEntity(std::uint64_t instanceHandle) noexcept;
  void clearVfxEntityAttachments() noexcept;
  void syncAttachedVfxInstances();
  [[nodiscard]] VfxHost& vfxHost() noexcept { return vfxHost_; }
  [[nodiscard]] const VfxHost& vfxHost() const noexcept { return vfxHost_; }
  // Dynamic local Point/Spot/Area lights & runtime atmosphere overrides (Spec 0298 R2; Spec 0342 R2-R3).
  [[nodiscard]] bool setDynamicLights(std::span<const DynamicLightCommand> lights);
  void clearDynamicLights() noexcept;
  [[nodiscard]] std::size_t dynamicLightCount() const noexcept;
  [[nodiscard]] bool setAreaLights(std::span<const AreaLightCommand> lights);
  void clearAreaLights() noexcept;
  [[nodiscard]] std::size_t areaLightCount() const noexcept;
  [[nodiscard]] bool setAtmosphereOverride(const std::optional<AtmosphereOverrideCommand>& overrideCmd) noexcept;
  void clearAtmosphereOverride() noexcept;
  [[nodiscard]] bool hasAtmosphereOverride() const noexcept;
  // Directional screen-space contact shadows in DeferredResolve (Spec 0315 / ADR 0349).
  [[nodiscard]] bool setContactShadows(const ContactShadowSettings& settings) noexcept;
  void clearContactShadows() noexcept;
  [[nodiscard]] const ContactShadowSettings& contactShadows() const noexcept;
  // Filmic tone mapping, color grading, and fog sun in-scattering (Spec 0342 / ADR 0376).
  [[nodiscard]] bool setColorGrading(const ColorGradingSettings& settings) noexcept;
  void clearColorGrading() noexcept;
  [[nodiscard]] const ColorGradingSettings& colorGrading() const noexcept;
  // Froxel volumetric fog & light beams coupled with WorldProbe GI and shadows (Spec 0349 / ADR 0383).
  [[nodiscard]] bool setVolumetricFog(const VolumetricFogSettings& settings) noexcept;
  void clearVolumetricFog() noexcept;
  [[nodiscard]] const VolumetricFogSettings& volumetricFog() const noexcept;
  // Procedural physical sky atmosphere & lockstep drifting cloud shadows (Spec 0356 / ADR 0390).
  [[nodiscard]] bool setSkyAtmosphere(const SkyAtmosphereSettings& settings) noexcept;
  void clearSkyAtmosphere() noexcept;
  [[nodiscard]] const SkyAtmosphereSettings& skyAtmosphere() const noexcept;
  // Zero-pass surface realism controls: PCSS shadows, foliage SSS, water rain ripples (Spec 0360 / ADR 0394).
  [[nodiscard]] bool setSurfaceRealism(const SurfaceRealismSettings& settings) noexcept;
  void clearSurfaceRealism() noexcept;
  [[nodiscard]] const SurfaceRealismSettings& surfaceRealism() const noexcept;
  // Live GI quality tier switching & query (Spec 0338 R3 / ADR 0372 D2).
  [[nodiscard]] bool setGiQualityTier(GiQualityTier tier);
  [[nodiscard]] std::optional<GiQualityTier> giQualityTier() const noexcept { return giQualityTier_; }
  // Live GI visual debug view & read-only telemetry snapshot (Spec 0358 R3 / ADR 0392 D1/D2).
  void setGiDebugView(GiDebugView view) noexcept;
  [[nodiscard]] GiDebugView giDebugView() const noexcept { return giDebugView_; }
  [[nodiscard]] LiveViewGiStats giStats() const noexcept;
  // Per-entity runtime linear emissive RGB override without mutating immutable Material (Spec 0340 R3 / ADR 0373 D3).
  [[nodiscard]] Result<std::monostate, EntityLifecycleError> setEntityEmissive(
      const asset_system::EntityGuid& guid, std::optional<std::array<float, 3>> linearRgb);
  [[nodiscard]] Result<std::optional<std::array<float, 3>>, EntityLifecycleError> entityEmissive(
      const asset_system::EntityGuid& guid) const;
  // Hardware-instanced vegetation wind sway (Spec 0298 R3 / ADR 0333 D3).
  [[nodiscard]] bool setGlobalWind(const GlobalWindState& state) noexcept;
  [[nodiscard]] GlobalWindState globalWind() const noexcept;
  [[nodiscard]] bool registerMeshWindProfile(const MeshWindProfile& profile);
  [[nodiscard]] bool unregisterMeshWindProfile(const atlantis::asset_system::AssetGuid& baseMeshGuid) noexcept;
  [[nodiscard]] std::size_t meshWindProfileCount() const noexcept;
  [[nodiscard]] std::optional<std::uint32_t> loadAudioWav(const std::string& utf8Path);
  [[nodiscard]] bool unloadAudioClip(std::uint32_t clipId);
  [[nodiscard]] bool playAudioSfx(std::uint32_t clipId, float volume, float pitch, float pan = 0.0f);
  [[nodiscard]] bool playAudioBgm(std::uint32_t clipId, bool loop, float volume);
  void stopAudioBgm();
  void setAudioPaused(bool paused);
  [[nodiscard]] bool setAudioBusVolume(AudioBus bus, float volume);
  [[nodiscard]] RuntimeAudioStatus audioStatus() const noexcept;

  // Spec 0056 R4 / ADR-0108 D3, D4 (Plan 0056 P6, P7): attaches a frame
  // overlay -- borrowed; detachOverlay() must run before it is destroyed.
  // Uploads its font atlas once and loads the overlay pass's shaders. While
  // attached, runFrame() differs in exactly four named places (P7): it hands
  // the overlay every Platform event, renders the scene at the overlay's
  // Viewport size into an offscreen target that the overlay pass samples, and
  // draws the overlay's UI into the swapchain image. Between frames, frame
  // thread only; only atlantis_runtime's `--editor` attaches one.
  [[nodiscard]] atlantis::Result<std::monostate, OverlayAttachError> attachOverlay(FrameOverlay& overlay,
                                                                                  const OverlayShaderPaths& shaders);
  // Waits for the GPU, releases the overlay's resources and detaches it; the
  // frame is the plain frame again. No-op without an overlay. shutdown()
  // detaches too.
  void detachOverlay();

 private:
  using RenderLookBloomPipelines = std::array<std::unique_ptr<rhi::Pipeline>, renderer::kBloomPipelineCount>;
  [[nodiscard]] std::optional<RenderLookBloomPipelines> createRenderLookBloomPipelines(const BootstrapConfig& config);
  [[nodiscard]] std::vector<detail::PickInstance> pickInstances(bool alignment, bool useVisibility = false) const;
  [[nodiscard]] connection::assets::MeshPreviewResult previewMeshWithCompletion(
      const BootstrapConfig& config, const asset_system::AssetGuid& guid, const asset_system::StaticMeshAssetData& mesh,
      detail::PreviewCompletion complete);
  [[nodiscard]] connection::assets::MeshMaterialPreviewResult previewMeshMaterialWithCompletion(
      const BootstrapConfig& config, const asset_system::AssetGuid& meshGuid, const asset_system::AssetGuid& materialGuid,
      const asset_system::StaticMeshAssetData& mesh, const asset_system::MaterialAssetData& material,
      const asset_system::TextureAssetData& texture, detail::PreviewCompletion complete,
      const asset_system::TextureAssetData* normal = nullptr, const asset_system::TextureAssetData* emissive = nullptr,
      const asset_system::TextureAssetData* packed = nullptr,
      const asset_system::TextureAssetData* occlusion = nullptr, bool studioIbl = false);

  // Plan 0056 P7: the helpers of runFrame()'s named overlay places, called
  // only while overlay_ is set. overlayViewportExtent() (place 2) also brings
  // the Viewport target and the overlay Pipeline to the Viewport's size and
  // the presentation's format -- safe there, after this frame's acquire has
  // drained the previous frame's GPU work; failing to create either is fatal
  // (an ATLANTIS_CHECK), as nothing could be drawn without them.
  [[nodiscard]] atlantis::rhi::Extent2D overlayViewportExtent();
  [[nodiscard]] atlantis::rhi::RenderTarget& overlayViewportTarget();
  void drawOverlayInto(atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target);
  void releaseOverlayResources();
  // Plan 0062 P4, place 5 (Spec 0064 / ADR-0128 D1): `active` with the
  // overlay's camera -- or, when no overlay supplies one, the control's --
  // in place of its world matrix and lens, when the frame can use it. Called
  // only while overlay_ or controlCamera_ is set, by runFrame() and the
  // capture path.
  [[nodiscard]] ActiveCameraInput viewportFrameCamera(const ActiveCameraInput& active, unsigned* source = nullptr);

  // Plan 0066 P4 (ADR-0132 D4, ADR-0133 D5): the helpers of runFrame()'s named
  // overlay place, also used by the capture path. viewportOverlayDrawList()
  // translates `overlay` into the Renderer's draw list -- nullopt when there
  // is nothing to draw, or the overlay cannot be drawn (not enabled, or its
  // shaders or pipelines failed: logged once) -- bringing the pipelines to
  // `format` first. drawViewportOverlayInto() then records it into `target`
  // after drawFrame(), continuing from drawFrame()'s reported end states and
  // ending `target` in `finalState`. Both run after this frame's acquire (or
  // the capture's waitIdle()) drained the GPU work that last used the
  // overlay's resources.
  [[nodiscard]] std::optional<atlantis::renderer::ViewportOverlayDrawList> viewportOverlayDrawList(
      const atlantis::connection::ViewportOverlay& overlay, atlantis::rhi::Format format, bool useVisibility = false);
  [[nodiscard]] atlantis::renderer::FrameEndStates drawViewportOverlayInto(
      atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
      atlantis::renderer::FrameEndStates sceneEnd, atlantis::rhi::ResourceState finalState,
      const CameraMatrices& camera, const atlantis::renderer::ViewportOverlayDrawList& list, rhi::Texture* capturedDepth = nullptr);
  [[nodiscard]] bool viewportOverlayPipelinesFor(atlantis::rhi::Format format);
  void releaseViewportOverlayResources();

  [[nodiscard]] std::optional<connection::RenderLookCaptureError> checkCaptureAdmission(
      connection::RenderLookExtent size, std::uint64_t generation, std::span<const std::string> paths) const;
  [[nodiscard]] std::optional<connection::RenderLookCaptureError> captureNormalFrames(
      rhi::Extent2D extent, const CameraMatrices& camera, std::span<detail::CaptureVariant> variants,
      std::span<std::vector<std::uint8_t>> pngs, const BootstrapConfig& config,
      std::unique_ptr<renderer::Material> substitutedMaterial = {}
#ifdef ATLANTIS_DEFERRED_FRAME
      , bool sceneScreenshot = false, const renderer::ViewportOverlayDrawList* screenshotOverlay = nullptr,
      std::string_view captureForwardReason = {}, std::uint64_t previousCapturePeak = 0,
      bool skipDeferredGi = false, bool skipPlanar = false
#endif
      );
  [[nodiscard]] connection::MaterialBindingPickResult pickMaterialBindingWithAlphaMode(
      const connection::MaterialBindingPickRequest& request, const asset_system::AssetCatalog* catalog,
      asset_system::MaterialAlphaMode mode) const;
  [[nodiscard]] Result<detail::MaterialDiagnosticBasis, connection::RenderLookCaptureError> resolveMaterialDiagnostic(
      const connection::MaterialDiagnosticTarget& target, const std::optional<connection::ViewportStamp>& viewport,
      const connection::ViewportCamera& camera, rhi::Extent2D extent, const asset_system::AssetCatalog& catalog,
      asset_system::MaterialAlphaMode mode = asset_system::MaterialAlphaMode::Opaque,
      bool locateDrawOrdinal = false) const;
  [[nodiscard]] std::optional<connection::RenderLookCaptureError> captureMaterialData(
      rhi::Extent2D extent, const CameraMatrices& camera, const renderer::DrawItem& item,
      std::unique_ptr<rhi::Pipeline> pipeline, const rhi::SampledTexture* texture,
      const std::array<float, 4>& parameters, rhi::Format format, std::vector<std::uint8_t>& png,
      std::optional<std::array<std::uint32_t, 2>> coveredPixel = {});

  // Plan 0055 P8: the DrawItems runFrame() draws, rebuilt between frames
  // (frame_capture.cpp).
  [[nodiscard]] std::vector<atlantis::renderer::DrawItem> assembleCaptureDrawItems(
      const std::vector<RenderableExtractionInput>& renderables,
      std::optional<std::size_t>* trackedOrdinal = nullptr) const;

  friend atlantis::Result<RuntimeApplication, RuntimeInitError> createRuntimeApplication(const BootstrapConfig&);
  // Plan 0014 Section D-Step 6: the one narrowly-scoped friend needed for
  // the GPU smoke test's own V17 assertion (exactly 5 DrawItems reach
  // Renderer::drawFrame()) -- no other public/private API surface is
  // added for this; the capability (read how many renderable entities
  // the fixed validation scene currently has) has no design content of
  // its own, matching the same class of test-only accessor Plan 0014's
  // own V4 (World's generation-retirement test) already establishes.
  friend struct RuntimeSmokeTestAccess;
  friend struct SceneReloadTestAccess;  // Plan 0065 M4

  // Move-constructs platformSession_ directly from an already-active
  // session (createRuntimeApplication()'s own Step 1). Deliberately not
  // wired in via assignment after default construction -- PlatformSession's
  // move-assignment operator is deleted (see platform_session.h), so this
  // constructor is the only way an active session ever enters a
  // RuntimeApplication.
  explicit RuntimeApplication(PlatformSession&& session) noexcept;

  [[nodiscard]] const rhi::SampledTexture* resolveLookLutTexture(const world::Camera& camera);
  [[nodiscard]] std::optional<renderer::LookLutOutput> prepareLookLutOutput(
      rhi::Format format, const world::Camera& camera);
  [[nodiscard]] std::unique_ptr<rhi::SampledTexture> uploadLookLut(asset_system::AssetId id);
  [[nodiscard]] bool isPlanarReceiver(const RenderableExtractionInput& input) const;
  [[nodiscard]] static renderer::ViewCameraState toRendererCameraState(
      const CameraMatrices& camera, const Mat4& worldMatrix, const CameraWorldPositionData& position) noexcept;
  [[nodiscard]] static renderer::ViewEffectsSettings toRendererEffects(
      const world::Camera& camera, const rhi::SampledTexture* lookLutTexture, bool blackSkyBackground,
      DiffuseGiMode diffuseGiMode = DiffuseGiMode::Legacy,
      SpecularGiMode specularGiMode = SpecularGiMode::Off,
      const renderer::ViewContactShadowSettings& contactShadows = {},
      GiQualityTier giQualityTier = GiQualityTier::High) noexcept;
  [[nodiscard]] static renderer::PlanarSurface toRendererPlanarSurface(const PlanarSurface& surface) noexcept;
  [[nodiscard]] static std::optional<renderer::ViewLocalShadowLight> toRendererLocalShadowLight(
      const FrameLightingData& lighting) noexcept;
  [[nodiscard]] static renderer::PlanarReflectionInput writePlanarReflection(
      renderer::PlanarResources& resources, const renderer::PlanarView& view, rhi::Buffer& mainCamera);
  atlantis::Result<std::monostate, RuntimeInitError> initializeSteps(const BootstrapConfig& config);

  // Declared in EXACTLY this order because C++ destroys non-static data
  // members in the REVERSE of their declaration order. platformSession_
  // is declared FIRST specifically so it is destroyed LAST, structurally
  // guaranteeing the OS window outlives every GPU resource below it
  // (Plan 0013 Section D4a). The remaining order (Material, Texture,
  // Buffer, Mesh, Presentation, Device) IS Spec 0013's/ADR-0046's fixed
  // Shutdown sequence, obtained the same way -- for free, from ordinary
  // member destruction.
  PlatformSession platformSession_;
  std::unique_ptr<atlantis::rhi::Device> device_;
  // Normally empty; a preview with unconfirmed GPU completion keeps its
  // resources through the terminal shutdown drain, before Device teardown.
  std::shared_ptr<detail::MeshPreviewResources> incompleteMeshPreview_;
  std::shared_ptr<detail::RenderLookResources> incompleteRenderLook_;
  struct EnvironmentUpload {
    EnvironmentLightingCandidate candidate;
    std::unique_ptr<rhi::OffscreenTarget> target;
    std::unique_ptr<rhi::RenderTarget> attachment;
  };
  [[nodiscard]] Result<EnvironmentLightingResources, connection::authoring::ReloadError>
  uploadSceneEnvironment(const asset_system::EnvironmentAssetData& data);
  std::optional<EnvironmentUpload> incompleteEnvironmentUpload_;
  struct LookLutUpload {
    std::unique_ptr<rhi::SampledTexture> texture;
    std::unique_ptr<rhi::Buffer> staging;
    std::unique_ptr<rhi::OffscreenTarget> target;
    std::unique_ptr<rhi::RenderTarget> attachment;
  };
  std::optional<LookLutUpload> incompleteLookLutUpload_;
  std::unique_ptr<atlantis::rhi::Presentation> presentation_;  // lazy: constructed on first SurfaceCreated
  std::unique_ptr<atlantis::rhi::OffscreenTarget> headlessOffscreen_;  // Spec 0327 / ADR 0361 D4
  bool headlessMode_ = false;
  atlantis::rhi::Format headlessColorFormat_ = atlantis::rhi::Format::Rgba8Unorm;
  atlantis::rhi::Extent2D headlessExtent_{1280u, 720u};
  atlantis::rhi::PresentMode preferredPresentMode_ = atlantis::rhi::PresentMode::Fifo;
  RenderFrameStats lastRenderStats_{};
  // Plan 0025/M7: declared before borrowing Materials so reverse destruction
  // releases all Materials first, then environment resources, then Device.
  std::optional<EnvironmentLightingResources> environmentLightingResources_;
  // Plan 0015 Section D10: replaces the old std::optional<Mesh> mesh_ in
  // this exact declaration slot -- keyed by the AssetId every Renderable
  // references, populated only once, atomically, at the end of a
  // successful initializeSteps() (D10 step (g)). Occupying mesh_'s own
  // former slot preserves the existing, already-documented reverse-
  // destruction-order guarantee below without any new ordering rule:
  // every Mesh value the map owns still destructs after
  // Material/Texture/Buffer and before Presentation/Device.
  [[nodiscard]] const atlantis::renderer::Mesh& resolveMeshForEntity(
      atlantis::world::ecs::EntityId /*entity*/, atlantis::asset_system::AssetId meshAsset) const noexcept {
    return meshResourceMap_.at(meshAsset);
  }

  std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh> meshResourceMap_;
  AnimationHost animationHost_;
  HudHost hudHost_;
  UiRenderHost uiRenderHost_;
  DecalHost decalHost_;
  WaterHost waterHost_;
  TerrainBlendHost terrainBlendHost_;
  FoliageFieldHost foliageFieldHost_;
  LodHost lodHost_;
  struct VfxEntityAttachment {
    std::uint64_t instanceHandle = 0U;
    atlantis::asset_system::EntityGuid entityGuid{};
    std::array<float, 3> localOffset{0.0f, 0.0f, 0.0f};
    float scale = 1.0f;
    bool followRotation = true;
    bool autoDrainOnDestroy = true;
  };

  VfxHost vfxHost_;
  std::vector<VfxEntityAttachment> vfxEntityAttachments_;
  DynamicLightHost lightHost_;
  WindHost windHost_;
  AudioHost audioHost_;
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer_;

  // Plan 0018 Section P10 (Human Review Approval item 1): replaces the
  // former std::optional<Material> material_ in this exact slot. Every
  // GPU-realized resource is a std::unique_ptr<T> map VALUE, never a
  // value-typed entry -- a borrowed const T* into any of them has an
  // address fixed at first allocation, stable across map insertion,
  // rehash, or a whole-map move-assignment (the format-rebuild's own
  // atomic swap, P13). Two ownership layers, keyed differently on
  // purpose:
  //
  // Layer 1 -- format-independent, created exactly once, NEVER rebuilt
  // or moved by a format change (Spec 0018 D9 item 1). Keyed by TEXTURE
  // AssetId: two materials naming the same texture share one entry
  // (D10 dedup) -- SampledTextureCreateParams/SamplerCreateParams name
  // no colorFormat field, so nothing here is ever format-dependent.
  std::unordered_map<atlantis::asset_system::AssetId, std::unique_ptr<atlantis::rhi::SampledTexture>>
      sampledTextureResourceMap_;
  // Layer 1b -- also format-independent, created once per MATERIAL (not
  // shared across materials even when they share a texture, since
  // filter/addressMode are the Material DTO's own fields, Spec D2 -- no
  // per-value sampler-caching is attempted, matching Non-Goals' own "no
  // per-pipeline or per-material GPU-object caching/reuse across
  // distinct AssetIds," extended here to Sampler for the same reason).
  // Keyed by MATERIAL AssetId.
  std::unordered_map<atlantis::asset_system::AssetId, std::unique_ptr<atlantis::rhi::Sampler>> samplerResourceMap_;
  // Plan 0046 Milestone 1 (ADR-0096, Plan 0046 P3, ruling O2): the one 1x1
  // white emissive texture every PBR material without its own binds --
  // Runtime-held, created and uploaded once, on the first frame that
  // realizes materials (createDefaultEmissiveTexture()). Declared before
  // materialResourceMap_ so the Materials borrowing it are destroyed first.
  std::unique_ptr<atlantis::rhi::SampledTexture> defaultEmissiveTexture_;
  // Layer 2 -- Plan 0024 Milestone 6 (correction, ADR-0068 D-4, Human
  // Review direction 2026-09-01): NO LONGER format-dependent -- every
  // Pipeline here targets the fixed HdrFormat::Rgba16Float
  // unconditionally (material_realization.cpp), so this map only ever
  // grows (via realizePendingMaterials(), Phase 2), never rebuilt by a
  // format change. Keyed by MATERIAL AssetId. Borrows (raw, non-owning
  // pointers, Material's own existing contract) into Layer 1/1b's
  // already-stable addresses -- never into a value-typed map slot.
  std::unordered_map<atlantis::asset_system::AssetId, std::unique_ptr<atlantis::renderer::Material>>
      materialResourceMap_;
  // Plan 0024 Milestone 6 (correction, ADR-0068 D-4): created once at
  // startup (initializeSteps()), alongside cameraBuffer_ -- no longer
  // deferred to the first frame's format-change check, since its own
  // Pipeline is format-independent (same reasoning as
  // materialResourceMap_ immediately above) and needs nothing but the
  // already-available shader pair to construct.
  std::unique_ptr<atlantis::renderer::Material> fallbackMaterial_;
  asset_system::AssetId requestedLookLut_{};
  std::unique_ptr<rhi::SampledTexture> lookLutTexture_;
  // Spec 0196 / ADR 0237: SceneRenderPipeline & per-view rendering resources
  // declared AFTER device_/presentation_/meshes/materials so reverse
  // destruction retires liveView_ and captureAmbientOcclusion_ before
  // renderPipeline_ and before device_ and materials.
  std::optional<atlantis::renderer::SceneRenderPipeline> renderPipeline_;
  atlantis::renderer::SceneRenderView liveView_;
  atlantis::renderer::AmbientOcclusionResources captureAmbientOcclusion_;
#ifdef ATLANTIS_OPAQUE_PROBE
  bool probeDeferred_ = false;
  std::filesystem::path probeShaderDirectory_;
  std::array<std::unique_ptr<rhi::HdrColorTarget>, 3> probeRecords_;
  std::array<std::vector<std::uint32_t>, 8> probeWriterShaders_;
  bool loadOpaqueProbeWriters();
  std::array<std::unique_ptr<rhi::Pipeline>, 4> probeResolvers_;
  std::unique_ptr<rhi::Sampler> probeSampler_;
  bool prepareOpaqueProbe(rhi::Extent2D extent, std::span<const renderer::DrawItem> items, unsigned resolveKey);
#endif

  std::optional<RenderPath> renderPathRequest_;
  DiffuseGiMode diffuseGiMode_ = DiffuseGiMode::Legacy;
  SpecularGiMode specularGiMode_ = SpecularGiMode::Off;
  std::optional<GiQualityTier> giQualityTier_;
  GiDebugView giDebugView_ = GiDebugView::Off;
  LiveViewGiStats lastGiStats_{};
  [[nodiscard]] bool ensureDiffuseGiSurfaceCacheReady();
  std::uint64_t environmentRevision_ = 0;
  std::optional<atlantis::renderer::DiffuseGiLightingSnapshot> lastDiffuseGiLighting_;
  [[nodiscard]] atlantis::renderer::DiffuseGiLightingChange trackDiffuseGiLightingChange(
      const FrameLightingData& lighting, const LocalLightSpotData& spots, bool hasSky) noexcept;
  std::optional<atlantis::renderer::SceneSurfaceCacheUpload> diffuseGiSurfaceCache_;
  std::shared_ptr<const StaticVoxelSceneCache> diffuseGiVoxelCache_;
  std::shared_ptr<detail::AsyncDiffuseGiScroller> diffuseGiScroller_;
  std::array<float, 3> diffuseGiRequestedCenter_{0.0f, 0.0f, 0.0f};
  bool hasDiffuseGiRequestedCenter_ = false;
  std::uint64_t diffuseGiUploadRevision_ = 1;
  std::array<float, 3> diffuseGiFarRequestedCenter_{0.0f, 0.0f, 0.0f};
  bool hasDiffuseGiFarRequestedCenter_ = false;
  std::uint64_t diffuseGiFarUploadRevision_ = 1;
  std::array<float, 2> diffuseGiFarFieldRequestedCenterXZ_{0.0f, 0.0f};
  bool hasDiffuseGiFarFieldRequestedCenter_ = false;
  std::uint64_t diffuseGiFarFieldUploadRevision_ = 1;
  // Spec 0287 / ADR 0324 D2: dynamic GI mesh cache (isolated from pickGeometry_), texture albedo cache, and 0-alloc scratch.
  StaticVoxelMeshMap diffuseGiExtraMeshes_;
  std::unordered_map<asset_system::AssetId, std::array<float, 3>> diffuseGiTexColorCache_;
  std::vector<StaticVoxelInstance> diffuseGiSyncScratch_;
  std::vector<std::uint8_t> diffuseGiSeenScratch_;
  std::vector<AreaLightCommand> mergedAreaLightsScratch_;
  std::vector<atlantis::renderer::AreaLightGpu> areaLightGpuScratch_;
  void populateAreaLightGpuScratch() noexcept;
  [[nodiscard]] static renderer::FarFieldLightingInput makeFarFieldLighting(
      const FrameLightingData& lighting, const std::array<float, 36>* irradianceSh) noexcept;
  void pollCompletedDiffuseGiUpload();
  void syncDynamicDiffuseGi(std::span<const RenderableExtractionInput> renderables, bool waitForCompletion = false);
  void maybeScrollDiffuseGiVolume(const std::array<float, 16>& cameraWorldMatrix, bool waitForCompletion = false);
  std::optional<PlanarReceiver> planarReceiver_;
  bool sceneWantsBloom_ = false;
  friend struct detail::RenderLookResources;

  // Plan 0056 P6/P7 (ADR-0108 D3): the attached overlay (borrowed; written
  // only by attachOverlay()/detachOverlay()) and the resources its frame
  // places use -- all empty without one. The Viewport target is a sampled
  // OffscreenTarget in the presentation's format, at the overlay's Viewport
  // size, held acquired for its whole life; the Pipeline follows the
  // presentation's format like the output-transform one. Released by
  // detachOverlay() (and so by shutdown()) before the Device.
  FrameOverlay* overlay_ = nullptr;
  // Plan 0062 P4: an unusable overlay camera is logged once per run of them.
  bool overlayCameraRejectionLogged_ = false;
  // Spec 0064 / ADR-0128 D1: the RuntimeControl's camera, when one is set.
  std::optional<ViewportCameraOverride> controlCamera_;
  // Plan 0066 P4 (ADR-0132 D4; J11): the Viewport overlay -- the clients'
  // union, its shaders' paths, and its GPU resources, created at the first
  // non-empty overlay (the pipelines rebuilt for a new format, the mask for a
  // new extent). Released by shutdown() before the Device.
  std::optional<atlantis::connection::ViewportOverlay> viewportOverlay_;
  std::optional<ViewportOverlayShaderPaths> viewportOverlayShaders_;
  bool viewportOverlayFailed_ = false;  // a shader or pipeline failed: logged once, never drawn
  // The shadow pass's mesh layout (the scene meshes' stride, the position at
  // location 0), which the selection mask reads the meshes through.
  atlantis::rhi::VertexInputLayout meshPositionVertexLayout_;
  struct ViewportOverlaySpirv {
    std::vector<std::uint32_t> primitivesVertex;
    std::vector<std::uint32_t> primitivesFragment;
    std::vector<std::uint32_t> maskVertex;
    std::vector<std::uint32_t> maskFragment;
    std::vector<std::uint32_t> outlineVertex;
    std::vector<std::uint32_t> outlineFragment;
  };
  std::optional<ViewportOverlaySpirv> viewportOverlaySpirv_;
  std::unique_ptr<atlantis::rhi::Pipeline> viewportOverlayTestedPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> viewportOverlayOnTopPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> selectionMaskPipeline_;
  std::unique_ptr<atlantis::rhi::Pipeline> selectionOutlinePipeline_;
  std::optional<atlantis::rhi::Format> viewportOverlayPipelineFormat_;
  std::unique_ptr<atlantis::rhi::Buffer> viewportOverlayCameraBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> viewportOverlayVertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> viewportOverlayIndexBuffer_;
  std::unique_ptr<atlantis::rhi::Sampler> selectionMaskSampler_;
  std::unique_ptr<atlantis::rhi::OffscreenTarget> selectionMask_;
  std::unique_ptr<atlantis::rhi::RenderTarget> selectionMaskTarget_;  // the borrow of selectionMask_
  atlantis::rhi::Extent2D selectionMaskExtent_;
  std::vector<std::uint32_t> overlayVertexSpirv_;
  std::vector<std::uint32_t> overlayFragmentSpirv_;
  std::unique_ptr<atlantis::rhi::SampledTexture> overlayFontAtlas_;
  std::unique_ptr<atlantis::rhi::Sampler> overlayFontSampler_;
  std::unique_ptr<atlantis::rhi::Sampler> overlayViewportSampler_;
  std::unique_ptr<atlantis::rhi::Pipeline> overlayPipeline_;
  std::optional<atlantis::rhi::Format> overlayPipelineFormat_;
  std::unique_ptr<atlantis::rhi::Buffer> overlayVertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> overlayIndexBuffer_;
  std::unique_ptr<atlantis::rhi::OffscreenTarget> overlayViewport_;
  std::unique_ptr<atlantis::rhi::RenderTarget> overlayViewportTarget_;  // the borrow of overlayViewport_
  atlantis::rhi::Extent2D overlayViewportExtent_;
  std::optional<atlantis::rhi::Format> overlayViewportFormat_;

  // CPU-only, populated by Phase 1 (initializeSteps()), consumed/cleared
  // by Phase 2 (runFrame()) as each entry is realized -- no GPU handle,
  // value-typed is fine (nothing ever borrows a raw pointer into
  // these).
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData> materialDataMap_;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData> textureDataMap_;
  // Plan 0062 P5 (ADR-0123 D2): CPU pick geometry per mesh AssetId, published
  // with meshResourceMap_; empty unless BootstrapConfig::retainPickGeometry.
  std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry> pickGeometry_;
  bool pickGeometryRetained_ = false;  // Spec 0064 / ADR-0128 D2
  // CPU payload exists only until first-frame realization has submitted and
  // waitIdle() has succeeded. Empty also represents no configured environment.
  std::optional<atlantis::asset_system::EnvironmentAssetData> environmentData_;
  std::optional<SceneEnvironmentSource> startupEnvironment_;
  std::optional<SceneEnvironmentSource> activeEnvironment_;
  bool blackSkyBackground_ = false;
  std::shared_ptr<const asset_system::AssetCatalog> sceneEnvironmentCatalog_;

  // Spec 0051 / ADR-0102 (Plan 0051 P4): the loaded scene's bake output --
  // the Runtime World the frame reads, its EntityGuid -> EntityId map (the
  // EntityRef resolver's input, ADR-0097 D6) and its active camera. It owns
  // no GPU resource and has no ordering relationship to
  // Device/Presentation/Mesh (Plan 0014 Section D8), so it sits outside the
  // reverse-destruction-order GPU-resource block above. Plan 0052 P9: held
  // on the heap so its address survives RuntimeApplication's own move
  // (createRuntimeApplication() returns the application by value) --
  // worldAccess_ borrows it by address. Null until initializeSteps() reaches
  // step (g); never reset by shutdown().
  std::unique_ptr<atlantis::world::BakedScene> scene_;
  std::optional<atlantis::world::ecs::EntityId> localShadowLight_;
  // Spec 0052 / ADR-0103 (Plan 0052 P9): the Runtime World's operation
  // boundary over scene_ -- the only way a client reaches it (ADR-0033).
  // Declared after scene_ so it is destroyed first: it borrows scene_.
  // Emplaced with scene_; its pending commands apply at the start of every
  // runFrame() (J6).
  std::optional<atlantis::world::access::RuntimeWorldAccess> worldAccess_;
  // Spec 0054 / ADR-0105 D2 (Plan 0054 P8; Spec 0054 Correction 2026-10-07,
  // J1): the InProcess client endpoint over worldAccess_, declared after it
  // so it is destroyed first (it borrows it). Created by the first
  // openConnection(), never in initializeSteps(): this application is moved
  // after initializeSteps() (createRuntimeApplication() returns it by value),
  // which would leave an endpoint made there borrowing a moved-from
  // worldAccess_. The slot's move constructor CHECKs that it is empty, so
  // moving an application whose endpoint exists fails loudly instead.
  struct EndpointSlot {
    EndpointSlot() = default;
    EndpointSlot(EndpointSlot&& other) noexcept;
    EndpointSlot(const EndpointSlot&) = delete;
    EndpointSlot& operator=(const EndpointSlot&) = delete;
    EndpointSlot& operator=(EndpointSlot&&) = delete;
    ~EndpointSlot() = default;
    std::unique_ptr<atlantis::connection::InProcessEndpoint> endpoint;
  };
  EndpointSlot endpoint_;
  // Plan 0055 P7: runFrame()'s first statement skips applyPending() while
  // set, and its scene reload swap point waits with it (Plan 0065 P4).
  // Written by setCommandsHeld() only.
  bool commandsHeld_ = false;
  // Plan 0047 P17: the loaded scene's GUID, published with scene_.
  atlantis::asset_system::AssetGuid sceneGuid_;
  // Plan 0065 P4 (ADR-0131 D4, D5): the reload requested between frames,
  // performed by runFrame()'s swap point; the catalog a reload resolves
  // through (the configured one); and the World's generation.
  void performPendingSceneReload();
  [[nodiscard]] atlantis::Result<std::uint64_t, SceneSwitchError> performSceneSwap(
      atlantis::asset_system::ValidatedSceneData scene,
      std::optional<atlantis::asset_system::AssetGuid> newSceneGuid,
      std::optional<connection::authoring::ApplyId> applyId,
      bool clearHud);
  std::optional<atlantis::asset_system::ValidatedSceneData> pendingSceneReload_;
  std::optional<connection::authoring::ApplyId> pendingReloadId_;
  std::optional<ReloadResult> reloadResult_;
  bool reloadsStopped_ = false;
  std::string assetCatalogPath_;
  using VisibilityHandles = std::unordered_map<std::uint32_t, atlantis::world::ecs::EntityId>;
  struct ResolvedVisibility {
    connection::ViewportPolicy policy;
    VisibilityHandles hidden;
    VisibilityHandles locked;
    std::optional<VisibilityHandles> isolated;
  };
  bool viewportVisibilityEnabled_ = false;
  std::uint64_t visibilityRevision_ = 0;
  std::optional<connection::ViewportStamp> presentedVisibility_;
  struct PlaytestOwner {
    std::uint64_t highWater = 0;
    std::optional<connection::PlaytestStatus> terminal;
  };
  struct PlaytestLease {
    std::uint64_t owner;
    connection::PlaytestStatus status;
    connection::ViewportCamera pose;
  };
  bool hostedPlaytest_ = false;
  std::optional<PlaytestLease> playtest_;
  std::unordered_map<std::uint64_t, PlaytestOwner> playtestOwners_;
  detail::PlaytestPresentation playtestPresentation_;
  void invalidatePlaytest();
  void settlePlaytest(detail::PlaytestFrame, rhi::PresentOutcome);
  [[nodiscard]] std::optional<connection::ViewportCamera> playtestStart(
      std::optional<asset_system::EntityGuid> guid) const;
  std::optional<ResolvedVisibility> visibility_;
  [[nodiscard]] connection::ViewportStamp visibilityStamp() const noexcept;
  [[nodiscard]] std::optional<connection::ViewportVisibilityError> checkVisibilityStamp(connection::ViewportStamp stamp) const;
  [[nodiscard]] bool pickTransformUsable(std::optional<asset_system::AssetId> material,
                                        const std::array<float, 16>& world) const;
  [[nodiscard]] bool filteredViewportDraw() const noexcept;
  [[nodiscard]] bool viewportVisible(atlantis::world::ecs::EntityId entity) const;
  [[nodiscard]] bool viewportPickable(const asset_system::EntityGuid& guid) const;
  void clearViewportVisibility();

  std::uint64_t sceneGeneration_ = 0;
  struct EntityIdHash {
    [[nodiscard]] std::size_t operator()(const atlantis::world::ecs::EntityId& id) const noexcept {
      const std::uint64_t h = (static_cast<std::uint64_t>(id.index()) << 32u) ^ id.generation();
      return static_cast<std::size_t>(h ^ (h >> 33u));
    }
  };
  struct EntityGuidHash {
    [[nodiscard]] std::size_t operator()(const atlantis::asset_system::EntityGuid& guid) const noexcept {
      std::uint64_t h = 14695981039346656037ULL;
      for (const std::byte b : guid.bytes) h = (h ^ static_cast<std::uint8_t>(b)) * 1099511628211ULL;
      return static_cast<std::size_t>(h);
    }
  };
  struct EntityLifecycleRecord {
    atlantis::world::ecs::EntityId entityId{};
    std::uint64_t generation = 0;
    atlantis::asset_system::EntityGuid parentGuid{};
  };
  void seedEntityLifecycleState();
  [[nodiscard]] bool isEntityInactive(atlantis::world::ecs::EntityId entity) const noexcept;
  [[nodiscard]] bool isEntityGuidInactive(const atlantis::asset_system::EntityGuid& guid) const noexcept;
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> ensureCatalogMeshLoaded(
      const atlantis::asset_system::AssetGuid& meshGuid);
  [[nodiscard]] atlantis::Result<std::monostate, EntityLifecycleError> ensureCatalogMaterialLoaded(
      const atlantis::asset_system::AssetGuid& materialGuid);
  std::unordered_map<atlantis::asset_system::EntityGuid, EntityLifecycleRecord, EntityGuidHash> entityLifecycle_;
  std::unordered_set<atlantis::world::ecs::EntityId, EntityIdHash> inactiveEntities_;
  std::unordered_map<atlantis::world::ecs::EntityId, std::array<float, 3>, EntityIdHash> entityEmissiveOverrides_;
  std::vector<std::optional<atlantis::world::ecs::EntityId>> playAnimationBatchResolvedScratch_;
  std::uint64_t nextEntityGeneration_ = 1;
  std::size_t lastDrawItemCount_ = 0;
  std::optional<atlantis::world::ecs::EntityId> activeCameraEntity_;  // cached for logging only; scene_ is the source of truth
  RuntimeLifecycleTracker lifecycle_;
  RuntimeExitReason lastExitReason_ = RuntimeExitReason::Success;
  bool closeRequested_ = false;
  PlatformEventCallback platformEventObserver_ = nullptr;
  void* platformEventUserData_ = nullptr;
  struct AsyncAssetRequestRecord {
    AsyncAssetKind kind = AsyncAssetKind::Mesh;
    atlantis::asset_system::AssetGuid guid{};
    std::uint64_t sceneGeneration = 0;
    bool cancelOnSceneSwitch = true;
    AsyncAssetLoadStatus status = AsyncAssetLoadStatus::Pending;
    std::vector<atlantis::asset_system::AssetId> pinnedMeshes;
    std::vector<atlantis::asset_system::AssetId> pinnedMaterials;
    std::vector<atlantis::asset_system::AssetId> pinnedTextures;
  };
  [[nodiscard]] bool commitDecodedMesh(DecodedMeshPayload& payload, AsyncAssetRequestRecord& rec);
  void commitDecodedMaterial(DecodedMaterialPayload& payload, AsyncAssetRequestRecord& rec);
  void pinMaterialTextures(const atlantis::asset_system::MaterialAssetData& mat, AsyncAssetRequestRecord& rec);
  void releaseAsyncPinsAndEvictUnused(AsyncAssetRequestRecord& rec);
  void cancelSceneScopedAsyncLoadsOnSwap();
  std::unique_ptr<AsyncAssetLoader> asyncAssetLoader_;
  std::uint64_t nextAsyncRequestId_ = 1;
  std::unordered_map<std::uint64_t, AsyncAssetRequestRecord> asyncRequests_;
  std::unordered_map<atlantis::asset_system::AssetId, std::uint32_t> dynamicMeshPins_;
  std::unordered_map<atlantis::asset_system::AssetId, std::uint32_t> lodMeshPins_;
  std::unordered_map<atlantis::asset_system::AssetId, std::uint32_t> dynamicMaterialPins_;
  std::unordered_map<atlantis::asset_system::AssetId, std::uint32_t> dynamicTexturePins_;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::ValidatedSceneData> preloadedScenes_;

  std::optional<atlantis::rhi::Format> lastSeenFormat_;
  std::optional<atlantis::platform::NativeWindowHandle> windowHandle_;  // Spec 0064 / ADR-0126 D3
};

// Plan 0052 J2 (Spec 0052 Correction 2026-10-06): of the referenced
// material AssetIds, those the scene load actually loaded (keys of
// `loaded`), in referenced order. runFrame() realizes only these; an entity
// naming any other material is skipped by the DrawItem walk as unresolvable
// (Spec 0018 D4 case 3) instead of reaching realizePendingMaterials()'s
// fatal check. For every loaded scene this is the identity.
[[nodiscard]] std::vector<atlantis::asset_system::AssetId> loadedMaterialIdsOnly(
    const std::vector<atlantis::asset_system::AssetId>& referenced,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData>& loaded);

[[nodiscard]] atlantis::Result<RuntimeApplication, RuntimeInitError> createRuntimeApplication(
    const BootstrapConfig& config);

}  // namespace atlantis::runtime
