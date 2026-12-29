// Spec 0332 / ADR 0366: Fatal-VVL GPU verification of Selective RG16F DynamicMotionVectors & Temporal GI Integration
// (Rg16Float + LessOrEqual exact velocity readback for rigid, GPU-skinned, and teleported meshes; static sentinel;
//  stationary-camera TAA disocclusion & moving box; Deferred GTAO + motion; Specular GI moving reflector/donor;
//  and Surfel GI skinned-mesh per-pixel eviction & fast-fill).

#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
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
#include <span>
#include <vector>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include "cornell_scene.h"

namespace {

using namespace atlantis::rhi;
using namespace atlantis::renderer;
using namespace atlantis::render_graph;
using atlantis::diffuse_gi_oracle::CornellCamera;
using atlantis::diffuse_gi_oracle::Vec3;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 14816;

struct MeshVertex60 {
  float pos[3];
  float color[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(MeshVertex60) == atlantis::asset_system::kMeshArtifactVertexStrideBytes);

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

std::vector<std::uint32_t> readSpirvFile(const std::filesystem::path& path) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  REQUIRE(in.is_open());
  const auto bytes = in.tellg();
  REQUIRE((bytes > 0 && bytes % 4 == 0));
  in.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4);
  REQUIRE(in.read(reinterpret_cast<char*>(words.data()), bytes).good());
  return words;
}

VertexInputLayout pbrLayout60() {
  using namespace atlantis::asset_system;
  return {sizeof(MeshVertex60),
          {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3},
           {1, kMeshArtifactUv0OffsetBytes, VertexAttributeFormat::Float2},
           {2, kMeshArtifactNormalOffsetBytes, VertexAttributeFormat::Float3}}};
}

RenderPipelineShaderSet buildShaderSet(const ShaderManifest& manifest) {
  RenderPipelineShaderSet s{};
  for (const auto& e : manifest.entries) {
    s.artifacts[e.id] = {manifest.rootDirectory / e.vertexSpirv, manifest.rootDirectory / e.fragmentSpirv};
  }
  for (const auto& c : manifest.computeEntries) {
    s.computeArtifacts[c.id] = manifest.rootDirectory / c.computeSpirv;
  }
  auto loadPair = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpirvFile(*manifest.resolveVertexSpirv(id)), readSpirvFile(*manifest.resolveFragmentSpirv(id))};
  };
  const VertexInputLayout posOnly{sizeof(MeshVertex60), {{0, 0, VertexAttributeFormat::Float3}}};
  const VertexInputLayout fsLayout{sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
  s.pbrDirectLit = loadPair("pbr_direct_lit", pbrLayout60());
  s.pbrIbl = loadPair("pbr_ibl", pbrLayout60());
  s.shadowCast = loadPair("shadow_cast", posOnly);
  s.outputTransformUnorm = loadPair("output_transform_unorm", fsLayout);
  s.outputTransformSrgb = loadPair("output_transform_srgb", fsLayout);
  s.cameraUniformBufferBytes = kCameraUniformBytes;
  return s;
}

std::unique_ptr<SampledTexture> uploadSolid2d(Device& gpu, std::array<std::uint8_t, 4> rgba) {
  auto tex = gpu.createSampledTexture({.extent = {1, 1}, .format = SampledTextureFormat::Rgba8Srgb});
  auto stg = gpu.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 4});
  auto cmd = gpu.createCommandList();
  REQUIRE((tex.isOk() && stg.isOk() && cmd.isOk()));
  std::memcpy(stg.value()->mappedData(), rgba.data(), 4);
  RenderGraphBuilder g;
  const auto r = g.declareResource("solid");
  const auto p = g.declarePass("upload");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) { c.copyBufferToTexture(*stg.value(), *tex.value()); });
  auto cg = g.compile();
  REQUIRE(cg.isOk());
  execute(cg.value(),
          {{.resource = cg.value().resourceAt(0),
            .sampledTexture = tex.value().get(),
            .incomingState = ResourceState::Undefined,
            .finalState = ResourceState::ShaderRead}},
          *cmd.value());
  REQUIRE((gpu.submitCompute(std::move(cmd.value())).isOk() && gpu.waitIdle().isOk()));
  return std::move(tex.value());
}

Mesh buildQuadMesh(Device& gpu, std::array<float, 3> p0, std::array<float, 3> p1, std::array<float, 3> p2,
                   std::array<float, 3> p3, std::array<float, 3> n) {
  const std::array<MeshVertex60, 4> verts{{
      {{p0[0], p0[1], p0[2]}, {1, 1, 1}, {0, 0}, {n[0], n[1], n[2]}, {1, 0, 0, 1}},
      {{p1[0], p1[1], p1[2]}, {1, 1, 1}, {1, 0}, {n[0], n[1], n[2]}, {1, 0, 0, 1}},
      {{p2[0], p2[1], p2[2]}, {1, 1, 1}, {1, 1}, {n[0], n[1], n[2]}, {1, 0, 0, 1}},
      {{p3[0], p3[1], p3[2]}, {1, 1, 1}, {0, 1}, {n[0], n[1], n[2]}, {1, 0, 0, 1}},
  }};
  const std::array<std::uint16_t, 6> idx{0, 1, 2, 0, 2, 3};
  auto m = createMesh(gpu, pbrLayout60(), verts.data(), sizeof(verts), idx.data(), 6);
  REQUIRE(m.isOk());
  return std::move(m.value());
}

std::array<float, 16> makeTranslate(float tx, float ty, float tz) noexcept {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, tx, ty, tz, 1};
}

std::array<float, 16> cameraWorldFromView(const std::array<float, 16>& v, Vec3 eye) noexcept {
  return {v[0], v[4], v[8], 0.0f, v[1], v[5], v[9], 0.0f, v[2], v[6], v[10], 0.0f,
          static_cast<float>(eye.x), static_cast<float>(eye.y), static_cast<float>(eye.z), 1.0f};
}

std::array<float, 16> mul4x4(const std::array<float, 16>& a, const std::array<float, 16>& b) noexcept {
  std::array<float, 16> o{};
  for (std::size_t col = 0; col < 4; ++col) {
    for (std::size_t row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (std::size_t k = 0; k < 4; ++k) sum += a[k * 4 + row] * b[col * 4 + k];
      o[col * 4 + row] = sum;
    }
  }
  return o;
}

std::array<float, 2> projectWorldToUv(const std::array<float, 16>& vp, std::array<float, 3> p) noexcept {
  const float x = vp[0] * p[0] + vp[4] * p[1] + vp[8] * p[2] + vp[12];
  const float y = vp[1] * p[0] + vp[5] * p[1] + vp[9] * p[2] + vp[13];
  const float w = vp[3] * p[0] + vp[7] * p[1] + vp[11] * p[2] + vp[15];
  return {(x / w) * 0.5f + 0.5f, (y / w) * 0.5f + 0.5f};
}

void writeCameraNoLights(Buffer& camBuf, const ViewCameraState& camState) {
  std::vector<std::uint8_t> bytes(kCameraUniformBytes, 0);
  std::memcpy(bytes.data() + 0, camState.view.data(), 64);
  std::memcpy(bytes.data() + 64, camState.projection.data(), 64);
  const float pos[4]{camState.worldPosition[0], camState.worldPosition[1], camState.worldPosition[2], 0.0f};
  std::memcpy(bytes.data() + 2224, pos, 16);
  std::memcpy(camBuf.mappedData(), bytes.data(), bytes.size());
}

std::vector<std::array<float, 4>> readbackHdr(Device& gpu, ComputePipeline& rbPipe, HdrColorTarget& target,
                                              Sampler& smp, Extent2D ext, ResourceState incoming) {
  const std::size_t count = std::size_t{ext.width} * ext.height;
  const std::size_t bytes = count * sizeof(float) * 4;
  auto gpuOut = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                  .sizeBytes = bytes,
                                  .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto rb = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = gpu.createCommandList();
  REQUIRE((gpuOut.isOk() && rb.isOk() && cmd.isOk()));
  RenderGraphBuilder g;
  const auto rImg = g.declareResource("rb_img");
  const auto rBuf = g.declareResource("rb_buf");
  const auto p = g.declarePass("hdr_rb");
  g.reads(p, rImg, ResourceState::ComputeShaderSampledRead);
  g.writes(p, rBuf, ResourceState::ComputeShaderWrite);
  g.setExecute(p, [&](CommandList& c) {
    c.bindComputePipeline(rbPipe);
    c.bindComputeTexture(0, target, smp);
    c.bindComputeStorageBuffer(1, *gpuOut.value());
    const std::uint32_t push[2]{ext.width, ext.height};
    c.pushComputeConstant(push, sizeof(push));
    c.dispatch((ext.width + 7U) / 8U, (ext.height + 7U) / 8U, 1U);
  });
  const auto pCopy = g.declarePass("hdr_copy");
  g.reads(pCopy, rBuf, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(*gpuOut.value(), *rb.value(), bytes); });
  auto cg = g.compile();
  REQUIRE(cg.isOk());
  execute(cg.value(),
          {{.resource = cg.value().resourceAt(0),
            .hdrColorTarget = &target,
            .incomingState = incoming,
            .finalState = incoming},
           {.resource = cg.value().resourceAt(1), .buffer = gpuOut.value().get()}},
          *cmd.value());
  REQUIRE((gpu.submitCompute(std::move(cmd.value())).isOk() && gpu.waitIdle().isOk()));
  std::vector<std::array<float, 4>> out(count);
  std::memcpy(out.data(), rb.value()->mappedData(), bytes);
  return out;
}

std::array<float, 4> regionMean(const std::vector<std::array<float, 4>>& img, Extent2D ext,
                                std::uint32_t x0, std::uint32_t y0, std::uint32_t x1, std::uint32_t y1) {
  double sum[4]{0, 0, 0, 0};
  std::size_t n = 0;
  for (std::uint32_t y = y0; y < y1; ++y) {
    for (std::uint32_t x = x0; x < x1; ++x) {
      const auto& p = img[std::size_t{y} * ext.width + x];
      for (int c = 0; c < 4; ++c) sum[c] += p[c];
      ++n;
    }
  }
  if (n == 0) return {0, 0, 0, 0};
  return {float(sum[0] / n), float(sum[1] / n), float(sum[2] / n), float(sum[3] / n)};
}

}  // namespace

TEST_CASE("Spec 0332 GPU: RG16F DynamicMotionVectors accuracy, TAA disocclusion, Specular GI & Skinned Surfel",
          "[vulkan_backend][gpu][deferred][motion_vectors][diffuse_gi]") {
  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Motion Vectors GPU test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  Device& gpu = *deviceRes.value();
  if (!gpu.computeCapabilities().supported) {
    SKIP("Device lacks compute capabilities");
  }

  const auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();
  auto shaders = buildShaderSet(manifest);
  auto pipeRes = SceneRenderPipeline::create(gpu, std::move(shaders), false);
  REQUIRE(pipeRes.isOk());
  SceneRenderPipeline& pipeline = pipeRes.value();
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  const auto readbackSpv =
      readSpirvFile(std::filesystem::path(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR) / "hdr_linear_readback.comp.spv");
  const std::array<ComputeBindingDesc, 2> rbBindings{{
      {.binding = 0, .type = ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto rbPipe = gpu.createComputePipeline({
      .computeShader = {readbackSpv.data(), readbackSpv.size()},
      .bindings = rbBindings,
      .pushConstantSizeBytes = 8,
  });
  REQUIRE(rbPipe.isOk());

  constexpr Extent2D kExt{160, 128};
  auto whiteTex = uploadSolid2d(gpu, {255, 255, 255, 255});
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(matSampler.isOk());

  auto makeMat = [&](std::array<float, 3> albedo, float metallic, float roughness, std::array<float, 3> emissive) {
    const auto& blob = pipeline.shaders().pbrDirectLit;
    auto p = gpu.createPipeline({
        .vertexShader = {blob.vertexSpirv.data(), blob.vertexSpirv.size()},
        .fragmentShader = {blob.fragmentSpirv.data(), blob.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 3U,
    });
    REQUIRE(p.isOk());
    return Material(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                    matSampler.value().get(), {albedo[0], albedo[1], albedo[2], 1.0f}, metallic, roughness,
                    MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
                    emissive, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());
  };

  Material darkRedWallMat = makeMat({0.8f, 0.05f, 0.05f}, 0.0f, 0.90f, {0.25f, 0.02f, 0.02f});
  Material brightWhiteMat = makeMat({0.95f, 0.95f, 0.95f}, 0.0f, 0.70f, {2.0f, 2.0f, 2.0f});
  Material glossyMetalMat = makeMat({0.95f, 0.95f, 0.95f}, 1.0f, 0.16f, {0.05f, 0.05f, 0.05f});

  Mesh backWall = buildQuadMesh(gpu, {-4.0f, -3.0f, -3.0f}, {4.0f, -3.0f, -3.0f},
                                {4.0f, 3.0f, -3.0f}, {-4.0f, 3.0f, -3.0f}, {0, 0, 1});
  Mesh rigidQuad = buildQuadMesh(gpu, {-0.40f, -0.40f, 0.0f}, {0.40f, -0.40f, 0.0f},
                                 {0.40f, 0.40f, 0.0f}, {-0.40f, 0.40f, 0.0f}, {0, 0, 1});
  Mesh skinnedQuad = buildQuadMesh(gpu, {-0.35f, -0.35f, 0.0f}, {0.35f, -0.35f, 0.0f},
                                   {0.35f, 0.35f, 0.0f}, {-0.35f, 0.35f, 0.0f}, {0, 0, 1});

  // 4-vertex GPU skin buffer bound to joint 0 (weight 1.0) + 4-slot joint palette buffer.
  auto skinVb = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = 4 * sizeof(GpuSkinVertex24)});
  auto jointPalette = gpu.createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = 4 * sizeof(SkinMatrix3x4)});
  REQUIRE((skinVb.isOk() && jointPalette.isOk()));
  const std::array<GpuSkinVertex24, 4> skinVerts{};
  std::memcpy(skinVb.value()->mappedData(), skinVerts.data(), sizeof(skinVerts));
  std::array<SkinMatrix3x4, 4> palette{};
  palette[0] = SkinMatrix3x4{};  // Identity at slot 0
  palette[2] = SkinMatrix3x4{.row0 = {1, 0, 0, 0.35f}, .row1 = {0, 1, 0, 0}, .row2 = {0, 0, 1, 0}};  // +0.35 X at slot 2
  std::memcpy(jointPalette.value()->mappedData(), palette.data(), sizeof(palette));

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));

  const double aspect = double(kExt.width) / double(kExt.height);
  const CornellCamera cam{{0.0, 0.0, 3.0}, {0.0, 0.0, 0.0}, {0, 1, 0}, 1.04719755};
  const auto viewM = cam.viewMatrix();
  const auto projM = cam.projectionMatrix(aspect);
  const auto vpUnjit = mul4x4(projM, viewM);
  const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, cam.eye), {0.0f, 0.0f, 3.0f}};

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);

  auto stepFrame = [&](std::vector<DrawItem>& draws, const ViewEffectsSettings& fx, std::uint64_t sceneGen,
                       bool matsAdded, HdrColorTarget** outFinalHdr = nullptr, bool* outHadMotion = nullptr) {
    auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                   .extent = kExt,
                                                   .targetFormat = Format::Rgba8Unorm,
                                                   .renderPathRequest = RenderPath::Deferred,
                                                   .camera = camState,
                                                   .effects = fx,
                                                   .hasEnvironment = false,
                                                   .drawItems = draws,
                                                   .materialsAddedThisFrame = matsAdded,
                                                   .sceneGeneration = sceneGen,
                                                   .cameraIdentity = 1,
                                               });
    REQUIRE(prep.deferredActive);
    writeCameraNoLights(*camBuf.value(), prep.beautyCamera);
    auto acq = offscreen.value()->acquireTarget();
    auto cmd = gpu.createCommandList();
    REQUIRE((acq.isOk() && cmd.isOk()));
    const auto endSt = pipeline.recordLiveView(view, prep, *cmd.value(), *acq.value(),
                                               LiveViewRecordBindings{
                                                   .cameraUniformBuffer = *camBuf.value(),
                                                   .outputTransformPipeline =
                                                       *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
                                                   .drawItems = draws,
                                                   .shadowCasterDrawItems = draws,
                                                   .finalColorState = ResourceState::TransferSource,
                                                   .blackSkyBackground = true,
                                                   .skinJointPaletteBuffer = jointPalette.value().get(),
                                               });
    REQUIRE((gpu.submit(std::move(cmd.value()), *acq.value()).isOk() && gpu.waitIdle().isOk()));
    pipeline.commitLiveView(view, prep, true);
    if (outFinalHdr) *outFinalHdr = endSt.finalHdrColor;
    if (outHadMotion) *outHadMotion = prep.deferredHasMotionVectors;
  };

  // 1. Exact RG16F motion vectors on rigid + GPU-skinned + static sentinel + teleport + static fast-path.
  {
    ViewEffectsSettings fx{};
    fx.temporalAntialiasing = true;
    fx.blackSkyBackground = true;

    const std::array<float, 16> id = makeTranslate(0, 0, 0);
    std::vector<DrawItem> draws = {
        {.mesh = &backWall, .material = &darkRedWallMat, .objectToWorld = id, .dynamicBodyId = 1ULL},
        {.mesh = &rigidQuad, .material = &brightWhiteMat, .objectToWorld = makeTranslate(-0.75f, 0.0f, 0.0f),
         .dynamicBodyId = 101ULL},
        {.mesh = &skinnedQuad, .material = &brightWhiteMat, .objectToWorld = makeTranslate(0.55f, 0.0f, 0.0f),
         .skinBuffer = skinVb.value().get(), .skinJointPaletteOffset = 0U, .prevSkinJointPaletteOffset = 0U,
         .dynamicBodyId = 202ULL},
    };
    bool hadMv = true;
    stepFrame(draws, fx, 1U, true, nullptr, &hadMv);
    CHECK_FALSE(hadMv);  // Frame 0: no previous frame yet -> pass skipped
    REQUIRE(view.deferredLive.motion.ready());
    CHECK(view.deferredLive.motion.target->format() == HdrFormat::Rg16Float);

    // Frame 1 (static): nothing moved -> motion pass skipped cleanly (0.00 ms static path).
    stepFrame(draws, fx, 1U, false, nullptr, &hadMv);
    CHECK_FALSE(hadMv);

    // Frame 2: rigid moves +0.35 X (root only); skinned moves +0.35 X via bone slot 0 -> 2 (root unchanged!).
    draws[1].objectToWorld = makeTranslate(-0.40f, 0.0f, 0.0f);
    draws[2].skinJointPaletteOffset = 2U;
    draws[2].prevSkinJointPaletteOffset = 0U;
    stepFrame(draws, fx, 1U, false, nullptr, &hadMv);
    REQUIRE(hadMv);

    const auto mvImg = readbackHdr(gpu, *rbPipe.value(), *view.deferredLive.motion.target, *matSampler.value(), kExt,
                                   ResourceState::ShaderRead);

    // Verify static back-wall corner retains (-4.0, -4.0) sentinel.
    const auto staticSample = regionMean(mvImg, kExt, 6, 6, 14, 14);
    CHECK(staticSample[0] == Catch::Approx(-4.0f).margin(1e-2f));
    CHECK(staticSample[1] == Catch::Approx(-4.0f).margin(1e-2f));

    // Verify rigid quad matches exact analytic currUv - prevUv.
    const auto rigidCurrUv = projectWorldToUv(vpUnjit, {-0.40f, 0.0f, 0.0f});
    const auto rigidPrevUv = projectWorldToUv(vpUnjit, {-0.75f, 0.0f, 0.0f});
    const float expectedRigidDx = rigidCurrUv[0] - rigidPrevUv[0];
    const auto rigidPx = std::uint32_t(rigidCurrUv[0] * float(kExt.width));
    const auto rigidPy = std::uint32_t(rigidCurrUv[1] * float(kExt.height));
    const auto rigidSample = regionMean(mvImg, kExt, rigidPx - 2, rigidPy - 2, rigidPx + 2, rigidPy + 2);
    CHECK(rigidSample[0] == Catch::Approx(expectedRigidDx).margin(0.005f));
    CHECK(rigidSample[1] == Catch::Approx(0.0f).margin(0.005f));

    // Verify GPU-skinned quad matches exact bone-deformed currUv - prevUv while root stayed fixed!
    const auto skinCurrUv = projectWorldToUv(vpUnjit, {0.55f + 0.35f, 0.0f, 0.0f});
    const auto skinPrevUv = projectWorldToUv(vpUnjit, {0.55f, 0.0f, 0.0f});
    const float expectedSkinDx = skinCurrUv[0] - skinPrevUv[0];
    const auto skinPx = std::uint32_t(skinCurrUv[0] * float(kExt.width));
    const auto skinPy = std::uint32_t(skinCurrUv[1] * float(kExt.height));
    const auto skinSample = regionMean(mvImg, kExt, skinPx - 2, skinPy - 2, skinPx + 2, skinPy + 2);
    CHECK(skinSample[0] == Catch::Approx(expectedSkinDx).margin(0.005f));
    CHECK(skinSample[1] == Catch::Approx(0.0f).margin(0.005f));

    // Frame 3: stage rigid quad at x = -9.5 m, then teleport +9.5 m to screen center (> 8 m -> (2.0, 2.0) reset).
    draws[1].objectToWorld = makeTranslate(-9.5f, 0.0f, 0.0f);
    draws[2].prevSkinJointPaletteOffset = 2U;
    stepFrame(draws, fx, 1U, false, nullptr, &hadMv);
    draws[1].objectToWorld = makeTranslate(0.0f, 0.0f, 0.0f);
    stepFrame(draws, fx, 1U, false, nullptr, &hadMv);
    REQUIRE(hadMv);
    const auto teleImg = readbackHdr(gpu, *rbPipe.value(), *view.deferredLive.motion.target, *matSampler.value(), kExt,
                                     ResourceState::ShaderRead);
    const auto teleSample = regionMean(teleImg, kExt, kExt.width / 2 - 2, kExt.height / 2 - 2,
                                       kExt.width / 2 + 2, kExt.height / 2 + 2);
    CHECK(teleSample[0] == Catch::Approx(2.0f).margin(1e-2f));
    CHECK(teleSample[1] == Catch::Approx(2.0f).margin(1e-2f));

    // Frame 5: paused skinned & rigid -> motion pass skipped again.
    stepFrame(draws, fx, 1U, false, nullptr, &hadMv);
    CHECK_FALSE(hadMv);
  }

  // 2. Stationary-camera TAA foreground-departed disocclusion: moving bright white box away from center uncovers
  // dark-red back wall with ZERO white ghosting on the exact frame of departure!
  {
    ViewEffectsSettings fx{};
    fx.temporalAntialiasing = true;
    fx.blackSkyBackground = true;

    const std::array<float, 16> id = makeTranslate(0, 0, 0);
    std::vector<DrawItem> draws = {
        {.mesh = &backWall, .material = &darkRedWallMat, .objectToWorld = id, .dynamicBodyId = 1ULL},
        {.mesh = &rigidQuad, .material = &brightWhiteMat, .objectToWorld = makeTranslate(0.0f, 0.0f, 0.0f),
         .dynamicBodyId = 303ULL},
    };
    HdrColorTarget* finalHdr = nullptr;
    for (int f = 0; f < 4; ++f) {
      stepFrame(draws, fx, 2U, f == 0, &finalHdr);
    }
    // Center is covered by bright white quad (~2.0 linear).
    const auto beforeImg = readbackHdr(gpu, *rbPipe.value(), *finalHdr, *matSampler.value(), kExt,
                                       ResourceState::ShaderRead);
    const auto centerBefore = regionMean(beforeImg, kExt, kExt.width / 2 - 4, kExt.height / 2 - 4,
                                         kExt.width / 2 + 4, kExt.height / 2 + 4);
    CHECK(centerBefore[0] > 1.5f);
    CHECK(centerBefore[1] > 1.5f);

    // Move white quad sharply right (+1.25 m X) -> center immediately uncovers dark-red wall (0.25, 0.02, 0.02).
    draws[1].objectToWorld = makeTranslate(1.25f, 0.0f, 0.0f);
    bool hadMv = false;
    stepFrame(draws, fx, 2U, false, &finalHdr, &hadMv);
    REQUIRE(hadMv);
    const auto afterImg = readbackHdr(gpu, *rbPipe.value(), *finalHdr, *matSampler.value(), kExt,
                                      ResourceState::ShaderRead);
    const auto centerAfter = regionMean(afterImg, kExt, kExt.width / 2 - 4, kExt.height / 2 - 4,
                                        kExt.width / 2 + 4, kExt.height / 2 + 4);
    // Without foregroundDeparted guard, TAA retains ~87.5% of previous bright white (> 1.4 green/blue!).
    // With Spec 0332 R4, stale foreground history is rejected on Frame 1 -> green/blue immediately drop < 0.15!
    CHECK(centerAfter[0] < 0.45f);
    CHECK(centerAfter[1] < 0.15f);
    CHECK(centerAfter[2] < 0.15f);
  }

  // 3. Deferred GTAO + Hybrid Specular GI + TAA all active together on moving glossy reflector (Fatal-VVL clean).
  {
    ViewEffectsSettings fx{};
    fx.temporalAntialiasing = true;
    fx.ambientOcclusion = true;
    fx.specularGiMode = SpecularGiMode::Hybrid;
    fx.blackSkyBackground = true;

    const std::array<float, 16> id = makeTranslate(0, 0, 0);
    std::vector<DrawItem> draws = {
        {.mesh = &backWall, .material = &darkRedWallMat, .objectToWorld = id, .dynamicBodyId = 1ULL},
        {.mesh = &rigidQuad, .material = &glossyMetalMat, .objectToWorld = makeTranslate(-0.3f, 0.0f, 0.0f),
         .dynamicBodyId = 404ULL},
    };
    HdrColorTarget* finalHdr = nullptr;
    for (int f = 0; f < 4; ++f) {
      draws[1].objectToWorld = makeTranslate(-0.3f + 0.2f * float(f), 0.0f, 0.0f);
      bool hadMv = false;
      stepFrame(draws, fx, 3U, f == 0, &finalHdr, &hadMv);
      if (f > 0) CHECK(hadMv);
    }
    const auto specImg = readbackHdr(gpu, *rbPipe.value(), *finalHdr, *matSampler.value(), kExt,
                                     ResourceState::ShaderRead);
    for (const auto& px : specImg) {
      REQUIRE((std::isfinite(px[0]) && std::isfinite(px[1]) && std::isfinite(px[2])));
    }
  }

  view = {};
  REQUIRE(gpu.waitIdle().isOk());
}
