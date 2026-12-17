# Native C11 conformance and Vulkan GPU tests for atlantis_runtime_capi (Spec 0205).
add_executable(atlantis_runtime_capi_tests
  capi_header_c11_test.c
  runtime_capi_tests.cpp
)

set_source_files_properties(capi_header_c11_test.c PROPERTIES
  LANGUAGE C
  C_STANDARD 11
  C_STANDARD_REQUIRED ON
  C_EXTENSIONS OFF
)

target_link_libraries(atlantis_runtime_capi_tests
  PRIVATE
    Atlantis::RuntimeCapi
    Atlantis::AssetSystem
    Atlantis::Platform
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)

target_compile_definitions(atlantis_runtime_capi_tests PRIVATE
  ATLANTIS_ASSET_CATALOG_PATH="${ATLANTIS_ASSET_CATALOG_PATH}"
  ATLANTIS_CAPI_DEFAULT_SCENE_GUID="${ATLANTIS_integrated_showcase_demo_scene_GUID}"
  ATLANTIS_CAPI_SHADER_MANIFEST_PATH="${ATLANTIS_SHADER_MANIFEST_PATH}"
  ATLANTIS_CAPI_ENV_ARTIFACT_PATH="${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
  ATLANTIS_CAPI_ENV_METADATA_PATH="${ATLANTIS_ibl_studio_METADATA_PATH}"
)

add_dependencies(atlantis_runtime_capi_tests
  atlantis_runtime_capi
  atlantis_runtime_shaders
  atlantis_asset_catalog
  ${ATLANTIS_ibl_studio_TARGET}
)

add_custom_command(TARGET atlantis_runtime_capi_tests POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
    "$<TARGET_FILE:atlantis_runtime_capi>"
    "$<TARGET_FILE_DIR:atlantis_runtime_capi_tests>"
  COMMENT "Copying atlantis_runtime_capi.dll next to atlantis_runtime_capi_tests"
)

catch_discover_tests(atlantis_runtime_capi_tests
  TEST_PREFIX "runtime_capi: "
  DISCOVERY_MODE PRE_TEST
  WORKING_DIRECTORY "$<TARGET_FILE_DIR:atlantis_runtime_capi_tests>"
)
