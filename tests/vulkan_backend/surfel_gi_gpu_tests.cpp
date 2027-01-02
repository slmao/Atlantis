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

std::array<std::uint32_t, 16> readbackSurfelMetaHeader(Device& device, Buffer& metaBuf) {
  constexpr std::size_t kBytes = 16U * sizeof(std::uint32_t);
  auto rb = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = kBytes});
  auto cmd = device.createCommandList();
  REQUIRE((rb.isOk() && cmd.isOk()));
  RenderGraphBuilder g;
  const auto rMeta = g.declareResource("meta_src");
  const auto pCopy = g.declarePass("meta_copy");
  g.reads(pCopy, rMeta, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(metaBuf, *rb.value(), kBytes, 0U, 0U); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .incomingState = ResourceState::ComputeShaderRead,
            .finalState = ResourceState::ComputeShaderRead,
            .buffer = &metaBuf}},
          *cmd.value());
  REQUIRE((device.submitCompute(std::move(cmd.value())).isOk() && device.waitIdle().isOk()));
  std::array<std::uint32_t, 16> header{};
  std::memcpy(header.data(), rb.value()->mappedData(), kBytes);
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

  // Reset pool for clean real-light run via sceneGen=2 (16 frames = 1 full static 256/256 surfel_spawn cycle so ws=1.0).
  const auto surfelGi =
      runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 2U, 16, warmLit, WorldProbeDebugMode::ScreenOnlyGi,
                      -1.0f, true);
  const auto surfelWeight =
      runSurfelFrames(uploadWithBaffle, drawsWithBaffle, camFront, 2U, 1, warmLit, WorldProbeDebugMode::ScreenWeight);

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

    // 7. Anti-starvation regression: under tight bounded rotation budget (64/frame, rotateBudget=16),
    // verify workgroup-coalesced bijection re-lights both low-ID and high-ID (>= 64) active visible surfels.
    const std::uint32_t savedUpdates = view.deferredLive.probeWorld.surfelMaxUpdates;
    const std::uint32_t rotateStartFrame = view.deferredLive.probeWorld.frameIndex;
    view.deferredLive.probeWorld.surfelMaxUpdates = 64U;
    view.deferredLive.probeWorld.surfelFreezeSpawn = true;
    static_cast<void>(runSurfelFrames(neutralUpload, drawsNoBaffle, camFront, 4U, 32, sweep,
                                      WorldProbeDebugMode::GiOnly, -1.0f, false, DiffuseGiLightingChange::None));
    view.deferredLive.probeWorld.surfelFreezeSpawn = false;
    view.deferredLive.probeWorld.surfelMaxUpdates = savedUpdates;

    constexpr std::uint32_t kInspectSurfels = 512U;
    constexpr std::size_t kPoolBytes = std::size_t{kInspectSurfels} * 64U;
    auto poolRb = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = kPoolBytes});
    auto poolCmd = gpu.createCommandList();
    REQUIRE((poolRb.isOk() && poolCmd.isOk()));
    RenderGraphBuilder pg;
    const auto rPool = pg.declareResource("pool_src");
    const auto pPoolCopy = pg.declarePass("pool_copy");
    pg.reads(pPoolCopy, rPool, ResourceState::TransferSource);
    pg.setExecute(pPoolCopy, [&](CommandList& c) {
      c.copyBuffer(*view.deferredLive.probeWorld.surfelPoolBuffer, *poolRb.value(), kPoolBytes, 0U, 0U);
    });
    const auto poolCompiled = pg.compile();
    REQUIRE(poolCompiled.isOk());
    execute(poolCompiled.value(),
            {{.resource = poolCompiled.value().resourceAt(0),
              .incomingState = ResourceState::ComputeShaderRead,
              .finalState = ResourceState::ComputeShaderRead,
              .buffer = view.deferredLive.probeWorld.surfelPoolBuffer.get()}},
            *poolCmd.value());
    REQUIRE((gpu.submitCompute(std::move(poolCmd.value())).isOk() && gpu.waitIdle().isOk()));

    const auto* rawBytes = static_cast<const std::uint8_t*>(poolRb.value()->mappedData());
    std::uint32_t activeVis = 0U;
    std::uint32_t relit = 0U;
    std::uint32_t activeVisHigh = 0U;
    std::uint32_t relitHigh = 0U;
    for (std::uint32_t i = 0U; i < kInspectSurfels; ++i) {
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
    CHECK(double(relit) / double(activeVis) >= 0.75);
    CHECK(double(relitHigh) / double(activeVisHigh) >= 0.65);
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
                                          << " highRad=" << highRadDrops << "/" << highRadCnt
                                          << " (meanD=" << (highRadCnt > 0 ? highRadDeltaSum / double(highRadCnt) : 0.0)
                                          << ") lowRad=" << lowRadDrops << "/" << lowRadCnt
                                          << " (meanD=" << (lowRadCnt > 0 ? lowRadDeltaSum / double(lowRadCnt) : 0.0)
                                          << ")");
    // Spec 0377 / Spec 0386 R2: verify direction, drop floor, and bucketed quantile monotonicity.
    CHECK(cleanMeanRel > 0.60);
    CHECK(unstableMeanRel >= 0.22);
    CHECK(strictlyLowerCnt >= 2);
    CHECK(unstableMeanRel < cleanMeanRel - 0.005);
    CHECK(p90Delta >= medianDelta - 1e-6);

    // 11b-cold/warm (Spec 0386 R2): cold-startup surfels (age < 4) mature cleanly into higher settled reliability (age >= 8).
    {
      pw.surfelFreezeSpawn = false;
      static_cast<void>(
          runSurfelFrames(roomEmissive, drawsNoBaffle, camFront, 16U, 2, lightsOff, WorldProbeDebugMode::GiOnly));
      const auto coldPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      double coldSum = 0.0;
      int coldCnt = 0;
      for (const auto& sf : coldPool) {
        if (sf.radius <= 0.0f || (sf.state & (1U | 4U | 8U)) != (1U | 4U | 8U)) continue;
        if (((sf.bentAndConf >> 24U) & 0xFFU) < 230U) continue;
        const std::uint32_t age = (sf.state >> 8U) & 0x7FU;
        if (age < 4U) {
          coldSum += unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW >> 16U));
          ++coldCnt;
        }
      }
      static_cast<void>(
          runSurfelFrames(roomEmissive, drawsNoBaffle, camFront, 16U, 10, lightsOff, WorldProbeDebugMode::GiOnly));
      const auto warmPool = readbackSurfelPool(gpu, *pw.surfelPoolBuffer, 2048U);
      double warmSum = 0.0;
      int warmCnt = 0;
      for (const auto& sf : warmPool) {
        if (sf.radius <= 0.0f || (sf.state & (1U | 4U | 8U)) != (1U | 4U | 8U)) continue;
        if (((sf.bentAndConf >> 24U) & 0xFFU) < 230U) continue;
        const std::uint32_t age = (sf.state >> 8U) & 0x7FU;
        if (age >= 8U) {
          warmSum += unpackHalf16Cpu(static_cast<std::uint16_t>(sf.irrZW >> 16U));
          ++warmCnt;
        }
      }
      REQUIRE(coldCnt >= 8);
      REQUIRE(warmCnt >= 8);
      const double coldMean = coldSum / double(coldCnt);
      const double warmMean = warmSum / double(warmCnt);
      INFO("Wave 17B maturity progression: coldMean(age<4)=" << coldMean << " (n=" << coldCnt
                                                            << ") warmMean(age>=8)=" << warmMean << " (n=" << warmCnt
                                                            << ")");
      CHECK(warmMean > coldMean + 0.05);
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

TEST_CASE("Spec 0386 R2 (P2-3): Wave 17B 128-frame temporal jitter, post-motion ghosting & light-step response",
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

  // 1. Fixed-camera 128-frame steady-state luminance std/W, P95, P99 & worst 16x16 tile.
  constexpr int kX0 = 16, kX1 = 80, kY0 = 16, kY1 = 64;  // Exact 4x3 interior 16x16 tiles (3,072 pixels)
  constexpr int kW = kX1 - kX0;
  constexpr int kH = kY1 - kY0;
  constexpr std::size_t kPix = std::size_t(kW) * std::size_t(kH);
  constexpr int kFrames128 = 128;

  for (int w = 0; w < 32; ++w) {
    static_cast<void>(stepOne(emissiveUpload, camFront, 1U, steadyLit, DiffuseGiLightingChange::None, false));
  }
  std::vector<double> sumY(kPix, 0.0);
  std::vector<double> sumY2(kPix, 0.0);
  bool allFinite128 = true;
  for (int f = 0; f < kFrames128; ++f) {
    const auto img = stepOne(emissiveUpload, camFront, 1U, steadyLit, DiffuseGiLightingChange::None, true);
    for (int y = kY0; y < kY1; ++y) {
      for (int x = kX0; x < kX1; ++x) {
        const auto& p = img[std::size_t(y) * kExt.width + std::size_t(x)];
        if (!std::isfinite(p[0]) || !std::isfinite(p[1]) || !std::isfinite(p[2])) allFinite128 = false;
        const double l = 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
        const std::size_t idx = std::size_t(y - kY0) * std::size_t(kW) + std::size_t(x - kX0);
        sumY[idx] += l;
        sumY2[idx] += l * l;
      }
    }
  }
  REQUIRE(allFinite128);
  const auto meta128 = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
  CHECK(meta128[12] == 0U);  // Zero tile overflow across 160 frames
  CHECK(meta128[0] + meta128[5] == kSurfelMaxCount);

  double grandMeanY = 0.0;
  std::vector<double> pixStd(kPix, 0.0);
  for (std::size_t i = 0; i < kPix; ++i) {
    const double m = sumY[i] / double(kFrames128);
    grandMeanY += m;
    pixStd[i] = std::sqrt(std::max(sumY2[i] / double(kFrames128) - m * m, 0.0));
  }
  grandMeanY /= double(kPix);
  REQUIRE(grandMeanY > 0.02);

  std::vector<double> stdOverW(kPix, 0.0);
  double meanStdW = 0.0;
  for (std::size_t i = 0; i < kPix; ++i) {
    stdOverW[i] = pixStd[i] / grandMeanY;
    meanStdW += stdOverW[i];
  }
  meanStdW /= double(kPix);

  double worstTileStdW = 0.0;
  for (int ty = 0; ty < kH / 16; ++ty) {
    for (int tx = 0; tx < kW / 16; ++tx) {
      double tSum = 0.0;
      for (int dy = 0; dy < 16; ++dy) {
        for (int dx = 0; dx < 16; ++dx) {
          tSum += stdOverW[std::size_t(ty * 16 + dy) * std::size_t(kW) + std::size_t(tx * 16 + dx)];
        }
      }
      worstTileStdW = std::max(worstTileStdW, tSum / 256.0);
    }
  }
  std::sort(stdOverW.begin(), stdOverW.end());
  const double p95StdW = stdOverW[(kPix * 95U) / 100U];
  const double p99StdW = stdOverW[(kPix * 99U) / 100U];
  INFO("Spec 0386 128f temporal: W=" << grandMeanY << " meanStd/W=" << meanStdW << " p95/W=" << p95StdW
                                      << " p99/W=" << p99StdW << " worstTile/W=" << worstTileStdW);
  // Calibrated from 5x empirical RX 7900 XT runs (~0.0215 mean, ~0.050 p95, ~0.068 p99, ~0.038 worstTile) with ~2x headroom.
  CHECK(meanStdW < 0.045);
  CHECK(p95StdW < 0.10);
  CHECK(p99StdW < 0.15);
  CHECK(worstTileStdW < 0.075);

  // 2. Post-motion ghosting check: pan 0.35 m over 8 frames, stop, and verify convergence to steady camPan reference.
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
  auto relErrVsRef = [&](const std::vector<std::array<float, 4>>& img) {
    double errSum = 0.0, refSum = 0.0;
    for (int y = 20; y < 52; ++y) {
      for (int x = 24; x < 72; ++x) {
        const auto& a = img[std::size_t(y) * kExt.width + std::size_t(x)];
        const auto& b = steadyPanRef[std::size_t(y) * kExt.width + std::size_t(x)];
        const double la = 0.2126 * a[0] + 0.7152 * a[1] + 0.0722 * a[2];
        const double lb = 0.2126 * b[0] + 0.7152 * b[1] + 0.0722 * b[2];
        errSum += std::abs(la - lb);
        refSum += lb;
      }
    }
    return errSum / std::max(refSum, 1e-6);
  };
  double err1 = 0.0, err4 = 0.0, err8 = 0.0;
  for (int f = 1; f <= 8; ++f) {
    const auto img = stepOne(emissiveUpload, camPan, 1U, steadyLit, DiffuseGiLightingChange::None,
                             (f == 1 || f == 4 || f == 8));
    if (f == 1) err1 = relErrVsRef(img);
    if (f == 4) err4 = relErrVsRef(img);
    if (f == 8) err8 = relErrVsRef(img);
  }
  const auto metaPan = readbackSurfelMetaHeader(gpu, *view.deferredLive.probeWorld.surfelMetaBuffer);
  INFO("Spec 0386 post-motion ghosting relErr: f+1=" << err1 << " f+4=" << err4 << " f+8=" << err8);
  CHECK(metaPan[12] == 0U);
  CHECK(err8 < 0.08);
  CHECK(err8 <= err1 + 0.03);

  // 3. Light-step response (T90 <= 6 frames) and 16-frame post-step temporal stability.
  LightSetup spotLeft{};
  spotLeft.ptEnabled = true;
  spotLeft.ptPosition = {0.0f, 0.2f, 0.0f};
  spotLeft.ptRange = 9.0f;
  spotLeft.ptColor = {1.0f, 0.85f, 0.75f};
  spotLeft.ptIntensity = 24.0f;
  spotLeft.spotEnabled = true;
  spotLeft.spotDirection = {-1.0f, 0.0f, 0.0f};
  spotLeft.packedSpotCones = packSpotCone(0.35f, 0.65f);

  for (int w = 0; w < 11; ++w) {
    static_cast<void>(stepOne(neutralUpload, camFront, 2U, spotLeft, DiffuseGiLightingChange::None, false));
  }
  const auto preStepImg = stepOne(neutralUpload, camFront, 2U, spotLeft, DiffuseGiLightingChange::None, true);
  const auto preMean = regionMean(preStepImg, kExt, 24, 24, 72, 52);
  const double y0 = double(preMean[1]) - double(preMean[0]);  // Green-minus-red channel contrast (negative on red wall)

  LightSetup spotRight = spotLeft;
  spotRight.spotDirection = {1.0f, 0.0f, 0.0f};
  std::array<double, 12> stepSignal{};
  for (int f = 0; f < 12; ++f) {
    const auto img = stepOne(neutralUpload, camFront, 2U, spotRight,
                             (f == 0) ? DiffuseGiLightingChange::Step : DiffuseGiLightingChange::None, true);
    const auto m = regionMean(img, kExt, 24, 24, 72, 52);
    stepSignal[std::size_t(f)] = double(m[1]) - double(m[0]);
  }
  const double y1 = (stepSignal[9] + stepSignal[10] + stepSignal[11]) / 3.0;
  REQUIRE(y1 > y0 + 0.02);
  int t90 = 99;
  for (int f = 0; f <= 9; ++f) {
    auto reached = [&](int idx) { return (stepSignal[std::size_t(idx)] - y0) / (y1 - y0) >= 0.90; };
    if (reached(f) && reached(f + 1) && reached(f + 2)) {
      t90 = f + 1;
      break;
    }
  }

  std::vector<double> psSum(kPix, 0.0), psSum2(kPix, 0.0);
  for (int f = 0; f < 16; ++f) {
    const auto img = stepOne(neutralUpload, camFront, 2U, spotRight, DiffuseGiLightingChange::None, true);
    for (int y = kY0; y < kY1; ++y) {
      for (int x = kX0; x < kX1; ++x) {
        const auto& p = img[std::size_t(y) * kExt.width + std::size_t(x)];
        const double l = 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
        const std::size_t idx = std::size_t(y - kY0) * std::size_t(kW) + std::size_t(x - kX0);
        psSum[idx] += l;
        psSum2[idx] += l * l;
      }
    }
  }
  double psMeanY = 0.0, psStdSum = 0.0;
  for (std::size_t i = 0; i < kPix; ++i) {
    const double m = psSum[i] / 16.0;
    psMeanY += m;
    psStdSum += std::sqrt(std::max(psSum2[i] / 16.0 - m * m, 0.0));
  }
  psMeanY /= double(kPix);
  const double postStepMeanStdW = (psStdSum / double(kPix)) / std::max(psMeanY, 1e-6);
  INFO("Spec 0386 light-step: y0=" << y0 << " y1=" << y1 << " T90=" << t90
                                   << " postStepMeanStd/W=" << postStepMeanStdW);
  // Calibrated from 5x empirical runs (T90=1, post-step frames 13..28 std/W ~0.064) with ~1.9x cross-vendor headroom.
  CHECK(t90 <= 6);
  CHECK(postStepMeanStdW < 0.12);

  view = {};
  REQUIRE(gpu.waitIdle().isOk());
}
