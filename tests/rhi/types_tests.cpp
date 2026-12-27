#include <atlantis/rhi/types.h>

#include <cstddef>
#include <iterator>

#include <catch2/catch_test_macros.hpp>

using atlantis::rhi::AddressMode;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::ClearColorValue;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Filter;
using atlantis::rhi::BufferCreateParams;
using atlantis::rhi::Format;
using atlantis::rhi::IndexType;
using atlantis::rhi::MipFilter;
using atlantis::rhi::OffscreenTargetCreateParams;
using atlantis::rhi::PipelineCreateParams;
using atlantis::rhi::PresentationError;
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTextureCreateParams;
using atlantis::rhi::SampledTextureDimension;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::SampledTextureUploadRegion;
using atlantis::rhi::SamplerCreateParams;
using atlantis::rhi::ShadowMapCreateParams;
using atlantis::rhi::SwapchainMetadata;

TEST_CASE("Extent2D defaults to zero", "[rhi][extent2d]") {
  const Extent2D extent;
  REQUIRE(extent.width == 0);
  REQUIRE(extent.height == 0);
}

TEST_CASE("Extent2D detects the zero state", "[rhi][extent2d]") {
  REQUIRE(Extent2D{}.isZero());
  REQUIRE(Extent2D{0, 0}.isZero());
  REQUIRE_FALSE(Extent2D{1, 0}.isZero());
  REQUIRE_FALSE(Extent2D{0, 1}.isZero());
  REQUIRE_FALSE(Extent2D{1920, 1080}.isZero());
}

TEST_CASE("Extent2D equality and inequality", "[rhi][extent2d]") {
  REQUIRE(Extent2D{1920, 1080} == Extent2D{1920, 1080});
  REQUIRE_FALSE(Extent2D{1920, 1080} == Extent2D{1280, 720});
  REQUIRE_FALSE(Extent2D{1920, 1080} == Extent2D{1080, 1920});
}

TEST_CASE("Format enumerators are all distinct and usable", "[rhi][format]") {
  const Format formats[] = {Format::Unknown, Format::Bgra8Unorm, Format::Bgra8Srgb, Format::Rgba8Unorm,
                             Format::Rgba8Srgb};
  for (std::size_t i = 0; i < std::size(formats); ++i) {
    for (std::size_t j = 0; j < std::size(formats); ++j) {
      REQUIRE((formats[i] == formats[j]) == (i == j));
    }
  }
}

TEST_CASE("SwapchainMetadata defaults to the pre-recreation state", "[rhi][swapchain_metadata]") {
  const SwapchainMetadata metadata;
  REQUIRE(metadata.imageCount == 0);
  REQUIRE(metadata.format == Format::Unknown);
  REQUIRE(metadata.extent.isZero());
  REQUIRE(metadata.presentMode == atlantis::rhi::PresentMode::Fifo);
}

TEST_CASE("SwapchainMetadata stores and returns image count, format, and extent", "[rhi][swapchain_metadata]") {
  SwapchainMetadata metadata;
  metadata.imageCount = 3;
  metadata.format = Format::Bgra8Unorm;
  metadata.extent = Extent2D{1920, 1080};

  REQUIRE(metadata.imageCount == 3);
  REQUIRE(metadata.format == Format::Bgra8Unorm);
  REQUIRE(metadata.extent == Extent2D{1920, 1080});
}

TEST_CASE("PresentationError enumerators construct and compare", "[rhi][presentation_error]") {
  const PresentationError errors[] = {PresentationError::SurfaceLost, PresentationError::SwapchainCreationFailed,
                                       PresentationError::DeviceLost, PresentationError::Unknown};
  for (std::size_t i = 0; i < std::size(errors); ++i) {
    for (std::size_t j = 0; j < std::size(errors); ++j) {
      REQUIRE((errors[i] == errors[j]) == (i == j));
    }
  }
}

TEST_CASE("ResourceState enumerators are all distinct and usable", "[rhi][resource_state]") {
  const ResourceState states[] = {ResourceState::Undefined, ResourceState::ColorAttachmentWrite,
                                   ResourceState::PresentSource, ResourceState::TransferSource};
  for (std::size_t i = 0; i < std::size(states); ++i) {
    for (std::size_t j = 0; j < std::size(states); ++j) {
      REQUIRE((states[i] == states[j]) == (i == j));
    }
  }
}

TEST_CASE("BufferPurpose enumerators are all distinct and usable", "[rhi][buffer_purpose]") {
  const BufferPurpose purposes[] = {BufferPurpose::Vertex, BufferPurpose::Index, BufferPurpose::Uniform,
                                     BufferPurpose::Readback};
  for (std::size_t i = 0; i < std::size(purposes); ++i) {
    for (std::size_t j = 0; j < std::size(purposes); ++j) {
      REQUIRE((purposes[i] == purposes[j]) == (i == j));
    }
  }
}

// Spec 0039/ADR-0086: index width is a Buffer-creation property, and its
// default is what keeps every pre-Spec-0039 index-buffer creation site
// meaning exactly what it meant before.
TEST_CASE("IndexType enumerators are distinct", "[rhi][index_type]") {
  const IndexType types[] = {IndexType::Uint16, IndexType::Uint32};
  for (std::size_t i = 0; i < std::size(types); ++i) {
    for (std::size_t j = 0; j < std::size(types); ++j) {
      REQUIRE((types[i] == types[j]) == (i == j));
    }
  }
}

TEST_CASE("BufferCreateParams defaults indexType to Uint16", "[rhi][buffer_create_params]") {
  const BufferCreateParams defaulted;
  REQUIRE(defaulted.indexType == IndexType::Uint16);

  // The shape every existing call site uses: purpose and sizeBytes only.
  const BufferCreateParams indexParams{.purpose = BufferPurpose::Index, .sizeBytes = 12};
  REQUIRE(indexParams.indexType == IndexType::Uint16);
}

TEST_CASE("BufferCreateParams equality separates two params differing only in indexType",
          "[rhi][buffer_create_params]") {
  const BufferCreateParams u16{.purpose = BufferPurpose::Index, .sizeBytes = 64, .indexType = IndexType::Uint16};
  const BufferCreateParams u32{.purpose = BufferPurpose::Index, .sizeBytes = 64, .indexType = IndexType::Uint32};

  REQUIRE(u16 == u16);
  REQUIRE(u32 == u32);
  REQUIRE_FALSE(u16 == u32);

  // And it still separates the two members it always did.
  const BufferCreateParams otherPurpose{
      .purpose = BufferPurpose::Vertex, .sizeBytes = 64, .indexType = IndexType::Uint32};
  const BufferCreateParams otherSize{.purpose = BufferPurpose::Index, .sizeBytes = 32, .indexType = IndexType::Uint32};
  REQUIRE_FALSE(u32 == otherPurpose);
  REQUIRE_FALSE(u32 == otherSize);
}

TEST_CASE("ClearColorValue defaults to opaque black", "[rhi][clear_color_value]") {
  const ClearColorValue color;
  REQUIRE(color.r == 0.0f);
  REQUIRE(color.g == 0.0f);
  REQUIRE(color.b == 0.0f);
  REQUIRE(color.a == 1.0f);
}

TEST_CASE("ClearColorValue equality and inequality", "[rhi][clear_color_value]") {
  REQUIRE(ClearColorValue{0.1f, 0.2f, 0.3f, 1.0f} == ClearColorValue{0.1f, 0.2f, 0.3f, 1.0f});
  REQUIRE_FALSE(ClearColorValue{0.1f, 0.2f, 0.3f, 1.0f} == ClearColorValue{0.9f, 0.2f, 0.3f, 1.0f});
  REQUIRE_FALSE(ClearColorValue{} == ClearColorValue{0.0f, 0.0f, 0.0f, 0.0f});
}

TEST_CASE("OffscreenTargetCreateParams defaults to a real, usable format", "[rhi][offscreen_target_create_params]") {
  const OffscreenTargetCreateParams params;
  REQUIRE(params.extent.isZero());
  REQUIRE(params.format == Format::Rgba8Unorm);
}

TEST_CASE("OffscreenTargetCreateParams equality and inequality", "[rhi][offscreen_target_create_params]") {
  REQUIRE(OffscreenTargetCreateParams{Extent2D{512, 512}, Format::Rgba8Unorm} ==
          OffscreenTargetCreateParams{Extent2D{512, 512}, Format::Rgba8Unorm});
  REQUIRE_FALSE(OffscreenTargetCreateParams{Extent2D{512, 512}, Format::Rgba8Unorm} ==
                OffscreenTargetCreateParams{Extent2D{256, 256}, Format::Rgba8Unorm});
  REQUIRE_FALSE(OffscreenTargetCreateParams{Extent2D{512, 512}, Format::Rgba8Unorm} ==
                OffscreenTargetCreateParams{Extent2D{512, 512}, Format::Bgra8Unorm});
}

TEST_CASE("SampledTextureCreateParams defaults to a real, usable format", "[rhi][sampled_texture_create_params]") {
  const SampledTextureCreateParams params;
  REQUIRE(params.extent.isZero());
  REQUIRE(params.format == SampledTextureFormat::Rgba8Unorm);
  REQUIRE(params.dimension == SampledTextureDimension::Texture2D);
  REQUIRE(params.mipLevelCount == 1);
}

TEST_CASE("SampledTextureCreateParams equality and inequality", "[rhi][sampled_texture_create_params]") {
  REQUIRE(SampledTextureCreateParams{Extent2D{64, 64}, SampledTextureFormat::Rgba8Unorm} ==
          SampledTextureCreateParams{Extent2D{64, 64}, SampledTextureFormat::Rgba8Unorm});
  REQUIRE_FALSE(SampledTextureCreateParams{Extent2D{64, 64}, SampledTextureFormat::Rgba8Unorm} ==
                SampledTextureCreateParams{Extent2D{32, 32}, SampledTextureFormat::Rgba8Unorm});
  REQUIRE_FALSE(SampledTextureCreateParams{Extent2D{64, 64}, SampledTextureFormat::Rgba8Unorm} ==
                SampledTextureCreateParams{Extent2D{64, 64}, SampledTextureFormat::Rgba8Srgb});
  REQUIRE_FALSE(SampledTextureCreateParams{.extent = {64, 64},
                                           .format = SampledTextureFormat::Rgba16Float,
                                           .dimension = SampledTextureDimension::TextureCube,
                                           .mipLevelCount = 7} ==
                SampledTextureCreateParams{.extent = {64, 64},
                                           .format = SampledTextureFormat::Rg16Float,
                                           .dimension = SampledTextureDimension::TextureCube,
                                           .mipLevelCount = 7});
  REQUIRE_FALSE(SampledTextureCreateParams{.extent = {64, 64},
                                           .dimension = SampledTextureDimension::TextureCube,
                                           .mipLevelCount = 7} ==
                SampledTextureCreateParams{.extent = {64, 64}, .mipLevelCount = 7});
  REQUIRE_FALSE(SampledTextureCreateParams{.extent = {64, 64},
                                           .dimension = SampledTextureDimension::TextureCube,
                                           .mipLevelCount = 7} ==
                SampledTextureCreateParams{.extent = {64, 64},
                                           .dimension = SampledTextureDimension::TextureCube,
                                           .mipLevelCount = 6});
}

TEST_CASE("SampledTextureUploadRegion equality includes every subresource field",
          "[rhi][sampled_texture_upload_region]") {
  const SampledTextureUploadRegion region{.bufferOffsetBytes = 128, .mipLevel = 2, .arrayLayer = 4, .extent = {8, 8}};
  REQUIRE(region == region);
  REQUIRE_FALSE(region == SampledTextureUploadRegion{.bufferOffsetBytes = 64, .mipLevel = 2, .arrayLayer = 4, .extent = {8, 8}});
  REQUIRE_FALSE(region == SampledTextureUploadRegion{.bufferOffsetBytes = 128, .mipLevel = 1, .arrayLayer = 4, .extent = {8, 8}});
  REQUIRE_FALSE(region == SampledTextureUploadRegion{.bufferOffsetBytes = 128, .mipLevel = 2, .arrayLayer = 3, .extent = {8, 8}});
  REQUIRE_FALSE(region == SampledTextureUploadRegion{.bufferOffsetBytes = 128, .mipLevel = 2, .arrayLayer = 4, .extent = {4, 8}});
}

TEST_CASE("SamplerCreateParams defaults to a real, usable filter and address mode", "[rhi][sampler_create_params]") {
  const SamplerCreateParams params;
  REQUIRE(params.filter == Filter::Nearest);
  REQUIRE(params.addressMode == AddressMode::ClampToEdge);
  REQUIRE(params.mipFilter == MipFilter::Nearest);
  REQUIRE(params.minLod == 0.0F);
  REQUIRE(params.maxLod == 0.0F);
}

TEST_CASE("SamplerCreateParams equality and inequality", "[rhi][sampler_create_params]") {
  REQUIRE(SamplerCreateParams{Filter::Linear, AddressMode::Repeat} ==
          SamplerCreateParams{Filter::Linear, AddressMode::Repeat});
  REQUIRE_FALSE(SamplerCreateParams{Filter::Linear, AddressMode::Repeat} ==
                SamplerCreateParams{Filter::Nearest, AddressMode::Repeat});
  REQUIRE_FALSE(SamplerCreateParams{Filter::Linear, AddressMode::Repeat} ==
                SamplerCreateParams{Filter::Linear, AddressMode::ClampToEdge});
  REQUIRE_FALSE(SamplerCreateParams{.filter = Filter::Linear, .mipFilter = MipFilter::Linear} ==
                SamplerCreateParams{.filter = Filter::Linear, .mipFilter = MipFilter::Nearest});
  REQUIRE_FALSE(SamplerCreateParams{.filter = Filter::Linear, .minLod = 1.0F, .maxLod = 4.0F} ==
                SamplerCreateParams{.filter = Filter::Linear, .minLod = 0.0F, .maxLod = 4.0F});
  REQUIRE_FALSE(SamplerCreateParams{.filter = Filter::Linear, .minLod = 1.0F, .maxLod = 4.0F} ==
                SamplerCreateParams{.filter = Filter::Linear, .minLod = 1.0F, .maxLod = 3.0F});
}

// Plan 0026 Milestone 1 (ADR-0071 P4): PipelineCreateParams has no
// operator== (its ShaderStageBytecode members hold non-owning SPIR-V
// pointers, not comparable by value) -- this is a direct default-value
// check, not an equality-based one like the SamplerCreateParams tests
// above. depthWriteEnabled's own default (true) must reproduce every
// existing Pipeline's current always-write-when-tested behavior
// unconditionally, matching hasCameraUniformBinding/hasDepthAttachment's
// own established true-by-default convention.
TEST_CASE("PipelineCreateParams::depthWriteEnabled defaults to true, reproducing existing Pipeline behavior",
          "[rhi][pipeline_create_params]") {
  const PipelineCreateParams params{};
  REQUIRE(params.depthWriteEnabled);
  REQUIRE(params.hasDepthAttachment);
}

// Plan 0027 Milestone 1 (ADR-0072 D-2): hasColorAttachment's own default
// (true) must reproduce every existing Pipeline's current
// one-color-attachment behavior unconditionally -- zero source change at
// any existing call site, matching depthWriteEnabled's own established
// true-by-default convention above.
TEST_CASE("PipelineCreateParams::hasColorAttachment defaults to true, reproducing existing Pipeline behavior",
          "[rhi][pipeline_create_params]") {
  const PipelineCreateParams params{};
  REQUIRE(params.hasColorAttachment);
}

// Plan 0027 Milestone 1 (ADR-0072 D-1): mirrors SampledTextureCreateParams's
// own equality-test shape -- ShadowMapCreateParams is structurally
// identical to TextureCreateParams (Extent2D + DepthFormat), and
// DepthFormat has exactly one real value, so only extent varies here.
TEST_CASE("ShadowMapCreateParams equality and inequality", "[rhi][shadow_map_create_params]") {
  REQUIRE(ShadowMapCreateParams{Extent2D{1024, 1024}, DepthFormat::D32Sfloat} ==
          ShadowMapCreateParams{Extent2D{1024, 1024}, DepthFormat::D32Sfloat});
  REQUIRE_FALSE(ShadowMapCreateParams{Extent2D{1024, 1024}, DepthFormat::D32Sfloat} ==
                ShadowMapCreateParams{Extent2D{512, 512}, DepthFormat::D32Sfloat});
}

TEST_CASE("VertexInputLayout defaults instance stream empty and compares instance fields",
          "[rhi][vertex_input_layout]") {
  using atlantis::rhi::VertexAttribute;
  using atlantis::rhi::VertexAttributeFormat;
  using atlantis::rhi::VertexInputLayout;

  const VertexInputLayout base{12, {{0, 0, VertexAttributeFormat::Float3}}};
  REQUIRE(base.instanceStrideBytes == 0);
  REQUIRE(base.instanceAttributes.empty());
  REQUIRE(base == VertexInputLayout{12, {{0, 0, VertexAttributeFormat::Float3}}});

  const VertexInputLayout instanced{
      12,
      {{0, 0, VertexAttributeFormat::Float3}},
      64,
      {
          {4, 0, VertexAttributeFormat::Float4},
          {5, 16, VertexAttributeFormat::Float4},
          {6, 32, VertexAttributeFormat::Float4},
          {7, 48, VertexAttributeFormat::Float4},
      },
  };
  REQUIRE(instanced == instanced);
  REQUIRE_FALSE(base == instanced);
  VertexInputLayout differentStride = instanced;
  differentStride.instanceStrideBytes = 32;
  REQUIRE_FALSE(instanced == differentStride);
  VertexInputLayout differentAttr = instanced;
  differentAttr.instanceAttributes[0].location = 8;
  REQUIRE_FALSE(instanced == differentAttr);
}

TEST_CASE("Spec 0251 RHI types: Storage purpose, Uint/Uint16x4 attributes, secondary vertex stream, and vertex SSBO default",
          "[rhi][skinning]") {
  using atlantis::rhi::BufferCreateParams;
  using atlantis::rhi::BufferPurpose;
  using atlantis::rhi::PipelineCreateParams;
  using atlantis::rhi::VertexAttributeFormat;
  using atlantis::rhi::VertexInputLayout;

  const BufferCreateParams storageBuf{.purpose = BufferPurpose::Storage, .sizeBytes = 48 * 64};
  REQUIRE(storageBuf == BufferCreateParams{.purpose = BufferPurpose::Storage, .sizeBytes = 48 * 64});
  REQUIRE_FALSE(storageBuf == BufferCreateParams{.purpose = BufferPurpose::Uniform, .sizeBytes = 48 * 64});

  const PipelineCreateParams pipeDefaults{};
  REQUIRE_FALSE(pipeDefaults.hasVertexStorageBuffer);
  REQUIRE(atlantis::rhi::kVertexStorageBufferBinding == 9U);

  const VertexInputLayout skinned{
      60,
      {{0, 0, VertexAttributeFormat::Float3}},
      80,
      {
          {4, 0, VertexAttributeFormat::Float4},
          {5, 16, VertexAttributeFormat::Float4},
          {6, 32, VertexAttributeFormat::Float4},
          {7, 48, VertexAttributeFormat::Float4},
          {8, 64, VertexAttributeFormat::Uint},
      },
      24,
      {
          {9, 0, VertexAttributeFormat::Uint16x4},
          {10, 8, VertexAttributeFormat::Float4},
      },
  };
  REQUIRE(skinned == skinned);
  VertexInputLayout differentSecStride = skinned;
  differentSecStride.secondaryVertexStrideBytes = 16;
  REQUIRE_FALSE(skinned == differentSecStride);
  VertexInputLayout differentSecAttr = skinned;
  differentSecAttr.secondaryVertexAttributes[0].location = 11;
  REQUIRE_FALSE(skinned == differentSecAttr);
}

TEST_CASE("Spec 0256 RHI types: compute states, device-local RW storage, and fragment SSBO defaults",
          "[rhi][compute]") {
  using atlantis::rhi::BufferMemoryUsage;
  using atlantis::rhi::ComputeBindingDesc;
  using atlantis::rhi::ComputeCapabilities;
  using atlantis::rhi::ComputeDescriptorType;
  using atlantis::rhi::ComputePipelineCreateParams;

  const ResourceState computeStates[] = {ResourceState::ShaderRead, ResourceState::ComputeShaderRead,
                                         ResourceState::ComputeShaderWrite, ResourceState::ComputeShaderSampledRead,
                                         ResourceState::FragmentStorageRead};
  for (std::size_t i = 0; i < std::size(computeStates); ++i) {
    for (std::size_t j = 0; j < std::size(computeStates); ++j) {
      REQUIRE((computeStates[i] == computeStates[j]) == (i == j));
    }
  }

  const BufferCreateParams hostRw{.purpose = BufferPurpose::StorageReadWrite, .sizeBytes = 256};
  const BufferCreateParams devRw{
      .purpose = BufferPurpose::StorageReadWrite, .sizeBytes = 256, .memoryUsage = BufferMemoryUsage::DeviceLocal};
  REQUIRE(hostRw.memoryUsage == BufferMemoryUsage::HostVisible);
  REQUIRE(devRw.memoryUsage == BufferMemoryUsage::DeviceLocal);
  REQUIRE_FALSE(hostRw == devRw);

  const PipelineCreateParams pipeDefaults{};
  REQUIRE(pipeDefaults.fragmentStorageBufferCount == 0U);
  REQUIRE(pipeDefaults.depthCompareOp == atlantis::rhi::DepthCompareOp::Less);
  REQUIRE(atlantis::rhi::kFragmentStorageBufferBaseBinding == 10U);
  REQUIRE(atlantis::rhi::kMaxFragmentStorageBuffers == 4U);
  REQUIRE(atlantis::rhi::kMaxComputeBindings == 20U);

  const atlantis::rhi::HdrColorTargetCreateParams hdrRgba{.extent = {64, 64}};
  const atlantis::rhi::HdrColorTargetCreateParams hdrRg{.extent = {64, 64}, .format = atlantis::rhi::HdrFormat::Rg16Float};
  REQUIRE(hdrRgba.format == atlantis::rhi::HdrFormat::Rgba16Float);
  REQUIRE(hdrRg.format == atlantis::rhi::HdrFormat::Rg16Float);
  REQUIRE_FALSE(hdrRgba == hdrRg);

  const ComputeCapabilities caps{};
  REQUIRE_FALSE(caps.supported);
  REQUIRE(caps == ComputeCapabilities{});

  const ComputeBindingDesc b0{.binding = 0, .type = ComputeDescriptorType::UniformBuffer};
  const ComputeBindingDesc b1{.binding = 1, .type = ComputeDescriptorType::StorageBuffer};
  REQUIRE(b0 == ComputeBindingDesc{0, ComputeDescriptorType::UniformBuffer});
  REQUIRE_FALSE(b0 == b1);

  const ComputePipelineCreateParams cp{};
  REQUIRE(cp.bindings.empty());
  REQUIRE(cp.pushConstantSizeBytes == 0U);
}
