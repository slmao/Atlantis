# Pinned CPU-only deterministic Jolt Physics v5.7.0 (MIT) integration (Spec 0344 R1 / ADR 0378 D1, D5).
# Included from root CMakeLists.txt on Windows, Linux headless, and Android arm64-v8a when
# ATLANTIS_ENABLE_PHYSICS_JOLT=ON; linked privately by Atlantis::Physics only.
include_guard(GLOBAL)

if(NOT ATLANTIS_ENABLE_PHYSICS_JOLT)
  return()
endif()

include(FetchContent)

# Force Jolt options in local/cache scope before FetchContent_MakeAvailable so Jolt builds strictly
# as a static, deterministic, CPU-only library with dynamic MSVC CRT and portable x86_64 SSE4.2 / ARM64 NEON.
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(JPH_BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(TARGET_UNIT_TESTS OFF CACHE BOOL "" FORCE)
set(TARGET_HELLO_WORLD OFF CACHE BOOL "" FORCE)
set(TARGET_PERFORMANCE_TEST OFF CACHE BOOL "" FORCE)
set(TARGET_SAMPLES OFF CACHE BOOL "" FORCE)
set(TARGET_VIEWER OFF CACHE BOOL "" FORCE)
set(OVERRIDE_CXX_FLAGS OFF CACHE BOOL "" FORCE)
set(INTERPROCEDURAL_OPTIMIZATION OFF CACHE BOOL "" FORCE)
set(ENABLE_INSTALL OFF CACHE BOOL "" FORCE)
set(ENABLE_ALL_WARNINGS OFF CACHE BOOL "" FORCE)
set(USE_STATIC_MSVC_RUNTIME_LIBRARY OFF CACHE BOOL "" FORCE)
set(FLOATING_POINT_EXCEPTIONS_ENABLED OFF CACHE BOOL "" FORCE)
set(CPP_RTTI_ENABLED ON CACHE BOOL "" FORCE)
set(CPP_EXCEPTIONS_ENABLED OFF CACHE BOOL "" FORCE)
set(CROSS_PLATFORM_DETERMINISTIC ON CACHE BOOL "" FORCE)
set(DOUBLE_PRECISION OFF CACHE BOOL "" FORCE)
set(DEBUG_RENDERER_IN_DEBUG_AND_RELEASE OFF CACHE BOOL "" FORCE)
set(DEBUG_RENDERER_IN_DISTRIBUTION OFF CACHE BOOL "" FORCE)
set(PROFILER_IN_DEBUG_AND_RELEASE OFF CACHE BOOL "" FORCE)
set(PROFILER_IN_DISTRIBUTION OFF CACHE BOOL "" FORCE)
set(ENABLE_OBJECT_STREAM OFF CACHE BOOL "" FORCE)
set(JPH_USE_DX12 OFF CACHE BOOL "" FORCE)
set(JPH_USE_VK OFF CACHE BOOL "" FORCE)
set(JPH_USE_MTL OFF CACHE BOOL "" FORCE)
set(JPH_USE_CPU_COMPUTE OFF CACHE BOOL "" FORCE)

# Lock portable x86_64 SIMD baseline (SSE4.1+SSE4.2, no AVX/AVX2/F16C/FMADD; matches AtlantisTextureCodecs.cmake).
set(USE_SSE4_1 ON CACHE BOOL "" FORCE)
set(USE_SSE4_2 ON CACHE BOOL "" FORCE)
set(USE_AVX OFF CACHE BOOL "" FORCE)
set(USE_AVX2 OFF CACHE BOOL "" FORCE)
set(USE_AVX512 OFF CACHE BOOL "" FORCE)
set(USE_LZCNT OFF CACHE BOOL "" FORCE)
set(USE_TZCNT OFF CACHE BOOL "" FORCE)
set(USE_F16C OFF CACHE BOOL "" FORCE)
set(USE_FMADD OFF CACHE BOOL "" FORCE)

FetchContent_Declare(
  JoltPhysics
  URL https://github.com/jrouwe/JoltPhysics/archive/cf16769bb0ede9c45d57d06068ff0689e9702f5c.tar.gz
  URL_HASH SHA256=4a6b3fed152fd0fa3d9a855f0e8ed06e74ecd5fa1021ae2e1fc3249c30d769bd
  DOWNLOAD_EXTRACT_TIMESTAMP TRUE
  SOURCE_SUBDIR Build
)
FetchContent_MakeAvailable(JoltPhysics)

if(TARGET Jolt)
  # Treat Jolt headers as SYSTEM so Atlantis /W4 /WX and -Wall -Wextra -Werror builds stay clean.
  get_target_property(_atlantis_jolt_inc Jolt INTERFACE_INCLUDE_DIRECTORIES)
  if(_atlantis_jolt_inc)
    set_target_properties(Jolt PROPERTIES INTERFACE_SYSTEM_INCLUDE_DIRECTORIES "${_atlantis_jolt_inc}")
  endif()
  if(UNIX AND NOT APPLE)
    set_target_properties(Jolt PROPERTIES POSITION_INDEPENDENT_CODE ON)
  endif()
  if(ANDROID)
    target_compile_options(Jolt PRIVATE -femulated-tls)
  endif()
  if(NOT TARGET Jolt::Jolt)
    add_library(Jolt::Jolt ALIAS Jolt)
  endif()
endif()

set(ATLANTIS_JOLT_LICENSE_PATH "${joltphysics_SOURCE_DIR}/LICENSE" CACHE INTERNAL
    "Path to Jolt Physics MIT LICENSE for SDK staging")
