add_executable(atlantis_project_model_tests
  project_model_tests.cpp
)

target_link_libraries(atlantis_project_model_tests
  PRIVATE
    Atlantis::ProjectModel
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)

target_compile_definitions(atlantis_project_model_tests PRIVATE
  ATLANTIS_PROJECT_MODEL_SOURCE_DIR="${CMAKE_SOURCE_DIR}/src/tools/project_model"
  ATLANTIS_DOCTOR_EXECUTABLE="$<TARGET_FILE:atlantis_doctor>"
)

if(ATLANTIS_HOST_DESKTOP)
  add_dependencies(atlantis_project_model_tests atlantis_doctor)
endif()

catch_discover_tests(atlantis_project_model_tests TEST_PREFIX "project_model: " DISCOVERY_MODE PRE_TEST)
