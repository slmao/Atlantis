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

Value encode(const connection::ViewportOverlay& overlay) { return connection::overlayToJson(overlay); }

std::optional<connection::ViewportOverlay> decodeViewportOverlay(const Value& value) {
  return connection::overlayFromJson(value);
}

// Spec 0064 / ADR-0128 D1, D2: the control camera and the ray-cast.
Value encode(const connection::ViewportCamera& camera) {
  Value out = Value::object();
  out.set("worldMatrix", encodeFloats(camera.worldMatrix));
  out.set("fovYRadians", encodeFloat(camera.fovYRadians));
  out.set("nearZ", encodeFloat(camera.nearZ));
  out.set("farZ", encodeFloat(camera.farZ));
  return out;
}

namespace {
constexpr std::array<std::string_view, 7> kPlaytestPhases{
    "Idle", "Busy", "Starting", "Playing", "Stopping", "Stopped", "Invalidated"};
constexpr std::array<std::string_view, 13> kPlaytestErrors{
    "Unsupported", "Unavailable", "InvalidRequest", "StaleProjection", "Busy", "NotOwner",
    "InvalidStart", "InvalidPose", "StaleIntent", "StalePose", "TransportFailure", "ProtocolFailure", "RpcFailure"};
}  // namespace

Value encode(const connection::PlaytestRequest& request) {
  Value result = Value::object();
  std::visit([&](const auto& item) {
    using T = std::decay_t<decltype(item)>;
    using namespace connection;
    if constexpr (std::is_same_v<T, PlaytestStatusRequest>) {
      result.set("op", Value::string("status"));
      result.set("intent", item.intent ? Value::number(*item.intent) : Value());
    } else {
      result.set("intent", Value::number(item.intent));
      if constexpr (std::is_same_v<T, PlaytestBegin>) {
        result.set("op", Value::string("begin"));
        result.set("document", encode(item.document));
        result.set("apply", Value::string(authoring::toString(item.apply)));
        result.set("generation", Value::number(item.generation));
        result.set("start", item.start ? encodeEntity(*item.start) : Value());
      } else if constexpr (std::is_same_v<T, PlaytestPose>) {
        result.set("op", Value::string("pose"));
        result.set("generation", Value::number(item.generation));
        result.set("sequence", Value::number(item.sequence));
        result.set("camera", encode(item.camera));
      } else {
        result.set("op", Value::string("end"));
      }
    }
  }, request);
  return result;
}

std::optional<connection::PlaytestRequest> decodePlaytestRequest(const Value& value) {
  using namespace connection;
  const auto* mode = value.find("op");
  const auto* rawIntent = value.find("intent");
  if (!value.isObject() || !mode || !mode->isString() || !rawIntent) return std::nullopt;
  const auto intent = decodeUInt64(*rawIntent);
  const auto size = value.asObject().size();
  if (mode->asString() == "status" && size == 2 && (rawIntent->isNull() || (intent && *intent > 0)))
    return PlaytestStatusRequest{intent};
  if (!intent || *intent == 0) return std::nullopt;
  if (mode->asString() == "end" && size == 2) return PlaytestEnd{*intent};
  const auto* rawGeneration = value.find("generation");
  if (!rawGeneration) return std::nullopt;
  const auto generation = decodeUInt64(*rawGeneration);
  if (!generation) return std::nullopt;
  if (mode->asString() == "begin" && size == 6) {
    const auto* document = value.find("document");
    const auto* apply = value.find("apply");
    const auto* start = value.find("start");
    if (!document || !apply || !apply->isString() || !start) return std::nullopt;
    const auto d = decodeDocumentToken(*document);
    const auto a = authoring::parseApplyId(apply->asString());
    const auto g = start->isNull() ? std::nullopt : decodeEntity(*start);
    if (d && a.isOk() && (start->isNull() || (g && *g != asset_system::EntityGuid{})))
      return PlaytestBegin{*intent, *d, a.value(), *generation, g};
  }
  if (mode->asString() == "pose" && size == 5) {
    const auto* sequence = value.find("sequence");
    const auto* camera = value.find("camera");
    if (!sequence || !camera) return std::nullopt;
    const auto s = decodeUInt64(*sequence);
    const auto c = decodeViewportCamera(*camera);
    if (s && *s > 0 && c) return PlaytestPose{*intent, *generation, *s, *c};
  }
  return std::nullopt;
}

Value encode(const connection::PlaytestStatus& status) {
  Value result = Value::object();
  result.set("phase", Value::string(std::string(kPlaytestPhases[static_cast<std::size_t>(status.phase)])));
  result.set("intent", Value::number(status.intent));
  result.set("generation", Value::number(status.generation));
  result.set("sequence", Value::number(status.sequence));
  result.set("marker", status.marker ? Value::number(*status.marker) : Value());
  result.set("start", status.start ? encode(*status.start) : Value());
  return result;
}

std::optional<connection::PlaytestStatus> decodePlaytestStatus(const Value& value) {
  if (!value.isObject() || value.asObject().size() != 6) return std::nullopt;
  const auto* phase = value.find("phase");
  const auto* intent = value.find("intent");
  const auto* generation = value.find("generation");
  const auto* sequence = value.find("sequence");
  const auto* marker = value.find("marker");
  const auto* start = value.find("start");
  if (!phase || !phase->isString() || !intent || !generation || !sequence || !marker || !start) return std::nullopt;
  const auto p = std::ranges::find(kPlaytestPhases, phase->asString());
  const auto i = decodeUInt64(*intent), g = decodeUInt64(*generation), s = decodeUInt64(*sequence);
  const auto m = decodeUInt64(*marker);
  const auto c = decodeViewportCamera(*start);
  if (p == kPlaytestPhases.end() || !i || !g || !s ||
      (!marker->isNull() && (!m || *m == 0)) || (!start->isNull() && !c)) return std::nullopt;
  using Phase = connection::PlaytestPhase;
  const auto state = static_cast<Phase>(p - kPlaytestPhases.begin());
  if (state == Phase::Idle || state == Phase::Busy) {
    if (*i != 0 || *g != 0 || *s != 0 || m || c) return std::nullopt;
  } else if (*i == 0 || !c || (state == Phase::Playing || state == Phase::Stopped) != m.has_value()) {
    return std::nullopt;
  }
  return connection::PlaytestStatus{state, *i, *g, *s, m, c};
}

Value encode(connection::PlaytestError error) {
  return Value::string(std::string(kPlaytestErrors[static_cast<std::size_t>(error)]));
}

std::optional<connection::PlaytestError> decodePlaytestError(const Value& value) {
  if (!value.isString()) return std::nullopt;
  const auto it = std::ranges::find(kPlaytestErrors, value.asString());
  if (it == kPlaytestErrors.end()) return std::nullopt;
  return static_cast<connection::PlaytestError>(it - kPlaytestErrors.begin());
}

std::optional<connection::ViewportCamera> decodeViewportCamera(const Value& value) {
  const auto matrix = floatsMember<16>(value, "worldMatrix");
  const auto fov = floatMember(value, "fovYRadians");
  const auto nearZ = floatMember(value, "nearZ");
  const auto farZ = floatMember(value, "farZ");
  if (!matrix || !fov || !nearZ || !farZ) return std::nullopt;
  return connection::ViewportCamera{*matrix, *fov, *nearZ, *farZ};
}

Value encode(const connection::ViewportNavigation& navigation) {
  Value bounds = Value::array();
  for (const auto& bound : navigation.bounds) {
    Value item = Value::object();
    item.set("entity", encodeEntity(bound.entity));
    item.set("kind", Value::string(bound.kind == connection::ViewportBoundsKind::Mesh ? "mesh" : "origin"));
    item.set("min", encodeVector(bound.min));
    item.set("max", encodeVector(bound.max));
    bounds.push(std::move(item));
  }
  Value out = Value::object();
  out.set("sceneGeneration", Value::number(navigation.sceneGeneration));
  out.set("sceneCamera", encode(navigation.sceneCamera));
  out.set("bounds", std::move(bounds));
  return out;
}

Value encode(const connection::ViewportNavigationFailure& failure) {
  Value out = Value::object();
  out.set("code", Value::string(std::string(connection::toString(failure.code))));
  if (failure.target) out.set("target", encodeEntity(*failure.target));
  return out;
}

std::optional<connection::ViewportNavigation> decodeViewportNavigation(const Value& value) {
  const auto* generationValue = value.find("sceneGeneration");
  const auto* cameraValue = value.find("sceneCamera");
  const auto* bounds = value.find("bounds");
  if (!value.isObject() || value.asObject().size() != 3 || !generationValue || !cameraValue || !bounds ||
      !bounds->isArray() || bounds->asArray().size() > connection::kMaxViewportNavigationTargets) return std::nullopt;
  const auto generation = decodeUInt64(*generationValue);
  const auto camera = decodeViewportCamera(*cameraValue);
  const auto finite = [](const auto& items) {
    for (const float value : items) if (!std::isfinite(value)) return false;
    return true;
  };
  if (!generation || !camera || camera->nearZ <= 0 || camera->farZ <= camera->nearZ ||
      camera->fovYRadians <= 0 || camera->fovYRadians >= 3.1415926f || !std::isfinite(camera->nearZ) ||
      !std::isfinite(camera->farZ) || !std::isfinite(camera->fovYRadians) || !finite(camera->worldMatrix)) return std::nullopt;
  connection::ViewportNavigation result{*generation, *camera, {}};
  for (const auto& item : bounds->asArray()) {
    const auto* entityValue = item.find("entity");
    const auto* kind = item.find("kind");
    const auto* minimum = item.find("min");
    const auto* maximum = item.find("max");
    if (!item.isObject() || item.asObject().size() != 4 || !entityValue || !kind || !kind->isString() ||
        !minimum || !maximum) return std::nullopt;
    const bool origin = kind->asString() == "origin";
    const auto entity = decodeEntity(*entityValue);
    const auto low = decodeVector<3>(*minimum);
    const auto high = decodeVector<3>(*maximum);
    if ((!origin && kind->asString() != "mesh") || !entity || !low || !high || !finite(*low) || !finite(*high) ||
        (*low)[0] > (*high)[0] || (*low)[1] > (*high)[1] || (*low)[2] > (*high)[2] ||
        (origin && *low != *high)) return std::nullopt;
    result.bounds.push_back({*entity, origin ? connection::ViewportBoundsKind::Origin
                                            : connection::ViewportBoundsKind::Mesh, *low, *high});
  }
  return result;
}

std::optional<connection::ViewportNavigationFailure> decodeViewportNavigationFailure(const Value& value) {
  using Error = connection::ViewportNavigationError;
  const auto* code = value.find("code");
  const auto* target = value.find("target");
  if (!value.isObject() || value.asObject().size() != (target ? 2u : 1u) || !code || !code->isString()) {
    return std::nullopt;
  }
  for (const auto error : {Error::InvalidRequest, Error::SceneCameraUnavailable, Error::TargetUnavailable,
                           Error::GeometryUnavailable, Error::InvalidBounds, Error::Unsupported}) {
    if (code->asString() != connection::toString(error)) continue;
    const bool targetRequired = error == Error::TargetUnavailable || error == Error::GeometryUnavailable ||
                                error == Error::InvalidBounds;
    const auto entity = target ? decodeEntity(*target) : std::nullopt;
    if (targetRequired != (target != nullptr) || (target && !entity)) return std::nullopt;
    return connection::ViewportNavigationFailure{error, entity};
  }
  return std::nullopt;
}


Value encode(const connection::AlignmentFaces& result) {
  auto faces = Value::array();
  for (const auto& face : result.faces) {
    auto item = Value::object();
    auto triangles = Value::array();
    for (auto triangle : face.triangles) triangles.push(Value::number(std::uint64_t{triangle}));
    auto corners = Value::array();
    for (const auto& corner : face.corners) corners.push(encodeFloats(corner));
    item.set("entity", encodeEntity(face.entity));
    item.set("mesh", encodeAsset(face.mesh));
    item.set("triangles", std::move(triangles));
    item.set("distance", encodeFloat(face.distance));
    item.set("corners", std::move(corners));
    item.set("normal", encodeFloats(face.normal));
    item.set("worldMatrix", encodeFloats(face.worldMatrix));
    faces.push(std::move(item));
  }
  auto out = Value::object();
  out.set("sceneGeneration", Value::number(result.sceneGeneration));
  out.set("faces", std::move(faces));
  return out;
}

Value encode(const connection::AlignmentFaceFailure& failure) {
  auto out = Value::object();
  out.set("code", Value::string(std::string(connection::toString(failure.code))));
  if (failure.rayIndex) out.set("rayIndex", Value::number(std::uint64_t{*failure.rayIndex}));
  return out;
}

std::optional<connection::AlignmentFaceFailure> decodeAlignmentFaceFailure(const Value& value,
    std::size_t rayCount) {
  using E = connection::AlignmentFaceError;
  const auto* code = value.find("code");
  const auto* index = value.find("rayIndex");
  if (!value.isObject() || value.asObject().size() != (index ? 2u : 1u) || !code || !code->isString()) return {};
  for (const auto error : {E::InvalidRequest, E::NoGeometry, E::Miss, E::UnsupportedFace, E::Ambiguous, E::TooLarge, E::Unsupported}) {
    if (code->asString() != connection::toString(error)) continue;
    const bool local = error == E::Miss || error == E::UnsupportedFace || error == E::Ambiguous || error == E::TooLarge;
    const auto ord = index ? decodeUInt64(*index) : std::nullopt;
    if (local != (index != nullptr) || (index && (!ord || *ord >= rayCount))) return {};
    return connection::AlignmentFaceFailure{error, ord ? std::optional{static_cast<std::uint32_t>(*ord)} : std::nullopt};
  }
  return {};
}

namespace {
template <std::size_t N>
std::optional<std::array<float, N>> alignmentVector(const Value* value) {
  if (!value || !value->isArray() || !std::ranges::all_of(value->asArray(), [](const Value& item) {
        return item.isNumber();
      })) return {};
  auto result = decodeVector<N>(*value);
  if (!result || !std::ranges::all_of(*result, [](float item) { return std::isfinite(item); })) return {};
  return result;
}

bool validFaceEvidence(const connection::AlignmentFace& f, const connection::Ray& ray) {
  using V = std::array<double, 3>;
  const auto sub = [](const auto& a, const auto& b) -> V {
    return {static_cast<double>(a[0])-b[0],static_cast<double>(a[1])-b[1],static_cast<double>(a[2])-b[2]};
  };
  const auto dot = [](const auto& a, const auto& b) {
    return static_cast<double>(a[0])*b[0]+static_cast<double>(a[1])*b[1]+static_cast<double>(a[2])*b[2];
  };
  const auto cross = [](const V& a, const V& b) -> V {
    return {a[1]*b[2]-a[2]*b[1],a[2]*b[0]-a[0]*b[2],a[0]*b[1]-a[1]*b[0]};
  };
  const auto len = [&](const V& a) { return std::sqrt(dot(a,a)); };
  const auto& m = f.worldMatrix;
  const V x{m[0],m[1],m[2]}, y{m[4],m[5],m[6]}, z{m[8],m[9],m[10]};
  if (m[3] != 0 || m[7] != 0 || m[11] != 0 || m[15] != 1 ||
      !(dot(cross(x,y), z) > 0.9999*len(x)*len(y)*len(z)) ||
      std::abs(dot(x,y)) > 1e-4*len(x)*len(y) || std::abs(dot(y,z)) > 1e-4*len(y)*len(z) ||
      std::abs(dot(z,x)) > 1e-4*len(z)*len(x) ||
      std::abs(dot(f.normal,f.normal)-1) > 1e-4 || dot(f.normal,ray.direction) >= -1e-6) return false;
  V point{};
  for (std::size_t i = 0; i < 3; ++i)
    point[i] = ray.origin[i] + static_cast<double>(ray.direction[i]) * f.distance;
  std::array<V,4> edges{};
  double longest = 0;
  for (std::size_t i = 0; i < 4; ++i) {
    edges[i] = sub(f.corners[(i+1)%4],f.corners[i]);
    longest = std::max(longest,len(edges[i]));
  }
  const double epsilon = std::max(1e-5,1e-5*longest);
  if (!std::isfinite(longest) || !(std::abs(dot(sub(point,f.corners[0]),f.normal)) <= epsilon)) return false;
  for (std::size_t i = 0; i < 4; ++i) {
    const auto& a = edges[i];
    const auto& b = edges[(i+1)%4];
    const auto& c = edges[(i+2)%4];
    if (len(a) < std::max(1e-3,100*epsilon) ||
        std::abs(dot(a,b)) > 0.0017453283658983088*len(a)*len(b) ||
        dot(cross(a,b),f.normal) < 0.99999*len(a)*len(b) ||
        std::abs(dot(sub(f.corners[i],f.corners[0]),f.normal)) > epsilon ||
        len({a[0]+c[0],a[1]+c[1],a[2]+c[2]}) > epsilon ||
        !(dot(cross(a,sub(point,f.corners[i])),f.normal) > epsilon*len(a))) return false;
  }
  return true;
}
}

std::optional<connection::AlignmentFaces> decodeAlignmentFaces(const Value& value,
    std::span<const connection::Ray> rays) {
  const auto* n = value.find("sceneGeneration");
  const auto generation = n ? decodeUInt64(*n) : std::nullopt;
  const auto* faces = value.find("faces");
  if (!value.isObject() || value.asObject().size() != 2 || !generation || rays.empty() ||
      rays.size() > connection::kAlignmentRayLimit || !faces || !faces->isArray() ||
      faces->asArray().size() != rays.size()) return {};
  connection::AlignmentFaces out{*generation,{}};
  for (const auto& item : faces->asArray()) {
    const auto* entity = item.find("entity");
    const auto* mesh = item.find("mesh");
    const auto* triangles = item.find("triangles");
    const auto* corners = item.find("corners");
    const auto e = entity ? decodeEntity(*entity) : std::nullopt;
    const auto a = mesh ? decodeAsset(*mesh) : std::nullopt;
    const auto* distanceValue = item.find("distance");
    const auto distance = distanceValue && distanceValue->isNumber() ? decodeFloat(*distanceValue) : std::nullopt;
    const auto normal = alignmentVector<3>(item.find("normal"));
    const auto matrix = alignmentVector<16>(item.find("worldMatrix"));
    if (!item.isObject() || item.asObject().size() != 7 || !e || !a || *e == EntityGuid{} || *a == AssetGuid{} ||
        entity->asString() != encodeEntity(*e).asString() || mesh->asString() != encodeAsset(*a).asString() ||
        !distance || !std::isfinite(*distance) || !(*distance > 0) || !normal || !matrix || !triangles || !triangles->isArray() || triangles->asArray().size() != 2 ||
        !corners || !corners->isArray() || corners->asArray().size() != 4) return {};
    auto first = decodeUInt64(triangles->asArray()[0]);
    auto second = decodeUInt64(triangles->asArray()[1]);
    if (!first || !second || *first >= *second || *second >= connection::kAlignmentTriangleLimit) return {};
    connection::AlignmentFace face{*e,*a,{static_cast<std::uint32_t>(*first),static_cast<std::uint32_t>(*second)},
        *distance,{},*normal,*matrix};
    for (std::size_t i = 0; i < 4; ++i) {
      auto corner = alignmentVector<3>(&corners->asArray()[i]);
      if (!corner) return {};
      face.corners[i] = *corner;
    }
    if (!validFaceEvidence(face, rays[out.faces.size()])) return {};
    out.faces.push_back(std::move(face));
  }
  return out;
}


Value encode(const connection::ViewportStamp& value) {
  Value out = Value::object();
  out.set("sceneGeneration", Value::number(value.sceneGeneration));
  out.set("revision", Value::number(value.revision));
  return out;
}

std::optional<connection::ViewportStamp> decodeViewportStamp(const Value& value) {
  if (!value.isObject()) return {};
  const auto* generation = value.find("sceneGeneration");
  const auto* revision = value.find("revision");
  const auto g = generation ? decodeUInt64(*generation) : std::nullopt;
  const auto r = revision ? decodeUInt64(*revision) : std::nullopt;
  if (!g || !r) return {};
  return connection::ViewportStamp{*g, *r};
}

Value encode(const connection::ViewportRectangleRequest& value) {
  auto out = Value::object();
  out.set("viewport", encode(value.stamp));
  out.set("camera", encode(value.camera));
  auto extent = Value::object();
  extent.set("width", Value::number(static_cast<std::uint64_t>(value.width)));
  extent.set("height", Value::number(static_cast<std::uint64_t>(value.height)));
  out.set("extent", std::move(extent));
  auto rectangle = Value::object();
  const auto& box = value.rectangle;
  rectangle.set("left", Value::number(static_cast<std::uint64_t>(box.left)));
  rectangle.set("top", Value::number(static_cast<std::uint64_t>(box.top)));
  rectangle.set("right", Value::number(static_cast<std::uint64_t>(box.right)));
  rectangle.set("bottom", Value::number(static_cast<std::uint64_t>(box.bottom)));
  out.set("rectangle", std::move(rectangle));
  return out;
}

namespace {
std::optional<connection::ViewportRectangleRequest> decodeRectangleBasis(const Value& value, std::size_t count) {
  if (!value.isObject() || value.asObject().size() != count) return {};
  const auto* stamp = member(value, "viewport");
  const auto* camera = member(value, "camera");
  const auto* extent = member(value, "extent");
  const auto* rectangle = member(value, "rectangle");
  const auto exact = [](const Value* item, std::size_t size) {
    return item && item->isObject() && item->asObject().size() == size;
  };
  if (!exact(stamp, 2) || !exact(camera, 4) || !exact(extent, 2) || !exact(rectangle, 4)) return {};
  const auto decodedStamp = decodeViewportStamp(*stamp);
  const auto decodedCamera = decodeViewportCamera(*camera);
  const auto pixel = [](const Value& item, std::string_view key) -> std::optional<std::uint32_t> {
    const auto* field = member(item, key);
    const auto n = field ? decodeUInt64(*field) : std::nullopt;
    if (!n || *n > UINT32_MAX) return {};
    return static_cast<std::uint32_t>(*n);
  };
  const auto width = pixel(*extent, "width"), height = pixel(*extent, "height");
  const auto left = pixel(*rectangle, "left"), top = pixel(*rectangle, "top");
  const auto right = pixel(*rectangle, "right"), bottom = pixel(*rectangle, "bottom");
  if (!decodedStamp || !decodedCamera || !width || !height || !left || !top || !right || !bottom) return {};
  connection::ViewportRectangleRequest basis{*decodedStamp, *decodedCamera, *width, *height,
                                              {*left, *top, *right, *bottom}};
  return basis.valid() ? std::optional{basis} : std::nullopt;
}
}  // namespace

std::optional<connection::ViewportRectangleRequest> decodeViewportRectangleRequest(const Value& value) {
  return decodeRectangleBasis(value, 4);
}

Value encode(const connection::ViewportRectanglePick& value) {
  auto out = encode(value.basis);
  auto nodes = Value::array();
  for (const auto& node : value.nodes) nodes.push(encodeEntity(node));
  out.set("nodes", std::move(nodes));
  return out;
}

std::optional<connection::ViewportRectanglePick> decodeViewportRectanglePick(
    const Value& value, const connection::ViewportRectangleRequest& expected) {
  const auto basis = decodeRectangleBasis(value, 5);
  const auto* nodes = value.find("nodes");
  if (!basis || *basis != expected || !nodes || !nodes->isArray() ||
      nodes->asArray().size() > connection::kViewportRectangleMatchLimit) return {};
  connection::ViewportRectanglePick result{*basis, {}};
  for (const auto& item : nodes->asArray()) {
    const auto node = decodeEntity(item);
    if (!node || *node == EntityGuid{} || item.asString() != encodeEntity(*node).asString() ||
        (!result.nodes.empty() && !(result.nodes.back() < *node))) return {};
    result.nodes.push_back(*node);
  }
  return result;
}

Value encode(const connection::MaterialBindingPickRequest& value) {
  auto out = Value::object();
  out.set("ray", encode(value.ray));
  out.set("minDistance", Value::number(value.minDistance));
  out.set("maxDistance", Value::number(value.maxDistance));
  out.set("sceneGeneration", Value::number(value.sceneGeneration));
  if (value.viewport) out.set("viewport", encode(*value.viewport));
  return out;
}

std::optional<connection::MaterialBindingPickRequest> decodeMaterialBindingRequest(const Value& value) {
  const auto* ray = value.find("ray");
  const auto* nearDistance = value.find("minDistance");
  const auto* farDistance = value.find("maxDistance");
  const auto* generation = value.find("sceneGeneration");
  const auto* viewport = value.find("viewport");
  if (!value.isObject() || value.asObject().size() != (viewport ? 5 : 4) || !ray || !ray->isObject() ||
      ray->asObject().size() != 2 || !nearDistance || !nearDistance->isNumber() ||
      !farDistance || !farDistance->isNumber() || !generation || !generation->isNumber()) return {};
  const auto rayVector = [&](std::string_view key) {
    const auto* v = ray->find(key);
    return v && v->isArray() && v->asArray().size() == 3 &&
        std::ranges::all_of(v->asArray(), [](const auto& n) { return n.isNumber(); });
  };
  if (!rayVector("origin") || !rayVector("direction")) return {};
  const auto r = decodeRay(*ray);
  const auto n = decodeFloat(*nearDistance);
  const auto f = decodeFloat(*farDistance);
  const auto g = decodeUInt64(*generation);
  const auto stamp = viewport ? decodeViewportStamp(*viewport) : std::nullopt;
  if (!r || !n || !f || !g || (viewport && (!stamp || viewport->asObject().size() != 2 ||
      !viewport->find("sceneGeneration")->isNumber() || !viewport->find("revision")->isNumber()))) return {};
  const connection::MaterialBindingPickRequest request{*r, *n, *f, *g, stamp};
  if (!connection::validMaterialBindingPick(request)) return {};
  return request;
}

Value encode(const connection::MaterialBindingPick& value) {
  auto out = Value::object();
  out.set("sceneGeneration", Value::number(value.sceneGeneration));
  if (value.viewport) out.set("viewport", encode(*value.viewport));
  out.set("entity", encodeEntity(value.entity));
  out.set("mesh", encodeAsset(value.mesh));
  out.set("material", encodeAsset(value.material));
  out.set("distance", Value::number(value.distance));
  out.set("slot", Value::string(std::string(connection::kMaterialBindingSlot)));
  return out;
}

std::optional<connection::MaterialBindingPick> decodeMaterialBindingPick(
    const Value& value, const connection::MaterialBindingPickRequest& request) {
  const auto* generation = value.find("sceneGeneration");
  const auto* viewport = value.find("viewport");
  const auto* entity = value.find("entity");
  const auto* mesh = value.find("mesh");
  const auto* material = value.find("material");
  const auto* distance = value.find("distance");
  const auto* slot = value.find("slot");
  if (!value.isObject() || value.asObject().size() != (viewport ? 7 : 6) ||
      !generation || !generation->isNumber() || !entity || !mesh || !material ||
      !distance || !distance->isNumber() || !slot || !slot->isString() ||
      slot->asString() != connection::kMaterialBindingSlot) return {};
  const auto g = decodeUInt64(*generation);
  const auto stamp = viewport ? decodeViewportStamp(*viewport) : std::nullopt;
  const auto e = decodeEntity(*entity);
  const auto m = decodeAsset(*mesh);
  const auto a = decodeAsset(*material);
  const auto d = decodeFloat(*distance);
  if (!g || *g != request.sceneGeneration || stamp != request.viewport ||
      (viewport && (!stamp || encode(*stamp) != *viewport)) ||
      !e || *e == EntityGuid{} || encodeEntity(*e) != *entity ||
      !m || *m == AssetGuid{} || encodeAsset(*m) != *mesh ||
      !a || *a == AssetGuid{} || encodeAsset(*a) != *material ||
      !d || !std::isfinite(*d) || *d < request.minDistance || *d > request.maxDistance) return {};
  return connection::MaterialBindingPick{*g, stamp, *e, *m, *a, *d};
}

std::optional<connection::MaterialBindingPickError> decodeMaterialBindingPickError(const Value& value) {
  if (!value.isString()) return {};
  using E = connection::MaterialBindingPickError;
  for (unsigned i = 0; i <= static_cast<unsigned>(E::TooLarge); ++i) {
    const auto error = static_cast<E>(i);
    if (value.asString() == connection::toString(error)) return error;
  }
  return {};
}

Value encode(const connection::ViewportPolicy& value) {
  const auto list = [](const connection::ViewportMembers& members) {
    auto out = Value::array();
    for (const auto& item : members) out.push(encodeEntity(item));
    return out;
  };
  auto out = Value::object();
  out.set("hidden", list(value.hidden));
  out.set("locked", list(value.locked));
  out.set("isolated", value.isolated ? list(*value.isolated) : Value{});
  return out;
}

std::optional<connection::ViewportPolicy> decodeViewportPolicy(const Value& value,
    connection::ViewportVisibilityError& error) {
  using E = connection::ViewportVisibilityError;
  error = E::InvalidRequest;
  const auto* hidden = value.find("hidden");
  const auto* locked = value.find("locked");
  const auto* isolated = value.find("isolated");
  if (!value.isObject() || value.asObject().size() != 3 || !hidden || !hidden->isArray() ||
      !locked || !locked->isArray() || !isolated || !(isolated->isNull() || isolated->isArray())) return {};
  const std::size_t count = hidden->asArray().size() + locked->asArray().size() +
      (isolated->isArray() ? isolated->asArray().size() : 0);
  if (count > connection::kViewportVisibilityEntries) {
    error = E::TooLarge;
    return {};
  }
  const auto load = [](const Value& list, connection::ViewportMembers& out) {
    for (const auto& item : list.asArray()) {
      const auto id = decodeEntity(item);
      if (!id || encodeEntity(*id) != item) return false;
      out.push_back(*id);
    }
    return true;
  };
  connection::ViewportPolicy out{};
  if (!load(*hidden, out.hidden) || !load(*locked, out.locked) ||
      (!isolated->isNull() && !load(*isolated, out.isolated.emplace()))) return {};
  if (const auto reason = connection::validateViewportPolicy(out)) {
    error = *reason;
    return {};
  }
  return out;
}

Value encode(const connection::ViewportVisibility& value) {
  auto out = encode(value.stamp);
  out.set("presented", Value::boolean(value.presented));
  out.set("owner", Value::string(value.owner == connection::ViewportOwner::Caller ? "Caller" :
      value.owner == connection::ViewportOwner::Other ? "Other" : "None"));
  out.set("policy", value.policy ? encode(*value.policy) : Value{});
  return out;
}

std::optional<connection::ViewportVisibility> decodeViewportVisibility(const Value& value) {
  using O = connection::ViewportOwner;
  const auto stamp = decodeViewportStamp(value);
  const auto* presented = value.find("presented");
  const auto* owner = value.find("owner");
  const auto* policy = value.find("policy");
  if (!stamp || value.asObject().size() != 5 || !presented || !presented->isBool() ||
      !owner || !owner->isString() || !policy) return {};
  const auto& key = owner->asString();
  if (key == "Caller") {
    connection::ViewportVisibilityError error;
    auto decoded = decodeViewportPolicy(*policy, error);
    if (!decoded) return {};
    return connection::ViewportVisibility{*stamp, presented->asBool(), O::Caller, std::move(decoded)};
  }
  if (!policy->isNull() || (key != "None" && key != "Other")) return {};
  return connection::ViewportVisibility{*stamp, presented->asBool(), key == "None" ? O::None : O::Other, {}};
}

Value encode(const connection::ViewportVisibilityFailure& value) {
  auto out = Value::object();
  out.set("code", Value::string(std::string(connection::toString(value.code))));
  if (value.face) out.set("face", encode(*value.face));
  return out;
}

std::optional<connection::ViewportVisibilityFailure> decodeViewportVisibilityFailure(
    const Value& value, std::size_t rayCount) {
  using E = connection::ViewportVisibilityError;
  const auto* code = value.find("code");
  if (!value.isObject() || !code || !code->isString()) return {};
  for (const auto reason : {E::Unsupported, E::InvalidRequest, E::Unavailable, E::TooLarge, E::NotOwner,
       E::StaleGeneration, E::StaleRevision, E::UnknownMember, E::NotPresented, E::NoGeometry, E::FaceRefused,
       E::StaleView, E::TooManyMatches, E::ScanBudgetExceeded}) {
    if (code->asString() != connection::toString(reason)) continue;
    if (reason != E::FaceRefused) {
      if (value.asObject().size() == 1) return connection::ViewportVisibilityFailure{reason};
      return {};
    }
    const auto* face = value.find("face");
    if (value.asObject().size() != 2 || !face || rayCount == 0) return {};
    const auto detail = decodeAlignmentFaceFailure(*face, rayCount);
    if (detail && detail->rayIndex) return connection::ViewportVisibilityFailure{reason, *detail};
    return {};
  }
  return {};
}

Value encode(const connection::ViewportPick& value) {
  auto out = encode(value.stamp);
  if (const auto* hit = std::get_if<std::optional<connection::RayHit>>(&value.value))
    out.set("hit", *hit ? encode(**hit) : Value{});
  else
    out.set("alignment", encode(std::get<connection::AlignmentFaces>(value.value)));
  return out;
}

std::optional<connection::ViewportPick> decodeViewportPick(const Value& value, connection::ViewportStamp expected,
    connection::ViewportPickKind kind, std::span<const connection::Ray> rays) {
  const auto stamp = decodeViewportStamp(value);
  if (!stamp || *stamp != expected || value.asObject().size() != 3) return {};
  if (kind == connection::ViewportPickKind::Alignment) {
    const auto* faces = value.find("alignment");
    auto decoded = faces ? decodeAlignmentFaces(*faces, rays) : std::nullopt;
    if (!decoded || decoded->sceneGeneration != stamp->sceneGeneration) return {};
    return connection::ViewportPick{*stamp, std::move(*decoded)};
  }
  const auto* hit = value.find("hit");
  if (!hit) return {};
  if (hit->isNull()) return connection::ViewportPick{*stamp, std::optional<connection::RayHit>{}};
  const auto decoded = decodeRayHit(*hit);
  const auto* id = hit->find("entity");
  const auto* distance = hit->find("distance");
  if (!decoded || hit->asObject().size() != 2 || decoded->entity == EntityGuid{} ||
      !id || encodeEntity(decoded->entity) != *id || !distance || !distance->isNumber() ||
      !std::isfinite(decoded->distance) || decoded->distance <= 0) return {};
  return connection::ViewportPick{*stamp, decoded};
}

std::optional<std::vector<connection::Ray>> decodeViewportRays(const Value& value, connection::ViewportPickKind kind) {
  if (!value.isArray() || value.asArray().empty() ||
      value.asArray().size() > (kind == connection::ViewportPickKind::Alignment ? 2u : 1u)) return {};
  std::vector<connection::Ray> out;
  for (const auto& item : value.asArray()) {
    if (!item.isObject() || item.asObject().size() != 2) return {};
    const auto origin = alignmentVector<3>(item.find("origin"));
    const auto direction = alignmentVector<3>(item.find("direction"));
    if (!origin || !direction) return {};
    const connection::Ray ray{*origin, *direction};
    if (!connection::validAlignmentRay(ray)) return {};
    out.push_back(ray);
  }
  return out;
}

Value encode(const connection::Ray& ray) {
  Value out = Value::object();
  out.set("origin", encodeFloats(ray.origin));
  out.set("direction", encodeFloats(ray.direction));
  return out;
}

std::optional<connection::Ray> decodeRay(const Value& value) {
  const auto origin = floatsMember<3>(value, "origin");
  const auto direction = floatsMember<3>(value, "direction");
  if (!origin || !direction) return std::nullopt;
  return connection::Ray{*origin, *direction};
}

Value encode(const connection::RayHit& hit) {
  Value out = Value::object();
  out.set("entity", encodeEntity(hit.entity));
  out.set("distance", encodeFloat(hit.distance));
  return out;
}

std::optional<connection::RayHit> decodeRayHit(const Value& value) {
  const Value* entity = member(value, "entity");
  const auto distance = floatMember(value, "distance");
  if (entity == nullptr || !distance) return std::nullopt;
  const auto e = decodeEntity(*entity);
  if (!e) return std::nullopt;
  return connection::RayHit{*e, *distance};
}

// --- Plan 0065 P6: AuthoringConnection's values ---------------------------------

}  // namespace atlantis::remote::codec
