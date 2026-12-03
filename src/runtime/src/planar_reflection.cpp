#include <atlantis/runtime/planar_reflection.h>

#include <algorithm>
#include <cmath>
#include <numeric>

#include <atlantis/runtime/scene_load.h>

namespace atlantis::runtime {
namespace {

Vec3 operator-(Vec3 a, Vec3 b) { return {a.x-b.x, a.y-b.y, a.z-b.z}; }
Vec3 operator*(float t, Vec3 v) { return {t*v.x, t*v.y, t*v.z}; }
float dot(Vec3 a, Vec3 b) { return a.x*b.x + a.y*b.y + a.z*b.z; }
Vec3 cross(Vec3 a, Vec3 b) { return {a.y*b.z-a.z*b.y, a.z*b.x-a.x*b.z, a.x*b.y-a.y*b.x}; }
std::optional<Vec3> normalized(Vec3 v) {
  const auto length = std::sqrt(dot(v, v));
  if (!std::isfinite(length) || length <= 1e-10f) return {};
  return (1.0f / length) * v;
}

Vec3 pointAt(const Mat4& m, Vec3 p) {
  return {m[0]*p.x + m[4]*p.y + m[8]*p.z + m[12],
          m[1]*p.x + m[5]*p.y + m[9]*p.z + m[13],
          m[2]*p.x + m[6]*p.y + m[10]*p.z + m[14]};
}

Mat4 multiply(const Mat4& a, const Mat4& b) {
  Mat4 out{};
  for (int col = 0; col < 4; ++col)
    for (int row = 0; row < 4; ++row)
      for (int k = 0; k < 4; ++k) out[col*4+row] += a[k*4+row] * b[col*4+k];
  return out;
}

using Vec4 = std::array<float, 4>;
Vec4 project(const Mat4& m, Vec3 p) {
  return {m[0]*p.x + m[4]*p.y + m[8]*p.z + m[12],
          m[1]*p.x + m[5]*p.y + m[9]*p.z + m[13],
          m[2]*p.x + m[6]*p.y + m[10]*p.z + m[14],
          m[3]*p.x + m[7]*p.y + m[11]*p.z + m[15]};
}

}  // namespace

std::optional<PlanarSurface> findPlanarSurface(const PickMeshGeometry& geometry) {
  if (geometry.indices.empty() || geometry.indices.size() % 3) return {};
  const auto vertex = [&](std::size_t i) {
    const auto& p = geometry.positions[geometry.indices[i]];
    return Vec3{p[0], p[1], p[2]};
  };
  if (std::ranges::any_of(geometry.indices, [&](auto i) { return i >= geometry.positions.size(); })) return {};
  PlanarSurface surface{.triangle = {}, .minimum = vertex(0), .maximum = vertex(0)};
  std::optional<Vec3> normal;
  for (std::size_t i = 0; i < geometry.indices.size(); i += 3) {
    const std::array triangle{vertex(i), vertex(i+1), vertex(i+2)};
    const auto n = normalized(cross(triangle[1]-triangle[0], triangle[2]-triangle[0]));
    if (!n) continue;
    if (normal && dot(*normal, *n) < 0.999f) return {};
    if (!normal) {
      normal = n;
      surface.triangle = triangle;
    }
  }
  if (!normal) return {};
  for (std::size_t i = 0; i < geometry.indices.size(); ++i) {
    const auto p = vertex(i);
    surface.minimum = {std::min(surface.minimum.x,p.x), std::min(surface.minimum.y,p.y), std::min(surface.minimum.z,p.z)};
    surface.maximum = {std::max(surface.maximum.x,p.x), std::max(surface.maximum.y,p.y), std::max(surface.maximum.z,p.z)};
  }
  const auto size = surface.maximum - surface.minimum;
  const float tolerance = std::max(1e-7f, std::sqrt(dot(size,size))*1e-4f);
  for (std::size_t i = 0; i < geometry.indices.size(); ++i) {
    const float distance = dot(vertex(i) - surface.triangle[0], *normal);
    if (!std::isfinite(distance) || std::abs(distance) > tolerance) return {};
  }
  return surface;
}

std::optional<PlanarView> makePlanarView(const PlanarSurface& surface, const Mat4& world, const CameraMatrices& camera,
                                         const CameraWorldPositionData& eye, std::uint32_t width, std::uint32_t height) {
  if (width == 0 || height == 0) return {};
  const auto origin = pointAt(world, surface.triangle[0]);
  const auto normal = normalized(cross(pointAt(world, surface.triangle[1])-origin,
                                       pointAt(world, surface.triangle[2])-origin));
  if (!normal) return {};
  const float eyeDistance = dot(Vec3{eye.x,eye.y,eye.z} - origin, *normal);
  if (!std::isfinite(eyeDistance) || eyeDistance <= 0.001f) return {};

  const auto clip = multiply(multiply(camera.projection, camera.view), world);
  std::array<Vec4, 8> projected{};
  std::array<float, 2> low{1, 1}, high{-1, -1};
  bool crossingEye = false;
  for (unsigned i = 0; i < projected.size(); ++i) {
    const auto p = project(clip, {(i & 1) ? surface.maximum.x : surface.minimum.x,
                                  (i & 2) ? surface.maximum.y : surface.minimum.y,
                                  (i & 4) ? surface.maximum.z : surface.minimum.z});
    projected[i] = p;
    if (p[3] <= 0.0001f) { crossingEye = true; continue; }
    for (unsigned axis = 0; axis < 2; ++axis) {
      const float ndc = (axis == 0 ? -p[axis] : p[axis]) / p[3];
      low[axis] = std::min(low[axis], ndc);
      high[axis] = std::max(high[axis], ndc);
    }
  }
  if (std::ranges::all_of(projected, [](const Vec4& p) { return p[2] < 0 || p[3] <= 0; }) ||
      std::ranges::all_of(projected, [](const Vec4& p) { return p[2] > p[3]; })) return {};
  if (crossingEye) { low = {-1, -1}; high = {1, 1}; }

  const std::array mainExtent{width,height};
  std::array<float, 2> scale{}, bias{};
  PlanarView view{};
  for (unsigned axis = 0; axis < 2; ++axis) {
    const float pixels = static_cast<float>(mainExtent[axis]);
    if (high[axis] <= -1.0f || low[axis] >= 1.0f) return {};
    low[axis] = std::clamp(std::floor((low[axis]+1)*pixels*.5f)-2, 0.0f, pixels);
    high[axis] = std::clamp(std::ceil((high[axis]+1)*pixels*.5f)+2, 0.0f, pixels);
    const auto span = high[axis] - low[axis];
    if (!(span >= 2.0f) || !std::isfinite(span)) return {};
    view.extent[axis] = std::min((mainExtent[axis]+1)/2, static_cast<std::uint32_t>(std::ceil(span*.5f)));
    scale[axis] = pixels / span;
    bias[axis] = (pixels - high[axis] - low[axis]) / span;
  }
  view.screenToUv = {-scale[0]/width, scale[1]/height,
                       (static_cast<float>(width)-low[0])*scale[0]/width, -low[1]*scale[1]/height};

  const std::array n{normal->x,normal->y,normal->z};
  auto mirror = identityMatrix();
  for (int row = 0; row < 3; ++row) {
    for (int col = 0; col < 3; ++col) mirror[col*4+row] -= 2*n[col]*n[row];
    mirror[12+row] = 2*dot(*normal,origin)*n[row];
  }
  view.camera.view = multiply(camera.view, mirror);
  // Changing the reflected camera's horizontal axis restores the ordinary
  // front-face winding. screenToUv applies the matching horizontal flip.
  for (int col = 0; col < 4; ++col) view.camera.view[col*4] *= -1;
  const auto reflectedEye = pointAt(mirror, {eye.x,eye.y,eye.z});
  view.position = {reflectedEye.x, reflectedEye.y, reflectedEye.z};
  Vec4 plane{};
  for (int row = 0; row < 3; ++row) {
    plane[row] = dot(*normal, {view.camera.view[row],view.camera.view[4+row],view.camera.view[8+row]});
  }
  plane[3] = -eyeDistance - 0.001f;

  auto projection = camera.projection;
  // Vulkan's near plane is z=0. Scale the replacement z row so the far
  // corner most distant from the plane still maps to z=w.
  const float far = projection[14] / (projection[10] + 1.0f);
  const Vec4 farCorner{std::copysign(far/std::abs(projection[0]),plane[0]),
                       std::copysign(far/std::abs(projection[5]),plane[1]),-far,1};
  const float denom = std::inner_product(plane.begin(), plane.end(), farCorner.begin(), 0.0f);
  if (!std::isfinite(denom) || denom <= 0.001f) return {};
  for (int col = 0; col < 4; ++col) {
    projection[col*4+2] = plane[col]*(far/denom);
    for (int row = 0; row < 2; ++row)
      projection[col*4+row] = scale[row]*projection[col*4+row] + bias[row]*projection[col*4+3];
  }
  view.camera.projection = projection;
  view.worldToClip = multiply(projection,view.camera.view);
  return view;
}

Mat4 cameraViewProjection(const CameraMatrices& camera) {
  return multiply(camera.projection, camera.view);
}

bool overlapsPlanarFrustum(const Mat4& clip, const Mat4& world,
                           const std::array<float,3>& minimum, const std::array<float,3>& maximum) {
  const auto m = multiply(clip,world);
  constexpr std::array<Vec4,6> planes{{{1,0,0,1},{-1,0,0,1},{0,1,0,1},{0,-1,0,1},{0,0,1,0},{0,0,-1,1}}};
  for (const auto& plane : planes) {
    float support = std::inner_product(plane.begin(),plane.end(),m.begin()+12,0.0f);
    for (int axis = 0; axis < 3; ++axis) {
      const float coefficient = std::inner_product(plane.begin(),plane.end(),m.begin()+axis*4,0.0f);
      support += coefficient * (coefficient < 0 ? minimum[axis] : maximum[axis]);
    }
    if (support < -0.0001f) return false;
  }
  return true;
}

}  // namespace atlantis::runtime
