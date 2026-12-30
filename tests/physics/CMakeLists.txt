# Native CPU physics tests (P0 T1/T2 + P1 T6a/T6b + P2 T7a + P3 T8a + P4-A T10a + P4-B T11a + P5 T12a/T12c + module boundary; Specs 0344-0361).
add_executable(atlantis_physics_tests
  module_boundary_tests.cpp
  physics_world_tests.cpp
  physics_p1_tests.cpp
  physics_p2_tests.cpp
  physics_p3_tests.cpp
  physics_p4a_tests.cpp
  physics_p4b_tests.cpp
  physics_p5_tests.cpp
)

target_link_libraries(atlantis_physics_tests
  PRIVATE
    Atlantis::Physics
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)

target_include_directories(atlantis_physics_tests PRIVATE
  "${CMAKE_SOURCE_DIR}/src/physics/src"
)

target_compile_definitions(atlantis_physics_tests PRIVATE
  ATLANTIS_PHYSICS_SOURCE_DIR="${CMAKE_SOURCE_DIR}/src/physics"
  ATLANTIS_PHYSICS_TESTS_DIR="${CMAKE_CURRENT_SOURCE_DIR}"
)

catch_discover_tests(atlantis_physics_tests
  TEST_PREFIX "physics: "
  PROPERTIES LABELS "physics3d"
)
