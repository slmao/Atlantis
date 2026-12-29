// Spec 0265 / ADR 0302: Fatal-VVL GPU verification of non-cubic 96^3 surface-cache GI,
// light_surfaces.comp.slang CSM + point-light relighting, SamplerCube sky escape,
// multi-bounce beta stability/decay, ROMA-2Z vs BOM-DDA parity, and 1/4 staggered convergence.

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

constexpr std::size_t kCameraUniformBytes = 14704;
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
        .centerAndHalf = {center[0], center[1], center[2],
                          std::max({halfExtents[0], halfExtents[1], halfExtents[2]})},
    };
  }
  return axes;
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

struct RoomBox {
  std::array<float, 3> bmin;
  std::array<float, 3> bmax;
  std::array<float, 3> normal;
  std::array<float, 3> albedo;
  std::array<float, 3> emissive{0.0f, 0.0f, 0.0f};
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
            .albedoAndFlags = packRgb8Flags(s.albedo, 0U),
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
  std::array<float, 3> bmin{v[0].pos[0], v[0].pos[1], v[0].pos[2]};
  std::array<float, 3> bmax = bmin;
  for (std::size_t i = 1; i < 4; ++i) {
    for (int a = 0; a < 3; ++a) {
      bmin[a] = std::min(bmin[a], v[i].pos[a]);
      bmax[a] = std::max(bmax[a], v[i].pos[a]);
    }
  }
  const MeshLocalBounds bounds{{bmin[0] - 0.25f, bmin[1] - 0.25f, bmin[2] - 0.25f},
                               {bmax[0] + 0.25f, bmax[1] + 0.25f, bmax[2] + 0.25f}};
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6U, {0, 0, 0}, bounds);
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
  for (std::size_t f = 0; f < 6; ++f) std::memcpy(dst + f * 4U, px.data(), 4U);
  RenderGraphBuilder g;
  const auto r = g.declareResource("solid_cube");
  const auto p = g.declarePass("upload_cube");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) {
    std::array<SampledTextureUploadRegion, 6> regions{};
    for (std::uint32_t f = 0; f < 6U; ++f) {
      regions[f] = {.bufferOffsetBytes = std::size_t{f} * 4U, .mipLevel = 0, .arrayLayer = f, .extent = {1, 1}};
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

std::array<float, 16> orthoBox(float l, float r, float b, float t, float n, float f) noexcept {
  return {2.0f / (r - l),        0, 0, 0,
          0, 2.0f / (b - t),        0, 0,
          0, 0, 1.0f / (n - f),     0,
          -(r + l) / (r - l), -(b + t) / (b - t), n / (n - f), 1.0f};
}

std::array<float, 16> lookAtRh(Vec3 eye, Vec3 target, Vec3 up) noexcept {
  const Vec3 f = (target - eye).normalized();
  const Vec3 s = f.cross(up).normalized();
  const Vec3 u = s.cross(f);
  return {float(s.x), float(u.x), float(-f.x), 0.0f,
          float(s.y), float(u.y), float(-f.y), 0.0f,
          float(s.z), float(u.z), float(-f.z), 0.0f,
          float(-s.dot(eye)), float(-u.dot(eye)), float(f.dot(eye)), 1.0f};
}

struct LightSetup {
  bool dirEnabled = false;
  std::array<float, 3> dirDirection{-1.0f, -0.35f, 0.0f};
  std::array<float, 3> dirColor{1.0f, 1.0f, 1.0f};
  float dirIntensity = 0.0f;
  bool ptEnabled = false;
  std::array<float, 3> ptPosition{-1.8f, 0.0f, 0.0f};
  float ptRange = 8.0f;
  std::array<float, 3> ptColor{1.0f, 1.0f, 1.0f};
  float ptIntensity = 0.0f;
};

void writeCameraAndLights(Buffer& cameraBuf, Buffer& shadowLightBuf, const CornellCamera& cam, double aspect,
                          const LightSetup& lights, std::array<float, 3> skyShL0 = {0.0f, 0.0f, 0.0f}) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  const auto view = cam.viewMatrix();
  const auto proj = cam.projectionMatrix(aspect);
  const std::array<float, 3> eye{float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)};
  std::memcpy(dst + 0, view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  std::memcpy(dst + 2224, eye.data(), 12);
  const float sh0[4] = {skyShL0[0], skyShL0[1], skyShL0[2], 0.0f};
  std::memcpy(dst + 2240, sh0, sizeof(sh0));

  const Vec3 lDir = Vec3{lights.dirDirection[0], lights.dirDirection[1], lights.dirDirection[2]}.normalized();
  const auto lsView = lookAtRh(Vec3{0, 0, 0} - lDir * 10.0, Vec3{0, 0, 0}, Vec3{0, 1, 0});
  const auto lsProj = orthoBox(-6.0f, 6.0f, -6.0f, 6.0f, 0.5f, 24.0f);
  std::memcpy(dst + 2384, lsView.data(), 64);
  std::memcpy(dst + 2448, lsProj.data(), 64);
  auto* sDst = static_cast<std::uint8_t*>(shadowLightBuf.mappedData());
  std::memcpy(sDst + 0, lsView.data(), 64);
  std::memcpy(sDst + 64, lsProj.data(), 64);

  const std::uint32_t dCnt = lights.dirEnabled ? 1U : 0U;
  const std::uint32_t pCnt = lights.ptEnabled ? 1U : 0U;
  std::memcpy(dst + 128, &dCnt, 4);
  std::memcpy(dst + 132, &pCnt, 4);
  if (lights.dirEnabled) {
    const float dBlock[8] = {float(lDir.x), float(lDir.y), float(lDir.z), 0.0f,
                             lights.dirColor[0], lights.dirColor[1], lights.dirColor[2], lights.dirIntensity};
    std::memcpy(dst + 144, dBlock, sizeof(dBlock));
  }
  if (lights.ptEnabled) {
    const float pBlock[8] = {lights.ptPosition[0], lights.ptPosition[1], lights.ptPosition[2], lights.ptRange,
                             lights.ptColor[0], lights.ptColor[1], lights.ptColor[2], lights.ptIntensity};
    std::memcpy(dst + 176, pBlock, sizeof(pBlock));
  }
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

struct RegionStats {
  double r = 0.0;
  double g = 0.0;
  double b = 0.0;
  double lum = 0.0;
  std::size_t nonFinite = 0;
  std::size_t count = 0;
};

RegionStats summarizeRegion(const std::vector<std::array<float, 4>>& img, Extent2D ext,
                            std::uint32_t x0, std::uint32_t x1, std::uint32_t y0, std::uint32_t y1) {
  RegionStats s{};
  for (std::uint32_t y = y0; y < y1; ++y) {
    for (std::uint32_t x = x0; x < x1; ++x) {
      const auto& p = img[std::size_t(y) * ext.width + x];
      if (!std::isfinite(p[0]) || !std::isfinite(p[1]) || !std::isfinite(p[2])) {
        ++s.nonFinite;
        continue;
      }
      s.r += p[0];
      s.g += p[1];
      s.b += p[2];
      s.lum += 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
      ++s.count;
    }
  }
  if (s.count > 0) {
    s.r /= double(s.count);
    s.g /= double(s.count);
    s.b /= double(s.count);
    s.lum /= double(s.count);
  }
  return s;
}

}  // namespace

TEST_CASE("Spec 0265: 96^3 non-cubic surface-cache GI budget, CSM/point relighting, sky escape, beta, and ROMA vs DDA",
          "[vulkan][gpu][diffuse_gi][surface_cache]") {
  auto manifest = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifest.isOk());
  const auto shaders = buildShaderSet(manifest.value());

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis SurfaceCache GI GPU test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  Device& gpu = *deviceRes.value();

  // 1. 1080p 96^3 & 128^3 non-cubic ProbeHybrid budget guards (Option B: < 14 MiB @ 128^3) & overflow refusal.
  {
    const auto cfg96 = WorldProbeGridConfig::bistroLocal96();
    ProbeWorldGiResources gi;
    REQUIRE(gi.prepare(gpu, shaders, {1920, 1080}, cfg96, 0U, false, kDeferredGiBudget, true));
    CHECK(gi.ready());
    CHECK(gi.bytes <= kDeferredGiBudget);

    SceneSurfaceCacheUpload overflow{};
    overflow.config = cfg96;
    overflow.refusal = "probe-gi-surface-overflow";
    CHECK_FALSE(gi.uploadSceneSurfaceCache(gpu, overflow));
    gi.retire();

    const auto cfg128 = WorldProbeGridConfig::bistroLocal128();
    ProbeWorldGiResources gi128;
    REQUIRE(gi128.prepare(gpu, shaders, {1920, 1080}, cfg128, 1U, true, kDeferredGiBudget, true));
    CHECK(gi128.ready());
    CHECK(gi128.bytes < 14ULL * 1024ULL * 1024ULL);
    CHECK(gi128.bytes <= kDeferredGiBudget);
    gi128.retire();

    ProbeWorldGiResources tight;
    CHECK_FALSE(tight.prepare(gpu, shaders, {1920, 1080}, cfg128, 0U, false, 4ULL * 1024ULL * 1024ULL, true));
    CHECK(tight.refusal == "probe-world-budget");
    CHECK_FALSE(tight.ready());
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

  // 2. Non-cubic 96^3 (12x6x12 m) open-top room: white floor + white back wall + red left wall.
  constexpr Extent2D kExt{160, 128};
  const auto cfg = WorldProbeGridConfig::bistroLocal96();
  const std::array<RoomBox, 3> roomSlabs{{
      {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.15f, -2.0f, -3.1f}, .bmax = {-2.95f, 2.0f, 3.1f}, .normal = {1, 0, 0}, .albedo = {0.90f, 0.04f, 0.04f}},
  }};
  const auto upload = buildRoomSurfaceCache(cfg, roomSlabs);
  REQUIRE(upload.surfaceStatic.size() > 500U);

  auto whiteTex = uploadSolid2d(gpu, {255, 255, 255, 255});
  auto blackTex = uploadSolid2d(gpu, {0, 0, 0, 255});
  auto blueCube = uploadSolidCube(gpu, {25, 90, 255, 255});
  auto dfgLut = uploadSolid2d(gpu, {255, 0, 0, 255}, SampledTextureFormat::Rgba8Unorm);
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  auto envSampler = gpu.createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  REQUIRE((matSampler.isOk() && envSampler.isOk()));

  auto makeMat = [&](std::array<float, 3> albedo) {
    auto p = gpu.createPipeline({
        .vertexShader = {shaders.pbrDirectLit.vertexSpirv.data(), shaders.pbrDirectLit.vertexSpirv.size()},
        .fragmentShader = {shaders.pbrDirectLit.fragmentSpirv.data(), shaders.pbrDirectLit.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 3,
    });
    REQUIRE(p.isOk());
    return Material(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                    matSampler.value().get(), {albedo[0], albedo[1], albedo[2], 1.0f}, 0.0f, 1.0f,
                    MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
                    {0.0f, 0.0f, 0.0f}, MaterialAlphaMode::Opaque, 0.0f, blackTex.get());
  };

  Material whiteMat = makeMat({0.75f, 0.75f, 0.75f});
  Material redMat = makeMat({0.90f, 0.04f, 0.04f});

  Mesh floorMesh = buildQuadMesh(gpu, {-3, -2, 3}, {3, -2, 3}, {3, -2, -3}, {-3, -2, -3}, {0, 1, 0}, {1, 0, 0});
  Mesh backMesh = buildQuadMesh(gpu, {-3, -2, -3}, {3, -2, -3}, {3, 2, -3}, {-3, 2, -3}, {0, 0, 1}, {1, 0, 0});
  Mesh leftMesh = buildQuadMesh(gpu, {-3, -2, 3}, {-3, -2, -3}, {-3, 2, -3}, {-3, 2, 3}, {1, 0, 0}, {0, 0, -1});
  Mesh shadowBlocker = buildQuadMesh(gpu, {1.5, -2.5, 3.5}, {1.5, -2.5, -3.5}, {1.5, 2.5, -3.5}, {1.5, 2.5, 3.5},
                                     {1, 0, 0}, {0, 0, -1});

  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> sceneDraws = {
      {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &leftMesh, .material = &redMat, .objectToWorld = idMat},
  };
  const std::array<DrawItem, 1> blockerDraws{{
      {.mesh = &shadowBlocker, .material = &whiteMat, .objectToWorld = idMat},
  }};

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));

  const CornellCamera cam{{1.2, -0.2, 4.2}, {-0.2, -0.7, -1.5}, {0, 1, 0}, 1.04719755};
  const double aspect = double(kExt.width) / double(kExt.height);
  const auto viewM = cam.viewMatrix();
  const auto projM = cam.projectionMatrix(aspect);
  const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, cam.eye),
                                 {float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)}};
  EnvironmentLighting envLight{*blueCube, *envSampler.value(), *dfgLut, *envSampler.value()};

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);
  bool materialsAdded = true;

  auto renderFramesWith = [&](const SceneSurfaceCacheUpload& activeUpload, std::uint64_t sceneGen, int count,
                              const LightSetup& lights, bool useEnv, bool castBlocker, float temporalBlend,
                              std::uint32_t traceMode, std::uint32_t staggeredStride, float beta,
                              WorldProbeDebugMode debugMode = WorldProbeDebugMode::GiOnly,
                              bool preserveFirstFrameTemporal = false, float screenBlendScale = 1.0f,
                              std::uint32_t screenRays = 8U,
                              std::vector<DrawItem>* customDraws = nullptr) {
    auto& activeDraws = customDraws ? *customDraws : sceneDraws;
    writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, aspect, lights);
    for (int f = 0; f < count; ++f) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeHybrid;
      fx.blackSkyBackground = !useEnv;
      auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                     .extent = kExt,
                                                     .targetFormat = Format::Rgba8Unorm,
                                                     .renderPathRequest = RenderPath::Deferred,
                                                     .camera = camState,
                                                     .effects = fx,
                                                     .hasEnvironment = useEnv,
                                                     .hasDirectionalLight = lights.dirEnabled,
                                                     .drawItems = activeDraws,
                                                     .materialsAddedThisFrame = materialsAdded,
                                                     .sceneGeneration = sceneGen,
                                                     .cameraIdentity = 1,
                                                     .diffuseGiSurfaceCache = &activeUpload,
                                                 });
      materialsAdded = false;
      REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi));
      auto& pw = view.deferredLive.probeWorld;
      REQUIRE(pw.useSurfaceCache);
      pw.traceMode = traceMode;
      pw.staggeredStride = staggeredStride;
      pw.farStaggeredStride = staggeredStride;
      pw.multiBounceBeta = beta;
      const float worldBlend = (f == 0 && !preserveFirstFrameTemporal) ? 0.0f : temporalBlend;
      pw.writeParams(pw.makeSceneParams(useEnv, worldBlend, -1.0f));
      if (pw.farCascadeEnabled) {
        pw.writeFarParams(pw.makeFarSceneParams(useEnv, worldBlend, -1.0f));
      }
      pw.writeScreenParams(pw.makeScreenParams(viewM, projM, camState.worldPosition,
                                               f > 0 || preserveFirstFrameTemporal, screenRays,
                                               (f == 0 && !preserveFirstFrameTemporal) ? 0.0f : 0.70f, -1.0f,
                                               screenBlendScale));
      prep.probeWorldDebugMode = debugMode;

      auto target = offscreen.value()->acquireTarget();
      auto cmd = gpu.createCommandList();
      REQUIRE((target.isOk() && cmd.isOk()));
      static_cast<void>(pipeline.recordLiveView(
          view, prep, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *outPipePtr,
              .drawItems = activeDraws,
              .shadowCasterDrawItems = castBlocker ? std::span<const DrawItem>(blockerDraws) : std::span<const DrawItem>{},
              .environmentLighting = useEnv ? &envLight : nullptr,
              .finalColorState = ResourceState::TransferSource,
              .blackSkyBackground = !useEnv,
          }));
      REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      pipeline.commitLiveView(view, prep, true);
    }
    return readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *matSampler.value(), kExt);
  };
  auto renderFrames = [&](int count, const LightSetup& lights, bool useEnv, bool castBlocker, float temporalBlend,
                          std::uint32_t traceMode, std::uint32_t staggeredStride, float beta) {
    return renderFramesWith(upload, 1U, count, lights, useEnv, castBlocker, temporalBlend, traceMode, staggeredStride,
                            beta);
  };

  auto whiteCrop = [&](const std::vector<std::array<float, 4>>& img) {
    return summarizeRegion(img, kExt, 56, 120, 48, 108);
  };

  // Sub-check A: Directional light + shadow blocking red wall bounce.
  const LightSetup dirLight{.dirEnabled = true, .dirDirection = {-1.0f, -0.35f, 0.0f}, .dirIntensity = 6.0f};
  const auto dirLit = whiteCrop(renderFrames(4, dirLight, false, false, 0.0f, 0U, 1U, 0.0f));
  CHECK(dirLit.nonFinite == 0U);
  CHECK(dirLit.r > 0.015);
  CHECK(dirLit.r > 1.35 * dirLit.g);
  CHECK(dirLit.r > 1.35 * dirLit.b);

  const auto dirShadow = whiteCrop(renderFrames(4, dirLight, false, true, 0.0f, 0U, 1U, 0.0f));
  CHECK(dirShadow.nonFinite == 0U);
  CHECK(dirShadow.r < 0.70 * dirLit.r);

  // Sub-check B: Unculled point light relighting (directional off).
  const LightSetup ptLight{.ptEnabled = true, .ptPosition = {-1.8f, 0.0f, 0.0f}, .ptRange = 8.0f, .ptIntensity = 8.0f};
  const auto ptStats = whiteCrop(renderFrames(4, ptLight, false, false, 0.0f, 0U, 1U, 0.0f));
  CHECK(ptStats.nonFinite == 0U);
  CHECK(ptStats.r > 0.015);
  CHECK(ptStats.r > 1.35 * ptStats.g);
  CHECK(ptStats.r > 1.35 * ptStats.b);

  // Sub-check C: SamplerCube directional sky escape vs black-sky zero baseline.
  const LightSetup noLight{};
  const auto blackStats = whiteCrop(renderFrames(4, noLight, false, false, 0.0f, 0U, 1U, 0.0f));
  CHECK(blackStats.nonFinite == 0U);
  CHECK(blackStats.lum < 1e-4);

  const auto skyStats = whiteCrop(renderFrames(4, noLight, true, false, 0.0f, 0U, 1U, 0.0f));
  CHECK(skyStats.nonFinite == 0U);
  CHECK(skyStats.b > 0.05);
  CHECK(skyStats.b > 2.0 * skyStats.r);

  // Sub-check D: Optional multi-bounce beta in {0.0, 0.5, 1.0} monotonicity + light-off decay.
  const auto b0 = whiteCrop(renderFrames(6, ptLight, false, false, 0.65f, 0U, 1U, 0.0f));
  const auto b5 = whiteCrop(renderFrames(6, ptLight, false, false, 0.65f, 0U, 1U, 0.5f));
  const auto b1 = whiteCrop(renderFrames(8, ptLight, false, false, 0.65f, 0U, 1U, 1.0f));
  CHECK((b0.nonFinite == 0U && b5.nonFinite == 0U && b1.nonFinite == 0U));
  CHECK(b5.lum >= b0.lum);
  CHECK(b1.lum >= b5.lum);
  CHECK(b1.lum > b0.lum * 1.03);
  CHECK(b1.lum < 10.0);

  const auto decayed = whiteCrop(renderFrames(14, noLight, false, false, 0.50f, 0U, 1U, 1.0f));
  CHECK(decayed.nonFinite == 0U);
  CHECK(decayed.lum < 0.25 * b1.lum);

  // Sub-check E: ROMA-2Z (traceMode=0) vs BOM-DDA (traceMode=1) parity & 1/4 staggered convergence.
  const auto romaStats = whiteCrop(renderFrames(4, ptLight, false, false, 0.0f, 0U, 1U, 0.0f));
  const auto ddaStats = whiteCrop(renderFrames(4, ptLight, false, false, 0.0f, 1U, 1U, 0.0f));
  CHECK((romaStats.nonFinite == 0U && ddaStats.nonFinite == 0U));
  CHECK(ddaStats.r > 1.35 * ddaStats.g);
  const double relDiff = std::abs(romaStats.lum - ddaStats.lum) / std::max(ddaStats.lum, 1e-4);
  CHECK(relDiff < 0.35);

  const auto staggered = whiteCrop(renderFrames(8, ptLight, false, false, 0.0f, 0U, 4U, 0.0f));
  CHECK(staggered.nonFinite == 0U);
  CHECK(staggered.r > 1.35 * staggered.g);
  CHECK(std::abs(staggered.lum - romaStats.lum) / std::max(romaStats.lum, 1e-4) < 0.15);

  // Sub-check F (Spec 0269 R2): isolated bright emissive bulb firefly suppression & spatial smoothing.
  {
    const std::array<RoomBox, 4> hotLampSlabs{{
        roomSlabs[0],
        roomSlabs[1],
        roomSlabs[2],
        {.bmin = {-0.20f, -1.20f, -2.30f},
         .bmax = {0.20f, -0.80f, -1.90f},
         .normal = {0, 0, 1},
         .albedo = {0.0f, 0.0f, 0.0f},
         .emissive = {48.0f, 18.0f, 2.0f}},
    }};
    const auto hotUpload = buildRoomSurfaceCache(cfg, hotLampSlabs, 1U, 2U);
    const auto screenOnlyImg = renderFramesWith(hotUpload, 1U, 4, noLight, false, false, 0.0f, 0U, 1U, 0.0f,
                                                WorldProbeDebugMode::ScreenOnlyGi);
    const auto lampStats = whiteCrop(screenOnlyImg);
    CHECK(lampStats.nonFinite == 0U);
    CHECK(lampStats.r > 0.005);
    CHECK(lampStats.r > 1.5 * lampStats.b);
    double maxWallLum = 0.0;
    for (std::uint32_t y = 48; y < 108; ++y) {
      for (std::uint32_t x = 56; x < 120; ++x) {
        const auto& p = screenOnlyImg[std::size_t(y) * kExt.width + x];
        maxWallLum = std::max(maxWallLum, 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2]);
      }
    }
    // Unsuppressed 48.0 emissive hit on 1 of 8 rays would spike > 10.0; two-stage filter keeps wall clean (< 2.5).
    CHECK(maxWallLum < 2.5);
  }

  // Sub-check G (Spec 0269 R3): mid-run 128^3 scrolling volume re-center (uploadRevision bump without teardown).
  {
    WorldProbeGridConfig cfg128 = WorldProbeGridConfig::bistroLocal128();
    const auto up128A = buildRoomSurfaceCache(cfg128, roomSlabs, 1U, 10U);
    const auto statsA = whiteCrop(renderFramesWith(up128A, 1U, 2, ptLight, false, false, 0.0f, 0U, 1U, 0.0f));
    CHECK(statsA.nonFinite == 0U);
    CHECK(view.deferredLive.probeWorld.uploadedRevision == 10U);
    CHECK(statsA.r > 1.35 * statsA.g);

    // Shift local volume center by +4.0 m on X (exact 4 * spacing), swap left wall albedo to bright green.
    cfg128.volumeCenter = {4.0f, 0.0f, 0.0f};
    cfg128.gridOrigin = {-3.5f, -3.5f, -7.5f};
    std::array<RoomBox, 3> greenSlabs = roomSlabs;
    greenSlabs[2].albedo = {0.04f, 0.90f, 0.04f};
    const auto up128B = buildRoomSurfaceCache(cfg128, greenSlabs, 1U, 11U);
    const auto statsB = whiteCrop(renderFramesWith(up128B, 1U, 2, ptLight, false, false, 0.0f, 0U, 1U, 0.0f));
    CHECK(statsB.nonFinite == 0U);
    CHECK(view.deferredLive.probeWorld.uploadedRevision == 11U);
    CHECK(statsB.g > 0.015);
    CHECK(statsB.g > 1.35 * statsB.r);
  }

  // Sub-check H (Spec 0270 R2/R3): zero-pop WorldProbe temporal carry-over across 128^3 scroll & beta=0.5 + 16-ray.
  {
    WorldProbeGridConfig cfgCarry = WorldProbeGridConfig::bistroLocal128();
    const auto upBase = buildRoomSurfaceCache(cfgCarry, roomSlabs, 2U, 20U);
    // Converge World Probes with multi-bounce beta = 0.5 and 16-ray Screen Probes on scene generation 2.
    const auto preStats = whiteCrop(renderFramesWith(upBase, 2U, 4, ptLight, false, false, 0.70f, 0U, 1U, 0.5f,
                                                     WorldProbeDebugMode::GiOnly, false, 0.0f, 16U));
    CHECK(preStats.nonFinite == 0U);
    CHECK(preStats.r > 0.02);
    CHECK(preStats.r > 1.35 * preStats.g);
    CHECK_FALSE(view.deferredLive.probeWorld.pendingCarryOverRefresh);

    // Scroll by exact +2.0 m on X (dCell = {2, 0, 0}): upload keeps prevProbeBuffer intact and stamps shift.
    cfgCarry.volumeCenter = {2.0f, 0.0f, 0.0f};
    cfgCarry.gridOrigin = {-5.5f, -3.5f, -7.5f};
    const auto upShift = buildRoomSurfaceCache(cfgCarry, roomSlabs, 2U, 21U);
    auto& pw = view.deferredLive.probeWorld;
    REQUIRE(pw.uploadSceneSurfaceCache(gpu, upShift));
    CHECK(pw.pendingCarryOverRefresh);
    CHECK(pw.pendingScrollShift == std::array<std::int32_t, 3>{2, 0, 0});

    // Render 1 frame with lights OFF & temporalBlend = 0.75 (World-only via screenBlendScale = 0):
    // if probes were wiped, GI would be 0; carry-over from prevSlots[g + {2,0,0}] retains pre-scroll red bounce.
    const auto carryStats = whiteCrop(renderFramesWith(upShift, 2U, 1, noLight, false, false, 0.75f, 0U, 1U, 0.5f,
                                                       WorldProbeDebugMode::GiOnly, true, 0.0f, 16U));
    CHECK_FALSE(pw.pendingCarryOverRefresh);
    CHECK(carryStats.nonFinite == 0U);
    CHECK(carryStats.r > 0.35 * preStats.r);
    CHECK(carryStats.r > 1.35 * carryStats.g);
  }

  // Sub-check I (Spec 0270 R4): dynamic opaque blocker move triggers in-place carry-over refresh (dCell = 0) & darkens GI.
  {
    WorldProbeGridConfig cfgDyn = WorldProbeGridConfig::bistroLocal128();
    const auto upOpen = buildRoomSurfaceCache(cfgDyn, roomSlabs, 3U, 30U);
    const auto openStats = whiteCrop(renderFramesWith(upOpen, 3U, 4, ptLight, false, false, 0.65f, 0U, 1U, 0.5f,
                                                      WorldProbeDebugMode::GiOnly, false, 1.0f, 16U));
    CHECK(openStats.nonFinite == 0U);
    CHECK(openStats.r > 0.02);

    // Move a dark opaque partition directly in front of the red wall (x = -1.5), blocking red bounce.
    const std::array<RoomBox, 4> blockedSlabs{{
        roomSlabs[0],
        roomSlabs[1],
        roomSlabs[2],
        {.bmin = {-1.70f, -2.5f, -2.8f},
         .bmax = {-1.40f, 2.5f, 2.5f},
         .normal = {1, 0, 0},
         .albedo = {0.05f, 0.05f, 0.05f}},
    }};
    const auto upBlocked = buildRoomSurfaceCache(cfgDyn, blockedSlabs, 3U, 31U);
    REQUIRE(view.deferredLive.probeWorld.uploadSceneSurfaceCache(gpu, upBlocked));
    CHECK(view.deferredLive.probeWorld.pendingCarryOverRefresh);
    CHECK(view.deferredLive.probeWorld.pendingScrollShift == std::array<std::int32_t, 3>{0, 0, 0});
    const auto blockedStats = whiteCrop(renderFramesWith(upBlocked, 3U, 8, ptLight, false, false, 0.65f, 0U, 1U, 0.5f,
                                                         WorldProbeDebugMode::GiOnly, true, 1.0f, 16U));
    CHECK(blockedStats.nonFinite == 0U);
    CHECK(blockedStats.r < 0.70 * openStats.r);
  }

  // Sub-check J (Spec 0278 R2): 128^3 thin-partition BOM-checked safe origin blocks back-side bright emitter.
  {
    WorldProbeGridConfig cfgThin = WorldProbeGridConfig::bistroLocal128();
    // Receiver back wall occupies voxels <= -3.001 (voxel 40 [-3.0, -2.875) is free gap);
    // thin 1-voxel dark partition sits at voxel 41 [-2.874, -2.751], bright red emitter at [-2.749, -2.50].
    const std::array<RoomBox, 4> openThinSlabs{{
        roomSlabs[0],
        {.bmin = {-3.0f, -2.0f, -3.20f}, .bmax = {3.0f, 2.0f, -3.001f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
        roomSlabs[2],
        {.bmin = {-2.8f, -1.8f, -2.749f},
         .bmax = {2.8f, 1.8f, -2.50f},
         .normal = {0, 0, -1},
         .albedo = {0.0f, 0.0f, 0.0f},
         .emissive = {24.0f, 0.0f, 0.0f}},
    }};
    const std::array<RoomBox, 5> shieldedThinSlabs{{
        openThinSlabs[0],
        openThinSlabs[1],
        openThinSlabs[2],
        openThinSlabs[3],
        {.bmin = {-2.9f, -1.9f, -2.874f},
         .bmax = {2.9f, 1.9f, -2.751f},
         .normal = {0, 0, -1},
         .albedo = {0.02f, 0.02f, 0.02f}},
    }};
    const auto upOpenThin = buildRoomSurfaceCache(cfgThin, openThinSlabs, 4U, 40U);
    const auto openThinStats = whiteCrop(renderFramesWith(upOpenThin, 4U, 3, noLight, false, false, 0.0f, 0U, 1U, 0.0f,
                                                          WorldProbeDebugMode::ScreenOnlyGi, false, 1.0f, 16U));
    const auto upShieldedThin = buildRoomSurfaceCache(cfgThin, shieldedThinSlabs, 5U, 41U);
    const auto shieldedThinStats = whiteCrop(renderFramesWith(upShieldedThin, 5U, 3, noLight, false, false, 0.0f, 0U, 1U,
                                                              0.0f, WorldProbeDebugMode::ScreenOnlyGi, false, 1.0f, 16U));
    INFO("Spec 0278 R2 thin-partition openR=" << openThinStats.r << " shieldedR=" << shieldedThinStats.r);
    CHECK((openThinStats.nonFinite == 0U && shieldedThinStats.nonFinite == 0U));
    CHECK(openThinStats.r > 0.25);
    CHECK(shieldedThinStats.r < 0.20 * openThinStats.r);
  }

  // Sub-check K (Spec 0280 R2/R3): small localized emitter placed in the largest gap between the 16 fixed ROMA axes
  // is discovered by selective stratified cosine BOM-DDA within 4 frames and stays temporally stable via sticky cooldown.
  {
    WorldProbeGridConfig cfgGap = WorldProbeGridConfig::bistroLocal128();
    const auto axesProbe = buildRoomSurfaceCache(cfgGap, roomSlabs, 6U, 60U).axes;
    std::array<float, 3> gapDir{0.0f, 0.0f, 1.0f};
    float bestMinDot = 2.0f;
    for (int iy = -6; iy <= 6; ++iy) {
      for (int ix = -6; ix <= 6; ++ix) {
        const float dx = float(ix) * 0.12f;
        const float dy = float(iy) * 0.12f;
        const float dz = 1.0f;
        const float invL = 1.0f / std::sqrt(dx * dx + dy * dy + dz * dz);
        const std::array<float, 3> cand{dx * invL, dy * invL, dz * invL};
        float maxAbsDot = 0.0f;
        for (const auto& ax : axesProbe) {
          const float d = std::abs(cand[0] * ax.wAndDw[0] + cand[1] * ax.wAndDw[1] + cand[2] * ax.wAndDw[2]);
          maxAbsDot = std::max(maxAbsDot, d);
        }
        if (maxAbsDot < bestMinDot) {
          bestMinDot = maxAbsDot;
          gapDir = cand;
        }
      }
    }
    const float dist = 2.2f;
    const std::array<float, 3> lampCenter{gapDir[0] * dist, gapDir[1] * dist, -2.85f + gapDir[2] * dist};
    const std::array<RoomBox, 4> gapSlabs{{
        roomSlabs[0],
        {.bmin = {-3.0f, -2.0f, -3.20f}, .bmax = {3.0f, 2.0f, -3.001f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
        roomSlabs[2],
        {.bmin = {lampCenter[0] - 0.25f, lampCenter[1] - 0.25f, lampCenter[2] - 0.15f},
         .bmax = {lampCenter[0] + 0.25f, lampCenter[1] + 0.25f, lampCenter[2] + 0.15f},
         .normal = {0, 0, -1},
         .albedo = {0.0f, 0.0f, 0.0f},
         .emissive = {36.0f, 0.0f, 0.0f}},
    }};
    const auto upGap = buildRoomSurfaceCache(cfgGap, gapSlabs, 6U, 61U);
    const auto gapF8 = whiteCrop(renderFramesWith(upGap, 6U, 8, noLight, false, false, 0.70f, 0U, 1U, 0.0f,
                                                  WorldProbeDebugMode::ScreenOnlyGi, false, 1.0f, 16U));
    const auto gapF12 = whiteCrop(renderFramesWith(upGap, 6U, 4, noLight, false, false, 0.70f, 0U, 1U, 0.0f,
                                                   WorldProbeDebugMode::ScreenOnlyGi, true, 1.0f, 16U));
    INFO("Spec 0280 R3 between-axes lamp bestMinDot=" << bestMinDot << " f8(r,g)=(" << gapF8.r << "," << gapF8.g
         << ") f12(r,g)=(" << gapF12.r << "," << gapF12.g << ")");
    CHECK((gapF8.nonFinite == 0U && gapF12.nonFinite == 0U));
    CHECK(gapF8.r > 0.06);
    CHECK(gapF8.r > gapF8.g * 2.0);
    CHECK(gapF12.r > 0.06);
    CHECK(std::abs(gapF12.r - gapF8.r) / std::max(gapF8.r, 1e-4) < 0.25);
  }

  // Sub-check L (Spec 0284 / ADR 0321): 64x32x64 m Far Cascade 1 renders real red bounce at z = -16 m (outside
  // Near 16x8x16 m), fades Near ScreenProbe cleanly before the Near edge, stays < 16 MiB under Fatal VVL, and
  // supports independent Far-only zero-pop carry-over scrolling without touching Near ROMA or Near probes.
  {
    Mesh farBackMesh =
        buildQuadMesh(gpu, {-20, -12, -16}, {16, -12, -16}, {16, 10, -16}, {-20, 10, -16}, {0, 0, 1}, {1, 0, 0});
    std::vector<DrawItem> farDraws = {
        {.mesh = &farBackMesh, .material = &whiteMat, .objectToWorld = idMat},
    };
    const std::array<RoomBox, 3> farLitSlabs{{
        {.bmin = {-14.0f, -8.0f, -16.6f},
         .bmax = {10.0f, 8.0f, -16.1f},
         .normal = {0, 0, 1},
         .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-10.0f, -6.0f, -16.0f},
         .bmax = {-8.5f, 6.0f, -9.5f},
         .normal = {1, 0, 0},
         .albedo = {0.10f, 0.0f, 0.0f},
         .emissive = {24.0f, 0.0f, 0.0f}},
        {.bmin = {-12.0f, -5.5f, -16.0f},
         .bmax = {8.0f, -4.2f, -9.5f},
         .normal = {0, 1, 0},
         .albedo = {0.10f, 0.0f, 0.0f},
         .emissive = {12.0f, 0.0f, 0.0f}},
    }};
    const std::array<RoomBox, 1> farDarkSlabs{{
        {.bmin = {-14.0f, -8.0f, -16.6f},
         .bmax = {10.0f, 8.0f, -16.1f},
         .normal = {0, 0, 1},
         .albedo = {0.75f, 0.75f, 0.75f}},
    }};

    WorldProbeGridConfig cfgNear = WorldProbeGridConfig::bistroLocal128();
    WorldProbeGridConfig cfgFar = WorldProbeGridConfig::bistroFar64();

    // 1) Near-only baseline at z = -16 m (strictly outside Near [-8, +8]): GI must be 0.
    const auto upNearOnly = buildRoomSurfaceCache(cfgNear, roomSlabs, 7U, 70U);
    const auto nearOnlyFarWall = whiteCrop(renderFramesWith(upNearOnly, 7U, 2, noLight, false, false, 0.0f, 0U, 1U,
                                                            0.0f, WorldProbeDebugMode::GiOnly, false, 1.0f, 16U,
                                                            &farDraws));
    CHECK(nearOnlyFarWall.nonFinite == 0U);
    CHECK(nearOnlyFarWall.r < 0.005);

    // 2) Two-cascade (Near 128^3 + Far 64^3) at z = -16 m: captures real Far red bounce, WorldWeight > 0.85, ScreenWeight ~ 0.
    auto upTwo = buildRoomSurfaceCache(cfgNear, roomSlabs, 8U, 80U);
    upTwo.farCascade = std::make_shared<SceneSurfaceCacheUpload>(buildRoomSurfaceCache(cfgFar, farLitSlabs, 8U, 1U));
    const auto farGiStats = whiteCrop(renderFramesWith(upTwo, 8U, 4, noLight, false, false, 0.70f, 0U, 1U, 0.5f,
                                                       WorldProbeDebugMode::GiOnly, false, 1.0f, 16U, &farDraws));
    auto& pw = view.deferredLive.probeWorld;
    CHECK(pw.farCascadeEnabled);
    CHECK(pw.bytes < 16ULL * 1024ULL * 1024ULL);
    CHECK(pw.bytes < kDeferredGiBudget);
    CHECK(farGiStats.nonFinite == 0U);
    CHECK(farGiStats.r > 0.10);
    CHECK(farGiStats.r > farGiStats.g * 2.0);

    const auto farWorldW = whiteCrop(renderFramesWith(upTwo, 8U, 1, noLight, false, false, 0.70f, 0U, 1U, 0.5f,
                                                      WorldProbeDebugMode::WorldWeight, true, 1.0f, 16U, &farDraws));
    const auto farScreenW = whiteCrop(renderFramesWith(upTwo, 8U, 1, noLight, false, false, 0.70f, 0U, 1U, 0.5f,
                                                       WorldProbeDebugMode::ScreenWeight, true, 1.0f, 16U, &farDraws));
    CHECK(farWorldW.r > 0.85);
    CHECK(farScreenW.r < 0.01);

    // 3) Far-only scroll (+4.0 m on Z -> dCell={0,0,1}) with dark slabs & unchanged Near revision:
    // Near is untouched (dirtyAxisMask==0, pendingCarryOverRefresh==false), Far carries over converged red bounce.
    cfgFar.volumeCenter = {0.0f, 0.0f, 4.0f};
    cfgFar.gridOrigin = {-30.0f, -14.0f, -26.0f};
    auto upFarScroll = upTwo;
    upFarScroll.farCascade =
        std::make_shared<SceneSurfaceCacheUpload>(buildRoomSurfaceCache(cfgFar, farDarkSlabs, 8U, 2U));
    REQUIRE(pw.uploadSceneSurfaceCache(gpu, upFarScroll));
    CHECK(pw.farPendingCarryOverRefresh);
    CHECK(pw.farPendingScrollShift == std::array<std::int32_t, 3>{0, 0, 1});
    CHECK_FALSE(pw.pendingCarryOverRefresh);
    CHECK(pw.dirtyAxisMask == 0U);
    CHECK(pw.farDirtyAxisMask == 0xFFFFU);

    const auto carryFarStats = whiteCrop(renderFramesWith(upFarScroll, 8U, 1, noLight, false, false, 0.75f, 0U, 1U,
                                                          0.5f, WorldProbeDebugMode::GiOnly, true, 1.0f, 16U,
                                                          &farDraws));
    CHECK_FALSE(pw.farPendingCarryOverRefresh);
    CHECK(carryFarStats.nonFinite == 0U);
    CHECK(carryFarStats.r > 0.35 * farGiStats.r);
    CHECK(carryFarStats.r > carryFarStats.g * 2.0);

    // 4) Near-only scroll (+2.0 m on X -> dCell={2,0,0}) with unchanged Far shared_ptr: Far stays untouched.
    cfgNear.volumeCenter = {2.0f, 0.0f, 0.0f};
    cfgNear.gridOrigin = {-5.5f, -3.5f, -7.5f};
    auto upNearScroll = buildRoomSurfaceCache(cfgNear, roomSlabs, 8U, 81U);
    upNearScroll.farCascade = upFarScroll.farCascade;
    REQUIRE(pw.uploadSceneSurfaceCache(gpu, upNearScroll));
    CHECK(pw.pendingCarryOverRefresh);
    CHECK(pw.pendingScrollShift == std::array<std::int32_t, 3>{2, 0, 0});
    CHECK_FALSE(pw.farPendingCarryOverRefresh);
    CHECK(pw.dirtyAxisMask == 0xFFFFU);
    CHECK(pw.farDirtyAxisMask == 0U);
  }

  // Sub-check M (Spec 0287 / ADR 0324 D1): Near->Far ray continuation in BOTH WorldProbe (0 new bindings) and
  // ScreenProbe (b14 prevWorldSlots). An open Near white wall under bright blue skyEnvCube leaks blue sky when
  // Near-only; surrounding it with a closed 12 m Far red emissive enclosure (strictly outside Near 8 m, inside
  // Far 32 m) suppresses >75% blue sky leak and brings real Far red bounce into Near WorldProbe & ScreenProbe.
  {
    const std::array<RoomBox, 2> nearWhiteSlabs{{
        {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
    }};
    std::vector<DrawItem> whiteDraws = {
        {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat},
        {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat},
    };
    const std::array<RoomBox, 6> farRedEnclosure{{
        {.bmin = {-13.5f, -11.0f, 11.5f}, .bmax = {13.5f, 11.0f, 13.5f}, .normal = {0, 0, -1}, .albedo = {0.1f, 0.0f, 0.0f}, .emissive = {12.0f, 0.0f, 0.0f}},
        {.bmin = {-13.5f, -11.0f, -13.5f}, .bmax = {13.5f, 11.0f, -11.5f}, .normal = {0, 0, 1}, .albedo = {0.1f, 0.0f, 0.0f}, .emissive = {12.0f, 0.0f, 0.0f}},
        {.bmin = {11.5f, -11.0f, -13.5f}, .bmax = {13.5f, 11.0f, 13.5f}, .normal = {-1, 0, 0}, .albedo = {0.1f, 0.0f, 0.0f}, .emissive = {12.0f, 0.0f, 0.0f}},
        {.bmin = {-13.5f, -11.0f, -13.5f}, .bmax = {-11.5f, 11.0f, 13.5f}, .normal = {1, 0, 0}, .albedo = {0.1f, 0.0f, 0.0f}, .emissive = {12.0f, 0.0f, 0.0f}},
        {.bmin = {-13.5f, 9.5f, -13.5f}, .bmax = {13.5f, 11.5f, 13.5f}, .normal = {0, -1, 0}, .albedo = {0.1f, 0.0f, 0.0f}, .emissive = {12.0f, 0.0f, 0.0f}},
        {.bmin = {-13.5f, -11.5f, -13.5f}, .bmax = {13.5f, -9.5f, 13.5f}, .normal = {0, 1, 0}, .albedo = {0.1f, 0.0f, 0.0f}, .emissive = {12.0f, 0.0f, 0.0f}},
    }};

    const WorldProbeGridConfig cfgNear = WorldProbeGridConfig::bistroLocal128();
    const WorldProbeGridConfig cfgFar = WorldProbeGridConfig::bistroFar64();

    // 1) Near-only baseline under bright blue skyEnvCube: escaping Near rays sample blue sky.
    const auto upNearOpen = buildRoomSurfaceCache(cfgNear, nearWhiteSlabs, 9U, 90U);
    const auto nearOnlyWorld = whiteCrop(renderFramesWith(upNearOpen, 9U, 4, noLight, true, false, 0.0f, 0U, 1U, 0.0f,
                                                          WorldProbeDebugMode::GiOnly, false, 0.0f, 16U, &whiteDraws));
    const auto nearOnlyScreen = whiteCrop(renderFramesWith(upNearOpen, 9U, 4, noLight, true, false, 0.0f, 0U, 1U, 0.0f,
                                                           WorldProbeDebugMode::ScreenOnlyGi, false, 1.0f, 16U, &whiteDraws));
    INFO("Sub-check M near-only world(r,b)=(" << nearOnlyWorld.r << "," << nearOnlyWorld.b << ") screen(r,b)=("
         << nearOnlyScreen.r << "," << nearOnlyScreen.b << ")");
    CHECK((nearOnlyWorld.nonFinite == 0U && nearOnlyScreen.nonFinite == 0U));
    CHECK(nearOnlyWorld.b > 0.15);
    CHECK(nearOnlyWorld.b > nearOnlyWorld.r * 2.0);
    CHECK(nearOnlyScreen.b > 0.15);
    CHECK(nearOnlyScreen.b > nearOnlyScreen.r * 2.0);

    // 2) Near+Far with 12 m Far red enclosure under same bright blue skyEnvCube: sky leak crushed, Far red dominates.
    auto upNearFar = buildRoomSurfaceCache(cfgNear, nearWhiteSlabs, 10U, 100U);
    upNearFar.farCascade = std::make_shared<SceneSurfaceCacheUpload>(buildRoomSurfaceCache(cfgFar, farRedEnclosure, 10U, 1U));
    const auto contWorld = whiteCrop(renderFramesWith(upNearFar, 10U, 6, noLight, true, false, 0.0f, 0U, 1U, 0.0f,
                                                      WorldProbeDebugMode::GiOnly, false, 0.0f, 16U, &whiteDraws));
    const auto contScreen = whiteCrop(renderFramesWith(upNearFar, 10U, 4, noLight, true, false, 0.0f, 0U, 1U, 0.0f,
                                                       WorldProbeDebugMode::ScreenOnlyGi, true, 1.0f, 16U, &whiteDraws));
    INFO("Sub-check M cont world(r,b)=(" << contWorld.r << "," << contWorld.b << ") screen(r,b)=("
         << contScreen.r << "," << contScreen.b << ")");
    CHECK((contWorld.nonFinite == 0U && contScreen.nonFinite == 0U));
    CHECK(view.deferredLive.probeWorld.bytes < 16ULL * 1024ULL * 1024ULL);
    CHECK(contWorld.b < nearOnlyWorld.b * 0.25);
    CHECK(contScreen.b < nearOnlyScreen.b * 0.25);
    CHECK(contWorld.r > 0.15);
    CHECK(contWorld.r > contWorld.b * 3.0);
    CHECK(contScreen.r > 0.15);
    CHECK(contScreen.r > contScreen.b * 3.0);
  }

  // Sub-check N (Spec 0345 / ADR 0379): Mobile Forward-path Near-only ProbeWorld GI (mobileLocal64, <= 3.0 MiB VRAM,
  // 0 G-buffers, opaque depth-write preservation, multi-bounce red bleed, Off retirement, and missing-shader fallback).
  {
    const WorldProbeGridConfig mobileCfg = WorldProbeGridConfig::mobileLocal64();
    const auto mobileUpload = buildRoomSurfaceCache(mobileCfg, roomSlabs, 11U, 110U);
    SceneRenderView fwdView;
    pipeline.ensureLiveAttachments(fwdView, kExt, false, RenderPath::Forward, false);

    // Foreground opaque blue occluder in front of the white back wall verifies opaque depthWriteEnabled == true.
    auto bluePipe = gpu.createPipeline({
        .vertexShader = {shaders.pbrDirectLit.vertexSpirv.data(), shaders.pbrDirectLit.vertexSpirv.size()},
        .fragmentShader = {shaders.pbrDirectLit.fragmentSpirv.data(), shaders.pbrDirectLit.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 3,
    });
    REQUIRE(bluePipe.isOk());
    Material blueMat(std::move(bluePipe.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                     matSampler.value().get(), {0.04f, 0.08f, 0.90f, 1.0f}, 0.0f, 1.0f,
                     MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
                     {0.0f, 0.05f, 1.5f}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());
    Mesh fgOccluder = buildQuadMesh(gpu, {-2.5, -1.8, -0.5}, {-0.6, -1.8, -0.5}, {-0.6, 0.4, -0.5}, {-2.5, 0.4, -0.5},
                                    {0, 0, 1}, {1, 0, 0});
    // Place back wall AFTER foreground occluder so missing depth writes would let the white back wall overwrite blue!
    std::vector<DrawItem> fwdDraws = {
        {.mesh = &fgOccluder, .material = &blueMat, .objectToWorld = idMat},
        {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat},
        {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat},
        {.mesh = &leftMesh, .material = &redMat, .objectToWorld = idMat},
    };
    writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, aspect, dirLight);
    for (int f = 0; f < 8; ++f) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeWorld;
      fx.giQualityTier = GiQualityTier::Low;
      fx.blackSkyBackground = true;
      auto prep = pipeline.prepareLiveView(fwdView, LiveViewPrepareInput{
                                                        .extent = kExt,
                                                        .targetFormat = Format::Rgba8Unorm,
                                                        .renderPathRequest = RenderPath::Forward,
                                                        .camera = camState,
                                                        .effects = fx,
                                                        .hasEnvironment = false,
                                                        .hasDirectionalLight = true,
                                                        .drawItems = fwdDraws,
                                                        .materialsAddedThisFrame = (f == 0),
                                                        .sceneGeneration = 11U,
                                                        .cameraIdentity = 1,
                                                        .enableDeferredPath = false,
                                                        .diffuseGiSurfaceCache = &mobileUpload,
                                                    });
      REQUIRE_FALSE(prep.deferredActive);
      REQUIRE(prep.forwardHasProbeWorldGi);
      REQUIRE(fwdView.forwardProbeWorld.ready());
      CHECK(fwdView.forwardProbeWorld.forwardOnly);
      CHECK(fwdView.forwardProbeWorld.bytes < 3ULL * 1024ULL * 1024ULL);
      fwdView.forwardProbeWorld.staggeredStride = 1U;
      fwdView.forwardProbeWorld.writeParams(fwdView.forwardProbeWorld.makeSceneParams(false, f == 0 ? 0.0f : 0.75f, -1.0f));

      auto target = offscreen.value()->acquireTarget();
      auto cmd = gpu.createCommandList();
      REQUIRE((target.isOk() && cmd.isOk()));
      static_cast<void>(pipeline.recordLiveView(
          fwdView, prep, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *outPipePtr,
              .drawItems = fwdDraws,
              .shadowCasterDrawItems = {},
              .environmentLighting = nullptr,
              .finalColorState = ResourceState::TransferSource,
              .blackSkyBackground = true,
          }));
      REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      pipeline.commitLiveView(fwdView, prep, true);
    }
    const auto fwdImg = readbackLinearHdr(gpu, *rbPipe.value(), *fwdView.hdrColorTarget, *matSampler.value(), kExt);
    const auto fwdOccluder = summarizeRegion(fwdImg, kExt, 35, 60, 58, 86);
    CHECK(fwdOccluder.nonFinite == 0U);
    CHECK(fwdOccluder.b > 0.50);
    CHECK(fwdOccluder.b > 3.0 * fwdOccluder.r);
    const auto fwdBackWall = summarizeRegion(fwdImg, kExt, 88, 128, 42, 88);
    CHECK(fwdBackWall.nonFinite == 0U);
    CHECK(fwdBackWall.r > 0.012);
    CHECK(fwdBackWall.r > 1.35 * fwdBackWall.g);
    CHECK(fwdBackWall.r > 1.35 * fwdBackWall.b);

    // Turning Forward GI Off retires all ProbeWorld GPU buffers to 0 B cleanly.
    {
      ViewEffectsSettings fxOff{};
      fxOff.diffuseGiMode = DiffuseGiMode::Legacy;
      fxOff.giQualityTier = GiQualityTier::Off;
      fxOff.blackSkyBackground = true;
      auto prepOff = pipeline.prepareLiveView(fwdView, LiveViewPrepareInput{
                                                           .extent = kExt,
                                                           .targetFormat = Format::Rgba8Unorm,
                                                           .renderPathRequest = RenderPath::Forward,
                                                           .camera = camState,
                                                           .effects = fxOff,
                                                           .hasEnvironment = false,
                                                           .hasDirectionalLight = true,
                                                           .drawItems = fwdDraws,
                                                           .sceneGeneration = 11U,
                                                           .cameraIdentity = 1,
                                                           .enableDeferredPath = false,
                                                           .diffuseGiSurfaceCache = &mobileUpload,
                                                       });
      CHECK_FALSE(prepOff.forwardHasProbeWorldGi);
      CHECK_FALSE(fwdView.forwardProbeWorld.ready());
      CHECK(fwdView.forwardProbeWorld.bytes == 0ULL);
    }

    // Soft-fallback guard: missing compute shaders return probe-world-shader cleanly in forwardOnly mode.
    RenderPipelineShaderSet emptyShaders{};
    ProbeWorldGiResources missingProbe;
    CHECK_FALSE(missingProbe.prepare(gpu, emptyShaders, kExt, mobileCfg, 0U, false, kDeferredGiBudget, false, false,
                                     nullptr, false, 0U, 0U, true));
    CHECK(missingProbe.refusal == "probe-world-shader");

    pipeline.retireView(fwdView);
  }

  // Sub-check O (Spec 0352 / ADR 0386): Large-world Far-Field Sky Visibility & Macro-Bounce (>32 m Deferred & >6 m
  // Forward mobileLocal64) eliminates cave/overhang sky leaks while preserving open-plateau sky IBL & warm bounce.
  {
    auto packHalf16 = [](float v) -> std::uint16_t {
      const std::uint32_t bits = std::bit_cast<std::uint32_t>(v);
      const std::uint32_t sign = (bits >> 16U) & 0x8000U;
      const std::int32_t exp = static_cast<std::int32_t>((bits >> 23U) & 0xFFU) - 127 + 15;
      const std::uint32_t mant = bits & 0x007FFFFFU;
      if (exp <= 0) return static_cast<std::uint16_t>(sign);
      if (exp >= 31) return static_cast<std::uint16_t>(sign | 0x7BFFU);
      return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(exp) << 10U) | (mant >> 13U));
    };
    const auto packH2 = [&](float a, float b) -> std::uint32_t {
      return static_cast<std::uint32_t>(packHalf16(a)) | (static_cast<std::uint32_t>(packHalf16(b)) << 16U);
    };

    auto ffData = std::make_shared<FarFieldSkyGiData>();
    ffData->dimX = 64U;
    ffData->dimZ = 64U;
    ffData->boundsMinXZ = {-96.0f, -96.0f};
    ffData->boundsMaxXZ = {96.0f, 96.0f};
    ffData->minY = -2.0f;
    ffData->maxY = 16.0f;
    ffData->sceneGeneration = 12U;
    ffData->uploadRevision = 1U;
    ffData->cells.resize(64U * 64U);
    // Left half (ix < 32, x < 0): closed cave under y=8 m roof with warm orange macro walls (skyVisUnder = 0.02).
    // Right half (ix >= 32, x >= 0): open hilltop plateau (skyVisOpen = 0.98, roofCov = 0.0).
    const std::uint32_t caveCell0 = packH2(0.0f, 8.0f);
    const std::uint32_t caveCell1 = 64U | (5U << 8U) | (255U << 16U) | (1U << 24U);
    const std::uint32_t caveCell2 = 220U | (50U << 8U) | (10U << 16U);
    const std::uint32_t caveCell3 = 0xCCCCCCCCU;
    const std::uint32_t openCell0 = packH2(0.0f, 0.0f);
    const std::uint32_t openCell1 = 250U | (250U << 8U) | (0U << 16U) | (1U << 24U);
    const std::uint32_t openCell2 = 128U | (128U << 8U) | (128U << 16U);
    for (std::uint32_t iz = 0U; iz < 64U; ++iz) {
      for (std::uint32_t ix = 0U; ix < 64U; ++ix) {
        ffData->cells[std::size_t{iz} * 64U + ix] =
            (ix < 32U) ? std::array<std::uint32_t, 4>{caveCell0, caveCell1, caveCell2, caveCell3}
                       : std::array<std::uint32_t, 4>{openCell0, openCell1, openCell2, 0U};
      }
    }

    // Distant horizontal floor quad at z = -48 m (well outside +/-8 m Near and +/-32 m Far cascades).
    auto iblPipe = gpu.createPipeline({
        .vertexShader = {shaders.pbrIbl.vertexSpirv.data(), shaders.pbrIbl.vertexSpirv.size()},
        .fragmentShader = {shaders.pbrIbl.fragmentSpirv.data(), shaders.pbrIbl.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 5,
    });
    REQUIRE(iblPipe.isOk());
    Material whiteIblMat(std::move(iblPipe.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                         matSampler.value().get(), {0.75f, 0.75f, 0.75f, 1.0f}, 0.0f, 1.0f,
                         MaterialEnvironmentBinding::Ibl, nullptr, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
                         {0.0f, 0.0f, 0.0f}, MaterialAlphaMode::Opaque, 0.0f, blackTex.get());
    Mesh farFloor = buildQuadMesh(gpu, {-28.0, 0.0, -58.0}, {-28.0, 0.0, -38.0}, {28.0, 0.0, -38.0},
                                  {28.0, 0.0, -58.0}, {0.0, 1.0, 0.0}, {1.0, 0.0, 0.0});
    std::vector<DrawItem> farDraws = {{.mesh = &farFloor, .material = &whiteIblMat, .objectToWorld = idMat}};

    // Bright blue sky IBL environment with zero direct sun on the distant surface (isolates sky IBL + macro bounce).
    const CornellCamera farCam{{0.0, 12.0, -30.0}, {0.0, 0.0, -48.0}, {0.0, 1.0, 0.0}, 1.04719755, 0.05, 200.0};
    const auto farViewM = farCam.viewMatrix();
    const auto farProjM = farCam.projectionMatrix(aspect);
    const ViewCameraState farCamState{farViewM, farProjM, cameraWorldFromView(farViewM, farCam.eye),
                                      {float(farCam.eye.x), float(farCam.eye.y), float(farCam.eye.z)}};
    const LightSetup noDirectSun{};
    writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), farCam, aspect, noDirectSun,
                         {0.10f, 0.20f, 8.0f});

    const FarFieldLightingInput ffLight{
        .hasSun = true,
        .toSunDirection = {0.0f, 1.0f, 0.0f},
        .sunColor = {1.0f, 0.85f, 0.70f},
        .sunIntensity = 4.0f,
        .skyAmbientIrradiance = {0.05f, 0.08f, 0.50f},
        .bounceScale = 0.65f,
        .skyOcclusionStrength = 1.0f,
    };

    // 1. Deferred ProbeWorld + FarFieldSkyGi vs GI Off baseline at 48 m.
    const WorldProbeGridConfig mobileCfg = WorldProbeGridConfig::mobileLocal64();
    auto upWithFf = buildRoomSurfaceCache(mobileCfg, roomSlabs, 12U, 120U);
    upWithFf.farField = ffData;

    SceneRenderView ffDefView;
    pipeline.ensureLiveAttachments(ffDefView, kExt, false, RenderPath::Deferred, false);
    auto runDefFar = [&](DiffuseGiMode mode, const SceneSurfaceCacheUpload* up) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = mode;
      fx.giQualityTier = mode == DiffuseGiMode::Legacy ? GiQualityTier::Off : GiQualityTier::Low;
      fx.blackSkyBackground = false;
      const int frames = (mode == DiffuseGiMode::Legacy) ? 1 : 4;
      for (int f = 0; f < frames; ++f) {
        auto prep = pipeline.prepareLiveView(ffDefView, LiveViewPrepareInput{
                                                            .extent = kExt,
                                                            .targetFormat = Format::Rgba8Unorm,
                                                            .renderPathRequest = RenderPath::Deferred,
                                                            .camera = farCamState,
                                                            .effects = fx,
                                                            .hasEnvironment = true,
                                                            .hasDirectionalLight = false,
                                                            .drawItems = farDraws,
                                                            .materialsAddedThisFrame = (f == 0),
                                                            .sceneGeneration = 12U,
                                                            .cameraIdentity = 1,
                                                            .enableDeferredPath = true,
                                                            .diffuseGiSurfaceCache = up,
                                                            .diffuseGiFarFieldLighting = ffLight,
                                                        });
        REQUIRE(prep.deferredActive);
        if (mode != DiffuseGiMode::Legacy) {
          REQUIRE(prep.deferredHasProbeWorldGi);
          REQUIRE(ffDefView.deferredLive.probeWorld.farFieldUploaded);
          CHECK(ffDefView.deferredLive.probeWorld.bytes < 3ULL * 1024ULL * 1024ULL);
        }
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        REQUIRE((target.isOk() && cmd.isOk()));
        static_cast<void>(pipeline.recordLiveView(
            ffDefView, prep, *cmd.value(), *target.value(),
            LiveViewRecordBindings{
                .cameraUniformBuffer = *camBuf.value(),
                .outputTransformPipeline = *outPipePtr,
                .drawItems = farDraws,
                .shadowCasterDrawItems = {},
                .environmentLighting = &envLight,
                .finalColorState = ResourceState::TransferSource,
                .blackSkyBackground = false,
            }));
        REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
        pipeline.commitLiveView(ffDefView, prep, true);
      }
      return readbackLinearHdr(gpu, *rbPipe.value(), *ffDefView.hdrColorTarget, *matSampler.value(), kExt);
    };

    const auto imgOff = runDefFar(DiffuseGiMode::Legacy, nullptr);
    const auto imgDefFf = runDefFar(DiffuseGiMode::ProbeWorld, &upWithFf);
    const auto offLeft = summarizeRegion(imgOff, kExt, 26, 62, 58, 70);
    const auto ffCave = summarizeRegion(imgDefFf, kExt, 26, 62, 58, 70);
    const auto ffOpen = summarizeRegion(imgDefFf, kExt, 98, 134, 58, 70);
    INFO("Sub-check O Deferred offLeft.b=" << offLeft.b << " ffCave(r,b)=(" << ffCave.r << "," << ffCave.b
         << ") ffOpen(r,b)=(" << ffOpen.r << "," << ffOpen.b << ")");
    CHECK((ffCave.nonFinite == 0U && ffOpen.nonFinite == 0U));
    CHECK(offLeft.b > 0.10);
    CHECK(ffCave.b < offLeft.b * 0.35);
    CHECK(ffCave.b < ffOpen.b * 0.35);
    CHECK(ffOpen.b > offLeft.b * 0.75);
    CHECK(ffCave.r > ffCave.b * 1.5);  // Warm sunlit macro bounce inside shadowed cave

    // 2. Forward ProbeWorld (mobileLocal64 + 64x64 FarField < 3.0 MiB) eliminates 48 m sky leak beyond +/-6 m Near.
    SceneRenderView ffFwdView;
    pipeline.ensureLiveAttachments(ffFwdView, kExt, false, RenderPath::Forward, false);
    for (int f = 0; f < 4; ++f) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeWorld;
      fx.giQualityTier = GiQualityTier::Low;
      fx.blackSkyBackground = false;
      auto prep = pipeline.prepareLiveView(ffFwdView, LiveViewPrepareInput{
                                                          .extent = kExt,
                                                          .targetFormat = Format::Rgba8Unorm,
                                                          .renderPathRequest = RenderPath::Forward,
                                                          .camera = farCamState,
                                                          .effects = fx,
                                                          .hasEnvironment = true,
                                                          .hasDirectionalLight = false,
                                                          .drawItems = farDraws,
                                                          .materialsAddedThisFrame = (f == 0),
                                                          .sceneGeneration = 12U,
                                                          .cameraIdentity = 1,
                                                          .enableDeferredPath = false,
                                                          .diffuseGiSurfaceCache = &upWithFf,
                                                          .diffuseGiFarFieldLighting = ffLight,
                                                      });
      REQUIRE_FALSE(prep.deferredActive);
      REQUIRE(prep.forwardHasProbeWorldGi);
      REQUIRE(ffFwdView.forwardProbeWorld.farFieldUploaded);
      CHECK(ffFwdView.forwardProbeWorld.bytes < 3ULL * 1024ULL * 1024ULL);
      auto target = offscreen.value()->acquireTarget();
      auto cmd = gpu.createCommandList();
      REQUIRE((target.isOk() && cmd.isOk()));
      static_cast<void>(pipeline.recordLiveView(
          ffFwdView, prep, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *outPipePtr,
              .drawItems = farDraws,
              .shadowCasterDrawItems = {},
              .environmentLighting = &envLight,
              .finalColorState = ResourceState::TransferSource,
              .blackSkyBackground = false,
          }));
      REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      pipeline.commitLiveView(ffFwdView, prep, true);
    }
    const auto imgFwdFf = readbackLinearHdr(gpu, *rbPipe.value(), *ffFwdView.hdrColorTarget, *matSampler.value(), kExt);
    const auto fwdCave = summarizeRegion(imgFwdFf, kExt, 26, 62, 58, 70);
    const auto fwdOpen = summarizeRegion(imgFwdFf, kExt, 98, 134, 58, 70);
    INFO("Sub-check O Forward fwdCave(r,b)=(" << fwdCave.r << "," << fwdCave.b
         << ") fwdOpen(r,b)=(" << fwdOpen.r << "," << fwdOpen.b << ")");
    CHECK((fwdCave.nonFinite == 0U && fwdOpen.nonFinite == 0U));
    CHECK(fwdCave.b < fwdOpen.b * 0.35);
    CHECK(fwdCave.r > fwdCave.b * 1.5);

    pipeline.retireView(ffFwdView);
    pipeline.retireView(ffDefView);
  }

  pipeline.retireView(view);
  pipeline.shutdown();
  REQUIRE(gpu.waitIdle().isOk());
}
