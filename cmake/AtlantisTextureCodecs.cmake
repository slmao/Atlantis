# Host-only block-compression codecs for atlantis_asset_cooker (Spec 0329 / ADR 0363).
# Included from root CMakeLists.txt strictly inside if(NOT ANDROID); never linked
# into AssetSystem, RHI, VulkanBackend, Runtime, or Android builds.
include_guard(GLOBAL)

if(ANDROID)
  message(FATAL_ERROR "AtlantisTextureCodecs.cmake is host-only and must never be included on Android.")
endif()

include(FetchContent)

# 1. bc7enc_rdo (richgel999/bc7enc_rdo, MIT) — BC7 encoder for Windows/Linux targets.
FetchContent_Declare(
  bc7enc_rdo
  URL https://github.com/richgel999/bc7enc_rdo/archive/b9438627eef73a1157e84201b6fa6eb2ffd6d9f0.tar.gz
  URL_HASH SHA256=bbb33d1dbb6178a3a2c044956c3cc0b8ea9fc2f2903824379dd86f87d53b64c6
  DOWNLOAD_EXTRACT_TIMESTAMP TRUE
  SOURCE_SUBDIR atlantis_no_cmake_project
)
FetchContent_MakeAvailable(bc7enc_rdo)

add_library(atlantis_bc7enc STATIC
  ${bc7enc_rdo_SOURCE_DIR}/bc7enc.cpp
)
target_include_directories(atlantis_bc7enc SYSTEM PUBLIC ${bc7enc_rdo_SOURCE_DIR})
target_compile_definitions(atlantis_bc7enc PRIVATE $<$<BOOL:${MSVC}>:_CRT_SECURE_NO_WARNINGS>)
add_library(Bc7Enc::Bc7Enc ALIAS atlantis_bc7enc)

# 2. ARM astc-encoder v5.7.1 (ARM-software/astc-encoder, Apache-2.0) — ASTC 4x4 encoder for Android/macOS/iOS targets.
FetchContent_Declare(
  astc_encoder
  URL https://github.com/ARM-software/astc-encoder/archive/refs/tags/5.7.1.tar.gz
  URL_HASH SHA256=37ff3928c4c156fb3ac0d1adb5df144ff9c5cdbc8a8e1ffeb20229cc7f35c767
  DOWNLOAD_EXTRACT_TIMESTAMP TRUE
  SOURCE_SUBDIR atlantis_no_cmake_project
)
FetchContent_MakeAvailable(astc_encoder)

set(_astc_src "${astc_encoder_SOURCE_DIR}/Source")
add_library(atlantis_astcenc STATIC
  ${_astc_src}/astcenc_averages_and_directions.cpp
  ${_astc_src}/astcenc_block_sizes.cpp
  ${_astc_src}/astcenc_color_quantize.cpp
  ${_astc_src}/astcenc_color_unquantize.cpp
  ${_astc_src}/astcenc_compress_symbolic.cpp
  ${_astc_src}/astcenc_compute_variance.cpp
  ${_astc_src}/astcenc_decompress_symbolic.cpp
  ${_astc_src}/astcenc_diagnostic_trace.cpp
  ${_astc_src}/astcenc_entry.cpp
  ${_astc_src}/astcenc_find_best_partitioning.cpp
  ${_astc_src}/astcenc_ideal_endpoints_and_weights.cpp
  ${_astc_src}/astcenc_image.cpp
  ${_astc_src}/astcenc_integer_sequence.cpp
  ${_astc_src}/astcenc_mathlib.cpp
  ${_astc_src}/astcenc_mathlib_softfloat.cpp
  ${_astc_src}/astcenc_partition_tables.cpp
  ${_astc_src}/astcenc_percentile_tables.cpp
  ${_astc_src}/astcenc_pick_best_endpoint_format.cpp
  ${_astc_src}/astcenc_quantization.cpp
  ${_astc_src}/astcenc_symbolic_physical.cpp
  ${_astc_src}/astcenc_weight_align.cpp
  ${_astc_src}/astcenc_weight_quant_xfer_tables.cpp
)
target_include_directories(atlantis_astcenc SYSTEM PUBLIC ${_astc_src})
target_compile_definitions(atlantis_astcenc PRIVATE $<$<BOOL:${MSVC}>:_CRT_SECURE_NO_WARNINGS>)

if(CMAKE_SYSTEM_PROCESSOR MATCHES "^(AMD64|x86_64|x64)$")
  target_compile_definitions(atlantis_astcenc PRIVATE
    ASTCENC_NEON=0
    ASTCENC_SVE=0
    ASTCENC_SSE=41
    ASTCENC_AVX=0
    ASTCENC_POPCNT=1
    ASTCENC_F16C=0
    ASTCENC_X86_GATHERS=0
  )
  target_compile_options(atlantis_astcenc PRIVATE
    $<$<CXX_COMPILER_ID:MSVC>:/wd4324 /fp:precise>
    $<$<OR:$<CXX_COMPILER_ID:GNU>,$<CXX_COMPILER_ID:Clang>,$<CXX_COMPILER_ID:AppleClang>>:-msse4.1 -mpopcnt -fno-math-errno>
  )
elseif(CMAKE_SYSTEM_PROCESSOR MATCHES "^(arm64|ARM64|aarch64)$")
  target_compile_definitions(atlantis_astcenc PRIVATE
    ASTCENC_NEON=1
    ASTCENC_SVE=0
    ASTCENC_SSE=0
    ASTCENC_AVX=0
    ASTCENC_POPCNT=0
    ASTCENC_F16C=0
    ASTCENC_X86_GATHERS=0
  )
else()
  target_compile_definitions(atlantis_astcenc PRIVATE
    ASTCENC_NEON=0
    ASTCENC_SVE=0
    ASTCENC_SSE=0
    ASTCENC_AVX=0
    ASTCENC_POPCNT=0
    ASTCENC_F16C=0
    ASTCENC_X86_GATHERS=0
  )
endif()

add_library(AstcEnc::AstcEnc ALIAS atlantis_astcenc)
