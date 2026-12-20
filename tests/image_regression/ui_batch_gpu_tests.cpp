#include "support/pixel_diff.h"

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/types.h>
#include <atlantis/runtime/ui_render_host.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <memory>
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using namespace atlantis::image_regression;
using namespace atlantis::renderer;
using namespace atlantis::rhi;
using namespace atlantis::runtime;

constexpr std::array<std::uint8_t, 4> kClearRgba{20, 30, 40, 255};

void appendQuad(std::vector<UiVertex>& verts, std::vector<std::uint32_t>& indices, float x, float y, float w, float h,
                std::array<float, 4> color, std::vector<UiSubmittedBatch>& batches, std::uint32_t textureHandle,
                UiBatchBlendMode blendMode, std::int32_t clipX, std::int32_t clipY, std::uint32_t clipW,
                std::uint32_t clipH) {
  const auto base = static_cast<std::uint32_t>(verts.size());
  const auto firstIndex = static_cast<std::uint32_t>(indices.size());
  verts.push_back({x, y, 0.0f, 0.0f, color[0], color[1], color[2], color[3]});
  verts.push_back({x + w, y, 1.0f, 0.0f, color[0], color[1], color[2], color[3]});
  verts.push_back({x + w, y + h, 1.0f, 1.0f, color[0], color[1], color[2], color[3]});
  verts.push_back({x, y + h, 0.0f, 1.0f, color[0], color[1], color[2], color[3]});
  indices.insert(indices.end(), {base, base + 1, base + 2, base, base + 2, base + 3});
  batches.push_back({.firstIndex = firstIndex,
                     .indexCount = 6,
                     .textureHandle = textureHandle,
                     .blendMode = blendMode,
                     .clipX = clipX,
                     .clipY = clipY,
                     .clipWidth = clipW,
                     .clipHeight = clipH});
}

PixelBuffer renderUiFrame(Device& device, UiRenderHost& host, Extent2D extent) {
  auto offscreenRes = device.createOffscreenTarget({.extent = extent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreenRes.isOk());
  auto offscreen = std::move(offscreenRes.value());

  const std::size_t byteCount = static_cast<std::size_t>(extent.width) * extent.height * 4;
  auto readbackRes = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = byteCount});
  REQUIRE(readbackRes.isOk());
  auto readback = std::move(readbackRes.value());

  auto targetRes = offscreen->acquireTarget();
  REQUIRE(targetRes.isOk());
  auto target = std::move(targetRes.value());

  REQUIRE(host.prepareForFormat(device, target->format()));

  auto cmdRes = device.createCommandList();
  REQUIRE(cmdRes.isOk());
  auto cmd = std::move(cmdRes.value());

  // Clear offscreen target to known background before AttachmentLoad::Load UI pass.
  {
    atlantis::render_graph::RenderGraphBuilder clearGraph;
    const auto res = clearGraph.declareResource("ui-test-clear");
    const auto pass = clearGraph.declarePass("ui-test-clear");
    clearGraph.writes(pass, res, ResourceState::ColorAttachmentOutput);
    clearGraph.setExecute(pass, [](CommandList&) {});
    auto compiled = clearGraph.compile();
    REQUIRE(compiled.isOk());
    atlantis::render_graph::execute(
        compiled.value(),
        {{.resource = compiled.value().resourceAt(0),
          .target = target.get(),
          .colorClear = ClearColorValue{kClearRgba[0] / 255.0f, kClearRgba[1] / 255.0f, kClearRgba[2] / 255.0f, 1.0f},
          .finalState = ResourceState::ColorAttachmentOutput}},
        *cmd);
  }

  Renderer renderer;
  host.drawInto(renderer, device, *cmd, *target, ResourceState::ColorAttachmentOutput, ResourceState::TransferSource);

  {
    atlantis::render_graph::RenderGraphBuilder copyGraph;
    const auto res = copyGraph.declareResource("ui-test-copy");
    const auto pass = copyGraph.declarePass("ui-test-copy");
    copyGraph.writes(pass, res, ResourceState::TransferSource);
    copyGraph.setExecute(pass, [&target, &readback](CommandList& c) { c.copyRenderTargetToBuffer(*target, *readback); });
    auto compiled = copyGraph.compile();
    REQUIRE(compiled.isOk());
    atlantis::render_graph::execute(
        compiled.value(),
        {{.resource = compiled.value().resourceAt(0),
          .target = target.get(),
          .incomingState = ResourceState::TransferSource}},
        *cmd);
  }

  REQUIRE(device.submit(std::move(cmd), *target).isOk());
  REQUIRE(device.waitIdle().isOk());

  PixelBuffer out;
  out.width = extent.width;
  out.height = extent.height;
  const auto* bytes = static_cast<const std::uint8_t*>(readback->mappedData());
  out.rgba8.assign(bytes, bytes + byteCount);
  target.reset();
  return out;
}

std::array<std::uint8_t, 4> pixelAt(const PixelBuffer& buf, std::uint32_t x, std::uint32_t y) {
  const std::size_t off = (static_cast<std::size_t>(y) * buf.width + x) * 4;
  return {buf.rgba8[off], buf.rgba8[off + 1], buf.rgba8[off + 2], buf.rgba8[off + 3]};
}

void checkPixelNear(const PixelBuffer& buf, std::uint32_t x, std::uint32_t y, std::array<std::uint8_t, 4> expected,
                    int tol = 2) {
  const auto actual = pixelAt(buf, x, y);
  CHECK(std::abs(static_cast<int>(actual[0]) - static_cast<int>(expected[0])) <= tol);
  CHECK(std::abs(static_cast<int>(actual[1]) - static_cast<int>(expected[1])) <= tol);
  CHECK(std::abs(static_cast<int>(actual[2]) - static_cast<int>(expected[2])) <= tol);
}

}  // namespace

TEST_CASE("UI batched RenderGraph pass renders accurately across 1280x720, 1920x1080 and 2340x1080 safe area",
          "[image_regression][gpu][ui_batch]") {
  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis UI Batch GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  auto device = std::move(deviceRes.value());

  UiRenderHost host;
  const std::filesystem::path shaderDir(ATLANTIS_UI_BATCH_SHADER_DIR);
  host.setShaderPaths((shaderDir / "ui_batch.vert.spv").string(), (shaderDir / "ui_batch.frag.spv").string());

  // Register 9 distinct 1x1 textures to force >7-texture multi-group pipeline split.
  std::array<std::uint32_t, 9> texHandles{};
  for (std::uint32_t i = 0; i < 9; ++i) {
    const std::array<std::uint8_t, 4> px{static_cast<std::uint8_t>(20 + i * 25),
                                         static_cast<std::uint8_t>(220 - i * 20),
                                         static_cast<std::uint8_t>(60 + (i % 3) * 70), 255};
    auto h = host.registerTextureRgba8(1, 1, px, true);
    REQUIRE(h.has_value());
    texHandles[i] = *h;
  }

  struct ViewportCase {
    Extent2D extent;
    std::uint32_t safeLeft;
    std::uint32_t safeTop;
    std::uint32_t safeRight;
    std::uint32_t safeBottom;
  };
  const std::array<ViewportCase, 3> cases{{
      {{1280, 720}, 0, 0, 0, 0},
      {{1920, 1080}, 0, 0, 0, 0},
      {{2340, 1080}, 120, 40, 120, 48},
  }};

  for (const ViewportCase& vc : cases) {
    const auto w = vc.extent.width;
    const auto h = vc.extent.height;
    const auto ox = vc.safeLeft;
    const auto oy = vc.safeTop;

    std::vector<UiVertex> verts;
    std::vector<std::uint32_t> indices;
    std::vector<UiSubmittedBatch> batches;

    // 9 textured quads across two 8-slot groups (indices 0..6 in group 0, 7..8 in group 1).
    for (std::uint32_t i = 0; i < 9; ++i) {
      appendQuad(verts, indices, static_cast<float>(ox + 20 + i * 50), static_cast<float>(oy + 20), 40.0f, 40.0f,
                 {1.0f, 1.0f, 1.0f, 1.0f}, batches, texHandles[i], UiBatchBlendMode::AlphaBlend, 0, 0, w, h);
    }

    // Premultiplied-alpha quad over clear background: src=(0.5, 0.0, 0.0, 0.5) => (127.5 + 10, 15, 20).
    appendQuad(verts, indices, static_cast<float>(ox + 20), static_cast<float>(oy + 90), 80.0f, 60.0f,
               {0.5f, 0.0f, 0.0f, 0.5f}, batches, 0u, UiBatchBlendMode::PremultipliedAlpha, 0, 0, w, h);

    // Scissored green quad clipped tightly to [ox+140, oy+90, 60x40].
    appendQuad(verts, indices, static_cast<float>(ox + 120), static_cast<float>(oy + 80), 120.0f, 80.0f,
               {0.0f, 1.0f, 0.0f, 1.0f}, batches, 0u, UiBatchBlendMode::AlphaBlend, static_cast<std::int32_t>(ox + 140),
               static_cast<std::int32_t>(oy + 90), 60u, 40u);

    REQUIRE(host.submitBatches(vc.extent, verts, indices, batches));

    const PixelBuffer frame1 = renderUiFrame(*device, host, vc.extent);
    const PixelBuffer frame2 = renderUiFrame(*device, host, vc.extent);
    CHECK(compareBuffers(frame1, frame2).maxChannelDiff == 0);

    // Untouched background & safe-area margin check.
    checkPixelNear(frame1, 4, 4, kClearRgba, 0);
    if (vc.safeLeft > 16) checkPixelNear(frame1, vc.safeLeft / 2, h / 2, kClearRgba, 0);
    if (vc.safeRight > 16) checkPixelNear(frame1, w - vc.safeRight / 2, h / 2, kClearRgba, 0);

    // Verify first group (i=0) and overflow second group (i=8) textured quads.
    checkPixelNear(frame1, ox + 40, oy + 40, {20, 220, 60, 255});
    checkPixelNear(frame1, ox + 20 + 8 * 50 + 20, oy + 40, {220, 60, 200, 255});

    // Verify premultiplied-alpha blend: dst = src + clear*(1-0.5) = (138, 15, 20).
    checkPixelNear(frame1, ox + 60, oy + 120, {138, 15, 20, 255}, 3);

    // Verify scissor interior is green and exterior remains clear background.
    checkPixelNear(frame1, ox + 170, oy + 110, {0, 255, 0, 255});
    checkPixelNear(frame1, ox + 130, oy + 110, kClearRgba, 0);
    checkPixelNear(frame1, ox + 210, oy + 110, kClearRgba, 0);
  }

  host.releaseGpuResources(device.get());
  REQUIRE(device->waitIdle().isOk());
}
