# Stages a relocatable Linux x64 headless Atlantis SDK directory and emits sdk_manifest.json (Spec 0327 / ADR 0361 D5).
foreach(req IN ITEMS DIST_ROOT ENGINE_VERSION GIT_COMMIT BUILD_CONFIG DOTNET_SDK
                     SHADER_MANIFEST RUNTIME_EXE RUNTIME_CAPI_SO CLI_EXE COOKER_EXE IMPORTER_EXE DOCTOR_EXE
                     PROJECT_CLI_EXE MINIMAL_CUBE MINIMAL_CUBE_META DEFAULT_ENV DEFAULT_ENV_META
                     GAMEPLAY_DLL ENGINE_DLL GENERATORS_DLL SDK_PROPS TEMPLATE_DIR)
  if(NOT DEFINED ${req} OR "${${req}}" STREQUAL "")
    message(FATAL_ERROR "stage_linux_sdk.cmake: missing required variable ${req}")
  endif()
endforeach()

file(REMOVE_RECURSE "${DIST_ROOT}")
file(MAKE_DIRECTORY "${DIST_ROOT}/bin" "${DIST_ROOT}/shaders" "${DIST_ROOT}/assets"
                    "${DIST_ROOT}/sdk/dotnet" "${DIST_ROOT}/templates")

# Copy native ELF executables and libatlantis_runtime_capi.so preserving executable permissions.
foreach(_pair IN ITEMS
    "${RUNTIME_EXE}:atlantis_runtime"
    "${RUNTIME_CAPI_SO}:libatlantis_runtime_capi.so"
    "${CLI_EXE}:atlantis"
    "${COOKER_EXE}:atlantis_asset_cooker"
    "${IMPORTER_EXE}:atlantis_gltf_importer"
    "${DOCTOR_EXE}:atlantis_doctor"
    "${PROJECT_CLI_EXE}:atlantis_project")
  string(REPLACE ":" ";" _parts "${_pair}")
  list(GET _parts 0 _src)
  list(GET _parts 1 _dst_name)
  file(COPY_FILE "${_src}" "${DIST_ROOT}/bin/${_dst_name}")
  file(CHMOD "${DIST_ROOT}/bin/${_dst_name}"
       PERMISSIONS OWNER_READ OWNER_WRITE OWNER_EXECUTE GROUP_READ GROUP_EXECUTE WORLD_READ WORLD_EXECUTE)
endforeach()

# Copy shader_manifest.json and every unique SPIR-V / reflection file it references.
get_filename_component(_shader_src_dir "${SHADER_MANIFEST}" DIRECTORY)
file(COPY_FILE "${SHADER_MANIFEST}" "${DIST_ROOT}/shaders/shader_manifest.json")
file(READ "${SHADER_MANIFEST}" _sm_json)
string(JSON _entry_count LENGTH "${_sm_json}" entries)
math(EXPR _last_idx "${_entry_count} - 1")
set(_copied_shaders "")
if(_entry_count GREATER 0)
  foreach(_i RANGE 0 ${_last_idx})
    foreach(_field IN ITEMS vertexSpirv vertexReflection fragmentSpirv fragmentReflection)
      string(JSON _rel GET "${_sm_json}" entries ${_i} ${_field})
      list(FIND _copied_shaders "${_rel}" _seen)
      if(_seen EQUAL -1)
        list(APPEND _copied_shaders "${_rel}")
        get_filename_component(_dst_parent "${DIST_ROOT}/shaders/${_rel}" DIRECTORY)
        file(MAKE_DIRECTORY "${_dst_parent}")
        file(COPY_FILE "${_shader_src_dir}/${_rel}" "${DIST_ROOT}/shaders/${_rel}")
      endif()
    endforeach()
  endforeach()
endif()
string(JSON _compute_type ERROR_VARIABLE _compute_err TYPE "${_sm_json}" computeEntries)
if(NOT _compute_err AND "${_compute_type}" STREQUAL "ARRAY")
  string(JSON _compute_count LENGTH "${_sm_json}" computeEntries)
  if(_compute_count GREATER 0)
    math(EXPR _last_cidx "${_compute_count} - 1")
    foreach(_i RANGE 0 ${_last_cidx})
      foreach(_field IN ITEMS computeSpirv computeReflection)
        string(JSON _rel GET "${_sm_json}" computeEntries ${_i} ${_field})
        list(FIND _copied_shaders "${_rel}" _seen)
        if(_seen EQUAL -1)
          list(APPEND _copied_shaders "${_rel}")
          get_filename_component(_dst_parent "${DIST_ROOT}/shaders/${_rel}" DIRECTORY)
          file(MAKE_DIRECTORY "${_dst_parent}")
          file(COPY_FILE "${_shader_src_dir}/${_rel}" "${DIST_ROOT}/shaders/${_rel}")
        endif()
      endforeach()
    endforeach()
  endif()
endif()

file(COPY_FILE "${MINIMAL_CUBE}" "${DIST_ROOT}/assets/minimal_cube.amesh")
file(COPY_FILE "${MINIMAL_CUBE_META}" "${DIST_ROOT}/assets/minimal_cube.amesh.meta")
file(COPY_FILE "${DEFAULT_ENV}" "${DIST_ROOT}/assets/default_environment.aenv")
file(COPY_FILE "${DEFAULT_ENV_META}" "${DIST_ROOT}/assets/default_environment.aenv.meta")

file(COPY_FILE "${GAMEPLAY_DLL}" "${DIST_ROOT}/sdk/dotnet/Atlantis.Gameplay.dll")
if(DEFINED UI_CORE_DLL AND NOT "${UI_CORE_DLL}" STREQUAL "" AND EXISTS "${UI_CORE_DLL}")
  file(COPY_FILE "${UI_CORE_DLL}" "${DIST_ROOT}/sdk/dotnet/Atlantis.Ui.Core.dll")
endif()
if(DEFINED RULES_CORE_DLL AND NOT "${RULES_CORE_DLL}" STREQUAL "" AND EXISTS "${RULES_CORE_DLL}")
  file(COPY_FILE "${RULES_CORE_DLL}" "${DIST_ROOT}/sdk/dotnet/Atlantis.Rules.Core.dll")
endif()
file(COPY_FILE "${ENGINE_DLL}" "${DIST_ROOT}/sdk/dotnet/Atlantis.Engine.dll")
file(COPY_FILE "${GENERATORS_DLL}" "${DIST_ROOT}/sdk/dotnet/Atlantis.Engine.Generators.dll")

set(_components_tool_json "null")
if(DEFINED COMPONENTS_CLI_DLL AND NOT "${COMPONENTS_CLI_DLL}" STREQUAL "" AND EXISTS "${COMPONENTS_CLI_DLL}")
  get_filename_component(_ccli_dir "${COMPONENTS_CLI_DLL}" DIRECTORY)
  file(COPY_FILE "${COMPONENTS_CLI_DLL}" "${DIST_ROOT}/sdk/dotnet/Atlantis.ComponentsCli.dll")
  if(EXISTS "${_ccli_dir}/Atlantis.ComponentsCli.runtimeconfig.json")
    file(COPY_FILE "${_ccli_dir}/Atlantis.ComponentsCli.runtimeconfig.json" "${DIST_ROOT}/sdk/dotnet/Atlantis.ComponentsCli.runtimeconfig.json")
  endif()
  if(EXISTS "${_ccli_dir}/Atlantis.ComponentsCli.deps.json")
    file(COPY_FILE "${_ccli_dir}/Atlantis.ComponentsCli.deps.json" "${DIST_ROOT}/sdk/dotnet/Atlantis.ComponentsCli.deps.json")
  endif()
  set(_components_tool_json "\"sdk/dotnet/Atlantis.ComponentsCli.dll\"")
endif()

set(_ui_tool_json "null")
if(DEFINED UI_CLI_DLL AND NOT "${UI_CLI_DLL}" STREQUAL "" AND EXISTS "${UI_CLI_DLL}")
  get_filename_component(_uicli_dir "${UI_CLI_DLL}" DIRECTORY)
  file(MAKE_DIRECTORY "${DIST_ROOT}/sdk/dotnet/ui_tool")
  foreach(_uf IN ITEMS Atlantis.Ui.Cli.dll Atlantis.Ui.Cli.runtimeconfig.json Atlantis.Ui.Cli.deps.json
                       Atlantis.Ui.Authoring.dll Atlantis.Ui.Core.dll)
    if(EXISTS "${_uicli_dir}/${_uf}")
      file(COPY_FILE "${_uicli_dir}/${_uf}" "${DIST_ROOT}/sdk/dotnet/ui_tool/${_uf}")
    endif()
  endforeach()
  set(_ui_tool_json "\"sdk/dotnet/ui_tool/Atlantis.Ui.Cli.dll\"")
endif()

set(_anim_tool_json "null")
if(DEFINED ANIM_CLI_DLL AND NOT "${ANIM_CLI_DLL}" STREQUAL "" AND EXISTS "${ANIM_CLI_DLL}")
  get_filename_component(_animcli_dir "${ANIM_CLI_DLL}" DIRECTORY)
  file(MAKE_DIRECTORY "${DIST_ROOT}/sdk/dotnet/anim_tool")
  foreach(_af IN ITEMS Atlantis.Animation.Cli.dll Atlantis.Animation.Cli.runtimeconfig.json Atlantis.Animation.Cli.deps.json
                       Atlantis.Animation.Authoring.dll Atlantis.Engine.dll Atlantis.Gameplay.dll Atlantis.Ui.Core.dll)
    if(EXISTS "${_animcli_dir}/${_af}")
      file(COPY_FILE "${_animcli_dir}/${_af}" "${DIST_ROOT}/sdk/dotnet/anim_tool/${_af}")
    endif()
  endforeach()
  set(_anim_tool_json "\"sdk/dotnet/anim_tool/Atlantis.Animation.Cli.dll\"")
endif()

set(_vfx_tool_json "null")
if(DEFINED VFX_CLI_DLL AND NOT "${VFX_CLI_DLL}" STREQUAL "" AND EXISTS "${VFX_CLI_DLL}")
  get_filename_component(_vfxcli_dir "${VFX_CLI_DLL}" DIRECTORY)
  file(MAKE_DIRECTORY "${DIST_ROOT}/sdk/dotnet/vfx_tool")
  foreach(_vf IN ITEMS Atlantis.Vfx.Cli.dll Atlantis.Vfx.Cli.runtimeconfig.json Atlantis.Vfx.Cli.deps.json
                       Atlantis.Vfx.Authoring.dll)
    if(EXISTS "${_vfxcli_dir}/${_vf}")
      file(COPY_FILE "${_vfxcli_dir}/${_vf}" "${DIST_ROOT}/sdk/dotnet/vfx_tool/${_vf}")
    endif()
  endforeach()
  set(_vfx_tool_json "\"sdk/dotnet/vfx_tool/Atlantis.Vfx.Cli.dll\"")
endif()

file(COPY_FILE "${SDK_PROPS}" "${DIST_ROOT}/sdk/dotnet/Atlantis.Sdk.props")
file(COPY "${TEMPLATE_DIR}" DESTINATION "${DIST_ROOT}/templates")
if(DEFINED JOLT_LICENSE_PATH AND NOT "${JOLT_LICENSE_PATH}" STREQUAL "" AND EXISTS "${JOLT_LICENSE_PATH}")
  file(MAKE_DIRECTORY "${DIST_ROOT}/third_party/JoltPhysics")
  file(COPY_FILE "${JOLT_LICENSE_PATH}" "${DIST_ROOT}/third_party/JoltPhysics/LICENSE")
endif()

string(CONCAT _manifest_content "{\n"
  "  \"schemaVersion\": 1,\n"
  "  \"engineVersion\": \"${ENGINE_VERSION}\",\n"
  "  \"gitCommit\": \"${GIT_COMMIT}\",\n"
  "  \"platform\": \"linux-x64\",\n"
  "  \"configuration\": \"${BUILD_CONFIG}\",\n"
  "  \"dotnetSdk\": \"${DOTNET_SDK}\",\n"
  "  \"shaderManifest\": \"shaders/shader_manifest.json\",\n"
  "  \"tools\": {\n"
  "    \"runtime\": \"bin/atlantis_runtime\",\n"
  "    \"runtimeCapi\": \"bin/libatlantis_runtime_capi.so\",\n"
  "    \"cli\": \"bin/atlantis\",\n"
  "    \"assetCooker\": \"bin/atlantis_asset_cooker\",\n"
  "    \"gltfImporter\": \"bin/atlantis_gltf_importer\",\n"
  "    \"doctor\": \"bin/atlantis_doctor\",\n"
  "    \"projectCli\": \"bin/atlantis_project\",\n"
  "    \"editor\": null,\n"
  "    \"componentsTool\": ${_components_tool_json},\n"
  "    \"uiTool\": ${_ui_tool_json},\n"
  "    \"animTool\": ${_anim_tool_json},\n"
  "    \"vfxTool\": ${_vfx_tool_json}\n"
  "  },\n"
  "  \"assets\": {\n"
  "    \"minimalCube\": \"assets/minimal_cube.amesh\",\n"
  "    \"minimalCubeMeta\": \"assets/minimal_cube.amesh.meta\",\n"
  "    \"defaultEnvironment\": \"assets/default_environment.aenv\",\n"
  "    \"defaultEnvironmentMeta\": \"assets/default_environment.aenv.meta\"\n"
  "  },\n"
  "  \"managedAssemblies\": {\n"
  "    \"gameplay\": \"sdk/dotnet/Atlantis.Gameplay.dll\",\n"
  "    \"engine\": \"sdk/dotnet/Atlantis.Engine.dll\",\n"
  "    \"msbuildProps\": \"sdk/dotnet/Atlantis.Sdk.props\"\n"
  "  },\n"
  "  \"templates\": {\n"
  "    \"blankCsharp\": \"templates/blank_csharp\"\n"
  "  }\n"
  "}\n")
file(WRITE "${DIST_ROOT}/sdk_manifest.json" "${_manifest_content}")
message(STATUS "Staged Atlantis Linux SDK (${ENGINE_VERSION}, ${BUILD_CONFIG}) -> ${DIST_ROOT}")
