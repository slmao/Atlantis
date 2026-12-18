#pragma once

#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/ui_overlay.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstdint>
#include <memory>
#include <span>
#include <string>
#include <unordered_map>
#include <vector>

namespace atlantis::runtime {

// Flat per-frame 2D HUD command submitted via C ABI v1.3 and tessellated into renderer::UiDrawList (Spec 0213 R1).
enum class HudCommandKind : std::uint8_t {
  FilledRect = 0,
  OutlineRect = 1,
  Text = 2,
};

struct HudCommand {
  HudCommandKind kind = HudCommandKind::FilledRect;
  float x = 0.0f;
  float y = 0.0f;
  float w = 0.0f;
  float h = 0.0f;
  float thicknessOrScale = 1.0f;
  std::array<float, 4> color{1.0f, 1.0f, 1.0f, 1.0f};
  std::string text;
};

class HudHost {
 public:
  static constexpr std::uint32_t kAtlasWidth = 128;
  static constexpr std::uint32_t kAtlasHeight = 64;
  static constexpr std::uint32_t kMaxCommands = 4096;

  void setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath);
  void setCommands(std::vector<HudCommand> commands);
  void clearCommands() noexcept { commands_.clear(); }
  [[nodiscard]] bool hasCommands() const noexcept { return !commands_.empty(); }
  [[nodiscard]] std::size_t commandCount() const noexcept { return commands_.size(); }

  // Pure-CPU tessellation and 128x64 RGBA8 bitmap font atlas generator (unit-testable without a GPU).
  [[nodiscard]] static std::vector<std::uint8_t> buildFontAtlasRgba8();
  void buildDrawList(atlantis::rhi::Extent2D extent, atlantis::renderer::UiDrawList& outList) const;

  // Lazily uploads the 8x8 atlas and compiles a pipeline for targetFormat before recording a frame.
  [[nodiscard]] bool prepareForFormat(atlantis::rhi::Device& device, atlantis::rhi::Format targetFormat);

  // Records the "hud_overlay" RenderGraph pass when commands are present and GPU resources are ready.
  void drawInto(atlantis::renderer::Renderer& renderer, atlantis::rhi::Device& device,
                atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
                atlantis::rhi::ResourceState incomingState, atlantis::rhi::ResourceState finalState);

  void releaseGpuResources() noexcept;

 private:
  std::string vertexSpirvPath_;
  std::string fragmentSpirvPath_;
  std::vector<HudCommand> commands_;
  atlantis::renderer::UiDrawList scratchList_;

  bool initFailed_ = false;
  std::vector<std::uint32_t> vertexSpirv_;
  std::vector<std::uint32_t> fragmentSpirv_;
  std::unique_ptr<atlantis::rhi::SampledTexture> fontAtlas_;
  std::unique_ptr<atlantis::rhi::Sampler> fontSampler_;
  std::unordered_map<atlantis::rhi::Format, std::unique_ptr<atlantis::rhi::Pipeline>> pipelines_;
  std::unique_ptr<atlantis::rhi::Buffer> vertexBuffer_;
  std::unique_ptr<atlantis::rhi::Buffer> indexBuffer_;
};

}  // namespace atlantis::runtime
