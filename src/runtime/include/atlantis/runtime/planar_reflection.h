#pragma once

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/runtime/scene_extraction.h>

#include <array>
#include <optional>

namespace atlantis::runtime {

struct PickMeshGeometry;

struct PlanarSurface {
  std::array<Vec3, 3> triangle;
  Vec3 minimum;
  Vec3 maximum;
};

struct PlanarReceiver {
  world::ecs::EntityId entity;
  asset_system::AssetId mesh;
  asset_system::AssetId material;
  PlanarSurface surface;
};

struct PlanarView {
  CameraMatrices camera;
  CameraWorldPositionData position;
  Mat4 worldToClip;
  std::array<float, 4> screenToUv;
  std::array<std::uint32_t, 2> extent;
};

[[nodiscard]] std::optional<PlanarSurface> findPlanarSurface(const PickMeshGeometry& geometry);
[[nodiscard]] std::optional<PlanarView> makePlanarView(
    const PlanarSurface& surface, const Mat4& world, const CameraMatrices& camera,
    const CameraWorldPositionData& eye, std::uint32_t width, std::uint32_t height);
[[nodiscard]] inline Mat4 cameraViewProjection(const CameraMatrices& camera) {
  return atlantis::renderer::cameraViewProjection(camera.view, camera.projection);
}
[[nodiscard]] inline bool overlapsPlanarFrustum(const Mat4& clip, const Mat4& world,
    const std::array<float, 3>& minimum, const std::array<float, 3>& maximum) {
  return atlantis::renderer::overlapsPlanarFrustum(clip, world, minimum, maximum);
}

}  // namespace atlantis::runtime
