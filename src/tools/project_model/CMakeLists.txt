# Spec 0203 / ADR 0244: standalone project manifest, SDK manifest validation, and atlantis_doctor.
add_library(atlantis_project_model STATIC
  src/json_util.cpp
  src/semver.cpp
  src/project_manifest.cpp
  src/project_diagnostics.cpp
  src/sdk_manifest.cpp
)
add_library(Atlantis::ProjectModel ALIAS atlantis_project_model)

target_include_directories(atlantis_project_model
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

target_link_libraries(atlantis_project_model
  PUBLIC
    Atlantis::Core
    Atlantis::AssetSystem
    Atlantis::ShaderSystem
  PRIVATE
    atlantis_compiler_warnings
)

if(ATLANTIS_HOST_DESKTOP)
  add_executable(atlantis_doctor doctor_main.cpp)
  target_include_directories(atlantis_doctor PRIVATE ${CMAKE_CURRENT_SOURCE_DIR} ${Vulkan_INCLUDE_DIRS})
  target_link_libraries(atlantis_doctor
    PRIVATE
      Atlantis::ProjectModel
      atlantis_compiler_warnings
      $<$<AND:$<BOOL:${UNIX}>,$<NOT:$<BOOL:${ANDROID}>>,$<NOT:$<BOOL:${APPLE}>>>:${CMAKE_DL_LIBS}>
  )
endif()
