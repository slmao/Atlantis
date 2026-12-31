// Spec 0358 R5 / ADR 0392 D4: Headless Mobile & Desktop GI VRAM, Quality, and Debug-View Regression Baseline.
// Loads tests/performance/gi_regression_baseline.json and enforces exact 1080p VRAM budgets, Cornell bleed,
// 48 m Far-Field sky-leak elimination, LiveViewGiStats accuracy, and all 10 GiDebugView modes under Fatal VVL.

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
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <memory>
#include <span>
#include <string>
#include <string_view>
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

double readJsonNumber(const std::string& jsonText, std::string_view key) {
  const std::string needle = "\"" + std::string(key) + "\"";
  const std::size_t pos = jsonText.find(needle);
  REQUIRE(pos != std::string::npos);
  const std::size_t colon = jsonText.find(':', pos + needle.size());
  REQUIRE(colon != std::string::npos);
  const std::size_t start = jsonText.find_first_of("-0123456789", colon + 1);
  REQUIRE(start != std::string::npos);
  return std::stod(jsonText.substr(start));
}

struct Vertex60 {
  float pos[3];
  float color[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(Vertex60) == atlantis::asset_system::kMeshArtifactVertexStrideBytes);

std::vector<std::uint32_t> readSpv(const std::filesystem::path& path) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  REQUIRE(in.is_open());
  const auto bytes = in.tellg();
  REQUIRE((bytes > 0 && bytes % 4 == 0));
  in.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4);
  REQUIRE(in.read(reinterpret_cast<char*>(words.data()), bytes).good());
  return words;
}

VertexInputLayout pbrLayout() {
  using namespace atlantis::asset_system;
  return {sizeof(Vertex60),
          {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3},
           {1, kMeshArtifactUv0OffsetBytes, VertexAttributeFormat::Float2},
           {2, kMeshArtifactNormalOffsetBytes, VertexAttributeFormat::Float3}}};
}

RenderPipelineShaderSet buildShaders(const ShaderManifest& manifest) {
  RenderPipelineShaderSet s{};
  for (const auto& e : manifest.entries) s.artifacts[e.id] = {manifest.rootDirectory / e.vertexSpirv, manifest.rootDirectory / e.fragmentSpirv};
  for (const auto& c : manifest.computeEntries) s.computeArtifacts[c.id] = manifest.rootDirectory / c.computeSpirv;
  auto load = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpv(*manifest.resolveVertexSpirv(id)), readSpv(*manifest.resolveFragmentSpirv(id))};
  };
  const VertexInputLayout posOnly{sizeof(Vertex60), {{0, 0, VertexAttributeFormat::Float3}}};
  const VertexInputLayout fsLayout{sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
  s.pbrDirectLit = load("pbr_direct_lit", pbrLayout());
  s.pbrIbl = load("pbr_ibl", pbrLayout());
  s.shadowCast = load("shadow_cast", posOnly);
  s.outputTransformUnorm = load("output_transform_unorm", fsLayout);
  s.outputTransformSrgb = load("output_transform_srgb", fsLayout);
  s.cameraUniformBufferBytes = kCameraUniformBytes;
  return s;
}

std::uint16_t packF16(float v) noexcept {
  const std::uint32_t bits = std::bit_cast<std::uint32_t>(v);
  const std::uint32_t sign = (bits >> 16U) & 0x8000U;
  const std::int32_t exp = static_cast<std::int32_t>((bits >> 23U) & 0xFFU) - 127 + 15;
  const std::uint32_t mant = bits & 0x007FFFFFU;
  if (exp <= 0) return static_cast<std::uint16_t>(sign);
  if (exp >= 31) return static_cast<std::uint16_t>(sign | 0x7BFFU);
  return static_cast<std::uint16_t>(sign | (static_cast<std::uint32_t>(exp) << 10U) | (mant >> 13U));
}

std::uint32_t packH2(float a, float b) noexcept {
  return static_cast<std::uint32_t>(packF16(a)) | (static_cast<std::uint32_t>(packF16(b)) << 16U);
}

std::uint32_t packOctN(std::array<float, 3> n) noexcept {
  const float len = std::sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
  if (len <= 1e-6f) n = {0.0f, 1.0f, 0.0f};
  else n = {n[0] / len, n[1] / len, n[2] / len};
  const float l1 = std::abs(n[0]) + std::abs(n[1]) + std::abs(n[2]);
  float ox = n[0] / l1, oy = n[1] / l1;
  if (n[2] < 0.0f) {
    const float tx = (1.0f - std::abs(oy)) * (ox >= 0.0f ? 1.0f : -1.0f);
    const float ty = (1.0f - std::abs(ox)) * (oy >= 0.0f ? 1.0f : -1.0f);
    ox = tx; oy = ty;
  }
  const auto enc = [](float v) -> std::uint32_t {
    return static_cast<std::uint32_t>(std::lround(std::clamp(v * 0.5f + 0.5f, 0.0f, 1.0f) * 65535.0f));
  };
  return enc(ox) | (enc(oy) << 16U);
}

std::uint32_t packAlbedo(std::array<float, 3> c) noexcept {
  const auto b = [](float v) -> std::uint32_t {
    return static_cast<std::uint32_t>(std::lround(std::clamp(v, 0.0f, 1.0f) * 255.0f));
  };
  return b(c[0]) | (b(c[1]) << 8U) | (b(c[2]) << 16U);
}

std::vector<RomaAxisGpu> makeAxes(std::uint32_t n, std::array<float, 3> center, std::array<float, 3> he) {
  std::vector<RomaAxisGpu> axes(16U);
  constexpr float kGa = 2.39996322972865332f;
  const float fn = static_cast<float>(n);
  for (std::uint32_t i = 0; i < 16U; ++i) {
    const float z = 1.0f - 2.0f * (float(i) + 0.5f) / 16.0f;
    const float r = std::sqrt(std::max(0.0f, 1.0f - z * z));
    const float phi = float(i) * kGa;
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
    auto proj = [&](std::array<float, 3> d) {
      return std::abs(d[0]) * he[0] + std::abs(d[1]) * he[1] + std::abs(d[2]) * he[2];
    };
    axes[i] = {{u[0], u[1], u[2], 2.0f * proj(u) / fn},
               {v[0], v[1], v[2], 2.0f * proj(v) / fn},
               {w[0], w[1], w[2], 2.0f * proj(w) / fn},
               {center[0], center[1], center[2], std::max({he[0], he[1], he[2]})}};
  }
  return axes;
}

struct Slab {
  std::array<float, 3> bmin, bmax, normal, albedo;
};

SceneSurfaceCacheUpload buildCache(const WorldProbeGridConfig& cfg, std::span<const Slab> slabs, std::uint64_t gen,
                                   std::uint64_t rev) {
  SceneSurfaceCacheUpload up{};
  up.config = cfg;
  up.sceneGeneration = gen;
  up.uploadRevision = rev;
  const std::uint32_t n = cfg.romaResolution;
  const std::uint32_t wpc = cfg.wordsPerColumn();
  const auto he = cfg.effectiveHalfExtents();
  const std::array<float, 3> vmin{cfg.volumeCenter[0] - he[0], cfg.volumeCenter[1] - he[1], cfg.volumeCenter[2] - he[2]};
  const std::array<float, 3> step{(2.0f * he[0]) / float(n), (2.0f * he[1]) / float(n), (2.0f * he[2]) / float(n)};
  up.bomWords.assign(std::size_t{n} * n * wpc, 0U);
  up.columnOffsets.assign(std::size_t{n} * n, 0U);
  std::vector<int> slabAt(std::size_t{n} * n * n, -1);
  for (int si = 0; si < static_cast<int>(slabs.size()); ++si) {
    const auto& s = slabs[si];
    auto cell = [&](int a, float v) {
      return std::clamp(static_cast<int>(std::floor((v - vmin[a]) / step[a])), 0, static_cast<int>(n) - 1);
    };
    for (int y = cell(1, s.bmin[1]); y <= cell(1, s.bmax[1]); ++y)
      for (int x = cell(0, s.bmin[0]); x <= cell(0, s.bmax[0]); ++x)
        for (int z = cell(2, s.bmin[2]); z <= cell(2, s.bmax[2]); ++z) {
          const std::size_t col = std::size_t(y) * n + std::size_t(x);
          up.bomWords[col * wpc + std::size_t(z >> 5)] |= (1U << (z & 31));
          slabAt[(std::size_t(y) * n + std::size_t(x)) * n + std::size_t(z)] = si;
        }
  }
  std::uint32_t running = 0U;
  for (std::uint32_t y = 0; y < n; ++y)
    for (std::uint32_t x = 0; x < n; ++x) {
      const std::size_t col = std::size_t(y) * n + x;
      up.columnOffsets[col] = running;
      for (std::uint32_t z = 0; z < n; ++z) {
        if ((up.bomWords[col * wpc + (z >> 5U)] & (1U << (z & 31U))) == 0U) continue;
        const auto& s = slabs[slabAt[(std::size_t(y) * n + x) * n + z]];
        up.surfaceStatic.push_back({packOctN(s.normal), packAlbedo(s.albedo), 0U,
                                    (x & 0xFFU) | ((y & 0xFFU) << 8U) | ((z & 0xFFU) << 16U)});
        ++running;
      }
    }
  up.axes = makeAxes(n, cfg.volumeCenter, he);
  up.initialSlots.resize(cfg.totalSlots());
  for (std::uint32_t gz = 0; gz < cfg.gridDims[2]; ++gz)
    for (std::uint32_t gy = 0; gy < cfg.gridDims[1]; ++gy)
      for (std::uint32_t gx = 0; gx < cfg.gridDims[0]; ++gx) {
        const std::uint32_t idx = gx + cfg.gridDims[0] * (gy + cfg.gridDims[1] * gz);
        up.initialSlots[idx].posAndFlags = {cfg.gridOrigin[0] + float(gx) * cfg.spacing,
                                            cfg.gridOrigin[1] + float(gy) * cfg.spacing,
                                            cfg.gridOrigin[2] + float(gz) * cfg.spacing,
                                            std::bit_cast<float>(1U)};
      }
  return up;
}

Mesh makeQuad(Device& gpu, Vec3 p0, Vec3 p1, Vec3 p2, Vec3 p3, Vec3 n, Vec3 t) {
  std::array<Vertex60, 4> v{};
  const std::array<Vec3, 4> pts{p0, p1, p2, p3};
  const std::array<std::array<float, 2>, 4> uvs{{{0, 0}, {1, 0}, {1, 1}, {0, 1}}};
  for (std::size_t i = 0; i < 4; ++i)
    v[i] = {{float(pts[i].x), float(pts[i].y), float(pts[i].z)}, {1, 1, 1}, {uvs[i][0], uvs[i][1]},
            {float(n.x), float(n.y), float(n.z)}, {float(t.x), float(t.y), float(t.z), 1.0f}};
  const std::array<std::uint16_t, 6> idx{0, 1, 2, 0, 2, 3};
  auto vb = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(v)});
  auto ib = gpu.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(idx), .indexType = IndexType::Uint16});
  REQUIRE((vb.isOk() && ib.isOk()));
  std::memcpy(vb.value()->mappedData(), v.data(), sizeof(v));
  std::memcpy(ib.value()->mappedData(), idx.data(), sizeof(idx));
  std::array<float, 3> bmin{v[0].pos[0], v[0].pos[1], v[0].pos[2]};
  std::array<float, 3> bmax = bmin;
  for (std::size_t i = 1; i < 4; ++i)
    for (int a = 0; a < 3; ++a) { bmin[a] = std::min(bmin[a], v[i].pos[a]); bmax[a] = std::max(bmax[a], v[i].pos[a]); }
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6U, {0, 0, 0},
              MeshLocalBounds{{bmin[0] - 0.25f, bmin[1] - 0.25f, bmin[2] - 0.25f},
                              {bmax[0] + 0.25f, bmax[1] + 0.25f, bmax[2] + 0.25f}});
}

std::unique_ptr<SampledTexture> solid2d(Device& gpu, std::array<std::uint8_t, 4> px,
                                        SampledTextureFormat fmt = SampledTextureFormat::Rgba8Srgb) {
  auto tex = gpu.createSampledTexture({.extent = {1, 1}, .format = fmt, .mipLevelCount = 1});
  auto stg = gpu.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 4U});
  auto cmd = gpu.createCommandList();
  REQUIRE((tex.isOk() && stg.isOk() && cmd.isOk()));
  std::memcpy(stg.value()->mappedData(), px.data(), 4U);
  RenderGraphBuilder g;
  const auto r = g.declareResource("s2d");
  const auto p = g.declarePass("u2d");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) { c.copyBufferToTexture(*stg.value(), *tex.value()); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(), {{.resource = compiled.value().resourceAt(0), .sampledTexture = tex.value().get(), .finalState = ResourceState::ShaderRead}}, *cmd.value());
  REQUIRE((gpu.submitCompute(std::move(cmd.value())).isOk() && gpu.waitIdle().isOk()));
  return std::move(tex.value());
}

std::unique_ptr<SampledTexture> solidCube(Device& gpu, std::array<std::uint8_t, 4> px) {
  auto tex = gpu.createSampledTexture({.extent = {1, 1}, .format = SampledTextureFormat::Rgba8Unorm,
                                       .dimension = SampledTextureDimension::TextureCube, .mipLevelCount = 1});
  auto stg = gpu.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 24U});
  auto cmd = gpu.createCommandList();
  REQUIRE((tex.isOk() && stg.isOk() && cmd.isOk()));
  auto* dst = static_cast<std::uint8_t*>(stg.value()->mappedData());
  for (std::size_t f = 0; f < 6; ++f) std::memcpy(dst + f * 4U, px.data(), 4U);
  RenderGraphBuilder g;
  const auto r = g.declareResource("scube");
  const auto p = g.declarePass("ucube");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) {
    std::array<SampledTextureUploadRegion, 6> reg{};
    for (std::uint32_t f = 0; f < 6U; ++f) reg[f] = {.bufferOffsetBytes = std::size_t{f} * 4U, .mipLevel = 0, .arrayLayer = f, .extent = {1, 1}};
    c.copyBufferToTexture(*stg.value(), *tex.value(), reg);
  });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(), {{.resource = compiled.value().resourceAt(0), .sampledTexture = tex.value().get(), .finalState = ResourceState::ShaderRead}}, *cmd.value());
  REQUIRE((gpu.submitCompute(std::move(cmd.value())).isOk() && gpu.waitIdle().isOk()));
  return std::move(tex.value());
}

void writeCam(Buffer& camBuf, Buffer& shBuf, const CornellCamera& cam, double aspect,
              bool dirLight, std::array<float, 3> skySh0) {
  std::memset(camBuf.mappedData(), 0, camBuf.sizeBytes());
  auto* d = static_cast<std::uint8_t*>(camBuf.mappedData());
  const auto view = cam.viewMatrix();
  const auto proj = cam.projectionMatrix(aspect);
  const float eye[3] = {float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)};
  const float sh0[4] = {skySh0[0], skySh0[1], skySh0[2], 0.0f};
  std::memcpy(d + 0, view.data(), 64);
  std::memcpy(d + 64, proj.data(), 64);
  std::memcpy(d + 2224, eye, 12);
  std::memcpy(d + 2240, sh0, 16);
  const float id[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::memcpy(d + 2384, id, 64);
  std::memcpy(d + 2448, id, 64);
  std::memcpy(shBuf.mappedData(), id, 64);
  std::memcpy(static_cast<std::uint8_t*>(shBuf.mappedData()) + 64, id, 64);
  if (dirLight) {
    const std::uint32_t dCnt = 1U;
    std::memcpy(d + 128, &dCnt, 4);
    const float block[8] = {-0.9438f, -0.3303f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f, 6.0f};
    std::memcpy(d + 144, block, sizeof(block));
  }
}

struct Stats {
  double r = 0, g = 0, b = 0, lum = 0;
  std::size_t nonFinite = 0;
};

std::vector<std::array<float, 4>> readHdr(Device& gpu, ComputePipeline& rbPipe, HdrColorTarget& hdr, Sampler& samp,
                                          Extent2D ext) {
  const std::size_t cnt = std::size_t{ext.width} * ext.height;
  const std::size_t bytes = cnt * 16U;
  auto outBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite, .sizeBytes = bytes, .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto rb = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = gpu.createCommandList();
  REQUIRE((outBuf.isOk() && rb.isOk() && cmd.isOk()));
  RenderGraphBuilder g;
  const auto rH = g.declareResource("h"), rB = g.declareResource("b");
  const auto p1 = g.declarePass("d"), p2 = g.declarePass("c");
  g.reads(p1, rH, ResourceState::ComputeShaderSampledRead);
  g.writes(p1, rB, ResourceState::ComputeShaderWrite);
  g.setExecute(p1, [&](CommandList& c) {
    const std::uint32_t dims[2] = {ext.width, ext.height};
    c.bindComputePipeline(rbPipe);
    c.bindComputeTexture(0, hdr, samp);
    c.bindComputeStorageBuffer(1, *outBuf.value());
    c.pushComputeConstant(dims, sizeof(dims));
    c.dispatch((ext.width + 7U) / 8U, (ext.height + 7U) / 8U, 1U);
  });
  g.reads(p2, rB, ResourceState::TransferSource);
  g.setExecute(p2, [&](CommandList& c) { c.copyBuffer(*outBuf.value(), *rb.value(), bytes); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0), .hdrColorTarget = &hdr, .incomingState = ResourceState::ShaderRead, .finalState = ResourceState::ShaderRead},
           {.resource = compiled.value().resourceAt(1), .buffer = outBuf.value().get()}},
          *cmd.value());
  REQUIRE((gpu.submitCompute(std::move(cmd.value())).isOk() && gpu.waitIdle().isOk()));
  std::vector<std::array<float, 4>> px(cnt);
  std::memcpy(px.data(), rb.value()->mappedData(), bytes);
  return px;
}

Stats region(const std::vector<std::array<float, 4>>& img, Extent2D ext, std::uint32_t x0, std::uint32_t x1,
             std::uint32_t y0, std::uint32_t y1) {
  Stats s{};
  std::size_t n = 0;
  for (std::uint32_t y = y0; y < y1; ++y)
    for (std::uint32_t x = x0; x < x1; ++x) {
      const auto& p = img[std::size_t{y} * ext.width + x];
      if (!std::isfinite(p[0]) || !std::isfinite(p[1]) || !std::isfinite(p[2])) { ++s.nonFinite; continue; }
      s.r += p[0]; s.g += p[1]; s.b += p[2];
      s.lum += 0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2];
      ++n;
    }
  if (n > 0) { s.r /= double(n); s.g /= double(n); s.b /= double(n); s.lum /= double(n); }
  return s;
}

double meanAbsDiff(const std::vector<std::array<float, 4>>& a, const std::vector<std::array<float, 4>>& b) {
  REQUIRE(a.size() == b.size());
  double sum = 0.0;
  for (std::size_t i = 0; i < a.size(); ++i)
    sum += std::abs(a[i][0] - b[i][0]) + std::abs(a[i][1] - b[i][1]) + std::abs(a[i][2] - b[i][2]);
  return sum / double(a.size() * 3U);
}

}  // namespace

TEST_CASE("Spec 0358 R5: Mobile & Desktop GI VRAM, quality, and all 10 GiDebugView modes regression baseline",
          "[vulkan][gpu][gi_baseline]") {
  // 1. Load committed normative baseline JSON contract.
  std::ifstream baseFile(ATLANTIS_GI_BASELINE_JSON_PATH, std::ios::binary);
  REQUIRE(baseFile.is_open());
  const std::string baseJson((std::istreambuf_iterator<char>(baseFile)), std::istreambuf_iterator<char>());
  REQUIRE(baseJson.find("\"atlantis.gi_regression_baseline/1\"") != std::string::npos);

  const auto maxHighDiff = static_cast<std::uint64_t>(readJsonNumber(baseJson, "desktop_high_deferred_diffuse_max_bytes"));
  const auto maxHighSpec = static_cast<std::uint64_t>(readJsonNumber(baseJson, "desktop_high_deferred_specular_max_bytes"));
  const auto maxMedDiff = static_cast<std::uint64_t>(readJsonNumber(baseJson, "desktop_medium_deferred_diffuse_max_bytes"));
  const auto maxMedSpec = static_cast<std::uint64_t>(readJsonNumber(baseJson, "desktop_medium_deferred_specular_max_bytes"));
  const auto maxLowDiff = static_cast<std::uint64_t>(readJsonNumber(baseJson, "desktop_low_deferred_diffuse_max_bytes"));
  const auto maxMobDiff = static_cast<std::uint64_t>(readJsonNumber(baseJson, "mobile_low_forward_diffuse_max_bytes"));
  const double minRedBleed = readJsonNumber(baseJson, "cornell_red_bleed_min_ratio");
  const double maxCaveVsOff = readJsonNumber(baseJson, "far_field_cave_blue_max_ratio_vs_off");
  const double maxCaveVsOpen = readJsonNumber(baseJson, "far_field_cave_blue_max_ratio_vs_open");
  const double minOpenVsOff = readJsonNumber(baseJson, "far_field_open_blue_min_ratio_vs_off");
  const double minWarmRatio = readJsonNumber(baseJson, "far_field_cave_warm_bounce_min_r_over_b");

  auto manifest = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifest.isOk());
  const auto shaders = buildShaders(manifest.value());
  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis GI Regression Baseline GPU Test", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

  // 2. Enforce exact 1080p VRAM budgets for all 4 Desktop & Mobile tiers (including 128x128 & 64x64 Far-Field tails).
  {
    const Extent2D ext1080{1920U, 1080U};
    const auto near128 = WorldProbeGridConfig::bistroLocal128();
    const auto far64 = WorldProbeGridConfig::bistroFar64();
    const auto mob64 = WorldProbeGridConfig::mobileLocal64();
    const auto pHigh = giQualityProfile(GiQualityTier::High);
    const auto pMed = giQualityProfile(GiQualityTier::Medium);

    ProbeWorldGiResources hiDiff;
    REQUIRE(hiDiff.prepare(gpu, shaders, ext1080, near128, 1U, false, maxHighDiff, false, false, &far64, true,
                           pHigh.surfelMaxCount, pHigh.surfelMaxTileEntries, false, 512U));
    CHECK(hiDiff.bytes <= maxHighDiff);
    hiDiff.retire();

    SpecularGiResources hiSpec;
    REQUIRE(hiSpec.prepare(gpu, shaders, ext1080, maxHighSpec, false, pHigh.specularResolutionDivisor));
    CHECK(hiSpec.bytes <= maxHighSpec);
    hiSpec.retire();

    ProbeWorldGiResources medDiff;
    REQUIRE(medDiff.prepare(gpu, shaders, ext1080, near128, 1U, false, maxMedDiff, false, false, &far64, true,
                            pMed.surfelMaxCount, pMed.surfelMaxTileEntries, false, 512U));
    CHECK(medDiff.bytes <= maxMedDiff);
    medDiff.retire();

    SpecularGiResources medSpec;
    REQUIRE(medSpec.prepare(gpu, shaders, ext1080, maxMedSpec, false, pMed.specularResolutionDivisor));
    CHECK(medSpec.bytes <= maxMedSpec);
    medSpec.retire();

    ProbeWorldGiResources lowDiff;
    REQUIRE(lowDiff.prepare(gpu, shaders, ext1080, near128, 1U, false, maxLowDiff, false, false, nullptr, false,
                            0U, 0U, false, 512U));
    CHECK(lowDiff.bytes <= maxLowDiff);
    lowDiff.retire();

    ProbeWorldGiResources mobDiff;
    REQUIRE(mobDiff.prepare(gpu, shaders, ext1080, mob64, 1U, false, maxMobDiff, false, false, nullptr, false,
                            0U, 0U, true, 128U));
    CHECK(mobDiff.bytes <= maxMobDiff);
    mobDiff.retire();
  }

  // 3. Setup shared live pipeline, materials, and linear HDR readback compute shader.
  auto pipeRes = SceneRenderPipeline::create(gpu, shaders, false);
  REQUIRE(pipeRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  Pipeline* outPipePtr = outPipe.get();
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  const auto rbSpv = readSpv(std::filesystem::path(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR) / "hdr_linear_readback.comp.spv");
  const std::array<ComputeBindingDesc, 2> rbBind{{{0, ComputeDescriptorType::SampledTexture}, {1, ComputeDescriptorType::StorageBuffer}}};
  auto rbPipe = gpu.createComputePipeline({.computeShader = {rbSpv.data(), rbSpv.size()}, .bindings = rbBind, .pushConstantSizeBytes = 8});
  REQUIRE(rbPipe.isOk());

  constexpr Extent2D kExt{160, 128};
  const double aspect = double(kExt.width) / double(kExt.height);
  auto whiteTex = solid2d(gpu, {255, 255, 255, 255});
  auto blackTex = solid2d(gpu, {0, 0, 0, 255});
  auto blueCube = solidCube(gpu, {25, 90, 255, 255});
  auto dfgLut = solid2d(gpu, {255, 0, 0, 255}, SampledTextureFormat::Rgba8Unorm);
  auto matSamp = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  auto envSamp = gpu.createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((matSamp.isOk() && envSamp.isOk() && camBuf.isOk() && offscreen.isOk()));
  EnvironmentLighting envLight{*blueCube, *envSamp.value(), *dfgLut, *envSamp.value()};

  auto makeMat = [&](std::array<float, 3> col, float metallic, float rough, bool ibl) {
    const auto& blob = ibl ? shaders.pbrIbl : shaders.pbrDirectLit;
    auto p = gpu.createPipeline({.vertexShader = {blob.vertexSpirv.data(), blob.vertexSpirv.size()},
                                 .fragmentShader = {blob.fragmentSpirv.data(), blob.fragmentSpirv.size()},
                                 .vertexInputLayout = pbrLayout(),
                                 .colorFormat = HdrFormat::Rgba16Float,
                                 .depthFormat = DepthFormat::D32Sfloat,
                                 .pushConstantSizeBytes = 128,
                                 .sampledTextureBindingCount = ibl ? 5U : 3U});
    REQUIRE(p.isOk());
    return Material(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(), matSamp.value().get(),
                    {col[0], col[1], col[2], 1.0f}, metallic, rough,
                    ibl ? MaterialEnvironmentBinding::Ibl : MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f,
                    {0, 0, 0}, 0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, blackTex.get());
  };

  Material whiteMat = makeMat({0.75f, 0.75f, 0.75f}, 0.0f, 1.0f, false);
  Material redMat = makeMat({0.90f, 0.04f, 0.04f}, 0.0f, 1.0f, false);
  Material glossyMat = makeMat({0.85f, 0.85f, 0.85f}, 0.90f, 0.12f, true);
  Material whiteIblMat = makeMat({0.75f, 0.75f, 0.75f}, 0.0f, 1.0f, true);

  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  Mesh floorM = makeQuad(gpu, {-3, -2, 3}, {3, -2, 3}, {3, -2, -3}, {-3, -2, -3}, {0, 1, 0}, {1, 0, 0});
  Mesh ceilM = makeQuad(gpu, {-3, 2, -3}, {3, 2, -3}, {3, 2, 3}, {-3, 2, 3}, {0, -1, 0}, {1, 0, 0});
  Mesh backM = makeQuad(gpu, {-3, -2, -3}, {3, -2, -3}, {3, 2, -3}, {-3, 2, -3}, {0, 0, 1}, {1, 0, 0});
  Mesh leftM = makeQuad(gpu, {-3, -2, 3}, {-3, -2, -3}, {-3, 2, -3}, {-3, 2, 3}, {1, 0, 0}, {0, 0, -1});
  Mesh rightM = makeQuad(gpu, {3, -2, -3}, {3, -2, 3}, {3, 2, 3}, {3, 2, -3}, {-1, 0, 0}, {0, 0, 1});
  std::vector<DrawItem> cornellDraws = {
      {.mesh = &floorM, .material = &glossyMat, .objectToWorld = idMat},
      {.mesh = &ceilM, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &backM, .material = &whiteMat, .objectToWorld = idMat},
      {.mesh = &leftM, .material = &redMat, .objectToWorld = idMat},
      {.mesh = &rightM, .material = &whiteMat, .objectToWorld = idMat},
  };
  const std::array<Slab, 5> roomSlabs{{
      {{-3.1f, -2.15f, -3.1f}, {3.1f, -1.95f, 3.1f}, {0, 1, 0}, {0.75f, 0.75f, 0.75f}},
      {{-3.1f, 1.95f, -3.1f}, {3.1f, 2.15f, 3.1f}, {0, -1, 0}, {0.75f, 0.75f, 0.75f}},
      {{-3.1f, -2.0f, -3.15f}, {3.1f, 2.0f, -2.95f}, {0, 0, 1}, {0.75f, 0.75f, 0.75f}},
      {{-3.15f, -2.0f, -3.1f}, {-2.95f, 2.0f, 3.1f}, {1, 0, 0}, {0.90f, 0.04f, 0.04f}},
      {{2.95f, -2.0f, -3.1f}, {3.15f, 2.0f, 3.1f}, {-1, 0, 0}, {0.75f, 0.75f, 0.75f}},
  }};

  // Build synthetic 64x64 Far-Field (left cave x<0 vs right open plateau x>=0) for 48 m check & debug view 6.
  auto ffData = std::make_shared<FarFieldSkyGiData>();
  ffData->dimX = 64U; ffData->dimZ = 64U;
  ffData->boundsMinXZ = {-96.0f, -96.0f}; ffData->boundsMaxXZ = {96.0f, 96.0f};
  ffData->minY = -2.0f; ffData->maxY = 16.0f;
  ffData->sceneGeneration = 1U; ffData->uploadRevision = 1U;
  ffData->cells.resize(64U * 64U);
  const std::array<std::uint32_t, 4> caveCell{packH2(0.0f, 8.0f), 64U | (5U << 8U) | (255U << 16U) | (1U << 24U),
                                              220U | (50U << 8U) | (10U << 16U), 0xCCCCCCCCU};
  const std::array<std::uint32_t, 4> openCell{packH2(0.0f, 0.0f), 250U | (250U << 8U) | (1U << 24U),
                                              128U | (128U << 8U) | (128U << 16U), 0U};
  for (std::uint32_t iz = 0; iz < 64U; ++iz)
    for (std::uint32_t ix = 0; ix < 64U; ++ix)
      ffData->cells[std::size_t{iz} * 64U + ix] = (ix < 32U) ? caveCell : openCell;

  const FarFieldLightingInput ffLight{.hasSun = true, .toSunDirection = {0, 1, 0}, .sunColor = {1.0f, 0.85f, 0.70f},
                                      .sunIntensity = 4.0f, .skyAmbientIrradiance = {0.05f, 0.08f, 0.50f},
                                      .bounceScale = 0.65f, .skyOcclusionStrength = 1.0f};

  // 4. Desktop Deferred High (ProbeSurfel + Specular GI): Cornell bleed + ALL 10 GiDebugViews + LiveViewGiStats.
  {
    const CornellCamera cam{{1.2, -0.2, 4.2}, {-0.2, -0.7, -1.5}, {0, 1, 0}, 1.04719755, 0.05, 100.0};
    const auto vM = cam.viewMatrix(), pM = cam.projectionMatrix(aspect);
    const std::array<float, 16> camW{vM[0], vM[4], vM[8], 0, vM[1], vM[5], vM[9], 0, vM[2], vM[6], vM[10], 0,
                                     float(cam.eye.x), float(cam.eye.y), float(cam.eye.z), 1};
    const ViewCameraState camState{vM, pM, camW, {float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)}};
    writeCam(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, aspect, true, {0.0f, 0.0f, 0.0f});

    auto upload = buildCache(WorldProbeGridConfig::bistroLocal96(), roomSlabs, 1U, 1U);
    upload.farField = ffData;

    SceneRenderView view;
    pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, false);

    auto runMode = [&](GiDebugView dbg, int frames, LiveViewGiStats* outStats = nullptr) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = DiffuseGiMode::ProbeSurfel;
      fx.specularGiMode = SpecularGiMode::Hybrid;
      fx.giQualityTier = GiQualityTier::High;
      fx.giDebugView = dbg;
      fx.blackSkyBackground = true;
      for (int f = 0; f < frames; ++f) {
        auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
            .extent = kExt, .targetFormat = Format::Rgba8Unorm, .renderPathRequest = RenderPath::Deferred,
            .camera = camState, .effects = fx, .hasEnvironment = true, .hasDirectionalLight = true,
            .drawItems = cornellDraws, .materialsAddedThisFrame = (dbg == GiDebugView::Off && f == 0),
            .sceneGeneration = 1U, .cameraIdentity = 1, .enableDeferredPath = true,
            .diffuseGiSurfaceCache = &upload, .diffuseGiFarFieldLighting = ffLight});
        REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi && prep.deferredHasSpecularGi));
        if (outStats != nullptr) *outStats = prep.giStats;
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        REQUIRE((target.isOk() && cmd.isOk()));
        static_cast<void>(pipeline.recordLiveView(view, prep, *cmd.value(), *target.value(), LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(), .outputTransformPipeline = *outPipePtr,
            .drawItems = cornellDraws, .shadowCasterDrawItems = {}, .environmentLighting = &envLight,
            .finalColorState = ResourceState::TransferSource, .blackSkyBackground = true}));
        REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
        pipeline.commitLiveView(view, prep, true);
      }
      return readHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *matSamp.value(), kExt);
    };

    LiveViewGiStats hiStats{};
    const auto imgFinal = runMode(GiDebugView::Off, 8, &hiStats);
    CHECK(hiStats.deferredActive);
    CHECK(hiStats.qualityTier == GiQualityTier::High);
    CHECK(hiStats.diffuseMode == DiffuseGiMode::ProbeSurfel);
    CHECK(hiStats.specularMode == SpecularGiMode::Hybrid);
    CHECK(hiStats.debugView == GiDebugView::Off);
    CHECK((hiStats.activeFlags & 0x1DU) == 0x1DU);  // surfaceCache | farField | surfel | specular
    CHECK(hiStats.diffuseGiVramBytes > 0U);
    CHECK(hiStats.diffuseGiVramBytes <= maxHighDiff);
    CHECK(hiStats.specularGiVramBytes > 0U);
    CHECK(hiStats.specularGiVramBytes <= maxHighSpec);
    CHECK(hiStats.farFieldDimX == 64U);
    CHECK(hiStats.surfelCapacity == kSurfelMaxCount);

    const auto backFinal = region(imgFinal, kExt, 56, 104, 42, 88);
    CHECK(backFinal.nonFinite == 0U);
    CHECK(backFinal.r > 0.01);
    CHECK(backFinal.r > backFinal.b * minRedBleed);

    // Every single GiDebugView (1..10) executes VVL-clean with 0 NaN/Inf and distinct non-degenerate pixels.
    for (std::uint32_t m = 1U; m < kGiDebugViewCount; ++m) {
      LiveViewGiStats st{};
      const auto imgDbg = runMode(static_cast<GiDebugView>(m), 1, &st);
      CHECK(st.debugView == static_cast<GiDebugView>(m));
      const auto all = region(imgDbg, kExt, 0, kExt.width, 0, kExt.height);
      CHECK(all.nonFinite == 0U);
      CHECK(meanAbsDiff(imgDbg, imgFinal) > 0.002);
    }

    // False-color GiDebugView auto-bypasses high scene EV (+7.085 EV Bistro Exterior), Bloom, Grading, Lens, and Fog
    // so final Rgba8Unorm diagnostic colors stay legible instead of clipping to solid white, while Off & HDR views keep EV.
    {
      struct FinalDebugSample {
        std::array<double, 3> rgb{0.0, 0.0, 0.0};
        bool falseColorGiDebug = false;
        bool hasBloom = false;
        bool hasFilmic = false;
        bool hasLens = false;
        bool hasLookLut = false;
        bool hasVolFog = false;
      };
      auto runFinalRgba8 = [&](GiDebugView dbg) -> FinalDebugSample {
        ViewEffectsSettings fx{};
        fx.diffuseGiMode = DiffuseGiMode::ProbeSurfel;
        fx.specularGiMode = SpecularGiMode::Hybrid;
        fx.giQualityTier = GiQualityTier::High;
        fx.giDebugView = dbg;
        fx.blackSkyBackground = true;
        fx.exposureCompensationEv = 7.085f;
        fx.bloom = {.strength = 0.25f, .threshold = 0.8f};
        fx.colorGrading.exposureBiasEv = 1.5f;
        fx.lens.vignetteIntensity = 0.4f;
        fx.volumetricFog.enabled = true;
        fx.volumetricFog.density = 0.02f;

        auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
            .extent = kExt, .targetFormat = Format::Rgba8Unorm, .renderPathRequest = RenderPath::Deferred,
            .camera = camState, .effects = fx, .hasEnvironment = true, .hasDirectionalLight = true,
            .drawItems = cornellDraws, .sceneGeneration = 1U, .cameraIdentity = 1, .enableDeferredPath = true,
            .diffuseGiSurfaceCache = &upload, .diffuseGiFarFieldLighting = ffLight});
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        const std::size_t rbBytes = std::size_t{kExt.width} * kExt.height * 4U;
        auto rb = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = rbBytes});
        REQUIRE((target.isOk() && cmd.isOk() && rb.isOk()));
        static_cast<void>(pipeline.recordLiveView(view, prep, *cmd.value(), *target.value(), LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(), .outputTransformPipeline = *outPipePtr,
            .drawItems = cornellDraws, .shadowCasterDrawItems = {}, .environmentLighting = &envLight,
            .finalColorState = ResourceState::TransferSource, .exposureCompensationEv = 7.085f,
            .blackSkyBackground = true}));
        cmd.value()->copyRenderTargetToBuffer(*target.value(), *rb.value());
        REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
        pipeline.commitLiveView(view, prep, true);

        const auto* bytes = static_cast<const std::uint8_t*>(rb.value()->mappedData());
        std::array<double, 3> mean{0.0, 0.0, 0.0};
        std::size_t n = 0U;
        for (std::uint32_t y = 42; y < 88; ++y) {
          for (std::uint32_t x = 56; x < 104; ++x) {
            const std::size_t o = (std::size_t{y} * kExt.width + x) * 4U;
            mean[0] += bytes[o + 0] / 255.0;
            mean[1] += bytes[o + 1] / 255.0;
            mean[2] += bytes[o + 2] / 255.0;
            ++n;
          }
        }
        return FinalDebugSample{
            .rgb = {mean[0] / double(n), mean[1] / double(n), mean[2] / double(n)},
            .falseColorGiDebug = prep.falseColorGiDebug,
            .hasBloom = prep.bloom.has_value(),
            .hasFilmic = prep.filmicOutput.has_value(),
            .hasLens = prep.lens.has_value(),
            .hasLookLut = prep.lookLut.has_value(),
            .hasVolFog = prep.volumetricFog.has_value(),
        };
      };

      const auto cascade = runFinalRgba8(GiDebugView::CascadeCoverage);
      CHECK(cascade.falseColorGiDebug);
      CHECK_FALSE(cascade.hasBloom);
      CHECK_FALSE(cascade.hasFilmic);
      CHECK_FALSE(cascade.hasLens);
      CHECK_FALSE(cascade.hasLookLut);
      CHECK_FALSE(cascade.hasVolFog);
      // Back wall is Surfel-covered (cyan): unclipped at 0 EV (G & B high, R low), NOT white-clipped by +7.085 EV.
      CHECK(cascade.rgb[0] < 0.35);
      CHECK(cascade.rgb[1] > cascade.rgb[0] + 0.30);
      CHECK(cascade.rgb[2] > cascade.rgb[0] + 0.30);

      const auto hdrGi = runFinalRgba8(GiDebugView::DiffuseGiOnly);
      CHECK_FALSE(hdrGi.falseColorGiDebug);

      const auto off = runFinalRgba8(GiDebugView::Off);
      CHECK_FALSE(off.falseColorGiDebug);
      CHECK(off.hasLens);
      CHECK(off.rgb[0] > 0.70);  // Original +7.085 EV scene exposure restored cleanly on exit.
    }

    pipeline.retireView(view);
  }

  // 5. Mobile Forward Low (mobileLocal64 + 64x64 FarField < 3.0 MiB): 48 m Far-Field sky-leak crush & Forward debug views.
  {
    Mesh farFloor = makeQuad(gpu, {-28.0, 0.0, -58.0}, {-28.0, 0.0, -38.0}, {28.0, 0.0, -38.0}, {28.0, 0.0, -58.0},
                             {0, 1, 0}, {1, 0, 0});
    std::vector<DrawItem> farDraws = {{.mesh = &farFloor, .material = &whiteIblMat, .objectToWorld = idMat}};
    const CornellCamera farCam{{0.0, 12.0, -30.0}, {0.0, 0.0, -48.0}, {0, 1, 0}, 1.04719755, 0.05, 200.0};
    const auto vM = farCam.viewMatrix(), pM = farCam.projectionMatrix(aspect);
    const std::array<float, 16> camW{vM[0], vM[4], vM[8], 0, vM[1], vM[5], vM[9], 0, vM[2], vM[6], vM[10], 0,
                                     float(farCam.eye.x), float(farCam.eye.y), float(farCam.eye.z), 1};
    const ViewCameraState camState{vM, pM, camW, {float(farCam.eye.x), float(farCam.eye.y), float(farCam.eye.z)}};
    writeCam(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), farCam, aspect, false, {0.10f, 0.20f, 8.0f});

    auto mobUp = buildCache(WorldProbeGridConfig::mobileLocal64(), roomSlabs, 2U, 1U);
    ffData->sceneGeneration = 2U;
    mobUp.farField = ffData;

    SceneRenderView fwdView;
    pipeline.ensureLiveAttachments(fwdView, kExt, false, RenderPath::Forward, false);
    auto runFwd = [&](DiffuseGiMode mode, GiDebugView dbg, const SceneSurfaceCacheUpload* up, int frames,
                      LiveViewGiStats* outStats = nullptr) {
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = mode;
      fx.giQualityTier = (mode == DiffuseGiMode::Legacy) ? GiQualityTier::Off : GiQualityTier::Low;
      fx.giDebugView = dbg;
      fx.blackSkyBackground = false;
      for (int f = 0; f < frames; ++f) {
        auto prep = pipeline.prepareLiveView(fwdView, LiveViewPrepareInput{
            .extent = kExt, .targetFormat = Format::Rgba8Unorm, .renderPathRequest = RenderPath::Forward,
            .camera = camState, .effects = fx, .hasEnvironment = true, .hasDirectionalLight = false,
            .drawItems = farDraws, .materialsAddedThisFrame = (f == 0), .sceneGeneration = 2U, .cameraIdentity = 1,
            .enableDeferredPath = false, .diffuseGiSurfaceCache = up, .diffuseGiFarFieldLighting = ffLight});
        REQUIRE_FALSE(prep.deferredActive);
        if (outStats != nullptr) *outStats = prep.giStats;
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        REQUIRE((target.isOk() && cmd.isOk()));
        static_cast<void>(pipeline.recordLiveView(fwdView, prep, *cmd.value(), *target.value(), LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(), .outputTransformPipeline = *outPipePtr,
            .drawItems = farDraws, .shadowCasterDrawItems = {}, .environmentLighting = &envLight,
            .finalColorState = ResourceState::TransferSource, .blackSkyBackground = false}));
        REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
        pipeline.commitLiveView(fwdView, prep, true);
      }
      return readHdr(gpu, *rbPipe.value(), *fwdView.hdrColorTarget, *matSamp.value(), kExt);
    };

    const auto imgOff = runFwd(DiffuseGiMode::Legacy, GiDebugView::Off, nullptr, 1);
    LiveViewGiStats mobStats{};
    const auto imgMob = runFwd(DiffuseGiMode::ProbeWorld, GiDebugView::Off, &mobUp, 4, &mobStats);
    CHECK_FALSE(mobStats.deferredActive);
    CHECK((mobStats.activeFlags & (1U << 5U)) != 0U);
    CHECK((mobStats.activeFlags & (1U << 2U)) != 0U);
    CHECK(mobStats.diffuseGiVramBytes > 0U);
    CHECK(mobStats.diffuseGiVramBytes <= maxMobDiff);
    CHECK(mobStats.specularGiVramBytes == 0U);

    const auto offLeft = region(imgOff, kExt, 26, 62, 58, 70);
    const auto mobCave = region(imgMob, kExt, 26, 62, 58, 70);
    const auto mobOpen = region(imgMob, kExt, 98, 134, 58, 70);
    CHECK((mobCave.nonFinite == 0U && mobOpen.nonFinite == 0U));
    CHECK(mobCave.b < offLeft.b * maxCaveVsOff);
    CHECK(mobCave.b < mobOpen.b * maxCaveVsOpen);
    CHECK(mobOpen.b > offLeft.b * minOpenVsOff);
    CHECK(mobCave.r > mobCave.b * minWarmRatio);

    // Forward mobileLocal64 debug views (1, 2, 5, 6) render distinctly with 0 NaN/Inf.
    for (GiDebugView v : {GiDebugView::DiffuseGiOnly, GiDebugView::WorldWeight,
                          GiDebugView::CascadeCoverage, GiDebugView::FarFieldSkyVis}) {
      const auto imgDbg = runFwd(DiffuseGiMode::ProbeWorld, v, &mobUp, 1);
      const auto st = region(imgDbg, kExt, 26, 134, 58, 70);
      CHECK(st.nonFinite == 0U);
      CHECK(meanAbsDiff(imgDbg, imgMob) > 0.002);
    }

    pipeline.retireView(fwdView);
  }

  pipeline.shutdown();
  REQUIRE(gpu.waitIdle().isOk());
}
