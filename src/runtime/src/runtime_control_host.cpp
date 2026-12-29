#include <atlantis/runtime/runtime_control_host.h>

#include <atlantis/runtime/runtime_application.h>

#include <utility>

namespace atlantis::runtime {

namespace connection = atlantis::connection;

DiagnosticsRing::DiagnosticsRing(std::size_t capacity, std::shared_ptr<atlantis::LogSink> forwardTo)
    : forwardTo_(std::move(forwardTo)), capacity_(capacity == 0 ? 1 : capacity) {}

void DiagnosticsRing::write(atlantis::LogLevel level, std::string_view message) {
  if (forwardTo_) forwardTo_->write(level, message);
  if (static_cast<int>(level) < static_cast<int>(atlantis::LogLevel::Warn)) return;
  const connection::DiagnosticSeverity severity = level == atlantis::LogLevel::Warn ? connection::DiagnosticSeverity::Warning
                                                  : level == atlantis::LogLevel::Error
                                                      ? connection::DiagnosticSeverity::Error
                                                      : connection::DiagnosticSeverity::Fatal;
  const std::lock_guard<std::mutex> lock(mutex_);
  records_.push_back(connection::Diagnostic{++latest_, severity, std::string(message)});
  if (records_.size() > capacity_) {
    records_.pop_front();
    ++dropped_;
  }
}

connection::DiagnosticBatch DiagnosticsRing::read(std::uint64_t afterSequence, std::size_t max) const {
  const std::lock_guard<std::mutex> lock(mutex_);
  connection::DiagnosticBatch batch;
  batch.latest = latest_;
  batch.dropped = dropped_;
  for (const connection::Diagnostic& record : records_) {
    if (batch.entries.size() >= max) break;
    if (record.sequence > afterSequence) batch.entries.push_back(record);
  }
  return batch;
}

RuntimeControlHost::Target RuntimeControlHost::forApplication(RuntimeApplication& application) {
  Target target;
  target.setCommandsHeld = [&application](bool held) { application.setCommandsHeld(held); };
  target.frameData = [&application] { return application.captureFrameData(); };
  target.captureImage = [&application](const std::string& path,
                                       const std::optional<connection::ViewportOverlay>& overlay) {
    return application.captureImage(path, overlay);
  };
  // Plan 0066 P4 (ADR-0132 D4): the union, drawn from the next frame on.
  target.setViewportOverlay = [&application](const std::optional<connection::ViewportOverlay>& overlay) {
    application.setViewportOverlay(overlay);
  };
  target.setViewportCamera = [&application](const std::optional<connection::ViewportCamera>& camera) {
    application.setControlViewportCamera(camera);
  };
  target.raycast = [&application](const connection::Ray& ray) {
    using ResultT = atlantis::Result<std::optional<connection::RayHit>, connection::ControlError>;
    if (!application.retainsPickGeometry()) return ResultT::Err(connection::ControlError::NoGeometry);
    const std::optional<PickHit> hit = application.pickRenderable(PickRay{ray.origin, ray.direction});
    if (!hit.has_value()) return ResultT::Ok(std::nullopt);
    return ResultT::Ok(connection::RayHit{hit->entity, hit->distance});
  };
  target.scene = application.sceneGuid();
  target.viewportNavigation = [&application](std::span<const atlantis::asset_system::EntityGuid> targets) {
    return application.viewportNavigation(targets);
  };
  target.pickAlignmentFaces = [&application](std::span<const connection::Ray> rays) {
    return application.pickAlignmentFaces(rays);
  };
  target.viewportVisibility = [&application] { return application.viewportVisibility(); };
  target.setViewportVisibility = [&application](connection::ViewportStamp stamp, std::optional<connection::ViewportPolicy> policy) {
    return application.setViewportVisibility(stamp, std::move(policy));
  };
  target.pickViewport = [&application](connection::ViewportStamp stamp, connection::ViewportPickKind kind,
                                       std::span<const connection::Ray> rays) {
    return application.pickViewport(stamp, kind, rays);
  };
  if (application.supportsViewportRectanglePick()) {
    target.pickViewportRectangle = [&application](const connection::ViewportRectangleRequest& request) {
      return application.pickViewportRectangle(request);
    };
  }
  target.forgetPlaytestView = [&application](std::uint64_t owner) { application.forgetPlaytestView(owner); };
  target.sceneGeneration = [&application] { return application.sceneGeneration(); };
  target.blackSkyBackground = [&application] { return application.blackSkyBackground(); };
  target.sceneEnvironment = [&application] { return application.sceneEnvironment(); };
  auto readGiState = [&application]() -> connection::GiState {
    const LiveViewGiStats gs = application.giStats();
    std::uint32_t tierCode = 0U;
    if (const auto t = application.giQualityTier(); t.has_value()) {
      switch (*t) {
        case GiQualityTier::Off: tierCode = 1U; break;
        case GiQualityTier::Low: tierCode = 2U; break;
        case GiQualityTier::Medium: tierCode = 3U; break;
        case GiQualityTier::High: tierCode = 4U; break;
      }
    }
    return connection::GiState{
        .deferredActive = gs.deferredActive,
        .qualityTier = tierCode,
        .diffuseMode = static_cast<std::uint32_t>(gs.diffuseMode),
        .specularMode = static_cast<std::uint32_t>(gs.specularMode),
        .debugView = static_cast<std::uint32_t>(gs.debugView),
        .activeFlags = gs.activeFlags,
        .diffuseGiVramBytes = gs.diffuseGiVramBytes,
        .specularGiVramBytes = gs.specularGiVramBytes,
        .nearRomaResolution = gs.nearRomaResolution,
        .nearSurfaceRecords = gs.nearSurfaceRecords,
        .farSurfaceRecords = gs.farSurfaceRecords,
        .farFieldDimX = gs.farFieldDimX,
        .farFieldDimZ = gs.farFieldDimZ,
        .farFieldSlots = gs.farFieldSlots,
        .surfelCapacity = gs.surfelCapacity,
        .areaLightCount = gs.areaLightCount,
    };
  };
  target.giState = [readGiState]() { return connection::GiStateResult::Ok(readGiState()); };
  target.setGiView = [&application, readGiState](const connection::SetGiViewRequest& req) -> connection::GiStateResult {
    if (req.debugView.has_value() && *req.debugView >= renderer::kGiDebugViewCount) {
      return connection::GiStateResult::Err(connection::GiControlError::InvalidRequest);
    }
    if (req.qualityTier.has_value() && (*req.qualityTier < 1U || *req.qualityTier > 4U)) {
      return connection::GiStateResult::Err(connection::GiControlError::InvalidRequest);
    }
    if (req.qualityTier.has_value()) {
      const auto tier = static_cast<GiQualityTier>(*req.qualityTier - 1U);
      if (!application.setGiQualityTier(tier)) {
        return connection::GiStateResult::Err(connection::GiControlError::Refused);
      }
    }
    if (req.debugView.has_value()) {
      application.setGiDebugView(static_cast<GiDebugView>(*req.debugView));
    }
    return connection::GiStateResult::Ok(readGiState());
  };
  return target;
}

connection::PlaytestResult RuntimeControlHost::playtestView(
    const connection::PlaytestRequest& request, std::uint64_t owner) {
  return target_.playtestView ? target_.playtestView(request, owner) : RuntimeControl::playtestView(request, owner);
}

void RuntimeControlHost::forgetPlaytestView(std::uint64_t owner) {
  if (target_.forgetPlaytestView) target_.forgetPlaytestView(owner);
}

RuntimeControlHost::RuntimeControlHost(Target target, Options options) : target_(std::move(target)) {
  if (options.recordDiagnostics) {
    ring_ = std::make_shared<DiagnosticsRing>(options.diagnosticCapacity);
    atlantis::log::initialize(ring_);
  }
}

RuntimeControlHost::~RuntimeControlHost() {
  stop();
  if (ring_) atlantis::log::initialize(nullptr);  // the default console sink again
}

void RuntimeControlHost::beforeFrame() {
  if (!steps_.empty() && !stepStarted_) {
    stepStarted_ = true;
    steps_.front().remaining = steps_.front().request.frames;
  }
  const bool stepping = stepStarted_ && steps_.front().remaining > 0;
  target_.setCommandsHeld(paused_ && !stepping);

  if (pendingRenderDoc_.has_value() && !renderDocStarted_) {
    if (!pendingRenderDoc_->request.withOverlay && overlay_.has_value() && target_.setViewportOverlay) {
      target_.setViewportOverlay(std::nullopt);
      renderDocSuppressedOverlay_ = true;
    }
    auto started = target_.beginRenderDocCapture(pendingRenderDoc_->request);
    if (started.isErr()) {
      if (renderDocSuppressedOverlay_) {
        if (target_.setViewportOverlay) target_.setViewportOverlay(overlay_);
        renderDocSuppressedOverlay_ = false;
      }
      PendingRenderDoc failed = std::move(*pendingRenderDoc_);
      pendingRenderDoc_.reset();
      failed.done(connection::RenderDocCaptureResult::Err(started.error()));
    } else {
      renderDocStarted_ = true;
    }
  }
}

void RuntimeControlHost::afterFrame() {
  ++frame_;
  if (renderDocStarted_ && pendingRenderDoc_.has_value()) {
    renderDocStarted_ = false;
    if (renderDocSuppressedOverlay_) {
      if (target_.setViewportOverlay) target_.setViewportOverlay(overlay_);
      renderDocSuppressedOverlay_ = false;
    }
    PendingRenderDoc finished = std::move(*pendingRenderDoc_);
    pendingRenderDoc_.reset();
    auto ended = target_.endRenderDocCapture();
    if (ended.isErr()) {
      finished.done(connection::RenderDocCaptureResult::Err(ended.error()));
    } else {
      finished.done(connection::RenderDocCaptureResult::Ok(connection::RenderDocCaptureReport{
          std::move(ended.value()), frame_, target_.sceneGeneration ? target_.sceneGeneration() : 0}));
    }
  }
  if (!stepStarted_) return;
  PendingStep& current = steps_.front();
  if (--current.remaining > 0) return;
  PendingStep finished = std::move(current);
  steps_.pop_front();
  stepStarted_ = false;

  using ResultT = atlantis::Result<connection::FrameReport, connection::ControlError>;
  auto data = target_.frameData();
  if (data.isErr()) {
    finished.done(ResultT::Err(data.error()));
    return;
  }
  connection::FrameReport report;
  report.frame = frame_;
  report.applied = true;
  report.data = std::move(data.value());
  if (finished.request.imagePath.has_value()) {
    auto image = target_.captureImage(*finished.request.imagePath, finished.request.captureOverlay);
    if (image.isErr()) {
      finished.done(ResultT::Err(image.error()));
      return;
    }
    report.image = std::move(image.value());
  }
  finished.done(ResultT::Ok(std::move(report)));
}

void RuntimeControlHost::stop() {
  using ResultT = atlantis::Result<connection::FrameReport, connection::ControlError>;
  std::deque<PendingStep> waiting = std::move(steps_);
  steps_.clear();
  stepStarted_ = false;
  for (PendingStep& pending : waiting) pending.done(ResultT::Err(connection::ControlError::Stopped));

  if (pendingRenderDoc_.has_value()) {
    if (renderDocStarted_) {
      renderDocStarted_ = false;
      if (target_.discardRenderDocCapture) target_.discardRenderDocCapture();
    }
    if (renderDocSuppressedOverlay_) {
      if (target_.setViewportOverlay) target_.setViewportOverlay(overlay_);
      renderDocSuppressedOverlay_ = false;
    }
    PendingRenderDoc cancelled = std::move(*pendingRenderDoc_);
    pendingRenderDoc_.reset();
    cancelled.done(connection::RenderDocCaptureResult::Err(connection::RenderDocCaptureError::Stopped));
  }
}

connection::RuntimeStatus RuntimeControlHost::status() {
  return connection::RuntimeStatus{paused_, frame_, target_.scene,
                                   target_.sceneGeneration ? target_.sceneGeneration() : 0,
                                   static_cast<bool>(target_.captureRenderLook),
                                   static_cast<bool>(target_.captureRenderLook),
                                   static_cast<bool>(target_.captureMaterialDiagnostic),
                                   static_cast<bool>(target_.captureDirectionalShadowDiagnostic),
                                   target_.sceneEnvironment ? std::optional{target_.sceneEnvironment()} : std::nullopt,
                                   static_cast<bool>(target_.captureNormalRoughnessDiagnostic),
                                   static_cast<bool>(target_.pickGlassMaterialBinding) &&
                                       static_cast<bool>(target_.captureGlassDiagnostic),
                                   static_cast<bool>(target_.captureMetallicEnvironmentDiagnostic),
                                   static_cast<bool>(target_.pickViewportRectangle),
                                   target_.renderDocAttached ? target_.renderDocAttached() : false,
                                   target_.blackSkyBackground ? std::optional{target_.blackSkyBackground()} : std::nullopt,
                                   static_cast<bool>(target_.giState) && static_cast<bool>(target_.setGiView)};
}

connection::DirectionalShadowDiagnosticResult RuntimeControlHost::captureDirectionalShadowDiagnostic(
    const connection::DirectionalShadowDiagnosticRequest& request) {
  return target_.captureDirectionalShadowDiagnostic ? target_.captureDirectionalShadowDiagnostic(request)
                                                     : RuntimeControl::captureDirectionalShadowDiagnostic(request);
}

connection::NormalRoughnessDiagnosticResult RuntimeControlHost::captureNormalRoughnessDiagnostic(
    const connection::NormalRoughnessDiagnosticRequest& request) {
  return target_.captureNormalRoughnessDiagnostic ? target_.captureNormalRoughnessDiagnostic(request)
                                                 : RuntimeControl::captureNormalRoughnessDiagnostic(request);
}

connection::MetallicEnvironmentDiagnosticResult RuntimeControlHost::captureMetallicEnvironmentDiagnostic(
    const connection::MetallicEnvironmentDiagnosticRequest& request) {
  return target_.captureMetallicEnvironmentDiagnostic ? target_.captureMetallicEnvironmentDiagnostic(request)
                                                 : RuntimeControl::captureMetallicEnvironmentDiagnostic(request);
}


connection::GlassBindingPickResult RuntimeControlHost::pickGlassMaterialBinding(
    const connection::GlassObservation& observation) {
  return target_.pickGlassMaterialBinding ? target_.pickGlassMaterialBinding(observation)
                                         : RuntimeControl::pickGlassMaterialBinding(observation);
}

connection::GlassDiagnosticResult RuntimeControlHost::captureGlassDiagnostic(
    const connection::GlassDiagnosticRequest& request) {
  return target_.captureGlassDiagnostic ? target_.captureGlassDiagnostic(request)
                                        : RuntimeControl::captureGlassDiagnostic(request);
}

connection::MaterialDiagnosticResult RuntimeControlHost::captureMaterialDiagnostic(
    const connection::MaterialDiagnosticRequest& request) {
  return target_.captureMaterialDiagnostic ? target_.captureMaterialDiagnostic(request)
                                           : RuntimeControl::captureMaterialDiagnostic(request);
}

connection::RenderLookCaptureResult RuntimeControlHost::captureRenderLook(const connection::RenderLookCaptureRequest& request) {
  return target_.captureRenderLook ? target_.captureRenderLook(request) : RuntimeControl::captureRenderLook(request);
}

void RuntimeControlHost::pause() { paused_ = true; }

void RuntimeControlHost::resume() { paused_ = false; }

void RuntimeControlHost::step(
    connection::StepRequest request,
    std::function<void(atlantis::Result<connection::FrameReport, connection::ControlError>)> done) {
  if (request.frames == 0) {
    done(atlantis::Result<connection::FrameReport, connection::ControlError>::Err(
        connection::ControlError::InvalidRequest));
    return;
  }
  steps_.push_back(PendingStep{std::move(request), std::move(done), 0});
}

void RuntimeControlHost::captureRenderDoc(connection::RenderDocCaptureRequest request,
                                          std::function<void(connection::RenderDocCaptureResult)> done) {
  using E = connection::RenderDocCaptureError;
  using R = connection::RenderDocCaptureResult;
  if (!target_.renderDocAttached || !target_.beginRenderDocCapture || !target_.endRenderDocCapture) {
    done(R::Err(E::Unsupported));
    return;
  }
  if (!target_.renderDocAttached()) {
    done(R::Err(E::NotAttached));
    return;
  }
  const auto validText = [](const std::optional<std::string>& text, bool allowEmpty) {
    if (!text.has_value()) return true;
    if (!allowEmpty && text->empty()) return false;
    if (text->size() > 2048) return false;
    for (const unsigned char ch : *text) {
      if (ch < 0x20u || ch == 0x7Fu) return false;
    }
    return true;
  };
  if (!validText(request.outputPathPrefix, false) || !validText(request.title, true)) {
    done(R::Err(E::InvalidRequest));
    return;
  }
  if (pendingRenderDoc_.has_value()) {
    done(R::Err(E::Busy));
    return;
  }
  pendingRenderDoc_ = PendingRenderDoc{std::move(request), std::move(done)};
}

connection::DiagnosticBatch RuntimeControlHost::diagnostics(std::uint64_t afterSequence, std::size_t max) {
  if (!ring_) return {};
  return ring_->read(afterSequence, max);
}

void RuntimeControlHost::setViewportCamera(std::optional<connection::ViewportCamera> camera) {
  if (target_.setViewportCamera) target_.setViewportCamera(camera);
}

connection::ViewportVisibilityResult RuntimeControlHost::viewportVisibility() {
  return target_.viewportVisibility ? target_.viewportVisibility() : RuntimeControl::viewportVisibility();
}

connection::ViewportVisibilityResult RuntimeControlHost::setViewportVisibility(
    connection::ViewportStamp stamp, std::optional<connection::ViewportPolicy> policy) {
  return target_.setViewportVisibility ? target_.setViewportVisibility(stamp, std::move(policy))
                                       : RuntimeControl::setViewportVisibility(stamp, std::move(policy));
}

connection::ViewportRectangleResult RuntimeControlHost::pickViewportRectangle(
    const connection::ViewportRectangleRequest& request) {
  return target_.pickViewportRectangle ? target_.pickViewportRectangle(request)
                                       : RuntimeControl::pickViewportRectangle(request);
}

connection::ViewportPickResult RuntimeControlHost::pickViewport(connection::ViewportStamp stamp,
    connection::ViewportPickKind kind, std::span<const connection::Ray> rays) {
  return target_.pickViewport ? target_.pickViewport(stamp, kind, rays) : RuntimeControl::pickViewport(stamp, kind, rays);
}

connection::MaterialBindingPickResult RuntimeControlHost::pickMaterialBinding(
    const connection::MaterialBindingPickRequest& request) {
  return target_.pickMaterialBinding ? target_.pickMaterialBinding(request) : RuntimeControl::pickMaterialBinding(request);
}

connection::AlignmentFacesResult RuntimeControlHost::pickAlignmentFaces(std::span<const connection::Ray> rays) {
  return target_.pickAlignmentFaces ? target_.pickAlignmentFaces(rays) : RuntimeControl::pickAlignmentFaces(rays);
}

connection::ViewportNavigationResult RuntimeControlHost::viewportNavigation(
    std::span<const atlantis::asset_system::EntityGuid> targets) {
  return target_.viewportNavigation ? target_.viewportNavigation(targets) : RuntimeControl::viewportNavigation(targets);
}

atlantis::Result<std::monostate, connection::ControlError> RuntimeControlHost::setViewportOverlay(
    std::optional<connection::ViewportOverlay> overlay) {
  using ResultT = atlantis::Result<std::monostate, connection::ControlError>;
  if (overlay && !connection::overlayWellFormed(*overlay)) return ResultT::Err(connection::ControlError::InvalidRequest);
  overlay_ = std::move(overlay);
  if (target_.setViewportOverlay) target_.setViewportOverlay(overlay_);
  return ResultT::Ok(std::monostate{});
}

atlantis::Result<std::optional<connection::RayHit>, connection::ControlError> RuntimeControlHost::raycast(
    const connection::Ray& ray) {
  if (!target_.raycast) {
    return atlantis::Result<std::optional<connection::RayHit>, connection::ControlError>::Err(
        connection::ControlError::NoGeometry);
  }
  return target_.raycast(ray);
}

connection::GiStateResult RuntimeControlHost::giState() {
  return target_.giState ? target_.giState() : RuntimeControl::giState();
}

connection::GiStateResult RuntimeControlHost::setGiView(const connection::SetGiViewRequest& request) {
  return target_.setGiView ? target_.setGiView(request) : RuntimeControl::setGiView(request);
}

}  // namespace atlantis::runtime
