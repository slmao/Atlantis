#include <atlantis/runtime/runtime_application.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/pipeline.h>

#include <atlantis/renderer/deferred_frame.h>

#include <array>
#include <fstream>
#include <string>
#include <vector>

namespace atlantis::runtime {
namespace {

std::vector<std::uint32_t> shaderWords(const std::filesystem::path& path) {
  std::ifstream stream(path, std::ios::binary | std::ios::ate);
  if (!stream) return {};
  const auto size = stream.tellg();
  if (size <= 0 || size % 4 != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size) / 4);
  stream.seekg(0);
  if (!stream.read(reinterpret_cast<char*>(words.data()), size)) return {};
  return words;
}

bool refuse(std::string_view reason) {
  ATLANTIS_LOG_ERROR("Opaque probe refused: {}", reason);
  return false;
}
}

bool RuntimeApplication::loadOpaqueProbeWriters() {
  for (std::size_t key = 0; key < probeWriterShaders_.size(); ++key) {
    probeWriterShaders_[key] = shaderWords(probeShaderDirectory_ / ("deferred_records_" + std::to_string(key) + ".frag.spv"));
    if (probeWriterShaders_[key].empty()) return refuse("material writer shader " + std::to_string(key) + " unavailable");
  }
  return true;
}

bool RuntimeApplication::prepareOpaqueProbe(rhi::Extent2D extent, std::span<const renderer::DrawItem> items,
                                            unsigned resolveKey) {
  if (extent.width == 0 || extent.height == 0 || std::uint64_t{extent.width} * extent.height > 1920 * 1080)
    return refuse("fixture extent outside the 1080p envelope");

  for (const auto& item : items) {
    const auto& material = *item.material;
    if (material.alphaMode() == renderer::MaterialAlphaMode::Blend) continue;
    if (material.pushConstantLayout() != renderer::MaterialPushConstantLayout::PbrDirectLit ||
        !material.sampledTexture() || !material.sampler() || !material.emissiveTexture())
      return refuse("unsupported opaque material");
  }
  if (!probeDeferred_) return true;
  if (probeRecords_[0] && probeRecords_[0]->extent() != extent)
    return refuse("extent changed after view preparation");

  if (probeRecords_[0]) return probeResolvers_[resolveKey] != nullptr || refuse("lighting configuration changed");

  const std::string stem = "deferred_resolve_" + std::to_string(resolveKey);
  const std::string resolveId = "deferred/resolve_" + std::to_string(resolveKey);
  const auto* resolveArtifact = renderPipeline_ ? renderPipeline_->shaders().findArtifact(resolveId) : nullptr;
  const auto vertex = resolveArtifact
                          ? shaderWords(resolveArtifact->vertexSpirv)
                          : shaderWords(probeShaderDirectory_.parent_path() / "ambient_occlusion" /
                                        "ambient_occlusion.vert.spv");
  const auto fragment = resolveArtifact ? shaderWords(resolveArtifact->fragmentSpirv)
                                        : shaderWords(probeShaderDirectory_ / (stem + ".frag.spv"));
  if (vertex.empty() || fragment.empty()) return refuse("lighting resolve shader unavailable");
  auto resolver = device_->createPipeline({
      .vertexShader = {vertex.data(), vertex.size()}, .fragmentShader = {fragment.data(), fragment.size()},
      .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::HdrFormat::Rgba16Float, .pushConstantSizeBytes = sizeof(renderer::DeferredFrameConstants),
      .sampledTextureBindingCount = 5 + 2 * (resolveKey & 1U) + (resolveKey >> 1),
      .hasDepthAttachment = false, .depthWriteEnabled = false, .depthTestEnabled = false,
      .debugName = ATL_DEBUG_NAME(stem)});
  if (resolver.isErr()) return refuse("lighting resolve unavailable");

  std::unique_ptr<rhi::Texture> depth;
  if (!liveView_.depthTexture->isSampleable()) {
    auto result = device_->createTexture({.extent = extent, .sampled = true, .debugName = ATL_DEBUG_NAME("opaque_probe_depth")});
    if (result.isErr()) return refuse("sampleable D32 unavailable");
    depth = std::move(result.value());
  }
  std::array<std::unique_ptr<rhi::HdrColorTarget>, 3> records;
  std::unique_ptr<rhi::Sampler> sampler;
  if (!probeRecords_[0]) {
    auto pointSampler = device_->createSampler({});
    if (pointSampler.isErr()) return refuse("point sampler unavailable");
    sampler = std::move(pointSampler.value());
    constexpr std::array<std::string_view, 3> names{"opaque_surface", "opaque_shading", "opaque_payload"};
    for (std::size_t slot = 0; slot < records.size(); ++slot) {
      auto result = device_->createHdrColorTarget({.extent = extent, .debugName = ATL_DEBUG_NAME(names[slot])});
      if (result.isErr()) return refuse("material attachment " + std::to_string(slot) + " unavailable");
      records[slot] = std::move(result.value());
    }
  }

  probeResolvers_[resolveKey] = std::move(resolver.value());
  if (depth) liveView_.depthTexture = std::move(depth);
  probeRecords_ = std::move(records);
  probeSampler_ = std::move(sampler);
  ATLANTIS_LOG_INFO("Opaque probe: Deferred {}x{}", extent.width, extent.height);
  return true;
}

}  // namespace atlantis::runtime
