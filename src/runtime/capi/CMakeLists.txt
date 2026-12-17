# Runtime-owned pure-C11 shared library peer entry point (Spec 0205 / ADR 0246).
add_library(atlantis_runtime_capi SHARED
  src/runtime_capi.cpp
)
add_library(Atlantis::RuntimeCapi ALIAS atlantis_runtime_capi)

target_include_directories(atlantis_runtime_capi
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

target_compile_definitions(atlantis_runtime_capi
  PRIVATE
    ATLANTIS_RUNTIME_CAPI_EXPORTS
)

target_link_libraries(atlantis_runtime_capi
  PRIVATE
    Atlantis::RuntimeHost
    Atlantis::RemoteServer
    atlantis_compiler_warnings
)
