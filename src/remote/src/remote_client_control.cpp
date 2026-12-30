#include "remote_client_detail.h"

#include <algorithm>
#include <cstdint>
#include <type_traits>
#include <utility>

namespace atlantis::remote {

namespace json = connection::json;
namespace access = atlantis::world::access;
using atlantis::asset_system::AssetGuid;
using atlantis::asset_system::EntityGuid;
using detail::decodeInBand;
using json::Value;

namespace {

class RemoteControl final : public atlantis::connection::RuntimeControl {
 public:
  explicit RemoteControl(RemoteSession::State& state) : state_(&state) {}

  atlantis::connection::RuntimeStatus status() override {
    const auto result = state_->call("control.status");
    const auto status = result ? codec::decodeStatus(*result) : std::nullopt;
    if (!status) {
      state_->fail(RemoteError::ProtocolError);
      return {};
    }
    return *status;
  }
  void pause() override { (void)state_->call("control.pause"); }
  atlantis::connection::DirectionalShadowDiagnosticResult captureDirectionalShadowDiagnostic(
      const atlantis::connection::DirectionalShadowDiagnosticRequest& request) override {
    using R = atlantis::connection::DirectionalShadowDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsDirectionalShadowDiagnosticCapture) return R::Err(E::Unsupported);
    const auto wire = state_->call("control.captureDirectionalShadowDiagnostic", codec::encode(request));
    if (!wire) return R::Err(E::CaptureFailed);
    if (wire->isObject() && wire->asObject().size() == 1) {
      if (const auto* ok = wire->find("ok"))
        if (auto pair = codec::decodeDirectionalShadowDiagnosticPair(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = wire->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::CaptureFailed);
  }
  atlantis::connection::MaterialDiagnosticResult captureMaterialDiagnostic(
      const atlantis::connection::MaterialDiagnosticRequest& request) override {
    using R = atlantis::connection::MaterialDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsMaterialDiagnosticCapture) return R::Err(E::Unsupported);
    const auto wire = state_->call("control.captureMaterialDiagnostic", codec::encode(request));
    if (!wire) return R::Err(E::CaptureFailed);
    if (wire->isObject() && wire->asObject().size() == 1) {
      if (const auto* ok = wire->find("ok"))
        if (auto pair = codec::decodeMaterialDiagnosticPair(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = wire->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::CaptureFailed);
  }
  atlantis::connection::GlassBindingPickResult pickGlassMaterialBinding(
      const atlantis::connection::GlassObservation& observation) override {
    using R = atlantis::connection::GlassBindingPickResult;
    using E = atlantis::connection::MaterialBindingPickError;
    if (!observation.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsGlassDiagnosticCapture)
      return R::Err(state_->failure ? E::TransportFailure : E::Unsupported);
    const auto id = state_->send("control.pickGlassMaterialBinding", codec::encode(observation));
    const auto envelope = state_->awaitResponse(id);
    if (!envelope) return R::Err(state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure);
    const auto* result = envelope->find("result");
    if (result && !envelope->find("error") && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto pick = codec::decodeGlassBindingPick(*ok, observation)) return R::Ok(std::move(*pick));
      if (const auto* err = result->find("err"))
        if (auto failure = codec::decodeMaterialBindingPickError(*err)) return R::Err(*failure);
    }
    if (!result && envelope->find("error")) return R::Err(E::RpcFailure);
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::ProtocolFailure);
  }

  atlantis::connection::GlassDiagnosticResult captureGlassDiagnostic(
      const atlantis::connection::GlassDiagnosticRequest& request) override {
    using R = atlantis::connection::GlassDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.observation.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsGlassDiagnosticCapture)
      return R::Err(state_->failure ? E::Unavailable : E::Unsupported);
    const auto id = state_->send("control.captureGlassDiagnostic", codec::encode(request));
    if (id == 0) return R::Err(E::Unavailable);
    const auto envelope = state_->awaitResponse(id);
    const auto* result = envelope ? envelope->find("result") : nullptr;
    if (result && !envelope->find("error") && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto pair = codec::decodeGlassDiagnosticPair(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = result->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
      state_->fail(RemoteError::ProtocolError);
    }
    return R::Err(E::OutcomeUnknown);
  }

  atlantis::connection::MetallicEnvironmentDiagnosticResult captureMetallicEnvironmentDiagnostic(
      const atlantis::connection::MetallicEnvironmentDiagnosticRequest& request) override {
    using R = atlantis::connection::MetallicEnvironmentDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsMetallicEnvironmentDiagnosticCapture)
      return R::Err(state_->failure ? E::Unavailable : E::Unsupported);
    const auto id = state_->send("control.captureMetallicEnvironmentDiagnostic", codec::encode(request));
    if (id == 0) return R::Err(E::Unavailable);
    const auto envelope = state_->awaitResponse(id);
    const auto* result = envelope ? envelope->find("result") : nullptr;
    if (result && !envelope->find("error") && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto pair = codec::decodeMetallicEnvironmentDiagnosticTriplet(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = result->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
      state_->fail(RemoteError::ProtocolError);
    }
    return R::Err(E::OutcomeUnknown);
  }

  atlantis::connection::NormalRoughnessDiagnosticResult captureNormalRoughnessDiagnostic(
      const atlantis::connection::NormalRoughnessDiagnosticRequest& request) override {
    using R = atlantis::connection::NormalRoughnessDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsNormalRoughnessDiagnosticCapture) return R::Err(E::Unsupported);
    const auto wire = state_->call("control.captureNormalRoughnessDiagnostic", codec::encode(request));
    if (!wire) return R::Err(E::CaptureFailed);
    if (wire->isObject() && wire->asObject().size() == 1) {
      if (const auto* ok = wire->find("ok"))
        if (auto pair = codec::decodeNormalRoughnessDiagnosticTriplet(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = wire->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::CaptureFailed);
  }
  atlantis::connection::RenderLookCaptureResult captureRenderLook(
      const atlantis::connection::RenderLookCaptureRequest& request) override {
    using R = atlantis::connection::RenderLookCaptureResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    const auto capabilities = status();
    if (!capabilities.supportsRenderLookCapture ||
        (request.extent != atlantis::connection::RenderLookExtent{} && !capabilities.supportsRenderLookCaptureExtent))
      return R::Err(E::Unsupported);
    const auto wire = state_->call("control.captureRenderLook", codec::encode(request));
    if (!wire || !wire->isObject() || wire->asObject().size() != 1) return R::Err(E::CaptureFailed);
    if (const auto* ok = wire->find("ok"))
      if (auto pair = codec::decodeRenderLookCapturedPair(*ok, request)) return R::Ok(std::move(*pair));
    if (const auto* err = wire->find("err"))
      if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::CaptureFailed);
  }
  void resume() override { (void)state_->call("control.resume"); }
  void step(atlantis::connection::StepRequest request,
            std::function<void(atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>)>
                done) override {
    using ResultT = atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>;
    Value params = Value::object();
    params.set("request", codec::encode(request));
    const auto result = state_->call("control.step", std::move(params));
    const auto decoded = result ? decodeInBand<atlantis::connection::FrameReport, atlantis::connection::ControlError>(
                                      *result, &codec::decodeFrameReport, &codec::decodeControlError)
                                : std::nullopt;
    if (!decoded) {
      state_->fail(RemoteError::ProtocolError);
      done(ResultT::Err(atlantis::connection::ControlError::Stopped));
      return;
    }
    done(*decoded);
  }
  void captureRenderDoc(atlantis::connection::RenderDocCaptureRequest request,
                        std::function<void(atlantis::connection::RenderDocCaptureResult)> done) override {
    using ResultT = atlantis::connection::RenderDocCaptureResult;
    using E = atlantis::connection::RenderDocCaptureError;
    Value params = Value::object();
    params.set("request", codec::encode(request));
    const auto envelope = state_->awaitResponse(state_->send("control.captureRenderDoc", std::move(params)));
    if (!envelope) {
      done(ResultT::Err(E::Stopped));
      return;
    }
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString() &&
          code->asString() == "BadRequest" && message->asString() == "unknown method control.captureRenderDoc") {
        done(ResultT::Err(E::Unsupported));
        return;
      }
      done(ResultT::Err(E::InvalidRequest));
      return;
    }
    const auto decoded = result
        ? decodeInBand<atlantis::connection::RenderDocCaptureReport, E>(
              *result, &codec::decodeRenderDocCaptureReport, &codec::decodeRenderDocCaptureError)
        : std::nullopt;
    if (!decoded) {
      state_->fail(RemoteError::ProtocolError);
      done(ResultT::Err(E::Stopped));
      return;
    }
    done(*decoded);
  }
  atlantis::connection::DiagnosticBatch diagnostics(std::uint64_t afterSequence, std::size_t max) override {
    Value params = Value::object();
    params.set("after", Value::number(afterSequence));
    params.set("max", Value::number(static_cast<std::uint64_t>(max)));
    const auto result = state_->call("control.diagnostics", std::move(params));
    const auto batch = result ? codec::decodeDiagnosticBatch(*result) : std::nullopt;
    if (!batch) {
      state_->fail(RemoteError::ProtocolError);
      return {};
    }
    return *batch;
  }
  // Spec 0064 / ADR-0128 D1, D2.
  void setViewportCamera(std::optional<atlantis::connection::ViewportCamera> camera) override {
    Value params = Value::object();
    params.set("camera", camera.has_value() ? codec::encode(*camera) : Value());
    (void)state_->call("control.setViewportCamera", std::move(params));
  }
  connection::PlaytestResult playtestView(const connection::PlaytestRequest& request,
                                         std::uint64_t) override {
    using R = connection::PlaytestResult;
    using E = connection::PlaytestError;
    constexpr std::string_view method = "control.playtestView";
    const auto envelope = state_->awaitResponse(state_->send(method, codec::encode(request)));
    if (!envelope) return R::Err(state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure);
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString())
        return R::Err(code->asString() == "BadRequest" && message->asString() == "unknown method control.playtestView"
                          ? E::Unsupported : E::RpcFailure);
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (const auto status = codec::decodePlaytestStatus(*ok)) return R::Ok(*status);
      if (const auto* err = result->find("err"))
        if (const auto failure = codec::decodePlaytestError(*err)) return R::Err(*failure);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::ProtocolFailure);
  }

  atlantis::connection::ViewportVisibilityResult viewportVisibility() override {
    return requestViewport<atlantis::connection::ViewportVisibilityResult>(
        "control.viewportVisibility", Value::object(), codec::decodeViewportVisibility);
  }

  atlantis::connection::ViewportVisibilityResult setViewportVisibility(atlantis::connection::ViewportStamp stamp,
      std::optional<atlantis::connection::ViewportPolicy> policy) override {
    using R = atlantis::connection::ViewportVisibilityResult;
    if (policy) {
      if (const auto error = atlantis::connection::validateViewportPolicy(*policy)) return R::Err({*error});
    }
    auto params = codec::encode(stamp);
    params.set("policy", policy ? codec::encode(*policy) : Value{});
    return requestViewport<R>("control.setViewportVisibility", std::move(params), [stamp, &policy](const auto& value) {
      auto result = codec::decodeViewportVisibility(value);
      if (!result || result->stamp.sceneGeneration != stamp.sceneGeneration || result->policy != policy ||
          result->owner != (policy ? atlantis::connection::ViewportOwner::Caller : atlantis::connection::ViewportOwner::None) ||
          result->stamp.revision < stamp.revision || (policy && result->stamp.revision == stamp.revision))
        return decltype(result){};
      return result;
    });
  }

  atlantis::connection::ViewportPickResult pickViewport(atlantis::connection::ViewportStamp stamp,
      atlantis::connection::ViewportPickKind kind, std::span<const atlantis::connection::Ray> rays) override {
    using namespace atlantis::connection;
    if (rays.empty() || rays.size() > (kind == ViewportPickKind::Alignment ? 2u : 1u) ||
        !std::ranges::all_of(rays, validAlignmentRay)) return ViewportPickResult::Err({ViewportVisibilityError::InvalidRequest});
    auto params = codec::encode(stamp);
    params.set("kind", Value::string(kind == ViewportPickKind::Alignment ? "Alignment" : "Selection"));
    auto items = Value::array();
    for (const auto& ray : rays) items.push(codec::encode(ray));
    params.set("rays", std::move(items));
    return requestViewport<ViewportPickResult>("control.pickViewport", std::move(params),
        [&](const auto& v) { return codec::decodeViewportPick(v, stamp, kind, rays); },
        kind == ViewportPickKind::Alignment ? rays.size() : 0);
  }

  atlantis::connection::ViewportRectangleResult pickViewportRectangle(
      const atlantis::connection::ViewportRectangleRequest& request) override {
    using namespace atlantis::connection;
    if (!request.valid()) return ViewportRectangleResult::Err({ViewportVisibilityError::InvalidRequest});
    return requestViewport<ViewportRectangleResult>("control.pickViewportRectangle", codec::encode(request),
        [&](const auto& value) { return codec::decodeViewportRectanglePick(value, request); });
  }

  atlantis::connection::MaterialBindingPickResult pickMaterialBinding(
      const atlantis::connection::MaterialBindingPickRequest& request) override {
    using R = atlantis::connection::MaterialBindingPickResult;
    using E = atlantis::connection::MaterialBindingPickError;
    if (!atlantis::connection::validMaterialBindingPick(request)) return R::Err(E::InvalidRequest);
    const auto envelope = state_->awaitResponse(state_->send("control.pickMaterialBinding", codec::encode(request)));
    if (!envelope) return R::Err(state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure);
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString())
        return R::Err(code->asString() == "BadRequest" && message->asString() == "unknown method control.pickMaterialBinding"
            ? E::Unsupported : E::RpcFailure);
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto decoded = codec::decodeMaterialBindingPick(*ok, request)) return R::Ok(std::move(*decoded));
      if (const auto* err = result->find("err"))
        if (const auto refusal = codec::decodeMaterialBindingPickError(*err)) return R::Err(*refusal);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::ProtocolFailure);
  }

  atlantis::connection::AlignmentFacesResult pickAlignmentFaces(
      std::span<const atlantis::connection::Ray> rays) override {
    using R = atlantis::connection::AlignmentFacesResult;
    using E = atlantis::connection::AlignmentFaceError;
    if (rays.empty() || rays.size() > atlantis::connection::kAlignmentRayLimit ||
        !std::ranges::all_of(rays, atlantis::connection::validAlignmentRay)) return R::Err({E::InvalidRequest});
    auto params = Value::object();
    auto items = Value::array();
    for (const auto& ray : rays) items.push(codec::encode(ray));
    params.set("rays", std::move(items));
    const auto envelope = state_->awaitResponse(state_->send("control.pickAlignmentFaces", std::move(params)));
    if (!envelope)
      return R::Err({state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure});
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString())
        return R::Err({code->asString() == "BadRequest" && message->asString() == "unknown method control.pickAlignmentFaces"
            ? E::Unsupported : E::RpcFailure});
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto decoded = codec::decodeAlignmentFaces(*ok, rays)) return R::Ok(std::move(*decoded));
      if (const auto* err = result->find("err"))
        if (const auto refusal = codec::decodeAlignmentFaceFailure(*err, rays.size())) return R::Err(*refusal);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err({E::ProtocolFailure});
  }
  atlantis::connection::ViewportNavigationResult viewportNavigation(
      std::span<const atlantis::asset_system::EntityGuid> targets) override {
    using ResultT = atlantis::connection::ViewportNavigationResult;
    using Error = atlantis::connection::ViewportNavigationError;
    if (!atlantis::connection::validViewportNavigationTargets(targets)) return ResultT::Err({Error::InvalidRequest});
    Value params = Value::object();
    Value items = Value::array();
    for (const auto& target : targets) items.push(codec::encodeEntity(target));
    params.set("targets", std::move(items));
    const auto envelope = state_->awaitResponse(state_->send("control.viewportNavigation", std::move(params)));
    if (!envelope) {
      return ResultT::Err({state_->failure == RemoteError::ProtocolError ? Error::ProtocolFailure : Error::TransportFailure});
    }
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString()) {
        return ResultT::Err({code->asString() == "BadRequest" && message->asString() == "unknown method control.viewportNavigation"
                                ? Error::Unsupported : Error::RpcFailure});
      }
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok")) {
        const auto value = codec::decodeViewportNavigation(*ok);
        if (value && std::ranges::equal(targets, value->bounds, {}, std::identity{}, &atlantis::connection::ViewportBounds::entity)) {
          return ResultT::Ok(*value);
        }
      }
      if (const auto* err = result->find("err")) {
        const auto failure = codec::decodeViewportNavigationFailure(*err);
        if (failure && (!failure->target || std::ranges::find(targets, *failure->target) != targets.end())) {
          return ResultT::Err(*failure);
        }
      }
    }
    state_->fail(RemoteError::ProtocolError);
    return ResultT::Err({Error::ProtocolFailure});
  }
  // Spec 0066 / ADR-0132 D2.
  atlantis::Result<std::monostate, atlantis::connection::ControlError> setViewportOverlay(
      std::optional<atlantis::connection::ViewportOverlay> overlay) override {
    using ResultT = atlantis::Result<std::monostate, atlantis::connection::ControlError>;
    Value params = Value::object();
    params.set("overlay", overlay.has_value() ? codec::encode(*overlay) : Value());
    const auto result = state_->call("control.setViewportOverlay", std::move(params));
    if (result) {
      if (const Value* ok = result->find("ok"); ok != nullptr && ok->isNull()) return ResultT::Ok(std::monostate{});
      if (const Value* err = result->find("err"); err != nullptr) {
        if (const auto error = codec::decodeControlError(*err)) return ResultT::Err(*error);
      }
    }
    state_->fail(RemoteError::ProtocolError);
    return ResultT::Err(atlantis::connection::ControlError::Stopped);
  }
  atlantis::Result<std::optional<atlantis::connection::RayHit>, atlantis::connection::ControlError> raycast(
      const atlantis::connection::Ray& ray) override {
    using ResultT = atlantis::Result<std::optional<atlantis::connection::RayHit>, atlantis::connection::ControlError>;
    Value params = Value::object();
    params.set("ray", codec::encode(ray));
    const auto result = state_->call("control.raycast", std::move(params));
    if (result) {
      if (const Value* ok = result->find("ok"); ok != nullptr) {
        if (ok->isNull()) return ResultT::Ok(std::nullopt);
        if (const auto hit = codec::decodeRayHit(*ok)) return ResultT::Ok(*hit);
      } else if (const Value* err = result->find("err"); err != nullptr) {
        if (const auto error = codec::decodeControlError(*err)) return ResultT::Err(*error);
      }
    }
    state_->fail(RemoteError::ProtocolError);
    return ResultT::Err(atlantis::connection::ControlError::Stopped);
  }
  connection::GiStateResult giState() override {
    return callGiControl("control.giState", Value::object());
  }
  connection::GiStateResult setGiView(const connection::SetGiViewRequest& request) override {
    Value params = Value::object();
    params.set("request", codec::encode(request));
    return callGiControl("control.setGiView", std::move(params));
  }

 private:
  connection::GiStateResult callGiControl(std::string_view method, Value params) {
    using R = connection::GiStateResult;
    using E = connection::GiControlError;
    const auto envelope = state_->awaitResponse(state_->send(method, std::move(params)));
    if (!envelope) return R::Err(E::Stopped);
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString() &&
          code->asString() == "BadRequest" && message->asString() == "unknown method " + std::string(method)) {
        return R::Err(E::Unsupported);
      }
      return R::Err(E::InvalidRequest);
    }
    const auto decoded = result
        ? decodeInBand<connection::GiState, E>(*result, &codec::decodeGiState, &codec::decodeGiControlError)
        : std::nullopt;
    if (!decoded) {
      state_->fail(RemoteError::ProtocolError);
      return R::Err(E::Stopped);
    }
    return *decoded;
  }
  template <typename R, typename Decode>
  R requestViewport(std::string_view method, Value params, Decode decode, std::size_t rayCount = 0) {
    using E = atlantis::connection::ViewportVisibilityError;
    const auto envelope = state_->awaitResponse(state_->send(method, std::move(params)));
    if (!envelope) return R::Err({state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure});
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString())
        return R::Err({code->asString() == "BadRequest" && message->asString() == "unknown method " + std::string(method)
            ? E::Unsupported : E::RpcFailure});
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto value = decode(*ok)) return R::Ok(std::move(*value));
      if (const auto* err = result->find("err"))
        if (const auto refusal = codec::decodeViewportVisibilityFailure(*err, rayCount)) return R::Err(*refusal);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err({E::ProtocolFailure});
  }

  RemoteSession::State* state_;
};


}  // namespace

namespace detail {

std::unique_ptr<atlantis::connection::RuntimeControl> makeRemoteControl(RemoteSession::State& state) {
  return std::make_unique<RemoteControl>(state);
}

}  // namespace detail

}  // namespace atlantis::remote
