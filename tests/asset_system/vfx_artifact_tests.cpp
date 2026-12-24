#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/cook_vfx.h>
#include <atlantis/asset_system/load_vfx.h>
#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/asset_system/vfx_metadata.h>
#include <atlantis/asset_system/vfx_source.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <limits>
#include <vector>

using namespace atlantis::asset_system;

TEST_CASE("Spec 0278 R1: .avfx v1 round-trip encodes and decodes Impact_Metal and Smoke_Column losslessly",
          "[asset_system][vfx]") {
  const VfxProgram impact = makeImpactMetalProgram(24U, 54U);
  REQUIRE(validateVfxProgram(impact).isOk());
  REQUIRE(impact.emitters.size() == 3U);
  CHECK(impact.emitters[0].id == "flash");
  CHECK(impact.emitters[0].burstCount == 1U);
  CHECK(impact.emitters[0].lifeTicksMin == 6U);
  CHECK(impact.emitters[1].id == "sparks");
  CHECK(impact.emitters[1].burstCount == 48U);
  CHECK(impact.emitters[1].lifeTicksMin == 36U);
  CHECK(impact.emitters[2].id == "smoke");
  CHECK(impact.emitters[2].burstCount == 24U);
  CHECK(impact.emitters[2].lifeTicksMin == 54U);

  const auto encoded = encodeVfxArtifact(impact);
  REQUIRE(encoded.isOk());
  REQUIRE(encoded.value().size() > 64U);
  CHECK(static_cast<char>(encoded.value()[0]) == 'A');
  CHECK(static_cast<char>(encoded.value()[1]) == 'V');
  CHECK(static_cast<char>(encoded.value()[2]) == 'F');
  CHECK(static_cast<char>(encoded.value()[3]) == 'X');

  const auto decoded = decodeVfxArtifact(encoded.value());
  REQUIRE(decoded.isOk());
  const VfxProgram& out = decoded.value();
  CHECK(out.id == impact.id);
  CHECK(out.tickHz == 60U);
  CHECK(out.defaultSeed == 42U);
  CHECK(out.boundsMin == impact.boundsMin);
  CHECK(out.boundsMax == impact.boundsMax);
  REQUIRE(out.parameters.size() == impact.parameters.size());
  CHECK(out.parameters[0].id == "intensity");
  CHECK(out.parameters[1].id == "tint");
  REQUIRE(out.emitters.size() == 3U);
  for (std::size_t i = 0; i < 3U; ++i) {
    CHECK(out.emitters[i].id == impact.emitters[i].id);
    CHECK(out.emitters[i].stableHash == computeVfxStableHash(impact.emitters[i].id));
    CHECK(out.emitters[i].burstCount == impact.emitters[i].burstCount);
    CHECK(out.emitters[i].lifeTicksMin == impact.emitters[i].lifeTicksMin);
    CHECK(out.emitters[i].lifeTicksMax == impact.emitters[i].lifeTicksMax);
    CHECK(out.emitters[i].renderMode == impact.emitters[i].renderMode);
    CHECK(out.emitters[i].blendMode == impact.emitters[i].blendMode);
    CHECK(out.emitters[i].proceduralShape == impact.emitters[i].proceduralShape);
    CHECK(out.emitters[i].sizeOverLifeLut == impact.emitters[i].sizeOverLifeLut);
    CHECK(out.emitters[i].colorOverLifeLut == impact.emitters[i].colorOverLifeLut);
  }

  // Re-encoding decoded program is byte-identical.
  const auto reencoded = encodeVfxArtifact(out);
  REQUIRE(reencoded.isOk());
  CHECK(reencoded.value() == encoded.value());

  // Smoke column looping reference program round-trips cleanly.
  const VfxProgram smokeCol = makeSmokeColumnProgram();
  const auto encSmoke = encodeVfxArtifact(smokeCol);
  REQUIRE(encSmoke.isOk());
  const auto decSmoke = decodeVfxArtifact(encSmoke.value());
  REQUIRE(decSmoke.isOk());
  CHECK(decSmoke.value().emitters.size() == 1U);
  CHECK(decSmoke.value().emitters[0].loopCount == 0U);
  CHECK(decSmoke.value().emitters[0].ratePerSecond == Catch::Approx(15.0f));
}

TEST_CASE("Spec 0278 R1: .avfx decoder rejects corrupt magic, unsupported schema, truncation, trailing bytes, and invalid values",
          "[asset_system][vfx]") {
  const VfxProgram valid = makeImpactMetalProgram();
  const auto enc = encodeVfxArtifact(valid);
  REQUIRE(enc.isOk());

  // Too small
  {
    const std::vector<std::byte> tiny{std::byte{'A'}, std::byte{'V'}};
    const auto r = decodeVfxArtifact(tiny);
    REQUIRE(r.isErr());
    CHECK(r.error() == VfxArtifactError::TooSmall);
  }

  // Bad magic
  {
    auto bytes = enc.value();
    bytes[0] = std::byte{'X'};
    const auto r = decodeVfxArtifact(bytes);
    REQUIRE(r.isErr());
    CHECK(r.error() == VfxArtifactError::BadMagic);
  }

  // Unsupported schema version
  {
    auto bytes = enc.value();
    bytes[4] = std::byte{99};
    const auto r = decodeVfxArtifact(bytes);
    REQUIRE(r.isErr());
    CHECK(r.error() == VfxArtifactError::UnsupportedSchema);
  }

  // Truncated payload
  {
    auto bytes = enc.value();
    bytes.resize(bytes.size() - 5U);
    const auto r = decodeVfxArtifact(bytes);
    REQUIRE(r.isErr());
    CHECK(r.error() == VfxArtifactError::MalformedData);
  }

  // Trailing garbage bytes
  {
    auto bytes = enc.value();
    bytes.push_back(std::byte{0x42});
    const auto r = decodeVfxArtifact(bytes);
    REQUIRE(r.isErr());
    CHECK(r.error() == VfxArtifactError::MalformedData);
  }

  // Validation rejects NaN, zero lifetime, duplicate emitter id, inverted bounds.
  {
    VfxProgram bad = valid;
    bad.emitters[0].lifeTicksMin = 0U;
    CHECK(encodeVfxArtifact(bad).isErr());
  }
  {
    VfxProgram bad = valid;
    bad.emitters[1].id = bad.emitters[0].id;
    CHECK(encodeVfxArtifact(bad).isErr());
  }
  {
    VfxProgram bad = valid;
    bad.emitters[0].hdrIntensity = std::numeric_limits<float>::quiet_NaN();
    CHECK(encodeVfxArtifact(bad).isErr());
  }
  {
    VfxProgram bad = valid;
    bad.boundsMin = {5.0f, 0.0f, 0.0f};
    bad.boundsMax = {1.0f, 1.0f, 1.0f};
    CHECK(encodeVfxArtifact(bad).isErr());
  }
  {
    VfxProgram bad = valid;
    bad.tickHz = 0U;
    CHECK(encodeVfxArtifact(bad).isErr());
  }
}

TEST_CASE("Spec 0278 R1: FNV-1a stable emitter hashes match canonical golden constants", "[asset_system][vfx]") {
  CHECK(computeVfxStableHash("flash") != computeVfxStableHash("sparks"));
  CHECK(computeVfxStableHash("sparks") != computeVfxStableHash("smoke"));
  CHECK(computeVfxStableHash("flash") == computeVfxStableHash("flash"));
  // Standard FNV-1a 32-bit empty vector check.
  CHECK(computeVfxStableHash("") == 2166136261U);
}

TEST_CASE("Spec 0285 R1: .avfx v2 encodes F2 fields, decodes legacy v1 bytes, and cooks/loads .vfx.json sources",
          "[asset_system][vfx]") {
  // 1. Legacy .avfx v1 backward-compatible decode fills F2 defaults cleanly.
  const VfxProgram impact = makeImpactMetalProgram();
  const auto encV1 = encodeVfxArtifactV1(impact);
  REQUIRE(encV1.isOk());
  CHECK(std::to_integer<std::uint8_t>(encV1.value()[4]) == 1U);
  const auto decFromV1 = decodeVfxArtifact(encV1.value());
  REQUIRE(decFromV1.isOk());
  CHECK(decFromV1.value().emitters.size() == 3U);
  CHECK_FALSE(decFromV1.value().emitters[0].flipbookBlend);
  CHECK(decFromV1.value().emitters[0].softFadeMeters == Catch::Approx(0.0f));
  CHECK(decFromV1.value().emitters[0].ribbonMaxPoints == 32U);

  // 2. .avfx v2 round-trips Ribbon, softFadeMeters, and flipbookBlend losslessly; v1 encoder rejects Ribbon.
  VfxProgram ribbon = makeRibbonTrailProgram();
  ribbon.emitters[0].softFadeMeters = 0.65f;
  ribbon.emitters[0].flipbookBlend = true;
  CHECK(encodeVfxArtifactV1(ribbon).isErr());
  const auto encV2 = encodeVfxArtifactV2(ribbon);
  REQUIRE(encV2.isOk());
  CHECK(std::to_integer<std::uint8_t>(encV2.value()[4]) == 2U);
  const auto decV2 = decodeVfxArtifact(encV2.value());
  REQUIRE(decV2.isOk());
  CHECK(decV2.value().emitters[0].renderMode == VfxRenderMode::Ribbon);
  CHECK(decV2.value().emitters[0].flipbookBlend);
  CHECK(decV2.value().emitters[0].softFadeMeters == Catch::Approx(0.65f));
  CHECK(decV2.value().emitters[0].ribbonMaxPoints == 48U);
  CHECK(decV2.value().emitters[0].ribbonTeleportDist == Catch::Approx(3.5f));
  CHECK(decV2.value().emitters[0].ribbonWidth == Catch::Approx(0.32f));

  // 3. Native .vfx.json parser + cookVfx + loadVfxProgram round-trip.
  const std::filesystem::path tmpDir =
      std::filesystem::temp_directory_path() / "atlantis_vfx_f2_cook_test";
  std::error_code ec;
  std::filesystem::remove_all(tmpDir, ec);
  std::filesystem::create_directories(tmpDir, ec);
  const std::filesystem::path srcPath = tmpDir / "test_trail.vfx.json";
  const std::filesystem::path outAvfx = tmpDir / "test_trail.avfx";
  const std::filesystem::path outMeta = tmpDir / "test_trail.avfx.meta.txt";
  {
    std::ofstream f(srcPath, std::ios::binary | std::ios::trunc);
    f << R"({
      "schema": "atlantis.vfx/1",
      "id": "fx.test_trail",
      "tickHz": 60,
      "seed": 99,
      "boundsMin": [-2.0, -2.0, -2.0],
      "boundsMax": [2.0, 2.0, 2.0],
      "parameters": [
        {"id": "intensity", "type": "float", "defaultValue": [1.0, 0.0, 0.0, 1.0], "minValue": 0.0, "maxValue": 4.0}
      ],
      "emitters": [
        {
          "id": "ribbon_main",
          "renderMode": "ribbon",
          "blendMode": "premultipliedAlpha",
          "proceduralShape": "texture",
          "lifeTicksMin": 20,
          "lifeTicksMax": 20,
          "flipbookCols": 2,
          "flipbookRows": 2,
          "flipbookBlend": true,
          "softFadeMeters": 0.5,
          "ribbonMaxPoints": 40,
          "ribbonMinSegmentDist": 0.1,
          "ribbonTeleportDist": 5.0,
          "ribbonUvTileLength": 1.25,
          "ribbonWidth": 0.4
        }
      ]
    })";
  }

  const auto guid = parseAssetGuid("a1f20285-9999-4a2b-8c3d-100000000099").value();
  const auto cooked = cookVfx(srcPath, "vfx/test_trail.vfx.json", guid, outAvfx, outMeta);
  REQUIRE(cooked.isOk());

  const auto loaded = loadVfxProgram(outAvfx, outMeta, guid);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().id == "fx.test_trail");
  CHECK(loaded.value().defaultSeed == 99U);
  REQUIRE(loaded.value().emitters.size() == 1U);
  CHECK(loaded.value().emitters[0].renderMode == VfxRenderMode::Ribbon);
  CHECK(loaded.value().emitters[0].flipbookBlend);
  CHECK(loaded.value().emitters[0].softFadeMeters == Catch::Approx(0.5f));
  CHECK(loaded.value().emitters[0].ribbonMaxPoints == 40U);
  CHECK(loaded.value().emitters[0].ribbonUvTileLength == Catch::Approx(1.25f));
  CHECK(loaded.value().emitters[0].ribbonWidth == Catch::Approx(0.4f));

  // Wrong expected GUID is rejected.
  const auto wrongGuid = parseAssetGuid("a1f20285-8888-4a2b-8c3d-100000000088").value();
  CHECK(loadVfxProgram(outAvfx, outMeta, wrongGuid).isErr());

  // Unsupported JSON schema is rejected cleanly.
  CHECK(parseVfxSource(R"({"schema":"atlantis.vfx/99","id":"bad","emitters":[]})").isErr());

  std::filesystem::remove_all(tmpDir, ec);
}

TEST_CASE("Spec 0289 R1: .avfx v3 sub-emitters, DAG/depth validation, v1/v2 backward-compat decode, and firework_burst cook/load",
          "[asset_system][vfx]") {
  // 1. Firework_Burst (.avfx v3) round-trips triggeredOnly, lightingInfluence, fogInfluence, and subEmitters losslessly.
  const VfxProgram firework = makeFireworkBurstProgram();
  REQUIRE(validateVfxProgram(firework).isOk());
  REQUIRE(firework.emitters.size() == 3U);
  REQUIRE(firework.emitters[0].subEmitters.size() == 2U);

  const auto encV3 = encodeVfxArtifactV3(firework);
  REQUIRE(encV3.isOk());
  CHECK(std::to_integer<std::uint8_t>(encV3.value()[4]) == 3U);
  const auto decV3 = decodeVfxArtifact(encV3.value());
  REQUIRE(decV3.isOk());
  const VfxProgram& out = decV3.value();
  CHECK(out.id == "fx.firework_burst");
  REQUIRE(out.emitters.size() == 3U);
  CHECK_FALSE(out.emitters[0].triggeredOnly);
  CHECK(out.emitters[0].fogInfluence == Catch::Approx(0.35f));
  REQUIRE(out.emitters[0].subEmitters.size() == 2U);
  CHECK(out.emitters[0].subEmitters[0].trigger == VfxSubEmitterTrigger::OnDeath);
  CHECK(out.emitters[0].subEmitters[0].targetEmitterIndex == 1U);
  CHECK(out.emitters[0].subEmitters[0].spawnCount == 24U);
  CHECK(out.emitters[0].subEmitters[0].inheritVelocity == Catch::Approx(0.20f));
  CHECK(out.emitters[0].subEmitters[0].inheritColor);
  CHECK(out.emitters[0].subEmitters[1].targetEmitterIndex == 2U);
  CHECK(out.emitters[0].subEmitters[1].spawnCount == 8U);
  CHECK_FALSE(out.emitters[0].subEmitters[1].inheritColor);
  CHECK(out.emitters[1].triggeredOnly);
  CHECK(out.emitters[2].triggeredOnly);
  CHECK(out.emitters[2].lightingInfluence == Catch::Approx(0.85f));
  CHECK(out.emitters[2].fogInfluence == Catch::Approx(0.90f));
  CHECK(encodeVfxArtifactV3(out).value() == encV3.value());

  // 2. Legacy v2 bytes decode cleanly with F3 defaults (lighting=0, fog=0, triggeredOnly=false, subEmitters empty).
  const VfxProgram impact = makeImpactMetalProgram();
  const auto encV2 = encodeVfxArtifactV2(impact);
  REQUIRE(encV2.isOk());
  const auto decFromV2 = decodeVfxArtifact(encV2.value());
  REQUIRE(decFromV2.isOk());
  CHECK_FALSE(decFromV2.value().emitters[0].triggeredOnly);
  CHECK(decFromV2.value().emitters[0].lightingInfluence == Catch::Approx(0.0f));
  CHECK(decFromV2.value().emitters[0].fogInfluence == Catch::Approx(0.0f));
  CHECK(decFromV2.value().emitters[0].subEmitters.empty());

  // 3. Static DAG validation rejects self-trigger, 2-cycle, depth-3 chain, Ribbon target, and out-of-range lighting/fog.
  {
    VfxProgram selfLoop = firework;
    selfLoop.emitters[0].subEmitters = {{.trigger = VfxSubEmitterTrigger::OnDeath, .targetEmitterIndex = 0U, .spawnCount = 2U}};
    CHECK(validateVfxProgram(selfLoop).isErr());
  }
  {
    VfxProgram twoCycle = firework;
    twoCycle.emitters[1].subEmitters = {{.trigger = VfxSubEmitterTrigger::OnDeath, .targetEmitterIndex = 0U, .spawnCount = 2U}};
    CHECK(validateVfxProgram(twoCycle).isErr());
  }
  {
    // Depth-3 chain: 0 -> 1 -> 2 -> 3 exceeds kVfxMaxSubEmitterDepth (2).
    VfxProgram deep = firework;
    VfxEmitterProgram e3 = deep.emitters[2];
    e3.id = "ember_tail";
    e3.stableHash = computeVfxStableHash(e3.id);
    deep.emitters.push_back(e3);
    deep.emitters[0].subEmitters = {{.trigger = VfxSubEmitterTrigger::OnDeath, .targetEmitterIndex = 1U, .spawnCount = 2U}};
    deep.emitters[1].subEmitters = {{.trigger = VfxSubEmitterTrigger::OnDeath, .targetEmitterIndex = 2U, .spawnCount = 2U}};
    deep.emitters[2].subEmitters = {{.trigger = VfxSubEmitterTrigger::OnDeath, .targetEmitterIndex = 3U, .spawnCount = 2U}};
    CHECK(validateVfxProgram(deep).isErr());
    // Trimming to depth-2 (0 -> 1 -> 2) passes!
    deep.emitters[2].subEmitters.clear();
    CHECK(validateVfxProgram(deep).isOk());
  }
  {
    VfxProgram ribTarget = firework;
    ribTarget.emitters[1].renderMode = VfxRenderMode::Ribbon;
    CHECK(validateVfxProgram(ribTarget).isErr());
  }
  {
    VfxProgram badLight = firework;
    badLight.emitters[2].lightingInfluence = 1.25f;
    CHECK(validateVfxProgram(badLight).isErr());
  }
  {
    VfxProgram badFog = firework;
    badFog.emitters[2].fogInfluence = -0.1f;
    CHECK(validateVfxProgram(badFog).isErr());
  }
  {
    VfxProgram badSpawnCount = firework;
    badSpawnCount.emitters[0].subEmitters[0].spawnCount = kVfxMaxSubEmitterSpawnCount + 1U;
    CHECK(validateVfxProgram(badSpawnCount).isErr());
  }

  // 4. Native JSON cookVfx + loadVfxProgram round-trip with subEmitters targetEmitterId resolution.
  const std::filesystem::path tmpDir =
      std::filesystem::temp_directory_path() / "atlantis_vfx_f3_cook_test";
  std::error_code ec;
  std::filesystem::remove_all(tmpDir, ec);
  std::filesystem::create_directories(tmpDir, ec);
  const std::filesystem::path srcPath = tmpDir / "firework_test.vfx.json";
  const std::filesystem::path outAvfx = tmpDir / "firework_test.avfx";
  const std::filesystem::path outMeta = tmpDir / "firework_test.avfx.meta.txt";
  {
    std::ofstream f(srcPath, std::ios::binary | std::ios::trunc);
    f << R"({
      "schema": "atlantis.vfx/1",
      "id": "fx.firework_test",
      "tickHz": 60,
      "seed": 108,
      "boundsMin": [-4.0, -1.0, -4.0],
      "boundsMax": [4.0, 8.0, 4.0],
      "emitters": [
        {
          "id": "shell",
          "burstCount": 1,
          "capacity": 4,
          "lifeTicksMin": 18,
          "lifeTicksMax": 18,
          "fogInfluence": 0.4,
          "subEmitters": [
            {"trigger": "onDeath", "targetEmitterId": "sparks", "spawnCount": 12, "probability": 1.0, "inheritVelocity": 0.25, "inheritColor": true}
          ]
        },
        {
          "id": "sparks",
          "triggeredOnly": true,
          "burstCount": 0,
          "capacity": 64,
          "lifeTicksMin": 20,
          "lifeTicksMax": 20,
          "lightingInfluence": 0.75,
          "fogInfluence": 0.85
        }
      ]
    })";
  }
  const auto guid = parseAssetGuid("a1f20287-9999-4a2b-8c3d-100000000099").value();
  REQUIRE(cookVfx(srcPath, "vfx/firework_test.vfx.json", guid, outAvfx, outMeta).isOk());
  const auto loaded = loadVfxProgram(outAvfx, outMeta, guid);
  REQUIRE(loaded.isOk());
  REQUIRE(loaded.value().emitters.size() == 2U);
  REQUIRE(loaded.value().emitters[0].subEmitters.size() == 1U);
  CHECK(loaded.value().emitters[0].subEmitters[0].targetEmitterIndex == 1U);
  CHECK(loaded.value().emitters[0].subEmitters[0].spawnCount == 12U);
  CHECK(loaded.value().emitters[1].triggeredOnly);
  CHECK(loaded.value().emitters[1].lightingInfluence == Catch::Approx(0.75f));
  CHECK(loaded.value().emitters[1].fogInfluence == Catch::Approx(0.85f));
  std::filesystem::remove_all(tmpDir, ec);
}

TEST_CASE("Spec 0290 R1: .avfx v4 forces, collision (OnCollision), 3D Mesh validation, v3 backward-compat decode, and F4 cook/load",
          "[asset_system][vfx]") {
  // 1. Arcane_Vortex & Debris_Shatter round-trip losslessly in .avfx v4 (version byte == 4U).
  const VfxProgram vortex = makeArcaneVortexProgram();
  const VfxProgram debris = makeDebrisShatterProgram();
  REQUIRE(validateVfxProgram(vortex).isOk());
  REQUIRE(validateVfxProgram(debris).isOk());

  // Legacy v3 encoder rejects F4 features (Mesh, turbulence, vortex, collision, OnCollision).
  CHECK(encodeVfxArtifactV3(vortex).isErr());
  CHECK(encodeVfxArtifactV3(debris).isErr());

  const auto encVortex = encodeVfxArtifact(vortex);
  REQUIRE(encVortex.isOk());
  CHECK(std::to_integer<std::uint8_t>(encVortex.value()[4]) == kVfxArtifactSchemaVersion);
  const auto decVortex = decodeVfxArtifact(encVortex.value());
  REQUIRE(decVortex.isOk());
  CHECK(decVortex.value().emitters[0].turbulenceStrength == Catch::Approx(4.2f));
  CHECK(decVortex.value().emitters[0].vortexStrength == Catch::Approx(9.5f));
  CHECK(decVortex.value().emitters[1].renderMode == VfxRenderMode::Mesh);
  CHECK(decVortex.value().emitters[1].meshShape == VfxMeshShape::Octahedron);
  CHECK(decVortex.value().emitters[2].meshShape == VfxMeshShape::Ring);
  CHECK(encodeVfxArtifact(decVortex.value()).value() == encVortex.value());

  const auto encDebris = encodeVfxArtifact(debris);
  REQUIRE(encDebris.isOk());
  const auto decDebris = decodeVfxArtifact(encDebris.value());
  REQUIRE(decDebris.isOk());
  CHECK(decDebris.value().emitters[0].collisionMode == VfxCollisionMode::Bounce);
  CHECK(decDebris.value().emitters[0].collisionBounce == Catch::Approx(0.48f));
  CHECK(decDebris.value().emitters[0].collisionFriction == Catch::Approx(0.32f));
  CHECK(decDebris.value().emitters[0].meshShape == VfxMeshShape::Shard);
  REQUIRE(decDebris.value().emitters[0].subEmitters.size() == 2U);
  CHECK(decDebris.value().emitters[0].subEmitters[0].trigger == VfxSubEmitterTrigger::OnCollision);
  CHECK(decDebris.value().emitters[1].collisionMode == VfxCollisionMode::Kill);
  CHECK(encodeVfxArtifact(decDebris.value()).value() == encDebris.value());

  // 2. Legacy v3 decode fills F4 defaults cleanly.
  const auto encLegacyV3 = encodeVfxArtifactV3(makeFireworkBurstProgram());
  REQUIRE(encLegacyV3.isOk());
  const auto decLegacyV3 = decodeVfxArtifact(encLegacyV3.value());
  REQUIRE(decLegacyV3.isOk());
  CHECK(decLegacyV3.value().emitters[0].turbulenceStrength == Catch::Approx(0.0f));
  CHECK(decLegacyV3.value().emitters[0].vortexStrength == Catch::Approx(0.0f));
  CHECK(decLegacyV3.value().emitters[0].collisionMode == VfxCollisionMode::None);
  CHECK(decLegacyV3.value().emitters[0].meshShape == VfxMeshShape::None);

  // 3. F4 validation rejects Mesh without meshShape, invalid bounce/frequency, and OnCollision cycles.
  {
    VfxProgram badMesh = debris;
    badMesh.emitters[0].meshShape = VfxMeshShape::None;
    CHECK(validateVfxProgram(badMesh).isErr());
  }
  {
    VfxProgram badFreq = vortex;
    badFreq.emitters[0].turbulenceFrequency = 0.0f;
    CHECK(validateVfxProgram(badFreq).isErr());
  }
  {
    VfxProgram badBounce = debris;
    badBounce.emitters[0].collisionBounce = 1.5f;
    CHECK(validateVfxProgram(badBounce).isErr());
  }
  {
    VfxProgram badCycle = debris;
    badCycle.emitters[1].subEmitters.push_back(
        {.trigger = VfxSubEmitterTrigger::OnCollision, .targetEmitterIndex = 0U, .spawnCount = 2U});
    CHECK(validateVfxProgram(badCycle).isErr());
  }

  // 4. Native JSON cookVfx + loadVfxProgram for F4 JSON fields.
  const std::filesystem::path tmpDir = std::filesystem::temp_directory_path() / "atlantis_vfx_f4_cook_test";
  std::error_code ec;
  std::filesystem::remove_all(tmpDir, ec);
  std::filesystem::create_directories(tmpDir, ec);
  const std::filesystem::path srcPath = tmpDir / "f4_test.vfx.json";
  const std::filesystem::path outAvfx = tmpDir / "f4_test.avfx";
  const std::filesystem::path outMeta = tmpDir / "f4_test.avfx.meta.txt";
  {
    std::ofstream f(srcPath, std::ios::binary | std::ios::trunc);
    f << R"({
      "schema": "atlantis.vfx/1",
      "id": "fx.f4_test",
      "tickHz": 60,
      "seed": 307,
      "emitters": [
        {
          "id": "shards",
          "renderMode": "mesh",
          "meshShape": "shard",
          "meshScale": [0.8, 1.4, 0.7],
          "spinAxis": [0.0, 0.0, 0.0],
          "burstCount": 6,
          "capacity": 16,
          "lifeTicksMin": 60,
          "lifeTicksMax": 60,
          "turbulenceStrength": 2.5,
          "turbulenceFrequency": 0.9,
          "turbulenceScrollSpeed": 0.6,
          "vortexStrength": 4.0,
          "vortexPull": 1.5,
          "collisionMode": "bounce",
          "collisionPlaneY": 0.0,
          "collisionBounce": 0.55,
          "collisionFriction": 0.2,
          "collisionRadius": 0.1,
          "subEmitters": [
            {"trigger": "onCollision", "targetEmitterId": "sparks", "spawnCount": 3, "probability": 1.0, "inheritVelocity": 0.2, "inheritColor": false}
          ]
        },
        {
          "id": "sparks",
          "triggeredOnly": true,
          "burstCount": 0,
          "capacity": 64,
          "lifeTicksMin": 16,
          "lifeTicksMax": 16,
          "collisionMode": "kill"
        }
      ]
    })";
  }
  const auto guid = parseAssetGuid("a1f20290-9999-4a2b-8c3d-100000000099").value();
  REQUIRE(cookVfx(srcPath, "vfx/f4_test.vfx.json", guid, outAvfx, outMeta).isOk());
  const auto loaded = loadVfxProgram(outAvfx, outMeta, guid);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().emitters[0].renderMode == VfxRenderMode::Mesh);
  CHECK(loaded.value().emitters[0].meshShape == VfxMeshShape::Shard);
  CHECK(loaded.value().emitters[0].collisionMode == VfxCollisionMode::Bounce);
  CHECK(loaded.value().emitters[0].turbulenceStrength == Catch::Approx(2.5f));
  CHECK(loaded.value().emitters[0].vortexStrength == Catch::Approx(4.0f));
  REQUIRE(loaded.value().emitters[0].subEmitters.size() == 1U);
  CHECK(loaded.value().emitters[0].subEmitters[0].trigger == VfxSubEmitterTrigger::OnCollision);
  CHECK(loaded.value().emitters[1].collisionMode == VfxCollisionMode::Kill);
  std::filesystem::remove_all(tmpDir, ec);
}

TEST_CASE("Spec 0291 R1: .avfx v5 codec, v4 backward-compat decode, F5 validation, and JSON cook",
          "[asset_system][vfx]") {
  const auto sphereGuid = parseAssetGuid("2a7871dd-c3f2-4561-8d94-2a5d4982bc06").value();

  // 1. .avfx v5 encodes and decodes GPU Compute + Depth Collision + Custom StaticMesh GUID losslessly.
  VfxProgram f5{};
  f5.id = "fx.f5_codec_test";
  f5.tickHz = 60U;
  f5.defaultSeed = 509U;

  VfxEmitterProgram gpuEm{};
  gpuEm.id = "gpu_embers";
  gpuEm.stableHash = computeVfxStableHash(gpuEm.id);
  gpuEm.renderMode = VfxRenderMode::StretchedBillboard;
  gpuEm.blendMode = VfxBlendMode::Additive;
  gpuEm.simulationTier = VfxSimulationTier::GpuCompute;
  gpuEm.depthCollisionMode = VfxDepthCollisionMode::Bounce;
  gpuEm.depthCollisionThickness = 0.45f;
  gpuEm.burstCount = 512U;
  gpuEm.capacity = 4096U;
  gpuEm.lifeTicksMin = 40U;
  gpuEm.lifeTicksMax = 80U;
  gpuEm.colorOverLifeLut = makeIdentityVfxColorLut();

  VfxEmitterProgram meshEm{};
  meshEm.id = "custom_orbs";
  meshEm.stableHash = computeVfxStableHash(meshEm.id);
  meshEm.renderMode = VfxRenderMode::Mesh;
  meshEm.meshShape = VfxMeshShape::None;  // Permitted in v5 because customMeshAssetGuid is set!
  meshEm.customMeshAssetGuid = sphereGuid;
  meshEm.burstCount = 12U;
  meshEm.capacity = 32U;
  meshEm.lifeTicksMin = 60U;
  meshEm.lifeTicksMax = 60U;
  meshEm.colorOverLifeLut = makeIdentityVfxColorLut();

  f5.emitters = {gpuEm, meshEm};
  REQUIRE(validateVfxProgram(f5).isOk());

  const auto encV5 = encodeVfxArtifact(f5);
  REQUIRE(encV5.isOk());
  CHECK(std::to_integer<std::uint8_t>(encV5.value()[4]) == 5U);
  const auto decV5 = decodeVfxArtifact(encV5.value());
  REQUIRE(decV5.isOk());
  REQUIRE(decV5.value().emitters.size() == 2U);
  CHECK(decV5.value().emitters[0].simulationTier == VfxSimulationTier::GpuCompute);
  CHECK(decV5.value().emitters[0].depthCollisionMode == VfxDepthCollisionMode::Bounce);
  CHECK(decV5.value().emitters[0].depthCollisionThickness == Catch::Approx(0.45f));
  CHECK(decV5.value().emitters[0].customMeshAssetGuid == AssetGuid{});
  CHECK(decV5.value().emitters[1].simulationTier == VfxSimulationTier::CpuDeterministic);
  CHECK(decV5.value().emitters[1].meshShape == VfxMeshShape::None);
  CHECK(decV5.value().emitters[1].customMeshAssetGuid == sphereGuid);
  CHECK(encodeVfxArtifact(decV5.value()).value() == encV5.value());

  // 2. Legacy .avfx v4 decodes cleanly with F5 defaults.
  const auto encLegacyV4 = encodeVfxArtifactV4(makeArcaneVortexProgram());
  REQUIRE(encLegacyV4.isOk());
  CHECK(std::to_integer<std::uint8_t>(encLegacyV4.value()[4]) == 4U);
  const auto decLegacyV4 = decodeVfxArtifact(encLegacyV4.value());
  REQUIRE(decLegacyV4.isOk());
  CHECK(decLegacyV4.value().emitters[0].simulationTier == VfxSimulationTier::CpuDeterministic);
  CHECK(decLegacyV4.value().emitters[0].depthCollisionMode == VfxDepthCollisionMode::Off);
  CHECK(decLegacyV4.value().emitters[0].depthCollisionThickness == Catch::Approx(0.35f));
  CHECK(decLegacyV4.value().emitters[0].customMeshAssetGuid == AssetGuid{});

  // 3. F5 validation rules reject invalid combinations.
  {
    VfxProgram badGpuRibbon = f5;
    badGpuRibbon.emitters[0].renderMode = VfxRenderMode::Ribbon;
    CHECK(validateVfxProgram(badGpuRibbon).isErr());
  }
  {
    VfxProgram badGpuTriggered = f5;
    badGpuTriggered.emitters[0].triggeredOnly = true;
    CHECK(validateVfxProgram(badGpuTriggered).isErr());
  }
  {
    VfxProgram badGpuSub = f5;
    badGpuSub.emitters[0].subEmitters.push_back(
        {.trigger = VfxSubEmitterTrigger::OnDeath, .targetEmitterIndex = 1U, .spawnCount = 2U});
    CHECK(validateVfxProgram(badGpuSub).isErr());
  }
  {
    VfxProgram badCustomOnSprite = f5;
    badCustomOnSprite.emitters[0].customMeshAssetGuid = sphereGuid;
    CHECK(validateVfxProgram(badCustomOnSprite).isErr());
  }
  {
    VfxProgram badThickness = f5;
    badThickness.emitters[0].depthCollisionThickness = 0.001f;
    CHECK(validateVfxProgram(badThickness).isErr());
  }

  // 4. Native JSON cookVfx + loadVfxProgram for F5 fields.
  const std::filesystem::path tmpDir = std::filesystem::temp_directory_path() / "atlantis_vfx_f5_cook_test";
  std::error_code ec;
  std::filesystem::remove_all(tmpDir, ec);
  std::filesystem::create_directories(tmpDir, ec);
  const std::filesystem::path srcPath = tmpDir / "f5_test.vfx.json";
  const std::filesystem::path outAvfx = tmpDir / "f5_test.avfx";
  const std::filesystem::path outMeta = tmpDir / "f5_test.avfx.meta.txt";
  {
    std::ofstream f(srcPath, std::ios::binary | std::ios::trunc);
    f << R"({
      "schema": "atlantis.vfx/1",
      "id": "fx.f5_json_test",
      "tickHz": 60,
      "seed": 509,
      "emitters": [
        {
          "id": "gpu_embers",
          "renderMode": "stretchedBillboard",
          "blendMode": "additive",
          "simulationTier": "gpu_compute",
          "depthCollisionMode": "kill",
          "depthCollisionThickness": 0.6,
          "burstCount": 256,
          "capacity": 2048,
          "lifeTicksMin": 60,
          "lifeTicksMax": 90
        },
        {
          "id": "custom_orbs",
          "renderMode": "mesh",
          "meshShape": "none",
          "customMeshAssetGuid": "2a7871dd-c3f2-4561-8d94-2a5d4982bc06",
          "burstCount": 8,
          "capacity": 16,
          "lifeTicksMin": 60,
          "lifeTicksMax": 60
        }
      ]
    })";
  }
  const auto guid = parseAssetGuid("a1f20291-9999-4a2b-8c3d-100000000099").value();
  REQUIRE(cookVfx(srcPath, "vfx/f5_test.vfx.json", guid, outAvfx, outMeta).isOk());
  const auto loaded = loadVfxProgram(outAvfx, outMeta, guid);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().emitters[0].simulationTier == VfxSimulationTier::GpuCompute);
  CHECK(loaded.value().emitters[0].depthCollisionMode == VfxDepthCollisionMode::Kill);
  CHECK(loaded.value().emitters[0].depthCollisionThickness == Catch::Approx(0.6f));
  CHECK(loaded.value().emitters[1].customMeshAssetGuid == sphereGuid);
  std::filesystem::remove_all(tmpDir, ec);
}

TEST_CASE("Spec 0302 R1 & R4: Strict 60 Hz tickHz validation and CPU-to-GPU sub-emitter rejection",
          "[asset_system][vfx]") {
  // R4: V1 locks tickHz strictly to 60 Hz.
  for (const std::uint32_t badHz : {0U, 30U, 59U, 61U, 120U, 240U}) {
    VfxProgram p = makeImpactMetalProgram();
    p.tickHz = badHz;
    const auto res = validateVfxProgram(p);
    REQUIRE(res.isErr());
    CHECK(res.error() == VfxArtifactError::InvalidValue);
  }
  {
    VfxProgram ok = makeImpactMetalProgram();
    ok.tickHz = 60U;
    CHECK(validateVfxProgram(ok).isOk());
  }

  // R1: Sub-emitter rules targeting a GpuCompute emitter are rejected deterministically.
  VfxProgram fw = makeFireworkBurstProgram();
  REQUIRE(fw.emitters.size() >= 3U);
  fw.emitters[1].triggeredOnly = false;
  fw.emitters[1].simulationTier = VfxSimulationTier::GpuCompute;
  const auto subErr = validateVfxProgram(fw);
  REQUIRE(subErr.isErr());
  CHECK(subErr.error() == VfxArtifactError::InvalidEmitter);
}
