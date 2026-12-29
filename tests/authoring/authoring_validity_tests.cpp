#include "authoring_fixture.h"

#include <atlantis/asset_system/scene_semantic_schema.h>
#include <atlantis/asset_system/scene_types.h>

#include <cmath>
#include <functional>
#include <limits>
#include <set>

// Plan 0065 M2 (P2; Spec 0065 R5; ADR-0130 D1, V-1): the document is valid
// after every applied transaction. One refusal per sceneSchema() constraint,
// by its own name -- the Spec 0049 conformance cases
// (tests/asset_system/scene_conformance_tests.cpp, constraintCases()) reached
// through commands -- and one per field domain; each registry is held
// complete against the schema.

using namespace authoring_test;

TEST_CASE("authoring: a local point shadow transfers atomically and survives save and reopen",
          "[authoring][local_shadow]") {
  auto document = baseScene();
  auto other = document.nodes.back();
  other.guid = entity(4);
  document.nodes.push_back(other);
  Fixture f(document);
  auto& connection = *f.connection;
  const auto mark = [&](std::size_t node, bool enabled) {
    return ac::SetProperty{address(node, kLight, field("Light", "castLocalShadow")), wa::EnumValue{enabled ? 1 : 0}};
  };
  REQUIRE_FALSE(refusalOf(connection, {mark(2, true)}));
  CHECK(refusalOf(connection, {mark(3, true)}) == ac::Error::InvalidLocalShadowSelection);
  CHECK(f.document().nodes[2].light->castLocalShadow == scene::LocalShadowSwitch::On);
  REQUIRE_FALSE(refusalOf(connection, {mark(3, true), mark(2, false)}));
  REQUIRE(connection.save().isOk());
  CHECK(readText(f.source).starts_with("atlantis_scene_source_version: 12"));
  AuthoringSession reopened(DocumentSource{sceneGuid(), HandAuthored{f.source}});
  auto reopenedConnection = reopened.connect();
  REQUIRE(reopenedConnection->open().isOk());
  REQUIRE(reopened.document() != nullptr);
  CHECK(reopened.document()->nodes[2].light->castLocalShadow == scene::LocalShadowSwitch::Off);
  CHECK(reopened.document()->nodes[3].light->castLocalShadow == scene::LocalShadowSwitch::On);
  REQUIRE_FALSE(refusalOf(*reopenedConnection, {mark(3, false)}));
  REQUIRE(reopenedConnection->save().isOk());
  CHECK(readText(f.source) == textOf(document));
}

TEST_CASE("authoring: directional shadow offset persists and can clear with a kind change",
          "[authoring][shadow]") {
  auto sceneInput = baseScene();
  auto& light = *sceneInput.nodes[2].light;
  light.kind = scene::LightKind::Directional;
  light.range = 0.0f;
  Fixture f(sceneInput);
  auto& connection = *f.connection;
  const auto set = [](std::string_view fieldName, ac::PropertyValue value) {
    return ac::SetProperty{address(2, kLight, field("Light", fieldName)), std::move(value)};
  };
  REQUIRE_FALSE(refusalOf(connection, {set("shadowDepthOffset", 1.5f)}));
  REQUIRE(connection.save().isOk());
  CHECK(readText(f.source).starts_with("atlantis_scene_source_version: 15"));
  AuthoringSession reopened(DocumentSource{sceneGuid(), HandAuthored{f.source}});
  auto client = reopened.connect();
  REQUIRE(client->open().isOk());
  REQUIRE(reopened.document());
  CHECK(reopened.document()->nodes[2].light->shadowDepthOffset == 1.5f);
  const auto point = set("kind", wa::EnumValue{static_cast<std::int64_t>(scene::LightKind::Point)});
  const auto range = set("range", 4.0f);
  CHECK(refusalOf(*client, {point, range}) == ac::Error::FieldOutOfDomain);
  REQUIRE_FALSE(refusalOf(*client, {set("shadowDepthOffset", 8.0f), set("shadowWidth", 32.0f)}));
  REQUIRE(client->save().isOk());
  CHECK(readText(f.source).starts_with("atlantis_scene_source_version: 21"));
  CHECK(refusalOf(*client, {point, range, set("shadowDepthOffset", 0.0f)}) == ac::Error::FieldOutOfDomain);
  CHECK(reopened.document()->nodes[2].light->shadowWidth == 32.0f);
  CHECK(reopened.document()->nodes[2].light->shadowDepthOffset == 8.0f);
  REQUIRE_FALSE(refusalOf(*client, {set("shadowPcf", wa::EnumValue{1})}));
  REQUIRE(client->save().isOk());
  CHECK(readText(f.source).starts_with("atlantis_scene_source_version: 23"));
  CHECK(refusalOf(*client, {point, range, set("shadowDepthOffset", 0.0f), set("shadowWidth", 16.0f)}) ==
        ac::Error::FieldOutOfDomain);
  CHECK(reopened.document()->nodes[2].light->shadowPcf == scene::ShadowPcfSwitch::On);
  REQUIRE_FALSE(refusalOf(*client, {point, range, set("shadowDepthOffset", 0.0f), set("shadowWidth", 16.0f),
                                    set("shadowPcf", wa::EnumValue{0})}));
  CHECK(reopened.document()->nodes[2].light->shadowPcf == scene::ShadowPcfSwitch::Off);
  CHECK(reopened.document()->nodes[2].light->shadowWidth == 16.0f);
  CHECK(reopened.document()->nodes[2].light->shadowDepthOffset == 0.0f);
}

TEST_CASE("authoring: one planar receiver transfers and survives save and reopen",
          "[authoring][planar_reflection]") {
  auto document = baseScene();
  auto second = document.nodes[kMeshNode];
  second.guid = entity(4);
  document.nodes.push_back(second);
  Fixture f(document);
  auto& connection = *f.connection;
  const auto mark = [](std::size_t node, bool on) {
    return ac::SetProperty{address(node, kRenderable, field("Renderable", "planarReflection")),
                           wa::EnumValue{on ? 1 : 0}};
  };
  REQUIRE_FALSE(refusalOf(connection, {mark(kMeshNode, true)}));
  CHECK(refusalOf(connection, {mark(3, true)}) == ac::Error::FieldOutOfDomain);
  REQUIRE_FALSE(refusalOf(connection, {mark(3, true), mark(kMeshNode, false)}));
  REQUIRE(connection.save().isOk());
  CHECK(readText(f.source).starts_with("atlantis_scene_source_version: 13"));
  AuthoringSession reopened(DocumentSource{sceneGuid(), HandAuthored{f.source}});
  auto client = reopened.connect();
  REQUIRE(client->open().isOk());
  REQUIRE(reopened.document());
  CHECK(reopened.document()->nodes[3].renderable->planarReflection == scene::PlanarReflectionSwitch::On);
  REQUIRE_FALSE(refusalOf(*client, {mark(3, false)}));
  REQUIRE(client->save().isOk());
  CHECK(readText(f.source) == textOf(document));
}

namespace {

struct ConstraintCase {
  scene::Constraint id;
  std::function<std::vector<ac::Command>()> commands;
  ac::Error expected;
};

[[nodiscard]] ac::Command setLight(std::uint32_t node, std::string_view leaf, ac::PropertyValue value) {
  return ac::SetProperty{ac::PropertyAddress{entity(node), kLight, field("Light", leaf)}, std::move(value)};
}

[[nodiscard]] std::vector<ConstraintCase> constraintCases() {
  using scene::Constraint;
  std::vector<ConstraintCase> out;
  out.push_back({Constraint::InvalidNodeName,
                 [] { return std::vector<ac::Command>{ac::SetNodeName{entity(1), std::string(256, 'a')}}; },
                 ac::Error::InvalidNodeName});
  out.push_back({Constraint::NonEmptyDocument,
                 [] {
                   return std::vector<ac::Command>{ac::SetActiveCamera{std::nullopt}, ac::DestroyNode{entity(2)},
                                                   ac::DestroyNode{entity(3)}, ac::DestroyNode{entity(1)}};
                 },
                 ac::Error::NonEmptyDocument});
  out.push_back({Constraint::NodeGuidNonNil,
                 [] { return std::vector<ac::Command>{ac::CreateNode{as::EntityGuid{}, 0, {}}}; },
                 ac::Error::NodeGuidNonNil});
  out.push_back({Constraint::NodeGuidUnique,
                 [] { return std::vector<ac::Command>{ac::CreateNode{entity(3), 0, {}}}; }, ac::Error::NodeGuidUnique});
  out.push_back({Constraint::ParentExists,
                 [] { return std::vector<ac::Command>{ac::SetParent{entity(2), entity(99)}}; }, ac::Error::ParentExists});
  out.push_back({Constraint::ParentAcyclic,  // node 1 (the camera) under node 2, which is under node 1
                 [] { return std::vector<ac::Command>{ac::SetParent{entity(1), entity(2)}}; }, ac::Error::ParentAcyclic});
  out.push_back({Constraint::ActiveCameraExists,
                 [] { return std::vector<ac::Command>{ac::SetActiveCamera{entity(99)}}; }, ac::Error::ActiveCameraExists});
  out.push_back({Constraint::ActiveCameraHasCamera,
                 [] { return std::vector<ac::Command>{ac::SetActiveCamera{entity(2)}}; },
                 ac::Error::ActiveCameraHasCamera});
  out.push_back({Constraint::ComponentExclusivity,  // the renderable node also a camera
                 [] { return std::vector<ac::Command>{ac::AddComponent{entity(2), kCamera}}; },
                 ac::Error::ComponentExclusivity});
  out.push_back({Constraint::LightRangeMatchesKind,  // a point light with range 0
                 [] { return std::vector<ac::Command>{setLight(3, "range", 0.0f)}; }, ac::Error::LightRangeMatchesKind});
  out.push_back({Constraint::MaxDirectionalLights,  // two directional lights (a new light's default kind)
                 [] {
                   return std::vector<ac::Command>{ac::CreateNode{entity(10), 3, {kLight}},
                                                   ac::CreateNode{entity(11), 4, {kLight}}};
                 },
                 ac::Error::MaxDirectionalLights});
  out.push_back({Constraint::MaxPointLights,  // kMaxPointLightsPerScene + 1 point lights
                 [] {
                   std::vector<ac::Command> commands;
                   for (std::uint32_t i = 0; i < as::kMaxPointLightsPerScene; ++i) {
                     const std::uint32_t node = 100 + i;
                     commands.push_back(ac::CreateNode{entity(node), 3, {kLight}});
                     commands.push_back(
                         setLight(node, "kind", wa::EnumValue{static_cast<std::int64_t>(scene::LightKind::Point)}));
                     commands.push_back(setLight(node, "range", 1.0f));
                   }
                   return commands;
                 },
                 ac::Error::MaxPointLights});
  out.push_back({Constraint::PlanarReflectionSelection,
                 [] {
                   return std::vector<ac::Command>{
                       ac::CreateNode{entity(4), 3, {kRenderable}},
                       ac::SetProperty{address(3, kRenderable, field("Renderable", "meshAsset")), asset(1)},
                       ac::SetProperty{address(3, kRenderable, field("Renderable", "planarReflection")),
                                       wa::EnumValue{1}}};
                 }, ac::Error::FieldOutOfDomain});
  out.push_back({Constraint::DirectionalShadowPcf,
                 [] { return std::vector<ac::Command>{setLight(3, "shadowPcf", wa::EnumValue{1})}; },
                 ac::Error::FieldOutOfDomain});
  out.push_back({Constraint::DirectionalShadowCascadeDistance,
                 [] { return std::vector<ac::Command>{setLight(3, "shadowCascadeDistance", 150.0f)}; },
                 ac::Error::FieldOutOfDomain});
  out.push_back({Constraint::DirectionalShadowWidth,
                 [] { return std::vector<ac::Command>{setLight(3, "shadowWidth", 24.0f)}; },
                 ac::Error::FieldOutOfDomain});
  out.push_back({Constraint::DirectionalShadowDepthOffset,
                 [] { return std::vector<ac::Command>{setLight(3, "shadowDepthOffset", 1.0f)}; },
                 ac::Error::FieldOutOfDomain});
  out.push_back({Constraint::ShadowGradeRange,
                 [] {
                   return std::vector<ac::Command>{ac::SetProperty{
                       address(kCameraNode, kCamera, field("CameraShadowGrade", "upper")), 0.030f}};
                 }, ac::Error::FieldOutOfDomain});
  out.push_back({Constraint::LocalShadowSelection,
                 [] {
                   return std::vector<ac::Command>{ac::CreateNode{entity(10), 3, {kLight}},
                       setLight(10, "castLocalShadow", wa::EnumValue{1})};
                 }, ac::Error::InvalidLocalShadowSelection});
  out.push_back({Constraint::AreaLightExtentsMatchKind,
                 [] { return std::vector<ac::Command>{setLight(3, "areaWidth", 2.0f)}; },
                 ac::Error::FieldOutOfDomain});
  out.push_back({Constraint::MaxAreaLights,
                 [] {
                   std::vector<ac::Command> commands;
                   for (std::uint32_t i = 0; i <= as::kMaxAreaLightsPerScene; ++i) {
                     const std::uint32_t node = 200 + i;
                     commands.push_back(ac::CreateNode{entity(node), 3, {kLight}});
                     commands.push_back(
                         setLight(node, "kind", wa::EnumValue{static_cast<std::int64_t>(scene::LightKind::Area)}));
                     commands.push_back(setLight(node, "range", 6.0f));
                     commands.push_back(setLight(node, "areaWidth", 2.0f));
                     commands.push_back(setLight(node, "areaHeight", 1.0f));
                   }
                   return commands;
                 },
                 ac::Error::FieldOutOfDomain});
  return out;
}

// One field domain of sceneSchema(): a value outside it at an address on the
// base scene.
struct DomainCase {
  FieldId field;
  ac::PropertyAddress address;
  ac::PropertyValue outside;
  ac::Error expected = ac::Error::FieldOutOfDomain;
};

[[nodiscard]] std::vector<DomainCase> domainCases() {
  const float nan = std::numeric_limits<float>::quiet_NaN();
  const float inf = std::numeric_limits<float>::infinity();
  const auto camera = [](std::string_view owner, std::string_view leaf, ac::PropertyValue v) {
    return DomainCase{field(owner, leaf), address(kCameraNode, kCamera, field(owner, leaf)), std::move(v)};
  };
  const auto light = [](std::string_view leaf, ac::PropertyValue v) {
    return DomainCase{field("Light", leaf), address(kLightNode, kLight, field("Light", leaf)), std::move(v)};
  };
  const auto transform = [](std::string_view leaf, ac::PropertyValue v) {
    return DomainCase{field("Transform", leaf), address(kCameraNode, kTransform, field("Transform", leaf)), std::move(v)};
  };
  return {
      transform("localPosition", std::array<float, 3>{0.0f, nan, 0.0f}),
      transform("localEulerAnglesRadians", std::array<float, 3>{inf, 0.0f, 0.0f}),
      transform("localScale", std::array<float, 3>{1.0f, 1.0f, -inf}),
      camera("Camera", "fovYRadians", nan),
      camera("Camera", "nearZ", inf),
      camera("Camera", "farZ", nan),
      camera("Camera", "exposureCompensationEv", as::kExposureCompensationEvMax + 1.0f),
      camera("Camera", "lookLutAsset", as::AssetGuid{}),
      camera("Camera", "lookLutStrength", 1.25f),
      camera("CameraDepthOfField", "focusDistance", 0.0f),
      camera("CameraDepthOfField", "farTransition", 0.0f),
      camera("CameraDepthOfField", "farBlurRadius", 3.0f),
      camera("CameraLens", "vignetteIntensity", 1.5f),
      camera("CameraLens", "vignetteSmoothness", -0.1f),
      camera("CameraLens", "vignetteRoundness", 1.5f),
      DomainCase{field("CameraLens", "vignetteRounded"),
                 address(kCameraNode, kCamera, field("CameraLens", "vignetteRounded")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      camera("CameraLens", "chromaticAberrationIntensity", -0.1f),
      camera("CameraAmbientOcclusion", "intensity", 5.0f),
      camera("CameraAmbientOcclusion", "radius", 0.1f),
      camera("CameraAmbientOcclusion", "maxRadiusPixels", 300.0f),
      camera("CameraFog", "color", std::array<float, 3>{0.0f, -1.0f, 0.0f}),
      camera("CameraFog", "density", -0.5f),
      camera("CameraFog", "height", inf),
      camera("CameraFog", "heightFalloff", -1.0f),
      camera("CameraFog", "maxOpacity", 1.5f),
      camera("CameraBloom", "strength", 2.0f),
      camera("CameraBloom", "threshold", -1.0f),
      camera("CameraShadowGrade", "strength", 1.5f),
      camera("CameraShadowGrade", "lower", -0.01f),
      camera("CameraShadowGrade", "upper", 1.01f),
      DomainCase{field("Camera", "screenSpaceDiffuseGi"),
                 address(kCameraNode, kCamera, field("Camera", "screenSpaceDiffuseGi")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("Camera", "temporalAntialiasing"),
                 address(kCameraNode, kCamera, field("Camera", "temporalAntialiasing")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("Camera", "ambientOcclusion"),
                 address(kCameraNode, kCamera, field("Camera", "ambientOcclusion")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("CameraDepthOfField", "mode"),
                 address(kCameraNode, kCamera, field("CameraDepthOfField", "mode")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("CameraShadowGrade", "mode"),
                 address(kCameraNode, kCamera, field("CameraShadowGrade", "mode")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("Light", "kind"), address(kLightNode, kLight, field("Light", "kind")), wa::EnumValue{5},
                 ac::Error::EnumValueOutOfRange},
      DomainCase{field("Light", "shadowPcf"), address(kLightNode, kLight, field("Light", "shadowPcf")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("Light", "castLocalShadow"), address(kLightNode, kLight, field("Light", "castLocalShadow")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      light("color", std::array<float, 3>{1.5f, 0.0f, 0.0f}),
      light("intensity", -2.0f),
      light("range", nan),
      light("shadowDepthOffset", 8.01f),
      light("shadowWidth", 32.1f),
      light("shadowCascadeDistance", 500.1f),
      light("areaWidth", -0.5f),
      light("areaHeight", -0.5f),
      DomainCase{field("Light", "areaTwoSided"), address(kLightNode, kLight, field("Light", "areaTwoSided")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("Light", "areaMode"), address(kLightNode, kLight, field("Light", "areaMode")),
                 wa::EnumValue{3}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("Renderable", "planarReflection"),
                 address(kMeshNode, kRenderable, field("Renderable", "planarReflection")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("Renderable", "emissiveOverride"),
                 address(kMeshNode, kRenderable, field("Renderable", "emissiveOverride")),
                 wa::EnumValue{2}, ac::Error::EnumValueOutOfRange},
      DomainCase{field("Renderable", "emissiveColor"),
                 address(kMeshNode, kRenderable, field("Renderable", "emissiveColor")),
                 std::array<float, 3>{-1.0f, 0.0f, 0.0f}},
      DomainCase{field("Renderable", "meshAsset"), address(kMeshNode, kRenderable, field("Renderable", "meshAsset")),
                 as::AssetGuid{}},
      DomainCase{field("Renderable", "materialAsset"),
                 address(kMeshNode, kRenderable, field("Renderable", "materialAsset")), as::AssetGuid{}},
  };
}

}  // namespace

TEST_CASE("authoring validity: every scene constraint has exactly one case", "[authoring][validity]") {
  std::set<scene::Constraint> registered;
  for (const auto& c : constraintCases()) CHECK(registered.insert(c.id).second);
  std::set<scene::Constraint> inSchema;
  for (const auto& rule : scene::sceneSchema().constraints) inSchema.insert(rule.id);
  CHECK(registered == inSchema);
}

TEST_CASE("authoring validity: each scene constraint refuses its transaction by name, and nothing changes",
          "[authoring][validity]") {
  for (const ConstraintCase& c : constraintCases()) {
    INFO(scene::toString(c.id));
    Fixture f;
    const SubscriptionId all = f.connection->subscribe({});
    CHECK(refusalOf(*f.connection, c.commands()) == c.expected);
    CHECK(f.document() == baseScene());
    CHECK(f.connection->drainEvents(all).value().empty());
  }
}

TEST_CASE("authoring validity: a directional light with a range is LightRangeMatchesKind (M1: was NotRepresentableInSource)",
          "[authoring][validity]") {
  Fixture f;
  CHECK(refusalOf(*f.connection, {setLight(3, "kind", wa::EnumValue{static_cast<std::int64_t>(scene::LightKind::Directional)})}) ==
        ac::Error::LightRangeMatchesKind);
}

TEST_CASE("authoring validity: the limits are inclusive", "[authoring][validity]") {
  Fixture f;
  std::vector<ac::Command> commands{ac::CreateNode{entity(10), 3, {kLight}}};  // the one directional light
  for (std::uint32_t i = 1; i < as::kMaxPointLightsPerScene; ++i) {  // the base has one point light
    const std::uint32_t node = 100 + i;
    commands.push_back(ac::CreateNode{entity(node), 3, {kLight}});
    commands.push_back(setLight(node, "kind", wa::EnumValue{static_cast<std::int64_t>(scene::LightKind::Point)}));
    commands.push_back(setLight(node, "range", 1.0f));
  }
  CHECK_FALSE(refusalOf(*f.connection, commands).has_value());
  CHECK(f.document().nodes.size() == 3 + as::kMaxPointLightsPerScene);
}

TEST_CASE("authoring validity: every field domain has a case", "[authoring][validity]") {
  std::set<std::uint64_t> registered;
  for (const auto& c : domainCases()) CHECK(registered.insert(c.field.value).second);
  std::set<std::uint64_t> inSchema;
  for (const auto& domain : scene::sceneSchema().domains) inSchema.insert(domain.field.value);
  CHECK(registered == inSchema);
}

TEST_CASE("authoring validity: a value outside its field's domain is refused, and nothing changes",
          "[authoring][validity]") {
  for (const DomainCase& c : domainCases()) {
    INFO(as::scene::toString(c.address));
    Fixture f;
    CHECK(refusalOf(*f.connection, {ac::SetProperty{c.address, c.outside}}) == c.expected);
    CHECK(f.document() == baseScene());
  }
}

TEST_CASE("authoring: area lights, emissive cards, and renderable emissive overrides persist in v27 and revert",
          "[authoring][spec0346]") {
  const auto original = baseScene();
  Fixture f(original);
  auto& conn = *f.connection;
  const auto setL = [](std::string_view leaf, ac::PropertyValue v) {
    return ac::SetProperty{address(kLightNode, kLight, field("Light", leaf)), std::move(v)};
  };
  const auto setR = [](std::string_view leaf, ac::PropertyValue v) {
    return ac::SetProperty{address(kMeshNode, kRenderable, field("Renderable", leaf)), std::move(v)};
  };
  REQUIRE_FALSE(refusalOf(conn, {
      setL("kind", wa::EnumValue{static_cast<std::int64_t>(scene::LightKind::Area)}),
      setL("range", 8.0f),
      setL("areaWidth", 2.0f),
      setL("areaHeight", 1.0f),
      setL("areaTwoSided", wa::EnumValue{1}),
      setL("areaMode", wa::EnumValue{static_cast<std::int64_t>(scene::AreaEmissionMode::GiOnly)}),
      setR("emissiveOverride", wa::EnumValue{1}),
      setR("emissiveColor", std::array<float, 3>{4.0f, 1.5f, 0.25f}),
  }));
  REQUIRE(conn.save().isOk());
  CHECK(readText(f.source).starts_with("atlantis_scene_source_version: 27"));

  AuthoringSession reopened(DocumentSource{sceneGuid(), HandAuthored{f.source}});
  auto client = reopened.connect();
  REQUIRE(client->open().isOk());
  REQUIRE(reopened.document());
  const auto& l = *reopened.document()->nodes[kLightNode].light;
  CHECK(l.kind == scene::LightKind::Area);
  CHECK(l.areaWidth == 2.0f);
  CHECK(l.areaHeight == 1.0f);
  CHECK(l.areaTwoSided == scene::AreaTwoSidedSwitch::On);
  CHECK(l.areaMode == scene::AreaEmissionMode::GiOnly);
  const auto& r = *reopened.document()->nodes[kMeshNode].renderable;
  CHECK(r.emissiveOverride == scene::EmissiveOverrideSwitch::On);
  CHECK(r.emissiveColor == std::array<float, 3>{4.0f, 1.5f, 0.25f});

  // Directional shadow options and Point local shadow remain refused on Area lights.
  CHECK(refusalOf(*client, {setL("shadowPcf", wa::EnumValue{1})}) == ac::Error::FieldOutOfDomain);
  CHECK(refusalOf(*client, {setL("castLocalShadow", wa::EnumValue{1})}) == ac::Error::InvalidLocalShadowSelection);

  // Reverting back to Point + default emissive drops back to the original legacy version byte-for-byte.
  REQUIRE_FALSE(refusalOf(*client, {
      setL("kind", wa::EnumValue{static_cast<std::int64_t>(scene::LightKind::Point)}),
      setL("range", 4.0f),
      setL("areaWidth", 0.0f),
      setL("areaHeight", 0.0f),
      setL("areaTwoSided", wa::EnumValue{0}),
      setL("areaMode", wa::EnumValue{0}),
      setR("emissiveOverride", wa::EnumValue{0}),
      setR("emissiveColor", std::array<float, 3>{0.0f, 0.0f, 0.0f}),
  }));
  REQUIRE(client->save().isOk());
  CHECK(readText(f.source) == textOf(original));
}
