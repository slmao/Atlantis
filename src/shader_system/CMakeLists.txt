# See Plan 0008 Section 1 for this target/dependency graph. Core-only:
# no RHI, no Vulkan, no Slang, no OS-process API anywhere in this
# target's sources or public headers.
add_library(atlantis_shader_system STATIC
  src/json_parser.cpp
  src/reflection_metadata.cpp
  src/reflection_loader.cpp
  src/slang_json_transform.cpp
  src/descriptor_contract.cpp
  src/command_line.cpp
  src/version_provenance.cpp
)
add_library(Atlantis::ShaderSystem ALIAS atlantis_shader_system)

target_include_directories(atlantis_shader_system
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

target_link_libraries(atlantis_shader_system
  PUBLIC
    Atlantis::Core
  PRIVATE
    atlantis_compiler_warnings
)

# See Plan 0008 Section 1/6: the ONLY target in the repository with a
# compile-time dependency on both Atlantis::ShaderSystem and
# Atlantis::RHI. PUBLIC on both because its own public header
# (vertex_input_mapping.h) returns atlantis::rhi::VertexInputLayout,
# built from an atlantis::shader_system::ReflectionMetadata input -- any
# consumer of this header necessarily sees both types.
add_library(atlantis_shader_system_rhi_integration STATIC
  rhi_integration/src/vertex_input_mapping.cpp
)
add_library(Atlantis::ShaderSystemRhiIntegration ALIAS atlantis_shader_system_rhi_integration)

target_include_directories(atlantis_shader_system_rhi_integration
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/rhi_integration/include
)

target_link_libraries(atlantis_shader_system_rhi_integration
  PUBLIC
    Atlantis::ShaderSystem
    Atlantis::RHI
  PRIVATE
    atlantis_compiler_warnings
)

# Plan 0008 Section 7: a single shader pair's producer, as a stamp-based,
# all-or-nothing transaction. The OUTPUT is a single stamp file, not the
# four real artifacts -- CMake's own dependency graph only ever asks
# "does ${NAME}.stamp exist and is it newer than DEPENDS" to decide
# whether this custom command needs to (re)run; the four real files are
# BYPRODUCTS (per the official CMake documentation's own definition:
# files the command is expected to produce but whose own modification
# time is not the staleness signal). Callable by any directory processed
# after this one in the same configure run (root CMakeLists.txt's own
# add_subdirectory() ordering comment) -- e.g.
# shaders/minimal_renderer/CMakeLists.txt (Section 8).
function(atlantis_add_slang_shader_pair)
  set(options "")
  set(oneValueArgs NAME SOURCE VERTEX_ENTRY FRAGMENT_ENTRY OUTPUT_DIR EXPECTED_CONTRACT)
  set(multiValueArgs SOURCE_DEPENDENCY)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  if(ARG_EXPECTED_CONTRACT MATCHES "^(ssgi:)?(minimal-renderer|textured-material|sky|((screen-ao:)?(local-shadow:)?(lit-textured|pbr-.*)))$")
    list(APPEND ARG_SOURCE_DEPENDENCY "${CMAKE_SOURCE_DIR}/shaders/common/diffuse_gi_output.slang")
  endif()

  if(ARG_EXPECTED_CONTRACT MATCHES "^((ssgi|screen-ao|local-shadow|planar-reflection):)*pbr-(direct-lit|ibl)(-|$)")
    list(APPEND ARG_SOURCE_DEPENDENCY "${CMAKE_SOURCE_DIR}/shaders/common/pbr_surface.slang")
    list(REMOVE_DUPLICATES ARG_SOURCE_DEPENDENCY)
  endif()

  set(stamp "${ARG_OUTPUT_DIR}/${ARG_NAME}.stamp")
  add_custom_command(
    OUTPUT "${stamp}"
    BYPRODUCTS
      "${ARG_OUTPUT_DIR}/${ARG_NAME}.vert.spv" "${ARG_OUTPUT_DIR}/${ARG_NAME}.vert.refl.json"
      "${ARG_OUTPUT_DIR}/${ARG_NAME}.frag.spv" "${ARG_OUTPUT_DIR}/${ARG_NAME}.frag.refl.json"
    COMMAND atlantis_shader_compiler
      --slangc-path=${ATLANTIS_SLANGC_EXECUTABLE}
      --spirv-val-path=${ATLANTIS_SPIRV_VAL_EXECUTABLE}
      --source=${ARG_SOURCE} --vertex-entry=${ARG_VERTEX_ENTRY} --fragment-entry=${ARG_FRAGMENT_ENTRY}
      --output-dir=${ARG_OUTPUT_DIR} --expected-contract=${ARG_EXPECTED_CONTRACT}
      --stamp=${stamp}
    DEPENDS ${ARG_SOURCE} ${ARG_SOURCE_DEPENDENCY} atlantis_shader_compiler
    COMMENT "Compiling and validating Slang shader pair: ${ARG_NAME}"
    VERBATIM
  )
  if(ARG_EXPECTED_CONTRACT MATCHES "^deferred-(records|resolve)-")
    add_custom_target(${ARG_NAME}_shaders DEPENDS "${stamp}")
  else()
    add_custom_target(${ARG_NAME}_shaders ALL DEPENDS "${stamp}")
  endif()
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${ARG_OUTPUT_DIR}" PARENT_SCOPE)

  if(WIN32 AND ARG_NAME MATCHES "^(minimal_mesh|textured_quad|lit_textured|local_shadow_lit_textured|pbr_(clearcoat|sheen|anisotropic)_ibl(_normal_map)?)$")
    set(variant "deferred_passthrough_${ARG_NAME}")
    set(wrapper "${CMAKE_BINARY_DIR}/generated/shaders/${variant}.slang")
    file(GENERATE OUTPUT "${wrapper}"
      CONTENT "#define ATLANTIS_DEFERRED_PASSTHROUGH 1\n#include \"${ARG_SOURCE}\"\n")
    atlantis_add_slang_shader_pair(NAME "${variant}" SOURCE "${wrapper}"
      VERTEX_ENTRY "${ARG_VERTEX_ENTRY}" FRAGMENT_ENTRY "${ARG_FRAGMENT_ENTRY}"
      OUTPUT_DIR "${CMAKE_BINARY_DIR}/shaders/deferred_opaque_probe"
      EXPECTED_CONTRACT "deferred-passthrough:${ARG_EXPECTED_CONTRACT}"
      SOURCE_DEPENDENCY "${ARG_SOURCE}" ${ARG_SOURCE_DEPENDENCY}
        "${CMAKE_SOURCE_DIR}/shaders/deferred_opaque_probe/records.slang")
    set_property(GLOBAL APPEND PROPERTY ATLANTIS_DEFERRED_PASSTHROUGH_SHADERS "${variant}_shaders")
  endif()

  if(ARG_EXPECTED_CONTRACT MATCHES "^(minimal-renderer|textured-material|sky|((screen-ao:)?(local-shadow:)?(lit-textured|pbr-.*)))$")
    set(variant "${ARG_NAME}")
    set(wrapper "${CMAKE_BINARY_DIR}/generated/shaders/ssgi_${variant}.slang")
    file(GENERATE OUTPUT "${wrapper}"
      CONTENT "#define ATLANTIS_SSGI 1\n#include \"${ARG_SOURCE}\"\n")
    atlantis_add_slang_shader_pair(
      NAME "ssgi_${variant}" SOURCE "${wrapper}"
      VERTEX_ENTRY "${ARG_VERTEX_ENTRY}" FRAGMENT_ENTRY "${ARG_FRAGMENT_ENTRY}"
      OUTPUT_DIR "${CMAKE_BINARY_DIR}/shaders/screen_space_diffuse_gi"
      EXPECTED_CONTRACT "ssgi:${ARG_EXPECTED_CONTRACT}"
      SOURCE_DEPENDENCY "${ARG_SOURCE}" ${ARG_SOURCE_DEPENDENCY})
    set_property(GLOBAL APPEND PROPERTY ATLANTIS_SSGI_SHADER_TARGETS "ssgi_${variant}_shaders")
  endif()

  if(ARG_EXPECTED_CONTRACT MATCHES "^(lit-textured|pbr-(direct-lit|ibl)(-|$))")
    set(variant "local_shadow_${ARG_NAME}")
    set(wrapper "${CMAKE_BINARY_DIR}/generated/shaders/${variant}.slang")
    file(GENERATE OUTPUT "${wrapper}"
      CONTENT "#define ATLANTIS_LOCAL_SHADOW 1\n#include \"${ARG_SOURCE}\"\n")
    atlantis_add_slang_shader_pair(
      NAME "${variant}" SOURCE "${wrapper}"
      VERTEX_ENTRY "${ARG_VERTEX_ENTRY}" FRAGMENT_ENTRY "${ARG_FRAGMENT_ENTRY}"
      OUTPUT_DIR "${CMAKE_BINARY_DIR}/shaders/local_shadow"
      EXPECTED_CONTRACT "local-shadow:${ARG_EXPECTED_CONTRACT}"
      SOURCE_DEPENDENCY "${ARG_SOURCE}" ${ARG_SOURCE_DEPENDENCY}
        "${CMAKE_SOURCE_DIR}/shaders/common/local_shadow.slang")
    set_property(GLOBAL APPEND PROPERTY ATLANTIS_LOCAL_SHADOW_SHADER_TARGETS "${variant}_shaders")
  endif()
  if(ARG_EXPECTED_CONTRACT MATCHES "^pbr-ibl(-|$)")
    foreach(shadow IN ITEMS off on)
      set(variant "ao_${ARG_NAME}")
      set(shadowDefine "")
      set(contract "screen-ao:${ARG_EXPECTED_CONTRACT}")
      if(shadow STREQUAL "on")
        # The combined normal, packed-MR and material AO path already uses all nine slots.
        if(ARG_EXPECTED_CONTRACT MATCHES "^pbr-ibl-normal-map-occlusion-packed")
          continue()
        endif()
        set(variant "ao_local_shadow_${ARG_NAME}")
        set(shadowDefine "#define ATLANTIS_LOCAL_SHADOW 1\n")
        set(contract "screen-ao:local-shadow:${ARG_EXPECTED_CONTRACT}")
      endif()
      set(wrapper "${CMAKE_BINARY_DIR}/generated/shaders/${variant}.slang")
      file(GENERATE OUTPUT "${wrapper}"
        CONTENT "#define ATLANTIS_SCREEN_AO 1\n#define ATLANTIS_SCREEN_AO_STRENGTH 0.88\n${shadowDefine}#include \"${ARG_SOURCE}\"\n")
      atlantis_add_slang_shader_pair(
        NAME "${variant}" SOURCE "${wrapper}"
        VERTEX_ENTRY "${ARG_VERTEX_ENTRY}" FRAGMENT_ENTRY "${ARG_FRAGMENT_ENTRY}"
        OUTPUT_DIR "${CMAKE_BINARY_DIR}/shaders/ambient_occlusion"
        EXPECTED_CONTRACT "${contract}"
        SOURCE_DEPENDENCY "${ARG_SOURCE}" ${ARG_SOURCE_DEPENDENCY}
          "${CMAKE_SOURCE_DIR}/shaders/common/local_shadow.slang")
      set_property(GLOBAL APPEND PROPERTY ATLANTIS_AO_SHADER_TARGETS "${variant}_shaders")
    endforeach()
  endif()
  if(ARG_EXPECTED_CONTRACT MATCHES "^pbr-(direct-lit|ibl)(-|$)" AND NOT ARG_EXPECTED_CONTRACT MATCHES "without-specular$")
    set(variant "planar_${ARG_NAME}")
    set(wrapper "${CMAKE_BINARY_DIR}/generated/shaders/${variant}.slang")
    file(GENERATE OUTPUT "${wrapper}"
      CONTENT "#define ATLANTIS_PLANAR_REFLECTION 1\n#include \"${ARG_SOURCE}\"\n")
    atlantis_add_slang_shader_pair(
      NAME "${variant}" SOURCE "${wrapper}"
      VERTEX_ENTRY "${ARG_VERTEX_ENTRY}" FRAGMENT_ENTRY "${ARG_FRAGMENT_ENTRY}"
      OUTPUT_DIR "${CMAKE_BINARY_DIR}/shaders/planar_reflection"
      EXPECTED_CONTRACT "planar-reflection:${ARG_EXPECTED_CONTRACT}"
      SOURCE_DEPENDENCY "${ARG_SOURCE}" ${ARG_SOURCE_DEPENDENCY}
        "${CMAKE_SOURCE_DIR}/shaders/common/planar_reflection.slang")
    set_property(GLOBAL APPEND PROPERTY ATLANTIS_PLANAR_REFLECTION_SHADER_TARGETS "${variant}_shaders")
  endif()
endfunction()

# Known, human-reviewed multi-config behavior (Plan 0008 Section 7/9's
# own sequential Debug/Release regression test, run against a real
# throwaway fixture during this Plan's own implementation): the FIRST
# time a second configuration (e.g. Release, after Debug has already
# built once in the same binary tree) builds this target, the shader
# pair is recompiled exactly once, even though neither the stamp nor
# SOURCE is actually stale. Root cause, confirmed by timestamp
# inspection: DEPENDS above includes the atlantis_shader_compiler
# TARGET (ADR-0029's "build the tool, then use it" idiom); that target
# is built per-configuration, so a new configuration's own first build
# of it produces a freshly-timestamped executable newer than the
# already-existing, configuration-independent stamp -- CMake's own
# dependency check correctly (per its own documented behavior) treats
# that as "a DEPENDS input is newer than OUTPUT" and reruns once.
# Verified NOT to recur on any later build of an already-built
# configuration (Release's second build, and Debug's own subsequent
# builds, are true no-ops) -- this is a one-time, self-resolving cost
# per newly-introduced configuration, not an ongoing staleness-tracking
# failure, and the published artifact remains single, shared, and
# correct across configurations throughout. Human Review confirmed this
# does not call ADR-0031's configuration-independent-artifact decision
# into question and does not require the "unsupported concurrent
# multi-config" escalation Section 12 defines for a genuine conflicting-
# rule symptom.
