#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/connection/runtime_control.h>
#include <atlantis/log.h>
#include <atlantis/result.h>

#include <cstddef>
#include <cstdint>
#include <deque>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>

namespace atlantis::runtime {

class RuntimeApplication;

// Plan 0055 P6 (Spec 0055 R3, R6): a LogSink that forwards every record
// unchanged (to the console sink unless told otherwise) and keeps the newest
// Warning-and-above records in a bounded ring, each with a sequence number
// from 1, counting what it drops.
// write() may be called from any thread (Core's logging is thread-safe), so
// the ring is guarded; read() is the control's, on the frame thread.
class DiagnosticsRing final : public atlantis::LogSink {
 public:
  explicit DiagnosticsRing(std::size_t capacity,
                           std::shared_ptr<atlantis::LogSink> forwardTo = std::make_shared<atlantis::ConsoleLogSink>());

  void write(atlantis::LogLevel level, std::string_view message) override;

  [[nodiscard]] atlantis::connection::DiagnosticBatch read(std::uint64_t afterSequence, std::size_t max) const;

 private:
  std::shared_ptr<atlantis::LogSink> forwardTo_;  // null: forwards nothing
  std::size_t capacity_;
  mutable std::mutex mutex_;
  std::deque<atlantis::connection::Diagnostic> records_;
  std::uint64_t latest_ = 0;
  std::uint64_t dropped_ = 0;
};

// Plan 0055 P5 (Spec 0055 R3; ADR-0106 D3, D4): Runtime's implementation of
// RuntimeControl. The host loop calls beforeFrame() and afterFrame() around
// each runFrame() -- only when attachable clients are served (`--listen`,
// P11) -- and the control decides from its pause and step state whether the
// frame applies commands, counts frames, completes steps, and captures.
//
// Steps are served one at a time in request order: a step's frames start at
// the next beforeFrame() after the previous step completed.
//
// Ownership: borrows its Target's application for its whole life. While it
// lives with recordDiagnostics set, its DiagnosticsRing is Core's active log
// sink; the destructor restores the default sink. Not thread-safe: the frame
// thread only (ADR-0004).
class RuntimeControlHost final : public atlantis::connection::RuntimeControl {
 public:
  // What the control drives. forApplication() wires a RuntimeApplication;
  // GPU-independent tests supply their own.
  struct Target {
    std::function<void(bool held)> setCommandsHeld;
    std::function<atlantis::Result<atlantis::connection::FrameData, atlantis::connection::ControlError>()> frameData;
    // Plan 0066 P4 (Spec 0066 R5): with the step's captureOverlay -- the
    // requester's own overlay when it asked, else none.
    std::function<atlantis::Result<atlantis::connection::CapturedImage, atlantis::connection::ControlError>(
        const std::string& path, const std::optional<atlantis::connection::ViewportOverlay>& overlay)>
        captureImage;
    // Spec 0064 / ADR-0128 D1, D2: the control camera and the ray-cast.
    std::function<void(const std::optional<atlantis::connection::ViewportCamera>&)> setViewportCamera;
    std::function<atlantis::Result<std::optional<atlantis::connection::RayHit>, atlantis::connection::ControlError>(
        const atlantis::connection::Ray&)>
        raycast;
    atlantis::asset_system::AssetGuid scene;
    // Plan 0065 P4 (ADR-0131 D5): the World's generation; unset reads 0.
    std::function<std::uint64_t()> sceneGeneration;
    std::function<connection::EffectiveSceneEnvironment()> sceneEnvironment;
    std::function<bool()> blackSkyBackground;
    // Plan 0066 P4 (ADR-0132 D4): the union of the clients' Viewport overlays, drawn from the next frame on.
    std::function<void(const std::optional<atlantis::connection::ViewportOverlay>&)> setViewportOverlay;
    std::function<atlantis::connection::ViewportNavigationResult(
        std::span<const atlantis::asset_system::EntityGuid>)> viewportNavigation{};
    std::function<atlantis::connection::AlignmentFacesResult(
        std::span<const atlantis::connection::Ray>)> pickAlignmentFaces{};
    std::function<atlantis::connection::MaterialBindingPickResult(
        const atlantis::connection::MaterialBindingPickRequest&)> pickMaterialBinding{};
    std::function<atlantis::connection::ViewportVisibilityResult()> viewportVisibility{};
    std::function<atlantis::connection::ViewportVisibilityResult(atlantis::connection::ViewportStamp,
        std::optional<atlantis::connection::ViewportPolicy>)> setViewportVisibility{};
    std::function<connection::PlaytestResult(const connection::PlaytestRequest&, std::uint64_t)> playtestView{};
    std::function<void(std::uint64_t)> forgetPlaytestView{};
    std::function<connection::ViewportRectangleResult(const connection::ViewportRectangleRequest&)> pickViewportRectangle{};
    std::function<atlantis::connection::ViewportPickResult(atlantis::connection::ViewportStamp,
        atlantis::connection::ViewportPickKind, std::span<const atlantis::connection::Ray>)> pickViewport{};
    std::function<atlantis::connection::RenderLookCaptureResult(
        const atlantis::connection::RenderLookCaptureRequest&)> captureRenderLook{};
    std::function<atlantis::connection::NormalRoughnessDiagnosticResult(
        const atlantis::connection::NormalRoughnessDiagnosticRequest&)> captureNormalRoughnessDiagnostic{};
    std::function<atlantis::connection::MetallicEnvironmentDiagnosticResult(
        const atlantis::connection::MetallicEnvironmentDiagnosticRequest&)> captureMetallicEnvironmentDiagnostic{};
    std::function<connection::GlassBindingPickResult(const connection::GlassObservation&)> pickGlassMaterialBinding{};
    std::function<connection::GlassDiagnosticResult(const connection::GlassDiagnosticRequest&)> captureGlassDiagnostic{};
    std::function<atlantis::connection::MaterialDiagnosticResult(
        const atlantis::connection::MaterialDiagnosticRequest&)> captureMaterialDiagnostic{};
    std::function<atlantis::connection::DirectionalShadowDiagnosticResult(
        const atlantis::connection::DirectionalShadowDiagnosticRequest&)> captureDirectionalShadowDiagnostic{};
    // Spec 0192 / ADR-0233 D2: executable-private RenderDoc capture hooks.
    std::function<bool()> renderDocAttached{};
    std::function<atlantis::Result<std::monostate, atlantis::connection::RenderDocCaptureError>(
        const atlantis::connection::RenderDocCaptureRequest&)> beginRenderDocCapture{};
    std::function<atlantis::Result<std::string, atlantis::connection::RenderDocCaptureError>()> endRenderDocCapture{};
    std::function<void()> discardRenderDocCapture{};
    // Spec 0358 R4 / ADR 0392 D3: live GI debug view & telemetry control hooks.
    std::function<atlantis::connection::GiStateResult()> giState{};
    std::function<atlantis::connection::GiStateResult(const atlantis::connection::SetGiViewRequest&)> setGiView{};
  };
  [[nodiscard]] static Target forApplication(RuntimeApplication& application);

  struct Options {
    bool recordDiagnostics = true;  // install the DiagnosticsRing as the log sink
    std::size_t diagnosticCapacity = 4096;
  };

  RuntimeControlHost(Target target, Options options);
  ~RuntimeControlHost() override;
  RuntimeControlHost(const RuntimeControlHost&) = delete;
  RuntimeControlHost& operator=(const RuntimeControlHost&) = delete;

  // Before runFrame(): whether this frame applies pending commands.
  void beforeFrame();
  // After runFrame(): counts the frame and, if it was a step's last,
  // completes the step (frame data, and the image if one was asked for).
  void afterFrame();
  // When the Runtime stops: every step still waiting completes with Stopped.
  void stop();

  atlantis::connection::RuntimeStatus status() override;
  void pause() override;
  void resume() override;
  void step(atlantis::connection::StepRequest request,
            std::function<void(atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>)>
                done) override;
  void captureRenderDoc(atlantis::connection::RenderDocCaptureRequest request,
                        std::function<void(atlantis::connection::RenderDocCaptureResult)> done) override;
  atlantis::connection::DiagnosticBatch diagnostics(std::uint64_t afterSequence, std::size_t max) override;
  void setViewportCamera(std::optional<atlantis::connection::ViewportCamera> camera) override;
  [[nodiscard]] atlantis::connection::NormalRoughnessDiagnosticResult captureNormalRoughnessDiagnostic(
      const atlantis::connection::NormalRoughnessDiagnosticRequest& request) override;
  [[nodiscard]] atlantis::connection::MetallicEnvironmentDiagnosticResult captureMetallicEnvironmentDiagnostic(
      const atlantis::connection::MetallicEnvironmentDiagnosticRequest& request) override;
  [[nodiscard]] atlantis::connection::MaterialDiagnosticResult captureMaterialDiagnostic(
      const atlantis::connection::MaterialDiagnosticRequest& request) override;
  [[nodiscard]] atlantis::connection::DirectionalShadowDiagnosticResult captureDirectionalShadowDiagnostic(
      const atlantis::connection::DirectionalShadowDiagnosticRequest& request) override;
  [[nodiscard]] atlantis::connection::RenderLookCaptureResult captureRenderLook(
      const atlantis::connection::RenderLookCaptureRequest& request) override;
  [[nodiscard]] atlantis::connection::ViewportVisibilityResult viewportVisibility() override;
  [[nodiscard]] atlantis::connection::ViewportVisibilityResult setViewportVisibility(
      atlantis::connection::ViewportStamp stamp, std::optional<atlantis::connection::ViewportPolicy> policy) override;
  [[nodiscard]] connection::PlaytestResult playtestView(
      const connection::PlaytestRequest&, std::uint64_t owner = 0) override;
  void forgetPlaytestView(std::uint64_t owner) override;
  [[nodiscard]] connection::ViewportRectangleResult pickViewportRectangle(
      const connection::ViewportRectangleRequest&) override;
  [[nodiscard]] atlantis::connection::ViewportPickResult pickViewport(atlantis::connection::ViewportStamp stamp,
      atlantis::connection::ViewportPickKind kind, std::span<const atlantis::connection::Ray> rays) override;
  [[nodiscard]] connection::GlassBindingPickResult pickGlassMaterialBinding(
      const connection::GlassObservation&) override;
  [[nodiscard]] connection::GlassDiagnosticResult captureGlassDiagnostic(
      const connection::GlassDiagnosticRequest&) override;
  [[nodiscard]] atlantis::connection::MaterialBindingPickResult pickMaterialBinding(
      const atlantis::connection::MaterialBindingPickRequest& request) override;
  [[nodiscard]] atlantis::connection::GiStateResult giState() override;
  [[nodiscard]] atlantis::connection::GiStateResult setGiView(
      const atlantis::connection::SetGiViewRequest& request) override;
  [[nodiscard]] atlantis::connection::AlignmentFacesResult pickAlignmentFaces(
      std::span<const atlantis::connection::Ray> rays) override;
  [[nodiscard]] atlantis::connection::ViewportNavigationResult viewportNavigation(
      std::span<const atlantis::asset_system::EntityGuid> targets) override;
  [[nodiscard]] atlantis::Result<std::optional<atlantis::connection::RayHit>, atlantis::connection::ControlError> raycast(
      const atlantis::connection::Ray& ray) override;
  // Spec 0066 R2 (Plan 0066 J2): its caller is the transport, which hands it the union of its clients' overlays --
  // so only well-formedness is checked here; one client's limits are the transport's to apply.
  [[nodiscard]] atlantis::Result<std::monostate, atlantis::connection::ControlError> setViewportOverlay(
      std::optional<atlantis::connection::ViewportOverlay> overlay) override;
  // The overlay last set (the union), for the frame (Plan 0066 M4).
  [[nodiscard]] const std::optional<atlantis::connection::ViewportOverlay>& viewportOverlay() const noexcept {
    return overlay_;
  }

 private:
  struct PendingStep {
    atlantis::connection::StepRequest request;
    std::function<void(atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>)> done;
    std::uint32_t remaining = 0;
  };
  struct PendingRenderDoc {
    atlantis::connection::RenderDocCaptureRequest request;
    std::function<void(atlantis::connection::RenderDocCaptureResult)> done;
  };

  Target target_;
  std::shared_ptr<DiagnosticsRing> ring_;  // null unless recording
  bool paused_ = false;
  std::uint64_t frame_ = 0;
  std::deque<PendingStep> steps_;  // front: the step in progress (once started)
  bool stepStarted_ = false;
  std::optional<PendingRenderDoc> pendingRenderDoc_;
  bool renderDocStarted_ = false;
  bool renderDocSuppressedOverlay_ = false;
  std::optional<atlantis::connection::ViewportOverlay> overlay_;
};

}  // namespace atlantis::runtime
