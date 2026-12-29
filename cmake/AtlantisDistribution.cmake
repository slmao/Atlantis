# Declares Windows-only precompiled SDK staging target atlantis_windows_sdk_dist (Spec 0203).
if(WIN32 AND NOT ANDROID AND ATLANTIS_CSHARP_ENABLED)
  file(READ "${CMAKE_SOURCE_DIR}/global.json" _atlantis_global_json)
  string(JSON _atlantis_dotnet_sdk GET "${_atlantis_global_json}" sdk version)

  set(_atlantis_git_commit "unknown")
  find_package(Git QUIET)
  if(GIT_FOUND)
    execute_process(
      COMMAND "${GIT_EXECUTABLE}" rev-parse --short HEAD
      WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}"
      OUTPUT_VARIABLE _atlantis_git_out
      OUTPUT_STRIP_TRAILING_WHITESPACE
      ERROR_QUIET
    )
    if(NOT "${_atlantis_git_out}" STREQUAL "")
      set(_atlantis_git_commit "${_atlantis_git_out}")
    endif()
  endif()

  set(_atlantis_sdk_props "${CMAKE_BINARY_DIR}/generated/Atlantis.Sdk.props")
  configure_file("${CMAKE_SOURCE_DIR}/cmake/templates/Atlantis.Sdk.props.in" "${_atlantis_sdk_props}" @ONLY)

  set(_atlantis_dist_root "${CMAKE_BINARY_DIR}/dist/atlantis-sdk-win-x64")
  set(_atlantis_gameplay_dll "${ATLANTIS_CSHARP_GAMEPLAY_DLL}")
  set(_atlantis_ui_core_dll "${ATLANTIS_CSHARP_UI_CORE_DLL}")
  set(_atlantis_rules_core_dll "${ATLANTIS_CSHARP_RULES_CORE_DLL}")
  set(_atlantis_engine_dll "${ATLANTIS_CSHARP_ENGINE_DLL}")
  set(_atlantis_generators_dll "${ATLANTIS_CSHARP_ENGINE_GENERATORS_DLL}")
  set(_atlantis_components_cli_dll "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}")
  set(_atlantis_ui_cli_dll "${ATLANTIS_CSHARP_UI_CLI_DLL}")
  set(_atlantis_anim_cli_dll "${ATLANTIS_CSHARP_ANIMATION_CLI_DLL}")
  set(_atlantis_vfx_cli_dll "${ATLANTIS_CSHARP_VFX_CLI_DLL}")
  set(_atlantis_editor_dir "")
  set(ATLANTIS_ANDROID_CAPI_SO "" CACHE FILEPATH "Optional prebuilt arm64-v8a libatlantis_runtime_capi.so to stage into the SDK")
  set(_atlantis_android_vvl_so "${CMAKE_SOURCE_DIR}/android/app/src/main/jniLibs/arm64-v8a/libVkLayer_khronos_validation.so")
  set(_atlantis_dist_deps
    atlantis_runtime
    atlantis_runtime_capi
    atlantis_cli_app
    atlantis_asset_cooker
    atlantis_gltf_importer
    atlantis_doctor
    atlantis_project
    atlantis_all_shaders
    atlantis_csharp_gameplay
    atlantis_csharp_ui_core
    atlantis_csharp_rules_core
    atlantis_csharp_engine
    atlantis_csharp_engine_generators
    atlantis_csharp_components_cli
    atlantis_csharp_ui_cli
    atlantis_csharp_animation_cli
    atlantis_csharp_vfx_cli
    ${ATLANTIS_minimal_cube_TARGET}
    ${ATLANTIS_ibl_studio_TARGET}
  )
  if(TARGET atlantis_editor_app)
    set(_atlantis_editor_dir "${CMAKE_BINARY_DIR}/csharp/$<CONFIG>/Atlantis.Editor")
    list(APPEND _atlantis_dist_deps atlantis_editor_app)
  endif()

  add_custom_target(atlantis_windows_sdk_dist
    COMMAND "${CMAKE_COMMAND}"
      "-DDIST_ROOT=${_atlantis_dist_root}"
      "-DENGINE_VERSION=${PROJECT_VERSION}"
      "-DGIT_COMMIT=${_atlantis_git_commit}"
      "-DBUILD_CONFIG=$<CONFIG>"
      "-DDOTNET_SDK=${_atlantis_dotnet_sdk}"
      "-DSHADER_MANIFEST=${ATLANTIS_SHADER_MANIFEST_PATH}"
      "-DRUNTIME_EXE=$<TARGET_FILE:atlantis_runtime>"
      "-DRUNTIME_CAPI_DLL=$<TARGET_FILE:atlantis_runtime_capi>"
      "-DCLI_EXE=$<TARGET_FILE:atlantis_cli_app>"
      "-DCOOKER_EXE=$<TARGET_FILE:atlantis_asset_cooker>"
      "-DIMPORTER_EXE=$<TARGET_FILE:atlantis_gltf_importer>"
      "-DDOCTOR_EXE=$<TARGET_FILE:atlantis_doctor>"
      "-DPROJECT_CLI_EXE=$<TARGET_FILE:atlantis_project>"
      "-DEDITOR_DIR=${_atlantis_editor_dir}"
      "-DMINIMAL_CUBE=${ATLANTIS_minimal_cube_ARTIFACT_PATH}"
      "-DMINIMAL_CUBE_META=${ATLANTIS_minimal_cube_METADATA_PATH}"
      "-DDEFAULT_ENV=${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
      "-DDEFAULT_ENV_META=${ATLANTIS_ibl_studio_METADATA_PATH}"
      "-DGAMEPLAY_DLL=${_atlantis_gameplay_dll}"
      "-DUI_CORE_DLL=${_atlantis_ui_core_dll}"
      "-DRULES_CORE_DLL=${_atlantis_rules_core_dll}"
      "-DENGINE_DLL=${_atlantis_engine_dll}"
      "-DGENERATORS_DLL=${_atlantis_generators_dll}"
      "-DCOMPONENTS_CLI_DLL=${_atlantis_components_cli_dll}"
      "-DUI_CLI_DLL=${_atlantis_ui_cli_dll}"
      "-DANIM_CLI_DLL=${_atlantis_anim_cli_dll}"
      "-DVFX_CLI_DLL=${_atlantis_vfx_cli_dll}"
      "-DSDK_PROPS=${_atlantis_sdk_props}"
      "-DTEMPLATE_DIR=${CMAKE_SOURCE_DIR}/templates/blank_csharp"
      "-DANDROID_HOST_ACTIVITY_CS=${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Android/AtlantisGameActivity.cs"
      "-DANDROID_CAPI_SO=${ATLANTIS_ANDROID_CAPI_SO}"
      "-DANDROID_VVL_SO=${_atlantis_android_vvl_so}"
      "-DJOLT_LICENSE_PATH=${ATLANTIS_JOLT_LICENSE_PATH}"
      -P "${CMAKE_SOURCE_DIR}/cmake/stage_windows_sdk.cmake"
    DEPENDS ${_atlantis_dist_deps}
    COMMENT "Staging precompiled Windows SDK distribution -> ${_atlantis_dist_root}"
    VERBATIM
  )
elseif(UNIX AND NOT ANDROID AND NOT APPLE AND ATLANTIS_CSHARP_ENABLED)
  # Spec 0327 / ADR 0361 D5: Linux x64 headless precompiled SDK staging target.
  file(READ "${CMAKE_SOURCE_DIR}/global.json" _atlantis_global_json)
  string(JSON _atlantis_dotnet_sdk GET "${_atlantis_global_json}" sdk version)

  set(_atlantis_git_commit "unknown")
  find_package(Git QUIET)
  if(GIT_FOUND)
    execute_process(
      COMMAND "${GIT_EXECUTABLE}" rev-parse --short HEAD
      WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}"
      OUTPUT_VARIABLE _atlantis_git_out
      OUTPUT_STRIP_TRAILING_WHITESPACE
      ERROR_QUIET
    )
    if(NOT "${_atlantis_git_out}" STREQUAL "")
      set(_atlantis_git_commit "${_atlantis_git_out}")
    endif()
  endif()

  set(_atlantis_sdk_props "${CMAKE_BINARY_DIR}/generated/Atlantis.Sdk.props")
  configure_file("${CMAKE_SOURCE_DIR}/cmake/templates/Atlantis.Sdk.props.in" "${_atlantis_sdk_props}" @ONLY)

  set(_atlantis_dist_root "${CMAKE_BINARY_DIR}/dist/atlantis-sdk-linux-x64")
  set(_atlantis_dist_deps
    atlantis_runtime
    atlantis_runtime_capi
    atlantis_cli_app
    atlantis_asset_cooker
    atlantis_gltf_importer
    atlantis_doctor
    atlantis_project
    atlantis_all_shaders
    atlantis_csharp_gameplay
    atlantis_csharp_ui_core
    atlantis_csharp_rules_core
    atlantis_csharp_engine
    atlantis_csharp_engine_generators
    atlantis_csharp_components_cli
    atlantis_csharp_ui_cli
    atlantis_csharp_animation_cli
    atlantis_csharp_vfx_cli
    ${ATLANTIS_minimal_cube_TARGET}
    ${ATLANTIS_ibl_studio_TARGET}
  )

  add_custom_target(atlantis_linux_sdk_dist
    COMMAND "${CMAKE_COMMAND}"
      "-DDIST_ROOT=${_atlantis_dist_root}"
      "-DENGINE_VERSION=${PROJECT_VERSION}"
      "-DGIT_COMMIT=${_atlantis_git_commit}"
      "-DBUILD_CONFIG=$<CONFIG>"
      "-DDOTNET_SDK=${_atlantis_dotnet_sdk}"
      "-DSHADER_MANIFEST=${ATLANTIS_SHADER_MANIFEST_PATH}"
      "-DRUNTIME_EXE=$<TARGET_FILE:atlantis_runtime>"
      "-DRUNTIME_CAPI_SO=$<TARGET_FILE:atlantis_runtime_capi>"
      "-DCLI_EXE=$<TARGET_FILE:atlantis_cli_app>"
      "-DCOOKER_EXE=$<TARGET_FILE:atlantis_asset_cooker>"
      "-DIMPORTER_EXE=$<TARGET_FILE:atlantis_gltf_importer>"
      "-DDOCTOR_EXE=$<TARGET_FILE:atlantis_doctor>"
      "-DPROJECT_CLI_EXE=$<TARGET_FILE:atlantis_project>"
      "-DMINIMAL_CUBE=${ATLANTIS_minimal_cube_ARTIFACT_PATH}"
      "-DMINIMAL_CUBE_META=${ATLANTIS_minimal_cube_METADATA_PATH}"
      "-DDEFAULT_ENV=${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
      "-DDEFAULT_ENV_META=${ATLANTIS_ibl_studio_METADATA_PATH}"
      "-DGAMEPLAY_DLL=${ATLANTIS_CSHARP_GAMEPLAY_DLL}"
      "-DUI_CORE_DLL=${ATLANTIS_CSHARP_UI_CORE_DLL}"
      "-DRULES_CORE_DLL=${ATLANTIS_CSHARP_RULES_CORE_DLL}"
      "-DENGINE_DLL=${ATLANTIS_CSHARP_ENGINE_DLL}"
      "-DGENERATORS_DLL=${ATLANTIS_CSHARP_ENGINE_GENERATORS_DLL}"
      "-DCOMPONENTS_CLI_DLL=${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}"
      "-DUI_CLI_DLL=${ATLANTIS_CSHARP_UI_CLI_DLL}"
      "-DANIM_CLI_DLL=${ATLANTIS_CSHARP_ANIMATION_CLI_DLL}"
      "-DVFX_CLI_DLL=${ATLANTIS_CSHARP_VFX_CLI_DLL}"
      "-DSDK_PROPS=${_atlantis_sdk_props}"
      "-DTEMPLATE_DIR=${CMAKE_SOURCE_DIR}/templates/blank_csharp"
      "-DJOLT_LICENSE_PATH=${ATLANTIS_JOLT_LICENSE_PATH}"
      -P "${CMAKE_SOURCE_DIR}/cmake/stage_linux_sdk.cmake"
    DEPENDS ${_atlantis_dist_deps}
    COMMENT "Staging precompiled Linux SDK distribution -> ${_atlantis_dist_root}"
    VERBATIM
  )
endif()
