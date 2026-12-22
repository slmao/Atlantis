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
  const auto encV2 = encodeVfxArtifact(ribbon);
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
