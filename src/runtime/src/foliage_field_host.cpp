#include <atlantis/runtime/foliage_field_host.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/render_target.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <fstream>
#include <utility>
#include <vector>

namespace atlantis::runtime {

namespace {

struct FoliageTuftVertex {
  std::array<float, 3> pos{};
  std::array<float, 2> uv{};
  std::array<float, 3> normal{};
};
static_assert(sizeof(FoliageTuftVertex) == 32);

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

[[nodiscard]] bool isValidSpecies(const FoliageSpeciesConfig& sp) noexcept {
  if (!std::isfinite(sp.widthMeters) || sp.widthMeters < 0.04f || sp.widthMeters > 4.0f) return false;
  if (!std::isfinite(sp.heightMinMeters) || !std::isfinite(sp.heightMaxMeters) ||
      sp.heightMinMeters < 0.04f || sp.heightMaxMeters < sp.heightMinMeters || sp.heightMaxMeters > 6.0f) {
    return false;
  }
  if (!std::isfinite(sp.fadeStartMeters) || !std::isfinite(sp.maxDistanceMeters) ||
      sp.fadeStartMeters < 0.0f || sp.maxDistanceMeters < 2.0f || sp.maxDistanceMeters > 500.0f) {
    return false;
  }
  if (!std::isfinite(sp.windAmplitude) || sp.windAmplitude < 0.0f || sp.windAmplitude > 2.0f) return false;
  if (!std::isfinite(sp.rootTerrainBlend) || sp.rootTerrainBlend < 0.0f || sp.rootTerrainBlend > 1.0f) return false;
  if (!std::isfinite(sp.densityScale) || sp.densityScale < 0.0f || sp.densityScale > 4.0f) return false;
  if (!std::isfinite(sp.roughness) || sp.roughness < 0.05f || sp.roughness > 1.0f) return false;
  if (sp.bladeStyle > 3u) return false;
  for (int c = 0; c < 3; ++c) {
    if (!std::isfinite(sp.baseColorLinear[c]) || sp.baseColorLinear[c] < 0.0f || sp.baseColorLinear[c] > 4.0f) {
      return false;
    }
    if (!std::isfinite(sp.tipColorLinear[c]) || sp.tipColorLinear[c] < 0.0f || sp.tipColorLinear[c] > 4.0f) {
      return false;
    }
  }
  return true;
}

[[nodiscard]] bool isValidFieldConfig(const FoliageFieldConfig& cfg) noexcept {
  if (cfg.width < 2u || cfg.height < 2u || cfg.width > FoliageFieldHost::kMaxDimension ||
      cfg.height > FoliageFieldHost::kMaxDimension) {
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
  if (!std::isfinite(cfg.gridSpacingMeters) || cfg.gridSpacingMeters < 0.15f || cfg.gridSpacingMeters > 4.0f) {
    return false;
  }
  if (cfg.gridHalfCells < 8u || cfg.gridHalfCells > FoliageFieldHost::kMaxGridHalfCells) return false;
  if (cfg.maxInstances == 0u || cfg.maxInstances > FoliageFieldHost::kMaxInstancesHardCap) return false;
  if (!std::isfinite(cfg.globalDensity) || cfg.globalDensity < 0.0f || cfg.globalDensity > 4.0f) return false;
  if (!std::isfinite(cfg.normalUpBias) || cfg.normalUpBias < 0.0f || cfg.normalUpBias > 1.0f) return false;
  if (!std::isfinite(cfg.rootAo) || cfg.rootAo < 0.1f || cfg.rootAo > 1.0f) return false;
  if (!std::isfinite(cfg.windScale) || cfg.windScale < 0.0f || cfg.windScale > 4.0f) return false;
  for (const auto& sp : cfg.species) {
    if (!isValidSpecies(sp)) return false;
  }
  return true;
}

// 7-blade slender radially fanned tuft (35 verts, 63 indices = 21 tris) for fine botanical silhouettes.
void buildProceduralTuftGeometry(std::array<FoliageTuftVertex, 35>& verts, std::array<std::uint16_t, 63>& indices) {
  constexpr float kPi = 3.14159265358979323846f;
  constexpr std::array<float, 7> kAngles{0.15f, 1.08f, 1.96f, 2.88f, 3.82f, 4.74f, 5.60f};
  constexpr std::array<float, 7> kHeightMul{0.78f, 1.04f, 0.88f, 1.12f, 0.82f, 0.96f, 0.72f};
  constexpr std::array<float, 7> kRadialBase{0.05f, 0.16f, 0.11f, 0.07f, 0.20f, 0.14f, 0.24f};
  constexpr std::array<float, 7> kSplay{0.22f, 0.32f, 0.28f, 0.18f, 0.38f, 0.26f, 0.42f};
  std::size_t vOut = 0u;
  std::size_t iOut = 0u;
  for (std::size_t b = 0u; b < 7u; ++b) {
    const float angle = kAngles[b];
    const float rx = std::cos(angle);
    const float rz = std::sin(angle);
    // Twist blade tangent slightly around each stem so blades catch sunlight from all azimuths.
    const float twist = (b % 2u == 0u) ? 0.22f : -0.22f;
    const float tx = -std::sin(angle + twist);
    const float tz = std::cos(angle + twist);
    const float hMul = kHeightMul[b];
    const float r0 = kRadialBase[b];
    const float splay = kSplay[b];
    const float nLen = std::sqrt(rx * rx * 0.28f + 0.88f * 0.88f + rz * rz * 0.28f);
    const std::array<float, 3> nrm{rx * 0.52f / nLen, 0.88f / nLen, rz * 0.52f / nLen};

    const auto base = static_cast<std::uint16_t>(vOut);
    constexpr float kHalfW0 = 0.064f;
    constexpr float kHalfW1 = 0.038f;
    // Tier 0 (root, uv.y = 0.0)
    verts[vOut++] = {{rx * r0 - tx * kHalfW0, 0.0f, rz * r0 - tz * kHalfW0}, {0.0f, 0.0f}, nrm};
    verts[vOut++] = {{rx * r0 + tx * kHalfW0, 0.0f, rz * r0 + tz * kHalfW0}, {1.0f, 0.0f}, nrm};
    // Tier 1 (mid arch, uv.y = 0.54)
    const float r1 = r0 + splay * 0.44f;
    verts[vOut++] = {{rx * r1 - tx * kHalfW1, 0.54f * hMul, rz * r1 - tz * kHalfW1}, {0.15f, 0.54f}, nrm};
    verts[vOut++] = {{rx * r1 + tx * kHalfW1, 0.54f * hMul, rz * r1 + tz * kHalfW1}, {0.85f, 0.54f}, nrm};
    // Tier 2 (tapered arched tip, uv.y = 1.0)
    const float r2 = r0 + splay;
    verts[vOut++] = {{rx * r2, 1.0f * hMul, rz * r2}, {0.5f, 1.0f}, nrm};

    indices[iOut++] = static_cast<std::uint16_t>(base + 0u);
    indices[iOut++] = static_cast<std::uint16_t>(base + 1u);
    indices[iOut++] = static_cast<std::uint16_t>(base + 2u);
    indices[iOut++] = static_cast<std::uint16_t>(base + 1u);
    indices[iOut++] = static_cast<std::uint16_t>(base + 3u);
    indices[iOut++] = static_cast<std::uint16_t>(base + 2u);
    indices[iOut++] = static_cast<std::uint16_t>(base + 2u);
    indices[iOut++] = static_cast<std::uint16_t>(base + 3u);
    indices[iOut++] = static_cast<std::uint16_t>(base + 4u);
  }
  static_cast<void>(kPi);
}

}  // namespace

void FoliageFieldHost::setShaderPaths(std::string cullComputeSpirvPath, std::string vertexSpirvPath,
                                      std::string deferredFragmentSpirvPath, std::string forwardFragmentSpirvPath) {
  cullComputeSpirvPath_ = std::move(cullComputeSpirvPath);
  vertexSpirvPath_ = std::move(vertexSpirvPath);
  deferredFragmentSpirvPath_ = std::move(deferredFragmentSpirvPath);
  forwardFragmentSpirvPath_ = std::move(forwardFragmentSpirvPath);
  initFailed_ = false;
}

bool FoliageFieldHost::setFoliageField(const FoliageFieldConfig& config,
                                       std::span<const std::uint8_t> heightMaskRgba8,
                                       std::span<const std::uint8_t> densityRgba8,
                                       std::span<const std::uint8_t> groundAlbedoSrgbRgba8) {
  if (!isValidFieldConfig(config)) return false;
  const std::uint64_t expectedBytes =
      static_cast<std::uint64_t>(config.width) * static_cast<std::uint64_t>(config.height) * 4ULL;
  if (heightMaskRgba8.size() != expectedBytes || densityRgba8.size() != expectedBytes ||
      groundAlbedoSrgbRgba8.size() != expectedBytes) {
    return false;
  }
  config_ = config;
  pendingHeightMask_.assign(heightMaskRgba8.begin(), heightMaskRgba8.end());
  pendingDensity_.assign(densityRgba8.begin(), densityRgba8.end());
  pendingAlbedo_.assign(groundAlbedoSrgbRgba8.begin(), groundAlbedoSrgbRgba8.end());
  uploadDirty_ = true;
  active_ = true;
  return true;
}

void FoliageFieldHost::clearFoliageField() noexcept {
  active_ = false;
  uploadDirty_ = false;
  pendingHeightMask_.clear();
  pendingDensity_.clear();
  pendingAlbedo_.clear();
}

bool FoliageFieldHost::ensurePipelinesAndTuftMesh(atlantis::rhi::Device& device) {
  if (cullPipeline_ && deferredPipeline_ && linearSampler_ && tuftVertexBuffer_ && tuftIndexBuffer_ &&
      fieldUniformBuffer_ && indirectBuffer_) {
    return true;
  }
  if (initFailed_) return false;
  if (!device.computeCapabilities().supported) {
    initFailed_ = true;
    return false;
  }
  const auto cullSpv = loadSpirvWords(cullComputeSpirvPath_);
  const auto vertSpv = loadSpirvWords(vertexSpirvPath_);
  const auto defFragSpv = loadSpirvWords(deferredFragmentSpirvPath_);
  const auto fwdFragSpv = loadSpirvWords(forwardFragmentSpirvPath_);
  if (cullSpv.empty() || vertSpv.empty() || defFragSpv.empty()) {
    initFailed_ = true;
    return false;
  }

  static constexpr std::array<rhi::ComputeBindingDesc, 6> kCullBindings{{
      {0u, rhi::ComputeDescriptorType::UniformBuffer},
      {1u, rhi::ComputeDescriptorType::SampledTexture},
      {2u, rhi::ComputeDescriptorType::SampledTexture},
      {3u, rhi::ComputeDescriptorType::SampledTexture},
      {4u, rhi::ComputeDescriptorType::StorageBuffer},
      {5u, rhi::ComputeDescriptorType::StorageBuffer},
  }};
  auto cullRes = device.createComputePipeline({
      .computeShader = {cullSpv.data(), cullSpv.size()},
      .bindings = kCullBindings,
      .pushConstantSizeBytes = 0u,
      .debugName = ATL_DEBUG_NAME("foliage_scatter_cull"),
  });
  if (cullRes.isErr()) {
    initFailed_ = true;
    return false;
  }

  const rhi::VertexInputLayout tuftLayout{
      .strideBytes = sizeof(FoliageTuftVertex),
      .attributes = {
          {0u, 0u, rhi::VertexAttributeFormat::Float3},
          {1u, 12u, rhi::VertexAttributeFormat::Float2},
          {2u, 20u, rhi::VertexAttributeFormat::Float3},
      },
  };
  auto defRes = device.createPipeline({
      .vertexShader = {vertSpv.data(), vertSpv.size()},
      .fragmentShader = {defFragSpv.data(), defFragSpv.size()},
      .vertexInputLayout = tuftLayout,
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(renderer::FoliageScatterPushConstants),
      .sampledTextureBindingCount = 0u,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .depthTestEnabled = true,
      .cullMode = rhi::CullMode::None,
      .colorAttachmentLayout = rhi::ColorAttachmentLayout::ThreeHdr,
      .hasVertexStorageBuffer = true,
      .debugName = ATL_DEBUG_NAME("foliage_scatter_deferred"),
  });
  if (defRes.isErr()) {
    initFailed_ = true;
    return false;
  }

  std::unique_ptr<rhi::Pipeline> fwdPipe;
  if (!fwdFragSpv.empty()) {
    auto fwdRes = device.createPipeline({
        .vertexShader = {vertSpv.data(), vertSpv.size()},
        .fragmentShader = {fwdFragSpv.data(), fwdFragSpv.size()},
        .vertexInputLayout = tuftLayout,
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(renderer::FoliageScatterPushConstants),
        .sampledTextureBindingCount = 0u,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = true,
        .depthWriteEnabled = true,
        .depthTestEnabled = true,
        .cullMode = rhi::CullMode::None,
        .colorAttachmentLayout = rhi::ColorAttachmentLayout::Default,
        .hasVertexStorageBuffer = true,
        .debugName = ATL_DEBUG_NAME("foliage_scatter_forward"),
    });
    if (fwdRes.isOk()) fwdPipe = std::move(fwdRes.value());
  }

  auto samplerRes = device.createSampler({
      .filter = rhi::Filter::Linear,
      .addressMode = rhi::AddressMode::ClampToEdge,
      .debugName = ATL_DEBUG_NAME("foliage_scatter_linear_sampler"),
  });
  if (samplerRes.isErr()) {
    initFailed_ = true;
    return false;
  }

  std::array<FoliageTuftVertex, 35> tuftVerts{};
  std::array<std::uint16_t, 63> tuftIndices{};
  buildProceduralTuftGeometry(tuftVerts, tuftIndices);

  auto vbRes = device.createBuffer({
      .purpose = rhi::BufferPurpose::Vertex,
      .sizeBytes = sizeof(tuftVerts),
      .debugName = ATL_DEBUG_NAME("foliage_tuft_vb"),
  });
  auto ibRes = device.createBuffer({
      .purpose = rhi::BufferPurpose::Index,
      .sizeBytes = sizeof(tuftIndices),
      .indexType = rhi::IndexType::Uint16,
      .debugName = ATL_DEBUG_NAME("foliage_tuft_ib"),
  });
  auto uboRes = device.createBuffer({
      .purpose = rhi::BufferPurpose::Uniform,
      .sizeBytes = sizeof(renderer::FoliageFieldUniformGpu),
      .debugName = ATL_DEBUG_NAME("foliage_field_ubo"),
  });
  auto indRes = device.createBuffer({
      .purpose = rhi::BufferPurpose::IndirectStorage,
      .sizeBytes = sizeof(renderer::FoliageDrawIndexedIndirectCommand),
      .memoryUsage = rhi::BufferMemoryUsage::DeviceLocal,
      .debugName = ATL_DEBUG_NAME("foliage_indirect_cmd"),
  });
  if (vbRes.isErr() || ibRes.isErr() || uboRes.isErr() || indRes.isErr()) {
    initFailed_ = true;
    return false;
  }
  std::memcpy(vbRes.value()->mappedData(), tuftVerts.data(), sizeof(tuftVerts));
  std::memcpy(ibRes.value()->mappedData(), tuftIndices.data(), sizeof(tuftIndices));

  cullPipeline_ = std::move(cullRes.value());
  deferredPipeline_ = std::move(defRes.value());
  forwardPipeline_ = std::move(fwdPipe);
  linearSampler_ = std::move(samplerRes.value());
  tuftVertexBuffer_ = std::move(vbRes.value());
  tuftIndexBuffer_ = std::move(ibRes.value());
  fieldUniformBuffer_ = std::move(uboRes.value());
  indirectBuffer_ = std::move(indRes.value());
  return true;
}

bool FoliageFieldHost::ensureFieldBuffersAndTextures(atlantis::rhi::Device& device) {
  const std::uint32_t targetMax = std::clamp(config_.maxInstances, 1u, kMaxInstancesHardCap);
  if (!instanceBuffer_ || allocatedMaxInstances_ < targetMax) {
    if (instanceBuffer_) {
      static_cast<void>(device.waitIdle());
      instanceBuffer_.reset();
    }
    auto instRes = device.createBuffer({
        .purpose = rhi::BufferPurpose::IndirectStorage,
        .sizeBytes = static_cast<std::size_t>(targetMax) * sizeof(renderer::FoliageInstanceGpu),
        .memoryUsage = rhi::BufferMemoryUsage::DeviceLocal,
        .debugName = ATL_DEBUG_NAME("foliage_instances_ssbo"),
    });
    if (instRes.isErr()) return false;
    instanceBuffer_ = std::move(instRes.value());
    allocatedMaxInstances_ = targetMax;
  }

  if (!uploadDirty_) {
    return heightMaskMap_ != nullptr && densityMap_ != nullptr && groundAlbedoMap_ != nullptr;
  }
  if (pendingHeightMask_.empty() || pendingDensity_.empty() || pendingAlbedo_.empty()) return false;

  if (heightMaskMap_ || densityMap_ || groundAlbedoMap_) {
    static_cast<void>(device.waitIdle());
    heightMaskMap_.reset();
    densityMap_.reset();
    groundAlbedoMap_.reset();
  }

  const rhi::Extent2D ext{config_.width, config_.height};
  auto hTex = device.createSampledTexture({
      .extent = ext,
      .format = rhi::SampledTextureFormat::Rgba8Unorm,
      .mipLevelCount = 1u,
      .debugName = ATL_DEBUG_NAME("foliage_height_mask"),
  });
  auto dTex = device.createSampledTexture({
      .extent = ext,
      .format = rhi::SampledTextureFormat::Rgba8Unorm,
      .mipLevelCount = 1u,
      .debugName = ATL_DEBUG_NAME("foliage_density_map"),
  });
  auto aTex = device.createSampledTexture({
      .extent = ext,
      .format = rhi::SampledTextureFormat::Rgba8Srgb,
      .mipLevelCount = 1u,
      .debugName = ATL_DEBUG_NAME("foliage_ground_albedo"),
  });
  if (hTex.isErr() || dTex.isErr() || aTex.isErr()) return false;

  const std::size_t texBytes = pendingHeightMask_.size();
  auto hStage = device.createBuffer({.purpose = rhi::BufferPurpose::Staging,
                                     .sizeBytes = texBytes,
                                     .debugName = ATL_DEBUG_NAME("foliage_height_stage")});
  auto dStage = device.createBuffer({.purpose = rhi::BufferPurpose::Staging,
                                     .sizeBytes = texBytes,
                                     .debugName = ATL_DEBUG_NAME("foliage_density_stage")});
  auto aStage = device.createBuffer({.purpose = rhi::BufferPurpose::Staging,
                                     .sizeBytes = texBytes,
                                     .debugName = ATL_DEBUG_NAME("foliage_albedo_stage")});
  if (hStage.isErr() || dStage.isErr() || aStage.isErr()) return false;
  std::memcpy(hStage.value()->mappedData(), pendingHeightMask_.data(), texBytes);
  std::memcpy(dStage.value()->mappedData(), pendingDensity_.data(), texBytes);
  std::memcpy(aStage.value()->mappedData(), pendingAlbedo_.data(), texBytes);

  auto submitTarget = device.createOffscreenTarget({
      .extent = rhi::Extent2D{1u, 1u},
      .format = rhi::Format::Rgba8Unorm,
      .debugName = ATL_DEBUG_NAME("foliage_upload_target"),
  });
  auto cmdRes = device.createCommandList();
  if (submitTarget.isErr() || cmdRes.isErr()) return false;
  auto borrowedTarget = submitTarget.value()->acquireTarget();
  if (borrowedTarget.isErr()) return false;

  const std::array<rhi::SampledTextureUploadRegion, 1> region{{{0u, 0u, 0u, ext}}};
  render_graph::RenderGraphBuilder builder;
  const auto hRes = builder.declareResource("foliage_height_upload");
  const auto dRes = builder.declareResource("foliage_density_upload");
  const auto aRes = builder.declareResource("foliage_albedo_upload");
  const auto uploadPass = builder.declarePass("FoliageFieldUpload");
  builder.writes(uploadPass, hRes, rhi::ResourceState::TransferDestination);
  builder.writes(uploadPass, dRes, rhi::ResourceState::TransferDestination);
  builder.writes(uploadPass, aRes, rhi::ResourceState::TransferDestination);
  builder.setExecute(uploadPass, [&](rhi::CommandList& cl) {
    cl.copyBufferToTexture(*hStage.value(), *hTex.value(), region);
    cl.copyBufferToTexture(*dStage.value(), *dTex.value(), region);
    cl.copyBufferToTexture(*aStage.value(), *aTex.value(), region);
  });
  auto compiled = builder.compile();
  if (compiled.isErr()) return false;
  const std::vector<render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0),
       .sampledTexture = hTex.value().get(),
       .finalState = rhi::ResourceState::ComputeShaderSampledRead},
      {.resource = compiled.value().resourceAt(1),
       .sampledTexture = dTex.value().get(),
       .finalState = rhi::ResourceState::ComputeShaderSampledRead},
      {.resource = compiled.value().resourceAt(2),
       .sampledTexture = aTex.value().get(),
       .finalState = rhi::ResourceState::ComputeShaderSampledRead},
  };
  render_graph::execute(compiled.value(), bindings, *cmdRes.value());
  if (device.submit(std::move(cmdRes.value()), *borrowedTarget.value()).isErr() || device.waitIdle().isErr()) {
    return false;
  }

  heightMaskMap_ = std::move(hTex.value());
  densityMap_ = std::move(dTex.value());
  groundAlbedoMap_ = std::move(aTex.value());
  pendingHeightMask_.clear();
  pendingHeightMask_.shrink_to_fit();
  pendingDensity_.clear();
  pendingDensity_.shrink_to_fit();
  pendingAlbedo_.clear();
  pendingAlbedo_.shrink_to_fit();
  uploadDirty_ = false;
  return true;
}

std::optional<atlantis::renderer::DeferredFoliageScatterInput> FoliageFieldHost::prepareForFrame(
    atlantis::rhi::Device& device, const std::array<float, 16>& view, const std::array<float, 16>& projection,
    const std::array<float, 3>& cameraWorldPos) {
  if (!active_) return std::nullopt;
  if (!ensurePipelinesAndTuftMesh(device)) return std::nullopt;
  if (!ensureFieldBuffersAndTextures(device)) return std::nullopt;

  // Bias grid window center forward along camera horizontal look direction while snapping to integer world cells.
  const float spacing = config_.gridSpacingMeters;
  const float halfExtent = static_cast<float>(config_.gridHalfCells) * spacing;
  float focusX = cameraWorldPos[0];
  float focusZ = cameraWorldPos[2];
  const float fwdX = -view[2];
  const float fwdZ = -view[10];
  const float fwdLen = std::sqrt(fwdX * fwdX + fwdZ * fwdZ);
  if (fwdLen > 0.01f) {
    const float camElev = std::max(cameraWorldPos[1] - config_.heightMinY, 0.0f);
    const float lead = std::clamp(camElev * 0.65f, 0.0f, halfExtent * 0.45f);
    focusX += (fwdX / fwdLen) * lead;
    focusZ += (fwdZ / fwdLen) * lead;
  }
  const int originCellX = static_cast<int>(std::floor(focusX / spacing)) - static_cast<int>(config_.gridHalfCells);
  const int originCellZ = static_cast<int>(std::floor(focusZ / spacing)) - static_cast<int>(config_.gridHalfCells);

  renderer::FoliageFieldUniformGpu ubo{};
  ubo.viewProj = renderer::cameraViewProjection(view, projection);
  ubo.boundsMinMaxXZ = {config_.boundsMinXZ[0], config_.boundsMinXZ[1], config_.boundsMaxXZ[0], config_.boundsMaxXZ[1]};
  ubo.heightAndGrid = {config_.heightMinY, config_.heightMaxY, spacing, static_cast<float>(config_.gridHalfCells)};
  ubo.cameraAndOriginX = {cameraWorldPos[0], cameraWorldPos[1], cameraWorldPos[2], static_cast<float>(originCellX)};
  ubo.originZAndLimits = {static_cast<float>(originCellZ), static_cast<float>(config_.maxInstances),
                          config_.globalDensity, static_cast<float>(kTuftIndexCount)};
  ubo.extraParams = {static_cast<float>(config_.seed & 0xFFFFu), 0.0f, 0.0f, 0.0f};
  for (std::size_t i = 0u; i < 4u; ++i) {
    const auto& sp = config_.species[i];
    ubo.species[i].sizeAndFade = {sp.widthMeters, sp.heightMinMeters, sp.heightMaxMeters, sp.fadeStartMeters};
    ubo.species[i].rangeAndWind = {sp.maxDistanceMeters, sp.windAmplitude, sp.rootTerrainBlend, sp.densityScale};
    ubo.species[i].baseColorAndStyle = {sp.baseColorLinear[0], sp.baseColorLinear[1], sp.baseColorLinear[2],
                                        static_cast<float>(sp.bladeStyle)};
    ubo.species[i].tipColorAndRoughness = {sp.tipColorLinear[0], sp.tipColorLinear[1], sp.tipColorLinear[2],
                                           sp.roughness};
  }
  std::memcpy(fieldUniformBuffer_->mappedData(), &ubo, sizeof(ubo));

  const std::uint32_t gridSide = config_.gridHalfCells * 2u;
  const std::uint32_t groups = (gridSide + 7u) / 8u;
  renderer::FoliageScatterPushConstants push{};
  push.shadingParams = {6.0f, config_.normalUpBias, config_.rootAo, config_.windScale};
  return renderer::DeferredFoliageScatterInput{
      .cullPipeline = *cullPipeline_,
      .deferredPipeline = *deferredPipeline_,
      .forwardPipeline = forwardPipeline_.get(),
      .fieldUniformBuffer = *fieldUniformBuffer_,
      .heightMaskMap = *heightMaskMap_,
      .densityMap = *densityMap_,
      .groundAlbedoMap = *groundAlbedoMap_,
      .linearSampler = *linearSampler_,
      .instanceBuffer = *instanceBuffer_,
      .indirectBuffer = *indirectBuffer_,
      .tuftVertexBuffer = *tuftVertexBuffer_,
      .tuftIndexBuffer = *tuftIndexBuffer_,
      .dispatchGroupsX = groups,
      .dispatchGroupsY = groups,
      .pushConstants = push,
  };
}

void FoliageFieldHost::releaseGpuResources(atlantis::rhi::Device* device) noexcept {
  if (device != nullptr && (cullPipeline_ || deferredPipeline_ || forwardPipeline_ || instanceBuffer_ ||
                            indirectBuffer_ || heightMaskMap_ || densityMap_ || groundAlbedoMap_)) {
    static_cast<void>(device->waitIdle());
  }
  groundAlbedoMap_.reset();
  densityMap_.reset();
  heightMaskMap_.reset();
  indirectBuffer_.reset();
  instanceBuffer_.reset();
  allocatedMaxInstances_ = 0u;
  fieldUniformBuffer_.reset();
  tuftIndexBuffer_.reset();
  tuftVertexBuffer_.reset();
  linearSampler_.reset();
  forwardPipeline_.reset();
  deferredPipeline_.reset();
  cullPipeline_.reset();
  initFailed_ = false;
}

}  // namespace atlantis::runtime
