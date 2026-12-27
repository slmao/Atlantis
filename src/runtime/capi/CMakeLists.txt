# Runtime-owned pure-C11 shared library peer entry point (Spec 0205 / Spec 0235 / ADR 0246 / ADR 0276).
add_library(atlantis_runtime_capi SHARED
  src/runtime_capi.cpp
  src/physics_capi.cpp
)
add_library(Atlantis::RuntimeCapi ALIAS atlantis_runtime_capi)

if(ANDROID)
  # Match NDK libc++_static emulated TLS so dlopen under ARM64 native bridges (e.g. Houdini) never hits TLSDESC.
  target_compile_options(atlantis_runtime_capi PRIVATE -femulated-tls)
  target_sources(atlantis_runtime_capi PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/../android/android_log_sink.cpp
  )
  target_include_directories(atlantis_runtime_capi PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/../android
  )
endif()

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
    Atlantis::Physics
    Atlantis::RuntimeHost
    Atlantis::RemoteServer
    atlantis_compiler_warnings
    $<$<BOOL:${ANDROID}>:Atlantis::PlatformAndroidEntry>
    $<$<BOOL:${ANDROID}>:log>
    $<$<BOOL:${ANDROID}>:android>
    $<$<BOOL:${ANDROID}>:aaudio>
    $<$<AND:$<BOOL:${UNIX}>,$<NOT:$<BOOL:${ANDROID}>>,$<NOT:$<BOOL:${APPLE}>>>:${CMAKE_DL_LIBS}>
)
