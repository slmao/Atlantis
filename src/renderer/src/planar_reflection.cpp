#include <atlantis/renderer/planar_reflection.h>

#include <algorithm>
#include <cmath>
#include <numeric>

namespace atlantis::renderer {
namespace {

using Vec3 = std::array<float, 3>;
using Vec4 = std::array<float, 4>;
using Mat4 = std::array<float, 16>;

Vec3 subtract(const Vec3& a, const Vec3& b) noexcept { return {a[0] - b[0], a[1] - b[1], a[2] - b[2]}; }
Vec3 scale(float t, const Vec3& v) noexcept { return {t * v[0], t * v[1], t * v[2]}; }
float dot(const Vec3& a, const Vec3& b) noexcept { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
Vec3 cross(const Vec3& a, const Vec3& b) noexcept {
  return {a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
}

std::optional<Vec3> normalized(const Vec3& v) noexcept {
  const float length = std::sqrt(dot(v, v));
  if (!std::isfinite(length) || length <= 1e-10f) return std::nullopt;
  return scale(1.0f / length, v);
}

Vec3 pointAt(const Mat4& m, const Vec3& p) noexcept {
  return {m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12],
          m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13],
          m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14]};
}

Mat4 multiply(const Mat4& a, const Mat4& b) noexcept {
  Mat4 out{};
  for (int col = 0; col < 4; ++col) {
    for (int row = 0; row < 4; ++row) {
      for (int k = 0; k < 4; ++k) out[col * 4 + row] += a[k * 4 + row] * b[col * 4 + k];
    }
  }
  return out;
}

Vec4 project(const Mat4& m, const Vec3& p) noexcept {
  return {m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12],
          m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13],
          m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14],
          m[3] * p[0] + m[7] * p[1] + m[11] * p[2] + m[15]};
}

constexpr Mat4 identityMatrix() noexcept {
  return {1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f,
          0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f};
}

}  // namespace

std::optional<PlanarSurface> findPlanarSurface(std::span<const std::array<float, 3>> positions,
                                               std::span<const std::uint32_t> indices) {
  if (indices.empty() || indices.size() % 3 != 0) return std::nullopt;
  if (std::ranges::any_of(indices, [&](std::uint32_t i) { return i >= positions.size(); })) return std::nullopt;
  const auto vertex = [&](std::size_t i) -> Vec3 { return positions[indices[i]]; };

  PlanarSurface surface{.triangle = {}, .minimum = vertex(0), .maximum = vertex(0)};
  std::optional<Vec3> normal;
  for (std::size_t i = 0; i < indices.size(); i += 3) {
    const std::array<Vec3, 3> triangle{vertex(i), vertex(i + 1), vertex(i + 2)};
    const auto n = normalized(cross(subtract(triangle[1], triangle[0]), subtract(triangle[2], triangle[0])));
    if (!n) continue;
    if (normal && dot(*normal, *n) < 0.999f) return std::nullopt;
    if (!normal) {
      normal = n;
      surface.triangle = triangle;
    }
  }
  if (!normal) return std::nullopt;
  for (std::size_t i = 0; i < indices.size(); ++i) {
    const Vec3 p = vertex(i);
    for (std::size_t axis = 0; axis < 3; ++axis) {
      surface.minimum[axis] = std::min(surface.minimum[axis], p[axis]);
      surface.maximum[axis] = std::max(surface.maximum[axis], p[axis]);
    }
  }
  const Vec3 size = subtract(surface.maximum, surface.minimum);
  const float tolerance = std::max(1e-7f, std::sqrt(dot(size, size)) * 1e-4f);
  for (std::size_t i = 0; i < indices.size(); ++i) {
    const float distance = dot(subtract(vertex(i), surface.triangle[0]), *normal);
    if (!std::isfinite(distance) || std::abs(distance) > tolerance) return std::nullopt;
  }
  return surface;
}

std::optional<PlanarView> makePlanarView(const PlanarSurface& surface, const std::array<float, 16>& world,
                                         const std::array<float, 16>& cameraView,
                                         const std::array<float, 16>& cameraProjection,
                                         const std::array<float, 3>& eye, std::uint32_t width,
                                         std::uint32_t height) {
  if (width == 0 || height == 0) return std::nullopt;
  const Vec3 origin = pointAt(world, surface.triangle[0]);
  const auto normal = normalized(cross(subtract(pointAt(world, surface.triangle[1]), origin),
                                       subtract(pointAt(world, surface.triangle[2]), origin)));
  if (!normal) return std::nullopt;
  const float eyeDistance = dot(subtract(eye, origin), *normal);
  if (!std::isfinite(eyeDistance) || eyeDistance <= 0.001f) return std::nullopt;

  const Mat4 clip = multiply(multiply(cameraProjection, cameraView), world);
  std::array<Vec4, 8> projected{};
  std::array<float, 2> low{1.0f, 1.0f}, high{-1.0f, -1.0f};
  bool crossingEye = false;
  for (unsigned i = 0; i < projected.size(); ++i) {
    const Vec4 p = project(clip, {(i & 1U) ? surface.maximum[0] : surface.minimum[0],
                                  (i & 2U) ? surface.maximum[1] : surface.minimum[1],
                                  (i & 4U) ? surface.maximum[2] : surface.minimum[2]});
    projected[i] = p;
    if (p[3] <= 0.0001f) {
      crossingEye = true;
      continue;
    }
    for (unsigned axis = 0; axis < 2; ++axis) {
      const float ndc = (axis == 0 ? -p[axis] : p[axis]) / p[3];
      low[axis] = std::min(low[axis], ndc);
      high[axis] = std::max(high[axis], ndc);
    }
  }
  if (std::ranges::all_of(projected, [](const Vec4& p) { return p[2] < 0.0f || p[3] <= 0.0f; }) ||
      std::ranges::all_of(projected, [](const Vec4& p) { return p[2] > p[3]; })) {
    return std::nullopt;
  }
  if (crossingEye) {
    low = {-1.0f, -1.0f};
    high = {1.0f, 1.0f};
  }

  const std::array<std::uint32_t, 2> mainExtent{width, height};
  std::array<float, 2> axisScale{}, bias{};
  PlanarView view{};
  for (unsigned axis = 0; axis < 2; ++axis) {
    const float pixels = static_cast<float>(mainExtent[axis]);
    if (high[axis] <= -1.0f || low[axis] >= 1.0f) return std::nullopt;
    low[axis] = std::clamp(std::floor((low[axis] + 1.0f) * pixels * 0.5f) - 2.0f, 0.0f, pixels);
    high[axis] = std::clamp(std::ceil((high[axis] + 1.0f) * pixels * 0.5f) + 2.0f, 0.0f, pixels);
    const float span = high[axis] - low[axis];
    if (!(span >= 2.0f) || !std::isfinite(span)) return std::nullopt;
    view.extent[axis] = std::min((mainExtent[axis] + 1U) / 2U, static_cast<std::uint32_t>(std::ceil(span * 0.5f)));
    axisScale[axis] = pixels / span;
    bias[axis] = (pixels - high[axis] - low[axis]) / span;
  }
  view.screenToUv = {-axisScale[0] / static_cast<float>(width), axisScale[1] / static_cast<float>(height),
                     (static_cast<float>(width) - low[0]) * axisScale[0] / static_cast<float>(width),
                     -low[1] * axisScale[1] / static_cast<float>(height)};

  const Vec3& n = *normal;
  Mat4 mirror = identityMatrix();
  for (int row = 0; row < 3; ++row) {
    for (int col = 0; col < 3; ++col) mirror[col * 4 + row] -= 2.0f * n[col] * n[row];
    mirror[12 + row] = 2.0f * dot(*normal, origin) * n[row];
  }
  view.view = multiply(cameraView, mirror);
  // Changing the reflected camera's horizontal axis restores the ordinary
  // front-face winding. screenToUv applies the matching horizontal flip.
  for (int col = 0; col < 4; ++col) view.view[col * 4] *= -1.0f;
  view.position = pointAt(mirror, eye);
  Vec4 plane{};
  for (int row = 0; row < 3; ++row) {
    plane[row] = dot(*normal, {view.view[row], view.view[4 + row], view.view[8 + row]});
  }
  plane[3] = -eyeDistance - 0.001f;

  Mat4 projection = cameraProjection;
  // Vulkan's near plane is z=0. Scale the replacement z row so the far
  // corner most distant from the plane still maps to z=w.
  const float far = projection[14] / (projection[10] + 1.0f);
  const Vec4 farCorner{std::copysign(far / std::abs(projection[0]), plane[0]),
                       std::copysign(far / std::abs(projection[5]), plane[1]), -far, 1.0f};
  const float denom = std::inner_product(plane.begin(), plane.end(), farCorner.begin(), 0.0f);
  if (!std::isfinite(denom) || denom <= 0.001f) return std::nullopt;
  for (int col = 0; col < 4; ++col) {
    projection[col * 4 + 2] = plane[col] * (far / denom);
    for (int row = 0; row < 2; ++row) {
      projection[col * 4 + row] = axisScale[row] * projection[col * 4 + row] + bias[row] * projection[col * 4 + 3];
    }
  }
  view.projection = projection;
  view.worldToClip = multiply(projection, view.view);
  return view;
}

std::array<float, 16> cameraViewProjection(const std::array<float, 16>& view,
                                           const std::array<float, 16>& projection) noexcept {
  return multiply(projection, view);
}

bool overlapsPlanarFrustum(const std::array<float, 16>& clip, const std::array<float, 16>& world,
                           const std::array<float, 3>& minimum, const std::array<float, 3>& maximum) noexcept {
  const Mat4 m = multiply(clip, world);
  constexpr std::array<Vec4, 6> planes{{{1, 0, 0, 1}, {-1, 0, 0, 1}, {0, 1, 0, 1},
                                        {0, -1, 0, 1}, {0, 0, 1, 0}, {0, 0, -1, 1}}};
  for (const Vec4& plane : planes) {
    float support = std::inner_product(plane.begin(), plane.end(), m.begin() + 12, 0.0f);
    for (int axis = 0; axis < 3; ++axis) {
      const float coefficient = std::inner_product(plane.begin(), plane.end(), m.begin() + axis * 4, 0.0f);
      support += coefficient * (coefficient < 0.0f ? minimum[axis] : maximum[axis]);
    }
    if (support < -0.0001f) return false;
  }
  return true;
}

}  // namespace atlantis::renderer
