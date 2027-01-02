#include "../../src/runtime/src/diffuse_gi_scroller.h"
#include "../../src/runtime/src/diffuse_gi_voxelizer.h"
#include <atlantis/world/ecs/world.h>

#include <algorithm>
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

TEST_CASE("Spec 0269 R3: 128^3 local volume, 128->96->64 overflow chain, and AABB-culled scrolling recenter",
          "[runtime][diffuse_gi][voxelizer]") {
  const std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const auto nearWall = makeQuadMesh({-2.0f, -1.0f, -2.0f}, {-2.0f, -1.0f, 2.0f}, {-2.0f, 2.0f, 2.0f}, {-2.0f, 2.0f, -2.0f});
  const auto farWall = makeQuadMesh({22.0f, -1.0f, -2.0f}, {22.0f, -1.0f, 2.0f}, {22.0f, 2.0f, 2.0f}, {22.0f, 2.0f, -2.0f});

  // 128^3 -> 96^3 downgrade when occupied voxels exceed a tight cap at 128^3 but fit at 96^3.
  const std::vector<VoxelMeshInstance> dense = {
      {.geometry = &nearWall, .worldMatrix = kIdentity, .linearAlbedo = {0.8f, 0.2f, 0.2f}},
  };
  const auto full128 = voxelizeStaticScene(dense, WorldProbeGridConfig::bistroLocal128(), 1U, false);
  REQUIRE(full128.refusal.empty());
  CHECK(full128.config.romaResolution == 128U);
  const auto full96 = voxelizeStaticScene(dense, [] {
    auto c = WorldProbeGridConfig::bistroLocal128();
    c.romaResolution = 96U;
    return c;
  }(), 1U, false);
  REQUIRE(full96.refusal.empty());
  REQUIRE(full128.surfaceStatic.size() > full96.surfaceStatic.size());

  WorldProbeGridConfig midCap = WorldProbeGridConfig::bistroLocal128();
  midCap.maxSurfaceRecords = static_cast<std::uint32_t>(full96.surfaceStatic.size() + 1U);
  const auto downgraded96 = voxelizeStaticScene(dense, midCap, 2U, true);
  CHECK(downgraded96.refusal.empty());
  CHECK(downgraded96.config.romaResolution == 96U);

  // Scrolling recenter snaps volumeCenter to exact spacing (1.0 m) and AABB-culls non-overlapping instances.
  atlantis::world::ecs::World testWorld;
  const auto e1 = testWorld.createEntity();
  const auto e2 = testWorld.createEntity();
  StaticVoxelSceneCache cache{};
  cache.scrollable = true;
  cache.baseConfig = WorldProbeGridConfig::bistroLocal128();
  auto meshMap = std::make_shared<StaticVoxelMeshMap>();
  meshMap->emplace(1U, nearWall);
  meshMap->emplace(2U, farWall);
  cache.meshes = meshMap;
  cache.instances.push_back(StaticVoxelInstance{
      .entity = e1,
      .meshAsset = 1U,
      .worldMatrix = kIdentity,
      .worldMin = nearWall.localMin,
      .worldMax = nearWall.localMax,
      .linearAlbedo = {0.8f, 0.1f, 0.1f},
  });
  cache.instances.push_back(StaticVoxelInstance{
      .entity = e2,
      .meshAsset = 2U,
      .worldMatrix = kIdentity,
      .worldMin = farWall.localMin,
      .worldMax = farWall.localMax,
      .linearAlbedo = {0.1f, 0.8f, 0.1f},
  });
  cache.entityToIndex.emplace((static_cast<std::uint64_t>(e1.generation()) << 32U) | e1.index(), 0U);
  cache.entityToIndex.emplace((static_cast<std::uint64_t>(e2.generation()) << 32U) | e2.index(), 1U);

  const auto centeredFar = recenterVoxelScene(cache, {20.4f, 0.3f, -0.2f}, 3U, 5U);
  REQUIRE(centeredFar.refusal.empty());
  CHECK(centeredFar.uploadRevision == 5U);
  CHECK(centeredFar.config.romaResolution == 128U);
  CHECK(centeredFar.config.volumeCenter[0] == Catch::Approx(20.0f));
  CHECK(centeredFar.config.volumeCenter[1] == Catch::Approx(0.0f));
  CHECK(centeredFar.config.volumeCenter[2] == Catch::Approx(0.0f));
  REQUIRE(!centeredFar.surfaceStatic.empty());
  // Only farWall (green) overlaps [12, 28]; nearWall (red at x=-2) must be culled.
  for (const auto& s : centeredFar.surfaceStatic) {
    const std::uint32_t r8 = s.albedoAndFlags & 0xFFU;
    const std::uint32_t g8 = (s.albedoAndFlags >> 8U) & 0xFFU;
    CHECK(g8 > r8);
  }
}

TEST_CASE("Spec 0270 R1/R4: AsyncDiffuseGiScroller coalescing, generation discard, and dynamic transform sync",
          "[runtime][diffuse_gi][voxelizer]") {
  const std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const auto nearWall = makeQuadMesh({-2.0f, -1.0f, -2.0f}, {-2.0f, -1.0f, 2.0f}, {-2.0f, 2.0f, 2.0f}, {-2.0f, 2.0f, -2.0f});
  const auto farWall = makeQuadMesh({22.0f, -1.0f, -2.0f}, {22.0f, -1.0f, 2.0f}, {22.0f, 2.0f, 2.0f}, {22.0f, 2.0f, -2.0f});

  auto cache = std::make_shared<StaticVoxelSceneCache>();
  cache->scrollable = true;
  cache->baseConfig = WorldProbeGridConfig::bistroLocal128();
  auto meshMap = std::make_shared<StaticVoxelMeshMap>();
  meshMap->emplace(1U, nearWall);
  meshMap->emplace(2U, farWall);
  cache->meshes = meshMap;
  atlantis::world::ecs::World dynWorld;
  const auto eNear = dynWorld.createEntity();
  const auto eFar = dynWorld.createEntity();
  cache->instances.push_back(StaticVoxelInstance{
      .entity = eNear, .meshAsset = 1U, .worldMatrix = kIdentity, .worldMin = nearWall.localMin,
      .worldMax = nearWall.localMax, .linearAlbedo = {0.8f, 0.1f, 0.1f}});
  cache->instances.push_back(StaticVoxelInstance{
      .entity = eFar, .meshAsset = 2U, .worldMatrix = kIdentity, .worldMin = farWall.localMin,
      .worldMax = farWall.localMax, .linearAlbedo = {0.1f, 0.8f, 0.1f}});
  cache->entityToIndex.emplace((static_cast<std::uint64_t>(eNear.generation()) << 32U) | eNear.index(), 0U);
  cache->entityToIndex.emplace((static_cast<std::uint64_t>(eFar.generation()) << 32U) | eFar.index(), 1U);

  // R4: tiny move (< 0.25 m) and out-of-volume move return nullptr (zero allocation); in-volume >= 0.25 m shares meshes.
  const std::array<float, 3> center{0.0f, 0.0f, 0.0f};
  const std::array<float, 3> halfExt{8.0f, 4.0f, 8.0f};
  auto smallMove = kIdentity;
  smallMove[12] = 0.10f;
  auto farMove = kIdentity;
  farMove[12] = 5.0f;  // eFar moves from x=22 to x=27, still outside [-8, 8].
  const std::vector<DynamicVoxelTransformUpdate> noTrigger = {{eNear, smallMove}, {eFar, farMove}};
  CHECK(updateDynamicVoxelInstances(*cache, noTrigger, center, halfExt) == nullptr);

  auto bigNearMove = kIdentity;
  bigNearMove[12] = 1.5f;  // eNear moves from x=-2 to x=-0.5 inside [-8, 8].
  const std::vector<DynamicVoxelTransformUpdate> trigger = {{eNear, bigNearMove}};
  const auto updated = updateDynamicVoxelInstances(*cache, trigger, center, halfExt);
  REQUIRE(updated != nullptr);
  CHECK(updated->meshes.get() == cache->meshes.get());  // Shared immutable mesh map (0 mesh copy).
  CHECK(updated->instances[0].worldMatrix[12] == Catch::Approx(1.5f));
  CHECK(updated->instances[0].worldMin[0] == Catch::Approx(-0.5f));

  // R1: AsyncDiffuseGiScroller starts lazily, coalesces rapid requests, and discards stale scene generations.
  AsyncDiffuseGiScroller scroller;
  CHECK_FALSE(scroller.workerStarted());
  scroller.request(cache, {0.0f, 0.0f, 0.0f}, true, 1U, 2U);
  CHECK(scroller.workerStarted());
  scroller.request(cache, {20.2f, 0.0f, 0.0f}, true, 1U, 3U);
  const auto done = scroller.waitAndTake(1U);
  REQUIRE(done.has_value());
  CHECK(done->sceneGeneration == 1U);
  CHECK(done->uploadRevision == 3U);
  CHECK(done->config.volumeCenter[0] == Catch::Approx(20.0f));

  // Stale generation is discarded when invalidated to gen 2.
  scroller.request(cache, {0.0f, 0.0f, 0.0f}, true, 1U, 4U);
  scroller.invalidate(2U);
  CHECK_FALSE(scroller.waitAndTake(2U).has_value());

  // Spec 0284 R3: independent Near + Far cascade scrolling & lossless coalescing on the single worker thread.
  cache->hasFarCascade = true;
  cache->baseFarConfig = WorldProbeGridConfig::bistroFar64();
  scroller.requestCascades(AsyncDiffuseGiScroller::CascadeRequest{
      .cache = cache,
      .updateNear = true,
      .nearTargetCenter = {4.3f, 0.0f, 0.0f},
      .nearSnapCenter = true,
      .nearUploadRevision = 5U,
      .updateFar = true,
      .farTargetCenter = {19.1f, 0.2f, -1.1f},
      .farSnapCenter = true,
      .farUploadRevision = 2U,
      .sceneGeneration = 2U,
  });
  const auto bothDone = scroller.waitAndTakeBatch(2U);
  REQUIRE(bothDone.near.has_value());
  REQUIRE(bothDone.far != nullptr);
  CHECK(bothDone.near->uploadRevision == 5U);
  CHECK(bothDone.near->config.volumeCenter[0] == Catch::Approx(4.0f));
  CHECK(bothDone.far->uploadRevision == 2U);
  CHECK(bothDone.far->config.romaResolution == 64U);
  CHECK(bothDone.far->config.spacing == Catch::Approx(4.0f));
  CHECK(bothDone.far->config.volumeCenter[0] == Catch::Approx(20.0f));
  CHECK(bothDone.far->config.volumeCenter[1] == Catch::Approx(0.0f));
  CHECK(bothDone.far->config.volumeCenter[2] == Catch::Approx(0.0f));
  CHECK(!bothDone.far->surfaceStatic.empty());

  // Far-only request produces batch.far without re-voxelizing Near.
  scroller.requestCascades(AsyncDiffuseGiScroller::CascadeRequest{
      .cache = cache,
      .updateNear = false,
      .updateFar = true,
      .farTargetCenter = {24.2f, 0.0f, 0.0f},
      .farSnapCenter = true,
      .farUploadRevision = 3U,
      .sceneGeneration = 2U,
  });
  const auto farOnlyDone = scroller.waitAndTakeBatch(2U);
  CHECK_FALSE(farOnlyDone.near.has_value());
  REQUIRE(farOnlyDone.far != nullptr);
  CHECK(farOnlyDone.far->uploadRevision == 3U);
  CHECK(farOnlyDone.far->config.volumeCenter[0] == Catch::Approx(24.0f));
}

TEST_CASE("Spec 0278 R3: fixed-point surface-cache attribution (16-axis ROMA vs 16-dir DDA vs 128-ray DDA + ablations)",
          "[runtime][diffuse_gi][voxelizer]") {
  // Build a 128^3 interior test box with a bright emissive sconce, warm point light, red wall, and open skylight gap.
  const std::array<float, 16> kId{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  WorldProbeGridConfig cfg = WorldProbeGridConfig::bistroLocal128();
  const auto floorQ = makeQuadMesh({-4, 0, -4}, {4, 0, -4}, {4, 0, 4}, {-4, 0, 4});
  const auto backQ = makeQuadMesh({-4, 0, -4}, {4, 0, -4}, {4, 3.5f, -4}, {-4, 3.5f, -4});
  const auto leftQ = makeQuadMesh({-4, 0, 4}, {-4, 0, -4}, {-4, 3.5f, -4}, {-4, 3.5f, 4});
  const auto sconceQ = makeQuadMesh({-3.7f, 2.0f, -1.2f}, {-3.7f, 2.0f, -0.8f}, {-3.7f, 2.4f, -0.8f}, {-3.7f, 2.4f, -1.2f});
  const std::vector<VoxelMeshInstance> instances = {
      {.geometry = &floorQ, .worldMatrix = kId, .linearAlbedo = {0.45f, 0.45f, 0.45f}},
      {.geometry = &backQ, .worldMatrix = kId, .linearAlbedo = {0.75f, 0.72f, 0.68f}},
      {.geometry = &leftQ, .worldMatrix = kId, .linearAlbedo = {0.80f, 0.18f, 0.12f}},
      {.geometry = &sconceQ, .worldMatrix = kId, .linearAlbedo = {0.2f, 0.2f, 0.2f}, .linearEmissive = {12.0f, 8.0f, 4.0f}},
  };
  const auto upload = voxelizeStaticScene(instances, cfg, 1U);
  REQUIRE(upload.refusal.empty());
  const int n = static_cast<int>(cfg.romaResolution);
  const int wpc = n / 32;
  const std::array<float, 3> center = cfg.volumeCenter;
  const std::array<float, 3> half = cfg.volumeHalfExtents;

  auto bomOccupied = [&](int vx, int vy, int vz) -> bool {
    if (vx < 0 || vy < 0 || vz < 0 || vx >= n || vy >= n || vz >= n) return false;
    const std::size_t base = (std::size_t(vx) + std::size_t(n) * vy) * wpc;
    return ((upload.bomWords[base + (vz >> 5)] >> (vz & 31)) & 1U) != 0U;
  };
  auto bomAtPoint = [&](std::array<float, 3> p, std::array<int, 3>& vOut) -> bool {
    for (int k = 0; k < 3; ++k) {
      const float q = p[k] - center[k];
      if (std::abs(q) >= half[k]) return false;
      vOut[k] = std::clamp(static_cast<int>((q + half[k]) / (2.0f * half[k]) * n), 0, n - 1);
    }
    return bomOccupied(vOut[0], vOut[1], vOut[2]);
  };

  auto unpackRgb9e5 = [](std::uint32_t u) -> std::array<float, 3> {
    const int exp = static_cast<int>((u >> 27U) & 31U) - 15 - 9;
    const float sc = std::ldexp(1.0f, exp);
    return {static_cast<float>(u & 0x1FFU) * sc, static_cast<float>((u >> 9U) & 0x1FFU) * sc,
            static_cast<float>((u >> 18U) & 0x1FFU) * sc};
  };

  // Pre-build CPU 16-axis ROMA-2Z columns matching roma_rotate.comp.slang.
  const std::size_t axisStride = std::size_t(n) * n * wpc;
  std::vector<std::uint32_t> romaWords(16U * axisStride, 0U);
  for (std::size_t a = 0; a < 16U; ++a) {
    const auto& ax = upload.axes[a];
    const float halfN = 0.5f * n;
    for (int y = 0; y < n; ++y) {
      for (int x = 0; x < n; ++x) {
        const float px = center[0] + ax.uAndDu[0] * ((x + 0.5f - halfN) * ax.uAndDu[3]) +
                         ax.vAndDv[0] * ((y + 0.5f - halfN) * ax.vAndDv[3]);
        const float py = center[1] + ax.uAndDu[1] * ((x + 0.5f - halfN) * ax.uAndDu[3]) +
                         ax.vAndDv[1] * ((y + 0.5f - halfN) * ax.vAndDv[3]);
        const float pz = center[2] + ax.uAndDu[2] * ((x + 0.5f - halfN) * ax.uAndDu[3]) +
                         ax.vAndDv[2] * ((y + 0.5f - halfN) * ax.vAndDv[3]);
        const std::size_t colBase = a * axisStride + (std::size_t(x) + std::size_t(n) * y) * wpc;
        for (int z = 0; z < n; ++z) {
          const float wStep = (z + 0.5f - halfN) * ax.wAndDw[3];
          const float cx = px + ax.wAndDw[0] * wStep;
          const float cy = py + ax.wAndDw[1] * wStep;
          const float cz = pz + ax.wAndDw[2] * wStep;
          std::array<int, 3> tmp{};
          const float qStep = 0.25f * ax.wAndDw[3];
          const bool occ = bomAtPoint({cx - ax.wAndDw[0] * qStep, cy - ax.wAndDw[1] * qStep, cz - ax.wAndDw[2] * qStep}, tmp) ||
                           bomAtPoint({cx + ax.wAndDw[0] * qStep, cy + ax.wAndDw[1] * qStep, cz + ax.wAndDw[2] * qStep}, tmp);
          if (occ) romaWords[colBase + (z >> 5)] |= (1U << (z & 31));
        }
      }
    }
  }

  struct Ablation {
    bool emissive = true;
    bool pointLight = true;
    bool skyEscape = true;
  };
  auto buildLit = [&](Ablation ab) {
    std::vector<std::array<float, 3>> lit(upload.surfaceStatic.size(), {0, 0, 0});
    const std::array<float, 3> ptPos{-1.0f, 2.6f, -1.5f};
    constexpr float kPtRange = 8.0f;
    constexpr float kAttrPi = 3.14159265358979323846f;
    for (std::size_t i = 0; i < upload.surfaceStatic.size(); ++i) {
      const auto& st = upload.surfaceStatic[i];
      const int vx = static_cast<int>(st.packedVoxelCoord & 0xFFU);
      const int vy = static_cast<int>((st.packedVoxelCoord >> 8U) & 0xFFU);
      const int vz = static_cast<int>((st.packedVoxelCoord >> 16U) & 0xFFU);
      const float wx = center[0] - half[0] + (vx + 0.5f) / n * (2.0f * half[0]);
      const float wy = center[1] - half[1] + (vy + 0.5f) / n * (2.0f * half[1]);
      const float wz = center[2] - half[2] + (vz + 0.5f) / n * (2.0f * half[2]);
      const float alb[3] = {(st.albedoAndFlags & 0xFFU) / 255.0f, ((st.albedoAndFlags >> 8U) & 0xFFU) / 255.0f,
                            ((st.albedoAndFlags >> 16U) & 0xFFU) / 255.0f};
      const auto em = ab.emissive ? unpackRgb9e5(st.emissiveRgb9e5) : std::array<float, 3>{0, 0, 0};
      float direct = 0.0f;
      if (ab.pointLight) {
        const float dx = ptPos[0] - wx, dy = ptPos[1] - wy, dz = ptPos[2] - wz;
        const float dist = std::max(std::sqrt(dx * dx + dy * dy + dz * dz), 1e-4f);
        if (dist < kPtRange) direct = 2.0f * std::clamp(1.0f - dist / kPtRange, 0.0f, 1.0f);
      }
      lit[i] = {em[0] + (alb[0] / kAttrPi) * direct * 1.0f, em[1] + (alb[1] / kAttrPi) * direct * 0.75f,
                em[2] + (alb[2] / kAttrPi) * direct * 0.50f};
    }
    return lit;
  };

  auto lookupVoxelRad = [&](const std::vector<std::array<float, 3>>& lit, std::array<int, 3> v) -> std::array<float, 3> {
    if (!bomOccupied(v[0], v[1], v[2])) return {0, 0, 0};
    const std::size_t colIdx = std::size_t(v[0]) + std::size_t(n) * v[1];
    const std::size_t base = colIdx * wpc;
    const int zw = v[2] >> 5, zb = v[2] & 31;
    std::uint32_t rank = 0;
    for (int w = 0; w < zw; ++w) rank += static_cast<std::uint32_t>(std::popcount(upload.bomWords[base + w]));
    if (zb > 0) rank += static_cast<std::uint32_t>(std::popcount(upload.bomWords[base + zw] & ((1U << zb) - 1U)));
    const std::size_t rec = upload.columnOffsets[colIdx] + rank;
    return rec < lit.size() ? lit[rec] : std::array<float, 3>{0, 0, 0};
  };

  auto traceDda = [&](std::array<float, 3> o, std::array<float, 3> d, std::array<int, 3>& hitV) -> bool {
    float tEnter = 0.0f, tExit = 1e30f;
    for (int k = 0; k < 3; ++k) {
      const float b0 = center[k] - half[k], b1 = center[k] + half[k];
      const float inv = std::abs(d[k]) > 1e-7f ? 1.0f / d[k] : 1e20f;
      const float ta = (b0 - o[k]) * inv, tb = (b1 - o[k]) * inv;
      tEnter = std::max(tEnter, std::min(ta, tb));
      tExit = std::min(tExit, std::max(ta, tb));
    }
    if (tExit <= tEnter) return false;
    std::array<float, 3> h{2.0f * half[0] / n, 2.0f * half[1] / n, 2.0f * half[2] / n};
    std::array<int, 3> v{}, step{};
    std::array<float, 3> tMax{}, tDelta{};
    for (int k = 0; k < 3; ++k) {
      const float b0 = center[k] - half[k];
      const float ps = o[k] + d[k] * (tEnter + 1e-4f);
      v[k] = std::clamp(static_cast<int>((ps - b0) / h[k]), 0, n - 1);
      step[k] = d[k] >= 0.0f ? 1 : -1;
      const float nb = b0 + (v[k] + (step[k] > 0 ? 1 : 0)) * h[k];
      tMax[k] = std::abs(d[k]) > 1e-7f ? (nb - o[k]) / d[k] : 1e30f;
      tDelta[k] = std::abs(h[k] / (std::abs(d[k]) > 1e-7f ? d[k] : 1e-7f));
    }
    for (int s = 0; s < n * 3; ++s) {
      if (bomOccupied(v[0], v[1], v[2])) {
        hitV = v;
        return true;
      }
      int axis = (tMax[0] < tMax[1] && tMax[0] < tMax[2]) ? 0 : (tMax[1] < tMax[2] ? 1 : 2);
      if (tMax[axis] > tExit) break;
      tMax[axis] += tDelta[axis];
      v[axis] += step[axis];
      if (v[axis] < 0 || v[axis] >= n) break;
    }
    return false;
  };

  auto traceRoma = [&](std::size_t a, std::array<float, 3> o, int signDir, std::array<int, 3>& hitV) -> bool {
    const auto& ax = upload.axes[a];
    const float halfN = 0.5f * n;
    const float rx = o[0] - center[0], ry = o[1] - center[1], rz = o[2] - center[2];
    const int x = static_cast<int>(std::floor((rx * ax.uAndDu[0] + ry * ax.uAndDu[1] + rz * ax.uAndDu[2]) / ax.uAndDu[3] + halfN));
    const int y = static_cast<int>(std::floor((rx * ax.vAndDv[0] + ry * ax.vAndDv[1] + rz * ax.vAndDv[2]) / ax.vAndDv[3] + halfN));
    if (x < 0 || y < 0 || x >= n || y >= n) return false;
    const float z = (rx * ax.wAndDw[0] + ry * ax.wAndDw[1] + rz * ax.wAndDw[2]) / ax.wAndDw[3] + halfN;
    int start = signDir > 0 ? static_cast<int>(std::ceil(z - 0.5f)) : static_cast<int>(std::floor(z - 0.5f));
    if (signDir > 0) {
      if (start >= n) return false;
      start = std::max(start, 0);
    } else {
      if (start < 0) return false;
      start = std::min(start, n - 1);
    }
    const std::size_t colBase = a * axisStride + (std::size_t(x) + std::size_t(n) * y) * wpc;
    int word = start >> 5;
    int bit = start & 31;
    std::uint32_t mask = signDir > 0 ? (0xFFFFFFFFU << bit) : (0xFFFFFFFFU >> (31 - bit));
    for (int s = 0; s < wpc && word >= 0 && word < wpc; ++s) {
      const std::uint32_t q = romaWords[colBase + word] & mask;
      if (q != 0U) {
        const int lb = signDir > 0 ? std::countr_zero(q) : (31 - std::countl_zero(q));
        const int hz = word * 32 + lb;
        const float px = center[0] + ax.uAndDu[0] * ((x + 0.5f - halfN) * ax.uAndDu[3]) +
                         ax.vAndDv[0] * ((y + 0.5f - halfN) * ax.vAndDv[3]) +
                         ax.wAndDw[0] * ((hz + 0.5f - halfN) * ax.wAndDw[3]);
        const float py = center[1] + ax.uAndDu[1] * ((x + 0.5f - halfN) * ax.uAndDu[3]) +
                         ax.vAndDv[1] * ((y + 0.5f - halfN) * ax.vAndDv[3]) +
                         ax.wAndDw[1] * ((hz + 0.5f - halfN) * ax.wAndDw[3]);
        const float pz = center[2] + ax.uAndDu[2] * ((x + 0.5f - halfN) * ax.uAndDu[3]) +
                         ax.vAndDv[2] * ((y + 0.5f - halfN) * ax.vAndDv[3]) +
                         ax.wAndDw[2] * ((hz + 0.5f - halfN) * ax.wAndDw[3]);
        const float qStep = 0.25f * ax.wAndDw[3] * static_cast<float>(signDir);
        if (bomAtPoint({px - ax.wAndDw[0] * qStep, py - ax.wAndDw[1] * qStep, pz - ax.wAndDw[2] * qStep}, hitV)) return true;
        if (bomAtPoint({px + ax.wAndDw[0] * qStep, py + ax.wAndDw[1] * qStep, pz + ax.wAndDw[2] * qStep}, hitV)) return true;
        return false;
      }
      word += signDir;
      mask = 0xFFFFFFFFU;
    }
    return false;
  };

  // Sample 64 fixed wall/lintel points facing +Z on back wall (z = -3.82).
  std::vector<std::array<float, 3>> samplePts;
  for (int ix = 0; ix < 8; ++ix) {
    for (int iy = 0; iy < 8; ++iy) {
      samplePts.push_back({-3.2f + ix * 0.85f, 0.4f + iy * 0.36f, -3.82f});
    }
  }
  auto lum3 = [](std::array<float, 3> c) { return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]; };

  auto evalMode = [&](const std::vector<std::array<float, 3>>& lit, bool skyOn, int mode) {
    // mode: 0 = 16-axis ROMA-2Z, 1 = 16-dir BOM-DDA, 2 = 128-ray cosine BOM-DDA
    const std::array<float, 3> skyRgb = skyOn ? std::array<float, 3>{0.08f, 0.12f, 0.20f} : std::array<float, 3>{0, 0, 0};
    std::vector<double> lums;
    lums.reserve(samplePts.size());
    constexpr float kAttrPi = 3.14159265358979323846f;
    for (const auto& o : samplePts) {
      std::array<double, 3> sum{0, 0, 0};
      double sumW = 0.0;
      if (mode < 2) {
        for (std::size_t a = 0; a < 16U; ++a) {
          const auto& ax = upload.axes[a];
          const int sgn = ax.wAndDw[2] >= 0.0f ? 1 : -1;
          const std::array<float, 3> d{ax.wAndDw[0] * sgn, ax.wAndDw[1] * sgn, ax.wAndDw[2] * sgn};
          const double ndw = std::max(0.0, double(d[2]));
          if (ndw <= 0.0) continue;
          std::array<int, 3> hv{};
          const bool hit = (mode == 0) ? traceRoma(a, o, sgn, hv) : traceDda(o, d, hv);
          const auto r = hit ? lookupVoxelRad(lit, hv) : skyRgb;
          for (int k = 0; k < 3; ++k) sum[k] += r[k] * ndw;
          sumW += ndw;
        }
        const double inv = sumW > 1e-6 ? (kAttrPi / sumW) : 0.0;
        lums.push_back(lum3({float(sum[0] * inv), float(sum[1] * inv), float(sum[2] * inv)}));
      } else if (mode == 2) {
        // Fibonacci cosine-weighted hemisphere (128 rays, deterministic).
        constexpr int kRays = 128;
        constexpr double kGolden = 2.39996322972865332;
        for (int i = 0; i < kRays; ++i) {
          const double u = (i + 0.5) / kRays;
          const double r = std::sqrt(u);
          const double phi = i * kGolden;
          const std::array<float, 3> d{float(r * std::cos(phi)), float(r * std::sin(phi)), float(std::sqrt(1.0 - u))};
          std::array<int, 3> hv{};
          const bool hit = traceDda(o, d, hv);
          const auto rad = hit ? lookupVoxelRad(lit, hv) : skyRgb;
          for (int k = 0; k < 3; ++k) sum[k] += rad[k];
        }
        const double inv = kAttrPi / kRays;
        lums.push_back(lum3({float(sum[0] * inv), float(sum[1] * inv), float(sum[2] * inv)}));
      } else {
        // Spec 0280 R3: 4-frame R2-jittered 4x4 stratified cosine BOM-DDA (64 rays/point).
        const std::size_t idx = lums.size();
        const std::uint32_t h0 = static_cast<std::uint32_t>((idx * 73856093u) ^ 19349663u);
        const std::uint32_t h1 = ((h0 ^ (h0 >> 16u)) * 0x45d9f3bu);
        const std::uint32_t hf = h1 ^ (h1 >> 16u);
        const double bx = static_cast<double>(hf & 0xFFFFu) / 65536.0;
        const double by = static_cast<double>((hf >> 16u) & 0xFFFFu) / 65536.0;
        for (int f = 0; f < 4; ++f) {
          const double jx = std::fmod(bx + f * 0.7548776662, 1.0);
          const double jy = std::fmod(by + f * 0.5698402909, 1.0);
          for (int s = 0; s < 16; ++s) {
            const double ux = ((s & 3) + jx) * 0.25;
            const double uy = ((s >> 2) + jy) * 0.25;
            const double r = std::sqrt(std::clamp(ux, 0.0, 1.0));
            const double phi = 2.0 * double(kAttrPi) * uy;
            const std::array<float, 3> d{float(r * std::cos(phi)), float(r * std::sin(phi)),
                                         float(std::sqrt(std::max(1.0 - ux, 0.0)))};
            std::array<int, 3> hv{};
            const bool hit = traceDda(o, d, hv);
            const auto rad = hit ? lookupVoxelRad(lit, hv) : skyRgb;
            for (int k = 0; k < 3; ++k) sum[k] += rad[k];
          }
        }
        const double inv = kAttrPi / 64.0;
        lums.push_back(lum3({float(sum[0] * inv), float(sum[1] * inv), float(sum[2] * inv)}));
      }
    }
    return lums;
  };

  auto posErrP95 = [](const std::vector<double>& a, const std::vector<double>& b) {
    std::vector<double> e;
    e.reserve(a.size());
    for (std::size_t i = 0; i < a.size(); ++i) e.push_back(std::max(0.0, a[i] - b[i]));
    std::sort(e.begin(), e.end());
    return e[std::min(e.size() - 1, (e.size() * 95) / 100)];
  };
  auto meanOf = [](const std::vector<double>& v) {
    double s = 0.0;
    for (double x : v) s += x;
    return s / static_cast<double>(std::max<std::size_t>(v.size(), 1));
  };

  const auto litFull = buildLit({true, true, true});
  const auto litNoEm = buildLit({false, true, true});
  const auto litNoPt = buildLit({true, false, true});

  const auto roma16 = evalMode(litFull, true, 0);
  const auto dda16 = evalMode(litFull, true, 1);
  const auto dda128 = evalMode(litFull, true, 2);
  const auto strat4f = evalMode(litFull, true, 3);
  const auto dda128NoEm = evalMode(litNoEm, true, 2);
  const auto dda128NoPt = evalMode(litNoPt, true, 2);
  const auto dda128NoSky = evalMode(litFull, false, 2);

  INFO("Attribution meanLum: roma16=" << meanOf(roma16) << " dda16=" << meanOf(dda16)
       << " dda128=" << meanOf(dda128) << " strat4f=" << meanOf(strat4f) << " noEm=" << meanOf(dda128NoEm)
       << " noPt=" << meanOf(dda128NoPt) << " noSky=" << meanOf(dda128NoSky)
       << " posP95(roma16-dda16)=" << posErrP95(roma16, dda16)
       << " posP95(dda16-dda128)=" << posErrP95(dda16, dda128)
       << " posP95(strat4f-dda128)=" << posErrP95(strat4f, dda128));
  CHECK(meanOf(dda128) > 0.15);
  CHECK(meanOf(dda128) > meanOf(dda128NoEm));
  CHECK(meanOf(dda128) > meanOf(dda128NoPt));
  CHECK(meanOf(dda128) > meanOf(dda128NoSky));
  CHECK(std::abs(meanOf(roma16) - meanOf(dda16)) / std::max(meanOf(dda16), 1e-4) < 0.25);
  auto maeOf = [](const std::vector<double>& a, const std::vector<double>& b) {
    double s = 0.0;
    for (std::size_t i = 0; i < a.size(); ++i) s += std::abs(a[i] - b[i]);
    return s / static_cast<double>(std::max<std::size_t>(a.size(), 1));
  };
  CHECK(std::abs(meanOf(strat4f) - meanOf(dda128)) / std::max(meanOf(dda128), 1e-4) < 0.08);
  CHECK(maeOf(strat4f, dda128) < 0.08);
  CHECK(std::isfinite(posErrP95(roma16, dda16)));
  CHECK(std::isfinite(posErrP95(dda16, dda128)));
  CHECK(posErrP95(strat4f, dda128) < 0.30);
}

TEST_CASE("Spec 0287 R2: syncDynamicVoxelScene handles spawn, despawn, material/emissive hot-sync, and Near+Far independence",
          "[runtime][diffuse_gi][voxelizer]") {
  const std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const auto nearWall = makeQuadMesh({-2.0f, -1.0f, -2.0f}, {-2.0f, -1.0f, 2.0f}, {-2.0f, 2.0f, 2.0f}, {-2.0f, 2.0f, -2.0f});
  const auto farWall = makeQuadMesh({22.0f, -1.0f, -2.0f}, {22.0f, -1.0f, 2.0f}, {22.0f, 2.0f, 2.0f}, {22.0f, 2.0f, -2.0f});
  const auto spawnBox = makeQuadMesh({1.0f, -1.0f, -1.5f}, {1.0f, -1.0f, 1.5f}, {1.0f, 1.5f, 1.5f}, {1.0f, 1.5f, -1.5f});

  auto cache = std::make_shared<StaticVoxelSceneCache>();
  cache->scrollable = true;
  cache->hasFarCascade = true;
  cache->baseConfig = WorldProbeGridConfig::bistroLocal128();
  cache->baseFarConfig = WorldProbeGridConfig::bistroFar64();
  auto meshMap = std::make_shared<StaticVoxelMeshMap>();
  meshMap->emplace(1U, nearWall);
  meshMap->emplace(2U, farWall);
  cache->meshes = meshMap;

  atlantis::world::ecs::World w;
  const auto eNear = w.createEntity();
  const auto eFar = w.createEntity();
  const auto eSpawn = w.createEntity();

  const StaticVoxelInstance iNear{.entity = eNear,
                                  .meshAsset = 1U,
                                  .worldMatrix = kIdentity,
                                  .worldMin = nearWall.localMin,
                                  .worldMax = nearWall.localMax,
                                  .linearAlbedo = {0.8f, 0.1f, 0.1f},
                                  .linearEmissive = {0.0f, 0.0f, 0.0f}};
  const StaticVoxelInstance iFar{.entity = eFar,
                                 .meshAsset = 2U,
                                 .worldMatrix = kIdentity,
                                 .worldMin = farWall.localMin,
                                 .worldMax = farWall.localMax,
                                 .linearAlbedo = {0.1f, 0.8f, 0.1f},
                                 .linearEmissive = {0.0f, 0.0f, 0.0f}};
  cache->instances = {iNear, iFar};
  cache->entityToIndex.emplace((static_cast<std::uint64_t>(eNear.generation()) << 32U) | eNear.index(), 0U);
  cache->entityToIndex.emplace((static_cast<std::uint64_t>(eFar.generation()) << 32U) | eFar.index(), 1U);

  const std::array<float, 3> nearC{0.0f, 0.0f, 0.0f};
  const std::array<float, 3> nearHe{8.0f, 4.0f, 8.0f};
  const std::array<float, 3> farC{0.0f, 0.0f, 0.0f};
  const std::array<float, 3> farHe{32.0f, 16.0f, 32.0f};
  StaticVoxelMeshMap extraMeshes;
  extraMeshes.emplace(99U, spawnBox);
  std::vector<std::uint8_t> seenScratch(8U);
  const std::size_t scratchCap = seenScratch.capacity();

  // 1. Steady state: zero mutations and zero scratch reallocations.
  std::vector<StaticVoxelInstance> live = {iNear, iFar};
  auto steady = syncDynamicVoxelScene(*cache, live, nearC, nearHe, &farC, &farHe, &extraMeshes, &seenScratch);
  CHECK(steady.nextCache == nullptr);
  CHECK_FALSE(steady.nearDirty);
  CHECK_FALSE(steady.farDirty);
  CHECK(seenScratch.capacity() == scratchCap);

  // 2. Dynamic spawn with a brand-new mesh only in extraMeshes: copy-on-write clones meshes and dirties Near+Far.
  StaticVoxelInstance iSpawn{.entity = eSpawn,
                             .meshAsset = 99U,
                             .worldMatrix = kIdentity,
                             .linearAlbedo = {0.05f, 0.15f, 0.90f},
                             .linearEmissive = {4.0f, 0.0f, 8.0f}};
  live.push_back(iSpawn);
  auto spawned = syncDynamicVoxelScene(*cache, live, nearC, nearHe, &farC, &farHe, &extraMeshes, &seenScratch);
  REQUIRE(spawned.nextCache != nullptr);
  CHECK(spawned.nearDirty);
  CHECK(spawned.farDirty);
  CHECK(spawned.nextCache->meshes.get() != cache->meshes.get());
  CHECK(spawned.nextCache->meshes->contains(99U));
  CHECK(spawned.nextCache->instances.size() == 3U);
  const auto voxAfterSpawn = recenterVoxelScene(*spawned.nextCache, nearC, 1U, 2U, false);
  REQUIRE(voxAfterSpawn.refusal.empty());
  CHECK(voxAfterSpawn.surfaceStatic.size() > recenterVoxelScene(*cache, nearC, 1U, 1U, false).surfaceStatic.size());

  // 3. Material/emissive hot-update in place: dirties Near+Far while sharing immutable mesh map.
  live[0].linearEmissive = {14.0f, 2.0f, 0.0f};
  auto matUpd = syncDynamicVoxelScene(*spawned.nextCache, live, nearC, nearHe, &farC, &farHe, &extraMeshes, &seenScratch);
  REQUIRE(matUpd.nextCache != nullptr);
  CHECK(matUpd.nearDirty);
  CHECK(matUpd.farDirty);
  CHECK(matUpd.nextCache->meshes.get() == spawned.nextCache->meshes.get());
  CHECK(matUpd.nextCache->instances[0].linearEmissive[0] == Catch::Approx(14.0f));

  // 4. Small move (0.4 m) dirties Near only; large move (1.5 m) dirties BOTH Near and Far in one pass.
  live[0].worldMatrix[12] = 0.4f;
  auto smallMove = syncDynamicVoxelScene(*matUpd.nextCache, live, nearC, nearHe, &farC, &farHe, &extraMeshes, &seenScratch);
  REQUIRE(smallMove.nextCache != nullptr);
  CHECK(smallMove.nearDirty);
  CHECK_FALSE(smallMove.farDirty);

  live[0].worldMatrix[12] = 1.9f;  // delta = 1.5 m >= 1.0 m Far threshold.
  auto bigMove = syncDynamicVoxelScene(*smallMove.nextCache, live, nearC, nearHe, &farC, &farHe, &extraMeshes, &seenScratch);
  REQUIRE(bigMove.nextCache != nullptr);
  CHECK(bigMove.nearDirty);
  CHECK(bigMove.farDirty);

  // 5. Despawn / inactive / alpha-blend omission: removing Far-only entity dirties Far only; removing Near dirties both.
  std::vector<StaticVoxelInstance> withoutFar = {live[0], live[2]};
  auto despawnFar = syncDynamicVoxelScene(*bigMove.nextCache, withoutFar, nearC, nearHe, &farC, &farHe, &extraMeshes, &seenScratch);
  REQUIRE(despawnFar.nextCache != nullptr);
  CHECK_FALSE(despawnFar.nearDirty);
  CHECK(despawnFar.farDirty);
  CHECK(despawnFar.nextCache->instances.size() == 2U);

  std::vector<StaticVoxelInstance> withoutSpawn = {live[0]};
  auto despawnNear = syncDynamicVoxelScene(*despawnFar.nextCache, withoutSpawn, nearC, nearHe, &farC, &farHe, &extraMeshes, &seenScratch);
  REQUIRE(despawnNear.nextCache != nullptr);
  CHECK(despawnNear.nearDirty);
  CHECK(despawnNear.farDirty);
  CHECK(despawnNear.nextCache->instances.size() == 1U);

  // 6. Empty initial scene cache accepts first dynamic spawn seamlessly.
  StaticVoxelSceneCache emptyCache{};
  emptyCache.baseConfig = WorldProbeGridConfig::bistroLocal128();
  emptyCache.meshes = std::make_shared<StaticVoxelMeshMap>();
  auto firstSpawn = syncDynamicVoxelScene(emptyCache, std::span<const StaticVoxelInstance>{&iSpawn, 1U}, nearC, nearHe,
                                          nullptr, nullptr, &extraMeshes, &seenScratch);
  REQUIRE(firstSpawn.nextCache != nullptr);
  CHECK(firstSpawn.nearDirty);
  CHECK_FALSE(firstSpawn.farDirty);
  CHECK(firstSpawn.nextCache->instances.size() == 1U);
}

TEST_CASE("Spec 0340 R1: dirty-column incremental voxelization matches full rebuild bit-for-bit",
          "[runtime][diffuse_gi]") {
  using namespace atlantis::renderer;
  using namespace atlantis::runtime;
  using namespace atlantis::runtime::detail;

  PickMeshGeometry cube{};
  cube.positions = {{-0.5f, -0.5f, -0.5f}, {0.5f, -0.5f, -0.5f}, {0.5f, 0.5f, -0.5f}, {-0.5f, 0.5f, -0.5f},
                    {-0.5f, -0.5f, 0.5f},  {0.5f, -0.5f, 0.5f},  {0.5f, 0.5f, 0.5f},  {-0.5f, 0.5f, 0.5f}};
  cube.indices = {0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4,
                  2, 3, 7, 2, 7, 6, 0, 4, 7, 0, 7, 3, 1, 2, 6, 1, 6, 5};
  cube.localMin = {-0.5f, -0.5f, -0.5f};
  cube.localMax = {0.5f, 0.5f, 0.5f};
  const auto meshes = std::make_shared<StaticVoxelMeshMap>();
  meshes->emplace(1U, cube);

  atlantis::world::ecs::World w;
  auto makeMat = [](float tx, float ty, float tz, float sx, float sy, float sz) {
    return std::array<float, 16>{sx, 0, 0, 0, 0, sy, 0, 0, 0, 0, sz, 0, tx, ty, tz, 1};
  };
  auto makeInst = [&](atlantis::world::ecs::EntityId e, float tx, float ty, float tz, float sx, float sy, float sz,
                      std::array<float, 3> albedo, std::array<float, 3> emissive) {
    StaticVoxelInstance s{};
    s.entity = e;
    s.meshAsset = 1U;
    s.worldMatrix = makeMat(tx, ty, tz, sx, sy, sz);
    s.worldMin = {tx - 0.5f * sx, ty - 0.5f * sy, tz - 0.5f * sz};
    s.worldMax = {tx + 0.5f * sx, ty + 0.5f * sy, tz + 0.5f * sz};
    s.linearAlbedo = albedo;
    s.linearEmissive = emissive;
    return s;
  };

  StaticVoxelSceneCache cache{};
  cache.scrollable = true;
  cache.baseConfig = WorldProbeGridConfig::bistroLocal128();
  cache.baseConfig.romaResolution = 64U;
  cache.baseConfig.maxSurfaceRecords = 65536U;
  cache.meshes = meshes;
  cache.instances = {
      makeInst(w.createEntity(), 0.0f, -1.5f, 0.0f, 10.0f, 0.4f, 10.0f, {0.7f, 0.7f, 0.7f}, {0.0f, 0.0f, 0.0f}),  // floor
      makeInst(w.createEntity(), -3.5f, 0.5f, 0.0f, 0.4f, 3.0f, 4.0f, {0.8f, 0.2f, 0.2f}, {0.0f, 0.0f, 0.0f}),    // left wall
      makeInst(w.createEntity(), 0.0f, 0.5f, -1.5f, 1.2f, 2.0f, 0.4f, {0.6f, 0.6f, 0.6f}, {0.0f, 0.0f, 0.0f}),    // sliding door
      makeInst(w.createEntity(), 2.5f, 0.8f, 0.5f, 0.6f, 0.8f, 0.6f, {0.2f, 0.8f, 0.2f}, {0.0f, 0.0f, 0.0f}),     // emissive panel
  };
  for (std::size_t i = 0; i < cache.instances.size(); ++i) {
    cache.entityToIndex.emplace((static_cast<std::uint64_t>(cache.instances[i].entity.generation()) << 32U) |
                                    cache.instances[i].entity.index(),
                                i);
  }

  const std::array<float, 3> center{0.0f, 0.0f, 0.0f};
  const auto he = cache.baseConfig.effectiveHalfExtents();
  const auto initial = recenterVoxelScene(cache, center, 10U, 1U, false);
  REQUIRE(initial.refusal.empty());
  IncrementalNearVoxelState state{};
  state.captureFrom(initial);

  auto verifyBitParity = [](const SceneSurfaceCacheUpload& inc, const SceneSurfaceCacheUpload& full) {
    REQUIRE(inc.refusal.empty());
    REQUIRE(full.refusal.empty());
    CHECK(inc.bomWords == full.bomWords);
    CHECK(inc.columnOffsets == full.columnOffsets);
    REQUIRE(inc.surfaceStatic.size() == full.surfaceStatic.size());
    for (std::size_t i = 0; i < inc.surfaceStatic.size(); ++i) {
      CHECK(inc.surfaceStatic[i].octNormal == full.surfaceStatic[i].octNormal);
      CHECK(inc.surfaceStatic[i].albedoAndFlags == full.surfaceStatic[i].albedoAndFlags);
      CHECK(inc.surfaceStatic[i].emissiveRgb9e5 == full.surfaceStatic[i].emissiveRgb9e5);
      CHECK(inc.surfaceStatic[i].packedVoxelCoord == full.surfaceStatic[i].packedVoxelCoord);
    }
    REQUIRE(inc.initialSlots.size() == full.initialSlots.size());
    for (std::size_t i = 0; i < inc.initialSlots.size(); ++i) {
      CHECK(inc.initialSlots[i].posAndFlags == full.initialSlots[i].posAndFlags);
    }
  };

  // 1. MaterialOnly fast path: flip panel emissive without moving geometry -> exact bit-parity vs full rebuild.
  auto live = cache.instances;
  live[3].linearEmissive = {6.0f, 0.2f, 0.1f};
  std::vector<std::uint8_t> seenScratch;
  const auto syncMat = syncDynamicVoxelScene(cache, live, center, he, nullptr, nullptr, nullptr, &seenScratch, 0.125f);
  REQUIRE(syncMat.nextCache != nullptr);
  CHECK(syncMat.nearDirty);
  CHECK_FALSE(syncMat.nearGeometryDirty);
  CHECK(syncMat.nearMaterialDirty);
  CHECK(syncMat.hasNearDirtyBounds);

  const auto incMat = updateIncrementalNearVoxelScene(
      state, *syncMat.nextCache, center, false, 10U, 2U, syncMat.nearGeometryDirty, syncMat.nearMaterialDirty,
      syncMat.nearDirtyMin, syncMat.nearDirtyMax);
  const auto fullMat = recenterVoxelScene(*syncMat.nextCache, center, 10U, 2U, false);
  CHECK(incMat.updateKind == SurfaceCacheUpdateKind::MaterialOnly);
  CHECK(incMat.dirtyRecordCount > 0U);
  verifyBitParity(incMat, fullMat);

  // 2. IncrementalGeometry fast path: slide door by +1.5 m -> exact bit-parity in BOM, offsets, records & probes.
  live[2].worldMatrix[12] = 1.5f;
  const auto syncGeom =
      syncDynamicVoxelScene(*syncMat.nextCache, live, center, he, nullptr, nullptr, nullptr, &seenScratch, 0.125f);
  REQUIRE(syncGeom.nextCache != nullptr);
  CHECK(syncGeom.nearDirty);
  CHECK(syncGeom.nearGeometryDirty);
  CHECK(syncGeom.hasNearDirtyBounds);

  const auto incGeom = updateIncrementalNearVoxelScene(
      state, *syncGeom.nextCache, center, false, 10U, 3U, syncGeom.nearGeometryDirty, syncGeom.nearMaterialDirty,
      syncGeom.nearDirtyMin, syncGeom.nearDirtyMax);
  const auto fullGeom = recenterVoxelScene(*syncGeom.nextCache, center, 10U, 3U, false);
  CHECK(incGeom.updateKind == SurfaceCacheUpdateKind::IncrementalGeometry);
  CHECK(incGeom.dirtyRecordCount > 0U);
  verifyBitParity(incGeom, fullGeom);

  // 3. > 50% dirty coverage falls back cleanly to Full while staying bit-identical.
  const std::array<float, 3> fullMin{-he[0], -he[1], -he[2]};
  const std::array<float, 3> fullMax{he[0], he[1], he[2]};
  const auto fallback =
      updateIncrementalNearVoxelScene(state, *syncGeom.nextCache, center, false, 10U, 4U, true, false, fullMin, fullMax);
  CHECK(fallback.updateKind == SurfaceCacheUpdateKind::Full);
  verifyBitParity(fallback, fullGeom);

  // 4. AsyncDiffuseGiScroller retains seeded Near state and propagates MaterialOnly / IncrementalGeometry cleanly.
  AsyncDiffuseGiScroller scroller;
  scroller.seedNearState(initial);
  {
    AsyncDiffuseGiScroller::CascadeRequest req{};
    req.cache = syncMat.nextCache;
    req.sceneGeneration = 10U;
    req.updateNear = true;
    req.nearTargetCenter = center;
    req.nearSnapCenter = false;
    req.nearUploadRevision = 5U;
    req.nearGeometryDirty = syncMat.nearGeometryDirty;
    req.nearMaterialDirty = syncMat.nearMaterialDirty;
    req.hasNearDirtyBounds = syncMat.hasNearDirtyBounds;
    req.nearDirtyMin = syncMat.nearDirtyMin;
    req.nearDirtyMax = syncMat.nearDirtyMax;
    scroller.requestCascades(std::move(req));
    const auto done = scroller.waitAndTake(10U);
    REQUIRE(done.has_value());
    CHECK(done->updateKind == SurfaceCacheUpdateKind::MaterialOnly);
    verifyBitParity(*done, fullMat);
  }
}

TEST_CASE("Spec 0352 R1: buildFarFieldSkyGi dual-layer heights, horizon sky visibility, overhang, canopy & recenter",
          "[runtime][diffuse_gi][spec0352]") {
  using namespace atlantis::renderer;
  using namespace atlantis::runtime;
  using namespace atlantis::runtime::detail;

  auto makeBox = [](float minX, float minY, float minZ, float maxX, float maxY, float maxZ) {
    PickMeshGeometry g{};
    g.positions = {
        {minX, minY, minZ}, {maxX, minY, minZ}, {maxX, maxY, minZ}, {minX, maxY, minZ},
        {minX, minY, maxZ}, {maxX, minY, maxZ}, {maxX, maxY, maxZ}, {minX, maxY, maxZ},
    };
    g.indices = {
        0, 2, 1, 0, 3, 2,  // -Z
        4, 5, 6, 4, 6, 7,  // +Z
        0, 4, 7, 0, 7, 3,  // -X
        1, 2, 6, 1, 6, 5,  // +X
        3, 7, 6, 3, 6, 2,  // +Y
        0, 1, 5, 0, 5, 4,  // -Y
    };
    g.localMin = {minX, minY, minZ};
    g.localMax = {maxX, maxY, maxZ};
    return g;
  };
  auto makeUpQuad = [](float minX, float maxX, float minZ, float maxZ, float y) {
    PickMeshGeometry g{};
    g.positions = {{minX, y, minZ}, {minX, y, maxZ}, {maxX, y, maxZ}, {maxX, y, minZ}};
    g.indices = {0, 1, 2, 0, 2, 3};  // CCW +Y normal
    g.localMin = {minX, y, minZ};
    g.localMax = {maxX, y, maxZ};
    return g;
  };

  constexpr std::array<float, 16> kId = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const PickMeshGeometry ground = makeUpQuad(-80.0f, 80.0f, -80.0f, 80.0f, 0.0f);
  // Deep narrow canyon around (-40, +40): 24 m tall walls on all 4 sides, open sky overhead.
  const PickMeshGeometry canyonW = makeBox(-50.0f, 0.0f, 30.0f, -44.0f, 24.0f, 50.0f);
  const PickMeshGeometry canyonE = makeBox(-36.0f, 0.0f, 30.0f, -30.0f, 24.0f, 50.0f);
  const PickMeshGeometry canyonS = makeBox(-50.0f, 0.0f, 30.0f, -30.0f, 24.0f, 36.0f);
  const PickMeshGeometry canyonN = makeBox(-50.0f, 0.0f, 44.0f, -30.0f, 24.0f, 50.0f);
  // Closed cave/overhang around (-40, -40): solid box roof at y = 7..9 m plus enclosing walls.
  const PickMeshGeometry caveRoof = makeBox(-52.0f, 7.0f, -52.0f, -28.0f, 9.0f, -28.0f);
  // Porous double-sided forest canopy around (+40, -40) at y = 7 m above open ground.
  const PickMeshGeometry canopy = makeUpQuad(28.0f, 52.0f, -52.0f, -28.0f, 7.0f);
  // Single tall eastern ridge strictly east (+X) of (0, 0) at x = 8..14 m, y = 0..24 m.
  const PickMeshGeometry eastRidge = makeBox(8.0f, 0.0f, -12.0f, 14.0f, 24.0f, 12.0f);

  std::vector<VoxelMeshInstance> instances = {
      {.geometry = &ground, .worldMatrix = kId, .linearAlbedo = {0.35f, 0.45f, 0.20f}},
      {.geometry = &canyonW, .worldMatrix = kId, .linearAlbedo = {0.75f, 0.35f, 0.15f}},
      {.geometry = &canyonE, .worldMatrix = kId, .linearAlbedo = {0.75f, 0.35f, 0.15f}},
      {.geometry = &canyonS, .worldMatrix = kId, .linearAlbedo = {0.75f, 0.35f, 0.15f}},
      {.geometry = &canyonN, .worldMatrix = kId, .linearAlbedo = {0.75f, 0.35f, 0.15f}},
      {.geometry = &caveRoof, .worldMatrix = kId, .linearAlbedo = {0.50f, 0.50f, 0.50f}},
      {.geometry = &canopy, .worldMatrix = kId, .linearAlbedo = {0.15f, 0.45f, 0.10f}, .doubleSided = true},
      {.geometry = &eastRidge, .worldMatrix = kId, .linearAlbedo = {0.60f, 0.55f, 0.50f}},
  };

  bool needsScroll = true;
  const auto ff = buildFarFieldSkyGi(instances, 128U, {0.0f, 0.0f}, 1U, 1U, &needsScroll);
  REQUIRE(ff != nullptr);
  CHECK(ff->valid());
  CHECK(ff->dimX == 128U);
  CHECK(ff->dimZ == 128U);
  CHECK(ff->packedSlotCount() == 512U);
  CHECK_FALSE(needsScroll);

  auto sampleCell = [&](float wx, float wz) -> std::array<std::uint32_t, 4> {
    const float u = (wx - ff->boundsMinXZ[0]) / (ff->boundsMaxXZ[0] - ff->boundsMinXZ[0]);
    const float v = (wz - ff->boundsMinXZ[1]) / (ff->boundsMaxXZ[1] - ff->boundsMinXZ[1]);
    const std::uint32_t ix = static_cast<std::uint32_t>(std::clamp(static_cast<int>(u * ff->dimX), 0, 127));
    const std::uint32_t iz = static_cast<std::uint32_t>(std::clamp(static_cast<int>(v * ff->dimZ), 0, 127));
    return ff->cells[std::size_t{iz} * ff->dimX + ix];
  };
  auto skyOpen = [](const std::array<std::uint32_t, 4>& c) { return static_cast<float>(c[1] & 255U) / 255.0f; };
  auto skyUnder = [](const std::array<std::uint32_t, 4>& c) { return static_cast<float>((c[1] >> 8U) & 255U) / 255.0f; };
  auto roofCov = [](const std::array<std::uint32_t, 4>& c) { return static_cast<float>((c[1] >> 16U) & 255U) / 255.0f; };
  auto canopyDens = [](const std::array<std::uint32_t, 4>& c) { return static_cast<float>((c[1] >> 25U) & 127U) / 127.0f; };
  auto horizonNibble = [](const std::array<std::uint32_t, 4>& c, unsigned k) {
    return static_cast<float>((c[3] >> (k * 4U)) & 15U) / 15.0f;
  };

  // 1. Open plateau (+45, +45): full sky visibility, zero roof.
  const auto cPlateau = sampleCell(45.0f, 45.0f);
  CHECK((cPlateau[1] & (1U << 24U)) != 0U);
  CHECK(skyOpen(cPlateau) > 0.90f);
  CHECK(roofCov(cPlateau) < 0.05f);

  // 2. Deep canyon (-40, +40): heavily occluded horizon sky visibility, zero false overhang.
  const auto cCanyon = sampleCell(-40.0f, 40.0f);
  CHECK(skyOpen(cCanyon) < 0.45f);
  CHECK(roofCov(cCanyon) < 0.05f);

  // 3. Closed cave (-40, -40): solid roof detected, under-roof sky visibility crushed near zero.
  const auto cCave = sampleCell(-40.0f, -40.0f);
  CHECK(roofCov(cCave) > 0.80f);
  CHECK(skyUnder(cCave) < 0.12f);

  // 4. Porous double-sided forest canopy (+40, -40): canopy density > 0.35, dappled under-canopy sky vis.
  const auto cCanopy = sampleCell(40.0f, -40.0f);
  CHECK(canopyDens(cCanopy) > 0.35f);
  CHECK(roofCov(cCanopy) > 0.25f);
  CHECK(roofCov(cCanopy) < 0.78f);
  CHECK(skyUnder(cCanopy) > 0.20f);
  CHECK(skyUnder(cCanopy) < 0.75f);

  // 5. Directional 8-azimuth horizon check at (0, 0): east (+X, k=0) strongly blocked, west (-X, k=4) open.
  const auto cOrigin = sampleCell(0.0f, 0.0f);
  CHECK(horizonNibble(cOrigin, 0U) >= 0.50f);
  CHECK(horizonNibble(cOrigin, 4U) <= 0.20f);

  // 6. Mega-world (> 512 m span) triggers scrolling & recenterFarFieldSkyGi shifts window around focus.
  const PickMeshGeometry megaGround = makeUpQuad(-400.0f, 400.0f, -400.0f, 400.0f, 0.0f);
  std::vector<VoxelMeshInstance> megaInstances = {{.geometry = &megaGround, .worldMatrix = kId}};
  bool megaScroll = false;
  const auto ffMega0 = buildFarFieldSkyGi(megaInstances, 64U, {0.0f, 0.0f}, 2U, 1U, &megaScroll);
  REQUIRE(ffMega0 != nullptr);
  CHECK(megaScroll);
  CHECK(ffMega0->packedSlotCount() == 128U);
  const auto ffMega1 = buildFarFieldSkyGi(megaInstances, 64U, {120.0f, -96.0f}, 2U, 2U, &megaScroll);
  REQUIRE(ffMega1 != nullptr);
  CHECK(ffMega1->boundsMinXZ[0] > ffMega0->boundsMinXZ[0] + 100.0f);
  CHECK(ffMega1->boundsMinXZ[1] < ffMega0->boundsMinXZ[1] - 80.0f);
}

TEST_CASE("GI representative albedo uses terrain splat layers and macro tint instead of splat weight maps",
          "[runtime][diffuse_gi][voxelizer]") {
  auto make1x1 = [](std::uint8_t r, std::uint8_t g, std::uint8_t b, std::uint8_t a, TextureColorSpace cs) {
    TextureAssetData t{};
    t.width = 1;
    t.height = 1;
    t.colorSpace = cs;
    t.layout = TextureDataLayout::Rgba8;
    t.mipCount = 1;
    t.pixelBytes = {r, g, b, a};
    return t;
  };

  // Splat weight map dominated by Layer 0 (R=255, G=0, B=0) would look bright red if misread as albedo.
  std::unordered_map<AssetId, TextureAssetData> textures;
  textures.emplace(100ULL, make1x1(255, 0, 0, 0, TextureColorSpace::Unorm));     // splatWeight0 (100% layer 0)
  textures.emplace(101ULL, make1x1(0, 0, 0, 0, TextureColorSpace::Unorm));       // splatWeight1
  textures.emplace(102ULL, make1x1(188, 188, 188, 255, TextureColorSpace::Srgb)); // macroTint (~0.5 linear = 1.0x)
  textures.emplace(103ULL, make1x1(80, 140, 60, 255, TextureColorSpace::Srgb));  // 2D atlas green grass

  // 2-layer Texture2DArray: layer 0 = meadow green (80,140,60), layer 1 = grey gravel (160,160,160).
  TextureAssetData arrTex{};
  arrTex.width = 1;
  arrTex.height = 1;
  arrTex.colorSpace = TextureColorSpace::Srgb;
  arrTex.layout = TextureDataLayout::Rgba8;
  arrTex.mipCount = 1;
  arrTex.isArray = true;
  arrTex.arrayLayers = 2;
  arrTex.pixelBytes = {80, 140, 60, 255, 160, 160, 160, 255};
  textures.emplace(104ULL, arrTex);

  std::unordered_map<AssetId, std::array<float, 3>> cache;

  // 1. PbrTerrainSplat uses layerAlbedoHeightAtlas, never red splatWeight0.
  MaterialAssetData splatMat{};
  splatMat.kind = MaterialKind::PbrTerrainSplat;
  splatMat.metallicFactor = 0.0f;
  splatMat.textureAsset = 100ULL;
  splatMat.macroTintMap = 102ULL;
  splatMat.layerAlbedoHeightAtlas = 103ULL;
  splatMat.macroStrength = 1.0f;
  const auto splatAlb = resolveRepresentativeMaterialAlbedo(splatMat, textures, cache);
  CHECK(splatAlb[1] > splatAlb[0] * 2.0f);
  CHECK(splatAlb[0] < 0.15f);

  // 2. PbrTerrainSplatArray weights layer 0 (green) & layer 1 (grey) via splatWeight0 instead of red weight map.
  MaterialAssetData arrMat{};
  arrMat.kind = MaterialKind::PbrTerrainSplatArray;
  arrMat.metallicFactor = 0.0f;
  arrMat.textureAsset = 100ULL;
  arrMat.splatWeightMap1 = 101ULL;
  arrMat.macroTintMap = 102ULL;
  arrMat.layerAlbedoHeightArray = 104ULL;
  arrMat.layerCount = 2;
  arrMat.macroStrength = 1.0f;
  const auto arrAlb0 = resolveRepresentativeMaterialAlbedo(arrMat, textures, cache);
  CHECK(arrAlb0[1] > arrAlb0[0] * 2.0f);
  CHECK(arrAlb0[0] < 0.15f);

  // Shifting weight 100% to layer 1 (G=255) moves representative albedo to neutral grey layer 1.
  textures[100ULL] = make1x1(0, 255, 0, 0, TextureColorSpace::Unorm);
  const auto arrAlb1 = resolveRepresentativeMaterialAlbedo(arrMat, textures, cache);
  CHECK(arrAlb1[0] == Catch::Approx(arrAlb1[1]).margin(1e-3f));
  CHECK(arrAlb1[0] > 0.30f);
}

TEST_CASE("Spec 0363 / ADR 0396 D2: Pure GI card bit-2 voxel flag parity across full and incremental builds",
          "[runtime][diffuse_gi][voxelizer]") {
  const std::array<float, 16> kId{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const auto wallQuad = makeQuadMesh({-3.0f, -1.5f, -2.5f}, {3.0f, -1.5f, -2.5f}, {3.0f, 1.5f, -2.5f}, {-3.0f, 1.5f, -2.5f});
  const auto regEmissiveQuad =
      makeQuadMesh({-2.2f, -0.5f, -0.5f}, {-1.4f, -0.5f, -0.5f}, {-1.4f, 0.5f, -0.5f}, {-2.2f, 0.5f, -0.5f});
  const auto cardQuad = makeQuadMesh({-0.5f, -0.5f, 0.0f}, {0.5f, -0.5f, 0.0f}, {0.5f, 0.5f, 0.0f}, {-0.5f, 0.5f, 0.0f});

  auto meshes = std::make_shared<StaticVoxelMeshMap>();
  meshes->emplace(1U, wallQuad);
  meshes->emplace(2U, regEmissiveQuad);
  meshes->emplace(3U, cardQuad);

  std::array<float, 16> cardXform0 = kId;
  cardXform0[12] = 1.2f;
  cardXform0[13] = 0.0f;
  cardXform0[14] = 0.4f;

  atlantis::world::ecs::World w;
  const auto eWall = w.createEntity();
  const auto eReg = w.createEntity();

  StaticVoxelSceneCache cache{};
  cache.meshes = meshes;
  cache.baseConfig = WorldProbeGridConfig::bistroLocal128();
  cache.baseConfig.volumeCenter = {0.0f, 0.0f, 0.0f};
  cache.baseConfig.volumeHalfExtents = {4.0f, 2.5f, 4.0f};
  cache.baseConfig.romaResolution = 64U;
  cache.instances.push_back(StaticVoxelInstance{
      .entity = eWall, .meshAsset = 1U, .worldMatrix = kId, .worldMin = wallQuad.localMin,
      .worldMax = wallQuad.localMax, .linearAlbedo = {0.75f, 0.75f, 0.75f}});
  cache.instances.push_back(StaticVoxelInstance{
      .entity = eReg, .meshAsset = 2U, .worldMatrix = kId, .worldMin = regEmissiveQuad.localMin,
      .worldMax = regEmissiveQuad.localMax, .linearAlbedo = {0.0f, 0.0f, 0.0f}, .linearEmissive = {3.0f, 0.2f, 0.2f}});
  cache.instances.push_back(StaticVoxelInstance{
      .meshAsset = 3U,
      .worldMatrix = cardXform0,
      .worldMin = {0.7f, -0.5f, 0.4f},
      .worldMax = {1.7f, 0.5f, 0.4f},
      .linearAlbedo = {0.0f, 0.0f, 0.0f},
      .linearEmissive = {0.2f, 8.0f, 10.0f},
      .isPureGiCard = true,
      .syntheticKey = (0xFFFFFFFFULL << 32U) | 1ULL,
  });
  cache.entityToIndex.emplace((static_cast<std::uint64_t>(eWall.generation()) << 32U) | eWall.index(), 0U);
  cache.entityToIndex.emplace((static_cast<std::uint64_t>(eReg.generation()) << 32U) | eReg.index(), 1U);
  cache.entityToIndex.emplace((0xFFFFFFFFULL << 32U) | 1ULL, 2U);

  // 1. Full build sets bit 2 (4u) ONLY on Pure GI Card voxels while keeping emissiveRgb9e5 intact.
  const auto full0 = recenterVoxelScene(cache, {0.0f, 0.0f, 0.0f}, 1U, 1U, false);
  REQUIRE(full0.refusal.empty());
  std::uint32_t cardTagged = 0U;
  std::uint32_t regEmissiveUntagged = 0U;
  for (const auto& s : full0.surfaceStatic) {
    const std::uint32_t flags = (s.albedoAndFlags >> 24U) & 0xFFU;
    if ((flags & 4U) != 0U) {
      CHECK(s.emissiveRgb9e5 != 0U);  // Keep emission in surfaceStatic so Specular GI & WorldProbe stay intact.
      ++cardTagged;
    } else if (s.emissiveRgb9e5 != 0U) {
      ++regEmissiveUntagged;
    }
  }
  CHECK(cardTagged >= 16U);
  CHECK(regEmissiveUntagged >= 16U);

  // 2. Move & recolor Pure GI Card via incremental dirty-column path -> bit-identical to full recenterVoxelScene().
  IncrementalNearVoxelState incState{};
  incState.captureFrom(full0);

  auto liveInputs = cache.instances;
  liveInputs[2].worldMatrix[12] = 0.6f;
  liveInputs[2].linearEmissive = {10.0f, 4.0f, 0.2f};
  const auto synced = syncDynamicVoxelScene(cache, liveInputs, {0.0f, 0.0f, 0.0f}, {4.0f, 2.5f, 4.0f},
                                            nullptr, nullptr, nullptr, nullptr, 0.1f, 1.0f);
  REQUIRE(synced.nextCache != nullptr);
  REQUIRE(synced.nearDirty);
  REQUIRE(synced.hasNearDirtyBounds);

  const auto inc1 = updateIncrementalNearVoxelScene(
      incState, *synced.nextCache, {0.0f, 0.0f, 0.0f}, false, 1U, 2U, synced.nearGeometryDirty,
      synced.nearMaterialDirty, synced.nearDirtyMin, synced.nearDirtyMax);
  const auto full1 = recenterVoxelScene(*synced.nextCache, {0.0f, 0.0f, 0.0f}, 1U, 2U, false);
  REQUIRE(inc1.updateKind == atlantis::renderer::SurfaceCacheUpdateKind::IncrementalGeometry);
  REQUIRE(inc1.surfaceStatic.size() == full1.surfaceStatic.size());
  CHECK(inc1.bomWords == full1.bomWords);
  CHECK(inc1.columnOffsets == full1.columnOffsets);
  for (std::size_t i = 0; i < full1.surfaceStatic.size(); ++i) {
    CHECK(inc1.surfaceStatic[i].albedoAndFlags == full1.surfaceStatic[i].albedoAndFlags);
    CHECK(inc1.surfaceStatic[i].emissiveRgb9e5 == full1.surfaceStatic[i].emissiveRgb9e5);
  }
}

TEST_CASE("Spec 0382 R4: Fibonacci 16-axis ROMA lattice full-set and 8-ray checkerboard parity isotropy",
          "[runtime][diffuse_gi][voxelizer]") {
  const auto axes = generateBoxProjectedRomaAxes(96U, {0.0f, 0.0f, 0.0f}, {3.0f, 3.0f, 3.0f});
  const auto axesRepeat = generateBoxProjectedRomaAxes(96U, {0.0f, 0.0f, 0.0f}, {3.0f, 3.0f, 3.0f});
  const auto axesAlt = generateBoxProjectedRomaAxes(96U, {0.0f, 0.0f, 0.0f}, {3.0f, 3.0f, 3.0f}, 12345U);
  REQUIRE(axes.size() == 16U);
  REQUIRE(axesRepeat.size() == 16U);
  REQUIRE(axesAlt.size() == 16U);

  auto dot3 = [](const std::array<double, 3>& a, const std::array<double, 3>& b) {
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
  };
  constexpr double kRadToDeg = 180.0 / 3.14159265358979323846;

  // Determinism, unit orthonormality, positive +Y hemisphere, and distinct non-default seed twist.
  bool anySeedDiff = false;
  for (std::size_t i = 0; i < 16U; ++i) {
    CHECK(axes[i].wAndDw == axesRepeat[i].wAndDw);
    if (std::abs(axes[i].wAndDw[0] - axesAlt[i].wAndDw[0]) > 1e-4f) anySeedDiff = true;
    const std::array<double, 3> u{axes[i].uAndDu[0], axes[i].uAndDu[1], axes[i].uAndDu[2]};
    const std::array<double, 3> v{axes[i].vAndDv[0], axes[i].vAndDv[1], axes[i].vAndDv[2]};
    const std::array<double, 3> w{axes[i].wAndDw[0], axes[i].wAndDw[1], axes[i].wAndDw[2]};
    CHECK(w[1] > 0.0);
    CHECK(dot3(u, u) == Catch::Approx(1.0).margin(1e-5));
    CHECK(dot3(v, v) == Catch::Approx(1.0).margin(1e-5));
    CHECK(dot3(w, w) == Catch::Approx(1.0).margin(1e-5));
    CHECK(std::abs(dot3(u, v)) <= 1e-5);
    CHECK(std::abs(dot3(u, w)) <= 1e-5);
    CHECK(std::abs(dot3(v, w)) <= 1e-5);
    CHECK(axes[i].wAndDw[3] > 0.0f);
  }
  CHECK(anySeedDiff);

  auto checkIsotropy = [&](const std::vector<std::array<double, 3>>& subset, double minSepFloorDeg,
                           double maxHoleCeilDeg) {
    std::vector<std::array<double, 3>> dirs;
    dirs.reserve(subset.size() * 2U);
    for (const auto& a : subset) {
      dirs.push_back(a);
      dirs.push_back({-a[0], -a[1], -a[2]});
    }
    double minSep = 180.0;
    for (std::size_t i = 0; i < dirs.size(); ++i) {
      for (std::size_t j = i + 1; j < dirs.size(); ++j) {
        const double ang = std::acos(std::clamp(dot3(dirs[i], dirs[j]), -1.0, 1.0)) * kRadToDeg;
        minSep = std::min(minSep, ang);
      }
    }
    // Exact spherical Voronoi covering radius: every maximal empty cap center is equidistant from >= 3 signed vertices.
    double maxHole = 0.0;
    const std::size_t m = dirs.size();
    for (std::size_t i = 0; i < m; ++i) {
      for (std::size_t j = i + 1; j < m; ++j) {
        const std::array<double, 3> ab{dirs[j][0] - dirs[i][0], dirs[j][1] - dirs[i][1], dirs[j][2] - dirs[i][2]};
        for (std::size_t k = j + 1; k < m; ++k) {
          const std::array<double, 3> ac{dirs[k][0] - dirs[i][0], dirs[k][1] - dirs[i][1], dirs[k][2] - dirs[i][2]};
          const std::array<double, 3> c{ab[1] * ac[2] - ab[2] * ac[1], ab[2] * ac[0] - ab[0] * ac[2],
                                        ab[0] * ac[1] - ab[1] * ac[0]};
          const double len = std::sqrt(dot3(c, c));
          if (len <= 1e-12) continue;
          const std::array<double, 3> q{c[0] / len, c[1] / len, c[2] / len};
          double bestAbsDot = 0.0;
          for (const auto& a : subset) bestAbsDot = std::max(bestAbsDot, std::abs(dot3(q, a)));
          maxHole = std::max(maxHole, std::acos(std::clamp(bestAbsDot, 0.0, 1.0)) * kRadToDeg);
        }
      }
    }
    CHECK(minSep >= minSepFloorDeg);
    CHECK(maxHole <= maxHoleCeilDeg);
  };

  auto checkSet = [&](const std::vector<atlantis::renderer::RomaAxisGpu>& set) {
    std::vector<std::array<double, 3>> all16;
    std::vector<std::array<double, 3>> parity0;
    std::vector<std::array<double, 3>> parity1;
    for (std::size_t i = 0; i < 16U; ++i) {
      const std::array<double, 3> w{set[i].wAndDw[0], set[i].wAndDw[1], set[i].wAndDw[2]};
      all16.push_back(w);
      if ((((i >> 2U) + (i & 3U)) & 1U) == 0U) parity0.push_back(w);
      else parity1.push_back(w);
    }
    checkIsotropy(all16, 20.5, 28.0);
    checkIsotropy(parity0, 33.0, 45.0);
    checkIsotropy(parity1, 33.0, 45.0);
  };
  checkSet(axes);
  checkSet(axesAlt);  // Spec 0384 R6: non-default seed preserves both 8-ray checkerboard parities identically.
}
