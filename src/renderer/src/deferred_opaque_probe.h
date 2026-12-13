#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

namespace atlantis::rhi {
class Buffer;
class CommandList;
class HdrColorTarget;
class Pipeline;
class Sampler;
class ShadowMap;
class Texture;
}

namespace atlantis::renderer {
struct DrawItem;
struct AmbientOcclusionInput;
struct EnvironmentLighting;
struct LocalShadowInput;
struct ScreenSpaceDiffuseGiConstants;

struct OpaqueProbeConstants {
  std::array<float, 16> inverseRelativeProjection;
  std::array<float, 2> inverseExtent;
  std::uint32_t blackSkyBackground{};
  std::uint32_t padding{};
};
static_assert(sizeof(OpaqueProbeConstants) == 80);
static_assert(offsetof(OpaqueProbeConstants, blackSkyBackground) == 72);

struct DeferredDiffuseGiInput {
  rhi::HdrColorTarget& trace;
  rhi::HdrColorTarget& composition;
  rhi::Pipeline& tracePipeline;
  rhi::Pipeline& compositionPipeline;
  const ScreenSpaceDiffuseGiConstants& constants;
};

// Runtime owns this fixed view's resources and pipelines. Renderer borrows
// them only during graph recording on the frame thread.
struct OpaqueProbeInput {
  std::array<rhi::HdrColorTarget*, 3> records;
  rhi::Pipeline& resolve;
  rhi::Sampler& recordSampler;
  OpaqueProbeConstants constants;
  rhi::HdrColorTarget* blendTarget = nullptr;
  rhi::Pipeline* blendCopy = nullptr;
  bool mixedMaterials = false;
  std::span<const std::uint8_t> aoReceivers{};
  const DeferredDiffuseGiInput* diffuseGi = nullptr;
};

void recordOpaqueMaterial(rhi::CommandList& commands, rhi::Buffer& camera, const DrawItem& item,
                          bool excludesAmbientOcclusion = false);
void recordOpaqueMaterials(rhi::CommandList& commands, rhi::Buffer& camera, std::span<const DrawItem> items,
                           std::span<const std::uint32_t> drawOrder);
void resolveOpaqueMaterials(rhi::CommandList& commands, const OpaqueProbeInput& probe,
                            rhi::Buffer& camera, rhi::Texture& depth, rhi::ShadowMap& shadow,
                            rhi::Sampler& shadowSampler, const LocalShadowInput* local,
                            const EnvironmentLighting* environment, rhi::Buffer& triangleVertices,
                            rhi::Buffer& triangleIndices, const AmbientOcclusionInput* ambientOcclusion,
                            bool blackSkyBackground);
}
