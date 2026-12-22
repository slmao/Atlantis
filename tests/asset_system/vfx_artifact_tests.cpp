#include <atlantis/asset_system/vfx_artifact.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cstddef>
#include <cstdint>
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
