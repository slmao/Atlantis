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
  src/shader_manifest.cpp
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

# Spec 0197 / ADR 0238 D2: pure, non-recursive base shader pair producer
# (vertex + fragment). Supports either legacy EXPECTED_CONTRACT or explicit
# data-driven contract flags (UNIFORM_STAGES, SAMPLER_COUNT, VERTEX_PUSH_BYTES,
# FRAGMENT_PUSH_BYTES), plus native slangc -D DEFINES.
function(atlantis_add_slang_shader_pair)
  set(options EXCLUDE_FROM_ALL VERTEX_STORAGE_BUFFER)
  set(oneValueArgs NAME SOURCE VERTEX_ENTRY FRAGMENT_ENTRY OUTPUT_DIR EXPECTED_CONTRACT
                   UNIFORM_STAGES SAMPLER_COUNT VERTEX_PUSH_BYTES FRAGMENT_PUSH_BYTES FRAGMENT_STORAGE_BUFFER_COUNT)
  set(multiValueArgs SOURCE_DEPENDENCY DEFINES)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  set(stamp "${ARG_OUTPUT_DIR}/${ARG_NAME}.stamp")
  set(cmd_args
    --slangc-path=${ATLANTIS_SLANGC_EXECUTABLE}
    --spirv-val-path=${ATLANTIS_SPIRV_VAL_EXECUTABLE}
    --source=${ARG_SOURCE}
    --vertex-entry=${ARG_VERTEX_ENTRY}
    --fragment-entry=${ARG_FRAGMENT_ENTRY}
    --output-dir=${ARG_OUTPUT_DIR}
    --stamp=${stamp}
  )
  if(DEFINED ARG_EXPECTED_CONTRACT)
    list(APPEND cmd_args "--expected-contract=${ARG_EXPECTED_CONTRACT}")
  else()
    list(APPEND cmd_args
      "--uniform-stages=${ARG_UNIFORM_STAGES}"
      "--sampler-count=${ARG_SAMPLER_COUNT}"
    )
    if(DEFINED ARG_VERTEX_PUSH_BYTES)
      list(APPEND cmd_args "--vertex-push-bytes=${ARG_VERTEX_PUSH_BYTES}")
    endif()
    if(DEFINED ARG_FRAGMENT_PUSH_BYTES)
      list(APPEND cmd_args "--fragment-push-bytes=${ARG_FRAGMENT_PUSH_BYTES}")
    endif()
    if(ARG_VERTEX_STORAGE_BUFFER)
      list(APPEND cmd_args "--vertex-storage-buffer")
    endif()
    if(DEFINED ARG_FRAGMENT_STORAGE_BUFFER_COUNT)
      list(APPEND cmd_args "--fragment-storage-buffer-count=${ARG_FRAGMENT_STORAGE_BUFFER_COUNT}")
    endif()
  endif()
  foreach(def IN LISTS ARG_DEFINES)
    list(APPEND cmd_args "--define=${def}")
  endforeach()

  add_custom_command(
    OUTPUT "${stamp}"
    BYPRODUCTS
      "${ARG_OUTPUT_DIR}/${ARG_NAME}.vert.spv" "${ARG_OUTPUT_DIR}/${ARG_NAME}.vert.refl.json"
      "${ARG_OUTPUT_DIR}/${ARG_NAME}.frag.spv" "${ARG_OUTPUT_DIR}/${ARG_NAME}.frag.refl.json"
    COMMAND ${CMAKE_COMMAND} -E make_directory "${ARG_OUTPUT_DIR}"
    COMMAND atlantis_shader_compiler ${cmd_args}
    DEPENDS ${ARG_SOURCE} ${ARG_SOURCE_DEPENDENCY} atlantis_shader_compiler
    COMMENT "Compiling and validating Slang shader pair: ${ARG_NAME}"
    VERBATIM
  )
  if(ARG_EXCLUDE_FROM_ALL)
    add_custom_target(${ARG_NAME}_shaders DEPENDS "${stamp}")
  else()
    add_custom_target(${ARG_NAME}_shaders ALL DEPENDS "${stamp}")
  endif()
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${ARG_OUTPUT_DIR}" PARENT_SCOPE)
endfunction()

# Spec 0197 / ADR 0238 D2: pure, non-recursive fragment-only shader variant
# producer. Compiles and validates ONLY the fragment stage, cross-checking
# varying inputs against VERTEX_REFLECTION (produced by VERTEX_TARGET).
function(atlantis_add_slang_fragment_variant)
  set(options EXCLUDE_FROM_ALL)
  set(oneValueArgs NAME SOURCE FRAGMENT_ENTRY VERTEX_REFLECTION VERTEX_TARGET VERTEX_SOURCE OUTPUT_DIR EXPECTED_CONTRACT
                   UNIFORM_STAGES SAMPLER_COUNT FRAGMENT_PUSH_BYTES FRAGMENT_STORAGE_BUFFER_COUNT)
  set(multiValueArgs SOURCE_DEPENDENCY DEFINES)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  set(stamp "${ARG_OUTPUT_DIR}/${ARG_NAME}.stamp")
  set(cmd_args
    --slangc-path=${ATLANTIS_SLANGC_EXECUTABLE}
    --spirv-val-path=${ATLANTIS_SPIRV_VAL_EXECUTABLE}
    --source=${ARG_SOURCE}
    --vertex-reflection=${ARG_VERTEX_REFLECTION}
    --fragment-entry=${ARG_FRAGMENT_ENTRY}
    --output-dir=${ARG_OUTPUT_DIR}
    --stamp=${stamp}
  )
  if(DEFINED ARG_EXPECTED_CONTRACT)
    list(APPEND cmd_args "--expected-contract=${ARG_EXPECTED_CONTRACT}")
  else()
    list(APPEND cmd_args
      "--uniform-stages=${ARG_UNIFORM_STAGES}"
      "--sampler-count=${ARG_SAMPLER_COUNT}"
    )
    if(DEFINED ARG_FRAGMENT_PUSH_BYTES)
      list(APPEND cmd_args "--fragment-push-bytes=${ARG_FRAGMENT_PUSH_BYTES}")
    endif()
    if(DEFINED ARG_FRAGMENT_STORAGE_BUFFER_COUNT)
      list(APPEND cmd_args "--fragment-storage-buffer-count=${ARG_FRAGMENT_STORAGE_BUFFER_COUNT}")
    endif()
  endif()
  foreach(def IN LISTS ARG_DEFINES)
    list(APPEND cmd_args "--define=${def}")
  endforeach()

  set(extra_depends ${ARG_SOURCE_DEPENDENCY})
  if(DEFINED ARG_VERTEX_SOURCE AND NOT "${ARG_VERTEX_SOURCE}" STREQUAL "${ARG_SOURCE}")
    list(APPEND extra_depends "${ARG_VERTEX_SOURCE}")
  endif()

  add_custom_command(
    OUTPUT "${stamp}"
    BYPRODUCTS
      "${ARG_OUTPUT_DIR}/${ARG_NAME}.frag.spv" "${ARG_OUTPUT_DIR}/${ARG_NAME}.frag.refl.json"
    COMMAND ${CMAKE_COMMAND} -E make_directory "${ARG_OUTPUT_DIR}"
    COMMAND atlantis_shader_compiler ${cmd_args}
    DEPENDS ${ARG_SOURCE} ${extra_depends} atlantis_shader_compiler
    COMMENT "Compiling and validating Slang fragment variant: ${ARG_NAME}"
    VERBATIM
  )
  if(ARG_EXCLUDE_FROM_ALL)
    add_custom_target(${ARG_NAME}_shaders DEPENDS "${stamp}")
  else()
    add_custom_target(${ARG_NAME}_shaders ALL DEPENDS "${stamp}")
  endif()
  if(DEFINED ARG_VERTEX_TARGET)
    add_dependencies(${ARG_NAME}_shaders ${ARG_VERTEX_TARGET})
  endif()
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${ARG_OUTPUT_DIR}" PARENT_SCOPE)
endfunction()

# Spec 0247 / ADR 0288 D3: pure, non-recursive vertex-only shader variant
# producer. Compiles and validates ONLY the vertex stage, cross-checking
# varying outputs against FRAGMENT_REFLECTION (produced by FRAGMENT_TARGET).
function(atlantis_add_slang_vertex_variant)
  set(options EXCLUDE_FROM_ALL VERTEX_STORAGE_BUFFER)
  set(oneValueArgs NAME SOURCE VERTEX_ENTRY FRAGMENT_REFLECTION FRAGMENT_TARGET FRAGMENT_SOURCE OUTPUT_DIR
                   UNIFORM_STAGES SAMPLER_COUNT VERTEX_PUSH_BYTES)
  set(multiValueArgs SOURCE_DEPENDENCY DEFINES)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  set(stamp "${ARG_OUTPUT_DIR}/${ARG_NAME}.stamp")
  set(cmd_args
    --slangc-path=${ATLANTIS_SLANGC_EXECUTABLE}
    --spirv-val-path=${ATLANTIS_SPIRV_VAL_EXECUTABLE}
    --source=${ARG_SOURCE}
    --vertex-entry=${ARG_VERTEX_ENTRY}
    --fragment-reflection=${ARG_FRAGMENT_REFLECTION}
    --output-dir=${ARG_OUTPUT_DIR}
    --stamp=${stamp}
    --uniform-stages=${ARG_UNIFORM_STAGES}
    --sampler-count=${ARG_SAMPLER_COUNT}
  )
  if(DEFINED ARG_VERTEX_PUSH_BYTES)
    list(APPEND cmd_args "--vertex-push-bytes=${ARG_VERTEX_PUSH_BYTES}")
  endif()
  if(ARG_VERTEX_STORAGE_BUFFER)
    list(APPEND cmd_args "--vertex-storage-buffer")
  endif()
  foreach(def IN LISTS ARG_DEFINES)
    list(APPEND cmd_args "--define=${def}")
  endforeach()

  set(extra_depends ${ARG_SOURCE_DEPENDENCY})
  if(DEFINED ARG_FRAGMENT_SOURCE AND NOT "${ARG_FRAGMENT_SOURCE}" STREQUAL "${ARG_SOURCE}")
    list(APPEND extra_depends "${ARG_FRAGMENT_SOURCE}")
  endif()

  add_custom_command(
    OUTPUT "${stamp}"
    BYPRODUCTS
      "${ARG_OUTPUT_DIR}/${ARG_NAME}.vert.spv" "${ARG_OUTPUT_DIR}/${ARG_NAME}.vert.refl.json"
    COMMAND ${CMAKE_COMMAND} -E make_directory "${ARG_OUTPUT_DIR}"
    COMMAND atlantis_shader_compiler ${cmd_args}
    DEPENDS ${ARG_SOURCE} ${extra_depends} atlantis_shader_compiler
    COMMENT "Compiling and validating Slang vertex variant: ${ARG_NAME}"
    VERBATIM
  )
  if(ARG_EXCLUDE_FROM_ALL)
    add_custom_target(${ARG_NAME}_shaders DEPENDS "${stamp}")
  else()
    add_custom_target(${ARG_NAME}_shaders ALL DEPENDS "${stamp}")
  endif()
  if(DEFINED ARG_FRAGMENT_TARGET)
    add_dependencies(${ARG_NAME}_shaders ${ARG_FRAGMENT_TARGET})
  endif()
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${ARG_OUTPUT_DIR}" PARENT_SCOPE)
endfunction()

# Spec 0256 / ADR 0294: standalone compute shader producer (.comp.spv + .comp.refl.json).
function(atlantis_add_slang_compute_shader)
  set(options EXCLUDE_FROM_ALL)
  set(oneValueArgs NAME SOURCE COMPUTE_ENTRY OUTPUT_DIR COMPUTE_BINDINGS COMPUTE_PUSH_BYTES)
  set(multiValueArgs SOURCE_DEPENDENCY DEFINES)
  cmake_parse_arguments(ARG "${options}" "${oneValueArgs}" "${multiValueArgs}" ${ARGN})

  set(stamp "${ARG_OUTPUT_DIR}/${ARG_NAME}.stamp")
  set(cmd_args
    --slangc-path=${ATLANTIS_SLANGC_EXECUTABLE}
    --spirv-val-path=${ATLANTIS_SPIRV_VAL_EXECUTABLE}
    --source=${ARG_SOURCE}
    --compute-entry=${ARG_COMPUTE_ENTRY}
    --compute-bindings=${ARG_COMPUTE_BINDINGS}
    --output-dir=${ARG_OUTPUT_DIR}
    --stamp=${stamp}
  )
  if(DEFINED ARG_COMPUTE_PUSH_BYTES)
    list(APPEND cmd_args "--compute-push-bytes=${ARG_COMPUTE_PUSH_BYTES}")
  endif()
  foreach(def IN LISTS ARG_DEFINES)
    list(APPEND cmd_args "--define=${def}")
  endforeach()

  add_custom_command(
    OUTPUT "${stamp}"
    BYPRODUCTS
      "${ARG_OUTPUT_DIR}/${ARG_NAME}.comp.spv" "${ARG_OUTPUT_DIR}/${ARG_NAME}.comp.refl.json"
    COMMAND ${CMAKE_COMMAND} -E make_directory "${ARG_OUTPUT_DIR}"
    COMMAND atlantis_shader_compiler ${cmd_args}
    DEPENDS ${ARG_SOURCE} ${ARG_SOURCE_DEPENDENCY} atlantis_shader_compiler
    COMMENT "Compiling and validating Slang compute shader: ${ARG_NAME}"
    VERBATIM
  )
  if(ARG_EXCLUDE_FROM_ALL)
    add_custom_target(${ARG_NAME}_shaders DEPENDS "${stamp}")
  else()
    add_custom_target(${ARG_NAME}_shaders ALL DEPENDS "${stamp}")
  endif()
  set(ATLANTIS_${ARG_NAME}_SHADER_OUTPUT_DIR "${ARG_OUTPUT_DIR}" PARENT_SCOPE)
endfunction()
