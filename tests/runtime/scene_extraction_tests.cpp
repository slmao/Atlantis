#include <catch2/catch_approx.hpp>
#include <atlantis/renderer/temporal_reprojection.h>
#include "../../src/runtime/src/mesh_preview.h"

#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/scene_types.h>
#include <atlantis/runtime/light_host.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/runtime/planar_reflection.h>
#include <atlantis/runtime/scene_load.h>

#include <atlantis/assert.h>
#include <atlantis/world/light.h>

#include <array>
#include <algorithm>
#include <cmath>
#include <limits>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <utility>
#include <vector>

#include <catch2/catch_test_macros.hpp>

using atlantis::runtime::CameraMatrices;
using atlantis::runtime::CameraWorldPositionData;
using atlantis::runtime::checkInvertibleNormalTransform;
using atlantis::runtime::computeLambertianDiffuse;
using atlantis::runtime::computePbrDirectLighting;
using atlantis::runtime::computeShadowLightSpaceMatrices;
using atlantis::runtime::extractCameraMatrices;
using atlantis::runtime::extractCameraWorldPosition;
using atlantis::runtime::extractFrameLightingData;
using atlantis::runtime::FrameLightingData;
using atlantis::runtime::LightExtractionInput;
using atlantis::runtime::Mat4;
using atlantis::runtime::resolveMaterialAsset;
using atlantis::runtime::resolveMeshAsset;
using atlantis::runtime::SceneExtractionError;
using atlantis::runtime::Vec3;
using atlantis::world::Light;
using atlantis::world::LightKind;

namespace {
constexpr float kEpsilon = 1e-4f;

struct V3 {
  float x, y, z;
};

[[nodiscard]] float dot(const V3& a, const V3& b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
[[nodiscard]] V3 cross(const V3& a, const V3& b) {
  return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}
[[nodiscard]] float length(const V3& v) { return std::sqrt(dot(v, v)); }

// Columns 0/1/2 of a column-major view matrix, as 3-vectors (rows 0-2 only).
[[nodiscard]] V3 col(const Mat4& m, int c) {
  const std::size_t base = static_cast<std::size_t>(c) * 4;
  return {m[base], m[base + 1], m[base + 2]};
}

// A view basis is orthonormal and proper (determinant +1, non-reflected)
// when its three columns are mutually orthogonal, unit-length, and form
// a right-handed triple.
void requireOrthonormalProperBasis(const Mat4& view) {
  const V3 c0 = col(view, 0);
  const V3 c1 = col(view, 1);
  const V3 c2 = col(view, 2);

  REQUIRE(std::abs(length(c0) - 1.0f) < kEpsilon);
  REQUIRE(std::abs(length(c1) - 1.0f) < kEpsilon);
  REQUIRE(std::abs(length(c2) - 1.0f) < kEpsilon);
  REQUIRE(std::abs(dot(c0, c1)) < kEpsilon);
  REQUIRE(std::abs(dot(c0, c2)) < kEpsilon);
  REQUIRE(std::abs(dot(c1, c2)) < kEpsilon);

  const float determinant = dot(c0, cross(c1, c2));
  REQUIRE(std::abs(determinant - 1.0f) < kEpsilon);
}
}  // namespace

TEST_CASE("preview frames indexed planar geometry independently of scale and translation", "[runtime][preview]") {
  namespace as = atlantis::asset_system;
  using Position = std::array<float, 3>;
  constexpr auto stride = as::kMeshArtifactVertexStrideBytes;
  constexpr std::array<Position, 4> planar{{{-1, -1, 0}, {1, -1, 0}, {0, 1, 0}, {5, 10, 20}}};
  const auto makeVertices = [&](float scale, float offset) {
    std::vector<std::byte> vertices(planar.size() * stride, std::byte{0x2a});
    for (std::size_t i = 0; i < planar.size(); ++i) {
      Position p = planar[i];
      for (auto& component : p) component = component * scale + offset;
      std::memcpy(vertices.data() + i * stride + as::kMeshArtifactPositionOffsetBytes, p.data(), sizeof(p));
    }
    return vertices;
  };
  const as::StaticMeshAssetData origin(makeVertices(1, 0), std::vector<std::uint16_t>{0, 1, 2}, stride);
  const auto baseline = atlantis::runtime::detail::frameMeshPreview(origin);
  REQUIRE(baseline);
  float scale = 1.0f;
  float translation = 0.0f;
  SECTION("centered planar mesh") {}
  SECTION("small but representable triangle far from origin") { scale = 32.0f; translation = 1.0e8f; }
  SECTION("very small near origin") { scale = 1.0e-30f; }
  SECTION("very large near origin") { scale = 1.0e30f; }
  const auto input = makeVertices(scale, translation);
  const as::StaticMeshAssetData subject(input, std::vector<std::uint32_t>{0, 1, 2}, stride);
  const auto framed = atlantis::runtime::detail::frameMeshPreview(subject);
  REQUIRE(framed);
  CHECK(framed->camera.view == baseline->camera.view);
  CHECK(framed->camera.projection == baseline->camera.projection);

  const auto transform = [](const Mat4& matrix, const std::array<float, 4>& vector) {
    std::array<float, 4> output{};
    for (std::size_t row = 0; row < 4; ++row) {
      for (std::size_t col = 0; col < 4; ++col) output[row] += matrix[col * 4 + row] * vector[col];
    }
    return output;
  };
  for (std::size_t i = 0; i < 3; ++i) {
    Position pos, expected;
    const auto offset = i * stride + as::kMeshArtifactPositionOffsetBytes;
    std::memcpy(pos.data(), framed->vertexBytes.data() + offset, sizeof(pos));
    std::memcpy(expected.data(), baseline->vertexBytes.data() + offset, sizeof(pos));
    for (std::size_t axis = 0; axis < pos.size(); ++axis) CHECK(std::abs(pos[axis] - expected[axis]) < kEpsilon);
    const auto view = transform(framed->camera.view, {pos[0], pos[1], pos[2], 1.0f});
    const auto clip = transform(framed->camera.projection, view);
    CHECK(std::all_of(clip.begin(), clip.end(), [](float v) { return std::isfinite(v); }));
    REQUIRE(clip[3] > 0.0f);
    CHECK(std::abs(clip[0]) < clip[3]);
    CHECK(std::abs(clip[1]) < clip[3]);
    CHECK(clip[2] > 0.0f);
    CHECK(clip[2] < clip[3]);
    const auto color = i * stride + as::kMeshArtifactColorOffsetBytes;
    CHECK(std::memcmp(input.data() + color, framed->vertexBytes.data() + color, sizeof(Position)) == 0);
  }
  CHECK(std::memcmp(input.data() + 3 * stride, framed->vertexBytes.data() + 3 * stride, stride) == 0);
}

TEST_CASE("preview rejects nonfinite, non-triangular, and degenerate indexed geometry", "[runtime][preview]") {
  namespace as = atlantis::asset_system;
  using Position = std::array<float, 3>;
  constexpr auto stride = as::kMeshArtifactVertexStrideBytes;
  std::array<Position, 3> positions{{{0, 0, 0}, {1, 0, 0}, {0, 1, 0}}};
  std::vector<std::uint16_t> indices{0, 1, 2};
  SECTION("all positions coincide") { positions = {}; }
  SECTION("collinear") { positions[2] = {2, 0, 0}; }
  SECTION("nonfinite") { positions[2][1] = std::numeric_limits<float>::infinity(); }
  SECTION("truncated triangle") { indices.pop_back(); }
  SECTION("out of range index") { indices[2] = 3; }
  std::vector<std::byte> bytes(positions.size() * stride);
  for (std::size_t i = 0; i < positions.size(); ++i) {
    std::memcpy(bytes.data() + i * stride + as::kMeshArtifactPositionOffsetBytes, positions[i].data(), sizeof(Position));
  }
  const as::StaticMeshAssetData mesh(std::move(bytes), std::move(indices), stride);
  CHECK_FALSE(atlantis::runtime::detail::frameMeshPreview(mesh));
}

// V15 (camera-matrix extraction, well-formed case)
TEST_CASE("extractCameraMatrices(): a well-formed input produces an orthonormal view basis and a correct projection",
          "[runtime][scene_extraction]") {
  // Camera at (0,0,5), no rotation -- forward = -column2 = (0,0,-1).
  const Mat4 cameraWorld{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 5, 1};

  const auto result = extractCameraMatrices(cameraWorld, 1.0f, 0.1f, 100.0f, 1.5f);
  REQUIRE(result.isOk());
  requireOrthonormalProperBasis(result.value().view);

  const Mat4& projection = result.value().projection;
  REQUIRE(std::abs(projection[11] - (-1.0f)) < kEpsilon);  // Vulkan clip-space convention
}

// V15 (the V8 shear-producing configuration, reproduced exactly):
// eye/forward-only extraction stays robust even though this camera
// world matrix's own columns 0/1 are not orthogonal (a parent scaled
// (2,1,1) composed with a 45-degree Z rotation).
TEST_CASE("extractCameraMatrices(): stays robust against the V8 shear-producing world matrix",
          "[runtime][scene_extraction]") {
  constexpr float kSqrtHalf = 0.70710678f;
  const Mat4 shearedCameraWorld{2.0f * kSqrtHalf, kSqrtHalf, 0, 0,  // column 0 (sheared)
                                 -2.0f * kSqrtHalf, kSqrtHalf, 0, 0,  // column 1 (sheared)
                                 0, 0, 1, 0,                          // column 2 (forward source, untouched)
                                 0, 0, 0, 1};                         // column 3 (eye, untouched)

  const auto result = extractCameraMatrices(shearedCameraWorld, 1.0f, 0.1f, 100.0f, 1.0f);
  REQUIRE(result.isOk());
  requireOrthonormalProperBasis(result.value().view);
}

// Plan 0023 Milestone 7: extractCameraWorldPosition() -- confirms it
// reads exactly the same column-12/13/14 translation
// extractCameraMatrices() itself already derives internally as its own
// local `eye` (scene_extraction.cpp:107), independently re-asserted
// here since this file's own real render tests
// (pbr_render_gpu_tests.cpp) build their own camera buffer directly,
// never calling this function -- this is this function's own only
// real, dedicated test.
TEST_CASE("extractCameraWorldPosition(): reads the world matrix's own translation column (12/13/14), matching "
          "extractCameraMatrices()'s own identical eye derivation",
          "[runtime][scene_extraction][pbr]") {
  const Mat4 cameraWorld{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 2.5f, -1.5f, 7.0f, 1};
  const CameraWorldPositionData result = extractCameraWorldPosition(cameraWorld);
  REQUIRE(result.x == 2.5f);
  REQUIRE(result.y == -1.5f);
  REQUIRE(result.z == 7.0f);
}

// V15 (negatively-scaled ancestor): a mirrored (negative-determinant)
// source matrix still produces a proper, non-reflected view basis --
// lookAtMatrix() always builds its own basis via cross products,
// independent of what the source matrix's own other columns contained.
TEST_CASE("extractCameraMatrices(): a negatively-scaled ancestor still produces a proper view basis",
          "[runtime][scene_extraction]") {
  const Mat4 mirroredCameraWorld{-1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 5, 1};

  const auto result = extractCameraMatrices(mirroredCameraWorld, 1.0f, 0.1f, 100.0f, 1.0f);
  REQUIRE(result.isOk());
  requireOrthonormalProperBasis(result.value().view);
}

// V15 (degenerate case 1)
TEST_CASE("extractCameraMatrices(): a near-zero-length forward returns Err(DegenerateCameraForward)",
          "[runtime][scene_extraction]") {
  // column 2 is (near-)zero -- forward's own pre-normalization length is
  // below the epsilon.
  const Mat4 degenerateCameraWorld{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1e-9f, 0, 0, 0, 0, 1};

  const auto result = extractCameraMatrices(degenerateCameraWorld, 1.0f, 0.1f, 100.0f, 1.0f);
  REQUIRE(result.isErr());
  REQUIRE(result.error() == SceneExtractionError::DegenerateCameraForward);
}

// V15 (degenerate case 2)
TEST_CASE("extractCameraMatrices(): a forward parallel to world-up returns Err(DegenerateCameraBasis)",
          "[runtime][scene_extraction]") {
  // column 2 = (0,-1,0) -- forward = -column2 = (0,1,0), exactly the
  // canonical world-up axis.
  const Mat4 degenerateCameraWorld{1, 0, 0, 0, 0, 1, 0, 0, 0, -1, 0, 0, 0, 0, 0, 1};

  const auto result = extractCameraMatrices(degenerateCameraWorld, 1.0f, 0.1f, 100.0f, 1.0f);
  REQUIRE(result.isErr());
  REQUIRE(result.error() == SceneExtractionError::DegenerateCameraBasis);
}

// computeShadowLightSpaceMatrices() (Plan 0027, ADR-0072 D-1/P4/P11):
// the one production implementation Runtime's own runFrame() and the
// real-GPU shadow discriminator tests (shadow_gpu_tests.cpp) both call
// -- covered directly here so a regression is caught GPU-independently,
// not only via a real-GPU pixel mismatch.
//
// computeShadowLightSpaceMatrices()'s own view matrix stores its basis
// vectors as ROWS (right at indices 0/4/8, up at 1/5/9, -direction at
// 2/6/10 -- the standard lookAt-style world-to-view rotation, matching
// lookAtMatrix()'s own identical layout in this same file), NOT as the
// COLUMNS col()/requireOrthonormalProperBasis() above extract (that
// helper only checks generic orthonormality/properness, which holds
// regardless of the row/column distinction for a square orthogonal
// matrix -- it is not a semantic right/up/forward accessor). row3()
// below reads the actual semantic basis vectors.
namespace {
[[nodiscard]] V3 row3(const Mat4& m, int r) {
  return {m[static_cast<std::size_t>(r)], m[static_cast<std::size_t>(r) + 4], m[static_cast<std::size_t>(r) + 8]};
}

// normalize(-0.3,-1.0,-0.2) computed at full float precision -- P10's
// own hand-derived decimal values (-0.28224,-0.94046,-0.18816) are
// truncated to 5 places, close enough for P10's own pixel/luminance
// checks but not tight enough for this file's own kEpsilon = 1e-4
// orthonormality check.
[[nodiscard]] Vec3 p10CheckOneDirection() {
  constexpr float x = -0.3f, y = -1.0f, z = -0.2f;
  const float len = std::sqrt(x * x + y * y + z * z);
  return {x / len, y / len, z / len};
}
}  // namespace

TEST_CASE("computeShadowLightSpaceMatrices(): a normal, non-degenerate direction produces an orthonormal proper "
          "view basis whose forward row is -direction",
          "[runtime][scene_extraction][shadow]") {
  const Vec3 direction = p10CheckOneDirection();
  const CameraMatrices result = computeShadowLightSpaceMatrices(direction);
  requireOrthonormalProperBasis(result.view);

  const V3 forwardRow = row3(result.view, 2);
  REQUIRE(std::abs(forwardRow.x - (-direction.x)) < kEpsilon);
  REQUIRE(std::abs(forwardRow.y - (-direction.y)) < kEpsilon);
  REQUIRE(std::abs(forwardRow.z - (-direction.z)) < kEpsilon);
}

// P11: unlike extractCameraMatrices()'s own fail-fast DegenerateCameraBasis
// for a forward parallel to world-up, a directional light pointing
// straight down is an ordinary "sun overhead" case -- this must never
// fail, and must fall back to a second fixed up-vector (0,0,1) instead,
// still producing a valid orthonormal proper basis.
TEST_CASE("computeShadowLightSpaceMatrices(): a direction parallel to world-up falls back to a second up-vector "
          "instead of failing",
          "[runtime][scene_extraction][shadow]") {
  const Vec3 straightDown{0.0f, -1.0f, 0.0f};
  const CameraMatrices result = computeShadowLightSpaceMatrices(straightDown);
  requireOrthonormalProperBasis(result.view);

  const V3 forwardRow = row3(result.view, 2);
  REQUIRE(std::abs(forwardRow.x - 0.0f) < kEpsilon);
  REQUIRE(std::abs(forwardRow.y - 1.0f) < kEpsilon);
  REQUIRE(std::abs(forwardRow.z - 0.0f) < kEpsilon);
}

// P4's own fixed orthographic shadow volume (center (0,0,0), half-extent
// 8.0, near 0.1, far 30.0) -- independent of direction, so this checks
// the projection matrix's exact values against P4's own hand-derived
// formula, using an arbitrary non-degenerate direction.
TEST_CASE("computeShadowLightSpaceMatrices(): the projection matrix matches P4's fixed orthographic volume exactly",
          "[runtime][scene_extraction][shadow]") {
  const CameraMatrices result = computeShadowLightSpaceMatrices(p10CheckOneDirection());
  const Mat4& projection = result.projection;

  REQUIRE(std::abs(projection[0] - (1.0f / 8.0f)) < kEpsilon);
  REQUIRE(std::abs(projection[5] - (-1.0f / 8.0f)) < kEpsilon);
  REQUIRE(std::abs(projection[10] - (-1.0f / 29.9f)) < kEpsilon);
  REQUIRE(std::abs(projection[14] - (-0.1f / 29.9f)) < kEpsilon);
  REQUIRE(std::abs(projection[15] - 1.0f) < kEpsilon);
}

TEST_CASE("directional shadow depth offset translates the clip interval with fixed precision",
          "[runtime][scene_extraction][shadow]") {
  const auto direction = p10CheckOneDirection();
  const auto stock = computeShadowLightSpaceMatrices(direction);
  const auto shifted = computeShadowLightSpaceMatrices(direction, 1.5f);
  CHECK(stock.view == shifted.view);
  for (std::size_t i = 0; i < stock.projection.size(); ++i) {
    if (i != 14) CHECK(stock.projection[i] == shifted.projection[i]);
  }
  const float depthTranslation = shifted.projection[14] - stock.projection[14];
  CHECK(std::abs(depthTranslation - 1.5f / 29.9f) < kEpsilon);
  CHECK(-0.01f + depthTranslation > 0.0f);
  CHECK(0.99f + depthTranslation > 1.0f);
}

TEST_CASE("light extraction reads the selected directional offset with a zero default",
          "[runtime][scene_extraction][shadow]") {
  using atlantis::runtime::identityMatrix;
  const LightExtractionInput point{Light{.kind = LightKind::Point, .range = 1.0f}, identityMatrix()};
  const LightExtractionInput sun{Light{.shadowDepthOffset = 1.5f}, identityMatrix()};
  float offset = -1.0f;
  REQUIRE(extractFrameLightingData({point}, &offset).isOk());
  CHECK(offset == 0.0f);
  REQUIRE(extractFrameLightingData({point, sun}, &offset).isOk());
  CHECK(offset == 1.5f);
  const LightExtractionInput wide{Light{.shadowDepthOffset = 8.0f, .shadowWidth = 32.0f}, identityMatrix()};
  float width = -1.0f;
  REQUIRE(extractFrameLightingData({point, wide}, &offset, &width).isOk());
  CHECK(offset == 8.0f);
  CHECK(width == 32.0f);
  REQUIRE(extractFrameLightingData({point}, &offset, &width).isOk());
  CHECK(offset == 0.0f);
  CHECK(width == 16.0f);
}

TEST_CASE("directional filtering travels only with the selected light", "[runtime][scene_extraction][shadow]") {
  using atlantis::runtime::identityMatrix;
  const LightExtractionInput sun{Light{.shadowPcf = true}, identityMatrix()};
  const LightExtractionInput point{Light{.kind = LightKind::Point, .range = 1.0f}, identityMatrix()};
  const auto absent = extractFrameLightingData({point});
  const auto filtered = extractFrameLightingData({point, sun});
  const auto reset = extractFrameLightingData({LightExtractionInput{Light{}, identityMatrix()}});
  REQUIRE(absent.isOk());
  REQUIRE(filtered.isOk());
  REQUIRE(reset.isOk());
  CHECK(absent.value().directionalLights[0].shadowPcf == 0.0f);
  CHECK(filtered.value().directionalLights[0].shadowPcf == 1.0f);
  CHECK(reset.value().directionalLights[0].shadowPcf == 0.0f);
}

TEST_CASE("legacy directional projections keep the original float representation",
          "[runtime][scene_extraction][shadow]") {
  for (const float offset : {0.0f, 0.625f, 1.5f}) {
    const auto actual = computeShadowLightSpaceMatrices(p10CheckOneDirection(), offset, 16.0f);
    Mat4 previous{};
    previous[0] = 1.0f / 8.0f;
    previous[5] = -1.0f / 8.0f;
    previous[10] = -1.0f / (30.0f - 0.1f);
    previous[14] = (offset - 0.1f) / (30.0f - 0.1f);
    previous[15] = 1.0f;
    CHECK(std::memcmp(&actual.projection, &previous, sizeof(previous)) == 0);
  }
}

TEST_CASE("directional shadow width and sunward reach are independent", "[runtime][scene_extraction][shadow]") {
  const auto dir = p10CheckOneDirection();
  const auto original = computeShadowLightSpaceMatrices(dir);
  const auto wide = computeShadowLightSpaceMatrices(dir, 0.0f, 32.0f);
  const auto shifted = computeShadowLightSpaceMatrices(dir, 8.0f, 32.0f);
  CHECK(wide.view == original.view);
  CHECK(shifted.view == original.view);
  CHECK(wide.projection[0] == 0.0625f);
  CHECK(wide.projection[5] == -0.0625f);
  for (std::size_t i = 0; i < original.projection.size(); ++i) {
    if (i != 0 && i != 5) CHECK(wide.projection[i] == original.projection[i]);
    if (i != 14) CHECK(shifted.projection[i] == wide.projection[i]);
  }
  const float delta = shifted.projection[14] - wide.projection[14];
  CHECK(std::abs(delta - 8.0f / 29.9f) < kEpsilon);
  CHECK(-4.087f / 29.9f + delta > 0.0f);
  CHECK(1.0f - 7.0f / 29.9f + delta > 1.0f);
}

// P10's own hand-computed key output values for its own fixed check-1
// direction, re-checked directly against the production implementation:
// right_L ~ (0.5547, 0, -0.8320), camUp_L ~ (-0.7824, 0.3392, -0.5217).
TEST_CASE("computeShadowLightSpaceMatrices(): matches P10's own hand-computed right_L/camUp_L for its fixed check-1 "
          "direction",
          "[runtime][scene_extraction][shadow]") {
  const CameraMatrices result = computeShadowLightSpaceMatrices(p10CheckOneDirection());

  const V3 rightL = row3(result.view, 0);
  const V3 camUpL = row3(result.view, 1);

  constexpr float kP10Epsilon = 1e-3f;  // P10's own values are given to 4 decimal places
  REQUIRE(std::abs(rightL.x - 0.5547f) < kP10Epsilon);
  REQUIRE(std::abs(rightL.y - 0.0f) < kP10Epsilon);
  REQUIRE(std::abs(rightL.z - (-0.8320f)) < kP10Epsilon);
  REQUIRE(std::abs(camUpL.x - (-0.7824f)) < kP10Epsilon);
  REQUIRE(std::abs(camUpL.y - 0.3392f) < kP10Epsilon);
  REQUIRE(std::abs(camUpL.z - (-0.5217f)) < kP10Epsilon);
}

// resolveMeshAsset()
TEST_CASE("resolveMeshAsset(): a member AssetId returns Ok()", "[runtime][scene_extraction]") {
  const auto result = resolveMeshAsset(42, {42});
  REQUIRE(result.isOk());
}

TEST_CASE("resolveMeshAsset(): a member AssetId among several returns Ok()", "[runtime][scene_extraction]") {
  const auto result = resolveMeshAsset(2, {1, 2, 3});
  REQUIRE(result.isOk());
}

TEST_CASE("resolveMeshAsset(): a non-member AssetId returns Err(UnresolvedMeshAsset)",
          "[runtime][scene_extraction]") {
  const auto result = resolveMeshAsset(1, {2});
  REQUIRE(result.isErr());
  REQUIRE(result.error() == SceneExtractionError::UnresolvedMeshAsset);
}

TEST_CASE("resolveMeshAsset(): an empty known set returns Err(UnresolvedMeshAsset)", "[runtime][scene_extraction]") {
  const auto result = resolveMeshAsset(1, {});
  REQUIRE(result.isErr());
  REQUIRE(result.error() == SceneExtractionError::UnresolvedMeshAsset);
}

// resolveMaterialAsset() -- Plan 0018 Section P9, verbatim-shaped after
// resolveMeshAsset()'s own coverage.
TEST_CASE("resolveMaterialAsset(): a member AssetId returns Ok()", "[runtime][scene_extraction][material]") {
  const auto result = resolveMaterialAsset(42, {42});
  REQUIRE(result.isOk());
}

TEST_CASE("resolveMaterialAsset(): a member AssetId among several returns Ok()",
          "[runtime][scene_extraction][material]") {
  const auto result = resolveMaterialAsset(2, {1, 2, 3});
  REQUIRE(result.isOk());
}

TEST_CASE("resolveMaterialAsset(): a non-member AssetId returns Err(UnresolvedMaterialAsset)",
          "[runtime][scene_extraction][material]") {
  const auto result = resolveMaterialAsset(1, {2});
  REQUIRE(result.isErr());
  REQUIRE(result.error() == SceneExtractionError::UnresolvedMaterialAsset);
}

TEST_CASE("resolveMaterialAsset(): an empty known set returns Err(UnresolvedMaterialAsset)",
          "[runtime][scene_extraction][material]") {
  const auto result = resolveMaterialAsset(1, {});
  REQUIRE(result.isErr());
  REQUIRE(result.error() == SceneExtractionError::UnresolvedMaterialAsset);
}

// ---------------------------------------------------------------------
// extractFrameLightingData() -- Plan 0019 Section P8, Milestone 7.
// ---------------------------------------------------------------------

TEST_CASE("extractFrameLightingData(): a single Directional light is extracted via the identical "
          "-column2/normalize formula extractCameraMatrices() uses",
          "[runtime][scene_extraction][light]") {
  // Identity world matrix -- column 2 = (0,0,1), so direction = -column2 =
  // (0,0,-1), matching extractCameraMatrices()'s own well-formed-case test
  // above verbatim in shape.
  const Mat4 identity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  Light light;
  light.kind = LightKind::Directional;
  light.color = {0.2f, 0.4f, 0.6f};
  light.intensity = 2.0f;

  const auto result = extractFrameLightingData({LightExtractionInput{light, identity}});
  REQUIRE(result.isOk());
  const FrameLightingData& data = result.value();
  REQUIRE(data.directionalLightCount == 1);
  REQUIRE(data.pointLightCount == 0);
  REQUIRE(std::abs(data.directionalLights[0].direction[0] - 0.0f) < kEpsilon);
  REQUIRE(std::abs(data.directionalLights[0].direction[1] - 0.0f) < kEpsilon);
  REQUIRE(std::abs(data.directionalLights[0].direction[2] - (-1.0f)) < kEpsilon);
  REQUIRE(std::abs(data.directionalLights[0].color[0] - 0.2f) < kEpsilon);
  REQUIRE(std::abs(data.directionalLights[0].color[1] - 0.4f) < kEpsilon);
  REQUIRE(std::abs(data.directionalLights[0].color[2] - 0.6f) < kEpsilon);
  REQUIRE(std::abs(data.directionalLights[0].intensity - 2.0f) < kEpsilon);
}

TEST_CASE("extractFrameLightingData(): a single Point light's position is column 3 (translation), verbatim",
          "[runtime][scene_extraction][light]") {
  const Mat4 translated{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 3, 4, 5, 1};
  Light light;
  light.kind = LightKind::Point;
  light.color = {1.0f, 0.0f, 0.0f};
  light.intensity = 3.0f;
  light.range = 10.0f;

  const auto result = extractFrameLightingData({LightExtractionInput{light, translated}});
  REQUIRE(result.isOk());
  const FrameLightingData& data = result.value();
  REQUIRE(data.directionalLightCount == 0);
  REQUIRE(data.pointLightCount == 1);
  REQUIRE(std::abs(data.pointLights[0].position[0] - 3.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[0].position[1] - 4.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[0].position[2] - 5.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[0].range - 10.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[0].color[0] - 1.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[0].intensity - 3.0f) < kEpsilon);
}

TEST_CASE("extractFrameLightingData(): one Directional plus multiple Point lights preserves the "
          "caller-supplied order, never reordering",
          "[runtime][scene_extraction][light]") {
  const Mat4 identity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  Mat4 pointA = identity;
  pointA[12] = 1.0f;
  Mat4 pointB = identity;
  pointB[12] = 2.0f;
  Mat4 pointC = identity;
  pointC[12] = 3.0f;

  Light directional;
  directional.kind = LightKind::Directional;
  Light lightA;
  lightA.kind = LightKind::Point;
  lightA.intensity = 1.0f;
  Light lightB;
  lightB.kind = LightKind::Point;
  lightB.intensity = 2.0f;
  Light lightC;
  lightC.kind = LightKind::Point;
  lightC.intensity = 3.0f;

  const std::vector<LightExtractionInput> inputs{
      {lightA, pointA}, {directional, identity}, {lightB, pointB}, {lightC, pointC}};

  const auto result = extractFrameLightingData(inputs);
  REQUIRE(result.isOk());
  const FrameLightingData& data = result.value();
  REQUIRE(data.directionalLightCount == 1);
  REQUIRE(data.pointLightCount == 3);
  // Point lights appear in the order they were supplied (A, B, C), not
  // reordered relative to the interleaved Directional entry.
  REQUIRE(std::abs(data.pointLights[0].position[0] - 1.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[0].intensity - 1.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[1].position[0] - 2.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[1].intensity - 2.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[2].position[0] - 3.0f) < kEpsilon);
  REQUIRE(std::abs(data.pointLights[2].intensity - 3.0f) < kEpsilon);
}

TEST_CASE("extractFrameLightingData(): a near-zero-length Directional direction returns "
          "Err(DegenerateLightDirection)",
          "[runtime][scene_extraction][light]") {
  // Mirrors extractCameraMatrices()'s own "near-zero-length forward"
  // degenerate test verbatim -- same matrix shape, same epsilon boundary.
  const Mat4 degenerate{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1e-9f, 0, 0, 0, 0, 1};
  Light light;
  light.kind = LightKind::Directional;

  const auto result = extractFrameLightingData({LightExtractionInput{light, degenerate}});
  REQUIRE(result.isErr());
  REQUIRE(result.error() == SceneExtractionError::DegenerateLightDirection);
}

TEST_CASE("extractFrameLightingData(): an empty lights vector returns a zero-count, value-initialized result",
          "[runtime][scene_extraction][light]") {
  const auto result = extractFrameLightingData({});
  REQUIRE(result.isOk());
  REQUIRE(result.value().directionalLightCount == 0);
  REQUIRE(result.value().pointLightCount == 0);
}

// Plan 0019 Section P8: TooManyLights' own third, non-Result path -- a
// lights vector violating either cap is a programmer error, fails fast
// via ATLANTIS_CHECK_MSG (never a Result::Err, silent truncation, or
// out-of-bounds write). Verified via the same replaceable
// atlantis::assertions::setFailureHandler() mechanism assert_tests.cpp
// already establishes as this codebase's own precedent for observing an
// ATLANTIS_CHECK_MSG failure without actually aborting the test process.
TEST_CASE("extractFrameLightingData(): a second Directional light fails fast via ATLANTIS_CHECK_MSG, never "
          "writing past directionalLights[0]",
          "[runtime][scene_extraction][light]") {
  int failureCount = 0;
  auto previous = atlantis::assertions::setFailureHandler([&failureCount](const atlantis::AssertFailureInfo&) {
    ++failureCount;
  });

  const Mat4 identity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  Light first;
  first.kind = LightKind::Directional;
  first.intensity = 1.0f;
  first.shadowWidth = 23.0f;
  first.shadowDepthOffset = 2.5f;
  Light second;
  second.kind = LightKind::Directional;
  second.intensity = 99.0f;

  float offset = 0.0f;
  float width = 0.0f;
  const auto result = extractFrameLightingData(
      {LightExtractionInput{first, identity}, LightExtractionInput{second, identity}}, &offset, &width);

  atlantis::assertions::setFailureHandler(std::move(previous));

  REQUIRE(failureCount == 1);
  REQUIRE(result.isOk());
  // The first, valid Directional light's own values are unmodified by
  // the rejected second entry.
  CHECK(width == 23.0f);
  CHECK(offset == 2.5f);
  REQUIRE(result.value().directionalLightCount == 1);
  REQUIRE(std::abs(result.value().directionalLights[0].intensity - 1.0f) < kEpsilon);
}

TEST_CASE("extractFrameLightingData(): a 65th Point light fails fast via ATLANTIS_CHECK_MSG, never writing "
          "past pointLights[kMaxPointLights - 1]",
          "[runtime][scene_extraction][light]") {
  // Plan 0040 M1: widened 4 -> 64; the abort boundary moved with the
  // capacity constant, and this test moved with it.
  int failureCount = 0;
  auto previous = atlantis::assertions::setFailureHandler([&failureCount](const atlantis::AssertFailureInfo&) {
    ++failureCount;
  });

  const Mat4 identity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<LightExtractionInput> inputs;
  for (std::uint32_t i = 0; i < atlantis::runtime::kMaxPointLights + 1; ++i) {
    Light point;
    point.kind = LightKind::Point;
    point.intensity = static_cast<float>(i) + 1.0f;
    inputs.push_back({point, identity});
  }

  const auto result = extractFrameLightingData(inputs);

  atlantis::assertions::setFailureHandler(std::move(previous));

  REQUIRE(failureCount == 1);
  REQUIRE(result.isOk());
  REQUIRE(result.value().pointLightCount == atlantis::runtime::kMaxPointLights);
  REQUIRE(std::abs(result.value().pointLights[atlantis::runtime::kMaxPointLights - 1].intensity -
                   static_cast<float>(atlantis::runtime::kMaxPointLights)) < kEpsilon);
}

// ---------------------------------------------------------------------
// Plan 0022 Section M1/V3: extractFrameLightingData() is called once per
// successful frame now, not once per process lifetime -- these two
// TEST_CASEs lock the two properties that makes safe: every call is a
// fresh, fully value-initialized result (so a shrinking light count
// between calls leaves no stale trailing-slot bytes), and the function
// itself is stateless/pure (it owns no "already captured" concept --
// final-value-across-mutations semantics is entirely a property of
// which LightExtractionInputs the caller passes in, decided by World's
// own already-live lightEntities()/getLight()/getWorldMatrix(), not by
// anything tracked here).
// ---------------------------------------------------------------------

TEST_CASE("extractFrameLightingData(): a second call with fewer Point lights than the first zeros the "
          "now-unused trailing slot, including its own padding",
          "[runtime][scene_extraction][light]") {
  const Mat4 identity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  Light firstPoint;
  firstPoint.kind = LightKind::Point;
  firstPoint.intensity = 1.0f;
  Light secondPoint;
  secondPoint.kind = LightKind::Point;
  secondPoint.intensity = 2.0f;

  const auto firstCallResult =
      extractFrameLightingData({LightExtractionInput{firstPoint, identity}, LightExtractionInput{secondPoint, identity}});
  REQUIRE(firstCallResult.isOk());
  REQUIRE(firstCallResult.value().pointLightCount == 2);

  // Second, independent call -- fewer lights, not a mutation of the
  // first call's own result (extractFrameLightingData() takes its own
  // argument by const&, returns by value; there is no shared state
  // between these two calls to mutate).
  const auto secondCallResult = extractFrameLightingData({LightExtractionInput{firstPoint, identity}});
  REQUIRE(secondCallResult.isOk());
  REQUIRE(secondCallResult.value().pointLightCount == 1);
  REQUIRE(std::abs(secondCallResult.value().pointLights[0].intensity - 1.0f) < kEpsilon);

  // The now-unused second slot -- never touched by this call, since only
  // one light was passed -- is nonetheless all-zero: FrameLightingData's
  // own default member initializers (`= {}`) zero every field of a
  // fresh, freshly-value-initialized result, exactly as they would on
  // the very first extraction the process ever performs.
  const FrameLightingData::PointLightGpu& unusedSlot = secondCallResult.value().pointLights[1];
  CHECK(unusedSlot.position[0] == 0.0f);
  CHECK(unusedSlot.position[1] == 0.0f);
  CHECK(unusedSlot.position[2] == 0.0f);
  CHECK(unusedSlot.range == 0.0f);
  CHECK(unusedSlot.color[0] == 0.0f);
  CHECK(unusedSlot.color[1] == 0.0f);
  CHECK(unusedSlot.color[2] == 0.0f);
  CHECK(unusedSlot.intensity == 0.0f);

  // The struct's own explicit padding is likewise zero -- not merely
  // "probably", since it is default-member-initialized identically to
  // every other field.
  CHECK(secondCallResult.value().localShadowPointSlot == 0);
  CHECK(secondCallResult.value().directionalShadowCascadeCount == 0);
}

TEST_CASE("extractFrameLightingData(): calling it twice with byte-identical input produces byte-identical "
          "output -- it is a stateless, pure function; final-value-across-mutations semantics belongs to the "
          "caller, not to this function",
          "[runtime][scene_extraction][light]") {
  const Mat4 identity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  Light point;
  point.kind = LightKind::Point;
  point.color = {0.25f, 0.5f, 0.75f};
  point.intensity = 3.0f;
  const std::vector<LightExtractionInput> inputs{LightExtractionInput{point, identity}};

  const auto firstResult = extractFrameLightingData(inputs);
  const auto secondResult = extractFrameLightingData(inputs);
  REQUIRE(firstResult.isOk());
  REQUIRE(secondResult.isOk());

  FrameLightingData firstBytes = firstResult.value();
  FrameLightingData secondBytes = secondResult.value();
  CHECK(std::memcmp(&firstBytes, &secondBytes, sizeof(FrameLightingData)) == 0);
}

// ---------------------------------------------------------------------
// checkInvertibleNormalTransform() -- ADR-0134 D2 (Spec 0067 R2, Plan 0067
// M2). Spec 0019 M7/V12's seven hand-constructed cases, each against the
// new predicate: (1)-(4) and (7) keep their outcome, (5) non-uniform scale
// and (6) shear flip from rejected to accepted; then the cases D2 adds.
// ---------------------------------------------------------------------

namespace {
[[nodiscard]] bool invertibleAccepted(const Mat4& m) { return checkInvertibleNormalTransform(m).isOk(); }
[[nodiscard]] bool rejectedAsDegenerate(const Mat4& m) {
  const auto result = checkInvertibleNormalTransform(m);
  return result.isErr() && result.error() == SceneExtractionError::DegenerateWorldTransform;
}
}  // namespace

TEST_CASE("checkInvertibleNormalTransform(): V12 (1)-(4) -- identity, rotation and uniform scale of either sign "
          "stay accepted",
          "[runtime][scene_extraction][normal_transform]") {
  CHECK(invertibleAccepted({1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
  CHECK(invertibleAccepted({0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
  CHECK(invertibleAccepted({2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 1}));
  CHECK(invertibleAccepted({-1, 0, 0, 0, 0, -1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1}));
}

TEST_CASE("checkInvertibleNormalTransform(): V12 (5) non-uniform scale flips to accepted",
          "[runtime][scene_extraction][normal_transform]") {
  CHECK(invertibleAccepted({2, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
  // Bistro's measured case: (s, s, 1), s = 1.0244.
  CHECK(invertibleAccepted({1.0244f, 0, 0, 0, 0, 1.0244f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
  // A strong anisotropy is still invertible.
  CHECK(invertibleAccepted({1000.0f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0.001f, 0, 0, 0, 0, 1}));
}

TEST_CASE("checkInvertibleNormalTransform(): V12 (6) shear flips to accepted",
          "[runtime][scene_extraction][normal_transform]") {
  CHECK(invertibleAccepted({1, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
  // A non-uniform scale with a reflection (negative determinant) too.
  CHECK(invertibleAccepted({-2, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
}

TEST_CASE("checkInvertibleNormalTransform(): V12 (7) a near-zero column stays rejected, now as DegenerateWorldTransform",
          "[runtime][scene_extraction][normal_transform]") {
  CHECK(rejectedAsDegenerate({1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1e-9f, 0, 0, 0, 0, 1}));
  CHECK(rejectedAsDegenerate({0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
}

TEST_CASE("checkInvertibleNormalTransform(): coplanar columns are rejected at the 1e-4 volume ratio (D2)",
          "[runtime][scene_extraction][normal_transform]") {
  // column2 = column0 + column1: exactly coplanar, every column of unit-scale length.
  CHECK(rejectedAsDegenerate({1, 0, 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 0, 0, 0, 1}));
  // column2 tilted 1e-5 out of the column0-column1 plane: ratio ~7e-6 < 1e-4, rejected.
  CHECK(rejectedAsDegenerate({1, 0, 0, 0, 0, 1, 0, 0, 1, 1, 1.4142e-5f, 0, 0, 0, 0, 1}));
  // Tilted 1e-3 out of the plane: ratio ~7e-4 > 1e-4, accepted.
  CHECK(invertibleAccepted({1, 0, 0, 0, 0, 1, 0, 0, 1, 1, 1.4142e-3f, 0, 0, 0, 0, 1}));
  // A 45-degree shear keeps a ratio of 0.71 and is accepted.
  CHECK(invertibleAccepted({1, 0, 0, 0, 0.70710678f, 0.70710678f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
}

TEST_CASE("checkInvertibleNormalTransform(): a non-finite matrix is rejected",
          "[runtime][scene_extraction][normal_transform]") {
  const float nan = std::numeric_limits<float>::quiet_NaN();
  const float infinity = std::numeric_limits<float>::infinity();
  CHECK(rejectedAsDegenerate({nan, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
  CHECK_FALSE(invertibleAccepted({infinity, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}));
}

// ---------------------------------------------------------------------
// computeLambertianDiffuse() -- Plan 0019 Section P14. Every value below
// is hand-derived from D6's own written formula, never produced by
// calling extractFrameLightingData()/computeLambertianDiffuse() itself
// and asserting the output equals itself.
// ---------------------------------------------------------------------

TEST_CASE("computeLambertianDiffuse(): a single Directional light facing the surface contributes "
          "color * intensity * ndotl",
          "[runtime][scene_extraction][light]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  lighting.directionalLights[0].direction[0] = 0.0f;
  lighting.directionalLights[0].direction[1] = 0.0f;
  lighting.directionalLights[0].direction[2] = -1.0f;  // light travels toward -z
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 0.0f;
  lighting.directionalLights[0].color[2] = 0.0f;
  lighting.directionalLights[0].intensity = 2.0f;

  // L = -direction = (0,0,1); N = (0,0,1) -- directly facing the light.
  // ndotl = dot(N, L) = 1. Expected: (1,0,0) * 2 * 1 = (2,0,0).
  const Vec3 result = computeLambertianDiffuse(Vec3{0, 0, 0}, Vec3{0, 0, 1}, lighting);
  REQUIRE(std::abs(result.x - 2.0f) < kEpsilon);
  REQUIRE(std::abs(result.y - 0.0f) < kEpsilon);
  REQUIRE(std::abs(result.z - 0.0f) < kEpsilon);
}

TEST_CASE("computeLambertianDiffuse(): a Directional light facing away from the surface is clamped to zero, "
          "not a negative contribution",
          "[runtime][scene_extraction][light]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  lighting.directionalLights[0].direction[2] = -1.0f;
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].intensity = 2.0f;

  // N = (0,0,-1) -- facing away from L = (0,0,1). ndotl = max(-1, 0) = 0.
  const Vec3 result = computeLambertianDiffuse(Vec3{0, 0, 0}, Vec3{0, 0, -1}, lighting);
  REQUIRE(std::abs(result.x - 0.0f) < kEpsilon);
  REQUIRE(std::abs(result.y - 0.0f) < kEpsilon);
  REQUIRE(std::abs(result.z - 0.0f) < kEpsilon);
}

TEST_CASE("computeLambertianDiffuse(): a single Point light contributes color * intensity * ndotl * "
          "linear-range-attenuation",
          "[runtime][scene_extraction][light]") {
  FrameLightingData lighting;
  lighting.pointLightCount = 1;
  lighting.pointLights[0].position[0] = 0.0f;
  lighting.pointLights[0].position[1] = 0.0f;
  lighting.pointLights[0].position[2] = 5.0f;
  lighting.pointLights[0].range = 10.0f;
  lighting.pointLights[0].color[1] = 1.0f;  // green
  lighting.pointLights[0].intensity = 3.0f;

  // worldPosition = (0,0,0), N = (0,0,1). toLight = (0,0,5), dist = 5,
  // L = (0,0,1), ndotl = 1. atten = clamp(1 - 5/10, 0, 1) = 0.5.
  // Expected: (0,1,0) * 3 * 1 * 0.5 = (0, 1.5, 0).
  const Vec3 result = computeLambertianDiffuse(Vec3{0, 0, 0}, Vec3{0, 0, 1}, lighting);
  REQUIRE(std::abs(result.x - 0.0f) < kEpsilon);
  REQUIRE(std::abs(result.y - 1.5f) < kEpsilon);
  REQUIRE(std::abs(result.z - 0.0f) < kEpsilon);
}

TEST_CASE("computeLambertianDiffuse(): a Point light beyond its own range attenuates to exactly zero",
          "[runtime][scene_extraction][light]") {
  FrameLightingData lighting;
  lighting.pointLightCount = 1;
  lighting.pointLights[0].position[2] = 15.0f;
  lighting.pointLights[0].range = 10.0f;  // dist (15) > range (10)
  lighting.pointLights[0].color[0] = 1.0f;
  lighting.pointLights[0].intensity = 1.0f;

  const Vec3 result = computeLambertianDiffuse(Vec3{0, 0, 0}, Vec3{0, 0, 1}, lighting);
  REQUIRE(std::abs(result.x - 0.0f) < kEpsilon);
}

TEST_CASE("computeLambertianDiffuse(): a Point light at (near-)zero distance is clamped by "
          "kPointLightDistanceEpsilon, never dividing by zero",
          "[runtime][scene_extraction][light]") {
  FrameLightingData lighting;
  lighting.pointLightCount = 1;
  // Actual distance (1e-6) is below kPointLightDistanceEpsilon (1e-4) --
  // dist clamps to 1e-4, so L = toLight / 1e-4 = (0.01, 0, 0).
  lighting.pointLights[0].position[0] = 1e-6f;
  lighting.pointLights[0].range = 1.0f;
  lighting.pointLights[0].color[0] = 1.0f;
  lighting.pointLights[0].color[1] = 1.0f;
  lighting.pointLights[0].color[2] = 1.0f;
  lighting.pointLights[0].intensity = 1.0f;

  const Vec3 result = computeLambertianDiffuse(Vec3{0, 0, 0}, Vec3{1, 0, 0}, lighting);
  // No NaN/Inf produced -- every component is finite.
  REQUIRE(std::isfinite(result.x));
  REQUIRE(std::isfinite(result.y));
  REQUIRE(std::isfinite(result.z));
  // ndotl = dot((1,0,0), (0.01,0,0)) = 0.01; atten = clamp(1 - 1e-4/1, 0, 1)
  // ~= 0.9999. Expected ~= 1 * 1 * 0.01 * 0.9999 ~= 0.009999.
  REQUIRE(std::abs(result.x - 0.009999f) < 1e-3f);
}

TEST_CASE("computeLambertianDiffuse(): zero lights of either kind returns exactly the zero vector, no ambient term",
          "[runtime][scene_extraction][light]") {
  const FrameLightingData lighting{};
  const Vec3 result = computeLambertianDiffuse(Vec3{0, 0, 0}, Vec3{0, 0, 1}, lighting);
  REQUIRE(result.x == 0.0f);
  REQUIRE(result.y == 0.0f);
  REQUIRE(result.z == 0.0f);
}

// ---------------------------------------------------------------------
// computePbrDirectLighting() -- Plan 0023 Milestone 7 (ADR-0067 D-1/D-2).
// Every expected value below is independently derived from D-1's own
// written formula -- computed with a separate, standalone reference
// implementation (never this codebase's own C++ or Slang source, never
// produced by calling computePbrDirectLighting() itself and asserting
// the output equals itself). N=V=L=(0,0,1) is used for several cases
// specifically because it collapses NdotH/NdotV/NdotL/VdotH all to 1,
// making the resulting arithmetic checkable by hand as well
// (D = alpha^2/(pi*alpha^4) = 1/(pi*alpha^2); G = 1 exactly, regardless
// of k, since NdotV=NdotL=1 makes each G1 term's own denominator equal
// its own numerator; F = F0, since VdotH=1 makes (1-VdotH)^5 = 0).
// ---------------------------------------------------------------------

TEST_CASE("computePbrDirectLighting(): dielectric, mid roughness, N=V=L aligned -- matches the independently "
          "computed closed-form value",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  lighting.directionalLights[0].direction[2] = -1.0f;  // L = -direction = (0,0,1)
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 1.0f;
  lighting.directionalLights[0].color[2] = 1.0f;
  lighting.directionalLights[0].intensity = 1.0f;

  // worldPosition=(0,0,0), worldNormal=(0,0,1), cameraWorldPosition=(0,0,5)
  // -> V=(0,0,1) -- N=V=L all aligned. metallic=0, roughness=0.5,
  // baseColor=(1,1,1). Independently computed: 0.35650707 (all channels).
  const Vec3 result = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, 1}, Vec3{0, 0, 5}, Vec3{1, 1, 1}, 0.0f, 0.5f,
                                                lighting);
  REQUIRE(std::abs(result.x - 0.3565071f) < 1e-3f);
  REQUIRE(std::abs(result.y - 0.3565071f) < 1e-3f);
  REQUIRE(std::abs(result.z - 0.3565071f) < 1e-3f);
}

TEST_CASE("computePbrDirectLighting(): metallic, mid roughness, non-uniform baseColor tints the specular (F0), "
          "N=V=L aligned",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  lighting.directionalLights[0].direction[2] = -1.0f;
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 1.0f;
  lighting.directionalLights[0].color[2] = 1.0f;
  lighting.directionalLights[0].intensity = 1.0f;

  // metallic=1.0 (diffuseColor -> 0, F0 -> baseColor exactly), roughness=0.5,
  // baseColor=(0.8,0.5,0.2). Independently computed:
  // (1.0185916, 0.6366198, 0.2546479).
  const Vec3 result = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, 1}, Vec3{0, 0, 5}, Vec3{0.8f, 0.5f, 0.2f},
                                                1.0f, 0.5f, lighting);
  REQUIRE(std::abs(result.x - 1.0185916f) < 2e-3f);
  REQUIRE(std::abs(result.y - 0.6366198f) < 2e-3f);
  REQUIRE(std::abs(result.z - 0.2546479f) < 2e-3f);
}

TEST_CASE("computePbrDirectLighting(): roughness=0 is floored by kMinAlpha, never dividing by zero -- large but "
          "finite, matching the independently computed closed-form value",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  lighting.directionalLights[0].direction[2] = -1.0f;
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 1.0f;
  lighting.directionalLights[0].color[2] = 1.0f;
  lighting.directionalLights[0].intensity = 1.0f;

  // roughness=0.0 -> alpha = max(0, kMinAlpha) = kMinAlpha = 1e-3, a
  // legitimate, authorable mirror-like surface (never rejected at cook
  // time, ADR-0067 D-2) -- a real, disclosed large specular value at
  // this exact N=V=L=H alignment (ADR-0067 D-6's own "can hard-clip"
  // disclosure), never NaN/Inf. An independent float64 reference
  // computation of this same formula gives ~3183.4, but D's own
  // NdotH*NdotH*(alpha*alpha-1.0)+1.0 term is a real catastrophic
  // cancellation at this alpha (subtracting two float32 values within
  // 1e-6 of each other) -- float32's own ~7-decimal-digit precision
  // loses most of alpha*alpha's own significance there, so this
  // function's own real float32 result diverges substantially from the
  // float64 reference (a genuine, expected float32-vs-float64 artifact
  // of the formula's own literal transcription, matching what real GPU
  // hardware would also compute in float32 -- not a defect to "fix" by
  // reformulating D, which would break literal parity with the shader).
  // Only the qualitative "large, finite, positive" property is checked
  // here.
  const Vec3 result =
      computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, 1}, Vec3{0, 0, 5}, Vec3{1, 1, 1}, 0.0f, 0.0f, lighting);
  REQUIRE(std::isfinite(result.x));
  REQUIRE(std::isfinite(result.y));
  REQUIRE(std::isfinite(result.z));
  REQUIRE(result.x > 10.0f);
}

TEST_CASE("computePbrDirectLighting(): a grazing-angle N.L still produces a small, positive, finite contribution",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  // direction chosen so L = -direction has a ~1 degree elevation above
  // the surface (N.L ~= sin(1 deg) ~= 0.01745, matching an 89-degree
  // grazing incidence).
  lighting.directionalLights[0].direction[0] = -0.99985f;
  lighting.directionalLights[0].direction[2] = -0.01745f;
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 1.0f;
  lighting.directionalLights[0].color[2] = 1.0f;
  lighting.directionalLights[0].intensity = 1.0f;

  // N=(0,0,1), V=(0,0,1) (camera above), metallic=0, roughness=0.5,
  // baseColor=(1,1,1). Independently computed: 0.0053679.
  const Vec3 result = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, 1}, Vec3{0, 0, 5}, Vec3{1, 1, 1}, 0.0f, 0.5f,
                                                lighting);
  REQUIRE(result.x > 0.0f);
  REQUIRE(std::isfinite(result.x));
  REQUIRE(std::abs(result.x - 0.0053679f) < 1e-3f);
}

TEST_CASE("computePbrDirectLighting(): the Schlick Fresnel term makes a large, real difference at a wide "
          "view/light split -- a disabled Fresnel blend (F forced to F0) would diverge far outside tolerance",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  // V and L both 60 degrees from N, on opposite sides -- H lands
  // exactly on N (NdotH=1), but VdotH=0.5 (not 1), so the Schlick term
  // (1-VdotH)^5 = 0.03125 contributes materially to F, unlike the
  // N=V=L-aligned cases above (VdotH=1 there, Schlick term = 0
  // regardless of Fresnel).
  lighting.directionalLights[0].direction[0] = 0.8660254f;  // L = -direction = (-0.8660254, 0, 0.5)
  lighting.directionalLights[0].direction[2] = -0.5f;
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 1.0f;
  lighting.directionalLights[0].color[2] = 1.0f;
  lighting.directionalLights[0].intensity = 1.0f;

  // worldPosition=(0,0,0), worldNormal=(0,0,1), cameraWorldPosition
  // along V=(0.8660254,0,0.5) scaled by 5. metallic=0, roughness=0.3,
  // baseColor=(1,1,1). Independently computed: 1.0855018.
  const Vec3 result = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, 1}, Vec3{4.330127f, 0, 2.5f},
                                                Vec3{1, 1, 1}, 0.0f, 0.3f, lighting);
  REQUIRE(std::abs(result.x - 1.0855018f) < 5e-3f);
}

TEST_CASE("computePbrDirectLighting(): N.L <= 0 (facing away) contributes exactly zero, never a negative value",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  lighting.directionalLights[0].direction[2] = -1.0f;  // L = (0,0,1)
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].intensity = 1.0f;

  // worldNormal = (0,0,-1) -- facing directly away from L.
  const Vec3 result = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, -1}, Vec3{0, 0, -5}, Vec3{1, 1, 1}, 0.0f,
                                                0.5f, lighting);
  REQUIRE(result.x == 0.0f);
  REQUIRE(result.y == 0.0f);
  REQUIRE(result.z == 0.0f);
}

TEST_CASE("computePbrDirectLighting(): a Point light beyond its own range attenuates to exactly zero",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.pointLightCount = 1;
  lighting.pointLights[0].position[2] = 15.0f;
  lighting.pointLights[0].range = 10.0f;  // dist (15) > range (10)
  lighting.pointLights[0].color[0] = 1.0f;
  lighting.pointLights[0].intensity = 1.0f;

  const Vec3 result = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, 1}, Vec3{0, 0, 5}, Vec3{1, 1, 1}, 0.0f, 0.5f,
                                                lighting);
  REQUIRE(result.x == 0.0f);
  REQUIRE(result.y == 0.0f);
  REQUIRE(result.z == 0.0f);
}

TEST_CASE("computePbrDirectLighting(): a Point light at (near-)zero distance is clamped by "
          "kPointLightDistanceEpsilon, never dividing by zero",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.pointLightCount = 1;
  lighting.pointLights[0].position[0] = 1e-6f;
  lighting.pointLights[0].range = 1.0f;
  lighting.pointLights[0].color[0] = 1.0f;
  lighting.pointLights[0].color[1] = 1.0f;
  lighting.pointLights[0].color[2] = 1.0f;
  lighting.pointLights[0].intensity = 1.0f;

  const Vec3 result = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{1, 0, 0}, Vec3{5, 0, 0}, Vec3{1, 1, 1}, 0.0f, 0.5f,
                                                lighting);
  REQUIRE(std::isfinite(result.x));
  REQUIRE(std::isfinite(result.y));
  REQUIRE(std::isfinite(result.z));
}

TEST_CASE("computePbrDirectLighting(): multi-light accumulation is the exact per-light sum -- two Directional "
          "lights of different colors combine additively",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lightingBoth;
  lightingBoth.directionalLightCount = 2;
  lightingBoth.directionalLights[0].direction[2] = -1.0f;
  lightingBoth.directionalLights[0].color[0] = 1.0f;
  lightingBoth.directionalLights[0].intensity = 1.0f;
  lightingBoth.directionalLights[1].direction[2] = -1.0f;
  lightingBoth.directionalLights[1].color[1] = 1.0f;
  lightingBoth.directionalLights[1].intensity = 1.0f;

  FrameLightingData lightingFirstOnly;
  lightingFirstOnly.directionalLightCount = 1;
  lightingFirstOnly.directionalLights[0] = lightingBoth.directionalLights[0];

  FrameLightingData lightingSecondOnly;
  lightingSecondOnly.directionalLightCount = 1;
  lightingSecondOnly.directionalLights[0] = lightingBoth.directionalLights[1];

  const Vec3 pos{0, 0, 0}, normal{0, 0, 1}, cam{0, 0, 5}, baseColor{1, 1, 1};
  const Vec3 both = computePbrDirectLighting(pos, normal, cam, baseColor, 0.3f, 0.4f, lightingBoth);
  const Vec3 first = computePbrDirectLighting(pos, normal, cam, baseColor, 0.3f, 0.4f, lightingFirstOnly);
  const Vec3 second = computePbrDirectLighting(pos, normal, cam, baseColor, 0.3f, 0.4f, lightingSecondOnly);

  REQUIRE(std::abs(both.x - first.x) < kEpsilon);
  REQUIRE(std::abs(both.y - second.y) < kEpsilon);
  REQUIRE(std::abs(both.x - (first.x + second.x)) < kEpsilon);
  REQUIRE(std::abs(both.y - (first.y + second.y)) < kEpsilon);
  REQUIRE(std::abs(both.z - (first.z + second.z)) < kEpsilon);
}

TEST_CASE("computePbrDirectLighting(): every dielectric/metallic x low/high roughness combination stays NaN/Inf "
          "free across both light kinds",
          "[runtime][scene_extraction][pbr]") {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  lighting.directionalLights[0].direction[0] = 0.3f;
  lighting.directionalLights[0].direction[1] = -0.5f;
  lighting.directionalLights[0].direction[2] = -0.8f;
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 0.8f;
  lighting.directionalLights[0].color[2] = 0.6f;
  lighting.directionalLights[0].intensity = 1.5f;
  lighting.pointLightCount = 1;
  lighting.pointLights[0].position[0] = 1.0f;
  lighting.pointLights[0].position[1] = 1.0f;
  lighting.pointLights[0].position[2] = 2.0f;
  lighting.pointLights[0].range = 5.0f;
  lighting.pointLights[0].color[0] = 0.5f;
  lighting.pointLights[0].color[1] = 0.5f;
  lighting.pointLights[0].color[2] = 1.0f;
  lighting.pointLights[0].intensity = 2.0f;

  const Vec3 pos{0.2f, -0.1f, 0.0f}, normal{0.0f, 0.1f, 1.0f}, cam{0.5f, 0.3f, 4.0f}, baseColor{0.7f, 0.4f, 0.3f};
  const float metallicValues[] = {0.0f, 1.0f};
  const float roughnessValues[] = {0.0f, 1.0f};
  for (float metallic : metallicValues) {
    for (float roughness : roughnessValues) {
      const Vec3 result = computePbrDirectLighting(pos, normal, cam, baseColor, metallic, roughness, lighting);
      REQUIRE(std::isfinite(result.x));
      REQUIRE(std::isfinite(result.y));
      REQUIRE(std::isfinite(result.z));
      REQUIRE(result.x >= 0.0f);
      REQUIRE(result.y >= 0.0f);
      REQUIRE(result.z >= 0.0f);
    }
  }
}

// ---------------------------------------------------------------------
// FrameLightingData -- Plan 0019 Section P7 requirement 6: a dedicated,
// fixed-byte unit test with distinct, individually recognizable values
// in every field, never produced by calling a production serializer.
// ---------------------------------------------------------------------

namespace {

[[nodiscard]] std::uint32_t readU32(const std::byte* bytes, std::size_t offset) {
  std::uint32_t value = 0;
  std::memcpy(&value, bytes + offset, sizeof(value));
  return value;
}

[[nodiscard]] float readFloat(const std::byte* bytes, std::size_t offset) {
  float value = 0.0f;
  std::memcpy(&value, bytes + offset, sizeof(value));
  return value;
}

[[nodiscard]] bool isZeroRange(const std::byte* bytes, std::size_t offset, std::size_t count) {
  for (std::size_t i = 0; i < count; ++i) {
    if (bytes[offset + i] != std::byte{0}) return false;
  }
  return true;
}

}  // namespace

TEST_CASE("FrameLightingData: a populated instance's own byte layout matches Plan 0019 Section P7's table "
          "exactly, and every unpopulated/padding byte reads back as zero",
          "[runtime][scene_extraction][light]") {
  FrameLightingData data{};
  data.directionalLightCount = 1;
  data.pointLightCount = 2;
  data.directionalLights[0].direction[0] = 0.1f;
  data.directionalLights[0].direction[1] = 0.2f;
  data.directionalLights[0].direction[2] = 0.3f;
  data.directionalLights[0].color[0] = 0.4f;
  data.directionalLights[0].color[1] = 0.5f;
  data.directionalLights[0].color[2] = 0.6f;
  data.directionalLights[0].intensity = 0.7f;
  data.pointLights[0].position[0] = 1.1f;
  data.pointLights[0].position[1] = 1.2f;
  data.pointLights[0].position[2] = 1.3f;
  data.pointLights[0].range = 1.4f;
  data.pointLights[0].color[0] = 1.5f;
  data.pointLights[0].color[1] = 1.6f;
  data.pointLights[0].color[2] = 1.7f;
  data.pointLights[0].intensity = 1.8f;
  data.pointLights[1].position[0] = 2.1f;
  data.pointLights[1].position[1] = 2.2f;
  data.pointLights[1].position[2] = 2.3f;
  data.pointLights[1].range = 2.4f;
  data.pointLights[1].color[0] = 2.5f;
  data.pointLights[1].color[1] = 2.6f;
  data.pointLights[1].color[2] = 2.7f;
  data.pointLights[1].intensity = 2.8f;
  // pointLights[2]/[3] deliberately left at their value-initialized zero.

  // Plan 0040 M1 tripwire: widened 4 -> 64 point lights.
  static_assert(sizeof(FrameLightingData) == 2096);
  // Plan 0040 Q2 ruling: the two module-owned capacity constants are tied
  // here (tests may include both; ADR-0043 forbids the modules including
  // each other).
  static_assert(atlantis::runtime::kMaxPointLights == atlantis::asset_system::kMaxPointLightsPerScene);
  std::array<std::byte, sizeof(FrameLightingData)> bytes{};
  std::memcpy(bytes.data(), &data, sizeof(data));

  REQUIRE(readU32(bytes.data(), 0) == 1);   // directionalLightCount
  REQUIRE(readU32(bytes.data(), 4) == 2);   // pointLightCount
  REQUIRE(isZeroRange(bytes.data(), 8, 8));  // localShadowPointSlot and _pad1, with the feature off

  REQUIRE(std::abs(readFloat(bytes.data(), 16) - 0.1f) < kEpsilon);   // direction.x
  REQUIRE(std::abs(readFloat(bytes.data(), 20) - 0.2f) < kEpsilon);   // direction.y
  REQUIRE(std::abs(readFloat(bytes.data(), 24) - 0.3f) < kEpsilon);   // direction.z
  REQUIRE(isZeroRange(bytes.data(), 28, 4));                          // shadowPcf defaults to Off
  REQUIRE(std::abs(readFloat(bytes.data(), 32) - 0.4f) < kEpsilon);   // color.r
  REQUIRE(std::abs(readFloat(bytes.data(), 36) - 0.5f) < kEpsilon);   // color.g
  REQUIRE(std::abs(readFloat(bytes.data(), 40) - 0.6f) < kEpsilon);   // color.b
  REQUIRE(std::abs(readFloat(bytes.data(), 44) - 0.7f) < kEpsilon);   // intensity

  REQUIRE(std::abs(readFloat(bytes.data(), 48) - 1.1f) < kEpsilon);   // pointLights[0].position.x
  REQUIRE(std::abs(readFloat(bytes.data(), 52) - 1.2f) < kEpsilon);
  REQUIRE(std::abs(readFloat(bytes.data(), 56) - 1.3f) < kEpsilon);
  REQUIRE(std::abs(readFloat(bytes.data(), 60) - 1.4f) < kEpsilon);   // range
  REQUIRE(std::abs(readFloat(bytes.data(), 64) - 1.5f) < kEpsilon);   // color
  REQUIRE(std::abs(readFloat(bytes.data(), 68) - 1.6f) < kEpsilon);
  REQUIRE(std::abs(readFloat(bytes.data(), 72) - 1.7f) < kEpsilon);
  REQUIRE(std::abs(readFloat(bytes.data(), 76) - 1.8f) < kEpsilon);   // intensity

  REQUIRE(std::abs(readFloat(bytes.data(), 80) - 2.1f) < kEpsilon);   // pointLights[1].position.x
  REQUIRE(std::abs(readFloat(bytes.data(), 84) - 2.2f) < kEpsilon);
  REQUIRE(std::abs(readFloat(bytes.data(), 88) - 2.3f) < kEpsilon);
  REQUIRE(std::abs(readFloat(bytes.data(), 92) - 2.4f) < kEpsilon);   // range
  REQUIRE(std::abs(readFloat(bytes.data(), 96) - 2.5f) < kEpsilon);   // color
  REQUIRE(std::abs(readFloat(bytes.data(), 100) - 2.6f) < kEpsilon);
  REQUIRE(std::abs(readFloat(bytes.data(), 104) - 2.7f) < kEpsilon);
  REQUIRE(std::abs(readFloat(bytes.data(), 108) - 2.8f) < kEpsilon);  // intensity

  // pointLights[2]/[3] -- 64 bytes, 112-175 -- deliberately never
  // populated above, proving value-initialization actually zeroed them,
  // not merely that the struct compiles.
  REQUIRE(isZeroRange(bytes.data(), 112, 64));
}

// ---------------------------------------------------------------------------
// Plan 0040 Milestone 1: capacity boundary tests at the widened gate.
// ---------------------------------------------------------------------------

TEST_CASE("extractFrameLightingData(): exactly kMaxPointLights Point lights all extract, in order, with no check "
          "firing",
          "[runtime][scene_extraction][light]") {
  int failureCount = 0;
  auto previous = atlantis::assertions::setFailureHandler([&failureCount](const atlantis::AssertFailureInfo&) {
    ++failureCount;
  });

  std::vector<LightExtractionInput> inputs;
  for (std::uint32_t i = 0; i < atlantis::runtime::kMaxPointLights; ++i) {
    Light light;
    light.kind = LightKind::Point;
    light.color = {1.0f, 1.0f, 1.0f};
    light.intensity = static_cast<float>(i) + 1.0f;
    light.range = 8.0f;
    // A distinct translation per light, so a slot written twice or skipped
    // shows up as a wrong position, not just a wrong count.
    const Mat4 translated{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, static_cast<float>(i), 0, 0, 1};
    inputs.push_back(LightExtractionInput{light, translated});
  }
  const auto result = extractFrameLightingData(inputs);
  atlantis::assertions::setFailureHandler(std::move(previous));

  REQUIRE(failureCount == 0);
  REQUIRE(result.isOk());
  REQUIRE(result.value().pointLightCount == atlantis::runtime::kMaxPointLights);
  for (std::uint32_t i = 0; i < atlantis::runtime::kMaxPointLights; ++i) {
    const auto& gpu = result.value().pointLights[i];
    REQUIRE(std::abs(gpu.intensity - (static_cast<float>(i) + 1.0f)) < kEpsilon);
    REQUIRE(std::abs(gpu.position[0] - static_cast<float>(i)) < kEpsilon);
    REQUIRE(std::abs(gpu.range - 8.0f) < kEpsilon);
  }
}

// Plan 0043 P5 (Spec 0043 R4-R5): extractFogData() -- a plain field
// copy of the active camera's fog into the FogData tail, whose layout
// the static_asserts in scene_extraction.h pin (offsets 0/12/16/20/24/28,
// 32 bytes, at buffer offset 2512 of 2544).
TEST_CASE("extractFogData(): copies every fog field into FogData, leaving the explicit pad at 0",
          "[runtime][scene_extraction][fog]") {
  atlantis::world::CameraFog fog;
  fog.color = {0.5f, 0.75f, 3.0f};
  fog.density = 0.05f;
  fog.height = -1.5f;
  fog.heightFalloff = 0.25f;
  fog.maxOpacity = 0.9f;

  const atlantis::runtime::FogData result = atlantis::runtime::extractFogData(fog);
  CHECK(result.color[0] == 0.5f);
  CHECK(result.color[1] == 0.75f);
  CHECK(result.color[2] == 3.0f);
  CHECK(result.density == 0.05f);
  CHECK(result.height == -1.5f);
  CHECK(result.heightFalloff == 0.25f);
  CHECK(result.maxOpacity == 0.9f);
  CHECK(result.sunInscatter == 0.0f);
}

TEST_CASE("extractFogData(): a default camera gives FogData{} -- density 0, fog off",
          "[runtime][scene_extraction][fog]") {
  const atlantis::runtime::FogData fromDefault = atlantis::runtime::extractFogData(atlantis::world::CameraFog{});
  const atlantis::runtime::FogData defaults{};
  CHECK(fromDefault.density == 0.0f);
  CHECK(std::memcmp(&fromDefault, &defaults, sizeof(atlantis::runtime::FogData)) == 0);
}

TEST_CASE("FogData: the camera uniform grows by exactly one 32-byte FogData tail, after the light-space pair",
          "[runtime][scene_extraction][fog]") {
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformFogOffsetBytes ==
                 atlantis::runtime::kCameraUniformLightSpaceOffsetBytes + 128);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformFogOffsetBytes % 16 == 0);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformClusterOffsetBytes ==
                 atlantis::runtime::kCameraUniformFogOffsetBytes + sizeof(atlantis::runtime::FogData));
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformClusterOffsetBytes == 2544);
}

// Plan 0061 Stage 2 (Plan P2, ADR-0122 D2), extended by Spec 0230 / ADR 0271:
// DirectionalShadowCascadeData (320 B) appends after ClusterLightData (offset 13,328),
// closing the camera uniform block at 13,648 B (+16 B planar receiver = 13,664 <= 16,384).
TEST_CASE("ClusterLightData and DirectionalShadowCascadeData: camera uniform fits within the guaranteed 16 KB",
          "[runtime][scene_extraction][clustered-lights][spec0230]") {
  STATIC_REQUIRE(atlantis::runtime::kClusterCount == 12 * 7 * 16);
  STATIC_REQUIRE(sizeof(atlantis::runtime::ClusterLightData) == 32 + 8 * 1344);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformShadowCascadeOffsetBytes ==
                 atlantis::runtime::kCameraUniformClusterOffsetBytes + sizeof(atlantis::runtime::ClusterLightData));
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformShadowCascadeOffsetBytes == 13328);
  STATIC_REQUIRE(sizeof(atlantis::runtime::DirectionalShadowCascadeData) == 320);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformSpotOffsetBytes == 13648);
  STATIC_REQUIRE(sizeof(atlantis::runtime::LocalLightSpotData) == 1024);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformWindOffsetBytes == 14672);
  STATIC_REQUIRE(sizeof(atlantis::runtime::VegetationWindData) == 32);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformSkyAtmosphereOffsetBytes == 14704);
  STATIC_REQUIRE(sizeof(atlantis::runtime::SkyAtmosphereData) == 112);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformBufferSizeBytes ==
                 atlantis::runtime::kCameraUniformSkyAtmosphereOffsetBytes +
                     sizeof(atlantis::runtime::SkyAtmosphereData));
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformBufferSizeBytes == 14816);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformBufferSizeBytes + 16 <= 16384);
  STATIC_REQUIRE(atlantis::runtime::kCameraUniformBufferSizeBytes + 128 == 14944);
}

TEST_CASE("computeProceduralSkyIrradianceSh produces physically ordered zenith/ground/dusk L2 SH (Spec 0356)",
          "[runtime][scene_extraction][spec0356]") {
  using namespace atlantis::runtime;
  const auto evalSh = [](const std::array<float, 36>& sh, float x, float y, float z) {
    const float b[9] = {0.282095f,
                        0.488603f * z,
                        0.488603f * y,
                        0.488603f * x,
                        1.092548f * x * z,
                        1.092548f * z * y,
                        0.315392f * (3.0f * y * y - 1.0f),
                        1.092548f * x * y,
                        0.546274f * (x * x - z * z)};
    std::array<float, 3> r{0.0f, 0.0f, 0.0f};
    for (int i = 0; i < 9; ++i) {
      for (int c = 0; c < 3; ++c) r[c] += sh[static_cast<std::size_t>(i) * 4 + static_cast<std::size_t>(c)] * b[i];
    }
    return r;
  };

  SkyAtmosphereData clearDay{};
  clearDay.skyParams0[0] = 1.0f;
  clearDay.skyParams0[1] = 2.4f;
  clearDay.skyParams2[0] = 0.85f;
  clearDay.skyParams2[1] = 0.94f;
  clearDay.skyParams2[2] = 1.0f;
  const auto clearSh = computeProceduralSkyIrradianceSh(clearDay, Vec3{0.3f, 0.85f, 0.43f}, {1.0f, 0.96f, 0.90f}, 3.5f,
                                                        true);
  for (float v : clearSh) REQUIRE(std::isfinite(v));
  const auto upClear = evalSh(clearSh, 0.0f, 1.0f, 0.0f);
  const auto downClear = evalSh(clearSh, 0.0f, -1.0f, 0.0f);
  // Clear noon sky: upward normal receives brighter, bluer skylight than downward ground bounce.
  CHECK(upClear[2] > upClear[0]);
  CHECK((upClear[0] + upClear[1] + upClear[2]) > (downClear[0] + downClear[1] + downClear[2]));

  SkyAtmosphereData dusk = clearDay;
  dusk.skyParams0[1] = 4.2f;
  dusk.skyParams3[0] = 1.15f;
  dusk.skyParams3[1] = 0.62f;
  dusk.skyParams3[2] = 0.36f;
  const auto duskSh = computeProceduralSkyIrradianceSh(dusk, Vec3{0.96f, 0.14f, 0.24f}, {1.0f, 0.52f, 0.24f}, 2.8f,
                                                       true);
  const auto sunSideDusk = evalSh(duskSh, 1.0f, 0.2f, 0.0f);
  const auto clearRatioRB = upClear[0] / std::max(upClear[2], 1e-4f);
  const auto duskRatioRB = sunSideDusk[0] / std::max(sunSideDusk[2], 1e-4f);
  CHECK(duskRatioRB > clearRatioRB);
}

TEST_CASE("computeDirectionalShadowCascades(): splits, 8-corner containment, texel snapping, and rotation invariance "
          "(Spec 0230 R2)",
          "[runtime][scene_extraction][shadow][spec0230]") {
  using namespace atlantis::runtime;

  // Verify extractFrameLightingData reports directionalShadowCascadeDistance cleanly.
  {
    Light dirLight;
    dirLight.kind = LightKind::Directional;
    dirLight.color = {1.0f, 1.0f, 1.0f};
    dirLight.intensity = 2.0f;
    dirLight.shadowCascadeDistance = 150.0f;
    const Mat4 identity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
    float extractedDistance = -1.0f;
    const auto extracted =
        extractFrameLightingData({LightExtractionInput{dirLight, identity}}, nullptr, nullptr, &extractedDistance);
    REQUIRE(extracted.isOk());
    CHECK(extractedDistance == Catch::Approx(150.0f));
    CHECK(extracted.value().directionalShadowCascadeCount == 0);  // populated by caller once cascades are enabled
  }

  const auto mulMat4Vec4 = [](const Mat4& m, const std::array<float, 4>& v) {
    std::array<float, 4> out{};
    for (std::size_t row = 0; row < 4; ++row) {
      for (std::size_t col = 0; col < 4; ++col) out[row] += m[col * 4 + row] * v[col];
    }
    return out;
  };
  const auto invertRigidView = [](const Mat4& v) {
    Mat4 inv{};
    for (std::size_t r = 0; r < 3; ++r) {
      for (std::size_t c = 0; c < 3; ++c) inv[c * 4 + r] = v[r * 4 + c];
    }
    const float tx = v[12], ty = v[13], tz = v[14];
    inv[12] = -(inv[0] * tx + inv[4] * ty + inv[8] * tz);
    inv[13] = -(inv[1] * tx + inv[5] * ty + inv[9] * tz);
    inv[14] = -(inv[2] * tx + inv[6] * ty + inv[10] * tz);
    inv[15] = 1.0f;
    return inv;
  };

  constexpr float kFovY = 1.0471976f;  // 60 deg
  constexpr float kAspect = 16.0f / 9.0f;
  constexpr float kNear = 0.1f;
  constexpr float kFar = 300.0f;
  constexpr float kMaxDist = 150.0f;
  constexpr std::uint32_t kTileRes = 2048;

  const CameraMatrices camBase{lookAtMatrix(4.0f, 2.5f, 10.0f, -2.0f, 1.0f, -15.0f),
                               perspectiveMatrix(kFovY, kAspect, kNear, kFar)};
  const Vec3 sunDir = p10CheckOneDirection();
  const DirectionalShadowCascadeData csm = computeDirectionalShadowCascades(camBase, sunDir, kMaxDist, kTileRes);

  // Monotonic HDRP split distances: near + (maxDistance - near) * [0.05, 0.15, 0.30, 1.00].
  CHECK(csm.splits[0] == Catch::Approx(kNear + (kMaxDist - kNear) * 0.05f).margin(1e-3f));
  CHECK(csm.splits[1] == Catch::Approx(kNear + (kMaxDist - kNear) * 0.15f).margin(1e-3f));
  CHECK(csm.splits[2] == Catch::Approx(kNear + (kMaxDist - kNear) * 0.30f).margin(1e-3f));
  CHECK(csm.splits[3] == Catch::Approx(kMaxDist).margin(1e-3f));
  CHECK(csm.splits[0] < csm.splits[1]);
  CHECK(csm.splits[1] < csm.splits[2]);
  CHECK(csm.splits[2] < csm.splits[3]);
  CHECK(csm.params[0] == Catch::Approx(static_cast<float>(kTileRes)));
  CHECK(csm.params[1] == Catch::Approx(1.0f / static_cast<float>(kTileRes * 2U)));

  // Far-plane clamp: maxDistance > camera farZ clamps splits[3] to camera farZ.
  const CameraMatrices camShortFar{camBase.view, perspectiveMatrix(kFovY, kAspect, kNear, 80.0f)};
  const DirectionalShadowCascadeData csmShort = computeDirectionalShadowCascades(camShortFar, sunDir, kMaxDist, kTileRes);
  CHECK(csmShort.splits[3] == Catch::Approx(80.0f).margin(1e-3f));

  // Every one of the 8 perspective frustum corners of each cascade slice must project strictly inside [-1, 1] x [-1, 1] x [0, 1].
  const Mat4 invView = invertRigidView(camBase.view);
  const float tanHalfY = std::tan(kFovY * 0.5f);
  const float tanHalfX = tanHalfY * kAspect;
  float sliceNear = kNear;
  for (std::uint32_t c = 0; c < kDirectionalShadowCascadeCount; ++c) {
    const float sliceFar = csm.splits[c];
    CHECK(csm.texelWorldSize[c] > 0.0f);
    CHECK(csm.depthSpan[c] >= 116.0f);  // pullback >= 100 + backExtent >= R + 16
    for (float z : {sliceNear, sliceFar}) {
      const float hx = z * tanHalfX;
      const float hy = z * tanHalfY;
      for (float sx : {-1.0f, 1.0f}) {
        for (float sy : {-1.0f, 1.0f}) {
          const auto worldCorner = mulMat4Vec4(invView, {sx * hx, sy * hy, -z, 1.0f});
          const auto clip = mulMat4Vec4(csm.viewProjection[c], worldCorner);
          REQUIRE(std::abs(clip[3] - 1.0f) < 1e-4f);
          CHECK(clip[0] >= -1.0f);
          CHECK(clip[0] <= 1.0f);
          CHECK(clip[1] >= -1.0f);
          CHECK(clip[1] <= 1.0f);
          CHECK(clip[2] >= 0.0f);
          CHECK(clip[2] <= 1.0f);
        }
      }
    }
    sliceNear = sliceFar;
  }

  // Rotation invariance: rotating camera yaw/pitch preserves cascade enclosing sphere radius, texel size, and depth span.
  const CameraMatrices camRotated{lookAtMatrix(4.0f, 2.5f, 10.0f, 18.0f, 6.0f, 14.0f), camBase.projection};
  const DirectionalShadowCascadeData csmRotated =
      computeDirectionalShadowCascades(camRotated, sunDir, kMaxDist, kTileRes);
  for (std::uint32_t c = 0; c < kDirectionalShadowCascadeCount; ++c) {
    CHECK(csmRotated.texelWorldSize[c] == Catch::Approx(csm.texelWorldSize[c]).margin(1e-4f));
    CHECK(csmRotated.depthSpan[c] == Catch::Approx(csm.depthSpan[c]).margin(1e-3f));
  }

  // Light-space XY texel-snapping translation stability:
  // Translating camera by a small fraction of a texel along world X/Y/Z keeps the projected shadow-space origin on the
  // exact integer texel grid (no sub-texel crawl).
  const CameraMatrices camShifted{lookAtMatrix(4.01f, 2.505f, 10.01f, -1.99f, 1.005f, -14.99f), camBase.projection};
  const DirectionalShadowCascadeData csmShifted =
      computeDirectionalShadowCascades(camShifted, sunDir, kMaxDist, kTileRes);
  for (std::uint32_t c = 0; c < kDirectionalShadowCascadeCount; ++c) {
    CHECK(csmShifted.texelWorldSize[c] == Catch::Approx(csm.texelWorldSize[c]).margin(1e-5f));
    const auto o0 = mulMat4Vec4(csm.viewProjection[c], {0.0f, 0.0f, 0.0f, 1.0f});
    const auto o1 = mulMat4Vec4(csmShifted.viewProjection[c], {0.0f, 0.0f, 0.0f, 1.0f});
    const float deltaTexelX = (o1[0] - o0[0]) * 0.5f * static_cast<float>(kTileRes);
    const float deltaTexelY = (o1[1] - o0[1]) * 0.5f * static_cast<float>(kTileRes);
    CHECK(std::abs(deltaTexelX - std::round(deltaTexelX)) < 1e-3f);
    CHECK(std::abs(deltaTexelY - std::round(deltaTexelY)) < 1e-3f);
  }

  // Overhead sun fallback (0, -1, 0) produces finite, non-degenerate matrices.
  const DirectionalShadowCascadeData csmOverhead =
      computeDirectionalShadowCascades(camBase, Vec3{0.0f, -1.0f, 0.0f}, kMaxDist, kTileRes);
  for (std::uint32_t c = 0; c < kDirectionalShadowCascadeCount; ++c) {
    for (float entry : csmOverhead.viewProjection[c]) CHECK(std::isfinite(entry));
  }
}


TEST_CASE("Planar reflection projects offscreen geometry through the pane and clips its rear side",
          "[runtime][planar_reflection]") {
  using namespace atlantis::runtime;
  const PickMeshGeometry plane{
      .positions = {{-1, -1, 0}, {1, -1, 0}, {1, 1, 0}, {-1, 1, 0}, {5, 5, 3}},
      .indices = {0, 1, 2, 2, 3, 0},
  };
  const auto surface = findPlanarSurface(plane);
  REQUIRE(surface);
  auto bent = plane;
  bent.positions[3][2] = 0.05f;
  CHECK_FALSE(findPlanarSurface(bent));
  auto reversed = plane;
  reversed.indices[4] = 0;
  reversed.indices[5] = 3;
  CHECK_FALSE(findPlanarSurface(reversed));

  const auto eye = CameraWorldPositionData{0.5f, 0, 2};
  const auto camera = CameraMatrices{lookAtMatrix(eye.x, eye.y, eye.z, eye.x, eye.y, 0),
                                     perspectiveMatrix(1.0f, 1.5f, .05f, 80)};
  const auto view = makePlanarView(*surface, identityMatrix(), camera, eye, 1920, 1061);
  REQUIRE(view);
  CHECK(view->position.z == -2.0f);
  CHECK(view->extent[0] <= 960);
  CHECK(view->extent[1] <= 531);
  const auto clip = [&](Vec3 point) {
    const auto& m = view->worldToClip;
    return std::array{m[0]*point.x + m[4]*point.y + m[8]*point.z + m[12],
                      m[1]*point.x + m[5]*point.y + m[9]*point.z + m[13],
                      m[2]*point.x + m[6]*point.y + m[10]*point.z + m[14],
                      m[3]*point.x + m[7]*point.y + m[11]*point.z + m[15]};
  };
  const auto front = clip({0, 0, 1});
  const auto rear = clip({0, 0, -1});
  CHECK(front[2] > 0);
  CHECK(front[2] < front[3]);
  CHECK(rear[2] < 0);
  CHECK(overlapsPlanarFrustum(view->worldToClip, identityMatrix(), {-0.2f, -0.2f, 1}, {0.2f, 0.2f, 2}));
  CHECK_FALSE(overlapsPlanarFrustum(view->worldToClip, identityMatrix(), {-1, -1, -2}, {1, 1, -1}));
  CHECK_FALSE(makePlanarView(*surface, identityMatrix(), camera, {0, 0, -1}, 1920, 1061));
  auto collapsed = identityMatrix();
  collapsed[0] = 0;
  CHECK_FALSE(makePlanarView(*surface, collapsed, camera, eye, 1920, 1061));

  // Verify the screen mapping at the plane. It must survive the horizontal
  // parity correction and aperture crop performed for the reflected pass.
  const auto panePoint = clip({0.25f, 0, 0});
  const float primaryNdc = camera.projection[0] * (.25f - eye.x) / eye.z;
  const auto& uv = view->screenToUv;
  const float fromScreen = (primaryNdc + 1.0f) * 960.0f * uv[0] + uv[2];
  CHECK(std::abs(fromScreen - (panePoint[0] / panePoint[3] + 1.0f) * .5f) < .0001f);
}

TEST_CASE("Camera frustum culling keeps bounds that intersect a clip plane") {
  using namespace atlantis::runtime;
  const CameraMatrices camera{identityMatrix(), perspectiveMatrix(1.0f, 1.5f, .1f, 80)};
  const auto clip = cameraViewProjection(camera);
  const auto model = identityMatrix();
  CHECK_FALSE(overlapsPlanarFrustum(clip, model, {-1, -1, 1}, {1, 1, 2}));
  CHECK_FALSE(overlapsPlanarFrustum(clip, model, {4, -1, -2}, {5, 1, -1}));
  CHECK(overlapsPlanarFrustum(clip, model, {-.1f, -.1f, -.2f}, {.1f, .1f, 0}));
  CHECK(overlapsPlanarFrustum(clip, model, {-5, -1, -2}, {5, 1, -1}));
}

TEST_CASE("Camera reprojection keeps identity and rejects an implicit cut", "[runtime][taa]") {
  using namespace atlantis::runtime;
  auto identity = identityMatrix();
  auto projection = perspectiveMatrix(0.8f, 1.6f, 0.1f, 100.0f);
  const auto sameView = atlantis::renderer::previousClipFromView(projection, identity, {0, 0, 0});
  CHECK(sameView == projection);
  const auto translated = atlantis::renderer::previousClipFromView(projection, identity, {0.2f, 0, 0});
  CHECK(translated[12] == Catch::Approx(0.2f * projection[0]));
  auto world = identity;
  world[12] = 0.9f;
  CHECK_FALSE(atlantis::renderer::temporalCut(identity, world, identity, identity));
  world[12] = 1.01f;
  CHECK(atlantis::renderer::temporalCut(identity, world, identity, identity));
  auto rotated = identity;
  rotated[0] = 0; rotated[2] = -1;
  rotated[8] = 1; rotated[10] = 0;
  CHECK(atlantis::renderer::temporalCut(identity, identity, identity, rotated));
  CHECK(atlantis::renderer::temporalHalton(1, 2) == Catch::Approx(0.5f));
  CHECK(atlantis::renderer::temporalHalton(2, 2) == Catch::Approx(0.25f));
  CHECK(atlantis::renderer::temporalHalton(2, 3) == Catch::Approx(2.0f / 3.0f));
}

TEST_CASE("extractSceneAreaLights derives forward -col2 normal and extractFrameLightingData skips Area lights",
          "[runtime][scene_extraction][spec0346]") {
  using namespace atlantis::runtime;
  using atlantis::world::AreaEmissionMode;

  Light area;
  area.kind = LightKind::Area;
  area.color = {1.0f, 0.5f, 0.25f};
  area.intensity = 8.0f;
  area.range = 12.0f;
  area.areaWidth = 2.0f;
  area.areaHeight = 1.0f;
  area.areaTwoSided = false;
  area.areaMode = AreaEmissionMode::DirectAndGi;

  Light card = area;
  card.areaTwoSided = true;
  card.areaMode = AreaEmissionMode::GiOnly;

  // Identity matrix: right = -col0 = (-1,0,0), up = col1 = (0,1,0), cross(right,up) = (0,0,-1) = -col2.
  Mat4 id = identityMatrix();
  id[12] = 1.0f;
  id[13] = 2.5f;
  id[14] = -3.0f;

  // Pitch -pi/2 about X: col0=(1,0,0), col1=(0,0,-1), col2=(0,1,0) -> normal -col2=(0,-1,0) downward.
  Mat4 down{1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 4.0f, 0, 1};

  const std::vector<LightExtractionInput> inputs{
      LightExtractionInput{area, id},
      LightExtractionInput{card, down},
  };

  // Directional/Point extraction ignores Area lights completely.
  const auto frameLights = extractFrameLightingData(inputs);
  REQUIRE(frameLights.isOk());
  CHECK(frameLights.value().directionalLightCount == 0U);
  CHECK(frameLights.value().pointLightCount == 0U);

  const auto extracted = extractSceneAreaLights(inputs);
  REQUIRE(extracted.size() == 2U);

  CHECK(extracted[0].position == std::array<float, 3>{1.0f, 2.5f, -3.0f});
  CHECK(extracted[0].halfWidth == Catch::Approx(1.0f));
  CHECK(extracted[0].halfHeight == Catch::Approx(0.5f));
  CHECK(extracted[0].range == Catch::Approx(12.0f));
  CHECK(extracted[0].flags == (kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi));
  const V3 n0 = cross({extracted[0].right[0], extracted[0].right[1], extracted[0].right[2]},
                      {extracted[0].up[0], extracted[0].up[1], extracted[0].up[2]});
  CHECK(n0.x == Catch::Approx(0.0f).margin(1e-4f));
  CHECK(n0.y == Catch::Approx(0.0f).margin(1e-4f));
  CHECK(n0.z == Catch::Approx(-1.0f).margin(1e-4f));

  CHECK(extracted[1].flags == (kAreaLightFlagTwoSided | kAreaLightFlagAffectGi));
  const V3 n1 = cross({extracted[1].right[0], extracted[1].right[1], extracted[1].right[2]},
                      {extracted[1].up[0], extracted[1].up[1], extracted[1].up[2]});
  CHECK(n1.x == Catch::Approx(0.0f).margin(1e-4f));
  CHECK(n1.y == Catch::Approx(-1.0f).margin(1e-4f));
  CHECK(n1.z == Catch::Approx(0.0f).margin(1e-4f));
}
