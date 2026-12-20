// Spec 0260 / ADR 0297: Fatal-VVL GPU verification of ROMA-2Z bit-exact CPU/GPU parity,
// constant/black GPU invariants, and end-to-end Cornell Box World Probe single-bounce Deferred GI.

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

RenderPipelineShaderSet buildShaderSetWithCompute(const ShaderManifest& manifest) {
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

std::vector<CornellRectGpu> packCornellRectsGpu(const CornellScene& scene) {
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

std::vector<WorldProbeSlotGpu> buildCornellProbeSlots(const CornellScene& scene, const WorldProbeGridConfig& cfg) {
  std::vector<WorldProbeSlotGpu> slots(cfg.totalSlots());
  for (std::uint32_t gz = 0; gz < cfg.gridDims[2]; ++gz) {
    for (std::uint32_t gy = 0; gy < cfg.gridDims[1]; ++gy) {
      for (std::uint32_t gx = 0; gx < cfg.gridDims[0]; ++gx) {
        const std::uint32_t idx = gx + cfg.gridDims[0] * (gy + cfg.gridDims[1] * gz);
        const float wx = cfg.gridOrigin[0] + static_cast<float>(gx) * cfg.spacing;
        const float wy = cfg.gridOrigin[1] + static_cast<float>(gy) * cfg.spacing;
        const float wz = cfg.gridOrigin[2] + static_cast<float>(gz) * cfg.spacing;
        const bool active = !scene.inBoxGuardBand({wx, wy, wz}, 0.2);
        const std::uint32_t flags = active ? 1U : 0U;
        slots[idx].posAndFlags = {wx, wy, wz, std::bit_cast<float>(flags)};
      }
    }
  }
  return slots;
}

WorldProbeParamsGpu makeCornellParamsGpu(const CornellScene& scene, const WorldProbeGridConfig& cfg,
                                         float lightScale, float temporalBlend, float constOverride,
                                         std::uint32_t frameIdx, std::uint32_t lightVer) {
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

Mesh buildRectGroupMesh(Device& device, const std::vector<CornellRect>& rects,
                        std::span<const int> surfaceIds) {
  std::vector<MeshVertex60> verts;
  std::vector<std::uint16_t> indices;
  for (int sid : surfaceIds) {
    const auto& r = rects[sid];
    const Vec3 p0 = r.center - r.u * r.halfU - r.v * r.halfV;
    const Vec3 p1 = r.center + r.u * r.halfU - r.v * r.halfV;
    const Vec3 p2 = r.center + r.u * r.halfU + r.v * r.halfV;
    const Vec3 p3 = r.center - r.u * r.halfU + r.v * r.halfV;
    // Orient triangle winding so (p1-p0) x (p2-p0) matches r.normal.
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

}  // namespace

TEST_CASE("Spec 0260 GPU R2: bit-exact ROMA-2Z GPU vs CPU column parity across 16 axes (64^3 and 128^3)",
          "[vulkan][gpu][diffuse_gi][roma]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const auto rotPath = manifestRes.value().resolveComputeSpirv("diffuse_gi/roma_rotate");
  REQUIRE(rotPath.has_value());
  const auto rotWords = readSpirvFile(*rotPath);

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis ROMA parity GPU test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  Device& gpu = *deviceRes.value();

  const std::array<ComputeBindingDesc, 3> bindings = {{
      {.binding = 0, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 2, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto rotPipe = gpu.createComputePipeline({
      .computeShader = {rotWords.data(), rotWords.size()},
      .bindings = bindings,
      .pushConstantSizeBytes = sizeof(RomaRotatePush),
  });
  REQUIRE(rotPipe.isOk());

  const CornellScene scene = makeCanonicalCornellScene();
  for (int n : {64, 128}) {
    const BomGrid bom(n, scene);
    const auto axes = generateStratifiedAxes(n, 20261220u, 1);
    REQUIRE(axes.size() == 16);
    const auto axesGpu = packAxesGpu(axes);

    const std::size_t bomBytes = bom.packedWords().size() * sizeof(std::uint32_t);
    const std::size_t romaBytes = 16U * bomBytes;
    auto stagingBom = gpu.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = bomBytes});
    auto bomBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                    .sizeBytes = bomBytes,
                                    .memoryUsage = BufferMemoryUsage::DeviceLocal});
    auto axisBuf = gpu.createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = 16U * sizeof(RomaAxisGpu)});
    auto romaBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                     .sizeBytes = romaBytes,
                                     .memoryUsage = BufferMemoryUsage::DeviceLocal});
    auto readback = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = romaBytes});
    auto cmd = gpu.createCommandList();
    REQUIRE((stagingBom.isOk() && bomBuf.isOk() && axisBuf.isOk() && romaBuf.isOk() && readback.isOk() && cmd.isOk()));

    std::memcpy(stagingBom.value()->mappedData(), bom.packedWords().data(), bomBytes);
    std::memcpy(axisBuf.value()->mappedData(), axesGpu.data(), 16U * sizeof(RomaAxisGpu));

    RenderGraphBuilder g;
    const auto rBom = g.declareResource("bom");
    const auto rRoma = g.declareResource("roma");
    const auto pUp = g.declarePass("upload");
    g.writes(pUp, rBom, ResourceState::TransferDestination);
    g.setExecute(pUp, [&](CommandList& c) { c.copyBuffer(*stagingBom.value(), *bomBuf.value(), bomBytes); });
    const auto pRot = g.declarePass("rotate");
    g.reads(pRot, rBom, ResourceState::ComputeShaderRead);
    g.writes(pRot, rRoma, ResourceState::ComputeShaderWrite);
    g.setExecute(pRot, [&](CommandList& c) {
      const RomaRotatePush push{static_cast<std::uint32_t>(n), static_cast<std::uint32_t>(n / 32), 0xFFFFU, 1U};
      c.bindComputePipeline(*rotPipe.value());
      c.bindComputeStorageBuffer(0, *bomBuf.value());
      c.bindComputeStorageBuffer(1, *axisBuf.value());
      c.bindComputeStorageBuffer(2, *romaBuf.value());
      c.pushComputeConstant(&push, sizeof(push));
      c.dispatch(static_cast<std::uint32_t>(n / 8), static_cast<std::uint32_t>(n / 8),
                 static_cast<std::uint32_t>(16 * (n / 32)));
    });
    const auto pCopy = g.declarePass("readback");
    g.reads(pCopy, rRoma, ResourceState::TransferSource);
    g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(*romaBuf.value(), *readback.value(), romaBytes); });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0), .buffer = bomBuf.value().get()},
             {.resource = compiled.value().resourceAt(1), .buffer = romaBuf.value().get()}},
            *cmd.value());
    REQUIRE(gpu.submitCompute(std::move(cmd.value())).isOk());
    REQUIRE(gpu.waitIdle().isOk());

    const auto* gpuWords = static_cast<const std::uint32_t*>(readback.value()->mappedData());
    const std::size_t axisWords = bom.packedWords().size();
    std::size_t diffBits = 0;
    for (int a = 0; a < 16; ++a) {
      // Compare against CPU reference using the same FP32 axis vectors uploaded to GPU.
      RomaAxis f32Axis{
          {axesGpu[a].uAndDu[0], axesGpu[a].uAndDu[1], axesGpu[a].uAndDu[2]},
          {axesGpu[a].vAndDv[0], axesGpu[a].vAndDv[1], axesGpu[a].vAndDv[2]},
          {axesGpu[a].wAndDw[0], axesGpu[a].wAndDw[1], axesGpu[a].wAndDw[2]},
          axesGpu[a].uAndDu[3],
          axesGpu[a].vAndDv[3],
          axesGpu[a].wAndDw[3],
      };
      const auto cpuCols = buildAxisPackedColumns(bom, f32Axis, true);
      for (std::size_t w = 0; w < axisWords; ++w) {
        const std::uint32_t x = cpuCols[w] ^ gpuWords[static_cast<std::size_t>(a) * axisWords + w];
        diffBits += static_cast<std::size_t>(std::popcount(x));
      }
    }
    // Expect near-zero (<= 0.0005%) boundary float tie-breaks across 33.5M voxels.
    INFO("ROMA-2Z resolution=" << n << " diffBits=" << diffBits);
    CHECK(diffBits <= static_cast<std::size_t>(n) * n * n * 16U / 200000U);
  }
}

TEST_CASE("Spec 0260 GPU R3: constant-field L0 and black-field World Probe invariants",
          "[vulkan][gpu][diffuse_gi][world_probe]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const auto shaders = buildShaderSetWithCompute(manifestRes.value());

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis World Probe invariants GPU test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  Device& gpu = *deviceRes.value();

  const CornellScene scene = makeCanonicalCornellScene();
  WorldProbeGridConfig cfg{};
  cfg.romaResolution = 64;
  ProbeWorldGiResources pw;
  REQUIRE(pw.prepare(gpu, shaders, {64, 48}, cfg, false, kDeferredGiBudget));

  const BomGrid bom(64, scene);
  const auto axes = generateStratifiedAxes(64, 20261220u, 1);
  const auto atlas = buildCornellSurfaceRadianceAtlas(scene, 32);
  const auto slots = buildCornellProbeSlots(scene, cfg);
  REQUIRE(pw.uploadInitialState(gpu, bom.packedWords(), packAxesGpu(axes), packCornellRectsGpu(scene),
                                atlas.packRgba16f(1.0), slots));

  auto runAndReadback = [&](float overrideVal, std::uint32_t lightVer) {
    pw.writeParams(makeCornellParamsGpu(scene, cfg, 1.0f, 0.0f, overrideVal, pw.frameIndex, lightVer));
    auto input = pw.makeFrameInput({});
    const std::size_t bytes = cfg.probeBufferBytes();
    auto readback = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
    auto cmd = gpu.createCommandList();
    REQUIRE((readback.isOk() && cmd.isOk()));

    RenderGraphBuilder g;
    const auto rRoma = g.declareResource("roma");
    const auto rPrev = g.declareResource("prev");
    const auto rCurr = g.declareResource("curr");
    const auto pUpd = g.declarePass("world_probe_update");
    g.reads(pUpd, rRoma, ResourceState::ComputeShaderRead);
    g.reads(pUpd, rPrev, ResourceState::ComputeShaderRead);
    g.writes(pUpd, rCurr, ResourceState::ComputeShaderWrite);
    g.setExecute(pUpd, [&](CommandList& c) {
      c.bindComputePipeline(input.worldProbeUpdatePipeline);
      c.bindComputeStorageBuffer(0, input.paramsBuffer);
      c.bindComputeStorageBuffer(1, input.axisBuffer);
      c.bindComputeStorageBuffer(2, input.romaBuffer);
      c.bindComputeStorageBuffer(3, *input.surfaceRectBuffer);
      c.bindComputeStorageBuffer(4, *input.surfaceAtlasBuffer);
      c.bindComputeStorageBuffer(5, input.prevProbeBuffer);
      c.bindComputeStorageBuffer(6, input.currProbeBuffer);
      c.dispatch(input.probeSlotCount, 1U, 1U);
    });
    const auto pCopy = g.declarePass("copy");
    g.reads(pCopy, rCurr, ResourceState::TransferSource);
    g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(input.currProbeBuffer, *readback.value(), bytes); });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0),
              .incomingState = input.romaIncoming,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = &input.romaBuffer},
             {.resource = compiled.value().resourceAt(1),
              .incomingState = input.prevProbeIncoming,
              .buffer = &input.prevProbeBuffer},
             {.resource = compiled.value().resourceAt(2),
              .incomingState = input.currProbeIncoming,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = &input.currProbeBuffer}},
            *cmd.value());
    REQUIRE(gpu.submitCompute(std::move(cmd.value())).isOk());
    REQUIRE(gpu.waitIdle().isOk());
    pw.advanceFrame();

    std::vector<WorldProbeSlotGpu> out(cfg.totalSlots());
    std::memcpy(out.data(), readback.value()->mappedData(), bytes);
    return out;
  };

  constexpr float kL0 = 1.75f;
  const auto constSlots = runAndReadback(kL0, 1U);
  int activeChecked = 0;
  double maxRelErr = 0.0;
  for (std::size_t i = 0; i < constSlots.size(); ++i) {
    if ((std::bit_cast<std::uint32_t>(constSlots[i].posAndFlags[3]) & 1U) == 0U) continue;
    ++activeChecked;
    for (int t = 0; t < 36; ++t) {
      const float r = halfToFloat(static_cast<std::uint16_t>(constSlots[i].irradiance[t][0] & 0xFFFFU));
      const float g = halfToFloat(static_cast<std::uint16_t>(constSlots[i].irradiance[t][0] >> 16U));
      const float b = halfToFloat(static_cast<std::uint16_t>(constSlots[i].irradiance[t][1] & 0xFFFFU));
      const float a = halfToFloat(static_cast<std::uint16_t>(constSlots[i].irradiance[t][1] >> 16U));
      REQUIRE((std::isfinite(r) && std::isfinite(g) && std::isfinite(b) && std::isfinite(a)));
      CHECK(a == Catch::Approx(1.0f).margin(1e-2f));
      maxRelErr = std::max(maxRelErr, std::abs(r / kPi - kL0) / kL0);
      maxRelErr = std::max(maxRelErr, std::abs(g / kPi - kL0) / kL0);
      maxRelErr = std::max(maxRelErr, std::abs(b / kPi - kL0) / kL0);
    }
  }
  CHECK(activeChecked == 1144);
  CHECK(maxRelErr < 0.01);

  const auto blackSlots = runAndReadback(0.0f, 2U);
  for (std::size_t i = 0; i < blackSlots.size(); ++i) {
    if ((std::bit_cast<std::uint32_t>(blackSlots[i].posAndFlags[3]) & 1U) == 0U) continue;
    for (int t = 0; t < 36; ++t) {
      const float r = halfToFloat(static_cast<std::uint16_t>(blackSlots[i].irradiance[t][0] & 0xFFFFU));
      const float g = halfToFloat(static_cast<std::uint16_t>(blackSlots[i].irradiance[t][0] >> 16U));
      const float b = halfToFloat(static_cast<std::uint16_t>(blackSlots[i].irradiance[t][1] & 0xFFFFU));
      REQUIRE((r == 0.0f && g == 0.0f && b == 0.0f));
    }
  }
}

TEST_CASE("Spec 0260 GPU R1/R4/R5: Cornell Deferred World Probe GI, off-screen red bleed, light scaling, and budget",
          "[vulkan][gpu][diffuse_gi][cornell]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const auto shaders = buildShaderSetWithCompute(manifestRes.value());

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Cornell ProbeWorld GPU test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  Device& gpu = *deviceRes.value();

  // Budget refusal check (R5): 4 MiB < Cornell ProbeWorld footprint -> clean BudgetExceeded refusal.
  {
    ProbeWorldGiResources overBudget;
    CHECK_FALSE(overBudget.prepare(gpu, shaders, {1920, 1080}, WorldProbeGridConfig{}, false, 4ULL * 1024 * 1024));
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

  const auto readbackSpv = readSpirvFile(std::filesystem::path(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR) /
                                         "hdr_linear_readback.comp.spv");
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

  const CornellScene scene = makeCanonicalCornellScene();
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
  for (int i = 0; i < kCanonicalSurfaceCount; ++i) {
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

  constexpr Extent2D kExtent{96, 72};
  const double aspect = static_cast<double>(kExtent.width) / static_cast<double>(kExtent.height);
  auto offscreen = gpu.createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, RenderPath::Deferred, true);

  // R1 mutual exclusion check: Legacy allocates 0 B of ProbeWorld resources.
  {
    ViewCameraState camState{scene.camFront.viewMatrix(), scene.camFront.projectionMatrix(aspect), kIdentity,
                             {static_cast<float>(scene.camFront.eye.x), static_cast<float>(scene.camFront.eye.y),
                              static_cast<float>(scene.camFront.eye.z)}};
    ViewEffectsSettings legacyFx{};
    legacyFx.diffuseGiMode = DiffuseGiMode::Legacy;
    legacyFx.blackSkyBackground = true;
    const auto prepLegacy = pipeline.prepareLiveView(
        view, LiveViewPrepareInput{.extent = kExtent,
                                   .targetFormat = Format::Rgba8Unorm,
                                   .renderPathRequest = RenderPath::Deferred,
                                   .camera = camState,
                                   .effects = legacyFx,
                                   .drawItems = drawItems,
                                   .materialsAddedThisFrame = true,
                                   .sceneGeneration = 1,
                                   .cameraIdentity = 1});
    CHECK(prepLegacy.deferredActive);
    CHECK_FALSE(prepLegacy.deferredHasProbeWorldGi);
    CHECK(view.deferredLive.probeWorld.bytes == 0);
  }

  // Switch to ProbeWorld: legacy SSGI stays unallocated, ProbeWorld allocates cleanly under 26 MiB.
  ViewEffectsSettings pwFx{};
  pwFx.diffuseGiMode = DiffuseGiMode::ProbeWorld;
  pwFx.screenSpaceDiffuseGi = true;  // Must be mutually excluded by ProbeWorld.
  pwFx.blackSkyBackground = true;

  auto prepareAndRun = [&](const CornellCamera& cam, std::uint64_t camId, bool uploadScene, float lightScale,
                           std::uint32_t lightVer, WorldProbeDebugMode debugMode) {
    writeCameraUniform(*cameraBuf.value(), cam, aspect);
    ViewCameraState camState{cam.viewMatrix(), cam.projectionMatrix(aspect), kIdentity,
                             {static_cast<float>(cam.eye.x), static_cast<float>(cam.eye.y),
                              static_cast<float>(cam.eye.z)}};
    auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{.extent = kExtent,
                                                                    .targetFormat = Format::Rgba8Unorm,
                                                                    .renderPathRequest = RenderPath::Deferred,
                                                                    .camera = camState,
                                                                    .effects = pwFx,
                                                                    .drawItems = drawItems,
                                                                    .sceneGeneration = 1,
                                                                    .cameraIdentity = camId});
    REQUIRE(prep.deferredActive);
    REQUIRE(prep.deferredHasProbeWorldGi);
    CHECK(view.deferredLive.gi.bytes == 0);
    CHECK(view.deferredLive.gi.trace[0] == nullptr);
    CHECK(view.deferredLive.probeWorld.bytes > 0);
    CHECK(view.deferredLive.probeWorld.bytes <= kDeferredGiBudget);

    if (uploadScene) {
      const auto& cfg = view.deferredLive.probeWorld.config;
      const BomGrid bom(static_cast<int>(cfg.romaResolution), scene);
      const auto axes = generateStratifiedAxes(static_cast<int>(cfg.romaResolution), 20261220u, 1);
      const auto atlas = buildCornellSurfaceRadianceAtlas(scene, static_cast<int>(cfg.surfaceAtlasRes));
      const auto slots = buildCornellProbeSlots(scene, cfg);
      REQUIRE(view.deferredLive.probeWorld.uploadInitialState(
          gpu, bom.packedWords(), packAxesGpu(axes), packCornellRectsGpu(scene), atlas.packRgba16f(1.0), slots));
    }

    view.deferredLive.probeWorld.writeParams(makeCornellParamsGpu(
        scene, view.deferredLive.probeWorld.config, lightScale, 0.0f, -1.0f,
        view.deferredLive.probeWorld.frameIndex, lightVer));
    prep.probeWorldComposePush.debugMode = static_cast<std::uint32_t>(debugMode);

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
    return readbackLinearHdr(gpu, *rbPipe.value(), *view.deferredLive.probeWorld.composition, *matSampler.value(),
                             kExtent);
  };

  // Compute Spec 0257 analytical reference for exact pixel-to-surface masks and region-mean reference.
  const auto atlas32 = buildCornellSurfaceRadianceAtlas(scene, 32);
  const auto refFront = renderCornellSingleBounceReference(scene, scene.camFront, kExtent.width, kExtent.height, 256,
                                                           20261220u, &atlas32);
  const auto refOffscreen = renderCornellSingleBounceReference(scene, scene.camOffscreenRed, kExtent.width,
                                                               kExtent.height, 256, 20261221u, &atlas32);
  REQUIRE(refOffscreen.giRegionMeans.redWallPixels == 0);
  REQUIRE(refOffscreen.giRegionMeans.tallBoxRedPixels > 50);

  auto surfaceMean = [](const std::vector<std::array<float, 4>>& img, const std::vector<std::int32_t>& sids,
                        int targetSid) -> Vec3 {
    Vec3 sum{};
    int count = 0;
    for (std::size_t i = 0; i < img.size(); ++i) {
      if (sids[i] != targetSid) continue;
      REQUIRE((std::isfinite(img[i][0]) && std::isfinite(img[i][1]) && std::isfinite(img[i][2])));
      sum = sum + Vec3{img[i][0], img[i][1], img[i][2]};
      ++count;
    }
    return count > 0 ? sum * (1.0 / static_cast<double>(count)) : Vec3{};
  };

  const auto gpuFront1x = prepareAndRun(scene.camFront, 1, true, 1.0f, 1U, WorldProbeDebugMode::GiOnly);
  const auto gpuOff1x = prepareAndRun(scene.camOffscreenRed, 2, false, 1.0f, 1U, WorldProbeDebugMode::GiOnly);
  const auto gpuOff2x = prepareAndRun(scene.camOffscreenRed, 2, false, 2.0f, 2U, WorldProbeDebugMode::GiOnly);
  const auto gpuOff0x = prepareAndRun(scene.camOffscreenRed, 2, false, 0.0f, 3U, WorldProbeDebugMode::GiOnly);

  // Off-screen red wall still drives strong red color bleed on the tall white box.
  const Vec3 offRedFace1x = surfaceMean(gpuOff1x, refOffscreen.surfaceId, scene.tallBoxRedFacingId);
  const Vec3 offRedFace2x = surfaceMean(gpuOff2x, refOffscreen.surfaceId, scene.tallBoxRedFacingId);
  const Vec3 offRedFace0x = surfaceMean(gpuOff0x, refOffscreen.surfaceId, scene.tallBoxRedFacingId);
  CHECK(offRedFace1x.x > 0.015);
  CHECK(offRedFace1x.x > offRedFace1x.y * 1.5);
  CHECK(offRedFace1x.x > offRedFace1x.z * 1.5);

  // Light-step 2x linear scaling and light-off zero response.
  CHECK(offRedFace2x.x == Catch::Approx(2.0 * offRedFace1x.x).epsilon(0.02));
  CHECK(offRedFace2x.y == Catch::Approx(2.0 * offRedFace1x.y).epsilon(0.02));
  CHECK(offRedFace0x.x == 0.0);
  CHECK(offRedFace0x.y == 0.0);
  CHECK(offRedFace0x.z == 0.0);

  // Front view color bleed on green-facing short box + back wall & floor energy sanity vs Spec 0257 reference.
  const Vec3 frontGreenFace = surfaceMean(gpuFront1x, refFront.surfaceId, scene.shortBoxGreenFacingId);
  const Vec3 frontBackWall = surfaceMean(gpuFront1x, refFront.surfaceId, scene.backWallId);
  const Vec3 frontFloor = surfaceMean(gpuFront1x, refFront.surfaceId, scene.floorId);
  CHECK(frontGreenFace.y > frontGreenFace.x * 1.15);
  CHECK(frontBackWall.x > 0.008);
  CHECK(frontFloor.x > 0.005);

  // World-only view-independence: red-facing tall box mean in CamOffscreenRed vs CamFront (frozen axes/history).
  const Vec3 frontRedFace = surfaceMean(gpuFront1x, refFront.surfaceId, scene.tallBoxRedFacingId);
  CHECK(frontRedFace.x > frontRedFace.y * 1.5);
  // Quantitative energy bounds against Spec 0257 analytical 256-spp single-bounce reference.
  const double refOffRedR = refOffscreen.giRegionMeans.tallBoxRedFace.x;
  REQUIRE(refOffRedR > 0.02);
  CHECK(offRedFace1x.x > 0.4 * refOffRedR);
  CHECK(offRedFace1x.x < 1.8 * refOffRedR);

  // Final mode, Legacy toggle, resize, and clean teardown under Fatal VVL.
  static_cast<void>(prepareAndRun(scene.camOffscreenRed, 2, false, 1.0f, 4U, WorldProbeDebugMode::Final));
  {
    ViewCameraState camState{scene.camFront.viewMatrix(), scene.camFront.projectionMatrix(aspect), kIdentity,
                             {static_cast<float>(scene.camFront.eye.x), static_cast<float>(scene.camFront.eye.y),
                              static_cast<float>(scene.camFront.eye.z)}};
    ViewEffectsSettings backToLegacy{};
    backToLegacy.diffuseGiMode = DiffuseGiMode::Legacy;
    backToLegacy.blackSkyBackground = true;
    const auto prepLegacy2 = pipeline.prepareLiveView(
        view, LiveViewPrepareInput{.extent = kExtent,
                                   .targetFormat = Format::Rgba8Unorm,
                                   .renderPathRequest = RenderPath::Deferred,
                                   .camera = camState,
                                   .effects = backToLegacy,
                                   .drawItems = drawItems,
                                   .sceneGeneration = 1,
                                   .cameraIdentity = 3});
    CHECK(prepLegacy2.deferredActive);
    CHECK_FALSE(prepLegacy2.deferredHasProbeWorldGi);
    CHECK(view.deferredLive.probeWorld.bytes == 0);
  }
  constexpr Extent2D kResized{64, 48};
  pipeline.ensureLiveAttachments(view, kResized, false, RenderPath::Deferred, true);
  {
    ViewCameraState camState{scene.camOffscreenRed.viewMatrix(),
                             scene.camOffscreenRed.projectionMatrix(static_cast<double>(kResized.width) / kResized.height),
                             kIdentity,
                             {static_cast<float>(scene.camOffscreenRed.eye.x),
                              static_cast<float>(scene.camOffscreenRed.eye.y),
                              static_cast<float>(scene.camOffscreenRed.eye.z)}};
    const auto prepResized = pipeline.prepareLiveView(
        view, LiveViewPrepareInput{.extent = kResized,
                                   .targetFormat = Format::Rgba8Unorm,
                                   .renderPathRequest = RenderPath::Deferred,
                                   .camera = camState,
                                   .effects = pwFx,
                                   .drawItems = drawItems,
                                   .sceneGeneration = 1,
                                   .cameraIdentity = 4});
    CHECK(prepResized.deferredActive);
    CHECK(prepResized.deferredHasProbeWorldGi);
    CHECK(view.deferredLive.probeWorld.bytes <= kDeferredGiBudget);
  }
  view.retire();
  CHECK(view.deferredLive.probeWorld.bytes == 0);
}
