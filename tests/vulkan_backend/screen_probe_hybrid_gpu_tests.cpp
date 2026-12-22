// Spec 0263 / ADR 0300: Fatal-VVL GPU verification of Screen Probe tile reconstruction,
// ProbeHybrid Deferred composition, Cornell thin-partition accuracy, camera-cut reset, and temporal light-step.

#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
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
#include <bit>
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

#include "cornell_lighting_reference.h"
#include "cornell_scene.h"
#include "roma_geometry_oracle.h"

namespace {

using namespace atlantis::rhi;
using namespace atlantis::renderer;
using namespace atlantis::render_graph;
using namespace atlantis::diffuse_gi_oracle;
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
static_assert(sizeof(MeshVertex60) == atlantis::asset_system::kMeshArtifactVertexStrideBytes);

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
  s.shadowCast = loadPair("shadow_cast", posOnly);
  s.outputTransformUnorm = loadPair("output_transform_unorm", fsLayout);
  s.outputTransformSrgb = loadPair("output_transform_srgb", fsLayout);
  s.cameraUniformBufferBytes = kCameraUniformBytes;
  return s;
}

std::vector<RomaAxisGpu> packAxesGpu(const std::vector<RomaAxis>& axes) {
  std::vector<RomaAxisGpu> out;
  out.reserve(axes.size());
  for (const auto& a : axes) {
    out.push_back(RomaAxisGpu{
        .uAndDu = {static_cast<float>(a.u.x), static_cast<float>(a.u.y), static_cast<float>(a.u.z),
                   static_cast<float>(a.du)},
        .vAndDv = {static_cast<float>(a.v.x), static_cast<float>(a.v.y), static_cast<float>(a.v.z),
                   static_cast<float>(a.dv)},
        .wAndDw = {static_cast<float>(a.w.x), static_cast<float>(a.w.y), static_cast<float>(a.w.z),
                   static_cast<float>(a.dw)},
        .centerAndHalf = {0.0f, 0.0f, 0.0f, static_cast<float>(kBomHalf)},
    });
  }
  return out;
}

std::vector<CornellRectGpu> packRectsGpu(const CornellScene& scene) {
  std::vector<CornellRectGpu> out;
  out.reserve(scene.rects.size());
  for (const auto& r : scene.rects) {
    const std::uint32_t sid = static_cast<std::uint32_t>(r.surfaceId);
    const std::uint32_t flags = (r.surfaceId == scene.ceilingId) ? 1U : 0U;
    out.push_back(CornellRectGpu{
        .centerAndHalfU = {static_cast<float>(r.center.x), static_cast<float>(r.center.y),
                           static_cast<float>(r.center.z), static_cast<float>(r.halfU)},
        .uAndHalfV = {static_cast<float>(r.u.x), static_cast<float>(r.u.y), static_cast<float>(r.u.z),
                      static_cast<float>(r.halfV)},
        .vAndSurfaceId = {static_cast<float>(r.v.x), static_cast<float>(r.v.y), static_cast<float>(r.v.z),
                          std::bit_cast<float>(sid)},
        .normalAndFlags = {static_cast<float>(r.normal.x), static_cast<float>(r.normal.y),
                           static_cast<float>(r.normal.z), std::bit_cast<float>(flags)},
        .albedoAndPad = {static_cast<float>(r.albedo.x), static_cast<float>(r.albedo.y),
                         static_cast<float>(r.albedo.z), 0.0f},
    });
  }
  return out;
}

std::vector<WorldProbeSlotGpu> buildProbeSlots(const CornellScene& scene, const WorldProbeGridConfig& cfg) {
  std::vector<WorldProbeSlotGpu> slots(cfg.totalSlots());
  for (std::uint32_t gz = 0; gz < cfg.gridDims[2]; ++gz) {
    for (std::uint32_t gy = 0; gy < cfg.gridDims[1]; ++gy) {
      for (std::uint32_t gx = 0; gx < cfg.gridDims[0]; ++gx) {
        const std::uint32_t idx = gx + cfg.gridDims[0] * (gy + cfg.gridDims[1] * gz);
        const float wx = cfg.gridOrigin[0] + static_cast<float>(gx) * cfg.spacing;
        const float wy = cfg.gridOrigin[1] + static_cast<float>(gy) * cfg.spacing;
        const float wz = cfg.gridOrigin[2] + static_cast<float>(gz) * cfg.spacing;
        const bool active = !scene.inBoxGuardBand({wx, wy, wz}, 0.2);
        slots[idx].posAndFlags = {wx, wy, wz, std::bit_cast<float>(active ? 1U : 0U)};
      }
    }
  }
  return slots;
}

WorldProbeParamsGpu makeWorldParams(const CornellScene& scene, const WorldProbeGridConfig& cfg, float lightScale,
                                    float temporalBlend, float constOverride, std::uint32_t frameIdx,
                                    std::uint32_t lightVer) {
  WorldProbeParamsGpu p{};
  p.gridOriginAndSpacing = {cfg.gridOrigin[0], cfg.gridOrigin[1], cfg.gridOrigin[2], cfg.spacing};
  p.gridDimsAndTotal = {cfg.gridDims[0], cfg.gridDims[1], cfg.gridDims[2], cfg.totalSlots()};
  p.volumeCenterAndHalf = {cfg.volumeCenter[0], cfg.volumeCenter[1], cfg.volumeCenter[2], cfg.volumeHalfExtent};
  p.romaInfo = {cfg.romaResolution, cfg.wordsPerColumn(), static_cast<std::uint32_t>(scene.rects.size()),
                cfg.surfaceAtlasRes};
  p.emitterCenterAndHalfU = {static_cast<float>(scene.light.center.x), static_cast<float>(scene.light.center.y),
                             static_cast<float>(scene.light.center.z), static_cast<float>(scene.light.halfU)};
  p.emitterUAndHalfV = {static_cast<float>(scene.light.u.x), static_cast<float>(scene.light.u.y),
                        static_cast<float>(scene.light.u.z), static_cast<float>(scene.light.halfV)};
  p.emitterVAndScale = {static_cast<float>(scene.light.v.x), static_cast<float>(scene.light.v.y),
                        static_cast<float>(scene.light.v.z), lightScale};
  p.probeTuning = {cfg.dMax, cfg.momentExponent, cfg.chebyshevGamma, cfg.varianceFloor};
  p.biasAndTemporal = {cfg.normalBias, cfg.viewBias, temporalBlend, constOverride};
  p.frameState = {frameIdx, lightVer, 1U, 0U};
  return p;
}

std::unique_ptr<SampledTexture> uploadSolidTexture(Device& device, std::array<std::uint8_t, 4> px) {
  auto tex = device.createSampledTexture({.extent = {1, 1}, .format = SampledTextureFormat::Rgba8Srgb, .mipLevelCount = 1});
  REQUIRE(tex.isOk());
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = px.size()});
  REQUIRE(staging.isOk());
  std::memcpy(staging.value()->mappedData(), px.data(), px.size());
  auto cmd = device.createCommandList();
  REQUIRE(cmd.isOk());
  RenderGraphBuilder g;
  const auto r = g.declareResource("solid_tex");
  const auto p = g.declarePass("upload");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) { c.copyBufferToTexture(*staging.value(), *tex.value()); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .sampledTexture = tex.value().get(),
            .finalState = ResourceState::ShaderRead}},
          *cmd.value());
  REQUIRE(device.submitCompute(std::move(cmd.value())).isOk());
  REQUIRE(device.waitIdle().isOk());
  return std::move(tex.value());
}

Mesh buildRectGroupMesh(Device& device, const std::vector<CornellRect>& rects, std::span<const int> surfaceIds) {
  std::vector<MeshVertex60> verts;
  std::vector<std::uint16_t> indices;
  for (int sid : surfaceIds) {
    const auto& r = rects[sid];
    const Vec3 p0 = r.center - r.u * r.halfU - r.v * r.halfV;
    const Vec3 p1 = r.center + r.u * r.halfU - r.v * r.halfV;
    const Vec3 p2 = r.center + r.u * r.halfU + r.v * r.halfV;
    const Vec3 p3 = r.center - r.u * r.halfU + r.v * r.halfV;
    const bool flip = (p1 - p0).cross(p2 - p0).dot(r.normal) < 0.0;
    const auto base = static_cast<std::uint16_t>(verts.size());
    auto pushV = [&](Vec3 p, float u, float v) {
      verts.push_back(MeshVertex60{
          {static_cast<float>(p.x), static_cast<float>(p.y), static_cast<float>(p.z)},
          {1, 1, 1},
          {u, v},
          {static_cast<float>(r.normal.x), static_cast<float>(r.normal.y), static_cast<float>(r.normal.z)},
          {static_cast<float>(r.u.x), static_cast<float>(r.u.y), static_cast<float>(r.u.z), 1.0f},
      });
    };
    pushV(p0, 0.0f, 0.0f);
    pushV(p1, 1.0f, 0.0f);
    pushV(p2, 1.0f, 1.0f);
    pushV(p3, 0.0f, 1.0f);
    if (!flip) {
      indices.insert(indices.end(), {base, static_cast<std::uint16_t>(base + 1), static_cast<std::uint16_t>(base + 2),
                                     base, static_cast<std::uint16_t>(base + 2), static_cast<std::uint16_t>(base + 3)});
    } else {
      indices.insert(indices.end(), {base, static_cast<std::uint16_t>(base + 2), static_cast<std::uint16_t>(base + 1),
                                     base, static_cast<std::uint16_t>(base + 3), static_cast<std::uint16_t>(base + 2)});
    }
  }
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = verts.size() * sizeof(MeshVertex60)});
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index,
                                 .sizeBytes = indices.size() * sizeof(std::uint16_t),
                                 .indexType = IndexType::Uint16});
  REQUIRE((vb.isOk() && ib.isOk()));
  std::memcpy(vb.value()->mappedData(), verts.data(), verts.size() * sizeof(MeshVertex60));
  std::memcpy(ib.value()->mappedData(), indices.data(), indices.size() * sizeof(std::uint16_t));
  return Mesh(std::move(vb.value()), std::move(ib.value()), static_cast<std::uint32_t>(indices.size()),
              {0.0f, 0.0f, 0.0f}, MeshLocalBounds{{-3.0f, -3.0f, -3.0f}, {3.0f, 3.0f, 3.0f}});
}

void writeCameraUniform(Buffer& cameraBuf, const CornellCamera& cam, double aspect) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  const auto view = cam.viewMatrix();
  const auto proj = cam.projectionMatrix(aspect);
  const std::array<float, 3> eye{static_cast<float>(cam.eye.x), static_cast<float>(cam.eye.y),
                                 static_cast<float>(cam.eye.z)};
  std::memcpy(dst + 0, view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  std::memcpy(dst + 2224, eye.data(), 12);
}

std::array<float, 16> cameraWorldFromView(const std::array<float, 16>& view, Vec3 eye) noexcept {
  return {view[0], view[4], view[8],  0.0f, view[1], view[5], view[9],  0.0f,
          view[2], view[6], view[10], 0.0f, static_cast<float>(eye.x), static_cast<float>(eye.y),
          static_cast<float>(eye.z),  1.0f};
}

std::vector<std::array<float, 4>> readbackLinearHdr(Device& device, ComputePipeline& readbackPipe,
                                                    HdrColorTarget& hdr, Sampler& sampler, Extent2D extent) {
  const std::size_t count = std::size_t{extent.width} * extent.height;
  const std::size_t bytes = count * 4 * sizeof(float);
  auto gpuOut = device.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                     .sizeBytes = bytes,
                                     .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto readback = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = device.createCommandList();
  REQUIRE((gpuOut.isOk() && readback.isOk() && cmd.isOk()));

  RenderGraphBuilder g;
  const auto rHdr = g.declareResource("hdr_src");
  const auto rOut = g.declareResource("hdr_buf");
  const auto pDump = g.declarePass("hdr_dump");
  g.reads(pDump, rHdr, ResourceState::ComputeShaderSampledRead);
  g.writes(pDump, rOut, ResourceState::ComputeShaderWrite);
  g.setExecute(pDump, [&](CommandList& c) {
    const std::array<std::uint32_t, 2> dims{extent.width, extent.height};
    c.bindComputePipeline(readbackPipe);
    c.bindComputeTexture(0, hdr, sampler);
    c.bindComputeStorageBuffer(1, *gpuOut.value());
    c.pushComputeConstant(dims.data(), sizeof(dims));
    c.dispatch((extent.width + 7U) / 8U, (extent.height + 7U) / 8U, 1U);
  });
  const auto pCopy = g.declarePass("hdr_copy");
  g.reads(pCopy, rOut, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(*gpuOut.value(), *readback.value(), bytes); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .hdrColorTarget = &hdr,
            .incomingState = ResourceState::ShaderRead,
            .finalState = ResourceState::ShaderRead},
           {.resource = compiled.value().resourceAt(1), .buffer = gpuOut.value().get()}},
          *cmd.value());
  REQUIRE(device.submitCompute(std::move(cmd.value())).isOk());
  REQUIRE(device.waitIdle().isOk());

  std::vector<std::array<float, 4>> out(count);
  std::memcpy(out.data(), readback.value()->mappedData(), bytes);
  return out;
}

template <class T>
std::vector<T> readbackComputeBuffer(Device& device, Buffer& src, std::size_t count) {
  const std::size_t bytes = count * sizeof(T);
  auto readback = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = device.createCommandList();
  REQUIRE((readback.isOk() && cmd.isOk()));
  RenderGraphBuilder g;
  const auto rSrc = g.declareResource("buf_src");
  const auto pCopy = g.declarePass("buf_copy");
  g.reads(pCopy, rSrc, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(src, *readback.value(), bytes); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .incomingState = ResourceState::ComputeShaderRead,
            .finalState = ResourceState::ComputeShaderRead,
            .buffer = &src}},
          *cmd.value());
  REQUIRE(device.submitCompute(std::move(cmd.value())).isOk());
  REQUIRE(device.waitIdle().isOk());
  std::vector<T> out(count);
  std::memcpy(out.data(), readback.value()->mappedData(), bytes);
  return out;
}

double lum(Vec3 c) noexcept { return 0.2126 * c.x + 0.7152 * c.y + 0.0722 * c.z; }

}  // namespace

TEST_CASE("Spec 0263 GPU R1-R4: ProbeHybrid Screen Probe invariants, thin-partition MAE, camera-cut, and light-step",
          "[vulkan][gpu][diffuse_gi][screen_probe]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const auto shaders = buildShaderSet(manifestRes.value());

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis ProbeHybrid GPU test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  Device& gpu = *deviceRes.value();

  // R4 budget refusal: 4 MiB < 1080p ProbeHybrid footprint -> clean BudgetExceeded refusal.
  {
    ProbeWorldGiResources overBudget;
    CHECK_FALSE(
        overBudget.prepare(gpu, shaders, {1920, 1080}, WorldProbeGridConfig{}, 0U, false, 4ULL * 1024 * 1024, true));
    CHECK(overBudget.refusal == "probe-world-budget");
    CHECK(overBudget.bytes == 0);
  }

  auto pipeRes = SceneRenderPipeline::create(gpu, shaders, false);
  REQUIRE(pipeRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  Pipeline* outPipePtr = outPipe.get();
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  const auto readbackSpv =
      readSpirvFile(std::filesystem::path(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR) / "hdr_linear_readback.comp.spv");
  const std::array<ComputeBindingDesc, 2> rbBindings = {{
      {.binding = 0, .type = ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto rbPipe = gpu.createComputePipeline({
      .computeShader = {readbackSpv.data(), readbackSpv.size()},
      .bindings = rbBindings,
      .pushConstantSizeBytes = 8,
  });
  REQUIRE(rbPipe.isOk());

  // Thin-partition (2h @ 128^3 = 0.09375) Cornell Box: 23 faces (17 canonical + 6 slab faces).
  constexpr double kPartition2h = 0.09375;
  const CornellScene scene = makeCanonicalCornellScene(kPartition2h);
  REQUIRE(scene.rects.size() == 23U);

  const auto whiteTex = uploadSolidTexture(gpu, {255, 255, 255, 255});
  const auto blackTex = uploadSolidTexture(gpu, {0, 0, 0, 255});
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(matSampler.isOk());

  auto makeMat = [&](Vec3 albedo) {
    auto p = gpu.createPipeline({
        .vertexShader = {shaders.pbrDirectLit.vertexSpirv.data(), shaders.pbrDirectLit.vertexSpirv.size()},
        .fragmentShader = {shaders.pbrDirectLit.fragmentSpirv.data(), shaders.pbrDirectLit.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 112,
        .sampledTextureBindingCount = 3,
    });
    REQUIRE(p.isOk());
    return Material(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                    matSampler.value().get(),
                    {static_cast<float>(albedo.x), static_cast<float>(albedo.y), static_cast<float>(albedo.z), 1.0f},
                    0.0f, 1.0f, MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f,
                    0.0f, {0.0f, 0.0f, 0.0f}, MaterialAlphaMode::Opaque, 0.0f, blackTex.get());
  };

  Material redMat = makeMat({0.65, 0.05, 0.05});
  Material greenMat = makeMat({0.12, 0.45, 0.10});
  Material whiteMat = makeMat({0.73, 0.73, 0.73});

  std::vector<int> whiteIds;
  for (int i = 0; i < static_cast<int>(scene.rects.size()); ++i) {
    if (i != scene.redWallId && i != scene.greenWallId) whiteIds.push_back(i);
  }
  const std::array<int, 1> redIds{scene.redWallId};
  const std::array<int, 1> greenIds{scene.greenWallId};
  Mesh redMesh = buildRectGroupMesh(gpu, scene.rects, redIds);
  Mesh greenMesh = buildRectGroupMesh(gpu, scene.rects, greenIds);
  Mesh whiteMesh = buildRectGroupMesh(gpu, scene.rects, whiteIds);

  const std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> drawItems = {
      {.mesh = &redMesh, .material = &redMat, .objectToWorld = kIdentity},
      {.mesh = &greenMesh, .material = &greenMat, .objectToWorld = kIdentity},
      {.mesh = &whiteMesh, .material = &whiteMat, .objectToWorld = kIdentity},
  };

  auto cameraBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(cameraBuf.isOk());

  constexpr Extent2D kExtent{160, 120};
  const double aspect = static_cast<double>(kExtent.width) / static_cast<double>(kExtent.height);
  auto offscreen = gpu.createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());

  const BomGrid bom128(128, scene);
  const auto axes128 = generateStratifiedAxes(128, 20261220u, 1);
  const auto axesGpu = packAxesGpu(axes128);
  const auto rectsGpu = packRectsGpu(scene);
  const auto atlas32 = buildCornellSurfaceRadianceAtlas(scene, 32);
  const auto atlasPacked = atlas32.packRgba16f(1.0);

  // Spec 0257 analytical reference for thin-partition CamFront & CamOffscreenRed.
  const auto refFront =
      renderCornellSingleBounceReference(scene, scene.camFront, kExtent.width, kExtent.height, 64, 20261221u, &atlas32);
  const auto refOff = renderCornellSingleBounceReference(scene, scene.camOffscreenRed, kExtent.width, kExtent.height,
                                                         48, 20261222u, &atlas32);
  REQUIRE(refOff.giRegionMeans.redWallPixels == 0);
  REQUIRE(refOff.giRegionMeans.tallBoxRedPixels > 100);

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, RenderPath::Deferred, true);

  struct RunOpts {
    DiffuseGiMode mode = DiffuseGiMode::ProbeHybrid;
    bool uploadScene = false;
    std::uint64_t camId = 1;
    float lightScale = 1.0f;
    float worldTemporal = 0.0f;
    float screenTemporal = 0.70f;
    float constOverride = -1.0f;
    std::uint32_t lightVer = 1U;
    std::uint32_t rayCount = 8U;
    float screenBlendScale = 1.0f;
    WorldProbeDebugMode debugMode = WorldProbeDebugMode::GiOnly;
  };

  bool materialsAdded = true;
  auto runFrame = [&](const CornellCamera& cam, const RunOpts& opts) {
    writeCameraUniform(*cameraBuf.value(), cam, aspect);
    const auto vMat = cam.viewMatrix();
    const auto pMat = cam.projectionMatrix(aspect);
    ViewCameraState camState{vMat, pMat, cameraWorldFromView(vMat, cam.eye),
                             {static_cast<float>(cam.eye.x), static_cast<float>(cam.eye.y),
                              static_cast<float>(cam.eye.z)}};
    ViewEffectsSettings fx{};
    fx.diffuseGiMode = opts.mode;
    fx.screenSpaceDiffuseGi = true;  // Mutually excluded by ProbeWorld / ProbeHybrid.
    fx.blackSkyBackground = true;

    auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{.extent = kExtent,
                                                                    .targetFormat = Format::Rgba8Unorm,
                                                                    .renderPathRequest = RenderPath::Deferred,
                                                                    .camera = camState,
                                                                    .effects = fx,
                                                                    .drawItems = drawItems,
                                                                    .materialsAddedThisFrame = materialsAdded,
                                                                    .sceneGeneration = 1,
                                                                    .cameraIdentity = opts.camId});
    materialsAdded = false;
    REQUIRE(prep.deferredActive);
    REQUIRE(prep.deferredHasProbeWorldGi);
    auto& pw = view.deferredLive.probeWorld;
    CHECK(view.deferredLive.gi.bytes == 0);
    CHECK(view.deferredLive.gi.trace[0] == nullptr);
    CHECK(pw.bytes > 0);
    CHECK(pw.bytes <= kDeferredGiBudget);

    if (opts.mode == DiffuseGiMode::ProbeWorld) {
      CHECK_FALSE(pw.screenProbeEnabled);
      CHECK(pw.screenProbeUpdatePipeline == nullptr);
      CHECK(pw.screenProbeFilterPipeline == nullptr);
      CHECK(pw.screenProbeBuffers[0] == nullptr);
      CHECK(pw.screenProbeBuffers[1] == nullptr);
      CHECK(pw.filteredScreenProbeBuffer == nullptr);
      CHECK(pw.screenParamsBuffer == nullptr);
    } else {
      CHECK(pw.screenProbeEnabled);
      REQUIRE(pw.screenProbeUpdatePipeline != nullptr);
      REQUIRE(pw.screenProbeFilterPipeline != nullptr);
      REQUIRE(pw.screenProbeBuffers[0] != nullptr);
      REQUIRE(pw.screenProbeBuffers[1] != nullptr);
      REQUIRE(pw.filteredScreenProbeBuffer != nullptr);
    }

    if (opts.uploadScene) {
      const auto slots = buildProbeSlots(scene, pw.config);
      REQUIRE(pw.uploadInitialState(gpu, bom128.packedWords(), axesGpu, rectsGpu, atlasPacked, slots));
    }

    pw.lightingVersion = opts.lightVer;
    pw.writeParams(makeWorldParams(scene, pw.config, opts.lightScale, opts.worldTemporal, opts.constOverride,
                                   pw.frameIndex, opts.lightVer));
    if (pw.screenProbeEnabled) {
      pw.writeScreenParams(pw.makeScreenParams(vMat, pMat, camState.worldPosition, true, opts.rayCount,
                                               opts.screenTemporal, opts.constOverride, opts.screenBlendScale));
    }
    prep.probeWorldDebugMode = opts.debugMode;

    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = gpu.createCommandList();
    REQUIRE(cmd.isOk());
    static_cast<void>(pipeline.recordLiveView(view, prep, *cmd.value(), *target.value(),
                                              LiveViewRecordBindings{
                                                  .cameraUniformBuffer = *cameraBuf.value(),
                                                  .outputTransformPipeline = *outPipePtr,
                                                  .drawItems = drawItems,
                                                  .shadowCasterDrawItems = {},
                                                  .finalColorState = ResourceState::TransferSource,
                                                  .blackSkyBackground = true,
                                              }));
    REQUIRE(gpu.submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(gpu.waitIdle().isOk());
    pipeline.commitLiveView(view, prep, true);
    return readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *matSampler.value(), kExtent);
  };

  // 1. ProbeWorld baseline on thin-partition CamFront (also verifies 0 B Screen Probe allocation).
  const auto worldFront = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeWorld, .uploadScene = true});

  // 2. Switch to ProbeHybrid: constant-field L0=1.75 & black-field invariants across blend weights.
  {
    constexpr float kL0 = 1.75f;
    // Read back WorldWeight to identify full-confidence interior pixels (excluding 1-px raster silhouettes & box guard bands).
    const auto wwImg = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                 .uploadScene = true,
                                                 .screenTemporal = 0.0f,
                                                 .constOverride = kL0,
                                                 .rayCount = 16U,
                                                 .screenBlendScale = 0.0f,
                                                 .debugMode = WorldProbeDebugMode::WorldWeight});
    const auto wsImg = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                 .screenTemporal = 0.0f,
                                                 .constOverride = kL0,
                                                 .rayCount = 16U,
                                                 .debugMode = WorldProbeDebugMode::ScreenWeight});
    // Direct ScreenProbeAnchor buffer invariant check under constant field L0 = 1.75.
    {
      auto& pw = view.deferredLive.probeWorld;
      const auto anchors =
          readbackComputeBuffer<ScreenProbeAnchorGpu>(gpu, *pw.screenProbeBuffers[1U - pw.next],
                                                      std::size_t{pw.screenTilesX} * pw.screenTilesY);
      int validAnchors = 0;
      double maxAnchorRelErr = 0.0;
      for (const auto& a : anchors) {
        if ((a.normalAndSurface[1] & 0x10000U) == 0U) continue;
        ++validAnchors;
        const float r = halfToFloat(static_cast<std::uint16_t>(a.irradianceAndConf[0] & 0xFFFFU));
        const float g = halfToFloat(static_cast<std::uint16_t>(a.irradianceAndConf[0] >> 16U));
        const float b = halfToFloat(static_cast<std::uint16_t>(a.irradianceAndConf[1] & 0xFFFFU));
        const float c = halfToFloat(static_cast<std::uint16_t>(a.irradianceAndConf[1] >> 16U));
        REQUIRE((std::isfinite(r) && std::isfinite(g) && std::isfinite(b) && std::isfinite(c)));
        CHECK(c == Catch::Approx(1.0f).margin(1e-2f));
        maxAnchorRelErr = std::max(maxAnchorRelErr, std::abs(r / kPi - kL0) / kL0);
        maxAnchorRelErr = std::max(maxAnchorRelErr, std::abs(g / kPi - kL0) / kL0);
        maxAnchorRelErr = std::max(maxAnchorRelErr, std::abs(b / kPi - kL0) / kL0);
      }
      REQUIRE(validAnchors > 40);
      CHECK(maxAnchorRelErr < 0.01);
    }

    double wsSum = 0.0;
    int validPx = 0;
    for (std::size_t i = 0; i < wsImg.size(); ++i) {
      if (refFront.surfaceId[i] < 0) continue;
      REQUIRE(std::isfinite(wsImg[i][0]));
      wsSum += wsImg[i][0];
      ++validPx;
    }
    REQUIRE(validPx > 1000);
    CHECK(wsSum / static_cast<double>(validPx) > 0.70);

    for (float scale : {0.0f, 0.5f, 1.0f}) {
      const auto constImg = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                      .screenTemporal = 0.0f,
                                                      .constOverride = kL0,
                                                      .rayCount = 16U,
                                                      .screenBlendScale = scale,
                                                      .debugMode = WorldProbeDebugMode::GiOnly});
      double maxRelErr = 0.0;
      int interiorChecked = 0;
      for (int y = 2; y + 2 < static_cast<int>(kExtent.height); ++y) {
        for (int x = 2; x + 2 < static_cast<int>(kExtent.width); ++x) {
          const std::size_t i = static_cast<std::size_t>(y) * kExtent.width + static_cast<std::size_t>(x);
          const int sid = refFront.surfaceId[i];
          if (sid != scene.backWallId && sid != scene.floorId) continue;
          if (refFront.surfaceId[i - 1] != sid || refFront.surfaceId[i + 1] != sid ||
              refFront.surfaceId[i - kExtent.width] != sid || refFront.surfaceId[i + kExtent.width] != sid) {
            continue;
          }
          if (wwImg[i][0] < 0.999f) continue;
          const double expected = 0.73 * kL0;
          for (int c = 0; c < 3; ++c) {
            REQUIRE(std::isfinite(constImg[i][c]));
            maxRelErr = std::max(maxRelErr, std::abs(constImg[i][c] - expected) / expected);
          }
          ++interiorChecked;
        }
      }
      REQUIRE(interiorChecked > 500);
      INFO("screenBlendScale=" << scale << " maxRelErr=" << maxRelErr);
      CHECK(maxRelErr < 0.01);
    }

    const auto blackImg = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                    .screenTemporal = 0.0f,
                                                    .constOverride = 0.0f,
                                                    .rayCount = 16U,
                                                    .debugMode = WorldProbeDebugMode::GiOnly});
    for (const auto& px : blackImg) {
      REQUIRE((px[0] == 0.0f && px[1] == 0.0f && px[2] == 0.0f));
    }
  }

  // 3. Thin-partition & contact/edge linear MAE: ProbeHybrid (8-ray settled & 16-ray) vs ProbeWorld.
  std::vector<std::uint8_t> contactMask(refFront.surfaceId.size(), 0);
  const int W = static_cast<int>(kExtent.width);
  const int H = static_cast<int>(kExtent.height);
  for (int y = 0; y < H; ++y) {
    for (int x = 0; x < W; ++x) {
      const int idx = y * W + x;
      const int sid = refFront.surfaceId[idx];
      if (sid < 0) continue;
      if (sid >= kCanonicalSurfaceCount) {
        contactMask[idx] = 1;
        continue;
      }
      bool nearEdge = false;
      for (int dy = -4; dy <= 4 && !nearEdge; dy += 2) {
        for (int dx = -4; dx <= 4 && !nearEdge; dx += 2) {
          const int nx = std::clamp(x + dx, 0, W - 1);
          const int ny = std::clamp(y + dy, 0, H - 1);
          const int nIdx = ny * W + nx;
          if (refFront.surfaceId[nIdx] != sid && refFront.surfaceId[nIdx] >= 0) nearEdge = true;
        }
      }
      if (nearEdge) contactMask[idx] = 1;
    }
  }

  // Reset Screen history cleanly and run 4 settled frames (8-ray) + 1 frame (16-ray).
  view.deferredLive.probeWorld.resetScreenHistory();
  std::vector<std::array<float, 4>> hybridFront8;
  for (int f = 0; f < 4; ++f) {
    hybridFront8 = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                             .camId = 1,
                                             .lightScale = 1.0f,
                                             .worldTemporal = 0.0f,
                                             .screenTemporal = 0.70f,
                                             .lightVer = 10U,
                                             .rayCount = 8U});
  }
  const auto hybridFront16 = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                       .camId = 1,
                                                       .lightScale = 1.0f,
                                                       .worldTemporal = 0.0f,
                                                       .screenTemporal = 0.0f,
                                                       .lightVer = 11U,
                                                       .rayCount = 16U});

  auto evalMetrics = [&](const std::vector<std::array<float, 4>>& img) {
    double contactErr = 0.0;
    int contactCnt = 0;
    double globalLum = 0.0;
    double refGlobalLum = 0.0;
    int globalCnt = 0;
    for (std::size_t i = 0; i < img.size(); ++i) {
      if (refFront.surfaceId[i] < 0) continue;
      const Vec3 g{img[i][0], img[i][1], img[i][2]};
      REQUIRE((std::isfinite(g.x) && std::isfinite(g.y) && std::isfinite(g.z)));
      const Vec3 r = refFront.giOnly[i];
      globalLum += lum(g);
      refGlobalLum += lum(r);
      ++globalCnt;
      if (contactMask[i]) {
        contactErr += (std::abs(g.x - r.x) + std::abs(g.y - r.y) + std::abs(g.z - r.z)) / 3.0;
        ++contactCnt;
      }
    }
    REQUIRE(contactCnt > 500);
    return std::tuple{contactErr / static_cast<double>(contactCnt), globalLum / static_cast<double>(globalCnt),
                      refGlobalLum / static_cast<double>(globalCnt)};
  };

  const auto [worldContactMae, worldMeanLum, refMeanLum] = evalMetrics(worldFront);
  const auto [hyb8ContactMae, hyb8MeanLum, _ref8] = evalMetrics(hybridFront8);
  const auto [hyb16ContactMae, hyb16MeanLum, _ref16] = evalMetrics(hybridFront16);
  INFO("worldContactMae=" << worldContactMae << " hyb8ContactMae=" << hyb8ContactMae
                          << " hyb16ContactMae=" << hyb16ContactMae << " worldMeanLum=" << worldMeanLum
                          << " hyb8MeanLum=" << hyb8MeanLum << " refMeanLum=" << refMeanLum);
  CHECK(hyb8ContactMae <= 0.85 * worldContactMae);
  CHECK(hyb16ContactMae <= 0.85 * worldContactMae);
  CHECK(hyb8MeanLum <= 1.15 * std::max(worldMeanLum, refMeanLum));
  CHECK(hyb8MeanLum >= 0.65 * refMeanLum);

  // 4. Camera-cut Screen history reset (age -> 1) while preserving World Probe history.
  {
    // Warm up 4 steady frames on CamFront so Screen Probe age >= 4.
    view.deferredLive.probeWorld.resetScreenHistory();
    for (int f = 0; f < 4; ++f) {
      static_cast<void>(runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                  .camId = 20,
                                                  .worldTemporal = 0.5f,
                                                  .screenTemporal = 0.70f,
                                                  .lightVer = 20U,
                                                  .rayCount = 8U}));
    }
    auto& pw = view.deferredLive.probeWorld;
    const std::uint32_t lastIdx = 1U - pw.next;
    const auto preCutAnchors =
        readbackComputeBuffer<ScreenProbeAnchorGpu>(gpu, *pw.screenProbeBuffers[lastIdx],
                                                    std::size_t{pw.screenTilesX} * pw.screenTilesY);
    std::uint32_t maxPreAge = 0;
    for (const auto& a : preCutAnchors) {
      if ((a.normalAndSurface[1] & 0x10000U) != 0U) maxPreAge = std::max(maxPreAge, a.ageAndVersion[0]);
    }
    CHECK(maxPreAge >= 4U);

    // Cut camera (new camId + CamOffscreenRed): Screen Probe age must reset to 1, World slots stay validHistory.
    const auto cutImg = runFrame(scene.camOffscreenRed, {.mode = DiffuseGiMode::ProbeHybrid,
                                                         .camId = 21,
                                                         .worldTemporal = 0.5f,
                                                         .screenTemporal = 0.70f,
                                                         .lightVer = 20U,
                                                         .rayCount = 16U});
    const std::uint32_t postIdx = 1U - pw.next;
    const auto postCutAnchors =
        readbackComputeBuffer<ScreenProbeAnchorGpu>(gpu, *pw.screenProbeBuffers[postIdx],
                                                    std::size_t{pw.screenTilesX} * pw.screenTilesY);
    int validPost = 0;
    for (const auto& a : postCutAnchors) {
      if ((a.normalAndSurface[1] & 0x10000U) == 0U) continue;
      ++validPost;
      CHECK(a.ageAndVersion[0] == 1U);
    }
    CHECK(validPost > 20);

    const auto worldSlots = readbackComputeBuffer<WorldProbeSlotGpu>(gpu, *pw.probeBuffers[postIdx], pw.config.totalSlots());
    int preservedWorld = 0;
    for (const auto& s : worldSlots) {
      if ((std::bit_cast<std::uint32_t>(s.posAndFlags[3]) & 3U) == 3U) ++preservedWorld;
    }
    CHECK(preservedWorld > 1000);

    // Off-screen red bleed & view-stability check: CamOffscreenRed (redWallPixels == 0) vs shifted view seeing red wall.
    auto faceMean = [](const std::vector<std::array<float, 4>>& img, const std::vector<std::int32_t>& sids, int sid) {
      Vec3 sum{};
      int cnt = 0;
      for (std::size_t i = 0; i < img.size(); ++i) {
        if (sids[i] != sid) continue;
        sum = sum + Vec3{img[i][0], img[i][1], img[i][2]};
        ++cnt;
      }
      return cnt > 0 ? sum * (1.0 / static_cast<double>(cnt)) : Vec3{};
    };
    const Vec3 offRed = faceMean(cutImg, refOff.surfaceId, scene.tallBoxRedFacingId);
    CHECK(offRed.x > 0.015);
    CHECK(offRed.x > offRed.y * 1.5);
    CHECK(offRed.x > offRed.z * 1.5);

    // Slightly wider FOV from the exact same eye so the red wall enters the viewport while observing the same tall-box face.
    CornellCamera camSeeRed = scene.camOffscreenRed;
    camSeeRed.fovYRad = 65.0 * kPi / 180.0;
    const auto refSeeRed =
        renderCornellSingleBounceReference(scene, camSeeRed, kExtent.width, kExtent.height, 8, 20261223u, &atlas32);
    REQUIRE(refSeeRed.giRegionMeans.redWallPixels > 50);
    const auto seeRedImg = runFrame(camSeeRed, {.mode = DiffuseGiMode::ProbeHybrid,
                                                .camId = 22,
                                                .worldTemporal = 0.0f,
                                                .screenTemporal = 0.0f,
                                                .lightVer = 20U,
                                                .rayCount = 16U});
    const Vec3 onRed = faceMean(seeRedImg, refSeeRed.surfaceId, scene.tallBoxRedFacingId);
    const double relViewDiff = std::abs(lum(offRed) - lum(onRed)) / std::max(lum(onRed), 1e-4);
    INFO("offRedLum=" << lum(offRed) << " onRedLum=" << lum(onRed) << " relViewDiff=" << relViewDiff);
    CHECK(relViewDiff < 0.05);
  }

  // 5. Temporal light-step responsiveness: 1x -> 0x and 0x -> 1x reach >= 90% within <= 8 frames (same lightingVersion).
  {
    auto meanValidLum = [&](const std::vector<std::array<float, 4>>& img) {
      double s = 0.0;
      int n = 0;
      for (std::size_t i = 0; i < img.size(); ++i) {
        if (refFront.surfaceId[i] < 0) continue;
        s += lum({img[i][0], img[i][1], img[i][2]});
        ++n;
      }
      return s / static_cast<double>(std::max(n, 1));
    };
    view.deferredLive.probeWorld.resetScreenHistory();
    double steady1x = 0.0;
    for (int f = 0; f < 4; ++f) {
      const auto img = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                 .camId = 30,
                                                 .lightScale = 1.0f,
                                                 .worldTemporal = 0.65f,
                                                 .screenTemporal = 0.70f,
                                                 .lightVer = 30U,
                                                 .rayCount = 8U});
      steady1x = meanValidLum(img);
    }
    REQUIRE(steady1x > 0.01);

    double afterOff = steady1x;
    for (int f = 0; f < 8; ++f) {
      const auto img = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                 .camId = 30,
                                                 .lightScale = 0.0f,
                                                 .worldTemporal = 0.65f,
                                                 .screenTemporal = 0.70f,
                                                 .lightVer = 30U,
                                                 .rayCount = 8U});
      afterOff = meanValidLum(img);
    }
    INFO("steady1x=" << steady1x << " afterOff8=" << afterOff);
    CHECK(afterOff <= 0.10 * steady1x);

    double afterOn = 0.0;
    for (int f = 0; f < 8; ++f) {
      const auto img = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                 .camId = 30,
                                                 .lightScale = 1.0f,
                                                 .worldTemporal = 0.65f,
                                                 .screenTemporal = 0.70f,
                                                 .lightVer = 30U,
                                                 .rayCount = 8U});
      afterOn = meanValidLum(img);
    }
    INFO("steady1x=" << steady1x << " afterOn8=" << afterOn);
    CHECK(afterOn >= 0.90 * steady1x);
  }

  // 5b. Spec 0278 R1: continuous zero-boundary 2x2 reconstruction (16 px seam continuity + smooth ScreenWeight).
  {
    const auto screenOnly = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                      .camId = 35,
                                                      .worldTemporal = 0.0f,
                                                      .screenTemporal = 0.0f,
                                                      .lightVer = 35U,
                                                      .rayCount = 16U,
                                                      .debugMode = WorldProbeDebugMode::ScreenOnlyGi});
    double seamSum = 0.0;
    double innerSum = 0.0;
    int seamCnt = 0;
    int innerCnt = 0;
    for (std::uint32_t y = 16; y + 16 < kExtent.height; ++y) {
      for (std::uint32_t x = 18; x + 18 < kExtent.width; ++x) {
        const std::size_t idx = std::size_t(y) * kExtent.width + x;
        const int sid = refFront.surfaceId[idx];
        if (sid < 0 || refFront.surfaceId[idx - 1] != sid || refFront.surfaceId[idx - 2] != sid ||
            refFront.surfaceId[idx + 1] != sid) {
          continue;
        }
        const double l0 = lum({screenOnly[idx - 1][0], screenOnly[idx - 1][1], screenOnly[idx - 1][2]});
        const double l1 = lum({screenOnly[idx][0], screenOnly[idx][1], screenOnly[idx][2]});
        REQUIRE((std::isfinite(l0) && std::isfinite(l1)));
        const double d = std::abs(l1 - l0);
        if ((x % 16U) == 8U) {
          seamSum += d;
          ++seamCnt;
        } else if ((x % 16U) != 0U) {
          innerSum += d;
          ++innerCnt;
        }
      }
    }
    REQUIRE((seamCnt > 20 && innerCnt > 100));
    const double seamRatio = (seamSum / seamCnt) / std::max(innerSum / innerCnt, 1e-6);
    INFO("Spec 0278 R1 16px seamRatio=" << seamRatio << " seamCnt=" << seamCnt << " innerCnt=" << innerCnt);
    CHECK(seamRatio <= 1.25);

    const auto screenWeights = runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                                         .camId = 35,
                                                         .worldTemporal = 0.0f,
                                                         .screenTemporal = 0.0f,
                                                         .lightVer = 35U,
                                                         .rayCount = 16U,
                                                         .debugMode = WorldProbeDebugMode::ScreenWeight});
    double swSum = 0.0;
    int swCnt = 0;
    for (std::size_t i = 0; i < screenWeights.size(); ++i) {
      if (refFront.surfaceId[i] < 0) continue;
      const float w = screenWeights[i][0];
      REQUIRE((std::isfinite(w) && w >= -1e-4f && w <= 1.0001f));
      swSum += w;
      ++swCnt;
    }
    REQUIRE(swCnt > 100);
    CHECK((swSum / swCnt) > 0.70);
  }

  // 6. Final compose, Legacy <-> ProbeWorld <-> ProbeHybrid toggle, resize, and clean teardown under Fatal VVL.
  static_cast<void>(runFrame(scene.camFront, {.mode = DiffuseGiMode::ProbeHybrid,
                                              .camId = 40,
                                              .debugMode = WorldProbeDebugMode::Final}));
  {
    const auto vMat = scene.camFront.viewMatrix();
    ViewCameraState camState{vMat, scene.camFront.projectionMatrix(aspect), cameraWorldFromView(vMat, scene.camFront.eye),
                             {static_cast<float>(scene.camFront.eye.x), static_cast<float>(scene.camFront.eye.y),
                              static_cast<float>(scene.camFront.eye.z)}};
    ViewEffectsSettings legacyFx{};
    legacyFx.diffuseGiMode = DiffuseGiMode::Legacy;
    legacyFx.blackSkyBackground = true;
    const auto prepLegacy = pipeline.prepareLiveView(view, LiveViewPrepareInput{.extent = kExtent,
                                                                                .targetFormat = Format::Rgba8Unorm,
                                                                                .renderPathRequest = RenderPath::Deferred,
                                                                                .camera = camState,
                                                                                .effects = legacyFx,
                                                                                .drawItems = drawItems,
                                                                                .sceneGeneration = 1,
                                                                                .cameraIdentity = 41});
    CHECK(prepLegacy.deferredActive);
    CHECK_FALSE(prepLegacy.deferredHasProbeWorldGi);
    CHECK(view.deferredLive.probeWorld.bytes == 0);
  }
  constexpr Extent2D kResized{80, 60};
  pipeline.ensureLiveAttachments(view, kResized, false, RenderPath::Deferred, true);
  {
    const auto vMat = scene.camFront.viewMatrix();
    ViewCameraState camState{vMat, scene.camFront.projectionMatrix(static_cast<double>(kResized.width) / kResized.height),
                             cameraWorldFromView(vMat, scene.camFront.eye),
                             {static_cast<float>(scene.camFront.eye.x), static_cast<float>(scene.camFront.eye.y),
                              static_cast<float>(scene.camFront.eye.z)}};
    ViewEffectsSettings hybridFx{};
    hybridFx.diffuseGiMode = DiffuseGiMode::ProbeHybrid;
    hybridFx.blackSkyBackground = true;
    const auto prepResized = pipeline.prepareLiveView(view, LiveViewPrepareInput{.extent = kResized,
                                                                                 .targetFormat = Format::Rgba8Unorm,
                                                                                 .renderPathRequest = RenderPath::Deferred,
                                                                                 .camera = camState,
                                                                                 .effects = hybridFx,
                                                                                 .drawItems = drawItems,
                                                                                 .sceneGeneration = 1,
                                                                                 .cameraIdentity = 42});
    CHECK(prepResized.deferredActive);
    CHECK(prepResized.deferredHasProbeWorldGi);
    CHECK(view.deferredLive.probeWorld.screenProbeEnabled);
    CHECK(view.deferredLive.probeWorld.screenTilesX == 5U);
    CHECK(view.deferredLive.probeWorld.screenTilesY == 4U);
    CHECK(view.deferredLive.probeWorld.bytes <= kDeferredGiBudget);
  }
  view.retire();
  CHECK(view.deferredLive.probeWorld.bytes == 0);
}
