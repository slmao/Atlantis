add_executable(atlantis_font_baker_tests
  font_baker_tests.cpp
)

target_link_libraries(atlantis_font_baker_tests
  PRIVATE
    atlantis_font_baker_lib
    Catch2::Catch2WithMain
    atlantis_compiler_warnings
)

catch_discover_tests(atlantis_font_baker_tests TEST_PREFIX "font_baker: " DISCOVERY_MODE PRE_TEST)
