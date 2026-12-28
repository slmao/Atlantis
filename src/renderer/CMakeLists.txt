add_library(atlantis_renderer STATIC
  src/bloom.cpp
  src/deferred_frame.cpp
  src/diffuse_gi.cpp
  src/specular_gi.cpp
  src/volumetric_fog.cpp
  src/draw_order.cpp
  src/frustum_culling.cpp
  src/mesh.cpp
  src/mesh_lod.cpp
  src/material.cpp
  src/planar_reflection.cpp
  src/projected_decals.cpp
  src/water_surfaces.cpp
  src/vfx_particles.cpp
  src/renderer.cpp
  src/scene_render_pipeline.cpp
  src/view_effects.cpp
  # Plan 0056 P5 (ADR-0108 D3): the UI overlay pass.
  src/ui_overlay.cpp
  # Plan 0066 P3 (ADR-0132 D3): the Viewport overlay's passes.
  src/viewport_overlay.cpp
)
add_library(Atlantis::Renderer ALIAS atlantis_renderer)

target_include_directories(atlantis_renderer
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

target_link_libraries(atlantis_renderer
  PUBLIC
    Atlantis::Core
    Atlantis::RHI
    Atlantis::RenderGraph
  PRIVATE
    atlantis_compiler_warnings
)

# Plan 0023 Milestone 5 / final verification matrix (real, disclosed gap
# found and fixed during that verification pass): real, compile-time
# enum-exhaustiveness protection for Renderer::drawFrame()'s own
# no-default switch over MaterialPushConstantLayout requires MSVC's
# C4062 ("enumerator ... not handled"), which is off by default even at
# /W4 -- Milestone 5's own text assumed this target already had it
# (mirroring src/runtime/CMakeLists.txt's own atlantis_runtime_host
# precedent, Plan 0013 Section D1/D3), but atlantis_renderer had never
# opted in. Scoped to this target only -- cmake/CompilerWarnings.cmake
# (shared by every target in this repository) is deliberately not
# touched. The repository's existing, already-present /WX promotes
# C4062 to a hard build error once this target opts into seeing it.
target_compile_options(atlantis_renderer PRIVATE
  $<$<CXX_COMPILER_ID:MSVC>:/w14062>
)
# Deliberately absent: Atlantis::Platform, Atlantis::VulkanBackend,
# Vulkan::Vulkan -- linking any of these would itself be an
# Acceptance-Criteria violation (Spec 0007), not merely undesirable.

if(WIN32 AND ATLANTIS_BUILD_TESTS)
  # Spec 0196 / ADR 0237 D2: DeferredFrameInput and FrameRenderParams::opaqueOnly
  # are unconditional on atlantis_renderer, so the opt-in probe target only needs
  # the ATLANTIS_OPAQUE_PROBE definition for its runtime host.
  add_library(atlantis_renderer_opaque_probe INTERFACE)
  target_link_libraries(atlantis_renderer_opaque_probe INTERFACE Atlantis::Renderer)
  target_compile_definitions(atlantis_renderer_opaque_probe INTERFACE ATLANTIS_OPAQUE_PROBE)
endif()
