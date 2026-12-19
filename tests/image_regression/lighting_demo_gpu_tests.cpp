#include "support/catalog_scene.h"
#include "fixture/lighting_demo_fixture.h"
#include "support/baked_scene_edits.h"
#include "support/golden_validity.h"
#include "support/pixel_diff.h"
#include "support/tone_mapping_reference.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/cook_texture.h>
#include <atlantis/asset_system/load_texture.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/material_realization.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/world/light.h>
#include <atlantis/world/transform.h>
#include <atlantis/world/ecs/world_components.h>
#include <atlantis/world/scene_instantiation.h>
#include <atlantis/world/world_matrix.h>

#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <random>
#include <sstream>
#include <string>
#include <string_view>
#include <vector>

// Plan 0019 Section P10/Milestone 10 (Spec 0019 D10, this Plan's own
// Milestone 9 requirements, delivered here since they need the real
// lighting_demo fixture -- see this Plan's own "Milestones / Task
// Breakdown" Section 10's explicit commit-by-commit description).
// Landed WITHOUT a golden yet, per ADR-0042's own two-phase process --
// every test case below is self-contained, never comparing against
// tests/image_regression/goldens/lighting_demo/ (that comparison, plus
// the deliberate direction-sign/point-attenuation-error negative tests
// that need it, land in a later, separate commit alongside the golden
// itself).

using atlantis::image_regression::compareBuffers;
using atlantis::image_regression::kLightingDemoExtentPixels;
using atlantis::image_regression::LightingDemoFixture;
using atlantis::image_regression::loadAndValidateGolden;
using atlantis::image_regression::PixelBuffer;
using atlantis::image_regression::renderLightingDemoFrame;
using atlantis::image_regression::setUpLightingDemoFixture;
using atlantis::image_regression::tonemapAndEncodeUnorm;
using atlantis::image_regression::writeFailureArtifacts;
using atlantis::runtime::BootstrapConfig;
using atlantis::runtime::computeLambertianDiffuse;
using atlantis::runtime::extractCameraMatrices;
using atlantis::runtime::extractFrameLightingData;
using atlantis::runtime::FrameLightingData;
using atlantis::runtime::LightExtractionInput;
using atlantis::runtime::Mat4;
using atlantis::runtime::Vec3;
using EntityId = atlantis::world::ecs::EntityId;
using atlantis::world::Light;
using atlantis::world::LightKind;
using atlantis::world::Transform;

namespace {

// Independently pins the real byte offset the shared camera/Lighting
// Buffer's own construction establishes (lighting_demo_fixture.cpp's own
// createBuffer() call and cameraData + 32 write) -- derived here from
// first principles (two 4x4 float matrices: view, then projection), not
// copied from that file's own sizeof(float) * 32 expression, so a real
// drift between the two fails to *compile*, not silently reads the
// wrong bytes. Plan 0022 Section M2/M3's own review round explicitly
// requires this cross-check, not a shared magic number.
constexpr std::size_t kCameraMatrixCount = 2;  // view, then projection
constexpr std::size_t kFloatsPerMatrix = 16;   // one 4x4 matrix
constexpr std::size_t kLightingByteOffset = kCameraMatrixCount * kFloatsPerMatrix * sizeof(float);
static_assert(kLightingByteOffset == 128);
static_assert(kLightingByteOffset == sizeof(float) * 32, "must match lighting_demo_fixture.cpp's own real offset");
// Plan 0040 M1: 304 -> 2224 (4 -> 64 point lights).
static_assert(kLightingByteOffset + sizeof(atlantis::runtime::FrameLightingData) == 2224,
              "must match the shared Buffer's own real, constructed size");

[[nodiscard]] BootstrapConfig buildTestConfig() {
  BootstrapConfig config;
  config.assetCatalogPath = ATLANTIS_ASSET_CATALOG_PATH;
  config.sceneAsset = atlantis::image_regression::sceneGuidFromDefinition(ATLANTIS_lighting_demo_scene_GUID);
  config.unlitTexturedVertexShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.spv";
  config.unlitTexturedVertexShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.refl.json";
  config.unlitTexturedFragmentShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.spv";
  config.unlitTexturedFragmentShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.refl.json";
  config.litTexturedVertexShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.vert.spv";
  config.litTexturedVertexShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.vert.refl.json";
  config.litTexturedFragmentShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.frag.spv";
  config.litTexturedFragmentShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.frag.refl.json";
  // Plan 0023 Milestone 5: LightingDemoFixture's own further-widened
  // realizePendingMaterials() call requires a real pbrDirectLit* trio
  // too, even though lighting_demo_scene never realizes one.
  config.pbrDirectLitVertexShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.vert.spv";
  config.pbrDirectLitVertexShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.vert.refl.json";
  config.pbrDirectLitFragmentShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.frag.spv";
  config.pbrDirectLitFragmentShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.frag.refl.json";
  // Plan 0027 Milestone 9 (ADR-0072 D-1): the shadow-casting shader pair
  // -- unconditionally required (BootstrapConfig, Milestone 8).
  config.shadowCastVertexShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.spv";
  config.shadowCastVertexShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.refl.json";
  config.shadowCastFragmentShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.frag.spv";
  config.shadowCastFragmentShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.frag.refl.json";
  config.outputTransformUnormVertexShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_UNORM_SHADER_DIR) + "/output_transform_unorm.vert.spv";
  config.outputTransformUnormVertexShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_UNORM_SHADER_DIR) +
      "/output_transform_unorm.vert.refl.json";
  config.outputTransformUnormFragmentShaderSpirvPath =
      std::string(ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_UNORM_SHADER_DIR) + "/output_transform_unorm.frag.spv";
  config.outputTransformUnormFragmentShaderReflectionPath =
      std::string(ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_UNORM_SHADER_DIR) +
      "/output_transform_unorm.frag.refl.json";
  return config;
}

[[nodiscard]] std::array<std::uint8_t, 4> pixelAt(const PixelBuffer& buffer, std::uint32_t x, std::uint32_t y) {
  const std::size_t offset = (static_cast<std::size_t>(y) * buffer.width + x) * 4;
  return {buffer.rgba8[offset], buffer.rgba8[offset + 1], buffer.rgba8[offset + 2], buffer.rgba8[offset + 3]};
}

[[nodiscard]] bool nearBackgroundClearColor(const std::array<std::uint8_t, 4>& pixel) {
  // Plan 0024 Milestone 8: Renderer's scene-linear clear color now
  // passes through the same Reinhard + sRGB OETF output transform as
  // drawn geometry; it is no longer written directly as UNORM bytes.
  const auto encodedByte = [](float linearValue) {
    return static_cast<int>(std::lround(tonemapAndEncodeUnorm(linearValue) * 255.0f));
  };
  const int expectedRedGreen = encodedByte(0.05f);
  const int expectedBlue = encodedByte(0.08f);
  const int tolerance = 6;
  return std::abs(static_cast<int>(pixel[0]) - expectedRedGreen) <= tolerance &&
         std::abs(static_cast<int>(pixel[1]) - expectedRedGreen) <= tolerance &&
         std::abs(static_cast<int>(pixel[2]) - expectedBlue) <= tolerance;
}

[[nodiscard]] double coverageFraction(const PixelBuffer& frame) {
  std::size_t nonBackgroundCount = 0;
  std::size_t sampledCount = 0;
  for (std::uint32_t y = 0; y < frame.height; y += 4) {
    for (std::uint32_t x = 0; x < frame.width; x += 4) {
      ++sampledCount;
      if (!nearBackgroundClearColor(pixelAt(frame, x, y))) ++nonBackgroundCount;
    }
  }
  return sampledCount > 0 ? static_cast<double>(nonBackgroundCount) / static_cast<double>(sampledCount) : 0.0;
}

struct Vec4 {
  float x = 0.0f, y = 0.0f, z = 0.0f, w = 0.0f;
};

// Column-major Mat4 (matches Mat4's own established convention
// throughout scene_extraction.cpp/world.cpp): column c occupies indices
// [c*4, c*4+3].
[[nodiscard]] Vec4 transformVec4(const Mat4& m, const Vec4& v) {
  return {m[0] * v.x + m[4] * v.y + m[8] * v.z + m[12] * v.w, m[1] * v.x + m[5] * v.y + m[9] * v.z + m[13] * v.w,
          m[2] * v.x + m[6] * v.y + m[10] * v.z + m[14] * v.w, m[3] * v.x + m[7] * v.y + m[11] * v.z + m[15] * v.w};
}

[[nodiscard]] Vec4 transformPoint(const Mat4& m, const Vec3& p) {
  return transformVec4(m, Vec4{p.x, p.y, p.z, 1.0f});
}

// ---------------------------------------------------------------------
// Plan 0022 Section M3: shared helpers for the dynamic multi-cycle tests
// below only -- the pre-existing "known cube vertex" TEST_CASE above
// keeps its own inline copy of the identical derivation untouched (this
// file's own V9 requirement: every pre-existing TEST_CASE stays
// byte-for-byte unchanged), so this is a deliberate, disclosed
// duplication of that one, already-established, non-degenerate sample
// point -- not a new, independently-derived one that could introduce a
// second, divergent claim about where on the cube is safe to sample.
// ---------------------------------------------------------------------

struct SamplePoint {
  Vec3 worldPosition;
  Vec3 worldNormal;
};

// Centroid of the near face's own first triangle (index list "5 4 7"),
// minimal_cube.mesh.txt -- see the pre-existing "known cube vertex" test
// above for the full derivation and why this point (not a shared vertex)
// is the only real, discriminating position.
[[nodiscard]] SamplePoint knownCubeSamplePoint() {
  return {{(0.5f - 0.5f - 0.5f) / 3.0f, (-0.5f - 0.5f + 0.5f) / 3.0f, 0.5f},
          {(0.577350269f - 0.577350269f - 0.577350269f) / 3.0f,
           (-0.577350269f - 0.577350269f + 0.577350269f) / 3.0f, 0.577350269f}};
}

// Projects a world-space point through the fixture's own real, current
// active Camera into a screen pixel coordinate -- reuses the real,
// shared extractCameraMatrices() (camera projection math is not any of
// these tests' own subject) rather than reimplementing it a second time.
[[nodiscard]] std::optional<std::pair<std::uint32_t, std::uint32_t>> screenPixelFor(LightingDemoFixture& fixture,
                                                                                     const Vec3& worldPosition) {
  const auto activeCamera = atlantis::runtime::collectActiveCamera(*fixture.scene);
  if (!activeCamera.has_value()) return std::nullopt;
  const auto cameraMatricesResult =
      extractCameraMatrices(activeCamera->worldMatrix, activeCamera->camera.fovYRadians, activeCamera->camera.nearZ,
                             activeCamera->camera.farZ, 1.0f);
  if (cameraMatricesResult.isErr()) return std::nullopt;

  const Vec4 viewPos = transformPoint(cameraMatricesResult.value().view, worldPosition);
  const Vec4 clipPos = transformVec4(cameraMatricesResult.value().projection, viewPos);
  if (clipPos.w == 0.0f) return std::nullopt;
  const float ndcX = clipPos.x / clipPos.w;
  const float ndcY = clipPos.y / clipPos.w;
  const auto screenX = static_cast<std::uint32_t>(
      std::lround((ndcX * 0.5f + 0.5f) * static_cast<float>(kLightingDemoExtentPixels)));
  const auto screenY = static_cast<std::uint32_t>(
      std::lround((ndcY * 0.5f + 0.5f) * static_cast<float>(kLightingDemoExtentPixels)));
  if (screenX >= kLightingDemoExtentPixels || screenY >= kLightingDemoExtentPixels) return std::nullopt;
  return std::make_pair(screenX, screenY);
}

// Sum of a pixel's own three color channels -- a robust, independent
// "overall brightness" proxy: monotonic in each light's own additive
// Lambertian contribution regardless of which channel it lands in,
// without this test file needing to re-derive the exact per-channel
// Lambertian formula for every mutation below (that exact derivation
// already exists, cross-validated, in the pre-existing "known cube
// vertex" test above -- duplicating it for every mutation here would
// itself be a new, unreviewed source of error, not an independent check).
[[nodiscard]] int channelSum(const std::array<std::uint8_t, 4>& pixel) {
  return static_cast<int>(pixel[0]) + static_cast<int>(pixel[1]) + static_cast<int>(pixel[2]);
}

// The scene's own single Directional (or Point) light entity -- returns
// std::nullopt only if lighting_demo_scene's own real, committed content
// ever stops declaring exactly one of each kind (REQUIRE()d by every
// caller below, never silently tolerated).
[[nodiscard]] std::optional<EntityId> findLightByKind(LightingDemoFixture& fixture, LightKind kind) {
  return atlantis::image_regression::findLightByKind(*fixture.scene, kind);
}

// The real scene's own authored Point light position, (0.8, 0.3, 0.5)
// (assets/scenes/lighting_demo.scene.txt), does not illuminate
// knownCubeSamplePoint() at all -- confirmed empirically (not assumed):
// every one of this file's own dynamic Point-light tests that mutated
// the light IN PLACE at its authored position, before this helper
// existed, published byte-for-byte identical pixels before and after,
// regardless of the mutation (color, intensity, moving it further away,
// destroying it, or reparenting it) -- conclusive evidence its own
// Lambertian contribution at that specific sample point is already zero
// (a negative N-dot-L, clamped), not that the dynamic-update path itself
// is broken. Every test below that needs to observe a real Point-light
// effect at the sample point first repositions it here -- the identical
// "close to the sample point, offset along its own surface normal"
// placement the "creating a new Point light" test already independently
// established works -- so its own "before" state already reflects a
// real, non-zero contribution.
void repositionPointLightNearSample(LightingDemoFixture& fixture, const EntityId& pointLight,
                                     const SamplePoint& sample) {
  Transform closeToSample;
  closeToSample.localPosition = {sample.worldPosition.x, sample.worldPosition.y, sample.worldPosition.z + 0.3f};
  // Plan 0051 P9: the baked scene has no hierarchy -- the light (a root
  // node) gets the world matrix the authoring stage would solve.
  atlantis::image_regression::setRootTransform(*fixture.scene, pointLight, closeToSample);
}

}  // namespace

TEST_CASE("Lighting demo fixture renders a non-degenerate frame with real lit-cube coverage",
          "[image_regression][gpu][lighting]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  auto frameResult = renderLightingDemoFrame(fixture);
  REQUIRE(frameResult.isOk());
  const PixelBuffer& frame = frameResult.value();
  REQUIRE(frame.width == kLightingDemoExtentPixels);
  REQUIRE(frame.height == kLightingDemoExtentPixels);

  for (std::uint32_t y = 0; y < frame.height; y += 16) {
    for (std::uint32_t x = 0; x < frame.width; x += 16) {
      CHECK(pixelAt(frame, x, y)[3] == 255);
    }
  }

  CHECK(coverageFraction(frame) > 0.01);
}

TEST_CASE("LightingDemoFixture: World::setLight() before a second render call changes both the published GPU "
          "FrameLightingData bytes and the rendered pixels -- Plan 0022's own corrected, dynamic contract",
          "[image_regression][gpu][lighting]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const PixelBuffer firstPixels = firstResult.value();

  // Snapshot the published FrameLightingData tail bytes (absolute
  // offset 128, 176 bytes) directly from the mapped, host-visible
  // Buffer -- no GPU readback needed.
  const auto* cameraBytes = static_cast<const std::byte*>(fixture.cameraBuffer->mappedData());
  std::array<std::byte, sizeof(FrameLightingData)> bytesAfterFirstRender{};
  std::memcpy(bytesAfterFirstRender.data(), cameraBytes + kLightingByteOffset, bytesAfterFirstRender.size());

  const std::vector<EntityId> lights = atlantis::image_regression::lightEntities(*fixture.scene);
  REQUIRE_FALSE(lights.empty());
  const EntityId targetLight = lights.front();
  const auto originalLightResult = fixture.scene->world.get<Light>(targetLight);
  REQUIRE(originalLightResult.isOk());

  // A drastic, unmistakable mutation -- never anything close to the
  // original value.
  Light mutated = originalLightResult.value();
  mutated.color = {0.0f, 0.0f, 0.0f};
  mutated.intensity = 999.0f;
  REQUIRE(fixture.scene->world.set(targetLight, mutated).isOk());

  // CPU/World state genuinely changed...
  const auto changedLightResult = fixture.scene->world.get<Light>(targetLight);
  REQUIRE(changedLightResult.isOk());
  CHECK(changedLightResult.value().intensity == 999.0f);

  // ...and, unlike Spec 0019's own original one-time-capture contract
  // this Spec 0022/Plan 0022 supersede, the mutation IS reflected: a
  // second render call re-extracts and republishes the complete
  // FrameLightingData from World's own current state, so both the
  // published bytes and the rendered pixels change to reflect it.
  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  CHECK_FALSE(secondResult.value().rgba8 == firstPixels.rgba8);

  std::array<std::byte, sizeof(FrameLightingData)> bytesAfterSecondRender{};
  std::memcpy(bytesAfterSecondRender.data(), cameraBytes + kLightingByteOffset, bytesAfterSecondRender.size());
  CHECK_FALSE(bytesAfterFirstRender == bytesAfterSecondRender);

  // Precisely: the published intensity field for this light's own slot
  // now matches the mutated value, not the original one -- reinterpret
  // the raw snapshot back through the real, shared FrameLightingData
  // layout (never through hand-computed byte offsets, which would risk
  // silently drifting from the real, static_assert-locked layout).
  FrameLightingData publishedLighting{};
  std::memcpy(&publishedLighting, bytesAfterSecondRender.data(), sizeof(FrameLightingData));
  const float publishedIntensity = changedLightResult.value().kind == atlantis::world::LightKind::Directional
                                        ? publishedLighting.directionalLights[0].intensity
                                        : publishedLighting.pointLights[0].intensity;
  CHECK(publishedIntensity == 999.0f);
}

TEST_CASE("LightingDemoFixture: a LitTextured-bound entity given a non-uniformly scaled world transform is drawn, "
          "and one given a degenerate world transform is skipped for that frame only, never scene-load/frame-fatal",
          "[image_regression][gpu][lighting]") {
  // Spec 0067 R2 / ADR-0134 D2 (Plan 0067 M3): Spec 0019 D7's rejected
  // non-uniform scale is drawn now; only a degenerate world 3x3 is skipped.
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();
  auto baselineResult = renderLightingDemoFrame(fixture);
  REQUIRE(baselineResult.isOk());
  const double baselineCoverage = coverageFraction(baselineResult.value());
  REQUIRE(baselineCoverage > 0.01);

  const std::vector<EntityId> renderables = atlantis::image_regression::renderableEntities(*fixture.scene);
  REQUIRE(renderables.size() == 1);
  const EntityId litEntity = renderables.front();
  auto transformResult = fixture.scene->world.get<Transform>(litEntity);
  REQUIRE(transformResult.isOk());

  Transform nonUniform = transformResult.value();
  nonUniform.localScale = {2.0f, 1.0f, 1.0f};  // non-uniform scale -- D7's own formerly rejected case
  atlantis::image_regression::setRootTransform(*fixture.scene, litEntity, nonUniform);
  auto nonUniformResult = renderLightingDemoFrame(fixture);
  REQUIRE(nonUniformResult.isOk());
  // Drawn, and twice as wide as the baseline cube.
  CHECK(coverageFraction(nonUniformResult.value()) > baselineCoverage);

  Transform degenerate = transformResult.value();
  degenerate.localScale = {2.0f, 1.0f, 0.0f};  // a zero column -- no normal direction exists
  atlantis::image_regression::setRootTransform(*fixture.scene, litEntity, degenerate);
  auto degenerateResult = renderLightingDemoFrame(fixture);
  REQUIRE(degenerateResult.isOk());  // never scene-load/frame-fatal -- a recoverable, per-entity skip
  // The cube is completely absent -- this scene's own single Renderable
  // was the only entity ever eligible to draw, and it was skipped.
  CHECK(coverageFraction(degenerateResult.value()) == 0.0);
}

TEST_CASE("LightingDemoFixture: under a non-uniform scale, a captured pixel matches computeLambertianDiffuse() at the "
          "analytic normal (the inverse transpose), not at the world matrix's own transform of the normal",
          "[image_regression][gpu][lighting]") {
  // Spec 0067 R1 / ADR-0134 D1 (Plan 0067 M3): the lit shaders transform
  // normals by the world 3x3's cofactor. Checked here against the analytic
  // inverse transpose, with the "known cube vertex" test's own derivation
  // (sample point, texture average, tone mapping) at a scaled cube.
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const std::vector<EntityId> renderables = atlantis::image_regression::renderableEntities(*fixture.scene);
  REQUIRE(renderables.size() == 1);
  const EntityId litEntity = renderables.front();
  auto transformResult = fixture.scene->world.get<Transform>(litEntity);
  REQUIRE(transformResult.isOk());
  Transform scaled = transformResult.value();
  // The cube's authored transform is the identity, so its world 3x3 below
  // is exactly diag(scale).
  REQUIRE(scaled.localPosition.x == 0.0f);
  REQUIRE(scaled.localPosition.y == 0.0f);
  REQUIRE(scaled.localPosition.z == 0.0f);
  REQUIRE(scaled.localEulerAnglesRadians.x == 0.0f);
  REQUIRE(scaled.localEulerAnglesRadians.y == 0.0f);
  REQUIRE(scaled.localEulerAnglesRadians.z == 0.0f);
  const Vec3 scale{1.0f, 1.0f, 0.25f};
  scaled.localScale = {scale.x, scale.y, scale.z};
  atlantis::image_regression::setRootTransform(*fixture.scene, litEntity, scaled);

  const SamplePoint local = knownCubeSamplePoint();
  const Vec3 worldPosition{local.worldPosition.x * scale.x, local.worldPosition.y * scale.y,
                           local.worldPosition.z * scale.z};
  const auto normalized = [](const Vec3& v) {
    const float length = std::sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
    return Vec3{v.x / length, v.y / length, v.z / length};
  };
  // diag(s)'s inverse transpose is diag(1/s): the analytic normal. The
  // shaders before Spec 0067 took mul((float3x3)objectToWorld, n): diag(s) n.
  const Vec3 analyticNormal = normalized(
      {local.worldNormal.x / scale.x, local.worldNormal.y / scale.y, local.worldNormal.z / scale.z});
  const Vec3 directNormal = normalized(
      {local.worldNormal.x * scale.x, local.worldNormal.y * scale.y, local.worldNormal.z * scale.z});

  // The scene's Directional light lies within about 18 degrees of the
  // unscaled normal, where the cosine is too flat to tell the two normals
  // apart. Aimed along -analyticNormal instead (N.L = 1 there), it lights
  // the two candidates (about 55 degrees apart) most differently. The
  // expected colors below come from the scene's own extracted lights, so a
  // misaimed light fails the discrimination check, not the comparison.
  const auto directional = findLightByKind(fixture, LightKind::Directional);
  REQUIRE(directional.has_value());
  Transform aimed;
  aimed.localEulerAnglesRadians = {std::asin(-analyticNormal.y), std::atan2(analyticNormal.x, analyticNormal.z),
                                   0.0f};
  atlantis::image_regression::setRootTransform(*fixture.scene, *directional, aimed);

  auto renderResult = renderLightingDemoFrame(fixture);
  REQUIRE(renderResult.isOk());
  const PixelBuffer& frame = renderResult.value();

  const auto screen = screenPixelFor(fixture, worldPosition);
  REQUIRE(screen.has_value());

  const std::vector<LightExtractionInput> lightInputs = atlantis::runtime::collectLights(*fixture.scene);
  const auto lightingResult = extractFrameLightingData(lightInputs);
  REQUIRE(lightingResult.isOk());

  // texColor: the bilinear+repeat sample at UV (0,0), the average of the
  // texture's four corner texels -- the "known cube vertex" test's own
  // derivation.
  REQUIRE(fixture.materialDataMap.size() == 1);
  const auto textureIt = fixture.textureDataMap.find(fixture.materialDataMap.begin()->second.textureAsset);
  REQUIRE(textureIt != fixture.textureDataMap.end());
  const auto& textureData = textureIt->second;
  REQUIRE(textureData.width > 0);
  REQUIRE(textureData.height > 0);
  const auto texelAt = [&](std::uint32_t x, std::uint32_t y) -> std::array<float, 4> {
    const std::size_t offset = (static_cast<std::size_t>(y) * textureData.width + x) * 4;
    return {textureData.pixelBytes[offset] / 255.0f, textureData.pixelBytes[offset + 1] / 255.0f,
            textureData.pixelBytes[offset + 2] / 255.0f, textureData.pixelBytes[offset + 3] / 255.0f};
  };
  const auto c00 = texelAt(0, 0);
  const auto c10 = texelAt(textureData.width - 1, 0);
  const auto c01 = texelAt(0, textureData.height - 1);
  const auto c11 = texelAt(textureData.width - 1, textureData.height - 1);
  const Vec3 texColor{(c00[0] + c10[0] + c01[0] + c11[0]) * 0.25f, (c00[1] + c10[1] + c01[1] + c11[1]) * 0.25f,
                      (c00[2] + c10[2] + c01[2] + c11[2]) * 0.25f};

  const auto expectedRgb = [&](const Vec3& normal) {
    const Vec3 accumulated = computeLambertianDiffuse(worldPosition, normal, lightingResult.value());
    const auto outputByte = [](float linearValue) {
      return static_cast<int>(std::lround(tonemapAndEncodeUnorm(linearValue) * 255.0f));
    };
    return std::array<int, 3>{outputByte(texColor.x * accumulated.x), outputByte(texColor.y * accumulated.y),
                              outputByte(texColor.z * accumulated.z)};
  };
  const auto maxChannelDifference = [](const std::array<int, 3>& a, const std::array<int, 3>& b) {
    return std::max({std::abs(a[0] - b[0]), std::abs(a[1] - b[1]), std::abs(a[2] - b[2])});
  };
  const std::array<int, 3> analytic = expectedRgb(analyticNormal);
  const std::array<int, 3> direct = expectedRgb(directNormal);
  const auto pixel = pixelAt(frame, screen->first, screen->second);
  const std::array<int, 3> actual{pixel[0], pixel[1], pixel[2]};
  INFO("actual " << actual[0] << " " << actual[1] << " " << actual[2] << "; analytic " << analytic[0] << " "
                 << analytic[1] << " " << analytic[2] << "; direct " << direct[0] << " " << direct[1] << " "
                 << direct[2]);

  // The "known cube vertex" test's own disclosed tolerance. The scale is
  // chosen so the two candidate normals' colors lie more than twice that
  // apart, so the check can tell them apart.
  constexpr int kTolerancePerChannel = 12;
  REQUIRE(maxChannelDifference(analytic, direct) > 2 * kTolerancePerChannel);
  CHECK(maxChannelDifference(actual, analytic) <= kTolerancePerChannel);
  CHECK(maxChannelDifference(actual, direct) > kTolerancePerChannel);
}

TEST_CASE("LightingDemoFixture: realizing the LitTextured material via the wrong MaterialKind (as if "
          "UnlitTextured) produces a visibly, meaningfully different result from the correctly-dispatched case",
          "[image_regression][gpu][lighting]") {
  auto correctFixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(correctFixtureResult.isOk());
  LightingDemoFixture& correctFixture = correctFixtureResult.value();
  auto correctRenderResult = renderLightingDemoFrame(correctFixture);
  REQUIRE(correctRenderResult.isOk());
  const PixelBuffer correctPixels = correctRenderResult.value();

  auto wrongFixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(wrongFixtureResult.isOk());
  LightingDemoFixture& wrongFixture = wrongFixtureResult.value();
  // Deliberate, test-only misconfiguration: force every material's own
  // materialDataMap entry to report UnlitTextured, so selectShaderPair()
  // (material_realization.cpp) dispatches the WRONG shader pair for
  // what is really a LitTextured-authored material.
  for (auto& [id, data] : wrongFixture.materialDataMap) {
    data.kind = atlantis::asset_system::MaterialKind::UnlitTextured;
  }
  auto wrongRenderResult = renderLightingDemoFrame(wrongFixture);
  REQUIRE(wrongRenderResult.isOk());
  const PixelBuffer wrongPixels = wrongRenderResult.value();

  const auto report = compareBuffers(correctPixels, wrongPixels);
  CHECK_FALSE(report.passed);
  // A real, meaningfully different result, not merely a rounding/AA
  // difference (which compareBuffers()'s own zero-tolerance ADR-0042
  // budget would already catch on its own): the unlit-dispatched cube
  // ignores lighting entirely (flat, unmodulated texture color) while
  // the correctly-dispatched cube is modulated by the real Lambertian
  // accumulation -- a real, large per-channel difference on the cube's
  // own lit surface.
  CHECK(report.maxChannelDiff > 20);
}

TEST_CASE("LightingDemoFixture: a captured pixel at a known cube vertex matches computeLambertianDiffuse()'s own "
          "independently-computed expected lit color, within a disclosed tolerance",
          "[image_regression][gpu][lighting]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  auto renderResult = renderLightingDemoFrame(fixture);
  REQUIRE(renderResult.isOk());
  const PixelBuffer& frame = renderResult.value();

  // The scene's own real, fixed values (assets/scenes/lighting_demo.scene.txt):
  // the cube (node 1) has an identity world matrix (position/rotation
  // zero, scale one), so a point interior to one of its own triangles
  // (assets/meshes/minimal_cube.mesh.txt) computed in local space is
  // also its own world-space value, unmodified by this test.
  // Deliberately NOT a vertex position: a shared cube corner sits
  // exactly on a silhouette/triangle-edge boundary, where a
  // hand-computed screen pixel can legitimately land just outside the
  // real rasterized triangle (confirmed by an earlier attempt at this
  // exact test, which sampled the untouched background there). The
  // centroid of the near face's own first triangle (index list
  // "5 4 7") is a point strictly interior to a real, single triangle --
  // never an edge/corner case -- so its own barycentric-interpolated
  // normal is exactly the unweighted average of that triangle's three
  // vertex normals (barycentric coordinates (1/3, 1/3, 1/3)):
  // v5=(0.5,-0.5,0.5)/n5=(0.577350269,-0.577350269,0.577350269),
  // v4=(-0.5,-0.5,0.5)/n4=(-0.577350269,-0.577350269,0.577350269),
  // v7=(-0.5,0.5,0.5)/n7=(-0.577350269,0.577350269,0.577350269).
  const Vec3 worldPosition{(0.5f - 0.5f - 0.5f) / 3.0f, (-0.5f - 0.5f + 0.5f) / 3.0f, 0.5f};
  const Vec3 worldNormal{(0.577350269f - 0.577350269f - 0.577350269f) / 3.0f,
                          (-0.577350269f - 0.577350269f + 0.577350269f) / 3.0f, 0.577350269f};

  const auto activeCamera = atlantis::runtime::collectActiveCamera(*fixture.scene);
  REQUIRE(activeCamera.has_value());
  // The real, shared extractCameraMatrices() -- camera projection math
  // is not this Plan's own cross-validation subject (ADR-0051/Plan
  // 0014 already establish it); calling it here is legitimate reuse,
  // not a shortcut around the lighting-math cross-check below.
  const auto cameraMatricesResult =
      extractCameraMatrices(activeCamera->worldMatrix, activeCamera->camera.fovYRadians, activeCamera->camera.nearZ,
                             activeCamera->camera.farZ, 1.0f);
  REQUIRE(cameraMatricesResult.isOk());

  const Vec4 viewPos = transformPoint(cameraMatricesResult.value().view, worldPosition);
  const Vec4 clipPos = transformVec4(cameraMatricesResult.value().projection, viewPos);
  REQUIRE(clipPos.w != 0.0f);
  const float ndcX = clipPos.x / clipPos.w;
  const float ndcY = clipPos.y / clipPos.w;
  const auto screenX = static_cast<std::uint32_t>(
      std::lround((ndcX * 0.5f + 0.5f) * static_cast<float>(kLightingDemoExtentPixels)));
  const auto screenY = static_cast<std::uint32_t>(
      std::lround((ndcY * 0.5f + 0.5f) * static_cast<float>(kLightingDemoExtentPixels)));
  REQUIRE(screenX < kLightingDemoExtentPixels);
  REQUIRE(screenY < kLightingDemoExtentPixels);

  // The real light parameters, extracted via the real, shared
  // extractFrameLightingData() -- called here (never reimplemented) to
  // build the expected FrameLightingData this pixel's own lighting is
  // computed from.
  const std::vector<LightExtractionInput> lightInputs = atlantis::runtime::collectLights(*fixture.scene);
  const auto lightingResult = extractFrameLightingData(lightInputs);
  REQUIRE(lightingResult.isOk());

  // texColor: the real, Vulkan-standard bilinear+repeat sample at
  // UV (0,0) -- exactly the average of the texture's own four corner
  // texels (a well-defined consequence of linear filtering + repeat
  // addressing sampled exactly at a texel-grid corner: fx = fy = 0.5,
  // blending texel(W-1,H-1)/texel(0,H-1)/texel(W-1,0)/texel(0,0) at
  // equal 0.25 weights). Every vertex on minimal_cube shares the
  // identical deterministic UV placeholder (0,0) -- assets/CMakeLists.txt's
  // own comment. Read directly from the real, Phase-1-loaded
  // TextureAssetData, never re-decoded from the PNG file.
  REQUIRE(fixture.materialDataMap.size() == 1);
  const auto textureAssetId = fixture.materialDataMap.begin()->second.textureAsset;
  const auto textureIt = fixture.textureDataMap.find(textureAssetId);
  REQUIRE(textureIt != fixture.textureDataMap.end());
  const auto& textureData = textureIt->second;
  REQUIRE(textureData.width > 0);
  REQUIRE(textureData.height > 0);
  const auto texelAt = [&](std::uint32_t x, std::uint32_t y) -> std::array<float, 4> {
    const std::size_t offset = (static_cast<std::size_t>(y) * textureData.width + x) * 4;
    return {textureData.pixelBytes[offset] / 255.0f, textureData.pixelBytes[offset + 1] / 255.0f,
            textureData.pixelBytes[offset + 2] / 255.0f, textureData.pixelBytes[offset + 3] / 255.0f};
  };
  const auto c00 = texelAt(0, 0);
  const auto c10 = texelAt(textureData.width - 1, 0);
  const auto c01 = texelAt(0, textureData.height - 1);
  const auto c11 = texelAt(textureData.width - 1, textureData.height - 1);
  const Vec3 texColor{(c00[0] + c10[0] + c01[0] + c11[0]) * 0.25f, (c00[1] + c10[1] + c01[1] + c11[1]) * 0.25f,
                       (c00[2] + c10[2] + c01[2] + c11[2]) * 0.25f};

  const Vec3 accumulated = computeLambertianDiffuse(worldPosition, worldNormal, lightingResult.value());
  // Plan 0024 Milestone 8: lit_textured now produces scene-linear HDR;
  // the final UNORM target receives Reinhard tone-mapping followed by
  // the output-transform shader's exact sRGB OETF.
  const auto outputByte = [](float linearValue) {
    return static_cast<std::uint8_t>(std::lround(tonemapAndEncodeUnorm(linearValue) * 255.0f));
  };
  const std::array<std::uint8_t, 3> expectedRgb{
      outputByte(texColor.x * accumulated.x), outputByte(texColor.y * accumulated.y),
      outputByte(texColor.z * accumulated.z)};

  const auto actualPixel = pixelAt(frame, screenX, screenY);
  // A disclosed tolerance -- GPU-side float execution, triangle-
  // rasterization-boundary-adjacent sampling, and this point sitting
  // exactly at a shared-vertex-normal corner (three triangles meet
  // here) are none of them required to be bit-identical to this
  // CPU-computed reference.
  constexpr int kTolerancePerChannel = 12;
  CHECK(std::abs(static_cast<int>(actualPixel[0]) - static_cast<int>(expectedRgb[0])) <= kTolerancePerChannel);
  CHECK(std::abs(static_cast<int>(actualPixel[1]) - static_cast<int>(expectedRgb[1])) <= kTolerancePerChannel);
  CHECK(std::abs(static_cast<int>(actualPixel[2]) - static_cast<int>(expectedRgb[2])) <= kTolerancePerChannel);
}

TEST_CASE("LightingDemoFixture: repeated render cycles against the same fixture succeed independently",
          "[image_regression][gpu][lighting]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());

  CHECK(firstResult.value().rgba8 == secondResult.value().rgba8);
  CHECK(fixture.materialResourceMap.size() == 1);
}

// ---------------------------------------------------------------------
// Plan 0022 Section M3: multi-cycle dynamic Lighting verification, all
// against the same LightingDemoFixture -- each test below changes
// exactly one real source of Lighting change (never a bare
// "bufferA != bufferB" catch-all) and checks a hand-derived,
// independently-reasoned-about direction/magnitude at the fixture's own
// established, non-degenerate sample point, never a value obtained by
// calling extractFrameLightingData()/computeLambertianDiffuse() to
// generate its own "expected" side.
// ---------------------------------------------------------------------

TEST_CASE("LightingDemoFixture: rotating the Directional light to face away from the known sample point "
          "strictly darkens it on the next render cycle -- covers both 'direction change' and 'Directional "
          "local transform change'",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const SamplePoint sample = knownCubeSamplePoint();

  // screenPixelFor() must run after the first renderLightingDemoFrame()
  // call, not before: the active Camera's own cachedWorldMatrix is only
  // valid once World::updateTransforms() has run at least once (it
  // defaults to identity otherwise, per World's own documented
  // contract), and updateTransforms() only ever runs inside
  // renderLightingDemoFrame() itself -- never during
  // setUpLightingDemoFixture().
  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const auto pixelCoord = screenPixelFor(fixture, sample.worldPosition);
  REQUIRE(pixelCoord.has_value());
  const int brightnessBefore =
      channelSum(pixelAt(firstResult.value(), pixelCoord->first, pixelCoord->second));

  const auto directionalLight = findLightByKind(fixture, LightKind::Directional);
  REQUIRE(directionalLight.has_value());
  const auto originalTransformResult = fixture.scene->world.get<Transform>(*directionalLight);
  REQUIRE(originalTransformResult.isOk());

  // yaw + pi negates the extracted direction vector exactly (Spec 0019
  // D2's own -column2 formula: Ry(yaw + pi) = Ry(yaw) * Ry(pi), and
  // Ry(pi) maps local +Z to local -Z) -- the identical, already-
  // independently-verified mutation the pre-existing "deliberate
  // Directional light direction-sign error" golden negative test above
  // already uses, applied here at runtime via setLocalTransform() rather
  // than by re-cooking a scene. A light now facing directly away from a
  // surface it previously illuminated can only ever contribute zero to
  // that surface's own Lambertian accumulation (N-dot-L clamped to zero)
  // -- so the total contribution at this sample point can only drop.
  Transform rotated = originalTransformResult.value();
  rotated.localEulerAnglesRadians.y += 3.14159265f;
  atlantis::image_regression::setRootTransform(*fixture.scene, *directionalLight, rotated);

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  const int brightnessAfter =
      channelSum(pixelAt(secondResult.value(), pixelCoord->first, pixelCoord->second));

  CHECK(brightnessAfter < brightnessBefore);
}

TEST_CASE("LightingDemoFixture: shifting the Directional light's own color toward pure red changes the "
          "sample pixel's own red-channel share",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const SamplePoint sample = knownCubeSamplePoint();

  // screenPixelFor() must run after the first renderLightingDemoFrame()
  // call, not before: the active Camera's own cachedWorldMatrix is only
  // valid once World::updateTransforms() has run at least once (it
  // defaults to identity otherwise, per World's own documented
  // contract), and updateTransforms() only ever runs inside
  // renderLightingDemoFrame() itself -- never during
  // setUpLightingDemoFixture().
  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const auto pixelCoord = screenPixelFor(fixture, sample.worldPosition);
  REQUIRE(pixelCoord.has_value());
  const auto pixelBefore = pixelAt(firstResult.value(), pixelCoord->first, pixelCoord->second);
  const float redShareBefore =
      static_cast<float>(pixelBefore[0]) / static_cast<float>(std::max(1, channelSum(pixelBefore)));

  const auto directionalLight = findLightByKind(fixture, LightKind::Directional);
  REQUIRE(directionalLight.has_value());
  const auto originalLightResult = fixture.scene->world.get<Light>(*directionalLight);
  REQUIRE(originalLightResult.isOk());

  // Pure red -- intensity and direction untouched (isolating this test to
  // color alone). Lambertian accumulation multiplies this light's own
  // contribution by its own color channel-wise, so its red channel's own
  // share of this light's contribution can only grow relative to the
  // original (0.6, 0.7, 1.0) color, which itself is blue-leaning, not
  // red-leaning -- true at any fixed intensity, not only a boosted one.
  Light red = originalLightResult.value();
  red.color = {1.0f, 0.0f, 0.0f};
  REQUIRE(fixture.scene->world.set(*directionalLight, red).isOk());

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  const auto pixelAfter = pixelAt(secondResult.value(), pixelCoord->first, pixelCoord->second);
  const float redShareAfter =
      static_cast<float>(pixelAfter[0]) / static_cast<float>(std::max(1, channelSum(pixelAfter)));

  CHECK(redShareAfter > redShareBefore);
}

TEST_CASE("LightingDemoFixture: increasing the Directional light's own intensity strictly brightens the "
          "known sample pixel on the next render cycle",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const SamplePoint sample = knownCubeSamplePoint();

  // screenPixelFor() must run after the first renderLightingDemoFrame()
  // call, not before: the active Camera's own cachedWorldMatrix is only
  // valid once World::updateTransforms() has run at least once (it
  // defaults to identity otherwise, per World's own documented
  // contract), and updateTransforms() only ever runs inside
  // renderLightingDemoFrame() itself -- never during
  // setUpLightingDemoFixture().
  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const auto pixelCoord = screenPixelFor(fixture, sample.worldPosition);
  REQUIRE(pixelCoord.has_value());
  const int brightnessBefore =
      channelSum(pixelAt(firstResult.value(), pixelCoord->first, pixelCoord->second));

  const auto directionalLight = findLightByKind(fixture, LightKind::Directional);
  REQUIRE(directionalLight.has_value());
  const auto originalLightResult = fixture.scene->world.get<Light>(*directionalLight);
  REQUIRE(originalLightResult.isOk());

  Light brighter = originalLightResult.value();
  brighter.intensity *= 4.0f;  // a large, unmistakable increase
  REQUIRE(fixture.scene->world.set(*directionalLight, brighter).isOk());

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  const int brightnessAfter =
      channelSum(pixelAt(secondResult.value(), pixelCoord->first, pixelCoord->second));

  CHECK(brightnessAfter > brightnessBefore);
}

TEST_CASE("LightingDemoFixture: moving the Point light far from the sample point strictly darkens it on the "
          "next render cycle -- covers both 'position/attenuation change' and 'Point local transform change'",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const SamplePoint sample = knownCubeSamplePoint();
  const auto pointLight = findLightByKind(fixture, LightKind::Point);
  REQUIRE(pointLight.has_value());
  repositionPointLightNearSample(fixture, *pointLight, sample);

  // screenPixelFor() must run after the first renderLightingDemoFrame()
  // call, not before: the active Camera's own cachedWorldMatrix is only
  // valid once World::updateTransforms() has run at least once (it
  // defaults to identity otherwise, per World's own documented
  // contract), and updateTransforms() only ever runs inside
  // renderLightingDemoFrame() itself -- never during
  // setUpLightingDemoFixture(). The repositioning above happens before
  // this first call, so this "before" snapshot already reflects the
  // repositioned light's own real contribution.
  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const auto pixelCoord = screenPixelFor(fixture, sample.worldPosition);
  REQUIRE(pixelCoord.has_value());
  const int brightnessBefore =
      channelSum(pixelAt(firstResult.value(), pixelCoord->first, pixelCoord->second));

  // The repositioned light's own range is unchanged (2.5, the real
  // scene's own authored value) -- moving it 100 units away puts it far
  // outside that range at this sample point, so lit_textured.slang's own
  // clamp(1 - dist/range, 0, 1) attenuation formula (Plan 0019 Section
  // P11, mirrored exactly by computeLambertianDiffuse()) clamps its own
  // contribution to exactly zero.
  Transform farAway;
  farAway.localPosition = {100.0f, 100.0f, 100.0f};
  atlantis::image_regression::setRootTransform(*fixture.scene, *pointLight, farAway);

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  const int brightnessAfter =
      channelSum(pixelAt(secondResult.value(), pixelCoord->first, pixelCoord->second));

  CHECK(brightnessAfter < brightnessBefore);
}

TEST_CASE("LightingDemoFixture: shifting the Point light's own color toward pure green changes the sample "
          "pixel's own green-channel share",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const SamplePoint sample = knownCubeSamplePoint();
  const auto pointLight = findLightByKind(fixture, LightKind::Point);
  REQUIRE(pointLight.has_value());
  repositionPointLightNearSample(fixture, *pointLight, sample);

  // screenPixelFor() must run after the first renderLightingDemoFrame()
  // call, not before: the active Camera's own cachedWorldMatrix is only
  // valid once World::updateTransforms() has run at least once (it
  // defaults to identity otherwise, per World's own documented
  // contract), and updateTransforms() only ever runs inside
  // renderLightingDemoFrame() itself -- never during
  // setUpLightingDemoFixture(). The repositioning above happens before
  // this first call, so this "before" snapshot already reflects the
  // repositioned light's own real (still red-leaning, unmutated color)
  // contribution.
  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const auto pixelCoord = screenPixelFor(fixture, sample.worldPosition);
  REQUIRE(pixelCoord.has_value());
  const auto pixelBefore = pixelAt(firstResult.value(), pixelCoord->first, pixelCoord->second);
  const float greenShareBefore =
      static_cast<float>(pixelBefore[1]) / static_cast<float>(std::max(1, channelSum(pixelBefore)));

  const auto originalLightResult = fixture.scene->world.get<Light>(*pointLight);
  REQUIRE(originalLightResult.isOk());

  // Pure green -- intensity and position untouched (isolating this test
  // to color alone). The real scene's own Point color (1.0, 0.6, 0.3) is
  // red-leaning, not green-leaning, so the green channel's own share can
  // only grow, true at any fixed intensity/position.
  Light green = originalLightResult.value();
  green.color = {0.0f, 1.0f, 0.0f};
  REQUIRE(fixture.scene->world.set(*pointLight, green).isOk());

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  const auto pixelAfter = pixelAt(secondResult.value(), pixelCoord->first, pixelCoord->second);
  const float greenShareAfter =
      static_cast<float>(pixelAfter[1]) / static_cast<float>(std::max(1, channelSum(pixelAfter)));

  CHECK(greenShareAfter > greenShareBefore);
}

TEST_CASE("LightingDemoFixture: increasing the Point light's own intensity strictly brightens the known "
          "sample pixel on the next render cycle",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const SamplePoint sample = knownCubeSamplePoint();
  const auto pointLight = findLightByKind(fixture, LightKind::Point);
  REQUIRE(pointLight.has_value());
  repositionPointLightNearSample(fixture, *pointLight, sample);

  // Also dim the light before the first render -- at this close range
  // (0.3 units away), the real scene's own authored intensity (3.0)
  // already saturates every channel to 255, leaving no headroom for a
  // further increase to ever register as "brighter" (255 clamped stays
  // 255 regardless of how much more intensity is added). A dim starting
  // point leaves that headroom.
  const auto dimLightResult = fixture.scene->world.get<Light>(*pointLight);
  REQUIRE(dimLightResult.isOk());
  Light dim = dimLightResult.value();
  dim.intensity = 0.4f;
  REQUIRE(fixture.scene->world.set(*pointLight, dim).isOk());

  // screenPixelFor() must run after the first renderLightingDemoFrame()
  // call, not before: the active Camera's own cachedWorldMatrix is only
  // valid once World::updateTransforms() has run at least once (it
  // defaults to identity otherwise, per World's own documented
  // contract), and updateTransforms() only ever runs inside
  // renderLightingDemoFrame() itself -- never during
  // setUpLightingDemoFixture(). The repositioning/dimming above happens
  // before this first call, so this "before" snapshot already reflects
  // the repositioned, dimmed light's own real, non-saturated contribution.
  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const auto pixelCoord = screenPixelFor(fixture, sample.worldPosition);
  REQUIRE(pixelCoord.has_value());
  const int brightnessBefore =
      channelSum(pixelAt(firstResult.value(), pixelCoord->first, pixelCoord->second));
  REQUIRE(brightnessBefore < 765);  // not already saturated -- real headroom exists to show an increase

  Light brighter = dim;
  brighter.intensity = 5.0f;
  REQUIRE(fixture.scene->world.set(*pointLight, brighter).isOk());

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  const int brightnessAfter =
      channelSum(pixelAt(secondResult.value(), pixelCoord->first, pixelCoord->second));

  CHECK(brightnessAfter > brightnessBefore);
}

// Plan 0051 ruling J5: the former "reparenting the Point light under a new
// entity" case is deleted -- it exercised local-Transform/parent edits of the
// live World reaching the next frame, the Spec 0022 clause ADR-0102 / Spec
// 0051 supersede (Spec 0022 Correction 2026-10-06). "moving the Point light
// far from the sample point" above keeps covering a world-matrix change.

TEST_CASE("LightingDemoFixture: creating a new Point light near the sample point brightens it on the next "
          "render cycle, and the CPU-visible pointLightCount increases",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const SamplePoint sample = knownCubeSamplePoint();

  // screenPixelFor() must run after the first renderLightingDemoFrame()
  // call, not before: the active Camera's own cachedWorldMatrix is only
  // valid once World::updateTransforms() has run at least once (it
  // defaults to identity otherwise, per World's own documented
  // contract), and updateTransforms() only ever runs inside
  // renderLightingDemoFrame() itself -- never during
  // setUpLightingDemoFixture().
  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const auto pixelCoord = screenPixelFor(fixture, sample.worldPosition);
  REQUIRE(pixelCoord.has_value());
  const int brightnessBefore =
      channelSum(pixelAt(firstResult.value(), pixelCoord->first, pixelCoord->second));
  const auto* cameraBytesBefore = static_cast<const std::byte*>(fixture.cameraBuffer->mappedData());
  FrameLightingData lightingBefore{};
  std::memcpy(&lightingBefore, cameraBytesBefore + kLightingByteOffset, sizeof(FrameLightingData));
  REQUIRE(lightingBefore.pointLightCount == 1);

  // Plan 0051 P9: a new entity on the baked Runtime World, its components
  // added (the ECS's add(), not World's set*() on an implicit record).
  const EntityId newLight = fixture.scene->world.createEntity();
  Transform closeToSample;
  closeToSample.localPosition = {sample.worldPosition.x, sample.worldPosition.y, sample.worldPosition.z + 0.3f};
  REQUIRE(fixture.scene->world.add(newLight, closeToSample).isOk());
  REQUIRE(fixture.scene->world.add(newLight, atlantis::image_regression::solveWorldMatrix(closeToSample)).isOk());
  Light brightPointLight;
  brightPointLight.kind = LightKind::Point;
  brightPointLight.color = {1.0f, 1.0f, 1.0f};
  brightPointLight.intensity = 5.0f;
  brightPointLight.range = 3.0f;
  REQUIRE(fixture.scene->world.add(newLight, brightPointLight).isOk());

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  const int brightnessAfter =
      channelSum(pixelAt(secondResult.value(), pixelCoord->first, pixelCoord->second));
  CHECK(brightnessAfter > brightnessBefore);

  const auto* cameraBytesAfter = static_cast<const std::byte*>(fixture.cameraBuffer->mappedData());
  FrameLightingData lightingAfter{};
  std::memcpy(&lightingAfter, cameraBytesAfter + kLightingByteOffset, sizeof(FrameLightingData));
  CHECK(lightingAfter.pointLightCount == 2);
}

TEST_CASE("LightingDemoFixture: destroying the scene's own Point light entity darkens the sample point on "
          "the next render cycle, and the CPU-visible pointLightCount decreases with the freed slot zeroed",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  const SamplePoint sample = knownCubeSamplePoint();
  const auto pointLight = findLightByKind(fixture, LightKind::Point);
  REQUIRE(pointLight.has_value());
  repositionPointLightNearSample(fixture, *pointLight, sample);

  // screenPixelFor() must run after the first renderLightingDemoFrame()
  // call, not before: the active Camera's own cachedWorldMatrix is only
  // valid once World::updateTransforms() has run at least once (it
  // defaults to identity otherwise, per World's own documented
  // contract), and updateTransforms() only ever runs inside
  // renderLightingDemoFrame() itself -- never during
  // setUpLightingDemoFixture(). The repositioning above happens before
  // this first call, so this "before" snapshot already reflects the
  // repositioned light's own real contribution.
  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());
  const auto pixelCoord = screenPixelFor(fixture, sample.worldPosition);
  REQUIRE(pixelCoord.has_value());
  const int brightnessBefore =
      channelSum(pixelAt(firstResult.value(), pixelCoord->first, pixelCoord->second));

  REQUIRE(fixture.scene->world.destroyEntity(*pointLight).isOk());

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());
  const int brightnessAfter =
      channelSum(pixelAt(secondResult.value(), pixelCoord->first, pixelCoord->second));
  CHECK(brightnessAfter < brightnessBefore);

  const auto* cameraBytesAfter = static_cast<const std::byte*>(fixture.cameraBuffer->mappedData());
  FrameLightingData lightingAfter{};
  std::memcpy(&lightingAfter, cameraBytesAfter + kLightingByteOffset, sizeof(FrameLightingData));
  CHECK(lightingAfter.directionalLightCount == 1);  // the Directional light is untouched
  CHECK(lightingAfter.pointLightCount == 0);
  // The now-unused slot 0 (this scene's only Point light occupied it) is
  // fully zeroed -- extractFrameLightingData() value-initializes a fresh
  // result every call, so a destroyed light's own prior slot never
  // carries over stale bytes into a later frame.
  CHECK(lightingAfter.pointLights[0].position[0] == 0.0f);
  CHECK(lightingAfter.pointLights[0].position[1] == 0.0f);
  CHECK(lightingAfter.pointLights[0].position[2] == 0.0f);
  CHECK(lightingAfter.pointLights[0].intensity == 0.0f);
}

TEST_CASE("LightingDemoFixture: two setLight() calls against the same entity before one render call publish "
          "only the final value",
          "[image_regression][gpu][lighting][dynamic]") {
  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  auto firstResult = renderLightingDemoFrame(fixture);
  REQUIRE(firstResult.isOk());

  const auto directionalLight = findLightByKind(fixture, LightKind::Directional);
  REQUIRE(directionalLight.has_value());
  const auto originalLightResult = fixture.scene->world.get<Light>(*directionalLight);
  REQUIRE(originalLightResult.isOk());

  Light intermediate = originalLightResult.value();
  intermediate.intensity = 111.0f;
  REQUIRE(fixture.scene->world.set(*directionalLight, intermediate).isOk());
  Light final_ = originalLightResult.value();
  final_.intensity = 222.0f;
  REQUIRE(fixture.scene->world.set(*directionalLight, final_).isOk());

  auto secondResult = renderLightingDemoFrame(fixture);
  REQUIRE(secondResult.isOk());

  const auto* cameraBytesAfter = static_cast<const std::byte*>(fixture.cameraBuffer->mappedData());
  FrameLightingData lightingAfter{};
  std::memcpy(&lightingAfter, cameraBytesAfter + kLightingByteOffset, sizeof(FrameLightingData));
  CHECK(lightingAfter.directionalLights[0].intensity == 222.0f);
}

// ---------------------------------------------------------------------
// Plan 0019 Milestone 10b: the golden itself, captured on this Plan's
// own already-committed, clean Milestone 10a implementation (ADR-0042's
// own two-phase process) -- and the two deliberate-error negative tests
// that need it (Milestone 9's own "direction-sign error"/"point
// position-or-attenuation error" requirements): each proves this Plan's
// own D6 sign convention/attenuation formula is genuinely load-bearing,
// not merely stated in prose, by showing a real, deliberately-wrong
// scene fails comparison against the real, human-reviewed golden.
// ---------------------------------------------------------------------

namespace {

namespace fs = std::filesystem;

// Per-process tag: catch_discover_tests runs each TEST_CASE in its own
// process under ctest -j, and the counter below restarts at 0 in each.
const std::string gProcessTag = std::to_string(std::random_device{}());
std::atomic<int> gScratchCounter{0};

struct TempDirGuard {
  fs::path path;
  explicit TempDirGuard(const std::string& label)
      : path(fs::temp_directory_path() / "atlantis_lighting_demo_gpu_tests" /
              (label + "_" + gProcessTag + "_" + std::to_string(gScratchCounter.fetch_add(1)))) {
    fs::create_directories(path);
  }
  ~TempDirGuard() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
  TempDirGuard(const TempDirGuard&) = delete;
  TempDirGuard& operator=(const TempDirGuard&) = delete;
};

void writeFile(const fs::path& path, const std::string& content) {
  fs::create_directories(path.parent_path());
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  out << content;
}

// A direct transcription of assets/scenes/lighting_demo.scene.txt's own
// real, committed content, with the Directional light's own yaw and the
// Point light's own range replaced by a caller-supplied token -- every
// other value (mesh, material, camera, colors, intensities, the Point
// light's own position) stays byte-identical to the real scene, so each
// negative test below changes exactly the one value its own name
// describes, nothing else.
constexpr std::string_view kLightingDemoSourceTemplate =
    "atlantis_scene_source_version: 7\n"
    "node_count: 4\n"
    "active_camera: 2\n"
    "node: node_id=1 guid=2172be41-48f2-4fcf-8bbf-49f3b368d9c0 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 "
    "mesh=3b9b8177-eac1-4139-b203-a49d5577eb3b material=240f8179-88aa-4b20-bd32-2a0c116abc30\n"
    "node: node_id=2 guid=c1427dde-4a1a-448e-9fbb-537c70040f00 parent=none position=0.0 0.0 5.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 "
    "camera_fov_y=1.0472 camera_near_z=0.1 camera_far_z=100.0\n"
    "node: node_id=3 guid=1ac03b17-a3d5-494d-8532-3f9af37206c4 parent=none position=0.0 0.0 0.0 rotation=0.5 {DIRECTIONAL_YAW} 0.0 scale=1.0 1.0 1.0 "
    "light=directional color=0.6 0.7 1.0 intensity=1.2\n"
    "node: node_id=4 guid=5824d186-6748-4f47-8902-a2ce2d05b1df parent=none position=0.8 0.3 0.5 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 "
    "light=point color=1.0 0.6 0.3 intensity=3.0 range={POINT_RANGE}\n";

[[nodiscard]] std::string replaceOnce(std::string text, std::string_view token, const std::string& value) {
  const auto pos = text.find(token);
  REQUIRE(pos != std::string::npos);
  text.replace(pos, token.size(), value);
  return text;
}

// Cooks a deliberately-mutated variant of lighting_demo.scene.txt's own
// content into a temp directory and points a catalog there (Plan 0047 M5): the
// real scene's dependency closure (mesh/material/texture artifacts and
// sidecars, unchanged) is copied beside it, and the scene's own record --
// under the real scene GUID -- names the mutated artifact. Catalog locations
// are relative to the catalog's directory, so the copy keeps them contained.
[[nodiscard]] BootstrapConfig buildMutatedTestConfig(const fs::path& dir, const std::string& mutatedSourceText) {
  using namespace atlantis::asset_system;
  const auto sceneGuid = parseAssetGuid(ATLANTIS_lighting_demo_scene_GUID);
  REQUIRE(sceneGuid.isOk());

  const fs::path sourcePath = dir / "lighting_demo_mutated.scene.txt";
  writeFile(sourcePath, mutatedSourceText);
  const fs::path artifactPath = dir / "lighting_demo_mutated.ascene";
  const fs::path metadataPath = dir / "lighting_demo_mutated.ascene.meta.txt";
  REQUIRE(cookScene(sourcePath.string(), sceneGuid.value(), artifactPath.string(), metadataPath.string()).isOk());

  const auto realCatalog = loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(realCatalog.isOk());
  const AssetCatalogRecord* realScene = realCatalog.value().find(sceneGuid.value());
  REQUIRE(realScene != nullptr);

  const fs::path realCatalogDir = fs::path(ATLANTIS_ASSET_CATALOG_PATH).parent_path();
  std::vector<AssetCatalogRecord> records;
  const auto copyIntoDir = [&](const std::string& location) {
    const std::string relative = fs::relative(location, realCatalogDir).generic_string();
    fs::create_directories((dir / relative).parent_path());
    fs::copy_file(location, dir / relative, fs::copy_options::overwrite_existing);
    return relative;
  };
  for (const AssetGuid& dependency : realScene->dependencies) {
    const AssetCatalogRecord* mesh = realCatalog.value().find(dependency);
    REQUIRE(mesh != nullptr);
    std::vector<const AssetCatalogRecord*> members{mesh};
    for (const AssetGuid& texture : mesh->dependencies) {
      const AssetCatalogRecord* textureRecord = realCatalog.value().find(texture);
      REQUIRE(textureRecord != nullptr);
      members.push_back(textureRecord);
    }
    for (const AssetCatalogRecord* member : members) {
      AssetCatalogRecord copy = *member;
      copy.artifact = copyIntoDir(member->artifact);
      copy.metadata = copyIntoDir(member->metadata);
      records.push_back(std::move(copy));
    }
  }
  AssetCatalogRecord mutated = *realScene;
  mutated.artifact = "lighting_demo_mutated.ascene";
  mutated.metadata = "lighting_demo_mutated.ascene.meta.txt";
  records.push_back(std::move(mutated));
  // Duplicates (a texture shared by two materials) collapse to one record.
  std::sort(records.begin(), records.end(),
            [](const AssetCatalogRecord& l, const AssetCatalogRecord& r) { return l.guid < r.guid; });
  records.erase(std::unique(records.begin(), records.end(),
                            [](const AssetCatalogRecord& l, const AssetCatalogRecord& r) { return l.guid == r.guid; }),
                records.end());
  writeFile(dir / "catalog.txt", serializeAssetCatalog(std::move(records)));

  BootstrapConfig config = buildTestConfig();
  config.assetCatalogPath = (dir / "catalog.txt").string();
  return config;
}

constexpr const char* kLightingDemoGoldenName = "lighting_demo/lighting_demo_512x512_rgba8unorm";
constexpr const char* kLightingDemoGoldenSlug = "lighting_demo_512x512_rgba8unorm";

}  // namespace

TEST_CASE("Full capture-compare cycle against the committed lighting_demo golden passes",
          "[image_regression][gpu][lighting]") {
  const std::filesystem::path outputDir = ATLANTIS_IMAGE_REGRESSION_OUTPUT_DIR;
  const std::filesystem::path actualArtifact = outputDir / (std::string(kLightingDemoGoldenSlug) + "_actual.png");
  const std::filesystem::path diffArtifact = outputDir / (std::string(kLightingDemoGoldenSlug) + "_diff.png");
  std::filesystem::remove(actualArtifact);
  std::filesystem::remove(diffArtifact);

  auto fixtureResult = setUpLightingDemoFixture(buildTestConfig());
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();

  auto renderResult = renderLightingDemoFrame(fixture);
  REQUIRE(renderResult.isOk());
  const PixelBuffer& actual = renderResult.value();

  const std::filesystem::path goldensDir = ATLANTIS_IMAGE_REGRESSION_GOLDENS_DIR;
  auto goldenResult = loadAndValidateGolden(goldensDir / (std::string(kLightingDemoGoldenName) + ".png"),
                                             goldensDir / (std::string(kLightingDemoGoldenName) + ".sidecar.txt"));
  {
    INFO("INVALID GOLDEN: the committed lighting_demo golden must load and validate cleanly");
    REQUIRE(goldenResult.isOk());
  }
  const auto& validatedGolden = goldenResult.value();

  REQUIRE(actual.width == validatedGolden.pixels.width);
  REQUIRE(actual.height == validatedGolden.pixels.height);

  const auto report = compareBuffers(actual, validatedGolden.pixels);
  if (!report.passed) {
    (void)writeFailureArtifacts(outputDir, kLightingDemoGoldenSlug, actual, validatedGolden.pixels);
  }
  REQUIRE(report.passed);

  REQUIRE(fixture.device->waitIdle().isOk());
}

TEST_CASE("A deliberate Directional light direction-sign error produces a captured frame that fails comparison "
          "against the real lighting_demo golden",
          "[image_regression][gpu][lighting]") {
  TempDirGuard dir("direction_sign_error");
  // yaw + pi exactly negates the extracted direction vector (Spec 0019
  // D2's own -column2 formula, Milestone 7's own extractFrameLightingData()):
  // Ry(yaw + pi) * localZ = Ry(yaw) * Ry(pi) * localZ = Ry(yaw) * (-localZ)
  // = -(Ry(yaw) * localZ), since Ry(pi) maps local +Z to local -Z and
  // leaves Y untouched -- a real, deliberate 180-degree flip of the
  // light's own authored direction, not merely "a different rotation".
  const std::string mutatedSource =
      replaceOnce(replaceOnce(std::string(kLightingDemoSourceTemplate), "{DIRECTIONAL_YAW}", "2.5415927"),
                  "{POINT_RANGE}", "2.5");
  const BootstrapConfig config = buildMutatedTestConfig(dir.path, mutatedSource);

  auto fixtureResult = setUpLightingDemoFixture(config);
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();
  auto renderResult = renderLightingDemoFrame(fixture);
  REQUIRE(renderResult.isOk());

  const std::filesystem::path goldensDir = ATLANTIS_IMAGE_REGRESSION_GOLDENS_DIR;
  auto goldenResult = loadAndValidateGolden(goldensDir / (std::string(kLightingDemoGoldenName) + ".png"),
                                             goldensDir / (std::string(kLightingDemoGoldenName) + ".sidecar.txt"));
  REQUIRE(goldenResult.isOk());

  const auto report = compareBuffers(renderResult.value(), goldenResult.value().pixels);
  CHECK_FALSE(report.passed);
  CHECK(report.maxChannelDiff > 20);
}

TEST_CASE("A deliberate Point light attenuation error (an implausibly small range) produces a captured frame that "
          "fails comparison against the real lighting_demo golden",
          "[image_regression][gpu][lighting]") {
  TempDirGuard dir("point_attenuation_error");
  // range=0.01 clamps atten = clamp(1 - dist/range, 0, 1) to exactly 0
  // at any real distance from the cube's own surface (the closest real
  // surface point is well over 0.01 units from (0.8, 0.3, 0.5)) --
  // the Point light's own real, visible orange hotspot in the golden
  // vanishes entirely.
  const std::string mutatedSource =
      replaceOnce(replaceOnce(std::string(kLightingDemoSourceTemplate), "{DIRECTIONAL_YAW}", "-0.6"), "{POINT_RANGE}",
                  "0.01");
  const BootstrapConfig config = buildMutatedTestConfig(dir.path, mutatedSource);

  auto fixtureResult = setUpLightingDemoFixture(config);
  REQUIRE(fixtureResult.isOk());
  LightingDemoFixture& fixture = fixtureResult.value();
  auto renderResult = renderLightingDemoFrame(fixture);
  REQUIRE(renderResult.isOk());

  const std::filesystem::path goldensDir = ATLANTIS_IMAGE_REGRESSION_GOLDENS_DIR;
  auto goldenResult = loadAndValidateGolden(goldensDir / (std::string(kLightingDemoGoldenName) + ".png"),
                                             goldensDir / (std::string(kLightingDemoGoldenName) + ".sidecar.txt"));
  REQUIRE(goldenResult.isOk());

  const auto report = compareBuffers(renderResult.value(), goldenResult.value().pixels);
  CHECK_FALSE(report.passed);
  CHECK(report.maxChannelDiff > 20);
}

TEST_CASE("headless camera shadow grade uses both SDR target classes and restores Off",
          "[image_regression][gpu][shadow_grade]") {
  using atlantis::rhi::Format;
  std::array<PixelBuffer, 2> gradedFrames;
  for (std::size_t i = 0; i < gradedFrames.size(); ++i) {
    const bool srgb = i == 1;
    INFO((srgb ? "sRGB" : "UNORM"));
    auto config = buildTestConfig();
    const std::string srgbDir = ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_SRGB_SHADER_DIR;
    config.outputTransformSrgbVertexShaderSpirvPath = srgbDir + "/output_transform_srgb.vert.spv";
    config.outputTransformSrgbVertexShaderReflectionPath = srgbDir + "/output_transform_srgb.vert.refl.json";
    config.outputTransformSrgbFragmentShaderSpirvPath = srgbDir + "/output_transform_srgb.frag.spv";
    const auto format = srgb ? Format::Rgba8Srgb : Format::Rgba8Unorm;
    auto ready = setUpLightingDemoFixture(config, format);
    REQUIRE(ready.isOk());
    auto& fixture = ready.value();
    const auto baseline = renderLightingDemoFrame(fixture);
    REQUIRE(baseline.isOk());

    const auto shaderPath =
        std::string(ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_SHADER_DIR) + "/output_transform_shadow_grade.frag.spv";
    std::ifstream stream(shaderPath, std::ios::binary | std::ios::ate);
    REQUIRE(stream.is_open());
    const auto bytes = static_cast<std::streamoff>(stream.tellg());
    REQUIRE(bytes > 0);
    REQUIRE(bytes % sizeof(std::uint32_t) == 0);
    std::vector<std::uint32_t> fragment(static_cast<std::size_t>(bytes) / sizeof(std::uint32_t));
    stream.seekg(0);
    REQUIRE(static_cast<bool>(stream.read(reinterpret_cast<char*>(fragment.data()), bytes)));
    const auto& vertex = fixture.outputTransformUnormVertexSpirv;
    const std::array<atlantis::rhi::SpecializationConstant, 1> spec = {
        atlantis::rhi::SpecializationConstant{.constantId = 0, .value = srgb ? 0U : 1U}};
    auto pipeline = fixture.device->createPipeline({
        .vertexShader = {.spirvWords = vertex.data(), .wordCount = vertex.size()},
        .fragmentShader = {.spirvWords = fragment.data(), .wordCount = fragment.size()},
        .vertexInputLayout = fixture.outputTransformUnormVertexInputLayout,
        .colorFormat = format,
        .pushConstantSizeBytes = 44,
        .sampledTextureBindingCount = 1,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .fragmentSpecializationConstants = spec,
    });
    REQUIRE(pipeline.isOk());
    const atlantis::renderer::ShadowGradeOutput grade{pipeline.value().get(), 0.82f, 0.030f, 0.110f};
    auto graded = renderLightingDemoFrame(fixture, &grade);
    REQUIRE(graded.isOk());
    CHECK(graded.value().rgba8 != baseline.value().rgba8);
    for (std::size_t alpha = 3; alpha < baseline.value().rgba8.size(); alpha += 4)
      if (graded.value().rgba8[alpha] != baseline.value().rgba8[alpha]) FAIL("Shadow grade changed Alpha");
    const auto restored = renderLightingDemoFrame(fixture);
    REQUIRE(restored.isOk());
    CHECK(restored.value().rgba8 == baseline.value().rgba8);
    gradedFrames[i] = std::move(graded.value());
  }
  // Explicit shader encoding and hardware encoding can round differently.
  const auto comparison = compareBuffers(gradedFrames[0], gradedFrames[1]);
  CHECK(comparison.maxChannelDiff <= 1);
}

TEST_CASE("headless camera LUT permutes the expected channels on both SDR target classes",
          "[image_regression][gpu][look_lut]") {
  namespace as = atlantis::asset_system;
  using atlantis::rhi::Format;
  TempDirGuard dir("look_lut");
  const auto id = as::parseAssetGuid("01720172-0172-4072-8072-017201720172").value();
  std::ostringstream cube;
  cube << "LUT_3D_SIZE 33\n";
  for (unsigned b = 0; b < 33; ++b)
    for (unsigned g = 0; g < 33; ++g)
      for (unsigned r = 0; r < 33; ++r)
        cube << b / 32.0f << ' ' << g / 32.0f << ' ' << r / 32.0f << '\n';
  const auto artifact = dir.path / "axis.atex";
  const auto metadata = dir.path / "axis.atex.meta.txt";
  REQUIRE(as::cookLookLut(cube.str(), "axis.cube", id, artifact, metadata).isOk());
  const auto lut = as::loadTextureAsset(artifact.string(), metadata.string());
  REQUIRE(lut.isOk());

  for (const auto format : {Format::Rgba8Unorm, Format::Rgba8Srgb}) {
    const bool srgb = format == Format::Rgba8Srgb;
    const std::string srgbDir = ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_SRGB_SHADER_DIR;
    const std::string unormDir = ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_UNORM_SHADER_DIR;
    auto config = buildTestConfig();
    config.outputTransformSrgbVertexShaderSpirvPath = srgbDir + "/output_transform_srgb.vert.spv";
    config.outputTransformSrgbVertexShaderReflectionPath = srgbDir + "/output_transform_srgb.vert.refl.json";
    config.outputTransformSrgbFragmentShaderSpirvPath = srgbDir + "/output_transform_srgb.frag.spv";
    auto ready = setUpLightingDemoFixture(config, format);
    REQUIRE(ready.isOk());
    auto& fixture = ready.value();
    const auto baseline = renderLightingDemoFrame(fixture);
    REQUIRE(baseline.isOk());
    auto upload = [&] {
      auto commands = fixture.device->createCommandList();
      auto target = fixture.offscreenTarget->acquireTarget();
      REQUIRE(commands.isOk());
      REQUIRE(target.isOk());
      auto candidate = atlantis::runtime::recordLookLutUpload(*fixture.device, *commands.value(),
                                                              as::assetKey(id), lut.value());
      REQUIRE(candidate.isOk());
      REQUIRE(fixture.device->submit(std::move(commands.value()), *target.value()).isOk());
      REQUIRE(fixture.device->waitIdle().isOk());
      return std::move(candidate.value().newSampledTexture);
    }();

    const auto shaderPath =
        std::string(ATLANTIS_LIGHTING_DEMO_OUTPUT_TRANSFORM_SHADER_DIR) + "/output_transform_look_lut.frag.spv";
    std::ifstream stream(shaderPath, std::ios::binary | std::ios::ate);
    REQUIRE(stream.is_open());
    const auto bytes = static_cast<std::streamoff>(stream.tellg());
    REQUIRE(bytes > 0);
    REQUIRE(bytes % sizeof(std::uint32_t) == 0);
    std::vector<std::uint32_t> fragment(static_cast<std::size_t>(bytes) / sizeof(std::uint32_t));
    stream.seekg(0);
    REQUIRE(static_cast<bool>(stream.read(reinterpret_cast<char*>(fragment.data()), bytes)));
    const auto& vertex = fixture.outputTransformUnormVertexSpirv;
    const std::array<atlantis::rhi::SpecializationConstant, 2> spec = {
        atlantis::rhi::SpecializationConstant{.constantId = 0, .value = srgb ? 0U : 1U},
        atlantis::rhi::SpecializationConstant{.constantId = 1, .value = 0U},
    };
    auto pipeline = fixture.device->createPipeline({
        .vertexShader = {.spirvWords = vertex.data(), .wordCount = vertex.size()},
        .fragmentShader = {.spirvWords = fragment.data(), .wordCount = fragment.size()},
        .vertexInputLayout = fixture.outputTransformUnormVertexInputLayout,
        .colorFormat = format,
        .pushConstantSizeBytes = 48,
        .sampledTextureBindingCount = 2,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .fragmentSpecializationConstants = spec,
    });
    REQUIRE(pipeline.isOk());
    const atlantis::renderer::LookLutOutput look{*pipeline.value(), *upload, 1.0f};
    const auto graded = renderLightingDemoFrame(fixture, nullptr, &look);
    REQUIRE(graded.isOk());
    auto expected = baseline.value();
    for (std::size_t i = 0; i < expected.rgba8.size(); i += 4)
      std::swap(expected.rgba8[i], expected.rgba8[i + 2]);
    CHECK(compareBuffers(expected, graded.value()).maxChannelDiff <= 1);
    CHECK(graded.value().rgba8 != baseline.value().rgba8);
    const auto restored = renderLightingDemoFrame(fixture);
    REQUIRE(restored.isOk());
    CHECK(restored.value().rgba8 == baseline.value().rgba8);
  }
}
