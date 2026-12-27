#pragma once

#include <atlantis/rhi/types.h>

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

struct DeferredProbeWorldGiInput;
struct DeferredSpecularGiInput;
struct ScreenSpaceDiffuseGiConstants;

enum class RenderPath { Forward, Deferred };

struct DeferredFrameConstants {
  std::array<float, 16> inverseRelativeProjection{};
  std::array<float, 2> inverseExtent{};
  std::uint32_t blackSkyBackground = 0;
  std::uint32_t padding = 0;
  // Spec 0315 / ADR 0349: x=strength [0,1], y=lengthMeters, z=thicknessMeters, w=distanceScale.
  std::array<float, 4> contactShadowParams{0.0f, 0.8f, 0.25f, 0.012f};
  // Spec 0332 / ADR 0366: shoreline wetness band (y <= 0 disables cleanly).
  std::array<float, 4> waterWetnessParams{0.0f, 0.0f, 0.45f, 0.16f};
  std::array<float, 4> waterWetnessBounds{0.0f, 0.0f, 0.0f, 0.0f};
};
static_assert(sizeof(DeferredFrameConstants) == 128);
static_assert(offsetof(DeferredFrameConstants, blackSkyBackground) == 72);
static_assert(offsetof(DeferredFrameConstants, contactShadowParams) == 80);
static_assert(offsetof(DeferredFrameConstants, waterWetnessParams) == 96);
static_assert(offsetof(DeferredFrameConstants, waterWetnessBounds) == 112);

struct DeferredDiffuseGiConstants {
  std::array<float, 4> projection{};
  std::array<std::uint32_t, 2> extent{};
  std::array<float, 2> projectionOffset{};
  std::array<float, 16> previousClipFromCurrentView{};
  float exposureScale = 1.0f;
  std::uint32_t frameIndex = 0;
  std::uint32_t historyValid = 0;
  std::uint32_t colorHistoryValid = 0;
};
static_assert(sizeof(DeferredDiffuseGiConstants) == 112);

struct DeferredDiffuseGiInput {
  rhi::HdrColorTarget& trace;
  rhi::HdrColorTarget* previousTrace = nullptr;
  rhi::HdrColorTarget* previousColor = nullptr;
  rhi::HdrColorTarget& composition;
  rhi::Pipeline& tracePipeline;
  rhi::Pipeline& compositionPipeline;
  rhi::Sampler* linearSampler = nullptr;
  rhi::ResourceState traceIncoming{};
  const DeferredDiffuseGiConstants& constants;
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
  const DeferredProbeWorldGiInput* probeWorldGi = nullptr;
  const DeferredSpecularGiInput* specularGi = nullptr;
  // Spec 0320 / ADR 0354: per-draw-item WorldProbe GI pipelines for eligible MaterialAlphaMode::Blend draws.
  std::span<rhi::Pipeline* const> blendGiPipelines{};
};

}  // namespace atlantis::renderer
