#pragma once

#include <atlantis/renderer/deferred_frame.h>

#include <span>

namespace atlantis::rhi {
class Buffer;
class CommandList;
class Pipeline;
class Sampler;
class ShadowMap;
class Texture;
}  // namespace atlantis::rhi

namespace atlantis::renderer {

struct AmbientOcclusionInput;
struct DrawItem;
struct EnvironmentLighting;
struct InstancingInput;
struct LocalShadowInput;
struct SkinningInput;

void recordOpaqueMaterial(rhi::CommandList& commands, rhi::Buffer& camera, const DrawItem& item,
                          bool excludesAmbientOcclusion = false);
void recordOpaqueMaterialBatch(rhi::CommandList& commands, rhi::Buffer& camera, rhi::Pipeline& instancedPipeline,
                               rhi::Buffer& instanceBuffer, const DrawItem& representative,
                               std::uint32_t instanceCount, std::uint32_t firstInstance,
                               bool excludesAmbientOcclusion = false,
                               const rhi::Buffer* skinBuffer = nullptr,
                               rhi::Buffer* jointPaletteBuffer = nullptr);
std::uint32_t recordOpaqueMaterials(rhi::CommandList& commands, rhi::Buffer& camera, std::span<const DrawItem> items,
                                    std::span<const std::uint32_t> drawOrder,
                                    const InstancingInput* instancing = nullptr,
                                    std::uint32_t* instanceCursor = nullptr,
                                    const SkinningInput* skinning = nullptr,
                                    std::uint32_t* skinCursor = nullptr);
std::uint32_t recordMotionVectors(rhi::CommandList& commands, const DeferredMotionVectorsInput& motion);
void resolveOpaqueMaterials(rhi::CommandList& commands, const DeferredFrameInput& deferred,
                            rhi::Buffer& camera, rhi::Texture& depth, rhi::ShadowMap& shadow,
                            rhi::Sampler& shadowSampler, const LocalShadowInput* local,
                            const EnvironmentLighting* environment, rhi::Buffer& triangleVertices,
                            rhi::Buffer& triangleIndices, const AmbientOcclusionInput* ambientOcclusion,
                            bool blackSkyBackground,
                            const std::array<const rhi::HdrColorTarget*, 3>* resolvedRecords = nullptr);

}  // namespace atlantis::renderer
