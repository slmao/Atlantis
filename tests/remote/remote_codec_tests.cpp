#include "codec.h"

#include <atlantis/connection/json.h>
#include <atlantis/world/ecs/world_components.h>
#include <atlantis/world/world_schema.h>

#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <string>
#include <variant>
#include <vector>

// Plan 0055 M1 (P2): every value RuntimeConnection carries survives the wire
// -- each PropertyValue alternative (non-finite floats included), each
// command and event kind, each AccessError, tickets, filters, and the World
// schema's descriptors -- after a trip through JSON text.

namespace {

namespace access = atlantis::world::access;
namespace codec = atlantis::remote::codec;
namespace json = atlantis::connection::json;
using atlantis::asset_system::AssetGuid;
using atlantis::asset_system::EntityGuid;
using atlantis::schema::TypeId;

// Encode, write as text, parse back.
[[nodiscard]] json::Value overTheWire(const json::Value& value) {
  auto parsed = json::parse(json::write(value));
  REQUIRE(parsed.isOk());
  return parsed.value();
}

[[nodiscard]] EntityGuid entity(std::uint8_t n) {
  EntityGuid guid;
  guid.bytes[0] = std::byte{0x55};
  guid.bytes[6] = std::byte{0x40};
  guid.bytes[8] = std::byte{0x80};
  guid.bytes[15] = static_cast<std::byte>(n);
  return guid;
}

[[nodiscard]] AssetGuid asset(std::uint8_t n) {
  AssetGuid guid;
  guid.bytes[1] = std::byte{0x55};
  guid.bytes[15] = static_cast<std::byte>(n);
  return guid;
}

template <typename T>
[[nodiscard]] TypeId typeOf() {
  return atlantis::world::ecs::componentTypeId<T>();
}

// Bitwise equality, so NaN payloads and -0.0 count.
[[nodiscard]] bool sameBits(const access::PropertyValue& a, const access::PropertyValue& b) {
  if (a.index() != b.index()) return false;
  if (const auto* fa = std::get_if<float>(&a)) {
    const float fb = std::get<float>(b);
    if (std::isnan(*fa)) return std::isnan(fb);
    return std::memcmp(fa, &fb, sizeof fb) == 0;
  }
  return a == b;
}

}  // namespace

TEST_CASE("remote codec: guarded render looks round-trip with closed target metadata", "[remote][codec][render-look]") {
  namespace ac = atlantis::connection::authoring;
  const ac::RequireRenderLookDocument guard{{entity(1), 7}, {entity(2), {entity(3), entity(4)}, "basis"}};
  auto jsonGuard = overTheWire(codec::encode(ac::Command{guard}));
  const auto decoded = codec::decodeAuthoringCommand(jsonGuard);
  REQUIRE(decoded.has_value());
  const auto& actual = std::get<ac::RequireRenderLookDocument>(*decoded);
  CHECK(actual.expectedDocument == guard.expectedDocument);
  CHECK(actual.basis == guard.basis);
  auto duplicates = json::Value::array();
  duplicates.push(codec::encodeEntity(entity(3)));
  duplicates.push(codec::encodeEntity(entity(3)));
  jsonGuard.set("lightRoster", std::move(duplicates));
  CHECK_FALSE(codec::decodeAuthoringCommand(jsonGuard));
}

TEST_CASE("remote codec: look captures correlate both PNGs and the settled projection", "[remote][codec][render-look]") {
  namespace c = atlantis::connection;
  namespace a = c::authoring;
  const a::RequireRenderLookDocument guard{{entity(1), 7}, {entity(2), {}, "basis"}};
  c::ViewportCamera camera{{1,0,0,0,0,1,0,0,0,0,1,0,0,0,2,1}, 1.0f, 0.1f, 200.0f};
  c::RenderLookCaptureRequest request{guard.expectedDocument, a::ApplyId{entity(3).bytes}, 4, guard.basis, camera, {},
                                      {"D:/left.png", "D:/right.png"}};
  for (auto& values : request.looks)
    for (std::uint64_t n = 1; n <= 8; ++n)
      values.push_back({{entity(2), atlantis::schema::TypeId{1}, atlantis::schema::FieldId{n}}, 1.0f});
  const auto wire = overTheWire(codec::encode(request));
  const auto decoded = codec::decodeRenderLookCaptureRequest(wire);
  REQUIRE(decoded.has_value());
  CHECK(codec::encode(*decoded) == wire);
  CHECK(decoded->extent == c::RenderLookExtent{});
  CHECK(wire.find("extent") == nullptr);
  request.extent = {800, 600};
  const auto custom = overTheWire(codec::encode(request));
  REQUIRE(codec::decodeRenderLookCaptureRequest(custom));
  CHECK(codec::decodeRenderLookCaptureRequest(custom)->extent == request.extent);
  for (const auto* extent : {"null", R"({"width":800})", R"({"width":800,"height":600,"x":0})",
                             R"({"width":800.1,"height":600})", R"({"width":800,"height":"600"})",
                             R"({"width":1920,"height":1081})", R"({"width":18446744073709551615,"height":600})"}) {
    auto bad = wire;
    const auto parsed = json::parse(extent);
    REQUIRE(parsed.isOk());
    bad.set("extent", parsed.value());
    CHECK_FALSE(codec::decodeRenderLookCaptureRequest(bad));
  }
  c::FrameData data;
  data.view = camera.worldMatrix;
  data.projection = camera.worldMatrix;
  data.exposureCompensationEv = 1.0f;
  c::RenderLookCapturedPair pair{request.document, request.apply, request.generation, guard.basis.activeCamera,
      {data, data}, {{{request.paths[0], 800, 600}, {request.paths[1], 800, 600}}}, request.looks};
  auto answer = overTheWire(codec::encode(pair));
  CHECK(codec::decodeRenderLookCapturedPair(answer, request).has_value());
  pair.images[1].width = 960;
  CHECK_FALSE(codec::decodeRenderLookCapturedPair(codec::encode(pair), request));
  pair.images[1].width = 800;
  pair.images[0].path = request.paths[1];
  CHECK_FALSE(codec::decodeRenderLookCapturedPair(codec::encode(pair), request));
  answer.set("generation", json::Value::number(std::uint64_t{5}));
  CHECK_FALSE(codec::decodeRenderLookCapturedPair(answer, request));
}

TEST_CASE("remote codec: material diagnostic pair guards target and output provenance", "[remote][codec][material-diagnostic]") {
  namespace c = atlantis::connection;
  c::ViewportCamera camera{{1,0,0,0,0,1,0,0,0,0,1,0,0,0,2,1}, 1.0f, 0.1f, 200.0f};
  const auto asset = [](std::uint8_t id) { return atlantis::asset_system::AssetGuid{entity(id).bytes}; };
  const c::MaterialDiagnosticRequest request{{entity(1), 7}, {entity(2).bytes}, 4, camera,
      {800, 600}, {entity(3), asset(4), asset(5)}, {"D:/normal.png", "D:/base.png"}, c::ViewportStamp{4, 2}};
  const auto wire = overTheWire(codec::encode(request));
  const auto decoded = codec::decodeMaterialDiagnosticRequest(wire);
  REQUIRE(decoded);
  CHECK(codec::encode(*decoded) == wire);
  auto invalid = wire;
  invalid.set("extent", json::parse(R"({"width":1920,"height":1081})").value());
  CHECK_FALSE(codec::decodeMaterialDiagnosticRequest(invalid));
  invalid = wire;
  invalid.set("viewport", codec::encode(c::ViewportStamp{3, 2}));
  CHECK_FALSE(codec::decodeMaterialDiagnosticRequest(invalid));

  c::FrameData frame;
  frame.view = camera.worldMatrix;
  frame.projection = camera.worldMatrix;
  c::MaterialDiagnosticPair pair{request.document, request.apply, request.generation, request.target,
      asset(6), {0.5f, 0.3f, 0.1f}, {frame, frame},
      {{{request.paths[0], 800, 600}, {request.paths[1], 800, 600}}}};
  CHECK(codec::decodeMaterialDiagnosticPair(overTheWire(codec::encode(pair)), request));
  auto mismatch = pair;
  mismatch.frames[1].projection[0] = 2;
  CHECK_FALSE(codec::decodeMaterialDiagnosticPair(codec::encode(mismatch), request));
  mismatch = pair;
  mismatch.target.material = asset(7);
  CHECK_FALSE(codec::decodeMaterialDiagnosticPair(codec::encode(mismatch), request));
  mismatch = pair;
  mismatch.images[1].height = 540;
  CHECK_FALSE(codec::decodeMaterialDiagnosticPair(codec::encode(mismatch), request));
}

TEST_CASE("normal and roughness triplet is exact and additive", "[remote][codec]") {
  namespace c = atlantis::connection;
  c::ViewportCamera camera{};
  camera.worldMatrix = {1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,5,1};
  camera.fovYRadians = 1;
  camera.nearZ = 0.1f;
  camera.farZ = 100;
  const c::NormalRoughnessDiagnosticRequest request{{entity(1), 7}, {entity(2).bytes}, 4, camera,
      {960, 540}, {entity(3), asset(4), asset(5)}, {"shaded.png", "normal.png", "roughness.png"}, {}};
  const auto wire = overTheWire(codec::encode(request));
  const auto decoded = codec::decodeNormalRoughnessDiagnosticRequest(wire);
  REQUIRE(decoded);
  CHECK(decoded->paths == request.paths);
  CHECK_FALSE(codec::decodeMaterialDiagnosticRequest(wire));
  auto malformed = wire;
  malformed.set("extra", atlantis::connection::json::Value());
  CHECK_FALSE(codec::decodeNormalRoughnessDiagnosticRequest(malformed));
  c::NormalRoughnessDiagnosticTriplet set{
      request.document, request.apply, request.generation, request.target, asset(6), {}, 0.5f, {}, {}};
  for (std::size_t i = 0; i < set.images.size(); ++i) set.images[i] = {request.paths[i], 960, 540};
  auto reply = overTheWire(codec::encode(set));
  const auto parsed = codec::decodeNormalRoughnessDiagnosticTriplet(reply, request);
  REQUIRE(parsed);
  CHECK(parsed->normalMap == asset(6));
  CHECK_FALSE(parsed->packedMap);
  reply.set("roughnessFactor", atlantis::connection::json::Value::number(2.0f));
  CHECK_FALSE(codec::decodeNormalRoughnessDiagnosticTriplet(reply, request));
  set.frames[2].projection[0] = 1;
  CHECK_FALSE(codec::decodeNormalRoughnessDiagnosticTriplet(codec::encode(set), request));
  set.frames[2].projection[0] = 0;
  set.images[2].path = request.paths[1];
  CHECK_FALSE(codec::decodeNormalRoughnessDiagnosticTriplet(codec::encode(set), request));
  c::RuntimeStatus status{};
  status.supportsNormalRoughnessDiagnosticCapture = true;
  CHECK(codec::decodeStatus(overTheWire(codec::encode(status))) == status);
  auto statusWire = codec::encode(status);
  statusWire.set("supportsNormalRoughnessDiagnosticCapture", atlantis::connection::json::Value::string("true"));
  REQUIRE(codec::decodeStatus(statusWire));
  CHECK_FALSE(codec::decodeStatus(statusWire)->supportsNormalRoughnessDiagnosticCapture);
}

TEST_CASE("metallic and environment triplet is exact and additive", "[remote][codec]") {
  namespace c = atlantis::connection;
  c::ViewportCamera camera{};
  camera.worldMatrix = {1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,5,1};
  camera.fovYRadians = 1;
  camera.nearZ = 0.1f;
  camera.farZ = 100;
  const c::MetallicEnvironmentDiagnosticRequest request{{entity(1), 7}, {entity(2).bytes}, 4, camera,
      {960, 540}, {entity(3), asset(4), asset(5)}, {"normal.png", "control.png", "metallic.png"}, {}};
  const auto wire = overTheWire(codec::encode(request));
  const auto decoded = codec::decodeMetallicEnvironmentDiagnosticRequest(wire);
  REQUIRE(decoded);
  CHECK(decoded->paths == request.paths);
  CHECK_FALSE(codec::decodeMaterialDiagnosticRequest(wire));
  auto malformed = wire;
  malformed.set("extra", atlantis::connection::json::Value());
  CHECK_FALSE(codec::decodeMetallicEnvironmentDiagnosticRequest(malformed));
  c::MetallicEnvironmentDiagnosticTriplet set{
      request.document, request.apply, request.generation, request.target, asset(6), 0.5f, true, asset(7), {}, {}};
  for (std::size_t i = 0; i < set.images.size(); ++i) set.images[i] = {request.paths[i], 960, 540};
  auto reply = overTheWire(codec::encode(set));
  const auto parsed = codec::decodeMetallicEnvironmentDiagnosticTriplet(reply, request);
  REQUIRE(parsed);
  CHECK(parsed->packedMap == asset(6));
  CHECK(parsed->usesEnvironmentSpecular);
  CHECK(parsed->environmentAsset == asset(7));
  set.usesEnvironmentSpecular = false;
  const auto directOnly = codec::decodeMetallicEnvironmentDiagnosticTriplet(codec::encode(set), request);
  REQUIRE(directOnly);
  CHECK_FALSE(directOnly->usesEnvironmentSpecular);
  CHECK(directOnly->environmentAsset == asset(7));
  reply.set("metallicFactor", atlantis::connection::json::Value::number(2.0f));
  CHECK_FALSE(codec::decodeMetallicEnvironmentDiagnosticTriplet(reply, request));
  set.frames[2].projection[0] = 1;
  CHECK_FALSE(codec::decodeMetallicEnvironmentDiagnosticTriplet(codec::encode(set), request));
  set.frames[2].projection[0] = 0;
  set.images[2].path = request.paths[1];
  CHECK_FALSE(codec::decodeMetallicEnvironmentDiagnosticTriplet(codec::encode(set), request));
  c::RuntimeStatus status{};
  status.supportsMetallicEnvironmentDiagnosticCapture = true;
  CHECK(codec::decodeStatus(overTheWire(codec::encode(status))) == status);
  auto statusWire = codec::encode(status);
  statusWire.set("supportsMetallicEnvironmentDiagnosticCapture", atlantis::connection::json::Value::string("true"));
  REQUIRE(codec::decodeStatus(statusWire));
  CHECK_FALSE(codec::decodeStatus(statusWire)->supportsMetallicEnvironmentDiagnosticCapture);
}

TEST_CASE("glass diagnostics correlate the bookmark pixel and exact output roles", "[remote][codec]") {
  namespace c = atlantis::connection;
  using c::json::Value;
  const c::ViewportCamera camera{{1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,5,1}, 1, 0.1f, 100};
  const c::GlassDiagnosticRequest request{{{entity(1), 7}, {entity(2).bytes}, 4, camera, {960, 540},
                                          {481, 270}, c::ViewportStamp{4, 3}},
      {entity(3), asset(4), asset(5)}, {"D:/normal.png", "D:/alpha.png"}};
  auto wire = overTheWire(codec::encode(request));
  const auto parsed = codec::decodeGlassDiagnosticRequest(wire);
  REQUIRE(parsed);
  CHECK(parsed->observation == request.observation);
  CHECK(parsed->target == request.target);
  CHECK_FALSE(codec::decodeMaterialDiagnosticRequest(wire));
  auto moved = request.observation;
  ++moved.pixel[0];
  CHECK_FALSE(codec::decodeGlassBindingPick(codec::encode(c::GlassBindingPick{moved, request.target, 2}),
                                           request.observation));
  moved.pixel[0] = moved.extent.width;
  CHECK_FALSE(codec::decodeGlassObservation(codec::encode(moved)));
  c::GlassDiagnosticPair pair{request.observation, request.target, asset(6), 0.5f, {},
      {c::CapturedImage{request.paths[0], 960, 540}, c::CapturedImage{request.paths[1], 960, 540}}};
  auto response = overTheWire(codec::encode(pair));
  REQUIRE(codec::decodeGlassDiagnosticPair(response, request));
  response.set("alphaMode", Value::string("Mask"));
  CHECK_FALSE(codec::decodeGlassDiagnosticPair(response, request));
  std::swap(pair.images[0], pair.images[1]);
  CHECK_FALSE(codec::decodeGlassDiagnosticPair(codec::encode(pair), request));
  std::swap(pair.images[0], pair.images[1]);
  pair.frames[1].projection[0] = 1;
  CHECK_FALSE(codec::decodeGlassDiagnosticPair(codec::encode(pair), request));
  c::RuntimeStatus status{};
  CHECK_FALSE(codec::decodeStatus(codec::encode(status))->supportsGlassDiagnosticCapture);
  status.supportsGlassDiagnosticCapture = true;
  CHECK(codec::decodeStatus(overTheWire(codec::encode(status))) == status);
  auto capability = codec::encode(status);
  capability.set("supportsGlassDiagnosticCapture", Value::string("true"));
  CHECK_FALSE(codec::decodeStatus(capability)->supportsGlassDiagnosticCapture);
}

TEST_CASE("directional shadow pair requires one correlated rendering basis", "[remote][codec][directional-shadow]") {
  namespace c = atlantis::connection;
  const c::ViewportCamera camera{{1,0,0,0,0,1,0,0,0,0,1,0,0,0,2,1}, 1.0f, 0.1f, 200.0f};
  const c::DirectionalShadowDiagnosticRequest request{{entity(1), 7}, {entity(2).bytes}, 4, camera, {800,600},
      {"D:/normal.png", "D:/unshadowed.png"}, c::ViewportStamp{4,2}};
  const auto wire = overTheWire(codec::encode(request));
  const auto decoded = codec::decodeDirectionalShadowDiagnosticRequest(wire);
  REQUIRE(decoded);
  CHECK(codec::encode(*decoded) == wire);
  auto changed = wire;
  changed.set("viewport", codec::encode(c::ViewportStamp{3,2}));
  CHECK_FALSE(codec::decodeDirectionalShadowDiagnosticRequest(changed));
  changed = wire;
  changed.set("extent", json::parse(R"({"width":1920,"height":1081})").value());
  CHECK_FALSE(codec::decodeDirectionalShadowDiagnosticRequest(changed));

  c::FrameData frame;
  frame.view = camera.worldMatrix;
  frame.projection = camera.worldMatrix;
  frame.directionalLights.push_back({{0,-1,0},{1,1,1},1.0f});
  c::DirectionalShadowDiagnosticPair pair{request.document, request.apply, request.generation, entity(3), frame,
      {{{request.paths[0],800,600},{request.paths[1],800,600}}}};
  const auto reply = overTheWire(codec::encode(pair));
  CHECK(codec::decodeDirectionalShadowDiagnosticPair(reply, request));
  auto mismatch = pair;
  mismatch.images[1].path = request.paths[0];
  CHECK_FALSE(codec::decodeDirectionalShadowDiagnosticPair(codec::encode(mismatch), request));
  mismatch = pair;
  mismatch.frame.directionalLights.front().intensity = 0.0f;
  CHECK_FALSE(codec::decodeDirectionalShadowDiagnosticPair(codec::encode(mismatch), request));
  auto contradictory = reply;
  auto captures = contradictory.find("captures")->asArray();
  auto second = *captures[1].find("capture");
  auto data = *second.find("data");
  data.set("exposureCompensationEv", json::Value::number(1.0f));
  second.set("data", std::move(data));
  captures[1].set("capture", std::move(second));
  auto array = json::Value::array();
  for (auto& item : captures) array.push(std::move(item));
  contradictory.set("captures", std::move(array));
  CHECK_FALSE(codec::decodeDirectionalShadowDiagnosticPair(contradictory, request));
}

TEST_CASE("codec: every PropertyValue alternative round-trips", "[remote][codec]") {
  const std::vector<access::PropertyValue> values = {
      access::PropertyValue(std::uint64_t{0}),
      access::PropertyValue(std::numeric_limits<std::uint64_t>::max()),
      access::PropertyValue(12.0f),
      access::PropertyValue(-0.0f),
      access::PropertyValue(0.1f),
      access::PropertyValue(std::nanf("")),
      access::PropertyValue(std::numeric_limits<float>::infinity()),
      access::PropertyValue(-std::numeric_limits<float>::infinity()),
      access::PropertyValue(std::array<float, 3>{-39.615f, 3.255f, -5.032f}),
      access::PropertyValue(std::array<float, 4>{1.0f, 0.8f, 0.55f, 1.0f}),
      access::PropertyValue(asset(7)),
      access::PropertyValue(AssetGuid{}),  // nil survives too
      access::PropertyValue(entity(3)),
      access::PropertyValue(EntityGuid{}),
      access::PropertyValue(access::EnumValue{1}),
      access::PropertyValue(access::EnumValue{-5}),
      access::PropertyValue(access::Absent{}),
  };
  for (const access::PropertyValue& value : values) {
    INFO(json::write(codec::encode(value)));
    const auto back = codec::decodePropertyValue(overTheWire(codec::encode(value)));
    REQUIRE(back.has_value());
    CHECK(sameBits(*back, value));
  }
  CHECK(json::write(codec::encode(access::PropertyValue(std::uint64_t{18446744073709551615ULL}))) ==
        R"({"u64":"18446744073709551615"})");
  CHECK(json::write(codec::encode(access::PropertyValue(std::nanf("")))) == R"({"f32":"nan"})");
  CHECK(json::write(codec::encode(access::PropertyValue(access::Absent{}))) == R"({"absent":true})");
}

TEST_CASE("codec: malformed PropertyValues are refused", "[remote][codec]") {
  for (const std::string_view bad :
       {R"({"u64":12})", R"({"u64":"-1"})", R"({"u64":"18446744073709551616"})", R"({"f32":"NaN"})",
        R"({"vec3":[1,2]})", R"({"vec4":[1,2,3,"x"]})", R"({"enum":1.5})", R"({"absent":false})",
        R"({"assetGuid":"nope"})", R"({"f32":1,"u64":"1"})", R"({})", R"([])", R"({"bogus":1})"}) {
    INFO(bad);
    CHECK_FALSE(codec::decodePropertyValue(json::parse(bad).value()).has_value());
  }
}

TEST_CASE("codec: every command kind round-trips", "[remote][codec]") {
  using atlantis::world::Light;
  const access::PropertyAddress address{entity(1), typeOf<Light>(), atlantis::schema::fieldId("world::Light", "intensity")};
  const std::vector<access::Command> commands = {
      access::CreateEntity{entity(1)},
      access::DestroyEntity{entity(2)},
      access::AddComponent{entity(1), typeOf<Light>()},
      access::RemoveComponent{entity(1), typeOf<Light>()},
      access::SetProperty{address, 24.0f},
      access::SetProperty{address, std::nanf("")},
  };
  for (const access::Command& command : commands) {
    INFO(json::write(codec::encode(command)));
    const auto back = codec::decodeCommand(overTheWire(codec::encode(command)));
    REQUIRE(back.has_value());
    REQUIRE(back->index() == command.index());
    if (const auto* set = std::get_if<access::SetProperty>(&command)) {
      const auto& backSet = std::get<access::SetProperty>(*back);
      CHECK(backSet.address == set->address);
      CHECK(sameBits(backSet.value, set->value));
    } else {
      CHECK(json::write(codec::encode(*back)) == json::write(codec::encode(command)));
    }
  }
  CHECK_FALSE(codec::decodeCommand(json::parse(R"({"kind":"Teleport","entity":"x"})").value()).has_value());
}

TEST_CASE("codec: every event kind round-trips", "[remote][codec]") {
  using atlantis::world::Transform;
  const access::PropertyAddress address{entity(4), typeOf<Transform>(),
                                        atlantis::schema::fieldId("world::Transform", "position")};
  const std::vector<access::Event> events = {
      access::EntityCreated{entity(1)},
      access::EntityDestroyed{entity(2)},
      access::ComponentAdded{entity(3), typeOf<Transform>()},
      access::ComponentRemoved{entity(3), typeOf<Transform>()},
      access::PropertyChanged{address, std::array<float, 3>{1.0f, 2.0f, 3.0f}},
  };
  for (const access::Event& event : events) {
    const auto back = codec::decodeEvent(overTheWire(codec::encode(event)));
    REQUIRE(back.has_value());
    CHECK(*back == event);
  }
}

TEST_CASE("codec: failures with every AccessError, tickets and connection errors round-trip", "[remote][codec]") {
  for (int e = 0; e <= static_cast<int>(access::AccessError::ActiveCameraProtected); ++e) {
    const access::CommandFailure failure{access::CommandTicket{static_cast<std::uint64_t>(1000 + e)},
                                         static_cast<access::AccessError>(e)};
    const auto back = codec::decodeFailure(overTheWire(codec::encode(failure)));
    REQUIRE(back.has_value());
    CHECK(*back == failure);
  }
  const access::TransactionTicket ticket{access::CommandTicket{41}, 3};
  CHECK(codec::decodeTransactionTicket(overTheWire(codec::encode(ticket))) == ticket);
  CHECK(codec::decodeTransactionTicket(overTheWire(codec::encode(access::TransactionTicket{}))) ==
        access::TransactionTicket{});
  CHECK(codec::decodeConnectionError(codec::encodeConnectionError(
            atlantis::connection::ConnectionError::UnknownSubscription)) ==
        atlantis::connection::ConnectionError::UnknownSubscription);
  CHECK_FALSE(codec::decodeAccessError(json::Value::string("Bogus")).has_value());
}

TEST_CASE("codec: event filters round-trip", "[remote][codec]") {
  using atlantis::connection::EventFilter;
  using atlantis::connection::EventKind;
  using atlantis::connection::EventKindSet;
  const std::vector<EventFilter> filters = {
      EventFilter{},
      EventFilter{EventKindSet(), {}, {}},
      EventFilter{EventKindSet::only(EventKind::PropertyChanged), entity(9), typeOf<atlantis::world::Light>()},
      EventFilter{EventKindSet::only(EventKind::EntityCreated).with(EventKind::EntityDestroyed), {}, {}},
  };
  for (const EventFilter& filter : filters) {
    const auto back = codec::decodeFilter(overTheWire(codec::encode(filter)));
    REQUIRE(back.has_value());
    CHECK(back->kinds == filter.kinds);
    CHECK(back->entity == filter.entity);
    CHECK(back->component == filter.component);
  }
}

TEST_CASE("codec: TypeIds are 0x plus 16 hex digits", "[remote][codec]") {
  CHECK(json::write(codec::encodeTypeId(TypeId{0x00ab})) == R"("0x00000000000000ab")");
  CHECK(codec::decodeTypeId(json::Value::string("0xffffffffffffffff")) == TypeId{~0ULL});
  CHECK_FALSE(codec::decodeTypeId(json::Value::string("0xFFFFFFFFFFFFFFFF")).has_value());  // lowercase only
  CHECK_FALSE(codec::decodeTypeId(json::Value::string("0x1")).has_value());
}

TEST_CASE("codec: the World schema's descriptors survive, field by field", "[remote][codec]") {
  const auto schema = atlantis::world::worldSchema();
  codec::OwnedSchema decoded;
  REQUIRE(decoded.decode(overTheWire(codec::encodeSchema(schema))));
  REQUIRE(decoded.types().size() == schema.size());
  for (std::size_t t = 0; t < schema.size(); ++t) {
    const auto& a = schema[t];
    const auto& b = decoded.types()[t];
    INFO(a.name);
    CHECK(a.id == b.id);
    CHECK(a.name == b.name);
    CHECK(a.kind == b.kind);
    CHECK(a.schemaVersion == b.schemaVersion);
    REQUIRE(a.fields.size() == b.fields.size());
    for (std::size_t f = 0; f < a.fields.size(); ++f) {
      CHECK(a.fields[f].id == b.fields[f].id);
      CHECK(a.fields[f].name == b.fields[f].name);
      CHECK(a.fields[f].kind == b.fields[f].kind);
      CHECK(a.fields[f].primitive == b.fields[f].primitive);
      CHECK(a.fields[f].type == b.fields[f].type);
      CHECK(a.fields[f].flags == b.fields[f].flags);
      CHECK(a.fields[f].byteOffset == b.fields[f].byteOffset);
    }
    REQUIRE(a.constants.size() == b.constants.size());
    for (std::size_t c = 0; c < a.constants.size(); ++c) {
      CHECK(a.constants[c].name == b.constants[c].name);
      CHECK(a.constants[c].value == b.constants[c].value);
    }
  }
  // The decoded descriptors view the owner's own storage, not the source's.
  CHECK(decoded.types()[0].name.data() != schema[0].name.data());
  CHECK_FALSE(decoded.decode(json::parse(R"([{"id":"0x1"}])").value()));
}

// Spec 0064 / ADR-0128 (Plan 0064 M3): the control camera, rays and hits.
TEST_CASE("codec: viewport cameras, rays and ray hits round-trip; NoGeometry is a control error",
          "[remote][codec][camera]") {
  namespace connection = atlantis::connection;
  connection::ViewportCamera camera;
  for (std::size_t i = 0; i < 16; ++i) camera.worldMatrix[i] = 0.25f * static_cast<float>(i) - 1.0f;
  camera.fovYRadians = 0.9f;
  camera.nearZ = 0.05f;
  camera.farZ = 2000.0f;
  CHECK(codec::decodeViewportCamera(codec::encode(camera)) == std::optional<connection::ViewportCamera>{camera});
  const connection::Ray ray{{1.0f, -2.0f, 3.0f}, {0.6f, 0.0f, -0.8f}};
  CHECK(codec::decodeRay(codec::encode(ray)) == std::optional<connection::Ray>{ray});
  const connection::RayHit hit{atlantis::asset_system::parseEntityGuid("52052052-0001-4052-8052-000000000001").value(),
                               12.5f};
  CHECK(codec::decodeRayHit(codec::encode(hit)) == std::optional<connection::RayHit>{hit});
  CHECK(codec::decodeControlError(codec::encodeControlError(connection::ControlError::NoGeometry)) ==
        std::optional<connection::ControlError>{connection::ControlError::NoGeometry});
  CHECK_FALSE(codec::decodeViewportCamera(json::Value::object()).has_value());
  CHECK_FALSE(codec::decodeRay(json::Value::object()).has_value());
  CHECK_FALSE(codec::decodeRayHit(json::Value::object()).has_value());
}

TEST_CASE("remote codec: only opted-in document states carry the source fingerprint", "[remote][codec][authoring]") {
  namespace a = atlantis::connection::authoring;
  a::DocumentState state{{entity(7), 3}, asset(2), "scene.scene.txt", a::Provenance::HandAuthored, 2, true};
  const auto absent = overTheWire(codec::encode(state, true));
  REQUIRE(absent.find("sourceFingerprint"));
  CHECK(absent.find("sourceFingerprint")->isNull());
  CHECK(codec::decodeDocumentState(absent, true) == state);
  state.sourceFingerprint = std::string(64, 'a');
  const auto witness = overTheWire(codec::encode(state, true));
  CHECK(codec::decodeDocumentState(witness, true) == state);
  CHECK_FALSE(codec::decodeDocumentState(witness));
  CHECK_FALSE(codec::encode(state).find("sourceFingerprint"));
  CHECK_FALSE(codec::decodeDocumentState(codec::encode(state), true));
  auto invalid = witness;
  invalid.set("sourceFingerprint", json::Value::string(std::string(64, 'A')));
  CHECK_FALSE(codec::decodeDocumentState(invalid, true));
  invalid = witness;
  invalid.set("environment", json::Value());
  CHECK_FALSE(codec::decodeDocumentState(invalid, true));
  invalid = witness;
  invalid.set("provenance", json::Value::string("Imported"));
  CHECK_FALSE(codec::decodeDocumentState(invalid, true));
}

TEST_CASE("remote codec: scene environment extensions preserve the old document shape", "[remote][codec][environment]") {
  namespace c = atlantis::connection;
  namespace a = c::authoring;
  const a::DocumentToken token{entity(7), 2};
  a::DocumentState document{token, asset(2), "scene.scene.txt", a::Provenance::HandAuthored, 2, false};
  const auto legacy = overTheWire(codec::encode(document));
  CHECK(legacy.asObject().size() == 7);
  CHECK(codec::decodeDocumentState(legacy) == document);
  document.environment = a::SceneEnvironmentChoice{};
  const auto optedIn = overTheWire(codec::encode(document));
  REQUIRE(optedIn.find("environment"));
  CHECK(optedIn.find("environment")->isNull());
  CHECK(codec::decodeDocumentState(optedIn) == document);

  auto sky = document;
  sky.environment.reset();
  for (bool black : {false, true}) {
    sky.blackSkyBackground = black;
    const auto read = overTheWire(codec::encode(sky));
    CHECK(codec::decodeDocumentState(read) == sky);
    CHECK_FALSE(codec::decodeDocumentState(read, true));
    auto wire = overTheWire(codec::encode(a::Command{a::SetSceneSkyBackground{token, black}}));
    const auto parsed = codec::decodeAuthoringCommand(wire);
    REQUIRE(parsed);
    CHECK(codec::encode(*parsed) == wire);
    auto mixed = wire;
    mixed.set("environment", json::Value());
    CHECK_FALSE(codec::decodeAuthoringCommand(mixed));
    c::RuntimeStatus settled{false, 4, asset(2), 1};
    settled.sceneBlackSkyBackground = black;
    CHECK(codec::decodeStatus(overTheWire(codec::encode(settled))) == settled);
  }
  auto invalidSky = overTheWire(codec::encode(a::Command{a::SetSceneSkyBackground{token, true}}));
  invalidSky.set("skyBackground", json::Value::string("Black"));
  CHECK_FALSE(codec::decodeAuthoringCommand(invalidSky));

  const a::SetSceneEnvironment set{token, {asset(4)}};
  auto command = overTheWire(codec::encode(a::Command{set}));
  auto decoded = codec::decodeAuthoringCommand(command);
  REQUIRE(decoded);
  CHECK(codec::encode(*decoded) == command);
  command.set("extra", json::Value());
  CHECK_FALSE(codec::decodeAuthoringCommand(command));

  a::ApplyRecord failed{{a::ApplyId{entity(8).bytes}, 3}, a::ApplyState::Failed};
  failed.error = a::ReloadError::RenderPreparationFailed;
  failed.environmentDetail = a::SceneEnvironmentApplyDetail{set.choice, a::SceneEnvironmentFailure::BuildOpenRequired};
  CHECK(codec::decodeApplyRecord(overTheWire(codec::encode(failed))) == failed);

  c::RuntimeStatus status{false, 4, asset(2), 1};
  status.sceneEnvironment = c::EffectiveSceneEnvironment{true, asset(4)};
  CHECK(codec::decodeStatus(overTheWire(codec::encode(status))) == status);
}

TEST_CASE("viewport rectangle replies prove their exact basis and node order", "[remote][codec][marquee]") {
  namespace c = atlantis::connection;
  const std::array<float, 16> identity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const c::ViewportRectangleRequest request{{4, 8}, {identity, 1, 0.125f, 16}, 160, 90, {10, 12, 50, 40}};
  const auto input = overTheWire(codec::encode(request));
  CHECK(codec::decodeViewportRectangleRequest(input) == request);
  auto extra = input;
  extra.set("unexpected", json::Value::boolean(true));
  CHECK_FALSE(codec::decodeViewportRectangleRequest(extra));

  c::ViewportRectanglePick result{request, {entity(1), entity(2)}};
  REQUIRE(codec::decodeViewportRectanglePick(overTheWire(codec::encode(result)), request));
  result.basis.stamp.revision++;
  CHECK_FALSE(codec::decodeViewportRectanglePick(overTheWire(codec::encode(result)), request));
  result.basis = request;
  for (auto nodes : {std::vector{entity(2), entity(1)}, std::vector{entity(1), entity(1)},
                     std::vector{EntityGuid{}}}) {
    result.nodes = std::move(nodes);
    CHECK_FALSE(codec::decodeViewportRectanglePick(overTheWire(codec::encode(result)), request));
  }
  result.nodes.clear();
  REQUIRE(codec::decodeViewportRectanglePick(overTheWire(codec::encode(result)), request));
  CHECK(codec::decodeStatus(codec::encode(c::RuntimeStatus{}))->supportsViewportRectanglePick == false);
  c::RuntimeStatus supported{};
  supported.supportsViewportRectanglePick = true;
  CHECK(codec::decodeStatus(codec::encode(supported))->supportsViewportRectanglePick);
}


TEST_CASE("Playtest wire discriminates operations and validates presentation settlement", "[remote][playtest]") {
  namespace c = atlantis::connection;
  const c::ViewportCamera camera{{1,0,0,0, 0,1,0,0, 0,0,1,0, 0,2,5,1}, 1, 0.1f, 100};
  const auto entity = atlantis::asset_system::parseEntityGuid("12345678-1234-4234-8234-123456781234").value();
  const auto apply = c::authoring::parseApplyId("23456789-1234-4234-8234-123456781234").value();
  const std::array<c::PlaytestRequest, 4> operations{
      c::PlaytestStatusRequest{3}, c::PlaytestBegin{3, {entity, 4}, apply, 5, entity},
      c::PlaytestPose{3, 5, 1, camera}, c::PlaytestEnd{3}};
  for (const auto& request : operations) {
    auto encoded = codec::encode(request);
    const auto decoded = codec::decodePlaytestRequest(encoded);
    REQUIRE(decoded.has_value());
    CHECK(codec::encode(*decoded) == encoded);
    encoded.set("owner", json::Value::number(std::uint64_t{1}));
    CHECK_FALSE(codec::decodePlaytestRequest(encoded));
  }
  const c::PlaytestStatus active{c::PlaytestPhase::Playing, 3, 5, 1, 2, camera};
  auto encoded = codec::encode(active);
  CHECK(codec::decodePlaytestStatus(encoded) == active);
  encoded.set("marker", json::Value{});
  CHECK_FALSE(codec::decodePlaytestStatus(encoded));
  CHECK(codec::decodePlaytestError(codec::encode(c::PlaytestError::NotOwner)) == c::PlaytestError::NotOwner);
}
