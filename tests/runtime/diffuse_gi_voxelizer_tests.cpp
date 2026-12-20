#include "../../src/runtime/src/diffuse_gi_voxelizer.h"

#include <bit>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>
#include <cmath>
#include <cstdint>
#include <vector>

using namespace atlantis::runtime;
using namespace atlantis::runtime::detail;
using namespace atlantis::renderer;
using namespace atlantis::asset_system;

namespace {

PickMeshGeometry makeQuadMesh(std::array<float, 3> a, std::array<float, 3> b, std::array<float, 3> c,
                              std::array<float, 3> d) {
  PickMeshGeometry g{};
  g.positions = {a, b, c, d};
  g.indices = {0, 1, 2, 0, 2, 3};
  g.localMin = {std::min({a[0], b[0], c[0], d[0]}), std::min({a[1], b[1], c[1], d[1]}),
                std::min({a[2], b[2], c[2], d[2]})};
  g.localMax = {std::max({a[0], b[0], c[0], d[0]}), std::max({a[1], b[1], c[1], d[1]}),
                std::max({a[2], b[2], c[2], d[2]})};
  return g;
}

}  // namespace

TEST_CASE("Spec 0265 R1: CPU static voxelizer SAT overlap, popcount offsets, pure-metal exclusion, and overflow",
          "[runtime][diffuse_gi][voxelizer]") {
  const std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};

  // Non-cubic 96^3 Bistro local volume: 12x6x12m.
  WorldProbeGridConfig cfg = WorldProbeGridConfig::bistroLocal96();
  const auto redWall = makeQuadMesh({-4.0f, -2.0f, -2.0f}, {-4.0f, -2.0f, 2.0f}, {-4.0f, 2.0f, 2.0f}, {-4.0f, 2.0f, -2.0f});
  const auto backSide = makeQuadMesh({-4.0f, -2.0f, -2.0f}, {-4.0f, 2.0f, -2.0f}, {-4.0f, 2.0f, 2.0f}, {-4.0f, -2.0f, 2.0f});
  const auto metalFloor = makeQuadMesh({-2.0f, -2.0f, -2.0f}, {2.0f, -2.0f, -2.0f}, {2.0f, -2.0f, 2.0f}, {-2.0f, -2.0f, 2.0f});
  const auto blendGlass = makeQuadMesh({0.0f, 0.0f, -1.0f}, {0.0f, 0.0f, 1.0f}, {0.0f, 1.0f, 1.0f}, {0.0f, 1.0f, -1.0f});

  const std::vector<VoxelMeshInstance> instances = {
      {.geometry = &redWall, .worldMatrix = kIdentity, .linearAlbedo = {0.8f, 0.1f, 0.1f}},
      {.geometry = &backSide, .worldMatrix = kIdentity, .linearAlbedo = {0.8f, 0.1f, 0.1f}},
      {.geometry = &metalFloor, .worldMatrix = kIdentity, .linearAlbedo = {0.9f, 0.9f, 0.9f}, .pureMetal = true},
      {.geometry = &blendGlass, .worldMatrix = kIdentity, .linearAlbedo = {0.5f, 0.5f, 0.5f}, .blendTransparent = true},
  };

  const auto upload = voxelizeStaticScene(instances, cfg, 7U);
  CHECK(upload.refusal.empty());
  CHECK(upload.sceneGeneration == 7U);
  CHECK(upload.axes.size() == 16U);
  CHECK(upload.bomWords.size() == 96U * 96U * 3U);
  CHECK(upload.columnOffsets.size() == 96U * 96U);
  CHECK(upload.initialSlots.size() == 2048U);
  REQUIRE(!upload.surfaceStatic.empty());

  // Verify prefix-sum columnOffsets + popcount count matches total occupied bits exactly.
  std::uint32_t totalBits = 0;
  for (std::uint32_t col = 0; col < 96U * 96U; ++col) {
    CHECK(upload.columnOffsets[col] == totalBits);
    for (std::uint32_t w = 0; w < 3U; ++w) {
      totalBits += static_cast<std::uint32_t>(std::popcount(upload.bomWords[col * 3U + w]));
    }
  }
  CHECK(totalBits == upload.surfaceStatic.size());

  // Verify double-sided conflict flag on redWall/backSide and zero reflectance on pureMetal floor.
  int doubleSidedCount = 0;
  int zeroAlbedoCount = 0;
  for (const auto& s : upload.surfaceStatic) {
    const std::uint32_t flags = (s.albedoAndFlags >> 24U) & 0xFFU;
    if ((flags & 1U) != 0U) ++doubleSidedCount;
    if ((s.albedoAndFlags & 0xFFFFFFU) == 0U) ++zeroAlbedoCount;
  }
  CHECK(doubleSidedCount > 100);
  CHECK(zeroAlbedoCount > 100);

  // Overflow handling: tiny maxSurfaceRecords without downgrade returns clean refusal and never truncates.
  WorldProbeGridConfig tinyCap = cfg;
  tinyCap.maxSurfaceRecords = 10U;
  const auto refused = voxelizeStaticScene(instances, tinyCap, 8U, false);
  CHECK(refused.refusal == "probe-gi-surface-overflow");
  CHECK(refused.bomWords.empty());
  CHECK(refused.surfaceStatic.empty());

  // Rgba8 & 1x1 BC7 representative albedo decode.
  TextureAssetData rgbaTex{};
  rgbaTex.width = 1;
  rgbaTex.height = 1;
  rgbaTex.colorSpace = TextureColorSpace::Unorm;
  rgbaTex.layout = TextureDataLayout::Rgba8;
  rgbaTex.mipCount = 1;
  rgbaTex.pixelBytes = {128, 64, 255, 255};
  const auto cRgba = decodeRepresentativeTextureColor(rgbaTex);
  CHECK(cRgba[0] == Catch::Approx(128.0f / 255.0f).margin(1e-3f));
  CHECK(cRgba[1] == Catch::Approx(64.0f / 255.0f).margin(1e-3f));
  CHECK(cRgba[2] == Catch::Approx(1.0f).margin(1e-3f));

  // Mode 6 (lowest bit 6 = 0x40) BC7 block: 7-bit RGB endpoints R0=64, G0=32, B0=127.
  TextureAssetData bc7Tex{};
  bc7Tex.width = 4;
  bc7Tex.height = 4;
  bc7Tex.colorSpace = TextureColorSpace::Unorm;
  bc7Tex.layout = TextureDataLayout::Bc7;
  bc7Tex.mipCount = 1;
  bc7Tex.pixelBytes.assign(16, 0);
  auto writeBits = [&](int offset, int count, std::uint32_t val) {
    for (int i = 0; i < count; ++i) {
      if ((val >> i) & 1U) bc7Tex.pixelBytes[(offset + i) >> 3] |= static_cast<std::uint8_t>(1U << ((offset + i) & 7));
    }
  };
  writeBits(6, 1, 1U);   // mode 6
  writeBits(7, 7, 64U);  // R0
  writeBits(21, 7, 32U); // G0
  writeBits(35, 7, 127U);// B0
  const auto cBc7 = decodeRepresentativeTextureColor(bc7Tex);
  CHECK(cBc7[0] == Catch::Approx(64.0f / 127.0f).margin(1e-3f));
  CHECK(cBc7[1] == Catch::Approx(32.0f / 127.0f).margin(1e-3f));
  CHECK(cBc7[2] == Catch::Approx(1.0f).margin(1e-3f));
}
