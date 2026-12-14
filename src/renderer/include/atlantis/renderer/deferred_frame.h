#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

namespace atlantis::rhi {
class HdrColorTarget;
class Pipeline;
class Sampler;
}  // namespace atlantis::rhi

namespace atlantis::renderer {

struct ScreenSpaceDiffuseGiConstants;

enum class RenderPath { Forward, Deferred };

struct DeferredFrameConstants {
  std::array<float, 16> inverseRelativeProjection{};
  std::array<float, 2> inverseExtent{};
  std::uint32_t blackSkyBackground = 0;
  std::uint32_t padding = 0;
};
static_assert(sizeof(DeferredFrameConstants) == 80);
static_assert(offsetof(DeferredFrameConstants, blackSkyBackground) == 72);

struct DeferredDiffuseGiInput {
  rhi::HdrColorTarget& trace;
  rhi::HdrColorTarget& composition;
  rhi::Pipeline& tracePipeline;
  rhi::Pipeline& compositionPipeline;
  const ScreenSpaceDiffuseGiConstants& constants;
};

// Borrowed per-frame view into a prepared Deferred G-buffer and resolve state.
// Renderer borrows these only during RenderGraph recording on the frame thread.
struct DeferredFrameInput {
  std::array<rhi::HdrColorTarget*, 3> records{};
  rhi::Pipeline& resolve;
  rhi::Sampler& recordSampler;
  DeferredFrameConstants constants{};
  rhi::HdrColorTarget* blendTarget = nullptr;
  rhi::Pipeline* blendCopy = nullptr;
  bool mixedMaterials = false;
  std::span<const std::uint8_t> aoReceivers{};
  const DeferredDiffuseGiInput* diffuseGi = nullptr;
};

}  // namespace atlantis::renderer
