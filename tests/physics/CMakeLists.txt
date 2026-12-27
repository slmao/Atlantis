# Native CPU physics tests (T1 accuracy, T2 lifecycle/faults, module boundary; Spec 0344 R2).
add_executable(atlantis_physics_tests
  module_boundary_tests.cpp
  physics_world_tests.cpp
)

target_link_libraries(atlantis_physics_tests
  PRIVATE
    Atlantis::Physics
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)

target_compile_definitions(atlantis_physics_tests PRIVATE
  ATLANTIS_PHYSICS_SOURCE_DIR="${CMAKE_SOURCE_DIR}/src/physics"
)

catch_discover_tests(atlantis_physics_tests
  TEST_PREFIX "physics: "
  PROPERTIES LABELS "physics3d"
)
