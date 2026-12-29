#include "codec_detail.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <type_traits>
#include <utility>
#include <variant>

namespace atlantis::remote::codec {

using namespace detail;

// Plan 0055 M3: RuntimeControl's value types (P5, P6).

namespace {

constexpr std::array kControlErrors = {
    connection::ControlError::InvalidRequest,
    connection::ControlError::NotRendering,
    connection::ControlError::CaptureFailed,
    connection::ControlError::Stopped,
    connection::ControlError::NoGeometry,
};

constexpr std::array kSeverities = {
    connection::DiagnosticSeverity::Warning,
    connection::DiagnosticSeverity::Error,
    connection::DiagnosticSeverity::Fatal,
};

}  // namespace

Value encodeControlError(connection::ControlError error) {
  return Value::string(std::string(connection::toString(error)));
}

std::optional<connection::ControlError> decodeControlError(const Value& value) {
  if (!value.isString()) return std::nullopt;
  for (const connection::ControlError error : kControlErrors) {
    if (value.asString() == connection::toString(error)) return error;
  }
  return std::nullopt;
}

Value encode(const connection::RuntimeStatus& status) {
  Value out = Value::object();
  out.set("paused", Value::boolean(status.paused));
  out.set("frame", Value::number(status.frame));
  out.set("scene", encodeAsset(status.scene));
  out.set("sceneGeneration", Value::number(status.sceneGeneration));  // Plan 0065 P4 (ADR-0131 D5)
  if (status.supportsRenderLookCapture) out.set("supportsRenderLookCapture", Value::boolean(true));
  if (status.supportsRenderLookCaptureExtent) out.set("supportsRenderLookCaptureExtent", Value::boolean(true));
  if (status.supportsMaterialDiagnosticCapture) out.set("supportsMaterialDiagnosticCapture", Value::boolean(true));
  if (status.supportsDirectionalShadowDiagnosticCapture)
    out.set("supportsDirectionalShadowDiagnosticCapture", Value::boolean(true));
  if (status.sceneBlackSkyBackground) out.set("sceneSkyBackground", encodeSky(*status.sceneBlackSkyBackground));
  if (status.sceneEnvironment) {
    auto environment = Value::object();
    environment.set("enabled", Value::boolean(status.sceneEnvironment->enabled));
    environment.set("asset", encodeEnvironmentChoice({status.sceneEnvironment->asset}));
    out.set("sceneEnvironment", std::move(environment));
  }
  if (status.supportsNormalRoughnessDiagnosticCapture)
    out.set("supportsNormalRoughnessDiagnosticCapture", Value::boolean(true));
  if (status.supportsGlassDiagnosticCapture) out.set("supportsGlassDiagnosticCapture", Value::boolean(true));
  if (status.supportsViewportRectanglePick) out.set("supportsViewportRectanglePick", Value::boolean(true));
  if (status.supportsMetallicEnvironmentDiagnosticCapture)
    out.set("supportsMetallicEnvironmentDiagnosticCapture", Value::boolean(true));
  if (status.renderDocAttached) out.set("renderDocAttached", Value::boolean(true));
  if (status.supportsGiDebugView) out.set("supportsGiDebugView", Value::boolean(true));
  return out;
}

std::optional<connection::RuntimeStatus> decodeStatus(const Value& value) {
  const Value* paused = member(value, "paused");
  const Value* frame = member(value, "frame");
  const Value* scene = member(value, "scene");
  if (paused == nullptr || !paused->isBool() || frame == nullptr || scene == nullptr) return std::nullopt;
  const auto f = decodeUInt64(*frame);
  const auto s = decodeAsset(*scene);
  if (!f || !s) return std::nullopt;
  // Plan 0065 P4: absent from a Runtime older than the reload; its World never changes.
  std::uint64_t generation = 0;
  if (const Value* g = member(value, "sceneGeneration")) {
    const auto decoded = decodeUInt64(*g);
    if (!decoded) return std::nullopt;
    generation = *decoded;
  }
  const auto* renderLook = value.find("supportsRenderLookCapture");
  const auto* extent = value.find("supportsRenderLookCaptureExtent");
  const auto* diagnostic = value.find("supportsMaterialDiagnosticCapture");
  const auto* shadow = value.find("supportsDirectionalShadowDiagnosticCapture");
  std::optional<connection::EffectiveSceneEnvironment> environment;
  if (const auto* field = value.find("sceneEnvironment")) {
    const auto* enabled = field->find("enabled");
    const auto* asset = field->find("asset");
    const auto choice = asset ? decodeEnvironmentChoice(*asset) : std::nullopt;
    if (!field->isObject() || field->asObject().size() != 2 || !enabled || !enabled->isBool() ||
        !choice || (!enabled->asBool() && choice->asset)) return std::nullopt;
    environment = connection::EffectiveSceneEnvironment{enabled->asBool(), choice->asset};
  }
  const auto* normalRoughness = value.find("supportsNormalRoughnessDiagnosticCapture");
  const auto* glass = value.find("supportsGlassDiagnosticCapture");
  const auto* metallicEnvironment = value.find("supportsMetallicEnvironmentDiagnosticCapture");
  const auto* rectangle = value.find("supportsViewportRectanglePick");
  const auto* sky = value.find("sceneSkyBackground");
  if (sky && !decodeSky(sky)) return std::nullopt;
  const auto* renderDoc = value.find("renderDocAttached");
  const auto* giDebug = value.find("supportsGiDebugView");
  return connection::RuntimeStatus{paused->asBool(), *f, *s, generation,
                                   renderLook && renderLook->isBool() && renderLook->asBool(),
                                   extent && extent->isBool() && extent->asBool(),
                                   diagnostic && diagnostic->isBool() && diagnostic->asBool(),
                                   shadow && shadow->isBool() && shadow->asBool(), environment,
                                   normalRoughness && normalRoughness->isBool() && normalRoughness->asBool(),
                                   glass && glass->isBool() && glass->asBool(),
                                   metallicEnvironment && metallicEnvironment->isBool() && metallicEnvironment->asBool(),
                                   rectangle && rectangle->isBool() && rectangle->asBool(),
                                   renderDoc && renderDoc->isBool() && renderDoc->asBool(), decodeSky(sky),
                                   giDebug && giDebug->isBool() && giDebug->asBool()};
}

namespace {

Value encodeDiagnosticTarget(const connection::MaterialDiagnosticTarget& target) {
  Value result = Value::object();
  result.set("entity", encodeEntity(target.entity));
  result.set("mesh", encodeAsset(target.mesh));
  result.set("material", encodeAsset(target.material));
  return result;
}

template<class Request>
Value encodeMaterialDiagnosticRequest(const Request& request) {
  Value out = Value::object(), extent = Value::object(), outputs = Value::array();
  out.set("document", encode(request.document));
  out.set("applyId", Value::string(authoring::toString(request.apply)));
  out.set("generation", Value::number(request.generation));
  out.set("camera", encode(request.camera));
  extent.set("width", Value::number(static_cast<std::uint64_t>(request.extent.width)));
  extent.set("height", Value::number(static_cast<std::uint64_t>(request.extent.height)));
  out.set("extent", std::move(extent));
  out.set("target", encodeDiagnosticTarget(request.target));
  for (const auto& path : request.paths) outputs.push(Value::string(path));
  out.set("outputs", std::move(outputs));
  if (request.viewport) out.set("viewport", encode(*request.viewport));
  return out;
}

template<class Request>
std::optional<Request> decodeMaterialDiagnosticRequestOf(const Value& value) {
  using Paths = decltype(Request::paths);
  constexpr auto count = std::tuple_size_v<Paths>;
  const auto* viewport = value.find("viewport");
  if (!value.isObject() || value.asObject().size() != (viewport ? 8u : 7u)) return {};
  const auto* document = value.find("document");
  const auto* apply = value.find("applyId");
  const auto* generation = value.find("generation");
  const auto* camera = value.find("camera");
  const auto* extent = value.find("extent");
  const auto* target = value.find("target");
  const auto* outputs = value.find("outputs");
  if (!document || !apply || !apply->isString() || !generation || !camera || !extent ||
      !extent->isObject() || extent->asObject().size() != 2 || !target ||
      !target->isObject() || target->asObject().size() != 3 || !outputs ||
      !outputs->isArray() || outputs->asArray().size() != count) return {};
  const auto d = decodeDocumentToken(*document);
  const auto a = authoring::parseApplyId(apply->asString());
  const auto g = decodeUInt64(*generation);
  const auto c = decodeViewportCamera(*camera);
  const auto* w = extent->find("width");
  const auto* h = extent->find("height");
  const auto width = w ? decodeUInt64(*w) : std::nullopt;
  const auto height = h ? decodeUInt64(*h) : std::nullopt;
  const auto* entity = target->find("entity");
  const auto* mesh = target->find("mesh");
  const auto* material = target->find("material");
  const auto e = entity ? decodeEntity(*entity) : std::nullopt;
  const auto m = mesh ? decodeAsset(*mesh) : std::nullopt;
  const auto materialId = material ? decodeAsset(*material) : std::nullopt;
  const auto stamp = viewport ? decodeViewportStamp(*viewport) : std::nullopt;
  if (!d || a.isErr() || !g || !c || !width || !height || *width > 1920 || *height > 1920 ||
      !e || *e == EntityGuid{} || !m || *m == AssetGuid{} || !materialId || *materialId == AssetGuid{} ||
      (viewport && (!stamp || stamp->sceneGeneration != *g))) return {};
  connection::RenderLookExtent size{static_cast<std::uint32_t>(*width), static_cast<std::uint32_t>(*height)};
  if (!size.valid()) return {};
  Paths paths;
  for (std::size_t i = 0; i < paths.size(); ++i) {
    const auto& entry = outputs->asArray()[i];
    if (!entry.isString()) return {};
    paths[i] = entry.asString();
  }
  return Request{*d, a.value(), *g, *c, size, {*e, *m, *materialId}, std::move(paths), stamp};
}

}  // namespace

Value encode(const connection::MaterialDiagnosticRequest& request) {
  return encodeMaterialDiagnosticRequest(request);
}
Value encode(const connection::NormalRoughnessDiagnosticRequest& request) {
  return encodeMaterialDiagnosticRequest(request);
}
Value encode(const connection::MetallicEnvironmentDiagnosticRequest& request) {
  return encodeMaterialDiagnosticRequest(request);
}
std::optional<connection::MaterialDiagnosticRequest> decodeMaterialDiagnosticRequest(const Value& value) {
  return decodeMaterialDiagnosticRequestOf<connection::MaterialDiagnosticRequest>(value);
}
std::optional<connection::NormalRoughnessDiagnosticRequest> decodeNormalRoughnessDiagnosticRequest(const Value& value) {
  return decodeMaterialDiagnosticRequestOf<connection::NormalRoughnessDiagnosticRequest>(value);
}
std::optional<connection::MetallicEnvironmentDiagnosticRequest> decodeMetallicEnvironmentDiagnosticRequest(const Value& value) {
  return decodeMaterialDiagnosticRequestOf<connection::MetallicEnvironmentDiagnosticRequest>(value);
}

Value encode(const connection::MaterialDiagnosticPair& pair) {
  Value out = Value::object(), captures = Value::array();
  out.set("document", encode(pair.document));
  out.set("applyId", Value::string(authoring::toString(pair.apply)));
  out.set("generation", Value::number(pair.generation));
  out.set("target", encodeDiagnosticTarget(pair.target));
  out.set("texture", encodeAsset(pair.texture));
  out.set("factor", encodeFloats(pair.factor));
  for (std::size_t i = 0; i < pair.frames.size(); ++i) {
    Value entry = Value::object();
    entry.set("role", Value::string(i == 0 ? "normal" : "baseColor"));
    entry.set("capture", encode(connection::FrameReport{0, false, pair.frames[i], pair.images[i]}));
    captures.push(std::move(entry));
  }
  out.set("captures", std::move(captures));
  return out;
}

std::optional<connection::MaterialDiagnosticPair> decodeMaterialDiagnosticPair(
    const Value& value, const connection::MaterialDiagnosticRequest& request) {
  if (!value.isObject() || value.asObject().size() != 7) return {};
  const auto* document = value.find("document");
  const auto* apply = value.find("applyId");
  const auto* generation = value.find("generation");
  const auto* target = value.find("target");
  const auto* texture = value.find("texture");
  const auto* factor = value.find("factor");
  const auto* captures = value.find("captures");
  const auto t = texture ? decodeAsset(*texture) : std::nullopt;
  if (!document || decodeDocumentToken(*document) != request.document ||
      !apply || !apply->isString() || apply->asString() != authoring::toString(request.apply) ||
      !generation || decodeUInt64(*generation) != request.generation ||
      !target || *target != encodeDiagnosticTarget(request.target) || !t || *t == AssetGuid{} ||
      !factor || !factor->isArray() || factor->asArray().size() != 3 ||
      !captures || !captures->isArray() || captures->asArray().size() != 2) return {};
  connection::MaterialDiagnosticPair result{request.document, request.apply, request.generation, request.target, *t, {}, {}, {}};
  for (std::size_t i = 0; i < result.factor.size(); ++i) {
    const auto component = decodeFloat(factor->asArray()[i]);
    if (!component || !std::isfinite(*component) || *component < 0 || *component > 1) return {};
    result.factor[i] = *component;
  }
  for (std::size_t i = 0; i < result.frames.size(); ++i) {
    const auto& entry = captures->asArray()[i];
    const auto* role = entry.find("role");
    const auto* capture = entry.find("capture");
    if (!entry.isObject() || entry.asObject().size() != 2 || !role || !role->isString() ||
        role->asString() != (i == 0 ? "normal" : "baseColor") || !capture) return {};
    auto report = decodeFrameReport(*capture);
    if (!report || report->frame != 0 || report->applied || !report->image ||
        report->image->path != request.paths[i] || report->image->width != request.extent.width ||
        report->image->height != request.extent.height) return {};
    result.frames[i] = std::move(report->data);
    result.images[i] = std::move(*report->image);
  }
  if (result.frames[0].view != result.frames[1].view || result.frames[0].projection != result.frames[1].projection) return {};
  return result;
}

Value encode(const connection::GlassObservation& observation) {
  Value out = Value::object(), extent = Value::object(), pixel = Value::array();
  out.set("document", encode(observation.document));
  out.set("applyId", Value::string(authoring::toString(observation.apply)));
  out.set("generation", Value::number(observation.generation));
  out.set("camera", encode(observation.camera));
  extent.set("width", Value::number(static_cast<std::uint64_t>(observation.extent.width)));
  extent.set("height", Value::number(static_cast<std::uint64_t>(observation.extent.height)));
  out.set("extent", std::move(extent));
  for (auto coordinate : observation.pixel) pixel.push(Value::number(static_cast<std::uint64_t>(coordinate)));
  out.set("pixel", std::move(pixel));
  if (observation.viewport) out.set("viewport", encode(*observation.viewport));
  return out;
}

std::optional<connection::GlassObservation> decodeGlassObservation(const Value& value) {
  const auto* viewport = value.find("viewport");
  if (!value.isObject() || value.asObject().size() != (viewport ? 7u : 6u)) return {};
  const auto* document = value.find("document");
  const auto* apply = value.find("applyId");
  const auto* generation = value.find("generation");
  const auto* camera = value.find("camera");
  const auto* extent = value.find("extent");
  const auto* pixel = value.find("pixel");
  if (!document || !document->isObject() || document->asObject().size() != 2 ||
      !apply || !apply->isString() || !generation || !camera || !camera->isObject() || camera->asObject().size() != 4 ||
      !extent || !extent->isObject() || extent->asObject().size() != 2 ||
      !pixel || !pixel->isArray() || pixel->asArray().size() != 2) return {};
  const auto d = decodeDocumentToken(*document);
  const auto a = authoring::parseApplyId(apply->asString());
  const auto g = decodeUInt64(*generation);
  const auto c = decodeViewportCamera(*camera);
  const auto* width = extent->find("width");
  const auto* height = extent->find("height");
  const auto w = width ? decodeUInt64(*width) : std::nullopt;
  const auto h = height ? decodeUInt64(*height) : std::nullopt;
  const auto x = decodeUInt64(pixel->asArray()[0]), y = decodeUInt64(pixel->asArray()[1]);
  const auto stamp = viewport ? decodeViewportStamp(*viewport) : std::nullopt;
  if (!d || a.isErr() || !g || !c || !w || !h || *w > 1920 || *h > 1920 ||
      !x || !y || *x >= *w || *y >= *h || (viewport && !stamp)) return {};
  connection::GlassObservation observation{*d, a.value(), *g, *c,
      {static_cast<std::uint32_t>(*w), static_cast<std::uint32_t>(*h)},
      {static_cast<std::uint32_t>(*x), static_cast<std::uint32_t>(*y)}, stamp};
  return observation.valid() ? std::optional(observation) : std::nullopt;
}

namespace {
bool isStringMember(const Value& value, std::string_view key, std::string_view expected) {
  const auto* field = value.find(key);
  return field && field->isString() && field->asString() == expected;
}

Value encodeGlassTarget(const connection::MaterialDiagnosticTarget& target) {
  auto value = encodeDiagnosticTarget(target);
  value.set("slot", Value::string(std::string(connection::kMaterialBindingSlot)));
  return value;
}

std::optional<connection::MaterialDiagnosticTarget> decodeGlassTarget(const Value& value) {
  if (!value.isObject() || value.asObject().size() != 4 ||
      !isStringMember(value, "slot", connection::kMaterialBindingSlot)) return {};
  const auto* entity = value.find("entity");
  const auto* mesh = value.find("mesh");
  const auto* material = value.find("material");
  const auto e = entity ? decodeEntity(*entity) : std::nullopt;
  const auto m = mesh ? decodeAsset(*mesh) : std::nullopt;
  const auto t = material ? decodeAsset(*material) : std::nullopt;
  if (!e || *e == EntityGuid{} || !m || *m == AssetGuid{} || !t || *t == AssetGuid{}) return {};
  return connection::MaterialDiagnosticTarget{*e, *m, *t};
}
}  // namespace

Value encode(const connection::GlassBindingPick& pick) {
  auto out = Value::object();
  out.set("observation", encode(pick.observation));
  out.set("target", encodeGlassTarget(pick.target));
  out.set("distance", Value::number(pick.distance));
  return out;
}

std::optional<connection::GlassBindingPick> decodeGlassBindingPick(
    const Value& value, const connection::GlassObservation& observation) {
  if (!value.isObject() || value.asObject().size() != 3) return {};
  const auto* stamp = value.find("observation");
  const auto* binding = value.find("target");
  const auto* distance = value.find("distance");
  const auto target = binding ? decodeGlassTarget(*binding) : std::nullopt;
  const auto hit = distance ? decodeFloat(*distance) : std::nullopt;
  if (!stamp || decodeGlassObservation(*stamp) != observation || !target || !hit ||
      !std::isfinite(*hit) || *hit < observation.camera.nearZ) return {};
  return connection::GlassBindingPick{observation, *target, *hit};
}

Value encode(const connection::GlassDiagnosticRequest& request) {
  auto out = Value::object(), outputs = Value::array();
  out.set("observation", encode(request.observation));
  out.set("target", encodeGlassTarget(request.target));
  for (const auto& path : request.paths) outputs.push(Value::string(path));
  out.set("outputs", std::move(outputs));
  return out;
}

std::optional<connection::GlassDiagnosticRequest> decodeGlassDiagnosticRequest(const Value& value) {
  if (!value.isObject() || value.asObject().size() != 3) return {};
  const auto* basis = value.find("observation");
  const auto* binding = value.find("target");
  const auto* outputs = value.find("outputs");
  const auto observation = basis ? decodeGlassObservation(*basis) : std::nullopt;
  const auto target = binding ? decodeGlassTarget(*binding) : std::nullopt;
  if (!observation || !target || !outputs || !outputs->isArray() || outputs->asArray().size() != 2 ||
      !outputs->asArray()[0].isString() || !outputs->asArray()[1].isString()) return {};
  return connection::GlassDiagnosticRequest{*observation, *target,
      {outputs->asArray()[0].asString(), outputs->asArray()[1].asString()}};
}

Value encode(const connection::GlassDiagnosticPair& pair) {
  auto out = Value::object(), captures = Value::array();
  out.set("observation", encode(pair.observation));
  out.set("target", encodeGlassTarget(pair.target));
  out.set("baseColorTexture", encodeAsset(pair.baseColorTexture));
  out.set("alphaMode", Value::string("Blend"));
  out.set("factorAlpha", Value::number(pair.factorAlpha));
  for (std::size_t i = 0; i < pair.frames.size(); ++i) {
    auto entry = Value::object();
    entry.set("role", Value::string(i == 0 ? "normal" : "blendAlpha"));
    entry.set("capture", encode(connection::FrameReport{0, false, pair.frames[i], pair.images[i]}));
    captures.push(std::move(entry));
  }
  out.set("captures", std::move(captures));
  return out;
}

std::optional<connection::GlassDiagnosticPair> decodeGlassDiagnosticPair(
    const Value& value, const connection::GlassDiagnosticRequest& request) {
  if (!value.isObject() || value.asObject().size() != 6 || !isStringMember(value, "alphaMode", "Blend")) return {};
  const auto* observation = value.find("observation");
  const auto* binding = value.find("target");
  const auto* texture = value.find("baseColorTexture");
  const auto* factor = value.find("factorAlpha");
  const auto* captures = value.find("captures");
  const auto t = texture ? decodeAsset(*texture) : std::nullopt;
  const auto f = factor ? decodeFloat(*factor) : std::nullopt;
  if (!observation || decodeGlassObservation(*observation) != request.observation ||
      !binding || decodeGlassTarget(*binding) != request.target || !t || *t == AssetGuid{} ||
      !f || !std::isfinite(*f) || *f < 0 || *f > 1 ||
      !captures || !captures->isArray() || captures->asArray().size() != 2) return {};
  connection::GlassDiagnosticPair result{request.observation, request.target, *t, *f, {}, {}};
  for (std::size_t i = 0; i < result.frames.size(); ++i) {
    const auto& entry = captures->asArray()[i];
    const auto* capture = entry.find("capture");
    if (!entry.isObject() || entry.asObject().size() != 2 ||
        !isStringMember(entry, "role", i == 0 ? "normal" : "blendAlpha") || !capture) return {};
    auto report = decodeFrameReport(*capture);
    if (!report || report->frame != 0 || report->applied || !report->image ||
        report->image->path != request.paths[i] || report->image->width != request.observation.extent.width ||
        report->image->height != request.observation.extent.height) return {};
    result.frames[i] = std::move(report->data);
    result.images[i] = std::move(*report->image);
  }
  if (result.frames[0].view != result.frames[1].view || result.frames[0].projection != result.frames[1].projection)
    return {};
  return result;
}

Value encode(const connection::NormalRoughnessDiagnosticTriplet& result) {
  Value out = Value::object(), captures = Value::array();
  out.set("document", encode(result.document));
  out.set("applyId", Value::string(authoring::toString(result.apply)));
  out.set("generation", Value::number(result.generation));
  out.set("target", encodeDiagnosticTarget(result.target));
  out.set("normalMap", result.normalMap ? encodeAsset(*result.normalMap) : Value());
  out.set("packedMap", result.packedMap ? encodeAsset(*result.packedMap) : Value());
  out.set("roughnessFactor", Value::number(result.roughnessFactor));
  for (std::size_t i = 0; i < result.frames.size(); ++i) {
    Value entry = Value::object();
    entry.set("role", Value::string(std::string(connection::kNormalRoughnessRoles[i])));
    entry.set("capture", encode(connection::FrameReport{0, false, result.frames[i], result.images[i]}));
    captures.push(std::move(entry));
  }
  out.set("captures", std::move(captures));
  return out;
}

std::optional<connection::NormalRoughnessDiagnosticTriplet> decodeNormalRoughnessDiagnosticTriplet(
    const Value& value, const connection::NormalRoughnessDiagnosticRequest& request) {
  if (!value.isObject() || value.asObject().size() != 8) return {};
  const auto* document = value.find("document");
  const auto* apply = value.find("applyId");
  const auto* generation = value.find("generation");
  const auto* target = value.find("target");
  const auto* normalMap = value.find("normalMap");
  const auto* packedMap = value.find("packedMap");
  const auto* factor = value.find("roughnessFactor");
  const auto* captures = value.find("captures");
  if (!document || decodeDocumentToken(*document) != request.document ||
      !apply || !apply->isString() || apply->asString() != authoring::toString(request.apply) ||
      !generation || decodeUInt64(*generation) != request.generation ||
      !target || *target != encodeDiagnosticTarget(request.target) ||
      !normalMap || !packedMap || !factor ||
      !captures || !captures->isArray() || captures->asArray().size() != 3) return {};
  const auto n = normalMap->isNull() ? std::nullopt : decodeAsset(*normalMap);
  const auto p = packedMap->isNull() ? std::nullopt : decodeAsset(*packedMap);
  const auto r = decodeFloat(*factor);
  if ((!normalMap->isNull() && (!n || *n == AssetGuid{})) ||
      (!packedMap->isNull() && (!p || *p == AssetGuid{})) ||
      !r || !std::isfinite(*r) || *r < 0 || *r > 1) return {};
  connection::NormalRoughnessDiagnosticTriplet result{
      request.document, request.apply, request.generation, request.target, n, p, *r, {}, {}};
  for (std::size_t i = 0; i < result.frames.size(); ++i) {
    const auto& entry = captures->asArray()[i];
    const auto* role = entry.find("role");
    const auto* capture = entry.find("capture");
    if (!entry.isObject() || entry.asObject().size() != 2 || !role || !role->isString() ||
        role->asString() != connection::kNormalRoughnessRoles[i] || !capture) return {};
    auto report = decodeFrameReport(*capture);
    if (!report || report->frame != 0 || report->applied || !report->image ||
        report->image->path != request.paths[i] || report->image->width != request.extent.width ||
        report->image->height != request.extent.height ||
        (i != 0 && (report->data.view != result.frames[0].view ||
                    report->data.projection != result.frames[0].projection))) return {};
    result.frames[i] = std::move(report->data);
    result.images[i] = std::move(*report->image);
  }
  return result;
}

Value encode(const connection::MetallicEnvironmentDiagnosticTriplet& result) {
  Value out = Value::object(), captures = Value::array();
  out.set("document", encode(result.document));
  out.set("applyId", Value::string(authoring::toString(result.apply)));
  out.set("generation", Value::number(result.generation));
  out.set("target", encodeDiagnosticTarget(result.target));
  out.set("packedMap", result.packedMap ? encodeAsset(*result.packedMap) : Value());
  out.set("metallicFactor", Value::number(result.metallicFactor));
  auto environment = Value::object();
  environment.set("state", Value::string(result.usesEnvironmentSpecular ? "Ibl" : "NoEnvironment"));
  environment.set("asset", result.environmentAsset ? encodeAsset(*result.environmentAsset) : Value());
  out.set("environment", std::move(environment));
  for (std::size_t i = 0; i < result.frames.size(); ++i) {
    Value entry = Value::object();
    entry.set("role", Value::string(std::string(connection::kMetallicEnvironmentRoles[i])));
    entry.set("capture", encode(connection::FrameReport{0, false, result.frames[i], result.images[i]}));
    captures.push(std::move(entry));
  }
  out.set("captures", std::move(captures));
  return out;
}

std::optional<connection::MetallicEnvironmentDiagnosticTriplet> decodeMetallicEnvironmentDiagnosticTriplet(
    const Value& value, const connection::MetallicEnvironmentDiagnosticRequest& request) {
  if (!value.isObject() || value.asObject().size() != 8) return {};
  const auto* document = value.find("document");
  const auto* apply = value.find("applyId");
  const auto* generation = value.find("generation");
  const auto* target = value.find("target");
  const auto* environment = value.find("environment");
  const auto* packedMap = value.find("packedMap");
  const auto* factor = value.find("metallicFactor");
  const auto* captures = value.find("captures");
  if (!document || decodeDocumentToken(*document) != request.document ||
      !apply || !apply->isString() || apply->asString() != authoring::toString(request.apply) ||
      !generation || decodeUInt64(*generation) != request.generation ||
      !target || *target != encodeDiagnosticTarget(request.target) ||
      !environment || !environment->isObject() || environment->asObject().size() != 2 ||
      (!isStringMember(*environment, "state", "Ibl") && !isStringMember(*environment, "state", "NoEnvironment")) ||
      !packedMap || !factor ||
      !captures || !captures->isArray() || captures->asArray().size() != 3) return {};
  const auto* asset = environment->find("asset");
  if (!asset) return {};
  const auto env = asset->isNull() ? std::nullopt : decodeAsset(*asset);
  const auto p = packedMap->isNull() ? std::nullopt : decodeAsset(*packedMap);
  const auto r = decodeFloat(*factor);
  if ((!asset->isNull() && (!env || *env == AssetGuid{})) ||
      (!packedMap->isNull() && (!p || *p == AssetGuid{})) ||
      !r || !std::isfinite(*r) || *r < 0 || *r > 1) return {};
  connection::MetallicEnvironmentDiagnosticTriplet result{
      request.document, request.apply, request.generation, request.target, p, *r, isStringMember(*environment, "state", "Ibl"), env, {}, {}};
  for (std::size_t i = 0; i < result.frames.size(); ++i) {
    const auto& entry = captures->asArray()[i];
    const auto* role = entry.find("role");
    const auto* capture = entry.find("capture");
    if (!entry.isObject() || entry.asObject().size() != 2 || !role || !role->isString() ||
        role->asString() != connection::kMetallicEnvironmentRoles[i] || !capture) return {};
    auto report = decodeFrameReport(*capture);
    if (!report || report->frame != 0 || report->applied || !report->image ||
        report->image->path != request.paths[i] || report->image->width != request.extent.width ||
        report->image->height != request.extent.height ||
        (i != 0 && (report->data.view != result.frames[0].view ||
                    report->data.projection != result.frames[0].projection))) return {};
    result.frames[i] = std::move(report->data);
    result.images[i] = std::move(*report->image);
  }
  return result;
}

Value encode(const connection::DirectionalShadowDiagnosticRequest& request) {
  Value out = Value::object(), extent = Value::object(), outputs = Value::array();
  out.set("document", encode(request.document));
  out.set("applyId", Value::string(authoring::toString(request.apply)));
  out.set("generation", Value::number(request.generation));
  out.set("camera", encode(request.camera));
  extent.set("width", Value::number(static_cast<std::uint64_t>(request.extent.width)));
  extent.set("height", Value::number(static_cast<std::uint64_t>(request.extent.height)));
  out.set("extent", std::move(extent));
  for (const auto& path : request.paths) outputs.push(Value::string(path));
  out.set("outputs", std::move(outputs));
  if (request.viewport) out.set("viewport", encode(*request.viewport));
  return out;
}

std::optional<connection::DirectionalShadowDiagnosticRequest> decodeDirectionalShadowDiagnosticRequest(const Value& value) {
  const auto* viewport = value.find("viewport");
  if (!value.isObject() || value.asObject().size() != (viewport ? 7u : 6u)) return {};
  const auto* document = value.find("document");
  const auto* apply = value.find("applyId");
  const auto* generation = value.find("generation");
  const auto* camera = value.find("camera");
  const auto* extent = value.find("extent");
  const auto* outputs = value.find("outputs");
  if (!document || !apply || !apply->isString() || !generation || !camera || !extent ||
      !extent->isObject() || extent->asObject().size() != 2 || !outputs ||
      !outputs->isArray() || outputs->asArray().size() != 2) return {};
  const auto d = decodeDocumentToken(*document);
  const auto a = authoring::parseApplyId(apply->asString());
  const auto g = decodeUInt64(*generation);
  const auto c = decodeViewportCamera(*camera);
  const auto* w = extent->find("width");
  const auto* h = extent->find("height");
  const auto width = w ? decodeUInt64(*w) : std::nullopt;
  const auto height = h ? decodeUInt64(*h) : std::nullopt;
  const auto stamp = viewport ? decodeViewportStamp(*viewport) : std::nullopt;
  if (!d || a.isErr() || !g || !c || !width || !height || *width > 1920 || *height > 1920 ||
      (viewport && (!stamp || stamp->sceneGeneration != *g))) return {};
  connection::RenderLookExtent size{static_cast<std::uint32_t>(*width), static_cast<std::uint32_t>(*height)};
  const auto& paths = outputs->asArray();
  if (!size.valid() || !paths[0].isString() || !paths[1].isString()) return {};
  return connection::DirectionalShadowDiagnosticRequest{*d, a.value(), *g, *c, size,
      {paths[0].asString(), paths[1].asString()}, stamp};
}

Value encode(const connection::DirectionalShadowDiagnosticPair& pair) {
  Value out = Value::object(), captures = Value::array();
  out.set("document", encode(pair.document));
  out.set("applyId", Value::string(authoring::toString(pair.apply)));
  out.set("generation", Value::number(pair.generation));
  out.set("activeCamera", encodeEntity(pair.activeCamera));
  for (std::size_t i = 0; i < pair.images.size(); ++i) {
    Value entry = Value::object();
    entry.set("role", Value::string(i == 0 ? "normal" : "withoutDirectionalShadows"));
    entry.set("capture", encode(connection::FrameReport{0, false, pair.frame, pair.images[i]}));
    captures.push(std::move(entry));
  }
  out.set("captures", std::move(captures));
  return out;
}

std::optional<connection::DirectionalShadowDiagnosticPair> decodeDirectionalShadowDiagnosticPair(
    const Value& value, const connection::DirectionalShadowDiagnosticRequest& request) {
  if (!value.isObject() || value.asObject().size() != 5) return {};
  const auto* document = value.find("document");
  const auto* apply = value.find("applyId");
  const auto* generation = value.find("generation");
  const auto* activeCamera = value.find("activeCamera");
  const auto* captures = value.find("captures");
  const auto active = activeCamera ? decodeEntity(*activeCamera) : std::nullopt;
  if (!document || decodeDocumentToken(*document) != request.document ||
      !apply || !apply->isString() || apply->asString() != authoring::toString(request.apply) ||
      !generation || decodeUInt64(*generation) != request.generation ||
      !active || *active == EntityGuid{} ||
      !captures || !captures->isArray() || captures->asArray().size() != 2) return {};
  connection::DirectionalShadowDiagnosticPair result{request.document, request.apply, request.generation, *active, {}, {}};
  const Value* basis = nullptr;
  for (std::size_t i = 0; i < result.images.size(); ++i) {
    const auto& entry = captures->asArray()[i];
    const auto* role = entry.find("role");
    const auto* capture = entry.find("capture");
    if (!entry.isObject() || entry.asObject().size() != 2 || !role || !role->isString() ||
        role->asString() != (i == 0 ? "normal" : "withoutDirectionalShadows") || !capture) return {};
    auto report = decodeFrameReport(*capture);
    const auto* data = capture->find("data");
    if (!report || report->frame != 0 || report->applied || !report->image || !data ||
        report->image->path != request.paths[i] || report->image->width != request.extent.width ||
        report->image->height != request.extent.height || (basis && *basis != *data)) return {};
    if (i == 0) {
      basis = data;
      result.frame = std::move(report->data);
    }
    result.images[i] = std::move(*report->image);
  }
  const auto& lights = result.frame.directionalLights;
  if (lights.size() != 1 || lights.front().intensity <= 0 ||
      std::ranges::none_of(lights.front().color, [](float channel) { return channel > 0; })) return {};
  return result;
}

Value encode(const connection::RenderLookCaptureRequest& request) {
  Value out = Value::object();
  out.set("guard", encode(authoring::Command(authoring::RequireRenderLookDocument{request.document, request.basis})));
  out.set("applyId", Value::string(authoring::toString(request.apply)));
  out.set("generation", Value::number(request.generation));
  out.set("camera", encode(request.camera));
  Value looks = Value::array();
  Value outputs = Value::array();
  for (std::size_t i = 0; i < request.looks.size(); ++i) {
    Value values = Value::array();
    for (const auto& write : request.looks[i]) values.push(encode(authoring::Command(write)));
    looks.push(std::move(values));
    outputs.push(Value::string(request.paths[i]));
  }
  out.set("looks", std::move(looks));
  out.set("outputs", std::move(outputs));
  if (request.extent != connection::RenderLookExtent{}) {
    auto extent = Value::object();
    extent.set("width", Value::number(static_cast<std::uint64_t>(request.extent.width)));
    extent.set("height", Value::number(static_cast<std::uint64_t>(request.extent.height)));
    out.set("extent", std::move(extent));
  }
  return out;
}

std::optional<connection::RenderLookCaptureRequest> decodeRenderLookCaptureRequest(const Value& value) {
  const auto* extent = value.find("extent");
  if (!value.isObject() || value.asObject().size() != (extent ? 7u : 6u)) return std::nullopt;
  connection::RenderLookExtent size;
  if (extent) {
    const auto* width = extent->find("width");
    const auto* height = extent->find("height");
    if (!extent->isObject() || extent->asObject().size() != 2 || !width || !height) return std::nullopt;
    const auto w = decodeUInt64(*width);
    const auto h = decodeUInt64(*height);
    if (!w || !h || *w > 1920 || *h > 1920) return std::nullopt;
    size = {static_cast<std::uint32_t>(*w), static_cast<std::uint32_t>(*h)};
    if (!size.valid()) return std::nullopt;
  }
  const auto* g = value.find("guard");
  const auto* a = value.find("applyId");
  const auto* v = value.find("generation");
  const auto* c = value.find("camera");
  const auto* l = value.find("looks");
  const auto* p = value.find("outputs");
  if (!g || !a || !a->isString() || !v || !c || !l || !l->isArray() || l->asArray().size() != 2 ||
      !p || !p->isArray() || p->asArray().size() != 2) return std::nullopt;
  const auto guardCommand = decodeAuthoringCommand(*g);
  const auto* guard = guardCommand ? std::get_if<authoring::RequireRenderLookDocument>(&*guardCommand) : nullptr;
  const auto apply = authoring::parseApplyId(a->asString());
  const auto generation = decodeUInt64(*v);
  const auto camera = decodeViewportCamera(*c);
  if (!guard || apply.isErr() || !generation || !camera) return std::nullopt;
  connection::RenderLookCaptureRequest request{guard->expectedDocument, apply.value(), *generation,
                                               guard->basis, *camera, {}, {}, size};
  for (std::size_t i = 0; i < 2; ++i) {
    const auto& values = l->asArray()[i];
    const auto& path = p->asArray()[i];
    if (!values.isArray() || values.asArray().size() != 8 + guard->basis.lightRoster.size() * 3 ||
        !path.isString() || path.asString().empty() || path.asString().size() > 2048)
      return std::nullopt;
    for (const auto& item : values.asArray()) {
      const auto decoded = decodeAuthoringCommand(item);
      const auto* write = decoded ? std::get_if<authoring::SetProperty>(&*decoded) : nullptr;
      if (!write) return std::nullopt;
      request.looks[i].push_back(*write);
    }
    request.paths[i] = path.asString();
  }
  return request;
}

Value encode(const connection::RenderLookCapturedPair& pair) {
  Value out = Value::object();
  out.set("document", encode(pair.document));
  out.set("applyId", Value::string(authoring::toString(pair.apply)));
  out.set("generation", Value::number(pair.generation));
  out.set("activeCamera", encodeEntity(pair.activeCamera));
  Value variants = Value::array();
  for (std::size_t i = 0; i < pair.frames.size(); ++i) {
    Value entry = Value::object();
    entry.set("role", Value::string(i == 0 ? "A" : "B"));
    entry.set("capture", encode(connection::FrameReport{0, false, pair.frames[i], pair.images[i]}));
    Value values = Value::array();
    for (const auto& property : pair.looks[i]) values.push(encode(authoring::Command(property)));
    entry.set("values", std::move(values));
    variants.push(std::move(entry));
  }
  out.set("variants", std::move(variants));
  return out;
}

std::optional<connection::RenderLookCapturedPair> decodeRenderLookCapturedPair(
    const Value& value, const connection::RenderLookCaptureRequest& request) {
  if (!value.isObject() || value.asObject().size() != 5) return std::nullopt;
  const auto* document = value.find("document");
  const auto* id = value.find("applyId");
  const auto* generation = value.find("generation");
  const auto* camera = value.find("activeCamera");
  const auto* variants = value.find("variants");
  if (!document || decodeDocumentToken(*document) != request.document ||
      !id || !id->isString() || id->asString() != authoring::toString(request.apply) ||
      !generation || decodeUInt64(*generation) != request.generation ||
      !camera || decodeEntity(*camera) != request.basis.activeCamera ||
      !variants || !variants->isArray() || variants->asArray().size() != 2) return std::nullopt;
  connection::RenderLookCapturedPair pair{request.document, request.apply, request.generation,
      request.basis.activeCamera, {}, {}, request.looks};
  for (std::size_t i = 0; i < 2; ++i) {
    const auto& variant = variants->asArray()[i];
    const auto* role = variant.find("role");
    const auto* capture = variant.find("capture");
    const auto* values = variant.find("values");
    if (!variant.isObject() || variant.asObject().size() != 3 || !role || !role->isString() ||
        role->asString() != (i == 0 ? "A" : "B") || !capture || !values || !values->isArray() ||
        values->asArray().size() != request.looks[i].size()) return std::nullopt;
    auto report = decodeFrameReport(*capture);
    if (!report || report->frame != 0 || report->applied || !report->image ||
        report->image->path != request.paths[i] || report->image->width != request.extent.width ||
        report->image->height != request.extent.height) return std::nullopt;
    for (std::size_t j = 0; j < request.looks[i].size(); ++j)
      if (values->asArray()[j] != encode(authoring::Command(request.looks[i][j]))) return std::nullopt;
    pair.frames[i] = std::move(report->data);
    pair.images[i] = std::move(*report->image);
  }
  return pair;
}

std::optional<connection::RenderLookCaptureError> decodeRenderLookCaptureError(const Value& value) {
  using E = connection::RenderLookCaptureError;
  if (!value.isString()) return std::nullopt;
  constexpr std::array errors{E::Unsupported, E::Busy, E::InvalidRequest, E::StaleProjection,
      E::TargetChanged, E::Unavailable, E::BudgetExceeded, E::CaptureFailed};
  for (auto e : errors)
    if (connection::toString(e) == value.asString()) return e;
  return std::nullopt;
}

Value encode(const connection::StepRequest& request) {
  Value out = Value::object();
  out.set("frames", Value::number(static_cast<std::uint64_t>(request.frames)));
  out.set("image", request.imagePath ? Value::string(*request.imagePath) : Value());
  // Spec 0066 R5 (ADR-0132 D2): captureOverlay is the server's, never carried.
  out.set("withOverlay", Value::boolean(request.withOverlay));
  return out;
}

std::optional<connection::StepRequest> decodeStepRequest(const Value& value) {
  const Value* frames = member(value, "frames");
  const Value* image = member(value, "image");
  if (frames == nullptr || image == nullptr || !(image->isNull() || image->isString())) return std::nullopt;
  const auto n = decodeUInt64(*frames);
  if (!n || *n > UINT32_MAX) return std::nullopt;
  connection::StepRequest request;
  request.frames = static_cast<std::uint32_t>(*n);
  if (image->isString()) request.imagePath = image->asString();
  // Spec 0066 R6: absent from an older client, read as false.
  if (const Value* withOverlay = member(value, "withOverlay"); withOverlay != nullptr) {
    if (!withOverlay->isBool()) return std::nullopt;
    request.withOverlay = withOverlay->asBool();
  }
  return request;
}

Value encodeRenderDocCaptureError(connection::RenderDocCaptureError error) {
  return Value::string(std::string(connection::toString(error)));
}

std::optional<connection::RenderDocCaptureError> decodeRenderDocCaptureError(const Value& value) {
  if (!value.isString()) return std::nullopt;
  constexpr std::array<connection::RenderDocCaptureError, 7> errors{
      connection::RenderDocCaptureError::Unsupported,
      connection::RenderDocCaptureError::NotAttached,
      connection::RenderDocCaptureError::Busy,
      connection::RenderDocCaptureError::InvalidRequest,
      connection::RenderDocCaptureError::NotRendering,
      connection::RenderDocCaptureError::CaptureFailed,
      connection::RenderDocCaptureError::Stopped,
  };
  for (auto error : errors) {
    if (connection::toString(error) == value.asString()) return error;
  }
  return std::nullopt;
}

Value encode(const connection::RenderDocCaptureRequest& request) {
  Value out = Value::object();
  out.set("outputPathPrefix", request.outputPathPrefix ? Value::string(*request.outputPathPrefix) : Value());
  out.set("title", request.title ? Value::string(*request.title) : Value());
  out.set("withOverlay", Value::boolean(request.withOverlay));
  return out;
}

std::optional<connection::RenderDocCaptureRequest> decodeRenderDocCaptureRequest(const Value& value) {
  if (!value.isObject()) return std::nullopt;
  connection::RenderDocCaptureRequest request;
  if (const Value* prefix = member(value, "outputPathPrefix"); prefix != nullptr) {
    if (prefix->isString()) request.outputPathPrefix = prefix->asString();
    else if (!prefix->isNull()) return std::nullopt;
  }
  if (const Value* title = member(value, "title"); title != nullptr) {
    if (title->isString()) request.title = title->asString();
    else if (!title->isNull()) return std::nullopt;
  }
  if (const Value* withOverlay = member(value, "withOverlay"); withOverlay != nullptr) {
    if (!withOverlay->isBool()) return std::nullopt;
    request.withOverlay = withOverlay->asBool();
  }
  return request;
}

Value encode(const connection::RenderDocCaptureReport& report) {
  Value out = Value::object();
  out.set("path", Value::string(report.path));
  out.set("frame", Value::number(report.frame));
  out.set("sceneGeneration", Value::number(report.sceneGeneration));
  return out;
}

std::optional<connection::RenderDocCaptureReport> decodeRenderDocCaptureReport(const Value& value) {
  const Value* path = member(value, "path");
  const Value* frame = member(value, "frame");
  const Value* sceneGeneration = member(value, "sceneGeneration");
  if (path == nullptr || !path->isString() || path->asString().empty() || frame == nullptr || sceneGeneration == nullptr)
    return std::nullopt;
  const auto f = decodeUInt64(*frame);
  const auto g = decodeUInt64(*sceneGeneration);
  if (!f || !g) return std::nullopt;
  return connection::RenderDocCaptureReport{path->asString(), *f, *g};
}

Value encode(const connection::FrameData& data) {
  Value directional = Value::array();
  for (const connection::FrameDirectionalLight& light : data.directionalLights) {
    Value l = Value::object();
    l.set("direction", encodeFloats(light.direction));
    l.set("color", encodeFloats(light.color));
    l.set("intensity", encodeFloat(light.intensity));
    directional.push(std::move(l));
  }
  Value points = Value::array();
  for (const connection::FramePointLight& light : data.pointLights) {
    Value l = Value::object();
    l.set("position", encodeFloats(light.position));
    l.set("color", encodeFloats(light.color));
    l.set("intensity", encodeFloat(light.intensity));
    l.set("range", encodeFloat(light.range));
    points.push(std::move(l));
  }
  Value out = Value::object();
  out.set("directionalLights", std::move(directional));
  out.set("pointLights", std::move(points));
  out.set("view", encodeFloats(data.view));
  out.set("projection", encodeFloats(data.projection));
  out.set("drawItemCount", Value::number(data.drawItemCount));
  if (data.exposureCompensationEv && std::isfinite(*data.exposureCompensationEv))
    out.set("exposureCompensationEv", encodeFloat(*data.exposureCompensationEv));
  return out;
}

std::optional<connection::FrameData> decodeFrameData(const Value& value) {
  const Value* directional = member(value, "directionalLights");
  const Value* points = member(value, "pointLights");
  const Value* drawItems = member(value, "drawItemCount");
  if (directional == nullptr || !directional->isArray() || points == nullptr || !points->isArray() ||
      drawItems == nullptr) {
    return std::nullopt;
  }
  connection::FrameData data;
  for (const Value& l : directional->asArray()) {
    const auto direction = floatsMember<3>(l, "direction");
    const auto color = floatsMember<3>(l, "color");
    const auto intensity = floatMember(l, "intensity");
    if (!direction || !color || !intensity) return std::nullopt;
    data.directionalLights.push_back({*direction, *color, *intensity});
  }
  for (const Value& l : points->asArray()) {
    const auto position = floatsMember<3>(l, "position");
    const auto color = floatsMember<3>(l, "color");
    const auto intensity = floatMember(l, "intensity");
    const auto range = floatMember(l, "range");
    if (!position || !color || !intensity || !range) return std::nullopt;
    data.pointLights.push_back({*position, *color, *intensity, *range});
  }
  const auto view = floatsMember<16>(value, "view");
  const auto projection = floatsMember<16>(value, "projection");
  const auto count = decodeUInt64(*drawItems);
  if (!view || !projection || !count) return std::nullopt;
  data.view = *view;
  data.projection = *projection;
  data.drawItemCount = *count;
  if (const Value* exposure = member(value, "exposureCompensationEv")) {
    data.exposureCompensationEv = decodeFloat(*exposure);
    if (!exposure->isNumber() || !data.exposureCompensationEv || !std::isfinite(*data.exposureCompensationEv))
      return std::nullopt;
  }
  return data;
}

Value encode(const connection::FrameReport& report) {
  Value out = Value::object();
  out.set("frame", Value::number(report.frame));
  out.set("applied", Value::boolean(report.applied));
  out.set("data", encode(report.data));
  if (report.image) {
    Value image = Value::object();
    image.set("path", Value::string(report.image->path));
    image.set("width", Value::number(static_cast<std::uint64_t>(report.image->width)));
    image.set("height", Value::number(static_cast<std::uint64_t>(report.image->height)));
    out.set("image", std::move(image));
  } else {
    out.set("image", Value());
  }
  return out;
}

std::optional<connection::FrameReport> decodeFrameReport(const Value& value) {
  const Value* frame = member(value, "frame");
  const Value* applied = member(value, "applied");
  const Value* data = member(value, "data");
  const Value* image = member(value, "image");
  if (frame == nullptr || applied == nullptr || !applied->isBool() || data == nullptr || image == nullptr) {
    return std::nullopt;
  }
  connection::FrameReport report;
  const auto f = decodeUInt64(*frame);
  auto d = decodeFrameData(*data);
  if (!f || !d) return std::nullopt;
  report.frame = *f;
  report.applied = applied->asBool();
  report.data = std::move(*d);
  if (!image->isNull()) {
    const Value* path = member(*image, "path");
    const Value* width = member(*image, "width");
    const Value* height = member(*image, "height");
    if (path == nullptr || !path->isString() || width == nullptr || height == nullptr) return std::nullopt;
    const auto w = decodeUInt64(*width);
    const auto h = decodeUInt64(*height);
    if (!w || !h || *w > UINT32_MAX || *h > UINT32_MAX) return std::nullopt;
    report.image = connection::CapturedImage{path->asString(), static_cast<std::uint32_t>(*w),
                                             static_cast<std::uint32_t>(*h)};
  }
  return report;
}

Value encode(const connection::DiagnosticBatch& batch) {
  Value entries = Value::array();
  for (const connection::Diagnostic& record : batch.entries) {
    Value r = Value::object();
    r.set("sequence", Value::number(record.sequence));
    r.set("severity", Value::string(std::string(connection::toString(record.severity))));
    r.set("message", Value::string(record.message));
    entries.push(std::move(r));
  }
  Value out = Value::object();
  out.set("entries", std::move(entries));
  out.set("latest", Value::number(batch.latest));
  out.set("dropped", Value::number(batch.dropped));
  return out;
}

std::optional<connection::DiagnosticBatch> decodeDiagnosticBatch(const Value& value) {
  const Value* entries = member(value, "entries");
  const Value* latest = member(value, "latest");
  const Value* dropped = member(value, "dropped");
  if (entries == nullptr || !entries->isArray() || latest == nullptr || dropped == nullptr) return std::nullopt;
  connection::DiagnosticBatch batch;
  for (const Value& r : entries->asArray()) {
    const Value* sequence = member(r, "sequence");
    const Value* severity = member(r, "severity");
    const Value* message = member(r, "message");
    if (sequence == nullptr || severity == nullptr || !severity->isString() || message == nullptr ||
        !message->isString()) {
      return std::nullopt;
    }
    const auto s = decodeUInt64(*sequence);
    std::optional<connection::DiagnosticSeverity> level;
    for (const connection::DiagnosticSeverity candidate : kSeverities) {
      if (severity->asString() == connection::toString(candidate)) level = candidate;
    }
    if (!s || !level) return std::nullopt;
    batch.entries.push_back(connection::Diagnostic{*s, *level, message->asString()});
  }
  const auto l = decodeUInt64(*latest);
  const auto d = decodeUInt64(*dropped);
  if (!l || !d) return std::nullopt;
  batch.latest = *l;
  batch.dropped = *d;
  return batch;
}

Value encodeGiControlError(connection::GiControlError error) {
  return Value::string(std::string(connection::toString(error)));
}

std::optional<connection::GiControlError> decodeGiControlError(const Value& value) {
  if (!value.isString()) return std::nullopt;
  constexpr std::array<connection::GiControlError, 4> errors{
      connection::GiControlError::Unsupported,
      connection::GiControlError::InvalidRequest,
      connection::GiControlError::Refused,
      connection::GiControlError::Stopped,
  };
  for (const auto e : errors) {
    if (value.asString() == connection::toString(e)) return e;
  }
  return std::nullopt;
}

Value encode(const connection::GiState& s) {
  Value out = Value::object();
  out.set("deferredActive", Value::boolean(s.deferredActive));
  out.set("qualityTier", Value::number(std::uint64_t{s.qualityTier}));
  out.set("diffuseMode", Value::number(std::uint64_t{s.diffuseMode}));
  out.set("specularMode", Value::number(std::uint64_t{s.specularMode}));
  out.set("debugView", Value::number(std::uint64_t{s.debugView}));
  out.set("activeFlags", Value::number(std::uint64_t{s.activeFlags}));
  out.set("diffuseGiVramBytes", Value::number(s.diffuseGiVramBytes));
  out.set("specularGiVramBytes", Value::number(s.specularGiVramBytes));
  out.set("nearRomaResolution", Value::number(std::uint64_t{s.nearRomaResolution}));
  out.set("nearSurfaceRecords", Value::number(std::uint64_t{s.nearSurfaceRecords}));
  out.set("farSurfaceRecords", Value::number(std::uint64_t{s.farSurfaceRecords}));
  out.set("farFieldDimX", Value::number(std::uint64_t{s.farFieldDimX}));
  out.set("farFieldDimZ", Value::number(std::uint64_t{s.farFieldDimZ}));
  out.set("farFieldSlots", Value::number(std::uint64_t{s.farFieldSlots}));
  out.set("surfelCapacity", Value::number(std::uint64_t{s.surfelCapacity}));
  out.set("areaLightCount", Value::number(std::uint64_t{s.areaLightCount}));
  return out;
}

std::optional<connection::GiState> decodeGiState(const Value& value) {
  if (!value.isObject() || value.asObject().size() != 16u) return std::nullopt;
  const auto readBool = [&](std::string_view key, bool& out) -> bool {
    const Value* v = value.find(key);
    if (!v || !v->isBool()) return false;
    out = v->asBool();
    return true;
  };
  const auto readU32 = [&](std::string_view key, std::uint32_t& out) -> bool {
    const Value* v = value.find(key);
    const auto n = v ? decodeUInt64(*v) : std::nullopt;
    if (!n || *n > 0xFFFFFFFFULL) return false;
    out = static_cast<std::uint32_t>(*n);
    return true;
  };
  const auto readU64 = [&](std::string_view key, std::uint64_t& out) -> bool {
    const Value* v = value.find(key);
    const auto n = v ? decodeUInt64(*v) : std::nullopt;
    if (!n) return false;
    out = *n;
    return true;
  };
  connection::GiState s{};
  if (!readBool("deferredActive", s.deferredActive) || !readU32("qualityTier", s.qualityTier) ||
      !readU32("diffuseMode", s.diffuseMode) || !readU32("specularMode", s.specularMode) ||
      !readU32("debugView", s.debugView) || !readU32("activeFlags", s.activeFlags) ||
      !readU64("diffuseGiVramBytes", s.diffuseGiVramBytes) ||
      !readU64("specularGiVramBytes", s.specularGiVramBytes) ||
      !readU32("nearRomaResolution", s.nearRomaResolution) ||
      !readU32("nearSurfaceRecords", s.nearSurfaceRecords) ||
      !readU32("farSurfaceRecords", s.farSurfaceRecords) ||
      !readU32("farFieldDimX", s.farFieldDimX) || !readU32("farFieldDimZ", s.farFieldDimZ) ||
      !readU32("farFieldSlots", s.farFieldSlots) || !readU32("surfelCapacity", s.surfelCapacity) ||
      !readU32("areaLightCount", s.areaLightCount)) {
    return std::nullopt;
  }
  return s;
}

Value encode(const connection::SetGiViewRequest& req) {
  Value out = Value::object();
  if (req.debugView.has_value()) out.set("debugView", Value::number(std::uint64_t{*req.debugView}));
  if (req.qualityTier.has_value()) out.set("qualityTier", Value::number(std::uint64_t{*req.qualityTier}));
  return out;
}

std::optional<connection::SetGiViewRequest> decodeSetGiViewRequest(const Value& value) {
  if (!value.isObject()) return std::nullopt;
  connection::SetGiViewRequest req{};
  std::size_t expected = 0;
  if (const Value* dv = value.find("debugView")) {
    const auto n = decodeUInt64(*dv);
    if (!n || *n > 0xFFFFFFFFULL) return std::nullopt;
    req.debugView = static_cast<std::uint32_t>(*n);
    ++expected;
  }
  if (const Value* qt = value.find("qualityTier")) {
    const auto n = decodeUInt64(*qt);
    if (!n || *n > 0xFFFFFFFFULL) return std::nullopt;
    req.qualityTier = static_cast<std::uint32_t>(*n);
    ++expected;
  }
  if (value.asObject().size() != expected) return std::nullopt;
  return req;
}

}  // namespace atlantis::remote::codec
