// Spec 0274 M4 / ADR 0311 D3: GPU-independent unit tests for atlantis::runtime::DecalHost
// (generational texture registry, atomic command validation, OBB matrix/inverse accuracy,
// frustum culling, and deterministic (sortOrder, blendMode, textureHandle) batch coalescing).

#include <atlantis/runtime/decal_host.h>

#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <limits>
#include <vector>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::renderer::DecalBlendMode;
using atlantis::renderer::DecalShape;
using atlantis::runtime::DecalHost;
using atlantis::runtime::ProjectedDecalCommand;

[[nodiscard]] std::array<float, 16> mulMat4(const std::array<float, 16>& a, const std::array<float, 16>& b) {
  std::array<float, 16> out{};
  for (std::size_t col = 0; col < 4; ++col) {
    for (std::size_t row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (std::size_t k = 0; k < 4; ++k) sum += a[k * 4 + row] * b[col * 4 + k];
      out[col * 4 + row] = sum;
    }
  }
  return out;
}

[[nodiscard]] std::array<float, 16> makeSimpleClipMatrix() {
  // Camera at (0, 2, 6) looking down -Z (view = T(0, -2, -6)), perspective 90 deg, near=0.5, far=30.
  const std::array<float, 16> view{
      1, 0, 0, 0,
      0, 1, 0, 0,
      0, 0, 1, 0,
      0, -2, -6, 1,
  };
  constexpr float nearZ = 0.5f;
  constexpr float farZ = 30.0f;
  const std::array<float, 16> proj{
      1.0f, 0.0f, 0.0f, 0.0f,
      0.0f, -1.0f, 0.0f, 0.0f,
      0.0f, 0.0f, farZ / (nearZ - farZ), -1.0f,
      0.0f, 0.0f, (farZ * nearZ) / (nearZ - farZ), 0.0f,
  };
  return mulMat4(proj, view);
}

[[nodiscard]] ProjectedDecalCommand makeValidDecal(float x = 0.0f, float z = 0.0f) {
  return ProjectedDecalCommand{
      .position = {x, 0.0f, z},
      .eulerRadians = {0.0f, 0.0f, 0.0f},
      .halfExtents = {1.5f, 1.0f, 1.5f},
      .color = {1.0f, 0.5f, 0.25f, 0.85f},
      .shapeParams = {0.35f, 8.0f, 0.0f},
      .normalFadeMin = 0.25f,
      .verticalFade = 0.15f,
      .uvScale = {1.0f, 1.0f},
      .shape = DecalShape::Ring,
      .blendMode = DecalBlendMode::AlphaBlend,
      .textureHandle = 0u,
      .sortOrder = 0,
  };
}

}  // namespace

TEST_CASE("DecalHost generational RGBA8 texture registry validates bounds, stale handles, and capacity",
          "[runtime][decal_host]") {
  DecalHost host;
  CHECK(host.isValidTextureHandle(0u));
  CHECK_FALSE(host.releaseTexture(0u));
  CHECK(host.liveTextureCount() == 0u);

  const std::array<std::uint8_t, 16> rgba2x2{};
  // Invalid dimensions or byte count rejected.
  CHECK_FALSE(host.registerTextureRgba8(0u, 2u, rgba2x2).has_value());
  CHECK_FALSE(host.registerTextureRgba8(2u, 0u, rgba2x2).has_value());
  CHECK_FALSE(host.registerTextureRgba8(DecalHost::kMaxTextureDim + 1u, 1u, rgba2x2).has_value());
  CHECK_FALSE(host.registerTextureRgba8(2u, 2u, std::span(rgba2x2).first(12)).has_value());

  const auto h1 = host.registerTextureRgba8(2u, 2u, rgba2x2, false);
  REQUIRE(h1.has_value());
  CHECK(*h1 != 0u);
  CHECK(host.isValidTextureHandle(*h1));
  CHECK(host.liveTextureCount() == 1u);

  // Releasing invalidates handle; re-registering reuses slot with bumped generation.
  CHECK(host.releaseTexture(*h1));
  CHECK_FALSE(host.isValidTextureHandle(*h1));
  CHECK_FALSE(host.releaseTexture(*h1));
  CHECK(host.liveTextureCount() == 0u);

  const auto h2 = host.registerTextureRgba8(2u, 2u, rgba2x2, true);
  REQUIRE(h2.has_value());
  CHECK(*h2 != *h1);
  CHECK(host.isValidTextureHandle(*h2));
  CHECK_FALSE(host.isValidTextureHandle(*h1));

  // Fill remaining slots up to kMaxTextures and verify overflow returns nullopt.
  std::vector<std::uint32_t> handles{*h2};
  for (std::uint32_t i = 1; i < DecalHost::kMaxTextures; ++i) {
    const auto h = host.registerTextureRgba8(2u, 2u, rgba2x2);
    REQUIRE(h.has_value());
    handles.push_back(*h);
  }
  CHECK(host.liveTextureCount() == DecalHost::kMaxTextures);
  CHECK_FALSE(host.registerTextureRgba8(2u, 2u, rgba2x2).has_value());
}

TEST_CASE("DecalHost::setDecals validates atomically without disturbing existing live decals",
          "[runtime][decal_host]") {
  DecalHost host;
  const std::array<std::uint8_t, 4> px{255, 255, 255, 255};
  const auto tex = host.registerTextureRgba8(1u, 1u, px);
  REQUIRE(tex.has_value());

  const std::array<ProjectedDecalCommand, 2> initial{makeValidDecal(-1.0f, 0.0f), makeValidDecal(1.0f, 0.0f)};
  REQUIRE(host.setDecals(initial));
  CHECK(host.hasDecals());
  CHECK(host.decalCount() == 2u);

  const float nan = std::numeric_limits<float>::quiet_NaN();
  const float inf = std::numeric_limits<float>::infinity();

  SECTION("rejects non-finite fields") {
    auto bad = makeValidDecal();
    bad.position[0] = nan;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));
    bad = makeValidDecal();
    bad.eulerRadians[1] = inf;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));
    bad = makeValidDecal();
    bad.color[0] = nan;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));
    CHECK(host.decalCount() == 2u);
  }

  SECTION("rejects non-positive halfExtents and out-of-range alpha") {
    auto bad = makeValidDecal();
    bad.halfExtents[1] = 0.0f;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));
    bad = makeValidDecal();
    bad.halfExtents[2] = -1.0f;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));
    bad = makeValidDecal();
    bad.color[3] = -0.01f;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));
    bad = makeValidDecal();
    bad.color[3] = 1.05f;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));
    CHECK(host.decalCount() == 2u);
  }

  SECTION("rejects invalid shape, blend mode, stale texture handle, and > kMaxDecals") {
    auto bad = makeValidDecal();
    bad.shape = static_cast<DecalShape>(99);
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));

    bad = makeValidDecal();
    bad.blendMode = static_cast<DecalBlendMode>(9);
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));

    bad = makeValidDecal();
    bad.textureHandle = 0xDEADu;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));

    REQUIRE(host.releaseTexture(*tex));
    bad = makeValidDecal();
    bad.textureHandle = *tex;
    CHECK_FALSE(host.setDecals(std::span(&bad, 1)));

    std::vector<ProjectedDecalCommand> tooMany(DecalHost::kMaxDecals + 1u, makeValidDecal());
    CHECK_FALSE(host.setDecals(tooMany));
    CHECK(host.decalCount() == 2u);
  }

  SECTION("empty span clears decals") {
    CHECK(host.setDecals({}));
    CHECK_FALSE(host.hasDecals());
    CHECK(host.decalCount() == 0u);
  }
}

TEST_CASE("DecalHost::composeObbTransforms produces exact analytical inverses across arbitrary Euler angles and scales",
          "[runtime][decal_host]") {
  const std::array<std::array<float, 3>, 4> positions{{
      {0.0f, 0.0f, 0.0f},
      {12.5f, -3.2f, 44.8f},
      {-28.0f, 5.5f, -19.25f},
      {100.0f, 0.1f, -50.0f},
  }};
  const std::array<std::array<float, 3>, 4> eulers{{
      {0.0f, 0.0f, 0.0f},
      {0.0f, 1.234f, 0.0f},
      {0.42f, -0.87f, 0.31f},
      {-1.1f, 2.75f, -0.64f},
  }};
  const std::array<std::array<float, 3>, 4> extents{{
      {0.5f, 0.5f, 0.5f},
      {6.0f, 2.5f, 1.25f},
      {0.25f, 4.0f, 10.0f},
      {14.0f, 3.0f, 14.0f},
  }};

  for (std::size_t i = 0; i < positions.size(); ++i) {
    std::array<float, 16> m{};
    std::array<float, 16> inv{};
    DecalHost::composeObbTransforms(positions[i], eulers[i], extents[i], m, inv);

    const auto prod1 = mulMat4(m, inv);
    const auto prod2 = mulMat4(inv, m);
    for (std::size_t col = 0; col < 4; ++col) {
      for (std::size_t row = 0; row < 4; ++row) {
        const float expected = (col == row) ? 1.0f : 0.0f;
        CHECK(prod1[col * 4 + row] == Catch::Approx(expected).margin(1e-4f));
        CHECK(prod2[col * 4 + row] == Catch::Approx(expected).margin(1e-4f));
      }
    }
  }

  // Pure yaw (0, yaw, 0) must keep local +Y axis aligned with world +Y (0, 2*halfY, 0).
  std::array<float, 16> yawM{};
  std::array<float, 16> yawInv{};
  DecalHost::composeObbTransforms({3.0f, 1.0f, -2.0f}, {0.0f, 0.9f, 0.0f}, {4.0f, 2.5f, 1.5f}, yawM, yawInv);
  CHECK(yawM[4] == Catch::Approx(0.0f).margin(1e-6f));
  CHECK(yawM[5] == Catch::Approx(5.0f).margin(1e-6f));
  CHECK(yawM[6] == Catch::Approx(0.0f).margin(1e-6f));
}

TEST_CASE("DecalHost::buildPreparedBatches frustum-culls, stably sorts, and coalesces contiguous batches",
          "[runtime][decal_host]") {
  DecalHost host;
  const std::array<std::uint8_t, 4> px{255, 255, 255, 255};
  const auto texA = host.registerTextureRgba8(1u, 1u, px);
  const auto texB = host.registerTextureRgba8(1u, 1u, px);
  REQUIRE(texA.has_value());
  REQUIRE(texB.has_value());

  std::vector<ProjectedDecalCommand> cmds;
  // 0: Inside frustum, sort 10, Additive, tex 0
  auto d0 = makeValidDecal(0.0f, 0.0f);
  d0.sortOrder = 10;
  d0.blendMode = DecalBlendMode::Additive;
  d0.color[0] = 10.0f;
  cmds.push_back(d0);

  // 1: Inside frustum, sort 0, AlphaBlend, texA
  auto d1 = makeValidDecal(-1.0f, 0.0f);
  d1.sortOrder = 0;
  d1.blendMode = DecalBlendMode::AlphaBlend;
  d1.textureHandle = *texA;
  d1.color[0] = 1.0f;
  cmds.push_back(d1);

  // 2: Strictly behind camera (z = +25 when camera is at z = 6 looking down -Z) -> frustum culled!
  auto d2 = makeValidDecal(0.0f, 25.0f);
  d2.sortOrder = 0;
  cmds.push_back(d2);

  // 3: Inside frustum, sort 0, AlphaBlend, tex 0 (white)
  auto d3 = makeValidDecal(1.0f, 0.0f);
  d3.sortOrder = 0;
  d3.blendMode = DecalBlendMode::AlphaBlend;
  d3.textureHandle = 0u;
  d3.color[0] = 3.0f;
  cmds.push_back(d3);

  // 4: Inside frustum, sort 0, AlphaBlend, texA (coalesces with d1!)
  auto d4 = makeValidDecal(0.5f, -1.0f);
  d4.sortOrder = 0;
  d4.blendMode = DecalBlendMode::AlphaBlend;
  d4.textureHandle = *texA;
  d4.color[0] = 4.0f;
  cmds.push_back(d4);

  // 5: Inside frustum, sort 0, AlphaBlend, tex 0 (coalesces with d3!)
  auto d5 = makeValidDecal(-0.5f, -2.0f);
  d5.sortOrder = 0;
  d5.blendMode = DecalBlendMode::AlphaBlend;
  d5.textureHandle = 0u;
  d5.color[0] = 5.0f;
  cmds.push_back(d5);

  // 6: Zero-alpha decal inside frustum -> skipped.
  auto d6 = makeValidDecal(0.0f, 0.0f);
  d6.color[3] = 0.0f;
  cmds.push_back(d6);

  // 7: Inside frustum, sort 10, Additive, tex 0 (coalesces with d0!)
  auto d7 = makeValidDecal(0.0f, -1.0f);
  d7.sortOrder = 10;
  d7.blendMode = DecalBlendMode::Additive;
  d7.color[0] = 7.0f;
  cmds.push_back(d7);

  REQUIRE(host.setDecals(cmds));
  const auto prepared = host.buildPreparedBatches(makeSimpleClipMatrix());

  // Surviving count: 8 - 1 (behind camera) - 1 (alpha==0) = 6.
  REQUIRE(prepared.records.size() == 6u);
  // Sorted batches:
  //   Batch 0: sort 0, AlphaBlend, tex 0 -> d3, d5 (count 2, first 0)
  //   Batch 1: sort 0, AlphaBlend, texA  -> d1, d4 (count 2, first 2)
  //   Batch 2: sort 10, Additive,  tex 0 -> d0, d7 (count 2, first 4)
  REQUIRE(prepared.batches.size() == 3u);

  CHECK(prepared.batches[0].firstInstance == 0u);
  CHECK(prepared.batches[0].instanceCount == 2u);
  CHECK(prepared.batches[0].blendMode == DecalBlendMode::AlphaBlend);
  CHECK(prepared.batches[0].textureHandle == 0u);
  // Stable order preserved within identical keys (d3 before d5):
  CHECK(prepared.records[0].color[0] == Catch::Approx(3.0f));
  CHECK(prepared.records[1].color[0] == Catch::Approx(5.0f));

  CHECK(prepared.batches[1].firstInstance == 2u);
  CHECK(prepared.batches[1].instanceCount == 2u);
  CHECK(prepared.batches[1].blendMode == DecalBlendMode::AlphaBlend);
  CHECK(prepared.batches[1].textureHandle == *texA);
  CHECK(prepared.records[2].color[0] == Catch::Approx(1.0f));
  CHECK(prepared.records[3].color[0] == Catch::Approx(4.0f));

  CHECK(prepared.batches[2].firstInstance == 4u);
  CHECK(prepared.batches[2].instanceCount == 2u);
  CHECK(prepared.batches[2].blendMode == DecalBlendMode::Additive);
  CHECK(prepared.batches[2].textureHandle == 0u);
  CHECK(prepared.records[4].color[0] == Catch::Approx(10.0f));
  CHECK(prepared.records[5].color[0] == Catch::Approx(7.0f));
}

TEST_CASE("DecalHost PBR decals validate atomically, upload linear maps, sort and coalesce (Spec 0352)",
          "[runtime][decal_host][pbr_decals]") {
  using atlantis::runtime::DeferredPbrDecalCommand;
  DecalHost host;
  const std::array<std::uint8_t, 4> srgbPx{180, 120, 80, 255};
  const std::array<std::uint8_t, 4> normalPx{128, 128, 255, 255};
  const std::array<std::uint8_t, 4> armPx{200, 50, 0, 255};
  const auto albTex = host.registerTextureRgba8(1u, 1u, srgbPx, false, false);
  const auto nrmTex = host.registerTextureRgba8(1u, 1u, normalPx, false, true);
  const auto armTex = host.registerTextureRgba8(1u, 1u, armPx, false, true);
  REQUIRE(albTex.has_value());
  REQUIRE(nrmTex.has_value());
  REQUIRE(armTex.has_value());

  DeferredPbrDecalCommand valid{};
  valid.position = {0.0f, 0.0f, 0.0f};
  valid.halfExtents = {2.0f, 1.0f, 2.0f};
  valid.roughness = 0.25f;
  valid.metallic = 0.1f;
  valid.albedoTextureHandle = *albTex;
  valid.normalTextureHandle = *nrmTex;
  valid.armTextureHandle = *armTex;
  valid.receiverMask = atlantis::renderer::kDecalReceiverTerrain;
  REQUIRE(host.setPbrDecals(std::span<const DeferredPbrDecalCommand>(&valid, 1u)));
  CHECK(host.hasPbrDecals());
  CHECK(host.pbrDecalCount() == 1u);

  // Atomic validation rejects bad roughness, empty receiver mask, or stale texture handle without mutating prior list.
  auto badRough = valid;
  badRough.roughness = 0.01f;
  CHECK_FALSE(host.setPbrDecals(std::span<const DeferredPbrDecalCommand>(&badRough, 1u)));
  auto badMask = valid;
  badMask.receiverMask = 0u;
  CHECK_FALSE(host.setPbrDecals(std::span<const DeferredPbrDecalCommand>(&badMask, 1u)));
  auto badTex = valid;
  badTex.normalTextureHandle = 999999u;
  CHECK_FALSE(host.setPbrDecals(std::span<const DeferredPbrDecalCommand>(&badTex, 1u)));
  CHECK(host.pbrDecalCount() == 1u);

  // Batch coalescing and deterministic sortOrder ordering.
  auto d1 = valid;
  d1.sortOrder = 5;
  d1.baseColor[0] = 0.2f;
  auto d2 = valid;
  d2.sortOrder = 1;
  d2.albedoTextureHandle = 0u;
  d2.normalTextureHandle = 0u;
  d2.armTextureHandle = 0u;
  d2.baseColor[0] = 0.7f;
  auto d3 = valid;
  d3.sortOrder = 5;
  d3.baseColor[0] = 0.4f;
  const std::array cmds{d1, d2, d3};
  REQUIRE(host.setPbrDecals(cmds));
  const auto prep = host.buildPreparedPbrBatches(makeSimpleClipMatrix());
  REQUIRE(prep.records.size() == 3u);
  REQUIRE(prep.batches.size() == 2u);
  CHECK(prep.batches[0].firstInstance == 0u);
  CHECK(prep.batches[0].instanceCount == 1u);
  CHECK(prep.records[0].baseColor[0] == Catch::Approx(0.7f));
  CHECK(prep.batches[1].firstInstance == 1u);
  CHECK(prep.batches[1].instanceCount == 2u);
  CHECK(prep.batches[1].albedoTextureHandle == *albTex);
  CHECK(prep.batches[1].normalTextureHandle == *nrmTex);
  CHECK(prep.batches[1].armTextureHandle == *armTex);
  CHECK(prep.records[1].baseColor[0] == Catch::Approx(0.2f));
  CHECK(prep.records[2].baseColor[0] == Catch::Approx(0.4f));

  host.clearPbrDecals();
  CHECK_FALSE(host.hasPbrDecals());
}
