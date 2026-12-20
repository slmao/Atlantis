// Spec 0249 / ADR 0290: real-GPU verification of vertex-shader skeletal skinning & instanced crowd animation
// (invalid binding-2/SSBO layout rejection, GPU-vs-CPU evaluateLinearBlendSkinning pixel parity across Forward PBR +
// normal map + single-map shadow, Deferred OpaqueRecords, and 4-cascade CSM Opaque + Mask for single hero & 64-entity
// crowd with cross-fade & non-uniform scales, profiling counters, and 0 B lazy allocation under Fatal VVL).

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/animation_eval.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>
#include <atlantis/shader_system/shader_manifest.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::asset_system::AnimationChannel;
using atlantis::asset_system::AnimationClip;
using atlantis::asset_system::AnimationInterpolation;
using atlantis::asset_system::AnimationProperty;
using atlantis::asset_system::AnimationTargetKind;
using atlantis::asset_system::blendSkinPoses;
using atlantis::asset_system::computeSkinMatrices;
using atlantis::asset_system::evaluateLinearBlendSkinning;
using atlantis::asset_system::initializeBindPose;
using atlantis::asset_system::JointPoseTrs;
using atlantis::asset_system::kMeshArtifactColorOffsetBytes;
using atlantis::asset_system::kMeshArtifactNormalOffsetBytes;
using atlantis::asset_system::kMeshArtifactPositionOffsetBytes;
using atlantis::asset_system::kMeshArtifactTangentOffsetBytes;
using atlantis::asset_system::kMeshArtifactUv0OffsetBytes;
using atlantis::asset_system::kMeshArtifactVertexStrideBytes;
using atlantis::asset_system::sampleSkinClip;
using atlantis::asset_system::SkinAssetData;
using atlantis::asset_system::SkinJoint;
using atlantis::asset_system::SkinVertexInfluence;
using atlantis::renderer::DirectionalShadowCascadeInput;
using atlantis::renderer::DrawItem;
using atlantis::renderer::FrameRenderParams;
using atlantis::renderer::LiveViewRecordBindings;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialAlphaMode;
using atlantis::renderer::MaterialEnvironmentBinding;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::PreparedLiveView;
using atlantis::renderer::Renderer;
using atlantis::renderer::RenderPipelineShaderSet;
using atlantis::renderer::SceneRenderPipeline;
using atlantis::renderer::SceneRenderView;
using atlantis::renderer::ShaderPairBlob;
using atlantis::rhi::AddressMode;
using atlantis::rhi::Buffer;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Device;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Filter;
using atlantis::rhi::Format;
using atlantis::rhi::HdrFormat;
using atlantis::rhi::IndexType;
using atlantis::rhi::PipelineCreateError;
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTexture;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::VertexAttribute;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 13632;

struct MeshVertex60 {
  float pos[3];
  float color[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(MeshVertex60) == kMeshArtifactVertexStrideBytes);
static_assert(offsetof(MeshVertex60, pos) == kMeshArtifactPositionOffsetBytes);
static_assert(offsetof(MeshVertex60, color) == kMeshArtifactColorOffsetBytes);
static_assert(offsetof(MeshVertex60, uv) == kMeshArtifactUv0OffsetBytes);
static_assert(offsetof(MeshVertex60, normal) == kMeshArtifactNormalOffsetBytes);
static_assert(offsetof(MeshVertex60, tangent) == kMeshArtifactTangentOffsetBytes);

struct GpuSkinVertex24 {
  std::uint16_t joints[4]{0, 0, 0, 0};
  float weights[4]{1.0f, 0.0f, 0.0f, 0.0f};
};
static_assert(sizeof(GpuSkinVertex24) == 24);

struct SkinMatrix3x4 {
  float row0[4]{1.0f, 0.0f, 0.0f, 0.0f};
  float row1[4]{0.0f, 1.0f, 0.0f, 0.0f};
  float row2[4]{0.0f, 0.0f, 1.0f, 0.0f};
};
static_assert(sizeof(SkinMatrix3x4) == 48);

[[nodiscard]] SkinMatrix3x4 packSkinMatrix3x4(const std::array<float, 16>& m) noexcept {
  return SkinMatrix3x4{
      .row0 = {m[0], m[4], m[8], m[12]},
      .row1 = {m[1], m[5], m[9], m[13]},
      .row2 = {m[2], m[6], m[10], m[14]},
  };
}

[[nodiscard]] VertexInputLayout pbrNormalMapLayout60() {
  return {sizeof(MeshVertex60),
          {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3},
           {1, kMeshArtifactUv0OffsetBytes, VertexAttributeFormat::Float2},
           {2, kMeshArtifactNormalOffsetBytes, VertexAttributeFormat::Float3},
           {3, kMeshArtifactTangentOffsetBytes, VertexAttributeFormat::Float4}}};
}

[[nodiscard]] VertexInputLayout shadowPosLayout60() {
  return {sizeof(MeshVertex60), {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3}}};
}

[[nodiscard]] VertexInputLayout unlitUvLayout60() {
  return {sizeof(MeshVertex60),
          {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3},
           {1, kMeshArtifactUv0OffsetBytes, VertexAttributeFormat::Float2}}};
}

[[nodiscard]] VertexInputLayout fullscreenLayout() {
  return {sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
}

[[nodiscard]] std::vector<std::uint32_t> readSpirv(const std::filesystem::path& path) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  REQUIRE(in.is_open());
  const auto bytes = in.tellg();
  REQUIRE(bytes > 0);
  REQUIRE(bytes % 4 == 0);
  in.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4);
  REQUIRE(in.read(reinterpret_cast<char*>(words.data()), bytes).good());
  return words;
}

[[nodiscard]] std::array<float, 16> makeTrs(float tx, float ty, float tz, float rx, float ry, float sx, float sy,
                                            float sz) {
  const float cx = std::cos(rx), sxr = std::sin(rx);
  const float cy = std::cos(ry), syr = std::sin(ry);
  return {
      cy * sx,
      0.0f,
      -syr * sx,
      0.0f,
      syr * sxr * sy,
      cx * sy,
      cy * sxr * sy,
      0.0f,
      syr * cx * sz,
      -sxr * sz,
      cy * cx * sz,
      0.0f,
      tx,
      ty,
      tz,
      1.0f,
  };
}

[[nodiscard]] std::array<float, 16> makeOrtho(float halfW, float halfH, float nearZ, float farZ) {
  return {
      1.0f / halfW, 0.0f, 0.0f, 0.0f,
      0.0f, -1.0f / halfH, 0.0f, 0.0f,
      0.0f, 0.0f, -1.0f / (farZ - nearZ), 0.0f,
      0.0f, 0.0f, nearZ / (nearZ - farZ), 1.0f,
  };
}

[[nodiscard]] std::array<float, 16> makePerspective(float fovRad, float aspect, float nearZ, float farZ) {
  const float f = 1.0f / std::tan(fovRad * 0.5f);
  return {
      f / aspect, 0.0f, 0.0f, 0.0f,
      0.0f, -f, 0.0f, 0.0f,
      0.0f, 0.0f, farZ / (nearZ - farZ), -1.0f,
      0.0f, 0.0f, (farZ * nearZ) / (nearZ - farZ), 0.0f,
  };
}

[[nodiscard]] std::array<float, 16> makeTranslation(float tx, float ty, float tz) {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, tx, ty, tz, 1};
}

[[nodiscard]] std::array<float, 16> mulMat4(const std::array<float, 16>& a, const std::array<float, 16>& b) {
  std::array<float, 16> r{};
  for (std::size_t col = 0; col < 4; ++col) {
    for (std::size_t row = 0; row < 4; ++row) {
      for (std::size_t k = 0; k < 4; ++k) r[col * 4 + row] += a[k * 4 + row] * b[col * 4 + k];
    }
  }
  return r;
}

struct SkinnedRigFixture {
  std::vector<MeshVertex60> bindVertices;
  std::vector<std::uint16_t> indices;
  SkinAssetData skin;
  AnimationClip bendClip;
  AnimationClip twistClip;
};

[[nodiscard]] SkinnedRigFixture buildTwoJointRigFixture() {
  SkinnedRigFixture f;
  // 2-segment articulated limb (front face + angled side face) with smooth 2-bone weights across the elbow seam.
  f.bindVertices = {
      // Lower segment front (y in [-0.6, 0.0]) -> 100% joint 0
      {{-0.35f, -0.6f, 0.25f}, {1, 1, 1}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.35f, -0.6f, 0.25f}, {1, 1, 1}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      // Elbow ring (y == 0.0) -> 60% joint 0 + 40% joint 1
      {{0.35f, 0.0f, 0.25f}, {1, 1, 1}, {1.0f, 0.5f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-0.35f, 0.0f, 0.25f}, {1, 1, 1}, {0.0f, 0.5f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      // Upper segment front (y == 0.7) -> 100% joint 1
      {{0.30f, 0.7f, 0.25f}, {1, 1, 1}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-0.30f, 0.7f, 0.25f}, {1, 1, 1}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      // Upper top cap (angled normal +Y, z in [-0.25, 0.25]) -> 100% joint 1
      {{-0.30f, 0.7f, 0.25f}, {1, 1, 1}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.30f, 0.7f, 0.25f}, {1, 1, 1}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.30f, 0.7f, -0.25f}, {1, 1, 1}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-0.30f, 0.7f, -0.25f}, {1, 1, 1}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  };
  f.indices = {0, 1, 2, 0, 2, 3, 3, 2, 4, 3, 4, 5, 6, 7, 8, 6, 8, 9};

  f.skin.joints.push_back(SkinJoint{.name = "Root", .parentIndex = -1});
  f.skin.joints.push_back(SkinJoint{.name = "Upper", .parentIndex = 0});
  f.skin.vertices = {
      SkinVertexInfluence{{0, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{0, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{0, 1, 0, 0}, {0.6f, 0.4f, 0.0f, 0.0f}},
      SkinVertexInfluence{{0, 1, 0, 0}, {0.6f, 0.4f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
  };

  // Clip 0 ("Bend"): rotates Upper joint around Z from 0 -> +0.85 rad and shifts X.
  const float halfBend = 0.85f * 0.5f;
  f.bendClip = AnimationClip{
      .name = "Bend",
      .durationSeconds = 1.0f,
      .channels =
          {
              AnimationChannel{
                  .targetKind = AnimationTargetKind::SkinJoint,
                  .targetJointIndex = 1,
                  .property = AnimationProperty::Rotation,
                  .interpolation = AnimationInterpolation::Linear,
                  .times = {0.0f, 1.0f},
                  .values = {0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, std::sin(halfBend), std::cos(halfBend)},
              },
              AnimationChannel{
                  .targetKind = AnimationTargetKind::SkinJoint,
                  .targetJointIndex = 1,
                  .property = AnimationProperty::Translation,
                  .interpolation = AnimationInterpolation::Linear,
                  .times = {0.0f, 1.0f},
                  .values = {0.0f, 0.0f, 0.0f, 0.25f, 0.12f, 0.0f},
              },
          },
  };

  // Clip 1 ("Twist"): rotates Upper joint around Y from 0 -> -0.9 rad and tilts around X.
  const float halfTwist = -0.9f * 0.5f;
  f.twistClip = AnimationClip{
      .name = "Twist",
      .durationSeconds = 1.0f,
      .channels =
          {
              AnimationChannel{
                  .targetKind = AnimationTargetKind::SkinJoint,
                  .targetJointIndex = 1,
                  .property = AnimationProperty::Rotation,
                  .interpolation = AnimationInterpolation::Linear,
                  .times = {0.0f, 1.0f},
                  .values = {0.0f, 0.0f, 0.0f, 1.0f, 0.0f, std::sin(halfTwist), 0.0f, std::cos(halfTwist)},
              },
          },
  };
  return f;
}

[[nodiscard]] Mesh createMeshFromVertices60(Device& device, std::span<const std::byte> vertexBytes,
                                            std::span<const std::uint16_t> indices) {
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = vertexBytes.size()});
  REQUIRE(vb.isOk());
  std::memcpy(vb.value()->mappedData(), vertexBytes.data(), vertexBytes.size());
  auto ib = device.createBuffer(
      {.purpose = BufferPurpose::Index, .sizeBytes = indices.size() * sizeof(std::uint16_t), .indexType = IndexType::Uint16});
  REQUIRE(ib.isOk());
  std::memcpy(ib.value()->mappedData(), indices.data(), indices.size() * sizeof(std::uint16_t));
  return Mesh(std::move(vb.value()), std::move(ib.value()), static_cast<std::uint32_t>(indices.size()),
              {0.0f, 0.0f, 0.0f}, atlantis::renderer::MeshLocalBounds{{-2.0f, -2.0f, -2.0f}, {2.0f, 2.0f, 2.0f}});
}

[[nodiscard]] Mesh createFloorQuadMesh(Device& device) {
  const std::array<MeshVertex60, 4> verts{{
      {{-6.0f, -1.2f, 6.0f}, {1, 1, 1}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{6.0f, -1.2f, 6.0f}, {1, 1, 1}, {4.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{6.0f, -1.2f, -6.0f}, {1, 1, 1}, {4.0f, 4.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-6.0f, -1.2f, -6.0f}, {1, 1, 1}, {0.0f, 4.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  return createMeshFromVertices60(device, std::as_bytes(std::span(verts)), indices);
}

[[nodiscard]] std::unique_ptr<Buffer> createSkinBuffer(Device& device, const SkinAssetData& skin) {
  auto buf = device.createBuffer(
      {.purpose = BufferPurpose::Vertex, .sizeBytes = skin.vertices.size() * sizeof(GpuSkinVertex24)});
  REQUIRE(buf.isOk());
  auto* dst = static_cast<GpuSkinVertex24*>(buf.value()->mappedData());
  for (std::size_t i = 0; i < skin.vertices.size(); ++i) {
    for (int k = 0; k < 4; ++k) {
      dst[i].joints[k] = skin.vertices[i].joints[k];
      dst[i].weights[k] = skin.vertices[i].weights[k];
    }
  }
  return std::move(buf.value());
}

[[nodiscard]] std::vector<std::array<float, 16>> evalPoseMatrices(const SkinnedRigFixture& rig, float tBend,
                                                                  float tTwist, float blendAlpha) {
  std::vector<JointPoseTrs> poseA;
  std::vector<JointPoseTrs> poseB;
  std::vector<JointPoseTrs> blended;
  std::vector<std::array<float, 16>> globals;
  std::vector<std::array<float, 16>> mats;
  initializeBindPose(rig.skin, poseA);
  sampleSkinClip(rig.bendClip, tBend, true, poseA);
  if (blendAlpha > 0.0f) {
    initializeBindPose(rig.skin, poseB);
    sampleSkinClip(rig.twistClip, tTwist, true, poseB);
    blendSkinPoses(poseA, poseB, blendAlpha, blended);
    computeSkinMatrices(rig.skin, blended, globals, mats);
  } else {
    computeSkinMatrices(rig.skin, poseA, globals, mats);
  }
  return mats;
}

[[nodiscard]] std::unique_ptr<SampledTexture> uploadTexture4x4(Device& device, SampledTextureFormat fmt,
                                                               const std::array<std::uint8_t, 4 * 4 * 4>& rgba) {
  auto tex = device.createSampledTexture({.extent = {4, 4}, .format = fmt, .mipLevelCount = 1});
  REQUIRE(tex.isOk());
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = rgba.size()});
  REQUIRE(staging.isOk());
  std::memcpy(staging.value()->mappedData(), rgba.data(), rgba.size());

  auto target = device.createOffscreenTarget({.extent = {4, 4}, .format = Format::Rgba8Unorm});
  REQUIRE(target.isOk());
  auto acquired = target.value()->acquireTarget();
  REQUIRE(acquired.isOk());
  auto cmd = device.createCommandList();
  REQUIRE(cmd.isOk());

  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("tex");
  const auto pass = builder.declarePass("upload");
  builder.writes(pass, res, ResourceState::TransferDestination);
  builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) { c.copyBufferToTexture(*staging.value(), *tex.value()); });
  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());
  const std::vector<atlantis::render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0),
       .sampledTexture = tex.value().get(),
       .incomingState = ResourceState::Undefined,
       .finalState = ResourceState::ShaderRead}};
  atlantis::render_graph::execute(compiled.value(), bindings, *cmd.value());
  auto sub = device.submit(std::move(cmd.value()), *acquired.value());
  REQUIRE(sub.isOk());
  REQUIRE(device.waitIdle().isOk());
  return std::move(tex.value());
}

void writeCameraAndLightUniform(Buffer& cameraBuf, Buffer& shadowLightBuf, const std::array<float, 16>& view,
                                const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                                const std::array<float, 16>& lightProj,
                                std::optional<std::array<std::array<float, 16>, 4>> cascadeVps = std::nullopt) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  std::memcpy(dst + 0, view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  const std::uint32_t dirCount = 1;
  std::memcpy(dst + 128, &dirCount, 4);
  const std::array<float, 8> dirLight{0.35f, -0.80f, -0.48f, 0.0f, 1.0f, 0.96f, 0.90f, 3.0f};
  std::memcpy(dst + 144, dirLight.data(), sizeof(dirLight));
  if (cascadeVps.has_value()) {
    const std::uint32_t cascadeCount = 4;
    std::memcpy(dst + 2196, &cascadeCount, 4);
  }
  const std::array<float, 3> camPos{0.0f, 1.5f, 8.0f};
  std::memcpy(dst + 2224, camPos.data(), sizeof(camPos));
  std::memcpy(dst + 2384, lightView.data(), 64);
  std::memcpy(dst + 2448, lightProj.data(), 64);
  if (cascadeVps.has_value()) {
    // DirectionalShadowCascadeData at offset 13312: 4x float4x4 (256 B) + splitDepths(float4) + texelWorldSize(float4).
    for (std::size_t c = 0; c < 4; ++c) {
      std::memcpy(dst + 13312 + c * 64, (*cascadeVps)[c].data(), 64);
    }
    const std::array<float, 4> splits{6.0f, 12.0f, 22.0f, 40.0f};
    const std::array<float, 4> texels{0.02f, 0.04f, 0.08f, 0.16f};
    std::memcpy(dst + 13312 + 256, splits.data(), 16);
    std::memcpy(dst + 13312 + 272, texels.data(), 16);
  }

  auto* lightDst = static_cast<std::uint8_t*>(shadowLightBuf.mappedData());
  std::memcpy(lightDst + 0, lightView.data(), 64);
  std::memcpy(lightDst + 64, lightProj.data(), 64);
}

[[nodiscard]] std::vector<std::uint8_t> readbackTarget(Device& device, atlantis::rhi::RenderTarget& target,
                                                       Extent2D extent) {
  const std::size_t bytes = static_cast<std::size_t>(extent.width) * extent.height * 4U;
  auto readback = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  REQUIRE(readback.isOk());
  auto cmd = device.createCommandList();
  REQUIRE(cmd.isOk());
  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("color");
  const auto pass = builder.declarePass("copy");
  builder.writes(pass, res, ResourceState::TransferSource);
  builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) { c.copyRenderTargetToBuffer(target, *readback.value()); });
  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());
  const std::vector<atlantis::render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0),
       .target = &target,
       .incomingState = ResourceState::TransferSource}};
  atlantis::render_graph::execute(compiled.value(), bindings, *cmd.value());
  auto sub = device.submit(std::move(cmd.value()), target);
  REQUIRE(sub.isOk());
  REQUIRE(device.waitIdle().isOk());
  std::vector<std::uint8_t> pixels(bytes);
  std::memcpy(pixels.data(), readback.value()->mappedData(), bytes);
  return pixels;
}

[[nodiscard]] RenderPipelineShaderSet buildPipelineShaders(const ShaderManifest& manifest) {
  RenderPipelineShaderSet shaders{};
  for (const auto& entry : manifest.entries) {
    shaders.artifacts[entry.id] = {manifest.rootDirectory / entry.vertexSpirv,
                                   manifest.rootDirectory / entry.fragmentSpirv};
  }
  const auto loadPair = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpirv(*manifest.resolveVertexSpirv(id)), readSpirv(*manifest.resolveFragmentSpirv(id))};
  };
  shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", pbrNormalMapLayout60());
  shaders.unlitTextured = loadPair("textured_quad", unlitUvLayout60());
  shaders.shadowCast = loadPair("shadow_cast", shadowPosLayout60());
  shaders.outputTransformUnorm = loadPair("output_transform_unorm", fullscreenLayout());
  shaders.outputTransformSrgb = loadPair("output_transform_srgb", fullscreenLayout());
  shaders.cameraUniformBufferBytes = kCameraUniformBytes;
  return shaders;
}

}  // namespace

TEST_CASE("VulkanDevice::createPipeline() rejects invalid binding-2 skinning layouts and accepts valid vertex SSBO",
          "[vulkan_backend][gpu][skinning]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Skinning Layout Validation Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());

  const auto vert = readSpirv(*manifest.resolveVertexSpirv("skinned/lit_pbr_normal_map"));
  const auto frag = readSpirv(*manifest.resolveFragmentSpirv("pbr_direct_lit_normal_map"));
  const VertexInputLayout validLayout = SceneRenderPipeline::withSkinnedInstanceStream(pbrNormalMapLayout60());

  SECTION("rejects non-empty secondaryVertexAttributes with zero secondaryVertexStrideBytes") {
    VertexInputLayout bad = validLayout;
    bad.secondaryVertexStrideBytes = 0;
    auto res = device->createPipeline({
        .vertexShader = {vert.data(), vert.size()},
        .fragmentShader = {frag.data(), frag.size()},
        .vertexInputLayout = bad,
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 112,
        .sampledTextureBindingCount = 4,
        .hasVertexStorageBuffer = true,
    });
    REQUIRE(res.isErr());
    CHECK(res.error() == PipelineCreateError::PipelineCreationFailed);
  }

  SECTION("rejects duplicate attribute location across bindings 0 and 2") {
    VertexInputLayout bad = validLayout;
    bad.secondaryVertexAttributes[0].location = 0;  // collides with binding 0 position@0
    auto res = device->createPipeline({
        .vertexShader = {vert.data(), vert.size()},
        .fragmentShader = {frag.data(), frag.size()},
        .vertexInputLayout = bad,
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 112,
        .sampledTextureBindingCount = 4,
        .hasVertexStorageBuffer = true,
    });
    REQUIRE(res.isErr());
    CHECK(res.error() == PipelineCreateError::PipelineCreationFailed);
  }

  SECTION("rejects duplicate attribute location across bindings 1 and 2") {
    VertexInputLayout bad = validLayout;
    bad.secondaryVertexAttributes[0].location = 8;  // collides with binding 1 instanceJointBase@8
    auto res = device->createPipeline({
        .vertexShader = {vert.data(), vert.size()},
        .fragmentShader = {frag.data(), frag.size()},
        .vertexInputLayout = bad,
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 112,
        .sampledTextureBindingCount = 4,
        .hasVertexStorageBuffer = true,
    });
    REQUIRE(res.isErr());
    CHECK(res.error() == PipelineCreateError::PipelineCreationFailed);
  }

  SECTION("accepts valid 3-binding layout with read-only vertex-stage storage buffer at set 0 binding 9") {
    auto res = device->createPipeline({
        .vertexShader = {vert.data(), vert.size()},
        .fragmentShader = {frag.data(), frag.size()},
        .vertexInputLayout = validLayout,
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 112,
        .sampledTextureBindingCount = 4,
        .hasVertexStorageBuffer = true,
    });
    REQUIRE(res.isOk());
  }
}

TEST_CASE(
    "Forward PBR + normal map + shadow GPU vertex skinning matches CPU evaluateLinearBlendSkinning (hero, 64 crowd, lazy 0 B)",
    "[vulkan_backend][gpu][skinning][forward]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Forward Skinning Parity GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());

  auto pipelineRes = SceneRenderPipeline::create(*device, buildPipelineShaders(manifest), false);
  REQUIRE(pipelineRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipelineRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  constexpr Extent2D kExtent{256, 256};
  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, std::nullopt, false);
  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto matSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  REQUIRE(matSampler.isOk());

  std::array<std::uint8_t, 64> albedoBytes{};
  std::array<std::uint8_t, 64> normalBytes{};
  std::array<std::uint8_t, 64> emissiveBytes{};
  for (std::size_t i = 0; i < 16; ++i) {
    const bool checker = ((i / 4) + (i % 4)) % 2 == 0;
    albedoBytes[i * 4 + 0] = checker ? 215 : 85;
    albedoBytes[i * 4 + 1] = checker ? 130 : 190;
    albedoBytes[i * 4 + 2] = checker ? 70 : 210;
    albedoBytes[i * 4 + 3] = 255;
    normalBytes[i * 4 + 0] = 162;
    normalBytes[i * 4 + 1] = 148;
    normalBytes[i * 4 + 2] = 248;
    normalBytes[i * 4 + 3] = 255;
    emissiveBytes[i * 4 + 0] = 255;
    emissiveBytes[i * 4 + 1] = 255;
    emissiveBytes[i * 4 + 2] = 255;
    emissiveBytes[i * 4 + 3] = 255;
  }
  auto albedoTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, albedoBytes);
  auto normalTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Unorm, normalBytes);
  auto emissiveTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, emissiveBytes);

  auto basePipe = device->createPipeline({
      .vertexShader = {pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                       pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
      .fragmentShader = {pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                         pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
      .vertexInputLayout = pbrNormalMapLayout60(),
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 112,
      .sampledTextureBindingCount = 4,
  });
  REQUIRE(basePipe.isOk());
  Material pbrMat(std::move(basePipe.value()), MaterialPushConstantLayout::PbrDirectLit, albedoTex.get(),
                  matSampler.value().get(), {1, 1, 1, 1}, 0.2f, 0.45f, MaterialEnvironmentBinding::None,
                  normalTex.get(), 0, 0, {0, 0, 0}, 0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f,
                  emissiveTex.get());

  const SkinnedRigFixture rig = buildTwoJointRigFixture();
  const auto bindBytes = std::as_bytes(std::span(rig.bindVertices));
  Mesh bindMesh = createMeshFromVertices60(*device, bindBytes, rig.indices);
  Mesh floorMesh = createFloorQuadMesh(*device);
  std::unique_ptr<Buffer> skinBuf = createSkinBuffer(*device, rig.skin);

  auto camBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(camBuf.isOk());
  const auto viewMat = makeTranslation(0.0f, -1.5f, -8.0f);
  const auto projMat = makePerspective(0.95f, 1.0f, 0.2f, 40.0f);
  const auto worldCam = makeTranslation(0.0f, 1.5f, 8.0f);
  const auto lightView = makeTranslation(0.0f, 0.0f, -10.0f);
  const auto lightProj = makeOrtho(8.0f, 8.0f, 1.0f, 25.0f);
  writeCameraAndLightUniform(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), viewMat, projMat, lightView, lightProj);

  // 1) Lazy 0 B allocation on static scene (no skinned items):
  {
    std::vector<DrawItem> staticItems{{.mesh = &floorMesh, .material = &pbrMat, .objectToWorld = makeTrs(0, 0, 0, 0, 0, 1, 1, 1)}};
    const PreparedLiveView prepared = pipeline.prepareLiveView(
        view,
        atlantis::renderer::LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = atlantis::renderer::RenderPath::Forward,
            .camera = {.view = viewMat, .projection = projMat, .worldMatrix = worldCam, .worldPosition = {0.0f, 1.5f, 8.0f}},
            .hasDirectionalLight = true,
            .drawItems = staticItems,
            .sceneGeneration = 1,
            .enableDeferredPath = false,
        });
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    (void)pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = staticItems,
            .shadowCasterDrawItems = staticItems,
            .finalColorState = ResourceState::TransferSource,
            .skinJointPaletteBuffer = nullptr,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    CHECK(view.skinnedInstanceBuffer == nullptr);
    CHECK(view.skinnedMaterialPipelines.empty());
  }

  // 2) Single Hero (instanceCount == 1, active cross-fade Bend->Twist, non-uniform reflected scale):
  {
    const auto heroMats = evalPoseMatrices(rig, 0.65f, 0.45f, 0.35f);
    auto paletteBuf = device->createBuffer(
        {.purpose = BufferPurpose::Storage, .sizeBytes = heroMats.size() * sizeof(SkinMatrix3x4)});
    REQUIRE(paletteBuf.isOk());
    auto* pal = static_cast<SkinMatrix3x4*>(paletteBuf.value()->mappedData());
    for (std::size_t j = 0; j < heroMats.size(); ++j) pal[j] = packSkinMatrix3x4(heroMats[j]);

    std::vector<std::byte> cpuBytes(bindBytes.size());
    REQUIRE(evaluateLinearBlendSkinning(bindBytes, rig.skin, heroMats, cpuBytes));
    Mesh cpuHeroMesh = createMeshFromVertices60(*device, cpuBytes, rig.indices);

    const auto heroWorld = makeTrs(0.0f, 0.6f, -0.5f, 0.15f, 0.4f, -1.6f, 2.1f, 1.4f);
    std::vector<DrawItem> gpuItems{
        {.mesh = &bindMesh,
         .material = &pbrMat,
         .objectToWorld = heroWorld,
         .skinBuffer = skinBuf.get(),
         .skinJointPaletteOffset = 0U},
        {.mesh = &floorMesh, .material = &pbrMat, .objectToWorld = makeTrs(0, 0, 0, 0, 0, 1, 1, 1)},
    };
    std::vector<DrawItem> cpuItems{
        {.mesh = &cpuHeroMesh, .material = &pbrMat, .objectToWorld = heroWorld},
        {.mesh = &floorMesh, .material = &pbrMat, .objectToWorld = makeTrs(0, 0, 0, 0, 0, 1, 1, 1)},
    };

    const PreparedLiveView prepared = pipeline.prepareLiveView(
        view,
        atlantis::renderer::LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = atlantis::renderer::RenderPath::Forward,
            .camera = {.view = viewMat, .projection = projMat, .worldMatrix = worldCam, .worldPosition = {0.0f, 1.5f, 8.0f}},
            .hasDirectionalLight = true,
            .drawItems = gpuItems,
            .sceneGeneration = 2,
            .enableDeferredPath = false,
        });

    std::vector<std::uint8_t> gpuPixels;
    {
      auto target = offscreen.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      const auto end = pipeline.recordLiveView(
          view, prepared, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
              .drawItems = gpuItems,
              .shadowCasterDrawItems = gpuItems,
              .finalColorState = ResourceState::TransferSource,
              .skinJointPaletteBuffer = paletteBuf.value().get(),
          });
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      CHECK(view.skinnedInstanceBuffer != nullptr);
      CHECK(end.stats.mainPassDrawCalls == 2U);
      CHECK(end.stats.shadowPassDrawCalls == 2U);
      gpuPixels = readbackTarget(*device, *target.value(), kExtent);
    }

    std::vector<std::uint8_t> cpuPixels;
    {
      auto target = offscreen.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      const auto end = pipeline.recordLiveView(
          view, prepared, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
              .drawItems = cpuItems,
              .shadowCasterDrawItems = cpuItems,
              .finalColorState = ResourceState::TransferSource,
              .skinJointPaletteBuffer = nullptr,
          });
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      CHECK(end.stats.mainPassDrawCalls == 2U);
      cpuPixels = readbackTarget(*device, *target.value(), kExtent);
    }

    REQUIRE(gpuPixels.size() == cpuPixels.size());
    int maxChannelDiff = 0;
    std::size_t nonBgPixels = 0;
    for (std::size_t i = 0; i < cpuPixels.size(); i += 4) {
      if (cpuPixels[i] > 40 || cpuPixels[i + 1] > 40 || cpuPixels[i + 2] > 40) ++nonBgPixels;
      for (std::size_t c = 0; c < 4; ++c) {
        maxChannelDiff = std::max(maxChannelDiff,
                                  std::abs(static_cast<int>(cpuPixels[i + c]) - static_cast<int>(gpuPixels[i + c])));
      }
    }
    CHECK(nonBgPixels > 1500U);
    CHECK(maxChannelDiff <= 1);
  }

  // 3) 64-instance Skinned Crowd (mixed poses + cross-fades + non-uniform scales) coalesced into 1 skinned draw!
  {
    constexpr std::uint32_t kCrowd = 64U;
    const std::uint32_t jCount = static_cast<std::uint32_t>(rig.skin.joints.size());
    auto paletteBuf = device->createBuffer(
        {.purpose = BufferPurpose::Storage, .sizeBytes = static_cast<std::size_t>(kCrowd) * jCount * sizeof(SkinMatrix3x4)});
    REQUIRE(paletteBuf.isOk());
    auto* pal = static_cast<SkinMatrix3x4*>(paletteBuf.value()->mappedData());

    std::vector<Mesh> cpuMeshes;
    cpuMeshes.reserve(kCrowd);
    std::vector<DrawItem> gpuItems;
    std::vector<DrawItem> cpuItems;
    gpuItems.reserve(kCrowd + 1U);
    cpuItems.reserve(kCrowd + 1U);
    std::vector<std::byte> cpuBytes(bindBytes.size());

    for (std::uint32_t i = 0; i < kCrowd; ++i) {
      const std::uint32_t gx = i % 8U;
      const std::uint32_t gz = i / 8U;
      const float x = -3.5f + 1.0f * static_cast<float>(gx);
      const float z = -4.0f + 0.9f * static_cast<float>(gz);
      const float tBend = static_cast<float>(i % 16U) / 16.0f;
      const float tTwist = static_cast<float>((i * 5U) % 16U) / 16.0f;
      const float alpha = (i % 3U == 0U) ? 0.5f : 0.0f;
      const auto mats = evalPoseMatrices(rig, tBend, tTwist, alpha);
      for (std::uint32_t j = 0; j < jCount; ++j) pal[i * jCount + j] = packSkinMatrix3x4(mats[j]);

      REQUIRE(evaluateLinearBlendSkinning(bindBytes, rig.skin, mats, cpuBytes));
      cpuMeshes.push_back(createMeshFromVertices60(*device, cpuBytes, rig.indices));

      const float sx = (i % 7U == 0U) ? -0.65f : (0.55f + 0.03f * static_cast<float>(gx));
      const float sy = 0.65f + 0.04f * static_cast<float>(gz);
      const auto world = makeTrs(x, -0.5f, z, 0.05f * static_cast<float>(gz), 0.35f * static_cast<float>(gx), sx, sy, 0.7f);
      gpuItems.push_back({.mesh = &bindMesh,
                          .material = &pbrMat,
                          .objectToWorld = world,
                          .skinBuffer = skinBuf.get(),
                          .skinJointPaletteOffset = i * jCount});
    }
    for (std::uint32_t i = 0; i < kCrowd; ++i) {
      cpuItems.push_back({.mesh = &cpuMeshes[i], .material = &pbrMat, .objectToWorld = gpuItems[i].objectToWorld});
    }
    const DrawItem floorItem{.mesh = &floorMesh, .material = &pbrMat, .objectToWorld = makeTrs(0, 0, 0, 0, 0, 1, 1, 1)};
    gpuItems.push_back(floorItem);
    cpuItems.push_back(floorItem);

    const PreparedLiveView prepared = pipeline.prepareLiveView(
        view,
        atlantis::renderer::LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = atlantis::renderer::RenderPath::Forward,
            .camera = {.view = viewMat, .projection = projMat, .worldMatrix = worldCam, .worldPosition = {0.0f, 1.5f, 8.0f}},
            .hasDirectionalLight = true,
            .drawItems = gpuItems,
            .sceneGeneration = 3,
            .enableDeferredPath = false,
        });

    std::vector<std::uint8_t> gpuPixels;
    {
#if ATLANTIS_PROFILING
      struct RecordingGuard {
        RecordingGuard() { atlantis::profile::startRecording(); }
        ~RecordingGuard() { atlantis::profile::stopRecording(); }
      } recordingGuard;
      atlantis::profile::beginFrame();
      const std::uint64_t skinFrameId = atlantis::profile::currentFrameId();
#endif
      auto target = offscreen.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      const auto end = pipeline.recordLiveView(
          view, prepared, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
              .drawItems = gpuItems,
              .shadowCasterDrawItems = gpuItems,
              .finalColorState = ResourceState::TransferSource,
              .skinJointPaletteBuffer = paletteBuf.value().get(),
          });
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
#if ATLANTIS_PROFILING
      atlantis::profile::FrameRecord skinRec{};
      REQUIRE(atlantis::profile::readFrame(skinFrameId, skinRec));
      const auto drawCallsIdx = atlantis::profile::internName("draw_calls");
      const auto trianglesIdx = atlantis::profile::internName("triangles");
      const auto secVbIdx = atlantis::profile::internName("secondary_vertex_buffer_binds");
      // 2 shadow draws + 2 main draws + 1 output-transform fullscreen draw = 5 total draw calls.
      CHECK(skinRec.counter[drawCallsIdx] == 5.0);
      // 64 * 6 tris + 2 floor tris in shadow AND main + 1 fullscreen tri = 773 tris.
      CHECK(skinRec.counter[trianglesIdx] == 773.0);
      // 1 secondary VB bind in shadow pass + 1 in main pass = 2.
      CHECK(skinRec.counter[secVbIdx] == 2.0);
#endif
      CHECK(end.stats.primaryDrawn == kCrowd + 1U);
      CHECK(end.stats.mainPassDrawCalls == 2U);
      CHECK(end.stats.shadowCasterDrawn == kCrowd + 1U);
      CHECK(end.stats.shadowPassDrawCalls == 2U);
      gpuPixels = readbackTarget(*device, *target.value(), kExtent);
    }

    std::vector<std::uint8_t> cpuPixels;
    {
      auto target = offscreen.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      const auto end = pipeline.renderer().drawFrame(*cmd.value(), FrameRenderParams{
          .colorTarget = *target.value(),
          .depthTarget = *view.depthTexture,
          .cameraUniformBuffer = *camBuf.value(),
          .drawItems = cpuItems,
          .finalColorState = ResourceState::TransferSource,
          .hdrColorTarget = *view.hdrColorTarget,
          .fullscreenTriangleVertexBuffer = pipeline.fullscreenTriangleVertexBuffer(),
          .fullscreenTriangleIndexBuffer = pipeline.fullscreenTriangleIndexBuffer(),
          .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
          .outputTransformSampler = pipeline.outputTransformSampler(),
          .shadowMap = pipeline.shadowMap(),
          .shadowMapSampler = pipeline.shadowMapSampler(),
          .shadowCastPipeline = pipeline.shadowCastPipeline(),
          .shadowLightSpaceBuffer = pipeline.shadowLightSpaceBuffer(),
          .shadowCasterDrawItems = cpuItems,
          .cameraWorldPosition = prepared.unjitteredCamera.worldPosition,
          .instancing = nullptr,
          .skinning = nullptr,
      });
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      CHECK(end.stats.mainPassDrawCalls == kCrowd + 1U);
      CHECK(end.stats.shadowPassDrawCalls == kCrowd + 1U);
      cpuPixels = readbackTarget(*device, *target.value(), kExtent);
    }

    REQUIRE(gpuPixels.size() == cpuPixels.size());
    int maxChannelDiff = 0;
    std::size_t nonBgPixels = 0;
    for (std::size_t i = 0; i < cpuPixels.size(); i += 4) {
      if (cpuPixels[i] > 40 || cpuPixels[i + 1] > 40 || cpuPixels[i + 2] > 40) ++nonBgPixels;
      for (std::size_t c = 0; c < 4; ++c) {
        maxChannelDiff = std::max(maxChannelDiff,
                                  std::abs(static_cast<int>(cpuPixels[i + c]) - static_cast<int>(gpuPixels[i + c])));
      }
    }
    CHECK(nonBgPixels > 4000U);
    CHECK(maxChannelDiff <= 1);
  }

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}

TEST_CASE("Deferred OpaqueRecords + 4-cascade CSM Opaque & Mask GPU vertex skinning matches CPU reference",
          "[vulkan_backend][gpu][skinning][deferred][csm]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Deferred CSM Skinning Parity GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());

  auto pipelineRes = SceneRenderPipeline::create(*device, buildPipelineShaders(manifest), false);
  REQUIRE(pipelineRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipelineRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  constexpr Extent2D kExtent{256, 256};
  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, std::nullopt, false);
  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto matSampler = device->createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::Repeat});
  REQUIRE(matSampler.isOk());

  std::array<std::uint8_t, 64> opaqueAlbedoBytes{};
  std::array<std::uint8_t, 64> maskAlbedoBytes{};
  std::array<std::uint8_t, 64> normalBytes{};
  std::array<std::uint8_t, 64> emissiveBytes{};
  for (std::size_t i = 0; i < 16; ++i) {
    const bool checker = ((i / 4) + (i % 4)) % 2 == 0;
    opaqueAlbedoBytes[i * 4 + 0] = checker ? 210 : 95;
    opaqueAlbedoBytes[i * 4 + 1] = checker ? 140 : 185;
    opaqueAlbedoBytes[i * 4 + 2] = checker ? 80 : 210;
    opaqueAlbedoBytes[i * 4 + 3] = 255;

    maskAlbedoBytes[i * 4 + 0] = 75;
    maskAlbedoBytes[i * 4 + 1] = 205;
    maskAlbedoBytes[i * 4 + 2] = 95;
    maskAlbedoBytes[i * 4 + 3] = checker ? 255 : 0;  // exercises alpha-test discard in main & CSM mask pass

    normalBytes[i * 4 + 0] = 155;
    normalBytes[i * 4 + 1] = 152;
    normalBytes[i * 4 + 2] = 248;
    normalBytes[i * 4 + 3] = 255;

    emissiveBytes[i * 4 + 0] = 255;
    emissiveBytes[i * 4 + 1] = 255;
    emissiveBytes[i * 4 + 2] = 255;
    emissiveBytes[i * 4 + 3] = 255;
  }
  auto opaqueAlbedoTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, opaqueAlbedoBytes);
  auto maskAlbedoTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, maskAlbedoBytes);
  auto normalTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Unorm, normalBytes);
  auto emissiveTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, emissiveBytes);

  auto makePbrPipeline = [&]() {
    auto p = device->createPipeline({
        .vertexShader = {pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                         pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
        .fragmentShader = {pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                           pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
        .vertexInputLayout = pbrNormalMapLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 112,
        .sampledTextureBindingCount = 4,
    });
    REQUIRE(p.isOk());
    return std::move(p.value());
  };
  Material opaqueMat(makePbrPipeline(), MaterialPushConstantLayout::PbrDirectLit, opaqueAlbedoTex.get(),
                     matSampler.value().get(), {1, 1, 1, 1}, 0.25f, 0.45f, MaterialEnvironmentBinding::None,
                     normalTex.get(), 0, 0, {0, 0, 0}, 0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f,
                     emissiveTex.get());
  Material maskMat(makePbrPipeline(), MaterialPushConstantLayout::PbrDirectLit, maskAlbedoTex.get(),
                   matSampler.value().get(), {1, 1, 1, 1}, 0.1f, 0.6f, MaterialEnvironmentBinding::None,
                   normalTex.get(), 0, 0, {0, 0, 0}, 0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Mask, 0.5f,
                   emissiveTex.get());

  const SkinnedRigFixture rig = buildTwoJointRigFixture();
  const auto bindBytes = std::as_bytes(std::span(rig.bindVertices));
  Mesh bindMesh = createMeshFromVertices60(*device, bindBytes, rig.indices);
  Mesh floorMesh = createFloorQuadMesh(*device);
  std::unique_ptr<Buffer> skinBuf = createSkinBuffer(*device, rig.skin);

  constexpr std::uint32_t kSkinnedCount = 8U;  // 4 Opaque + 4 Mask
  const std::uint32_t jCount = static_cast<std::uint32_t>(rig.skin.joints.size());
  auto paletteBuf = device->createBuffer(
      {.purpose = BufferPurpose::Storage, .sizeBytes = static_cast<std::size_t>(kSkinnedCount) * jCount * sizeof(SkinMatrix3x4)});
  REQUIRE(paletteBuf.isOk());
  auto* pal = static_cast<SkinMatrix3x4*>(paletteBuf.value()->mappedData());

  std::vector<Mesh> cpuMeshes;
  cpuMeshes.reserve(kSkinnedCount);
  std::vector<DrawItem> gpuItems;
  std::vector<DrawItem> cpuItems;
  std::vector<std::byte> cpuBytes(bindBytes.size());

  for (std::uint32_t i = 0; i < kSkinnedCount; ++i) {
    const bool isMask = (i >= 4U);
    const std::uint32_t col = i % 4U;
    const float x = -2.7f + 1.8f * static_cast<float>(col);
    const float z = isMask ? -2.2f : -0.4f;
    const auto mats = evalPoseMatrices(rig, 0.15f * static_cast<float>(i + 1U), 0.2f * static_cast<float>(col),
                                       isMask ? 0.4f : 0.0f);
    for (std::uint32_t j = 0; j < jCount; ++j) pal[i * jCount + j] = packSkinMatrix3x4(mats[j]);
    REQUIRE(evaluateLinearBlendSkinning(bindBytes, rig.skin, mats, cpuBytes));
    cpuMeshes.push_back(createMeshFromVertices60(*device, cpuBytes, rig.indices));

    const auto world = makeTrs(x, -0.35f, z, 0.1f * static_cast<float>(col), 0.25f * static_cast<float>(i), 1.15f, 1.25f, 1.0f);
    gpuItems.push_back({.mesh = &bindMesh,
                        .material = isMask ? &maskMat : &opaqueMat,
                        .objectToWorld = world,
                        .skinBuffer = skinBuf.get(),
                        .skinJointPaletteOffset = i * jCount});
  }
  for (std::uint32_t i = 0; i < kSkinnedCount; ++i) {
    cpuItems.push_back(
        {.mesh = &cpuMeshes[i], .material = gpuItems[i].material, .objectToWorld = gpuItems[i].objectToWorld});
  }
  const DrawItem floorItem{.mesh = &floorMesh, .material = &opaqueMat, .objectToWorld = makeTrs(0, 0, 0, 0, 0, 1, 1, 1)};
  gpuItems.push_back(floorItem);
  cpuItems.push_back(floorItem);

  auto [csmAtlas, csmTile] = pipeline.createDirectionalCascadeAtlas("skinning-csm-atlas");
  REQUIRE(csmAtlas != nullptr);
  REQUIRE(csmTile > 0U);
  atlantis::renderer::MaskShadowCasterCache maskCache;
  std::vector<atlantis::rhi::Pipeline*> gpuMaskPipes;
  REQUIRE(pipeline.prepareDirectionalCascadePipelines(maskCache, gpuItems, gpuMaskPipes));
  REQUIRE(pipeline.localShadowCaster() != nullptr);

  const auto viewMat = makeTranslation(0.0f, -1.5f, -8.0f);
  const auto projMat = makePerspective(0.95f, 1.0f, 0.2f, 40.0f);
  const auto worldCam = makeTranslation(0.0f, 1.5f, 8.0f);
  const auto lightView = makeTranslation(0.0f, 0.0f, -10.0f);
  const auto lightProj = makeOrtho(8.0f, 8.0f, 1.0f, 25.0f);
  const std::array<std::array<float, 16>, 4> cascadeVps{
      mulMat4(makeOrtho(5.0f, 5.0f, 1.0f, 25.0f), lightView),
      mulMat4(makeOrtho(8.0f, 8.0f, 1.0f, 25.0f), lightView),
      mulMat4(makeOrtho(12.0f, 12.0f, 1.0f, 25.0f), lightView),
      mulMat4(makeOrtho(18.0f, 18.0f, 1.0f, 25.0f), lightView),
  };

  auto camBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(camBuf.isOk());
  writeCameraAndLightUniform(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), viewMat, projMat, lightView, lightProj,
                             cascadeVps);

  const DirectionalShadowCascadeInput csm{
      .atlas = *csmAtlas,
      .opaquePipeline = *pipeline.localShadowCaster(),
      .cascadeViewProjections = cascadeVps,
      .tileSize = csmTile,
      .maskPipelinesByDrawItem = gpuMaskPipes,
  };

  const PreparedLiveView prepared = pipeline.prepareLiveView(
      view,
      atlantis::renderer::LiveViewPrepareInput{
          .extent = kExtent,
          .targetFormat = Format::Rgba8Unorm,
          .renderPathRequest = atlantis::renderer::RenderPath::Deferred,
          .camera = {.view = viewMat, .projection = projMat, .worldMatrix = worldCam, .worldPosition = {0.0f, 1.5f, 8.0f}},
          .hasDirectionalLight = true,
          .drawItems = gpuItems,
          .materialsAddedThisFrame = true,
          .sceneGeneration = 1,
          .enableDeferredPath = true,
      });
  REQUIRE(prepared.deferredActive);
  REQUIRE(view.deferredLive.resolve != nullptr);

  // 1) Coalesced GPU Skinned Deferred OpaqueRecords + 4-cascade CSM Opaque/Mask:
  std::vector<std::uint8_t> gpuPixels;
  {
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = gpuItems,
            .shadowCasterDrawItems = gpuItems,
            .finalColorState = ResourceState::TransferSource,
            .directionalCascades = &csm,
            .skinJointPaletteBuffer = paletteBuf.value().get(),
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    // 4 Opaque skinned -> 1 draw, 4 Mask skinned -> 1 draw, 1 static floor -> 1 draw => 3 main draws; 4*3 = 12 CSM draws.
    CHECK(end.stats.primaryDrawn == 9U);
    CHECK(end.stats.mainPassDrawCalls == 3U);
    CHECK(end.stats.shadowCasterDrawn == 36U);
    CHECK(end.stats.shadowPassDrawCalls == 12U);
    gpuPixels = readbackTarget(*device, *target.value(), kExtent);
  }

  // 2) CPU-skinned uncoalesced Deferred OpaqueRecords + 4-cascade CSM reference:
  std::array<atlantis::rhi::HdrColorTarget*, 3> records{
      view.deferredLive.records[0].get(),
      view.deferredLive.records[1].get(),
      view.deferredLive.records[2].get(),
  };
  const atlantis::renderer::DeferredFrameInput deferredRef{
      records, *view.deferredLive.resolve, *view.deferredLive.sampler, prepared.deferredConstants,
      view.deferredLive.blend.get(), view.deferredLive.copy.get(), true};
  std::vector<std::uint8_t> cpuPixels;
  {
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.renderer().drawFrame(*cmd.value(), FrameRenderParams{
        .colorTarget = *target.value(),
        .depthTarget = *view.depthTexture,
        .cameraUniformBuffer = *camBuf.value(),
        .drawItems = cpuItems,
        .finalColorState = ResourceState::TransferSource,
        .hdrColorTarget = *view.hdrColorTarget,
        .fullscreenTriangleVertexBuffer = pipeline.fullscreenTriangleVertexBuffer(),
        .fullscreenTriangleIndexBuffer = pipeline.fullscreenTriangleIndexBuffer(),
        .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
        .outputTransformSampler = pipeline.outputTransformSampler(),
        .shadowMap = pipeline.shadowMap(),
        .shadowMapSampler = pipeline.shadowMapSampler(),
        .shadowCastPipeline = pipeline.shadowCastPipeline(),
        .shadowLightSpaceBuffer = pipeline.shadowLightSpaceBuffer(),
        .shadowCasterDrawItems = cpuItems,
        .cameraWorldPosition = prepared.unjitteredCamera.worldPosition,
        .deferred = &deferredRef,
        .directionalCascades = &csm,
        .instancing = nullptr,
        .skinning = nullptr,
    });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    CHECK(end.stats.mainPassDrawCalls == 9U);
    CHECK(end.stats.shadowPassDrawCalls == 36U);
    cpuPixels = readbackTarget(*device, *target.value(), kExtent);
  }

  REQUIRE(gpuPixels.size() == cpuPixels.size());
  int maxChannelDiff = 0;
  std::size_t nonBgPixels = 0;
  for (std::size_t i = 0; i < cpuPixels.size(); i += 4) {
    if (cpuPixels[i] > 40 || cpuPixels[i + 1] > 40 || cpuPixels[i + 2] > 40) ++nonBgPixels;
    for (std::size_t c = 0; c < 4; ++c) {
      maxChannelDiff = std::max(maxChannelDiff,
                                std::abs(static_cast<int>(cpuPixels[i + c]) - static_cast<int>(gpuPixels[i + c])));
    }
  }
  CHECK(nonBgPixels > 3000U);
  CHECK(maxChannelDiff <= 1);

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}
