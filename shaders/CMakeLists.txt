# Spec 0197 / ADR 0238 D2-D3: Single declarative shader registry and portable
# shader_manifest.json generator. Replaces 30 per-directory shaders/*/CMakeLists.txt
# files, hidden recursive regex expansion in src/shader_system/CMakeLists.txt, and
# src/runtime/deferred_frame_shaders.cmake.

set(_atlantis_shader_out_root "${CMAKE_BINARY_DIR}/shaders")
set(_atlantis_shader_src_root "${CMAKE_CURRENT_SOURCE_DIR}")
set(_atlantis_common_pbr "${_atlantis_shader_src_root}/common/pbr_surface.slang")
set(_atlantis_common_gi "${_atlantis_shader_src_root}/common/diffuse_gi_output.slang")
set(_atlantis_common_directional "${_atlantis_shader_src_root}/common/directional_shadow.slang")
set(_atlantis_common_ls "${_atlantis_shader_src_root}/common/local_shadow.slang")
set(_atlantis_common_planar "${_atlantis_shader_src_root}/common/planar_reflection.slang")
set(_atlantis_common_grade "${_atlantis_shader_src_root}/common/shadow_grade.slang")
set(_atlantis_common_lut "${_atlantis_shader_src_root}/common/look_lut.slang")
set(_atlantis_common_filmic "${_atlantis_shader_src_root}/common/filmic_tonemap.slang")
set(_atlantis_common_aerial_fog "${_atlantis_shader_src_root}/common/aerial_fog.slang")
set(_atlantis_common_spot "${_atlantis_shader_src_root}/common/local_light_spot.slang")
set(_atlantis_common_wind "${_atlantis_shader_src_root}/common/vegetation_wind.slang")
set(_atlantis_common_procedural_sky "${_atlantis_shader_src_root}/common/procedural_sky.slang")
set(_atlantis_common_terrain_splat "${_atlantis_shader_src_root}/common/terrain_splat.slang")
set(_atlantis_common_terrain_splat_array "${_atlantis_shader_src_root}/common/terrain_splat_array.slang")
set(_atlantis_deferred_records "${_atlantis_shader_src_root}/deferred_opaque_probe/records.slang")

set(_atlantis_all_shader_targets "")
set(_atlantis_runtime_shader_targets "")
set(_atlantis_manifest_json_entries "")
set(_atlantis_manifest_compute_json_entries "")

# Records one shader entry into the generated shader_manifest.json and aggregate targets.
macro(_atlantis_register_manifest_entry id target_name v_spv v_refl f_spv f_refl groups_list)
  list(APPEND _atlantis_all_shader_targets "${target_name}")
  list(FIND ${groups_list} "runtime" _in_runtime)
  if(NOT _in_runtime EQUAL -1)
    list(APPEND _atlantis_runtime_shader_targets "${target_name}")
  endif()
  set(_groups_json "")
  foreach(_g IN LISTS ${groups_list})
    if(_groups_json)
      string(APPEND _groups_json ", ")
    endif()
    string(APPEND _groups_json "\"${_g}\"")
  endforeach()
  set(_entry_json
    "    {\n"
    "      \"id\": \"${id}\",\n"
    "      \"vertexSpirv\": \"${v_spv}\",\n"
    "      \"vertexReflection\": \"${v_refl}\",\n"
    "      \"fragmentSpirv\": \"${f_spv}\",\n"
    "      \"fragmentReflection\": \"${f_refl}\",\n"
    "      \"groups\": [${_groups_json}]\n"
    "    }"
  )
  string(CONCAT _entry_json ${_entry_json})
  if(_atlantis_manifest_json_entries)
    string(APPEND _atlantis_manifest_json_entries ",\n")
  endif()
  string(APPEND _atlantis_manifest_json_entries "${_entry_json}")
endmacro()

# Spec 0256 / ADR 0294: declares a standalone compute shader in shader_manifest.json's "computeEntries".
function(atlantis_declare_compute_shader)
  set(options EXCLUDE_FROM_ALL)
  set(oneValueArgs ID NAME SUBDIR SOURCE COMPUTE_ENTRY COMPUTE_BINDINGS COMPUTE_PUSH_BYTES)
  set(multiValueArgs DEFINES SOURCE_DEPENDENCY GROUPS)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  if(NOT DEFINED ARG_COMPUTE_ENTRY)
    set(ARG_COMPUTE_ENTRY "computeMain")
  endif()
  if(NOT DEFINED ARG_COMPUTE_BINDINGS)
    set(ARG_COMPUTE_BINDINGS "none")
  endif()

  set(out_dir "${_atlantis_shader_out_root}/${ARG_SUBDIR}")
  set(call_args
    NAME "${ARG_NAME}"
    SOURCE "${ARG_SOURCE}"
    COMPUTE_ENTRY "${ARG_COMPUTE_ENTRY}"
    OUTPUT_DIR "${out_dir}"
    COMPUTE_BINDINGS "${ARG_COMPUTE_BINDINGS}"
  )
  if(ARG_EXCLUDE_FROM_ALL)
    list(APPEND call_args EXCLUDE_FROM_ALL)
  endif()
  if(DEFINED ARG_COMPUTE_PUSH_BYTES)
    list(APPEND call_args COMPUTE_PUSH_BYTES "${ARG_COMPUTE_PUSH_BYTES}")
  endif()
  if(ARG_DEFINES)
    list(APPEND call_args DEFINES ${ARG_DEFINES})
  endif()
  if(ARG_SOURCE_DEPENDENCY)
    list(APPEND call_args SOURCE_DEPENDENCY ${ARG_SOURCE_DEPENDENCY})
  endif()

  atlantis_add_slang_compute_shader(${call_args})

  set(c_spv_rel "${ARG_SUBDIR}/${ARG_NAME}.comp.spv")
  set(c_refl_rel "${ARG_SUBDIR}/${ARG_NAME}.comp.refl.json")

  set(_all "${_atlantis_all_shader_targets}")
  set(_rt "${_atlantis_runtime_shader_targets}")
  set(_cjson "${_atlantis_manifest_compute_json_entries}")
  list(APPEND _all "${ARG_NAME}_shaders")
  list(FIND ARG_GROUPS "runtime" _in_runtime)
  if(NOT _in_runtime EQUAL -1)
    list(APPEND _rt "${ARG_NAME}_shaders")
  endif()
  set(_groups_json "")
  foreach(_g IN LISTS ARG_GROUPS)
    if(_groups_json)
      string(APPEND _groups_json ", ")
    endif()
    string(APPEND _groups_json "\"${_g}\"")
  endforeach()
  set(_entry_json
    "    {\n"
    "      \"id\": \"${ARG_ID}\",\n"
    "      \"computeSpirv\": \"${c_spv_rel}\",\n"
    "      \"computeReflection\": \"${c_refl_rel}\",\n"
    "      \"groups\": [${_groups_json}]\n"
    "    }"
  )
  string(CONCAT _entry_json ${_entry_json})
  if(_cjson)
    string(APPEND _cjson ",\n")
  endif()
  string(APPEND _cjson "${_entry_json}")

  set(_atlantis_all_shader_targets "${_all}" PARENT_SCOPE)
  set(_atlantis_runtime_shader_targets "${_rt}" PARENT_SCOPE)
  set(_atlantis_manifest_compute_json_entries "${_cjson}" PARENT_SCOPE)
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${out_dir}" PARENT_SCOPE)
endfunction()

# Declares a base shader pair (owns its compiled vertex + fragment SPIR-V).
function(atlantis_declare_base_shader)
  set(options EXCLUDE_FROM_ALL VERTEX_STORAGE_BUFFER)
  set(oneValueArgs ID NAME SUBDIR SOURCE VERTEX_ENTRY FRAGMENT_ENTRY
                   UNIFORM_STAGES SAMPLER_COUNT VERTEX_PUSH_BYTES FRAGMENT_PUSH_BYTES FRAGMENT_STORAGE_BUFFER_COUNT)
  set(multiValueArgs DEFINES SOURCE_DEPENDENCY GROUPS)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  if(NOT DEFINED ARG_VERTEX_ENTRY)
    set(ARG_VERTEX_ENTRY "vertexMain")
  endif()
  if(NOT DEFINED ARG_FRAGMENT_ENTRY)
    set(ARG_FRAGMENT_ENTRY "fragmentMain")
  endif()

  set(out_dir "${_atlantis_shader_out_root}/${ARG_SUBDIR}")
  set(call_args
    NAME "${ARG_NAME}"
    SOURCE "${ARG_SOURCE}"
    VERTEX_ENTRY "${ARG_VERTEX_ENTRY}"
    FRAGMENT_ENTRY "${ARG_FRAGMENT_ENTRY}"
    OUTPUT_DIR "${out_dir}"
    UNIFORM_STAGES "${ARG_UNIFORM_STAGES}"
    SAMPLER_COUNT "${ARG_SAMPLER_COUNT}"
  )
  if(ARG_EXCLUDE_FROM_ALL)
    list(APPEND call_args EXCLUDE_FROM_ALL)
  endif()
  if(ARG_VERTEX_STORAGE_BUFFER)
    list(APPEND call_args VERTEX_STORAGE_BUFFER)
  endif()
  if(DEFINED ARG_VERTEX_PUSH_BYTES)
    list(APPEND call_args VERTEX_PUSH_BYTES "${ARG_VERTEX_PUSH_BYTES}")
  endif()
  if(DEFINED ARG_FRAGMENT_PUSH_BYTES)
    list(APPEND call_args FRAGMENT_PUSH_BYTES "${ARG_FRAGMENT_PUSH_BYTES}")
  endif()
  if(DEFINED ARG_FRAGMENT_STORAGE_BUFFER_COUNT)
    list(APPEND call_args FRAGMENT_STORAGE_BUFFER_COUNT "${ARG_FRAGMENT_STORAGE_BUFFER_COUNT}")
  endif()
  if(ARG_DEFINES)
    list(APPEND call_args DEFINES ${ARG_DEFINES})
  endif()
  if(ARG_SOURCE_DEPENDENCY)
    list(APPEND call_args SOURCE_DEPENDENCY ${ARG_SOURCE_DEPENDENCY})
  endif()

  atlantis_add_slang_shader_pair(${call_args})

  set(v_spv_rel "${ARG_SUBDIR}/${ARG_NAME}.vert.spv")
  set(v_refl_rel "${ARG_SUBDIR}/${ARG_NAME}.vert.refl.json")
  set(f_spv_rel "${ARG_SUBDIR}/${ARG_NAME}.frag.spv")
  set(f_refl_rel "${ARG_SUBDIR}/${ARG_NAME}.frag.refl.json")

  set_property(GLOBAL PROPERTY "ATLANTIS_SHADER_VSPV_${ARG_ID}" "${v_spv_rel}")
  set_property(GLOBAL PROPERTY "ATLANTIS_SHADER_VREFL_${ARG_ID}" "${v_refl_rel}")
  set_property(GLOBAL PROPERTY "ATLANTIS_SHADER_VTARGET_${ARG_ID}" "${ARG_NAME}_shaders")
  set_property(GLOBAL PROPERTY "ATLANTIS_SHADER_VSOURCE_${ARG_ID}" "${ARG_SOURCE}")
  set_property(GLOBAL PROPERTY "ATLANTIS_SHADER_FSPV_${ARG_ID}" "${f_spv_rel}")
  set_property(GLOBAL PROPERTY "ATLANTIS_SHADER_FREFL_${ARG_ID}" "${f_refl_rel}")
  set_property(GLOBAL PROPERTY "ATLANTIS_SHADER_FTARGET_${ARG_ID}" "${ARG_NAME}_shaders")
  set_property(GLOBAL PROPERTY "ATLANTIS_SHADER_FSOURCE_${ARG_ID}" "${ARG_SOURCE}")

  set(_all "${_atlantis_all_shader_targets}")
  set(_rt "${_atlantis_runtime_shader_targets}")
  set(_json "${_atlantis_manifest_json_entries}")
  set(_atlantis_all_shader_targets "${_all}")
  set(_atlantis_runtime_shader_targets "${_rt}")
  set(_atlantis_manifest_json_entries "${_json}")
  _atlantis_register_manifest_entry(
    "${ARG_ID}" "${ARG_NAME}_shaders"
    "${v_spv_rel}" "${v_refl_rel}" "${f_spv_rel}" "${f_refl_rel}" ARG_GROUPS)

  set(_atlantis_all_shader_targets "${_atlantis_all_shader_targets}" PARENT_SCOPE)
  set(_atlantis_runtime_shader_targets "${_atlantis_runtime_shader_targets}" PARENT_SCOPE)
  set(_atlantis_manifest_json_entries "${_atlantis_manifest_json_entries}" PARENT_SCOPE)
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${out_dir}" PARENT_SCOPE)
endfunction()

# Spec 0247 / ADR 0288 D3: declares a vertex-only variant sharing an already-declared base fragment shader.
function(atlantis_declare_vertex_variant)
  set(options EXCLUDE_FROM_ALL VERTEX_STORAGE_BUFFER)
  set(oneValueArgs ID NAME SUBDIR SOURCE FRAGMENT_ID VERTEX_ENTRY
                   UNIFORM_STAGES SAMPLER_COUNT VERTEX_PUSH_BYTES)
  set(multiValueArgs DEFINES SOURCE_DEPENDENCY GROUPS)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  if(NOT DEFINED ARG_VERTEX_ENTRY)
    set(ARG_VERTEX_ENTRY "vertexMain")
  endif()

  get_property(f_spv_rel GLOBAL PROPERTY "ATLANTIS_SHADER_FSPV_${ARG_FRAGMENT_ID}")
  get_property(f_refl_rel GLOBAL PROPERTY "ATLANTIS_SHADER_FREFL_${ARG_FRAGMENT_ID}")
  get_property(f_target GLOBAL PROPERTY "ATLANTIS_SHADER_FTARGET_${ARG_FRAGMENT_ID}")
  get_property(f_source GLOBAL PROPERTY "ATLANTIS_SHADER_FSOURCE_${ARG_FRAGMENT_ID}")
  if(NOT f_spv_rel OR NOT f_refl_rel OR NOT f_target)
    message(FATAL_ERROR "atlantis_declare_vertex_variant(${ARG_ID}): unknown FRAGMENT_ID '${ARG_FRAGMENT_ID}'")
  endif()

  set(out_dir "${_atlantis_shader_out_root}/${ARG_SUBDIR}")
  set(call_args
    NAME "${ARG_NAME}"
    SOURCE "${ARG_SOURCE}"
    VERTEX_ENTRY "${ARG_VERTEX_ENTRY}"
    FRAGMENT_REFLECTION "${_atlantis_shader_out_root}/${f_refl_rel}"
    FRAGMENT_TARGET "${f_target}"
    FRAGMENT_SOURCE "${f_source}"
    OUTPUT_DIR "${out_dir}"
    UNIFORM_STAGES "${ARG_UNIFORM_STAGES}"
    SAMPLER_COUNT "${ARG_SAMPLER_COUNT}"
  )
  if(ARG_EXCLUDE_FROM_ALL)
    list(APPEND call_args EXCLUDE_FROM_ALL)
  endif()
  if(ARG_VERTEX_STORAGE_BUFFER)
    list(APPEND call_args VERTEX_STORAGE_BUFFER)
  endif()
  if(DEFINED ARG_VERTEX_PUSH_BYTES)
    list(APPEND call_args VERTEX_PUSH_BYTES "${ARG_VERTEX_PUSH_BYTES}")
  endif()
  if(ARG_DEFINES)
    list(APPEND call_args DEFINES ${ARG_DEFINES})
  endif()
  if(ARG_SOURCE_DEPENDENCY)
    list(APPEND call_args SOURCE_DEPENDENCY ${ARG_SOURCE_DEPENDENCY})
  endif()

  atlantis_add_slang_vertex_variant(${call_args})

  set(v_spv_rel "${ARG_SUBDIR}/${ARG_NAME}.vert.spv")
  set(v_refl_rel "${ARG_SUBDIR}/${ARG_NAME}.vert.refl.json")

  _atlantis_register_manifest_entry(
    "${ARG_ID}" "${ARG_NAME}_shaders"
    "${v_spv_rel}" "${v_refl_rel}" "${f_spv_rel}" "${f_refl_rel}" ARG_GROUPS)

  set(_atlantis_all_shader_targets "${_atlantis_all_shader_targets}" PARENT_SCOPE)
  set(_atlantis_runtime_shader_targets "${_atlantis_runtime_shader_targets}" PARENT_SCOPE)
  set(_atlantis_manifest_json_entries "${_atlantis_manifest_json_entries}" PARENT_SCOPE)
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${out_dir}" PARENT_SCOPE)
endfunction()

# Declares a fragment-only variant sharing an already-declared base vertex shader.
function(atlantis_declare_fragment_variant)
  set(options EXCLUDE_FROM_ALL)
  set(oneValueArgs ID NAME SUBDIR SOURCE VERTEX_ID FRAGMENT_ENTRY
                   UNIFORM_STAGES SAMPLER_COUNT FRAGMENT_PUSH_BYTES FRAGMENT_STORAGE_BUFFER_COUNT)
  set(multiValueArgs DEFINES SOURCE_DEPENDENCY GROUPS)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  if(NOT DEFINED ARG_FRAGMENT_ENTRY)
    set(ARG_FRAGMENT_ENTRY "fragmentMain")
  endif()

  get_property(v_spv_rel GLOBAL PROPERTY "ATLANTIS_SHADER_VSPV_${ARG_VERTEX_ID}")
  get_property(v_refl_rel GLOBAL PROPERTY "ATLANTIS_SHADER_VREFL_${ARG_VERTEX_ID}")
  get_property(v_target GLOBAL PROPERTY "ATLANTIS_SHADER_VTARGET_${ARG_VERTEX_ID}")
  get_property(v_source GLOBAL PROPERTY "ATLANTIS_SHADER_VSOURCE_${ARG_VERTEX_ID}")
  if(NOT v_spv_rel OR NOT v_refl_rel OR NOT v_target)
    message(FATAL_ERROR "atlantis_declare_fragment_variant(${ARG_ID}): unknown VERTEX_ID '${ARG_VERTEX_ID}'")
  endif()

  set(out_dir "${_atlantis_shader_out_root}/${ARG_SUBDIR}")
  set(call_args
    NAME "${ARG_NAME}"
    SOURCE "${ARG_SOURCE}"
    FRAGMENT_ENTRY "${ARG_FRAGMENT_ENTRY}"
    VERTEX_REFLECTION "${_atlantis_shader_out_root}/${v_refl_rel}"
    VERTEX_TARGET "${v_target}"
    VERTEX_SOURCE "${v_source}"
    OUTPUT_DIR "${out_dir}"
    UNIFORM_STAGES "${ARG_UNIFORM_STAGES}"
    SAMPLER_COUNT "${ARG_SAMPLER_COUNT}"
  )
  if(ARG_EXCLUDE_FROM_ALL)
    list(APPEND call_args EXCLUDE_FROM_ALL)
  endif()
  if(DEFINED ARG_FRAGMENT_PUSH_BYTES)
    list(APPEND call_args FRAGMENT_PUSH_BYTES "${ARG_FRAGMENT_PUSH_BYTES}")
  endif()
  if(DEFINED ARG_FRAGMENT_STORAGE_BUFFER_COUNT)
    list(APPEND call_args FRAGMENT_STORAGE_BUFFER_COUNT "${ARG_FRAGMENT_STORAGE_BUFFER_COUNT}")
  endif()
  if(ARG_DEFINES)
    list(APPEND call_args DEFINES ${ARG_DEFINES})
  endif()
  if(ARG_SOURCE_DEPENDENCY)
    list(APPEND call_args SOURCE_DEPENDENCY ${ARG_SOURCE_DEPENDENCY})
  endif()

  atlantis_add_slang_fragment_variant(${call_args})

  set(f_spv_rel "${ARG_SUBDIR}/${ARG_NAME}.frag.spv")
  set(f_refl_rel "${ARG_SUBDIR}/${ARG_NAME}.frag.refl.json")

  _atlantis_register_manifest_entry(
    "${ARG_ID}" "${ARG_NAME}_shaders"
    "${v_spv_rel}" "${v_refl_rel}" "${f_spv_rel}" "${f_refl_rel}" ARG_GROUPS)

  set(_atlantis_all_shader_targets "${_atlantis_all_shader_targets}" PARENT_SCOPE)
  set(_atlantis_runtime_shader_targets "${_atlantis_runtime_shader_targets}" PARENT_SCOPE)
  set(_atlantis_manifest_json_entries "${_atlantis_manifest_json_entries}" PARENT_SCOPE)
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${out_dir}" PARENT_SCOPE)
endfunction()

# Spec 0247 / ADR 0288 D3: declares a vertex-only variant sharing an already-declared base fragment shader.
function(atlantis_declare_vertex_variant)
  set(options EXCLUDE_FROM_ALL VERTEX_STORAGE_BUFFER)
  set(oneValueArgs ID NAME SUBDIR SOURCE FRAGMENT_ID VERTEX_ENTRY
                   UNIFORM_STAGES SAMPLER_COUNT VERTEX_PUSH_BYTES)
  set(multiValueArgs DEFINES SOURCE_DEPENDENCY GROUPS)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  if(NOT DEFINED ARG_VERTEX_ENTRY)
    set(ARG_VERTEX_ENTRY "vertexMain")
  endif()

  get_property(f_spv_rel GLOBAL PROPERTY "ATLANTIS_SHADER_FSPV_${ARG_FRAGMENT_ID}")
  get_property(f_refl_rel GLOBAL PROPERTY "ATLANTIS_SHADER_FREFL_${ARG_FRAGMENT_ID}")
  get_property(f_target GLOBAL PROPERTY "ATLANTIS_SHADER_FTARGET_${ARG_FRAGMENT_ID}")
  get_property(f_source GLOBAL PROPERTY "ATLANTIS_SHADER_FSOURCE_${ARG_FRAGMENT_ID}")
  if(NOT f_spv_rel OR NOT f_refl_rel OR NOT f_target)
    message(FATAL_ERROR "atlantis_declare_vertex_variant(${ARG_ID}): unknown FRAGMENT_ID '${ARG_FRAGMENT_ID}'")
  endif()

  set(out_dir "${_atlantis_shader_out_root}/${ARG_SUBDIR}")
  set(call_args
    NAME "${ARG_NAME}"
    SOURCE "${ARG_SOURCE}"
    VERTEX_ENTRY "${ARG_VERTEX_ENTRY}"
    FRAGMENT_REFLECTION "${_atlantis_shader_out_root}/${f_refl_rel}"
    FRAGMENT_TARGET "${f_target}"
    FRAGMENT_SOURCE "${f_source}"
    OUTPUT_DIR "${out_dir}"
    UNIFORM_STAGES "${ARG_UNIFORM_STAGES}"
    SAMPLER_COUNT "${ARG_SAMPLER_COUNT}"
  )
  if(ARG_EXCLUDE_FROM_ALL)
    list(APPEND call_args EXCLUDE_FROM_ALL)
  endif()
  if(ARG_VERTEX_STORAGE_BUFFER)
    list(APPEND call_args VERTEX_STORAGE_BUFFER)
  endif()
  if(DEFINED ARG_VERTEX_PUSH_BYTES)
    list(APPEND call_args VERTEX_PUSH_BYTES "${ARG_VERTEX_PUSH_BYTES}")
  endif()
  if(ARG_DEFINES)
    list(APPEND call_args DEFINES ${ARG_DEFINES})
  endif()
  if(ARG_SOURCE_DEPENDENCY)
    list(APPEND call_args SOURCE_DEPENDENCY ${ARG_SOURCE_DEPENDENCY})
  endif()

  atlantis_add_slang_vertex_variant(${call_args})

  set(v_spv_rel "${ARG_SUBDIR}/${ARG_NAME}.vert.spv")
  set(v_refl_rel "${ARG_SUBDIR}/${ARG_NAME}.vert.refl.json")

  _atlantis_register_manifest_entry(
    "${ARG_ID}" "${ARG_NAME}_shaders"
    "${v_spv_rel}" "${v_refl_rel}" "${f_spv_rel}" "${f_refl_rel}" ARG_GROUPS)

  set(_atlantis_all_shader_targets "${_atlantis_all_shader_targets}" PARENT_SCOPE)
  set(_atlantis_runtime_shader_targets "${_atlantis_runtime_shader_targets}" PARENT_SCOPE)
  set(_atlantis_manifest_json_entries "${_atlantis_manifest_json_entries}" PARENT_SCOPE)
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${out_dir}" PARENT_SCOPE)
endfunction()

# =============================================================================
# 1. Core Material & Scene Base Pairs (compile vertex + fragment once)
# =============================================================================

atlantis_declare_base_shader(
  ID minimal_mesh NAME minimal_mesh SUBDIR minimal_renderer
  SOURCE "${_atlantis_shader_src_root}/minimal_renderer/minimal_mesh.slang"
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 64
  SOURCE_DEPENDENCY "${_atlantis_common_gi}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID textured_quad NAME textured_quad SUBDIR textured_quad
  SOURCE "${_atlantis_shader_src_root}/textured_quad/textured_quad.slang"
  UNIFORM_STAGES vertex SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 64
  SOURCE_DEPENDENCY "${_atlantis_common_gi}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID lit_textured NAME lit_textured SUBDIR lit_textured
  SOURCE "${_atlantis_shader_src_root}/lit_textured/lit_textured.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 64
  SOURCE_DEPENDENCY "${_atlantis_common_gi}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID pbr_direct_lit NAME pbr_direct_lit SUBDIR pbr_direct_lit
  SOURCE "${_atlantis_shader_src_root}/pbr_direct_lit/pbr_direct_lit.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 3 VERTEX_PUSH_BYTES 128 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID pbr_direct_lit_normal_map NAME pbr_direct_lit_normal_map SUBDIR pbr_direct_lit_normal_map
  SOURCE "${_atlantis_shader_src_root}/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 4 VERTEX_PUSH_BYTES 128 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID pbr_ibl NAME pbr_ibl SUBDIR pbr_ibl
  SOURCE "${_atlantis_shader_src_root}/pbr_ibl/pbr_ibl.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 5 VERTEX_PUSH_BYTES 128 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID pbr_ibl_normal_map NAME pbr_ibl_normal_map SUBDIR pbr_ibl_normal_map
  SOURCE "${_atlantis_shader_src_root}/pbr_ibl_normal_map/pbr_ibl_normal_map.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 6 VERTEX_PUSH_BYTES 128 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

foreach(brdf IN ITEMS clearcoat sheen anisotropic)
  set(push_bytes 112)
  if(brdf STREQUAL "sheen")
    set(push_bytes 128)
  endif()
  atlantis_declare_base_shader(
    ID "pbr_${brdf}_ibl" NAME "pbr_${brdf}_ibl" SUBDIR "pbr_${brdf}_ibl"
    SOURCE "${_atlantis_shader_src_root}/pbr_${brdf}_ibl/pbr_${brdf}_ibl.slang"
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 4 VERTEX_PUSH_BYTES ${push_bytes} FRAGMENT_PUSH_BYTES ${push_bytes}
    SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
    GROUPS core runtime android
  )
  atlantis_declare_base_shader(
    ID "pbr_${brdf}_ibl_normal_map" NAME "pbr_${brdf}_ibl_normal_map" SUBDIR "pbr_${brdf}_ibl_normal_map"
    SOURCE "${_atlantis_shader_src_root}/pbr_${brdf}_ibl_normal_map/pbr_${brdf}_ibl_normal_map.slang"
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 5 VERTEX_PUSH_BYTES ${push_bytes} FRAGMENT_PUSH_BYTES ${push_bytes}
    SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
    GROUPS core runtime android
  )
endforeach()

# Spec 0313 / ADR 0347: 4-layer height-blended terrain splatting (Forward IBL + DirectLit; Android-compatible).
atlantis_declare_base_shader(
  ID pbr_terrain_splat_ibl NAME pbr_terrain_splat_ibl SUBDIR pbr_terrain_splat
  SOURCE "${_atlantis_shader_src_root}/pbr_terrain_splat/pbr_terrain_splat.slang"
  DEFINES ATLANTIS_TERRAIN_IBL=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 8 VERTEX_PUSH_BYTES 128 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_common_directional}"
    "${_atlantis_common_pbr}"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
    "${_atlantis_common_procedural_sky}"
    "${_atlantis_common_terrain_splat}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID pbr_terrain_splat_direct_lit NAME pbr_terrain_splat_direct_lit SUBDIR pbr_terrain_splat
  SOURCE "${_atlantis_shader_src_root}/pbr_terrain_splat/pbr_terrain_splat.slang"
  VERTEX_ID pbr_terrain_splat_ibl
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 6 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_common_directional}"
    "${_atlantis_common_pbr}"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
    "${_atlantis_common_procedural_sky}"
    "${_atlantis_common_terrain_splat}"
  GROUPS core runtime android
)

# Spec 0336 / ADR 0370: 8-layer Texture2DArray terrain splatting (Forward IBL 9-sampler + DirectLit 7-sampler).
atlantis_declare_base_shader(
  ID pbr_terrain_splat_array_ibl NAME pbr_terrain_splat_array_ibl SUBDIR pbr_terrain_splat_array
  SOURCE "${_atlantis_shader_src_root}/pbr_terrain_splat_array/pbr_terrain_splat_array.slang"
  DEFINES ATLANTIS_TERRAIN_IBL=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 9 VERTEX_PUSH_BYTES 128 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_common_directional}"
    "${_atlantis_common_pbr}"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
    "${_atlantis_common_procedural_sky}"
    "${_atlantis_common_terrain_splat_array}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID pbr_terrain_splat_array_direct_lit NAME pbr_terrain_splat_array_direct_lit SUBDIR pbr_terrain_splat_array
  SOURCE "${_atlantis_shader_src_root}/pbr_terrain_splat_array/pbr_terrain_splat_array.slang"
  VERTEX_ID pbr_terrain_splat_array_ibl
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 7 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_common_directional}"
    "${_atlantis_common_pbr}"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
    "${_atlantis_common_procedural_sky}"
    "${_atlantis_common_terrain_splat_array}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID sky NAME sky SUBDIR sky
  SOURCE "${_atlantis_shader_src_root}/sky/sky.slang"
  UNIFORM_STAGES fragment SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 0
  SOURCE_DEPENDENCY "${_atlantis_common_gi}"
  GROUPS core runtime android
)

# Spec 0356 / ADR 0390: Fragment-only Forward/Android procedural physical sky + drifting cloud dome.
atlantis_declare_fragment_variant(
  ID sky/procedural_sky NAME procedural_sky SUBDIR sky
  SOURCE "${_atlantis_shader_src_root}/sky/procedural_sky.slang"
  VERTEX_ID sky
  UNIFORM_STAGES fragment SAMPLER_COUNT 0
  SOURCE_DEPENDENCY
    "${_atlantis_common_gi}"
    "${_atlantis_common_procedural_sky}"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID shadow_cast NAME shadow_cast SUBDIR shadow_cast
  SOURCE "${_atlantis_shader_src_root}/shadow_cast/shadow_cast.slang"
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 64
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID local_shadow/cast NAME local_shadow_cast SUBDIR local_shadow
  SOURCE "${_atlantis_shader_src_root}/shadow_cast/local_shadow_cast.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 64
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID shadow_cast/mask NAME shadow_cast_mask SUBDIR shadow_cast
  SOURCE "${_atlantis_shader_src_root}/shadow_cast/shadow_cast_mask.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 80 FRAGMENT_PUSH_BYTES 80
  GROUPS core runtime android
)

# Spec 0274 / ADR 0311 D1: depth-projected ground decals (OBB back-face instanced pass).
atlantis_declare_base_shader(
  ID projected_decal NAME projected_decal SUBDIR projected_decal
  SOURCE "${_atlantis_shader_src_root}/projected_decal/projected_decal.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 2
  VERTEX_PUSH_BYTES 80 FRAGMENT_PUSH_BYTES 80
  VERTEX_STORAGE_BUFFER FRAGMENT_STORAGE_BUFFER_COUNT 1
  SOURCE_DEPENDENCY "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang" "${_atlantis_shader_src_root}/common/decal_shapes.slang" "${_atlantis_common_spot}" "${_atlantis_common_wind}"
  GROUPS core runtime android
)

# Spec 0281 / ADR 0318 D1; Spec 0314 / ADR 0348: depth-absorbing, refracting, SSR + IBL reflecting water surface pass.
atlantis_declare_base_shader(
  ID water_surface NAME water_surface SUBDIR water_surface
  SOURCE "${_atlantis_shader_src_root}/water_surface/water_surface.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 6
  VERTEX_PUSH_BYTES 96 FRAGMENT_PUSH_BYTES 96
  VERTEX_STORAGE_BUFFER FRAGMENT_STORAGE_BUFFER_COUNT 1
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
    "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

# Spec 0291 / Spec 0292 / ADR 0327-0328: hardware-instanced 3D VFX sprite particles (Billboard & StretchedBillboard).
atlantis_declare_base_shader(
  ID vfx_particle NAME vfx_particle SUBDIR vfx_particle
  SOURCE "${_atlantis_shader_src_root}/vfx_particle/vfx_particle.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1
  VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
    "${_atlantis_shader_src_root}/vfx_common/vfx_lighting.slang"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
  GROUPS core runtime android
)

# Spec 0292 / Spec 0293 / ADR 0328-0329: depth-faded soft 3D VFX sprite particles (sampling scene opaque depth).
atlantis_declare_base_shader(
  ID vfx_particle_soft NAME vfx_particle_soft SUBDIR vfx_particle_soft
  SOURCE "${_atlantis_shader_src_root}/vfx_particle_soft/vfx_particle_soft.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 2
  VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
    "${_atlantis_shader_src_root}/vfx_common/vfx_lighting.slang"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
  GROUPS core runtime android
)

# Spec 0292 / Spec 0293 / ADR 0328-0329: CPU-tessellated camera-facing VFX Ribbon / Trail (hard & soft depth-faded).
atlantis_declare_base_shader(
  ID vfx_ribbon NAME vfx_ribbon SUBDIR vfx_ribbon
  SOURCE "${_atlantis_shader_src_root}/vfx_ribbon/vfx_ribbon.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1
  VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
    "${_atlantis_shader_src_root}/vfx_common/vfx_lighting.slang"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID vfx_ribbon_soft NAME vfx_ribbon_soft SUBDIR vfx_ribbon_soft
  SOURCE "${_atlantis_shader_src_root}/vfx_ribbon_soft/vfx_ribbon_soft.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 2
  VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
    "${_atlantis_shader_src_root}/vfx_common/vfx_lighting.slang"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
  GROUPS core runtime android
)

# Spec 0294 / Spec 0295 / ADR 0330-0331: hardware-instanced 3D VFX mesh particles (procedural & custom StaticMesh).
atlantis_declare_base_shader(
  ID vfx_mesh NAME vfx_mesh SUBDIR vfx_mesh
  SOURCE "${_atlantis_shader_src_root}/vfx_mesh/vfx_mesh.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1
  VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
    "${_atlantis_shader_src_root}/vfx_common/vfx_lighting.slang"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
  GROUPS core runtime android
)

# Spec 0295 / ADR 0331 D2: GPU compute SSBO-driven instanced 3D VFX sprite particles (vertex RO SSBO at binding 9).
atlantis_declare_base_shader(
  ID vfx_gpu_particle NAME vfx_gpu_particle SUBDIR vfx_gpu
  SOURCE "${_atlantis_shader_src_root}/vfx_gpu/vfx_gpu_particle.slang"
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1
  VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  VERTEX_STORAGE_BUFFER
  SOURCE_DEPENDENCY
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
    "${_atlantis_shader_src_root}/vfx_common/vfx_lighting.slang"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
  GROUPS core runtime
)

# Spec 0247 / ADR 0288 D3: 7 canonical vertex-only hardware-instanced static-mesh shaders.
set(_atlantis_instanced_geometry_src "${_atlantis_shader_src_root}/instanced/instanced_geometry.slang")
set(_atlantis_instanced_shadow_src "${_atlantis_shader_src_root}/instanced/instanced_shadow.slang")

atlantis_declare_vertex_variant(
  ID instanced/minimal_mesh NAME instanced_minimal_mesh SUBDIR instanced
  SOURCE "${_atlantis_instanced_geometry_src}" VERTEX_ENTRY minimalMeshVertexMain
  FRAGMENT_ID minimal_mesh
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 0
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID instanced/unlit_textured NAME instanced_unlit_textured SUBDIR instanced
  SOURCE "${_atlantis_instanced_geometry_src}" VERTEX_ENTRY unlitTexturedVertexMain
  FRAGMENT_ID textured_quad
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 0
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID instanced/lit_pbr NAME instanced_lit_pbr SUBDIR instanced
  SOURCE "${_atlantis_instanced_geometry_src}" VERTEX_ENTRY litPbrVertexMain
  FRAGMENT_ID pbr_ibl
  DEFINES ATLANTIS_INSTANCED_WIND_PUSH=1
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang" "${_atlantis_shader_src_root}/common/decal_shapes.slang" "${_atlantis_common_spot}" "${_atlantis_common_wind}"
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID instanced/lit_pbr_normal_map NAME instanced_lit_pbr_normal_map SUBDIR instanced
  SOURCE "${_atlantis_instanced_geometry_src}" VERTEX_ENTRY litPbrNormalMapVertexMain
  FRAGMENT_ID pbr_ibl_normal_map
  DEFINES ATLANTIS_INSTANCED_WIND_PUSH=1
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang" "${_atlantis_shader_src_root}/common/decal_shapes.slang" "${_atlantis_common_spot}" "${_atlantis_common_wind}"
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID instanced/shadow_cast NAME instanced_shadow_cast SUBDIR instanced
  SOURCE "${_atlantis_instanced_shadow_src}"
  FRAGMENT_ID shadow_cast
  DEFINES ATLANTIS_INSTANCED_SHADOW_UBO=1
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 0
  SOURCE_DEPENDENCY "${_atlantis_common_wind}"
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID instanced/shadow_cast_clip NAME instanced_shadow_cast_clip SUBDIR instanced
  SOURCE "${_atlantis_instanced_shadow_src}"
  FRAGMENT_ID local_shadow/cast
  DEFINES ATLANTIS_INSTANCED_SHADOW_CLIP=1
  UNIFORM_STAGES none SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 112
  SOURCE_DEPENDENCY "${_atlantis_common_wind}"
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID instanced/shadow_cast_mask NAME instanced_shadow_cast_mask SUBDIR instanced
  SOURCE "${_atlantis_instanced_shadow_src}"
  FRAGMENT_ID shadow_cast/mask
  DEFINES ATLANTIS_INSTANCED_SHADOW_MASK=1
  UNIFORM_STAGES none SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 112
  SOURCE_DEPENDENCY "${_atlantis_common_wind}"
  GROUPS core runtime android
)

# Spec 0251 / ADR 0291 D3: 7 canonical GPU-skinned instanced vertex-only variants
# reusing unmodified canonical fragment shaders (zero .frag.spv duplication).
set(_atlantis_skinned_geometry_src "${_atlantis_shader_src_root}/skinned/skinned_geometry.slang")
set(_atlantis_skinned_shadow_src "${_atlantis_shader_src_root}/skinned/skinned_shadow.slang")

atlantis_declare_vertex_variant(
  ID skinned/minimal_mesh NAME skinned_minimal_mesh SUBDIR skinned
  SOURCE "${_atlantis_skinned_geometry_src}" VERTEX_ENTRY minimalMeshVertexMain
  FRAGMENT_ID minimal_mesh
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 0 VERTEX_STORAGE_BUFFER
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID skinned/unlit_textured NAME skinned_unlit_textured SUBDIR skinned
  SOURCE "${_atlantis_skinned_geometry_src}" VERTEX_ENTRY unlitTexturedVertexMain
  FRAGMENT_ID textured_quad
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 0 VERTEX_STORAGE_BUFFER
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID skinned/lit_pbr NAME skinned_lit_pbr SUBDIR skinned
  SOURCE "${_atlantis_skinned_geometry_src}" VERTEX_ENTRY litPbrVertexMain
  FRAGMENT_ID pbr_ibl
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 0 VERTEX_STORAGE_BUFFER
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID skinned/lit_pbr_normal_map NAME skinned_lit_pbr_normal_map SUBDIR skinned
  SOURCE "${_atlantis_skinned_geometry_src}" VERTEX_ENTRY litPbrNormalMapVertexMain
  FRAGMENT_ID pbr_ibl_normal_map
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 0 VERTEX_STORAGE_BUFFER
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID skinned/shadow_cast NAME skinned_shadow_cast SUBDIR skinned
  SOURCE "${_atlantis_skinned_shadow_src}"
  FRAGMENT_ID shadow_cast
  DEFINES ATLANTIS_SKINNED_SHADOW_UBO=1
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 0 VERTEX_STORAGE_BUFFER
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID skinned/shadow_cast_clip NAME skinned_shadow_cast_clip SUBDIR skinned
  SOURCE "${_atlantis_skinned_shadow_src}"
  FRAGMENT_ID local_shadow/cast
  DEFINES ATLANTIS_SKINNED_SHADOW_CLIP=1
  UNIFORM_STAGES none SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 64 VERTEX_STORAGE_BUFFER
  GROUPS core runtime android
)

atlantis_declare_vertex_variant(
  ID skinned/shadow_cast_mask NAME skinned_shadow_cast_mask SUBDIR skinned
  SOURCE "${_atlantis_skinned_shadow_src}"
  FRAGMENT_ID shadow_cast/mask
  DEFINES ATLANTIS_SKINNED_SHADOW_MASK=1
  UNIFORM_STAGES none SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 80 VERTEX_STORAGE_BUFFER
  GROUPS core runtime android
)

# =============================================================================
# 2. Output Transform (unified source + specialization constants) & Post / UI
# =============================================================================

set(_atlantis_output_transform_src "${_atlantis_shader_src_root}/output_transform/output_transform.slang")

atlantis_declare_base_shader(
  ID output_transform_unorm NAME output_transform_unorm SUBDIR output_transform_unorm
  SOURCE "${_atlantis_output_transform_src}"
  DEFINES ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT=1
  UNIFORM_STAGES none SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID output_transform_srgb NAME output_transform_srgb SUBDIR output_transform_srgb
  SOURCE "${_atlantis_output_transform_src}"
  DEFINES ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT=0
  UNIFORM_STAGES none SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID output_transform_shadow_grade NAME output_transform_shadow_grade SUBDIR output_transform
  SOURCE "${_atlantis_output_transform_src}"
  VERTEX_ID output_transform_unorm
  DEFINES ATLANTIS_SHADOW_GRADE=1
  UNIFORM_STAGES none SAMPLER_COUNT 1 FRAGMENT_PUSH_BYTES 44
  SOURCE_DEPENDENCY "${_atlantis_common_grade}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID output_transform_look_lut NAME output_transform_look_lut SUBDIR output_transform
  SOURCE "${_atlantis_output_transform_src}"
  VERTEX_ID output_transform_unorm
  DEFINES ATLANTIS_LOOK_LUT=1
  UNIFORM_STAGES none SAMPLER_COUNT 2 FRAGMENT_PUSH_BYTES 48
  SOURCE_DEPENDENCY "${_atlantis_common_grade}" "${_atlantis_common_lut}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID output_transform_filmic NAME output_transform_filmic SUBDIR output_transform
  SOURCE "${_atlantis_output_transform_src}"
  VERTEX_ID output_transform_unorm
  DEFINES ATLANTIS_FILMIC_GRADE=1
  UNIFORM_STAGES none SAMPLER_COUNT 2 FRAGMENT_PUSH_BYTES 112
  SOURCE_DEPENDENCY "${_atlantis_common_grade}" "${_atlantis_common_lut}" "${_atlantis_common_filmic}"
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID bloom_downsample NAME bloom_downsample SUBDIR bloom_downsample
  SOURCE "${_atlantis_shader_src_root}/bloom_downsample/bloom_downsample.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 16 FRAGMENT_PUSH_BYTES 16
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID bloom_upsample NAME bloom_upsample SUBDIR bloom_upsample
  SOURCE "${_atlantis_shader_src_root}/bloom_upsample/bloom_upsample.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 2 VERTEX_PUSH_BYTES 16 FRAGMENT_PUSH_BYTES 16
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID bloom_composite NAME bloom_composite SUBDIR bloom_composite
  SOURCE "${_atlantis_shader_src_root}/bloom_composite/bloom_composite.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 2 VERTEX_PUSH_BYTES 16 FRAGMENT_PUSH_BYTES 16
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID editor_ui NAME editor_ui SUBDIR editor_ui
  SOURCE "${_atlantis_shader_src_root}/editor_ui/editor_ui.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 2 VERTEX_PUSH_BYTES 16 FRAGMENT_PUSH_BYTES 16
  GROUPS core runtime
)

atlantis_declare_base_shader(
  ID ui_batch NAME ui_batch SUBDIR ui_batch
  SOURCE "${_atlantis_shader_src_root}/ui_batch/ui_batch.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 8 VERTEX_PUSH_BYTES 16 FRAGMENT_PUSH_BYTES 16
  GROUPS core runtime android
)

atlantis_declare_base_shader(
  ID viewport_overlay NAME viewport_overlay SUBDIR viewport_overlay
  SOURCE "${_atlantis_shader_src_root}/viewport_overlay/viewport_overlay.slang"
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 16
  GROUPS core runtime
)

atlantis_declare_base_shader(
  ID selection_mask NAME selection_mask SUBDIR selection_mask
  SOURCE "${_atlantis_shader_src_root}/selection_mask/selection_mask.slang"
  UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 64
  GROUPS core runtime
)

atlantis_declare_base_shader(
  ID selection_outline NAME selection_outline SUBDIR selection_outline
  SOURCE "${_atlantis_shader_src_root}/selection_outline/selection_outline.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32
  GROUPS core runtime
)

# Fullscreen position-only vertex owner (shared by AO resolve, TAA resolve, DoF,
# SSGI trace/compose, Deferred resolve, Deferred SSGI).
atlantis_declare_base_shader(
  ID ambient_occlusion/ao NAME ambient_occlusion SUBDIR ambient_occlusion
  SOURCE "${_atlantis_shader_src_root}/ambient_occlusion/ambient_occlusion.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 48 FRAGMENT_PUSH_BYTES 48
  GROUPS core runtime
)

atlantis_declare_fragment_variant(
  ID ambient_occlusion/resolve NAME ambient_occlusion_resolve SUBDIR ambient_occlusion
  SOURCE "${_atlantis_shader_src_root}/ambient_occlusion/ambient_occlusion_resolve.slang"
  VERTEX_ID ambient_occlusion/ao
  UNIFORM_STAGES none SAMPLER_COUNT 2 FRAGMENT_PUSH_BYTES 48
  SOURCE_DEPENDENCY "${_atlantis_shader_src_root}/ambient_occlusion/ambient_occlusion.slang"
  GROUPS core runtime
)

atlantis_declare_base_shader(
  ID temporal_antialiasing/composite NAME taa_composite SUBDIR temporal_antialiasing
  SOURCE "${_atlantis_shader_src_root}/temporal_antialiasing/taa_composite.slang"
  UNIFORM_STAGES none SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 0
  GROUPS core runtime
)

atlantis_declare_fragment_variant(
  ID temporal_antialiasing/resolve NAME taa_resolve SUBDIR temporal_antialiasing
  SOURCE "${_atlantis_shader_src_root}/temporal_antialiasing/taa_resolve.slang"
  VERTEX_ID ambient_occlusion/ao
  UNIFORM_STAGES none SAMPLER_COUNT 4 FRAGMENT_PUSH_BYTES 112
  GROUPS core runtime
)

atlantis_declare_fragment_variant(
  ID depth_of_field NAME depth_of_field SUBDIR depth_of_field
  SOURCE "${_atlantis_shader_src_root}/depth_of_field/depth_of_field.slang"
  VERTEX_ID ambient_occlusion/ao
  UNIFORM_STAGES none SAMPLER_COUNT 2 FRAGMENT_PUSH_BYTES 48
  GROUPS core runtime
)

atlantis_declare_fragment_variant(
  ID ssgi/trace NAME ssgi_trace SUBDIR screen_space_diffuse_gi
  SOURCE "${_atlantis_shader_src_root}/screen_space_diffuse_gi/ssgi_trace.slang"
  VERTEX_ID ambient_occlusion/ao
  UNIFORM_STAGES none SAMPLER_COUNT 3 FRAGMENT_PUSH_BYTES 48
  SOURCE_DEPENDENCY "${_atlantis_shader_src_root}/screen_space_diffuse_gi/ssgi_common.slang"
  GROUPS core runtime
)

atlantis_declare_fragment_variant(
  ID ssgi/compose NAME ssgi_compose SUBDIR screen_space_diffuse_gi
  SOURCE "${_atlantis_shader_src_root}/screen_space_diffuse_gi/ssgi_compose.slang"
  VERTEX_ID ambient_occlusion/ao
  UNIFORM_STAGES none SAMPLER_COUNT 4 FRAGMENT_PUSH_BYTES 48
  SOURCE_DEPENDENCY "${_atlantis_shader_src_root}/screen_space_diffuse_gi/ssgi_common.slang"
  GROUPS core runtime
)

# =============================================================================
# 3. PBR Packed Metallic-Roughness & Occlusion Fragment Variants (native -D)
# =============================================================================

atlantis_declare_fragment_variant(
  ID pbr_direct_lit_metallic_roughness NAME pbr_direct_lit_metallic_roughness
  SUBDIR pbr_direct_lit_metallic_roughness
  SOURCE "${_atlantis_shader_src_root}/pbr_direct_lit/pbr_direct_lit.slang"
  VERTEX_ID pbr_direct_lit
  DEFINES ATLANTIS_METALLIC_ROUGHNESS=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 4 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID pbr_direct_lit_normal_map_metallic_roughness NAME pbr_direct_lit_normal_map_metallic_roughness
  SUBDIR pbr_direct_lit_normal_map_metallic_roughness
  SOURCE "${_atlantis_shader_src_root}/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang"
  VERTEX_ID pbr_direct_lit_normal_map
  DEFINES ATLANTIS_METALLIC_ROUGHNESS=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 5 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID pbr_ibl_occlusion NAME pbr_ibl_occlusion SUBDIR pbr_ibl
  SOURCE "${_atlantis_shader_src_root}/pbr_ibl/pbr_ibl.slang"
  VERTEX_ID pbr_ibl
  DEFINES ATLANTIS_OCCLUSION=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 6 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID pbr_ibl_occlusion_packed NAME pbr_ibl_occlusion_packed SUBDIR pbr_ibl
  SOURCE "${_atlantis_shader_src_root}/pbr_ibl/pbr_ibl.slang"
  VERTEX_ID pbr_ibl
  DEFINES ATLANTIS_OCCLUSION=1 ATLANTIS_METALLIC_ROUGHNESS=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 7 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID pbr_ibl_normal_map_occlusion NAME pbr_ibl_normal_map_occlusion SUBDIR pbr_ibl_normal_map
  SOURCE "${_atlantis_shader_src_root}/pbr_ibl_normal_map/pbr_ibl_normal_map.slang"
  VERTEX_ID pbr_ibl_normal_map
  DEFINES ATLANTIS_OCCLUSION=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 7 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

atlantis_declare_fragment_variant(
  ID pbr_ibl_normal_map_occlusion_packed NAME pbr_ibl_normal_map_occlusion_packed SUBDIR pbr_ibl_normal_map
  SOURCE "${_atlantis_shader_src_root}/pbr_ibl_normal_map/pbr_ibl_normal_map.slang"
  VERTEX_ID pbr_ibl_normal_map
  DEFINES ATLANTIS_OCCLUSION=1 ATLANTIS_METALLIC_ROUGHNESS=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 8 FRAGMENT_PUSH_BYTES 128
  SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
  GROUPS core runtime android
)

# =============================================================================
# 4. Explicit Effect Variant Matrices (fragment-only, zero wildcard recursion)
# =============================================================================

# Descriptor metadata table for the 10 standard PBR material variants.
# Format: <stem>|<vertex_id>|<source_rel>|<base_samplers>|<is_ibl>|<defines_csv>
set(_atlantis_pbr_variants
  "pbr_direct_lit|pbr_direct_lit|pbr_direct_lit/pbr_direct_lit.slang|3|0|"
  "pbr_direct_lit_metallic_roughness|pbr_direct_lit|pbr_direct_lit/pbr_direct_lit.slang|4|0|ATLANTIS_METALLIC_ROUGHNESS=1"
  "pbr_direct_lit_normal_map|pbr_direct_lit_normal_map|pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang|4|0|"
  "pbr_direct_lit_normal_map_metallic_roughness|pbr_direct_lit_normal_map|pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang|5|0|ATLANTIS_METALLIC_ROUGHNESS=1"
  "pbr_ibl|pbr_ibl|pbr_ibl/pbr_ibl.slang|5|1|"
  "pbr_ibl_occlusion|pbr_ibl|pbr_ibl/pbr_ibl.slang|6|1|ATLANTIS_OCCLUSION=1"
  "pbr_ibl_occlusion_packed|pbr_ibl|pbr_ibl/pbr_ibl.slang|7|1|ATLANTIS_OCCLUSION=1,ATLANTIS_METALLIC_ROUGHNESS=1"
  "pbr_ibl_normal_map|pbr_ibl_normal_map|pbr_ibl_normal_map/pbr_ibl_normal_map.slang|6|1|"
  "pbr_ibl_normal_map_occlusion|pbr_ibl_normal_map|pbr_ibl_normal_map/pbr_ibl_normal_map.slang|7|1|ATLANTIS_OCCLUSION=1"
  "pbr_ibl_normal_map_occlusion_packed|pbr_ibl_normal_map|pbr_ibl_normal_map/pbr_ibl_normal_map.slang|8|1|ATLANTIS_OCCLUSION=1,ATLANTIS_METALLIC_ROUGHNESS=1"
)

# 4a. Local point shadow receiver variants (lit_textured + 10 PBR = 11 variants)
atlantis_declare_fragment_variant(
  ID local_shadow/lit_textured NAME local_shadow_lit_textured SUBDIR local_shadow
  SOURCE "${_atlantis_shader_src_root}/lit_textured/lit_textured.slang"
  VERTEX_ID lit_textured
  DEFINES ATLANTIS_LOCAL_SHADOW=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 2
  SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_common_ls}"
  GROUPS core runtime android
)

# 4b. Forward SSGI material variants for non-PBR-standard materials (10 variants)
atlantis_declare_fragment_variant(
  ID ssgi/minimal_mesh NAME ssgi_minimal_mesh SUBDIR screen_space_diffuse_gi
  SOURCE "${_atlantis_shader_src_root}/minimal_renderer/minimal_mesh.slang"
  VERTEX_ID minimal_mesh
  DEFINES ATLANTIS_SSGI=1
  UNIFORM_STAGES vertex SAMPLER_COUNT 0
  SOURCE_DEPENDENCY "${_atlantis_common_gi}"
  GROUPS core runtime
)
atlantis_declare_fragment_variant(
  ID ssgi/textured_quad NAME ssgi_textured_quad SUBDIR screen_space_diffuse_gi
  SOURCE "${_atlantis_shader_src_root}/textured_quad/textured_quad.slang"
  VERTEX_ID textured_quad
  DEFINES ATLANTIS_SSGI=1
  UNIFORM_STAGES vertex SAMPLER_COUNT 1
  SOURCE_DEPENDENCY "${_atlantis_common_gi}"
  GROUPS core runtime
)
atlantis_declare_fragment_variant(
  ID ssgi/lit_textured NAME ssgi_lit_textured SUBDIR screen_space_diffuse_gi
  SOURCE "${_atlantis_shader_src_root}/lit_textured/lit_textured.slang"
  VERTEX_ID lit_textured
  DEFINES ATLANTIS_SSGI=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1
  SOURCE_DEPENDENCY "${_atlantis_common_gi}"
  GROUPS core runtime
)
atlantis_declare_fragment_variant(
  ID ssgi/local_shadow/lit_textured NAME ssgi_local_shadow_lit_textured SUBDIR screen_space_diffuse_gi
  SOURCE "${_atlantis_shader_src_root}/lit_textured/lit_textured.slang"
  VERTEX_ID lit_textured
  DEFINES ATLANTIS_SSGI=1 ATLANTIS_LOCAL_SHADOW=1
  UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 2
  SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_common_ls}"
  GROUPS core runtime
)
atlantis_declare_fragment_variant(
  ID ssgi/sky NAME ssgi_sky SUBDIR screen_space_diffuse_gi
  SOURCE "${_atlantis_shader_src_root}/sky/sky.slang"
  VERTEX_ID sky
  DEFINES ATLANTIS_SSGI=1
  UNIFORM_STAGES fragment SAMPLER_COUNT 1
  SOURCE_DEPENDENCY "${_atlantis_common_gi}"
  GROUPS core runtime
)
foreach(brdf IN ITEMS clearcoat sheen anisotropic)
  set(push_bytes 112)
  if(brdf STREQUAL "sheen")
    set(push_bytes 128)
  endif()
  atlantis_declare_fragment_variant(
    ID "ssgi/pbr_${brdf}_ibl" NAME "ssgi_pbr_${brdf}_ibl" SUBDIR screen_space_diffuse_gi
    SOURCE "${_atlantis_shader_src_root}/pbr_${brdf}_ibl/pbr_${brdf}_ibl.slang"
    VERTEX_ID "pbr_${brdf}_ibl"
    DEFINES ATLANTIS_SSGI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 4 FRAGMENT_PUSH_BYTES ${push_bytes}
    SOURCE_DEPENDENCY "${_atlantis_common_gi}"
    GROUPS core runtime
  )
  atlantis_declare_fragment_variant(
    ID "ssgi/pbr_${brdf}_ibl_normal_map" NAME "ssgi_pbr_${brdf}_ibl_normal_map" SUBDIR screen_space_diffuse_gi
    SOURCE "${_atlantis_shader_src_root}/pbr_${brdf}_ibl_normal_map/pbr_${brdf}_ibl_normal_map.slang"
    VERTEX_ID "pbr_${brdf}_ibl_normal_map"
    DEFINES ATLANTIS_SSGI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 5 FRAGMENT_PUSH_BYTES ${push_bytes}
    SOURCE_DEPENDENCY "${_atlantis_common_gi}"
    GROUPS core runtime
  )
endforeach()

# 4c. Standard PBR effect variants: local_shadow, planar, ao, ao+local_shadow, and Forward ssgi
foreach(spec IN LISTS _atlantis_pbr_variants)
  string(REPLACE "|" ";" fields "${spec}")
  list(GET fields 0 stem)
  list(GET fields 1 v_id)
  list(GET fields 2 src_rel)
  list(GET fields 3 base_samplers)
  list(GET fields 4 is_ibl)
  list(GET fields 5 defines_csv)
  set(base_defines "")
  if(defines_csv)
    string(REPLACE "," ";" base_defines "${defines_csv}")
  endif()
  set(src_path "${_atlantis_shader_src_root}/${src_rel}")

  math(EXPR samplers_plus1 "${base_samplers} + 1")
  math(EXPR samplers_plus2 "${base_samplers} + 2")

  # Local shadow receiver (Android + desktop)
  atlantis_declare_fragment_variant(
    ID "local_shadow/${stem}" NAME "local_shadow_${stem}" SUBDIR local_shadow
    SOURCE "${src_path}" VERTEX_ID "${v_id}"
    DEFINES ${base_defines} ATLANTIS_LOCAL_SHADOW=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${samplers_plus1} FRAGMENT_PUSH_BYTES 128
    SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_ls}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
    GROUPS core runtime android
  )

  # Planar reflection receiver
  atlantis_declare_fragment_variant(
    ID "planar/${stem}" NAME "planar_${stem}" SUBDIR planar_reflection
    SOURCE "${src_path}" VERTEX_ID "${v_id}"
    DEFINES ${base_defines} ATLANTIS_PLANAR_REFLECTION=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${samplers_plus1} FRAGMENT_PUSH_BYTES 128
    SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_planar}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
    GROUPS core runtime
  )

  # Forward SSGI base
  atlantis_declare_fragment_variant(
    ID "ssgi/${stem}" NAME "ssgi_${stem}" SUBDIR screen_space_diffuse_gi
    SOURCE "${src_path}" VERTEX_ID "${v_id}"
    DEFINES ${base_defines} ATLANTIS_SSGI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${base_samplers} FRAGMENT_PUSH_BYTES 128
    SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
    GROUPS core runtime
  )

  # Forward SSGI + local shadow
  atlantis_declare_fragment_variant(
    ID "ssgi/local_shadow/${stem}" NAME "ssgi_local_shadow_${stem}" SUBDIR screen_space_diffuse_gi
    SOURCE "${src_path}" VERTEX_ID "${v_id}"
    DEFINES ${base_defines} ATLANTIS_SSGI=1 ATLANTIS_LOCAL_SHADOW=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${samplers_plus1} FRAGMENT_PUSH_BYTES 128
    SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_ls}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
    GROUPS core runtime
  )

  # Forward AO & AO+local_shadow (IBL only)
  if(is_ibl STREQUAL "1")
    atlantis_declare_fragment_variant(
      ID "ao/${stem}" NAME "ao_${stem}" SUBDIR ambient_occlusion
      SOURCE "${src_path}" VERTEX_ID "${v_id}"
      DEFINES ${base_defines} ATLANTIS_SCREEN_AO=1 ATLANTIS_SCREEN_AO_STRENGTH=1.0
      UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${samplers_plus1} FRAGMENT_PUSH_BYTES 128
      SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
      GROUPS core runtime
    )
    atlantis_declare_fragment_variant(
      ID "ssgi/ao/${stem}" NAME "ssgi_ao_${stem}" SUBDIR screen_space_diffuse_gi
      SOURCE "${src_path}" VERTEX_ID "${v_id}"
      DEFINES ${base_defines} ATLANTIS_SSGI=1 ATLANTIS_SCREEN_AO=1 ATLANTIS_SCREEN_AO_STRENGTH=1.0
      UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${samplers_plus1} FRAGMENT_PUSH_BYTES 128
      SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
      GROUPS core runtime
    )
    # Normal + packed-MR + occlusion already uses 8 samplers; +local_shadow +screen_ao exceeds 9.
    if(NOT stem STREQUAL "pbr_ibl_normal_map_occlusion_packed")
      atlantis_declare_fragment_variant(
        ID "ao/local_shadow/${stem}" NAME "ao_local_shadow_${stem}" SUBDIR ambient_occlusion
        SOURCE "${src_path}" VERTEX_ID "${v_id}"
        DEFINES ${base_defines} ATLANTIS_SCREEN_AO=1 ATLANTIS_SCREEN_AO_STRENGTH=1.0 ATLANTIS_LOCAL_SHADOW=1
        UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${samplers_plus2} FRAGMENT_PUSH_BYTES 128
        SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_ls}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
        GROUPS core runtime
      )
      atlantis_declare_fragment_variant(
        ID "ssgi/ao/local_shadow/${stem}" NAME "ssgi_ao_local_shadow_${stem}" SUBDIR screen_space_diffuse_gi
        SOURCE "${src_path}" VERTEX_ID "${v_id}"
        DEFINES ${base_defines} ATLANTIS_SSGI=1 ATLANTIS_SCREEN_AO=1 ATLANTIS_SCREEN_AO_STRENGTH=1.0 ATLANTIS_LOCAL_SHADOW=1
        UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${samplers_plus2} FRAGMENT_PUSH_BYTES 128
        SOURCE_DEPENDENCY "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_ls}" "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}"
        GROUPS core runtime
      )
    endif()
  endif()
endforeach()

# =============================================================================
# 5. Desktop (Windows + Linux) Diagnostics & Deferred Pipeline Shaders
# =============================================================================

if(ATLANTIS_HOST_DESKTOP)
  # 5a. Material diagnostics (zero accidental SSGI multiplication!)
  atlantis_declare_base_shader(
    ID diagnostic/base_color NAME base_color_diagnostic SUBDIR base_color_diagnostic
    SOURCE "${_atlantis_shader_src_root}/base_color_diagnostic/base_color_diagnostic.slang"
    UNIFORM_STAGES vertex SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 64
    GROUPS windows_diagnostic runtime
  )
  atlantis_declare_base_shader(
    ID diagnostic/glass_opacity NAME glass_opacity_diagnostic SUBDIR glass_opacity_diagnostic
    SOURCE "${_atlantis_shader_src_root}/glass_opacity_diagnostic/glass_opacity_diagnostic.slang"
    UNIFORM_STAGES vertex SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 64
    GROUPS windows_diagnostic runtime
  )
  foreach(mode IN ITEMS shading_normal roughness)
    atlantis_declare_base_shader(
      ID "diagnostic/normal_roughness/${mode}" NAME "normal_roughness_${mode}"
      SUBDIR normal_roughness_diagnostic
      SOURCE "${_atlantis_shader_src_root}/normal_roughness_diagnostic/${mode}.slang"
      UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 64
      GROUPS windows_diagnostic runtime
    )
    atlantis_declare_base_shader(
      ID "diagnostic/normal_roughness/${mode}_map" NAME "normal_roughness_${mode}_map"
      SUBDIR normal_roughness_diagnostic
      SOURCE "${_atlantis_shader_src_root}/normal_roughness_diagnostic/${mode}_map.slang"
      UNIFORM_STAGES vertex SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 64
      SOURCE_DEPENDENCY "${_atlantis_shader_src_root}/normal_roughness_diagnostic/${mode}.slang"
      GROUPS windows_diagnostic runtime
    )
  endforeach()
  atlantis_declare_base_shader(
    ID diagnostic/metallic NAME metallic SUBDIR metallic_environment_diagnostic
    SOURCE "${_atlantis_shader_src_root}/metallic_environment_diagnostic/metallic.slang"
    UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 64
    GROUPS windows_diagnostic runtime
  )
  atlantis_declare_base_shader(
    ID diagnostic/metallic_map NAME metallic_map SUBDIR metallic_environment_diagnostic
    SOURCE "${_atlantis_shader_src_root}/metallic_environment_diagnostic/metallic_map.slang"
    UNIFORM_STAGES vertex SAMPLER_COUNT 1 VERTEX_PUSH_BYTES 64
    SOURCE_DEPENDENCY "${_atlantis_shader_src_root}/metallic_environment_diagnostic/metallic.slang"
    GROUPS windows_diagnostic runtime
  )

  # 5b. Deferred G-buffer record writers (2 vertex owners: key 0 without tangent, key 1 with tangent)
  set(_deferred_src "${_atlantis_shader_src_root}/deferred_opaque_probe")
  set(_deferred_write_deps
    "${_deferred_src}/records.slang"
    "${_deferred_src}/camera.slang"
    "${_deferred_src}/record_vertex.slang"
    "${_atlantis_common_pbr}"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
  )
  foreach(key RANGE 0 7)
    math(EXPR has_normal "${key} & 1")
    math(EXPR has_mr "(${key} >> 1) & 1")
    math(EXPR has_ao "(${key} >> 2) & 1")
    math(EXPR sampled "2 + ${has_normal} + ${has_mr} + ${has_ao}")
    set(defs "PROBE_NORMAL=${has_normal}" "PROBE_MR=${has_mr}" "PROBE_AO=${has_ao}")
    if(key EQUAL 0 OR key EQUAL 1)
      atlantis_declare_base_shader(
        ID "deferred/records_${key}" NAME "deferred_records_${key}" SUBDIR deferred_opaque_probe
        SOURCE "${_deferred_src}/write.slang"
        DEFINES ${defs}
        UNIFORM_STAGES vertex SAMPLER_COUNT ${sampled} VERTEX_PUSH_BYTES 128 FRAGMENT_PUSH_BYTES 128
        SOURCE_DEPENDENCY ${_deferred_write_deps}
        GROUPS windows_deferred runtime
      )
    else()
      set(v_owner "deferred/records_0")
      if(has_normal EQUAL 1)
        set(v_owner "deferred/records_1")
      endif()
      atlantis_declare_fragment_variant(
        ID "deferred/records_${key}" NAME "deferred_records_${key}" SUBDIR deferred_opaque_probe
        SOURCE "${_deferred_src}/write.slang"
        VERTEX_ID "${v_owner}"
        DEFINES ${defs}
        UNIFORM_STAGES vertex SAMPLER_COUNT ${sampled} FRAGMENT_PUSH_BYTES 128
        SOURCE_DEPENDENCY ${_deferred_write_deps}
        GROUPS windows_deferred runtime
      )
    endif()
  endforeach()

  # Spec 0313 / ADR 0347: Deferred G-Buffer writer for MaterialKind::PbrTerrainSplat (shares pbr_terrain_splat_ibl VS).
  atlantis_declare_fragment_variant(
    ID "deferred/terrain_splat" NAME "deferred_terrain_splat" SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_src}/terrain_splat.slang"
    VERTEX_ID pbr_terrain_splat_ibl
    UNIFORM_STAGES vertex SAMPLER_COUNT 5 FRAGMENT_PUSH_BYTES 128
    SOURCE_DEPENDENCY "${_deferred_src}/records.slang" "${_atlantis_common_terrain_splat}"
    GROUPS windows_deferred runtime
  )

  # Spec 0336 / ADR 0370: Deferred G-Buffer writer for MaterialKind::PbrTerrainSplatArray (6 samplers).
  atlantis_declare_fragment_variant(
    ID "deferred/terrain_splat_array" NAME "deferred_terrain_splat_array" SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_src}/terrain_splat_array.slang"
    VERTEX_ID pbr_terrain_splat_array_ibl
    UNIFORM_STAGES vertex SAMPLER_COUNT 6 FRAGMENT_PUSH_BYTES 128
    SOURCE_DEPENDENCY "${_deferred_src}/records.slang" "${_atlantis_common_terrain_splat_array}"
    GROUPS windows_deferred runtime
  )

  # Spec 0336 / ADR 0370: Pre-resolve Deferred mesh-to-terrain base blend pass (in-place records[0] AlphaBlend).
  atlantis_declare_fragment_variant(
    ID "deferred/terrain_base_blend" NAME "deferred_terrain_base_blend" SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_src}/terrain_base_blend.slang"
    VERTEX_ID ambient_occlusion/ao
    UNIFORM_STAGES fragment SAMPLER_COUNT 5 FRAGMENT_PUSH_BYTES 112
    SOURCE_DEPENDENCY "${_deferred_src}/records.slang" "${_deferred_src}/camera.slang"
    GROUPS windows_deferred runtime
  )

  # Spec 0352 / ADR 0386: Deferred PBR G-Buffer Decals (3-MRT DBuffer accum + split surface/shading apply).
  atlantis_declare_base_shader(
    ID "deferred/pbr_decal_accum" NAME "deferred_pbr_decal_accum" SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_src}/pbr_decal_accum.slang"
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 6
    VERTEX_PUSH_BYTES 80 FRAGMENT_PUSH_BYTES 80
    VERTEX_STORAGE_BUFFER FRAGMENT_STORAGE_BUFFER_COUNT 1
    SOURCE_DEPENDENCY
      "${_deferred_src}/camera.slang"
      "${_deferred_src}/records.slang"
      "${_atlantis_shader_src_root}/common/decal_shapes.slang"
      "${_atlantis_common_spot}"
      "${_atlantis_common_wind}"
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID "deferred/pbr_decal_apply_surface" NAME "deferred_pbr_decal_apply_surface" SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_src}/pbr_decal_apply_surface.slang"
    VERTEX_ID ambient_occlusion/ao
    UNIFORM_STAGES none SAMPLER_COUNT 1
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID "deferred/pbr_decal_apply_shading" NAME "deferred_pbr_decal_apply_shading" SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_src}/pbr_decal_apply_shading.slang"
    VERTEX_ID ambient_occlusion/ao
    UNIFORM_STAGES none SAMPLER_COUNT 3
    SOURCE_DEPENDENCY "${_deferred_src}/records.slang"
    GROUPS windows_deferred runtime
  )

  # 5c. Deferred lighting resolve (6 fragment-only variants sharing ambient_occlusion/ao vertex)
  set(_deferred_resolve_deps
    "${_deferred_src}/records.slang"
    "${_deferred_src}/lighting.slang"
    "${_atlantis_common_directional}"
    "${_deferred_src}/camera.slang"
    "${_deferred_src}/diffuse_lighting.slang"
    "${_atlantis_common_pbr}"
    "${_atlantis_common_ls}"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
    "${_atlantis_common_procedural_sky}"
  )
  foreach(key IN ITEMS 0 1 2 3 5 7)
    math(EXPR has_env "${key} & 1")
    math(EXPR has_ls "(${key} >> 1) & 1")
    math(EXPR has_ao "(${key} >> 2) & 1")
    math(EXPR sampled "5 + 2 * ${has_env} + ${has_ls} + ${has_ao}")
    atlantis_declare_fragment_variant(
      ID "deferred/resolve_${key}" NAME "deferred_resolve_${key}" SUBDIR deferred_opaque_probe
      SOURCE "${_deferred_src}/resolve.slang"
      VERTEX_ID ambient_occlusion/ao
      DEFINES "PROBE_ENVIRONMENT=${has_env}" "PROBE_LOCAL_SHADOW=${has_ls}" "PROBE_SCREEN_AO=${has_ao}"
              ATLANTIS_SCREEN_AO_STRENGTH=1.0
      UNIFORM_STAGES fragment SAMPLER_COUNT ${sampled} FRAGMENT_PUSH_BYTES 128
      SOURCE_DEPENDENCY ${_deferred_resolve_deps}
      GROUPS windows_deferred runtime
    )
  endforeach()
  # Spec 0269 / ADR 0306 D1: Option B merged DeferredResolve + Probe GI variants (b10..b13 RO SSBOs).
  set(_deferred_resolve_gi_deps
    ${_deferred_resolve_deps}
    "${_atlantis_shader_src_root}/diffuse_gi/roma_common.slang"
    "${_atlantis_shader_src_root}/diffuse_gi/surfel_common.slang"
    "${_atlantis_shader_src_root}/common/local_light_area.slang"
  )
  foreach(key IN ITEMS 0 1 2 3 5 7)
    math(EXPR has_env "${key} & 1")
    math(EXPR has_ls "(${key} >> 1) & 1")
    math(EXPR has_ao "(${key} >> 2) & 1")
    math(EXPR sampled "5 + 2 * ${has_env} + ${has_ls} + ${has_ao}")
    atlantis_declare_fragment_variant(
      ID "deferred/resolve_gi_${key}" NAME "deferred_resolve_gi_${key}" SUBDIR deferred_opaque_probe
      SOURCE "${_deferred_src}/resolve.slang"
      VERTEX_ID ambient_occlusion/ao
      DEFINES "PROBE_ENVIRONMENT=${has_env}" "PROBE_LOCAL_SHADOW=${has_ls}" "PROBE_SCREEN_AO=${has_ao}"
              PROBE_DIFFUSE_GI=1 ATLANTIS_SCREEN_AO_STRENGTH=1.0
      UNIFORM_STAGES fragment SAMPLER_COUNT ${sampled} FRAGMENT_PUSH_BYTES 128 FRAGMENT_STORAGE_BUFFER_COUNT 4
      SOURCE_DEPENDENCY ${_deferred_resolve_gi_deps}
      GROUPS windows_deferred runtime
    )
  endforeach()

  # 5d. Deferred SSGI (3 fragment-only variants sharing ambient_occlusion/ao vertex)
  set(_gi_src "${_atlantis_shader_src_root}/screen_space_diffuse_gi")
  set(_deferred_ssgi_deps
    "${_gi_src}/ssgi_common.slang"
    "${_gi_src}/ssgi_deferred_inputs.slang"
    "${_deferred_src}/records.slang"
    "${_deferred_src}/camera.slang"
    "${_deferred_src}/diffuse_lighting.slang"
    "${_atlantis_common_pbr}"
  )
  atlantis_declare_fragment_variant(
    ID deferred/ssgi_trace NAME deferred_ssgi_trace SUBDIR deferred_opaque_probe
    SOURCE "${_gi_src}/ssgi_trace.slang"
    VERTEX_ID ambient_occlusion/ao
    DEFINES ATLANTIS_DEFERRED_SSGI=1 DEFERRED_SSGI_AO=0 ATLANTIS_SCREEN_AO_STRENGTH=1.0
    UNIFORM_STAGES fragment SAMPLER_COUNT 6 FRAGMENT_PUSH_BYTES 112
    SOURCE_DEPENDENCY ${_deferred_ssgi_deps}
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/ssgi_compose NAME deferred_ssgi_compose SUBDIR deferred_opaque_probe
    SOURCE "${_gi_src}/ssgi_compose.slang"
    VERTEX_ID ambient_occlusion/ao
    DEFINES ATLANTIS_DEFERRED_SSGI=1 DEFERRED_SSGI_AO=0 ATLANTIS_SCREEN_AO_STRENGTH=1.0
    UNIFORM_STAGES fragment SAMPLER_COUNT 7 FRAGMENT_PUSH_BYTES 112
    SOURCE_DEPENDENCY ${_deferred_ssgi_deps}
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/ssgi_compose_ao NAME deferred_ssgi_compose_ao SUBDIR deferred_opaque_probe
    SOURCE "${_gi_src}/ssgi_compose.slang"
    VERTEX_ID ambient_occlusion/ao
    DEFINES ATLANTIS_DEFERRED_SSGI=1 DEFERRED_SSGI_AO=1 ATLANTIS_SCREEN_AO_STRENGTH=1.0
    UNIFORM_STAGES fragment SAMPLER_COUNT 8 FRAGMENT_PUSH_BYTES 112
    SOURCE_DEPENDENCY ${_deferred_ssgi_deps}
    GROUPS windows_deferred runtime
  )
  # Spec 0309 / ADR 0343: Wave 11 full-resolution Specular GI compose (fragment-only, 1 Frag RO SSBO at b10).
  atlantis_declare_fragment_variant(
    ID deferred/specular_gi_compose NAME deferred_specular_gi_compose SUBDIR deferred_opaque_probe
    SOURCE "${_atlantis_shader_src_root}/diffuse_gi/specular_gi_compose.slang"
    VERTEX_ID ambient_occlusion/ao
    UNIFORM_STAGES fragment SAMPLER_COUNT 8 FRAGMENT_PUSH_BYTES 64 FRAGMENT_STORAGE_BUFFER_COUNT 1
    SOURCE_DEPENDENCY
      "${_atlantis_shader_src_root}/common/pbr_surface.slang"
      "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
      "${_atlantis_shader_src_root}/deferred_opaque_probe/records.slang"
      "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
      "${_atlantis_shader_src_root}/diffuse_gi/roma_common.slang"
      "${_atlantis_shader_src_root}/diffuse_gi/specular_gi_common.slang"
    GROUPS windows_deferred runtime
  )

  # Spec 0325 / ADR 0359: Wave 12A Water GI/SSR (+1) & Transparent PBR WorldProbe GI (+20) fragment-only variants.
  atlantis_declare_fragment_variant(
    ID deferred/water_surface_gi NAME deferred_water_surface_gi SUBDIR water_surface
    SOURCE "${_atlantis_shader_src_root}/water_surface/water_surface.slang"
    VERTEX_ID water_surface
    DEFINES ATLANTIS_WATER_GI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 6 FRAGMENT_PUSH_BYTES 96 FRAGMENT_STORAGE_BUFFER_COUNT 3
    SOURCE_DEPENDENCY
      "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
      "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
      "${_atlantis_shader_src_root}/diffuse_gi/roma_common.slang"
      "${_atlantis_common_spot}"
      "${_atlantis_common_wind}"
      "${_atlantis_common_procedural_sky}"
    GROUPS windows_deferred runtime
  )

  # Spec 0336 / ADR 0370 D3: Wave 14B VFX WorldProbe GI (+6 fragment-only desktop variants, b10/b11 Frag RO SSBOs).
  set(_vfx_gi_deps
    "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
    "${_atlantis_shader_src_root}/deferred_opaque_probe/diffuse_lighting.slang"
    "${_atlantis_shader_src_root}/vfx_common/vfx_lighting.slang"
    "${_atlantis_shader_src_root}/diffuse_gi/roma_common.slang"
    "${_atlantis_common_spot}"
    "${_atlantis_common_wind}"
  )
  atlantis_declare_fragment_variant(
    ID deferred/vfx_particle_gi NAME deferred_vfx_particle_gi SUBDIR vfx_particle
    SOURCE "${_atlantis_shader_src_root}/vfx_particle/vfx_particle.slang"
    VERTEX_ID vfx_particle
    DEFINES ATLANTIS_VFX_GI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1 FRAGMENT_PUSH_BYTES 32 FRAGMENT_STORAGE_BUFFER_COUNT 2
    SOURCE_DEPENDENCY ${_vfx_gi_deps}
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/vfx_particle_soft_gi NAME deferred_vfx_particle_soft_gi SUBDIR vfx_particle_soft
    SOURCE "${_atlantis_shader_src_root}/vfx_particle_soft/vfx_particle_soft.slang"
    VERTEX_ID vfx_particle_soft
    DEFINES ATLANTIS_VFX_GI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 2 FRAGMENT_PUSH_BYTES 32 FRAGMENT_STORAGE_BUFFER_COUNT 2
    SOURCE_DEPENDENCY ${_vfx_gi_deps}
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/vfx_ribbon_gi NAME deferred_vfx_ribbon_gi SUBDIR vfx_ribbon
    SOURCE "${_atlantis_shader_src_root}/vfx_ribbon/vfx_ribbon.slang"
    VERTEX_ID vfx_ribbon
    DEFINES ATLANTIS_VFX_GI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1 FRAGMENT_PUSH_BYTES 32 FRAGMENT_STORAGE_BUFFER_COUNT 2
    SOURCE_DEPENDENCY ${_vfx_gi_deps}
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/vfx_ribbon_soft_gi NAME deferred_vfx_ribbon_soft_gi SUBDIR vfx_ribbon_soft
    SOURCE "${_atlantis_shader_src_root}/vfx_ribbon_soft/vfx_ribbon_soft.slang"
    VERTEX_ID vfx_ribbon_soft
    DEFINES ATLANTIS_VFX_GI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 2 FRAGMENT_PUSH_BYTES 32 FRAGMENT_STORAGE_BUFFER_COUNT 2
    SOURCE_DEPENDENCY ${_vfx_gi_deps}
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/vfx_mesh_gi NAME deferred_vfx_mesh_gi SUBDIR vfx_mesh
    SOURCE "${_atlantis_shader_src_root}/vfx_mesh/vfx_mesh.slang"
    VERTEX_ID vfx_mesh
    DEFINES ATLANTIS_VFX_GI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1 FRAGMENT_PUSH_BYTES 32 FRAGMENT_STORAGE_BUFFER_COUNT 2
    SOURCE_DEPENDENCY ${_vfx_gi_deps}
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/vfx_gpu_particle_gi NAME deferred_vfx_gpu_particle_gi SUBDIR vfx_gpu
    SOURCE "${_atlantis_shader_src_root}/vfx_gpu/vfx_gpu_particle.slang"
    VERTEX_ID vfx_gpu_particle
    DEFINES ATLANTIS_VFX_GI=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1 FRAGMENT_PUSH_BYTES 32 FRAGMENT_STORAGE_BUFFER_COUNT 2
    SOURCE_DEPENDENCY ${_vfx_gi_deps}
    GROUPS windows_deferred runtime
  )
  foreach(spec IN LISTS _atlantis_pbr_variants)
    string(REPLACE "|" ";" fields "${spec}")
    list(GET fields 0 stem)
    list(GET fields 1 v_id)
    list(GET fields 2 src_rel)
    list(GET fields 3 base_samplers)
    list(GET fields 5 defines_csv)
    set(base_defines "")
    if(defines_csv)
      string(REPLACE "," ";" base_defines "${defines_csv}")
    endif()
    set(src_path "${_atlantis_shader_src_root}/${src_rel}")
    math(EXPR samplers_plus1 "${base_samplers} + 1")

    atlantis_declare_fragment_variant(
      ID "deferred/probe_gi/${stem}" NAME "deferred_probe_gi_${stem}" SUBDIR deferred_opaque_probe
      SOURCE "${src_path}" VERTEX_ID "${v_id}"
      DEFINES ${base_defines} ATLANTIS_TRANSPARENT_GI=1
      UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${base_samplers} FRAGMENT_PUSH_BYTES 128 FRAGMENT_STORAGE_BUFFER_COUNT 2
      SOURCE_DEPENDENCY
        "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}"
        "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}" "${_atlantis_shader_src_root}/diffuse_gi/roma_common.slang"
      GROUPS windows_deferred runtime android
    )
    atlantis_declare_fragment_variant(
      ID "deferred/probe_gi/local_shadow/${stem}" NAME "deferred_probe_gi_local_shadow_${stem}" SUBDIR deferred_opaque_probe
      SOURCE "${src_path}" VERTEX_ID "${v_id}"
      DEFINES ${base_defines} ATLANTIS_TRANSPARENT_GI=1 ATLANTIS_LOCAL_SHADOW=1
      UNIFORM_STAGES vertex+fragment SAMPLER_COUNT ${samplers_plus1} FRAGMENT_PUSH_BYTES 128 FRAGMENT_STORAGE_BUFFER_COUNT 2
      SOURCE_DEPENDENCY
        "${_atlantis_common_directional}" "${_atlantis_common_pbr}" "${_atlantis_common_gi}" "${_atlantis_common_ls}"
        "${_atlantis_common_spot}" "${_atlantis_common_wind}" "${_atlantis_common_procedural_sky}" "${_atlantis_shader_src_root}/diffuse_gi/roma_common.slang"
      GROUPS windows_deferred runtime android
    )
  endforeach()

  # 5f. Deferred full-resolution temporal GTAO (2 fragment-only variants sharing ambient_occlusion/ao vertex)
  set(_deferred_ao_src "${_atlantis_shader_src_root}/ambient_occlusion/deferred_ambient_occlusion.slang")
  set(_deferred_ao_deps
    "${_deferred_src}/records.slang"
    "${_deferred_src}/camera.slang"
  )
  atlantis_declare_fragment_variant(
    ID deferred/ao_evaluate NAME deferred_ao_evaluate SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_ao_src}"
    VERTEX_ID ambient_occlusion/ao
    UNIFORM_STAGES fragment SAMPLER_COUNT 2 FRAGMENT_PUSH_BYTES 128
    SOURCE_DEPENDENCY ${_deferred_ao_deps}
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/ao_resolve NAME deferred_ao_resolve SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_ao_src}"
    VERTEX_ID ambient_occlusion/ao
    DEFINES ATLANTIS_AO_RESOLVE=1
    UNIFORM_STAGES none SAMPLER_COUNT 4 FRAGMENT_PUSH_BYTES 128
    SOURCE_DEPENDENCY ${_deferred_ao_deps}
    GROUPS windows_deferred runtime
  )

  # Spec 0332 / ADR 0366: Selective RG16F DynamicMotionVectors pass (+2 VS, +2 FS = +4 graphics SPIR-Vs).
  set(_deferred_motion_src "${_deferred_src}/motion_vectors.slang")
  atlantis_declare_base_shader(
    ID deferred/motion_vectors_rigid NAME deferred_motion_vectors_rigid SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_motion_src}"
    UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 128 FRAGMENT_PUSH_BYTES 128
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/motion_vectors_rigid_mask NAME deferred_motion_vectors_rigid_mask SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_motion_src}"
    VERTEX_ID deferred/motion_vectors_rigid
    DEFINES ATLANTIS_MOTION_MASK=1
    UNIFORM_STAGES vertex SAMPLER_COUNT 1 FRAGMENT_PUSH_BYTES 128
    GROUPS windows_deferred runtime
  )
  atlantis_declare_vertex_variant(
    ID deferred/motion_vectors_skinned NAME deferred_motion_vectors_skinned SUBDIR deferred_opaque_probe
    SOURCE "${_deferred_motion_src}"
    FRAGMENT_ID deferred/motion_vectors_rigid
    DEFINES ATLANTIS_MOTION_SKINNED=1
    UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 128 VERTEX_STORAGE_BUFFER
    GROUPS windows_deferred runtime
  )
  set(_mv_skin_mask_groups windows_deferred runtime)
  _atlantis_register_manifest_entry(
    "deferred/motion_vectors_skinned_mask"
    "deferred_motion_vectors_skinned_shaders"
    "deferred_opaque_probe/deferred_motion_vectors_skinned.vert.spv"
    "deferred_opaque_probe/deferred_motion_vectors_skinned.vert.refl.json"
    "deferred_opaque_probe/deferred_motion_vectors_rigid_mask.frag.spv"
    "deferred_opaque_probe/deferred_motion_vectors_rigid_mask.frag.refl.json"
    _mv_skin_mask_groups
  )

  # 5e. Deferred passthrough materials (10 fragment-only variants sharing their base vertex)
  atlantis_declare_fragment_variant(
    ID deferred/passthrough/minimal_mesh NAME deferred_passthrough_minimal_mesh SUBDIR deferred_opaque_probe
    SOURCE "${_atlantis_shader_src_root}/minimal_renderer/minimal_mesh.slang"
    VERTEX_ID minimal_mesh
    DEFINES ATLANTIS_DEFERRED_PASSTHROUGH=1
    UNIFORM_STAGES vertex SAMPLER_COUNT 0
    SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_deferred_records}"
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/passthrough/textured_quad NAME deferred_passthrough_textured_quad SUBDIR deferred_opaque_probe
    SOURCE "${_atlantis_shader_src_root}/textured_quad/textured_quad.slang"
    VERTEX_ID textured_quad
    DEFINES ATLANTIS_DEFERRED_PASSTHROUGH=1
    UNIFORM_STAGES vertex SAMPLER_COUNT 1
    SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_deferred_records}"
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/passthrough/lit_textured NAME deferred_passthrough_lit_textured SUBDIR deferred_opaque_probe
    SOURCE "${_atlantis_shader_src_root}/lit_textured/lit_textured.slang"
    VERTEX_ID lit_textured
    DEFINES ATLANTIS_DEFERRED_PASSTHROUGH=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 1
    SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_deferred_records}"
    GROUPS windows_deferred runtime
  )
  atlantis_declare_fragment_variant(
    ID deferred/passthrough/local_shadow/lit_textured NAME deferred_passthrough_local_shadow_lit_textured
    SUBDIR deferred_opaque_probe
    SOURCE "${_atlantis_shader_src_root}/lit_textured/lit_textured.slang"
    VERTEX_ID lit_textured
    DEFINES ATLANTIS_DEFERRED_PASSTHROUGH=1 ATLANTIS_LOCAL_SHADOW=1
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 2
    SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_common_ls}" "${_atlantis_deferred_records}"
    GROUPS windows_deferred runtime
  )
  foreach(brdf IN ITEMS clearcoat sheen anisotropic)
    set(push_bytes 112)
    if(brdf STREQUAL "sheen")
      set(push_bytes 128)
    endif()
    atlantis_declare_fragment_variant(
      ID "deferred/passthrough/pbr_${brdf}_ibl" NAME "deferred_passthrough_pbr_${brdf}_ibl"
      SUBDIR deferred_opaque_probe
      SOURCE "${_atlantis_shader_src_root}/pbr_${brdf}_ibl/pbr_${brdf}_ibl.slang"
      VERTEX_ID "pbr_${brdf}_ibl"
      DEFINES ATLANTIS_DEFERRED_PASSTHROUGH=1
      UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 4 FRAGMENT_PUSH_BYTES ${push_bytes}
      SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_deferred_records}"
      GROUPS windows_deferred runtime
    )
    atlantis_declare_fragment_variant(
      ID "deferred/passthrough/pbr_${brdf}_ibl_normal_map" NAME "deferred_passthrough_pbr_${brdf}_ibl_normal_map"
      SUBDIR deferred_opaque_probe
      SOURCE "${_atlantis_shader_src_root}/pbr_${brdf}_ibl_normal_map/pbr_${brdf}_ibl_normal_map.slang"
      VERTEX_ID "pbr_${brdf}_ibl_normal_map"
      DEFINES ATLANTIS_DEFERRED_PASSTHROUGH=1
      UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 5 FRAGMENT_PUSH_BYTES ${push_bytes}
      SOURCE_DEPENDENCY "${_atlantis_common_gi}" "${_atlantis_deferred_records}"
      GROUPS windows_deferred runtime
    )
  endforeach()

  # Spec 0256 / ADR 0294: minimal Windows compute verification shader.
  atlantis_declare_compute_shader(
    ID "compute/smoke_buffer_add" NAME "compute_smoke_buffer_add"
    SUBDIR compute_smoke
    SOURCE "${_atlantis_shader_src_root}/compute_smoke/buffer_add.comp.slang"
    COMPUTE_BINDINGS "0:ro_ssbo,1:rw_ssbo"
    COMPUTE_PUSH_BYTES 8
    GROUPS windows_compute
  )

  # Spec 0295 R4 / Spec 0296 R2 / ADR 0331-0332: GPU Compute high-density VFX particle simulator with alive-list compaction & indirect draw.
  atlantis_declare_compute_shader(
    ID "vfx/gpu_sim" NAME "vfx_gpu_sim"
    SUBDIR vfx_gpu
    SOURCE "${_atlantis_shader_src_root}/vfx_gpu/vfx_gpu_sim.comp.slang"
    COMPUTE_BINDINGS "0:ubo,1:sampler,2:ro_ssbo,3:rw_ssbo,4:rw_ssbo,5:rw_ssbo"
    COMPUTE_PUSH_BYTES 16
    SOURCE_DEPENDENCY
      "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
      "${_atlantis_common_spot}"
      "${_atlantis_common_wind}"
    GROUPS windows_compute runtime
  )

  # Spec 0260 / ADR 0297: GPU ROMA rotation, World Probe update, and Deferred fragment composition.
  set(_diffuse_gi_src "${_atlantis_shader_src_root}/diffuse_gi")
  atlantis_declare_compute_shader(
    ID "diffuse_gi/roma_rotate" NAME "diffuse_gi_roma_rotate"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/roma_rotate.comp.slang"
    COMPUTE_BINDINGS "0:ro_ssbo,1:ro_ssbo,2:rw_ssbo"
    COMPUTE_PUSH_BYTES 64
    SOURCE_DEPENDENCY "${_diffuse_gi_src}/roma_common.slang"
    GROUPS windows_compute runtime android
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/world_probe_update" NAME "diffuse_gi_world_probe_update"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/world_probe_update.comp.slang"
    DEFINES WORLD_PROBE_SURFACE_CACHE=0
    COMPUTE_BINDINGS "0:ro_ssbo,1:ro_ssbo,2:ro_ssbo,3:ro_ssbo,4:ro_ssbo,5:ro_ssbo,6:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_diffuse_gi_src}/surface_radiance_cornell.slang"
    GROUPS windows_compute runtime
  )
  # Spec 0263 / ADR 0300: Screen Probe tile update compute shader.
  atlantis_declare_compute_shader(
    ID "diffuse_gi/screen_probe_update" NAME "diffuse_gi_screen_probe_update"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/screen_probe_update.comp.slang"
    DEFINES WORLD_PROBE_SURFACE_CACHE=0
    COMPUTE_BINDINGS "0:sampler,1:sampler,2:sampler,3:ro_ssbo,4:ro_ssbo,5:ro_ssbo,6:ro_ssbo,7:ro_ssbo,8:ro_ssbo,9:ro_ssbo,10:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_diffuse_gi_src}/surface_radiance_cornell.slang"
      "${_deferred_src}/records.slang"
    GROUPS windows_compute runtime
  )
  # Spec 0265 / ADR 0302: real-scene surface-cache relighting + sky-cube ROMA/DDA variants.
  atlantis_declare_compute_shader(
    ID "diffuse_gi/light_surfaces" NAME "diffuse_gi_light_surfaces"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/light_surfaces.comp.slang"
    COMPUTE_BINDINGS "0:ubo,1:sampler,2:sampler,3:ro_ssbo,4:ro_ssbo,5:ro_ssbo,6:rw_ssbo,7:ro_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_atlantis_shader_src_root}/common/local_light_area.slang"
      "${_deferred_src}/camera.slang"
      "${_atlantis_common_directional}"
      "${_atlantis_common_ls}"
      "${_atlantis_common_spot}"
      "${_atlantis_common_wind}"
      "${_atlantis_common_procedural_sky}"
    GROUPS windows_compute runtime android
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/world_probe_update_scene" NAME "diffuse_gi_world_probe_update_scene"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/world_probe_update.comp.slang"
    DEFINES WORLD_PROBE_SURFACE_CACHE=1
    COMPUTE_BINDINGS "0:sampler,1:ro_ssbo,2:ro_ssbo,3:ro_ssbo,4:ro_ssbo,5:ro_ssbo,6:ro_ssbo,7:ro_ssbo,8:ro_ssbo,9:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
    GROUPS windows_compute runtime android
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/screen_probe_update_scene" NAME "diffuse_gi_screen_probe_update_scene"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/screen_probe_update.comp.slang"
    DEFINES WORLD_PROBE_SURFACE_CACHE=1
    COMPUTE_BINDINGS "0:sampler,1:sampler,2:sampler,3:sampler,4:ro_ssbo,5:ro_ssbo,6:ro_ssbo,7:ro_ssbo,8:ro_ssbo,9:ro_ssbo,10:ro_ssbo,11:ro_ssbo,12:ro_ssbo,13:rw_ssbo,14:ro_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_deferred_src}/records.slang"
    GROUPS windows_compute runtime
  )
  # Spec 0269 / ADR 0306 D2: 5x5 edge-stopping Screen Probe spatial anchor filter.
  atlantis_declare_compute_shader(
    ID "diffuse_gi/screen_probe_filter" NAME "diffuse_gi_screen_probe_filter"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/screen_probe_filter.comp.slang"
    COMPUTE_BINDINGS "0:ro_ssbo,1:ro_ssbo,2:rw_ssbo"
    SOURCE_DEPENDENCY "${_diffuse_gi_src}/roma_common.slang"
    GROUPS windows_compute runtime
  )
  # Spec 0290 / ADR 0326 + Spec 0301 / ADR 0336: Wave 10A/10B Surfel GI compute passes (Windows-only).
  atlantis_declare_compute_shader(
    ID "diffuse_gi/surfel_tile_depth" NAME "diffuse_gi_surfel_tile_depth"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/surfel_tile_depth.comp.slang"
    COMPUTE_BINDINGS "0:sampler,1:ro_ssbo,2:rw_ssbo,3:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/surfel_common.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/surfel_maintain" NAME "diffuse_gi_surfel_maintain"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/surfel_maintain.comp.slang"
    COMPUTE_BINDINGS "0:ro_ssbo,1:ro_ssbo,2:ro_ssbo,3:rw_ssbo,4:rw_ssbo,5:rw_ssbo,6:ro_ssbo,7:sampler,8:sampler"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_diffuse_gi_src}/surfel_common.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/surfel_tile_prefix" NAME "diffuse_gi_surfel_tile_prefix"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/surfel_tile_prefix.comp.slang"
    COMPUTE_BINDINGS "0:ro_ssbo,1:rw_ssbo,2:rw_ssbo,3:rw_ssbo"
    COMPUTE_PUSH_BYTES 4
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/surfel_common.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/surfel_bin_scatter" NAME "diffuse_gi_surfel_bin_scatter"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/surfel_bin_scatter.comp.slang"
    COMPUTE_BINDINGS "0:ro_ssbo,1:ro_ssbo,2:rw_ssbo,3:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/surfel_common.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/surfel_spawn" NAME "diffuse_gi_surfel_spawn"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/surfel_spawn.comp.slang"
    COMPUTE_BINDINGS "0:sampler,1:sampler,2:sampler,3:ro_ssbo,4:ro_ssbo,5:ro_ssbo,6:ro_ssbo,7:rw_ssbo,8:rw_ssbo,9:rw_ssbo,10:ro_ssbo,11:sampler"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_diffuse_gi_src}/surfel_common.slang"
      "${_deferred_src}/records.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/surfel_light" NAME "diffuse_gi_surfel_light"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/surfel_light.comp.slang"
    COMPUTE_BINDINGS "0:sampler,1:ro_ssbo,2:ro_ssbo,3:ro_ssbo,4:ro_ssbo,5:ro_ssbo,6:ro_ssbo,7:ro_ssbo,8:ro_ssbo,9:ro_ssbo,10:rw_ssbo,11:rw_ssbo,12:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_diffuse_gi_src}/surfel_common.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/surfel_spatial_filter" NAME "diffuse_gi_surfel_spatial_filter"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/surfel_spatial_filter.comp.slang"
    COMPUTE_BINDINGS "0:ro_ssbo,1:ro_ssbo,2:ro_ssbo,3:ro_ssbo,4:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/surfel_common.slang"
    GROUPS windows_compute runtime
  )
  # Spec 0309 / ADR 0343: Wave 11 Hybrid Specular GI compute passes (Windows-only, pure Vulkan 1.0).
  atlantis_declare_compute_shader(
    ID "diffuse_gi/specular_gi_trace" NAME "diffuse_gi_specular_gi_trace"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/specular_gi_trace.comp.slang"
    COMPUTE_BINDINGS "0:sampler,1:sampler,2:sampler,3:sampler,4:sampler,5:ro_ssbo,6:ro_ssbo,7:rw_ssbo,8:ro_ssbo,9:ro_ssbo,10:ro_ssbo,11:ro_ssbo,12:ro_ssbo,13:ro_ssbo,14:ro_ssbo,15:ro_ssbo,16:sampler,17:ro_ssbo,18:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_atlantis_shader_src_root}/deferred_opaque_probe/records.slang"
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_diffuse_gi_src}/specular_gi_common.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_compute_shader(
    ID "diffuse_gi/specular_gi_filter" NAME "diffuse_gi_specular_gi_filter"
    SUBDIR diffuse_gi
    SOURCE "${_diffuse_gi_src}/specular_gi_filter.comp.slang"
    COMPUTE_BINDINGS "0:sampler,1:sampler,2:ro_ssbo,3:ro_ssbo,4:rw_ssbo,5:ro_ssbo,6:rw_ssbo"
    COMPUTE_PUSH_BYTES 16
    SOURCE_DEPENDENCY
      "${_atlantis_shader_src_root}/deferred_opaque_probe/records.slang"
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/specular_gi_common.slang"
    GROUPS windows_compute runtime
  )

  # Spec 0341 / ADR 0375: GPU compute-culled procedural multi-blade foliage scatter (1 compute + 1 VS + 2 FS).
  set(_foliage_scatter_src "${_atlantis_shader_src_root}/foliage_scatter")
  atlantis_declare_compute_shader(
    ID "foliage_scatter/cull" NAME "foliage_scatter_cull"
    SUBDIR foliage_scatter
    SOURCE "${_foliage_scatter_src}/foliage_scatter_cull.comp.slang"
    COMPUTE_BINDINGS "0:ubo,1:sampler,2:sampler,3:sampler,4:rw_ssbo,5:rw_ssbo"
    SOURCE_DEPENDENCY "${_foliage_scatter_src}/foliage_scatter_common.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_base_shader(
    ID foliage_scatter/deferred NAME foliage_scatter_deferred SUBDIR foliage_scatter
    SOURCE "${_foliage_scatter_src}/foliage_scatter.slang"
    DEFINES ATLANTIS_FOLIAGE_DEFERRED=1
    UNIFORM_STAGES vertex SAMPLER_COUNT 0 VERTEX_PUSH_BYTES 32 FRAGMENT_PUSH_BYTES 32 VERTEX_STORAGE_BUFFER
    SOURCE_DEPENDENCY
      "${_foliage_scatter_src}/foliage_scatter_common.slang"
      "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
      "${_atlantis_shader_src_root}/deferred_opaque_probe/records.slang"
      "${_atlantis_common_wind}"
    GROUPS core runtime
  )
  atlantis_declare_fragment_variant(
    ID foliage_scatter/forward NAME foliage_scatter_forward SUBDIR foliage_scatter
    SOURCE "${_foliage_scatter_src}/foliage_scatter.slang"
    VERTEX_ID foliage_scatter/deferred
    DEFINES ATLANTIS_FOLIAGE_DEFERRED=0
    UNIFORM_STAGES vertex+fragment SAMPLER_COUNT 0 FRAGMENT_PUSH_BYTES 32 VERTEX_STORAGE_BUFFER
    SOURCE_DEPENDENCY
      "${_foliage_scatter_src}/foliage_scatter_common.slang"
      "${_atlantis_shader_src_root}/deferred_opaque_probe/camera.slang"
      "${_atlantis_shader_src_root}/deferred_opaque_probe/records.slang"
      "${_atlantis_common_wind}"
    GROUPS core runtime
  )

  # Spec 0349 / ADR 0383: Wave 16B Froxel volumetric fog & light beams (+2 CS, +1 FS, +0 VS; pure Vulkan 1.0).
  set(_volumetric_fog_src "${_atlantis_shader_src_root}/volumetric_fog")
  atlantis_declare_compute_shader(
    ID "volumetric_fog/inject" NAME "volumetric_fog_inject"
    SUBDIR volumetric_fog
    SOURCE "${_volumetric_fog_src}/volumetric_fog_inject.comp.slang"
    COMPUTE_BINDINGS "0:ubo,1:sampler,2:sampler,3:ro_ssbo,4:ro_ssbo,5:ro_ssbo,6:ro_ssbo,7:rw_ssbo,8:ro_ssbo"
    SOURCE_DEPENDENCY
      "${_volumetric_fog_src}/volumetric_fog_common.slang"
      "${_diffuse_gi_src}/roma_common.slang"
      "${_diffuse_gi_src}/roma_trace.slang"
      "${_atlantis_shader_src_root}/common/local_light_area.slang"
      "${_deferred_src}/camera.slang"
      "${_atlantis_common_directional}"
      "${_atlantis_common_ls}"
      "${_atlantis_common_spot}"
      "${_atlantis_common_wind}"
      "${_atlantis_common_procedural_sky}"
    GROUPS windows_compute runtime
  )
  atlantis_declare_compute_shader(
    ID "volumetric_fog/integrate" NAME "volumetric_fog_integrate"
    SUBDIR volumetric_fog
    SOURCE "${_volumetric_fog_src}/volumetric_fog_integrate.comp.slang"
    COMPUTE_BINDINGS "0:ro_ssbo,1:ro_ssbo,2:rw_ssbo"
    SOURCE_DEPENDENCY
      "${_volumetric_fog_src}/volumetric_fog_common.slang"
      "${_diffuse_gi_src}/roma_common.slang"
    GROUPS windows_compute runtime
  )
  atlantis_declare_fragment_variant(
    ID volumetric_fog/compose NAME volumetric_fog_compose SUBDIR volumetric_fog
    SOURCE "${_volumetric_fog_src}/volumetric_fog_compose.slang"
    VERTEX_ID ambient_occlusion/ao
    UNIFORM_STAGES none SAMPLER_COUNT 1 FRAGMENT_PUSH_BYTES 64 FRAGMENT_STORAGE_BUFFER_COUNT 1
    SOURCE_DEPENDENCY
      "${_volumetric_fog_src}/volumetric_fog_common.slang"
      "${_diffuse_gi_src}/roma_common.slang"
    GROUPS windows_deferred runtime
  )
endif()

# =============================================================================
# 6. Emit Portable shader_manifest.json & Aggregate Targets + Legacy Exports
# =============================================================================

set(_atlantis_manifest_path "${_atlantis_shader_out_root}/shader_manifest.json")
file(MAKE_DIRECTORY "${_atlantis_shader_out_root}")
if(_atlantis_manifest_compute_json_entries)
  file(WRITE "${_atlantis_manifest_path}"
    "{\n"
    "  \"schemaVersion\": 1,\n"
    "  \"entries\": [\n"
    "${_atlantis_manifest_json_entries}\n"
    "  ],\n"
    "  \"computeEntries\": [\n"
    "${_atlantis_manifest_compute_json_entries}\n"
    "  ]\n"
    "}\n"
  )
else()
  file(WRITE "${_atlantis_manifest_path}"
    "{\n"
    "  \"schemaVersion\": 1,\n"
    "  \"entries\": [\n"
    "${_atlantis_manifest_json_entries}\n"
    "  ],\n"
    "  \"computeEntries\": []\n"
    "}\n"
  )
endif()

add_custom_target(atlantis_all_shaders DEPENDS ${_atlantis_all_shader_targets})
add_custom_target(atlantis_runtime_shaders DEPENDS ${_atlantis_runtime_shader_targets})

set(ATLANTIS_SHADER_MANIFEST_PATH "${_atlantis_manifest_path}" PARENT_SCOPE)

# Legacy output-directory exports retained for existing test/example targets (Plan 0197 J5).
foreach(_legacy_name IN ITEMS
  minimal_mesh textured_quad lit_textured
  pbr_direct_lit pbr_direct_lit_normal_map
  pbr_direct_lit_metallic_roughness pbr_direct_lit_normal_map_metallic_roughness
  pbr_ibl pbr_ibl_normal_map
  pbr_clearcoat_ibl pbr_clearcoat_ibl_normal_map
  pbr_sheen_ibl pbr_sheen_ibl_normal_map
  pbr_anisotropic_ibl pbr_anisotropic_ibl_normal_map
  output_transform_unorm output_transform_srgb
  output_transform_shadow_grade output_transform_look_lut
  sky shadow_cast
  bloom_downsample bloom_upsample bloom_composite
  editor_ui ui_batch viewport_overlay selection_mask selection_outline
)
  set(ATLANTIS_${_legacy_name}_SHADER_OUTPUT_DIR "${ATLANTIS_${_legacy_name}_SHADER_OUTPUT_DIR}" PARENT_SCOPE)
endforeach()
if(ATLANTIS_HOST_DESKTOP)
  set(ATLANTIS_base_color_diagnostic_SHADER_OUTPUT_DIR "${ATLANTIS_base_color_diagnostic_SHADER_OUTPUT_DIR}" PARENT_SCOPE)
  set(ATLANTIS_glass_opacity_diagnostic_SHADER_OUTPUT_DIR "${ATLANTIS_glass_opacity_diagnostic_SHADER_OUTPUT_DIR}" PARENT_SCOPE)
  set(ATLANTIS_NORMAL_ROUGHNESS_SHADER_OUTPUT_DIR "${_atlantis_shader_out_root}/normal_roughness_diagnostic" PARENT_SCOPE)
  set(ATLANTIS_METALLIC_ENVIRONMENT_SHADER_OUTPUT_DIR "${_atlantis_shader_out_root}/metallic_environment_diagnostic" PARENT_SCOPE)
endif()
