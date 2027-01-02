# See docs/plans/0003-rhi-vulkan-windowed-foundation.md Section 8: this
# executable is GPU-independent by construction (no source file here
# touches a real VkInstance/VkDevice) and is discovered by a bare
# ctest -LE gpu run with no label to exclude. The separate, GPU-required
# atlantis_vulkan_backend_gpu_tests executable below requires a real
# Vulkan-capable GPU and a real window; every case it registers carries
# the CTest "gpu" label, so it is excluded from `ctest -LE gpu` and run
# only via `ctest -L gpu`.

add_executable(atlantis_vulkan_backend_tests
  vulkan_result_tests.cpp
  presentation_logic_tests.cpp
  validation_policy_tests.cpp
  resource_state_mapping_tests.cpp
  dynamic_rendering_tests.cpp
  instance_api_version_tests.cpp
  device_extension_list_tests.cpp
  dynamic_rendering_entry_points_tests.cpp
  vulkan_memory_tests.cpp
  descriptor_pool_growth_tests.cpp
  hdr_color_target_capability_tests.cpp
  shadow_map_capability_tests.cpp
  sampled_texture_block_tests.cpp
  # Plan 0056 M3: an OffscreenTarget's image usage, pinned.
  sampled_offscreen_target_tests.cpp
  # Plan 0059 M4 (ADR-0115): the debug-utils wrapper, GPU-free.
  debug_utils_tests.cpp
  # Plan 0059 M6 (ADR-0115 D3): tick arithmetic and the per-list region recorder, GPU-free.
  gpu_timing_tests.cpp
)

target_include_directories(atlantis_vulkan_backend_tests
  PRIVATE
    ${CMAKE_SOURCE_DIR}/src/vulkan_backend/src
)

target_link_libraries(atlantis_vulkan_backend_tests
  PRIVATE
    Atlantis::VulkanBackend
    # atlantis_vulkan_backend links Vulkan::Vulkan PRIVATE (Section 10), so
    # it does not propagate here -- this target needs its own link because
    # it directly compiles private headers (vulkan_result.h,
    # vulkan_presentation.h) that include Vulkan headers.
    Vulkan::Vulkan
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)

# PRE_TEST: see tests/core/CMakeLists.txt's comment for why POST_BUILD
# (the default) is unsuitable for a multi-config generator.
catch_discover_tests(atlantis_vulkan_backend_tests DISCOVERY_MODE PRE_TEST)

# Separate executable, separate registration -- not a second
# catch_discover_tests() call or a TEST_SPEC filter against the target
# above, so there is no risk of the same Catch2 test case being
# registered twice. Every pre-existing file here drives Presentation
# entirely through Atlantis's public API (atlantis/platform/platform.h,
# atlantis/vulkan_backend/vulkan_backend.h, atlantis/rhi/presentation.h)
# and includes no Vulkan header itself, so it needs no Vulkan::Vulkan
# link. Plan 0021 Milestone 3: descriptor_pool_growth_gpu_tests.cpp is
# the one exception -- it #includes vulkan_descriptor_pool_growth.h
# directly (via the new PRIVATE include path below) so its own real
# capacity-total assertions are computed from the production constants
# themselves, never a hand-copied literal that could silently drift.
# That header has no Vulkan dependency of its own (<array>/<cstddef>/
# <cstdint> only), so this remains a pure include-path addition -- no
# new Vulkan::Vulkan link is needed for it either.
add_executable(atlantis_vulkan_backend_gpu_tests
  $<$<BOOL:${WIN32}>:vulkan_presentation_gpu_tests.cpp>
  $<$<BOOL:${WIN32}>:frame_execution_gpu_tests.cpp>
  $<$<BOOL:${WIN32}>:minimal_renderer_gpu_tests.cpp>
  headless_rendering_gpu_tests.cpp
  texture_upload_gpu_tests.cpp
  descriptor_pool_growth_gpu_tests.cpp
  pipeline_depth_write_gpu_tests.cpp
  shadow_map_render_gpu_tests.cpp
  descriptor_set_revisit_gpu_tests.cpp
  # Plan 0056 M3 (ADR-0108 D3): the sampled offscreen target, scissor, ranged
  # draws and the Renderer's UI overlay pass.
  ui_overlay_gpu_tests.cpp
  # Plan 0059 M4 (ADR-0115): object names and pass labels reach the Vulkan layer.
  debug_utils_gpu_tests.cpp
  # Plan 0059 M6 (ADR-0115 D3, D7): timestamps one frame late, exact backend counters.
  gpu_timing_gpu_tests.cpp
  # Plan 0066 M3a (ADR-0133 D2, D3): a later graph loads what an earlier one stored.
  attachment_load_gpu_tests.cpp
  # Plan 0066 M3b (ADR-0132 D3): the Viewport overlay's pixels.
  viewport_overlay_gpu_tests.cpp
  three_color_gpu_tests.cpp
  specialization_constant_gpu_tests.cpp
  instancing_gpu_tests.cpp
  skinning_gpu_tests.cpp
  compute_pipeline_gpu_tests.cpp
  roma_world_probe_gpu_tests.cpp
  screen_probe_hybrid_gpu_tests.cpp
  scene_surface_cache_gpu_tests.cpp
  surfel_gi_gpu_tests.cpp
  specular_gi_gpu_tests.cpp
  motion_vectors_gpu_tests.cpp
  projected_decal_gpu_tests.cpp
  deferred_pbr_decals_gpu_tests.cpp
  water_surface_gpu_tests.cpp
  terrain_splat_gpu_tests.cpp
  foliage_scatter_gpu_tests.cpp
  filmic_tonemap_gpu_tests.cpp
  contact_shadow_gpu_tests.cpp
  mesh_lod_gpu_tests.cpp
  vfx_particle_gpu_tests.cpp
  foliage_vfx_fog_gi_gpu_tests.cpp
  procedural_sky_and_cloud_shadows_gpu_tests.cpp
  surface_realism_gpu_tests.cpp
  gi_regression_baseline_gpu_tests.cpp
)

target_include_directories(atlantis_vulkan_backend_gpu_tests
  PRIVATE
    ${CMAKE_SOURCE_DIR}/src/vulkan_backend/src
)

target_link_libraries(atlantis_vulkan_backend_gpu_tests
  PRIVATE
    Atlantis::VulkanBackend
    Atlantis::Platform
    Atlantis::AssetSystem
    Atlantis::RHI
    Atlantis::RenderGraph
    Atlantis::Renderer
    Atlantis::ShaderSystem
    Atlantis::ShaderSystemRhiIntegration
    atlantis_cornell_gi_oracle
    # Plan 0059 M4: debug_utils_gpu_tests.cpp includes the private vulkan_device.h.
    Vulkan::Vulkan
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)

# LABELS "gpu": the CMake test-property mechanism that actually makes
# `ctest -L gpu` / `ctest -LE gpu` work -- not a Catch2-level tag filter.
# PRE_TEST: same multi-config rationale as atlantis_vulkan_backend_tests
# above. WORKING_DIRECTORY (Plan 0007 Section 12): minimal_renderer_gpu_tests.cpp
# opens the shader .spv pair by a plain relative path ("shaders/..."),
# resolved against this target's own build output directory -- harmless
# for every pre-existing case in this file, none of which opens any file
# by a relative path.
catch_discover_tests(atlantis_vulkan_backend_gpu_tests
  DISCOVERY_MODE PRE_TEST
  PROPERTIES LABELS "gpu"
  WORKING_DIRECTORY "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>"
)

# Plan 0007 Section 12/17: shaders/minimal_renderer's checked-in SPIR-V
# pair, copied next to this executable's own build output.
# copy_if_different is a no-op when already up to date.
# Plan 0008 Section 7/8: the build-tree, Shader-System-produced artifact
# set, copied next to this executable's own build output -- replaces
# Plan 0007's checked-in shaders/minimal_renderer/*.spv copy.
# Plan 0024 Milestone 6/7 (ADR-0068 D-1/D-3/D-6): both output-transform
# shader pairs -- minimal_renderer_gpu_tests.cpp presents to a real
# swapchain (needs both variants); headless_rendering_gpu_tests.cpp/
# descriptor_pool_growth_gpu_tests.cpp use a fixed Rgba8Unorm
# OffscreenTarget (unorm only), but both are copied here unconditionally
# since all three share this one executable/copy step.
# Plan 0027 Milestone 2 (ADR-0072 D-2/D-4): shadow_map_render_gpu_tests.cpp's
# own real depth-only-write / color-read round trip needs shadow_cast's
# own compiled shader pair (the write half) and textured_quad's own
# (the read half, already-established elsewhere in this repo, reused
# unchanged here) -- both copied into this same flat shaders/ folder.
add_dependencies(atlantis_vulkan_backend_gpu_tests minimal_mesh_shaders output_transform_unorm_shaders
  output_transform_srgb_shaders shadow_cast_shaders textured_quad_shaders editor_ui_shaders
  viewport_overlay_shaders selection_mask_shaders selection_outline_shaders)
add_custom_command(TARGET atlantis_vulkan_backend_gpu_tests POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E make_directory
      "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>/shaders"
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${ATLANTIS_minimal_mesh_SHADER_OUTPUT_DIR}/minimal_mesh.vert.spv"
      "${ATLANTIS_minimal_mesh_SHADER_OUTPUT_DIR}/minimal_mesh.vert.refl.json"
      "${ATLANTIS_minimal_mesh_SHADER_OUTPUT_DIR}/minimal_mesh.frag.spv"
      "${ATLANTIS_minimal_mesh_SHADER_OUTPUT_DIR}/minimal_mesh.frag.refl.json"
      "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>/shaders/"
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${ATLANTIS_shadow_cast_SHADER_OUTPUT_DIR}/shadow_cast.vert.spv"
      "${ATLANTIS_shadow_cast_SHADER_OUTPUT_DIR}/shadow_cast.vert.refl.json"
      "${ATLANTIS_shadow_cast_SHADER_OUTPUT_DIR}/shadow_cast.frag.spv"
      "${ATLANTIS_shadow_cast_SHADER_OUTPUT_DIR}/shadow_cast.frag.refl.json"
      "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>/shaders/"
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${ATLANTIS_textured_quad_SHADER_OUTPUT_DIR}/textured_quad.vert.spv"
      "${ATLANTIS_textured_quad_SHADER_OUTPUT_DIR}/textured_quad.vert.refl.json"
      "${ATLANTIS_textured_quad_SHADER_OUTPUT_DIR}/textured_quad.frag.spv"
      "${ATLANTIS_textured_quad_SHADER_OUTPUT_DIR}/textured_quad.frag.refl.json"
      "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>/shaders/"
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${ATLANTIS_output_transform_unorm_SHADER_OUTPUT_DIR}/output_transform_unorm.vert.spv"
      "${ATLANTIS_output_transform_unorm_SHADER_OUTPUT_DIR}/output_transform_unorm.vert.refl.json"
      "${ATLANTIS_output_transform_unorm_SHADER_OUTPUT_DIR}/output_transform_unorm.frag.spv"
      "${ATLANTIS_output_transform_unorm_SHADER_OUTPUT_DIR}/output_transform_unorm.frag.refl.json"
      "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>/shaders/"
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${ATLANTIS_output_transform_srgb_SHADER_OUTPUT_DIR}/output_transform_srgb.vert.spv"
      "${ATLANTIS_output_transform_srgb_SHADER_OUTPUT_DIR}/output_transform_srgb.vert.refl.json"
      "${ATLANTIS_output_transform_srgb_SHADER_OUTPUT_DIR}/output_transform_srgb.frag.spv"
      "${ATLANTIS_output_transform_srgb_SHADER_OUTPUT_DIR}/output_transform_srgb.frag.refl.json"
      "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>/shaders/"
  # Plan 0056 M3: the UI overlay pass's pair (ui_overlay_gpu_tests.cpp).
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${ATLANTIS_editor_ui_SHADER_OUTPUT_DIR}/editor_ui.vert.spv"
      "${ATLANTIS_editor_ui_SHADER_OUTPUT_DIR}/editor_ui.frag.spv"
      "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>/shaders/"
  # Plan 0066 M3b: the Viewport overlay's three pairs (viewport_overlay_gpu_tests.cpp).
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${ATLANTIS_viewport_overlay_SHADER_OUTPUT_DIR}/viewport_overlay.vert.spv"
      "${ATLANTIS_viewport_overlay_SHADER_OUTPUT_DIR}/viewport_overlay.frag.spv"
      "${ATLANTIS_selection_mask_SHADER_OUTPUT_DIR}/selection_mask.vert.spv"
      "${ATLANTIS_selection_mask_SHADER_OUTPUT_DIR}/selection_mask.frag.spv"
      "${ATLANTIS_selection_outline_SHADER_OUTPUT_DIR}/selection_outline.vert.spv"
      "${ATLANTIS_selection_outline_SHADER_OUTPUT_DIR}/selection_outline.frag.spv"
      "$<TARGET_FILE_DIR:atlantis_vulkan_backend_gpu_tests>/shaders/"
)

# Test-owned shader pair for the ordered three-color RenderGraph fixture.
atlantis_add_slang_shader_pair(
  NAME three_color_write SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/three_color_write.slang
  VERTEX_ENTRY vertexMain FRAGMENT_ENTRY writeThreeColors
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/three_color_fixture
  EXPECTED_CONTRACT ssgi:minimal-renderer
  SOURCE_DEPENDENCY ${CMAKE_SOURCE_DIR}/shaders/minimal_renderer/minimal_mesh.slang
)
atlantis_add_slang_shader_pair(
  NAME three_color_read SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/three_color_read.slang
  VERTEX_ENTRY vertexMain FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/three_color_fixture
  EXPECTED_CONTRACT ssgi_compose
  SOURCE_DEPENDENCY ${CMAKE_SOURCE_DIR}/shaders/screen_space_diffuse_gi/ssgi_common.slang
)
add_dependencies(atlantis_vulkan_backend_gpu_tests three_color_write_shaders three_color_read_shaders)
atlantis_add_slang_shader_pair(
  NAME spec_constant_probe SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/spec_constant_probe.slang
  VERTEX_ENTRY vertexMain FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/spec_constant_fixture
  EXPECTED_CONTRACT local-shadow-cast
)
add_dependencies(atlantis_vulkan_backend_gpu_tests spec_constant_probe_shaders atlantis_runtime_shaders
  compute_smoke_buffer_add_shaders)

atlantis_add_slang_shader_pair(
  NAME compute_frag_ssbo_read SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/compute_frag_ssbo_read.slang
  VERTEX_ENTRY vertexMain FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/compute_fixture
  UNIFORM_STAGES none SAMPLER_COUNT 0 FRAGMENT_STORAGE_BUFFER_COUNT 1
)
atlantis_add_slang_compute_shader(
  NAME compute_sample_images SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/compute_sample_images.comp.slang
  COMPUTE_ENTRY computeMain
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/compute_fixture
  COMPUTE_BINDINGS "0:sampler,1:sampler,2:rw_ssbo"
)
atlantis_add_slang_compute_shader(
  NAME hdr_linear_readback SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/hdr_linear_readback.comp.slang
  COMPUTE_ENTRY computeMain
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/compute_fixture
  COMPUTE_BINDINGS "0:sampler,1:rw_ssbo"
  COMPUTE_PUSH_BYTES 8
)
atlantis_add_slang_compute_shader(
  NAME roma_trace_test SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/roma_trace_test.comp.slang
  COMPUTE_ENTRY computeMain
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/compute_fixture
  COMPUTE_BINDINGS "0:ro_ssbo,1:ro_ssbo,2:rw_ssbo"
  COMPUTE_PUSH_BYTES 16
  SOURCE_DEPENDENCY
    ${CMAKE_SOURCE_DIR}/shaders/diffuse_gi/roma_common.slang
    ${CMAKE_SOURCE_DIR}/shaders/diffuse_gi/surfel_common.slang
    ${CMAKE_SOURCE_DIR}/shaders/diffuse_gi/roma_trace.slang
)
add_dependencies(atlantis_vulkan_backend_gpu_tests compute_frag_ssbo_read_shaders compute_sample_images_shaders
  hdr_linear_readback_shaders roma_trace_test_shaders diffuse_gi_roma_rotate_shaders diffuse_gi_light_surfaces_shaders
  diffuse_gi_world_probe_update_shaders diffuse_gi_world_probe_update_scene_shaders
  diffuse_gi_screen_probe_update_shaders diffuse_gi_screen_probe_update_scene_shaders
  diffuse_gi_screen_probe_filter_shaders
  deferred_resolve_gi_0_shaders deferred_resolve_gi_1_shaders deferred_resolve_gi_2_shaders
  deferred_resolve_gi_3_shaders deferred_resolve_gi_5_shaders deferred_resolve_gi_7_shaders)

target_compile_definitions(atlantis_vulkan_backend_gpu_tests PRIVATE
  ATLANTIS_THREE_COLOR_SHADER_DIR="${CMAKE_BINARY_DIR}/shaders/three_color_fixture"
  ATLANTIS_SPEC_CONSTANT_SHADER_DIR="${CMAKE_BINARY_DIR}/shaders/spec_constant_fixture"
  ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR="${CMAKE_BINARY_DIR}/shaders/compute_fixture"
  ATLANTIS_TEST_SHADER_MANIFEST_PATH="${ATLANTIS_SHADER_MANIFEST_PATH}"
  ATLANTIS_GI_BASELINE_JSON_PATH="${CMAKE_SOURCE_DIR}/tests/performance/gi_regression_baseline.json")