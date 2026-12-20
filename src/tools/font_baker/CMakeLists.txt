add_library(atlantis_font_baker_lib STATIC
  font_baker.cpp
)

target_include_directories(atlantis_font_baker_lib
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}
)

target_link_libraries(atlantis_font_baker_lib
  PUBLIC
    Atlantis::Core
  PRIVATE
    atlantis_compiler_warnings
    Stb::Stb
)

add_executable(atlantis_font_baker
  main.cpp
)

target_link_libraries(atlantis_font_baker
  PRIVATE
    atlantis_font_baker_lib
    atlantis_compiler_warnings
)
