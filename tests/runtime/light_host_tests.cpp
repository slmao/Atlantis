// Spec 0289 R2 / ADR 0326 D1-D2: GPU-independent unit tests for Runtime DynamicLightHost
// validation, atomic failure semantics, half-float spot cone packing, deterministic 64-light
// priority + nearest-camera truncation, AtmosphereOverride merging, and scene-switch cleanup.

#include <atlantis/runtime/light_host.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cmath>
#include <cstdint>
#include <limits>
#include <vector>

namespace {

using atlantis::runtime::AtmosphereOverrideCommand;
using atlantis::runtime::DynamicLightCommand;
using atlantis::runtime::DynamicLightHost;
using atlantis::runtime::DynamicLightKind;
using atlantis::runtime::FogData;
using atlantis::runtime::FrameLightingData;
using atlantis::runtime::kMaxPointLights;
using atlantis::runtime::LocalLightSpotData;
using atlantis::runtime::packSpotConeHalf2;
using atlantis::runtime::unpackHalfToFloat;

[[nodiscard]] DynamicLightCommand makePoint(float x, float y, float z, float range = 8.0f,
                                            std::int32_t priority = 0, float intensity = 2.0f) {
  DynamicLightCommand cmd{};
  cmd.kind = DynamicLightKind::Point;
  cmd.position = {x, y, z};
  cmd.range = range;
  cmd.color = {1.0f, 0.8f, 0.6f};
  cmd.intensity = intensity;
  cmd.priority = priority;
  return cmd;
}

[[nodiscard]] DynamicLightCommand makeSpot(float x, float y, float z, std::array<float, 3> dir,
                                           float innerRad, float outerRad, std::int32_t priority = 0) {
  DynamicLightCommand cmd{};
  cmd.kind = DynamicLightKind::Spot;
  cmd.position = {x, y, z};
  cmd.range = 12.0f;
  cmd.color = {0.4f, 0.7f, 1.0f};
  cmd.intensity = 5.0f;
  cmd.direction = dir;
  cmd.innerConeRadians = innerRad;
  cmd.outerConeRadians = outerRad;
  cmd.priority = priority;
  return cmd;
}

}  // namespace

TEST_CASE("Spec 0289: DynamicLightHost validates Point/Spot lights and AtmosphereOverride atomically",
          "[runtime][light_host][spec0289]") {
  const float kNaN = std::numeric_limits<float>::quiet_NaN();
  const float kInf = std::numeric_limits<float>::infinity();

  CHECK(DynamicLightHost::validateLight(makePoint(1.0f, 2.0f, 3.0f)));
  CHECK(DynamicLightHost::validateLight(makeSpot(0.0f, 3.0f, 0.0f, {0.0f, -2.0f, 0.0f}, 0.25f, 0.55f)));

  auto bad = makePoint(0.0f, 0.0f, 0.0f);
  bad.kind = static_cast<DynamicLightKind>(99u);
  CHECK_FALSE(DynamicLightHost::validateLight(bad));

  bad = makePoint(kNaN, 0.0f, 0.0f);
  CHECK_FALSE(DynamicLightHost::validateLight(bad));

  bad = makePoint(0.0f, 0.0f, 0.0f, 0.0f);
  CHECK_FALSE(DynamicLightHost::validateLight(bad));
  bad.range = -2.0f;
  CHECK_FALSE(DynamicLightHost::validateLight(bad));
  bad.range = kInf;
  CHECK_FALSE(DynamicLightHost::validateLight(bad));

  bad = makePoint(0.0f, 0.0f, 0.0f);
  bad.color = {1.0f, -0.1f, 0.0f};
  CHECK_FALSE(DynamicLightHost::validateLight(bad));
  bad.color = {1.0f, 1.0f, 1.0f};
  bad.intensity = -0.5f;
  CHECK_FALSE(DynamicLightHost::validateLight(bad));

  auto badSpot = makeSpot(0.0f, 2.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.2f, 0.5f);
  CHECK_FALSE(DynamicLightHost::validateLight(badSpot));
  badSpot = makeSpot(0.0f, 2.0f, 0.0f, {0.0f, -1.0f, 0.0f}, -0.1f, 0.5f);
  CHECK_FALSE(DynamicLightHost::validateLight(badSpot));
  badSpot = makeSpot(0.0f, 2.0f, 0.0f, {0.0f, -1.0f, 0.0f}, 0.0f, 0.0f);
  CHECK_FALSE(DynamicLightHost::validateLight(badSpot));
  badSpot = makeSpot(0.0f, 2.0f, 0.0f, {0.0f, -1.0f, 0.0f}, 0.6f, 0.4f);
  CHECK_FALSE(DynamicLightHost::validateLight(badSpot));
  badSpot = makeSpot(0.0f, 2.0f, 0.0f, {0.0f, -1.0f, 0.0f}, 0.2f, 1.8f);
  CHECK_FALSE(DynamicLightHost::validateLight(badSpot));

  // Atomic no-mutation when a batch contains an invalid light or exceeds 64 lights.
  DynamicLightHost host;
  const std::array<DynamicLightCommand, 1> seed{makePoint(1.0f, 2.0f, 3.0f, 6.0f, 7, 3.5f)};
  REQUIRE(host.setDynamicLights(seed));
  CHECK(host.hasDynamicLights());
  CHECK(host.dynamicLightCount() == 1u);

  const std::array<DynamicLightCommand, 2> badBatch{makePoint(4.0f, 5.0f, 6.0f), badSpot};
  CHECK_FALSE(host.setDynamicLights(badBatch));
  CHECK(host.dynamicLightCount() == 1u);

  std::vector<DynamicLightCommand> tooMany(kMaxPointLights + 1u, makePoint(0.0f, 1.0f, 0.0f));
  CHECK_FALSE(host.setDynamicLights(tooMany));
  CHECK(host.dynamicLightCount() == 1u);

  // AtmosphereOverride validation and atomic preservation.
  AtmosphereOverrideCommand validAtmo{};
  validAtmo.overrideSunColorIntensity = true;
  validAtmo.sunColor = {1.0f, 0.9f, 0.7f};
  validAtmo.sunIntensity = 2.5f;
  validAtmo.overrideSunDirection = true;
  validAtmo.sunDirection = {0.0f, -3.0f, -4.0f};
  validAtmo.overrideFog = true;
  validAtmo.fogColor = {0.3f, 0.4f, 0.5f};
  validAtmo.fogDensity = 0.05f;
  validAtmo.fogHeight = 12.0f;
  validAtmo.fogHeightFalloff = 0.2f;
  validAtmo.fogMaxOpacity = 0.85f;
  REQUIRE(host.setAtmosphereOverride(validAtmo));
  REQUIRE(host.hasAtmosphereOverride());
  CHECK(host.atmosphereOverride()->sunDirection[1] == Catch::Approx(-0.6f).margin(1e-5f));
  CHECK(host.atmosphereOverride()->sunDirection[2] == Catch::Approx(-0.8f).margin(1e-5f));

  AtmosphereOverrideCommand badAtmo = validAtmo;
  badAtmo.sunIntensity = -1.0f;
  CHECK_FALSE(host.setAtmosphereOverride(badAtmo));
  badAtmo = validAtmo;
  badAtmo.sunDirection = {0.0f, 0.0f, 0.0f};
  CHECK_FALSE(host.setAtmosphereOverride(badAtmo));
  badAtmo = validAtmo;
  badAtmo.fogMaxOpacity = 1.2f;
  CHECK_FALSE(host.setAtmosphereOverride(badAtmo));
  badAtmo = validAtmo;
  badAtmo.fogDensity = -0.01f;
  CHECK_FALSE(host.setAtmosphereOverride(badAtmo));
  badAtmo = validAtmo;
  badAtmo.fogHeight = kNaN;
  CHECK_FALSE(host.setAtmosphereOverride(badAtmo));
  // Prior valid override must remain untouched after every refusal.
  REQUIRE(host.hasAtmosphereOverride());
  CHECK(host.atmosphereOverride()->sunIntensity == Catch::Approx(2.5f));
}

TEST_CASE("Spec 0289: packSpotConeHalf2 round-trips cosOuter and invCosSpan within half-float precision",
          "[runtime][light_host][spec0289]") {
  const std::array<std::pair<float, float>, 4> pairs{{
      {0.0f, 0.35f},
      {0.25f, 0.60f},
      {0.50f, 1.15f},
      {0.10f, 1.50f},
  }};
  for (const auto& [innerRad, outerRad] : pairs) {
    const std::uint32_t packed = packSpotConeHalf2(innerRad, outerRad);
    CHECK(packed != 0u);
    const std::uint16_t outerHalf = static_cast<std::uint16_t>(packed & 0xFFFFu);
    const std::uint16_t invSpanHalf = static_cast<std::uint16_t>((packed >> 16u) & 0xFFFFu);
    const float cosInner = std::cos(innerRad);
    const float cosOuter = std::cos(outerRad);
    const float expectedInvSpan = 1.0f / std::max(cosInner - cosOuter, 1e-4f);
    const float unpackedCosOuter = unpackHalfToFloat(outerHalf);
    const float unpackedInvSpan = unpackHalfToFloat(invSpanHalf);
    CHECK(unpackedCosOuter == Catch::Approx(cosOuter).margin(1e-3f));
    CHECK(unpackedInvSpan == Catch::Approx(expectedInvSpan).epsilon(5e-3f));
    // Verify shader smoothstep input t = clamp((cosTheta - cosOuter) * invCosSpan, 0, 1).
    const float tInner = std::clamp((cosInner - unpackedCosOuter) * unpackedInvSpan, 0.0f, 1.0f);
    const float tOuter = std::clamp((cosOuter - unpackedCosOuter) * unpackedInvSpan, 0.0f, 1.0f);
    const float tMid = std::clamp((0.5f * (cosInner + cosOuter) - unpackedCosOuter) * unpackedInvSpan, 0.0f, 1.0f);
    CHECK(tInner >= 0.98f);
    CHECK(tOuter <= 0.02f);
    CHECK(tMid == Catch::Approx(0.5f).margin(0.02f));
  }
}

TEST_CASE("Spec 0289: DynamicLightHost merges deterministically by priority, distance, and submission order",
          "[runtime][light_host][spec0289]") {
  DynamicLightHost host;
  std::vector<DynamicLightCommand> batch;
  batch.reserve(kMaxPointLights);

  // 4 low-priority lights right next to the camera (will be truncated when 4 static lights occupy slots 0..3).
  for (int i = 0; i < 4; ++i) {
    batch.push_back(makePoint(0.1f * static_cast<float>(i + 1), 0.0f, 0.0f, 6.0f, -5, 1.0f));
  }
  // 5 high-priority spot lights far away (must ALWAYS survive ahead of closer priority-0 lights).
  for (int i = 0; i < 5; ++i) {
    batch.push_back(makeSpot(0.0f, 2.0f, 100.0f + static_cast<float>(i), {0.0f, -3.0f, 4.0f}, 0.2f, 0.5f, 10));
  }
  // 55 normal-priority lights at distances 1..55, with two exact-distance ties to test submissionIndex tie-break.
  for (int i = 0; i < 53; ++i) {
    batch.push_back(makePoint(0.0f, 0.0f, static_cast<float>(55 - i), 8.0f, 0, 100.0f + static_cast<float>(i)));
  }
  // Two identical distance ties (z = 1.0) at indices 62 and 63 with distinct intensities.
  batch.push_back(makePoint(0.0f, 0.0f, 1.0f, 8.0f, 0, 777.0f));
  batch.push_back(makePoint(0.0f, 0.0f, 1.0f, 8.0f, 0, 888.0f));
  REQUIRE(batch.size() == kMaxPointLights);
  REQUIRE(host.setDynamicLights(batch));

  FrameLightingData lighting{};
  lighting.pointLightCount = 4u;
  for (std::uint32_t i = 0; i < 4u; ++i) {
    lighting.pointLights[i].position[0] = -10.0f - static_cast<float>(i);
    lighting.pointLights[i].range = 5.0f;
    lighting.pointLights[i].intensity = 1.0f;
  }
  LocalLightSpotData spotData{};
  host.mergeIntoFrameLighting(lighting, spotData, {0.0f, 0.0f, 0.0f});

  REQUIRE(lighting.pointLightCount == kMaxPointLights);
  // Static slots 0..3 stay untouched and omnidirectional (packedCones == 0).
  for (std::uint32_t i = 0; i < 4u; ++i) {
    CHECK(lighting.pointLights[i].position[0] == Catch::Approx(-10.0f - static_cast<float>(i)));
    CHECK(spotData.spotCones[i].packedCones == 0u);
  }
  // First 5 dynamic slots (4..8) must be the 5 priority-10 spot lights in ascending distance order (z = 100..104).
  for (std::uint32_t k = 0; k < 5u; ++k) {
    const std::uint32_t slot = 4u + k;
    CHECK(lighting.pointLights[slot].position[2] == Catch::Approx(100.0f + static_cast<float>(k)));
    CHECK(spotData.spotCones[slot].packedCones == packSpotConeHalf2(0.2f, 0.5f));
    CHECK(spotData.spotCones[slot].direction[1] == Catch::Approx(-0.6f).margin(1e-5f));
    CHECK(spotData.spotCones[slot].direction[2] == Catch::Approx(0.8f).margin(1e-5f));
  }
  // Next two dynamic slots (9, 10) must be the two z = 1.0 ties ordered by submissionIndex (777 then 888).
  CHECK(lighting.pointLights[9].position[2] == Catch::Approx(1.0f));
  CHECK(lighting.pointLights[9].intensity == Catch::Approx(777.0f));
  CHECK(spotData.spotCones[9].packedCones == 0u);
  CHECK(lighting.pointLights[10].position[2] == Catch::Approx(1.0f));
  CHECK(lighting.pointLights[10].intensity == Catch::Approx(888.0f));
  CHECK(spotData.spotCones[10].packedCones == 0u);

  // None of the 4 dropped priority -5 lights (at x > 0) should appear anywhere in slots 4..63.
  for (std::uint32_t slot = 4u; slot < kMaxPointLights; ++slot) {
    CHECK(lighting.pointLights[slot].position[0] == Catch::Approx(0.0f));
  }
}

TEST_CASE("Spec 0289: DynamicLightHost applies AtmosphereOverride onto existing and 0-sun scenes and clears cleanly",
          "[runtime][light_host][spec0289]") {
  DynamicLightHost host;

  // Case 1: existing 1-sun scene; color+intensity override preserves existing sun direction.
  FrameLightingData lighting{};
  lighting.directionalLightCount = 1u;
  lighting.directionalLights[0].direction[0] = 0.0f;
  lighting.directionalLights[0].direction[1] = -1.0f;
  lighting.directionalLights[0].direction[2] = 0.0f;
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 1.0f;
  lighting.directionalLights[0].color[2] = 1.0f;
  lighting.directionalLights[0].intensity = 1.0f;
  FogData fog{};

  AtmosphereOverrideCommand ov{};
  ov.overrideSunColorIntensity = true;
  ov.sunColor = {1.0f, 0.5f, 0.25f};
  ov.sunIntensity = 4.25f;
  ov.overrideFog = true;
  ov.fogColor = {0.2f, 0.35f, 0.5f};
  ov.fogDensity = 0.08f;
  ov.fogHeight = 5.0f;
  ov.fogHeightFalloff = 0.15f;
  ov.fogMaxOpacity = 0.75f;
  REQUIRE(host.setAtmosphereOverride(ov));
  host.applyAtmosphereOverride(lighting, fog);

  CHECK(lighting.directionalLightCount == 1u);
  CHECK(lighting.directionalLights[0].direction[1] == Catch::Approx(-1.0f));
  CHECK(lighting.directionalLights[0].color[0] == Catch::Approx(1.0f));
  CHECK(lighting.directionalLights[0].color[1] == Catch::Approx(0.5f));
  CHECK(lighting.directionalLights[0].intensity == Catch::Approx(4.25f));
  CHECK(fog.color[2] == Catch::Approx(0.5f));
  CHECK(fog.density == Catch::Approx(0.08f));
  CHECK(fog.height == Catch::Approx(5.0f));
  CHECK(fog.heightFalloff == Catch::Approx(0.15f));
  CHECK(fog.maxOpacity == Catch::Approx(0.75f));

  // Case 2: 0-sun scene promoted to 1 directional sun when overrideSunDirection is enabled.
  FrameLightingData darkScene{};
  FogData darkFog{};
  ov.overrideSunDirection = true;
  ov.sunDirection = {0.0f, -3.0f, 4.0f};
  REQUIRE(host.setAtmosphereOverride(ov));
  host.applyAtmosphereOverride(darkScene, darkFog);
  CHECK(darkScene.directionalLightCount == 1u);
  CHECK(darkScene.directionalLights[0].direction[1] == Catch::Approx(-0.6f).margin(1e-5f));
  CHECK(darkScene.directionalLights[0].direction[2] == Catch::Approx(0.8f).margin(1e-5f));
  CHECK(darkScene.directionalLights[0].intensity == Catch::Approx(4.25f));

  // Scene-switch clearAll wipes both lights and atmosphere override cleanly.
  const std::array<DynamicLightCommand, 1> lights{makePoint(0.0f, 1.0f, 0.0f)};
  REQUIRE(host.setDynamicLights(lights));
  host.clearAll();
  CHECK_FALSE(host.hasDynamicLights());
  CHECK(host.dynamicLightCount() == 0u);
  CHECK_FALSE(host.hasAtmosphereOverride());
  CHECK_FALSE(host.hasContactShadows());
}

TEST_CASE("Spec 0315: DynamicLightHost validates and stores ContactShadowSettings atomically",
          "[runtime][light_host][spec0315]") {
  const float kNaN = std::numeric_limits<float>::quiet_NaN();
  DynamicLightHost host;
  CHECK_FALSE(host.hasContactShadows());
  CHECK(host.contactShadows().strength == Catch::Approx(0.0f));
  CHECK(host.contactShadows().lengthMeters == Catch::Approx(0.8f));
  CHECK(host.contactShadows().thicknessMeters == Catch::Approx(0.25f));
  CHECK(host.contactShadows().distanceScale == Catch::Approx(0.012f));

  atlantis::runtime::ContactShadowSettings valid{0.75f, 1.2f, 0.3f, 0.015f};
  REQUIRE(host.setContactShadows(valid));
  CHECK(host.hasContactShadows());
  CHECK(host.contactShadows().strength == Catch::Approx(0.75f));
  CHECK(host.contactShadows().lengthMeters == Catch::Approx(1.2f));
  CHECK(host.contactShadows().thicknessMeters == Catch::Approx(0.3f));
  CHECK(host.contactShadows().distanceScale == Catch::Approx(0.015f));

  // Invalid ranges rejected atomically without mutating prior settings.
  auto bad = valid;
  bad.strength = 1.05f;
  CHECK_FALSE(host.setContactShadows(bad));
  bad = valid;
  bad.strength = -0.1f;
  CHECK_FALSE(host.setContactShadows(bad));
  bad = valid;
  bad.lengthMeters = 0.01f;
  CHECK_FALSE(host.setContactShadows(bad));
  bad = valid;
  bad.lengthMeters = 10.0f;
  CHECK_FALSE(host.setContactShadows(bad));
  bad = valid;
  bad.thicknessMeters = 0.0f;
  CHECK_FALSE(host.setContactShadows(bad));
  bad = valid;
  bad.thicknessMeters = 5.0f;
  CHECK_FALSE(host.setContactShadows(bad));
  bad = valid;
  bad.distanceScale = 0.2f;
  CHECK_FALSE(host.setContactShadows(bad));
  bad = valid;
  bad.strength = kNaN;
  CHECK_FALSE(host.setContactShadows(bad));

  CHECK(host.contactShadows().strength == Catch::Approx(0.75f));
  CHECK(host.contactShadows().lengthMeters == Catch::Approx(1.2f));

  host.clearContactShadows();
  CHECK_FALSE(host.hasContactShadows());
  CHECK(host.contactShadows().strength == Catch::Approx(0.0f));

  REQUIRE(host.setContactShadows(valid));
  host.clearAll();
  CHECK_FALSE(host.hasContactShadows());
}

TEST_CASE("Spec 0342: DynamicLightHost validates, orthonormalizes, and orders AreaLights atomically",
          "[runtime][light_host][spec0342]") {
  const float kNaN = std::numeric_limits<float>::quiet_NaN();
  DynamicLightHost host;
  CHECK_FALSE(host.hasAreaLights());
  CHECK(host.areaLightCount() == 0u);

  atlantis::runtime::AreaLightCommand valid{};
  valid.position = {0.0f, 2.5f, 0.0f};
  valid.range = 12.0f;
  valid.right = {2.0f, 0.0f, 0.0f};       // non-unit on input -> orthonormalized on accept
  valid.halfWidth = 1.25f;
  valid.up = {0.3f, 0.0f, -1.0f};         // tilted relative to right -> Gram-Schmidt orthonormalized
  valid.halfHeight = 0.6f;
  valid.color = {1.0f, 0.9f, 0.8f};
  valid.intensity = 6.0f;
  valid.flags = atlantis::runtime::kAreaLightFlagAffectDirect | atlantis::runtime::kAreaLightFlagAffectGi;
  valid.priority = 1;

  auto highPrio = valid;
  highPrio.priority = 10;
  highPrio.flags = atlantis::runtime::kAreaLightFlagAffectGi | atlantis::runtime::kAreaLightFlagTwoSided;

  const std::array<atlantis::runtime::AreaLightCommand, 2> pair{valid, highPrio};
  REQUIRE(host.setAreaLights(pair));
  REQUIRE(host.areaLightCount() == 2u);
  CHECK(host.areaLights()[0].priority == 10);
  CHECK(host.areaLights()[1].priority == 1);
  // Verify Gram-Schmidt orthonormalized unit basis.
  const auto& r = host.areaLights()[1].right;
  const auto& u = host.areaLights()[1].up;
  CHECK(r[0] * r[0] + r[1] * r[1] + r[2] * r[2] == Catch::Approx(1.0f).margin(1e-5f));
  CHECK(u[0] * u[0] + u[1] * u[1] + u[2] * u[2] == Catch::Approx(1.0f).margin(1e-5f));
  CHECK(r[0] * u[0] + r[1] * u[1] + r[2] * u[2] == Catch::Approx(0.0f).margin(1e-5f));

  // Invalid inputs rejected atomically without mutating prior stored lights.
  auto bad = valid;
  bad.range = 0.0f;
  CHECK_FALSE(host.setAreaLights(std::span(&bad, 1u)));
  bad = valid;
  bad.halfWidth = -0.1f;
  CHECK_FALSE(host.setAreaLights(std::span(&bad, 1u)));
  bad = valid;
  bad.halfHeight = kNaN;
  CHECK_FALSE(host.setAreaLights(std::span(&bad, 1u)));
  bad = valid;
  bad.up = {3.0f, 0.0f, 0.0f};  // collinear with right
  CHECK_FALSE(host.setAreaLights(std::span(&bad, 1u)));
  bad = valid;
  bad.flags = 1u << 7;  // unknown flag bit
  CHECK_FALSE(host.setAreaLights(std::span(&bad, 1u)));
  bad = valid;
  bad.intensity = -1.0f;
  CHECK_FALSE(host.setAreaLights(std::span(&bad, 1u)));
  std::vector<atlantis::runtime::AreaLightCommand> tooMany(DynamicLightHost::kMaxAreaLights + 1u, valid);
  CHECK_FALSE(host.setAreaLights(tooMany));
  CHECK(host.areaLightCount() == 2u);

  host.clearAreaLights();
  CHECK_FALSE(host.hasAreaLights());
  REQUIRE(host.setAreaLights(pair));
  host.clearAll();
  CHECK_FALSE(host.hasAreaLights());
}

TEST_CASE("Spec 0343: DynamicLightHost validates ColorGradingSettings and propagates FogData::sunInscatter",
          "[runtime][light_host][spec0343]") {
  const float kNaN = std::numeric_limits<float>::quiet_NaN();
  DynamicLightHost host;
  CHECK_FALSE(host.hasColorGrading());
  CHECK(host.colorGrading().isDefault());

  atlantis::runtime::ColorGradingSettings valid{};
  valid.toneMapOperator = atlantis::runtime::RuntimeToneMapOperator::AcesFitted;
  valid.exposureBiasEv = 0.25f;
  valid.contrast = 1.12f;
  valid.saturation = 1.06f;
  valid.temperature = 0.18f;
  valid.tint = -0.05f;
  valid.agxPunchy = 0.35f;
  valid.liftRgb = {-0.02f, 0.0f, 0.02f};
  valid.fogSunInscatter = 0.65f;
  valid.gammaRgb = {1.0f, 0.98f, 0.96f};
  valid.gainRgb = {1.05f, 1.02f, 0.98f};
  REQUIRE(host.setColorGrading(valid));
  CHECK(host.hasColorGrading());

  // Propagates fogSunInscatter even when AtmosphereOverride is unset.
  FrameLightingData lighting{};
  FogData fog{};
  host.applyAtmosphereOverride(lighting, fog);
  CHECK(fog.sunInscatter == Catch::Approx(0.65f));

  // Invalid inputs fail atomically without mutating prior settings.
  auto bad = valid;
  bad.toneMapOperator = static_cast<atlantis::runtime::RuntimeToneMapOperator>(9u);
  CHECK_FALSE(host.setColorGrading(bad));
  bad = valid;
  bad.contrast = 0.1f;
  CHECK_FALSE(host.setColorGrading(bad));
  bad = valid;
  bad.fogSunInscatter = -0.1f;
  CHECK_FALSE(host.setColorGrading(bad));
  bad = valid;
  bad.gammaRgb[0] = 0.1f;
  CHECK_FALSE(host.setColorGrading(bad));
  bad = valid;
  bad.temperature = kNaN;
  CHECK_FALSE(host.setColorGrading(bad));
  CHECK(host.colorGrading().fogSunInscatter == Catch::Approx(0.65f));

  host.clearColorGrading();
  CHECK_FALSE(host.hasColorGrading());
  CHECK(host.colorGrading().isDefault());

  REQUIRE(host.setColorGrading(valid));
  host.clearAll();
  CHECK_FALSE(host.hasColorGrading());
}

TEST_CASE("Spec 0349: DynamicLightHost validates VolumetricFogSettings atomically and clears on clearAll",
          "[runtime][light_host][spec0349]") {
  const float kNaN = std::numeric_limits<float>::quiet_NaN();
  DynamicLightHost host;
  CHECK_FALSE(host.hasVolumetricFog());
  CHECK_FALSE(host.volumetricFog().active());

  atlantis::runtime::VolumetricFogSettings valid{};
  valid.enabled = true;
  valid.density = 0.04f;
  valid.anisotropy = 0.72f;
  valid.albedoRgb = {0.92f, 0.90f, 0.85f};
  valid.extinctionScale = 1.25f;
  valid.heightBase = 1.5f;
  valid.heightFalloff = 0.2f;
  valid.maxDistance = 80.0f;
  valid.giContribution = 1.5f;
  valid.sunScatteringScale = 2.0f;
  valid.localLightScatteringScale = 1.75f;
  valid.temporalBlend = 0.85f;
  valid.affectSky = 0.9f;
  valid.ambientEmissionRgb = {0.01f, 0.02f, 0.03f};
  REQUIRE(host.setVolumetricFog(valid));
  CHECK(host.hasVolumetricFog());

  const auto viewFog = atlantis::runtime::toRendererVolumetricFog(host.volumetricFog());
  CHECK(viewFog.active());
  CHECK(viewFog.density == Catch::Approx(0.04f));
  CHECK(viewFog.anisotropy == Catch::Approx(0.72f));
  CHECK(viewFog.maxDistance == Catch::Approx(80.0f));

  // Invalid inputs rejected atomically without mutating prior settings.
  auto bad = valid;
  bad.density = -0.01f;
  CHECK_FALSE(host.setVolumetricFog(bad));
  bad = valid;
  bad.density = 2.5f;
  CHECK_FALSE(host.setVolumetricFog(bad));
  bad = valid;
  bad.anisotropy = 0.95f;
  CHECK_FALSE(host.setVolumetricFog(bad));
  bad = valid;
  bad.extinctionScale = 0.05f;
  CHECK_FALSE(host.setVolumetricFog(bad));
  bad = valid;
  bad.maxDistance = 4.0f;
  CHECK_FALSE(host.setVolumetricFog(bad));
  bad = valid;
  bad.temporalBlend = 0.99f;
  CHECK_FALSE(host.setVolumetricFog(bad));
  bad = valid;
  bad.albedoRgb[0] = 1.2f;
  CHECK_FALSE(host.setVolumetricFog(bad));
  bad = valid;
  bad.ambientEmissionRgb[2] = 12.0f;
  CHECK_FALSE(host.setVolumetricFog(bad));
  bad = valid;
  bad.heightBase = kNaN;
  CHECK_FALSE(host.setVolumetricFog(bad));
  CHECK(host.volumetricFog().density == Catch::Approx(0.04f));
  CHECK(host.volumetricFog().maxDistance == Catch::Approx(80.0f));

  host.clearVolumetricFog();
  CHECK_FALSE(host.hasVolumetricFog());
  REQUIRE(host.setVolumetricFog(valid));
  host.clearAll();
  CHECK_FALSE(host.hasVolumetricFog());
}

TEST_CASE("Spec 0356: DynamicLightHost validates, packs, and caches L2 SH for SkyAtmosphereSettings",
          "[runtime][light_host][spec0356]") {
  const float kNaN = std::numeric_limits<float>::quiet_NaN();
  DynamicLightHost host;
  CHECK_FALSE(host.hasSkyAtmosphere());
  CHECK_FALSE(host.hasCloudShadows());
  CHECK(atlantis::runtime::toGpuSkyAtmosphereData(host.skyAtmosphere()).skyParams0[0] == Catch::Approx(0.0f));

  atlantis::runtime::SkyAtmosphereSettings valid{};
  valid.enabled = true;
  valid.driveAmbientSh = true;
  valid.turbidity = 3.2f;
  valid.rayleighScale = 1.15f;
  valid.mieScale = 1.3f;
  valid.mieG = 0.80f;
  valid.sunDiskIntensity = 24.0f;
  valid.sunDiskAngularRadiusDeg = 0.75f;
  valid.exposure = 1.1f;
  valid.zenithTint = {0.82f, 0.92f, 1.05f};
  valid.horizonTint = {0.95f, 0.78f, 0.62f};
  valid.groundAlbedo = {0.16f, 0.15f, 0.12f};
  valid.groundHorizonBlend = 0.22f;
  valid.cloudCoverage = 0.45f;
  valid.cloudShadowStrength = 0.55f;
  valid.cloudLayerOpacity = 0.85f;
  valid.cloudScaleMeters = 220.0f;
  valid.cloudSharpness = 2.4f;
  valid.cloudAltitudeMeters = 480.0f;
  valid.cloudSilverLining = 0.9f;
  valid.cloudWindOffsetXZ = {12.5f, -7.25f};
  REQUIRE(host.setSkyAtmosphere(valid));
  CHECK(host.hasSkyAtmosphere());
  CHECK(host.hasCloudShadows());

  const auto gpu = atlantis::runtime::toGpuSkyAtmosphereData(host.skyAtmosphere());
  CHECK(gpu.skyParams0[0] == Catch::Approx(1.0f));
  CHECK(gpu.skyParams0[1] == Catch::Approx(3.2f));
  CHECK(gpu.cloudParams0[0] == Catch::Approx(0.45f));
  CHECK(gpu.cloudParams0[1] == Catch::Approx(0.55f));
  CHECK(gpu.cloudParams1[0] == Catch::Approx(12.5f));
  CHECK(gpu.cloudParams1[1] == Catch::Approx(-7.25f));

  // Cached SH remains identical across wind drift updates and changes when sun/sky changes.
  FrameLightingData lighting{};
  lighting.directionalLightCount = 1u;
  lighting.directionalLights[0].direction[1] = -0.7f;
  lighting.directionalLights[0].direction[2] = -0.7141428f;
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 0.95f;
  lighting.directionalLights[0].color[2] = 0.88f;
  lighting.directionalLights[0].intensity = 3.0f;
  const auto shA = host.resolveProceduralSkyIrradianceSh(lighting);
  auto drifted = valid;
  drifted.cloudWindOffsetXZ = {99.0f, -44.0f};
  REQUIRE(host.setSkyAtmosphere(drifted));
  const auto shB = host.resolveProceduralSkyIrradianceSh(lighting);
  CHECK(shA == shB);

  // Invalid inputs rejected atomically without clobbering active state.
  auto bad = valid;
  bad.turbidity = 0.5f;
  CHECK_FALSE(host.setSkyAtmosphere(bad));
  bad = valid;
  bad.mieG = 0.99f;
  CHECK_FALSE(host.setSkyAtmosphere(bad));
  bad = valid;
  bad.cloudScaleMeters = 0.5f;
  CHECK_FALSE(host.setSkyAtmosphere(bad));
  bad = valid;
  bad.cloudAltitudeMeters = 5.0f;
  CHECK_FALSE(host.setSkyAtmosphere(bad));
  bad = valid;
  bad.cloudCoverage = 1.2f;
  CHECK_FALSE(host.setSkyAtmosphere(bad));
  bad = valid;
  bad.cloudWindOffsetXZ[0] = kNaN;
  CHECK_FALSE(host.setSkyAtmosphere(bad));
  CHECK(host.skyAtmosphere().turbidity == Catch::Approx(3.2f));
  CHECK(host.skyAtmosphere().cloudWindOffsetXZ[0] == Catch::Approx(99.0f));

  host.clearSkyAtmosphere();
  CHECK_FALSE(host.hasSkyAtmosphere());
  CHECK_FALSE(host.hasCloudShadows());
  REQUIRE(host.setSkyAtmosphere(valid));
  host.clearAll();
  CHECK_FALSE(host.hasSkyAtmosphere());
  CHECK_FALSE(host.hasCloudShadows());
}

TEST_CASE("Spec 0360: DynamicLightHost validates SurfaceRealismSettings atomically and clears on clearAll",
          "[runtime][light_host][spec0360]") {
  const float kNaN = std::numeric_limits<float>::quiet_NaN();
  DynamicLightHost host;
  CHECK_FALSE(host.hasSurfaceRealism());
  CHECK(host.surfaceRealism().shadowSoftnessTan == Catch::Approx(0.0f));
  CHECK(host.surfaceRealism().shadowMaxPenumbraTexels == Catch::Approx(6.0f));
  CHECK(host.surfaceRealism().foliageTranslucency == Catch::Approx(0.0f));
  CHECK(host.surfaceRealism().waterRainIntensity == Catch::Approx(0.0f));

  atlantis::runtime::SurfaceRealismSettings valid{};
  valid.shadowSoftnessTan = 0.032f;
  valid.shadowMaxPenumbraTexels = 7.5f;
  valid.foliageTranslucency = 0.65f;
  valid.waterRainIntensity = 0.90f;
  REQUIRE(host.setSurfaceRealism(valid));
  CHECK(host.hasSurfaceRealism());
  CHECK(host.surfaceRealism().shadowSoftnessTan == Catch::Approx(0.032f));
  CHECK(host.surfaceRealism().shadowMaxPenumbraTexels == Catch::Approx(7.5f));
  CHECK(host.surfaceRealism().foliageTranslucency == Catch::Approx(0.65f));
  CHECK(host.surfaceRealism().waterRainIntensity == Catch::Approx(0.90f));

  // Invalid inputs rejected atomically without mutating prior active state.
  auto bad = valid;
  bad.shadowSoftnessTan = -0.01f;
  CHECK_FALSE(host.setSurfaceRealism(bad));
  bad = valid;
  bad.shadowSoftnessTan = 0.20f;
  CHECK_FALSE(host.setSurfaceRealism(bad));
  bad = valid;
  bad.shadowMaxPenumbraTexels = 0.5f;
  CHECK_FALSE(host.setSurfaceRealism(bad));
  bad = valid;
  bad.shadowMaxPenumbraTexels = 13.0f;
  CHECK_FALSE(host.setSurfaceRealism(bad));
  bad = valid;
  bad.foliageTranslucency = 2.5f;
  CHECK_FALSE(host.setSurfaceRealism(bad));
  bad = valid;
  bad.waterRainIntensity = -0.1f;
  CHECK_FALSE(host.setSurfaceRealism(bad));
  bad = valid;
  bad.waterRainIntensity = kNaN;
  CHECK_FALSE(host.setSurfaceRealism(bad));
  CHECK(host.surfaceRealism().shadowSoftnessTan == Catch::Approx(0.032f));
  CHECK(host.surfaceRealism().waterRainIntensity == Catch::Approx(0.90f));

  host.clearSurfaceRealism();
  CHECK_FALSE(host.hasSurfaceRealism());
  REQUIRE(host.setSurfaceRealism(valid));
  host.clearAll();
  CHECK_FALSE(host.hasSurfaceRealism());
}
