#pragma once

#include <atlantis/renderer/deferred_frame.h>

#include <span>

namespace atlantis::rhi {
class Buffer;
class CommandList;
class Sampler;
class ShadowMap;
class Texture;
}  // namespace atlantis::rhi

namespace atlantis::renderer {

struct AmbientOcclusionInput;
struct DrawItem;
struct EnvironmentLighting;
struct LocalShadowInput;

void recordOpaqueMaterial(rhi::CommandList& commands, rhi::Buffer& camera, const DrawItem& item,
                          bool excludesAmbientOcclusion = false);
void recordOpaqueMaterials(rhi::CommandList& commands, rhi::Buffer& camera, std::span<const DrawItem> items,
                           std::span<const std::uint32_t> drawOrder);
void resolveOpaqueMaterials(rhi::CommandList& commands, const DeferredFrameInput& deferred,
                            rhi::Buffer& camera, rhi::Texture& depth, rhi::ShadowMap& shadow,
                            rhi::Sampler& shadowSampler, const LocalShadowInput* local,
                            const EnvironmentLighting* environment, rhi::Buffer& triangleVertices,
                            rhi::Buffer& triangleIndices, const AmbientOcclusionInput* ambientOcclusion,
                            bool blackSkyBackground);

}  // namespace atlantis::renderer
