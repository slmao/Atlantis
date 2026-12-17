# Unit and module-boundary tests for Atlantis::ProjectCli / atlantis_project (Spec 0206).
add_executable(atlantis_project_cli_tests
  project_cli_tests.cpp
)

target_link_libraries(atlantis_project_cli_tests
  PRIVATE
    Atlantis::ProjectCli
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)

target_compile_definitions(atlantis_project_cli_tests PRIVATE
  ATLANTIS_PROJECT_CLI_SOURCE_DIR="${CMAKE_SOURCE_DIR}/src/tools/project_cli"
  ATLANTIS_BLANK_CSHARP_TEMPLATE_DIR="${CMAKE_SOURCE_DIR}/templates/blank_csharp"
)

catch_discover_tests(atlantis_project_cli_tests
  TEST_PREFIX "project_cli: "
  DISCOVERY_MODE PRE_TEST
)
