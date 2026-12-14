#include <atlantis/runtime/planar_reflection.h>

#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/runtime/scene_load.h>

namespace atlantis::runtime {

std::optional<PlanarSurface> findPlanarSurface(const PickMeshGeometry& geometry) {
  const auto surface = atlantis::renderer::findPlanarSurface(geometry.positions, geometry.indices);
  if (!surface) return std::nullopt;
  return PlanarSurface{
      .triangle = {{{surface->triangle[0][0], surface->triangle[0][1], surface->triangle[0][2]},
                    {surface->triangle[1][0], surface->triangle[1][1], surface->triangle[1][2]},
                    {surface->triangle[2][0], surface->triangle[2][1], surface->triangle[2][2]}}},
      .minimum = {surface->minimum[0], surface->minimum[1], surface->minimum[2]},
      .maximum = {surface->maximum[0], surface->maximum[1], surface->maximum[2]},
  };
}

std::optional<PlanarView> makePlanarView(const PlanarSurface& surface, const Mat4& world, const CameraMatrices& camera,
                                         const CameraWorldPositionData& eye, std::uint32_t width,
                                         std::uint32_t height) {
  const atlantis::renderer::PlanarSurface rendererSurface{
      .triangle = {{{surface.triangle[0].x, surface.triangle[0].y, surface.triangle[0].z},
                    {surface.triangle[1].x, surface.triangle[1].y, surface.triangle[1].z},
                    {surface.triangle[2].x, surface.triangle[2].y, surface.triangle[2].z}}},
      .minimum = {surface.minimum.x, surface.minimum.y, surface.minimum.z},
      .maximum = {surface.maximum.x, surface.maximum.y, surface.maximum.z},
  };
  const auto view = atlantis::renderer::makePlanarView(rendererSurface, world, camera.view, camera.projection,
                                                       {eye.x, eye.y, eye.z}, width, height);
  if (!view) return std::nullopt;
  return PlanarView{
      .camera = {view->view, view->projection},
      .position = {view->position[0], view->position[1], view->position[2], 0.0f},
      .worldToClip = view->worldToClip,
      .screenToUv = view->screenToUv,
      .extent = view->extent,
  };
}

}  // namespace atlantis::runtime
