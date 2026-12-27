#pragma once

#include <atlantis/renderer/environment_lighting.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace atlantis::renderer {

// Spec 0281 / ADR 0318; Spec 0314 / ADR 0348: normative 192-byte std430 record read by
// shaders/water_surface/water_surface.slang at set 0 binding 9 (vertex) and binding 10 (fragment).
struct WaterSurfaceGpuRecord {
  std::array<float, 16> surfaceToWorld{};                // column-major unit XZ plane [-0.5, 0.5]^2 -> world
  std::array<float, 4> shallowColorAndDepth{0.08f, 0.34f, 0.38f, 1.4f};  // linear HDR RGB + shallowDepthMeters
  std::array<float, 4> deepColorAndOpacity{0.02f, 0.08f, 0.14f, 0.94f};  // linear HDR RGB + maxOpacity [0, 1]
  std::array<float, 4> foamColorAndIntensity{0.82f, 0.88f, 0.92f, 0.85f};  // linear HDR RGB + foamIntensity
  // x: depthAbsorption, y: foamDepthMeters, z: foamScale, w: shoreWashSpeed
  std::array<float, 4> absorptionAndFoam{0.75f, 0.65f, 0.38f, 2.2f};
  // x: waveScale, y: waveStrength, z: waveSpeed, w: vertexWaveAmplitude
  std::array<float, 4> waveParams{0.32f, 0.28f, 1.15f, 0.04f};
  // x: flowDirX, y: flowDirZ, z: refractionStrength, w: fresnelBias
  std::array<float, 4> flowAndOptics{0.0f, -1.0f, 0.018f, 0.02f};
  // x: roughness, y: sunSpecularStrength, z: timeSeconds, w: edgeFadeDepth
  std::array<float, 4> lightingAndTime{0.08f, 1.35f, 0.0f, 0.14f};
  // x: reflectionStrength [0,1], y: reflectionMaxDistance (>0), z: reflectionThickness (>0), w: reflectionDistortion [0,1]
  std::array<float, 4> reflectionParams{0.0f, 60.0f, 1.2f, 0.35f};
  // Spec 0335 / ADR 0369: ripple normal map, flowmap, planar reflection & shallow caustics.
  std::array<float, 4> normalMapParams{0.18f, 0.0f, 1.73f, 0.45f};         // scale, strength, detailScale, flowSpeed
  std::array<float, 4> flowMapParams{0.0f, 0.25f, 0.0f, 0.0f};             // flowStrength, cycleSpeed, foamBoost, causticsStrength
  std::array<float, 4> planarAndCausticsParams{0.0f, 0.035f, 0.45f, 0.0f}; // planarStrength, planarDistortion, causticsScale, pad
};
static_assert(sizeof(WaterSurfaceGpuRecord) == 240);
static_assert(offsetof(WaterSurfaceGpuRecord, shallowColorAndDepth) == 64);
static_assert(offsetof(WaterSurfaceGpuRecord, deepColorAndOpacity) == 80);
static_assert(offsetof(WaterSurfaceGpuRecord, foamColorAndIntensity) == 96);
static_assert(offsetof(WaterSurfaceGpuRecord, absorptionAndFoam) == 112);
static_assert(offsetof(WaterSurfaceGpuRecord, waveParams) == 128);
static_assert(offsetof(WaterSurfaceGpuRecord, flowAndOptics) == 144);
static_assert(offsetof(WaterSurfaceGpuRecord, lightingAndTime) == 160);
static_assert(offsetof(WaterSurfaceGpuRecord, reflectionParams) == 176);
static_assert(offsetof(WaterSurfaceGpuRecord, normalMapParams) == 192);
static_assert(offsetof(WaterSurfaceGpuRecord, flowMapParams) == 208);
static_assert(offsetof(WaterSurfaceGpuRecord, planarAndCausticsParams) == 224);

inline constexpr std::uint32_t kWaterSurfaceFlagHasEnvironment = 1u << 0;
inline constexpr std::uint32_t kWaterSurfaceFlagProbeGi = 1u << 1;
inline constexpr std::uint32_t kWaterSurfaceFlagSpecularGi = 1u << 2;
inline constexpr std::uint32_t kWaterSurfaceFlagBlackSky = 1u << 3;
inline constexpr std::uint32_t kWaterSurfaceFlagHasPlanarReflection = 1u << 4;

// Normative 96-byte push constant payload for shaders/water_surface/water_surface.slang.
struct WaterSurfacePushConstants {
  std::array<float, 16> inverseRelativeProjection{};
  std::array<float, 2> inverseExtent{};
  std::uint32_t firstInstance = 0;
  std::uint32_t flags = 0;
  std::array<float, 4> planarScreenToUv{};
};
static_assert(sizeof(WaterSurfacePushConstants) == 96);
static_assert(offsetof(WaterSurfacePushConstants, inverseExtent) == 64);
static_assert(offsetof(WaterSurfacePushConstants, firstInstance) == 72);
static_assert(offsetof(WaterSurfacePushConstants, planarScreenToUv) == 80);

// Contiguous water instance batch sharing one (normalMap, flowMap) descriptor set (Spec 0335 / ADR 0369).
struct WaterSurfaceBatch {
  std::uint32_t firstInstance = 0;
  std::uint32_t instanceCount = 0;
  rhi::Pipeline* pipeline = nullptr;
  rhi::Pipeline* giPipeline = nullptr;
  const rhi::SampledTexture* normalMap = nullptr;
  const rhi::SampledTexture* flowMap = nullptr;
};

// Borrowed per-frame view into prepared water surface GPU resources (Spec 0281 R2 / ADR 0318 D1).
// Renderer borrows these only during RenderGraph recording on the frame thread.
struct WaterSurfacesInput {
  rhi::HdrColorTarget& hdrTarget;
  // Optional Forward-path late transparent continuation target (required only when Forward + transparents + no TAA/DoF).
  rhi::HdrColorTarget* blendContinuation = nullptr;
  // Exact-load HDR copy pipeline with hasDepthAttachment == false (runs inside water_surfaces).
  rhi::Pipeline& copyPipeline;
  // Exact-load HDR copy pipeline with hasDepthAttachment == true, depthTest == false, depthWrite == false
  // (runs inside Forward water_blended_composite when blendContinuation != nullptr).
  rhi::Pipeline* blendCopyPipeline = nullptr;
  rhi::Pipeline& waterPipeline;
  rhi::Sampler& linearSampler;
  rhi::Sampler& depthSampler;
  rhi::Buffer& gridVertexBuffer;
  rhi::Buffer& gridIndexBuffer;
  rhi::Buffer& instanceStorageBuffer;
  // Spec 0314 / ADR 0348: 1x1x6 fallback cubemap bound at slot 3 when EnvironmentLighting is absent.
  const rhi::SampledTexture* fallbackEnvironmentCube = nullptr;
  const rhi::Sampler* fallbackEnvironmentSampler = nullptr;
  WaterSurfacePushConstants pushConstants{};
  std::uint32_t instanceCount = 0;
  // Spec 0325 / ADR 0359: optional GI-enabled water pipeline (fragmentStorageBufferCount = 3).
  rhi::Pipeline* waterGiPipeline = nullptr;
  // Spec 0335 / ADR 0369: ripple normal map, flowmap, and planar reflection bindings (slots 4..6).
  const rhi::Sampler* repeatLinearSampler = nullptr;
  const rhi::SampledTexture* defaultNormalMap = nullptr;
  const rhi::SampledTexture* defaultFlowMap = nullptr;
  const rhi::SampledTexture* fallbackPlanarTexture = nullptr;
  std::span<const WaterSurfaceBatch> batches{};
};

inline constexpr std::uint32_t kWaterSurfaceGridCells = 64U;
inline constexpr std::uint32_t kWaterSurfaceGridVertexCount =
    (kWaterSurfaceGridCells + 1U) * (kWaterSurfaceGridCells + 1U);
inline constexpr std::uint32_t kWaterSurfaceGridIndexCount =
    kWaterSurfaceGridCells * kWaterSurfaceGridCells * 6U;

// Vertex input layout for shaders/water_surface: Float3 position @ location 0, stride 12 B.
[[nodiscard]] rhi::VertexInputLayout waterSurfaceVertexInputLayout();

// Static unit XZ plane [-0.5, +0.5]^2 tessellated into kWaterSurfaceGridCells^2 quads (y == 0).
[[nodiscard]] std::vector<float> waterSurfaceGridVertices();

// CCW +Y-facing uint16 triangle indices matching waterSurfaceGridVertices().
[[nodiscard]] std::vector<std::uint16_t> waterSurfaceGridIndices();

// Records all water surfaces in instanced batches into commandList and returns GPU draw calls issued.
[[nodiscard]] std::uint32_t recordWaterSurfaces(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                const rhi::HdrColorTarget& sceneColor,
                                                const rhi::Texture& depthTarget,
                                                const WaterSurfacesInput& water,
                                                const EnvironmentLighting* environmentLighting = nullptr,
                                                rhi::Buffer* giProbeParams = nullptr,
                                                rhi::Buffer* giProbeSlots = nullptr,
                                                std::uint32_t giFlags = 0U,
                                                const rhi::HdrColorTarget* planarReflectionColor = nullptr,
                                                const rhi::Sampler* planarReflectionSampler = nullptr);

}  // namespace atlantis::renderer
