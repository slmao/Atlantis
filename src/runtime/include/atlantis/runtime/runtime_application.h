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
#include <atlantis/runtime/bootstrap_config.h>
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

#include <array>
#include <map>
#include <filesystem>
#include <cstdint>
#include <memory>
#include <optional>
#include <string>
#include <utility>
#include <unordered_map>
#include <vector>

namespace atlantis::asset_system {
class StaticMeshAssetData;
}

namespace atlantis::runtime {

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
  [[nodiscard]] std::optional<atlantis::rhi::Extent2D> presentationExtent() const noexcept { return lastSeenExtent_; }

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

  [[nodiscard]] std::optional<atlantis::renderer::ShadowGradeOutput> prepareShadowGradeOutput(
      atlantis::rhi::Format format, const atlantis::world::CameraShadowGrade& grade);
  [[nodiscard]] std::optional<renderer::LookLutOutput> prepareLookLutOutput(
      rhi::Format format, const world::Camera& camera);
  [[nodiscard]] std::unique_ptr<rhi::SampledTexture> uploadLookLut(asset_system::AssetId id);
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
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh> meshResourceMap_;
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer_;
  std::unique_ptr<atlantis::rhi::Texture> depthTexture_;  // lazy: first frame's extent-change check
  // Plan 0024 Milestone 6 (ADR-0068 D-1/D-3): the scene-referred linear
  // HDR intermediate the geometry pass now writes into instead of the
  // final colorTarget directly -- recreated in the SAME branch, at the
  // SAME trigger, as depthTexture_ immediately above (both are eager,
  // direct reassignments, safe for the same reason: this frame's own
  // Presentation::acquireNextTarget(), called earlier this same frame,
  // has already drained the previous frame's GPU work before that
  // branch ever runs). Declared immediately after depthTexture_,
  // preserving the existing reverse-destruction-order guarantee with
  // no new ordering rule.
  std::unique_ptr<atlantis::rhi::HdrColorTarget> hdrColorTarget_;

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

  // Plan 0026 Milestone 3 (ADR-0071 P5): the visible sky background's own
  // Pipeline -- a raw Pipeline, not a Material (no push constant, no
  // per-DrawItem mesh). Created once at startup, alongside
  // fallbackMaterial_ immediately above, only when BootstrapConfig names
  // an environment: it has no dependency on the negotiated final-target
  // Format (unlike outputTransformUnormPipeline_/...SrgbPipeline_ below)
  // and no dependency on extent, so it is never rebuilt on resize or
  // format change -- the exact same "created once, never rebuilt"
  // lifecycle fallbackMaterial_ itself now has (ADR-0068 D-4).
  std::unique_ptr<atlantis::rhi::Pipeline> skyPipeline_;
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

  struct AmbientOcclusionResources {
    rhi::Extent2D extent{};
    std::unique_ptr<rhi::ShadowMap> depth;
    std::unique_ptr<rhi::OffscreenTarget> halfImage;
    std::unique_ptr<rhi::OffscreenTarget> fullImage;
    std::unique_ptr<rhi::RenderTarget> halfTarget;
    std::unique_ptr<rhi::RenderTarget> fullTarget;
    std::array<std::unordered_map<const renderer::Material*, std::unique_ptr<rhi::Pipeline>>, 4> pipelines;
    std::uint64_t allocationBytes = 0;
    bool unavailable = false;

    void retire() {
      halfTarget.reset();
      fullTarget.reset();
      *this = {};
    }
  };

  std::optional<RenderPath> renderPathRequest_;
#ifdef ATLANTIS_DEFERRED_FRAME
  static constexpr std::uint64_t kDeferredPeakBudget = 144ULL * 1024 * 1024;
  static constexpr std::uint64_t kDeferredTemporalBudget = 34ULL * 1024 * 1024;
  static constexpr std::uint64_t kDeferredDofBudget = 17ULL * 1024 * 1024;
  static constexpr std::uint64_t kDeferredGiBudget = 22ULL * 1024 * 1024;
  static constexpr std::uint64_t kDeferredExtendedPeakBudget = 152ULL * 1024 * 1024;
  struct DeferredGiResources {
    std::unique_ptr<rhi::HdrColorTarget> trace;
    std::unique_ptr<rhi::HdrColorTarget> composition;
    std::unique_ptr<rhi::Pipeline> tracePipeline;
    std::unique_ptr<rhi::Pipeline> compositionPipeline;
    std::uint64_t bytes = 0;
    std::string_view refusal;
  };
  enum class DeferredAoDepth { None, Main, Filtered };
  struct DeferredAoDraws {
    std::vector<std::uint8_t> receivers;
    std::vector<std::uint32_t> depthCasters;
    DeferredAoDepth depthMode = DeferredAoDepth::None;
  };
  struct DeferredTargets {
    std::array<std::unique_ptr<rhi::HdrColorTarget>, 3> records;
    std::unique_ptr<rhi::Texture> depth;
    std::unique_ptr<rhi::HdrColorTarget> blend;
    std::unique_ptr<rhi::Pipeline> resolve;
    std::unique_ptr<rhi::Pipeline> copy;
    std::unique_ptr<rhi::Sampler> sampler;
    AmbientOcclusionResources ao;
    DeferredGiResources gi;
    std::uint64_t imageBytes = 0;
    std::uint64_t depthBytes = 0;
  };
  struct DeferredKey {
    rhi::Extent2D extent;
    std::uint64_t scene;
    bool blend;
    unsigned lighting;
    bool aoRequested;
    DeferredAoDepth aoDepth;
    bool temporal;
    bool dof;
    bool gi;
    std::string_view refusal;
    bool operator==(const DeferredKey&) const = default;
  };
  std::filesystem::path deferredShaderDirectory_;
  std::optional<DeferredKey> deferredKey_;
  DeferredTargets deferredLive_;
  DeferredAoDraws deferredAoDraws_;
  std::vector<renderer::Material*> deferredLiveMaterials_;
  std::uint64_t ordinaryDepthBytes_ = 0;
  std::uint64_t deferredLiveBytes_ = 0;
  std::uint64_t deferredFallbackDepthBytes_ = 0;
  bool deferredForwardReported_ = false;
  std::string_view liveAoDisposition_;
  std::string_view liveTemporalDisposition_;
  std::string_view liveDofDisposition_;
  std::string_view liveGiDisposition_;
  static bool supportsDeferredGi(std::span<const renderer::DrawItem> items);
  std::uint64_t prepareDeferredGi(DeferredGiResources& target, rhi::Extent2D extent,
                                  std::uint64_t room, bool ao, bool isolated);
  std::string_view deferredRefusal(const world::Camera& camera, rhi::Extent2D extent) const;
  std::string_view buildDeferredTargets(DeferredTargets& target, rhi::Extent2D extent, bool blend,
                                       unsigned lighting, std::uint64_t room, bool isolated, DeferredAoDepth ao);
  bool prepareDeferredLive(const world::Camera& camera, rhi::Extent2D extent,
      std::span<const renderer::DrawItem> items, unsigned lighting, bool materialsAdded,
      bool missingLocalShadow, const CameraMatrices& matrices);
  void classifyDeferredAo(DeferredAoDraws& draws, std::span<const renderer::DrawItem> items,
                          const CameraMatrices& camera, bool localShadow, rhi::Extent2D jitterExtent = {});
  static std::string_view describeAo(bool requested, const renderer::AmbientOcclusionInput* input);
  bool restoreDeferredMaterials();
  static void reportRenderPath(std::string_view view, rhi::Extent2D extent, RenderPath request,
                               bool deferred, std::string_view reason, std::uint64_t bytes);
#endif

  // Plan 0027 Milestone 8 (ADR-0072 D-1/P1/P4): the directional shadow
  // map's own fixed-resolution (1024x1024, P4) resources -- created once
  // at startup, unconditionally (shadow infrastructure has no
  // environment dependency, unlike skyPipeline_ immediately above), no
  // dependency on a real, negotiated Format or extent, so never rebuilt
  // on resize or format change (the same "created once, never rebuilt"
  // lifecycle fallbackMaterial_/skyPipeline_ already have). Milestone 8
  // only creates these; nothing yet writes shadowLightSpaceBuffer_'s own
  // per-frame contents or calls Renderer::drawFrame()'s new parameters
  // (Milestone 9).
  std::unique_ptr<atlantis::rhi::ShadowMap> shadowMap_;
  std::unique_ptr<atlantis::rhi::Sampler> shadowMapSampler_;
  std::unique_ptr<atlantis::rhi::Pipeline> shadowCastPipeline_;
  std::unique_ptr<atlantis::rhi::Buffer> shadowLightSpaceBuffer_;
  static constexpr std::uint64_t kPlanarContextBudget = 8ULL * 1024 * 1024;
  struct PlanarResources {
    std::unique_ptr<rhi::HdrColorTarget> color;
    std::unique_ptr<rhi::Texture> depth;
    std::unique_ptr<rhi::Sampler> sampler;
    std::unique_ptr<rhi::Buffer> reflectedCamera;
    std::unique_ptr<rhi::Buffer> receiverCamera;
    std::unique_ptr<rhi::Pipeline> receiverPipeline;
    std::unordered_map<const renderer::Material*, std::unique_ptr<rhi::Pipeline>> producerPipelines;
    std::vector<renderer::DrawItem> reflectedItems;
    const renderer::Material* receiverMaterial = nullptr;
    std::uint32_t binding = 0;
    std::uint64_t colorBytes = 0;
    std::uint64_t depthBytes = 0;
    std::uint64_t cameraBytes = 0;
    std::uint64_t receiverCameraBytes = 0;
    std::uint64_t preparationPeak = 0;
    rhi::Extent2D refusedExtent{};
    std::uint64_t refusedRoom = 0;
    std::string_view disposition;
    [[nodiscard]] std::uint64_t allocationBytes() const {
      return colorBytes + depthBytes + cameraBytes + receiverCameraBytes;
    }
  };
  PlanarResources planarResources_;
  std::optional<PlanarReceiver> planarReceiver_;
  std::string_view livePlanarDisposition_;
  static void reportPlanarPath(std::string_view view, bool deferred, bool active,
                               const PlanarResources& resources, std::uint64_t occupied);
  [[nodiscard]] bool isPlanarReceiver(const RenderableExtractionInput& input) const;
  [[nodiscard]] std::optional<PlanarView> preparePlanarReflection(PlanarResources& resources,
      std::span<const renderer::DrawItem> items, const CameraMatrices& camera,
      const CameraWorldPositionData& position, rhi::Extent2D extent, bool isolated, bool capture = false,
      std::optional<std::uint64_t> allocationRoom = {});
  [[nodiscard]] renderer::PlanarReflectionInput writePlanarReflection(
      PlanarResources& resources, const PlanarView& view, rhi::Buffer& mainCamera);
#ifdef ATLANTIS_DEFERRED_FRAME
  [[nodiscard]] static std::string deferredMaterialShader(const renderer::Material& material, bool pointReceiver);
#endif
  struct DiffuseGiMaterialVariant;
  [[nodiscard]] std::unique_ptr<rhi::Pipeline> makeSceneVariantPipeline(const renderer::Material& material,
      bool planarReceiver, bool isolated, std::uint32_t& binding, const DiffuseGiMaterialVariant* gi = nullptr
#ifdef ATLANTIS_DEFERRED_FRAME
      , bool deferred = false, bool pointReceiver = false, const std::vector<std::uint32_t>* preparedFragment = nullptr
#endif
      );
  struct DiffuseGiMaterialVariant {
    bool localShadow;
    bool ambientOcclusion;
    bool omitSpecular;
  };
  struct DiffuseGiResources {
    struct MaterialPipelines {
      std::array<std::unique_ptr<rhi::Pipeline>, 8> pipelines;
      unsigned used = 0;
    };
    rhi::Extent2D extent{};
    std::array<std::unique_ptr<rhi::HdrColorTarget>, 4> images;
    std::unordered_map<const renderer::Material*, MaterialPipelines> materialPipelines;
    bool unavailable = false;
    std::uint64_t imageBytes = 0;
    std::uint64_t depthBytes = 0;
    std::string_view refusal;
  };
  DiffuseGiResources diffuseGi_;
  std::vector<rhi::Pipeline*> diffuseGiDraws_;
  std::unique_ptr<rhi::Pipeline> diffuseGiTrace_;
  std::array<std::unique_ptr<rhi::Pipeline>, 2> diffuseGiComposition_;
  std::unique_ptr<rhi::Pipeline> diffuseGiSky_;
  [[nodiscard]] static renderer::ScreenSpaceDiffuseGiConstants diffuseGiConstants(
      const CameraMatrices& camera, rhi::Extent2D extent);
  [[nodiscard]] std::optional<renderer::ScreenSpaceDiffuseGiInput> prepareDiffuseGi(
      DiffuseGiResources& resources, std::vector<rhi::Pipeline*>& draws, std::unique_ptr<rhi::Texture>& depth,
      std::span<const renderer::DrawItem> items, const CameraMatrices& camera, rhi::Extent2D extent,
      const renderer::AmbientOcclusionInput* ao, bool localShadow, bool temporal, bool isolated,
      rhi::AllocationLimit* allocation = nullptr);
  struct TemporalResources {
    rhi::Extent2D extent{};
    std::array<std::unique_ptr<rhi::HdrColorTarget>, 2> history;
    std::unique_ptr<rhi::HdrColorTarget> composition;
    std::array<bool, 2> initialized{};
    Mat4 previousClip{};
    Mat4 previousView{};
    Mat4 previousWorld{};
    Mat4 previousProjection{};
    std::optional<world::ecs::EntityId> entity;
    std::uint64_t scene = 0;
    std::uint64_t content = 0;
    std::uint32_t next = 0;
    std::uint32_t sample = 0;
    unsigned source = 0;
    bool valid = false;
    bool unavailable = false;
    bool diffuseGi = false;
    std::string_view refusal;
    std::uint64_t historyBytes = 0;
    std::uint64_t compositionBytes = 0;
    std::uint64_t depthBytes = 0;
    std::string_view aoDisposition;
  };
  struct DepthOfFieldResources {
    rhi::Extent2D extent{};
    std::unique_ptr<rhi::HdrColorTarget> color;
    std::unique_ptr<rhi::HdrColorTarget> continuation;
    bool unavailable = false;
    std::string_view refusal;
    std::uint64_t colorBytes = 0;
    std::uint64_t continuationBytes = 0;
    std::uint64_t depthBytes = 0;
  };
  DepthOfFieldResources depthOfField_;
  std::unique_ptr<rhi::Pipeline> depthOfFieldGather_;
  [[nodiscard]] std::optional<renderer::DepthOfFieldInput> prepareDepthOfField(
      DepthOfFieldResources& resources, std::unique_ptr<rhi::Texture>& depth, rhi::Extent2D extent,
      const world::CameraDepthOfField& lens, const CameraMatrices& camera,
      std::span<const renderer::DrawItem> items, bool existingBlendTarget, bool retainPreparedTargets = false,
      rhi::AllocationLimit* allocation = nullptr);
  [[nodiscard]] std::unique_ptr<rhi::Pipeline> createFullscreenHdrPipeline(
      const std::filesystem::path& base, std::string_view name, std::uint32_t textureCount,
      std::uint32_t pushBytes, bool depthAttachment);
  TemporalResources temporal_;
  std::unique_ptr<rhi::Pipeline> temporalResolve_;
  std::unique_ptr<rhi::Pipeline> temporalComposite_;
  std::unique_ptr<rhi::Sampler> temporalLinear_;
  [[nodiscard]] bool prepareTemporalResources(TemporalResources& resources,
      std::unique_ptr<rhi::Texture>& depth, rhi::Extent2D extent, bool blend,
      rhi::AllocationLimit* allocation = nullptr);
  [[nodiscard]] renderer::TemporalAntialiasingInput temporalInput(TemporalResources& resources,
      const CameraMatrices& camera, const CameraWorldPositionData& position) const;
  AmbientOcclusionResources ambientOcclusion_;
  AmbientOcclusionResources captureAmbientOcclusion_;
  struct AmbientOcclusionDraws {
    std::vector<renderer::AmbientOcclusionReceiver> receivers;
    std::vector<std::uint32_t> depthCasters;
  };
  AmbientOcclusionDraws ambientOcclusionDraws_;
  std::unique_ptr<rhi::Pipeline> ambientOcclusionDepthPipeline_;
  std::array<std::unique_ptr<rhi::Pipeline>, 2> ambientOcclusionPipelines_;
  std::string_view prepareAmbientOcclusionTargets(AmbientOcclusionResources& resources, rhi::Extent2D extent,
                                                  bool filteredDepth, const std::uint64_t* room);
  renderer::AmbientOcclusionInput ambientOcclusionInput(AmbientOcclusionResources& resources,
      const CameraMatrices& camera, rhi::Extent2D extent, std::span<const renderer::AmbientOcclusionReceiver> receivers,
      std::span<const std::uint32_t> casters);
  [[nodiscard]] std::optional<renderer::AmbientOcclusionInput> prepareAmbientOcclusion(
      AmbientOcclusionResources& resources, AmbientOcclusionDraws& draws,
      std::span<const renderer::DrawItem> items, const CameraMatrices& camera, rhi::Extent2D extent,
      bool localShadow, bool isolated, const std::uint64_t* room = nullptr);
  std::filesystem::path localShadowShaderDirectory_;
  std::unique_ptr<rhi::ShadowMap> localShadowAtlas_;
  std::unique_ptr<rhi::Pipeline> localShadowCaster_;
  struct LocalShadowReceiver {
    std::unique_ptr<rhi::Pipeline> pipeline;
    std::uint32_t binding = 0;
  };
  using LocalShadowReceivers = std::unordered_map<const renderer::Material*, LocalShadowReceiver>;
  friend struct detail::RenderLookResources;
  LocalShadowReceivers localShadowReceivers_;
  bool localShadowUnavailable_ = false;
  bool localShadowFailureLogged_ = false;
  void logLocalShadowFallback();
  [[nodiscard]] bool prepareLocalShadowPipelines(std::span<renderer::DrawItem> items, const FrameLightingData& lighting,
      LocalShadowReceivers* isolatedReceivers = nullptr, bool isolatedCapture = false);
  [[nodiscard]] std::unique_ptr<rhi::ShadowMap> createLocalShadowAtlas(std::string_view name);
  [[nodiscard]] std::optional<renderer::LocalShadowInput> localShadowInput(
      const FrameLightingData& lighting, rhi::ShadowMap* atlas, std::span<const renderer::DrawItem> casters) const;

  // Plan 0044 P9 (Spec 0044, ADR-0092 Decision 3 and its Accepted
  // Correction 2026-09-25, ruling Q5): the twelve bloom Pipelines, one per
  // pass, indexed as renderer::BloomInput::pipelines and created once at
  // startup when the bloom shader paths are configured (no Format/extent
  // dependency: they target HdrFormat::Rgba16Float); all empty otherwise.
  // bloomTargets_ follows hdrColorTarget_'s extent, created and replaced in
  // the same resize branch, and only when the scene's active camera turns
  // bloom on (sceneWantsBloom_). runFrame() passes both to drawFrame() while
  // the active camera's strength is above 0.
  std::array<std::unique_ptr<atlantis::rhi::Pipeline>, atlantis::renderer::kBloomPipelineCount> bloomPipelines_;
  std::optional<atlantis::renderer::BloomTargets> bloomTargets_;
  bool sceneWantsBloom_ = false;

  // Plan 0024 Milestone 6 (ADR-0068 D-1/D-3/D-6): the output-transform
  // pass's own fixed, never-scene-content geometry -- created once at
  // startup, alongside cameraBuffer_'s own existing startup sequence,
  // never resized or recreated. fullscreenTriangleVertexBuffer_/
  // ...IndexBuffer_/outputTransformSampler_ are format-independent
  // (nothing about a fullscreen triangle or a Sampler bakes in a
  // colorFormat); outputTransformUnormPipeline_/...SrgbPipeline_ are
  // the ONE remaining format-dependent pair in this whole class (a
  // Pipeline bakes in colorFormat, D-4) -- first built on the first
  // real format-change event (runFrame(), not initializeSteps(), since
  // no real format is known before the first SurfaceCreated), and
  // rebuilt (one at a time, whichever isSrgbFormat() currently selects)
  // on every subsequent one.
  std::unique_ptr<atlantis::rhi::Buffer> fullscreenTriangleVertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> fullscreenTriangleIndexBuffer_;
  std::unique_ptr<atlantis::rhi::Sampler> outputTransformSampler_;
  std::unique_ptr<atlantis::rhi::Pipeline> outputTransformUnormPipeline_;
  // Created only on use and retained until device idle at shutdown, including across target format changes.
  std::map<atlantis::rhi::Format, std::unique_ptr<atlantis::rhi::Pipeline>> shadowGradePipelines_;
  std::string shadowGradeUnormFragmentSpirvPath_;
  std::string shadowGradeSrgbFragmentSpirvPath_;
  std::map<std::pair<rhi::Format, bool>, std::unique_ptr<rhi::Pipeline>> lookLutPipelines_;
  asset_system::AssetId requestedLookLut_{};
  std::unique_ptr<rhi::SampledTexture> lookLutTexture_;
  std::unique_ptr<atlantis::rhi::Pipeline> outputTransformSrgbPipeline_;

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

  atlantis::renderer::Renderer renderer_;  // stateless, default-constructed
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
  std::optional<atlantis::world::ecs::EntityId> activeCameraEntity_;  // cached for logging only; scene_ is the source of truth
  RuntimeLifecycleTracker lifecycle_;
  RuntimeExitReason lastExitReason_ = RuntimeExitReason::Success;
  bool closeRequested_ = false;
  std::optional<atlantis::rhi::Format> lastSeenFormat_;
  std::optional<atlantis::rhi::Extent2D> lastSeenExtent_;
  std::optional<atlantis::platform::NativeWindowHandle> windowHandle_;  // Spec 0064 / ADR-0126 D3
  atlantis::rhi::VertexInputLayout vertexInputLayout_;  // resolved once at init, reused for every Material rebuild
  std::vector<std::uint32_t> vertexSpirv_;               // retained for every Material rebuild
  std::vector<std::uint32_t> fragmentSpirv_;
  // Plan 0018 Section P10/P12: the second, MaterialKind::UnlitTextured
  // built-in shader pair's own resolved layout/SPIR-V -- mirrors
  // vertexInputLayout_/vertexSpirv_/fragmentSpirv_'s own role exactly,
  // resolved once at init (initializeSteps()), reused for every
  // realization (P12) and rebuild (P13) of a textured Material.
  atlantis::rhi::VertexInputLayout unlitTexturedVertexInputLayout_;
  std::vector<std::uint32_t> unlitTexturedVertexSpirv_;
  std::vector<std::uint32_t> unlitTexturedFragmentSpirv_;
  // Plan 0019 Section P6/P11: the third, MaterialKind::LitTextured
  // built-in shader pair's own resolved layout/SPIR-V -- mirrors
  // unlitTexturedVertexInputLayout_/unlitTexturedVertexSpirv_/
  // unlitTexturedFragmentSpirv_'s own role exactly.
  atlantis::rhi::VertexInputLayout litTexturedVertexInputLayout_;
  std::vector<std::uint32_t> litTexturedVertexSpirv_;
  std::vector<std::uint32_t> litTexturedFragmentSpirv_;
  // Plan 0023 Milestone 5: the fourth, MaterialKind::PbrDirectLit
  // built-in shader pair's own resolved layout/SPIR-V -- mirrors
  // litTexturedVertexInputLayout_/litTexturedVertexSpirv_/
  // litTexturedFragmentSpirv_'s own role exactly.
  atlantis::rhi::VertexInputLayout pbrDirectLitVertexInputLayout_;
  std::vector<std::uint32_t> pbrDirectLitVertexSpirv_;
  std::vector<std::uint32_t> pbrDirectLitFragmentSpirv_;
  atlantis::rhi::VertexInputLayout pbrIblVertexInputLayout_;
  std::vector<std::uint32_t> pbrIblVertexSpirv_;
  std::vector<std::uint32_t> pbrIblFragmentSpirv_;
  // Plan 0029 Section P15 (ADR-0074): the two normal-map PBR shader
  // pairs' own resolved layout/SPIR-V -- mirror pbrDirectLitVertexInputLayout_/
  // pbrIblVertexInputLayout_'s own role exactly, resolved once at init.
  atlantis::rhi::VertexInputLayout pbrDirectLitNormalMapVertexInputLayout_;
  std::vector<std::uint32_t> pbrDirectLitNormalMapVertexSpirv_;
  std::vector<std::uint32_t> pbrDirectLitNormalMapFragmentSpirv_;
  std::vector<std::uint32_t> packedFragmentSpirv_;
  std::vector<std::uint32_t> occlusionFragmentSpirv_;
  std::vector<std::uint32_t> occlusionPackedFragmentSpirv_;
  std::vector<std::uint32_t> occlusionNormalFragmentSpirv_;
  std::vector<std::uint32_t> occlusionNormalPackedFragmentSpirv_;
  std::vector<std::uint32_t> packedNormalFragmentSpirv_;
  atlantis::rhi::VertexInputLayout pbrIblNormalMapVertexInputLayout_;
  std::vector<std::uint32_t> pbrIblNormalMapVertexSpirv_;
  std::vector<std::uint32_t> pbrIblNormalMapFragmentSpirv_;
  // Plan 0035 Milestone 2 (ADR-0081): PbrClearcoat's own two IBL-lit
  // shader pairs' own resolved layout/SPIR-V -- mirror
  // pbrIblVertexInputLayout_/pbrIblNormalMapVertexInputLayout_'s own
  // role exactly, loaded conditionally (see initializeSteps()'s own
  // comment on this pair's own, narrower-than-hasEnvironment gate:
  // config.pbrClearcoatIblVertexShaderSpirvPath non-empty).
  atlantis::rhi::VertexInputLayout pbrClearcoatIblVertexInputLayout_;
  std::vector<std::uint32_t> pbrClearcoatIblVertexSpirv_;
  std::vector<std::uint32_t> pbrClearcoatIblFragmentSpirv_;
  atlantis::rhi::VertexInputLayout pbrClearcoatIblNormalMapVertexInputLayout_;
  std::vector<std::uint32_t> pbrClearcoatIblNormalMapVertexSpirv_;
  std::vector<std::uint32_t> pbrClearcoatIblNormalMapFragmentSpirv_;
  // Plan 0035 Milestone 3 (ADR-0081): PbrSheen's own two IBL-lit shader
  // pairs' own resolved layout/SPIR-V -- mirrors pbrClearcoatIbl*'s own
  // role and gating exactly (config.pbrSheenIblVertexShaderSpirvPath
  // non-empty).
  atlantis::rhi::VertexInputLayout pbrSheenIblVertexInputLayout_;
  std::vector<std::uint32_t> pbrSheenIblVertexSpirv_;
  std::vector<std::uint32_t> pbrSheenIblFragmentSpirv_;
  atlantis::rhi::VertexInputLayout pbrSheenIblNormalMapVertexInputLayout_;
  std::vector<std::uint32_t> pbrSheenIblNormalMapVertexSpirv_;
  std::vector<std::uint32_t> pbrSheenIblNormalMapFragmentSpirv_;
  // Plan 0035 Milestone 4 (ADR-0081): PbrAnisotropic's own two IBL-lit
  // shader pairs' own resolved layout/SPIR-V -- mirrors pbrSheenIbl*'s
  // own role and gating exactly (config.pbrAnisotropicIblVertexShaderSpirvPath
  // non-empty). Both variants' own vertexInputLayout_ is always resolved
  // via pbrNormalMapVertexLayout() (never pbrDirectLitVertexLayout()) --
  // this Milestone's own tangent-rotation shading needs the tangent
  // attribute even without a normal map texture (see
  // material_realization.cpp's own selectShaderPair() comment).
  atlantis::rhi::VertexInputLayout pbrAnisotropicIblVertexInputLayout_;
  std::vector<std::uint32_t> pbrAnisotropicIblVertexSpirv_;
  std::vector<std::uint32_t> pbrAnisotropicIblFragmentSpirv_;
  atlantis::rhi::VertexInputLayout pbrAnisotropicIblNormalMapVertexInputLayout_;
  std::vector<std::uint32_t> pbrAnisotropicIblNormalMapVertexSpirv_;
  std::vector<std::uint32_t> pbrAnisotropicIblNormalMapFragmentSpirv_;
  // Plan 0026 Milestone 3 (ADR-0071): the sky shader pair's own resolved
  // vertex layout/SPIR-V -- loaded conditionally, alongside pbrIblVertexSpirv_/
  // ...FragmentSpirv_ above (same hasEnvironment gate). skyVertexInputLayout_
  // is resolved via the existing outputTransformVertexLayout() function
  // (P1's reused fullscreen schema) -- no new vertex-layout function.
  atlantis::rhi::VertexInputLayout skyVertexInputLayout_;
  std::vector<std::uint32_t> skyVertexSpirv_;
  std::vector<std::uint32_t> skyFragmentSpirv_;
  // Plan 0024 Milestone 6 (ADR-0068 D-6): the two output-transform
  // shader pairs' own resolved layout/SPIR-V -- mirrors
  // pbrDirectLitVertexInputLayout_/pbrDirectLitVertexSpirv_/
  // pbrDirectLitFragmentSpirv_'s own role exactly, resolved once at
  // init (initializeSteps()), reused for every
  // outputTransformUnormPipeline_/...SrgbPipeline_ (re)build.
  atlantis::rhi::VertexInputLayout outputTransformUnormVertexInputLayout_;
  std::vector<std::uint32_t> outputTransformUnormVertexSpirv_;
  std::vector<std::uint32_t> outputTransformUnormFragmentSpirv_;
  atlantis::rhi::VertexInputLayout outputTransformSrgbVertexInputLayout_;
  std::vector<std::uint32_t> outputTransformSrgbVertexSpirv_;
  std::vector<std::uint32_t> outputTransformSrgbFragmentSpirv_;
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
