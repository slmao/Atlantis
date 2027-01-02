// Spec 0309 / ADR 0343: Fatal-VVL GPU verification of Hybrid Real-Time Specular GI (Wave 11A):
// 30 MiB 1080p budget, uniform furnace energy conservation (<2%), black-field zero, in-frustum SSR mirror
// reflection, off-screen ROMA-2Z BOM-DDA fallback reflection, closed-room sky IBL leak occlusion, roughness
// cutoff, camera translation stability, and standalone Deferred+Legacy+SpecularGi::Hybrid without Probe GI.

#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/environment_lighting.h>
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
constexpr float kPi = 3.14159265358979323846f;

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
  s.pbrIbl = loadPair("pbr_ibl", pbrLayout60());
  s.shadowCast = loadPair("shadow_cast", posOnly);
  s.outputTransformUnorm = loadPair("output_transform_unorm", fsLayout);
  s.outputTransformSrgb = loadPair("output_transform_srgb", fsLayout);
  s.cameraUniformBufferBytes = kCameraUniformBytes;
  return s;
}

std::uint32_t packOctNormal16(std::array<float, 3> n) noexcept {
  const float len = std::sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
  if (len <= 1e-6f) n = {0.0f, 1.0f, 0.0f};
  else n = {n[0] / len, n[1] / len, n[2] / len};
  const float l1 = std::abs(n[0]) + std::abs(n[1]) + std::abs(n[2]);
  float ox = n[0] / l1;
  float oy = n[1] / l1;
  if (n[2] < 0.0f) {
    const float sx = ox >= 0.0f ? 1.0f : -1.0f;
    const float sy = oy >= 0.0f ? 1.0f : -1.0f;
    const float tx = (1.0f - std::abs(oy)) * sx;
    const float ty = (1.0f - std::abs(ox)) * sy;
    ox = tx;
    oy = ty;
  }
  const auto enc = [](float v) noexcept -> std::uint32_t {
    return static_cast<std::uint32_t>(std::lround(std::clamp(v * 0.5f + 0.5f, 0.0f, 1.0f) * 65535.0f));
  };
  return (enc(ox) & 0xFFFFU) | ((enc(oy) & 0xFFFFU) << 16U);
}

std::uint32_t packRgb8Flags(std::array<float, 3> rgb, std::uint32_t flags) noexcept {
  const auto q = [](float v) noexcept -> std::uint32_t {
    return static_cast<std::uint32_t>(std::lround(std::clamp(v, 0.0f, 1.0f) * 255.0f));
  };
  return q(rgb[0]) | (q(rgb[1]) << 8U) | (q(rgb[2]) << 16U) | ((flags & 0xFFU) << 24U);
}

std::uint32_t packRgb9e5Cpu(std::array<float, 3> rgb) noexcept {
  const float r = std::clamp(std::max(rgb[0], 0.0f), 0.0f, 65408.0f);
  const float g = std::clamp(std::max(rgb[1], 0.0f), 0.0f, 65408.0f);
  const float b = std::clamp(std::max(rgb[2], 0.0f), 0.0f, 65408.0f);
  const float maxC = std::max({r, g, b});
  if (maxC <= 1e-7f) return 0U;
  int expShared = std::clamp(std::max(-16, static_cast<int>(std::floor(std::log2(maxC)))) + 16, 0, 31);
  float denom = std::exp2(static_cast<float>(expShared - 24));
  if (static_cast<int>(std::floor(maxC / denom + 0.5f)) == 512 && expShared < 31) {
    ++expShared;
    denom *= 2.0f;
  }
  const std::uint32_t rm = std::min<std::uint32_t>(static_cast<std::uint32_t>(std::floor(r / denom + 0.5f)), 511U);
  const std::uint32_t gm = std::min<std::uint32_t>(static_cast<std::uint32_t>(std::floor(g / denom + 0.5f)), 511U);
  const std::uint32_t bm = std::min<std::uint32_t>(static_cast<std::uint32_t>(std::floor(b / denom + 0.5f)), 511U);
  return rm | (gm << 9U) | (bm << 18U) | (static_cast<std::uint32_t>(expShared) << 27U);
}

std::vector<RomaAxisGpu> buildBoxProjectedAxes(std::uint32_t n, std::array<float, 3> center,
                                               std::array<float, 3> halfExtents) {
  std::vector<RomaAxisGpu> axes(16U);
  const float fn = static_cast<float>(n);
  const float goldenAngle = kPi * (3.0f - std::sqrt(5.0f));
  for (std::uint32_t i = 0; i < 16U; ++i) {
    const float z = (static_cast<float>(i) + 0.5f) / 16.0f;
    const float r = std::sqrt(std::max(0.0f, 1.0f - z * z));
    const float phi = static_cast<float>(i) * goldenAngle;
    const std::array<float, 3> w{r * std::cos(phi), z, r * std::sin(phi)};
    const std::array<float, 3> up = (std::abs(w[1]) < 0.9f) ? std::array<float, 3>{0, 1, 0} : std::array<float, 3>{1, 0, 0};
    auto cross = [](std::array<float, 3> a, std::array<float, 3> b) {
      return std::array<float, 3>{a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
    };
    auto norm = [](std::array<float, 3> v) {
      const float l = std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
      return std::array<float, 3>{v[0] / l, v[1] / l, v[2] / l};
    };
    const auto u = norm(cross(up, w));
    const auto v = norm(cross(w, u));
    auto projHalf = [&](std::array<float, 3> d) {
      return std::abs(d[0]) * halfExtents[0] + std::abs(d[1]) * halfExtents[1] + std::abs(d[2]) * halfExtents[2];
    };
    axes[i] = RomaAxisGpu{
        .uAndDu = {u[0], u[1], u[2], 2.0f * projHalf(u) / fn},
        .vAndDv = {v[0], v[1], v[2], 2.0f * projHalf(v) / fn},
        .wAndDw = {w[0], w[1], w[2], 2.0f * projHalf(w) / fn},
        .centerAndHalf = {center[0], center[1], center[2], std::max({halfExtents[0], halfExtents[1], halfExtents[2]})},
    };
  }
  return axes;
}

struct RoomBox {
  std::array<float, 3> bmin;
  std::array<float, 3> bmax;
  std::array<float, 3> normal;
  std::array<float, 3> albedo;
  std::array<float, 3> emissive{0.0f, 0.0f, 0.0f};
  std::uint32_t flags = 0U;
};

SceneSurfaceCacheUpload buildRoomSurfaceCache(const WorldProbeGridConfig& cfg, std::span<const RoomBox> slabs,
                                              std::uint64_t sceneGen = 1U, std::uint64_t uploadRev = 1U) {
  SceneSurfaceCacheUpload up{};
  up.config = cfg;
  up.sceneGeneration = sceneGen;
  up.uploadRevision = uploadRev;
  const std::uint32_t n = cfg.romaResolution;
  const std::uint32_t wpc = cfg.wordsPerColumn();
  const auto he = cfg.effectiveHalfExtents();
  const std::array<float, 3> vmin{cfg.volumeCenter[0] - he[0], cfg.volumeCenter[1] - he[1], cfg.volumeCenter[2] - he[2]};
  const std::array<float, 3> step{(2.0f * he[0]) / float(n), (2.0f * he[1]) / float(n), (2.0f * he[2]) / float(n)};

  up.bomWords.assign(std::size_t{n} * n * wpc, 0U);
  up.columnOffsets.assign(std::size_t{n} * n, 0U);
  std::vector<int> slabAt(std::size_t{n} * n * n, -1);

  for (int sIdx = 0; sIdx < static_cast<int>(slabs.size()); ++sIdx) {
    const auto& s = slabs[sIdx];
    const auto toCell = [&](int axis, float v) {
      return std::clamp(static_cast<int>(std::floor((v - vmin[axis]) / step[axis])), 0, static_cast<int>(n) - 1);
    };
    const int x0 = toCell(0, s.bmin[0]), x1 = toCell(0, s.bmax[0]);
    const int y0 = toCell(1, s.bmin[1]), y1 = toCell(1, s.bmax[1]);
    const int z0 = toCell(2, s.bmin[2]), z1 = toCell(2, s.bmax[2]);
    for (int y = y0; y <= y1; ++y) {
      for (int x = x0; x <= x1; ++x) {
        for (int z = z0; z <= z1; ++z) {
          const std::size_t col = std::size_t(y) * n + std::size_t(x);
          up.bomWords[col * wpc + std::size_t(z >> 5)] |= (1U << (z & 31));
          slabAt[(std::size_t(y) * n + std::size_t(x)) * n + std::size_t(z)] = sIdx;
        }
      }
    }
  }

  std::uint32_t running = 0U;
  for (std::uint32_t y = 0; y < n; ++y) {
    for (std::uint32_t x = 0; x < n; ++x) {
      const std::size_t col = std::size_t(y) * n + x;
      up.columnOffsets[col] = running;
      for (std::uint32_t z = 0; z < n; ++z) {
        const std::uint32_t word = up.bomWords[col * wpc + (z >> 5U)];
        if ((word & (1U << (z & 31U))) == 0U) continue;
        const auto& s = slabs[slabAt[(std::size_t(y) * n + x) * n + z]];
        up.surfaceStatic.push_back(SurfaceVoxelStaticGpu{
            .octNormal = packOctNormal16(s.normal),
            .albedoAndFlags = packRgb8Flags(s.albedo, s.flags),
            .emissiveRgb9e5 = packRgb9e5Cpu(s.emissive),
            .packedVoxelCoord = (x & 0xFFU) | ((y & 0xFFU) << 8U) | ((z & 0xFFU) << 16U),
        });
        ++running;
      }
    }
  }
  REQUIRE(running <= cfg.maxSurfaceRecords);

  up.axes = buildBoxProjectedAxes(n, cfg.volumeCenter, he);
  up.initialSlots.resize(cfg.totalSlots());
  for (std::uint32_t gz = 0; gz < cfg.gridDims[2]; ++gz) {
    for (std::uint32_t gy = 0; gy < cfg.gridDims[1]; ++gy) {
      for (std::uint32_t gx = 0; gx < cfg.gridDims[0]; ++gx) {
        const std::uint32_t idx = gx + cfg.gridDims[0] * (gy + cfg.gridDims[1] * gz);
        const float wx = cfg.gridOrigin[0] + float(gx) * cfg.spacing;
        const float wy = cfg.gridOrigin[1] + float(gy) * cfg.spacing;
        const float wz = cfg.gridOrigin[2] + float(gz) * cfg.spacing;
        up.initialSlots[idx].posAndFlags = {wx, wy, wz, std::bit_cast<float>(1U)};
      }
    }
  }
  return up;
}

Mesh buildQuadMesh(Device& device, Vec3 p0, Vec3 p1, Vec3 p2, Vec3 p3, Vec3 normal, Vec3 tangent) {
  std::array<MeshVertex60, 4> v{};
  const std::array<Vec3, 4> pts{p0, p1, p2, p3};
  const std::array<std::array<float, 2>, 4> uvs{{{0, 0}, {1, 0}, {1, 1}, {0, 1}}};
  for (std::size_t i = 0; i < 4; ++i) {
    v[i] = MeshVertex60{{float(pts[i].x), float(pts[i].y), float(pts[i].z)},
                        {1, 1, 1},
                        {uvs[i][0], uvs[i][1]},
                        {float(normal.x), float(normal.y), float(normal.z)},
                        {float(tangent.x), float(tangent.y), float(tangent.z), 1.0f}};
  }
  const std::array<std::uint16_t, 6> idx{0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(v)});
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(idx), .indexType = IndexType::Uint16});
  REQUIRE((vb.isOk() && ib.isOk()));
  std::memcpy(vb.value()->mappedData(), v.data(), sizeof(v));
  std::memcpy(ib.value()->mappedData(), idx.data(), sizeof(idx));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6U, {0, 0, 0}, MeshLocalBounds{{-6, -4, -6}, {6, 4, 6}});
}

std::unique_ptr<SampledTexture> uploadSolid2d(Device& device, std::array<std::uint8_t, 4> px,
                                              SampledTextureFormat fmt = SampledTextureFormat::Rgba8Srgb) {
  auto tex = device.createSampledTexture({.extent = {1, 1}, .format = fmt, .mipLevelCount = 1});
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 4U});
  auto cmd = device.createCommandList();
  REQUIRE((tex.isOk() && staging.isOk() && cmd.isOk()));
  std::memcpy(staging.value()->mappedData(), px.data(), 4U);
  RenderGraphBuilder g;
  const auto r = g.declareResource("solid_2d");
  const auto p = g.declarePass("upload_2d");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) { c.copyBufferToTexture(*staging.value(), *tex.value()); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .sampledTexture = tex.value().get(),
            .finalState = ResourceState::ShaderRead}},
          *cmd.value());
  REQUIRE((device.submitCompute(std::move(cmd.value())).isOk() && device.waitIdle().isOk()));
  return std::move(tex.value());
}

std::unique_ptr<SampledTexture> uploadSolidCube(Device& device, std::array<std::uint8_t, 4> px) {
  auto tex = device.createSampledTexture({.extent = {1, 1},
                                          .format = SampledTextureFormat::Rgba8Unorm,
                                          .dimension = SampledTextureDimension::TextureCube,
                                          .mipLevelCount = 1});
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 24U});
  auto cmd = device.createCommandList();
  REQUIRE((tex.isOk() && staging.isOk() && cmd.isOk()));
  auto* dst = static_cast<std::uint8_t*>(staging.value()->mappedData());
  for (std::size_t layer = 0; layer < 6U; ++layer) {
    std::memcpy(dst + layer * 4U, px.data(), 4U);
  }
  RenderGraphBuilder g;
  const auto r = g.declareResource("solid_cube");
  const auto p = g.declarePass("upload_cube");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) {
    std::array<SampledTextureUploadRegion, 6> regions{};
    for (std::uint32_t layer = 0; layer < 6U; ++layer) {
      regions[layer] = {.bufferOffsetBytes = std::size_t{layer} * 4U, .mipLevel = 0, .arrayLayer = layer, .extent = {1, 1}};
    }
    c.copyBufferToTexture(*staging.value(), *tex.value(), regions);
  });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .sampledTexture = tex.value().get(),
            .finalState = ResourceState::ShaderRead}},
          *cmd.value());
  REQUIRE((device.submitCompute(std::move(cmd.value())).isOk() && device.waitIdle().isOk()));
  return std::move(tex.value());
}

void writeCameraNoLights(Buffer& cameraBuf, const CornellCamera& cam, double aspect) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  const auto view = cam.viewMatrix();
  const auto proj = cam.projectionMatrix(aspect);
  const std::array<float, 3> eye{float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)};
  std::memcpy(dst + 0, view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  std::memcpy(dst + 2224, eye.data(), 12);
}

std::array<float, 16> cameraWorldFromView(const std::array<float, 16>& view, Vec3 eye) noexcept {
  return {view[0], view[4], view[8], 0.0f, view[1], view[5], view[9], 0.0f,
          view[2], view[6], view[10], 0.0f, float(eye.x), float(eye.y), float(eye.z), 1.0f};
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
  REQUIRE((device.submitCompute(std::move(cmd.value())).isOk() && device.waitIdle().isOk()));
  std::vector<std::array<float, 4>> out(count);
  std::memcpy(out.data(), readback.value()->mappedData(), bytes);
  return out;
}

std::array<float, 3> regionMean(const std::vector<std::array<float, 4>>& img, Extent2D ext,
                                int x0, int y0, int x1, int y1) {
  double r = 0, g = 0, b = 0;
  int n = 0;
  for (int y = y0; y < y1; ++y) {
    for (int x = x0; x < x1; ++x) {
      const auto& p = img[std::size_t(y) * ext.width + std::size_t(x)];
      REQUIRE((std::isfinite(p[0]) && std::isfinite(p[1]) && std::isfinite(p[2])));
      r += p[0];
      g += p[1];
      b += p[2];
      ++n;
    }
  }
  REQUIRE(n > 0);
  return {float(r / n), float(g / n), float(b / n)};
}

}  // namespace

TEST_CASE("Spec 0309 GPU R1-R5: Hybrid Specular GI budget, furnace, SSR, ROMA fallback, IBL occlusion & standalone",
          "[vulkan_backend][specular_gi][diffuse_gi][gpu]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const RenderPipelineShaderSet shaders = buildShaderSet(manifestRes.value());

  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Specular GI GPU test", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

  // 1. R1 budget & refusal guards (1080p ~27.69 MiB <= 30 MiB; clean soft refusals).
  {
    SpecularGiResources sg;
    REQUIRE(sg.prepare(gpu, shaders, {1920, 1080}, kDeferredSpecularGiBudget));
    CHECK(sg.ready());
    CHECK(sg.halfExtent.width == 960U);
    CHECK(sg.halfExtent.height == 540U);
    CHECK(sg.bytes <= kDeferredSpecularGiBudget);
    sg.retire();

    SpecularGiResources tight;
    CHECK_FALSE(tight.prepare(gpu, shaders, {1920, 1080}, 4ULL * 1024ULL * 1024ULL));
    CHECK_FALSE(tight.ready());
    CHECK(tight.bytes == 0U);
    CHECK(tight.refusal == "specular-gi-budget");

    SpecularGiResources zero;
    CHECK_FALSE(zero.prepare(gpu, shaders, {0, 0}, kDeferredSpecularGiBudget));
    CHECK(zero.refusal == "specular-gi-extent");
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

  constexpr Extent2D kExt{160, 128};
  const auto cfg = WorldProbeGridConfig::bistroLocal96();
  auto whiteTex = uploadSolid2d(gpu, {255, 255, 255, 255});
  auto blackTex = uploadSolid2d(gpu, {0, 0, 0, 255});
  auto dfgTex = uploadSolid2d(gpu, {250, 5, 0, 255}, SampledTextureFormat::Rgba8Unorm);
  auto blueSkyCube = uploadSolidCube(gpu, {13, 64, 255, 255});
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  auto envSampler = gpu.createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  REQUIRE((matSampler.isOk() && envSampler.isOk()));
  const EnvironmentLighting blueEnv{*blueSkyCube, *envSampler.value(), *dfgTex, *envSampler.value()};

  auto makeMat = [&](std::array<float, 3> albedo, float metallic, float roughness, std::array<float, 3> emissive,
                     bool withIbl) {
    const auto& blob = withIbl ? shaders.pbrIbl : shaders.pbrDirectLit;
    auto p = gpu.createPipeline({
        .vertexShader = {blob.vertexSpirv.data(), blob.vertexSpirv.size()},
        .fragmentShader = {blob.fragmentSpirv.data(), blob.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = withIbl ? 5U : 3U,
    });
    REQUIRE(p.isOk());
    return Material(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                    matSampler.value().get(), {albedo[0], albedo[1], albedo[2], 1.0f}, metallic, roughness,
                    withIbl ? MaterialEnvironmentBinding::Ibl : MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f,
                    {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f, emissive, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());
  };

  Material mirrorMat = makeMat({1.0f, 1.0f, 1.0f}, 1.0f, 0.04f, {0.0f, 0.0f, 0.0f}, false);
  Material glossyMidMat = makeMat({1.0f, 1.0f, 1.0f}, 1.0f, 0.35f, {0.0f, 0.0f, 0.0f}, false);
  Material mirrorIblMat = makeMat({1.0f, 1.0f, 1.0f}, 1.0f, 0.04f, {0.0f, 0.0f, 0.0f}, true);
  Material roughMat = makeMat({0.8f, 0.8f, 0.8f}, 0.0f, 0.85f, {0.0f, 0.0f, 0.0f}, false);
  Material redEmissiveMat = makeMat({0.9f, 0.05f, 0.05f}, 0.0f, 0.90f, {4.0f, 0.04f, 0.04f}, false);

  // Room geometry: floor at y=-2, vertical back wall at z=-3 (red emissive or mirror depending on sub-test).
  Mesh floorMesh = buildQuadMesh(gpu, {-3, -2, 3}, {3, -2, 3}, {3, -2, -3}, {-3, -2, -3}, {0, 1, 0}, {1, 0, 0});
  Mesh backMesh = buildQuadMesh(gpu, {-3, -2, -3}, {3, -2, -3}, {3, 2, -3}, {-3, 2, -3}, {0, 0, 1}, {1, 0, 0});

  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> drawsSsr = {
      {.mesh = &floorMesh, .material = &mirrorMat, .objectToWorld = idMat},
      {.mesh = &backMesh, .material = &redEmissiveMat, .objectToWorld = idMat},
  };
  std::vector<DrawItem> drawsMirrorBack = {
      {.mesh = &backMesh, .material = &mirrorMat, .objectToWorld = idMat},
  };
  std::vector<DrawItem> drawsGlossyMidBack = {
      {.mesh = &backMesh, .material = &glossyMidMat, .objectToWorld = idMat},
  };
  std::vector<DrawItem> drawsMirrorBackIbl = {
      {.mesh = &backMesh, .material = &mirrorIblMat, .objectToWorld = idMat},
  };
  std::vector<DrawItem> drawsRoughBack = {
      {.mesh = &backMesh, .material = &roughMat, .objectToWorld = idMat},
  };

  // Surface cache A: green emissive wall BEHIND camera at z=+3 (off-screen to camFront).
  const std::array<RoomBox, 3> slabsGreenBehind{{
      {.bmin = {-3.2f, -2.2f, -3.2f}, .bmax = {3.2f, -1.95f, 3.2f}, .normal = {0, 1, 0}, .albedo = {0.7f, 0.7f, 0.7f}},
      {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.9f, 0.05f, 0.05f}},
      {.bmin = {-3.2f, -2.0f, 2.95f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {0, 0, -1},
       .albedo = {0.05f, 0.9f, 0.05f}, .emissive = {0.04f, 4.0f, 0.04f}, .flags = 1U},
  }};
  // Surface cache B: completely closed dark room (behind-camera wall is dark unlit black -> blocks bright blue sky).
  const std::array<RoomBox, 6> slabsDarkClosed{{
      {.bmin = {-3.2f, -2.2f, -3.2f}, .bmax = {3.2f, -1.95f, 3.2f}, .normal = {0, 1, 0}, .albedo = {0.05f, 0.05f, 0.05f}},
      {.bmin = {-3.2f, 1.95f, -3.2f}, .bmax = {3.2f, 2.2f, 3.2f}, .normal = {0, -1, 0}, .albedo = {0.05f, 0.05f, 0.05f}},
      {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.05f, 0.05f, 0.05f}},
      {.bmin = {-3.2f, -2.0f, 2.95f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {0, 0, -1}, .albedo = {0.05f, 0.05f, 0.05f}, .flags = 1U},
      {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {-2.95f, 2.0f, 3.2f}, .normal = {1, 0, 0}, .albedo = {0.05f, 0.05f, 0.05f}},
      {.bmin = {2.95f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {-1, 0, 0}, .albedo = {0.05f, 0.05f, 0.05f}},
  }};
  const auto uploadGreenBehind = buildRoomSurfaceCache(cfg, slabsGreenBehind, 1U, 1U);
  const auto uploadDarkClosed = buildRoomSurfaceCache(cfg, slabsDarkClosed, 2U, 2U);

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));

  const double aspect = double(kExt.width) / double(kExt.height);
  const CornellCamera camFloorSsr{{0.0, 0.3, 2.2}, {0.0, -1.2, -3.0}, {0, 1, 0}, 1.04719755};
  const CornellCamera camFrontWall{{0.0, 0.0, 1.5}, {0.0, 0.0, -3.0}, {0, 1, 0}, 1.04719755};

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);

  auto runFrames = [&](const SceneSurfaceCacheUpload* upload, std::vector<DrawItem>& draws, const CornellCamera& cam,
                       std::uint64_t sceneGen, int count, DiffuseGiMode diffMode, SpecularGiMode specMode,
                       SpecularGiDebugMode specDebug, const EnvironmentLighting* env,
                       float specConstOverride = -1.0f, bool translateCamera = false,
                       GiQualityTier giTier = GiQualityTier::High, bool materialsAdded = true,
                       std::span<const AreaLightGpu> areaLights = {}) {
    HdrColorTarget* lastFinalHdr = nullptr;
    for (int f = 0; f < count; ++f) {
      CornellCamera frameCam = cam;
      if (translateCamera) {
        const double dx = 0.08 * double(f);
        frameCam.eye.x += dx;
        frameCam.target.x += dx;
      }
      const auto viewM = frameCam.viewMatrix();
      const auto projM = frameCam.projectionMatrix(aspect);
      const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, frameCam.eye),
                                     {float(frameCam.eye.x), float(frameCam.eye.y), float(frameCam.eye.z)}};
      writeCameraNoLights(*camBuf.value(), frameCam, aspect);

      ViewEffectsSettings fx{};
      fx.diffuseGiMode = diffMode;
      fx.specularGiMode = specMode;
      fx.giQualityTier = giTier;
      fx.blackSkyBackground = (env == nullptr);
      auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                     .extent = kExt,
                                                     .targetFormat = Format::Rgba8Unorm,
                                                     .renderPathRequest = RenderPath::Deferred,
                                                     .camera = camState,
                                                     .effects = fx,
                                                     .hasEnvironment = (env != nullptr),
                                                     .drawItems = draws,
                                                     .materialsAddedThisFrame = (materialsAdded && f == 0),
                                                     .sceneGeneration = sceneGen,
                                                     .cameraIdentity = 1,
                                                     .diffuseGiSurfaceCache = upload,
                                                     .diffuseGiAreaLights = areaLights,
                                                 });
      REQUIRE(prep.deferredActive);
      if (specMode == SpecularGiMode::Hybrid) {
        REQUIRE(prep.deferredHasSpecularGi);
        prep.specularGiDebugMode = specDebug;
        if (specConstOverride >= 0.0f) {
          auto& sg = view.deferredLive.specularGi;
          const bool hasWorld = prep.deferredHasProbeWorldGi && view.deferredLive.probeWorld.useSurfaceCache;
          sg.writeParams(sg.makeParams(viewM, projM, {}, camState.worldPosition, 1.0f, hasWorld, false,
                                       env != nullptr, false, false, specConstOverride));
        }
      }

      auto target = offscreen.value()->acquireTarget();
      auto cmd = gpu.createCommandList();
      REQUIRE((target.isOk() && cmd.isOk()));
      const auto endStates = pipeline.recordLiveView(
          view, prep, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *outPipePtr,
              .drawItems = draws,
              .shadowCasterDrawItems = draws,
              .environmentLighting = env,
              .finalColorState = ResourceState::TransferSource,
              .blackSkyBackground = (env == nullptr),
          });
      lastFinalHdr = endStates.finalHdrColor;
      REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      pipeline.commitLiveView(view, prep, true);
    }
    REQUIRE(lastFinalHdr != nullptr);
    return readbackLinearHdr(gpu, *rbPipe.value(), *lastFinalHdr, *view.deferredLive.sampler, kExt);
  };

  // 2. Uniform furnace L0=1.75 energy conservation (<2%) & black-field strict zero.
  {
    const auto furnace = runFrames(&uploadGreenBehind, drawsMirrorBack, camFrontWall, 1U, 2, DiffuseGiMode::ProbeSurfel,
                                   SpecularGiMode::Hybrid, SpecularGiDebugMode::SpecularGiOnly, nullptr, 1.75f);
    const auto meanF = regionMean(furnace, kExt, 50, 40, 110, 88);
    CHECK(std::abs(meanF[0] - 1.75f) / 1.75f < 0.02f);
    CHECK(std::abs(meanF[1] - 1.75f) / 1.75f < 0.02f);
    CHECK(std::abs(meanF[2] - 1.75f) / 1.75f < 0.02f);

    const auto black = runFrames(&uploadGreenBehind, drawsMirrorBack, camFrontWall, 1U, 2, DiffuseGiMode::ProbeSurfel,
                                 SpecularGiMode::Hybrid, SpecularGiDebugMode::SpecularGiOnly, nullptr, 0.0f);
    const auto meanB = regionMean(black, kExt, 50, 40, 110, 88);
    CHECK(meanB[0] <= 1e-4f);
    CHECK(meanB[1] <= 1e-4f);
    CHECK(meanB[2] <= 1e-4f);
  }

  // 3. In-frustum SSR mirror reflection (mirror floor reflecting visible red back wall).
  {
    const auto ssrRad = runFrames(&uploadGreenBehind, drawsSsr, camFloorSsr, 1U, 3, DiffuseGiMode::ProbeSurfel,
                                  SpecularGiMode::Hybrid, SpecularGiDebugMode::SpecularGiOnly, nullptr);
    const auto meanFloor = regionMean(ssrRad, kExt, 55, 88, 105, 116);
    CHECK(meanFloor[0] > 1.0f);
    CHECK(meanFloor[0] > 5.0f * meanFloor[1]);
    CHECK(meanFloor[0] > 5.0f * meanFloor[2]);

    const auto ssrSrc = runFrames(&uploadGreenBehind, drawsSsr, camFloorSsr, 1U, 2, DiffuseGiMode::ProbeSurfel,
                                  SpecularGiMode::Hybrid, SpecularGiDebugMode::HitSource, nullptr);
    const auto meanSrc = regionMean(ssrSrc, kExt, 55, 88, 105, 116);
    CHECK(meanSrc[1] > 0.6f);  // SSR green
    CHECK(meanSrc[1] > meanSrc[0] * 2.0f);
    CHECK(meanSrc[1] > meanSrc[2] * 2.0f);
  }

  // 4. Off-screen ROMA-2Z BOM-DDA fallback reflection (front mirror reflecting green wall BEHIND camera).
  {
    const auto romaRad = runFrames(&uploadGreenBehind, drawsMirrorBack, camFrontWall, 1U, 4, DiffuseGiMode::ProbeSurfel,
                                   SpecularGiMode::Hybrid, SpecularGiDebugMode::SpecularGiOnly, nullptr);
    const auto meanWall = regionMean(romaRad, kExt, 50, 40, 110, 88);
    CHECK(meanWall[1] > 1.0f);
    CHECK(meanWall[1] > 5.0f * meanWall[0]);
    CHECK(meanWall[1] > 5.0f * meanWall[2]);

    const auto romaSrc = runFrames(&uploadGreenBehind, drawsMirrorBack, camFrontWall, 1U, 2, DiffuseGiMode::ProbeSurfel,
                                   SpecularGiMode::Hybrid, SpecularGiDebugMode::HitSource, nullptr);
    const auto meanSrc = regionMean(romaSrc, kExt, 50, 40, 110, 88);
    CHECK(meanSrc[1] > 0.55f);  // ROMA cyan (0.10, 0.82, 0.98)
    CHECK(meanSrc[2] > 0.65f);
    CHECK(meanSrc[0] < 0.25f);
  }

  // 5. Closed-room sky IBL leak occlusion (bright blue sky cubemap occluded on indoor mirror).
  {
    const auto leaky = runFrames(&uploadDarkClosed, drawsMirrorBackIbl, camFrontWall, 2U, 2, DiffuseGiMode::ProbeSurfel,
                                 SpecularGiMode::Off, SpecularGiDebugMode::Final, &blueEnv);
    const auto meanLeaky = regionMean(leaky, kExt, 50, 40, 110, 88);
    CHECK(meanLeaky[2] > 0.80f);  // Unoccluded sky cubemap leaks blue on mirror

    const auto occluded = runFrames(&uploadDarkClosed, drawsMirrorBackIbl, camFrontWall, 2U, 3,
                                    DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid, SpecularGiDebugMode::Final,
                                    &blueEnv);
    const auto meanOcc = regionMean(occluded, kExt, 50, 40, 110, 88);
    CHECK(meanOcc[2] < 0.15f);    // Closed-room ROMA hit blocks sky IBL leak (>80% reduction)
    CHECK(meanOcc[2] < meanLeaky[2] * 0.20f);
  }

  // 6. Roughness cutoff (roughness 0.85 -> weight 0) & multi-frame camera translation stability.
  {
    const auto roughW = runFrames(&uploadGreenBehind, drawsRoughBack, camFrontWall, 1U, 2, DiffuseGiMode::ProbeSurfel,
                                  SpecularGiMode::Hybrid, SpecularGiDebugMode::SpecularWeight, nullptr);
    const auto meanW = regionMean(roughW, kExt, 50, 40, 110, 88);
    CHECK(meanW[0] <= 1e-3f);

    const auto moved = runFrames(&uploadGreenBehind, drawsMirrorBack, camFrontWall, 1U, 6, DiffuseGiMode::ProbeSurfel,
                                 SpecularGiMode::Hybrid, SpecularGiDebugMode::Final, nullptr, -1.0f, true);
    const auto meanMoved = regionMean(moved, kExt, 50, 40, 110, 88);
    CHECK(meanMoved[1] > 0.5f);
  }

  // 7. Standalone Deferred + Legacy + SpecularGi::Hybrid (no Probe GI / surface cache; pure SSR + dummy SSBOs).
  {
    const auto legacySsr = runFrames(nullptr, drawsSsr, camFloorSsr, 3U, 3, DiffuseGiMode::Legacy,
                                     SpecularGiMode::Hybrid, SpecularGiDebugMode::SpecularGiOnly, nullptr);
    const auto meanFloor = regionMean(legacySsr, kExt, 55, 88, 105, 116);
    CHECK(meanFloor[0] > 1.0f);
    CHECK(meanFloor[0] > 5.0f * meanFloor[1]);
    CHECK(meanFloor[0] > 5.0f * meanFloor[2]);
  }

  // 8. Continuous per-ray BOM-DDA off-screen mirror accuracy (no 16-axis ROMA Voronoi snapping):
  // Split behind-camera wall into left-red (x < 0) and right-green (x >= 0); narrow +/-7.5 deg reflection rays
  // across the mirror center must resolve symmetrically to red on the left and green on the right.
  {
    const std::array<RoomBox, 4> slabsSplitBehind{{
        {.bmin = {-3.2f, -2.2f, -3.2f}, .bmax = {3.2f, -1.95f, 3.2f}, .normal = {0, 1, 0}, .albedo = {0.7f, 0.7f, 0.7f}},
        {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.5f, 0.5f, 0.5f}},
        {.bmin = {-3.2f, -2.0f, 2.95f}, .bmax = {-0.05f, 2.0f, 3.2f}, .normal = {0, 0, -1},
         .albedo = {0.9f, 0.05f, 0.05f}, .emissive = {4.0f, 0.04f, 0.04f}, .flags = 1U},
        {.bmin = {0.05f, -2.0f, 2.95f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {0, 0, -1},
         .albedo = {0.05f, 0.9f, 0.05f}, .emissive = {0.04f, 4.0f, 0.04f}, .flags = 1U},
    }};
    const auto uploadSplit = buildRoomSurfaceCache(cfg, slabsSplitBehind, 4U, 4U);
    const auto splitRad = runFrames(&uploadSplit, drawsMirrorBack, camFrontWall, 4U, 4, DiffuseGiMode::ProbeSurfel,
                                    SpecularGiMode::Hybrid, SpecularGiDebugMode::SpecularGiOnly, nullptr);
    const auto meanLeft = regionMean(splitRad, kExt, 56, 48, 70, 80);
    const auto meanRight = regionMean(splitRad, kExt, 90, 48, 104, 80);
    CHECK(meanLeft[0] > 1.0f);
    CHECK(meanLeft[0] > 3.0f * meanLeft[1]);
    CHECK(meanRight[1] > 1.0f);
    CHECK(meanRight[1] > 3.0f * meanRight[0]);

    // 9. Virtual-hit temporal reprojection regression: on a static camera looking at a mirror reflecting
    // behind the camera (+Z), virtual reflection point lies along -worldV so history age accumulates cleanly (>= 4).
    auto& sg = view.deferredLive.specularGi;
    auto& latestHist = *sg.historyBuffers[1U - sg.next];
    auto stageHist = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = latestHist.sizeBytes()});
    REQUIRE(stageHist.isOk());
    {
      auto cmd = gpu.createCommandList();
      REQUIRE(cmd.isOk());
      RenderGraphBuilder g;
      const auto rSrc = g.declareResource("spec_hist_src");
      const auto p = g.declarePass("spec_hist_readback");
      g.reads(p, rSrc, ResourceState::TransferSource);
      g.setExecute(p, [&](CommandList& c) { c.copyBuffer(latestHist, *stageHist.value(), latestHist.sizeBytes()); });
      const auto comp = g.compile();
      REQUIRE(comp.isOk());
      const std::vector<ResourceBinding> b = {
          {.resource = comp.value().resourceAt(0),
           .incomingState = ResourceState::ComputeShaderRead,
           .finalState = ResourceState::ComputeShaderRead,
           .buffer = &latestHist},
      };
      execute(comp.value(), b, *cmd.value());
      REQUIRE((gpu.submitCompute(std::move(cmd.value())).isOk() && gpu.waitIdle().isOk()));
    }
    const auto* rawHist = static_cast<const std::uint32_t*>(stageHist.value()->mappedData());
    const std::uint32_t hw = sg.halfExtent.width;
    const std::uint32_t hh = sg.halfExtent.height;
    std::uint32_t ageSum = 0U, ageCount = 0U;
    for (std::uint32_t y = hh / 3U; y < (2U * hh) / 3U; ++y) {
      for (std::uint32_t x = hw / 3U; x < (2U * hw) / 3U; ++x) {
        const std::uint32_t w1 = rawHist[(y * hw + x) * 2U + 1U];
        const std::uint32_t age = (w1 >> 24U) & 0x3FU;
        ageSum += age;
        ++ageCount;
      }
    }
    REQUIRE(ageCount > 0U);
    CHECK(static_cast<double>(ageSum) / static_cast<double>(ageCount) >= 3.5);
  }

  // 10. Spec 0335 R1/R2: Mid-roughness (0.35) SVGF 2-pass variance-guided denoiser spatial smoothness + bilinear
  // camera-pan stability + pair-packed fp16 variance buffer validity.
  {
    const auto glossyRad = runFrames(&uploadGreenBehind, drawsGlossyMidBack, camFrontWall, 5U, 6,
                                     DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                                     SpecularGiDebugMode::SpecularGiOnly, nullptr, -1.0f, true);
    const auto meanG = regionMean(glossyRad, kExt, 50, 40, 110, 88);
    CHECK(meanG[1] > 0.65f);
    CHECK(meanG[1] > 3.0f * meanG[0]);
    double sumL = 0.0, sumL2 = 0.0;
    int cnt = 0;
    for (int y = 44; y < 84; ++y) {
      for (int x = 54; x < 106; ++x) {
        const auto& p = glossyRad[std::size_t(y) * kExt.width + std::size_t(x)];
        const double l = 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
        sumL += l;
        sumL2 += l * l;
        ++cnt;
      }
    }
    const double meanL = sumL / double(cnt);
    const double stdL = std::sqrt(std::max(sumL2 / double(cnt) - meanL * meanL, 0.0));
    CHECK(stdL / std::max(meanL, 1e-4) < 0.16);
  }

  // 11. Spec 0335 R3: Runtime emissive surface-cache revision bump (same sceneGeneration, green -> red wall)
  // pulses SpecularGi dynamicLightingFramesLeft -> glossy reflector flips from green to red within <= 6 frames!
  {
    const auto uploadGreenRev1 = buildRoomSurfaceCache(cfg, slabsGreenBehind, 6U, 10U);
    std::array<RoomBox, 3> slabsRedBehind = slabsGreenBehind;
    slabsRedBehind[2].albedo = {0.9f, 0.05f, 0.05f};
    slabsRedBehind[2].emissive = {4.0f, 0.04f, 0.04f};
    const auto uploadRedRev2 = buildRoomSurfaceCache(cfg, slabsRedBehind, 6U, 11U);

    const auto beforeFlip = runFrames(&uploadGreenRev1, drawsGlossyMidBack, camFrontWall, 6U, 6,
                                      DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                                      SpecularGiDebugMode::SpecularGiOnly, nullptr);
    const auto meanBefore = regionMean(beforeFlip, kExt, 50, 40, 110, 88);
    CHECK(meanBefore[1] > 2.5f * meanBefore[0]);

    const auto afterFlip = runFrames(&uploadRedRev2, drawsGlossyMidBack, camFrontWall, 6U, 6,
                                     DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                                     SpecularGiDebugMode::SpecularGiOnly, nullptr);
    const auto meanAfter = regionMean(afterFlip, kExt, 50, 40, 110, 88);
    CHECK(meanAfter[0] > 0.75f);
    CHECK(meanAfter[0] > 2.0f * meanAfter[1]);
  }

  // 12. Spec 0338 R1/R2: Medium tier (quarter-res 1-pass Specular GI + 16K Surfel) vs High & Low Near-only VRAM/output.
  {
    auto uploadWithFar = buildRoomSurfaceCache(cfg, slabsGreenBehind, 7U, 20U);
    const auto farCfg = WorldProbeGridConfig::bistroFar64();
    uploadWithFar.farCascade =
        std::make_shared<SceneSurfaceCacheUpload>(buildRoomSurfaceCache(farCfg, slabsGreenBehind, 7U, 21U));

    const auto highRad = runFrames(&uploadWithFar, drawsGlossyMidBack, camFrontWall, 7U, 4,
                                   DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                                   SpecularGiDebugMode::SpecularGiOnly, nullptr, -1.0f, false, GiQualityTier::High);
    const std::uint64_t highDiffBytes = view.deferredLive.probeWorld.bytes;
    const std::uint64_t highSpecBytes = view.deferredLive.specularGi.bytes;
    CHECK(view.deferredLive.probeWorld.farCascadeEnabled);
    CHECK(view.deferredLive.probeWorld.surfelMaxCount == 32768U);
    CHECK(view.deferredLive.specularGi.resolutionDivisor == 2U);
    CHECK(view.deferredLive.specularGi.twoPassFilter);

    const auto medRad = runFrames(&uploadWithFar, drawsGlossyMidBack, camFrontWall, 7U, 6,
                                  DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                                  SpecularGiDebugMode::SpecularGiOnly, nullptr, -1.0f, false, GiQualityTier::Medium);
    const std::uint64_t medDiffBytes = view.deferredLive.probeWorld.bytes;
    const std::uint64_t medSpecBytes = view.deferredLive.specularGi.bytes;
    CHECK(view.deferredLive.probeWorld.farCascadeEnabled);
    CHECK(view.deferredLive.probeWorld.surfelMaxCount == 16384U);
    CHECK(view.deferredLive.probeWorld.surfelMaxUpdates == 2048U);
    CHECK(view.deferredLive.specularGi.resolutionDivisor == 4U);
    CHECK(view.deferredLive.specularGi.halfExtent.width == 40U);
    CHECK(view.deferredLive.specularGi.halfExtent.height == 32U);
    CHECK_FALSE(view.deferredLive.specularGi.twoPassFilter);
    CHECK(medDiffBytes < highDiffBytes);
    CHECK(medSpecBytes < highSpecBytes);
    const auto meanHigh = regionMean(highRad, kExt, 50, 40, 110, 88);
    const auto meanMed = regionMean(medRad, kExt, 50, 40, 110, 88);
    CHECK(meanHigh[1] > 0.55f);
    CHECK(meanMed[1] > 0.55f);
    CHECK(meanMed[1] > 2.5f * meanMed[0]);

    (void)runFrames(&uploadWithFar, drawsRoughBack, camFrontWall, 7U, 2,
                    DiffuseGiMode::ProbeWorld, SpecularGiMode::Off,
                    SpecularGiDebugMode::Final, nullptr, -1.0f, false, GiQualityTier::Low);
    const std::uint64_t lowDiffBytes = view.deferredLive.probeWorld.bytes;
    CHECK(view.deferredLive.probeWorld.ready());
    CHECK_FALSE(view.deferredLive.probeWorld.farCascadeEnabled);
    CHECK_FALSE(view.deferredLive.probeWorld.surfelEnabled);
    CHECK_FALSE(view.deferredLive.specularGi.ready());
    CHECK(lowDiffBytes < medDiffBytes);
  }

  // 13. Spec 0340 R2: Zero-waitIdle in-frame MaterialOnly (0 roma_rotate) + IncrementalGeometry dirty-AABB roma_rotate
  // bit-exact parity across all 16 axes + live dynamic occluder blocking reflection.
  {
    const auto uploadGreen = buildRoomSurfaceCache(cfg, slabsGreenBehind, 8U, 30U);
    const auto greenRad = runFrames(&uploadGreen, drawsGlossyMidBack, camFrontWall, 8U, 6,
                                    DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                                    SpecularGiDebugMode::SpecularGiOnly, nullptr, -1.0f, false, GiQualityTier::High);
    CHECK(view.deferredLive.probeWorld.nearStagingBuffer == nullptr);  // +0 B static staging overhead
    const auto meanGreen = regionMean(greenRad, kExt, 50, 40, 110, 88);
    CHECK(meanGreen[1] > 2.5f * meanGreen[0]);

    // 13a. MaterialOnly same-generation refresh -> lazy staging allocated, dirtyAxisMask == 0 (0 roma_rotate), flips red.
    std::array<RoomBox, 3> slabsRedBehind = slabsGreenBehind;
    slabsRedBehind[2].albedo = {0.9f, 0.05f, 0.05f};
    slabsRedBehind[2].emissive = {4.0f, 0.04f, 0.04f};
    auto uploadRedMatOnly = buildRoomSurfaceCache(cfg, slabsRedBehind, 8U, 31U);
    uploadRedMatOnly.updateKind = SurfaceCacheUpdateKind::MaterialOnly;
    uploadRedMatOnly.dirtyRecordOffset = 0U;
    uploadRedMatOnly.dirtyRecordCount = static_cast<std::uint32_t>(uploadRedMatOnly.surfaceStatic.size());
    uploadRedMatOnly.dirtyWorldMin = {-3.5f, -0.5f, 2.5f};
    uploadRedMatOnly.dirtyWorldMax = {3.5f, 3.5f, 4.5f};

    const auto redRad = runFrames(&uploadRedMatOnly, drawsGlossyMidBack, camFrontWall, 8U, 6,
                                  DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                                  SpecularGiDebugMode::SpecularGiOnly, nullptr, -1.0f, false, GiQualityTier::High, false);
    CHECK(view.deferredLive.probeWorld.nearStagingBuffer != nullptr);
    const auto meanRed = regionMean(redRad, kExt, 50, 40, 110, 88);
    CHECK(meanRed[0] > 0.70f);
    CHECK(meanRed[0] > 2.0f * meanRed[1]);

    // 13b. IncrementalGeometry: insert dark occluder slab in front of red back wall -> dirty-AABB roma_rotate must match
    // full roma_rotate bit-for-bit across all 16 axes AND darken the reflection cleanly!
    const std::array<RoomBox, 4> slabsOccluded{{
        slabsRedBehind[0],
        slabsRedBehind[1],
        slabsRedBehind[2],
        {.bmin = {-3.2f, -2.0f, 2.15f},
         .bmax = {3.2f, 2.0f, 2.45f},
         .normal = {0, 0, -1},
         .albedo = {0.03f, 0.03f, 0.03f},
         .emissive = {0.0f, 0.0f, 0.0f},
         .flags = 1U},
    }};
    auto uploadOccInc = buildRoomSurfaceCache(cfg, slabsOccluded, 8U, 32U);
    uploadOccInc.updateKind = SurfaceCacheUpdateKind::IncrementalGeometry;
    const auto he = cfg.effectiveHalfExtents();
    const float cellX = (2.0f * he[0]) / static_cast<float>(cfg.romaResolution);
    const float cellY = (2.0f * he[1]) / static_cast<float>(cfg.romaResolution);
    const float cellZ = (2.0f * he[2]) / static_cast<float>(cfg.romaResolution);
    uploadOccInc.dirtyWorldMin = {-3.2f - cellX, -2.0f - cellY, 2.15f - cellZ};
    uploadOccInc.dirtyWorldMax = {3.2f + cellX, 2.0f + cellY, 2.45f + cellZ};
    uploadOccInc.dirtyRecordOffset = 0U;
    uploadOccInc.dirtyRecordCount = static_cast<std::uint32_t>(uploadOccInc.surfaceStatic.size());

    const auto occRad = runFrames(&uploadOccInc, drawsGlossyMidBack, camFrontWall, 8U, 6,
                                  DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                                  SpecularGiDebugMode::SpecularGiOnly, nullptr, -1.0f, false, GiQualityTier::High, false);
    const auto meanOcc = regionMean(occRad, kExt, 50, 40, 110, 88);
    CHECK(meanOcc[0] < 0.35f * meanRed[0]);

    auto readRomaWords = [&]() {
      const std::size_t romaBytes = view.deferredLive.probeWorld.romaBuffer->sizeBytes();
      auto rb = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = romaBytes});
      REQUIRE(rb.isOk());
      auto cmd = gpu.createCommandList();
      REQUIRE(cmd.isOk());
      RenderGraphBuilder g;
      const auto rRoma = g.declareResource("roma");
      const auto pCopy = g.declarePass("readback_roma");
      g.reads(pCopy, rRoma, ResourceState::TransferSource);
      g.setExecute(pCopy, [&](CommandList& c) {
        c.copyBuffer(*view.deferredLive.probeWorld.romaBuffer, *rb.value(), romaBytes);
      });
      const auto compiled = g.compile();
      REQUIRE(compiled.isOk());
      execute(compiled.value(),
              {{.resource = compiled.value().resourceAt(0),
                .incomingState = ResourceState::ComputeShaderWrite,
                .buffer = view.deferredLive.probeWorld.romaBuffer.get()}},
              *cmd.value());
      REQUIRE(gpu.submitCompute(std::move(cmd.value())).isOk());
      REQUIRE(gpu.waitIdle().isOk());
      std::vector<std::uint32_t> words(romaBytes / sizeof(std::uint32_t));
      std::memcpy(words.data(), rb.value()->mappedData(), romaBytes);
      return words;
    };
    const auto romaAfterIncremental = readRomaWords();

    // Run full rotation on the exact same occluded BOM (new revision 33 with updateKind=Full) and compare bit-for-bit!
    auto uploadOccFull = uploadOccInc;
    uploadOccFull.uploadRevision = 33U;
    uploadOccFull.updateKind = SurfaceCacheUpdateKind::Full;
    (void)runFrames(&uploadOccFull, drawsGlossyMidBack, camFrontWall, 8U, 1,
                    DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid,
                    SpecularGiDebugMode::SpecularGiOnly, nullptr, -1.0f, false, GiQualityTier::High, false);
    const auto romaAfterFull = readRomaWords();
    REQUIRE(romaAfterIncremental.size() == romaAfterFull.size());
    std::size_t romaMismatches = 0;
    for (std::size_t i = 0; i < romaAfterFull.size(); ++i) {
      if (romaAfterIncremental[i] != romaAfterFull[i]) ++romaMismatches;
    }
    CHECK(romaMismatches == 0U);
  }

  // 14. Spec 0342 R2: Analytic Karis MRP glossy rectangular Area Light specular reflection in DeferredResolve.
  {
    const auto darkCache = buildRoomSurfaceCache(cfg, slabsDarkClosed, 9U, 40U);
    std::array<AreaLightGpu, 1> redSoftbox{{
        AreaLightGpu{
            .centerAndHalfW = {0.0f, 0.0f, 1.5f, 1.0f},
            .rightAndHalfH = {1.0f, 0.0f, 0.0f, 0.6f},
            .upAndRange = {0.0f, 1.0f, 0.0f, 10.0f},
            .colorAndFlags = {6.0f, 0.1f, 0.1f,
                              std::bit_cast<float>(kAreaLightFlagAffectDirect | kAreaLightFlagTwoSided)},
        },
    }};
    const auto mrpRad = runFrames(&darkCache, drawsGlossyMidBack, camFrontWall, 9U, 2, DiffuseGiMode::ProbeSurfel,
                                  SpecularGiMode::Hybrid, SpecularGiDebugMode::Final, nullptr, -1.0f, false,
                                  GiQualityTier::High, true, redSoftbox);
    const auto meanMrp = regionMean(mrpRad, kExt, 55, 45, 105, 83);
    CHECK(meanMrp[0] > 0.30f);
    CHECK(meanMrp[0] > 3.0f * meanMrp[1]);
    CHECK(meanMrp[0] < 12.0f);  // Energy-bounded MRP highlight (no point-singularity explosion)
  }

  // 15. Spec 0366 (Wave 20): Mid-roughness (0.35) bounded BOM-DDA reflection & chroma-aware SVGF hue preservation
  //     against an equal-luminance red/green split wall behind the camera.
  {
    const std::array<RoomBox, 4> slabsSplitEqualLuma{{
        {.bmin = {-3.2f, -2.2f, -3.2f}, .bmax = {3.2f, -1.95f, 3.2f}, .normal = {0, 1, 0}, .albedo = {0.2f, 0.2f, 0.2f}},
        {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.2f, 0.2f, 0.2f}},
        // Behind-camera left half (x <= 0): pure red (luma ~ 0.893).
        {.bmin = {-3.2f, -2.0f, 2.95f}, .bmax = {-0.02f, 2.0f, 3.2f}, .normal = {0, 0, -1},
         .albedo = {0.9f, 0.04f, 0.04f}, .emissive = {4.2f, 0.04f, 0.04f}, .flags = 1U},
        // Behind-camera right half (x >= 0): pure green (luma ~ 0.894, equal luma to red half!).
        {.bmin = {0.02f, -2.0f, 2.95f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {0, 0, -1},
         .albedo = {0.04f, 0.9f, 0.04f}, .emissive = {0.04f, 1.25f, 0.04f}, .flags = 1U},
    }};
    const auto splitCache = buildRoomSurfaceCache(cfg, slabsSplitEqualLuma, 10U, 41U);
    const auto midSpec = runFrames(&splitCache, drawsGlossyMidBack, camFrontWall, 10U, 8, DiffuseGiMode::ProbeSurfel,
                                   SpecularGiMode::Hybrid, SpecularGiDebugMode::SpecularGiOnly, nullptr, -1.0f, false,
                                   GiQualityTier::High, true);
    for (const auto& px : midSpec) {
      REQUIRE((std::isfinite(px[0]) && std::isfinite(px[1]) && std::isfinite(px[2])));
    }
    const auto leftRed = regionMean(midSpec, kExt, 25, 40, 58, 88);
    const auto rightGreen = regionMean(midSpec, kExt, 102, 40, 135, 88);
    INFO("Wave 20 mid-roughness split: leftRed=(" << leftRed[0] << "," << leftRed[1] << "," << leftRed[2]
                                                  << ") rightGreen=(" << rightGreen[0] << "," << rightGreen[1] << ","
                                                  << rightGreen[2] << ")");
    CHECK(leftRed[0] > 0.35f);
    CHECK(leftRed[0] > leftRed[1] * 2.5f);
    CHECK(rightGreen[1] > 0.20f);
    CHECK(rightGreen[1] > rightGreen[0] * 1.8f);

    // Spatial consistency check on the planar mid-roughness red zone (no 16-axis Voronoi blowup).
    double sumR = 0.0;
    double sumR2 = 0.0;
    int cnt = 0;
    for (int y = 44; y < 84; ++y) {
      for (int x = 28; x < 54; ++x) {
        const double r = midSpec[std::size_t(y) * kExt.width + std::size_t(x)][0];
        sumR += r;
        sumR2 += r * r;
        ++cnt;
      }
    }
    const double meanR = sumR / std::max(cnt, 1);
    const double stdR = std::sqrt(std::max(sumR2 / std::max(cnt, 1) - meanR * meanR, 0.0));
    INFO("Wave 20 mid-roughness spatial CV=" << (stdR / std::max(meanR, 1e-4)));
    CHECK((stdR / std::max(meanR, 1e-4)) < 0.25);
  }

  view.retire();
  pipeline.shutdown();
}
