// Spec 0283 R1 / ADR 0320: GPU-independent unit tests for Renderer-native MeshLodGroup math.

#include <atlantis/renderer/mesh_lod.h>

#include <array>
#include <cmath>
#include <cstdint>
#include <optional>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::renderer::computeProjectedScreenHeight;
using atlantis::renderer::kInvalidLodHysteresisSlot;
using atlantis::renderer::LodCameraParams;
using atlantis::renderer::Mesh;
using atlantis::renderer::MeshLocalBounds;
using atlantis::renderer::MeshLodGroup;
using atlantis::renderer::MeshLodLevel;
using atlantis::renderer::selectMeshLod;

[[nodiscard]] std::array<float, 16> makeTranslationScale(float tx, float ty, float tz, float sx = 1.0f, float sy = 1.0f,
                                                         float sz = 1.0f) {
  return {
      sx, 0.0f, 0.0f, 0.0f,
      0.0f, sy, 0.0f, 0.0f,
      0.0f, 0.0f, sz, 0.0f,
      tx, ty, tz, 1.0f,
  };
}

}  // namespace

TEST_CASE("Spec 0283: computeProjectedScreenHeight follows worldRadius * |P[5]| / d with scale and override",
          "[renderer][mesh_lod]") {
  // Unit box [-1, 1]^3 -> half-diagonal = sqrt(3).
  const std::optional<MeshLocalBounds> unitBox = MeshLocalBounds{{-1.0f, -1.0f, -1.0f}, {1.0f, 1.0f, 1.0f}};
  const float projY = 2.0f;  // ~53 deg FOV

  const float hAt10 = computeProjectedScreenHeight(unitBox, makeTranslationScale(0.0f, 0.0f, -10.0f),
                                                   {0.0f, 0.0f, 0.0f}, projY, 0.0f);
  CHECK(hAt10 == Catch::Approx(std::sqrt(3.0f) * projY / 10.0f).margin(1e-4f));

  // Non-uniform scale uses max column length (3.0).
  const float hScaled = computeProjectedScreenHeight(unitBox, makeTranslationScale(0.0f, 0.0f, -20.0f, 1.0f, 3.0f, 0.5f),
                                                     {0.0f, 0.0f, 0.0f}, projY, 0.0f);
  CHECK(hScaled == Catch::Approx(std::sqrt(3.0f) * 3.0f * projY / 20.0f).margin(1e-4f));

  // Explicit boundingRadiusOverride replaces localBounds half-diagonal for multi-submesh parity.
  const float hOverride = computeProjectedScreenHeight(unitBox, makeTranslationScale(0.0f, 0.0f, -10.0f),
                                                       {0.0f, 0.0f, 0.0f}, projY, 2.5f);
  CHECK(hOverride == Catch::Approx(2.5f * projY / 10.0f).margin(1e-4f));

  // Camera inside bounding sphere always returns >= 1.0f so LOD0 is guaranteed.
  const float hInside = computeProjectedScreenHeight(unitBox, makeTranslationScale(0.0f, 0.0f, -0.5f),
                                                     {0.0f, 0.0f, 0.0f}, projY, 0.0f);
  CHECK(hInside >= 1.0f);

  // Doubling |P[5]| (zooming telephoto lens 2x) doubles projected screen height.
  const float hZoom = computeProjectedScreenHeight(unitBox, makeTranslationScale(0.0f, 0.0f, -10.0f),
                                                   {0.0f, 0.0f, 0.0f}, projY * 2.0f, 0.0f);
  CHECK(hZoom == Catch::Approx(hAt10 * 2.0f).margin(1e-4f));
}

TEST_CASE("Spec 0283: selectMeshLod enforces thresholds, hysteresis deadband, bias, forcedLod, cull, and shadowLodBias",
          "[renderer][mesh_lod]") {
  const auto* m0 = reinterpret_cast<const Mesh*>(static_cast<std::uintptr_t>(0x1000));
  const auto* m1 = reinterpret_cast<const Mesh*>(static_cast<std::uintptr_t>(0x2000));
  const auto* m2 = reinterpret_cast<const Mesh*>(static_cast<std::uintptr_t>(0x3000));
  const auto* s0 = reinterpret_cast<const atlantis::rhi::Buffer*>(static_cast<std::uintptr_t>(0xA000));
  const auto* s1 = reinterpret_cast<const atlantis::rhi::Buffer*>(static_cast<std::uintptr_t>(0xB000));
  const auto* s2 = reinterpret_cast<const atlantis::rhi::Buffer*>(static_cast<std::uintptr_t>(0xC000));

  MeshLodGroup group{};
  group.levelCount = 3;
  group.levels[0] = MeshLodLevel{.mesh = m0, .skinBuffer = s0, .minScreenHeight = 0.20f};
  group.levels[1] = MeshLodLevel{.mesh = m1, .skinBuffer = s1, .minScreenHeight = 0.08f};
  group.levels[2] = MeshLodLevel{.mesh = m2, .skinBuffer = s2, .minScreenHeight = 0.00f};
  group.hysteresis = 0.02f;
  group.shadowLodBias = 1;
  group.cullScreenHeight = 0.02f;
  group.boundingRadiusOverride = 1.0f;

  const std::optional<MeshLocalBounds> bounds = MeshLocalBounds{{-0.5f, -0.5f, -0.5f}, {0.5f, 0.5f, 0.5f}};
  // projectionYScale = 2.0 and radius = 1.0 => screenHeight = 2.0 / d.
  LodCameraParams cam{.cameraWorldPosition = {0.0f, 0.0f, 0.0f}, .projectionYScale = 2.0f, .lodBias = 0.0f, .forcedLod = -1};
  std::uint8_t slot = kInvalidLodHysteresisSlot;

  // Initial selection at d = 8.0 -> h = 0.25 -> LOD0.
  auto r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -8.0f), cam, &slot, false);
  CHECK_FALSE(r.culled);
  CHECK(r.lodIndex == 0);
  CHECK(r.mesh == m0);
  CHECK(r.skinBuffer == s0);
  CHECK(slot == 0);

  // Hysteresis prevents switching LOD0 -> LOD1 when dipping inside [0.18, 0.20]: d = 10.5 -> h = 0.1905.
  r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -10.5f), cam, &slot, false);
  CHECK(r.lodIndex == 0);
  CHECK(slot == 0);

  // Crossing below 0.20 - 0.02 = 0.18 switches cleanly to LOD1: d = 12.0 -> h = 0.1667.
  r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -12.0f), cam, &slot, false);
  CHECK(r.lodIndex == 1);
  CHECK(r.mesh == m1);
  CHECK(r.skinBuffer == s1);
  CHECK(slot == 1);

  // Moving back slightly inside [0.20, 0.22] stays at LOD1 (no flicker): d = 9.5 -> h = 0.2105.
  r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -9.5f), cam, &slot, false);
  CHECK(r.lodIndex == 1);
  CHECK(slot == 1);

  // Crossing above 0.20 + 0.02 = 0.22 upgrades back to LOD0: d = 8.5 -> h = 0.2353.
  r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -8.5f), cam, &slot, false);
  CHECK(r.lodIndex == 0);
  CHECK(slot == 0);

  // Shadow query adds shadowLodBias (= 1) -> LOD1 and NEVER mutates primary hysteresis slot!
  auto sh = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -8.5f), cam, &slot, true);
  CHECK_FALSE(sh.culled);
  CHECK(sh.lodIndex == 1);
  CHECK(sh.mesh == m1);
  CHECK(sh.skinBuffer == s1);
  CHECK(slot == 0);

  // Far away d = 40 -> h = 0.05 -> LOD2; shadow clamps to levelCount - 1 = 2.
  r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -40.0f), cam, &slot, false);
  CHECK(r.lodIndex == 2);
  CHECK(r.mesh == m2);
  sh = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -40.0f), cam, nullptr, true);
  CHECK(sh.lodIndex == 2);

  // Beyond cullScreenHeight (d = 200 -> h = 0.01 < 0.02) -> culled!
  r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -200.0f), cam, &slot, false);
  CHECK(r.culled);

  // Positive lodBias (+1 octave halves effective height: h = 0.25 -> 0.125 -> LOD1).
  LodCameraParams biasedCam = cam;
  biasedCam.lodBias = 1.0f;
  std::uint8_t freshSlot = kInvalidLodHysteresisSlot;
  r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -8.0f), biasedCam, &freshSlot, false);
  CHECK(r.lodIndex == 1);

  // forcedLod overrides screen coverage and suppresses culling (clamped to levelCount - 1).
  LodCameraParams forcedCam = cam;
  forcedCam.forcedLod = 3;
  r = selectMeshLod(group, bounds, makeTranslationScale(0.0f, 0.0f, -200.0f), forcedCam, &freshSlot, false);
  CHECK_FALSE(r.culled);
  CHECK(r.lodIndex == 2);
  CHECK(r.mesh == m2);
}
