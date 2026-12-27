#include <atlantis/runtime/terrain_blend_host.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/render_target.h>

#include <cmath>
#include <cstring>
#include <fstream>
#include <utility>
#include <vector>

namespace atlantis::runtime {

namespace {

[[nodiscard]] std::vector<std::uint32_t> loadSpirvWords(const std::string& path) {
  if (path.empty()) return {};
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in) return {};
  const auto bytes = in.tellg();
  if (bytes <= 0 || (bytes % 4) != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4u);
  in.seekg(0, std::ios::beg);
  if (!in.read(reinterpret_cast<char*>(words.data()), bytes)) return {};
  return words;
}

[[nodiscard]] bool isValidConfig(const TerrainBaseBlendConfig& cfg) noexcept {
  if (cfg.width < 2u || cfg.height < 2u || cfg.width > TerrainBlendHost::kMaxDimension ||
      cfg.height > TerrainBlendHost::kMaxDimension) {
    return false;
  }
  if (!std::isfinite(cfg.boundsMinXZ[0]) || !std::isfinite(cfg.boundsMinXZ[1]) ||
      !std::isfinite(cfg.boundsMaxXZ[0]) || !std::isfinite(cfg.boundsMaxXZ[1]) ||
      cfg.boundsMaxXZ[0] <= cfg.boundsMinXZ[0] || cfg.boundsMaxXZ[1] <= cfg.boundsMinXZ[1]) {
    return false;
  }
  if (!std::isfinite(cfg.heightMinY) || !std::isfinite(cfg.heightMaxY) || cfg.heightMaxY <= cfg.heightMinY) {
    return false;
  }
  if (!std::isfinite(cfg.blendHeightMeters) || cfg.blendHeightMeters < 0.02f || cfg.blendHeightMeters > 8.0f) {
    return false;
  }
  if (!std::isfinite(cfg.blendStrength) || cfg.blendStrength < 0.0f || cfg.blendStrength > 1.0f) {
    return false;
  }
  if (!std::isfinite(cfg.noiseScale) || cfg.noiseScale < 0.0f || cfg.noiseScale > 32.0f) {
    return false;
  }
  if (!std::isfinite(cfg.contactDarkening) || cfg.contactDarkening < 0.0f || cfg.contactDarkening > 0.85f) {
    return false;
  }
  return true;
}

}  // namespace

void TerrainBlendHost::setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath) {
  vertexSpirvPath_ = std::move(vertexSpirvPath);
  fragmentSpirvPath_ = std::move(fragmentSpirvPath);
  initFailed_ = false;
}

bool TerrainBlendHost::setBaseBlend(const TerrainBaseBlendConfig& config,
                                    std::span<const std::uint8_t> heightMaskRgba8,
                                    std::span<const std::uint8_t> albedoSrgbRgba8) {
  if (!isValidConfig(config)) return false;
  const std::uint64_t expectedBytes64 =
      static_cast<std::uint64_t>(config.width) * static_cast<std::uint64_t>(config.height) * 4ULL;
  if (heightMaskRgba8.size() != expectedBytes64 || albedoSrgbRgba8.size() != expectedBytes64) {
    return false;
  }
  config_ = config;
  pendingHeightMask_.assign(heightMaskRgba8.begin(), heightMaskRgba8.end());
  pendingAlbedo_.assign(albedoSrgbRgba8.begin(), albedoSrgbRgba8.end());
  uploadDirty_ = true;
  active_ = true;
  return true;
}

void TerrainBlendHost::clearBaseBlend() noexcept {
  active_ = false;
  uploadDirty_ = false;
  pendingHeightMask_.clear();
  pendingAlbedo_.clear();
}

bool TerrainBlendHost::ensurePipelineAndSampler(atlantis::rhi::Device& device) {
  if (pipeline_ && linearSampler_) return true;
  if (initFailed_) return false;
  const auto vs = loadSpirvWords(vertexSpirvPath_);
  const auto fs = loadSpirvWords(fragmentSpirvPath_);
  if (vs.empty() || fs.empty()) {
    initFailed_ = true;
    return false;
  }
  auto pipeRes = device.createPipeline({
      .vertexShader = {vs.data(), vs.size()},
      .fragmentShader = {fs.data(), fs.size()},
      .vertexInputLayout = {sizeof(float) * 2u, {{0u, 0u, rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(renderer::TerrainBaseBlendPushConstants),
      .sampledTextureBindingCount = 5u,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = rhi::ColorBlendMode::AlphaBlend,
      .cullMode = rhi::CullMode::None,
      .debugName = ATL_DEBUG_NAME("deferred_terrain_base_blend"),
  });
  if (pipeRes.isErr()) {
    initFailed_ = true;
    return false;
  }
  auto samplerRes = device.createSampler({
      .filter = rhi::Filter::Linear,
      .addressMode = rhi::AddressMode::ClampToEdge,
      .debugName = ATL_DEBUG_NAME("terrain_base_blend_linear_sampler"),
  });
  if (samplerRes.isErr()) {
    initFailed_ = true;
    return false;
  }
  pipeline_ = std::move(pipeRes.value());
  linearSampler_ = std::move(samplerRes.value());
  return true;
}

bool TerrainBlendHost::uploadPendingTextures(atlantis::rhi::Device& device) {
  if (!uploadDirty_) return heightMap_ != nullptr && albedoMap_ != nullptr;
  if (pendingHeightMask_.empty() || pendingAlbedo_.empty()) return false;

  if (heightMap_ || albedoMap_) {
    static_cast<void>(device.waitIdle());
    heightMap_.reset();
    albedoMap_.reset();
  }

  const rhi::Extent2D ext{config_.width, config_.height};
  auto hTex = device.createSampledTexture({
      .extent = ext,
      .format = rhi::SampledTextureFormat::Rgba8Unorm,
      .mipLevelCount = 1u,
      .debugName = ATL_DEBUG_NAME("terrain_base_blend_height_mask"),
  });
  auto aTex = device.createSampledTexture({
      .extent = ext,
      .format = rhi::SampledTextureFormat::Rgba8Srgb,
      .mipLevelCount = 1u,
      .debugName = ATL_DEBUG_NAME("terrain_base_blend_albedo"),
  });
  if (hTex.isErr() || aTex.isErr()) return false;

  const std::size_t texBytes = pendingHeightMask_.size();
  auto hStage = device.createBuffer({.purpose = rhi::BufferPurpose::Staging,
                                     .sizeBytes = texBytes,
                                     .debugName = ATL_DEBUG_NAME("terrain_base_blend_h_stage")});
  auto aStage = device.createBuffer({.purpose = rhi::BufferPurpose::Staging,
                                     .sizeBytes = texBytes,
                                     .debugName = ATL_DEBUG_NAME("terrain_base_blend_a_stage")});
  if (hStage.isErr() || aStage.isErr()) return false;
  std::memcpy(hStage.value()->mappedData(), pendingHeightMask_.data(), texBytes);
  std::memcpy(aStage.value()->mappedData(), pendingAlbedo_.data(), texBytes);

  auto submitTarget = device.createOffscreenTarget({
      .extent = rhi::Extent2D{1u, 1u},
      .format = rhi::Format::Rgba8Unorm,
      .debugName = ATL_DEBUG_NAME("terrain_base_blend_upload_target"),
  });
  auto cmdRes = device.createCommandList();
  if (submitTarget.isErr() || cmdRes.isErr()) return false;
  auto borrowedTarget = submitTarget.value()->acquireTarget();
  if (borrowedTarget.isErr()) return false;

  const std::array<rhi::SampledTextureUploadRegion, 1> region{{{0u, 0u, 0u, ext}}};
  render_graph::RenderGraphBuilder builder;
  const auto hRes = builder.declareResource("terrain_base_height_upload");
  const auto aRes = builder.declareResource("terrain_base_albedo_upload");
  const auto uploadPass = builder.declarePass("TerrainBaseBlendUpload");
  builder.writes(uploadPass, hRes, rhi::ResourceState::TransferDestination);
  builder.writes(uploadPass, aRes, rhi::ResourceState::TransferDestination);
  builder.setExecute(uploadPass, [&](rhi::CommandList& cl) {
    cl.copyBufferToTexture(*hStage.value(), *hTex.value(), region);
    cl.copyBufferToTexture(*aStage.value(), *aTex.value(), region);
  });
  auto compiled = builder.compile();
  if (compiled.isErr()) return false;
  const std::vector<render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0),
       .sampledTexture = hTex.value().get(),
       .finalState = rhi::ResourceState::ShaderRead},
      {.resource = compiled.value().resourceAt(1),
       .sampledTexture = aTex.value().get(),
       .finalState = rhi::ResourceState::ShaderRead},
  };
  render_graph::execute(compiled.value(), bindings, *cmdRes.value());
  if (device.submit(std::move(cmdRes.value()), *borrowedTarget.value()).isErr() || device.waitIdle().isErr()) {
    return false;
  }

  heightMap_ = std::move(hTex.value());
  albedoMap_ = std::move(aTex.value());
  pendingHeightMask_.clear();
  pendingHeightMask_.shrink_to_fit();
  pendingAlbedo_.clear();
  pendingAlbedo_.shrink_to_fit();
  uploadDirty_ = false;
  return true;
}

std::optional<atlantis::renderer::DeferredTerrainBaseBlendInput> TerrainBlendHost::prepareForFrame(
    atlantis::rhi::Device& device) {
  if (!active_) return std::nullopt;
  if (!ensurePipelineAndSampler(device)) return std::nullopt;
  if (!uploadPendingTextures(device)) return std::nullopt;

  renderer::TerrainBaseBlendPushConstants push{};
  push.heightMinY = config_.heightMinY;
  push.heightMaxY = config_.heightMaxY;
  push.boundsMinMaxXZ = {config_.boundsMinXZ[0], config_.boundsMinXZ[1], config_.boundsMaxXZ[0], config_.boundsMaxXZ[1]};
  push.blendParams = {config_.blendHeightMeters, config_.blendStrength, config_.noiseScale, config_.contactDarkening};
  return renderer::DeferredTerrainBaseBlendInput{
      .pipeline = *pipeline_,
      .heightMap = *heightMap_,
      .albedoMap = *albedoMap_,
      .linearSampler = *linearSampler_,
      .constants = push,
  };
}

void TerrainBlendHost::releaseGpuResources(atlantis::rhi::Device* device) noexcept {
  if (device != nullptr && (pipeline_ || linearSampler_ || heightMap_ || albedoMap_)) {
    static_cast<void>(device->waitIdle());
  }
  albedoMap_.reset();
  heightMap_.reset();
  linearSampler_.reset();
  pipeline_.reset();
  initFailed_ = false;
}

}  // namespace atlantis::runtime
