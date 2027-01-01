add_executable(atlantis_renderer_tests
  bloom_tests.cpp
  draw_order_tests.cpp
  exposure_multiplier_tests.cpp
  frustum_culling_tests.cpp
  mesh_lod_tests.cpp
  renderer_ownership_tests.cpp
  # Plan 0056 M3: the UI overlay pass's recording, on the fake command list.
  ui_overlay_tests.cpp
  # Plan 0066 M3b (ADR-0132 D3): the Viewport overlay's draw list and passes.
  viewport_overlay_tests.cpp
  # Plan 0067 M1 (ADR-0134 D1): the cofactor normal -- its eleven shader
  # copies against one reference text, and its formula.
  cofactor_normal_tests.cpp
  # Spec 0196 M1 (ADR 0237): Renderer module boundary scan and scene pipeline tests.
  module_boundary_tests.cpp
  scene_render_pipeline_tests.cpp
  diffuse_gi_tests.cpp
)
target_compile_definitions(atlantis_renderer_tests PRIVATE
  ATLANTIS_SHADER_SOURCE_DIR="${CMAKE_SOURCE_DIR}/shaders"
  ATLANTIS_COFACTOR_NORMAL_REFERENCE="${CMAKE_CURRENT_SOURCE_DIR}/cofactor_normal_reference.slang"
  ATLANTIS_RENDERER_SOURCE_DIR="${CMAKE_SOURCE_DIR}/src/renderer"
  ATLANTIS_RUNTIME_SOURCE_DIR="${CMAKE_SOURCE_DIR}/src/runtime"
  ATLANTIS_RUNTIME_TEST_DIR="${CMAKE_SOURCE_DIR}/tests/runtime"
)
target_include_directories(atlantis_renderer_tests
  PRIVATE
    ${CMAKE_SOURCE_DIR}/tests/render_graph
)
target_link_libraries(atlantis_renderer_tests
  PRIVATE
    Atlantis::Renderer
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)
catch_discover_tests(atlantis_renderer_tests DISCOVERY_MODE PRE_TEST)

# Spec 0257: GPU-independent Cornell Box analytical GI reference & ROMA geometry oracle.
add_library(atlantis_cornell_gi_oracle STATIC
  diffuse_gi_oracle/cornell_scene.cpp
  diffuse_gi_oracle/roma_geometry_oracle.cpp
  diffuse_gi_oracle/cornell_lighting_reference.cpp
)
target_include_directories(atlantis_cornell_gi_oracle PUBLIC
  ${CMAKE_CURRENT_SOURCE_DIR}/diffuse_gi_oracle
)
target_link_libraries(atlantis_cornell_gi_oracle PRIVATE atlantis_compiler_warnings)

add_executable(atlantis_cornell_gi_oracle_tests
  diffuse_gi_oracle/cornell_gi_oracle_tests.cpp
)
target_link_libraries(atlantis_cornell_gi_oracle_tests
  PRIVATE
    atlantis_cornell_gi_oracle
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)
catch_discover_tests(atlantis_cornell_gi_oracle_tests DISCOVERY_MODE PRE_TEST)

add_executable(atlantis_cornell_gi_reference EXCLUDE_FROM_ALL
  diffuse_gi_oracle/cornell_gi_reference_main.cpp
)
target_link_libraries(atlantis_cornell_gi_reference
  PRIVATE
    atlantis_cornell_gi_oracle
    atlantis_compiler_warnings
)

# Spec 0369 / ADR 0401 + Spec 0370: test-only GI Algorithm Reference core I/O & CPU BVH library.
add_library(atlantis_gi_reference_core STATIC
  diffuse_gi_oracle/gi_reference_io.cpp
  diffuse_gi_oracle/triangle_bvh.cpp
  diffuse_gi_oracle/triangle_reference.cpp
)
target_include_directories(atlantis_gi_reference_core PUBLIC
  ${CMAKE_CURRENT_SOURCE_DIR}/diffuse_gi_oracle
)
target_link_libraries(atlantis_gi_reference_core
  PUBLIC
    atlantis_cornell_gi_oracle
  PRIVATE
    atlantis_compiler_warnings
)

add_executable(atlantis_gi_reference_tests
  diffuse_gi_oracle/gi_reference_tests.cpp
)
target_link_libraries(atlantis_gi_reference_tests
  PRIVATE
    atlantis_gi_reference_core
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)
catch_discover_tests(atlantis_gi_reference_tests DISCOVERY_MODE PRE_TEST)
