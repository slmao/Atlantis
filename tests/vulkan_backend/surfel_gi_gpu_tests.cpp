// Spec 0290 / ADR 0326 + Spec 0301 / ADR 0336: Fatal-VVL GPU verification of persistent world-space Surfel GI
// (Wave 10A/10B): budgets, energy conservation, free-list integrity, multi-surface separation, tile depth-mask
// culling, spatial filter smoothness, offscreen persistence, light-switch T90 <= 8, and dynamic BOM recycling.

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
#include <cstdio>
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

std::array<float, 3> unpackRgb9e5Cpu(std::uint32_t packed) noexcept {
  const int expShared = static_cast<int>((packed >> 27U) & 0x1FU) - 24;
  const float scale = std::exp2(static_cast<float>(expShared));
  return {
      static_cast<float>(packed & 0x1FFU) * scale,
      static_cast<float>((packed >> 9U) & 0x1FFU) * scale,
      static_cast<float>((packed >> 18U) & 0x1FFU) * scale,
  };
}

std::array<float, 3> unpackOctNormal16Cpu(std::uint32_t packed) noexcept {
  float ox = (static_cast<float>(packed & 0xFFFFU) / 65535.0f) * 2.0f - 1.0f;
  float oy = (static_cast<float>((packed >> 16U) & 0xFFFFU) / 65535.0f) * 2.0f - 1.0f;
  float oz = 1.0f - std::abs(ox) - std::abs(oy);
  if (oz < 0.0f) {
    const float sx = ox >= 0.0f ? 1.0f : -1.0f;
    const float sy = oy >= 0.0f ? 1.0f : -1.0f;
    const float tx = (1.0f - std::abs(oy)) * sx;
    const float ty = (1.0f - std::abs(ox)) * sy;
    ox = tx;
    oy = ty;
  }
  const float len = std::sqrt(ox * ox + oy * oy + oz * oz);
  return len > 1e-6f ? std::array<float, 3>{ox / len, oy / len, oz / len} : std::array<float, 3>{0.0f, 1.0f, 0.0f};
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

Mesh buildUnitCubeMesh(Device& device) {
  struct FaceSpec {
    std::array<Vec3, 4> p;
    Vec3 n;
    Vec3 t;
  };
  constexpr double h = 0.5;
  const std::array<FaceSpec, 6> faces{{
      {{Vec3{-h, -h, h}, Vec3{h, -h, h}, Vec3{h, h, h}, Vec3{-h, h, h}}, {0, 0, 1}, {1, 0, 0}},
      {{Vec3{h, -h, -h}, Vec3{-h, -h, -h}, Vec3{-h, h, -h}, Vec3{h, h, -h}}, {0, 0, -1}, {-1, 0, 0}},
      {{Vec3{h, -h, h}, Vec3{h, -h, -h}, Vec3{h, h, -h}, Vec3{h, h, h}}, {1, 0, 0}, {0, 0, -1}},
      {{Vec3{-h, -h, -h}, Vec3{-h, -h, h}, Vec3{-h, h, h}, Vec3{-h, h, -h}}, {-1, 0, 0}, {0, 0, 1}},
      {{Vec3{-h, h, h}, Vec3{h, h, h}, Vec3{h, h, -h}, Vec3{-h, h, -h}}, {0, 1, 0}, {1, 0, 0}},
      {{Vec3{-h, -h, -h}, Vec3{h, -h, -h}, Vec3{h, -h, h}, Vec3{-h, -h, h}}, {0, -1, 0}, {1, 0, 0}},
  }};
  std::array<MeshVertex60, 24> v{};
  std::array<std::uint16_t, 36> idx{};
  const std::array<std::array<float, 2>, 4> uvs{{{0, 0}, {1, 0}, {1, 1}, {0, 1}}};
  for (std::size_t f = 0; f < 6; ++f) {
    for (std::size_t i = 0; i < 4; ++i) {
      const Vec3 pt = faces[f].p[i];
      v[f * 4 + i] = MeshVertex60{{float(pt.x), float(pt.y), float(pt.z)},
                                  {1, 1, 1},
                                  {uvs[i][0], uvs[i][1]},
                                  {float(faces[f].n.x), float(faces[f].n.y), float(faces[f].n.z)},
                                  {float(faces[f].t.x), float(faces[f].t.y), float(faces[f].t.z), 1.0f}};
    }
    const auto base = static_cast<std::uint16_t>(f * 4);
    idx[f * 6 + 0] = base + 0;
    idx[f * 6 + 1] = base + 1;
    idx[f * 6 + 2] = base + 2;
    idx[f * 6 + 3] = base + 0;
    idx[f * 6 + 4] = base + 2;
    idx[f * 6 + 5] = base + 3;
  }
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(v)});
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(idx), .indexType = IndexType::Uint16});
  REQUIRE((vb.isOk() && ib.isOk()));
  std::memcpy(vb.value()->mappedData(), v.data(), sizeof(v));
  std::memcpy(ib.value()->mappedData(), idx.data(), sizeof(idx));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 36U, {0, 0, 0},
              MeshLocalBounds{{-0.5f, -0.5f, -0.5f}, {0.5f, 0.5f, 0.5f}});
}

std::array<float, 16> makeTranslateRotateY(float tx, float ty, float tz, float yawRad) noexcept {
  const float c = std::cos(yawRad);
  const float s = std::sin(yawRad);
  return {c, 0.0f, -s, 0.0f,
          0.0f, 1.0f, 0.0f, 0.0f,
          s, 0.0f, c, 0.0f,
          tx, ty, tz, 1.0f};
}

struct ReadbackSurfel {
  std::array<float, 3> pos{};
  float radius = 0.0f;
  std::uint32_t octNormal = 0U;
  std::uint32_t state = 0U;
  std::uint32_t lastVisibleFrame = 0U;
  std::uint32_t lastLitFrame = 0U;
  std::uint32_t irrXY = 0U;
  std::uint32_t irrZW = 0U;
  std::uint32_t momentsHalf = 0U;
  std::uint32_t bentAndConf = 0U;
  std::uint32_t litVersion = 0U;
};

float unpackHalf16Cpu(std::uint16_t h) noexcept {
  const std::uint32_t sign = (static_cast<std::uint32_t>(h & 0x8000U)) << 16U;
  const std::uint32_t exp = (h >> 10U) & 0x1FU;
  const std::uint32_t mant = h & 0x03FFU;
  std::uint32_t bits = 0U;
  if (exp == 0U) {
    if (mant != 0U) {
      int e = -14;
      std::uint32_t m = mant;
      while ((m & 0x0400U) == 0U) {
        m <<= 1U;
        --e;
      }
      bits = sign | (static_cast<std::uint32_t>(e + 127) << 23U) | ((m & 0x03FFU) << 13U);
    } else {
      bits = sign;
    }
  } else if (exp == 31U) {
    bits = sign | 0x7F800000U | (mant << 13U);
  } else {
    bits = sign | ((exp + 112U) << 23U) | (mant << 13U);
  }
  return std::bit_cast<float>(bits);
}

std::vector<ReadbackSurfel> readbackSurfelPool(Device& device, Buffer& poolBuf, std::uint32_t count) {
  const std::size_t bytes = std::size_t{count} * 64U;
  auto rb = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = device.createCommandList();
  REQUIRE((rb.isOk() && cmd.isOk()));
  RenderGraphBuilder g;
  const auto rSrc = g.declareResource("surfel_pool_src");
  const auto pCopy = g.declarePass("surfel_pool_copy");
  g.reads(pCopy, rSrc, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(poolBuf, *rb.value(), bytes, 0U, 0U); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .incomingState = ResourceState::ComputeShaderRead,
            .finalState = ResourceState::ComputeShaderRead,
            .buffer = &poolBuf}},
          *cmd.value());
  REQUIRE((device.submitCompute(std::move(cmd.value())).isOk() && device.waitIdle().isOk()));
  const auto* raw = static_cast<const std::uint8_t*>(rb.value()->mappedData());
  std::vector<ReadbackSurfel> out(count);
  for (std::uint32_t i = 0U; i < count; ++i) {
    const auto* p = raw + std::size_t{i} * 64U;
    std::memcpy(out[i].pos.data(), p + 0U, 12U);
    std::memcpy(&out[i].radius, p + 12U, 4U);
    std::memcpy(&out[i].octNormal, p + 16U, 4U);
    std::memcpy(&out[i].state, p + 20U, 4U);
    std::memcpy(&out[i].lastVisibleFrame, p + 24U, 4U);
    std::memcpy(&out[i].lastLitFrame, p + 28U, 4U);
    std::memcpy(&out[i].irrXY, p + 32U, 4U);
    std::memcpy(&out[i].irrZW, p + 36U, 4U);
    std::memcpy(&out[i].momentsHalf, p + 40U, 4U);
    std::memcpy(&out[i].bentAndConf, p + 44U, 4U);
    std::memcpy(&out[i].litVersion, p + 60U, 4U);
  }
  return out;
}

struct SurfelPatchEdit {
  std::uint32_t index = 0U;
  std::uint32_t state = 0U;
  std::uint32_t lastLitFrame = 0U;
  bool patchMoments = false;
  std::uint32_t momentsHalf = 0U;
  bool patchBentAndConf = false;
  std::uint32_t bentAndConf = 0U;
};

void patchSurfelPoolMomentsAndStates(Device& device, Buffer& poolBuf, std::uint32_t count,
                                     const std::vector<SurfelPatchEdit>& edits) {
  const std::size_t bytes = std::size_t{count} * 64U;
  auto rb = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto stg = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = bytes});
  auto cmd1 = device.createCommandList();
  auto cmd2 = device.createCommandList();
  REQUIRE((rb.isOk() && stg.isOk() && cmd1.isOk() && cmd2.isOk()));
  {
    RenderGraphBuilder g;
    const auto rSrc = g.declareResource("pool_rd2");
    const auto p = g.declarePass("pool_rd_cp2");
    g.reads(p, rSrc, ResourceState::TransferSource);
    g.setExecute(p, [&](CommandList& c) { c.copyBuffer(poolBuf, *rb.value(), bytes, 0U, 0U); });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = &poolBuf}},
            *cmd1.value());
    REQUIRE((device.submitCompute(std::move(cmd1.value())).isOk() && device.waitIdle().isOk()));
  }
  std::vector<std::uint8_t> buf(bytes);
  std::memcpy(buf.data(), rb.value()->mappedData(), bytes);
  for (const auto& e : edits) {
    if (e.index >= count) continue;
    auto* base = buf.data() + std::size_t{e.index} * 64U;
    std::memcpy(base + 20U, &e.state, 4U);
    std::memcpy(base + 28U, &e.lastLitFrame, 4U);
    if (e.patchMoments) std::memcpy(base + 40U, &e.momentsHalf, 4U);
    if (e.patchBentAndConf) std::memcpy(base + 44U, &e.bentAndConf, 4U);
  }
  std::memcpy(stg.value()->mappedData(), buf.data(), bytes);
  {
    RenderGraphBuilder g;
    const auto rDst = g.declareResource("pool_wr2");
    const auto p = g.declarePass("pool_wr_cp2");
    g.writes(p, rDst, ResourceState::TransferDestination);
    g.setExecute(p, [&](CommandList& c) { c.copyBuffer(*stg.value(), poolBuf, bytes, 0U, 0U); });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = &poolBuf}},
            *cmd2.value());
    REQUIRE((device.submitCompute(std::move(cmd2.value())).isOk() && device.waitIdle().isOk()));
  }
}

void patchSurfelPoolStates(Device& device, Buffer& poolBuf, std::uint32_t count,
                           const std::vector<std::pair<std::uint32_t, std::pair<std::uint32_t, std::uint32_t>>>& edits) {
  const std::size_t bytes = std::size_t{count} * 64U;
  auto rb = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto stg = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = bytes});
  auto cmd1 = device.createCommandList();
  auto cmd2 = device.createCommandList();
  REQUIRE((rb.isOk() && stg.isOk() && cmd1.isOk() && cmd2.isOk()));
  {
    RenderGraphBuilder g;
    const auto rSrc = g.declareResource("pool_rd");
    const auto p = g.declarePass("pool_rd_cp");
    g.reads(p, rSrc, ResourceState::TransferSource);
    g.setExecute(p, [&](CommandList& c) { c.copyBuffer(poolBuf, *rb.value(), bytes, 0U, 0U); });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = &poolBuf}},
            *cmd1.value());
    REQUIRE((device.submitCompute(std::move(cmd1.value())).isOk() && device.waitIdle().isOk()));
  }
  std::vector<std::uint8_t> buf(bytes);
  std::memcpy(buf.data(), rb.value()->mappedData(), bytes);
  for (const auto& [idx, stateAndLit] : edits) {
    if (idx >= count) continue;
    std::memcpy(buf.data() + std::size_t{idx} * 64U + 20U, &stateAndLit.first, 4U);
    std::memcpy(buf.data() + std::size_t{idx} * 64U + 28U, &stateAndLit.second, 4U);
  }
  std::memcpy(stg.value()->mappedData(), buf.data(), bytes);
  {
    RenderGraphBuilder g;
    const auto rDst = g.declareResource("pool_wr");
    const auto p = g.declarePass("pool_wr_cp");
    g.writes(p, rDst, ResourceState::TransferDestination);
    g.setExecute(p, [&](CommandList& c) { c.copyBuffer(*stg.value(), poolBuf, bytes, 0U, 0U); });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = &poolBuf}},
            *cmd2.value());
    REQUIRE((device.submitCompute(std::move(cmd2.value())).isOk() && device.waitIdle().isOk()));
  }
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
  std::array<float, 3> ptPosition{0.0f, 0.0f, 0.0f};
  float ptRange = 8.0f;
  std::array<float, 3> ptColor{1.0f, 1.0f, 1.0f};
  float ptIntensity = 0.0f;
  bool spotEnabled = false;
  std::array<float, 3> spotDirection{0.0f, 0.0f, -1.0f};
  std::uint32_t packedSpotCones = 0U;  // 0 = omnidirectional point; else (f16(invCosSpan) << 16) | f16(cosOuter)
};

constexpr std::size_t kCameraUniformSpotOffset = 13648;

[[nodiscard]] std::uint16_t floatToHalf16(float value) noexcept {
  const std::uint32_t bits = std::bit_cast<std::uint32_t>(value);
  const std::uint32_t sign = (bits >> 16U) & 0x8000U;
  const std::uint32_t exp = (bits >> 23U) & 0xFFU;
  const std::uint32_t mant = bits & 0x7FFFFFU;
  if (exp == 0xFFU) return static_cast<std::uint16_t>(sign | 0x7C00U | (mant != 0U ? 0x0200U : 0U));
  const int halfExp = static_cast<int>(exp) - 127 + 15;
  if (halfExp >= 31) return static_cast<std::uint16_t>(sign | 0x7BFFU);
  if (halfExp <= 0) return static_cast<std::uint16_t>(sign);
  return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(halfExp) << 10U) | (mant >> 13U));
}

[[nodiscard]] std::uint32_t packSpotCone(float innerRad, float outerRad) noexcept {
  const float cosOuter = std::cos(outerRad);
  const float cosInner = std::cos(innerRad);
  const float invSpan = 1.0f / std::max(cosInner - cosOuter, 1e-4f);
  return static_cast<std::uint32_t>(floatToHalf16(cosOuter)) |
         (static_cast<std::uint32_t>(floatToHalf16(invSpan)) << 16U);
}

void writeCameraAndLights(Buffer& cameraBuf, Buffer& shadowLightBuf, const CornellCamera& cam, double aspect,
                          const LightSetup& lights) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  const auto view = cam.viewMatrix();
  const auto proj = cam.projectionMatrix(aspect);
  const std::array<float, 3> eye{float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)};
  std::memcpy(dst + 0, view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  std::memcpy(dst + 2224, eye.data(), 12);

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
    if (lights.spotEnabled && lights.packedSpotCones != 0U) {
      const Vec3 sDir = Vec3{lights.spotDirection[0], lights.spotDirection[1], lights.spotDirection[2]}.normalized();
      const float dir3[3] = {float(sDir.x), float(sDir.y), float(sDir.z)};
      std::memcpy(dst + kCameraUniformSpotOffset, dir3, sizeof(dir3));
      std::memcpy(dst + kCameraUniformSpotOffset + 12, &lights.packedSpotCones, sizeof(lights.packedSpotCones));
    }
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

std::vector<std::uint8_t> readbackBufferBytes(Device& device, Buffer& srcBuf, std::size_t bytes = 0U,
                                              ResourceState state = ResourceState::ComputeShaderRead) {
  const std::size_t copyBytes = (bytes == 0U) ? srcBuf.sizeBytes() : bytes;
  auto rb = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = copyBytes});
  auto cmd = device.createCommandList();
  REQUIRE((rb.isOk() && cmd.isOk()));
  RenderGraphBuilder g;
  const auto rSrc = g.declareResource("buf_src");
  const auto pCopy = g.declarePass("buf_copy");
  g.reads(pCopy, rSrc, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(srcBuf, *rb.value(), copyBytes, 0U, 0U); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .incomingState = state,
            .finalState = state,
            .buffer = &srcBuf}},
          *cmd.value());
  REQUIRE((device.submitCompute(std::move(cmd.value())).isOk() && device.waitIdle().isOk()));
  std::vector<std::uint8_t> out(copyBytes);
  std::memcpy(out.data(), rb.value()->mappedData(), copyBytes);
  return out;
}

std::array<std::uint32_t, 16> readbackSurfelMetaHeader(Device& device, Buffer& metaBuf) {
  const auto bytes = readbackBufferBytes(device, metaBuf, 16U * sizeof(std::uint32_t));
  std::array<std::uint32_t, 16> header{};
  std::memcpy(header.data(), bytes.data(), bytes.size());
  return header;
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

TEST_CASE("Spec 0290 GPU R1-R5: ProbeSurfel budgets, energy, multi-surface, offscreen persistence & recycling",
          "[vulkan_backend][diffuse_gi][surfel][gpu]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const RenderPipelineShaderSet shaders = buildShaderSet(manifestRes.value());

  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Surfel GI GPU test", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

  // 1. R1 budget & refusal guards (1080p Near+Far <= 18.5 MiB < 26 MiB; clean soft refusals).
  {
    const auto nearCfg = WorldProbeGridConfig::bistroLocal128();
    const auto farCfg = WorldProbeGridConfig::bistroFar64();
    ProbeWorldGiResources gi;
    REQUIRE(gi.prepare(gpu, shaders, {1920, 1080}, nearCfg, 1U, true, kDeferredGiBudget, false, false, &farCfg, true));
    CHECK(gi.ready());
    CHECK(gi.surfelEnabled);
    CHECK_FALSE(gi.screenProbeEnabled);
    CHECK(gi.bytes <= 19ULL * 1024ULL * 1024ULL);
    CHECK(gi.bytes <= kDeferredGiBudget);
    gi.retire();

    WorldProbeGridConfig noSurf{};
    noSurf.useSurfaceCache = false;
    ProbeWorldGiResources refNoSurf;
    CHECK_FALSE(refNoSurf.prepare(gpu, shaders, {1920, 1080}, noSurf, 0U, false, kDeferredGiBudget, false, false,
                                  nullptr, true));
    CHECK(refNoSurf.refusal == "probe-surfel-surface-cache");

    ProbeWorldGiResources refBoth;
    CHECK_FALSE(refBoth.prepare(gpu, shaders, {1920, 1080}, nearCfg, 0U, false, kDeferredGiBudget, true, false,
                                nullptr, true));
    CHECK(refBoth.refusal == "probe-surfel-config");

    ProbeWorldGiResources refTight;
    CHECK_FALSE(refTight.prepare(gpu, shaders, {1920, 1080}, nearCfg, 0U, false, 4ULL * 1024ULL * 1024ULL, false,
                                 false, nullptr, true));
    CHECK(refTight.refusal == "probe-world-budget");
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
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(matSampler.isOk());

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
  Material greenMat = makeMat({0.04f, 0.90f, 0.04f});

  // Closed room with red left wall, green right wall, white back/floor, and narrow foreground baffle at z=0.4.
  Mesh floorMesh = buildQuadMesh(gpu, {-3, -2, 3}, {3, -2, 3}, {3, -2, -3}, {-3, -2, -3}, {0, 1, 0}, {1, 0, 0});
  Mesh backMesh = buildQuadMesh(gpu, {-3, -2, -3}, {3, -2, -3}, {3, 2, -3}, {-3, 2, -3}, {0, 0, 1}, {1, 0, 0});
  Mesh leftMesh = buildQuadMesh(gpu, {-3, -2, 3}, {-3, -2, -3}, {-3, 2, -3}, {-3, 2, 3}, {1, 0, 0}, {0, 0, -1});
  Mesh rightMesh = buildQuadMesh(gpu, {3, -2, -3}, {3, -2, 3}, {3, 2, 3}, {3, 2, -3}, {-1, 0, 0}, {0, 0, 1});
  // Thin foreground baffle centered at x=0.45, z=0.5 (only 0.45 m wide so it shares 16x16 tiles with back wall!).
  Mesh baffleMesh = buildQuadMesh(gpu, {0.20, -1.6, 0.50}, {0.65, -1.6, 0.50}, {0.65, 1.2, 0.50}, {0.20, 1.2, 0.50},
                                  {0, 0, 1}, {1, 0, 0});

  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> drawsWithBaffle = {
      {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &leftMesh, .material = &redMat, .objectToWorld = idMat},
      {.mesh = &rightMesh, .material = &greenMat, .objectToWorld = idMat},
      {.mesh = &baffleMesh, .material = &whiteMat, .objectToWorld = idMat},
  };
  std::vector<DrawItem> drawsNoBaffle = {
      {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &leftMesh, .material = &redMat, .objectToWorld = idMat},
      {.mesh = &rightMesh, .material = &greenMat, .objectToWorld = idMat},
  };

  // Left wall has red emissive near back; right wall has green emissive near front (+Z) so baffle sees strong green
  // while back-left wall sees strong red!
  const std::array<RoomBox, 6> slabsWithBaffle{{
      {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.15f, -2.0f, -3.1f}, .bmax = {-2.95f, 2.0f, 3.1f}, .normal = {1, 0, 0}, .albedo = {0.90f, 0.04f, 0.04f}},
      {.bmin = {2.95f, -2.0f, -3.1f}, .bmax = {3.15f, 2.0f, 3.1f}, .normal = {-1, 0, 0}, .albedo = {0.04f, 0.90f, 0.04f}},
      {.bmin = {-3.15f, -1.0f, -2.8f}, .bmax = {-2.90f, 1.0f, -1.2f}, .normal = {1, 0, 0},
       .albedo = {0.90f, 0.04f, 0.04f}, .emissive = {3.5f, 0.05f, 0.05f}},
      {.bmin = {0.18f, -1.6f, 0.42f}, .bmax = {0.68f, 1.2f, 0.58f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
  }};
  const auto uploadWithBaffle = buildRoomSurfaceCache(cfg, slabsWithBaffle, 1U, 1U);
  const auto uploadNoBaffle = buildRoomSurfaceCache(cfg, std::span(slabsWithBaffle).first(5), 1U, 2U);

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));

  const double aspect = double(kExt.width) / double(kExt.height);
  const CornellCamera camFront{{0.0, 0.0, 3.6}, {0.0, -0.1, -2.0}, {0, 1, 0}, 1.04719755};
  const CornellCamera camAway{{0.0, 0.0, 3.6}, {0.0, -0.1, 8.0}, {0, 1, 0}, 1.04719755};
  const CornellCamera camPan{{0.35, 0.0, 3.6}, {0.35, -0.1, -2.0}, {0, 1, 0}, 1.04719755};

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);
  bool materialsAdded = true;

  auto runSurfelFrames = [&](const SceneSurfaceCacheUpload& activeUpload, std::vector<DrawItem>& activeDraws,
                             const CornellCamera& cam, std::uint64_t sceneGen, int count, const LightSetup& lights,
                             WorldProbeDebugMode debugMode, float constOverride = -1.0f,
                             bool bumpLightVersion = false,
                             DiffuseGiLightingChange lightingChange = DiffuseGiLightingChange::None,
                             std::span<const AreaLightGpu> areaLights = {},
                             bool enableCosine = true) {
    const auto viewM = cam.viewMatrix();
    const auto projM = cam.projectionMatrix(aspect);
    const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, cam.eye),
                                   {float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)}};
    writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, aspect, lights);
    for (int f = 0; f < count; ++f) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeSurfel;
      fx.blackSkyBackground = true;
      const DiffuseGiLightingChange frameChange =
          (lightingChange == DiffuseGiLightingChange::Step && f > 0) ? DiffuseGiLightingChange::None : lightingChange;
      auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                     .extent = kExt,
                                                     .targetFormat = Format::Rgba8Unorm,
                                                     .renderPathRequest = RenderPath::Deferred,
                                                     .camera = camState,
                                                     .effects = fx,
                                                     .hasEnvironment = false,
                                                     .hasDirectionalLight = lights.dirEnabled,
                                                     .drawItems = activeDraws,
                                                     .materialsAddedThisFrame = materialsAdded,
                                                     .sceneGeneration = sceneGen,
                                                     .cameraIdentity = 1,
                                                     .diffuseGiSurfaceCache = &activeUpload,
                                                     .diffuseGiLightingChange = frameChange,
                                                     .diffuseGiAreaLights = areaLights,
                                                 });
      materialsAdded = false;
      REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi));
      auto& pw = view.deferredLive.probeWorld;
      REQUIRE((pw.surfelEnabled && !pw.screenProbeEnabled && pw.useSurfaceCache));
      if (f == 0 && bumpLightVersion) ++pw.lightingVersion;
      pw.staggeredStride = 1U;
      pw.multiBounceBeta = 0.0f;
      pw.surfelCosineSupplement = enableCosine;
      pw.writeParams(pw.makeSceneParams(false, constOverride >= 0.0f ? 0.0f : 0.5f, constOverride));
      pw.writeSurfelParams(pw.makeSurfelParams(viewM, projM, camState.worldPosition, sceneGen, constOverride, 1.0f));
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
              .shadowCasterDrawItems = activeDraws,
              .finalColorState = ResourceState::TransferSource,
          }));
      REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      pipeline.commitLiveView(view, prep, true);
    }
    return readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *view.deferredLive.sampler, kExt);
  };

  // 2. Constant-field L0=1.75 energy conservation (<2% error) & black-field strict zero + free-list conservation.
  {
    const LightSetup noLights{};
    const auto constImg =
        runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 1U, 4, noLights, WorldProbeDebugMode::GiOnly, 1.75f);
    const auto meanConst = regionMean(constImg, kExt, 30, 45, 70, 80);
    const float expected = 0.75f * 1.75f;  // white Lambert (0.75) * L0
    CHECK(std::abs(meanConst[0] - expected) / expected < 0.02f);
    CHECK(std::abs(meanConst[1] - expected) / expected < 0.02f);
    CHECK(std::abs(meanConst[2] - expected) / expected < 0.02f);

    const auto meta = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
    const std::uint32_t freeTop = meta[0];
    const std::uint32_t activeCount = meta[5];
    const std::uint32_t overflowCount = meta[12];
    CHECK(activeCount > 20U);
    CHECK(overflowCount == 0U);
    CHECK(freeTop + activeCount == kSurfelMaxCount);

    const auto blackImg =
        runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 1U, 3, noLights, WorldProbeDebugMode::GiOnly, 0.0f);
    const auto meanBlack = regionMean(blackImg, kExt, 30, 45, 70, 80);
    CHECK(meanBlack[0] <= 1e-4f);
    CHECK(meanBlack[1] <= 1e-4f);
    CHECK(meanBlack[2] <= 1e-4f);
  }

  // 3. Multi-surface-per-tile & real color-bleed: green point light on right (+2.1, 0, 1.5), red emissive back-left.
  LightSetup warmLit{};
  warmLit.ptEnabled = true;
  warmLit.ptPosition = {2.1f, 0.0f, 1.8f};
  warmLit.ptRange = 5.5f;
  warmLit.ptColor = {0.1f, 1.0f, 0.1f};
  warmLit.ptIntensity = 12.0f;

  // Reset pool for clean real-light run via sceneGen=2: log f8 cold state, then freeze f16 for same-state GI & weight.
  const auto surfelGiF8 =
      runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 2U, 8, warmLit, WorldProbeDebugMode::ScreenOnlyGi,
                      -1.0f, true);
  {
    auto& pw = view.deferredLive.probeWorld;
    ProbeWorldGiResources::ScopedReadOnlyDebugFreeze f8Freeze(pw);
    REQUIRE(f8Freeze.active());
    const auto surfelWF8 =
        runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 2U, 1, warmLit, WorldProbeDebugMode::ScreenWeight);
    const auto f8BackW = regionMean(surfelWF8, kExt, 38, 45, 62, 75);
    const auto f8BackGi = regionMean(surfelGiF8, kExt, 38, 45, 62, 75);
    INFO("Step 3 cold f8: backLeftW=" << f8BackW[0] << " backLeftGi=(" << f8BackGi[0] << "," << f8BackGi[1] << ","
                                      << f8BackGi[2] << ")");
    CHECK(f8BackW[0] > 0.05f);
  }
  const auto surfelGi =
      runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 2U, 8, warmLit, WorldProbeDebugMode::ScreenOnlyGi,
                      -1.0f, false);
  std::vector<std::array<float, 4>> surfelWeight;
  {
    auto& pw = view.deferredLive.probeWorld;
    ProbeWorldGiResources::ScopedReadOnlyDebugFreeze f16Freeze(pw);
    REQUIRE(f16Freeze.active());
    surfelWeight =
        runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 2U, 1, warmLit, WorldProbeDebugMode::ScreenWeight);
  }

  // Back-left wall patch (pixels x=[38..62], y=[45..75]) vs foreground narrow baffle (pixels x=[92..106], y=[48..78]).
  const auto backLeftW = regionMean(surfelWeight, kExt, 38, 45, 62, 75);
  const auto baffleW = regionMean(surfelWeight, kExt, 92, 48, 106, 78);
  CHECK(backLeftW[0] > 0.50f);
  CHECK(baffleW[0] > 0.45f);

  const auto backLeftGi = regionMean(surfelGi, kExt, 38, 45, 62, 75);
  const auto baffleGi = regionMean(surfelGi, kExt, 92, 48, 106, 78);
  CHECK(backLeftGi[0] > backLeftGi[1] * 1.4f);  // Back-left wall strongly red-lit by red left emissive
  CHECK(baffleGi[1] > baffleGi[0] * 1.2f);      // Foreground baffle strongly green-lit by right wall bounce

  // Spec 0301 R3: verify surfel_spatial_filter keeps flat-wall GI spatially uniform (no disk polka-dots) while
  // preserving multi-surface color separation verified above.
  {
    double sumL = 0.0;
    double sumL2 = 0.0;
    int cnt = 0;
    for (int y = 45; y < 75; ++y) {
      for (int x = 38; x < 62; ++x) {
        const auto& p = surfelGi[std::size_t(y) * kExt.width + std::size_t(x)];
        const double l = 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
        sumL += l;
        sumL2 += l * l;
        ++cnt;
      }
    }
    const double meanL = sumL / double(cnt);
    const double stdL = std::sqrt(std::max(sumL2 / double(cnt) - meanL * meanL, 0.0));
    CHECK(meanL > 0.05);
    CHECK(stdL / std::max(meanL, 1e-4) < 0.22);
  }

  // 4. Offscreen turn-away (4 frames) & immediate frame-1 turn-back persistence + lateral pan stability.
  const auto metaBeforeTurn = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
  REQUIRE(metaBeforeTurn[5] > 30U);
  REQUIRE(metaBeforeTurn[11] > 40U);  // Non-empty tile binning before occluder/sky checks
  const auto preTurnBack = regionMean(surfelGi, kExt, 38, 45, 62, 75);

  static_cast<void>(
      runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camAway, 2U, 4, warmLit, WorldProbeDebugMode::GiOnly));
  const auto metaWhileAway = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
  CHECK(metaWhileAway[5] >= metaBeforeTurn[5]);  // Offscreen surfels retained (< 180 frames), not wiped!
  CHECK(metaWhileAway[7] == 0U);                 // Zero premature offscreen recycles
  CHECK(metaWhileAway[11] == 0U);                // Spec 0301 R1: pure sky view bins 0 tile entries

  // Snap back to camFront and inspect the VERY FIRST frame back!
  const auto backFrame1Weight =
      runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 2U, 1, warmLit, WorldProbeDebugMode::ScreenWeight);
  const auto backFrame1Gi =
      runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 2U, 1, warmLit, WorldProbeDebugMode::ScreenOnlyGi);
  const auto frame1W = regionMean(backFrame1Weight, kExt, 38, 45, 62, 75);
  const auto frame1Gi = regionMean(backFrame1Gi, kExt, 38, 45, 62, 75);
  CHECK(frame1W[0] > 0.65f);
  CHECK(std::abs(frame1Gi[0] - preTurnBack[0]) / std::max(preTurnBack[0], 1e-3f) < 0.12f);

  // Lateral pan 0.35 m: zero tile overflow, high coverage, clean free-list conservation.
  const auto panWeight =
      runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camPan, 2U, 4, warmLit, WorldProbeDebugMode::ScreenWeight);
  const auto panMeta = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
  CHECK(regionMean(panWeight, kExt, 38, 45, 62, 75)[0] > 0.55f);
  CHECK(panMeta[12] == 0U);
  CHECK(panMeta[0] + panMeta[5] == kSurfelMaxCount);

  // Spec 0301 R1: foreground occluder wall at z=1.8 culls behind-wall surfels via tile [zMin, zMax] + depthMask32.
  {
    Mesh occluderMesh =
        buildQuadMesh(gpu, {-4.0, -3.0, 1.8}, {4.0, -3.0, 1.8}, {4.0, 3.0, 1.8}, {-4.0, 3.0, 1.8}, {0, 0, 1}, {1, 0, 0});
    std::vector<DrawItem> drawsOccluded = {{.mesh = &occluderMesh, .material = &whiteMat, .objectToWorld = idMat}};
    view.deferredLive.probeWorld.surfelFreezeSpawn = true;
    static_cast<void>(
        runSurfelFrames(uploadWithBaffle, drawsOccluded, camFront, 2U, 1, warmLit, WorldProbeDebugMode::GiOnly));
    const auto metaOccluded = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
    view.deferredLive.probeWorld.surfelFreezeSpawn = false;
    CHECK(metaOccluded[11] < metaBeforeTurn[11] / 4U);  // Behind-wall surfels culled before tile binning
    CHECK(metaOccluded[5] >= metaBeforeTurn[5]);        // Still retained in pool for turn-back/disocclusion
    CHECK(metaOccluded[12] == 0U);
  }

  // 5. Light-switch T90 <= 8 frames & dynamic BOM revision floating-surfel recycling.
  const auto darkUpload = buildRoomSurfaceCache(cfg, std::span(slabsWithBaffle).first(4), 2U, 2U);
  const LightSetup lightsOff{};
  const auto afterOffGi =
      runSurfelFrames(darkUpload, drawsNoBaffle, camFront, 2U, 8, lightsOff, WorldProbeDebugMode::GiOnly, -1.0f, true);
  const auto darkMean = regionMean(afterOffGi, kExt, 38, 45, 62, 75);
  CHECK(darkMean[0] < preTurnBack[0] * 0.10f);  // >= 90% drop within <= 8 frames (T90 <= 8)

  // Verify dynamic BOM revision recycled the floating surfels that used to sit on the removed baffle.
  // Run with uploadWithBaffle (rev=3) -> spawn on baffle -> swap to uploadNoBaffle (rev=4, same sceneGen=3).
  const auto rev3 = buildRoomSurfaceCache(cfg, slabsWithBaffle, 3U, 3U);
  const auto rev4 = buildRoomSurfaceCache(cfg, std::span(slabsWithBaffle).first(5), 3U, 4U);
  static_cast<void>(runSurfelFrames(rev3, drawsWithBaffle, camFront, 3U, 6, warmLit, WorldProbeDebugMode::GiOnly));
  static_cast<void>(runSurfelFrames(rev4, drawsNoBaffle, camFront, 3U, 1, warmLit, WorldProbeDebugMode::GiOnly));
  const auto recycleMeta = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
  CHECK(recycleMeta[7] > 0U);  // Floating baffle surfels recycled on BOM revision change!
  CHECK(recycleMeta[0] + recycleMeta[5] == kSurfelMaxCount);
  CHECK(recycleMeta[12] == 0U);

  // 6. Spec 0304 R4: Dynamic Spot-light Step (T90 <= 6 frames via applyLightingChange) & Continuous smooth sweep.
  {
    const auto neutralUpload = buildRoomSurfaceCache(cfg, std::span(slabsWithBaffle).first(4), 4U, 5U);
    LightSetup spotLeft{};
    spotLeft.ptEnabled = true;
    spotLeft.ptPosition = {0.0f, 0.2f, 0.0f};
    spotLeft.ptRange = 9.0f;
    spotLeft.ptColor = {1.0f, 0.85f, 0.75f};
    spotLeft.ptIntensity = 24.0f;
    spotLeft.spotEnabled = true;
    spotLeft.spotDirection = {-1.0f, 0.0f, 0.0f};  // Aimed at red left wall -> warm red indirect bounce on back wall
    spotLeft.packedSpotCones = packSpotCone(0.35f, 0.65f);

    const auto spotLeftGi = runSurfelFrames(neutralUpload, drawsNoBaffle, camFront, 4U, 10, spotLeft,
                                            WorldProbeDebugMode::GiOnly, -1.0f, false, DiffuseGiLightingChange::None);
    const auto leftBounce = regionMean(spotLeftGi, kExt, 38, 45, 62, 75);
    CHECK(leftBounce[0] > leftBounce[1] * 1.4f);  // Red wall bounce dominates green

    // Step switch: flip Spot direction onto green right wall -> must converge T90 <= 6 frames cleanly!
    LightSetup spotRight = spotLeft;
    spotRight.spotDirection = {1.0f, 0.0f, 0.0f};
    const auto spotRightGi = runSurfelFrames(neutralUpload, drawsNoBaffle, camFront, 4U, 6, spotRight,
                                             WorldProbeDebugMode::GiOnly, -1.0f, false, DiffuseGiLightingChange::Step);
    const auto rightBounce = regionMean(spotRightGi, kExt, 38, 45, 62, 75);
    CHECK(rightBounce[1] > rightBounce[0] * 1.4f);  // Green bounce flipped within <= 6 frames

    // Continuous smooth sweep: small per-frame move/intensity shift keeps lightingVersion stable, finite, 0 overflow.
    const std::uint32_t verBeforeSweep = view.deferredLive.probeWorld.lightingVersion;
    LightSetup sweep = spotRight;
    std::vector<std::array<float, 4>> sweepGi;
    for (int s = 0; s < 4; ++s) {
      sweep.ptPosition[2] += 0.12f;
      sweep.ptIntensity = 24.0f + float(s + 1) * 1.0f;
      sweepGi = runSurfelFrames(neutralUpload, drawsNoBaffle, camFront, 4U, 1, sweep, WorldProbeDebugMode::GiOnly,
                                -1.0f, false, DiffuseGiLightingChange::Continuous);
    }
    CHECK(view.deferredLive.probeWorld.lightingVersion == verBeforeSweep);
    for (const auto& px : sweepGi) {
      REQUIRE((std::isfinite(px[0]) && std::isfinite(px[1]) && std::isfinite(px[2])));
    }
    const auto sweepMeta = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
    CHECK(sweepMeta[0] + sweepMeta[5] == kSurfelMaxCount);
    CHECK(sweepMeta[12] == 0U);

    // 7. Anti-starvation regression (Spec 0391 B14): under tight bounded rotation budget (64/frame, rotateBudget=16),
    // inspect the full 32768 pool, meta[13] persistent cursor advancement, and updateQueue uniqueness.
    const std::uint32_t savedUpdates = view.deferredLive.probeWorld.surfelMaxUpdates;
    const std::uint32_t rotateStartFrame = view.deferredLive.probeWorld.frameIndex;
    const auto preRotateMeta = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
    view.deferredLive.probeWorld.surfelMaxUpdates = 64U;
    view.deferredLive.probeWorld.surfelFreezeSpawn = true;
    static_cast<void>(runSurfelFrames(neutralUpload, drawsNoBaffle, camFront, 4U, 32, sweep,
                                      WorldProbeDebugMode::GiOnly, -1.0f, false, DiffuseGiLightingChange::None));
    view.deferredLive.probeWorld.surfelFreezeSpawn = false;
    view.deferredLive.probeWorld.surfelMaxUpdates = savedUpdates;

    const auto fullMetaBytes = readbackBufferBytes(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
    std::array<std::uint32_t, 16> postRotateMeta{};
    std::memcpy(postRotateMeta.data(), fullMetaBytes.data(), sizeof(postRotateMeta));
    CHECK(postRotateMeta[13] < kSurfelMaxCount);
    CHECK(postRotateMeta[13] != preRotateMeta[13]);
    const std::uint32_t lastRotateCount = postRotateMeta[10];
    CHECK(lastRotateCount <= 16U);
    if (lastRotateCount > 0U) {
      constexpr std::size_t kQueueByteBase = (16U + kSurfelMaxCount + 48U) * sizeof(std::uint32_t);
      std::vector<std::uint32_t> qIds(lastRotateCount, 0U);
      std::memcpy(qIds.data(), fullMetaBytes.data() + kQueueByteBase, qIds.size() * sizeof(std::uint32_t));
      std::sort(qIds.begin(), qIds.end());
      for (std::uint32_t k = 0U; k < lastRotateCount; ++k) {
        CHECK(qIds[k] < kSurfelMaxCount);
        if (k > 0U) CHECK(qIds[k] != qIds[k - 1U]);
      }
    }

    const auto fullPoolBytes =
        readbackBufferBytes(gpu, *view.deferredLive.probeWorld.surfelPoolBuffer, std::size_t{kSurfelMaxCount} * 64U);
    const auto* rawBytes = fullPoolBytes.data();
    std::uint32_t activeVis = 0U;
    std::uint32_t relit = 0U;
    std::uint32_t activeVisHigh = 0U;
    std::uint32_t relitHigh = 0U;
    for (std::uint32_t i = 0U; i < kSurfelMaxCount; ++i) {
      float rad = 0.0f;
      std::uint32_t state = 0U;
      std::uint32_t lastLitFrame = 0U;
      std::memcpy(&rad, rawBytes + std::size_t{i} * 64U + 12U, sizeof(rad));
      std::memcpy(&state, rawBytes + std::size_t{i} * 64U + 20U, sizeof(state));
      std::memcpy(&lastLitFrame, rawBytes + std::size_t{i} * 64U + 28U, sizeof(lastLitFrame));
      if (rad > 0.0f && (state & 5U) == 5U) {
        ++activeVis;
        if (lastLitFrame >= rotateStartFrame) ++relit;
        if (i >= 64U) {
          ++activeVisHigh;
          if (lastLitFrame >= rotateStartFrame) ++relitHigh;
        }
      }
    }
    REQUIRE(activeVis >= 32U);
    REQUIRE(activeVisHigh >= 32U);
    CHECK(double(relit) / double(activeVis) >= 0.90);
    CHECK(double(relitHigh) / double(activeVisHigh) >= 0.90);
  }

  // 8. Spec 0326 R1-R4: Dynamic rigid-body Surfel attachment, rigid reprojection, despawn & empty-air eviction.
  {
    const std::array<RoomBox, 6> dynSlabs{{
        {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.15f, -2.0f, -3.1f}, .bmax = {-2.95f, 2.0f, 3.1f}, .normal = {1, 0, 0}, .albedo = {0.90f, 0.04f, 0.04f}},
        {.bmin = {2.95f, -2.0f, -3.1f}, .bmax = {3.15f, 2.0f, 3.1f}, .normal = {-1, 0, 0}, .albedo = {0.04f, 0.90f, 0.04f}},
        {.bmin = {-3.15f, -1.8f, -2.8f}, .bmax = {-2.90f, 1.8f, 2.8f}, .normal = {1, 0, 0},
         .albedo = {0.90f, 0.04f, 0.04f}, .emissive = {4.0f, 0.05f, 0.05f}},
        {.bmin = {2.90f, -1.8f, -2.8f}, .bmax = {3.15f, 1.8f, 2.8f}, .normal = {-1, 0, 0},
         .albedo = {0.04f, 0.90f, 0.04f}, .emissive = {0.05f, 4.0f, 0.05f}},
    }};
    const auto dynUpload = buildRoomSurfaceCache(cfg, dynSlabs, 5U, 6U);
    Mesh crateMesh = buildUnitCubeMesh(gpu);

    auto makeRoomWithCrate = [&](const std::array<float, 16>& crateXform, std::uint64_t bodyId) {
      return std::vector<DrawItem>{
          {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat},
          {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat},
          {.mesh = &leftMesh, .material = &redMat, .objectToWorld = idMat},
          {.mesh = &rightMesh, .material = &greenMat, .objectToWorld = idMat},
          {.mesh = &crateMesh, .material = &whiteMat, .objectToWorld = crateXform, .dynamicBodyId = bodyId},
      };
    };

    // 8a: Crate resting on floor (y = -1.5, bottom face touching y = -2.0) spawns surfels while static,
    // then translates +0.35 m X & rotates +20 deg Y -> adopts crate surfels, zero floor theft.
    const std::array<float, 16> crateStart = makeTranslateRotateY(-1.20f, -1.50f, 0.20f, 0.0f);
    auto drawsStart = makeRoomWithCrate(crateStart, 42ULL);
    const auto redStartGi = runSurfelFrames(dynUpload, drawsStart, camFront, 5U, 6, lightsOff, WorldProbeDebugMode::GiOnly);
    const auto crateStartRed = regionMean(redStartGi, kExt, 30, 88, 52, 110);
    CHECK(crateStartRed[0] > crateStartRed[1] * 1.3f);  // Near red left wall -> red-dominant bounce

    const std::array<float, 16> crateStep1 = makeTranslateRotateY(-0.85f, -1.50f, 0.20f, 0.34906585f);
    auto drawsStep1 = makeRoomWithCrate(crateStep1, 42ULL);
    static_cast<void>(runSurfelFrames(dynUpload, drawsStep1, camFront, 5U, 1, lightsOff, WorldProbeDebugMode::GiOnly));

    const std::uint32_t crateSlot = view.deferredLive.probeWorld.surfelDynamicBodies.slotForBody(42ULL);
    REQUIRE(crateSlot > 0U);
    {
      const auto pool = readbackSurfelPool(gpu, *view.deferredLive.probeWorld.surfelPoolBuffer, 2048U);
      std::uint32_t attachedCount = 0U;
      std::uint32_t floorStolenCount = 0U;
      std::uint32_t staticFloorCount = 0U;
      const float c = std::cos(-0.34906585f);
      const float s = std::sin(-0.34906585f);
      for (const auto& sf : pool) {
        if (sf.radius <= 0.0f || (sf.state & 1U) == 0U) continue;
        const std::uint32_t slot = (sf.state >> 24U) & 0xFFU;
        if (slot == crateSlot) {
          ++attachedCount;
          // Verify rigidly reprojected surfel lies inside new crate OBB (within 0.04 m tolerance).
          const float dx = sf.pos[0] - (-0.85f);
          const float dy = sf.pos[1] - (-1.50f);
          const float dz = sf.pos[2] - 0.20f;
          const float lx = c * dx + s * dz;
          const float lz = -s * dx + c * dz;
          CHECK(std::abs(lx) <= 0.56f);
          CHECK(std::abs(dy) <= 0.56f);
          CHECK(std::abs(lz) <= 0.56f);
          if (sf.pos[1] < -1.97f) ++floorStolenCount;
        } else if (slot == 0U && sf.pos[1] < -1.95f) {
          ++staticFloorCount;
        }
      }
      CHECK(attachedCount >= 8U);
      CHECK(floorStolenCount == 0U);
      CHECK(staticFloorCount >= 10U);
    }

    // 8b: Smoothly slide & rotate crate across room toward green right wall (x = +1.05, yaw = +45 deg)
    // -> rotated +Z face points toward green wall, color adapts & 0 mid-air ghosts remain along path.
    std::vector<std::array<float, 4>> endGi;
    for (int step = 1; step <= 10; ++step) {
      const float t = float(step) / 10.0f;
      const float tx = -0.85f + t * 1.90f;
      const float yaw = 0.34906585f + t * 0.43633231f;
      auto drawsSlide = makeRoomWithCrate(makeTranslateRotateY(tx, -1.50f, 0.20f, yaw), 42ULL);
      endGi = runSurfelFrames(dynUpload, drawsSlide, camFront, 5U, 1, lightsOff, WorldProbeDebugMode::GiOnly);
    }
    auto drawsEnd = makeRoomWithCrate(makeTranslateRotateY(1.05f, -1.50f, 0.20f, 0.78539816f), 42ULL);
    endGi = runSurfelFrames(dynUpload, drawsEnd, camFront, 5U, 4, lightsOff, WorldProbeDebugMode::GiOnly);
    const auto crateEndGreen = regionMean(endGi, kExt, 125, 98, 136, 114);
    CHECK(crateEndGreen[1] > crateEndGreen[0] * 1.3f);  // Rotated +Z face near green wall -> green-dominant bounce
    {
      const auto pool = readbackSurfelPool(gpu, *view.deferredLive.probeWorld.surfelPoolBuffer, 2048U);
      std::uint32_t attachedAtDest = 0U;
      std::uint32_t midAirGhosts = 0U;
      for (const auto& sf : pool) {
        if (sf.radius <= 0.0f || (sf.state & 1U) == 0U) continue;
        const std::uint32_t slot = (sf.state >> 24U) & 0xFFU;
        if (slot == crateSlot) {
          ++attachedAtDest;
        } else if (slot == 0U && sf.pos[0] > -1.8f && sf.pos[0] < 0.3f && sf.pos[1] > -1.90f && sf.pos[1] < -0.90f &&
                   sf.pos[2] > -0.5f && sf.pos[2] < 0.9f) {
          ++midAirGhosts;
        }
      }
      CHECK(attachedAtDest >= 8U);
      CHECK(midAirGhosts == 0U);
    }

    // 8c: Despawn dynamic crate -> 0 surfels remain with bodySlot == crateSlot on exact next frame.
    static_cast<void>(runSurfelFrames(dynUpload, drawsNoBaffle, camFront, 5U, 1, lightsOff, WorldProbeDebugMode::GiOnly));
    {
      const auto pool = readbackSurfelPool(gpu, *view.deferredLive.probeWorld.surfelPoolBuffer, 2048U);
      std::uint32_t staleAttached = 0U;
      for (const auto& sf : pool) {
        if (sf.radius > 0.0f && (sf.state & 1U) != 0U && ((sf.state >> 24U) & 0xFFU) == crateSlot) {
          ++staleAttached;
        }
      }
      const auto despawnMeta = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
      CHECK(staleAttached == 0U);
      CHECK(despawnMeta[0] + despawnMeta[5] == kSurfelMaxCount);
      CHECK(despawnMeta[12] == 0U);
    }

    // 8d: Unattached (dynamicBodyId = 0, skinned/deforming proxy) mid-air box vanishes WITHOUT BOM revision change
    // -> center-tile empty-air eviction clears mid-air surfels within 2 frames while preserving static room surfels.
    const std::array<float, 16> midAirXform = makeTranslateRotateY(0.0f, 0.0f, 0.20f, 0.0f);
    auto drawsMidAir = makeRoomWithCrate(midAirXform, 0ULL);
    static_cast<void>(runSurfelFrames(dynUpload, drawsMidAir, camFront, 5U, 5, lightsOff, WorldProbeDebugMode::GiOnly));
    auto countMidAirSurfels = [&]() {
      const auto pool = readbackSurfelPool(gpu, *view.deferredLive.probeWorld.surfelPoolBuffer, 2048U);
      std::uint32_t n = 0U;
      for (const auto& sf : pool) {
        if (sf.radius <= 0.0f || (sf.state & 1U) == 0U) continue;
        if (std::abs(sf.pos[0]) < 0.65f && std::abs(sf.pos[1]) < 0.65f && sf.pos[2] > -0.45f && sf.pos[2] < 0.85f) {
          ++n;
        }
      }
      return n;
    };
    CHECK(countMidAirSurfels() >= 8U);

    static_cast<void>(runSurfelFrames(dynUpload, drawsNoBaffle, camFront, 5U, 2, lightsOff, WorldProbeDebugMode::GiOnly));
    const auto evictMeta = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
    CHECK(countMidAirSurfels() == 0U);
    CHECK(evictMeta[0] + evictMeta[5] == kSurfelMaxCount);
    CHECK(evictMeta[12] == 0U);

    // 8e (Spec 0332 R5): Unattached moving/deforming mesh (`dynamicBodyId != 0` with `skinBuffer != nullptr` ->
    // bodySlot == 0!) sliding sideways emits RG16F motion vectors, triggers per-pixel 3x3 depth & motion eviction
    // even inside partially covered 16x16 tiles, and fast-fills new pose cleanly.
    struct GpuSkinVertexLocal {
      std::uint16_t joints[4]{0, 0, 0, 0};
      float weights[4]{1.0f, 0.0f, 0.0f, 0.0f};
    };
    struct SkinMatLocal {
      float row0[4]{1, 0, 0, 0};
      float row1[4]{0, 1, 0, 0};
      float row2[4]{0, 0, 1, 0};
    };
    auto skinVb = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = 24U * sizeof(GpuSkinVertexLocal)});
    auto skinPal = gpu.createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = 4U * sizeof(SkinMatLocal)});
    REQUIRE((skinVb.isOk() && skinPal.isOk()));
    std::vector<GpuSkinVertexLocal> sVerts(24U);
    std::memcpy(skinVb.value()->mappedData(), sVerts.data(), sVerts.size() * sizeof(GpuSkinVertexLocal));
    std::array<SkinMatLocal, 4> sPal{};
    sPal[0] = SkinMatLocal{};
    sPal[2] = SkinMatLocal{.row0 = {1, 0, 0, 0.90f}, .row1 = {0, 1, 0, 0}, .row2 = {0, 0, 1, 0}};
    std::memcpy(skinPal.value()->mappedData(), sPal.data(), sizeof(sPal));

    auto runSkinnedSurfelFrame = [&](std::vector<DrawItem>& draws, bool matsAdded) {
      const auto viewM = camFront.viewMatrix();
      const auto projM = camFront.projectionMatrix(aspect);
      const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, camFront.eye),
                                     {float(camFront.eye.x), float(camFront.eye.y), float(camFront.eye.z)}};
      writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), camFront, aspect, lightsOff);
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeSurfel;
      fx.blackSkyBackground = true;
      auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                     .extent = kExt,
                                                     .targetFormat = Format::Rgba8Unorm,
                                                     .renderPathRequest = RenderPath::Deferred,
                                                     .camera = camState,
                                                     .effects = fx,
                                                     .hasEnvironment = false,
                                                     .drawItems = draws,
                                                     .materialsAddedThisFrame = matsAdded,
                                                     .sceneGeneration = 6U,
                                                     .cameraIdentity = 1,
                                                     .diffuseGiSurfaceCache = &dynUpload,
                                                 });
      REQUIRE(prep.deferredActive);
      auto acq = offscreen.value()->acquireTarget();
      auto cmd = gpu.createCommandList();
      REQUIRE((acq.isOk() && cmd.isOk()));
      static_cast<void>(pipeline.recordLiveView(
          view, prep, *cmd.value(), *acq.value(),
          LiveViewRecordBindings{.cameraUniformBuffer = *camBuf.value(),
                                 .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
                                 .drawItems = draws,
                                 .shadowCasterDrawItems = draws,
                                 .finalColorState = ResourceState::TransferSource,
                                 .blackSkyBackground = true,
                                 .skinJointPaletteBuffer = skinPal.value().get()}));
      REQUIRE((gpu.submit(std::move(cmd.value()), *acq.value()).isOk() && gpu.waitIdle().isOk()));
      pipeline.commitLiveView(view, prep, true);
      return prep.deferredHasMotionVectors;
    };

    std::vector<DrawItem> drawsSkinned = {
        {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat, .dynamicBodyId = 1ULL},
        {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat, .dynamicBodyId = 2ULL},
        {.mesh = &leftMesh, .material = &redMat, .objectToWorld = idMat, .dynamicBodyId = 3ULL},
        {.mesh = &rightMesh, .material = &greenMat, .objectToWorld = idMat, .dynamicBodyId = 4ULL},
        {.mesh = &crateMesh, .material = &whiteMat, .objectToWorld = makeTranslateRotateY(-0.45f, 0.0f, 0.20f, 0.0f),
         .skinBuffer = skinVb.value().get(), .skinJointPaletteOffset = 0U, .prevSkinJointPaletteOffset = 0U,
         .dynamicBodyId = 99ULL},
    };
    for (int f = 0; f < 5; ++f) static_cast<void>(runSkinnedSurfelFrame(drawsSkinned, f == 0));
    auto countBoxSurfelsAtX = [&](float cx) {
      const auto pool = readbackSurfelPool(gpu, *view.deferredLive.probeWorld.surfelPoolBuffer, 2048U);
      std::uint32_t n = 0U;
      for (const auto& sf : pool) {
        if (sf.radius <= 0.0f || (sf.state & 1U) == 0U) continue;
        if (std::abs(sf.pos[0] - cx) < 0.42f && std::abs(sf.pos[1]) < 0.55f && sf.pos[2] > -0.45f && sf.pos[2] < 0.85f) {
          ++n;
        }
      }
      return n;
    };
    CHECK(countBoxSurfelsAtX(-0.45f) >= 4U);

    // Deform skinned crate +0.90 m X via bone palette 0 -> 2 (bodySlot remains 0; motion vectors trigger).
    drawsSkinned[4].skinJointPaletteOffset = 2U;
    drawsSkinned[4].prevSkinJointPaletteOffset = 0U;
    CHECK(runSkinnedSurfelFrame(drawsSkinned, false));
    // Hold at new pose 3 frames -> old pose evicted cleanly and new pose populated!
    drawsSkinned[4].prevSkinJointPaletteOffset = 2U;
    for (int f = 0; f < 3; ++f) static_cast<void>(runSkinnedSurfelFrame(drawsSkinned, false));
    CHECK(countBoxSurfelsAtX(-0.45f) == 0U);
    CHECK(countBoxSurfelsAtX(0.45f) >= 4U);
    const auto skinMeta = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
    CHECK(skinMeta[0] + skinMeta[5] == kSurfelMaxCount);
    CHECK(skinMeta[12] == 0U);
  }

  // 9. Spec 0342 R1 & R2: Surfel Bent Normal fine contact occlusion + Analytic Rect Area Light direct & multi-bounce GI.
  {
    // 9a. Read back GPU surfel bentAo on scene with baffle/walls: open wall centers > tight corners/junctions.
    const auto roomOnly = buildRoomSurfaceCache(cfg, std::span(slabsWithBaffle).first(4), 7U, 10U);
    // Keep neutral non-emissive walls with 1 green Rect Area Light facing -X onto the left wall and back wall.
    std::array<AreaLightGpu, 1> rectArea{{
        AreaLightGpu{
            .centerAndHalfW = {1.5f, 0.2f, 0.5f, 0.9f},
            .rightAndHalfH = {0.0f, 0.0f, 1.0f, 0.7f},
            .upAndRange = {0.0f, 1.0f, 0.0f, 9.0f},
            .colorAndFlags = {0.15f, 8.0f, 0.15f,
                              std::bit_cast<float>(kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi |
                                                   kAreaLightFlagTwoSided)},
        },
    }};
    const auto areaFinal =
        runSurfelFrames(roomOnly, drawsNoBaffle, camFront, 7U, 8, lightsOff, WorldProbeDebugMode::Final, -1.0f, false,
                        DiffuseGiLightingChange::None, rectArea);
    const auto areaGi =
        runSurfelFrames(roomOnly, drawsNoBaffle, camFront, 7U, 2, lightsOff, WorldProbeDebugMode::GiOnly, -1.0f, false,
                        DiffuseGiLightingChange::None, rectArea);

    // Direct + GI final back wall is strongly green-lit with ZERO point or directional lights!
    // (Light at (1.5,0.2,0.5) facing -X yields ~0.11 linear Stokes direct + ~0.07 linear GI on z=-3.)
    const auto finalCenter = regionMean(areaFinal, kExt, 55, 45, 105, 80);
    const auto giCenter = regionMean(areaGi, kExt, 55, 45, 105, 80);
    CHECK(finalCenter[1] > 0.15f);
    CHECK(finalCenter[1] > giCenter[1] + 0.08f);
    CHECK(finalCenter[1] > 2.5f * finalCenter[0]);
    // Multi-bounce GI driven by light_surfaces analytical area light evaluation!
    CHECK(giCenter[1] > 0.06f);
    CHECK(giCenter[1] > 2.0f * giCenter[0]);

    // Verify GPU Surfel Bent Normal contact AO differentiates open centers vs wall-junction crevices.
    const auto pool = readbackSurfelPool(gpu, *view.deferredLive.probeWorld.surfelPoolBuffer, 2048U);
    double openAoSum = 0.0;
    int openCnt = 0;
    double cornerAoSum = 0.0;
    int cornerCnt = 0;
    for (const auto& sf : pool) {
      if (sf.radius <= 0.0f || (sf.state & (1U | 8U)) != (1U | 8U)) continue;
      const float ao = static_cast<float>((sf.bentAndConf >> 16U) & 0xFFU) / 255.0f;
      CHECK((ao >= 0.0f && ao <= 1.0f));
      // Back wall center (|x| < 1.2, |y| < 0.8, z < -2.6) vs tight corner/floor junction (|x| > 2.3 or y < -1.4).
      if (sf.pos[2] < -2.6f && std::abs(sf.pos[0]) < 1.2f && std::abs(sf.pos[1]) < 0.8f) {
        openAoSum += ao;
        ++openCnt;
      } else if (sf.pos[2] < -2.4f && (std::abs(sf.pos[0]) > 2.3f || sf.pos[1] < -1.4f)) {
        cornerAoSum += ao;
        ++cornerCnt;
      }
    }
    REQUIRE(openCnt >= 4);
    REQUIRE(cornerCnt >= 4);
    const double meanOpenAo = openAoSum / double(openCnt);
    const double meanCornerAo = cornerAoSum / double(cornerCnt);
    INFO("Surfel BentAO meanOpen=" << meanOpenAo << " meanCorner=" << meanCornerAo);
    CHECK(meanOpenAo > 0.72);
    CHECK(meanCornerAo < meanOpenAo - 0.08);
  }

  // 10. Wave 17A GPU verification: mature 64..67 phase cycling, abnormal raw normalization,
  //     cosine-disable sticky/keep cleanup, and constant-override sentinel auto-reset on exit.
  {
    const auto roomOnly = buildRoomSurfaceCache(cfg, std::span(slabsWithBaffle).first(5), 8U, 11U);
    static_cast<void>(runSurfelFrames(roomOnly, drawsNoBaffle, camFront, 8U, 10, lightsOff, WorldProbeDebugMode::GiOnly));
    auto& pw = view.deferredLive.probeWorld;
    pw.surfelFreezeSpawn = true;

    // 10a: Seed mature raw=64 (even) and abnormal raw=99 (odd) on active visible valid surfels with safeOriginConf > 0.5,
    //      then verify exact GPU transitions across 4 consecutive frames (64->65->66->67->64 and 99->64->65->66->67).
    auto initialPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
    std::vector<std::uint32_t> trackedEven;
    std::vector<std::uint32_t> trackedOdd;
    std::vector<std::uint32_t> savedHighBits(2048U, 0U);
    std::vector<std::pair<std::uint32_t, std::pair<std::uint32_t, std::uint32_t>>> seedEdits;
    for (std::uint32_t i = 0U; i < 2048U; ++i) {
      const auto& sf = initialPool[i];
      if (sf.radius <= 0.0f || (sf.state & (1U | 4U | 8U)) != (1U | 4U | 8U)) continue;
      if (((sf.bentAndConf >> 24U) & 0xFFU) < 128U) continue;
      const std::uint32_t rawSeed = ((trackedEven.size() + trackedOdd.size()) % 2U == 0U) ? 64U : 99U;
      const std::uint32_t patched = (sf.state & ~(0x7FU << 8U) & ~(7U << 5U) & ~16U) | (rawSeed << 8U);
      savedHighBits[i] = sf.state & 0xFFFF8000U;
      seedEdits.push_back({i, {patched, 0U}});
      if (rawSeed == 64U) trackedEven.push_back(i);
      else trackedOdd.push_back(i);
    }
    REQUIRE(trackedEven.size() >= 8U);
    REQUIRE(trackedOdd.size() >= 8U);
    patchSurfelPoolStates(gpu, *pw.surfelPoolBuffer, 2048U, seedEdits);

    std::vector<std::uint32_t> expectedRaw(2048U, 0U);
    for (std::uint32_t idx : trackedEven) expectedRaw[idx] = 64U;
    for (std::uint32_t idx : trackedOdd) expectedRaw[idx] = 99U;

    std::uint32_t sawPhase65 = 0U, sawPhase66 = 0U, sawPhase67 = 0U, sawWrap64 = 0U, sawNorm99To64 = 0U;
    for (int step = 0; step < 4; ++step) {
      const std::uint32_t frameBefore = pw.frameIndex;
      static_cast<void>(runSurfelFrames(roomOnly, drawsNoBaffle, camFront, 8U, 1, lightsOff, WorldProbeDebugMode::GiOnly));
      const auto after = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      std::vector<std::pair<std::uint32_t, std::pair<std::uint32_t, std::uint32_t>>> forceQueueEdits;
      for (std::uint32_t idx : trackedEven) {
        const auto& sf = after[idx];
        if (sf.radius <= 0.0f || (sf.state & 1U) == 0U) continue;
        CHECK((sf.state & 0xFFFF8000U) == savedHighBits[idx]);
        const std::uint32_t rawNow = (sf.state >> 8U) & 0x7FU;
        CHECK(rawNow <= 67U);
        if (sf.lastLitFrame >= frameBefore) {
          const std::uint32_t want = 64U + ((expectedRaw[idx] + 1U) & 3U);
          CHECK(rawNow == want);
          if (want == 65U) ++sawPhase65;
          if (want == 66U) ++sawPhase66;
          if (want == 67U) ++sawPhase67;
          if (want == 64U && expectedRaw[idx] == 67U) ++sawWrap64;
          expectedRaw[idx] = rawNow;
          forceQueueEdits.push_back({idx, {sf.state, 0U}});
        }
      }
      for (std::uint32_t idx : trackedOdd) {
        const auto& sf = after[idx];
        if (sf.radius <= 0.0f || (sf.state & 1U) == 0U) continue;
        CHECK((sf.state & 0xFFFF8000U) == savedHighBits[idx]);
        const std::uint32_t rawNow = (sf.state >> 8U) & 0x7FU;
        if (sf.lastLitFrame >= frameBefore) {
          const std::uint32_t want = 64U + ((expectedRaw[idx] + 1U) & 3U);
          CHECK(rawNow == want);
          if (expectedRaw[idx] == 99U && rawNow == 64U) ++sawNorm99To64;
          expectedRaw[idx] = rawNow;
          forceQueueEdits.push_back({idx, {sf.state, 0U}});
        }
      }
      if (!forceQueueEdits.empty() && step < 3) {
        patchSurfelPoolStates(gpu, *pw.surfelPoolBuffer, 2048U, forceQueueEdits);
      }
    }
    CHECK(sawPhase65 >= 4U);
    CHECK(sawPhase66 >= 4U);
    CHECK(sawPhase67 >= 4U);
    CHECK(sawWrap64 >= 4U);
    CHECK(sawNorm99To64 >= 4U);

    // 10b: Disabling surfelCosineSupplement clears persistent sticky & keepProbing on GPU.
    {
      const auto curPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      std::vector<std::pair<std::uint32_t, std::pair<std::uint32_t, std::uint32_t>>> hotEdits;
      for (std::uint32_t idx : trackedEven) {
        const auto& sf = curPool[idx];
        if (sf.radius <= 0.0f || (sf.state & 1U) == 0U) continue;
        const std::uint32_t hot = (sf.state & ~(7U << 5U)) | (5U << 5U) | 16U;
        hotEdits.push_back({idx, {hot, 0U}});
      }
      patchSurfelPoolStates(gpu, *pw.surfelPoolBuffer, 2048U, hotEdits);
      const std::uint32_t frameBefore = pw.frameIndex;
      static_cast<void>(runSurfelFrames(roomOnly, drawsNoBaffle, camFront, 8U, 1, lightsOff,
                                        WorldProbeDebugMode::GiOnly, -1.0f, false, DiffuseGiLightingChange::None, {},
                                        false));
      const auto afterDis = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      std::uint32_t cleared = 0U;
      for (std::uint32_t idx : trackedEven) {
        const auto& sf = afterDis[idx];
        if (sf.radius > 0.0f && sf.lastLitFrame >= frameBefore) {
          CHECK(((sf.state >> 5U) & 7U) == 0U);
          CHECK((sf.state & 16U) == 0U);
          ++cleared;
        }
      }
      CHECK(cleared >= 4U);
    }

    // 10c: Constant override writes sentinel litVersion (0xFFFFFFFF) & age=1, and exiting restores real GI cleanly.
    {
      const auto curPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      std::vector<std::pair<std::uint32_t, std::pair<std::uint32_t, std::uint32_t>>> forceEdits;
      for (std::uint32_t idx : trackedEven) {
        const auto& sf = curPool[idx];
        if (sf.radius > 0.0f && (sf.state & 1U) != 0U) forceEdits.push_back({idx, {sf.state, 0U}});
      }
      patchSurfelPoolStates(gpu, *pw.surfelPoolBuffer, 2048U, forceEdits);
      const std::uint32_t frameBefore = pw.frameIndex;
      static_cast<void>(
          runSurfelFrames(roomOnly, drawsNoBaffle, camFront, 8U, 1, lightsOff, WorldProbeDebugMode::GiOnly, 0.5f));
      const auto afterConst = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      std::uint32_t sentinelHits = 0U;
      for (std::uint32_t idx : trackedEven) {
        const auto& sf = afterConst[idx];
        if (sf.radius > 0.0f && sf.lastLitFrame >= frameBefore) {
          CHECK(((sf.state >> 8U) & 0x7FU) == 1U);
          CHECK(((sf.state >> 5U) & 7U) == 0U);
          CHECK((sf.state & 16U) == 0U);
          CHECK(sf.litVersion == 0xFFFFFFFFU);
          ++sentinelHits;
        }
      }
      CHECK(sentinelHits >= 4U);

      // Exit constant override: sentinel triggers litVersionChanged -> real GI recovers red wall bounce cleanly.
      const auto recovered =
          runSurfelFrames(roomOnly, drawsNoBaffle, camFront, 8U, 10, lightsOff, WorldProbeDebugMode::GiOnly, -1.0f);
      const auto backLeft = regionMean(recovered, kExt, 30, 45, 70, 85);
      CHECK(backLeft[0] > backLeft[1] * 2.0f);
    }
    pw.surfelFreezeSpawn = false;
  }

  // 11. Spec 0362 (Wave 17B) GPU verification: finite FP16 moments/reliability, saturated-moment instability contrast
  //     (without dropping below relGate=0.22), and confirmed-black room validity under Fatal VVL.
  {
    const auto roomEmissive = buildRoomSurfaceCache(cfg, std::span(slabsWithBaffle).first(5), 9U, 12U);
    static_cast<void>(
        runSurfelFrames(roomEmissive, drawsNoBaffle, camFront, 9U, 10, lightsOff, WorldProbeDebugMode::GiOnly));
    auto& pw = view.deferredLive.probeWorld;
    pw.surfelFreezeSpawn = true;

    // 11a + 11b: Paired deterministic comparison on the EXACT same mature static surfels receiving light from the
    //            red emissive slab (r > 0.05, safeOriginConf >= 0.9): clean steady moments vs FP16-overflow moments
    //            (0x7B53 = ~60000.0) under identical deterministic ROMA rays -> strictly lower reliability, 0 flakiness.
    const auto prePool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
    std::vector<std::uint32_t> trackedIds;
    std::vector<SurfelPatchEdit> cleanEdits;
    for (std::uint32_t i = 0U; i < 2048U; ++i) {
      const auto& sf = prePool[i];
      if (sf.radius <= 0.0f || (sf.state & (1U | 4U | 8U)) != (1U | 4U | 8U)) continue;
      if (((sf.bentAndConf >> 24U) & 0xFFU) < 230U) continue;
      const float preR = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrXY & 0xFFFFU));
      if (!std::isfinite(preR) || preR < 0.05f) continue;
      const std::uint32_t matureState = (sf.state & ~(0x7FU << 8U) & ~(7U << 5U) & ~16U) | (65U << 8U);
      trackedIds.push_back(i);
      cleanEdits.push_back({i, matureState, 0U, false, 0U});
    }
    REQUIRE(trackedIds.size() >= 8U);
    patchSurfelPoolMomentsAndStates(gpu, *pw.surfelPoolBuffer, 2048U, cleanEdits);

    const std::uint32_t fClean = pw.frameIndex;
    static_cast<void>(runSurfelFrames(roomEmissive, drawsNoBaffle, camFront, 9U, 1, lightsOff,
                                      WorldProbeDebugMode::GiOnly, -1.0f, false, DiffuseGiLightingChange::None, {},
                                      false));
    const auto cleanPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);

    constexpr std::uint32_t kHalfZeroAndCap = 0x7B530000U;  // meanLum=0.0, meanLumSq=~60000.0 (FP16 cap)
    std::vector<SurfelPatchEdit> unstableEdits;
    for (std::uint32_t id : trackedIds) {
      const auto& sf = cleanPool[id];
      if (sf.radius <= 0.0f || sf.lastLitFrame < fClean) continue;
      const std::uint32_t matureState = (sf.state & ~(0x7FU << 8U) & ~(7U << 5U) & ~16U) | (65U << 8U);
      unstableEdits.push_back({id, matureState, 0U, true, kHalfZeroAndCap});
    }
    REQUIRE(unstableEdits.size() >= 6U);
    patchSurfelPoolMomentsAndStates(gpu, *pw.surfelPoolBuffer, 2048U, unstableEdits);

    const std::uint32_t fUnstable = pw.frameIndex;
    static_cast<void>(runSurfelFrames(roomEmissive, drawsNoBaffle, camFront, 9U, 1, lightsOff,
                                      WorldProbeDebugMode::GiOnly, -1.0f, false, DiffuseGiLightingChange::None, {},
                                      false));
    const auto postPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);

    for (std::uint32_t i = 0U; i < 2048U; ++i) {
      const auto& sf = postPool[i];
      if (sf.radius <= 0.0f || (sf.state & (1U | 8U)) != (1U | 8U)) continue;
      const float r = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrXY & 0xFFFFU));
      const float g = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrXY >> 16U));
      const float b = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW & 0xFFFFU));
      const float rel = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW >> 16U));
      const float m1 = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.momentsHalf & 0xFFFFU));
      const float m2 = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.momentsHalf >> 16U));
      CHECK((std::isfinite(r) && std::isfinite(g) && std::isfinite(b)));
      CHECK((std::isfinite(rel) && rel >= 0.0f && rel <= 1.001f));
      CHECK((std::isfinite(m1) && m1 >= 0.0f && std::isfinite(m2) && m2 >= 0.0f && m2 <= 60100.0f));
    }

    double cleanRelSum = 0.0;
    double unstableRelSum = 0.0;
    int pairedCnt = 0;
    int strictlyLowerCnt = 0;
    int highRadCnt = 0, highRadDrops = 0;
    int lowRadCnt = 0, lowRadDrops = 0;
    double highRadDeltaSum = 0.0, lowRadDeltaSum = 0.0;
    std::vector<double> pairDeltas;
    for (const auto& e : unstableEdits) {
      const auto& sc = cleanPool[e.index];
      const auto& su = postPool[e.index];
      if (su.radius <= 0.0f || su.lastLitFrame < fUnstable) continue;
      const float preR = unpackHalf16Cpu(static_cast<std::uint16_t>(sc.irrXY & 0xFFFFU));
      const float rc = unpackHalf16Cpu(static_cast<std::uint16_t>(sc.irrZW >> 16U));
      const float ru = unpackHalf16Cpu(static_cast<std::uint16_t>(su.irrZW >> 16U));
      CHECK(ru <= rc + 1e-3f);  // Same surfel + same ROMA rays: instability never increases reliability.
      const double delta = double(rc) - double(ru);
      pairDeltas.push_back(delta);
      const bool dropped = (ru < rc - 0.15f);
      if (dropped) ++strictlyLowerCnt;
      if (preR >= 0.12f) {
        ++highRadCnt;
        if (dropped) ++highRadDrops;
        highRadDeltaSum += delta;
      } else {
        ++lowRadCnt;
        if (dropped) ++lowRadDrops;
        lowRadDeltaSum += delta;
      }
      cleanRelSum += rc;
      unstableRelSum += ru;
      ++pairedCnt;
    }
    REQUIRE(pairedCnt >= 6);
    std::sort(pairDeltas.begin(), pairDeltas.end());
    const double medianDelta = pairDeltas[pairDeltas.size() / 2U];
    const double p90Delta = pairDeltas[std::min(pairDeltas.size() - 1U, (pairDeltas.size() * 9U) / 10U)];
    const double dropFrac = double(strictlyLowerCnt) / double(pairedCnt);
    const double cleanMeanRel = cleanRelSum / double(pairedCnt);
    const double unstableMeanRel = unstableRelSum / double(pairedCnt);
    INFO("Wave 17B paired GPU rel clean=" << cleanMeanRel << " unstable=" << unstableMeanRel
                                          << " dropped=" << strictlyLowerCnt << "/" << pairedCnt
                                          << " (" << (dropFrac * 100.0) << "%)"
                                          << " medDelta=" << medianDelta << " p90Delta=" << p90Delta
                                          << " highIrrProxy=" << highRadDrops << "/" << highRadCnt
                                          << " (meanD=" << (highRadCnt > 0 ? highRadDeltaSum / double(highRadCnt) : 0.0)
                                          << ") lowIrrProxy=" << lowRadDrops << "/" << lowRadCnt
                                          << " (meanD=" << (lowRadCnt > 0 ? lowRadDeltaSum / double(lowRadCnt) : 0.0)
                                          << ")");
    // Spec 0377 / Spec 0386 R2: verify direction, drop floor, and bucketed quantile monotonicity.
    CHECK(cleanMeanRel > 0.60);
    CHECK(unstableMeanRel >= 0.22);
    CHECK(strictlyLowerCnt >= 2);
    CHECK(unstableMeanRel < cleanMeanRel - 0.005);
    CHECK(p90Delta >= medianDelta - 1e-6);

    // 11b-cold/warm (Spec 0386 R2 / Spec 0391 B4): cold-startup surfels (age < 4) mature cleanly into settled (age >= 8).
    {
      pw.surfelFreezeSpawn = false;
      static_cast<void>(
          runSurfelFrames(roomEmissive, drawsNoBaffle, camFront, 16U, 2, lightsOff, WorldProbeDebugMode::GiOnly));
      const auto coldPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      std::vector<double> coldRels;
      for (const auto& sf : coldPool) {
        if (sf.radius <= 0.0f || (sf.state & (1U | 4U | 8U)) != (1U | 4U | 8U)) continue;
        if (((sf.bentAndConf >> 24U) & 0xFFU) < 230U) continue;
        if (((sf.state >> 8U) & 0x7FU) < 4U) {
          coldRels.push_back(unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW >> 16U)));
        }
      }
      static_cast<void>(
          runSurfelFrames(roomEmissive, drawsNoBaffle, camFront, 16U, 10, lightsOff, WorldProbeDebugMode::GiOnly));
      const auto warmPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      std::vector<double> warmRels;
      for (const auto& sf : warmPool) {
        if (sf.radius <= 0.0f || (sf.state & (1U | 4U | 8U)) != (1U | 4U | 8U)) continue;
        if (((sf.bentAndConf >> 24U) & 0xFFU) < 230U) continue;
        if (((sf.state >> 8U) & 0x7FU) >= 8U) {
          warmRels.push_back(unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW >> 16U)));
        }
      }
      REQUIRE(coldRels.size() >= 8U);
      REQUIRE(warmRels.size() >= 8U);
      std::sort(coldRels.begin(), coldRels.end());
      std::sort(warmRels.begin(), warmRels.end());
      double coldSum = 0.0, warmSum = 0.0;
      for (double v : coldRels) coldSum += v;
      for (double v : warmRels) warmSum += v;
      const double coldMean = coldSum / double(coldRels.size());
      const double warmMean = warmSum / double(warmRels.size());
      const double coldP50 = coldRels[coldRels.size() / 2U];
      const double warmP50 = warmRels[warmRels.size() / 2U];
      INFO("Wave 17B maturity progression: coldMean(age<4)=" << coldMean << " coldP50=" << coldP50
                                                            << " (n=" << coldRels.size() << ") warmMean(age>=8)="
                                                            << warmMean << " warmP50=" << warmP50
                                                            << " (n=" << warmRels.size() << ")");
      CHECK(warmMean > coldMean + 0.05);
      CHECK(warmP50 >= coldP50 + 0.04);
    }

    // 11c: Confirmed-black closed room (0 lights, 0 emissive, black sky) keeps valid finite reliability >= 0.80
    //      on settled interior wall surfels (safeOriginConf >= 0.9, age >= 4).
    pw.surfelFreezeSpawn = false;
    const auto darkRoom = buildRoomSurfaceCache(cfg, std::span(slabsWithBaffle).first(4), 10U, 13U);
    const auto darkImg =
        runSurfelFrames(darkRoom, drawsNoBaffle, camFront, 10U, 12, lightsOff, WorldProbeDebugMode::GiOnly);
    const auto darkCenter = regionMean(darkImg, kExt, 55, 45, 105, 80);
    CHECK(darkCenter[0] <= 1e-4f);
    CHECK(darkCenter[1] <= 1e-4f);
    CHECK(darkCenter[2] <= 1e-4f);
    const auto darkPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
    double darkRelSum = 0.0;
    int darkCnt = 0;
    for (const auto& sf : darkPool) {
      if (sf.radius <= 0.0f || (sf.state & (1U | 4U | 8U)) != (1U | 4U | 8U)) continue;
      if (((sf.bentAndConf >> 24U) & 0xFFU) < 230U) continue;
      if (((sf.state >> 8U) & 0x7FU) < 4U) continue;
      const float rel = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW >> 16U));
      CHECK((std::isfinite(rel) && rel >= 0.10f));
      darkRelSum += rel;
      ++darkCnt;
    }
    REQUIRE(darkCnt >= 16);
    CHECK(darkRelSum / double(darkCnt) >= 0.65);
  }

  // 12. Spec 0363 / ADR 0396 (Wave 18): Pure GI Emissive Card explicit Stokes + BOM-DDA NEE with bit-2 deduplication:
  //     zero direct-light leak, smooth cyan indirect bounce, zero double-counting, and crisp baffle shadow occlusion.
  {
    // Closed neutral room + opaque center baffle at x in [-0.25, 0.25], z in [-2.6, -0.2] + Pure GI Card on right
    // at (1.4, 0.1, 0.4) in XY plane facing back wall (bit 2 = kSurfaceVoxelFlagPureGiCard | bit 0 = doubleSided = 5U).
    const std::array<RoomBox, 6> neeSlabs{{
        {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.15f, -2.0f, -3.1f}, .bmax = {-2.95f, 2.0f, 3.1f}, .normal = {1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {2.95f, -2.0f, -3.1f}, .bmax = {3.15f, 2.0f, 3.1f}, .normal = {-1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-0.25f, -2.0f, -2.6f}, .bmax = {0.25f, 2.0f, -0.2f}, .normal = {1, 0, 0}, .albedo = {0.25f, 0.25f, 0.25f}, .flags = 1U},
        {.bmin = {0.75f, -0.50f, 0.34f}, .bmax = {2.05f, 0.70f, 0.46f}, .normal = {0, 0, -1},
         .albedo = {0.0f, 0.0f, 0.0f}, .emissive = {0.10f, 8.0f, 10.0f}, .flags = 5U},
    }};
    const auto neeUpload = buildRoomSurfaceCache(cfg, neeSlabs, 11U, 14U);
    std::array<AreaLightGpu, 1> pureGiCard{{
        AreaLightGpu{
            .centerAndHalfW = {1.4f, 0.1f, 0.4f, 0.65f},
            .rightAndHalfH = {1.0f, 0.0f, 0.0f, 0.60f},
            .upAndRange = {0.0f, 1.0f, 0.0f, 9.0f},
            .colorAndFlags = {0.10f, 8.0f, 10.0f,
                              std::bit_cast<float>(kAreaLightFlagAffectGi | kAreaLightFlagTwoSided)},
        },
    }};

    const auto neeFinal =
        runSurfelFrames(neeUpload, drawsNoBaffle, camFront, 11U, 12, lightsOff, WorldProbeDebugMode::Final, -1.0f,
                        false, DiffuseGiLightingChange::None, pureGiCard);
    const auto neeGi =
        runSurfelFrames(neeUpload, drawsNoBaffle, camFront, 11U, 2, lightsOff, WorldProbeDebugMode::GiOnly, -1.0f,
                        false, DiffuseGiLightingChange::None, pureGiCard);

    for (const auto& px : neeGi) {
      REQUIRE((std::isfinite(px[0]) && std::isfinite(px[1]) && std::isfinite(px[2])));
    }

    // Right back wall (x=[105..130], y=[45..75]) directly sees the Pure GI Card; left back wall (x=[28..52], y=[45..75])
    // is shadowed behind the opaque center baffle.
    const auto litFinal = regionMean(neeFinal, kExt, 105, 45, 130, 75);
    const auto litGi = regionMean(neeGi, kExt, 105, 45, 130, 75);
    const auto shadowGi = regionMean(neeGi, kExt, 28, 45, 52, 75);
    INFO("Wave 18 NEE litGi=(" << litGi[0] << "," << litGi[1] << "," << litGi[2] << ") shadowGi=(" << shadowGi[0]
                                << "," << shadowGi[1] << "," << shadowGi[2] << ") litFinalB=" << litFinal[2]);
    // Strong cyan indirect bounce on unoccluded side, zero direct-light leak (Final <= GiOnly, unlike AffectDirect).
    CHECK(litGi[2] > 0.18f);
    CHECK(litGi[2] < 0.36f);  // Matches analytical Stokes physical bound (~0.26-0.31), no energy blow-up.
    CHECK(litGi[2] > litGi[0] * 3.0f);
    CHECK(litGi[1] > litGi[0] * 2.5f);
    CHECK(litFinal[2] <= litGi[2] + 0.02f);
    CHECK(litFinal[2] > 0.12f);
    // Clear BOM-DDA shadow behind opaque center baffle.
    CHECK(shadowGi[2] < litGi[2] * 0.45f);

    // Falsifiable zero-double-counting proof: omitting bit-2 tag (flags=1U) with NEE active double-counts card
    // emission and inflates brightness strictly above bit-2-tagged `litGi`.
    auto neeSlabsUnstripped = neeSlabs;
    neeSlabsUnstripped[5].flags = 1U;
    const auto unstrippedUpload = buildRoomSurfaceCache(cfg, neeSlabsUnstripped, 12U, 15U);
    const auto unstrippedGi =
        runSurfelFrames(unstrippedUpload, drawsNoBaffle, camFront, 12U, 12, lightsOff, WorldProbeDebugMode::GiOnly,
                        -1.0f, false, DiffuseGiLightingChange::None, pureGiCard);
    const auto unstrippedLit = regionMean(unstrippedGi, kExt, 105, 45, 130, 75);
    INFO("Wave 18 bit-2 deduplication check: strippedB=" << litGi[2] << " unstrippedB=" << unstrippedLit[2]);
    CHECK(litGi[2] < unstrippedLit[2] - 0.04f);
  }

  // 13. Spec 0365 / ADR 0398 (Wave 19): Analytic Area Light direct stratified screen-space soft shadows (R3) and
  //     Surface Cache BOM-DDA occlusion (R1) blocking behind-partition multi-bounce GI leaks.
  {
    // 13a. Direct Area Light stratified screen-space soft shadow behind foreground baffleMesh (x in [0.20, 0.65], z=0.50).
    // Use zero-emissive neutral room + AffectDirect-only light so 100% of pixel radiance comes from direct Area Light PBR.
    // Area light at (1.15, 0.0, 1.8) casts a shadow across the back wall at x_world in [-2.35, -0.70] (px x=[46..64]),
    // while right back wall (px x=[108..122]) remains directly illuminated.
    const std::array<RoomBox, 4> neutralSlabs{{
        {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.15f, -2.0f, -3.1f}, .bmax = {-2.95f, 2.0f, 3.1f}, .normal = {1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {2.95f, -2.0f, -3.1f}, .bmax = {3.15f, 2.0f, 3.1f}, .normal = {-1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
    }};
    const auto neutralUpload = buildRoomSurfaceCache(cfg, neutralSlabs, 13U, 17U);
    std::array<AreaLightGpu, 1> directArea{{
        AreaLightGpu{
            .centerAndHalfW = {1.15f, 0.0f, 1.8f, 0.25f},
            .rightAndHalfH = {1.0f, 0.0f, 0.0f, 0.25f},
            .upAndRange = {0.0f, 1.0f, 0.0f, 10.0f},
            .colorAndFlags = {120.0f, 120.0f, 120.0f,
                              std::bit_cast<float>(kAreaLightFlagAffectDirect | kAreaLightFlagTwoSided)},
        },
    }};
    const auto noBaffleFinal =
        runSurfelFrames(neutralUpload, drawsNoBaffle, camFront, 13U, 3, lightsOff, WorldProbeDebugMode::Final, -1.0f,
                        false, DiffuseGiLightingChange::None, directArea);
    const auto withBaffleFinal =
        runSurfelFrames(neutralUpload, drawsWithBaffle, camFront, 14U, 3, lightsOff, WorldProbeDebugMode::Final,
                        -1.0f, false, DiffuseGiLightingChange::None, directArea);
    for (const auto& px : withBaffleFinal) {
      REQUIRE((std::isfinite(px[0]) && std::isfinite(px[1]) && std::isfinite(px[2])));
    }
    const auto noBaffleShadowPatch = regionMean(noBaffleFinal, kExt, 46, 48, 64, 72);
    const auto withBaffleShadowPatch = regionMean(withBaffleFinal, kExt, 46, 48, 64, 72);
    const auto noBaffleLitPatch = regionMean(noBaffleFinal, kExt, 108, 48, 122, 72);
    const auto withBaffleLitPatch = regionMean(withBaffleFinal, kExt, 108, 48, 122, 72);
    INFO("Wave 19 R3 direct screen shadow: noBaffle=" << noBaffleShadowPatch[0] << " withBaffle="
                                                      << withBaffleShadowPatch[0] << " litNo=" << noBaffleLitPatch[0]
                                                      << " litWith=" << withBaffleLitPatch[0]);
    CHECK(noBaffleShadowPatch[0] > 0.12f);
    CHECK(withBaffleShadowPatch[0] < noBaffleShadowPatch[0] * 0.45f);
    CHECK(withBaffleLitPatch[0] > noBaffleLitPatch[0] * 0.80f);

    // 13b. Surface Cache BOM-DDA occlusion (R1): neutral room split by an opaque BOM partition wall at x in [-0.25, 0.25]
    // with an AffectDirect|AffectGi cyan Area Light on the right (1.6, 0.0, -1.0) facing -X.
    // Surface Cache BOM-DDA prevents right-side light from leaking through the partition to left-side voxels/GI.
    const std::array<RoomBox, 5> partSlabs{{
        {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-3.15f, -2.0f, -3.1f}, .bmax = {-2.95f, 2.0f, 3.1f}, .normal = {1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {2.95f, -2.0f, -3.1f}, .bmax = {3.15f, 2.0f, 3.1f}, .normal = {-1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
        {.bmin = {-0.25f, -2.0f, -2.9f}, .bmax = {0.25f, 2.0f, 2.0f}, .normal = {1, 0, 0}, .albedo = {0.20f, 0.20f, 0.20f}, .flags = 1U},
    }};
    const auto partUpload = buildRoomSurfaceCache(cfg, partSlabs, 15U, 16U);
    std::array<AreaLightGpu, 1> rightCyanArea{{
        AreaLightGpu{
            .centerAndHalfW = {1.6f, 0.0f, -1.0f, 0.50f},
            .rightAndHalfH = {0.0f, 0.0f, 1.0f, 0.50f},
            .upAndRange = {0.0f, 1.0f, 0.0f, 10.0f},
            .colorAndFlags = {0.10f, 8.0f, 12.0f,
                              std::bit_cast<float>(kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi |
                                                   kAreaLightFlagTwoSided)},
        },
    }};
    const auto partGi =
        runSurfelFrames(partUpload, drawsNoBaffle, camFront, 15U, 10, lightsOff, WorldProbeDebugMode::GiOnly, -1.0f,
                        false, DiffuseGiLightingChange::None, rightCyanArea);
    const auto litRightGi = regionMean(partGi, kExt, 105, 45, 130, 75);
    const auto shadowedLeftGi = regionMean(partGi, kExt, 28, 45, 52, 75);
    INFO("Wave 19 R1 Surface Cache BOM-DDA: litRightGiB=" << litRightGi[2]
                                                          << " shadowedLeftGiB=" << shadowedLeftGi[2]);
    CHECK(litRightGi[2] > 0.12f);
    CHECK(shadowedLeftGi[2] < litRightGi[2] * 0.35f);
  }

  // Clean GPU teardown.
  view = {};
  REQUIRE(gpu.waitIdle().isOk());
}

namespace {

// Spec 0391 B4 (P1-4): Pure Wave 17B temporal/motion/light-step evaluators shared by live GPU runs & B41-B45 fault tests.
struct Wave17BFixedCamEval {
  bool passed = false;
  bool allFinite = true;
  std::uint32_t maxOverflow = 0U;
  double grandMeanY = 0.0;
  double meanStdW = 0.0;
  double p95StdW = 0.0;
  double p99StdW = 0.0;
  double maxPixStdW = 0.0;
  double worstTileStdW = 0.0;
  double borderMeanStdW = 0.0;
  std::vector<std::string> failures;
};

Wave17BFixedCamEval evaluateFixedCameraTemporal128(Extent2D ext,
                                                   const std::vector<std::vector<std::array<float, 4>>>& frames,
                                                   const std::vector<std::uint32_t>& perFrameOverflow,
                                                   double refAnchorW) {
  Wave17BFixedCamEval out{};
  constexpr int kX0 = 16, kX1 = 80, kY0 = 16, kY1 = 64;
  constexpr int kW = kX1 - kX0;
  constexpr int kH = kY1 - kY0;
  constexpr std::size_t kPix = std::size_t(kW) * std::size_t(kH);
  const std::size_t totalPix = std::size_t(ext.width) * std::size_t(ext.height);
  if (frames.size() != 128U || ext.width < 96U || ext.height < 72U) {
    out.failures.push_back("invalid_input");
    return out;
  }
  for (std::uint32_t ov : perFrameOverflow) out.maxOverflow = std::max(out.maxOverflow, ov);
  if (out.maxOverflow > 0U) out.failures.push_back("tile_overflow");
  if (!std::isfinite(refAnchorW) || refAnchorW <= 0.02) out.failures.push_back("anchor_invalid");

  std::vector<double> sumAll(totalPix, 0.0), sumAll2(totalPix, 0.0);
  for (const auto& img : frames) {
    if (img.size() != totalPix) {
      out.allFinite = false;
      continue;
    }
    for (std::size_t i = 0U; i < totalPix; ++i) {
      const auto& p = img[i];
      if (!std::isfinite(p[0]) || !std::isfinite(p[1]) || !std::isfinite(p[2])) {
        out.allFinite = false;
        continue;
      }
      const double l = 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
      sumAll[i] += l;
      sumAll2[i] += l * l;
    }
  }
  if (!out.allFinite) out.failures.push_back("non_finite");
  if (!out.failures.empty()) return out;

  const double invN = 1.0 / double(frames.size());
  std::vector<double> stdOverW(kPix, 0.0);
  double interiorMeanSum = 0.0;
  double interiorStdSum = 0.0;
  double borderStdSum = 0.0;
  std::size_t borderCnt = 0U;
  for (int y = 0; y < int(ext.height); ++y) {
    for (int x = 0; x < int(ext.width); ++x) {
      const std::size_t gi = std::size_t(y) * ext.width + std::size_t(x);
      const double m = sumAll[gi] * invN;
      const double s = std::sqrt(std::max(sumAll2[gi] * invN - m * m, 0.0));
      const double sw = s / refAnchorW;
      if (x >= kX0 && x < kX1 && y >= kY0 && y < kY1) {
        const std::size_t ri = std::size_t(y - kY0) * std::size_t(kW) + std::size_t(x - kX0);
        stdOverW[ri] = sw;
        interiorMeanSum += m;
        interiorStdSum += sw;
        out.maxPixStdW = std::max(out.maxPixStdW, sw);
      } else {
        borderStdSum += sw;
        ++borderCnt;
      }
    }
  }
  out.grandMeanY = interiorMeanSum / double(kPix);
  out.meanStdW = interiorStdSum / double(kPix);
  out.borderMeanStdW = borderCnt > 0U ? (borderStdSum / double(borderCnt)) : 0.0;

  for (int ty = 0; ty < kH / 16; ++ty) {
    for (int tx = 0; tx < kW / 16; ++tx) {
      double tSum = 0.0;
      for (int dy = 0; dy < 16; ++dy) {
        for (int dx = 0; dx < 16; ++dx) {
          tSum += stdOverW[std::size_t(ty * 16 + dy) * std::size_t(kW) + std::size_t(tx * 16 + dx)];
        }
      }
      out.worstTileStdW = std::max(out.worstTileStdW, tSum / 256.0);
    }
  }
  std::sort(stdOverW.begin(), stdOverW.end());
  out.p95StdW = stdOverW[(kPix * 95U) / 100U];
  out.p99StdW = stdOverW[(kPix * 99U) / 100U];

  if (out.grandMeanY < 0.25 * refAnchorW || out.grandMeanY > 4.0 * refAnchorW) out.failures.push_back("brightness_drift");
  if (out.meanStdW >= 0.045) out.failures.push_back("mean_std");
  if (out.p95StdW >= 0.10) out.failures.push_back("p95_std");
  if (out.p99StdW >= 0.15) out.failures.push_back("p99_std");
  if (out.maxPixStdW >= 0.45) out.failures.push_back("peak_flicker");
  if (out.worstTileStdW >= 0.075) out.failures.push_back("worst_tile");
  if (out.borderMeanStdW >= 0.08) out.failures.push_back("border_flicker");
  out.passed = out.failures.empty();
  return out;
}

struct Wave17BPostMotionEval {
  bool passed = false;
  std::uint32_t maxOverflow = 0U;
  std::array<double, 8> errs{};
  double worstErr = 0.0;
  double energyRatio8 = 0.0;
  std::vector<std::string> failures;
};

Wave17BPostMotionEval evaluatePostMotionGhosting(Extent2D ext,
                                                 const std::vector<std::vector<std::array<float, 4>>>& frames1to8,
                                                 const std::vector<std::array<float, 4>>& steadyPanRef,
                                                 const std::vector<std::uint32_t>& perFrameOverflow) {
  Wave17BPostMotionEval out{};
  const std::size_t totalPix = std::size_t(ext.width) * std::size_t(ext.height);
  if (frames1to8.size() != 8U || steadyPanRef.size() != totalPix) {
    out.failures.push_back("invalid_input");
    return out;
  }
  for (std::uint32_t ov : perFrameOverflow) out.maxOverflow = std::max(out.maxOverflow, ov);
  if (out.maxOverflow > 0U) out.failures.push_back("tile_overflow");

  double refSum = 0.0;
  bool allFin = true;
  for (int y = 20; y < 52; ++y) {
    for (int x = 24; x < 72; ++x) {
      const auto& b = steadyPanRef[std::size_t(y) * ext.width + std::size_t(x)];
      if (!std::isfinite(b[0]) || !std::isfinite(b[1]) || !std::isfinite(b[2])) allFin = false;
      refSum += 0.2126 * b[0] + 0.7152 * b[1] + 0.0722 * b[2];
    }
  }
  double lumSum8 = 0.0;
  for (std::size_t f = 0U; f < 8U; ++f) {
    const auto& img = frames1to8[f];
    if (img.size() != totalPix) {
      allFin = false;
      continue;
    }
    double errSum = 0.0, lumSum = 0.0;
    for (int y = 20; y < 52; ++y) {
      for (int x = 24; x < 72; ++x) {
        const auto& a = img[std::size_t(y) * ext.width + std::size_t(x)];
        const auto& b = steadyPanRef[std::size_t(y) * ext.width + std::size_t(x)];
        if (!std::isfinite(a[0]) || !std::isfinite(a[1]) || !std::isfinite(a[2])) allFin = false;
        const double la = 0.2126 * a[0] + 0.7152 * a[1] + 0.0722 * a[2];
        const double lb = 0.2126 * b[0] + 0.7152 * b[1] + 0.0722 * b[2];
        errSum += std::abs(la - lb);
        lumSum += la;
      }
    }
    out.errs[f] = errSum / std::max(refSum, 1e-6);
    out.worstErr = std::max(out.worstErr, out.errs[f]);
    if (f == 7U) lumSum8 = lumSum;
  }
  if (!allFin) out.failures.push_back("non_finite");
  out.energyRatio8 = lumSum8 / std::max(refSum, 1e-6);
  const double err1 = out.errs[0];
  const double err4 = out.errs[3];
  const double err8 = out.errs[7];
  if (err4 >= 0.14) out.failures.push_back("err4_high");
  if (err8 >= 0.08) out.failures.push_back("err8_high");
  if (err8 > err1 + 0.03) out.failures.push_back("err8_regress");
  if (out.worstErr >= 0.35 || err4 > err1 + 0.06) out.failures.push_back("mid_window_ghost");
  if (out.energyRatio8 < 0.70 || out.energyRatio8 > 1.35) out.failures.push_back("energy_loss");
  out.passed = out.failures.empty();
  return out;
}

struct Wave17BLightStepEval {
  bool passed = false;
  int t90 = 99;
  double maxProgress = 0.0;
  double postStepMeanY = 0.0;
  double postStepMeanStdW = 0.0;
  std::uint32_t maxOverflow = 0U;
  std::vector<std::string> failures;
};

Wave17BLightStepEval evaluateLightStepResponse(double y0, double y1Steady, double steadyRightMeanY,
                                               const std::array<double, 12>& stepSignal,
                                               const std::vector<std::vector<std::array<float, 4>>>& postStep16,
                                               Extent2D ext, const std::vector<std::uint32_t>& perFrameOverflow) {
  Wave17BLightStepEval out{};
  constexpr int kX0 = 16, kX1 = 80, kY0 = 16, kY1 = 64;
  constexpr int kW = kX1 - kX0;
  constexpr int kH = kY1 - kY0;
  constexpr std::size_t kPix = std::size_t(kW) * std::size_t(kH);
  const std::size_t totalPix = std::size_t(ext.width) * std::size_t(ext.height);
  for (std::uint32_t ov : perFrameOverflow) out.maxOverflow = std::max(out.maxOverflow, ov);
  if (out.maxOverflow > 0U) out.failures.push_back("tile_overflow");
  if (!std::isfinite(y0) || !std::isfinite(y1Steady) || y1Steady <= y0 + 0.02 || !std::isfinite(steadyRightMeanY) ||
      steadyRightMeanY <= 0.01 || postStep16.size() != 16U) {
    out.failures.push_back("invalid_step");
    return out;
  }

  const double denom = y1Steady - y0;
  std::array<double, 12> prog{};
  for (std::size_t f = 0U; f < 12U; ++f) {
    if (!std::isfinite(stepSignal[f])) {
      out.failures.push_back("non_finite");
      return out;
    }
    prog[f] = (stepSignal[f] - y0) / denom;
    out.maxProgress = std::max(out.maxProgress, prog[f]);
  }
  auto inBand = [&](std::size_t i) { return prog[i] >= 0.90 && prog[i] <= 1.10; };
  for (std::size_t f = 0U; f <= 9U; ++f) {
    if (inBand(f) && inBand(f + 1U) && inBand(f + 2U)) {
      out.t90 = static_cast<int>(f + 1U);
      break;
    }
  }
  if (out.t90 > 6) out.failures.push_back("t90_out_of_band");
  if (out.maxProgress > 1.35) out.failures.push_back("overshoot");
  if (prog[9] < 0.85 || prog[10] < 0.85 || prog[11] < 0.85 || prog[9] > 1.15 || prog[10] > 1.15 || prog[11] > 1.15) {
    out.failures.push_back("tail_collapse");
  }

  std::vector<double> psSum(kPix, 0.0), psSum2(kPix, 0.0);
  bool allFin = true;
  for (const auto& img : postStep16) {
    if (img.size() != totalPix) {
      allFin = false;
      continue;
    }
    for (int y = kY0; y < kY1; ++y) {
      for (int x = kX0; x < kX1; ++x) {
        const auto& p = img[std::size_t(y) * ext.width + std::size_t(x)];
        if (!std::isfinite(p[0]) || !std::isfinite(p[1]) || !std::isfinite(p[2])) {
          allFin = false;
          continue;
        }
        const double l = 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
        const std::size_t idx = std::size_t(y - kY0) * std::size_t(kW) + std::size_t(x - kX0);
        psSum[idx] += l;
        psSum2[idx] += l * l;
      }
    }
  }
  if (!allFin) out.failures.push_back("non_finite");
  double psMeanY = 0.0, psStdSum = 0.0;
  for (std::size_t i = 0U; i < kPix; ++i) {
    const double m = psSum[i] / 16.0;
    psMeanY += m;
    psStdSum += std::sqrt(std::max(psSum2[i] / 16.0 - m * m, 0.0));
  }
  out.postStepMeanY = psMeanY / double(kPix);
  out.postStepMeanStdW = (psStdSum / double(kPix)) / steadyRightMeanY;
  if (out.postStepMeanY < 0.35 * steadyRightMeanY || out.postStepMeanY <= 0.01) {
    out.failures.push_back("post_step_blackout");
  }
  if (out.postStepMeanStdW >= 0.12) out.failures.push_back("post_step_std");
  out.passed = out.failures.empty();
  return out;
}

}  // namespace

TEST_CASE("Spec 0386 R2 / Spec 0391 B4 (P1-4): Wave 17B 128-frame temporal jitter, post-motion ghosting & light-step response",
          "[vulkan_backend][diffuse_gi][surfel][temporal][gpu]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const RenderPipelineShaderSet shaders = buildShaderSet(manifestRes.value());

  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Surfel GI Temporal 128f test", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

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

  constexpr Extent2D kExt{96, 72};
  const double aspect = double(kExt.width) / double(kExt.height);
  const auto cfg = WorldProbeGridConfig::bistroLocal96();
  auto whiteTex = uploadSolid2d(gpu, {255, 255, 255, 255});
  auto blackTex = uploadSolid2d(gpu, {0, 0, 0, 255});
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(matSampler.isOk());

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
  Material greenMat = makeMat({0.04f, 0.90f, 0.04f});

  Mesh floorMesh = buildQuadMesh(gpu, {-3, -2, 3}, {3, -2, 3}, {3, -2, -3}, {-3, -2, -3}, {0, 1, 0}, {1, 0, 0});
  Mesh backMesh = buildQuadMesh(gpu, {-3, -2, -3}, {3, -2, -3}, {3, 2, -3}, {-3, 2, -3}, {0, 0, 1}, {1, 0, 0});
  Mesh leftMesh = buildQuadMesh(gpu, {-3, -2, 3}, {-3, -2, -3}, {-3, 2, -3}, {-3, 2, 3}, {1, 0, 0}, {0, 0, -1});
  Mesh rightMesh = buildQuadMesh(gpu, {3, -2, -3}, {3, -2, 3}, {3, 2, 3}, {3, 2, -3}, {-1, 0, 0}, {0, 0, 1});
  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> roomDraws = {
      {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &leftMesh, .material = &redMat, .objectToWorld = idMat},
      {.mesh = &rightMesh, .material = &greenMat, .objectToWorld = idMat},
  };

  const std::array<RoomBox, 5> roomSlabs{{
      {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.15f, -2.0f, -3.1f}, .bmax = {-2.95f, 2.0f, 3.1f}, .normal = {1, 0, 0}, .albedo = {0.90f, 0.04f, 0.04f}},
      {.bmin = {2.95f, -2.0f, -3.1f}, .bmax = {3.15f, 2.0f, 3.1f}, .normal = {-1, 0, 0}, .albedo = {0.04f, 0.90f, 0.04f}},
      {.bmin = {-3.15f, -1.0f, -2.8f}, .bmax = {-2.90f, 1.0f, -1.2f}, .normal = {1, 0, 0},
       .albedo = {0.90f, 0.04f, 0.04f}, .emissive = {3.5f, 0.05f, 0.05f}},
  }};
  const auto emissiveUpload = buildRoomSurfaceCache(cfg, roomSlabs, 1U, 1U);
  const auto neutralUpload = buildRoomSurfaceCache(cfg, std::span(roomSlabs).first(4), 2U, 2U);

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);
  bool materialsAdded = true;

  auto stepOne = [&](const SceneSurfaceCacheUpload& upload, const CornellCamera& cam, std::uint64_t sceneGen,
                     const LightSetup& lights, DiffuseGiLightingChange change, bool readBack) {
    const auto viewM = cam.viewMatrix();
    const auto projM = cam.projectionMatrix(aspect);
    const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, cam.eye),
                                   {float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)}};
    writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, aspect, lights);
    ViewEffectsSettings fx{};
    fx.diffuseGiMode = DiffuseGiMode::ProbeSurfel;
    fx.blackSkyBackground = true;
    auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                   .extent = kExt,
                                                   .targetFormat = Format::Rgba8Unorm,
                                                   .renderPathRequest = RenderPath::Deferred,
                                                   .camera = camState,
                                                   .effects = fx,
                                                   .hasEnvironment = false,
                                                   .hasDirectionalLight = false,
                                                   .drawItems = roomDraws,
                                                   .materialsAddedThisFrame = materialsAdded,
                                                   .sceneGeneration = sceneGen,
                                                   .cameraIdentity = 1U,
                                                   .diffuseGiSurfaceCache = &upload,
                                                   .diffuseGiLightingChange = change,
                                               });
    materialsAdded = false;
    REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi));
    auto& pw = view.deferredLive.probeWorld;
    pw.staggeredStride = 1U;
    pw.multiBounceBeta = 0.0f;
    pw.surfelCosineSupplement = true;
    pw.writeParams(pw.makeSceneParams(false, 0.75f, -1.0f));
    pw.writeSurfelParams(pw.makeSurfelParams(viewM, projM, camState.worldPosition, sceneGen, -1.0f, 1.0f));
    prep.probeWorldDebugMode = WorldProbeDebugMode::GiOnly;

    {
      auto target = offscreen.value()->acquireTarget();
      auto cmd = gpu.createCommandList();
      REQUIRE((target.isOk() && cmd.isOk()));
      static_cast<void>(pipeline.recordLiveView(
          view, prep, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *outPipePtr,
              .drawItems = roomDraws,
              .shadowCasterDrawItems = roomDraws,
              .finalColorState = ResourceState::TransferSource,
          }));
      REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
    }
    pipeline.commitLiveView(view, prep, true);
    return readBack ? readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *view.deferredLive.sampler, kExt)
                    : std::vector<std::array<float, 4>>{};
  };

  const CornellCamera camFront{{0.0, 0.0, 3.6}, {0.0, -0.1, -2.0}, {0, 1, 0}, 1.04719755};
  const CornellCamera camPan{{0.35, 0.0, 3.6}, {0.35, -0.1, -2.0}, {0, 1, 0}, 1.04719755};
  LightSetup steadyLit{};
  steadyLit.ptEnabled = true;
  steadyLit.ptPosition = {2.1f, 0.0f, 1.8f};
  steadyLit.ptRange = 5.5f;
  steadyLit.ptColor = {0.1f, 1.0f, 0.1f};
  steadyLit.ptIntensity = 12.0f;

  // 1. Fixed-camera 128-frame steady-state luminance std/W, P95, P99, border-ring, peak & per-frame meta[12].
  constexpr int kX0 = 16, kX1 = 80, kY0 = 16, kY1 = 64;
  for (int w = 0; w < 31; ++w) {
    static_cast<void>(stepOne(emissiveUpload, camFront, 1U, steadyLit, DiffuseGiLightingChange::None, false));
  }
  const auto anchorImg = stepOne(emissiveUpload, camFront, 1U, steadyLit, DiffuseGiLightingChange::None, true);
  double refAnchorW = 0.0;
  for (int y = kY0; y < kY1; ++y) {
    for (int x = kX0; x < kX1; ++x) {
      const auto& p = anchorImg[std::size_t(y) * kExt.width + std::size_t(x)];
      refAnchorW += 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
    }
  }
  refAnchorW /= double((kX1 - kX0) * (kY1 - kY0));
  REQUIRE(refAnchorW > 0.02);

  std::vector<std::vector<std::array<float, 4>>> frames128;
  frames128.reserve(128U);
  std::vector<std::uint32_t> overflow128;
  overflow128.reserve(128U);
  for (int f = 0; f < 128; ++f) {
    frames128.push_back(stepOne(emissiveUpload, camFront, 1U, steadyLit, DiffuseGiLightingChange::None, true));
    overflow128.push_back(readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer)[12]);
  }
  const auto meta128 = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
  CHECK(meta128[0] + meta128[5] == kSurfelMaxCount);

  const auto fixedEval = evaluateFixedCameraTemporal128(kExt, frames128, overflow128, refAnchorW);
  INFO("Spec 0391 128f temporal: anchorW=" << refAnchorW << " grandMeanY=" << fixedEval.grandMeanY
                                          << " meanStd/W=" << fixedEval.meanStdW << " p95/W=" << fixedEval.p95StdW
                                          << " p99/W=" << fixedEval.p99StdW << " peak/W=" << fixedEval.maxPixStdW
                                          << " worstTile/W=" << fixedEval.worstTileStdW
                                          << " border/W=" << fixedEval.borderMeanStdW
                                          << " maxOverflow=" << fixedEval.maxOverflow);
  for (const auto& reason : fixedEval.failures) INFO("fixedEval failure: " << reason);
  CHECK(fixedEval.passed);

  // 2. Post-motion ghosting check: read back ALL 8 post-motion frames 1..8 + per-frame meta[12].
  for (int i = 0; i < 15; ++i) {
    static_cast<void>(stepOne(emissiveUpload, camPan, 1U, steadyLit, DiffuseGiLightingChange::None, false));
  }
  const auto steadyPanRef = stepOne(emissiveUpload, camPan, 1U, steadyLit, DiffuseGiLightingChange::None, true);
  for (int i = 0; i < 16; ++i) {
    static_cast<void>(stepOne(emissiveUpload, camFront, 1U, steadyLit, DiffuseGiLightingChange::None, false));
  }
  for (int s = 1; s <= 8; ++s) {
    const double x = 0.35 * (double(s) / 8.0);
    const CornellCamera camStep{{x, 0.0, 3.6}, {x, -0.1, -2.0}, {0, 1, 0}, 1.04719755};
    static_cast<void>(stepOne(emissiveUpload, camStep, 1U, steadyLit, DiffuseGiLightingChange::None, false));
  }
  std::vector<std::vector<std::array<float, 4>>> motionFrames;
  motionFrames.reserve(8U);
  std::vector<std::uint32_t> motionOverflow;
  motionOverflow.reserve(8U);
  for (int f = 1; f <= 8; ++f) {
    motionFrames.push_back(stepOne(emissiveUpload, camPan, 1U, steadyLit, DiffuseGiLightingChange::None, true));
    motionOverflow.push_back(readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer)[12]);
  }
  const auto motionEval = evaluatePostMotionGhosting(kExt, motionFrames, steadyPanRef, motionOverflow);
  INFO("Spec 0391 post-motion ghosting relErr: f+1=" << motionEval.errs[0] << " f+4=" << motionEval.errs[3]
                                                     << " f+8=" << motionEval.errs[7]
                                                     << " worst=" << motionEval.worstErr
                                                     << " energyRatio8=" << motionEval.energyRatio8);
  for (const auto& reason : motionEval.failures) INFO("motionEval failure: " << reason);
  CHECK(motionEval.passed);

  // 3. Light-step response against independent pre-warmed steady Y1, two-sided +-10% band & blackout check.
  LightSetup spotLeft{};
  spotLeft.ptEnabled = true;
  spotLeft.ptPosition = {0.0f, 0.2f, 0.0f};
  spotLeft.ptRange = 9.0f;
  spotLeft.ptColor = {1.0f, 0.85f, 0.75f};
  spotLeft.ptIntensity = 24.0f;
  spotLeft.spotEnabled = true;
  spotLeft.spotDirection = {-1.0f, 0.0f, 0.0f};
  spotLeft.packedSpotCones = packSpotCone(0.35f, 0.65f);

  LightSetup spotRight = spotLeft;
  spotRight.spotDirection = {1.0f, 0.0f, 0.0f};

  // Measure independent pre-warmed steady Y1 & steadyRightMeanY on clean sceneGen=3 before stepping on sceneGen=2.
  for (int w = 0; w < 15; ++w) {
    static_cast<void>(stepOne(neutralUpload, camFront, 3U, spotRight, DiffuseGiLightingChange::None, false));
  }
  double y1SteadySum = 0.0;
  double steadyRightMeanY = 0.0;
  for (int k = 0; k < 4; ++k) {
    const auto sImg = stepOne(neutralUpload, camFront, 3U, spotRight, DiffuseGiLightingChange::None, true);
    const auto sm = regionMean(sImg, kExt, 24, 24, 72, 52);
    y1SteadySum += double(sm[1]) - double(sm[0]);
    for (int y = kY0; y < kY1; ++y) {
      for (int x = kX0; x < kX1; ++x) {
        const auto& p = sImg[std::size_t(y) * kExt.width + std::size_t(x)];
        steadyRightMeanY += 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
      }
    }
  }
  const double y1Steady = y1SteadySum / 4.0;
  steadyRightMeanY /= (4.0 * double((kX1 - kX0) * (kY1 - kY0)));

  for (int w = 0; w < 15; ++w) {
    static_cast<void>(stepOne(neutralUpload, camFront, 2U, spotLeft, DiffuseGiLightingChange::None, false));
  }
  const auto preStepImg = stepOne(neutralUpload, camFront, 2U, spotLeft, DiffuseGiLightingChange::None, true);
  const auto preMean = regionMean(preStepImg, kExt, 24, 24, 72, 52);
  const double y0 = double(preMean[1]) - double(preMean[0]);

  std::array<double, 12> stepSignal{};
  std::vector<std::uint32_t> stepOverflow;
  stepOverflow.reserve(28U);
  for (int f = 0; f < 12; ++f) {
    const auto img = stepOne(neutralUpload, camFront, 2U, spotRight,
                             (f == 0) ? DiffuseGiLightingChange::Step : DiffuseGiLightingChange::None, true);
    const auto m = regionMean(img, kExt, 24, 24, 72, 52);
    stepSignal[std::size_t(f)] = double(m[1]) - double(m[0]);
    stepOverflow.push_back(readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer)[12]);
  }
  std::vector<std::vector<std::array<float, 4>>> postStep16;
  postStep16.reserve(16U);
  for (int f = 0; f < 16; ++f) {
    postStep16.push_back(stepOne(neutralUpload, camFront, 2U, spotRight, DiffuseGiLightingChange::None, true));
    stepOverflow.push_back(readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer)[12]);
  }
  const auto stepEval =
      evaluateLightStepResponse(y0, y1Steady, steadyRightMeanY, stepSignal, postStep16, kExt, stepOverflow);
  INFO("Spec 0391 light-step: y0=" << y0 << " y1Steady=" << y1Steady << " T90=" << stepEval.t90
                                   << " maxProg=" << stepEval.maxProgress
                                   << " postStepMeanY=" << stepEval.postStepMeanY
                                   << " steadyRightMeanY=" << steadyRightMeanY
                                   << " postStepMeanStd/W=" << stepEval.postStepMeanStdW);
  for (const auto& reason : stepEval.failures) INFO("stepEval failure: " << reason);
  CHECK(stepEval.passed);

  view = {};
  REQUIRE(gpu.waitIdle().isOk());
}

TEST_CASE("Spec 0391 B41-B45: Wave 17B temporal evaluators reject injected border, overflow, ghost, overshoot & blackout faults",
          "[vulkan_backend][diffuse_gi][surfel][temporal]") {
  constexpr Extent2D kExt{96, 72};
  const std::size_t kTotal = std::size_t(kExt.width) * std::size_t(kExt.height);
  auto makeSolid = [&](float r, float g, float b) {
    return std::vector<std::array<float, 4>>(kTotal, {r, g, b, 1.0f});
  };
  auto hasReason = [](const std::vector<std::string>& v, const char* tag) {
    return std::find(v.begin(), v.end(), tag) != v.end();
  };

  // Clean synthetic baseline passes all 3 evaluators.
  std::vector<std::vector<std::array<float, 4>>> clean128(128U, makeSolid(0.25f, 0.25f, 0.25f));
  std::vector<std::uint32_t> cleanOv128(128U, 0U);
  REQUIRE(evaluateFixedCameraTemporal128(kExt, clean128, cleanOv128, 0.25).passed);

  // B41a: Border-only flicker outside inner 64x48 ROI must fail with "border_flicker".
  {
    auto borderBad = clean128;
    for (std::size_t f = 0U; f < 128U; ++f) {
      const float v = (f & 1U) ? 0.50f : 0.05f;
      for (int y = 0; y < 16; ++y) {
        for (int x = 0; x < int(kExt.width); ++x) {
          borderBad[f][std::size_t(y) * kExt.width + std::size_t(x)] = {v, v, v, 1.0f};
        }
      }
    }
    const auto res = evaluateFixedCameraTemporal128(kExt, borderBad, cleanOv128, 0.25);
    CHECK_FALSE(res.passed);
    CHECK(hasReason(res.failures, "border_flicker"));
  }
  // B41b: Single-frame meta[12]=1 overflow on frame 42 (cleared by frame 128) must fail with "tile_overflow".
  {
    auto ovBad = cleanOv128;
    ovBad[42] = 1U;
    const auto res = evaluateFixedCameraTemporal128(kExt, clean128, ovBad, 0.25);
    CHECK_FALSE(res.passed);
    CHECK(hasReason(res.failures, "tile_overflow"));
  }

  // B42: Post-motion ghost spike at frame +4 (while f+1 and f+8 match reference) must fail with "err4_high" / "mid_window_ghost".
  {
    const auto ref = makeSolid(0.30f, 0.30f, 0.30f);
    std::vector<std::vector<std::array<float, 4>>> mFrames(8U, ref);
    const std::vector<std::uint32_t> mOv(8U, 0U);
    REQUIRE(evaluatePostMotionGhosting(kExt, mFrames, ref, mOv).passed);
    mFrames[3] = makeSolid(0.45f, 0.45f, 0.45f);  // +50% spike on frame +4
    const auto res = evaluatePostMotionGhosting(kExt, mFrames, ref, mOv);
    CHECK_FALSE(res.passed);
    CHECK(hasReason(res.failures, "err4_high"));
    CHECK(hasReason(res.failures, "mid_window_ghost"));
  }

  // Light-step clean baseline & B43 (10x overshoot), B44 (fast reach then collapse), B45 (post-step blackout std=0).
  {
    const double y0 = -0.10;
    const double y1 = +0.20;
    const std::vector<std::vector<std::array<float, 4>>> cleanPost16(16U, makeSolid(0.20f, 0.40f, 0.20f));
    const double steadyY = 0.2126 * 0.20 + 0.7152 * 0.40 + 0.0722 * 0.20;
    const std::vector<std::uint32_t> sOv(28U, 0U);
    const std::array<double, 12> cleanSig{0.10, 0.18, 0.19, 0.20, 0.20, 0.20, 0.20, 0.20, 0.20, 0.20, 0.20, 0.20};
    REQUIRE(evaluateLightStepResponse(y0, y1, steadyY, cleanSig, cleanPost16, kExt, sOv).passed);

    // B43: 10x overshoot fails two-sided +-10% band & overshoot check.
    std::array<double, 12> overSig{};
    overSig.fill(y0 + 10.0 * (y1 - y0));
    const auto r43 = evaluateLightStepResponse(y0, y1, steadyY, overSig, cleanPost16, kExt, sOv);
    CHECK_FALSE(r43.passed);
    CHECK(hasReason(r43.failures, "t90_out_of_band"));
    CHECK(hasReason(r43.failures, "overshoot"));

    // B44: Fast reach on frames 0..2 followed by tail collapse to 0.2x on frames 9..11 fails "tail_collapse".
    const std::array<double, 12> colSig{0.20, 0.20, 0.20, 0.15, 0.10, 0.05, 0.02, 0.0, -0.02, -0.04, -0.04, -0.04};
    const auto r44 = evaluateLightStepResponse(y0, y1, steadyY, colSig, cleanPost16, kExt, sOv);
    CHECK_FALSE(r44.passed);
    CHECK(hasReason(r44.failures, "tail_collapse"));

    // B45: Post-step blackout (all zeros -> std==0) fails "post_step_blackout".
    const std::vector<std::vector<std::array<float, 4>>> blackPost16(16U, makeSolid(0.0f, 0.0f, 0.0f));
    const auto r45 = evaluateLightStepResponse(y0, y1, steadyY, cleanSig, blackPost16, kExt, sOv);
    CHECK_FALSE(r45.passed);
    CHECK(hasReason(r45.failures, "post_step_blackout"));
  }
}

TEST_CASE("Spec 0391 B13-B14: GPU surfel_tile_depth stride-clear, surfel_tile_prefix stage 1 bitmap-cursor & tail aliasing",
          "[vulkan_backend][diffuse_gi][surfel][gpu]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const auto& manifest = manifestRes.value();

  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Surfel Rotation B13-B14 test", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

  const auto depthSpv = readSpirvFile(*manifest.resolveComputeSpirv("diffuse_gi/surfel_tile_depth"));
  const auto prefixSpv = readSpirvFile(*manifest.resolveComputeSpirv("diffuse_gi/surfel_tile_prefix"));
  const std::array<ComputeBindingDesc, 4> depthBindings{{
      {.binding = 0, .type = ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 2, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 3, .type = ComputeDescriptorType::StorageBuffer},
  }};
  const std::array<ComputeBindingDesc, 4> prefixBindings{{
      {.binding = 0, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 2, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 3, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto depthPipe = gpu.createComputePipeline(
      {.computeShader = {depthSpv.data(), depthSpv.size()}, .bindings = depthBindings});
  auto prefixPipe = gpu.createComputePipeline({.computeShader = {prefixSpv.data(), prefixSpv.size()},
                                               .bindings = prefixBindings,
                                               .pushConstantSizeBytes = sizeof(SurfelPrefixPush)});
  auto sampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  auto depthTex = gpu.createTexture({.extent = {16, 16}, .sampled = true});
  auto colorOut = gpu.createOffscreenTarget({.extent = {16, 16}, .format = Format::Rgba8Unorm});
  REQUIRE((depthPipe.isOk() && prefixPipe.isOk() && sampler.isOk() && depthTex.isOk() && colorOut.isOk()));

  constexpr std::uint32_t kMetaUints = 16U + kSurfelMaxCount + kSurfelMaxUpdates;
  constexpr std::uint32_t kQueueBase = 16U + kSurfelMaxCount;
  constexpr std::uint32_t kBitmapUints = kSurfelMaxCount / 32U;
  constexpr std::uint32_t kBitmapBase = kQueueBase + (kSurfelMaxUpdates - kBitmapUints);
  auto paramsBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                     .sizeBytes = sizeof(SurfelParamsGpu),
                                     .memoryUsage = BufferMemoryUsage::HostVisible});
  auto metaBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                   .sizeBytes = std::size_t{kMetaUints} * sizeof(std::uint32_t),
                                   .memoryUsage = BufferMemoryUsage::HostVisible});
  auto scratchBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                      .sizeBytes = 4096U * sizeof(std::uint32_t),
                                      .memoryUsage = BufferMemoryUsage::HostVisible});
  auto indexBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                    .sizeBytes = 4096U * sizeof(std::uint32_t),
                                    .memoryUsage = BufferMemoryUsage::HostVisible});
  REQUIRE((paramsBuf.isOk() && metaBuf.isOk() && scratchBuf.isOk() && indexBuf.isOk()));

  auto makeParams = [](std::uint32_t maxSurfels, std::uint32_t maxUpdates, std::uint32_t priorityBudget,
                       std::uint32_t flags) {
    SurfelParamsGpu sp{};
    sp.screenAndTiles = {16U, 16U, 1U, 1U};  // Single 1x1 tile exercises full 1024-uint stride clear with 64 threads!
    sp.poolAndBudget = {maxSurfels, 256U, maxUpdates, priorityBudget};
    sp.frameAndFlags = {10U, 1U, 1U, flags};
    sp.projection = {1.0f, 1.0f, 0.0f, 1.0f};
    return sp;
  };

  auto runDepthPass = [&](const SurfelParamsGpu& sp) {
    std::memcpy(paramsBuf.value()->mappedData(), &sp, sizeof(sp));
    auto tgt = colorOut.value()->acquireTarget();
    auto cmd = gpu.createCommandList();
    REQUIRE((tgt.isOk() && cmd.isOk()));
    RenderGraphBuilder g;
    const auto rCol = g.declareResource("col");
    const auto rDep = g.declareResource("dep");
    const auto rScr = g.declareResource("scr");
    const auto rMeta = g.declareResource("meta");
    const auto pClr = g.declarePass("clear_depth");
    g.writes(pClr, rCol, ResourceState::ColorAttachmentOutput);
    g.writes(pClr, rDep, ResourceState::DepthAttachmentReadWrite);
    g.setExecute(pClr, [](CommandList&) {});
    const auto p = g.declarePass("tile_depth");
    g.reads(p, rDep, ResourceState::ComputeShaderSampledRead);
    g.writes(p, rScr, ResourceState::ComputeShaderWrite);
    g.writes(p, rMeta, ResourceState::ComputeShaderWrite);
    g.setExecute(p, [&](CommandList& c) {
      c.bindComputePipeline(*depthPipe.value());
      c.bindComputeDepthTexture(0, *depthTex.value(), *sampler.value());
      c.bindComputeStorageBuffer(1, *paramsBuf.value());
      c.bindComputeStorageBuffer(2, *scratchBuf.value());
      c.bindComputeStorageBuffer(3, *metaBuf.value());
      c.dispatch(1U, 1U, 1U);
    });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0),
              .target = tgt.value().get(),
              .colorClear = {0.0f, 0.0f, 0.0f, 1.0f},
              .finalState = ResourceState::TransferSource},
             {.resource = compiled.value().resourceAt(1),
              .depthTexture = depthTex.value().get(),
              .depthClear = 1.0f},
             {.resource = compiled.value().resourceAt(2),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = scratchBuf.value().get()},
             {.resource = compiled.value().resourceAt(3),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = metaBuf.value().get()}},
            *cmd.value());
    REQUIRE((gpu.submit(std::move(cmd.value()), *tgt.value()).isOk() && gpu.waitIdle().isOk()));
  };

  auto runPrefixPass = [&](const SurfelParamsGpu& sp) {
    std::memcpy(paramsBuf.value()->mappedData(), &sp, sizeof(sp));
    auto cmd = gpu.createCommandList();
    REQUIRE(cmd.isOk());
    RenderGraphBuilder g;
    const auto rMeta = g.declareResource("meta");
    const auto rScr = g.declareResource("scr");
    const auto rIdx = g.declareResource("idx");
    const auto p = g.declarePass("tile_prefix");
    g.writes(p, rMeta, ResourceState::ComputeShaderWrite);
    g.writes(p, rScr, ResourceState::ComputeShaderWrite);
    g.writes(p, rIdx, ResourceState::ComputeShaderWrite);
    g.setExecute(p, [&](CommandList& c) {
      auto dispatchStage = [&](std::uint32_t stage) {
        c.bindComputePipeline(*prefixPipe.value());
        c.bindComputeStorageBuffer(0, *paramsBuf.value());
        c.bindComputeStorageBuffer(1, *metaBuf.value());
        c.bindComputeStorageBuffer(2, *scratchBuf.value());
        c.bindComputeStorageBuffer(3, *indexBuf.value());
        const SurfelPrefixPush push{.stage = stage};
        c.pushComputeConstant(&push, sizeof(push));
        c.dispatch(1U, 1U, 1U);
      };
      dispatchStage(0U);
      c.transitionResource(*metaBuf.value(), ResourceState::ComputeShaderWrite, ResourceState::ComputeShaderWrite);
      c.transitionResource(*scratchBuf.value(), ResourceState::ComputeShaderWrite, ResourceState::ComputeShaderWrite);
      dispatchStage(1U);
      c.transitionResource(*scratchBuf.value(), ResourceState::ComputeShaderWrite, ResourceState::ComputeShaderWrite);
      c.transitionResource(*indexBuf.value(), ResourceState::ComputeShaderWrite, ResourceState::ComputeShaderWrite);
      dispatchStage(2U);
    });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = metaBuf.value().get()},
             {.resource = compiled.value().resourceAt(1),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = scratchBuf.value().get()},
             {.resource = compiled.value().resourceAt(2),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = indexBuf.value().get()}},
            *cmd.value());
    REQUIRE((gpu.submitCompute(std::move(cmd.value())).isOk() && gpu.waitIdle().isOk()));
  };

  auto* metaHost = static_cast<std::uint32_t*>(metaBuf.value()->mappedData());
  auto* scratchHost = static_cast<std::uint32_t*>(scratchBuf.value()->mappedData());

  // Case 1: Single-tile 1x1 surfel_tile_depth stride-clears all 1024 bitmap words, clears meta[4..12], preserves meta[13].
  std::memset(metaHost, 0, std::size_t{kMetaUints} * sizeof(std::uint32_t));
  std::memset(scratchHost, 0, 4096U * sizeof(std::uint32_t));
  metaHost[3] = 5U;    // kMetaLastSceneGen
  metaHost[13] = 777U; // kMetaRotateCursor
  for (std::uint32_t i = 4U; i <= 12U; ++i) metaHost[i] = 99U;
  for (std::uint32_t i = 0U; i < kBitmapUints; ++i) metaHost[kBitmapBase + i] = 0xFFFFFFFFU;
  runDepthPass(makeParams(kSurfelMaxCount, 2048U, 512U, 5U << 8U));
  for (std::uint32_t i = 4U; i <= 12U; ++i) CHECK(metaHost[i] == 0U);
  CHECK(metaHost[13] == 777U);
  for (std::uint32_t i = 0U; i < kBitmapUints; ++i) REQUIRE(metaHost[kBitmapBase + i] == 0U);

  // Scene-generation change or resetPool resets meta[13] to 0.
  runDepthPass(makeParams(kSurfelMaxCount, 2048U, 512U, 6U << 8U));
  CHECK(metaHost[13] == 0U);
  metaHost[13] = 555U;
  runDepthPass(makeParams(kSurfelMaxCount, 2048U, 512U, (5U << 8U) | 1U));
  CHECK(metaHost[13] == 0U);

  // Case 2: Warmup B=0 (priorityBudget == maxUpdates == 8192) leaves [7168..8192) sentinels and meta[13] untouched.
  metaHost[3] = 5U;
  metaHost[13] = 4321U;
  for (std::uint32_t i = 0U; i < kBitmapUints; ++i) metaHost[kBitmapBase + i] = 0xA5000000U | i;
  const auto warmupSp = makeParams(kSurfelMaxCount, kSurfelMaxUpdates, kSurfelMaxUpdates, 5U << 8U);
  runDepthPass(warmupSp);
  runPrefixPass(warmupSp);
  CHECK(metaHost[10] == 0U);
  CHECK(metaHost[13] == 4321U);
  for (std::uint32_t i = 0U; i < kBitmapUints; ++i) REQUIRE(metaHost[kBitmapBase + i] == (0xA5000000U | i));

  // Case 3: 64+64+1 sparse/tail counterexample at B=129, cursor=65 -> exact 129 unique IDs in cyclic order.
  std::memset(metaHost, 0, std::size_t{kMetaUints} * sizeof(std::uint32_t));
  metaHost[3] = 5U;
  metaHost[13] = 65U;
  for (std::uint32_t id = 0U; id < 129U; ++id) metaHost[kBitmapBase + (id >> 5U)] |= (1U << (id & 31U));
  runPrefixPass(makeParams(129U, 512U + 129U, 512U, 5U << 8U));
  REQUIRE(metaHost[10] == 129U);
  CHECK(metaHost[13] == 65U);
  for (std::uint32_t k = 0U; k < 129U; ++k) {
    REQUIRE(metaHost[kQueueBase + 512U + k] == ((65U + k) % 129U));
  }

  // Case 4: Full-budget tail aliasing (maxUpdates=8192, priorityBudget=6144, B=2048 -> overwrites [7168..8191]).
  std::memset(metaHost, 0, std::size_t{kMetaUints} * sizeof(std::uint32_t));
  metaHost[3] = 5U;
  metaHost[13] = 15000U;
  std::vector<std::uint32_t> eligible;
  eligible.reserve(4096U);
  for (std::uint32_t id = 3U; id < kSurfelMaxCount; id += 8U) {
    eligible.push_back(id);
    metaHost[kBitmapBase + (id >> 5U)] |= (1U << (id & 31U));
  }
  runPrefixPass(makeParams(kSurfelMaxCount, kSurfelMaxUpdates, 6144U, 5U << 8U));
  REQUIRE(metaHost[10] == 2048U);
  const auto itStart = std::lower_bound(eligible.begin(), eligible.end(), 15000U);
  const std::size_t startIdx = static_cast<std::size_t>(itStart - eligible.begin());
  for (std::uint32_t k = 0U; k < 2048U; ++k) {
    const std::uint32_t expectedId = eligible[(startIdx + k) % eligible.size()];
    REQUIRE(metaHost[kQueueBase + 6144U + k] == expectedId);
  }
  const std::uint32_t lastExpected = eligible[(startIdx + 2047U) % eligible.size()];
  CHECK(metaHost[13] == ((lastExpected + 1U) % kSurfelMaxCount));

  REQUIRE(gpu.waitIdle().isOk());
}

TEST_CASE("Spec 0391 B21-B26 & B32: GPU production roma_trace.slang exact BOM-DDA vs FP64 oracle & surfelStableKey parity",
          "[vulkan_backend][diffuse_gi][surfel][gpu]") {
  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis BOM-DDA B21-B26 Differential test", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

  const auto testSpv =
      readSpirvFile(std::filesystem::path(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR) / "roma_trace_test.comp.spv");
  const std::array<ComputeBindingDesc, 3> bindings{{
      {.binding = 0, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 2, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto pipe = gpu.createComputePipeline(
      {.computeShader = {testSpv.data(), testSpv.size()}, .bindings = bindings, .pushConstantSizeBytes = 16});
  REQUIRE(pipe.isOk());

  struct GpuRay {
    float origin[3];
    float tMaxLimit;
    float dir[3];
    float voxelH;
    float center[3];
    std::uint32_t mode;
    float halfExtents[3];
    std::uint32_t meta;
  };
  struct GpuOut {
    std::uint32_t status;
    float tWorld;
    std::uint32_t originOccupied;
    float shadowVis;
    std::int32_t cell[3];
    std::uint32_t pad;
  };
  static_assert(sizeof(GpuRay) == 64);
  static_assert(sizeof(GpuOut) == 32);

  auto runBatch = [&](std::uint32_t n, std::uint32_t wpc, const std::vector<std::uint32_t>& bomWords,
                      const std::vector<GpuRay>& rays) {
    auto bomBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                    .sizeBytes = std::max<std::size_t>(bomWords.size() * 4U, 4U),
                                    .memoryUsage = BufferMemoryUsage::HostVisible});
    auto rayBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                    .sizeBytes = rays.size() * sizeof(GpuRay),
                                    .memoryUsage = BufferMemoryUsage::HostVisible});
    auto outBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                    .sizeBytes = rays.size() * sizeof(GpuOut),
                                    .memoryUsage = BufferMemoryUsage::HostVisible});
    auto cmd = gpu.createCommandList();
    REQUIRE((bomBuf.isOk() && rayBuf.isOk() && outBuf.isOk() && cmd.isOk()));
    if (!bomWords.empty()) std::memcpy(bomBuf.value()->mappedData(), bomWords.data(), bomWords.size() * 4U);
    std::memcpy(rayBuf.value()->mappedData(), rays.data(), rays.size() * sizeof(GpuRay));

    RenderGraphBuilder g;
    const auto rOut = g.declareResource("trace_out");
    const auto p = g.declarePass("roma_trace_test");
    g.writes(p, rOut, ResourceState::ComputeShaderWrite);
    g.setExecute(p, [&](CommandList& c) {
      const std::array<std::uint32_t, 4> push{static_cast<std::uint32_t>(rays.size()), n, wpc, 0U};
      c.bindComputePipeline(*pipe.value());
      c.bindComputeStorageBuffer(0, *bomBuf.value());
      c.bindComputeStorageBuffer(1, *rayBuf.value());
      c.bindComputeStorageBuffer(2, *outBuf.value());
      c.pushComputeConstant(push.data(), sizeof(push));
      c.dispatch((static_cast<std::uint32_t>(rays.size()) + 63U) / 64U, 1U, 1U);
    });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0),
              .incomingState = ResourceState::Undefined,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = outBuf.value().get()}},
            *cmd.value());
    REQUIRE((gpu.submitCompute(std::move(cmd.value())).isOk() && gpu.waitIdle().isOk()));

    std::vector<GpuOut> results(rays.size());
    std::memcpy(results.data(), outBuf.value()->mappedData(), results.size() * sizeof(GpuOut));
    return results;
  };

  // Independent FP64 ray-AABB oracle (zero shared DDA code).
  struct Fp64OracleResult {
    std::uint32_t status = 0U;  // 0=Escape, 1=Hit, 2=Outside
    double tWorld = 1e30;
    std::array<int, 3> cell{0, 0, 0};
    bool originOccupied = false;
    bool grazingAmbiguous = false;
  };
  auto runFp64Oracle = [](std::uint32_t n, std::array<float, 3> centerF, std::array<float, 3> halfF,
                          const std::vector<std::array<int, 3>>& occupiedCells, std::array<float, 3> origF,
                          std::array<float, 3> dirF, float tMaxLimitF) -> Fp64OracleResult {
    Fp64OracleResult out{};
    if (n == 0U || halfF[0] <= 0.0f || halfF[1] <= 0.0f || halfF[2] <= 0.0f) {
      out.status = 2U;
      return out;
    }
    const double dLen2 = double(dirF[0]) * dirF[0] + double(dirF[1]) * dirF[1] + double(dirF[2]) * dirF[2];
    if (!std::isfinite(dLen2) || dLen2 <= 1e-24) {
      out.status = 2U;
      return out;
    }
    const double invLen = 1.0 / std::sqrt(dLen2);
    const std::array<double, 3> o{origF[0], origF[1], origF[2]};
    const std::array<double, 3> d{dirF[0] * invLen, dirF[1] * invLen, dirF[2] * invLen};
    std::array<double, 3> bMin{}, bMax{}, h{};
    double tEnter = 0.0;
    double tExit = 1e30;
    for (int a = 0; a < 3; ++a) {
      bMin[a] = double(centerF[a]) - double(halfF[a]);
      bMax[a] = double(centerF[a]) + double(halfF[a]);
      h[a] = (2.0 * double(halfF[a])) / double(n);
      if (std::abs(d[a]) <= 1e-12) {
        if (o[a] <= bMin[a] || o[a] >= bMax[a]) {
          out.status = 2U;
          return out;
        }
      } else {
        const double t0 = (bMin[a] - o[a]) / d[a];
        const double t1 = (bMax[a] - o[a]) / d[a];
        tEnter = std::max(tEnter, std::min(t0, t1));
        tExit = std::min(tExit, std::max(t0, t1));
      }
    }
    if (tExit <= tEnter) {
      out.status = 2U;
      return out;
    }
    const double tStop = std::min(tExit, double(tMaxLimitF));
    if (tStop <= tEnter) return out;

    double bestT = 1e30;
    bool found = false;
    std::array<int, 3> bestCell{0, 0, 0};
    bool bestOrigOcc = false;
    double minPositiveDtBeforeHit = 1e30;
    for (const auto& v : occupiedCells) {
      double vt0 = tEnter;
      double vt1 = tStop;
      bool miss = false;
      for (int a = 0; a < 3; ++a) {
        const double cMin = bMin[a] + double(v[a]) * h[a];
        const double cMax = cMin + h[a];
        if (std::abs(d[a]) <= 1e-12) {
          if (o[a] < cMin || o[a] >= cMax) {
            miss = true;
            break;
          }
        } else {
          const double t0 = (cMin - o[a]) / d[a];
          const double t1 = (cMax - o[a]) / d[a];
          vt0 = std::max(vt0, std::min(t0, t1));
          vt1 = std::min(vt1, std::max(t0, t1));
        }
      }
      if (miss || vt1 <= vt0) continue;
      const double dt = vt1 - vt0;
      if (dt < 5e-5 && vt0 <= bestT + 5e-5) minPositiveDtBeforeHit = std::min(minPositiveDtBeforeHit, dt);
      if (vt0 < bestT) {
        bestT = vt0;
        bestCell = v;
        found = true;
        bool strictInside = (tEnter == 0.0);
        for (int a = 0; a < 3; ++a) {
          const double cMin = bMin[a] + double(v[a]) * h[a];
          const double cMax = cMin + h[a];
          const double eps = 1.2e-7 * std::max(1.0, std::abs(o[a]));
          if (!(o[a] > cMin + eps && o[a] < cMax - eps)) strictInside = false;
        }
        bestOrigOcc = strictInside;
      }
    }
    out.grazingAmbiguous = (minPositiveDtBeforeHit < 5e-5);
    if (found) {
      out.status = 1U;
      out.tWorld = std::max(0.0, bestT);
      out.cell = bestCell;
      out.originOccupied = bestOrigOcc;
    }
    return out;
  };

  auto setBomBit = [](std::vector<std::uint32_t>& words, std::uint32_t n, std::uint32_t wpc, int x, int y, int z) {
    const std::size_t base = (std::size_t(x) + std::size_t(n) * std::size_t(y)) * std::size_t(wpc);
    words[base + (std::size_t(z) >> 5U)] |= (1U << (std::uint32_t(z) & 31U));
  };

  // Fixed counterexamples B21-B26 on 96^3 grid with bMin=(-4.8,-4.8,-4.8), h=0.1m.
  {
    constexpr std::uint32_t kN = 96U;
    constexpr std::uint32_t kWpc = 3U;
    const std::array<float, 3> center{0.0f, 0.0f, 0.0f};
    const std::array<float, 3> half{4.8f, 4.8f, 4.8f};
    std::vector<std::uint32_t> bom(kN * kN * kWpc, 0U);
    auto addCell = [&](int x, int y, int z) { setBomBit(bom, kN, kWpc, x, y, z); };
    // B21 target on dedicated row y=44 (disjoint from B24 wall at (5,48,48)): (60, 44, 48)
    addCell(60, 44, 48);
    // B22 external entry voxel: (0, 10, 10)
    addCell(0, 10, 10);
    // B23 2D/3D diagonal corner blockers adjacent to diagonal path from (20,20,20) to (25,25,25):
    addCell(21, 20, 20);
    addCell(20, 21, 20);
    addCell(20, 20, 21);
    addCell(22, 21, 21);
    addCell(21, 22, 21);
    addCell(21, 21, 22);
    // B24 wall cell at (5, 48, 48) -> face x = -4.3
    addCell(5, 48, 48);
    // B25 exact 64-step seam cell at (65, 60, 48) from (1, 60, 48)
    addCell(65, 60, 48);
    // B26 3D diagonal occluder past 1.5n (144) steps: (70, 70, 70) from (1, 1, 1) (~207 steps)
    addCell(70, 70, 70);

    auto mkRay = [&](std::array<float, 3> o, std::array<float, 3> d, std::uint32_t maxSteps, float tMax = 1e30f,
                     std::uint32_t mode = 0U, float voxH = 0.1f) {
      return GpuRay{.origin = {o[0], o[1], o[2]},
                    .tMaxLimit = tMax,
                    .dir = {d[0], d[1], d[2]},
                    .voxelH = voxH,
                    .center = {center[0], center[1], center[2]},
                    .mode = mode,
                    .halfExtents = {half[0], half[1], half[2]},
                    .meta = maxSteps};
    };

    const float invS2 = 1.0f / std::sqrt(2.0f);
    const float invS3 = 1.0f / std::sqrt(3.0f);
    std::vector<GpuRay> rays{
        // [0] B21: tiny negative dir.y = -9e-8 (old +1e20 sign bug missed/corrupted slab).
        mkRay({-4.65f, -0.35f, 0.05f}, {1.0f, -9e-8f, 0.0f}, 288U),
        // [1] B21b: strictly parallel dir=(1,0,0) outside slab y=-5.0 -> kTraceOutside.
        mkRay({-5.5f, -5.0f, 0.05f}, {1.0f, 0.0f, 0.0f}, 288U),
        // [2] B22a: external entry into (0,10,10) with tMaxLimit = tEnter + 1e-5 (10 um penetration, old +1e-4 missed).
        mkRay({-5.3f, -3.75f, -3.75f}, {1.0f, 0.0f, 0.0f}, 288U, 0.5f + 1e-5f),
        // [3] B22b: external entry into (0,10,10) stopping strictly at entry face tMaxLimit = tEnter = 0.5 -> Escape.
        mkRay({-5.3f, -3.75f, -3.75f}, {1.0f, 0.0f, 0.0f}, 288U, 0.5f),
        // [4] B23a: 2D exact diagonal corner graze from center of (20,20,20) past occupied (21,20,20) & (20,21,20).
        mkRay({-2.75f, -2.75f, -2.75f}, {invS2, invS2, 0.0f}, 16U),
        // [5] B23b: 3D exact diagonal corner graze from center of (20,20,20) past all 6 corner-adjacent blockers.
        mkRay({-2.75f, -2.75f, -2.75f}, {invS3, invS3, invS3}, 16U),
        // [6] B24a: origin on face x=-4.3 leaving occupied (5,48,48) toward empty (4,48,48) -> Escape (never hits behind).
        mkRay({-4.3f, 0.05f, 0.05f}, {-1.0f, 0.0f, 0.0f}, 64U),
        // [7] B24b: origin on face x=-4.3 entering occupied (5,48,48) -> Hit, tWorld=0, originOccupied=false.
        mkRay({-4.3f, 0.05f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U),
        // [8] B24c: 1 um inside empty cell 4 before occupied wall 5 -> Hit (5,48,48), tWorld~1e-6, originOccupied=false.
        mkRay({-4.300001f, 0.05f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U),
        // [9] B24d: 99 um inside empty cell 4 before occupied wall 5 -> Hit (5,48,48), tWorld~9.9e-5, originOccupied=false.
        mkRay({-4.300099f, 0.05f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U),
        // [10] B24e: 1 um inside occupied wall 5 -> Hit (5,48,48), tWorld=0, originOccupied=true.
        mkRay({-4.299999f, 0.05f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U),
        // [11] B24f: invalid zero direction -> kTraceOutside.
        mkRay({0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, 0.0f}, 64U),
        // [12] B25a: exact 64-step seam cell (65,60,48) hit with tMaxLimit=1e30 -> Hit (65,60,48), originOccupied=false.
        mkRay({-4.65f, 1.25f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U, 1e30f),
        // [13] B25b: exact 64-step seam cell (65,60,48) clipped by tMaxLimit=6.35 (exact entry face) -> Escape!
        mkRay({-4.65f, 1.25f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U, 6.35f),
        // [14] B26a: 3n=288 diagonal hit on (70,70,70) vs short tMaxLimit=1.0 Escape.
        mkRay({-4.65f, -4.65f, -4.65f}, {invS3, invS3, invS3}, kN * 3U, 1e30f),
        // [15] B26b: same ray with tMaxLimit=1.0 -> Escape.
        mkRay({-4.65f, -4.65f, -4.65f}, {invS3, invS3, invS3}, kN * 3U, 1.0f),
        // [16] B26c: traceAreaLightBomShadow (mode=1) occluded by (70,70,70) at 3n=288.
        mkRay({-4.65f, -4.65f, -4.65f}, {3.0f, 3.0f, 3.0f}, kN * 3U, 1e30f, 1U, 0.1f),
        // [17] B26d: traceAreaLightBomShadow (mode=1) unoccluded target in front of (70,70,70).
        mkRay({-4.65f, -4.65f, -4.65f}, {1.5f, 1.5f, 1.5f}, kN * 3U, 1e30f, 1U, 0.1f),
    };
    const auto out = runBatch(kN, kWpc, bom, rays);
    // B21
    CHECK(out[0].status == 1U);
    CHECK((out[0].cell[0] == 60 && out[0].cell[1] == 44 && out[0].cell[2] == 48));
    CHECK(out[0].originOccupied == 0U);
    CHECK(out[1].status == 2U);
    // B22
    CHECK(out[2].status == 1U);
    CHECK((out[2].cell[0] == 0 && out[2].cell[1] == 10 && out[2].cell[2] == 10));
    CHECK(std::abs(out[2].tWorld - 0.5f) < 1e-5f);
    CHECK(out[2].originOccupied == 0U);
    CHECK(out[3].status == 0U);
    // B23
    CHECK(out[4].status == 4U);  // 16 steps exhausted without false-hitting (21,20,20) or (20,21,20)
    CHECK(out[5].status == 4U);  // 16 steps exhausted without false-hitting any 3D corner blocker
    // B24
    CHECK(out[6].status == 0U);
    CHECK((out[7].status == 1U && out[7].tWorld == 0.0f && out[7].originOccupied == 0U && out[7].cell[0] == 5));
    CHECK((out[8].status == 1U && out[8].originOccupied == 0U && out[8].cell[0] == 5 && out[8].tWorld < 5e-6f));
    CHECK((out[9].status == 1U && out[9].originOccupied == 0U && out[9].cell[0] == 5 &&
           std::abs(out[9].tWorld - 9.9e-5f) < 3e-6f));
    CHECK((out[10].status == 1U && out[10].originOccupied == 1U && out[10].tWorld == 0.0f && out[10].cell[0] == 5));
    CHECK(out[11].status == 2U);
    // B25
    CHECK((out[12].status == 1U && out[12].cell[0] == 65 && out[12].cell[1] == 60 && out[12].originOccupied == 0U));
    CHECK(out[13].status == 0U);
    // B26
    CHECK((out[14].status == 1U && out[14].cell[0] == 70 && out[14].cell[1] == 70 && out[14].cell[2] == 70));
    CHECK(out[15].status == 0U);
    CHECK(out[16].shadowVis == 0.0f);
    CHECK(out[17].shadowVis == 1.0f);
  }

  // Seeded random differential sweeps across 64/96/128 (cubic + anisotropic) and all 8 octants vs FP64 oracle.
  {
    std::uint64_t rng = 0x5EED23B2001ULL;
    auto nextU32 = [&]() -> std::uint32_t {
      rng ^= rng >> 12U;
      rng ^= rng << 25U;
      rng ^= rng >> 27U;
      return static_cast<std::uint32_t>((rng * 0x2545F4914F6CDD1DULL) >> 32U);
    };
    auto nextF = [&](float lo, float hi) -> float {
      return lo + (hi - lo) * (static_cast<float>(nextU32() & 0xFFFFFFU) / 16777216.0f);
    };

    const std::array<std::pair<std::uint32_t, std::array<float, 3>>, 3> configs{{
        {64U, {3.2f, 3.2f, 3.2f}},
        {96U, {4.8f, 3.6f, 2.4f}},   // Anisotropic grid
        {128U, {6.4f, 6.4f, 6.4f}},
    }};
    std::uint32_t totalChecked = 0U;
    for (const auto& [n, half] : configs) {
      const std::uint32_t wpc = (n + 31U) / 32U;
      std::vector<std::uint32_t> bom(n * n * wpc, 0U);
      std::vector<std::array<int, 3>> occCells;
      occCells.reserve(256U);
      for (int k = 0; k < 240; ++k) {
        const int vx = static_cast<int>(nextU32() % n);
        const int vy = static_cast<int>(nextU32() % n);
        const int vz = static_cast<int>(nextU32() % n);
        const std::size_t base = (std::size_t(vx) + std::size_t(n) * std::size_t(vy)) * std::size_t(wpc);
        if (((bom[base + (std::size_t(vz) >> 5U)] >> (std::uint32_t(vz) & 31U)) & 1U) == 0U) {
          setBomBit(bom, n, wpc, vx, vy, vz);
          occCells.push_back({vx, vy, vz});
        }
      }
      constexpr std::uint32_t kRaysPerGrid = 512U;
      std::vector<GpuRay> rays;
      rays.reserve(kRaysPerGrid);
      for (std::uint32_t r = 0U; r < kRaysPerGrid; ++r) {
        const std::uint32_t oct = r & 7U;
        const bool external = ((r & 15U) < 4U);
        const float sx = (oct & 1U) ? 1.0f : -1.0f;
        const float sy = (oct & 2U) ? 1.0f : -1.0f;
        const float sz = (oct & 4U) ? 1.0f : -1.0f;
        const float scale = external ? 1.35f : 0.92f;
        std::array<float, 3> o{nextF(-half[0] * scale, half[0] * scale), nextF(-half[1] * scale, half[1] * scale),
                               nextF(-half[2] * scale, half[2] * scale)};
        std::array<float, 3> d{sx * nextF(0.05f, 1.0f), sy * nextF(0.05f, 1.0f), sz * nextF(0.05f, 1.0f)};
        const float tMaxLim = ((r % 5U) == 0U) ? nextF(0.25f, 6.0f) : 1e30f;
        rays.push_back(GpuRay{.origin = {o[0], o[1], o[2]},
                              .tMaxLimit = tMaxLim,
                              .dir = {d[0], d[1], d[2]},
                              .voxelH = 0.0f,
                              .center = {0.0f, 0.0f, 0.0f},
                              .mode = 0U,
                              .halfExtents = {half[0], half[1], half[2]},
                              .meta = n * 3U});
      }
      const auto gpuRes = runBatch(n, wpc, bom, rays);
      for (std::uint32_t r = 0U; r < kRaysPerGrid; ++r) {
        const auto& ray = rays[r];
        const auto oracle = runFp64Oracle(n, {0.0f, 0.0f, 0.0f}, half, occCells,
                                          {ray.origin[0], ray.origin[1], ray.origin[2]},
                                          {ray.dir[0], ray.dir[1], ray.dir[2]}, ray.tMaxLimit);
        if (oracle.grazingAmbiguous) continue;
        ++totalChecked;
        REQUIRE(gpuRes[r].status == oracle.status);
        if (oracle.status == 1U) {
          REQUIRE((gpuRes[r].cell[0] == oracle.cell[0] && gpuRes[r].cell[1] == oracle.cell[1] &&
                   gpuRes[r].cell[2] == oracle.cell[2]));
          REQUIRE((gpuRes[r].originOccupied != 0U) == oracle.originOccupied);
          REQUIRE(std::abs(double(gpuRes[r].tWorld) - oracle.tWorld) <= 3e-4 * std::max(1.0, oracle.tWorld));
        }
      }
    }
    REQUIRE(totalChecked >= 1450U);
  }

  // B32 GPU-vs-CPU exact parity for production surfelStableKey (mode == 2).
  {
    auto mix32 = [](std::uint32_t h, std::uint32_t v) noexcept -> std::uint32_t {
      h ^= v + 0x9E3779B9U + (h << 6U) + (h >> 2U);
      h ^= h >> 16U;
      h *= 0x7FEB352DU;
      h ^= h >> 15U;
      h *= 0x846CA68BU;
      return h ^ (h >> 16U);
    };
    auto stableKeyCpu = [&](std::array<float, 3> pos, std::uint32_t packedN) noexcept -> std::uint32_t {
      const auto qx = static_cast<std::uint32_t>(static_cast<std::int32_t>(std::lround(pos[0] * 100.0f)));
      const auto qy = static_cast<std::uint32_t>(static_cast<std::int32_t>(std::lround(pos[1] * 100.0f)));
      const auto qz = static_cast<std::uint32_t>(static_cast<std::int32_t>(std::lround(pos[2] * 100.0f)));
      std::uint32_t h = mix32(0xA511E9B3U, qx);
      h = mix32(h, qy);
      h = mix32(h, qz);
      return mix32(h, packedN);
    };
    std::vector<GpuRay> keyRays;
    const std::array<std::array<float, 3>, 8> specialPos{{
        {1.0f, 0.0f, 1.0f}, {-1.0f, 0.0f, -1.0f}, {0.01f, 0.0f, 0.01f}, {-0.01f, 0.0f, -0.01f},
        {1.23f, -4.56f, 7.89f}, {7.89f, -4.56f, 1.23f}, {0.0f, 0.0f, 0.0f}, {-12.34f, 5.67f, -8.90f},
    }};
    for (const auto& p : specialPos) {
      keyRays.push_back(GpuRay{.origin = {p[0], p[1], p[2]}, .mode = 2U, .meta = 0x80008000U});
      keyRays.push_back(GpuRay{.origin = {p[0], p[1], p[2]}, .mode = 2U, .meta = 0x12345678U});
    }
    const std::vector<std::uint32_t> dummyBom(1U, 0U);
    const auto keyOut = runBatch(1U, 1U, dummyBom, keyRays);
    for (std::size_t i = 0U; i < keyRays.size(); ++i) {
      const std::uint32_t cpuHash =
          stableKeyCpu({keyRays[i].origin[0], keyRays[i].origin[1], keyRays[i].origin[2]}, keyRays[i].meta);
      REQUIRE(keyOut[i].status == cpuHash);
    }
    CHECK(keyOut[0].status != keyOut[2].status);  // (1,0,1) vs (-1,0,-1)
    CHECK(keyOut[4].status != keyOut[6].status);  // (0.01,0,0.01) vs (-0.01,0,-0.01)
  }

  REQUIRE(gpu.waitIdle().isOk());
}

TEST_CASE("Spec 0391 B51-B52: Frozen diagnostics zero-byte GI buffer diff, Hybrid refusal, and zero-support vs valid-black",
          "[vulkan_backend][diffuse_gi][surfel][gpu]") {
  // Uninitialized ProbeWorldGiResources must refuse readOnlyDebugFreeze cleanly without mutating state.
  {
    ProbeWorldGiResources uninit{};
    CHECK_FALSE(uninit.canEnterReadOnlyDebugFreeze());
    {
      ProbeWorldGiResources::ScopedReadOnlyDebugFreeze guard(uninit);
      CHECK_FALSE(guard.active());
      CHECK_FALSE(uninit.readOnlyDebugFreeze);
    }
    CHECK_FALSE(uninit.readOnlyDebugFreeze);
  }

  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const RenderPipelineShaderSet shaders = buildShaderSet(manifestRes.value());

  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis GI Freeze & ZeroSupport B51-B52 test", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

  auto pipeRes = SceneRenderPipeline::create(gpu, shaders, false);
  REQUIRE(pipeRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  Pipeline* outPipePtr = outPipe.get();
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  const auto readbackSpv =
      readSpirvFile(std::filesystem::path(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR) / "hdr_linear_readback.comp.spv");
  const std::array<ComputeBindingDesc, 2> rbBindings{{
      {.binding = 0, .type = ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto rbPipe = gpu.createComputePipeline(
      {.computeShader = {readbackSpv.data(), readbackSpv.size()}, .bindings = rbBindings, .pushConstantSizeBytes = 8});
  REQUIRE(rbPipe.isOk());

  constexpr Extent2D kExt{96, 72};
  const double aspect = double(kExt.width) / double(kExt.height);
  const auto cfg = WorldProbeGridConfig::bistroLocal96();
  auto whiteTex = uploadSolid2d(gpu, {255, 255, 255, 255});
  auto blackTex = uploadSolid2d(gpu, {0, 0, 0, 255});
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(matSampler.isOk());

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
  Material greenMat = makeMat({0.04f, 0.90f, 0.04f});
  Mesh floorMesh = buildQuadMesh(gpu, {-3, -2, 3}, {3, -2, 3}, {3, -2, -3}, {-3, -2, -3}, {0, 1, 0}, {1, 0, 0});
  Mesh backMesh = buildQuadMesh(gpu, {-3, -2, -3}, {3, -2, -3}, {3, 2, -3}, {-3, 2, -3}, {0, 0, 1}, {1, 0, 0});
  Mesh leftMesh = buildQuadMesh(gpu, {-3, -2, 3}, {-3, -2, -3}, {-3, 2, -3}, {-3, 2, 3}, {1, 0, 0}, {0, 0, -1});
  Mesh rightMesh = buildQuadMesh(gpu, {3, -2, -3}, {3, -2, 3}, {3, 2, 3}, {3, 2, -3}, {-1, 0, 0}, {0, 0, 1});
  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> roomDraws = {
      {.mesh = &floorMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &backMesh, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &leftMesh, .material = &redMat, .objectToWorld = idMat},
      {.mesh = &rightMesh, .material = &greenMat, .objectToWorld = idMat},
  };

  const std::array<RoomBox, 5> roomSlabs{{
      {.bmin = {-3.1f, -2.15f, -3.1f}, .bmax = {3.1f, -1.95f, 3.1f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.1f, -2.0f, -3.15f}, .bmax = {3.1f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.15f, -2.0f, -3.1f}, .bmax = {-2.95f, 2.0f, 3.1f}, .normal = {1, 0, 0}, .albedo = {0.90f, 0.04f, 0.04f}},
      {.bmin = {2.95f, -2.0f, -3.1f}, .bmax = {3.15f, 2.0f, 3.1f}, .normal = {-1, 0, 0}, .albedo = {0.04f, 0.90f, 0.04f}},
      {.bmin = {-3.15f, -1.0f, -2.8f}, .bmax = {-2.90f, 1.0f, -1.2f}, .normal = {1, 0, 0},
       .albedo = {0.90f, 0.04f, 0.04f}, .emissive = {3.5f, 0.05f, 0.05f}},
  }};
  const auto emissiveUpload = buildRoomSurfaceCache(cfg, roomSlabs, 1U, 1U);
  const auto darkUpload = buildRoomSurfaceCache(cfg, std::span(roomSlabs).first(4), 1U, 2U);
  const auto emissiveUploadRev3 = buildRoomSurfaceCache(cfg, roomSlabs, 1U, 3U);
  const auto darkUploadRev4 = buildRoomSurfaceCache(cfg, std::span(roomSlabs).first(4), 1U, 4U);
  // Fully solid BOM (every voxel occupied -> ray origin buried -> zero-support on every screen probe).
  SceneSurfaceCacheUpload solidBomUpload = emissiveUpload;
  solidBomUpload.uploadRevision = 2U;
  std::fill(solidBomUpload.bomWords.begin(), solidBomUpload.bomWords.end(), 0xFFFFFFFFU);

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));
  const CornellCamera camFront{{0.0, 0.0, 3.6}, {0.0, -0.1, -2.0}, {0, 1, 0}, 1.04719755};
  const LightSetup noLights{};

  // B51 + B52a: ProbeSurfel zero-byte frozen diff + zero-support vs valid-black separation.
  {
    SceneRenderView view;
    pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);
    bool matAdded = true;
    const auto viewM = camFront.viewMatrix();
    const auto projM = camFront.projectionMatrix(aspect);
    const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, camFront.eye),
                                   {float(camFront.eye.x), float(camFront.eye.y), float(camFront.eye.z)}};
    writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), camFront, aspect, noLights);

    auto runStep = [&](const SceneSurfaceCacheUpload& up, WorldProbeDebugMode mode, bool readBack) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeSurfel;
      fx.blackSkyBackground = true;
      auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                     .extent = kExt,
                                                     .targetFormat = Format::Rgba8Unorm,
                                                     .renderPathRequest = RenderPath::Deferred,
                                                     .camera = camState,
                                                     .effects = fx,
                                                     .hasEnvironment = false,
                                                     .hasDirectionalLight = false,
                                                     .drawItems = roomDraws,
                                                     .materialsAddedThisFrame = matAdded,
                                                     .sceneGeneration = up.sceneGeneration,
                                                     .cameraIdentity = 1U,
                                                     .diffuseGiSurfaceCache = &up,
                                                 });
      matAdded = false;
      REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi));
      auto& pw = view.deferredLive.probeWorld;
      pw.staggeredStride = 1U;
      pw.multiBounceBeta = 0.0f;
      if (!pw.readOnlyDebugFreeze) {
        pw.writeParams(pw.makeSceneParams(false, 0.75f, -1.0f));
        pw.writeSurfelParams(pw.makeSurfelParams(viewM, projM, camState.worldPosition, up.sceneGeneration, -1.0f, 1.0f));
      }
      prep.probeWorldDebugMode = mode;
      {
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        REQUIRE((target.isOk() && cmd.isOk()));
        static_cast<void>(pipeline.recordLiveView(
            view, prep, *cmd.value(), *target.value(),
            LiveViewRecordBindings{
                .cameraUniformBuffer = *camBuf.value(),
                .outputTransformPipeline = *outPipePtr,
                .drawItems = roomDraws,
                .shadowCasterDrawItems = roomDraws,
                .finalColorState = ResourceState::TransferSource,
            }));
        REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      }
      pipeline.commitLiveView(view, prep, true);
      return readBack ? readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *view.deferredLive.sampler, kExt)
                      : std::vector<std::array<float, 4>>{};
    };

    for (int f = 0; f < 16; ++f) static_cast<void>(runStep(emissiveUpload, WorldProbeDebugMode::GiOnly, false));
    auto& pw = view.deferredLive.probeWorld;
    REQUIRE(pw.canEnterReadOnlyDebugFreeze());

    // B51a: Snapshot EVERY GI buffer byte-for-byte before frozen debug replays.
    const std::uint32_t frameBefore = pw.frameIndex;
    const std::uint32_t nextBefore = pw.next;
    const auto p0Before = readbackBufferBytes(gpu, *pw.probeBuffers[0]);
    const auto p1Before = readbackBufferBytes(gpu, *pw.probeBuffers[1]);
    const auto litBefore = readbackBufferBytes(gpu, *pw.surfaceLitBuffer);
    const auto romaBefore = readbackBufferBytes(gpu, *pw.romaBuffer);
    const auto bomBefore = readbackBufferBytes(gpu, *pw.bomBuffer);
    const auto metaBefore = readbackBufferBytes(gpu, *pw.surfelMetaBuffer);
    const auto poolBefore = readbackBufferBytes(gpu, *pw.surfelPoolBuffer);
    const auto idxBefore = readbackBufferBytes(gpu, *pw.surfelTileIndexBuffer);
    const auto rawBefore = readbackBufferBytes(gpu, *pw.surfelRawIrrBuffer);
    const auto scrBefore = readbackBufferBytes(gpu, *pw.surfelTileScratchBuffer);

    std::vector<std::array<float, 4>> wwA, wsA, sgA, giA;
    std::vector<std::array<float, 4>> wwB, wsB, sgB, giB;
    {
      ProbeWorldGiResources::ScopedReadOnlyDebugFreeze guard(pw);
      REQUIRE(guard.active());
      REQUIRE(pw.readOnlyDebugFreeze);
      wwA = runStep(emissiveUpload, WorldProbeDebugMode::WorldWeight, true);
      wsA = runStep(emissiveUpload, WorldProbeDebugMode::ScreenWeight, true);
      sgA = runStep(emissiveUpload, WorldProbeDebugMode::ScreenOnlyGi, true);
      giA = runStep(emissiveUpload, WorldProbeDebugMode::GiOnly, true);
      // Reordered frozen pass sequence must yield bit-for-bit identical readbacks.
      sgB = runStep(emissiveUpload, WorldProbeDebugMode::ScreenOnlyGi, true);
      wwB = runStep(emissiveUpload, WorldProbeDebugMode::WorldWeight, true);
      giB = runStep(emissiveUpload, WorldProbeDebugMode::GiOnly, true);
      wsB = runStep(emissiveUpload, WorldProbeDebugMode::ScreenWeight, true);
    }
    CHECK_FALSE(pw.readOnlyDebugFreeze);  // RAII restored cleanly
    CHECK(pw.frameIndex == frameBefore);
    CHECK(pw.next == nextBefore);
    CHECK(wwA == wwB);
    CHECK(wsA == wsB);
    CHECK(sgA == sgB);
    CHECK(giA == giB);
    CHECK(readbackBufferBytes(gpu, *pw.probeBuffers[0]) == p0Before);
    CHECK(readbackBufferBytes(gpu, *pw.probeBuffers[1]) == p1Before);
    CHECK(readbackBufferBytes(gpu, *pw.surfaceLitBuffer) == litBefore);
    CHECK(readbackBufferBytes(gpu, *pw.romaBuffer) == romaBefore);
    CHECK(readbackBufferBytes(gpu, *pw.bomBuffer) == bomBefore);
    CHECK(readbackBufferBytes(gpu, *pw.surfelMetaBuffer) == metaBefore);
    CHECK(readbackBufferBytes(gpu, *pw.surfelPoolBuffer) == poolBefore);
    CHECK(readbackBufferBytes(gpu, *pw.surfelTileIndexBuffer) == idxBefore);
    CHECK(readbackBufferBytes(gpu, *pw.surfelRawIrrBuffer) == rawBefore);
    CHECK(readbackBufferBytes(gpu, *pw.surfelTileScratchBuffer) == scrBefore);

    // B52a: Surfel zero-support/unsafeOrigin withdraws reliability to 0 while preserving raw RGB/age & recovering cleanly.
    pw.surfelFreezeSpawn = true;
    const auto basePool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
    const auto baseRaw = readbackBufferBytes(gpu, *pw.surfelRawIrrBuffer, 2048U * 8U);
    struct TrackedSf {
      std::uint32_t id;
      std::uint32_t origBentAndConf;
      std::uint32_t origAge;
      float origRawR;
    };
    std::vector<TrackedSf> tracked;
    std::vector<SurfelPatchEdit> zeroSuppEdits;
    for (std::uint32_t i = 0U; i < 2048U && tracked.size() < 16U; ++i) {
      const auto& sf = basePool[i];
      if (sf.radius <= 0.0f || (sf.state & (1U | 4U | 8U)) != (1U | 4U | 8U)) continue;
      const std::uint32_t age = (sf.state >> 8U) & 0x7FU;
      std::uint32_t preRawXY = 0U;
      std::memcpy(&preRawXY, baseRaw.data() + std::size_t{i} * 8U, 4U);
      const float preRawR = unpackHalf16Cpu(static_cast<std::uint16_t>(preRawXY & 0xFFFFU));
      const float rel = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW >> 16U));
      if (age >= 4U && preRawR > 0.05f && rel > 0.50f && ((sf.bentAndConf >> 24U) & 0xFFU) >= 230U) {
        tracked.push_back({i, sf.bentAndConf, age, preRawR});
        zeroSuppEdits.push_back({.index = i,
                                 .state = sf.state | 2U,  // kSurfelFlagDirty -> priority queue this frame
                                 .lastLitFrame = 0U,
                                 .patchBentAndConf = true,
                                 .bentAndConf = sf.bentAndConf & 0x00FFFFFFU});  // safeOriginConf = 0 -> unsafeOrigin
      }
    }
    REQUIRE(tracked.size() >= 6U);
    patchSurfelPoolMomentsAndStates(gpu, *pw.surfelPoolBuffer, 2048U, zeroSuppEdits);
    static_cast<void>(runStep(emissiveUpload, WorldProbeDebugMode::GiOnly, false));
    const auto afterZeroPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
    const auto afterZeroRaw = readbackBufferBytes(gpu, *pw.surfelRawIrrBuffer, 2048U * 8U);
    std::vector<SurfelPatchEdit> restoreEdits;
    for (const auto& t : tracked) {
      const auto& sf = afterZeroPool[t.id];
      const float relPool = unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW >> 16U));
      std::uint32_t rawXY = 0U, rawZW = 0U;
      std::memcpy(&rawXY, afterZeroRaw.data() + std::size_t{t.id} * 8U, 4U);
      std::memcpy(&rawZW, afterZeroRaw.data() + std::size_t{t.id} * 8U + 4U, 4U);
      const float rawR = unpackHalf16Cpu(static_cast<std::uint16_t>(rawXY & 0xFFFFU));
      const float relRaw = unpackHalf16Cpu(static_cast<std::uint16_t>(rawZW >> 16U));
      CHECK(relPool == 0.0f);                           // Withdrawn from DeferredResolve -> WorldProbe fallback
      CHECK(relRaw == 0.0f);                            // Withdrawn from spatial filter neighbors
      CHECK(std::abs(rawR - t.origRawR) < 1e-4f);       // Stored history RGB preserved bit-accurately for recovery
      CHECK(((sf.state >> 8U) & 0x7FU) == t.origAge);   // Valid-sample age NOT incremented
      restoreEdits.push_back({.index = t.id,
                              .state = sf.state | 2U,
                              .lastLitFrame = 0U,
                              .patchBentAndConf = true,
                              .bentAndConf = t.origBentAndConf});
    }
    patchSurfelPoolMomentsAndStates(gpu, *pw.surfelPoolBuffer, 2048U, restoreEdits);
    static_cast<void>(runStep(emissiveUpload, WorldProbeDebugMode::GiOnly, false));
    const auto recoveredPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
    int recoveredOk = 0;
    for (const auto& t : tracked) {
      const float relRec = unpackHalf16Cpu(static_cast<std::uint16_t>(recoveredPool[t.id].irrZW >> 16U));
      if (relRec > 0.50f) ++recoveredOk;
    }
    CHECK(recoveredOk >= static_cast<int>(tracked.size()) - 1);

    // Valid-black observation on ProbeSurfel: dark closed room decays irradiance while keeping reliability > 0.5.
    for (int f = 0; f < 8; ++f) static_cast<void>(runStep(darkUpload, WorldProbeDebugMode::GiOnly, false));
    const auto darkPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
    int decayedOk = 0;
    for (const auto& t : tracked) {
      const float dR = unpackHalf16Cpu(static_cast<std::uint16_t>(darkPool[t.id].irrXY & 0xFFFFU));
      const float dRel = unpackHalf16Cpu(static_cast<std::uint16_t>(darkPool[t.id].irrZW >> 16U));
      if (dR < t.origRawR * 0.50f && dRel > 0.50f) ++decayedOk;
    }
    CHECK(decayedOk >= static_cast<int>(tracked.size()) / 2);

    pw.surfelFreezeSpawn = false;
    view = {};
  }

  // B51b + B52b: ProbeHybrid explicitly refuses readOnlyDebugFreeze, and separates zero-support vs valid-black.
  {
    SceneRenderView hybridView;
    pipeline.ensureLiveAttachments(hybridView, kExt, false, RenderPath::Deferred, true);
    bool matAdded = true;
    const auto viewM = camFront.viewMatrix();
    const auto projM = camFront.projectionMatrix(aspect);
    const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, camFront.eye),
                                   {float(camFront.eye.x), float(camFront.eye.y), float(camFront.eye.z)}};
    writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), camFront, aspect, noLights);

    auto runHybridStep = [&](const SceneSurfaceCacheUpload& up) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeHybrid;
      fx.blackSkyBackground = true;
      auto prep = pipeline.prepareLiveView(hybridView, LiveViewPrepareInput{
                                                           .extent = kExt,
                                                           .targetFormat = Format::Rgba8Unorm,
                                                           .renderPathRequest = RenderPath::Deferred,
                                                           .camera = camState,
                                                           .effects = fx,
                                                           .hasEnvironment = false,
                                                           .hasDirectionalLight = false,
                                                           .drawItems = roomDraws,
                                                           .materialsAddedThisFrame = matAdded,
                                                           .sceneGeneration = up.sceneGeneration,
                                                           .cameraIdentity = 1U,
                                                           .diffuseGiSurfaceCache = &up,
                                                       });
      matAdded = false;
      REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi));
      auto& pw = hybridView.deferredLive.probeWorld;
      REQUIRE(pw.screenProbeEnabled);
      pw.staggeredStride = 1U;
      pw.multiBounceBeta = 0.0f;
      pw.writeParams(pw.makeSceneParams(false, 0.75f, -1.0f));
      pw.writeScreenParams(pw.makeScreenParams(viewM, projM, camState.worldPosition, true, 16U, 0.75f, -1.0f, 1.0f));
      prep.probeWorldDebugMode = WorldProbeDebugMode::GiOnly;
      {
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        REQUIRE((target.isOk() && cmd.isOk()));
        static_cast<void>(pipeline.recordLiveView(
            hybridView, prep, *cmd.value(), *target.value(),
            LiveViewRecordBindings{
                .cameraUniformBuffer = *camBuf.value(),
                .outputTransformPipeline = *outPipePtr,
                .drawItems = roomDraws,
                .shadowCasterDrawItems = roomDraws,
                .finalColorState = ResourceState::TransferSource,
            }));
        REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      }
      pipeline.commitLiveView(hybridView, prep, true);
    };

    for (int f = 0; f < 8; ++f) runHybridStep(emissiveUpload);
    auto& hpw = hybridView.deferredLive.probeWorld;

    // B51b: ProbeHybrid must explicitly refuse readOnlyDebugFreeze before mutating any state.
    CHECK_FALSE(hpw.canEnterReadOnlyDebugFreeze());
    {
      ProbeWorldGiResources::ScopedReadOnlyDebugFreeze hybridGuard(hpw);
      CHECK_FALSE(hybridGuard.active());
      CHECK_FALSE(hpw.readOnlyDebugFreeze);
    }

    // B52b: Read converged ScreenProbe anchors before solid-BOM zero-support frame.
    auto readAnchors = [&]() {
      const std::uint32_t lastSlot = 1U - hpw.next;
      const auto bytes = readbackBufferBytes(gpu, *hpw.screenProbeBuffers[lastSlot]);
      std::vector<ScreenProbeAnchorGpu> out(bytes.size() / sizeof(ScreenProbeAnchorGpu));
      std::memcpy(out.data(), bytes.data(), out.size() * sizeof(ScreenProbeAnchorGpu));
      return out;
    };
    const auto preAnchors = readAnchors();
    std::vector<std::size_t> validTiles;
    for (std::size_t i = 0U; i < preAnchors.size(); ++i) {
      const auto& a = preAnchors[i];
      if ((a.normalAndSurface[1] & 0x10000U) == 0U) continue;
      const float r = unpackHalf16Cpu(static_cast<std::uint16_t>(a.irradianceAndConf[0] & 0xFFFFU));
      const float conf = unpackHalf16Cpu(static_cast<std::uint16_t>(a.irradianceAndConf[1] >> 16U));
      if (a.ageAndVersion[0] >= 4U && r > 0.03f && conf >= 0.50f) validTiles.push_back(i);
    }
    REQUIRE(validTiles.size() >= 6U);

    // Zero-support frame (solid BOM buries all anchor ray origins -> coverage=0): conf drops to 0, age frozen, RGB kept.
    runHybridStep(solidBomUpload);
    const auto zeroAnchors = readAnchors();
    int zeroPreservedCnt = 0;
    for (std::size_t ti : validTiles) {
      const auto& p = preAnchors[ti];
      const auto& z = zeroAnchors[ti];
      const float rPre = unpackHalf16Cpu(static_cast<std::uint16_t>(p.irradianceAndConf[0] & 0xFFFFU));
      const float rZero = unpackHalf16Cpu(static_cast<std::uint16_t>(z.irradianceAndConf[0] & 0xFFFFU));
      const float confZero = unpackHalf16Cpu(static_cast<std::uint16_t>(z.irradianceAndConf[1] >> 16U));
      CHECK(confZero == 0.0f);
      CHECK(z.ageAndVersion[0] <= p.ageAndVersion[0]);
      if (rZero > rPre * 0.50f) ++zeroPreservedCnt;
    }
    CHECK(zeroPreservedCnt >= static_cast<int>(validTiles.size()) - 1);

    // Recovery frame (valid BOM restored): conf recovers >= 0.5 and age resumes incrementing.
    runHybridStep(emissiveUploadRev3);
    const auto recAnchors = readAnchors();
    int recOk = 0;
    for (std::size_t ti : validTiles) {
      const float confRec = unpackHalf16Cpu(static_cast<std::uint16_t>(recAnchors[ti].irradianceAndConf[1] >> 16U));
      if (confRec >= 0.50f && recAnchors[ti].ageAndVersion[0] > zeroAnchors[ti].ageAndVersion[0]) ++recOk;
    }
    CHECK(recOk >= static_cast<int>(validTiles.size()) - 1);

    // Valid-black frames (dark room, coverage > 0, currIrr == 0): irradiance decays while conf stays >= 0.5 & age grows.
    for (int f = 0; f < 6; ++f) runHybridStep(darkUploadRev4);
    const auto darkAnchors = readAnchors();
    int validBlackOk = 0;
    for (std::size_t ti : validTiles) {
      const float rRec = unpackHalf16Cpu(static_cast<std::uint16_t>(recAnchors[ti].irradianceAndConf[0] & 0xFFFFU));
      const float rDark = unpackHalf16Cpu(static_cast<std::uint16_t>(darkAnchors[ti].irradianceAndConf[0] & 0xFFFFU));
      const float confDark = unpackHalf16Cpu(static_cast<std::uint16_t>(darkAnchors[ti].irradianceAndConf[1] >> 16U));
      if (rDark < rRec * 0.65f && confDark >= 0.50f && darkAnchors[ti].ageAndVersion[0] > recAnchors[ti].ageAndVersion[0]) {
        ++validBlackOk;
      }
    }
    CHECK(validBlackOk >= static_cast<int>(validTiles.size()) / 2);

    hybridView = {};
  }

  REQUIRE(gpu.waitIdle().isOk());
}

namespace {

// Spec 0393 C23: Independent FP64 slab-clipped BOM-DDA shadow oracle matching B2 tLimit/3n semantics.
struct BomShadowOracleResult {
  bool occluded = false;
  std::uint32_t steps = 0U;
  int outcome = 2;  // 0 = Hit, 1 = Limit, 2 = ExitBox
};

BomShadowOracleResult traceAreaLightShadowCpuOracle(const SceneSurfaceCacheUpload& up,
                                                    std::array<double, 3> origin, std::array<double, 3> target,
                                                    double margin, std::uint32_t maxSteps) noexcept {
  const std::uint32_t n = up.config.romaResolution;
  const std::uint32_t wpc = up.config.wordsPerColumn();
  const auto he = up.config.effectiveHalfExtents();
  const std::array<double, 3> vMin{double(up.config.volumeCenter[0]) - double(he[0]),
                                   double(up.config.volumeCenter[1]) - double(he[1]),
                                   double(up.config.volumeCenter[2]) - double(he[2])};
  const std::array<double, 3> vMax{double(up.config.volumeCenter[0]) + double(he[0]),
                                   double(up.config.volumeCenter[1]) + double(he[1]),
                                   double(up.config.volumeCenter[2]) + double(he[2])};
  const std::array<double, 3> h{(vMax[0] - vMin[0]) / double(n), (vMax[1] - vMin[1]) / double(n),
                                (vMax[2] - vMin[2]) / double(n)};

  const std::array<double, 3> diff{target[0] - origin[0], target[1] - origin[1], target[2] - origin[2]};
  const double dist = std::sqrt(diff[0] * diff[0] + diff[1] * diff[1] + diff[2] * diff[2]);
  const double m = std::max(margin, 1e-3);
  const double tLimit = dist - 1.5 * m;
  if (!std::isfinite(dist) || dist <= 1e-4 || tLimit <= 0.25 * m) return {false, 0U, 1};

  const std::array<double, 3> dir{diff[0] / dist, diff[1] / dist, diff[2] / dist};
  double tEnter = 0.0;
  double tExit = tLimit;
  for (int a = 0; a < 3; ++a) {
    if (std::abs(dir[a]) < 1e-12) {
      if (origin[a] < vMin[a] || origin[a] > vMax[a]) return {false, 0U, 2};
    } else {
      double t0 = (vMin[a] - origin[a]) / dir[a];
      double t1 = (vMax[a] - origin[a]) / dir[a];
      if (t0 > t1) std::swap(t0, t1);
      tEnter = std::max(tEnter, t0);
      tExit = std::min(tExit, t1);
    }
  }
  if (tEnter >= tExit) return {false, 0U, 2};

  const std::array<double, 3> pStart{origin[0] + dir[0] * tEnter, origin[1] + dir[1] * tEnter,
                                     origin[2] + dir[2] * tEnter};
  std::array<int, 3> cell{};
  std::array<int, 3> step{};
  std::array<double, 3> tMax{};
  std::array<double, 3> tDelta{};
  for (int a = 0; a < 3; ++a) {
    const double u = (pStart[a] - vMin[a]) / h[a];
    int c = static_cast<int>(std::floor(u));
    if (dir[a] < 0.0 && std::abs(u - std::round(u)) < 1e-9 && static_cast<int>(std::round(u)) == c) --c;
    cell[a] = std::clamp(c, 0, static_cast<int>(n) - 1);
    step[a] = dir[a] > 0.0 ? 1 : (dir[a] < 0.0 ? -1 : 0);
    if (step[a] == 0) {
      tMax[a] = 1e30;
      tDelta[a] = 1e30;
    } else {
      const double nextBoundary = vMin[a] + double(cell[a] + (step[a] > 0 ? 1 : 0)) * h[a];
      tMax[a] = (nextBoundary - origin[a]) / dir[a];
      tDelta[a] = h[a] / std::abs(dir[a]);
    }
  }

  auto isOccupied = [&](int cx, int cy, int cz) noexcept -> bool {
    if (cx < 0 || cy < 0 || cz < 0 || cx >= int(n) || cy >= int(n) || cz >= int(n)) return false;
    const std::size_t col = std::size_t(cy) * n + std::size_t(cx);
    return ((up.bomWords[col * wpc + std::size_t(cz >> 5)] >> (cz & 31)) & 1U) != 0U;
  };

  double tCurr = tEnter;
  for (std::uint32_t s = 0U; s <= maxSteps; ++s) {
    const double tNext = std::min({tMax[0], tMax[1], tMax[2]});
    if (std::max(tCurr, tEnter) < std::min({tNext, tExit, tLimit}) && isOccupied(cell[0], cell[1], cell[2])) {
      return {true, s + 1U, 0};
    }
    if (tNext >= tLimit) return {false, s + 1U, 1};
    if (tNext >= tExit) return {false, s + 1U, 2};
    const double tieEps = 1e-10 * std::max(1.0, tNext);
    for (int a = 0; a < 3; ++a) {
      if (tMax[a] <= tNext + tieEps) {
        cell[a] += step[a];
        tMax[a] += tDelta[a];
      }
    }
    tCurr = tNext;
    if (cell[0] < 0 || cell[1] < 0 || cell[2] < 0 || cell[0] >= int(n) || cell[1] >= int(n) || cell[2] >= int(n)) {
      return {false, s + 1U, 2};
    }
  }
  return {false, maxSteps, 1};
}

WorldProbeGridConfig makeC23GridConfig(std::uint32_t n, std::array<float, 3> halfExtents) noexcept {
  WorldProbeGridConfig c = WorldProbeGridConfig::bistroLocal96();
  c.romaResolution = n;
  c.volumeCenter = {0.0f, 0.0f, 0.0f};
  c.volumeHalfExtent = std::max({halfExtents[0], halfExtents[1], halfExtents[2]});
  c.volumeHalfExtents = halfExtents;
  c.useSurfaceCache = true;
  c.maxSurfaceRecords = 131072U;
  if (halfExtents[0] > 4.0f) {
    c.gridDims = {16U, 8U, 16U};
    c.spacing = 1.0f;
    c.gridOrigin = {-7.5f, -3.5f, -7.5f};
  } else {
    c.gridDims = {12U, 8U, 12U};
    c.spacing = 0.56f;
    c.gridOrigin = {-3.08f, -1.96f, -3.08f};
  }
  return c;
}

// Build L active rectangular area lights (0/1/4/8/16) in the right half of the cubic room (x > 0.6), facing back wall.
std::vector<AreaLightGpu> makeC23CubicAreaLights(std::uint32_t count, std::uint32_t flags) {
  std::vector<AreaLightGpu> out;
  out.reserve(count);
  for (std::uint32_t i = 0U; i < count; ++i) {
    const std::uint32_t col = i % 4U;
    const std::uint32_t row = i / 4U;
    const float x = 0.90f + float(col) * 0.55f;
    const float y = -0.80f + float(row) * 0.55f;
    const float z = -0.25f + float((i & 1U) ? 1 : -1) * 0.45f;
    out.push_back(AreaLightGpu{
        .centerAndHalfW = {x, y, z, 0.20f},
        .rightAndHalfH = {1.0f, 0.0f, 0.0f, 0.20f},
        .upAndRange = {0.0f, 1.0f, 0.0f, 12.0f},
        .colorAndFlags = {2.2f, 2.0f, 2.6f, std::bit_cast<float>(flags)},
    });
  }
  return out;
}

// Build L active rectangular area lights near (+6.6, +2.4, +6.6) in the 16x8x16 m volume for 3n long-diagonal reach.
std::vector<AreaLightGpu> makeC23DiagonalAreaLights(std::uint32_t count, std::uint32_t flags) {
  std::vector<AreaLightGpu> out;
  out.reserve(count);
  for (std::uint32_t i = 0U; i < count; ++i) {
    const float dx = float(i % 4U) * 0.45f;
    const float dy = float((i / 4U) % 2U) * 0.45f;
    const float dz = float(i / 8U) * 0.45f;
    out.push_back(AreaLightGpu{
        .centerAndHalfW = {6.8f - dx, 2.8f - dy, 6.8f - dz, 0.45f},
        .rightAndHalfH = {1.0f, 0.0f, 0.0f, 0.45f},
        .upAndRange = {0.0f, 1.0f, 0.0f, 36.0f},
        .colorAndFlags = {18.0f, 20.0f, 26.0f, std::bit_cast<float>(flags)},
    });
  }
  return out;
}

// Mean unpacked RGB9E5 luminance across surface-cache records inside an axis-aligned world box.
double meanSurfaceLitInBox(const SceneSurfaceCacheUpload& up, std::span<const std::uint8_t> litBytes,
                           std::array<float, 3> bmin, std::array<float, 3> bmax, std::size_t* outCount = nullptr) {
  const std::uint32_t n = up.config.romaResolution;
  const auto he = up.config.effectiveHalfExtents();
  double sum = 0.0;
  std::size_t cnt = 0U;
  for (std::size_t i = 0U; i < up.surfaceStatic.size(); ++i) {
    const std::uint32_t p = up.surfaceStatic[i].packedVoxelCoord;
    const float vx = float(p & 0xFFU);
    const float vy = float((p >> 8U) & 0xFFU);
    const float vz = float((p >> 16U) & 0xFFU);
    const float wx = up.config.volumeCenter[0] - he[0] + ((vx + 0.5f) / float(n)) * (2.0f * he[0]);
    const float wy = up.config.volumeCenter[1] - he[1] + ((vy + 0.5f) / float(n)) * (2.0f * he[1]);
    const float wz = up.config.volumeCenter[2] - he[2] + ((vz + 0.5f) / float(n)) * (2.0f * he[2]);
    if (wx < bmin[0] || wx > bmax[0] || wy < bmin[1] || wy > bmax[1] || wz < bmin[2] || wz > bmax[2]) continue;
    std::uint32_t packed = 0U;
    std::memcpy(&packed, litBytes.data() + i * 4U, 4U);
    const auto rgb = unpackRgb9e5Cpu(packed);
    REQUIRE((std::isfinite(rgb[0]) && std::isfinite(rgb[1]) && std::isfinite(rgb[2])));
    sum += 0.2126 * rgb[0] + 0.7152 * rgb[1] + 0.0722 * rgb[2];
    ++cnt;
  }
  if (outCount != nullptr) *outCount = cnt;
  return cnt > 0U ? (sum / double(cnt)) : 0.0;
}

}  // namespace

TEST_CASE("Spec 0393 C23: Multi-area-light GPU scaling and BOM-DDA shadow stress",
          "[vulkan_backend][diffuse_gi][surfel][gpu]") {
  const auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const RenderPipelineShaderSet shaders = buildShaderSet(manifestRes.value());

  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis C23 Multi-Area-Light Stress", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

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

  constexpr Extent2D kExt{64, 48};
  const double aspect = double(kExt.width) / double(kExt.height);
  auto whiteTex = uploadSolid2d(gpu, {255, 255, 255, 255});
  auto blackTex = uploadSolid2d(gpu, {0, 0, 0, 255});
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(matSampler.isOk());
  auto pMat = gpu.createPipeline({
      .vertexShader = {shaders.pbrDirectLit.vertexSpirv.data(), shaders.pbrDirectLit.vertexSpirv.size()},
      .fragmentShader = {shaders.pbrDirectLit.fragmentSpirv.data(), shaders.pbrDirectLit.fragmentSpirv.size()},
      .vertexInputLayout = pbrLayout60(),
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 128,
      .sampledTextureBindingCount = 3,
  });
  REQUIRE(pMat.isOk());
  Material neutralMat(std::move(pMat.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                      matSampler.value().get(), {0.75f, 0.75f, 0.75f, 1.0f}, 0.0f, 1.0f,
                      MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
                      {0.0f, 0.0f, 0.0f}, MaterialAlphaMode::Opaque, 0.0f, blackTex.get());

  Mesh floorMesh = buildQuadMesh(gpu, {-3, -2, 3}, {3, -2, 3}, {3, -2, -3}, {-3, -2, -3}, {0, 1, 0}, {1, 0, 0});
  Mesh backMesh = buildQuadMesh(gpu, {-3, -2, -3}, {3, -2, -3}, {3, 2, -3}, {-3, 2, -3}, {0, 0, 1}, {1, 0, 0});
  Mesh leftMesh = buildQuadMesh(gpu, {-3, -2, 3}, {-3, -2, -3}, {-3, 2, -3}, {-3, 2, 3}, {1, 0, 0}, {0, 0, -1});
  Mesh rightMesh = buildQuadMesh(gpu, {3, -2, -3}, {3, -2, 3}, {3, 2, 3}, {3, 2, -3}, {-1, 0, 0}, {0, 0, 1});
  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> roomDraws = {
      {.mesh = &floorMesh, .material = &neutralMat, .objectToWorld = idMat},
      {.mesh = &backMesh, .material = &neutralMat, .objectToWorld = idMat},
      {.mesh = &leftMesh, .material = &neutralMat, .objectToWorld = idMat},
      {.mesh = &rightMesh, .material = &neutralMat, .objectToWorld = idMat},
  };

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));
  const CornellCamera camFront{{0.0, 0.0, 3.6}, {0.0, -0.1, -2.0}, {0, 1, 0}, 1.04719755};
  const LightSetup noLights{};
  writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), camFront, aspect, noLights);
  const auto viewM = camFront.viewMatrix();
  const auto projM = camFront.projectionMatrix(aspect);
  const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, camFront.eye),
                                 {float(camFront.eye.x), float(camFront.eye.y), float(camFront.eye.z)}};

  // 1-voxel-thick room + center axial occluder (x=0) + secondary interleaved baffle (x=-1.45) to keep lavapipe fast.
  const std::array<RoomBox, 6> cubicSlabs{{
      {.bmin = {-3.0f, -2.0f, -3.0f}, .bmax = {3.0f, -2.0f, 3.0f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.0f, -2.0f, -3.0f}, .bmax = {3.0f, 2.0f, -3.0f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.0f, -2.0f, -3.0f}, .bmax = {-3.0f, 2.0f, 3.0f}, .normal = {1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {3.0f, -2.0f, -3.0f}, .bmax = {3.0f, 2.0f, 3.0f}, .normal = {-1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {0.0f, -2.0f, -2.95f}, .bmax = {0.0f, 2.0f, 1.8f}, .normal = {1, 0, 0}, .albedo = {0.20f, 0.20f, 0.20f}, .flags = 1U},
      {.bmin = {-1.45f, -2.0f, -2.95f}, .bmax = {-1.45f, 2.0f, 1.4f}, .normal = {1, 0, 0}, .albedo = {0.20f, 0.20f, 0.20f}, .flags = 1U},
  }};

  constexpr std::array<std::uint32_t, 5> kLightCounts{0U, 1U, 4U, 8U, 16U};
  constexpr std::uint32_t kDirectGiFlags = kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi | kAreaLightFlagTwoSided;
  constexpr std::uint32_t kPureGiFlags = kAreaLightFlagAffectGi | kAreaLightFlagTwoSided;

  auto runConfig = [&](SceneRenderView& view, const SceneSurfaceCacheUpload& up, std::span<const AreaLightGpu> lights,
                       int frames, bool& matAdded, std::vector<std::uint8_t>* outLitBytes) {
    std::vector<std::array<float, 4>> hdr;
    for (int f = 0; f < frames; ++f) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeSurfel;
      fx.blackSkyBackground = true;
      auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                     .extent = kExt,
                                                     .targetFormat = Format::Rgba8Unorm,
                                                     .renderPathRequest = RenderPath::Deferred,
                                                     .camera = camState,
                                                     .effects = fx,
                                                     .hasEnvironment = false,
                                                     .hasDirectionalLight = false,
                                                     .drawItems = roomDraws,
                                                     .materialsAddedThisFrame = matAdded,
                                                     .sceneGeneration = up.sceneGeneration,
                                                     .cameraIdentity = 1U,
                                                     .diffuseGiSurfaceCache = &up,
                                                     .diffuseGiLightingChange = (f == 0) ? DiffuseGiLightingChange::Step
                                                                                         : DiffuseGiLightingChange::None,
                                                     .diffuseGiAreaLights = lights,
                                                 });
      matAdded = false;
      REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi));
      auto& pw = view.deferredLive.probeWorld;
      pw.staggeredStride = 1U;
      pw.multiBounceBeta = 0.0f;
      pw.writeParams(pw.makeSceneParams(false, 0.75f, -1.0f));
      pw.writeSurfelParams(pw.makeSurfelParams(viewM, projM, camState.worldPosition, up.sceneGeneration, -1.0f, 1.0f));
      prep.probeWorldDebugMode = WorldProbeDebugMode::GiOnly;
      {
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        REQUIRE((target.isOk() && cmd.isOk()));
        static_cast<void>(pipeline.recordLiveView(
            view, prep, *cmd.value(), *target.value(),
            LiveViewRecordBindings{
                .cameraUniformBuffer = *camBuf.value(),
                .outputTransformPipeline = *outPipePtr,
                .drawItems = roomDraws,
                .shadowCasterDrawItems = roomDraws,
                .finalColorState = ResourceState::TransferSource,
            }));
        REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      }
      pipeline.commitLiveView(view, prep, true);
      if (f + 1 == frames) {
        CHECK(pw.activeAreaLightCount == lights.size());
        CHECK(pw.config.romaResolution == up.config.romaResolution);
        CHECK(pw.surfaceRecordCount == up.surfaceStatic.size());
        const auto meta = readbackBufferBytes(gpu, *pw.surfelMetaBuffer, 64U);
        std::uint32_t tileOverflow = 0U;
        std::memcpy(&tileOverflow, meta.data() + 12U * 4U, 4U);
        CHECK(tileOverflow == 0U);
        if (outLitBytes != nullptr) {
          *outLitBytes = readbackBufferBytes(gpu, *pw.surfaceLitBuffer, up.surfaceStatic.size() * 4U);
        }
        hdr = readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *view.deferredLive.sampler, kExt);
      }
    }
    for (const auto& px : hdr) {
      REQUIRE((std::isfinite(px[0]) && std::isfinite(px[1]) && std::isfinite(px[2])));
    }
    return hdr;
  };

  // Part 1: 64^3, 96^3, 128^3 cubic grids with 0/1/4/8/16 AffectDirect|AffectGi lights + axial/interleaved occluders.
  std::uint64_t genCounter = 100U;
  for (const std::uint32_t n : {64U, 96U, 128U}) {
    const auto cfg = makeC23GridConfig(n, {3.2f, 3.2f, 3.2f});
    const auto up = buildRoomSurfaceCache(cfg, cubicSlabs, ++genCounter, 1U);
    SceneRenderView view;
    pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);
    bool matAdded = true;

    double prevLitRight = -1.0;
    double prevGiRight = -1.0;
    for (const std::uint32_t lCount : kLightCounts) {
      const auto lights = makeC23CubicAreaLights(lCount, kDirectGiFlags);
      std::vector<std::uint8_t> litBytes;
      const auto gi = runConfig(view, up, lights, (lCount == 0U) ? 2 : 4, matAdded, &litBytes);

      std::size_t rightCnt = 0U, leftCnt = 0U;
      const double litRight = meanSurfaceLitInBox(up, litBytes, {0.8f, -1.2f, -3.15f}, {2.6f, 1.2f, -2.85f}, &rightCnt);
      const double litLeft = meanSurfaceLitInBox(up, litBytes, {-2.6f, -1.2f, -3.15f}, {-1.8f, 1.2f, -2.85f}, &leftCnt);
      REQUIRE((rightCnt > 0U && leftCnt > 0U));
      const auto giRight = regionMean(gi, kExt, 40, 16, 54, 32);
      const auto giLeft = regionMean(gi, kExt, 10, 16, 22, 32);
      const double giRightY = 0.2126 * giRight[0] + 0.7152 * giRight[1] + 0.0722 * giRight[2];
      const double giLeftY = 0.2126 * giLeft[0] + 0.7152 * giLeft[1] + 0.0722 * giLeft[2];

      INFO("C23 cubic n=" << n << " lights=" << lCount << " litRight=" << litRight << " litLeft=" << litLeft
                          << " giRightY=" << giRightY << " giLeftY=" << giLeftY);
      if (lCount == 0U) {
        CHECK(litRight == 0.0);
        CHECK(giRightY < 1e-4);
      } else {
        CHECK(litRight > prevLitRight * 1.05);
        CHECK(giRightY > prevGiRight * 1.05);
        // Axial + interleaved baffles block all right-half area lights from reaching the far-left back wall.
        CHECK(litLeft < litRight * 0.05);
        CHECK(giLeftY < giRightY * 0.35);
        // Verify CPU B2 BOM-DDA shadow oracle agrees on representative right (unoccluded) and left (occluded) points.
        const double maxCellH = 6.4 / double(n);
        const auto& l0 = lights[0];
        const std::array<double, 3> lPos{l0.centerAndHalfW[0], l0.centerAndHalfW[1], l0.centerAndHalfW[2]};
        const auto occRight = traceAreaLightShadowCpuOracle(up, {1.7, 0.0, -2.85}, lPos, maxCellH, n * 3U);
        const auto occLeft = traceAreaLightShadowCpuOracle(up, {-2.2, 0.0, -2.85}, lPos, maxCellH, n * 3U);
        CHECK_FALSE(occRight.occluded);
        CHECK(occLeft.occluded);
      }
      prevLitRight = litRight;
      prevGiRight = giRightY;
    }
    view = {};
  }

  // Part 2: 128^3 non-cubic 16x8x16 m open long-diagonal (3n shadow cap) + mid-diagonal occluder verification.
  {
    const auto cfg = makeC23GridConfig(128U, {8.0f, 4.0f, 8.0f});
    // Receiver corner patch at (-7.4..-6.2, -3.5..-2.3, -7.4) facing +Z + small floor strip under camera.
    const std::array<RoomBox, 3> openDiagSlabs{{
        {.bmin = {-7.5f, -3.6f, -7.5f}, .bmax = {-5.8f, -2.0f, -7.5f}, .normal = {0, 0, 1}, .albedo = {0.85f, 0.85f, 0.85f}},
        {.bmin = {-7.5f, -3.6f, -7.5f}, .bmax = {-5.8f, -3.6f, -5.8f}, .normal = {0, 1, 0}, .albedo = {0.85f, 0.85f, 0.85f}},
        {.bmin = {-2.0f, -2.0f, -2.0f}, .bmax = {2.0f, -2.0f, 2.0f}, .normal = {0, 1, 0}, .albedo = {0.50f, 0.50f, 0.50f}},
    }};
    const std::array<RoomBox, 4> occDiagSlabs{{
        openDiagSlabs[0],
        openDiagSlabs[1],
        openDiagSlabs[2],
        {.bmin = {-1.2f, -1.2f, -1.2f}, .bmax = {1.2f, 1.2f, 1.2f}, .normal = {0, 0, -1}, .albedo = {0.20f, 0.20f, 0.20f}, .flags = 1U},
    }};
    const auto openUp = buildRoomSurfaceCache(cfg, openDiagSlabs, ++genCounter, 1U);
    const auto occUp = buildRoomSurfaceCache(cfg, occDiagSlabs, ++genCounter, 1U);

    SceneRenderView view;
    pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);
    bool matAdded = true;
    double prevDiagLit = -1.0;
    double openDiag16Lit = 0.0;
    for (const std::uint32_t lCount : kLightCounts) {
      const auto lights = makeC23DiagonalAreaLights(lCount, kDirectGiFlags);
      std::vector<std::uint8_t> litBytes;
      static_cast<void>(runConfig(view, openUp, lights, 2, matAdded, &litBytes));
      CHECK(view.deferredLive.probeWorld.config.effectiveHalfExtents() == std::array<float, 3>{8.0f, 4.0f, 8.0f});
      std::size_t cnt = 0U;
      const double diagLit = meanSurfaceLitInBox(openUp, litBytes, {-7.6f, -3.7f, -7.6f}, {-5.7f, -1.9f, -7.35f}, &cnt);
      REQUIRE(cnt > 0U);
      INFO("C23 16x8x16 non-cubic 128^3 open diagonal lights=" << lCount << " diagLit=" << diagLit);
      if (lCount == 0U) {
        CHECK(diagLit == 0.0);
      } else {
        CHECK(diagLit > prevDiagLit * 1.05);
      }
      prevDiagLit = diagLit;
      if (lCount == 16U) openDiag16Lit = diagLit;
    }

    // Mid-diagonal occluder at ~10.3 m (~165 DDA cells along the 20.6 m ray) must shadow far corner under 3n=384 cap.
    const auto lights16 = makeC23DiagonalAreaLights(16U, kDirectGiFlags);
    std::vector<std::uint8_t> occLitBytes;
    static_cast<void>(runConfig(view, occUp, lights16, 2, matAdded, &occLitBytes));
    std::size_t occCnt = 0U;
    const double occDiag16Lit = meanSurfaceLitInBox(occUp, occLitBytes, {-7.6f, -3.7f, -7.6f}, {-5.7f, -1.9f, -7.35f}, &occCnt);
    REQUIRE(occCnt > 0U);
    const auto oracleOpen = traceAreaLightShadowCpuOracle(openUp, {-6.7, -2.8, -7.35}, {6.8, 2.8, 6.8}, 0.125, 384U);
    const auto oracleOcc = traceAreaLightShadowCpuOracle(occUp, {-6.7, -2.8, -7.35}, {6.8, 2.8, 6.8}, 0.125, 384U);
    INFO("C23 16x8x16 diagonal 3n check: open16=" << openDiag16Lit << " occ16=" << occDiag16Lit
         << " oracleOpen(occ=" << oracleOpen.occluded << ",steps=" << oracleOpen.steps
         << ") oracleOcc(occ=" << oracleOcc.occluded << ",steps=" << oracleOcc.steps << ")");
    CHECK_FALSE(oracleOpen.occluded);
    CHECK(oracleOpen.steps > 220U);  // Exceeds old 1.5n=192 cap, proving 3n=384 long-diagonal traversal.
    CHECK(oracleOcc.occluded);
    CHECK(oracleOcc.steps > 110U);   // Past 64-step near window.
    CHECK(occDiag16Lit < openDiag16Lit * 0.08);
    view = {};
  }

  // Part 3: Surfel NEE pure GI card scaling (0/1/4/8/16 cards across all 3 batching tiers: 16/8/4 rays/card).
  {
    const auto cfg = makeC23GridConfig(96U, {3.2f, 3.2f, 3.2f});
    const auto up = buildRoomSurfaceCache(cfg, cubicSlabs, ++genCounter, 1U);
    SceneRenderView view;
    pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);
    bool matAdded = true;
    double prevNeeGi = -1.0;
    for (const std::uint32_t lCount : kLightCounts) {
      const auto cards = makeC23CubicAreaLights(lCount, kPureGiFlags);
      const auto gi = runConfig(view, up, cards, (lCount == 0U) ? 2 : 6, matAdded, nullptr);
      const auto giRight = regionMean(gi, kExt, 40, 16, 54, 32);
      const auto giLeft = regionMean(gi, kExt, 10, 16, 22, 32);
      const double rightY = 0.2126 * giRight[0] + 0.7152 * giRight[1] + 0.0722 * giRight[2];
      const double leftY = 0.2126 * giLeft[0] + 0.7152 * giLeft[1] + 0.0722 * giLeft[2];
      INFO("C23 Surfel NEE 96^3 cards=" << lCount << " rightY=" << rightY << " leftY=" << leftY);
      if (lCount == 0U) {
        CHECK(rightY < 1e-4);
      } else {
        CHECK(rightY > prevNeeGi * 1.05);
        CHECK(leftY < rightY * 0.45);
      }
      prevNeeGi = rightY;
    }
    view = {};
  }

  REQUIRE(gpu.waitIdle().isOk());
}

TEST_CASE("Spec 0393 C23: Multi-area-light hardware GPU timing sweep", "[.c23_timing]") {
  const auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const RenderPipelineShaderSet shaders = buildShaderSet(manifestRes.value());

  // Clean uninstrumented hardware timing device (validation layers disabled; never runs in CI/default suites).
  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis C23 Hardware Timing", .enableValidationLayers = false});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();
  const auto devInfo = gpu.deviceInfo();
  REQUIRE(gpu.supportsFrameGpuTiming());
  gpu.setFrameGpuTimingEnabled(true);

  auto pipeRes = SceneRenderPipeline::create(gpu, shaders, false);
  REQUIRE(pipeRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  Pipeline* outPipePtr = outPipe.get();
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  constexpr Extent2D kExt{1920, 1080};
  const double aspect = double(kExt.width) / double(kExt.height);
  auto whiteTex = uploadSolid2d(gpu, {255, 255, 255, 255});
  auto blackTex = uploadSolid2d(gpu, {0, 0, 0, 255});
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(matSampler.isOk());
  auto pMat = gpu.createPipeline({
      .vertexShader = {shaders.pbrDirectLit.vertexSpirv.data(), shaders.pbrDirectLit.vertexSpirv.size()},
      .fragmentShader = {shaders.pbrDirectLit.fragmentSpirv.data(), shaders.pbrDirectLit.fragmentSpirv.size()},
      .vertexInputLayout = pbrLayout60(),
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 128,
      .sampledTextureBindingCount = 3,
  });
  REQUIRE(pMat.isOk());
  Material neutralMat(std::move(pMat.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                      matSampler.value().get(), {0.75f, 0.75f, 0.75f, 1.0f}, 0.0f, 1.0f,
                      MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
                      {0.0f, 0.0f, 0.0f}, MaterialAlphaMode::Opaque, 0.0f, blackTex.get());
  Mesh floorMesh = buildQuadMesh(gpu, {-3, -2, 3}, {3, -2, 3}, {3, -2, -3}, {-3, -2, -3}, {0, 1, 0}, {1, 0, 0});
  Mesh backMesh = buildQuadMesh(gpu, {-3, -2, -3}, {3, -2, -3}, {3, 2, -3}, {-3, 2, -3}, {0, 0, 1}, {1, 0, 0});
  Mesh leftMesh = buildQuadMesh(gpu, {-3, -2, 3}, {-3, -2, -3}, {-3, 2, -3}, {-3, 2, 3}, {1, 0, 0}, {0, 0, -1});
  Mesh rightMesh = buildQuadMesh(gpu, {3, -2, -3}, {3, -2, 3}, {3, 2, 3}, {3, 2, -3}, {-1, 0, 0}, {0, 0, 1});
  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> roomDraws = {
      {.mesh = &floorMesh, .material = &neutralMat, .objectToWorld = idMat},
      {.mesh = &backMesh, .material = &neutralMat, .objectToWorld = idMat},
      {.mesh = &leftMesh, .material = &neutralMat, .objectToWorld = idMat},
      {.mesh = &rightMesh, .material = &neutralMat, .objectToWorld = idMat},
  };
  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));
  const CornellCamera camFront{{0.0, 0.0, 3.6}, {0.0, -0.1, -2.0}, {0, 1, 0}, 1.04719755};
  writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), camFront, aspect, LightSetup{});
  const auto viewM = camFront.viewMatrix();
  const auto projM = camFront.projectionMatrix(aspect);
  const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, camFront.eye),
                                 {float(camFront.eye.x), float(camFront.eye.y), float(camFront.eye.z)}};

  const std::array<RoomBox, 6> cubicSlabs{{
      {.bmin = {-3.0f, -2.0f, -3.0f}, .bmax = {3.0f, -2.0f, 3.0f}, .normal = {0, 1, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.0f, -2.0f, -3.0f}, .bmax = {3.0f, 2.0f, -3.0f}, .normal = {0, 0, 1}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {-3.0f, -2.0f, -3.0f}, .bmax = {-3.0f, 2.0f, 3.0f}, .normal = {1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {3.0f, -2.0f, -3.0f}, .bmax = {3.0f, 2.0f, 3.0f}, .normal = {-1, 0, 0}, .albedo = {0.75f, 0.75f, 0.75f}},
      {.bmin = {0.0f, -2.0f, -2.95f}, .bmax = {0.0f, 2.0f, 1.8f}, .normal = {1, 0, 0}, .albedo = {0.20f, 0.20f, 0.20f}, .flags = 1U},
      {.bmin = {-1.45f, -2.0f, -2.95f}, .bmax = {-1.45f, 2.0f, 1.4f}, .normal = {1, 0, 0}, .albedo = {0.20f, 0.20f, 0.20f}, .flags = 1U},
  }};
  const std::array<RoomBox, 3> diagSlabs{{
      {.bmin = {-7.5f, -3.6f, -7.5f}, .bmax = {-5.8f, -2.0f, -7.5f}, .normal = {0, 0, 1}, .albedo = {0.85f, 0.85f, 0.85f}},
      {.bmin = {-7.5f, -3.6f, -7.5f}, .bmax = {-5.8f, -3.6f, -5.8f}, .normal = {0, 1, 0}, .albedo = {0.85f, 0.85f, 0.85f}},
      {.bmin = {-2.0f, -2.0f, -2.0f}, .bmax = {2.0f, -2.0f, 2.0f}, .normal = {0, 1, 0}, .albedo = {0.50f, 0.50f, 0.50f}},
  }};

  std::printf("C23_TIMING_HEADER gpu=\"%s\" driver=\"%s\" api=\"%s\" res=1920x1080\n", devInfo.gpuName.c_str(),
              devInfo.driverInfo.c_str(), devInfo.apiVersion.c_str());

  struct SweepCase {
    const char* label;
    std::uint32_t n;
    std::array<float, 3> he;
    bool diagonal;
    std::uint32_t flags;
    Extent2D ext;
  };
  constexpr std::uint32_t kDirectGiFlags = kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi | kAreaLightFlagTwoSided;
  constexpr std::uint32_t kPureGiFlags = kAreaLightFlagAffectGi | kAreaLightFlagTwoSided;
  const std::array<SweepCase, 7> cases{{
      {"cubic64_light_surfaces_64x48", 64U, {3.2f, 3.2f, 3.2f}, false, kDirectGiFlags, {64, 48}},
      {"cubic96_light_surfaces_64x48", 96U, {3.2f, 3.2f, 3.2f}, false, kDirectGiFlags, {64, 48}},
      {"cubic128_light_surfaces_64x48", 128U, {3.2f, 3.2f, 3.2f}, false, kDirectGiFlags, {64, 48}},
      {"noncubic128_16x8x16_diag_64x48", 128U, {8.0f, 4.0f, 8.0f}, true, kDirectGiFlags, {64, 48}},
      {"cubic128_full_1080p", 128U, {3.2f, 3.2f, 3.2f}, false, kDirectGiFlags, {1920, 1080}},
      {"cubic96_surfel_nee_1080p", 96U, {3.2f, 3.2f, 3.2f}, false, kPureGiFlags, {1920, 1080}},
      {"noncubic128_surfel_nee_1080p", 128U, {8.0f, 4.0f, 8.0f}, true, kPureGiFlags, {1920, 1080}},
  }};

  std::uint64_t gen = 500U;
  for (const auto& sc : cases) {
    const double scAspect = double(sc.ext.width) / double(sc.ext.height);
    writeCameraAndLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), camFront, scAspect, LightSetup{});
    const auto scProjM = camFront.projectionMatrix(scAspect);
    const ViewCameraState scCamState{viewM, scProjM, cameraWorldFromView(viewM, camFront.eye),
                                     {float(camFront.eye.x), float(camFront.eye.y), float(camFront.eye.z)}};
    auto scOffscreen = gpu.createOffscreenTarget({.extent = sc.ext, .format = Format::Rgba8Unorm});
    REQUIRE(scOffscreen.isOk());
    const auto cfg = makeC23GridConfig(sc.n, sc.he);
    const auto up = sc.diagonal ? buildRoomSurfaceCache(cfg, diagSlabs, ++gen, 1U)
                                : buildRoomSurfaceCache(cfg, cubicSlabs, ++gen, 1U);
    SceneRenderView view;
    pipeline.ensureLiveAttachments(view, sc.ext, false, RenderPath::Deferred, true);
    bool matAdded = true;
    double baseP50 = 0.0;

    for (const std::uint32_t lCount : {0U, 1U, 4U, 8U, 16U}) {
      const auto lights = sc.diagonal ? makeC23DiagonalAreaLights(lCount, sc.flags)
                                      : makeC23CubicAreaLights(lCount, sc.flags);
      std::vector<double> samples;
      samples.reserve(48U);
      for (int f = 0; f < 64; ++f) {
        ViewEffectsSettings fx{};
        fx.diffuseGiMode = DiffuseGiMode::ProbeSurfel;
        fx.blackSkyBackground = true;
        auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                       .extent = sc.ext,
                                                       .targetFormat = Format::Rgba8Unorm,
                                                       .renderPathRequest = RenderPath::Deferred,
                                                       .camera = scCamState,
                                                       .effects = fx,
                                                       .hasEnvironment = false,
                                                       .hasDirectionalLight = false,
                                                       .drawItems = roomDraws,
                                                       .materialsAddedThisFrame = matAdded,
                                                       .sceneGeneration = up.sceneGeneration,
                                                       .cameraIdentity = 1U,
                                                       .diffuseGiSurfaceCache = &up,
                                                       .diffuseGiAreaLights = lights,
                                                   });
        matAdded = false;
        REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi));
        auto& pw = view.deferredLive.probeWorld;
        pw.staggeredStride = 1U;
        pw.multiBounceBeta = 0.0f;
        pw.writeParams(pw.makeSceneParams(false, 0.75f, -1.0f));
        pw.writeSurfelParams(pw.makeSurfelParams(viewM, scProjM, scCamState.worldPosition, up.sceneGeneration, -1.0f, 1.0f));
        {
          auto target = scOffscreen.value()->acquireTarget();
          auto cmd = gpu.createCommandList();
          REQUIRE((target.isOk() && cmd.isOk()));
          cmd.value()->beginFrameTiming();
          static_cast<void>(pipeline.recordLiveView(
              view, prep, *cmd.value(), *target.value(),
              LiveViewRecordBindings{
                  .cameraUniformBuffer = *camBuf.value(),
                  .outputTransformPipeline = *outPipePtr,
                  .drawItems = roomDraws,
                  .shadowCasterDrawItems = roomDraws,
                  .finalColorState = ResourceState::TransferSource,
              }));
          cmd.value()->endFrameTiming();
          REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
        }
        pipeline.commitLiveView(view, prep, true);
        if (f >= 16) {
          if (const auto ms = gpu.lastCompletedGpuFrameMs(); ms.has_value()) samples.push_back(*ms);
        }
      }
      REQUIRE(samples.size() == 48U);
      std::sort(samples.begin(), samples.end());
      const double p50 = samples[samples.size() / 2U];
      const double p95 = samples[(samples.size() * 95U) / 100U];
      const double p99 = samples[samples.size() - 1U];
      if (lCount == 0U) baseP50 = p50;
      const auto meta = readbackBufferBytes(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer, 64U);
      std::uint32_t freeCount = 0U, overflow = 0U;
      std::memcpy(&freeCount, meta.data() + 0U, 4U);
      std::memcpy(&overflow, meta.data() + 12U * 4U, 4U);
      const std::uint32_t activeSurfels = (kSurfelMaxCount >= freeCount) ? (kSurfelMaxCount - freeCount) : 0U;
      CHECK(overflow == 0U);

      // Separate CPU B2 BOM-DDA step/outcome audit on a strided sample of surface records (decoupled from GPU timing).
      std::vector<std::uint32_t> stepHist;
      std::uint64_t hits = 0U, limits = 0U, exits = 0U;
      if (lCount > 0U) {
        const std::size_t stride = std::max<std::size_t>(1U, up.surfaceStatic.size() / 256U);
        const std::array<double, 3> cellSize{2.0 * double(sc.he[0]) / double(sc.n),
                                             2.0 * double(sc.he[1]) / double(sc.n),
                                             2.0 * double(sc.he[2]) / double(sc.n)};
        const double maxCellH = std::max({cellSize[0], cellSize[1], cellSize[2]});
        for (std::size_t i = 0U; i < up.surfaceStatic.size(); i += stride) {
          const auto& st = up.surfaceStatic[i];
          const std::uint32_t p = st.packedVoxelCoord;
          const double wx = -double(sc.he[0]) + ((double(p & 0xFFU) + 0.5) / double(sc.n)) * (2.0 * double(sc.he[0]));
          const double wy = -double(sc.he[1]) + ((double((p >> 8U) & 0xFFU) + 0.5) / double(sc.n)) * (2.0 * double(sc.he[1]));
          const double wz = -double(sc.he[2]) + ((double((p >> 16U) & 0xFFU) + 0.5) / double(sc.n)) * (2.0 * double(sc.he[2]));
          const auto sn = unpackOctNormal16Cpu(st.octNormal);
          const bool doubleSided = (((st.albedoAndFlags >> 24U) & 1U) != 0U);
          for (const auto& al : lights) {
            std::array<double, 3> evalN{sn[0], sn[1], sn[2]};
            const std::array<double, 3> toL{double(al.centerAndHalfW[0]) - wx, double(al.centerAndHalfW[1]) - wy,
                                            double(al.centerAndHalfW[2]) - wz};
            const double side = toL[0] * evalN[0] + toL[1] * evalN[1] + toL[2] * evalN[2];
            if (doubleSided && side < 0.0) evalN = {-evalN[0], -evalN[1], -evalN[2]};
            else if (side <= 1e-4) continue;
            const double voxelH = std::max(std::abs(evalN[0]) * cellSize[0] + std::abs(evalN[1]) * cellSize[1] +
                                               std::abs(evalN[2]) * cellSize[2],
                                           1e-3);
            const std::array<double, 3> rayOri{wx + evalN[0] * 1.25 * voxelH, wy + evalN[1] * 1.25 * voxelH,
                                               wz + evalN[2] * 1.25 * voxelH};
            const auto r = traceAreaLightShadowCpuOracle(
                up, rayOri, {al.centerAndHalfW[0], al.centerAndHalfW[1], al.centerAndHalfW[2]}, maxCellH, sc.n * 3U);
            stepHist.push_back(r.steps);
            if (r.outcome == 0) ++hits;
            else if (r.outcome == 1) ++limits;
            else ++exits;
          }
        }
      }
      double meanSteps = 0.0;
      std::uint32_t p95Steps = 0U, maxStepsObs = 0U;
      if (!stepHist.empty()) {
        std::sort(stepHist.begin(), stepHist.end());
        double sSum = 0.0;
        for (std::uint32_t st : stepHist) sSum += double(st);
        meanSteps = sSum / double(stepHist.size());
        p95Steps = stepHist[(stepHist.size() * 95U) / 100U];
        maxStepsObs = stepHist.back();
      }
      const double totalRays = double(hits + limits + exits);
      std::printf("C23_TIMING case=%s n=%u lights=%u records=%zu surfels=%u p50_ms=%.4f p95_ms=%.4f p99_ms=%.4f "
                  "delta_p50_ms=%+.4f steps_mean=%.1f steps_p95=%u steps_max=%u hit_pct=%.1f limit_pct=%.1f exit_pct=%.1f\n",
                  sc.label, sc.n, lCount, up.surfaceStatic.size(), activeSurfels, p50, p95, p99, p50 - baseP50,
                  meanSteps, p95Steps, maxStepsObs,
                  totalRays > 0.0 ? (100.0 * double(hits) / totalRays) : 0.0,
                  totalRays > 0.0 ? (100.0 * double(limits) / totalRays) : 0.0,
                  totalRays > 0.0 ? (100.0 * double(exits) / totalRays) : 0.0);
    }
    view = {};
  }
  REQUIRE(gpu.waitIdle().isOk());
}
