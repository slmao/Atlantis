// Spec 0198 / ADR 0239 D1: unit tests for unified Vulkan [0, 1] frustum-OBB culling.

#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/frustum_culling.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/temporal_reprojection.h>

#include <array>
#include <cmath>
#include <limits>
#include <memory>

#include <catch2/catch_test_macros.hpp>

#include "fake_command_list.h"

using atlantis::render_graph::test::FakeBuffer;
using atlantis::renderer::DrawItem;
using atlantis::renderer::Mesh;
using atlantis::renderer::MeshLocalBounds;
using atlantis::renderer::overlapsClipBox;
using atlantis::renderer::overlapsViewFrustum;
using atlantis::renderer::temporalFrustumClip;

namespace {

using Mat4 = std::array<float, 16>;

[[nodiscard]] Mat4 identity() {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
}

[[nodiscard]] Mat4 translation(float x, float y, float z) {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, z, 1};
}

// Right-handed Vulkan [0, 1] depth, Y-flipped perspective matrix looking down -Z.
[[nodiscard]] Mat4 perspectiveVulkan(float fovYRadians, float aspect, float nearZ, float farZ) {
  const float f = 1.0f / std::tan(fovYRadians * 0.5f);
  Mat4 m{};
  m[0] = f / aspect;
  m[5] = -f;
  m[10] = farZ / (nearZ - farZ);
  m[11] = -1.0f;
  m[14] = (nearZ * farZ) / (nearZ - farZ);
  return m;
}

// Right-handed Vulkan [0, 1] depth orthographic matrix matching computeShadowLightSpaceMatrices().
[[nodiscard]] Mat4 orthoVulkan(float halfWidth, float nearZ, float farZ) {
  Mat4 m{};
  m[0] = 1.0f / halfWidth;
  m[5] = -1.0f / halfWidth;
  m[10] = -1.0f / (farZ - nearZ);
  m[14] = -nearZ / (farZ - nearZ);
  m[15] = 1.0f;
  return m;
}

[[nodiscard]] Mesh fakeMeshWithBounds(std::optional<MeshLocalBounds> bounds) {
  return Mesh(std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Vertex, 0),
              std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Index, 0), 3, {0.0f, 0.0f, 0.0f}, bounds);
}

}  // namespace

TEST_CASE("overlapsViewFrustum(): perspective frustum accepts inside and culls outside all 6 planes",
          "[renderer][frustum_culling]") {
  // 90 deg vertical FOV, aspect 1.0 -> at z = -10, visible x/y span is [-10, 10].
  const Mat4 clip = perspectiveVulkan(1.57079632679f, 1.0f, 1.0f, 100.0f);
  const MeshLocalBounds unitBox{{-1.0f, -1.0f, -1.0f}, {1.0f, 1.0f, 1.0f}};

  CHECK(overlapsViewFrustum(clip, translation(0.0f, 0.0f, -10.0f), unitBox));
  // Grazing each edge inside
  CHECK(overlapsViewFrustum(clip, translation(10.5f, 0.0f, -10.0f), unitBox));
  CHECK(overlapsViewFrustum(clip, translation(-10.5f, 0.0f, -10.0f), unitBox));
  CHECK(overlapsViewFrustum(clip, translation(0.0f, 10.5f, -10.0f), unitBox));
  CHECK(overlapsViewFrustum(clip, translation(0.0f, -10.5f, -10.0f), unitBox));
  // Straddling near plane and far plane
  CHECK(overlapsViewFrustum(clip, translation(0.0f, 0.0f, -0.5f), unitBox));
  CHECK(overlapsViewFrustum(clip, translation(0.0f, 0.0f, -100.5f), unitBox));

  // Clearly outside all 6 planes (at z = -11, the back face of unitBox, frustum half-width is 11.0;
  // placing box center at +/-12.5 leaves its inner face at +/-11.5 > 11.0).
  CHECK_FALSE(overlapsViewFrustum(clip, translation(12.5f, 0.0f, -10.0f), unitBox));   // +X
  CHECK_FALSE(overlapsViewFrustum(clip, translation(-12.5f, 0.0f, -10.0f), unitBox));  // -X
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, 12.5f, -10.0f), unitBox));   // +Y
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, -12.5f, -10.0f), unitBox));  // -Y
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, 0.0f, 1.5f), unitBox));      // behind camera (+Z)
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, 0.0f, 0.5f), unitBox));      // in front of near (-0.5..1.5)
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, 0.0f, -102.0f), unitBox));   // beyond far
}

TEST_CASE("overlapsViewFrustum(): orthographic directional shadow volume tests all 6 planes",
          "[renderer][frustum_culling][shadow]") {
  const Mat4 clip = orthoVulkan(10.0f, 1.0f, 50.0f);
  const MeshLocalBounds unitBox{{-1.0f, -1.0f, -1.0f}, {1.0f, 1.0f, 1.0f}};

  CHECK(overlapsViewFrustum(clip, translation(0.0f, 0.0f, -25.0f), unitBox));
  CHECK(overlapsViewFrustum(clip, translation(10.5f, 0.0f, -25.0f), unitBox));
  CHECK_FALSE(overlapsViewFrustum(clip, translation(11.5f, 0.0f, -25.0f), unitBox));
  CHECK_FALSE(overlapsViewFrustum(clip, translation(-11.5f, 0.0f, -25.0f), unitBox));
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, 11.5f, -25.0f), unitBox));
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, -11.5f, -25.0f), unitBox));
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, 0.0f, 0.5f), unitBox));     // z < near
  CHECK_FALSE(overlapsViewFrustum(clip, translation(0.0f, 0.0f, -52.0f), unitBox));   // z > far
}

TEST_CASE("overlapsViewFrustum(): handles non-uniform scale, negative scale, and rotation",
          "[renderer][frustum_culling]") {
  const Mat4 clip = perspectiveVulkan(1.57079632679f, 1.0f, 1.0f, 100.0f);
  const MeshLocalBounds unitBox{{-1.0f, -1.0f, -1.0f}, {1.0f, 1.0f, 1.0f}};

  // At z = -10, frustum edge is at x = 10. Center at x = 13:
  // unit scale is outside; scale X by 4 stretches box to [9, 17] -> visible.
  Mat4 stretched = translation(13.0f, 0.0f, -10.0f);
  stretched[0] = 4.0f;
  CHECK(overlapsViewFrustum(clip, stretched, unitBox));

  // Negative scale (reflection) with same extent must also remain visible.
  Mat4 reflected = translation(13.0f, 0.0f, -10.0f);
  reflected[0] = -4.0f;
  CHECK(overlapsViewFrustum(clip, reflected, unitBox));

  // 45-degree rotation around Z extends a [-1, 1]^2 box along X to sqrt(2) (~1.414).
  // At z = -11 (box back face), frustum edge is x = 11.0. Center at x = 12.2:
  // unrotated reaches x = 11.2 (outside); rotated reaches ~10.786 (inside).
  CHECK_FALSE(overlapsViewFrustum(clip, translation(12.2f, 0.0f, -10.0f), unitBox));
  const float c = std::cos(0.78539816339f);
  const float s = std::sin(0.78539816339f);
  Mat4 rotated = {c, s, 0, 0, -s, c, 0, 0, 0, 0, 1, 0, 12.2f, 0.0f, -10.0f, 1.0f};
  CHECK(overlapsViewFrustum(clip, rotated, unitBox));
}

TEST_CASE("overlapsViewFrustum(): conservatively keeps missing bounds, inverted bounds, and non-finite inputs",
          "[renderer][frustum_culling]") {
  const Mat4 clip = perspectiveVulkan(1.57079632679f, 1.0f, 1.0f, 100.0f);
  const Mesh noBoundsMesh = fakeMeshWithBounds(std::nullopt);
  const DrawItem noBoundsItem{.mesh = &noBoundsMesh, .material = nullptr, .objectToWorld = translation(0, 0, 500)};
  CHECK(overlapsViewFrustum(clip, noBoundsItem));

  const DrawItem nullMeshItem{.mesh = nullptr, .material = nullptr, .objectToWorld = translation(0, 0, 500)};
  CHECK(overlapsViewFrustum(clip, nullMeshItem));

  const MeshLocalBounds inverted{{2.0f, 0.0f, 0.0f}, {-2.0f, 1.0f, 1.0f}};
  CHECK(overlapsViewFrustum(clip, translation(0, 0, 500), inverted));

  Mat4 nanMatrix = identity();
  nanMatrix[12] = std::numeric_limits<float>::quiet_NaN();
  const MeshLocalBounds unitBox{{-1.0f, -1.0f, -1.0f}, {1.0f, 1.0f, 1.0f}};
  CHECK(overlapsViewFrustum(clip, nanMatrix, unitBox));
  CHECK(overlapsViewFrustum(nanMatrix, translation(0, 0, 500), unitBox));
  CHECK(overlapsClipBox(nanMatrix, unitBox));
}

TEST_CASE("overlapsViewFrustum(): temporalFrustumClip() conservatively keeps jitter-grazing boxes",
          "[renderer][frustum_culling][taa]") {
  const Mat4 baseClip = perspectiveVulkan(1.57079632679f, 1.0f, 1.0f, 100.0f);
  const Mat4 paddedClip = temporalFrustumClip(baseClip, 100.0f, 100.0f);
  // Thin sliver just outside the unjittered +X edge at z = -10 (x = 10.005..10.015),
  // still inside the TAA jitter padding margin (10 * (100 + 0.22) / 100 = 10.022).
  const MeshLocalBounds sliver{{10.005f, -0.5f, -10.0f}, {10.015f, 0.5f, -10.0f}};
  CHECK_FALSE(overlapsViewFrustum(baseClip, identity(), sliver));
  CHECK(overlapsViewFrustum(paddedClip, identity(), sliver));
}
