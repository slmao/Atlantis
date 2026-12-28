#include <atlantis/asset_system/scene_semantic_schema.h>

#include <catch2/catch_test_macros.hpp>

#include <array>
#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <limits>
#include <map>
#include <optional>
#include <random>
#include <set>
#include <sstream>
#include <string>
#include <string_view>
#include <vector>

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_system_schema.h>
#include <atlantis/asset_system/authoring_scene_mapping.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/scene_source.h>
#include <atlantis/asset_system/scene_types.h>

// Plan 0049 M5 / P9 (Spec 0049 R4, R5, R8; rulings J1-J4): the unchanged
// scene source and artifact codecs held to sceneSchema(). The registries
// below are driven by the schema: a schema field, domain or constraint
// without a case fails the completeness tests.

namespace {

namespace fs = std::filesystem;
namespace as = atlantis::asset_system;
namespace scene = atlantis::asset_system::scene;
using atlantis::schema::FieldId;

// ---------------------------------------------------------------- helpers

[[nodiscard]] as::EntityGuid entity(std::uint8_t n) {
  as::GuidBytes bytes{};
  bytes[0] = std::byte{0xe0};
  bytes[15] = std::byte{n};
  return as::entityGuidFromBytes(bytes).value();
}

[[nodiscard]] as::AssetGuid asset(std::uint8_t n) {
  as::GuidBytes bytes{};
  bytes[0] = std::byte{0xa0};
  bytes[15] = std::byte{n};
  return as::assetGuidFromBytes(bytes).value();
}

const std::string gProcessTag = std::to_string(std::random_device{}());
std::atomic<int> gScratchCounter{0};

struct TempDir {
  fs::path path = fs::temp_directory_path() / "atlantis_scene_conformance_tests" /
                  (gProcessTag + "_" + std::to_string(gScratchCounter.fetch_add(1)));
  TempDir() { fs::create_directories(path); }
  ~TempDir() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
  TempDir(const TempDir&) = delete;
  TempDir& operator=(const TempDir&) = delete;
};

[[nodiscard]] std::string readText(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  std::ostringstream text;
  text << in.rdbuf();
  return text.str();
}

[[nodiscard]] std::vector<std::byte> readBytes(const fs::path& path) {
  const std::string text = readText(path);
  std::vector<std::byte> bytes(text.size());
  for (std::size_t i = 0; i < text.size(); ++i) bytes[i] = static_cast<std::byte>(text[i]);
  return bytes;
}

// The source-side outcome of a scene text: a parse error, a cook error, or a
// cooked artifact.
struct Cooked {
  std::optional<as::SceneSourceParseError> parseError;
  std::optional<as::SceneCookError> cookError;
  std::vector<std::byte> artifact;
};

[[nodiscard]] Cooked cook(const std::string& text) {
  Cooked out;
  const auto parsed = as::parseSceneSource(text);
  if (parsed.isErr()) {
    out.parseError = parsed.error();
    return out;
  }
  TempDir dir;
  const fs::path source = dir.path / "scene.scene.txt";
  {
    std::ofstream file(source, std::ios::binary);
    file << text;
  }
  const fs::path artifact = dir.path / "scene.ascene";
  const fs::path metadata = dir.path / "scene.ascene.meta.txt";
  const auto result = as::cookScene(source.string(), asset(0xff), artifact.string(), metadata.string());
  if (result.isErr()) {
    out.cookError = result.error();
    return out;
  }
  out.artifact = readBytes(artifact);
  return out;
}

[[nodiscard]] std::string textOf(const scene::AuthoringScene& s) {
  const auto parsed = scene::toParsedSceneSource(s);
  REQUIRE(parsed.isOk());
  return as::serializeSceneSource(parsed.value());
}

[[nodiscard]] scene::AuthoringScene authoringOf(const std::string& text) {
  const auto parsed = as::parseSceneSource(text);
  REQUIRE(parsed.isOk());
  const auto authored = scene::toAuthoringScene(parsed.value());
  REQUIRE(authored.isOk());
  return authored.value();
}

// ------------------------------------------- the expected artifact projection
//
// Spec 0049 R5: semantic -> artifact is a declared projection -- asset GUIDs
// become assetKey()s, node references become indices, node order is kept,
// and semantic2's authoring names are deliberately absent (Spec 0069).
// Implemented here independently of the library's own mapping.

[[nodiscard]] as::DecodedSceneArtifact project(const scene::AuthoringScene& s) {
  std::map<as::EntityGuid, std::size_t> indexOf;
  for (std::size_t i = 0; i < s.nodes.size(); ++i) indexOf.emplace(s.nodes[i].guid, i);

  as::DecodedSceneArtifact out;
  for (const scene::AuthoringNode& n : s.nodes) {
    as::ValidatedSceneNode v;
    const auto& t = n.transform;
    v.transform = {t.localPosition[0], t.localPosition[1], t.localPosition[2],
                   t.localEulerAnglesRadians[0], t.localEulerAnglesRadians[1], t.localEulerAnglesRadians[2],
                   t.localScale[0], t.localScale[1], t.localScale[2]};
    if (n.camera.has_value()) {
      const auto& c = *n.camera;
      as::DecodedCamera d;
      d.fovYRadians = c.fovYRadians;
      d.nearZ = c.nearZ;
      d.farZ = c.farZ;
      d.exposureCompensationEv = c.exposureCompensationEv;
      d.ambientOcclusion = c.ambientOcclusion == scene::AmbientOcclusionSwitch::On;
      d.temporalAntialiasing = c.temporalAntialiasing == scene::TemporalAntialiasingSwitch::On;
      d.screenSpaceDiffuseGi = c.screenSpaceDiffuseGi == scene::ScreenSpaceDiffuseGiSwitch::On;
      d.lookLutAsset = c.lookLutAsset;
      d.lookLutStrength = c.lookLutStrength;
      d.depthOfField = {c.depthOfField.mode == scene::DepthOfFieldSwitch::On,
                        c.depthOfField.focusDistance, c.depthOfField.farTransition, c.depthOfField.farBlurRadius};
      d.lens = {c.lens.vignetteIntensity, c.lens.vignetteSmoothness, c.lens.vignetteRoundness,
                c.lens.vignetteRounded == scene::VignetteRoundedSwitch::On,
                c.lens.chromaticAberrationIntensity};
      d.ambientOcclusionParams = {c.ambientOcclusionParams.intensity, c.ambientOcclusionParams.radius,
                                  c.ambientOcclusionParams.maxRadiusPixels};
      d.fog = {c.fog.color[0], c.fog.color[1], c.fog.color[2], c.fog.density, c.fog.height, c.fog.heightFalloff,
               c.fog.maxOpacity};
      d.bloom = {c.bloom.strength, c.bloom.threshold};
      d.shadowGrade = {c.shadowGrade.mode == scene::ShadowGradeSwitch::On,
                       c.shadowGrade.strength, c.shadowGrade.lower, c.shadowGrade.upper};
      v.camera = d;
    }
    if (n.renderable.has_value()) {
      v.renderable = as::DecodedRenderable{
          as::assetKey(n.renderable->meshAsset),
          n.renderable->materialAsset.has_value() ? std::optional<as::AssetId>(as::assetKey(*n.renderable->materialAsset))
                                                  : std::nullopt,
          as::DecodedRenderableEmissive{n.renderable->emissiveOverride == scene::EmissiveOverrideSwitch::On,
                                        n.renderable->emissiveColor[0], n.renderable->emissiveColor[1],
                                        n.renderable->emissiveColor[2]}};
    }
    if (n.renderable && n.renderable->planarReflection == scene::PlanarReflectionSwitch::On) {
      v.planarReflection = true;
      out.planarReflectionIndex = out.nodes.size();
    }
    if (n.light.has_value()) {
      const auto& l = *n.light;
      const as::DecodedLightKind kind = l.kind == scene::LightKind::Point ? as::DecodedLightKind::Point
                                        : l.kind == scene::LightKind::Area ? as::DecodedLightKind::Area
                                                                           : as::DecodedLightKind::Directional;
      v.light = as::DecodedLight{kind, l.color[0], l.color[1], l.color[2], l.intensity, l.range,
                                 l.castLocalShadow == scene::LocalShadowSwitch::On, l.shadowDepthOffset, l.shadowWidth,
                                 l.shadowPcf == scene::ShadowPcfSwitch::On, l.shadowCascadeDistance, l.areaWidth,
                                 l.areaHeight, l.areaTwoSided == scene::AreaTwoSidedSwitch::On,
                                 static_cast<as::DecodedAreaEmissionMode>(l.areaMode)};
      if (v.light->castLocalShadow) out.localShadowLightIndex = out.nodes.size();
    }
    out.nodes.push_back(v);
    out.parents.push_back(n.parent.has_value() ? std::optional<std::size_t>(indexOf.at(*n.parent)) : std::nullopt);
    out.entityGuids.push_back(n.guid);
  }
  if (s.activeCamera.has_value()) out.activeCameraIndex = indexOf.at(*s.activeCamera);
  return out;
}

[[nodiscard]] bool same(float a, float b) { return std::bit_cast<std::uint32_t>(a) == std::bit_cast<std::uint32_t>(b); }

[[nodiscard]] bool same(const as::DecodedTransform& a, const as::DecodedTransform& b) {
  return same(a.positionX, b.positionX) && same(a.positionY, b.positionY) && same(a.positionZ, b.positionZ) &&
         same(a.eulerXRadians, b.eulerXRadians) && same(a.eulerYRadians, b.eulerYRadians) &&
         same(a.eulerZRadians, b.eulerZRadians) && same(a.scaleX, b.scaleX) && same(a.scaleY, b.scaleY) &&
         same(a.scaleZ, b.scaleZ);
}

[[nodiscard]] bool same(const as::DecodedCamera& a, const as::DecodedCamera& b) {
  return same(a.fovYRadians, b.fovYRadians) && same(a.nearZ, b.nearZ) && same(a.farZ, b.farZ) &&
         same(a.exposureCompensationEv, b.exposureCompensationEv) && same(a.fog.colorR, b.fog.colorR) &&
         same(a.fog.colorG, b.fog.colorG) && same(a.fog.colorB, b.fog.colorB) && same(a.fog.density, b.fog.density) &&
         same(a.fog.height, b.fog.height) && same(a.fog.heightFalloff, b.fog.heightFalloff) &&
         same(a.fog.maxOpacity, b.fog.maxOpacity) && same(a.bloom.strength, b.bloom.strength) &&
         same(a.bloom.threshold, b.bloom.threshold) &&
         a.ambientOcclusion == b.ambientOcclusion && a.temporalAntialiasing == b.temporalAntialiasing &&
         a.screenSpaceDiffuseGi == b.screenSpaceDiffuseGi &&
         a.lookLutAsset == b.lookLutAsset && same(a.lookLutStrength, b.lookLutStrength) &&
         a.depthOfField.enabled == b.depthOfField.enabled &&
         same(a.depthOfField.focusDistance, b.depthOfField.focusDistance) &&
         same(a.depthOfField.farTransition, b.depthOfField.farTransition) &&
         same(a.depthOfField.farBlurRadius, b.depthOfField.farBlurRadius) &&
         same(a.lens.vignetteIntensity, b.lens.vignetteIntensity) &&
         same(a.lens.vignetteSmoothness, b.lens.vignetteSmoothness) &&
         same(a.lens.vignetteRoundness, b.lens.vignetteRoundness) &&
         a.lens.vignetteRounded == b.lens.vignetteRounded &&
         same(a.lens.chromaticAberrationIntensity, b.lens.chromaticAberrationIntensity) &&
         same(a.ambientOcclusionParams.intensity, b.ambientOcclusionParams.intensity) &&
         same(a.ambientOcclusionParams.radius, b.ambientOcclusionParams.radius) &&
         same(a.ambientOcclusionParams.maxRadiusPixels, b.ambientOcclusionParams.maxRadiusPixels) &&
         a.shadowGrade.enabled == b.shadowGrade.enabled && same(a.shadowGrade.strength, b.shadowGrade.strength) &&
         same(a.shadowGrade.lower, b.shadowGrade.lower) && same(a.shadowGrade.upper, b.shadowGrade.upper);
}

[[nodiscard]] bool same(const as::DecodedRenderable& a, const as::DecodedRenderable& b) {
  return a.meshAsset == b.meshAsset && a.materialAsset == b.materialAsset &&
         a.emissiveOverride.enabled == b.emissiveOverride.enabled &&
         same(a.emissiveOverride.colorR, b.emissiveOverride.colorR) &&
         same(a.emissiveOverride.colorG, b.emissiveOverride.colorG) &&
         same(a.emissiveOverride.colorB, b.emissiveOverride.colorB);
}

[[nodiscard]] bool same(const as::DecodedLight& a, const as::DecodedLight& b) {
  return a.kind == b.kind && same(a.colorR, b.colorR) && same(a.colorG, b.colorG) && same(a.colorB, b.colorB) &&
         same(a.intensity, b.intensity) && same(a.range, b.range) && a.castLocalShadow == b.castLocalShadow &&
         same(a.shadowDepthOffset, b.shadowDepthOffset) && same(a.shadowWidth, b.shadowWidth) &&
         a.shadowPcf == b.shadowPcf && same(a.shadowCascadeDistance, b.shadowCascadeDistance) &&
         same(a.areaWidth, b.areaWidth) && same(a.areaHeight, b.areaHeight) && a.areaTwoSided == b.areaTwoSided &&
         a.areaMode == b.areaMode;
}

template <typename T>
[[nodiscard]] bool same(const std::optional<T>& a, const std::optional<T>& b) {
  return a.has_value() == b.has_value() && (!a.has_value() || same(*a, *b));
}

[[nodiscard]] bool same(const as::DecodedSceneArtifact& a, const as::DecodedSceneArtifact& b) {
  if (a.nodes.size() != b.nodes.size()) return false;
  for (std::size_t i = 0; i < a.nodes.size(); ++i) {
    if (!same(a.nodes[i].transform, b.nodes[i].transform) || !same(a.nodes[i].camera, b.nodes[i].camera) ||
        !same(a.nodes[i].renderable, b.nodes[i].renderable) || !same(a.nodes[i].light, b.nodes[i].light) ||
        a.nodes[i].planarReflection != b.nodes[i].planarReflection) {
      return false;
    }
  }
  return a.parents == b.parents && a.activeCameraIndex == b.activeCameraIndex && a.entityGuids == b.entityGuids &&
         a.localShadowLightIndex == b.localShadowLightIndex && a.planarReflectionIndex == b.planarReflectionIndex;
}

// ------------------------------------------------------- artifact patching

// Record layout per scene_artifact.h (kSceneArtifactSchemaVersion 7).
constexpr std::size_t kHeaderNodeCount = 8;
constexpr std::size_t kHeaderActiveCameraIndex = 16;
constexpr std::size_t kHasCamera = 36;
constexpr std::size_t kHasLight = 116;
constexpr std::size_t kLightKind = 120;
constexpr std::size_t kLightColor = 124;
constexpr std::size_t kLightIntensity = 136;
constexpr std::size_t kLightRange = 140;
constexpr std::size_t kHasParent = 144;
constexpr std::size_t kParentIndex = 148;
constexpr std::size_t kEntityGuid = 152;

[[nodiscard]] std::size_t recordOffset(std::size_t node, std::size_t field) {
  return as::kSceneArtifactHeaderSizeBytes + node * as::kSceneArtifactNodeRecordSizeBytes + field;
}

void putU32(std::vector<std::byte>& bytes, std::size_t at, std::uint32_t v) {
  for (std::size_t i = 0; i < 4; ++i) bytes[at + i] = static_cast<std::byte>((v >> (8 * i)) & 0xffu);
}
void putU64(std::vector<std::byte>& bytes, std::size_t at, std::uint64_t v) {
  for (std::size_t i = 0; i < 8; ++i) bytes[at + i] = static_cast<std::byte>((v >> (8 * i)) & 0xffu);
}
void putF32(std::vector<std::byte>& bytes, std::size_t at, float v) { putU32(bytes, at, std::bit_cast<std::uint32_t>(v)); }

// --------------------------------------------------------------- the base

// Node 0: the active camera, fog and bloom on (so the serializer emits every
// fog/bloom field -- ruling J3's exactly-representable domain). Node 1: a
// renderable with a material, parented to node 0. Node 2: a point light.
// Every value is exact in six decimals.
constexpr std::size_t kCameraNode = 0;
constexpr std::size_t kMeshNode = 1;
constexpr std::size_t kLightNode = 2;

[[nodiscard]] scene::AuthoringScene baseScene() {
  scene::AuthoringScene s;
  scene::AuthoringNode camera;
  camera.guid = entity(1);
  camera.transform.localPosition = {0.0f, 1.0f, 5.0f};
  scene::Camera c;
  c.fovYRadians = 1.0f;
  c.nearZ = 0.5f;
  c.farZ = 64.0f;
  c.exposureCompensationEv = 1.5f;
  c.fog = {{0.5f, 0.25f, 0.75f}, 0.125f, 2.0f, 0.25f, 0.75f};
  c.bloom = {0.5f, 1.5f};
  camera.camera = c;

  scene::AuthoringNode mesh;
  mesh.guid = entity(2);
  mesh.parent = entity(1);
  mesh.transform.localPosition = {1.0f, 0.0f, 0.0f};
  mesh.renderable = scene::Renderable{asset(1), asset(2)};

  scene::AuthoringNode light;
  light.guid = entity(3);
  light.light = scene::Light{scene::LightKind::Point, {0.5f, 0.25f, 1.0f}, 2.0f, 4.0f};

  s.nodes = {camera, mesh, light};
  s.activeCamera = entity(1);
  return s;
}

void replaceOnce(std::string& text, std::string_view from, std::string_view to) {
  const auto at = text.find(from);
  REQUIRE(at != std::string::npos);
  text.replace(at, from.size(), to);
}

// The source-side expectation: rejected by the parser or by the cooker.
struct SourceExpectation {
  std::optional<as::SceneSourceParseError> parse;
  std::optional<as::SceneCookError> cook;
};

[[nodiscard]] SourceExpectation parseFails(as::SceneSourceParseError e) { return {e, std::nullopt}; }
[[nodiscard]] SourceExpectation cookFails(as::SceneCookError e) { return {std::nullopt, e}; }

void expectRejected(const std::string& text, const SourceExpectation& expected) {
  const Cooked result = cook(text);
  if (expected.parse.has_value()) {
    REQUIRE(result.parseError.has_value());
    CHECK(*result.parseError == *expected.parse);
  } else {
    REQUIRE_FALSE(result.parseError.has_value());
    REQUIRE(result.cookError.has_value());
    CHECK(*result.cookError == *expected.cook);
  }
}

// --------------------------------------------------------- field registry
//
// One case per non-struct field of the semantic component types: where it
// lives in the base scene and in the artifact record, how to set a float
// component, a valid perturbation, and today's source-side rejection of a
// domain violation (R4 trace).

using FloatSetter = void (*)(scene::AuthoringScene&, std::size_t component, float value);
using Perturbation = void (*)(scene::AuthoringScene&);

struct FieldCase {
  std::string_view owner;
  std::string_view field;
  std::size_t node;
  std::size_t artifactOffset;
  std::size_t components;  // floats: 1 or 3; 0 = not a float field
  FloatSetter set;
  Perturbation perturb;
  SourceExpectation violation;  // for float domains
};

[[nodiscard]] std::vector<FieldCase> fieldCases() {
  using as::SceneCookError;
  using as::SceneSourceParseError;
  const auto nonFinite = cookFails(SceneCookError::NonFiniteValue);
  const auto lightGroup = parseFails(SceneSourceParseError::InvalidComponentGroup);
  constexpr std::string_view kT = "asset_system::scene::Transform";
  constexpr std::string_view kC = "asset_system::scene::Camera";
  constexpr std::string_view kF = "asset_system::scene::CameraFog";
  constexpr std::string_view kB = "asset_system::scene::CameraBloom";
  constexpr std::string_view kD = "asset_system::scene::CameraDepthOfField";
  constexpr std::string_view kLn = "asset_system::scene::CameraLens";
  constexpr std::string_view kAo = "asset_system::scene::CameraAmbientOcclusion";
  constexpr std::string_view kG = "asset_system::scene::CameraShadowGrade";
  constexpr std::string_view kL = "asset_system::scene::Light";
  constexpr std::string_view kR = "asset_system::scene::Renderable";
  return {
      FieldCase{kT, "localPosition", kMeshNode, 0, 3,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kMeshNode].transform.localPosition[c] = v; },
          [](scene::AuthoringScene& s) { s.nodes[kMeshNode].transform.localPosition = {1.5f, -2.0f, 0.25f}; }, nonFinite},
      FieldCase{kT, "localEulerAnglesRadians", kMeshNode, 12, 3,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kMeshNode].transform.localEulerAnglesRadians[c] = v; },
          [](scene::AuthoringScene& s) { s.nodes[kMeshNode].transform.localEulerAnglesRadians = {0.5f, -0.25f, 0.125f}; }, nonFinite},
      FieldCase{kT, "localScale", kMeshNode, 24, 3,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kMeshNode].transform.localScale[c] = v; },
          [](scene::AuthoringScene& s) { s.nodes[kMeshNode].transform.localScale = {2.0f, 0.5f, 3.0f}; }, nonFinite},
      FieldCase{kC, "fovYRadians", kCameraNode, 40, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->fovYRadians = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->fovYRadians = 0.75f; }, nonFinite},
      FieldCase{kC, "nearZ", kCameraNode, 44, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->nearZ = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->nearZ = 0.25f; }, nonFinite},
      FieldCase{kC, "farZ", kCameraNode, 48, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->farZ = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->farZ = 128.0f; }, nonFinite},
      FieldCase{kC, "temporalAntialiasing", kCameraNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->temporalAntialiasing = scene::TemporalAntialiasingSwitch::On; }, {}},
      FieldCase{kC, "screenSpaceDiffuseGi", kCameraNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->screenSpaceDiffuseGi = scene::ScreenSpaceDiffuseGiSwitch::On; }, {}},
      FieldCase{kC, "ambientOcclusion", kCameraNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->ambientOcclusion = scene::AmbientOcclusionSwitch::On; }, {}},
      FieldCase{kC, "exposureCompensationEv", kCameraNode, 52, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->exposureCompensationEv = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->exposureCompensationEv = -3.5f; }, nonFinite},
      FieldCase{kF, "color", kCameraNode, 56, 3,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->fog.color[c] = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->fog.color = {0.125f, 2.0f, 8.0f}; }, nonFinite},
      FieldCase{kF, "density", kCameraNode, 68, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->fog.density = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->fog.density = 0.25f; }, nonFinite},
      FieldCase{kF, "height", kCameraNode, 72, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->fog.height = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->fog.height = -4.0f; }, nonFinite},
      FieldCase{kF, "heightFalloff", kCameraNode, 76, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->fog.heightFalloff = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->fog.heightFalloff = 0.5f; }, nonFinite},
      FieldCase{kF, "maxOpacity", kCameraNode, 80, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->fog.maxOpacity = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->fog.maxOpacity = 0.5f; }, nonFinite},
      FieldCase{kB, "strength", kCameraNode, 84, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->bloom.strength = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->bloom.strength = 0.25f; }, nonFinite},
      FieldCase{kB, "threshold", kCameraNode, 88, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kCameraNode].camera->bloom.threshold = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->bloom.threshold = 3.0f; }, nonFinite},
      FieldCase{kC, "lookLutAsset", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->lookLutAsset = asset(6); }, {}},
      FieldCase{kC, "lookLutStrength", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 16, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->lookLutStrength = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->lookLutStrength = 0.625f; }, lightGroup},
      FieldCase{kD, "mode", kCameraNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->depthOfField.mode = scene::DepthOfFieldSwitch::On; }, {}},
      FieldCase{kD, "focusDistance", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 1, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->depthOfField.focusDistance = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->depthOfField.focusDistance = 7.0f; }, lightGroup},
      FieldCase{kD, "farTransition", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 5, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->depthOfField.farTransition = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->depthOfField.farTransition = 0.25f; }, lightGroup},
      FieldCase{kD, "farBlurRadius", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 9, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->depthOfField.farBlurRadius = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->depthOfField.farBlurRadius = 1.5f; }, lightGroup},
      FieldCase{kLn, "vignetteIntensity", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 1, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->lens.vignetteIntensity = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->lens.vignetteIntensity = 0.25f; }, lightGroup},
      FieldCase{kLn, "vignetteSmoothness", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 5, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->lens.vignetteSmoothness = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->lens.vignetteSmoothness = 0.5f; }, lightGroup},
      FieldCase{kLn, "vignetteRoundness", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 9, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->lens.vignetteRoundness = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->lens.vignetteRoundness = 0.5f; }, lightGroup},
      FieldCase{kLn, "vignetteRounded", kCameraNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->lens.vignetteRounded = scene::VignetteRoundedSwitch::On; }, {}},
      FieldCase{kLn, "chromaticAberrationIntensity", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->lens.chromaticAberrationIntensity = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->lens.chromaticAberrationIntensity = 0.125f; }, lightGroup},
      FieldCase{kAo, "intensity", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->ambientOcclusionParams.intensity = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->ambientOcclusionParams.intensity = 1.63f; }, lightGroup},
      FieldCase{kAo, "radius", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 4, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->ambientOcclusionParams.radius = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->ambientOcclusionParams.radius = 4.0f; }, lightGroup},
      FieldCase{kAo, "maxRadiusPixels", kCameraNode, as::kSceneArtifactNodeRecordSizeBytes + 8, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->ambientOcclusionParams.maxRadiusPixels = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->ambientOcclusionParams.maxRadiusPixels = 96.0f; }, lightGroup},
      FieldCase{kG, "mode", kCameraNode, 168, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->shadowGrade.mode = scene::ShadowGradeSwitch::On; }, {}},
      FieldCase{kG, "strength", kCameraNode, 172, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->shadowGrade.strength = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->shadowGrade.strength = 0.82f; }, nonFinite},
      FieldCase{kG, "lower", kCameraNode, 176, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->shadowGrade.lower = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->shadowGrade.lower = 0.04f; }, nonFinite},
      FieldCase{kG, "upper", kCameraNode, 180, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kCameraNode].camera->shadowGrade.upper = v; },
          [](scene::AuthoringScene& s) { s.nodes[kCameraNode].camera->shadowGrade.upper = 0.12f; }, nonFinite},
      FieldCase{kL, "color", kLightNode, kLightColor, 3,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kLightNode].light->color[c] = v; },
          [](scene::AuthoringScene& s) { s.nodes[kLightNode].light->color = {1.0f, 0.5f, 0.125f}; }, lightGroup},
      FieldCase{kL, "intensity", kLightNode, kLightIntensity, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kLightNode].light->intensity = v; },
          [](scene::AuthoringScene& s) { s.nodes[kLightNode].light->intensity = 6.0f; }, lightGroup},
      FieldCase{kL, "range", kLightNode, kLightRange, 1,
          [](scene::AuthoringScene& s, [[maybe_unused]] std::size_t c, float v) { s.nodes[kLightNode].light->range = v; },
          [](scene::AuthoringScene& s) { s.nodes[kLightNode].light->range = 8.0f; }, lightGroup},
      FieldCase{kL, "shadowDepthOffset", kLightNode, as::kSceneArtifactNodeRecordSizeBytes, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kLightNode].light->shadowDepthOffset = v; },
          [](scene::AuthoringScene& s) {
            auto& light = *s.nodes[kLightNode].light;
            light.kind = scene::LightKind::Directional;
            light.range = 0.0f;
            light.shadowDepthOffset = 1.5f;
          }, lightGroup},
      FieldCase{kL, "shadowWidth", kLightNode, as::kSceneArtifactNodeRecordSizeBytes + 4, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kLightNode].light->shadowWidth = v; },
          [](scene::AuthoringScene& s) {
            auto& light = *s.nodes[kLightNode].light;
            light.kind = scene::LightKind::Directional;
            light.range = 0.0f;
            light.shadowWidth = 32.0f;
          }, lightGroup},
      FieldCase{kL, "shadowCascadeDistance", kLightNode, as::kSceneArtifactNodeRecordSizeBytes, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kLightNode].light->shadowCascadeDistance = v; },
          [](scene::AuthoringScene& s) {
            auto& light = *s.nodes[kLightNode].light;
            light.kind = scene::LightKind::Directional;
            light.range = 0.0f;
            light.shadowCascadeDistance = 150.0f;
          }, lightGroup},
      // Non-float fields: their domain cases are written out below.
      FieldCase{kL, "kind", kLightNode, kLightKind, 0, nullptr,
          [](scene::AuthoringScene& s) {
            s.nodes[kLightNode].light->kind = scene::LightKind::Directional;
            s.nodes[kLightNode].light->range = 0.0f;
          },
          {}},
      FieldCase{kL, "shadowPcf", kLightNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) {
            auto& light = *s.nodes[kLightNode].light;
            light.kind = scene::LightKind::Directional;
            light.range = 0.0f;
            light.shadowPcf = scene::ShadowPcfSwitch::On;
          }, {}},
      FieldCase{kL, "castLocalShadow", kLightNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kLightNode].light->castLocalShadow = scene::LocalShadowSwitch::On; }, {}},
      FieldCase{kL, "areaWidth", kLightNode, as::kSceneArtifactNodeRecordSizeBytes, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kLightNode].light->areaWidth = v; },
          [](scene::AuthoringScene& s) {
            auto& light = *s.nodes[kLightNode].light;
            light.kind = scene::LightKind::Area;
            light.areaWidth = 2.0f;
            light.areaHeight = 1.0f;
          }, lightGroup},
      FieldCase{kL, "areaHeight", kLightNode, as::kSceneArtifactNodeRecordSizeBytes + 4, 1,
          [](scene::AuthoringScene& s, std::size_t, float v) { s.nodes[kLightNode].light->areaHeight = v; },
          [](scene::AuthoringScene& s) {
            auto& light = *s.nodes[kLightNode].light;
            light.kind = scene::LightKind::Area;
            light.areaWidth = 2.0f;
            light.areaHeight = 1.5f;
          }, lightGroup},
      FieldCase{kL, "areaTwoSided", kLightNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) {
            auto& light = *s.nodes[kLightNode].light;
            light.kind = scene::LightKind::Area;
            light.areaWidth = 2.0f;
            light.areaHeight = 1.0f;
            light.areaTwoSided = scene::AreaTwoSidedSwitch::On;
          }, {}},
      FieldCase{kL, "areaMode", kLightNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) {
            auto& light = *s.nodes[kLightNode].light;
            light.kind = scene::LightKind::Area;
            light.areaWidth = 2.0f;
            light.areaHeight = 1.0f;
            light.areaMode = scene::AreaEmissionMode::GiOnly;
          }, {}},
      FieldCase{kR, "meshAsset", kMeshNode, 96, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kMeshNode].renderable->meshAsset = asset(4); }, {}},
      FieldCase{kR, "planarReflection", kMeshNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) {
            s.nodes[kMeshNode].renderable->planarReflection = scene::PlanarReflectionSwitch::On;
          }, {}},
      FieldCase{kR, "emissiveOverride", kMeshNode, 0, 0, nullptr,
          [](scene::AuthoringScene& s) {
            s.nodes[kMeshNode].renderable->emissiveOverride = scene::EmissiveOverrideSwitch::On;
            s.nodes[kMeshNode].renderable->emissiveColor = {2.0f, 1.0f, 0.5f};
          }, {}},
      FieldCase{kR, "emissiveColor", kMeshNode, as::kSceneArtifactNodeRecordSizeBytes + 4, 3,
          [](scene::AuthoringScene& s, std::size_t c, float v) {
            s.nodes[kMeshNode].renderable->emissiveColor[c] = v;
          },
          [](scene::AuthoringScene& s) {
            s.nodes[kMeshNode].renderable->emissiveOverride = scene::EmissiveOverrideSwitch::On;
            s.nodes[kMeshNode].renderable->emissiveColor = {4.0f, 0.5f, 8.0f};
          }, lightGroup},
      FieldCase{kR, "materialAsset", kMeshNode, 108, 0, nullptr,
          [](scene::AuthoringScene& s) { s.nodes[kMeshNode].renderable->materialAsset = asset(5); }, {}},
  };
}

// The FieldIds of every non-struct field the scene schema's components reach.
[[nodiscard]] std::set<FieldId> semanticLeafFields() {
  std::set<FieldId> out;
  std::vector<atlantis::schema::TypeId> pending;
  for (const auto& rule : scene::sceneSchema().components) pending.push_back(rule.component);
  std::set<atlantis::schema::TypeId> seen;
  while (!pending.empty()) {
    const auto id = pending.back();
    pending.pop_back();
    if (!seen.insert(id).second) continue;
    for (const auto& type : as::assetSystemSchema()) {
      if (type.id != id) continue;
      for (const auto& field : type.fields) {
        if (field.kind == atlantis::schema::TypeKind::Struct) {
          pending.push_back(field.type);
        } else {
          out.insert(field.id);
        }
      }
    }
  }
  return out;
}

[[nodiscard]] FieldId idOf(const FieldCase& c) { return atlantis::schema::fieldId(c.owner, c.field); }

[[nodiscard]] const FieldCase& caseFor(const std::vector<FieldCase>& cases, FieldId id) {
  for (const auto& c : cases) {
    if (idOf(c) == id) return c;
  }
  FAIL("no field case");
  return cases.front();
}

// ---------------------------------------------------------- corpus

[[nodiscard]] fs::path assetsDir() { return fs::path{ATLANTIS_ASSETS_DIR}; }

struct CorpusScene {
  fs::path source;
  fs::path artifact;
};

// Every committed scene with a cooked artifact (Plan 0049 P10). The Bistro
// overlay is not an asset, so it has no artifact; its mapping round trip is
// in authoring_scene_mapping_tests.cpp.
[[nodiscard]] std::vector<CorpusScene> cookedCorpus() {
  std::vector<CorpusScene> out;
  for (const auto& entry : fs::directory_iterator(assetsDir() / "scenes")) {
    const std::string name = entry.path().filename().string();
    if (!name.ends_with(".scene.txt")) continue;
    const std::string stem = name.substr(0, name.size() - std::string_view{".scene.txt"}.size());
    out.push_back({entry.path(), fs::path{ATLANTIS_COOKED_SCENES_DIR} / (stem + ".ascene")});
  }
  out.push_back({assetsDir() / "_test_fixtures" / "cmake_scene_declaration_test.scene.txt",
                 fs::path{ATLANTIS_CMAKE_DECLARATION_TEST_SCENE_ARTIFACT_PATH}});
  return out;
}

}  // namespace

// ============================================================ declarations

static_assert(as::kSceneSourceSemanticVersion == scene::kSemanticVersion,
              "the scene source serializer must declare the current scene semantic version (Spec 0049 R5/R6)");
static_assert(as::kSceneArtifactSemanticVersion == scene::kSemanticVersion,
              "the scene artifact serializer must declare the current scene semantic version (Spec 0049 R5/R6)");

// ============================================================ R5: projection

TEST_CASE("conformance: named semantics remain lossless in source and name-blind in the runtime projection",
          "[asset_system][scene][conformance][node_name]") {
  const auto unnamed = baseScene();
  auto named = unnamed;
  named.nodes[0].name = "  \xe4\xb8\xad \"label\" \\ ";
  REQUIRE_FALSE(named == unnamed);
  CHECK(authoringOf(textOf(named)) == named);
  CHECK(same(project(named), project(unnamed)));
  const auto namedBytes = cook(textOf(named));
  const auto unnamedBytes = cook(textOf(unnamed));
  REQUIRE_FALSE(namedBytes.artifact.empty());
  CHECK(namedBytes.artifact == unnamedBytes.artifact);
  const auto decoded = as::decodeSceneArtifact(namedBytes.artifact);
  REQUIRE(decoded.isOk());
  CHECK(same(decoded.value(), project(named)));
  CHECK(same(decoded.value(), project(unnamed)));
}

TEST_CASE("conformance: every cooked corpus scene equals the projection of its semantic model",
          "[asset_system][scene][conformance]") {
  const auto corpus = cookedCorpus();
  REQUIRE(corpus.size() == 27);  // 26 scenes and the CMake-declaration fixture
  for (const auto& entry : corpus) {
    INFO(entry.source.string());
    REQUIRE(fs::exists(entry.artifact));
    const auto decoded = as::decodeSceneArtifact(readBytes(entry.artifact));
    REQUIRE(decoded.isOk());
    CHECK(same(decoded.value(), project(authoringOf(readText(entry.source)))));
  }
}

#if defined(ATLANTIS_BISTRO_SCENE_IMPORT_DIR)
TEST_CASE("conformance: the imported Bistro scene equals the projection of its semantic model",
          "[asset_system][scene][conformance][content]") {
  const fs::path source = fs::path{ATLANTIS_BISTRO_SCENE_IMPORT_DIR} / "bistro" / "bistro.scene.txt";
  const fs::path artifact{ATLANTIS_BISTRO_SCENE_ARTIFACT_PATH};
  if (!fs::exists(source) || !fs::exists(artifact)) SKIP("Bistro content not imported");
  const auto decoded = as::decodeSceneArtifact(readBytes(artifact));
  REQUIRE(decoded.isOk());
  CHECK(same(decoded.value(), project(authoringOf(readText(source)))));
}
#endif

// ======================================================= R8: field coverage

TEST_CASE("conformance: the field registry covers exactly the schema's semantic fields",
          "[asset_system][scene][conformance]") {
  std::set<FieldId> registered;
  for (const auto& c : fieldCases()) CHECK(registered.insert(idOf(c)).second);
  CHECK(registered == semanticLeafFields());
}

TEST_CASE("conformance: every semantic field survives the source and artifact round trips",
          "[asset_system][scene][conformance]") {
  const scene::AuthoringScene base = baseScene();
  for (const FieldCase& c : fieldCases()) {
    INFO(c.owner << "." << c.field);
    scene::AuthoringScene perturbed = base;
    c.perturb(perturbed);
    REQUIRE_FALSE(perturbed == base);

    // Exact at the mapping layer (ruling J3).
    const auto parsed = scene::toParsedSceneSource(perturbed);
    REQUIRE(parsed.isOk());
    const auto mapped = scene::toAuthoringScene(parsed.value());
    REQUIRE(mapped.isOk());
    CHECK(mapped.value() == perturbed);

    // Text round trip, within the serializer's exactly-representable values.
    const std::string text = as::serializeSceneSource(parsed.value());
    CHECK(authoringOf(text) == perturbed);

    // Cook -> decode equals the projection, and the field is carried.
    const Cooked cooked = cook(text);
    REQUIRE(cooked.artifact.size() > 0);
    const auto decoded = as::decodeSceneArtifact(cooked.artifact);
    REQUIRE(decoded.isOk());
    CHECK(same(decoded.value(), project(perturbed)));
    CHECK_FALSE(same(project(perturbed), project(base)));
  }
}

TEST_CASE("conformance: directional shadow offset composes with existing lighting extensions",
          "[asset_system][scene][conformance]") {
  auto document = baseScene();
  auto point = document.nodes[kLightNode];
  point.guid = entity(60);
  auto& light = *document.nodes[kLightNode].light;
  light.kind = scene::LightKind::Directional;
  light.range = 0.0f;
  light.shadowDepthOffset = 1.5f;
  document.nodes[kCameraNode].camera->shadowGrade.mode = scene::ShadowGradeSwitch::On;
  document.nodes[kMeshNode].renderable->planarReflection = scene::PlanarReflectionSwitch::On;
  document.environment = asset(9);
  point.light->castLocalShadow = scene::LocalShadowSwitch::On;
  document.nodes.push_back(point);
  const auto text = textOf(document);
  CHECK(authoringOf(text) == document);
  const auto decoded = as::decodeSceneArtifact(cook(text).artifact);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().nodes[kLightNode].light->shadowDepthOffset == 1.5f);
  CHECK(decoded.value().nodes[kCameraNode].camera->shadowGrade.enabled);
  CHECK(decoded.value().environment == document.environment);
  CHECK(decoded.value().localShadowLightIndex == document.nodes.size() - 1);
  CHECK(decoded.value().planarReflectionIndex == kMeshNode);

  // The added point light is last. Its width is required to remain 16,
  // even when a different node selects the extended record format.
  document.nodes[kLightNode].light->shadowWidth = 22.0f;
  auto extended = textOf(document);
  CHECK(authoringOf(extended) == document);
  auto bytes = cook(extended).artifact;
  REQUIRE(as::decodeSceneArtifact(bytes).isOk());
  putF32(bytes, bytes.size() - 4, 17.0f);
  CHECK(as::decodeSceneArtifact(bytes).isErr());
  const auto range = extended.find(" range=");
  REQUIRE(range != std::string::npos);
  extended.insert(extended.find(' ', range + 1), " shadow_width=17");
  CHECK(as::parseSceneSource(extended).isErr());
}

TEST_CASE("conformance: Black is a reversible scene value with independent extension flags",
          "[asset_system][scene][conformance][sky]") {
  auto document = baseScene();
  auto& camera = *document.nodes[kCameraNode].camera;
  SECTION("no optional groups") {}
  SECTION("with a lens but no coverage") { camera.depthOfField.mode = scene::DepthOfFieldSwitch::On; }
  SECTION("all groups") {
    document.environment = asset(9);
    auto point = document.nodes[kLightNode];
    point.guid = entity(60);
    point.light->castLocalShadow = scene::LocalShadowSwitch::On;
    auto& light = *document.nodes[kLightNode].light;
    light.kind = scene::LightKind::Directional;
    light.range = 0.0f;
    light.shadowWidth = 32.0f;
    light.shadowDepthOffset = 8.0f;
    camera.depthOfField.mode = scene::DepthOfFieldSwitch::On;
    camera.lookLutAsset = asset(6);
    camera.temporalAntialiasing = scene::TemporalAntialiasingSwitch::On;
    camera.ambientOcclusion = scene::AmbientOcclusionSwitch::On;
    camera.screenSpaceDiffuseGi = scene::ScreenSpaceDiffuseGiSwitch::On;
    camera.shadowGrade.mode = scene::ShadowGradeSwitch::On;
    document.nodes[kMeshNode].renderable->planarReflection = scene::PlanarReflectionSwitch::On;
    document.nodes.push_back(point);
  }
  const auto original = textOf(document);
  const auto originalBytes = cook(original).artifact;
  document.blackSkyBackground = true;
  const auto text = textOf(document);
  REQUIRE(text.starts_with("atlantis_scene_source_version: 22\n"));
  REQUIRE(text.find("\nsky_background: black\nnode:") != std::string::npos);
  auto restored = authoringOf(text);
  CHECK(restored == document);
  restored.blackSkyBackground = false;
  CHECK(textOf(restored) == original);
  CHECK(cook(textOf(restored)).artifact == originalBytes);
  for (const auto* bad : {"", "sky_background: default\n", "sky_background: Black\n",
                          "sky_background: black\nsky_background: black\n"}) {
    auto edited = text;
    replaceOnce(edited, "sky_background: black\n", bad);
    CHECK(as::parseSceneSource(edited).isErr());
  }
  auto prior = text;
  replaceOnce(prior, "version: 22", "version: 21");
  CHECK(as::parseSceneSource(prior).isErr());
  auto reordered = text;
  replaceOnce(reordered, "sky_background: black\n", "");
  reordered.insert(reordered.find("active_camera:"), "sky_background: black\n");
  CHECK(as::parseSceneSource(reordered).isErr());

  auto bytes = cook(text).artifact;
  REQUIRE(bytes[4] == std::byte{19});
  const auto decoded = as::decodeSceneArtifact(bytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().blackSkyBackground);
  CHECK(decoded.value().environment == document.environment);
  CHECK(decoded.value().nodes[kCameraNode].camera->depthOfField.enabled ==
        (document.nodes[kCameraNode].camera->depthOfField.mode == scene::DepthOfFieldSwitch::On));
  if (document.environment) {
    CHECK(bytes[20] == std::byte{255});
    CHECK(bytes[21] == std::byte{7});
    auto altered = bytes;
    putF32(altered, altered.size() - 4, 17.0f);
    CHECK(as::decodeSceneArtifact(altered).isErr());
  }
  for (unsigned flag : {2U, 4U, 8U}) {
    auto altered = bytes;
    altered[21] ^= static_cast<std::byte>(flag);
    CHECK(as::decodeSceneArtifact(altered).isErr());
  }
  bytes.pop_back();
  CHECK(as::decodeSceneArtifact(bytes).isErr());
}

TEST_CASE("conformance: directional PCF has a canonical, independent scene version",
          "[asset_system][scene][conformance]") {
  for (const bool black : {false, true}) {
    for (const bool extended : {false, true}) {
      auto document = baseScene();
      document.blackSkyBackground = black;
      auto& light = *document.nodes[kLightNode].light;
      light.kind = scene::LightKind::Directional;
      light.range = 0.0f;
      if (extended) {
        light.shadowWidth = 32.0f;
        light.shadowDepthOffset = 8.0f;
        auto& camera = *document.nodes[kCameraNode].camera;
        camera.depthOfField.mode = scene::DepthOfFieldSwitch::On;
        camera.lookLutAsset = asset(6);
        camera.lookLutStrength = 0.5f;
        camera.ambientOcclusion = scene::AmbientOcclusionSwitch::On;
        camera.temporalAntialiasing = scene::TemporalAntialiasingSwitch::On;
        camera.screenSpaceDiffuseGi = scene::ScreenSpaceDiffuseGiSwitch::On;
        camera.shadowGrade.mode = scene::ShadowGradeSwitch::On;
      }
      const auto original = textOf(document);
      const auto off = cook(original).artifact;
      light.shadowPcf = scene::ShadowPcfSwitch::On;
      const auto text = textOf(document);
      REQUIRE(text.starts_with("atlantis_scene_source_version: 23\n"));
      REQUIRE(text.find(extended ? "shadow_depth_offset=8 shadow_width=32 shadow_pcf=1" : "shadow_pcf=1") !=
              std::string::npos);
      CHECK(authoringOf(text) == document);
      auto bytes = cook(text).artifact;
      REQUIRE(bytes.size() > as::kSceneArtifactHeaderSizeBytes);
      CHECK(bytes[4] == std::byte{20});
      const auto decoded = as::decodeSceneArtifact(bytes);
      REQUIRE(decoded.isOk());
      CHECK(decoded.value().blackSkyBackground == black);
      CHECK(decoded.value().nodes[kLightNode].light->shadowPcf);
      CHECK(decoded.value().nodes[kLightNode].light->shadowWidth == light.shadowWidth);
      for (const auto* bad : {"", "shadow_pcf=0", "shadow_pcf=", "shadow_pcf=2",
                              "shadow_pcf=1 shadow_pcf=1", "shadow_pcf=1 shadow_width=17"}) {
        auto wrong = text;
        wrong.replace(text.find("shadow_pcf=1"), 12, bad);
        CHECK(as::parseSceneSource(wrong).isErr());
      }
      auto old = text;
      old.replace(old.find("23"), 2, black ? "22" : "21");
      CHECK(as::parseSceneSource(old).isErr());
      for (const auto bad : {0U, 2U}) {
        auto wrong = bytes;
        putU32(wrong, bytes.size() - 4, bad);
        CHECK(as::decodeSceneArtifact(wrong).isErr());
      }
      auto wrong = bytes;
      putU32(wrong, 20, 4096);
      CHECK(as::decodeSceneArtifact(wrong).isErr());
      if (!extended) {
        putU32(bytes, as::kSceneArtifactHeaderSizeBytes + as::kSceneArtifactNodeRecordSizeBytes, 1);
        CHECK(as::decodeSceneArtifact(bytes).isErr());
      }
      bytes.pop_back();
      CHECK(as::decodeSceneArtifact(bytes).isErr());
      light.shadowPcf = scene::ShadowPcfSwitch::Off;
      CHECK(textOf(document) == original);
      CHECK(cook(textOf(document)).artifact == off);
    }
  }
  auto point = baseScene();
  point.nodes[kLightNode].light->shadowPcf = scene::ShadowPcfSwitch::On;
  CHECK(as::parseSceneSource(textOf(point)).isErr());
}

TEST_CASE("conformance: directional shadow cascades select v26/v23, round-trip, and validate",
          "[asset_system][scene][conformance][spec0230]") {
  for (const bool withPcfAndAo : {false, true}) {
    auto document = baseScene();
    auto& light = *document.nodes[kLightNode].light;
    light.kind = scene::LightKind::Directional;
    light.range = 0.0f;
    if (withPcfAndAo) {
      light.shadowDepthOffset = 8.0f;
      light.shadowWidth = 32.0f;
      light.shadowPcf = scene::ShadowPcfSwitch::On;
      document.nodes[kCameraNode].camera->ambientOcclusionParams = {1.63f, 4.0f, 80.0f};
    }
    const auto original = textOf(document);
    const auto off = cook(original).artifact;
    light.shadowCascadeDistance = 150.0f;
    const auto text = textOf(document);
    REQUIRE(text.starts_with("atlantis_scene_source_version: 26\n"));
    REQUIRE(text.find(withPcfAndAo ? "shadow_depth_offset=8 shadow_width=32 shadow_pcf=1 shadow_cascade_distance=150"
                                   : "shadow_cascade_distance=150") != std::string::npos);
    CHECK(authoringOf(text) == document);
    auto bytes = cook(text).artifact;
    REQUIRE(bytes.size() > as::kSceneArtifactHeaderSizeBytes);
    CHECK(bytes[4] == std::byte{23});
    const auto decoded = as::decodeSceneArtifact(bytes);
    REQUIRE(decoded.isOk());
    CHECK(decoded.value().nodes[kLightNode].light->shadowCascadeDistance == 150.0f);
    CHECK(decoded.value().nodes[kLightNode].light->shadowPcf == withPcfAndAo);
    if (withPcfAndAo) {
      CHECK(decoded.value().nodes[kCameraNode].camera->ambientOcclusionParams.radius == 4.0f);
    }
    for (const auto* bad : {"", "shadow_cascade_distance=0", "shadow_cascade_distance=-1",
                            "shadow_cascade_distance=501", "shadow_cascade_distance=nan",
                            "shadow_cascade_distance=150 shadow_cascade_distance=100"}) {
      auto wrong = text;
      wrong.replace(text.find("shadow_cascade_distance=150"), 27, bad);
      CHECK(as::parseSceneSource(wrong).isErr());
    }
    auto old = text;
    old.replace(old.find("26"), 2, "25");
    CHECK(as::parseSceneSource(old).isErr());
    for (const float bad : {-1.0f, 501.0f, std::numeric_limits<float>::quiet_NaN()}) {
      auto wrong = bytes;
      putF32(wrong, bytes.size() - 4, bad);
      CHECK(as::decodeSceneArtifact(wrong).isErr());
    }
    auto zeroed = bytes;
    putF32(zeroed, bytes.size() - 4, 0.0f);
    CHECK(as::decodeSceneArtifact(zeroed).isErr());
    auto badFlags = bytes;
    putU32(badFlags, 20, 131072U);
    CHECK(as::decodeSceneArtifact(badFlags).isErr());
    bytes.pop_back();
    CHECK(as::decodeSceneArtifact(bytes).isErr());
    light.shadowCascadeDistance = 0.0f;
    CHECK(textOf(document) == original);
    CHECK(cook(textOf(document)).artifact == off);
  }
  auto point = baseScene();
  point.nodes[kLightNode].light->shadowCascadeDistance = 150.0f;
  CHECK(as::parseSceneSource(textOf(point)).isErr());
}

TEST_CASE("conformance: coverage selects the minimum schema and preserves old bounds",
          "[asset_system][scene][conformance]") {
  auto document = baseScene();
  auto& light = *document.nodes[kLightNode].light;
  light.kind = scene::LightKind::Directional;
  light.range = 0.0f;
  const auto original = textOf(document);
  light.shadowDepthOffset = 1.5f;
  const auto legacy = textOf(document);
  REQUIRE(legacy.starts_with("atlantis_scene_source_version: 15\n"));
  auto bytes = cook(legacy).artifact;
  REQUIRE(bytes.size() > as::kSceneArtifactHeaderSizeBytes);
  CHECK(bytes[4] == std::byte{12});
  REQUIRE(as::decodeSceneArtifact(bytes).isOk());
  putF32(bytes, bytes.size() - 4, 1.51f);
  CHECK(as::decodeSceneArtifact(bytes).isErr());

  for (const bool widthOnly : {true, false}) {
    light.shadowWidth = widthOnly ? 32.0f : 16.0f;
    light.shadowDepthOffset = widthOnly ? 0.0f : 8.0f;
    auto text = textOf(document);
    REQUIRE(text.starts_with("atlantis_scene_source_version: 21\n"));
    CHECK(authoringOf(text) == document);
    bytes = cook(text).artifact;
    REQUIRE(bytes.size() > as::kSceneArtifactHeaderSizeBytes);
    CHECK(bytes[4] == std::byte{18});
    const auto decoded = as::decodeSceneArtifact(bytes);
    REQUIRE(decoded.isOk());
    CHECK(decoded.value().nodes[kLightNode].light->shadowWidth == light.shadowWidth);
    CHECK(decoded.value().nodes[kLightNode].light->shadowDepthOffset == light.shadowDepthOffset);
    text.replace(text.find("21"), 2, "20");
    CHECK(as::parseSceneSource(text).isErr());
    auto invalid = bytes;
    putU32(invalid, 20, 1024);
    CHECK(as::decodeSceneArtifact(invalid).isErr());
    invalid = bytes;
    putF32(invalid, bytes.size() - 4, std::numeric_limits<float>::quiet_NaN());
    CHECK(as::decodeSceneArtifact(invalid).isErr());
    bytes.pop_back();
    CHECK(as::decodeSceneArtifact(bytes).isErr());
  }
  light.shadowWidth = 16.0f;
  light.shadowDepthOffset = 0.0f;
  CHECK(textOf(document) == original);
}

TEST_CASE("conformance: coverage composes with the v17 lens, LUT and optional camera groups",
          "[asset_system][scene][conformance]") {
  auto document = baseScene();
  auto& camera = *document.nodes[kCameraNode].camera;
  camera.depthOfField.mode = scene::DepthOfFieldSwitch::On;
  camera.lookLutAsset = asset(6);
  camera.lookLutStrength = 0.5f;
  camera.temporalAntialiasing = scene::TemporalAntialiasingSwitch::On;
  camera.ambientOcclusion = scene::AmbientOcclusionSwitch::On;
  camera.screenSpaceDiffuseGi = scene::ScreenSpaceDiffuseGiSwitch::On;
  camera.shadowGrade.mode = scene::ShadowGradeSwitch::On;
  auto& light = *document.nodes[kLightNode].light;
  light.kind = scene::LightKind::Directional;
  light.range = 0.0f;
  light.shadowDepthOffset = 1.5f;
  const auto legacy = textOf(document);
  REQUIRE(legacy.starts_with("atlantis_scene_source_version: 20\n"));
  auto bytes = cook(legacy).artifact;
  REQUIRE(bytes.size() > 74);
  CHECK(bytes[4] == std::byte{17});
  REQUIRE(as::decodeSceneArtifact(bytes).isOk());
  // The offset precedes AO, TAA, SSGI, LUT and DoF in the last record.
  putF32(bytes, bytes.size() - (4 + 12 + 20 + 13), 8.0f);
  CHECK(as::decodeSceneArtifact(bytes).isErr());

  light.shadowDepthOffset = 8.0f;
  light.shadowWidth = 32.0f;
  const auto text = textOf(document);
  CHECK(authoringOf(text) == document);
  const std::string suffix = "shadow_depth_offset=8 shadow_width=32";
  const auto pos = text.find(suffix);
  REQUIRE(pos != std::string::npos);
  for (const auto* bad : {"shadow_width=32 shadow_depth_offset=8", "shadow_width=20 shadow_width=22",
                           "shadow_depth_offset=8 shadow_depth_offset=1", "shadow_width=nan"}) {
    auto edited = text;
    edited.replace(pos, suffix.size(), bad);
    CHECK(as::parseSceneSource(edited).isErr());
  }
  bytes = cook(text).artifact;
  const auto decoded = as::decodeSceneArtifact(bytes);
  REQUIRE(decoded.isOk());
  const auto& c = *decoded.value().nodes[kCameraNode].camera;
  CHECK(c.depthOfField.enabled);
  CHECK(c.lookLutAsset == camera.lookLutAsset);
  CHECK(c.lookLutStrength == 0.5f);
  CHECK(c.temporalAntialiasing);
  CHECK(c.ambientOcclusion);
  CHECK(c.screenSpaceDiffuseGi);
  CHECK(c.shadowGrade.enabled);
  CHECK(decoded.value().nodes[kLightNode].light->shadowWidth == 32.0f);
  CHECK(decoded.value().nodes[kLightNode].light->shadowDepthOffset == 8.0f);
  bytes[21] ^= std::byte{2};  // No DoF flag, but the lens bytes are present.
  CHECK(as::decodeSceneArtifact(bytes).isErr());
}

// ================================================ R4/R8: domain coverage

TEST_CASE("conformance: every field domain has a case, and violations are rejected on both sides",
          "[asset_system][scene][conformance]") {
  const auto cases = fieldCases();
  const scene::AuthoringScene base = baseScene();
  const Cooked baseCooked = cook(textOf(base));
  REQUIRE(baseCooked.artifact.size() > 0);
  const float inf = std::numeric_limits<float>::infinity();

  std::set<FieldId> withDomain;
  for (const scene::FieldDomain& domain : scene::sceneSchema().domains) {
    CHECK(withDomain.insert(domain.field).second);
    const FieldCase& c = caseFor(cases, domain.field);
    INFO(c.owner << "." << c.field << " " << scene::toString(domain.kind));

    // value, component, accepted?
    struct Probe {
      float value;
      std::size_t component;
      bool accepted;
    };
    std::vector<Probe> probes;
    const std::size_t last = c.components == 0 ? 0 : c.components - 1;
    switch (domain.kind) {
      case scene::DomainKind::Finite: probes = {{inf, 0, false}}; break;
      case scene::DomainKind::Closed:
        probes = {{domain.min - 1.0f, 0, false},
                  {domain.max + 1.0f, last, false},
                  {inf, 0, false},
                  {domain.min, 0, true},
                  {domain.max, last, true}};
        break;
      case scene::DomainKind::AtLeast: probes = {{domain.min - 1.0f, 0, false}, {inf, 0, false}, {domain.min, 0, true}}; break;
      case scene::DomainKind::NonNilGuid:
      case scene::DomainKind::Enumerated: break;  // written out below
    }
    const bool gradeField = c.owner == "asset_system::scene::CameraShadowGrade";
    const bool coverageField = c.field == "shadowDepthOffset" || c.field == "shadowWidth";
    const bool cascadeField = c.field == "shadowCascadeDistance";
    const bool lookStrength = c.field == "lookLutStrength";
    const bool dofField = c.owner == "asset_system::scene::CameraDepthOfField";
    const bool vignetteField =
        c.owner == "asset_system::scene::CameraLens" && c.field != "chromaticAberrationIntensity";
    const bool caField =
        c.owner == "asset_system::scene::CameraLens" && c.field == "chromaticAberrationIntensity";
    const bool aoParamsField = c.owner == "asset_system::scene::CameraAmbientOcclusion";
    const bool areaField = c.field == "areaWidth" || c.field == "areaHeight";
    const bool emissiveColorField = c.field == "emissiveColor";
    auto prepared = base;
    if (gradeField) prepared.nodes[kCameraNode].camera->shadowGrade.mode = scene::ShadowGradeSwitch::On;
    if (coverageField) {
      // Keep v18 necessary even when a probe resets one field to its default.
      c.perturb(prepared);
      prepared.nodes[kLightNode].light->shadowDepthOffset = 8.0f;
      prepared.nodes[kLightNode].light->shadowWidth = 32.0f;
    }
    if (cascadeField) {
      c.perturb(prepared);
    }
    if (areaField) {
      auto& light = *prepared.nodes[kLightNode].light;
      light.kind = scene::LightKind::Area;
      light.range = 6.0f;
      light.areaWidth = 2.0f;
      light.areaHeight = 1.0f;
    }
    if (emissiveColorField) {
      prepared.nodes[kMeshNode].renderable->emissiveOverride = scene::EmissiveOverrideSwitch::On;
      prepared.nodes[kMeshNode].renderable->emissiveColor = {2.0f, 1.0f, 0.5f};
    }
    if (lookStrength) prepared.nodes[kCameraNode].camera->lookLutAsset = asset(6);
    if (dofField) prepared.nodes[kCameraNode].camera->depthOfField.mode = scene::DepthOfFieldSwitch::On;
    if (vignetteField) {
      prepared.nodes[kCameraNode].camera->lens.vignetteIntensity = 0.25f;
      prepared.nodes[kCameraNode].camera->lens.vignetteSmoothness = 0.5f;
      prepared.nodes[kCameraNode].camera->lens.vignetteRoundness = 0.5f;
    }
    if (caField) prepared.nodes[kCameraNode].camera->lens.chromaticAberrationIntensity = 0.125f;
    if (aoParamsField) {
      prepared.nodes[kCameraNode].camera->ambientOcclusionParams.intensity = 1.63f;
      prepared.nodes[kCameraNode].camera->ambientOcclusionParams.radius = 4.0f;
      prepared.nodes[kCameraNode].camera->ambientOcclusionParams.maxRadiusPixels = 96.0f;
    }
    const bool extended = gradeField || coverageField || cascadeField || lookStrength || dofField || vignetteField ||
                          caField || aoParamsField || areaField || emissiveColorField;
    const auto extendedArtifact = extended ? cook(textOf(prepared)).artifact : std::vector<std::byte>{};
    for (const Probe& p : probes) {
      const bool accepted = p.accepted &&
                            !(gradeField && ((c.field == "lower" && p.value == 1.0f) ||
                                             (c.field == "upper" && p.value == 0.0f))) &&
                            !(c.field == "vignetteSmoothness" && p.value == 0.0f) &&
                            !(aoParamsField && c.field == "intensity" && p.value == 0.0f) &&
                            !(areaField && p.value == 0.0f);
      INFO("value " << p.value << " component " << p.component);
      REQUIRE(c.set != nullptr);
      // Source side.
      scene::AuthoringScene s = prepared;
      c.set(s, p.component, p.value);
      if (accepted) {
        const Cooked acceptedCook = cook(textOf(s));
        CHECK_FALSE(acceptedCook.parseError.has_value());
        CHECK_FALSE(acceptedCook.cookError.has_value());
      } else {
        expectRejected(textOf(s), c.violation);
      }
      // Decode side: the same value patched into a valid artifact.
      auto bytes = extended ? extendedArtifact : baseCooked.artifact;
      const std::size_t recordExtension = gradeField ? 16 : coverageField ? 8 : cascadeField ? 4 : lookStrength ? 20
                                        : dofField ? 13 : vignetteField ? 13 : caField ? 4 : aoParamsField ? 12
                                        : (areaField || emissiveColorField) ? 16 : 0;
      const auto offset = recordOffset(c.node, c.artifactOffset + 4 * p.component) + recordExtension * c.node;
      putF32(bytes, offset, p.value);
      const auto decoded = as::decodeSceneArtifact(bytes);
      if (cascadeField && p.value == 0.0f) {
        REQUIRE(decoded.isErr());
        CHECK(decoded.error() == as::SceneArtifactDecodeError::UnknownSchemaVersion);
      } else if (accepted) {
        CHECK(decoded.isOk());
      } else {
        REQUIRE(decoded.isErr());
        CHECK(decoded.error() == as::SceneArtifactDecodeError::NonFiniteValue);
      }
    }
  }
  CHECK(withDomain == semanticLeafFields());
}

TEST_CASE("conformance: Light.kind's Enumerated domain is enforced on both sides",
          "[asset_system][scene][conformance]") {
  const scene::AuthoringScene base = baseScene();
  const Cooked baseCooked = cook(textOf(base));
  REQUIRE(baseCooked.artifact.size() > 0);
  std::string text = textOf(base);
  replaceOnce(text, "light=point", "light=spot");
  expectRejected(text, parseFails(as::SceneSourceParseError::InvalidComponentGroup));
  std::vector<std::byte> bytes = baseCooked.artifact;
  putU32(bytes, recordOffset(kLightNode, kLightKind), 2);
  const auto decoded = as::decodeSceneArtifact(bytes);
  REQUIRE(decoded.isErr());
  CHECK(decoded.error() == as::SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("conformance: Renderable's NonNilGuid domain rejects nil source GUIDs and zero artifact keys",
          "[asset_system][scene][conformance]") {
  const scene::AuthoringScene base = baseScene();
  const Cooked baseCooked = cook(textOf(base));
  REQUIRE(baseCooked.artifact.size() > 0);
  for (const std::size_t offset : {std::size_t{96}, std::size_t{108}}) {
    INFO("record offset " << offset);
    std::string text = textOf(base);
    const std::string guid = as::toString(offset == 96 ? asset(1) : asset(2));
    replaceOnce(text, guid, "00000000-0000-0000-0000-000000000000");
    expectRejected(text, parseFails(as::SceneSourceParseError::MalformedGuid));
    // Spec 0074: the artifact projects the non-nil reference contract to nonzero keys.
    std::vector<std::byte> bytes = baseCooked.artifact;
    putU64(bytes, recordOffset(kMeshNode, offset), 0);
    const auto decoded = as::decodeSceneArtifact(bytes);
    REQUIRE(decoded.isErr());
    CHECK(decoded.error() == as::SceneArtifactDecodeError::ZeroAssetReference);
  }
}

// =================================================== R4/R8: constraints

namespace {

struct ConstraintCase {
  scene::Constraint id;
  std::string sourceText;
  SourceExpectation source;
  std::vector<std::byte> artifact;  // a valid artifact, patched
  as::SceneArtifactDecodeError decodeError = as::SceneArtifactDecodeError::NonFiniteValue;
  bool authoringOnly = false;  // Spec 0069: no runtime name field to invalidate
};

[[nodiscard]] scene::AuthoringNode lightNode(std::uint8_t guid, scene::LightKind kind) {
  scene::AuthoringNode n;
  n.guid = entity(guid);
  n.light = scene::Light{kind, {0.5f, 0.5f, 0.5f}, 1.0f, kind == scene::LightKind::Point ? 1.0f : 0.0f};
  return n;
}

[[nodiscard]] std::vector<ConstraintCase> constraintCases() {
  using as::SceneArtifactDecodeError;
  using as::SceneCookError;
  using as::SceneSourceParseError;
  using scene::Constraint;
  const scene::AuthoringScene base = baseScene();
  const std::string baseText = textOf(base);
  const std::vector<std::byte> baseArtifact = cook(baseText).artifact;
  REQUIRE(baseArtifact.size() > 0);
  std::vector<ConstraintCase> out;

  {  // NonEmptyDocument
    ConstraintCase c{Constraint::NonEmptyDocument,
                     "atlantis_scene_source_version: 7\nnode_count: 0\nactive_camera: none\n",
                     cookFails(SceneCookError::EmptyScene), baseArtifact};
    putU32(c.artifact, kHeaderNodeCount, 0);
    c.decodeError = SceneArtifactDecodeError::EmptyScene;
    out.push_back(c);
  }
  {  // NodeGuidNonNil
    ConstraintCase c{Constraint::NodeGuidNonNil, baseText, cookFails(SceneCookError::NilEntityGuid), baseArtifact};
    replaceOnce(c.sourceText, as::toString(entity(3)), "00000000-0000-0000-0000-000000000000");
    for (std::size_t i = 0; i < 16; ++i) c.artifact[recordOffset(kLightNode, kEntityGuid + i)] = std::byte{0};
    c.decodeError = SceneArtifactDecodeError::NilEntityGuid;
    out.push_back(c);
  }
  {  // NodeGuidUnique
    ConstraintCase c{Constraint::NodeGuidUnique, baseText, cookFails(SceneCookError::DuplicateEntityGuid),
                     baseArtifact};
    replaceOnce(c.sourceText, "guid=" + as::toString(entity(3)), "guid=" + as::toString(entity(2)));
    for (std::size_t i = 0; i < 16; ++i) {
      c.artifact[recordOffset(kLightNode, kEntityGuid + i)] = c.artifact[recordOffset(kMeshNode, kEntityGuid + i)];
    }
    c.decodeError = SceneArtifactDecodeError::DuplicateEntityGuid;
    out.push_back(c);
  }
  {  // ParentExists
    ConstraintCase c{Constraint::ParentExists, baseText, cookFails(SceneCookError::UndeclaredParentReference),
                     baseArtifact};
    replaceOnce(c.sourceText, "parent=1", "parent=99");
    putU32(c.artifact, recordOffset(kMeshNode, kParentIndex), 3);
    c.decodeError = SceneArtifactDecodeError::OutOfRangeParentIndex;
    out.push_back(c);
  }
  {  // ParentAcyclic: node 1 (the camera) under node 2, which is under node 1.
    ConstraintCase c{Constraint::ParentAcyclic, baseText, cookFails(SceneCookError::ParentCycle), baseArtifact};
    replaceOnce(c.sourceText, "parent=none", "parent=2");
    putU32(c.artifact, recordOffset(kCameraNode, kHasParent), 1);
    putU32(c.artifact, recordOffset(kCameraNode, kParentIndex), 1);
    c.decodeError = SceneArtifactDecodeError::CyclicParent;
    out.push_back(c);
  }
  {  // ActiveCameraExists
    ConstraintCase c{Constraint::ActiveCameraExists, baseText,
                     cookFails(SceneCookError::UndeclaredActiveCameraReference), baseArtifact};
    replaceOnce(c.sourceText, "active_camera: 1", "active_camera: 99");
    putU32(c.artifact, kHeaderActiveCameraIndex, 3);
    c.decodeError = SceneArtifactDecodeError::OutOfRangeActiveCameraIndex;
    out.push_back(c);
  }
  {  // ActiveCameraHasCamera
    ConstraintCase c{Constraint::ActiveCameraHasCamera, baseText,
                     cookFails(SceneCookError::ActiveCameraMissingCamera), baseArtifact};
    replaceOnce(c.sourceText, "active_camera: 1", "active_camera: 2");
    putU32(c.artifact, kHeaderActiveCameraIndex, 1);
    c.decodeError = SceneArtifactDecodeError::ActiveCameraMissingCamera;
    out.push_back(c);
  }
  {  // ComponentExclusivity, enforced on both sides (Spec 0074).
    ConstraintCase c{Constraint::ComponentExclusivity, baseText,
                     parseFails(SceneSourceParseError::InvalidComponentGroup), baseArtifact};
    const std::string material = "material=" + as::toString(asset(2));
    replaceOnce(c.sourceText, material, material + " camera_fov_y=1.0 camera_near_z=0.5 camera_far_z=10.0");
    putU32(c.artifact, recordOffset(kCameraNode, kHasLight), 1);  // a camera node that is also a light
    c.decodeError = SceneArtifactDecodeError::ConflictingComponents;
    out.push_back(c);
  }
  {  // LightRangeMatchesKind: a point light with range 0.
    scene::AuthoringScene s = base;
    s.nodes[kLightNode].light->range = 0.0f;
    ConstraintCase c{Constraint::LightRangeMatchesKind, textOf(s),
                     parseFails(SceneSourceParseError::InvalidComponentGroup), baseArtifact};
    putF32(c.artifact, recordOffset(kLightNode, kLightRange), 0.0f);
    out.push_back(c);
  }
  {  // MaxDirectionalLights: two directional lights.
    scene::AuthoringScene s = base;
    s.nodes.push_back(lightNode(10, scene::LightKind::Directional));
    s.nodes.push_back(lightNode(11, scene::LightKind::Directional));
    scene::AuthoringScene valid = base;
    valid.nodes.push_back(lightNode(10, scene::LightKind::Directional));
    ConstraintCase c{Constraint::MaxDirectionalLights, textOf(s),
                     parseFails(SceneSourceParseError::TooManyLights), cook(textOf(valid)).artifact};
    putU32(c.artifact, recordOffset(kLightNode, kLightKind), 0);  // the point light becomes directional
    putF32(c.artifact, recordOffset(kLightNode, kLightRange), 0.0f);
    c.decodeError = SceneArtifactDecodeError::TooManyLights;
    out.push_back(c);
  }
  {  // MaxPointLights: kMaxPointLightsPerScene + 1 point lights.
    scene::AuthoringScene s = base;
    scene::AuthoringScene valid = base;
    for (std::uint32_t i = 1; i < as::kMaxPointLightsPerScene; ++i) {
      s.nodes.push_back(lightNode(static_cast<std::uint8_t>(16 + i), scene::LightKind::Point));
      valid.nodes.push_back(lightNode(static_cast<std::uint8_t>(16 + i), scene::LightKind::Point));
    }
    s.nodes.push_back(lightNode(200, scene::LightKind::Point));
    scene::AuthoringNode plain;  // becomes the 65th point light in the artifact
    plain.guid = entity(201);
    valid.nodes.push_back(plain);
    ConstraintCase c{Constraint::MaxPointLights, textOf(s), parseFails(SceneSourceParseError::TooManyLights),
                     cook(textOf(valid)).artifact};
    const std::size_t extra = valid.nodes.size() - 1;
    putU32(c.artifact, recordOffset(extra, kHasLight), 1);
    putU32(c.artifact, recordOffset(extra, kLightKind), 1);
    putF32(c.artifact, recordOffset(extra, kLightColor), 0.5f);
    putF32(c.artifact, recordOffset(extra, kLightIntensity), 1.0f);
    putF32(c.artifact, recordOffset(extra, kLightRange), 1.0f);
    c.decodeError = SceneArtifactDecodeError::TooManyLights;
    out.push_back(c);
  }
  {
    scene::AuthoringScene invalid = base;
    invalid.nodes[0].name = std::string(256, 'x');
    ConstraintCase c{Constraint::InvalidNodeName, textOf(invalid), parseFails(SceneSourceParseError::InvalidNodeName),
                     baseArtifact};
    c.authoringOnly = true;
    out.push_back(c);
  }
  {
    auto marked = base;
    auto receiver = std::ranges::find_if(marked.nodes, [](const auto& node) { return node.renderable.has_value(); });
    REQUIRE(receiver != marked.nodes.end());
    receiver->renderable->planarReflection = scene::PlanarReflectionSwitch::On;
    auto artifact = cook(textOf(marked)).artifact;
    REQUIRE(artifact.size() >= as::kSceneArtifactHeaderSizeBytes + 4);
    putU32(artifact, as::kSceneArtifactHeaderSizeBytes, 0);
    auto duplicate = *receiver;
    duplicate.guid = entity(62);
    marked.nodes.push_back(duplicate);
    out.push_back({Constraint::PlanarReflectionSelection, textOf(marked),
                   parseFails(SceneSourceParseError::InvalidComponentGroup), std::move(artifact),
                   SceneArtifactDecodeError::MaterialWithoutRenderable});
  }
  {  // LocalShadowSelection: two marked points in source, a non-light target in the artifact.
    scene::AuthoringScene marked = base;
    marked.nodes[kLightNode].light->castLocalShadow = scene::LocalShadowSwitch::On;
    auto artifact = cook(textOf(marked)).artifact;
    REQUIRE(artifact.size() >= as::kSceneArtifactHeaderSizeBytes + 4);
    putU32(artifact, as::kSceneArtifactHeaderSizeBytes, 0);
    auto second = lightNode(60, scene::LightKind::Point);
    second.light->castLocalShadow = scene::LocalShadowSwitch::On;
    marked.nodes.push_back(second);
    out.push_back({Constraint::LocalShadowSelection, textOf(marked),
                   parseFails(SceneSourceParseError::InvalidLocalShadowSelection), std::move(artifact),
                   SceneArtifactDecodeError::InvalidLocalShadowSelection});
  }
  {
    auto graded = base;
    graded.nodes[kCameraNode].camera->shadowGrade.mode = scene::ShadowGradeSwitch::On;
    auto bytes = cook(textOf(graded)).artifact;
    graded.nodes[kCameraNode].camera->shadowGrade.upper = 0.030f;
    putF32(bytes, recordOffset(kCameraNode, 180) + 16 * kCameraNode, 0.030f);
    out.push_back({Constraint::ShadowGradeRange, textOf(graded), cookFails(as::SceneCookError::NonFiniteValue),
                   std::move(bytes), SceneArtifactDecodeError::NonFiniteValue});
  }
  {
    auto filtered = base;
    auto& light = *filtered.nodes[kLightNode].light;
    light.kind = scene::LightKind::Directional;
    light.range = 0.0f;
    light.shadowPcf = scene::ShadowPcfSwitch::On;
    auto bytes = cook(textOf(filtered)).artifact;
    REQUIRE_FALSE(bytes.empty());
    const auto offset = 4 * kLightNode;
    putU32(bytes, recordOffset(kLightNode, kLightKind) + offset, 1);
    putF32(bytes, recordOffset(kLightNode, kLightRange) + offset, 1.0f);
    light.kind = scene::LightKind::Point;
    light.range = 1.0f;
    out.push_back({Constraint::DirectionalShadowPcf, textOf(filtered),
                   parseFails(SceneSourceParseError::InvalidLocalShadowSelection), std::move(bytes),
                   SceneArtifactDecodeError::UnknownSchemaVersion});
  }
  {
    auto cascaded = base;
    auto& light = *cascaded.nodes[kLightNode].light;
    light.kind = scene::LightKind::Directional;
    light.range = 0.0f;
    light.shadowCascadeDistance = 150.0f;
    auto bytes = cook(textOf(cascaded)).artifact;
    REQUIRE_FALSE(bytes.empty());
    const auto offset = 4 * kLightNode;
    putU32(bytes, recordOffset(kLightNode, kLightKind) + offset, 1);
    putF32(bytes, recordOffset(kLightNode, kLightRange) + offset, 1.0f);
    light.kind = scene::LightKind::Point;
    light.range = 1.0f;
    out.push_back({Constraint::DirectionalShadowCascadeDistance, textOf(cascaded),
                   parseFails(SceneSourceParseError::InvalidLocalShadowSelection), std::move(bytes),
                   SceneArtifactDecodeError::NonFiniteValue});
  }
  for (const bool width : {false, true}) {
    auto shifted = base;
    auto& light = *shifted.nodes[kLightNode].light;
    light.kind = scene::LightKind::Directional;
    light.range = 0.0f;
    if (width) light.shadowWidth = 32.0f;
    else light.shadowDepthOffset = 1.5f;
    auto bytes = cook(textOf(shifted)).artifact;
    REQUIRE_FALSE(bytes.empty());
    const auto offset = 4 * kLightNode;
    putU32(bytes, recordOffset(kLightNode, kLightKind) + offset, 1);
    putF32(bytes, recordOffset(kLightNode, kLightRange) + offset, 1.0f);
    light.kind = scene::LightKind::Point;
    light.range = 1.0f;
    out.push_back({width ? Constraint::DirectionalShadowWidth : Constraint::DirectionalShadowDepthOffset, textOf(shifted),
                   parseFails(SceneSourceParseError::InvalidLocalShadowSelection), std::move(bytes),
                   SceneArtifactDecodeError::NonFiniteValue});
  }
  {  // AreaLightExtentsMatchKind: Area light with zero width in both source and v24 artifact.
    auto area = base;
    auto& light = *area.nodes[kLightNode].light;
    light.kind = scene::LightKind::Area;
    light.range = 6.0f;
    light.areaWidth = 2.0f;
    light.areaHeight = 1.0f;
    auto bytes = cook(textOf(area)).artifact;
    REQUIRE_FALSE(bytes.empty());
    putF32(bytes, recordOffset(kLightNode, as::kSceneArtifactNodeRecordSizeBytes) + 16 * kLightNode, 0.0f);
    light.areaWidth = 0.0f;
    out.push_back({Constraint::AreaLightExtentsMatchKind, textOf(area),
                   parseFails(SceneSourceParseError::InvalidComponentGroup), std::move(bytes),
                   SceneArtifactDecodeError::NonFiniteValue});
  }
  {  // MaxAreaLights: kMaxAreaLightsPerScene + 1 Area lights.
    auto makeArea = [](std::uint8_t guid) {
      scene::AuthoringNode n;
      n.guid = entity(guid);
      scene::Light l;
      l.kind = scene::LightKind::Area;
      l.color = {1.0f, 0.9f, 0.8f};
      l.intensity = 4.0f;
      l.range = 8.0f;
      l.areaWidth = 2.0f;
      l.areaHeight = 1.0f;
      n.light = l;
      return n;
    };
    scene::AuthoringScene s = base;
    scene::AuthoringScene valid = base;
    for (std::uint32_t i = 0; i < as::kMaxAreaLightsPerScene; ++i) {
      s.nodes.push_back(makeArea(static_cast<std::uint8_t>(120 + i)));
      valid.nodes.push_back(makeArea(static_cast<std::uint8_t>(120 + i)));
    }
    s.nodes.push_back(makeArea(220));
    scene::AuthoringNode plain;
    plain.guid = entity(221);
    valid.nodes.push_back(plain);
    auto bytes = cook(textOf(valid)).artifact;
    REQUIRE_FALSE(bytes.empty());
    const std::size_t extra = valid.nodes.size() - 1;
    const std::size_t strideExt = 16;
    const std::size_t baseOff = as::kSceneArtifactHeaderSizeBytes + extra * (as::kSceneArtifactNodeRecordSizeBytes + strideExt);
    putU32(bytes, baseOff + kHasLight, 1);
    putU32(bytes, baseOff + kLightKind, 2);
    putF32(bytes, baseOff + kLightColor, 0.5f);
    putF32(bytes, baseOff + kLightIntensity, 1.0f);
    putF32(bytes, baseOff + kLightRange, 4.0f);
    putF32(bytes, baseOff + as::kSceneArtifactNodeRecordSizeBytes, 2.0f);
    putF32(bytes, baseOff + as::kSceneArtifactNodeRecordSizeBytes + 4, 1.0f);
    out.push_back({Constraint::MaxAreaLights, textOf(s), parseFails(SceneSourceParseError::TooManyLights),
                   std::move(bytes), SceneArtifactDecodeError::TooManyLights});
  }
  return out;
}

}  // namespace

TEST_CASE("conformance: every scene constraint has exactly one case", "[asset_system][scene][conformance]") {
  std::set<scene::Constraint> registered;
  for (const auto& c : constraintCases()) CHECK(registered.insert(c.id).second);
  std::set<scene::Constraint> inSchema;
  for (const auto& rule : scene::sceneSchema().constraints) inSchema.insert(rule.id);
  CHECK(registered == inSchema);
}

TEST_CASE("conformance: every scene constraint is enforced as today's code enforces it",
          "[asset_system][scene][conformance]") {
  for (const ConstraintCase& c : constraintCases()) {
    INFO(scene::toString(c.id));
    expectRejected(c.sourceText, c.source);
    REQUIRE(c.artifact.size() > 0);
    const auto decoded = as::decodeSceneArtifact(c.artifact);
    if (c.authoringOnly) {
      CHECK(decoded.isOk());  // runtime projection has no authoring label
      continue;
    }
    REQUIRE(decoded.isErr());
    CHECK(decoded.error() == c.decodeError);
  }
}

TEST_CASE("conformance: a directional light with a range is rejected on both sides",
          "[asset_system][scene][conformance]") {
  // LightRangeMatchesKind's directional half (R4 trace row 20, finding F2):
  // the grammar has no range token for it; the decoder rejects range != 0.
  scene::AuthoringScene s = baseScene();
  s.nodes[kLightNode].light->kind = scene::LightKind::Directional;
  s.nodes[kLightNode].light->range = 0.0f;
  std::string text = textOf(s);
  const std::string intensity = "intensity=2";  // the serializer's shortest round-trip text (Plan 0065 J10)
  replaceOnce(text, intensity, intensity + " range=1");
  expectRejected(text, parseFails(as::SceneSourceParseError::InvalidComponentGroup));

  std::vector<std::byte> bytes = cook(textOf(s)).artifact;
  REQUIRE(bytes.size() > 0);
  putF32(bytes, recordOffset(kLightNode, kLightRange), 1.0f);
  const auto decoded = as::decodeSceneArtifact(bytes);
  REQUIRE(decoded.isErr());
  CHECK(decoded.error() == as::SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("conformance: area lights and per-node emissive overrides select v27/v24, round-trip, and validate",
          "[asset_system][scene][conformance][spec0346]") {
  for (const bool withCascades : {false, true}) {
    auto document = baseScene();
    if (withCascades) {
      scene::AuthoringNode sun;
      sun.guid = entity(90);
      scene::Light dl;
      dl.kind = scene::LightKind::Directional;
      dl.range = 0.0f;
      dl.shadowPcf = scene::ShadowPcfSwitch::On;
      dl.shadowCascadeDistance = 150.0f;
      sun.light = dl;
      document.nodes.push_back(sun);
    }
    const auto original = textOf(document);
    const auto offBytes = cook(original).artifact;

    auto& light = *document.nodes[kLightNode].light;
    light.kind = scene::LightKind::Area;
    light.range = 10.0f;
    light.areaWidth = 2.5f;
    light.areaHeight = 1.25f;
    light.areaTwoSided = scene::AreaTwoSidedSwitch::On;
    light.areaMode = scene::AreaEmissionMode::GiOnly;
    auto& rend = *document.nodes[kMeshNode].renderable;
    rend.emissiveOverride = scene::EmissiveOverrideSwitch::On;
    rend.emissiveColor = {12.0f, 3.5f, 0.5f};

    const auto text = textOf(document);
    REQUIRE(text.starts_with("atlantis_scene_source_version: 27\n"));
    CHECK(text.find("light=area ") != std::string::npos);
    CHECK(text.find("area_size=2.5 1.25 area_two_sided=1 area_mode=gi_only") != std::string::npos);
    CHECK(text.find("emissive_override=1 12 3.5 0.5") != std::string::npos);
    CHECK(authoringOf(text) == document);

    auto bytes = cook(text).artifact;
    REQUIRE(bytes.size() > as::kSceneArtifactHeaderSizeBytes);
    CHECK(bytes[4] == std::byte{24});
    const auto decoded = as::decodeSceneArtifact(bytes);
    REQUIRE(decoded.isOk());
    CHECK(decoded.value().nodes[kLightNode].light->kind == as::DecodedLightKind::Area);
    CHECK(decoded.value().nodes[kLightNode].light->areaWidth == 2.5f);
    CHECK(decoded.value().nodes[kLightNode].light->areaHeight == 1.25f);
    CHECK(decoded.value().nodes[kLightNode].light->areaTwoSided);
    CHECK(decoded.value().nodes[kLightNode].light->areaMode == as::DecodedAreaEmissionMode::GiOnly);
    CHECK(decoded.value().nodes[kMeshNode].renderable->emissiveOverride.enabled);
    CHECK(decoded.value().nodes[kMeshNode].renderable->emissiveOverride.colorR == 12.0f);
    CHECK(decoded.value().nodes[kMeshNode].renderable->emissiveOverride.colorG == 3.5f);
    CHECK(decoded.value().nodes[kMeshNode].renderable->emissiveOverride.colorB == 0.5f);

    // Older source version rejects v27 tokens.
    auto older = text;
    replaceOnce(older, "version: 27", "version: 26");
    CHECK(as::parseSceneSource(older).isErr());
    // Truncated v24 artifact rejected.
    auto truncated = bytes;
    truncated.pop_back();
    CHECK(as::decodeSceneArtifact(truncated).isErr());

    // Reverting restores exact legacy source and artifact bytes.
    light.kind = scene::LightKind::Point;
    light.range = 4.0f;
    light.areaWidth = 0.0f;
    light.areaHeight = 0.0f;
    light.areaTwoSided = scene::AreaTwoSidedSwitch::Off;
    light.areaMode = scene::AreaEmissionMode::DirectAndGi;
    rend.emissiveOverride = scene::EmissiveOverrideSwitch::Off;
    rend.emissiveColor = {0.0f, 0.0f, 0.0f};
    CHECK(textOf(document) == original);
    CHECK(cook(textOf(document)).artifact == offBytes);
  }
}
