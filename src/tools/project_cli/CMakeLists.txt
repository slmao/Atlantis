# Atlantis Tools: unified project workflow CLI library and desktop executable (Spec 0206 / Spec 0327 / ADR 0247 / ADR 0361).
add_library(atlantis_project_cli_lib STATIC
  src/project_cli.cpp
  $<$<BOOL:${WIN32}>:src/process_win32.cpp>
  $<$<NOT:$<BOOL:${WIN32}>>:src/process_posix.cpp>
)
add_library(Atlantis::ProjectCli ALIAS atlantis_project_cli_lib)

target_include_directories(atlantis_project_cli_lib
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

target_link_libraries(atlantis_project_cli_lib
  PUBLIC
    Atlantis::ProjectModel
  PRIVATE
    atlantis_compiler_warnings
)

if(ATLANTIS_HOST_DESKTOP)
  add_executable(atlantis_project main.cpp)
  target_link_libraries(atlantis_project
    PRIVATE
      Atlantis::ProjectCli
      atlantis_compiler_warnings
  )
endif()
