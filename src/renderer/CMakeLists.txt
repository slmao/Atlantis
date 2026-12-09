add_library(atlantis_renderer STATIC
  src/bloom.cpp
  src/draw_order.cpp
  src/mesh.cpp
  src/material.cpp
  src/renderer.cpp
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
  get_target_property(renderer_sources atlantis_renderer SOURCES)
  get_target_property(renderer_links atlantis_renderer LINK_LIBRARIES)
  get_target_property(renderer_options atlantis_renderer COMPILE_OPTIONS)
  add_library(atlantis_renderer_opaque_probe STATIC EXCLUDE_FROM_ALL
    ${renderer_sources} src/deferred_opaque_probe.cpp)
  target_include_directories(atlantis_renderer_opaque_probe PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include)
  target_compile_definitions(atlantis_renderer_opaque_probe PUBLIC ATLANTIS_OPAQUE_PROBE)
  target_compile_options(atlantis_renderer_opaque_probe PRIVATE ${renderer_options})
  target_link_libraries(atlantis_renderer_opaque_probe PUBLIC ${renderer_links})
endif()

if(WIN32)
  target_sources(atlantis_renderer PRIVATE src/deferred_opaque_probe.cpp)
  target_compile_definitions(atlantis_renderer PUBLIC ATLANTIS_DEFERRED_FRAME)
endif()
