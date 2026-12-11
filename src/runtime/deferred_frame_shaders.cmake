set(probe_shader_src "${CMAKE_SOURCE_DIR}/shaders/deferred_opaque_probe")
set(probe_shader_out "${CMAKE_BINARY_DIR}/shaders/deferred_opaque_probe")
foreach(key RANGE 0 7)
  math(EXPR has_normal "${key} & 1")
  math(EXPR has_mr "(${key} >> 1) & 1")
  math(EXPR has_ao "(${key} >> 2) & 1")
  math(EXPR sampled "2 + ${has_normal} + ${has_mr} + ${has_ao}")
  set(name deferred_records_${key})
  set(wrapper "${CMAKE_BINARY_DIR}/generated/shaders/${name}.slang")
  file(GENERATE OUTPUT "${wrapper}" CONTENT
    "#define PROBE_NORMAL ${has_normal}\n#define PROBE_MR ${has_mr}\n#define PROBE_AO ${has_ao}\n#include \"${probe_shader_src}/write.slang\"\n")
  atlantis_add_slang_shader_pair(NAME "${name}" SOURCE "${wrapper}"
    VERTEX_ENTRY vertexMain FRAGMENT_ENTRY fragmentMain OUTPUT_DIR "${probe_shader_out}"
    EXPECTED_CONTRACT "deferred-records-${sampled}"
    SOURCE_DEPENDENCY "${probe_shader_src}/write.slang" "${probe_shader_src}/records.slang"
      "${probe_shader_src}/record_vertex.slang" "${CMAKE_SOURCE_DIR}/shaders/common/pbr_surface.slang")
  add_dependencies(atlantis_runtime "${name}_shaders")
endforeach()
foreach(key IN ITEMS 0 1 2 3 5 7)
  math(EXPR has_environment "${key} & 1")
  math(EXPR has_local_shadow "(${key} >> 1) & 1")
  math(EXPR has_screen_ao "(${key} >> 2) & 1")
  math(EXPR sampled "5 + 2 * ${has_environment} + ${has_local_shadow} + ${has_screen_ao}")
  set(name deferred_resolve_${key})
  set(wrapper "${CMAKE_BINARY_DIR}/generated/shaders/${name}.slang")
  file(GENERATE OUTPUT "${wrapper}" CONTENT
    "#define PROBE_ENVIRONMENT ${has_environment}\n#define PROBE_LOCAL_SHADOW ${has_local_shadow}\n#define PROBE_SCREEN_AO ${has_screen_ao}\n#define ATLANTIS_SCREEN_AO_STRENGTH 0.88\n#include \"${probe_shader_src}/resolve.slang\"\n")
  atlantis_add_slang_shader_pair(NAME "${name}" SOURCE "${wrapper}"
    VERTEX_ENTRY vertexMain FRAGMENT_ENTRY fragmentMain OUTPUT_DIR "${probe_shader_out}"
    EXPECTED_CONTRACT "deferred-resolve-${sampled}"
    SOURCE_DEPENDENCY "${probe_shader_src}/resolve.slang" "${probe_shader_src}/records.slang"
      "${probe_shader_src}/lighting.slang" "${probe_shader_src}/camera.slang"
      "${probe_shader_src}/diffuse_lighting.slang"
      "${CMAKE_SOURCE_DIR}/shaders/common/pbr_surface.slang" "${CMAKE_SOURCE_DIR}/shaders/common/local_shadow.slang")
  add_dependencies(atlantis_runtime "${name}_shaders")
endforeach()
get_property(passthrough GLOBAL PROPERTY ATLANTIS_DEFERRED_PASSTHROUGH_SHADERS)
add_dependencies(atlantis_runtime ${passthrough})
set(copy_source "${CMAKE_SOURCE_DIR}/shaders/temporal_antialiasing/taa_composite.slang")
set(copy_wrapper "${CMAKE_BINARY_DIR}/generated/shaders/deferred_copy.slang")
file(GENERATE OUTPUT "${copy_wrapper}"
  CONTENT "#define ATLANTIS_DEFERRED_COPY 1\n#include \"${copy_source}\"\n")
atlantis_add_slang_shader_pair(NAME deferred_copy SOURCE "${copy_wrapper}"
  VERTEX_ENTRY vertexMain FRAGMENT_ENTRY fragmentMain OUTPUT_DIR "${probe_shader_out}"
  EXPECTED_CONTRACT "taa_composite" SOURCE_DEPENDENCY "${copy_source}")
add_dependencies(atlantis_runtime deferred_copy_shaders)

set(gi_source "${CMAKE_SOURCE_DIR}/shaders/screen_space_diffuse_gi")
foreach(pass IN ITEMS trace compose compose_ao)
  set(ao 0)
  if(pass STREQUAL "trace")
    set(shader ssgi_trace)
    set(sampled 4)
  else()
    set(shader ssgi_compose)
    set(sampled 6)
    if(pass STREQUAL "compose_ao")
      set(ao 1)
      set(sampled 7)
    endif()
  endif()
  set(name "deferred_ssgi_${pass}")
  set(wrapper "${CMAKE_BINARY_DIR}/generated/shaders/${name}.slang")
  file(GENERATE OUTPUT "${wrapper}" CONTENT
    "#define ATLANTIS_DEFERRED_SSGI 1\n#define DEFERRED_SSGI_AO ${ao}\n#define ATLANTIS_SCREEN_AO_STRENGTH 0.88\n#include \"${gi_source}/${shader}.slang\"\n")
  atlantis_add_slang_shader_pair(NAME "${name}" SOURCE "${wrapper}"
    VERTEX_ENTRY vertexMain FRAGMENT_ENTRY fragmentMain OUTPUT_DIR "${probe_shader_out}"
    EXPECTED_CONTRACT "deferred-ssgi-${sampled}"
    SOURCE_DEPENDENCY "${gi_source}/${shader}.slang" "${gi_source}/ssgi_common.slang"
      "${gi_source}/ssgi_deferred_inputs.slang" "${probe_shader_src}/records.slang"
      "${probe_shader_src}/camera.slang" "${probe_shader_src}/diffuse_lighting.slang"
      "${CMAKE_SOURCE_DIR}/shaders/common/pbr_surface.slang")
  add_dependencies(atlantis_runtime "${name}_shaders")
endforeach()
