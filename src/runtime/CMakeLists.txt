# Plan 0013 Step 1 / ADR-0047: atlantis_runtime_host is a PRIVATE
# composition library -- it exists solely so this module's own
# lifecycle/composition logic is unit-testable and so main.cpp stays
# thin. No other top-level module may depend on Atlantis::RuntimeHost,
# and no install()/export rule is added for it (Plan 0013 Section D1a).
add_library(atlantis_runtime_host STATIC
  src/lifecycle_state.cpp
  src/bootstrap_config.cpp
  src/exit_reason.cpp
  src/init_error.cpp
  src/error_classification.cpp
  src/platform_session.cpp
  src/scene_extraction.cpp
  src/planar_reflection.cpp
  src/scene_load.cpp
  src/entity_ref_resolution.cpp
  src/material_realization.cpp
  src/environment_realization.cpp
  src/runtime_application.cpp
  # Plan 0055 P5, P6, P8 (ADR-0106 D3, D5): the RuntimeControl implementation
  # and its diagnostics ring, and capture of the frame just run.
  src/runtime_control_host.cpp
  src/frame_capture.cpp
  src/mesh_preview.cpp
  # Plan 0062 P6 (ADR-0123 D2): the editor's pick services, CPU only.
  src/scene_picking.cpp
)
add_library(Atlantis::RuntimeHost ALIAS atlantis_runtime_host)

target_include_directories(atlantis_runtime_host
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

# Plan 0013 Section D1: the full dependency list this module's real
# composition needs -- Core, Platform, RHI, Vulkan Backend, Renderer,
# Shader System (both targets), Asset System. Deliberately NOT
# Atlantis::RenderGraph: Renderer::drawFrame() already owns RenderGraph
# construction/compilation/execution internally (Spec 0013's own
# Independent Review finding).
target_link_libraries(atlantis_runtime_host
  PUBLIC
    Atlantis::Core
    Atlantis::Platform
    Atlantis::RHI
    Atlantis::VulkanBackend
    Atlantis::Renderer
    Atlantis::ShaderSystem
    Atlantis::ShaderSystemRhiIntegration
    Atlantis::AssetSystem
    # Plan 0014 Section D1: Runtime's own World-driven validation scene
    # and Runtime-private extraction adapter.
    Atlantis::World
    # Plan 0054 P8 (ADR-0105 D2): RuntimeApplication owns the InProcess
    # client endpoint; its header names the connection types.
    Atlantis::Connection
  PRIVATE
    atlantis_compiler_warnings
    # Plan 0055 P1/P8 (ADR-0106 D5): PNG encoding for captures -- the existing
    # header-only Stb::Stb (ADR-0006/ADR-0041), its write implementation
    # compiled static in frame_capture.cpp alone.
    Stb::Stb
)

# Plan 0013 Section D1/D3 (2026-08-21 amendment): real, compile-time
# enum-exhaustiveness protection for classifyPresentationError()/
# classifySubmitError()'s own no-default switches requires MSVC's C4062
# ("enumerator ... not handled"), which is off by default even at /W4.
# Scoped to this target only -- cmake/CompilerWarnings.cmake (shared by
# every target in this repository) is deliberately not touched. The
# repository's existing, already-present /WX promotes C4062 to a hard
# build error once this target opts into seeing it.
target_compile_options(atlantis_runtime_host PRIVATE
  $<$<CXX_COMPILER_ID:MSVC>:/w14062>
)

# Plan 0013 Step 4: the thin, per-OS entry point -- no composition logic
# of its own beyond building a BootstrapConfig from build-tree paths and
# driving the object atlantis_runtime_host's own public API already
# vends. Depends on Atlantis::RuntimeHost only.
# Plan 0032 M2: cli.cpp is atlantis_runtime's own private, executable-
# scoped startup layer (cli.h, not part of Atlantis::RuntimeHost --
# ADR-0076 Decision 2). Never added to atlantis_runtime_host's own
# add_library() above.
# Plan 0034 Milestone 1 (ADR-0078/ADR-0080): atlantis_runtime is the
# Windows-only per-OS entry point -- its own BootstrapConfig paths and
# add_dependencies() below both reference shader/asset cook targets that
# only exist under the top-level CMakeLists.txt's own if(NOT ANDROID)
# gate, so this target itself is gated the same way, ahead of its
# originally-planned Milestone 5 (atlantis_runtime_android, the Android
# peer entry point). atlantis_runtime_host above stays unconditional --
# it is exactly what Milestone 5's atlantis_runtime_android will also
# link. Deviation from Plan 0034's own sequencing, reported in the
# implementing PR per AGENTS.md.
if(WIN32)
# Plan 0056 P1/P6 (ADR-0108 D2; J4): editor_attachment.cpp is executable-
# private like cli.cpp -- the adapter between Atlantis Editor and the frame's
# overlay -- never added to atlantis_runtime_host, which does not link the
# editor.
# Plan 0059 M9 (ADR-0117 D1): the benchmark is executable-private like cli.cpp and
# editor_attachment.cpp -- never added to atlantis_runtime_host.
# Plan 0065 P5 (ADR-0129 D2, ADR-0130 D2): authoring_host.cpp hosts the
# authoring session, executable-private like editor_attachment.cpp --
# Atlantis::RuntimeHost does not link Atlantis Authoring.
add_executable(atlantis_runtime asset_host.cpp main.cpp cli.cpp editor_attachment.cpp authoring_host.cpp
  benchmark_report.cpp benchmark_loop.cpp benchmark_variants.cpp benchmark_run.cpp
  # Plan 0060 (ADR-0119): the performance gate, executable-private like the benchmark.
  gate_canary.cpp canary_run.cpp gate_set.cpp gate_policy.cpp gate_evaluate.cpp gate_orchestrate.cpp gate_process_windows.cpp gate_store.cpp gate_applies.cpp gate_run.cpp
  scene_save_as.cpp asset_rebuild_host.cpp scene_recovery_store.cpp renderdoc_capture.cpp)

# Plan 0059 M9 (ADR-0117 D6): what the result document records about the build,
# read at configure time -- the configuration, the source revision (and whether the
# tree was dirty), and the Bistro content pin (the upstream commit the fetched
# content is pinned to, tools/content/bistro_source.provenance.txt).
execute_process(COMMAND git rev-parse --short=12 HEAD
  WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}" OUTPUT_VARIABLE ATLANTIS_GIT_REVISION_TEXT
  OUTPUT_STRIP_TRAILING_WHITESPACE ERROR_QUIET)
execute_process(COMMAND git status --porcelain --untracked-files=no
  WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}" OUTPUT_VARIABLE ATLANTIS_GIT_STATUS_TEXT
  OUTPUT_STRIP_TRAILING_WHITESPACE ERROR_QUIET)
if(ATLANTIS_GIT_STATUS_TEXT)
  set(ATLANTIS_GIT_DIRTY_VALUE 1)
else()
  set(ATLANTIS_GIT_DIRTY_VALUE 0)
endif()
set(ATLANTIS_BISTRO_CONTENT_PIN_TEXT "")
file(STRINGS "${CMAKE_SOURCE_DIR}/tools/content/bistro_source.provenance.txt" ATLANTIS_PROVENANCE_LINES
  REGEX "^source_commit: ")
if(ATLANTIS_PROVENANCE_LINES)
  string(REGEX REPLACE "^source_commit: ([0-9a-f]+).*" "\\1" ATLANTIS_BISTRO_CONTENT_PIN_TEXT "${ATLANTIS_PROVENANCE_LINES}")
endif()
set(runtime_authoring_catalog "${CMAKE_SOURCE_DIR}/assets/asset_catalog.txt")
get_property(runtime_multi_config GLOBAL PROPERTY GENERATOR_IS_MULTI_CONFIG)
set(runtime_development_dir "${CMAKE_CURRENT_BINARY_DIR}")
if(runtime_multi_config)
  string(APPEND runtime_development_dir "/$<CONFIG>")
endif()
if(ATLANTIS_saved_scene_GUID)
  get_property(runtime_authoring_catalog GLOBAL PROPERTY ATLANTIS_EFFECTIVE_CATALOG_SOURCE)
  target_compile_definitions(atlantis_runtime PRIVATE ATLANTIS_RUNTIME_SAVED_SCENE_GUID="${ATLANTIS_saved_scene_GUID}")
  add_dependencies(atlantis_runtime ${ATLANTIS_saved_scene_TARGET})
endif()
target_compile_definitions(atlantis_runtime PRIVATE
  # Plan 0060 M5: where the gate finds gate_policy.json and baselines/ unless told otherwise.
  ATLANTIS_PERFORMANCE_DIR="${CMAKE_SOURCE_DIR}/tests/performance"
  ATLANTIS_BUILD_TYPE="$<CONFIG>"
  ATLANTIS_ASSET_BUILD_CMAKE="${CMAKE_COMMAND}"
  ATLANTIS_GIT_REVISION="${ATLANTIS_GIT_REVISION_TEXT}"
  ATLANTIS_GIT_DIRTY=${ATLANTIS_GIT_DIRTY_VALUE}
  ATLANTIS_BISTRO_CONTENT_PIN="${ATLANTIS_BISTRO_CONTENT_PIN_TEXT}"
)

target_link_libraries(atlantis_runtime
  PRIVATE
    Atlantis::RuntimeHost
    # Plan 0054 P7 (ADR-0105 D3, D7): the executable hosts the CLI client
    # (`--exec`); Atlantis::RuntimeHost does not depend on it.
    Atlantis::Cli
    # Plan 0055 P1/P11 (ADR-0106 D7): the executable serves attachable clients
    # (`--listen`) with the server half of Atlantis Remote only;
    # Atlantis::RuntimeHost does not depend on Remote.
    Atlantis::RemoteServer
    # Plan 0056 P1 (ADR-0108 D1, D2): the executable hosts Atlantis Editor
    # (`--editor`); Atlantis::RuntimeHost does not depend on it.
    Atlantis::Editor
    # Plan 0065 P5 (ADR-0130 D2): the executable hosts Atlantis Authoring.
    Atlantis::Authoring
    ole32
    bcrypt
    atlantis_compiler_warnings
)

# Plan 0013 Section D9: absolute, configuration-independent build-tree
# paths, reusing the already-exported ATLANTIS_minimal_mesh_SHADER_OUTPUT_DIR
# (src/shader_system/CMakeLists.txt's atlantis_add_slang_shader_pair())
# and ATLANTIS_minimal_cube_{ARTIFACT_PATH,METADATA_PATH,TARGET}
# (src/asset_system/CMakeLists.txt's atlantis_add_static_mesh_asset())
# variables -- never a working-directory-relative path, never a
# hardcoded machine path. Plan 0015 Section D11: the three
# ATLANTIS_world_scene_* variables, same sourcing, from
# atlantis_add_scene_asset() (assets/CMakeLists.txt).
target_compile_definitions(atlantis_runtime PRIVATE
  ATLANTIS_RUNTIME_SHADER_DIR="${ATLANTIS_minimal_mesh_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_ASSET_ARTIFACT_PATH="${ATLANTIS_minimal_cube_ARTIFACT_PATH}"
  ATLANTIS_RUNTIME_ASSET_METADATA_PATH="${ATLANTIS_minimal_cube_METADATA_PATH}"
  # Plan 0047 P15 (ADR-0098 D3): scenes are selected through the one
  # assembled build catalog; each ATLANTIS_RUNTIME_*_GUID below is generated
  # from assets/asset_catalog.txt at configure time (atlantis_catalog_guid()),
  # not a second authored copy. Plan 0028 Milestone 2: the default scene is
  # integrated_showcase_demo.
  ATLANTIS_RUNTIME_ASSET_CATALOG_PATH="${ATLANTIS_ASSET_CATALOG_PATH}"
  ATLANTIS_RUNTIME_SCENE_GUID="${ATLANTIS_integrated_showcase_demo_scene_GUID}"
  # Plan 0065 P5 (ADR-0129 D3): where the authoring session finds the scene's
  # source -- the committed catalog source and the assets tree.
  ATLANTIS_RUNTIME_CATALOG_SOURCE_PATH="${runtime_authoring_catalog}"
  ATLANTIS_RUNTIME_DEVELOPMENT_DIR="${runtime_development_dir}"
  ATLANTIS_RUNTIME_ASSETS_SOURCE_DIR="${CMAKE_SOURCE_DIR}/assets"
  # Plan 0018 Section P10: the second, MaterialKind::UnlitTextured
  # built-in shader pair's own output directory -- reuses the already-
  # exported ATLANTIS_textured_quad_SHADER_OUTPUT_DIR
  # (shaders/textured_quad/CMakeLists.txt's own atlantis_add_slang_shader_pair()
  # call, now unconditional), mirroring ATLANTIS_RUNTIME_SHADER_DIR's own
  # sourcing exactly.
  ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR="${ATLANTIS_textured_quad_SHADER_OUTPUT_DIR}"
  # Plan 0019 Section P6/P11: the third, MaterialKind::LitTextured
  # built-in shader pair's own output directory -- reuses the already-
  # exported ATLANTIS_lit_textured_SHADER_OUTPUT_DIR
  # (shaders/lit_textured/CMakeLists.txt's own atlantis_add_slang_shader_pair()
  # call, unconditional), mirroring ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR's
  # own sourcing exactly.
  ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR="${ATLANTIS_lit_textured_SHADER_OUTPUT_DIR}"
  # Plan 0023 Milestone 5: the fourth, MaterialKind::PbrDirectLit
  # built-in shader pair's own output directory -- reuses the already-
  # exported ATLANTIS_pbr_direct_lit_SHADER_OUTPUT_DIR
  # (shaders/pbr_direct_lit/CMakeLists.txt's own atlantis_add_slang_shader_pair()
  # call, unconditional), mirroring ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR's
  # own sourcing exactly.
  ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR="${ATLANTIS_pbr_direct_lit_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR="${ATLANTIS_pbr_ibl_SHADER_OUTPUT_DIR}"
  # Plan 0029 Section P15: the two normal-map PBR shader pairs' own
  # output directories -- reuse the already-exported
  # ATLANTIS_pbr_direct_lit_normal_map_SHADER_OUTPUT_DIR/
  # ATLANTIS_pbr_ibl_normal_map_SHADER_OUTPUT_DIR
  # (shaders/pbr_direct_lit_normal_map/CMakeLists.txt,
  # shaders/pbr_ibl_normal_map/CMakeLists.txt, unconditional), mirroring
  # ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR/ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR's
  # own sourcing exactly.
  ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_SHADER_DIR="${ATLANTIS_pbr_direct_lit_normal_map_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_PBR_DIRECT_LIT_METALLIC_ROUGHNESS_SHADER_DIR="${ATLANTIS_pbr_direct_lit_metallic_roughness_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_METALLIC_ROUGHNESS_SHADER_DIR="${ATLANTIS_pbr_direct_lit_normal_map_metallic_roughness_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR="${ATLANTIS_pbr_ibl_normal_map_SHADER_OUTPUT_DIR}"
  # Plan 0035 Milestone 2 (ADR-0081): PbrClearcoat's own two IBL-lit
  # shader pairs' own output directories -- reuse the already-exported
  # ATLANTIS_pbr_clearcoat_ibl_SHADER_OUTPUT_DIR/
  # ATLANTIS_pbr_clearcoat_ibl_normal_map_SHADER_OUTPUT_DIR
  # (shaders/pbr_clearcoat_ibl/CMakeLists.txt,
  # shaders/pbr_clearcoat_ibl_normal_map/CMakeLists.txt, unconditional),
  # mirroring ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR's own sourcing exactly.
  ATLANTIS_RUNTIME_PBR_CLEARCOAT_IBL_SHADER_DIR="${ATLANTIS_pbr_clearcoat_ibl_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_PBR_CLEARCOAT_IBL_NORMAL_MAP_SHADER_DIR="${ATLANTIS_pbr_clearcoat_ibl_normal_map_SHADER_OUTPUT_DIR}"
  # Plan 0035 Milestone 3 (ADR-0081): PbrSheen's own two IBL-lit shader
  # pairs' own output directories -- mirrors
  # ATLANTIS_RUNTIME_PBR_CLEARCOAT_IBL_SHADER_DIR's own sourcing exactly.
  ATLANTIS_RUNTIME_PBR_SHEEN_IBL_SHADER_DIR="${ATLANTIS_pbr_sheen_ibl_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_PBR_SHEEN_IBL_NORMAL_MAP_SHADER_DIR="${ATLANTIS_pbr_sheen_ibl_normal_map_SHADER_OUTPUT_DIR}"
  # Plan 0035 Milestone 4 (ADR-0081): PbrAnisotropic's own two IBL-lit
  # shader pairs' own output directories -- mirrors
  # ATLANTIS_RUNTIME_PBR_SHEEN_IBL_SHADER_DIR's own sourcing exactly.
  ATLANTIS_RUNTIME_PBR_ANISOTROPIC_IBL_SHADER_DIR="${ATLANTIS_pbr_anisotropic_ibl_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_PBR_ANISOTROPIC_IBL_NORMAL_MAP_SHADER_DIR="${ATLANTIS_pbr_anisotropic_ibl_normal_map_SHADER_OUTPUT_DIR}"
  # Plan 0026 Milestone 3 (ADR-0071): the sky shader pair's own output
  # directory -- reuses the already-exported ATLANTIS_sky_SHADER_OUTPUT_DIR
  # (shaders/sky/CMakeLists.txt's own atlantis_add_slang_shader_pair()
  # call, unconditional), mirroring ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR's
  # own sourcing exactly.
  ATLANTIS_RUNTIME_SKY_SHADER_DIR="${ATLANTIS_sky_SHADER_OUTPUT_DIR}"
  # Plan 0027 Milestone 8 (ADR-0072 D-1): the shadow-casting shader
  # pair's own output directory -- reuses the already-exported
  # ATLANTIS_shadow_cast_SHADER_OUTPUT_DIR (shaders/shadow_cast/CMakeLists.txt's
  # own atlantis_add_slang_shader_pair() call, unconditional), mirroring
  # ATLANTIS_RUNTIME_SKY_SHADER_DIR's own sourcing exactly.
  ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR="${ATLANTIS_shadow_cast_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH="${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
  ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH="${ATLANTIS_ibl_studio_METADATA_PATH}"
  # Plan 0024 Milestone 6: the two output-transform shader pairs' own
  # output directories -- reuse the already-exported
  # ATLANTIS_output_transform_unorm_SHADER_OUTPUT_DIR/
  # ATLANTIS_output_transform_srgb_SHADER_OUTPUT_DIR
  # (shaders/output_transform_unorm/CMakeLists.txt,
  # shaders/output_transform_srgb/CMakeLists.txt, unconditional),
  # mirroring ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR's own sourcing
  # exactly.
  ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR="${ATLANTIS_output_transform_unorm_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR="${ATLANTIS_output_transform_srgb_SHADER_OUTPUT_DIR}"
  # Plan 0044 Milestone 1: the three bloom shader pairs' output directories.
  ATLANTIS_RUNTIME_BLOOM_DOWNSAMPLE_SHADER_DIR="${ATLANTIS_bloom_downsample_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_BLOOM_UPSAMPLE_SHADER_DIR="${ATLANTIS_bloom_upsample_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_BLOOM_COMPOSITE_SHADER_DIR="${ATLANTIS_bloom_composite_SHADER_OUTPUT_DIR}"
  # Plan 0056 P5/P10: the UI overlay pass's shader pair, for `--editor`.
  ATLANTIS_RUNTIME_EDITOR_UI_SHADER_DIR="${ATLANTIS_editor_ui_SHADER_OUTPUT_DIR}"
  # Plan 0066 P4 (ADR-0132 D4; J11): the Viewport overlay's three pairs, loaded
  # at the first overlay a served RuntimeControl sets.
  ATLANTIS_RUNTIME_VIEWPORT_OVERLAY_SHADER_DIR="${ATLANTIS_viewport_overlay_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_SELECTION_MASK_SHADER_DIR="${ATLANTIS_selection_mask_SHADER_OUTPUT_DIR}"
  ATLANTIS_RUNTIME_SELECTION_OUTLINE_SHADER_DIR="${ATLANTIS_selection_outline_SHADER_OUTPUT_DIR}"
  # Plan 0032 M2 (Spec 0032 Requirement 5/6): the two scenes --scene
  # can additionally select, beyond the default (ATLANTIS_RUNTIME_SCENE_*
  # above, unrenamed). Same real, already-exported CMake variables
  # atlantis_add_scene_asset() (assets/CMakeLists.txt) produces --
  # mirrors ATLANTIS_RUNTIME_SCENE_ARTIFACT_PATH's own sourcing exactly.
  ATLANTIS_RUNTIME_IBL_MATERIAL_DEMO_SCENE_GUID="${ATLANTIS_ibl_material_demo_scene_GUID}"
  ATLANTIS_RUNTIME_PBR_NORMAL_MAP_DEMO_SCENE_GUID="${ATLANTIS_pbr_normal_map_demo_scene_GUID}"
  # Plan 0035 Milestone 5 (Spec 0035 Requirement 7): the 4th --scene
  # whitelist entry's own three path macros, same sourcing shape as the
  # three above.
  ATLANTIS_RUNTIME_PBR_MATERIALS_SHOWCASE_SCENE_GUID="${ATLANTIS_pbr_materials_showcase_scene_GUID}"
)

# Guarantees the shader-compile and asset-cook targets have already run
# before this executable builds -- matching
# tests/image_regression/CMakeLists.txt's own identical pattern. Plan
# 0018 Section P10: textured_quad_shaders added alongside
# minimal_mesh_shaders, now that shaders/textured_quad is built
# unconditionally. Plan 0019 Section P6: lit_textured_shaders added the
# same way. Plan 0023 Milestone 5: pbr_direct_lit_shaders added the same
# way. Plan 0024 Milestone 6: output_transform_unorm_shaders/
# output_transform_srgb_shaders added the same way. Plan 0032 M2 (Spec
# 0032 Requirement 6): ${ATLANTIS_ibl_material_demo_scene_TARGET}/
# ${ATLANTIS_pbr_normal_map_demo_scene_TARGET} close the real,
# confirmed gap -- without them, ATLANTIS_BUILD_TESTS=OFF did not cook
# either scene atlantis_runtime can now select via --scene.
# atlantis_add_scene_asset()'s own macro already wires each scene
# target's own MESH_DEPENDENCIES/MATERIAL_DEPENDENCIES/
# TEXTURE_DEPENDENCIES internally, so no other target name needs adding.
get_property(atlantis_ssgi_shader_targets GLOBAL PROPERTY ATLANTIS_SSGI_SHADER_TARGETS)
add_dependencies(atlantis_runtime ssgi_trace_shaders ssgi_compose_shaders ${atlantis_ssgi_shader_targets})
get_property(atlantis_ao_shader_targets GLOBAL PROPERTY ATLANTIS_AO_SHADER_TARGETS)
add_dependencies(atlantis_runtime taa_resolve_shaders taa_composite_shaders depth_of_field_shaders
  ambient_occlusion_shaders ambient_occlusion_resolve_shaders ${atlantis_ao_shader_targets})
get_property(atlantis_local_shadow_shader_targets GLOBAL PROPERTY ATLANTIS_LOCAL_SHADOW_SHADER_TARGETS)
get_property(atlantis_planar_reflection_targets GLOBAL PROPERTY ATLANTIS_PLANAR_REFLECTION_SHADER_TARGETS)
add_dependencies(atlantis_runtime ${atlantis_planar_reflection_targets} local_shadow_cast_shaders ${atlantis_local_shadow_shader_targets}
  minimal_mesh_shaders textured_quad_shaders lit_textured_shaders
  pbr_direct_lit_shaders pbr_ibl_shaders pbr_ibl_occlusion_shaders pbr_ibl_occlusion_packed_shaders
  pbr_ibl_normal_map_occlusion_shaders pbr_ibl_normal_map_occlusion_packed_shaders output_transform_unorm_shaders output_transform_srgb_shaders shadow_grade_unorm_shaders shadow_grade_srgb_shaders look_lut_unorm_shaders look_lut_srgb_shaders
  shadow_look_lut_unorm_shaders shadow_look_lut_srgb_shaders sky_shaders
  shadow_cast_shaders pbr_direct_lit_normal_map_shaders pbr_ibl_normal_map_shaders
  pbr_direct_lit_metallic_roughness_shaders pbr_direct_lit_normal_map_metallic_roughness_shaders
  pbr_clearcoat_ibl_shaders pbr_clearcoat_ibl_normal_map_shaders
  pbr_sheen_ibl_shaders pbr_sheen_ibl_normal_map_shaders
  pbr_anisotropic_ibl_shaders pbr_anisotropic_ibl_normal_map_shaders
  bloom_downsample_shaders bloom_upsample_shaders bloom_composite_shaders editor_ui_shaders
  viewport_overlay_shaders selection_mask_shaders selection_outline_shaders
  ${ATLANTIS_minimal_cube_TARGET} ${ATLANTIS_integrated_showcase_demo_scene_TARGET} ${ATLANTIS_ground_plane_TARGET}
  ${ATLANTIS_ibl_studio_TARGET} ${ATLANTIS_ibl_material_demo_scene_TARGET} ${ATLANTIS_pbr_normal_map_demo_scene_TARGET}
  # Plan 0035 Milestone 5 (Spec 0035 Requirement 7): closes the same
  # real gap the comment above already discloses for the prior two
  # whitelist scenes -- without this, ATLANTIS_BUILD_TESTS=OFF would not
  # cook the 4th scene atlantis_runtime can now select via --scene.
  # (atlantis_runtime's own BootstrapConfig hardcodes a single, global
  # environment -- ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH, ibl_studio,
  # above -- shared by all four whitelisted scenes when run via this
  # executable's own interactive --scene CLI; this scene's own real,
  # golden-tested warehouse_interior environment is used by its own
  # dedicated image-regression fixture/golden-generator instead, matching
  # every other scene's identical pattern -- a pre-existing Spec 0032
  # constraint, not a gap this Milestone's own Requirement 7 scope
  # extends to fixing.)
  ${ATLANTIS_pbr_materials_showcase_scene_TARGET}
  # Plan 0047 M5: the one catalog every whitelist scene resolves through.
  atlantis_asset_catalog)

# Plan 0046 Milestone 3 (Spec 0046 Q7, Plan 0046 P10): the fifth --scene
# entry, `bistro`, compiled in only when assets/ declared the Bistro build
# step -- i.e. the fetched content was present at configure time. Plan 0047
# P15: it passes the import root's catalog GUID; main.cpp derives the scene
# GUID from it. The build step runs before this executable, like every other
# whitelisted scene.
if(DEFINED ATLANTIS_bistro_scene_TARGET)
  target_compile_definitions(atlantis_runtime PRIVATE
    ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID="${ATLANTIS_bistro_scene_IMPORT_GUID}"
    # Plan 0065 P5: the imported scene's generated source, the authoring document.
    ATLANTIS_RUNTIME_BISTRO_SCENE_SOURCE="${ATLANTIS_bistro_scene_IMPORT_DIR}/bistro/bistro.scene.txt"
  )
  add_dependencies(atlantis_runtime ${ATLANTIS_bistro_scene_TARGET})
endif()
endif()

# Plan 0034 Milestone 5 (ADR-0077/ADR-0080): atlantis_runtime_android is
# the Android peer of atlantis_runtime above -- a SHARED library
# (android.app.NativeActivity's own android:value naming requirement,
# ADR-0080), never an executable, since Android loads it as a .so via
# ANativeActivity_onCreate. Its own android_main.cpp performs asset
# extraction and android_app* injection before calling into the same
# Atlantis::RuntimeHost every platform's own entry point links; no
# BootstrapConfig path here is CMake-injected the way atlantis_runtime's
# are above, since Android's own CMake configure never runs the
# shader/asset-cooking subtree that would define those compile
# definitions (Plan 0034 Milestone 1) -- see android_main.cpp's own
# comment for the fixed, packaged-relative-path scheme this target's
# paths use instead.
if(ANDROID)
  add_library(atlantis_runtime_android SHARED android/android_main.cpp android/asset_extraction.cpp
    android/android_log_sink.cpp)

  # Plan 0034 Milestone 6 (real on-device finding): the linker only pulls
  # an object file out of a STATIC archive when something else in the
  # link already has an unresolved reference to a symbol that object
  # defines. Nothing in this repository's own code ever calls
  # ANativeActivity_onCreate() directly -- it is the one symbol the
  # Android framework finds via dlsym() at NativeActivity load time
  # (android_native_app_glue's own documented contract), so the ordinary,
  # selective link left main.c's own object out of
  # libatlantis_runtime_android.so entirely, and the framework's dlsym()
  # call failed with UnsatisfiedLinkError: undefined symbol
  # ANativeActivity_onCreate -- confirmed by a real on-device install/
  # launch attempt. --whole-archive/--no-whole-archive forces every
  # object in atlantis_android_native_app_glue's archive into the final
  # .so regardless of whether anything references it, exactly the
  # dlsym-found-not-statically-referenced case this target needs.
  # Plan 0047 P19: the packaged default scene's catalog GUID, read from the
  # committed catalog source at configure time (the same definition name
  # atlantis_runtime uses on Windows).
  atlantis_catalog_guid(android_scene_guid ROOT assets PATH scenes/integrated_showcase_demo.scene.txt)
  target_compile_definitions(atlantis_runtime_android PRIVATE ATLANTIS_RUNTIME_SCENE_GUID="${android_scene_guid}")

  target_link_libraries(atlantis_runtime_android
    PRIVATE
      Atlantis::RuntimeHost
      Atlantis::PlatformAndroidEntry
      atlantis_compiler_warnings
      -Wl,--whole-archive
      atlantis_android_native_app_glue
      -Wl,--no-whole-archive
      log
      android
  )
endif()

if(WIN32)
  target_compile_definitions(atlantis_runtime PRIVATE
    ATLANTIS_RUNTIME_BASE_COLOR_SHADER_DIR="${ATLANTIS_base_color_diagnostic_SHADER_OUTPUT_DIR}")
  target_compile_definitions(atlantis_runtime PRIVATE
    ATLANTIS_RUNTIME_NORMAL_ROUGHNESS_SHADER_DIR="${ATLANTIS_NORMAL_ROUGHNESS_SHADER_OUTPUT_DIR}")
  target_compile_definitions(atlantis_runtime PRIVATE
    ATLANTIS_RUNTIME_GLASS_OPACITY_SHADER_DIR="${ATLANTIS_glass_opacity_diagnostic_SHADER_OUTPUT_DIR}")
  target_compile_definitions(atlantis_runtime PRIVATE
    ATLANTIS_RUNTIME_METALLIC_ENVIRONMENT_SHADER_DIR="${ATLANTIS_METALLIC_ENVIRONMENT_SHADER_OUTPUT_DIR}")
  add_dependencies(atlantis_runtime ${ATLANTIS_METALLIC_ENVIRONMENT_SHADER_TARGETS}
    base_color_diagnostic_shaders glass_opacity_diagnostic_shaders
    normal_roughness_shading_normal_shaders normal_roughness_shading_normal_map_shaders
    normal_roughness_roughness_shaders normal_roughness_roughness_map_shaders)
endif()

if(WIN32 AND ATLANTIS_BUILD_TESTS AND ATLANTIS_bistro_scene_TARGET)
  get_target_property(probe_host_sources atlantis_runtime_host SOURCES)
  get_target_property(probe_host_links atlantis_runtime_host LINK_LIBRARIES)
  get_target_property(probe_host_options atlantis_runtime_host COMPILE_OPTIONS)
  list(TRANSFORM probe_host_links REPLACE "^Atlantis::Renderer$" "atlantis_renderer_opaque_probe")
  add_library(atlantis_runtime_host_opaque_probe STATIC EXCLUDE_FROM_ALL
    ${probe_host_sources} src/deferred_opaque_probe.cpp)
  target_include_directories(atlantis_runtime_host_opaque_probe PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include
    PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/../renderer/src)
  target_compile_options(atlantis_runtime_host_opaque_probe PRIVATE ${probe_host_options})
  target_link_libraries(atlantis_runtime_host_opaque_probe PUBLIC ${probe_host_links})

  get_target_property(probe_sources atlantis_runtime SOURCES)
  get_target_property(probe_links atlantis_runtime LINK_LIBRARIES)
  get_target_property(probe_definitions atlantis_runtime COMPILE_DEFINITIONS)
  list(TRANSFORM probe_links REPLACE "^Atlantis::RuntimeHost$" "atlantis_runtime_host_opaque_probe")
  add_executable(atlantis_deferred_opaque_probe EXCLUDE_FROM_ALL ${probe_sources})
  target_link_libraries(atlantis_deferred_opaque_probe PRIVATE ${probe_links})
  target_compile_definitions(atlantis_deferred_opaque_probe PRIVATE ${probe_definitions}
    ATLANTIS_OPAQUE_PROBE_SHADER_DIR="${CMAKE_BINARY_DIR}/shaders/deferred_opaque_probe")
  add_dependencies(atlantis_deferred_opaque_probe atlantis_runtime)
endif()

if(WIN32)
  include(deferred_frame_shaders.cmake)
  target_sources(atlantis_runtime_host PRIVATE src/deferred_frame.cpp)
  target_include_directories(atlantis_runtime_host PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/../renderer/src")
  target_compile_definitions(atlantis_runtime PRIVATE
    ATLANTIS_DEFERRED_SHADER_DIR="${CMAKE_BINARY_DIR}/shaders/deferred_opaque_probe")
endif()
