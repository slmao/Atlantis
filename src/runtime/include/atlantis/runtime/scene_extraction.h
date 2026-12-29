#pragma once

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/result.h>
#include <atlantis/world/camera.h>
#include <atlantis/world/light.h>
#include <atlantis/world/renderable.h>
#include <atlantis/world/scene_instantiation.h>

#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
#include <type_traits>
#include <variant>
#include <functional>
#include <vector>

namespace atlantis::runtime {

using Mat4 = std::array<float, 16>;

// Plan 0019 Section P14: promoted from an anonymous-namespace-local
// helper (scene_extraction.cpp's own pre-existing Vec3, used internally
// by extractCameraMatrices()) to this public header, since
// computeLambertianDiffuse() (P14, below) needs a public, nameable
// Vec3 parameter/return type. scene_extraction.cpp's own internal
// helpers (length(), cross()) now operate on this single, public
// definition instead of a separate, file-local one -- one Vec3 type in
// this file, not two.
struct Vec3 {
  float x = 0.0f;
  float y = 0.0f;
  float z = 0.0f;
};

// See docs/specs/0014-world-scene-foundation.md,
// docs/adr/0051-world-to-renderer-extraction-and-asset-resolution-boundary.md.
// Runtime-private: atlantis::runtime remains Runtime's own internal
// namespace, nothing here is consumed by any other module. Factored out
// of runtime_application.cpp's own anonymous namespace so this pure,
// GPU-independent logic is unit-testable (no Device, no GPU, no World
// instance required -- except the collect*() functions at the end of this
// header, which read a baked scene).
enum class SceneExtractionError {
  NoActiveCamera,
  DegenerateCameraForward,  // column 2's own world-space image has near-zero length
  DegenerateCameraBasis,    // forward is (near-)parallel to the canonical world-up axis
  UnresolvedMeshAsset,      // a Renderable's AssetId matches no known, resolved asset
  // Plan 0018 Section P9: a sibling enumerator, not a new family -- the
  // identical per-entity, per-frame resolution-failure class
  // UnresolvedMeshAsset already names, applied to a material AssetId
  // instead of a mesh one.
  UnresolvedMaterialAsset,
  // Plan 0019 Section P8: mirrors DegenerateCameraForward's own
  // near-zero-length check, applied to a Directional Light's own
  // world-matrix-derived direction instead of a camera's own forward
  // vector.
  DegenerateLightDirection,
  // ADR-0134 D2 (Spec 0067 R2): a lit entity's world 3x3 is degenerate --
  // checkInvertibleNormalTransform() -- so no normal direction exists.
  DegenerateWorldTransform,
};

struct CameraMatrices {
  Mat4 view;
  Mat4 projection;
};

// Plan 0040 (Q2 ruling): Runtime-side capacity constant. The Asset
// System's own kMaxPointLightsPerScene (scene grammar gates) carries the
// same value; tests/runtime ties them by static_assert because ADR-0043
// forbids Asset System including this (Runtime) header. ADR-0088:
// N = 64 (ruling O2), one uniform buffer, 15.3% of the guaranteed
// maxUniformBufferRange floor.
inline constexpr std::uint32_t kMaxPointLights = 64;

// Plan 0019 Section P7: the single authoritative field table's own
// direct C++ transcription -- see docs/plans/0019-lighting-foundation.md P7
// for the full, offset-by-offset rationale. Appended immediately after
// the existing 128-byte camera view+projection block inside the same
// uniform Buffer (runtime_application.cpp / P9) -- this struct's own
// sizeof() is the exact byte count appended, no gap, no overlap.
// Milestone 6's own real Slang reflection JSON cross-check (P7
// requirement 7) confirmed this table matches the compiled
// lit_textured.slang CameraUniform layout exactly (offsets 128/132/136/
// 144/176 in the absolute buffer, i.e. 0/4/8/16/48 relative to this
// struct's own start).
struct alignas(16) FrameLightingData {
  std::uint32_t directionalLightCount = 0;  // offset 0
  std::uint32_t pointLightCount = 0;        // offset 4
  std::uint32_t localShadowPointSlot = 0;  // offset 8 -- point index + 1
  std::uint32_t directionalShadowCascadeCount = 0;  // offset 12 -- 0/1 = legacy single map, 4 = 4-cascade CSM
  struct alignas(16) DirectionalLightGpu {
    float direction[3] = {};  // offset 0 (within this 32-byte element)
    float shadowPcf = 0.0f;   // offset 12, 0 or 1
    float color[3] = {};      // offset 16
    float intensity = 0.0f;   // offset 28
  } directionalLights[1]{};   // offset 16, 32 bytes total, array stride 32
  struct alignas(16) PointLightGpu {
    float position[3] = {};   // offset 0
    float range = 0.0f;       // offset 12
    float color[3] = {};      // offset 16
    float intensity = 0.0f;   // offset 28
  } pointLights[kMaxPointLights]{};  // offset 48, 2048 bytes total (Plan 0040: was 4), array stride 32
};
static_assert(std::is_standard_layout_v<FrameLightingData>);
static_assert(std::is_standard_layout_v<FrameLightingData::DirectionalLightGpu>);
static_assert(std::is_standard_layout_v<FrameLightingData::PointLightGpu>);
static_assert(alignof(FrameLightingData) == 16);
static_assert(offsetof(FrameLightingData, directionalLightCount) == 0);
static_assert(offsetof(FrameLightingData, pointLightCount) == 4);
static_assert(offsetof(FrameLightingData, localShadowPointSlot) == 8);
static_assert(offsetof(FrameLightingData, directionalShadowCascadeCount) == 12);
static_assert(offsetof(FrameLightingData, directionalLights) == 16);
static_assert(offsetof(FrameLightingData, pointLights) == 48);
static_assert(offsetof(FrameLightingData::DirectionalLightGpu, direction) == 0);
static_assert(offsetof(FrameLightingData::DirectionalLightGpu, shadowPcf) == 12);
static_assert(offsetof(FrameLightingData::DirectionalLightGpu, color) == 16);
static_assert(offsetof(FrameLightingData::DirectionalLightGpu, intensity) == 28);
static_assert(offsetof(FrameLightingData::PointLightGpu, position) == 0);
static_assert(offsetof(FrameLightingData::PointLightGpu, range) == 12);
static_assert(offsetof(FrameLightingData::PointLightGpu, color) == 16);
static_assert(offsetof(FrameLightingData::PointLightGpu, intensity) == 28);
static_assert(sizeof(FrameLightingData::DirectionalLightGpu) == 32);
static_assert(sizeof(FrameLightingData::PointLightGpu) == 32);
static_assert(sizeof(FrameLightingData) == 2096);  // Plan 0040: 48 + 64 * 32 (was 176)
static_assert(alignof(FrameLightingData::DirectionalLightGpu) == 16);
static_assert(alignof(FrameLightingData::PointLightGpu) == 16);

// ADR-0062's own Accepted Amendment (Plan 0023 Milestone 2): a new,
// separate, tail-only struct appended after the existing, completely
// unmodified 304-byte CameraMatrices+FrameLightingData region -- never
// widening either of them. Keep the tail pad explicit.
struct alignas(16) CameraWorldPositionData {
  float x = 0.0f;  // offset 0 (buffer offset 2224 since Plan 0040; 304 before)
  float y = 0.0f;
  float z = 0.0f;
  float _pad = 0.0f;  // offset 12 (buffer offset 2236) -- explicit, not implicit
};
static_assert(std::is_standard_layout_v<CameraWorldPositionData>);
static_assert(alignof(CameraWorldPositionData) == 16);
static_assert(offsetof(CameraWorldPositionData, x) == 0);
static_assert(offsetof(CameraWorldPositionData, y) == 4);
static_assert(offsetof(CameraWorldPositionData, z) == 8);
static_assert(offsetof(CameraWorldPositionData, _pad) == 12);
static_assert(sizeof(CameraWorldPositionData) == 16);

// Plan 0043 P5 (Spec 0043 R4, ADR-0091 Decision 3): the height-fog tail,
// the camera uniform's last region. HLSL/Slang constant-buffer packing
// puts `density` in the same 16-byte slot as the float3 `color`, and
// the explicit `_pad` rounds the region to 32 bytes. density == 0 is
// fog off, and every writer writes this region every frame -- the
// buffer is not zero-initialised, so an unwritten tail is garbage.
struct alignas(16) FogData {
  float color[3] = {1.0f, 1.0f, 1.0f};  // offset 0 (buffer offset 2512)
  float density = 0.0f;                 // offset 12
  float height = 0.0f;                  // offset 16
  float heightFalloff = 0.0f;           // offset 20
  float maxOpacity = 1.0f;              // offset 24
  float sunInscatter = 0.0f;            // offset 28 -- Spec 0342 Mie sun-scatter (0.0 = off)
};
static_assert(std::is_standard_layout_v<FogData>);
static_assert(alignof(FogData) == 16);
static_assert(offsetof(FogData, color) == 0);
static_assert(offsetof(FogData, density) == 12);
static_assert(offsetof(FogData, height) == 16);
static_assert(offsetof(FogData, heightFalloff) == 20);
static_assert(offsetof(FogData, maxOpacity) == 24);
static_assert(offsetof(FogData, sunInscatter) == 28);
static_assert(sizeof(FogData) == 32);

// Plan 0061 Stage 2 (Spec 0061 Revision 1 S2-R1/S2-R3, ADR-0122 D1-D2): the
// clustered light association, appended to the camera uniform block after
// FogData. One 64-bit mask per cluster: bit j set when point light j may
// reach the cluster -- the mask width is kMaxPointLights. Cluster
// c = x + Cx * (y + Cy * z); x/y tile clip-space xy (y = 0 at the top, the
// projection's own flipped convention), z slices view depth: slice 0 is
// [zNear, z1], slices 1..Cz-1 are exponential from z1 to zFar.
inline constexpr std::uint32_t kClusterGridX = 12;
inline constexpr std::uint32_t kClusterGridY = 7;
inline constexpr std::uint32_t kClusterGridZ = 16;
inline constexpr std::uint32_t kClusterCount = kClusterGridX * kClusterGridY * kClusterGridZ;
inline constexpr float kClusterNearSliceFarZ = 3.0f;  // z1, Revision 1 S2-Inv-2's drafting value
static_assert(kMaxPointLights == 64, "a cluster mask is one 64-bit word pair: kMaxPointLights is its width (ADR-0122)");
static_assert(kClusterCount % 2 == 0, "masks pack two clusters per std140 uint4");

// The shader declares `uint4 clusterGrid; float4 clusterSlicing;
// uint4 clusterMasks[kClusterCount / 2];` -- masks[2c] is cluster c's bits
// 0-31, masks[2c + 1] its bits 32-63, two clusters per uint4 element.
struct alignas(16) ClusterLightData {
  std::uint32_t grid[4] = {kClusterGridX, kClusterGridY, kClusterGridZ, 0};  // offset 0
  float slicing[4] = {};                    // offset 16: zNear, z1, zFar, logScale = (Cz - 1) / ln(zFar / z1)
  std::uint32_t masks[kClusterCount * 2] = {};  // offset 32
};
static_assert(std::is_standard_layout_v<ClusterLightData>);
static_assert(offsetof(ClusterLightData, grid) == 0);
static_assert(offsetof(ClusterLightData, slicing) == 16);
static_assert(offsetof(ClusterLightData, masks) == 32);
static_assert(sizeof(ClusterLightData) == 32 + 8 * kClusterCount);

// Plan 0040 Milestone 0 (human-ruled O1): the camera/lighting uniform
// Buffer's total byte size, derived from its named parts -- the value the
// eleven .slang CameraUniform declarations describe and
// pbr_reflection_cross_check_tests.cpp proves against live slangc
// reflection. Two regions are shader-side-only (no C++ struct in this
// header): 144 = the 9-float4 irradiance SH9 tail, 128 = the light-space
// view+projection pair; Plan 0043 appends FogData after them.
// runtime_application.cpp allocated only 464 here from Plan 0027 M9
// until 2026-09-21 -- a 128-byte every-frame overrun this constant
// exists to make unrepresentable.
//
// Plan 0040 Milestone 2: the region offsets are derived the same way, so
// no writer carries a hand-computed float index (the Runtime and the PBR
// fixtures wrote at cameraData + 32 + 44 / + 80 / + 116 until the
// 4 -> 64 widening moved every one of them by 1920 bytes).
inline constexpr std::uint32_t kDirectionalShadowCascadeCount = 4;
inline constexpr std::array<float, kDirectionalShadowCascadeCount> kDirectionalShadowSplitRatios{0.05f, 0.15f, 0.30f,
                                                                                                  1.0f};

// Spec 0230 / ADR 0271: 4-cascade directional shadow tail appended after ClusterLightData.
struct alignas(16) DirectionalShadowCascadeData {
  Mat4 viewProjection[kDirectionalShadowCascadeCount]{};  // offset 0 (256 bytes)
  float splits[4] = {};                                   // offset 256: view-space far split distances [s0..s3]
  float texelWorldSize[4] = {};                           // offset 272: world meters per shadow texel per cascade
  float depthSpan[4] = {};                                // offset 288: ortho depth span per cascade (meters)
  float params[4] = {};                                   // offset 304: {tileSizePx, invAtlasSize, 0, 0}
};
static_assert(std::is_standard_layout_v<DirectionalShadowCascadeData>);
static_assert(alignof(DirectionalShadowCascadeData) == 16);
static_assert(offsetof(DirectionalShadowCascadeData, viewProjection) == 0);
static_assert(offsetof(DirectionalShadowCascadeData, splits) == 256);
static_assert(offsetof(DirectionalShadowCascadeData, texelWorldSize) == 272);
static_assert(offsetof(DirectionalShadowCascadeData, depthSpan) == 288);
static_assert(offsetof(DirectionalShadowCascadeData, params) == 304);
static_assert(sizeof(DirectionalShadowCascadeData) == 320);

// Spec 0289 / ADR 0326 D1: per-light spot-cone parameters matching FrameLightingData::pointLights[64].
// packedCones == 0u selects the unmodified omnidirectional point-light branch.
// Otherwise: low 16 bits = IEEE-754 f16 cosOuter, high 16 bits = IEEE-754 f16 invCosSpan.
struct alignas(16) LocalLightSpotData {
  struct alignas(16) SpotConeGpu {
    float direction[3] = {};        // offset 0: unit world light direction (from light toward scene)
    std::uint32_t packedCones = 0;  // offset 12: 0 = point light, else (f16(invCosSpan) << 16) | f16(cosOuter)
  } spotCones[kMaxPointLights]{};   // offset 0, 1024 bytes total, array stride 16
};
static_assert(std::is_standard_layout_v<LocalLightSpotData>);
static_assert(std::is_standard_layout_v<LocalLightSpotData::SpotConeGpu>);
static_assert(alignof(LocalLightSpotData) == 16);
static_assert(alignof(LocalLightSpotData::SpotConeGpu) == 16);
static_assert(offsetof(LocalLightSpotData::SpotConeGpu, direction) == 0);
static_assert(offsetof(LocalLightSpotData::SpotConeGpu, packedCones) == 12);
static_assert(sizeof(LocalLightSpotData::SpotConeGpu) == 16);
static_assert(sizeof(LocalLightSpotData) == 1024);

// Spec 0289 / ADR 0326 D3: per-frame global vegetation wind parameters.
// directionStrengthTime[2] (strength) <= 0 disables wind globally.
struct alignas(16) VegetationWindData {
  float directionStrengthTime[4] = {1.0f, 0.0f, 0.0f, 0.0f};  // {dirX, dirZ, strength, timeSeconds}
  float params[4] = {1.0f, 0.25f, 0.15f, 1.0f};               // {gustFrequency, gustSpatialScale, flutterStrength, heightScale}
};
static_assert(std::is_standard_layout_v<VegetationWindData>);
static_assert(alignof(VegetationWindData) == 16);
static_assert(offsetof(VegetationWindData, directionStrengthTime) == 0);
static_assert(offsetof(VegetationWindData, params) == 16);
static_assert(sizeof(VegetationWindData) == 32);

// Spec 0356 / ADR 0390: analytical physical sky atmosphere & lockstep drifting cloud shadow tail (112 B).
// skyParams0[0] <= 0.5 disables procedural sky; cloudParams0[1] <= 0 disables cloud shadows (exact early-out).
struct alignas(16) SkyAtmosphereData {
  float skyParams0[4] = {0.0f, 2.5f, 1.0f, 1.0f};          // {enabled, turbidity, rayleighScale, mieScale}
  float skyParams1[4] = {0.76f, 0.0f, 0.9999f, 1.0f};      // {mieG, sunDiskIntensity, sunDiskCosRadius, exposure}
  float skyParams2[4] = {1.0f, 1.0f, 1.0f, 0.18f};         // {zenithTint.rgb, groundHorizonBlend}
  float skyParams3[4] = {0.82f, 0.88f, 0.96f, 0.0f};       // {horizonTint.rgb, cloudLayerOpacity}
  float skyParams4[4] = {0.14f, 0.15f, 0.13f, 0.0f};       // {groundAlbedo.rgb, cloudSilverLining}
  float cloudParams0[4] = {0.0f, 0.0f, 180.0f, 2.0f};      // {coverage, shadowStrength, scaleMeters, sharpness}
  float cloudParams1[4] = {0.0f, 0.0f, 450.0f, 0.0f};      // {windOffsetX, windOffsetZ, altitudeMeters, reserved}
};
static_assert(std::is_standard_layout_v<SkyAtmosphereData>);
static_assert(alignof(SkyAtmosphereData) == 16);
static_assert(offsetof(SkyAtmosphereData, skyParams0) == 0);
static_assert(offsetof(SkyAtmosphereData, skyParams1) == 16);
static_assert(offsetof(SkyAtmosphereData, skyParams2) == 32);
static_assert(offsetof(SkyAtmosphereData, skyParams3) == 48);
static_assert(offsetof(SkyAtmosphereData, skyParams4) == 64);
static_assert(offsetof(SkyAtmosphereData, cloudParams0) == 80);
static_assert(offsetof(SkyAtmosphereData, cloudParams1) == 96);
static_assert(sizeof(SkyAtmosphereData) == 112);

// Pure-CPU 256-sample Fibonacci sphere integration of procedural sky radiance into L2 irradiance SH (float4[9]).
[[nodiscard]] std::array<float, 36> computeProceduralSkyIrradianceSh(const SkyAtmosphereData& sky,
                                                                     const Vec3& sunDirToLight,
                                                                     const std::array<float, 3>& sunColor,
                                                                     float sunIntensity, bool hasSun) noexcept;

// Deterministic IEEE-754 binary16 conversion (round-to-nearest-even) matching Slang's f16tof32().
[[nodiscard]] inline std::uint16_t packFloatToHalf(float value) noexcept {
  const std::uint32_t bits = std::bit_cast<std::uint32_t>(value);
  const std::uint32_t sign = (bits >> 16u) & 0x8000u;
  const std::uint32_t exp = (bits >> 23u) & 0xFFu;
  const std::uint32_t mant = bits & 0x7FFFFFu;
  if (exp == 0xFFu) {
    return static_cast<std::uint16_t>(sign | 0x7C00u | (mant != 0u ? 0x0200u : 0u));
  }
  const int halfExp = static_cast<int>(exp) - 127 + 15;
  if (halfExp >= 31) {
    return static_cast<std::uint16_t>(sign | 0x7BFFu);  // clamp overflow to max finite f16 (65504)
  }
  if (halfExp <= 0) {
    if (halfExp < -10) return static_cast<std::uint16_t>(sign);
    const std::uint32_t subMant = (mant | 0x800000u) >> static_cast<std::uint32_t>(14 - halfExp);
    const std::uint32_t roundBit = (mant | 0x800000u) & (1u << static_cast<std::uint32_t>(13 - halfExp));
    return static_cast<std::uint16_t>(sign | (subMant + (roundBit != 0u ? 1u : 0u)));
  }
  std::uint32_t halfMant = mant >> 13u;
  const std::uint32_t remainder = mant & 0x1FFFu;
  if (remainder > 0x1000u || (remainder == 0x1000u && (halfMant & 1u) != 0u)) {
    ++halfMant;
    if (halfMant == 0x400u) {
      halfMant = 0u;
      if (halfExp + 1 >= 31) return static_cast<std::uint16_t>(sign | 0x7BFFu);
      return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(halfExp + 1) << 10u));
    }
  }
  return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(halfExp) << 10u) | halfMant);
}

[[nodiscard]] inline float unpackHalfToFloat(std::uint16_t h) noexcept {
  const std::uint32_t sign = (static_cast<std::uint32_t>(h) & 0x8000u) << 16u;
  const std::uint32_t exp = (static_cast<std::uint32_t>(h) >> 10u) & 0x1Fu;
  const std::uint32_t mant = static_cast<std::uint32_t>(h) & 0x3FFu;
  if (exp == 0u) {
    if (mant == 0u) return std::bit_cast<float>(sign);
    std::uint32_t m = mant;
    std::uint32_t e = 127u - 14u;
    while ((m & 0x400u) == 0u) {
      m <<= 1u;
      --e;
    }
    m &= 0x3FFu;
    return std::bit_cast<float>(sign | (e << 23u) | (m << 13u));
  }
  if (exp == 31u) {
    return std::bit_cast<float>(sign | 0x7F800000u | (mant << 13u));
  }
  return std::bit_cast<float>(sign | ((exp + (127u - 15u)) << 23u) | (mant << 13u));
}

[[nodiscard]] inline std::uint32_t packSpotConeHalf2(float innerConeRadians, float outerConeRadians) noexcept {
  const float cosOuter = std::clamp(std::cos(outerConeRadians), 0.0f, 0.9999f);
  const float cosInner = std::clamp(std::cos(innerConeRadians), cosOuter, 1.0f);
  const float invCosSpan = std::min(1.0f / std::max(cosInner - cosOuter, 1e-4f), 65504.0f);
  const std::uint16_t lo = packFloatToHalf(cosOuter);
  const std::uint16_t hi = packFloatToHalf(invCosSpan);
  const std::uint32_t packed = (static_cast<std::uint32_t>(hi) << 16u) | static_cast<std::uint32_t>(lo);
  return packed != 0u ? packed : 0x3C000000u;
}

inline constexpr std::size_t kCameraUniformLightingOffsetBytes = sizeof(CameraMatrices);
inline constexpr std::size_t kCameraUniformWorldPositionOffsetBytes =
    kCameraUniformLightingOffsetBytes + sizeof(FrameLightingData);
inline constexpr std::size_t kCameraUniformIrradianceShOffsetBytes =
    kCameraUniformWorldPositionOffsetBytes + sizeof(CameraWorldPositionData);
inline constexpr std::size_t kCameraUniformLightSpaceOffsetBytes =
    kCameraUniformIrradianceShOffsetBytes + 144 /* SH9: float4[9] */;
inline constexpr std::size_t kCameraUniformFogOffsetBytes =
    kCameraUniformLightSpaceOffsetBytes + 128 /* light-space view + projection */;
inline constexpr std::size_t kCameraUniformClusterOffsetBytes = kCameraUniformFogOffsetBytes + sizeof(FogData);
inline constexpr std::size_t kCameraUniformShadowCascadeOffsetBytes =
    kCameraUniformClusterOffsetBytes + sizeof(ClusterLightData);
inline constexpr std::size_t kCameraUniformSpotOffsetBytes =
    kCameraUniformShadowCascadeOffsetBytes + sizeof(DirectionalShadowCascadeData);
inline constexpr std::size_t kCameraUniformWindOffsetBytes =
    kCameraUniformSpotOffsetBytes + sizeof(LocalLightSpotData);
inline constexpr std::size_t kCameraUniformSkyAtmosphereOffsetBytes =
    kCameraUniformWindOffsetBytes + sizeof(VegetationWindData);
inline constexpr std::size_t kCameraUniformBufferSizeBytes =
    kCameraUniformSkyAtmosphereOffsetBytes + sizeof(SkyAtmosphereData);
// Plan 0040: 128 / 2224 / 2240 / 2384 at N = 64 (lit_textured's shorter
// block ends at 2224); Plan 0043: FogData at 2512, total 2544.
// pbr_reflection_cross_check_tests.cpp proves each against live slangc
// reflection of the shaders.
static_assert(kCameraUniformLightingOffsetBytes == 128);
static_assert(kCameraUniformWorldPositionOffsetBytes == 2224);
static_assert(kCameraUniformIrradianceShOffsetBytes == 2240);
static_assert(kCameraUniformLightSpaceOffsetBytes == 2384);
static_assert(kCameraUniformFogOffsetBytes == 2512);
static_assert(kCameraUniformClusterOffsetBytes == 2544);
static_assert(kCameraUniformShadowCascadeOffsetBytes == 2544 + 32 + 8 * kClusterCount);
static_assert(kCameraUniformSpotOffsetBytes == 13648);
static_assert(kCameraUniformWindOffsetBytes == 14672);
static_assert(kCameraUniformSkyAtmosphereOffsetBytes == 14704);
// Spec 0356: +112 B SkyAtmosphereData tail -> 14,816 B (+16 B planar = 14,832 <= 16,384 Vulkan 1.0 UBO floor).
static_assert(kCameraUniformBufferSizeBytes == 14816);
// ADR-0122 D2: the whole block (and planar receiver +16 B) within Vulkan-guaranteed 16 KB UBO range (Android).
static_assert(kCameraUniformBufferSizeBytes + 16 <= 16384,
              "the camera block must fit the guaranteed 16 KB uniform range");

// Plan 0061 Stage 2 (ADR-0122 D1, D4): builds the frame's cluster masks on the
// frame thread from the same lighting and camera matrices the frame uploads.
// zNear/zFar come from camera.projection (perspectiveMatrix()'s form).
// Conservative by construction: with the radius inflated to
// range * (1 + 1e-3) + 0.01 m, a light is set in every cluster that its
// sphere can meet -- every slice its depth range meets, and every tile whose
// two bounding half-spaces (planes through the eye) it reaches and that its
// slice-clipped screen bounds cover; each test is necessary for the sphere to
// meet the cluster. ADR-0217 omits exactly zero-intensity lights. Every
// nonzero light with atten > 0 keeps its bit at the original point-light slot.
// Pure; no state.
[[nodiscard]] ClusterLightData buildClusterLightData(const FrameLightingData& lighting, const CameraMatrices& camera);

// The all-lights fill: every cluster's mask holds bits 0..pointLightCount-1 --
// the trivially conservative association (the control build and test oracle).
[[nodiscard]] ClusterLightData allLightsClusterLightData(const FrameLightingData& lighting, const CameraMatrices& camera);

// Plan 0019 Section P8: a deliberate, disclosed, narrow break from this
// file's own "raw values only, no atlantis::world:: type" style --
// atlantis::runtime (Runtime) already depends on Atlantis::World
// throughout runtime_application.cpp, so this introduces no new
// module-boundary dependency, only a new dependency within an
// already-fully-dependent module's own internal header. The one place
// this header names an atlantis::world:: type.
struct LightExtractionInput {
  atlantis::world::Light light;  // the entity's own current Light component
  Mat4 worldMatrix;              // the entity's own current world matrix
  bool localShadowSelected = false;
};

// A direct transcription of Spec 0019 D2: iterates lights once, in the
// caller-supplied order (the caller -- World::lightEntities()'s own
// ascending-slot-index order -- is responsible for that order; this
// function performs no reordering of its own, matching
// computePendingMaterialIds()'s own "order is the caller's
// responsibility" precedent). At most one Directional light and up to
// four Point lights are ever written -- Plan 0019 Section P8's own
// TooManyLights semantics: a lights vector violating either cap is a
// programmer error (unreachable from any real cook/decode-validated
// scene, both of which already independently cap this count), so this
// fails fast via ATLANTIS_CHECK_MSG (always evaluated, Debug and
// Release alike -- assert.h), never a Result::Err, silent truncation,
// or out-of-bounds write.
[[nodiscard]] atlantis::Result<FrameLightingData, SceneExtractionError> extractFrameLightingData(
    const std::vector<LightExtractionInput>& lights, float* directionalShadowDepthOffset = nullptr,
    float* directionalShadowWidth = nullptr, float* directionalShadowCascadeDistance = nullptr);

// ADR-0134 D2 (Spec 0067 R2): the one predicate that decides which lit
// (LitTextured- or PbrDirectLit-bound) entities the frame skips -- called
// by runFrame()'s extraction, the capture path and pickRenderable(). The
// lit shaders transform normals by the world 3x3's cofactor (ADR-0134 D1),
// correct for every invertible matrix, so only a degenerate one fails
// (DegenerateWorldTransform):
// - a near-zero column: |ci| < kDegenerateLengthEpsilon (1e-6);
// - near-coplanar columns: |det M| < 1e-4 * |c0| |c1| |c2|. The ratio is 1
//   for any matrix with orthogonal columns whatever its scale and falls only
//   as the columns approach a plane (a 45-degree shear gives 0.71); float32
//   cancellation makes det's sign unreliable around 1e-6;
// - a non-finite entry (no normal direction exists).
// Non-uniform scale, shear and reflections pass.
[[nodiscard]] atlantis::Result<std::monostate, SceneExtractionError> checkInvertibleNormalTransform(
    const Mat4& worldMatrix);

// Plan 0019 Section P14: the one, single C++-side definition -- see
// shaders/lit_textured/lit_textured.slang's own
// `static const float kPointLightDistanceEpsilon = 1e-4;` (P11), a
// second, independent, hand-kept-in-sync literal (C++ and Slang cannot
// share a single defining header). A stated, accepted
// single-source-of-truth risk, not a solved problem -- matching
// descriptor_contract.h's own identical class of disclosed duplication.
inline constexpr float kPointLightDistanceEpsilon = 1e-4f;

// Plan 0023 Milestone 7 (ADR-0067 D-1/D-2): the one, single C++-side
// definitions -- see shaders/pbr_direct_lit/pbr_direct_lit.slang's own
// identical `static const` declarations (Milestone 4), second,
// independent, hand-kept-in-sync literals, matching
// kPointLightDistanceEpsilon's own identical, already-disclosed
// single-source-of-truth risk above.
inline constexpr float kPi = 3.14159265358979323846f;
inline constexpr float kMinAlpha = 1e-3f;
inline constexpr float kMinDot = 1e-4f;

// A direct, line-for-line C++ transcription of lit_textured.slang's own
// fragmentMain() accumulation loop (P11) -- literal formula parity is
// the entire point of this function's own existence, verified by
// Milestone 7's own hand-computed-expected-value unit tests AND,
// independently, by the golden's own per-pixel cross-check (Milestone
// 10). Never called by any real rendering path -- this is a
// test-and-verification-only CPU mirror of GPU-side math, not a second,
// parallel lighting implementation this codebase now has to keep
// working.
[[nodiscard]] Vec3 computeLambertianDiffuse(const Vec3& worldPosition, const Vec3& worldNormal,
                                             const FrameLightingData& lighting);

// Plan 0023 Milestone 7 (ADR-0067 D-1/D-2): a direct, line-for-line C++
// transcription of pbr_direct_lit.slang's own fragmentMain() BRDF
// accumulation loop -- literal formula parity is the entire point of
// this function's own existence, independently verified by hand-
// computed-expected-value unit tests, never by calling the shader's own
// compiled output or sharing any helper with it. Mirrors
// computeLambertianDiffuse()'s own established convention exactly:
// texture sampling and the final clamp are NOT part of this function
// (the caller's own concern) -- baseColor is already
// texColor.rgb * baseColorFactor.rgb, matching the shader's own
// pre-accumulation step; this returns only the accumulated
// per-fragment lighting contribution, unclamped. Never called by any
// real rendering path -- test-and-verification-only, like
// computeLambertianDiffuse() itself. Since Plan 0061 (ADR-0121 D1) a point
// light is evaluated only where its attenuation is > 0, as in the shaders; since Plan 0061 Stage 2
// (ADR-0122 D3) only the lights set in pointLightMask (a cluster's mask; all lights by default), in
// ascending index.
[[nodiscard]] Vec3 computePbrDirectLighting(const Vec3& worldPosition, const Vec3& worldNormal,
                                             const Vec3& cameraWorldPosition, const Vec3& baseColor,
                                             float metallicFactor, float roughnessFactor,
                                             const FrameLightingData& lighting,
                                             std::uint64_t pointLightMask = ~std::uint64_t{0});

// Moved out of runtime_application.cpp's own anonymous namespace (where
// an identically-shaped copy previously lived) so tests/runtime/ can
// call them directly -- duplicated, not shared, with the separate copies
// already in examples/minimal_renderer_demo and
// tests/image_regression/fixture/minimal_cube_fixture.cpp, matching this
// codebase's own established "duplicated, not shared" precedent for this
// exact helper set.
[[nodiscard]] Mat4 identityMatrix();
[[nodiscard]] Mat4 lookAtMatrix(float eyeX, float eyeY, float eyeZ, float centerX, float centerY, float centerZ);
[[nodiscard]] Mat4 perspectiveMatrix(float fovYRadians, float aspect, float nearZ, float farZ);

// Extracts eye+forward ONLY from cameraWorldMatrix (never a right/up
// column -- ADR-0051's own Decision step 3, since those are not
// reliably orthogonal under a sheared hierarchy), feeds them into the
// same lookAt()-shaped construction every existing composition root
// already uses, and builds the projection matrix from
// fovYRadians/nearZ/farZ and the caller-supplied aspect ratio. Detects
// both degenerate-input cases explicitly before ever calling
// lookAtMatrix(), so that function is never invoked with an input that
// would make it divide by a near-zero length.
[[nodiscard]] atlantis::Result<CameraMatrices, SceneExtractionError> extractCameraMatrices(
    const Mat4& cameraWorldMatrix, float fovYRadians, float nearZ, float farZ, float aspect);

// Plan 0027 (ADR-0072 D-1/P4/P11): the one directional light's own fixed
// light-space view/projection -- Runtime's runFrame() and the shadow
// discriminator tests both call this, never a separately maintained
// copy. `direction` is the light's own travel direction (unit-length,
// already normalized by extractFrameLightingData()). Unlike
// extractCameraMatrices() above, this never fails: a direction
// (near-)parallel to world-up is an ordinary "sun overhead" case, not a
// scene-authoring mistake, so the up-vector falls back to (0,0,1)
// instead of erroring -- reusing the exact same cross-product-length
// test and kDegenerateLengthEpsilon threshold extractCameraMatrices()
// already established, just with a different response to degeneracy.
// ADR 0231: the applied light owns the square width and sunward offset.
// Defaults preserve the origin-centered 16 m square and 0.1 to 30 m clip planes.
[[nodiscard]] CameraMatrices computeShadowLightSpaceMatrices(const Vec3& direction, float depthOffset = 0.0f,
                                                             float width = 16.0f);

// Spec 0230 / ADR 0271: 4-cascade camera-frustum-fitted texel-snapped directional shadow matrices
// derived from the unjittered active camera and light travel direction.
[[nodiscard]] DirectionalShadowCascadeData computeDirectionalShadowCascades(
    const CameraMatrices& unjitteredCamera, const Vec3& lightDirection, float maxShadowDistance,
    std::uint32_t tileResolution);

// Plan 0023 Milestone 2 (ADR-0062's own Accepted Amendment): a small,
// separate function -- never a widening of extractCameraMatrices()'s
// own return type, which stays exactly CameraMatrices, unchanged. Reads
// the same column-12/13/14 translation extractCameraMatrices() already
// derives internally as its own local `eye` (scene_extraction.cpp), but
// as an independent, infallible extraction -- the camera's own world
// matrix is already known-valid by the time this is called (the same
// cameraWorldMatrix extractCameraMatrices() itself validates), so this
// function never fails.
[[nodiscard]] CameraWorldPositionData extractCameraWorldPosition(const Mat4& cameraWorldMatrix);

// Plan 0043 P5 (Spec 0043 R7): the active camera's fog parameters as the
// FogData tail, a plain field copy -- the same narrow atlantis::world::
// type exception LightExtractionInput discloses above. Infallible: the
// values were range-checked at cook and decode time.
[[nodiscard]] FogData extractFogData(const atlantis::world::CameraFog& fog);

// Trivial by design (ADR-0051's own Decision step 4 fixes only the
// existence and input/output shape of asset resolution, not a
// container). Plan 0015 Section D10: knownIds is the currently-
// resolved/loaded AssetId set (RuntimeApplication's own
// meshResourceMap_ keys, collected by the caller) -- Ok() if requested
// is a member, Err(UnresolvedMeshAsset) otherwise. Takes a plain
// std::vector rather than the map itself so this Runtime-private
// header stays decoupled from atlantis::renderer::Mesh's own complete
// type; the caller still uses meshResourceMap_.at(requested) directly
// to obtain the actual Mesh once this call confirms membership.
[[nodiscard]] atlantis::Result<std::monostate, SceneExtractionError> resolveMeshAsset(
    atlantis::asset_system::AssetId requested, const std::vector<atlantis::asset_system::AssetId>& knownIds);

// Plan 0018 Section P9: verbatim-shaped after resolveMeshAsset() -- same
// linear std::find, same decoupled-from-the-concrete-resource-type
// rationale. knownIds is the caller's own currently-realized material
// AssetId set (materialResourceMap_'s own keys, plus this frame's own
// newly-realized candidates, collected by the caller).
[[nodiscard]] atlantis::Result<std::monostate, SceneExtractionError> resolveMaterialAsset(
    atlantis::asset_system::AssetId requested, const std::vector<atlantis::asset_system::AssetId>& knownIds);

// Spec 0051 R6/R9 (rulings Q3 D3, Q6 C1, Q7 V3; Plan 0051 P3): the frame's
// scene collection over the bake output -- the one copy that
// RuntimeApplication::runFrame() and the image-regression fixtures both call,
// so the goldens render through Runtime's own collection code. Re-run every
// frame; each sequence is node order: gathered by an ECS query, then
// stable-sorted by ecs::EntityId::index(), which a fresh baked world assigns in
// node order -- whatever the archetype layout. Lights and renderables take the
// scene by non-const reference only because ecs::World::query() is non-const
// (Plan 0051 J1); none of these functions modifies it. Not thread-safe (the
// ECS is not, ADR-0004).
struct ActiveCameraInput {
  atlantis::world::Camera camera;  // the active camera's component
  Mat4 worldMatrix;                // its world matrix
};

struct RenderableExtractionInput {
  atlantis::world::Renderable renderable;  // the entity's Renderable component
  Mat4 worldMatrix;                        // its world matrix (a DrawItem's objectToWorld)
  world::ecs::EntityId entity{};
};

// The active camera, or nullopt when the scene has none or its entity has
// been destroyed.
[[nodiscard]] std::optional<ActiveCameraInput> collectActiveCamera(const atlantis::world::BakedScene& scene);

// Every entity with a Light, in node order -- extractFrameLightingData()'s input.
[[nodiscard]] std::vector<LightExtractionInput> collectLights(
    atlantis::world::BakedScene& scene, std::optional<atlantis::world::ecs::EntityId> localShadowLight = {},
    const std::function<bool(atlantis::world::ecs::EntityId)>& activeFilter = {});

// Every entity with a Renderable, in node order. One call per frame feeds both
// the referenced-material list and the DrawItem walk.
[[nodiscard]] std::vector<RenderableExtractionInput> collectRenderables(atlantis::world::BakedScene& scene);
// The offscreen target substitution also needs the identity before assembling each draw.
[[nodiscard]] std::vector<std::pair<atlantis::world::ecs::EntityId, RenderableExtractionInput>>
collectCaptureRenderableOccurrences(atlantis::world::BakedScene& scene);
[[nodiscard]] std::vector<RenderableExtractionInput> collectVisibleRenderables(
    atlantis::world::BakedScene& scene, const std::function<bool(atlantis::world::ecs::EntityId)>& visible);

// The distinct material AssetIds `renderables` name, in first-reference order
// (Spec 0018 D8's reproducible realization order); an absent material is
// skipped.
[[nodiscard]] std::vector<atlantis::asset_system::AssetId> collectReferencedMaterialIds(
    std::span<const RenderableExtractionInput> renderables);

}  // namespace atlantis::runtime
