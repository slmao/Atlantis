// Spec 0336 / ADR 0370: Real Vulkan GPU + Fatal-VVL verification for Wave 14B:
//   - R1: Double-sided Mask foliage back-face WorldProbe GI transmission, uniform furnace (< 2%), Legacy parity
//   - R2: Volumetric height-fog WorldProbe GI in-scattering (indoor sky-leak suppression, colored bounce, open-sky preservation)
//   - R3: All 6 VFX WorldProbe GI fragment variants (sprite, soft, ribbon, soft ribbon, 3D mesh, GPU compute particle)

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/environment_lighting.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/renderer/vfx_particles.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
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
#include <optional>
#include <span>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using namespace atlantis::renderer;
using namespace atlantis::rhi;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 14816;
constexpr float kPi = 3.14159265f;

struct PbrVertex {
  float pos[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(PbrVertex) == 48);

[[nodiscard]] VertexInputLayout pbrNormalMapLayout() {
  return {sizeof(PbrVertex),
          {{0, offsetof(PbrVertex, pos), VertexAttributeFormat::Float3},
           {1, offsetof(PbrVertex, uv), VertexAttributeFormat::Float2},
           {2, offsetof(PbrVertex, normal), VertexAttributeFormat::Float3},
           {3, offsetof(PbrVertex, tangent), VertexAttributeFormat::Float4}}};
}

[[nodiscard]] VertexInputLayout pbrNoNormalLayout() {
  return {sizeof(PbrVertex),
          {{0, offsetof(PbrVertex, pos), VertexAttributeFormat::Float3},
           {1, offsetof(PbrVertex, uv), VertexAttributeFormat::Float2},
           {2, offsetof(PbrVertex, normal), VertexAttributeFormat::Float3}}};
}

[[nodiscard]] VertexInputLayout shadowPosLayout() {
  return {sizeof(PbrVertex), {{0, offsetof(PbrVertex, pos), VertexAttributeFormat::Float3}}};
}

[[nodiscard]] VertexInputLayout fullscreenLayout() {
  return {sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
}

[[nodiscard]] std::vector<std::uint32_t> readSpirv(const std::filesystem::path& path) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  REQUIRE(in.is_open());
  const auto bytes = in.tellg();
  REQUIRE((bytes > 0 && (bytes % 4) == 0));
  in.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4U);
  REQUIRE(in.read(reinterpret_cast<char*>(words.data()), bytes).good());
  return words;
}

[[nodiscard]] std::array<float, 16> makeIdentity() {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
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

struct CameraRig {
  std::array<float, 16> view{};
  std::array<float, 16> world{};
  std::array<float, 3> position{};
};

[[nodiscard]] CameraRig makeLookAt(std::array<float, 3> eye, std::array<float, 3> target, std::array<float, 3> up) {
  auto sub = [](std::array<float, 3> a, std::array<float, 3> b) -> std::array<float, 3> {
    return {a[0] - b[0], a[1] - b[1], a[2] - b[2]};
  };
  auto cross = [](std::array<float, 3> a, std::array<float, 3> b) -> std::array<float, 3> {
    return {a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
  };
  auto dot = [](std::array<float, 3> a, std::array<float, 3> b) -> float {
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
  };
  auto norm = [&](std::array<float, 3> v) -> std::array<float, 3> {
    const float inv = 1.0f / std::sqrt(dot(v, v));
    return {v[0] * inv, v[1] * inv, v[2] * inv};
  };
  const auto f = norm(sub(target, eye));
  const auto s = norm(cross(f, up));
  const auto u = cross(s, f);
  return {
      .view = {s[0], u[0], -f[0], 0.0f, s[1], u[1], -f[1], 0.0f, s[2], u[2], -f[2], 0.0f,
               -dot(s, eye), -dot(u, eye), dot(f, eye), 1.0f},
      .world = {s[0], s[1], s[2], 0.0f, u[0], u[1], u[2], 0.0f, -f[0], -f[1], -f[2], 0.0f,
                eye[0], eye[1], eye[2], 1.0f},
      .position = eye,
  };
}

[[nodiscard]] Mesh makeVerticalQuadZ(Device& device, float minX, float maxX, float minY, float maxY, float z) {
  const std::array<PbrVertex, 4> verts{{
      {{minX, minY, z}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, minY, z}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, maxY, z}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{minX, maxY, z}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(indices), .indexType = IndexType::Uint16});
  REQUIRE((vb.isOk() && ib.isOk()));
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  std::memcpy(ib.value()->mappedData(), indices.data(), sizeof(indices));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6U,
              {(minX + maxX) * 0.5f, (minY + maxY) * 0.5f, z},
              MeshLocalBounds{{minX, minY, z}, {maxX, maxY, z}});
}

[[nodiscard]] std::unique_ptr<SampledTexture> uploadTexture1x1(Device& device, SampledTextureFormat fmt,
                                                               std::array<std::uint8_t, 4> px) {
  auto tex = device.createSampledTexture({.extent = {1, 1}, .format = fmt, .mipLevelCount = 1});
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 4U});
  auto cmd = device.createCommandList();
  REQUIRE((tex.isOk() && staging.isOk() && cmd.isOk()));
  std::memcpy(staging.value()->mappedData(), px.data(), 4U);
  atlantis::render_graph::RenderGraphBuilder g;
  const auto r = g.declareResource("tex");
  const auto p = g.declarePass("upload_tex");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) { c.copyBufferToTexture(*staging.value(), *tex.value()); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .sampledTexture = tex.value().get(),
                                    .finalState = ResourceState::ShaderRead}},
                                  *cmd.value());
  REQUIRE((device.submitCompute(std::move(cmd.value())).isOk() && device.waitIdle().isOk()));
  return std::move(tex.value());
}

[[nodiscard]] std::unique_ptr<SampledTexture> uploadSolidCube(Device& device, std::array<std::uint8_t, 4> px) {
  auto tex = device.createSampledTexture({.extent = {1, 1},
                                          .format = SampledTextureFormat::Rgba8Unorm,
                                          .dimension = SampledTextureDimension::TextureCube,
                                          .mipLevelCount = 1});
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 24U});
  auto cmd = device.createCommandList();
  REQUIRE((tex.isOk() && staging.isOk() && cmd.isOk()));
  auto* dst = static_cast<std::uint8_t*>(staging.value()->mappedData());
  for (std::size_t layer = 0; layer < 6U; ++layer) std::memcpy(dst + layer * 4U, px.data(), 4U);
  atlantis::render_graph::RenderGraphBuilder g;
  const auto r = g.declareResource("cube");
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
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .sampledTexture = tex.value().get(),
                                    .finalState = ResourceState::ShaderRead}},
                                  *cmd.value());
  REQUIRE((device.submitCompute(std::move(cmd.value())).isOk() && device.waitIdle().isOk()));
  return std::move(tex.value());
}

[[nodiscard]] std::vector<std::uint8_t> readbackTarget(Device& device, RenderTarget& target, Extent2D extent) {
  const std::size_t bytes = std::size_t{extent.width} * extent.height * 4U;
  auto rb = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = device.createCommandList();
  REQUIRE((rb.isOk() && cmd.isOk()));
  atlantis::render_graph::RenderGraphBuilder g;
  const auto r = g.declareResource("src");
  const auto p = g.declarePass("copy");
  g.writes(p, r, ResourceState::TransferSource);
  g.setExecute(p, [&](CommandList& c) { c.copyRenderTargetToBuffer(target, *rb.value()); });
  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .target = &target,
                                    .incomingState = ResourceState::TransferSource}},
                                  *cmd.value());
  REQUIRE((device.submit(std::move(cmd.value()), target).isOk() && device.waitIdle().isOk()));
  std::vector<std::uint8_t> out(bytes);
  std::memcpy(out.data(), rb.value()->mappedData(), bytes);
  return out;
}

[[nodiscard]] std::vector<std::array<float, 4>> readbackHdrLinear(Device& device, ComputePipeline& readbackPipe,
                                                                  HdrColorTarget& hdr, Sampler& sampler,
                                                                  Extent2D extent) {
  const std::size_t count = std::size_t{extent.width} * extent.height;
  const std::size_t bytes = count * 4U * sizeof(float);
  auto gpuOut = device.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                     .sizeBytes = bytes,
                                     .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto readback = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = device.createCommandList();
  REQUIRE((gpuOut.isOk() && readback.isOk() && cmd.isOk()));
  atlantis::render_graph::RenderGraphBuilder g;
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
  atlantis::render_graph::execute(compiled.value(),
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

[[nodiscard]] std::array<float, 3> hdrRegionMean(const std::vector<std::array<float, 4>>& img, Extent2D ext,
                                                 int x0, int y0, int x1, int y1) {
  double r = 0.0, g = 0.0, b = 0.0;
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

struct FogParams {
  std::array<float, 3> color{0.0f, 0.0f, 0.0f};
  float density = 0.0f;
  float height = 0.0f;
  float heightFalloff = 0.0f;
  float maxOpacity = 1.0f;
  float pad = 0.0f;
};
static_assert(sizeof(FogParams) == 32);

void writeCameraWithShAndFog(Buffer& cameraBuf, const CameraRig& cam, const std::array<float, 16>& proj,
                             std::array<float, 3> uniformSkyRadiance, FogParams fog = {}) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  std::memcpy(dst + 0, cam.view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  std::memcpy(dst + 2224, cam.position.data(), 12);
  constexpr float kY00 = 0.282095f;
  const std::array<float, 4> sh0{uniformSkyRadiance[0] * kPi / kY00, uniformSkyRadiance[1] * kPi / kY00,
                                 uniformSkyRadiance[2] * kPi / kY00, 0.0f};
  std::memcpy(dst + 2240, sh0.data(), sizeof(sh0));
  std::memcpy(dst + 2512, &fog, sizeof(fog));
}

struct RoomSlab {
  std::array<float, 3> bmin{};
  std::array<float, 3> bmax{};
  std::array<float, 3> normal{0, 1, 0};
  std::array<float, 3> albedo{0.5f, 0.5f, 0.5f};
  std::array<float, 3> emissive{0.0f, 0.0f, 0.0f};
  std::uint8_t flags = 0U;
};

[[nodiscard]] std::uint32_t packOctN16(std::array<float, 3> n) {
  const float s = std::abs(n[0]) + std::abs(n[1]) + std::abs(n[2]);
  if (s <= 1e-6f) return 0U;
  float x = n[0] / s, y = n[1] / s, z = n[2] / s;
  if (z < 0.0f) {
    const float ox = (1.0f - std::abs(y)) * (x >= 0.0f ? 1.0f : -1.0f);
    const float oy = (1.0f - std::abs(x)) * (y >= 0.0f ? 1.0f : -1.0f);
    x = ox;
    y = oy;
  }
  const auto q = [](float v) -> std::uint32_t {
    return static_cast<std::uint32_t>(std::clamp(std::lround((v * 0.5f + 0.5f) * 65535.0f), 0L, 65535L));
  };
  return q(x) | (q(y) << 16U);
}

[[nodiscard]] std::uint32_t packRgb8F(std::array<float, 3> rgb, std::uint8_t flags) {
  const auto q = [](float v) -> std::uint32_t {
    return static_cast<std::uint32_t>(std::clamp(std::lround(v * 255.0f), 0L, 255L));
  };
  return q(rgb[0]) | (q(rgb[1]) << 8U) | (q(rgb[2]) << 16U) | (std::uint32_t{flags} << 24U);
}

[[nodiscard]] std::uint32_t packRgb9e5(std::array<float, 3> rgb) {
  const float r = std::clamp(rgb[0], 0.0f, 65408.0f);
  const float g = std::clamp(rgb[1], 0.0f, 65408.0f);
  const float b = std::clamp(rgb[2], 0.0f, 65408.0f);
  const float m = std::max({r, g, b});
  if (m <= 1e-7f) return 0U;
  int e = std::clamp(std::max(-16, static_cast<int>(std::floor(std::log2(m)))) + 16, 0, 31);
  float denom = std::exp2(static_cast<float>(e - 24));
  if (static_cast<int>(std::floor(m / denom + 0.5f)) == 512 && e < 31) {
    ++e;
    denom *= 2.0f;
  }
  const auto q = [&](float c) -> std::uint32_t {
    return std::min<std::uint32_t>(static_cast<std::uint32_t>(std::floor(c / denom + 0.5f)), 511U);
  };
  return q(r) | (q(g) << 9U) | (q(b) << 18U) | (static_cast<std::uint32_t>(e) << 27U);
}

[[nodiscard]] SceneSurfaceCacheUpload buildRoomCache(const WorldProbeGridConfig& cfg, std::span<const RoomSlab> slabs,
                                                     std::uint64_t sceneGen, std::uint64_t rev) {
  SceneSurfaceCacheUpload up{};
  up.config = cfg;
  up.sceneGeneration = sceneGen;
  up.uploadRevision = rev;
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
        if ((up.bomWords[col * wpc + (z >> 5U)] & (1U << (z & 31U))) == 0U) continue;
        const auto& s = slabs[slabAt[(std::size_t(y) * n + x) * n + z]];
        up.surfaceStatic.push_back(SurfaceVoxelStaticGpu{
            .octNormal = packOctN16(s.normal),
            .albedoAndFlags = packRgb8F(s.albedo, s.flags),
            .emissiveRgb9e5 = packRgb9e5(s.emissive),
            .packedVoxelCoord = (x & 0xFFU) | ((y & 0xFFU) << 8U) | ((z & 0xFFU) << 16U),
        });
        ++running;
      }
    }
  }
  REQUIRE(running <= cfg.maxSurfaceRecords);

  up.axes.resize(16U);
  const float fn = static_cast<float>(n);
  const float goldenAngle = kPi * (3.0f - std::sqrt(5.0f));
  for (std::uint32_t i = 0; i < 16U; ++i) {
    const float z = (static_cast<float>(i) + 0.5f) / 16.0f;
    const float r = std::sqrt(std::max(0.0f, 1.0f - z * z));
    const float phi = static_cast<float>(i) * goldenAngle;
    const std::array<float, 3> w{r * std::cos(phi), z, r * std::sin(phi)};
    const std::array<float, 3> upAxis = (std::abs(w[1]) < 0.9f) ? std::array<float, 3>{0, 1, 0} : std::array<float, 3>{1, 0, 0};
    auto cross = [](std::array<float, 3> a, std::array<float, 3> b) {
      return std::array<float, 3>{a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
    };
    auto norm = [](std::array<float, 3> v) {
      const float l = std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
      return std::array<float, 3>{v[0] / l, v[1] / l, v[2] / l};
    };
    const auto u = norm(cross(upAxis, w));
    const auto v = norm(cross(w, u));
    auto projHalf = [&](std::array<float, 3> d) {
      return std::abs(d[0]) * he[0] + std::abs(d[1]) * he[1] + std::abs(d[2]) * he[2];
    };
    up.axes[i] = RomaAxisGpu{
        .uAndDu = {u[0], u[1], u[2], 2.0f * projHalf(u) / fn},
        .vAndDv = {v[0], v[1], v[2], 2.0f * projHalf(v) / fn},
        .wAndDw = {w[0], w[1], w[2], 2.0f * projHalf(w) / fn},
        .centerAndHalf = {cfg.volumeCenter[0], cfg.volumeCenter[1], cfg.volumeCenter[2], std::max({he[0], he[1], he[2]})},
    };
  }
  up.initialSlots.resize(cfg.totalSlots());
  for (std::uint32_t gz = 0; gz < cfg.gridDims[2]; ++gz) {
    for (std::uint32_t gy = 0; gy < cfg.gridDims[1]; ++gy) {
      for (std::uint32_t gx = 0; gx < cfg.gridDims[0]; ++gx) {
        const std::uint32_t idx = gx + cfg.gridDims[0] * (gy + cfg.gridDims[1] * gz);
        up.initialSlots[idx].posAndFlags = {
            cfg.gridOrigin[0] + float(gx) * cfg.spacing,
            cfg.gridOrigin[1] + float(gy) * cfg.spacing,
            cfg.gridOrigin[2] + float(gz) * cfg.spacing,
            std::bit_cast<float>(1U),
        };
      }
    }
  }
  return up;
}

}  // namespace

TEST_CASE("Spec 0336: Foliage back-face GI transmission, volumetric height fog GI, and VFX WorldProbe GI",
          "[vulkan_backend][gpu][diffuse_gi][vfx_particle][foliage_vfx_fog_gi]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto devRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Spec 0336 Foliage VFX Fog GI GPU Test", .enableValidationLayers = true});
  REQUIRE(devRes.isOk());
  Device& gpu = *devRes.value();

  RenderPipelineShaderSet shaders{};
  for (const auto& e : manifest.entries) {
    shaders.artifacts[e.id] = {manifest.rootDirectory / e.vertexSpirv, manifest.rootDirectory / e.fragmentSpirv};
  }
  for (const auto& c : manifest.computeEntries) {
    shaders.computeArtifacts[c.id] = manifest.rootDirectory / c.computeSpirv;
  }
  const auto loadPair = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpirv(*manifest.resolveVertexSpirv(id)), readSpirv(*manifest.resolveFragmentSpirv(id))};
  };
  shaders.pbrDirectLit = loadPair("pbr_direct_lit", pbrNoNormalLayout());
  shaders.pbrIbl = loadPair("pbr_ibl", pbrNoNormalLayout());
  shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", pbrNormalMapLayout());
  shaders.pbrIblNormalMap = loadPair("pbr_ibl_normal_map", pbrNormalMapLayout());
  shaders.shadowCast = loadPair("shadow_cast", shadowPosLayout());
  shaders.outputTransformUnorm = loadPair("output_transform_unorm", fullscreenLayout());
  shaders.outputTransformSrgb = loadPair("output_transform_srgb", fullscreenLayout());
  shaders.cameraUniformBufferBytes = kCameraUniformBytes;

  auto pipeRes = SceneRenderPipeline::create(gpu, shaders, false);
  REQUIRE(pipeRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  Pipeline* outPipePtr = outPipe.get();
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  const auto readbackSpv =
      readSpirv(std::filesystem::path(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR) / "hdr_linear_readback.comp.spv");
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
  const auto proj = makePerspective(1.04719755f, float(kExt.width) / float(kExt.height), 0.1f, 40.0f);

  auto whiteTex = uploadTexture1x1(gpu, SampledTextureFormat::Rgba8Srgb, {255, 255, 255, 255});
  auto flatNormalTex = uploadTexture1x1(gpu, SampledTextureFormat::Rgba8Unorm, {128, 128, 255, 255});
  auto dfgTex = uploadTexture1x1(gpu, SampledTextureFormat::Rgba8Unorm, {250, 5, 0, 255});
  auto blueCube = uploadSolidCube(gpu, {13, 64, 255, 255});
  auto whiteCube = uploadSolidCube(gpu, {192, 192, 192, 255});
  auto nearestSamp = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  auto linearSamp = gpu.createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  REQUIRE((nearestSamp.isOk() && linearSamp.isOk()));
  const EnvironmentLighting blueEnv{*blueCube, *linearSamp.value(), *dfgTex, *linearSamp.value()};
  const EnvironmentLighting whiteEnv{*whiteCube, *linearSamp.value(), *dfgTex, *linearSamp.value()};
  constexpr std::array<float, 3> kBlueSkyRad{13.0f / 255.0f, 64.0f / 255.0f, 1.0f};
  constexpr float kFurnaceL = 192.0f / 255.0f;
  constexpr std::array<float, 3> kWhiteSkyRad{kFurnaceL, kFurnaceL, kFurnaceL};

  auto makeOpaqueNormalMat = [&](std::array<float, 4> baseColor, bool withIbl, MaterialAlphaMode alphaMode,
                                 bool mirrorBackface) {
    const auto& blob = withIbl ? shaders.pbrIblNormalMap : shaders.pbrDirectLitNormalMap;
    auto p = gpu.createPipeline({
        .vertexShader = {blob.vertexSpirv.data(), blob.vertexSpirv.size()},
        .fragmentShader = {blob.fragmentSpirv.data(), blob.fragmentSpirv.size()},
        .vertexInputLayout = pbrNormalMapLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = withIbl ? 6U : 4U,
        .depthWriteEnabled = true,
        .colorBlendMode = ColorBlendMode::Disabled,
        .cullMode = mirrorBackface ? CullMode::None : CullMode::Back,
    });
    REQUIRE(p.isOk());
    return Material(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                    nearestSamp.value().get(), baseColor, 0.0f, 0.85f,
                    withIbl ? MaterialEnvironmentBinding::Ibl : MaterialEnvironmentBinding::None, flatNormalTex.get(),
                    0.0f, 0.0f, {0, 0, 0}, 0.0f, 0.0f, 0.0f, {0, 0, 0}, alphaMode,
                    alphaMode == MaterialAlphaMode::Mask ? 0.5f : 0.0f, whiteTex.get(), nullptr, nullptr,
                    mirrorBackface);
  };

  Material darkWallMat = makeOpaqueNormalMat({0.03f, 0.03f, 0.03f, 1.0f}, false, MaterialAlphaMode::Opaque, false);
  Material opaqueCardMat = makeOpaqueNormalMat({0.85f, 0.85f, 0.85f, 1.0f}, true, MaterialAlphaMode::Opaque, false);
  Material foliageCardMat = makeOpaqueNormalMat({0.85f, 0.85f, 0.85f, 1.0f}, true, MaterialAlphaMode::Mask, true);

  Mesh backWallMesh = makeVerticalQuadZ(gpu, -3.2f, 3.2f, -2.2f, 2.2f, -2.8f);
  Mesh leafCardMesh = makeVerticalQuadZ(gpu, -1.6f, 1.6f, -1.3f, 1.3f, 0.0f);
  const auto idMat = makeIdentity();

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = kExt, .format = Format::Rgba8Unorm});
  REQUIRE((camBuf.isOk() && offscreen.isOk()));

  // Build 3 room surface caches:
  // (a) Split dark-front / bright-red-back room separated at z=0 for foliage transmission test.
  // (b) Closed dark room for outdoor sky-fog suppression.
  // (c) Red-lit room & Green-lit room for fog bounce + VFX GI tests.
  const auto cfg = WorldProbeGridConfig::bistroLocal96();
  const std::array<RoomSlab, 7> splitBacklitSlabs{{
      {.bmin = {-3.2f, -2.2f, -3.2f}, .bmax = {3.2f, -1.95f, 3.2f}, .normal = {0, 1, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {-3.2f, 1.95f, -3.2f}, .bmax = {3.2f, 2.2f, 3.2f}, .normal = {0, -1, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {-2.95f, 2.0f, 3.2f}, .normal = {1, 0, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {2.95f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {-1, 0, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {-3.2f, -2.0f, 2.95f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {0, 0, -1}, .albedo = {0.03f, 0.03f, 0.03f}},
      // Opaque divider at z=0 keeps front chamber dark while back chamber (z < 0) glows bright red.
      {.bmin = {-3.2f, -2.0f, -0.18f}, .bmax = {3.2f, 2.0f, 0.18f}, .normal = {0, 0, 1}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, -2.85f}, .normal = {0, 0, 1},
       .albedo = {0.9f, 0.04f, 0.04f}, .emissive = {6.0f, 0.03f, 0.03f}, .flags = 1U},
  }};
  const std::array<RoomSlab, 6> darkRoomSlabs{{
      {.bmin = {-3.2f, -2.2f, -3.2f}, .bmax = {3.2f, -1.95f, 3.2f}, .normal = {0, 1, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {-3.2f, 1.95f, -3.2f}, .bmax = {3.2f, 2.2f, 3.2f}, .normal = {0, -1, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {-3.2f, -2.0f, 2.95f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {0, 0, -1}, .albedo = {0.03f, 0.03f, 0.03f}, .flags = 1U},
      {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {-2.95f, 2.0f, 3.2f}, .normal = {1, 0, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
      {.bmin = {2.95f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {-1, 0, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
  }};
  const auto makeColoredSlabs = [](std::array<float, 3> emissive) {
    return std::array<RoomSlab, 6>{{
        {.bmin = {-3.2f, -2.2f, -3.2f}, .bmax = {3.2f, -1.95f, 3.2f}, .normal = {0, 1, 0}, .albedo = {0.04f, 0.04f, 0.04f}},
        {.bmin = {-3.2f, 1.95f, -3.2f}, .bmax = {3.2f, 2.2f, 3.2f}, .normal = {0, -1, 0}, .albedo = {0.5f, 0.5f, 0.5f}, .emissive = emissive, .flags = 1U},
        {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.5f, 0.5f, 0.5f}, .emissive = emissive, .flags = 1U},
        {.bmin = {-3.2f, -2.0f, 2.95f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {0, 0, -1}, .albedo = {0.5f, 0.5f, 0.5f}, .emissive = emissive, .flags = 1U},
        {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {-2.95f, 2.0f, 3.2f}, .normal = {1, 0, 0}, .albedo = {0.5f, 0.5f, 0.5f}, .emissive = emissive, .flags = 1U},
        {.bmin = {2.95f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {-1, 0, 0}, .albedo = {0.5f, 0.5f, 0.5f}, .emissive = emissive, .flags = 1U},
    }};
  };
  const auto redRoomSlabs = makeColoredSlabs({4.5f, 0.03f, 0.03f});
  const auto greenRoomSlabs = makeColoredSlabs({0.03f, 4.5f, 0.03f});

  const auto cacheSplitBacklit = buildRoomCache(cfg, splitBacklitSlabs, 1U, 1U);
  const auto cacheDarkClosed = buildRoomCache(cfg, darkRoomSlabs, 2U, 2U);
  const auto cacheRedRoom = buildRoomCache(cfg, redRoomSlabs, 3U, 3U);
  const auto cacheGreenRoom = buildRoomCache(cfg, greenRoomSlabs, 4U, 4U);

  const CameraRig cam = makeLookAt({0.0f, 0.0f, 2.1f}, {0.0f, 0.0f, -2.5f}, {0.0f, 1.0f, 0.0f});
  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExt, false, RenderPath::Deferred, true);

  struct RunOut {
    std::vector<std::array<float, 4>> hdr;
    std::vector<std::uint8_t> rgba;
  };
  auto runCase = [&](const SceneSurfaceCacheUpload* cache, std::vector<DrawItem> draws, std::uint64_t sceneGen,
                     int frames, DiffuseGiMode diffMode, const EnvironmentLighting* env, std::array<float, 3> shRad,
                     FogParams fog = {}, const VfxRenderInput* vfxInput = nullptr,
                     float probeConstOverride = -1.0f) -> RunOut {
    std::vector<std::uint8_t> lastRgba;
    HdrColorTarget* lastFinalHdr = nullptr;
    const bool hasVfx = (vfxInput != nullptr && vfxInput->hasVisibleParticles());
    const bool needSampleableDepth = (vfxInput != nullptr && (vfxInput->hasSoftVfx() || vfxInput->hasGpuComputeVfx()));
    for (int f = 0; f < frames; ++f) {
      writeCameraWithShAndFog(*camBuf.value(), cam, proj, shRad, fog);
      ViewEffectsSettings fx{};
      fx.diffuseGiMode = diffMode;
      fx.specularGiMode = SpecularGiMode::Off;
      fx.blackSkyBackground = (env == nullptr);
      auto prep = pipeline.prepareLiveView(
          view, LiveViewPrepareInput{
                    .extent = kExt,
                    .targetFormat = Format::Rgba8Unorm,
                    .renderPathRequest = RenderPath::Deferred,
                    .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
                    .effects = fx,
                    .hasEnvironment = (env != nullptr),
                    .drawItems = draws,
                    .materialsAddedThisFrame = (f == 0),
                    .sceneGeneration = sceneGen,
                    .cameraIdentity = 1,
                    .enableDeferredPath = true,
                    .preserveSampleableDepth = needSampleableDepth,
                    .diffuseGiSurfaceCache = cache,
                    .hasVfxParticles = hasVfx,
                });
      REQUIRE(prep.deferredActive);
      if (probeConstOverride >= 0.0f && prep.deferredHasProbeWorldGi) {
        view.deferredLive.probeWorld.writeParams(
            view.deferredLive.probeWorld.makeSceneParams(env != nullptr, 0.0f, probeConstOverride));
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
              .vfxParticles = vfxInput,
          });
      lastFinalHdr = endStates.finalHdrColor;
      REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
      pipeline.commitLiveView(view, prep, true);
      if (f + 1 == frames) lastRgba = readbackTarget(gpu, *target.value(), kExt);
    }
    REQUIRE(lastFinalHdr != nullptr);
    return {.hdr = readbackHdrLinear(gpu, *rbPipe.value(), *lastFinalHdr, *view.deferredLive.sampler, kExt),
            .rgba = std::move(lastRgba)};
  };

  // =========================================================================
  // 1. R1 — Foliage Double-Sided Back-Face GI Transmission + Furnace + Legacy
  // =========================================================================
  {
    const std::vector<DrawItem> opaqueDraws{{.mesh = &leafCardMesh, .material = &opaqueCardMat, .objectToWorld = idMat}};
    const std::vector<DrawItem> foliageDraws{{.mesh = &leafCardMesh, .material = &foliageCardMat, .objectToWorld = idMat}};

    // 1a. Legacy parity: double-sided foliage (class 6) matches opaque (class 2) bit-identically on front face.
    const auto legOpaque = runCase(nullptr, opaqueDraws, 1U, 1, DiffuseGiMode::Legacy, &whiteEnv, kWhiteSkyRad);
    const auto legFoliage = runCase(nullptr, foliageDraws, 1U, 1, DiffuseGiMode::Legacy, &whiteEnv, kWhiteSkyRad);
    CHECK(legOpaque.rgba == legFoliage.rgba);

    // 1b. Split dark-front / bright-red-back room: double-sided foliage transmits warm red back-lit GI.
    const auto giOpaque = runCase(&cacheSplitBacklit, opaqueDraws, 1U, 4, DiffuseGiMode::ProbeSurfel, nullptr, {0, 0, 0});
    const auto giFoliage = runCase(&cacheSplitBacklit, foliageDraws, 1U, 4, DiffuseGiMode::ProbeSurfel, nullptr, {0, 0, 0});
    const auto opMean = hdrRegionMean(giOpaque.hdr, kExt, 60, 44, 100, 84);
    const auto folMean = hdrRegionMean(giFoliage.hdr, kExt, 60, 44, 100, 84);
    CHECK(folMean[0] > opMean[0] + 0.15f);
    CHECK(folMean[0] > folMean[1] * 2.5f);
    CHECK(folMean[0] > folMean[2] * 2.5f);

    // 1c. Uniform white furnace energy conservation (< 2% vs Legacy).
    const auto furnGi = runCase(&cacheDarkClosed, foliageDraws, 2U, 3, DiffuseGiMode::ProbeWorld,
                                &whiteEnv, kWhiteSkyRad, {}, nullptr, kFurnaceL);
    const auto fLeg = hdrRegionMean(legFoliage.hdr, kExt, 60, 44, 100, 84);
    const auto fGi = hdrRegionMean(furnGi.hdr, kExt, 60, 44, 100, 84);
    for (int c = 0; c < 3; ++c) {
      CHECK(fLeg[c] > 0.30f);
      CHECK(std::abs(fGi[c] - fLeg[c]) / fLeg[c] < 0.02f);
    }
  }

  // =========================================================================
  // 2. R2 — Volumetric Height Fog WorldProbe GI In-Scattering
  // =========================================================================
  {
    const std::vector<DrawItem> wallDraws{{.mesh = &backWallMesh, .material = &darkWallMat, .objectToWorld = idMat}};
    const FogParams indoorFog{.color = {0.85f, 0.85f, 0.95f}, .density = 0.55f, .height = 0.0f,
                              .heightFalloff = 0.0f, .maxOpacity = 0.90f};

    // 2a. Dark closed room under bright blue sky: ProbeWorld suppresses outdoor blue sky-fog leak.
    const auto fogLegSky = runCase(nullptr, wallDraws, 2U, 1, DiffuseGiMode::Legacy, &blueEnv, kBlueSkyRad, indoorFog);
    const auto fogGiDark = runCase(&cacheDarkClosed, wallDraws, 2U, 4, DiffuseGiMode::ProbeWorld, &blueEnv, kBlueSkyRad, indoorFog);
    const auto legSkyMean = hdrRegionMean(fogLegSky.hdr, kExt, 50, 40, 110, 88);
    const auto giDarkMean = hdrRegionMean(fogGiDark.hdr, kExt, 50, 40, 110, 88);
    CHECK(legSkyMean[2] > 0.55f);
    CHECK(giDarkMean[2] < legSkyMean[2] * 0.25f);

    // 2b. Black-sky red vs green rooms: volumetric fog inherits local GI bounce color.
    const FogParams neutralFog{.color = {0.9f, 0.9f, 0.9f}, .density = 0.55f, .height = 0.0f,
                               .heightFalloff = 0.0f, .maxOpacity = 0.90f};
    const auto fogRed = runCase(&cacheRedRoom, wallDraws, 3U, 4, DiffuseGiMode::ProbeWorld, nullptr, {0, 0, 0}, neutralFog);
    const auto fogGreen = runCase(&cacheGreenRoom, wallDraws, 4U, 4, DiffuseGiMode::ProbeWorld, nullptr, {0, 0, 0}, neutralFog);
    const auto redMean = hdrRegionMean(fogRed.hdr, kExt, 50, 40, 110, 88);
    const auto greenMean = hdrRegionMean(fogGreen.hdr, kExt, 50, 40, 110, 88);
    CHECK(redMean[0] > 0.25f);
    CHECK(redMean[0] > redMean[1] * 3.0f);
    CHECK(greenMean[1] > 0.25f);
    CHECK(greenMean[1] > greenMean[0] * 3.0f);

    // 2c. Open-sky preservation: uniform furnace (giRad == skyAmb) keeps authored fog.color (< 2%).
    const auto fogFurnLeg = runCase(nullptr, wallDraws, 2U, 1, DiffuseGiMode::Legacy, &whiteEnv, kWhiteSkyRad, indoorFog);
    const auto fogFurnGi = runCase(&cacheDarkClosed, wallDraws, 2U, 3, DiffuseGiMode::ProbeWorld,
                                   &whiteEnv, kWhiteSkyRad, indoorFog, nullptr, kFurnaceL);
    const auto ffLeg = hdrRegionMean(fogFurnLeg.hdr, kExt, 50, 40, 110, 88);
    const auto ffGi = hdrRegionMean(fogFurnGi.hdr, kExt, 50, 40, 110, 88);
    for (int c = 0; c < 3; ++c) {
      CHECK(std::abs(ffGi[c] - ffLeg[c]) / ffLeg[c] < 0.02f);
    }
  }

  // =========================================================================
  // 3. R3 — VFX Sprite, Soft, Ribbon, Soft Ribbon, 3D Mesh & GPU Particle GI
  // =========================================================================
  {
    const auto loadV = [&](const char* id) { return readSpirv(*manifest.resolveVertexSpirv(id)); };
    const auto loadF = [&](const char* id) { return readSpirv(*manifest.resolveFragmentSpirv(id)); };
    const auto makeVfxPipe = [&](const std::vector<std::uint32_t>& vs, const std::vector<std::uint32_t>& fs,
                                 const VertexInputLayout& layout, std::uint32_t pushBytes, std::uint32_t samplers,
                                 bool hasDepth, bool hasVertSsbo, std::uint32_t fragSsbos, CullMode cull) {
      auto p = gpu.createPipeline({
          .vertexShader = {vs.data(), vs.size()},
          .fragmentShader = {fs.data(), fs.size()},
          .vertexInputLayout = layout,
          .colorFormat = HdrFormat::Rgba16Float,
          .depthFormat = DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = pushBytes,
          .sampledTextureBindingCount = samplers,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = hasDepth,
          .depthWriteEnabled = false,
          .depthTestEnabled = hasDepth,
          .colorBlendMode = ColorBlendMode::PremultipliedAlpha,
          .cullMode = cull,
          .hasVertexStorageBuffer = hasVertSsbo,
          .fragmentStorageBufferCount = fragSsbos,
      });
      REQUIRE(p.isOk());
      return std::move(p.value());
    };

    const auto partVs = loadV("vfx_particle");
    const auto partFs = loadF("vfx_particle");
    const auto partGiFs = loadF("deferred/vfx_particle_gi");
    const auto softVs = loadV("vfx_particle_soft");
    const auto softFs = loadF("vfx_particle_soft");
    const auto softGiFs = loadF("deferred/vfx_particle_soft_gi");
    const auto ribVs = loadV("vfx_ribbon");
    const auto ribFs = loadF("vfx_ribbon");
    const auto ribGiFs = loadF("deferred/vfx_ribbon_gi");
    const auto ribSoftVs = loadV("vfx_ribbon_soft");
    const auto ribSoftFs = loadF("vfx_ribbon_soft");
    const auto ribSoftGiFs = loadF("deferred/vfx_ribbon_soft_gi");
    const auto meshVs = loadV("vfx_mesh");
    const auto meshFs = loadF("vfx_mesh");
    const auto meshGiFs = loadF("deferred/vfx_mesh_gi");
    const auto gpuVs = loadV("vfx_gpu_particle");
    const auto gpuFs = loadF("vfx_gpu_particle");
    const auto gpuGiFs = loadF("deferred/vfx_gpu_particle_gi");
    const auto copyVs = loadV("temporal_antialiasing/composite");
    const auto copyFs = loadF("temporal_antialiasing/composite");
    const auto simCs = readSpirv(*manifest.resolveComputeSpirv("vfx/gpu_sim"));

    auto partPipe = makeVfxPipe(partVs, partFs, vfxParticleVertexInputLayout(), sizeof(VfxParticlePushConstants), 1, true, false, 0, CullMode::None);
    auto partGiPipe = makeVfxPipe(partVs, partGiFs, vfxParticleVertexInputLayout(), sizeof(VfxParticlePushConstants), 1, true, false, 2, CullMode::None);
    auto softPipe = makeVfxPipe(softVs, softFs, vfxParticleVertexInputLayout(), sizeof(VfxParticlePushConstants), 2, false, false, 0, CullMode::None);
    auto softGiPipe = makeVfxPipe(softVs, softGiFs, vfxParticleVertexInputLayout(), sizeof(VfxParticlePushConstants), 2, false, false, 2, CullMode::None);
    auto ribPipe = makeVfxPipe(ribVs, ribFs, vfxRibbonVertexInputLayout(), sizeof(VfxRibbonPushConstants), 1, true, false, 0, CullMode::None);
    auto ribGiPipe = makeVfxPipe(ribVs, ribGiFs, vfxRibbonVertexInputLayout(), sizeof(VfxRibbonPushConstants), 1, true, false, 2, CullMode::None);
    auto ribSoftPipe = makeVfxPipe(ribSoftVs, ribSoftFs, vfxRibbonVertexInputLayout(), sizeof(VfxRibbonPushConstants), 2, false, false, 0, CullMode::None);
    auto ribSoftGiPipe = makeVfxPipe(ribSoftVs, ribSoftGiFs, vfxRibbonVertexInputLayout(), sizeof(VfxRibbonPushConstants), 2, false, false, 2, CullMode::None);
    auto meshPipe = makeVfxPipe(meshVs, meshFs, vfxMeshVertexInputLayout(), sizeof(VfxMeshPushConstants), 1, true, false, 0, CullMode::Back);
    auto meshGiPipe = makeVfxPipe(meshVs, meshGiFs, vfxMeshVertexInputLayout(), sizeof(VfxMeshPushConstants), 1, true, false, 2, CullMode::Back);
    auto gpuPipe = makeVfxPipe(gpuVs, gpuFs, vfxGpuParticleVertexInputLayout(), sizeof(VfxParticlePushConstants), 1, true, true, 0, CullMode::None);
    auto gpuGiPipe = makeVfxPipe(gpuVs, gpuGiFs, vfxGpuParticleVertexInputLayout(), sizeof(VfxParticlePushConstants), 1, true, true, 2, CullMode::None);

    const std::array<SpecializationConstant, 1> exactLoadSpec{SpecializationConstant{.constantId = 0, .value = 1U}};
    auto softCopyPipe = gpu.createPipeline({
        .vertexShader = {copyVs.data(), copyVs.size()},
        .fragmentShader = {copyFs.data(), copyFs.size()},
        .vertexInputLayout = fullscreenLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = 0,
        .sampledTextureBindingCount = 1,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .fragmentSpecializationConstants = exactLoadSpec,
    });
    auto gpuCopyPipe = gpu.createPipeline({
        .vertexShader = {copyVs.data(), copyVs.size()},
        .fragmentShader = {copyFs.data(), copyFs.size()},
        .vertexInputLayout = fullscreenLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 0,
        .sampledTextureBindingCount = 1,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = true,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .fragmentSpecializationConstants = exactLoadSpec,
    });
    const std::array<ComputeBindingDesc, 6> simBindings{{
        {.binding = 0, .type = ComputeDescriptorType::UniformBuffer},
        {.binding = 1, .type = ComputeDescriptorType::SampledTexture},
        {.binding = 2, .type = ComputeDescriptorType::StorageBuffer},
        {.binding = 3, .type = ComputeDescriptorType::StorageBuffer},
        {.binding = 4, .type = ComputeDescriptorType::StorageBuffer},
        {.binding = 5, .type = ComputeDescriptorType::StorageBuffer},
    }};
    auto simPipe = gpu.createComputePipeline({
        .computeShader = {simCs.data(), simCs.size()},
        .bindings = simBindings,
        .pushConstantSizeBytes = sizeof(VfxGpuSimPushConstants),
    });
    auto softHdr = gpu.createHdrColorTarget({.extent = kExt, .format = HdrFormat::Rgba16Float});
    auto gpuHdr = gpu.createHdrColorTarget({.extent = kExt, .format = HdrFormat::Rgba16Float});
    REQUIRE((softCopyPipe.isOk() && gpuCopyPipe.isOk() && simPipe.isOk() && softHdr.isOk() && gpuHdr.isOk()));

    const auto qv = vfxQuadVertices();
    const auto qi = vfxQuadIndices();
    auto quadVb = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(qv)});
    auto quadIb = gpu.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(qi), .indexType = IndexType::Uint16});
    auto instBuf = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(VfxParticleInstance)});
    REQUIRE((quadVb.isOk() && quadIb.isOk() && instBuf.isOk()));
    std::memcpy(quadVb.value()->mappedData(), qv.data(), sizeof(qv));
    std::memcpy(quadIb.value()->mappedData(), qi.data(), sizeof(qi));
    const VfxParticleInstance spriteInst{
        .centerWidth = {0.0f, 0.0f, -0.5f, 2.2f},
        .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 2.2f},
        .rgbAlpha = {1.0f, 1.0f, 1.0f, 1.0f},
        .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
        .nextUvAndParams = {0.0f, 0.0f, 0.0f, 0.25f},
    };
    std::memcpy(instBuf.value()->mappedData(), &spriteInst, sizeof(spriteInst));

    // Ribbon quad centered at (0, 0, -0.5).
    const std::array<VfxRibbonVertex, 4> ribVerts{{
        {.positionSoftFade = {-1.1f, -1.1f, -0.5f, 0.25f}, .rgbAlpha = {1, 1, 1, 1}, .uvPad = {0.0f, 0.5f, 0, 0}},
        {.positionSoftFade = {1.1f, -1.1f, -0.5f, 0.25f}, .rgbAlpha = {1, 1, 1, 1}, .uvPad = {1.0f, 0.5f, 0, 0}},
        {.positionSoftFade = {1.1f, 1.1f, -0.5f, 0.25f}, .rgbAlpha = {1, 1, 1, 1}, .uvPad = {1.0f, 0.5f, 0, 0}},
        {.positionSoftFade = {-1.1f, 1.1f, -0.5f, 0.25f}, .rgbAlpha = {1, 1, 1, 1}, .uvPad = {0.0f, 0.5f, 0, 0}},
    }};
    const std::array<std::uint32_t, 6> ribIdx{0, 1, 2, 0, 2, 3};
    auto ribVb = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(ribVerts)});
    auto ribIb = gpu.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(ribIdx), .indexType = IndexType::Uint32});
    REQUIRE((ribVb.isOk() && ribIb.isOk()));
    std::memcpy(ribVb.value()->mappedData(), ribVerts.data(), sizeof(ribVerts));
    std::memcpy(ribIb.value()->mappedData(), ribIdx.data(), sizeof(ribIdx));

    // 3D VFX Mesh facing +Z centered at (0, 0, -0.5).
    const std::array<VfxMeshVertex, 4> mVerts{{
        {{-0.6f, -0.6f, 0.0f}, {0.0f, 0.0f, 1.0f}, {0.0f, 1.0f}},
        {{0.6f, -0.6f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 1.0f}},
        {{0.6f, 0.6f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f}},
        {{-0.6f, 0.6f, 0.0f}, {0.0f, 0.0f, 1.0f}, {0.0f, 0.0f}},
    }};
    const std::array<std::uint16_t, 6> mIdx{0, 1, 2, 0, 2, 3};
    auto meshVb = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(mVerts)});
    auto meshIb = gpu.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(mIdx), .indexType = IndexType::Uint16});
    auto meshInstBuf = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(VfxMeshInstance)});
    REQUIRE((meshVb.isOk() && meshIb.isOk() && meshInstBuf.isOk()));
    std::memcpy(meshVb.value()->mappedData(), mVerts.data(), sizeof(mVerts));
    std::memcpy(meshIb.value()->mappedData(), mIdx.data(), sizeof(mIdx));
    const VfxMeshInstance meshInst{
        .posScale = {0.0f, 0.0f, -0.5f, 1.8f},
        .quatRot = {0.0f, 0.0f, 0.0f, 1.0f},
        .rgbAlpha = {1.0f, 1.0f, 1.0f, 1.0f},
        .meshScaleRim = {1.0f, 1.0f, 1.0f, 0.0f},
        .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
    };
    std::memcpy(meshInstBuf.value()->mappedData(), &meshInst, sizeof(meshInst));

    // GPU compute particle emitter spawning 1 stationary large white billboard at (0, 0, -0.5).
    auto gpuParamsBuf = gpu.createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = sizeof(VfxGpuEmitterParams)});
    auto gpuStateBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite, .sizeBytes = sizeof(VfxGpuParticleState),
                                         .memoryUsage = BufferMemoryUsage::DeviceLocal});
    auto gpuInstBuf = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite, .sizeBytes = sizeof(VfxParticleInstance),
                                        .memoryUsage = BufferMemoryUsage::DeviceLocal});
    auto gpuIndBuf = gpu.createBuffer({.purpose = BufferPurpose::IndirectStorage, .sizeBytes = sizeof(VfxDrawIndexedIndirectCommand),
                                       .memoryUsage = BufferMemoryUsage::DeviceLocal});
    auto gpuIndInitBuf = gpu.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = sizeof(VfxDrawIndexedIndirectCommand)});
    REQUIRE((gpuParamsBuf.isOk() && gpuStateBuf.isOk() && gpuInstBuf.isOk() && gpuIndBuf.isOk() && gpuIndInitBuf.isOk()));
    const VfxDrawIndexedIndirectCommand initCmd{};
    std::memcpy(gpuIndInitBuf.value()->mappedData(), &initCmd, sizeof(initCmd));
    VfxGpuEmitterParams gp{};
    gp.meta0 = {1U, 0U, 1U, 42U};
    gp.meta1 = {1U, 1U | 2U, 0U, (200U & 0xFFFFU) | (200U << 16U)};  // worldSpace + reset, 2.0s life
    gp.emitterPosScale = {0.0f, 0.0f, -0.5f, 1.0f};
    gp.emitterNormalAndDt = {0.0f, 1.0f, 0.0f, 0.016f};
    gp.tiltSizeRot = {0.0f, 2.2f, 2.2f, 0.0f};
    gp.stretchBuoyDragHdr = {0.0f, 0.0f, 0.0f, 1.0f};
    gp.baseColorRgba = {1.0f, 1.0f, 1.0f, 1.0f};
    gp.collisionAndFlip = {0.0f, 0.0f, 1.0f, 1.0f};
    gp.depthExtentAndFlipFps = {float(kExt.width), float(kExt.height), 0.0f, 0.0f};
    for (auto& s : gp.sizeLut) s = {1.0f, 1.0f, 1.0f, 1.0f};
    for (auto& c : gp.colorLut) c = {1.0f, 1.0f, 1.0f, 1.0f};
    std::memcpy(gpuParamsBuf.value()->mappedData(), &gp, sizeof(gp));

    const std::vector<DrawItem> wallDraws{{.mesh = &backWallMesh, .material = &darkWallMat, .objectToWorld = idMat}};

    auto checkRedGiVsLegacy = [&](const VfxRenderInput& vfxNoGi, const VfxRenderInput& vfxWithGi) {
      // Legacy ignores giPipeline and stays bit-identical.
      const auto legA = runCase(nullptr, wallDraws, 3U, 1, DiffuseGiMode::Legacy, nullptr, {0, 0, 0}, {}, &vfxNoGi);
      const auto legB = runCase(nullptr, wallDraws, 3U, 1, DiffuseGiMode::Legacy, nullptr, {0, 0, 0}, {}, &vfxWithGi);
      CHECK(legA.rgba == legB.rgba);
      const auto legMean = hdrRegionMean(legA.hdr, kExt, 64, 48, 96, 80);
      CHECK(legMean[0] <= legMean[2] * 1.15f);  // Cool neutral fallback under blackSky.

      // ProbeSurfel with GI pipeline picks up strong red bounce from the room's WorldProbes.
      const auto giRes = runCase(&cacheRedRoom, wallDraws, 3U, 4, DiffuseGiMode::ProbeSurfel, nullptr, {0, 0, 0}, {}, &vfxWithGi);
      const auto giMean = hdrRegionMean(giRes.hdr, kExt, 64, 48, 96, 80);
      CHECK(giMean[0] > 0.25f);
      CHECK(giMean[0] > giMean[1] * 3.0f);
      CHECK(giMean[0] > giMean[2] * 3.0f);
    };

    // 3a. Hard VFX Sprite (DeferredBlend).
    {
      const std::array<VfxBlendParticleRef, 1> refsNoGi{{{.sortDistanceSq = 6.0f, .instanceIndex = 0, .pipeline = partPipe.get(), .lightingInfluence = 1.0f}}};
      const std::array<VfxBlendParticleRef, 1> refsGi{{{.sortDistanceSq = 6.0f, .instanceIndex = 0, .pipeline = partPipe.get(), .giPipeline = partGiPipe.get(), .lightingInfluence = 1.0f}}};
      VfxRenderInput inNoGi{.blendPipeline = *partPipe, .additivePipeline = *partPipe, .defaultWhiteTexture = *whiteTex, .defaultSampler = *linearSamp.value(),
                            .quadVertexBuffer = *quadVb.value(), .quadIndexBuffer = *quadIb.value(), .instanceBuffer = *instBuf.value(), .blendParticles = refsNoGi};
      VfxRenderInput inGi = inNoGi;
      inGi.blendParticles = refsGi;
      inGi.blendGiPipeline = partGiPipe.get();
      checkRedGiVsLegacy(inNoGi, inGi);
    }

    // 3b. Soft Depth-Faded VFX Sprite (vfx_soft_particles).
    {
      const std::array<VfxBlendParticleRef, 1> refsNoGi{{{.sortDistanceSq = 6.0f, .instanceIndex = 0, .pipeline = softPipe.get(), .lightingInfluence = 1.0f}}};
      const std::array<VfxBlendParticleRef, 1> refsGi{{{.sortDistanceSq = 6.0f, .instanceIndex = 0, .pipeline = softPipe.get(), .giPipeline = softGiPipe.get(), .lightingInfluence = 1.0f}}};
      VfxRenderInput inNoGi{.blendPipeline = *partPipe, .additivePipeline = *partPipe, .defaultWhiteTexture = *whiteTex, .defaultSampler = *linearSamp.value(),
                            .quadVertexBuffer = *quadVb.value(), .quadIndexBuffer = *quadIb.value(), .instanceBuffer = *instBuf.value(),
                            .softHdrTarget = softHdr.value().get(), .softCopyPipeline = softCopyPipe.value().get(), .depthSampler = nearestSamp.value().get(),
                            .softBlendPipeline = softPipe.get(), .softAdditivePipeline = softPipe.get(), .softBlendParticles = refsNoGi};
      VfxRenderInput inGi = inNoGi;
      inGi.softBlendParticles = refsGi;
      inGi.softBlendGiPipeline = softGiPipe.get();
      checkRedGiVsLegacy(inNoGi, inGi);
    }

    // 3c. Hard & Soft VFX Ribbons.
    {
      const std::array<VfxRibbonBatch, 1> ribNoGi{{{.sortDistanceSq = 6.0f, .firstIndex = 0, .indexCount = 6, .premultipliedAlpha = true, .pipeline = ribPipe.get(), .lightingInfluence = 1.0f}}};
      const std::array<VfxRibbonBatch, 1> ribGi{{{.sortDistanceSq = 6.0f, .firstIndex = 0, .indexCount = 6, .premultipliedAlpha = true, .pipeline = ribPipe.get(), .giPipeline = ribGiPipe.get(), .lightingInfluence = 1.0f}}};
      VfxRenderInput inNoGi{.blendPipeline = *partPipe, .additivePipeline = *partPipe, .defaultWhiteTexture = *whiteTex, .defaultSampler = *linearSamp.value(),
                            .quadVertexBuffer = *quadVb.value(), .quadIndexBuffer = *quadIb.value(), .instanceBuffer = *instBuf.value(),
                            .ribbonVertexBuffer = ribVb.value().get(), .ribbonIndexBuffer = ribIb.value().get(), .blendRibbonBatches = ribNoGi};
      VfxRenderInput inGi = inNoGi;
      inGi.blendRibbonBatches = ribGi;
      checkRedGiVsLegacy(inNoGi, inGi);

      const std::array<VfxRibbonBatch, 1> sRibNoGi{{{.sortDistanceSq = 6.0f, .firstIndex = 0, .indexCount = 6, .premultipliedAlpha = true, .pipeline = ribSoftPipe.get(), .lightingInfluence = 1.0f}}};
      const std::array<VfxRibbonBatch, 1> sRibGi{{{.sortDistanceSq = 6.0f, .firstIndex = 0, .indexCount = 6, .premultipliedAlpha = true, .pipeline = ribSoftPipe.get(), .giPipeline = ribSoftGiPipe.get(), .lightingInfluence = 1.0f}}};
      VfxRenderInput sInNoGi{.blendPipeline = *partPipe, .additivePipeline = *partPipe, .defaultWhiteTexture = *whiteTex, .defaultSampler = *linearSamp.value(),
                             .quadVertexBuffer = *quadVb.value(), .quadIndexBuffer = *quadIb.value(), .instanceBuffer = *instBuf.value(),
                             .ribbonVertexBuffer = ribVb.value().get(), .ribbonIndexBuffer = ribIb.value().get(),
                             .softHdrTarget = softHdr.value().get(), .softCopyPipeline = softCopyPipe.value().get(), .depthSampler = nearestSamp.value().get(),
                             .softBlendPipeline = softPipe.get(), .softAdditivePipeline = softPipe.get(), .softBlendRibbonBatches = sRibNoGi};
      VfxRenderInput sInGi = sInNoGi;
      sInGi.softBlendRibbonBatches = sRibGi;
      checkRedGiVsLegacy(sInNoGi, sInGi);
    }

    // 3d. 3D VFX Mesh Particle (DeferredBlend).
    {
      const std::array<VfxMeshBatch, 1> mNoGi{{{.firstInstance = 0, .instanceCount = 1, .indexCount = 6, .premultipliedAlpha = true,
                                                .vertexBuffer = meshVb.value().get(), .indexBuffer = meshIb.value().get(),
                                                .pipeline = meshPipe.get(), .lightingInfluence = 1.0f}}};
      const std::array<VfxMeshBatch, 1> mGi{{{.firstInstance = 0, .instanceCount = 1, .indexCount = 6, .premultipliedAlpha = true,
                                              .vertexBuffer = meshVb.value().get(), .indexBuffer = meshIb.value().get(),
                                              .pipeline = meshPipe.get(), .giPipeline = meshGiPipe.get(), .lightingInfluence = 1.0f}}};
      VfxRenderInput inNoGi{.blendPipeline = *partPipe, .additivePipeline = *partPipe, .defaultWhiteTexture = *whiteTex, .defaultSampler = *linearSamp.value(),
                            .quadVertexBuffer = *quadVb.value(), .quadIndexBuffer = *quadIb.value(), .instanceBuffer = *instBuf.value(),
                            .meshInstanceBuffer = meshInstBuf.value().get(), .blendMeshBatches = mNoGi};
      VfxRenderInput inGi = inNoGi;
      inGi.blendMeshBatches = mGi;
      checkRedGiVsLegacy(inNoGi, inGi);
    }

    // 3e. GPU Compute Particle (vfx_gpu_sim + vfx_gpu_particles with b10/b11 Frag RO SSBOs).
    {
      const std::array<VfxGpuComputeBatch, 1> gNoGi{{{.emitterParamIndex = 0, .slotOffset = 0, .slotCapacity = 1, .resetSlots = true,
                                                      .premultipliedAlpha = true, .pipeline = gpuPipe.get(), .lightingInfluence = 1.0f}}};
      const std::array<VfxGpuComputeBatch, 1> gGi{{{.emitterParamIndex = 0, .slotOffset = 0, .slotCapacity = 1, .resetSlots = true,
                                                    .premultipliedAlpha = true, .pipeline = gpuPipe.get(), .giPipeline = gpuGiPipe.get(), .lightingInfluence = 1.0f}}};
      VfxRenderInput inNoGi{.blendPipeline = *partPipe, .additivePipeline = *partPipe, .defaultWhiteTexture = *whiteTex, .defaultSampler = *linearSamp.value(),
                            .quadVertexBuffer = *quadVb.value(), .quadIndexBuffer = *quadIb.value(), .instanceBuffer = *instBuf.value(),
                            .depthSampler = nearestSamp.value().get(), .gpuSimPipeline = simPipe.value().get(),
                            .gpuParamsBuffer = gpuParamsBuf.value().get(), .gpuStateBuffer = gpuStateBuf.value().get(),
                            .gpuInstanceBuffer = gpuInstBuf.value().get(), .gpuIndirectBuffer = gpuIndBuf.value().get(),
                            .gpuIndirectInitBuffer = gpuIndInitBuf.value().get(),
                            .gpuIndirectResetBytes = sizeof(VfxDrawIndexedIndirectCommand),
                            .gpuStateIncoming = ResourceState::Undefined, .gpuHdrTarget = gpuHdr.value().get(),
                            .gpuCopyPipeline = gpuCopyPipe.value().get(), .gpuBlendPipeline = gpuPipe.get(),
                            .gpuAdditivePipeline = gpuPipe.get(), .gpuBatches = gNoGi};
      VfxRenderInput inGi = inNoGi;
      inGi.gpuBatches = gGi;
      inGi.gpuBlendGiPipeline = gpuGiPipe.get();
      checkRedGiVsLegacy(inNoGi, inGi);
    }
  }

  // =========================================================================
  // 4. Spec 0365 / ADR 0398 R2 (Wave 19): Froxel Volumetric Fog Area Light BOM-DDA Beam Occlusion
  // =========================================================================
  {
    const std::array<RoomSlab, 7> baffleFogSlabs{{
        {.bmin = {-3.2f, -2.2f, -3.2f}, .bmax = {3.2f, -1.95f, 3.2f}, .normal = {0, 1, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
        {.bmin = {-3.2f, 1.95f, -3.2f}, .bmax = {3.2f, 2.2f, 3.2f}, .normal = {0, -1, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
        {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, -2.95f}, .normal = {0, 0, 1}, .albedo = {0.03f, 0.03f, 0.03f}},
        {.bmin = {-3.2f, -2.0f, 2.95f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {0, 0, -1}, .albedo = {0.03f, 0.03f, 0.03f}},
        {.bmin = {-3.2f, -2.0f, -3.2f}, .bmax = {-2.95f, 2.0f, 3.2f}, .normal = {1, 0, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
        {.bmin = {2.95f, -2.0f, -3.2f}, .bmax = {3.2f, 2.0f, 3.2f}, .normal = {-1, 0, 0}, .albedo = {0.03f, 0.03f, 0.03f}},
        {.bmin = {-0.25f, -2.0f, -2.9f}, .bmax = {0.25f, 2.0f, 1.8f}, .normal = {1, 0, 0}, .albedo = {0.03f, 0.03f, 0.03f}, .flags = 1U},
    }};
    const auto cacheBaffleFog = buildRoomCache(cfg, baffleFogSlabs, 5U, 5U);
    const std::array<AreaLightGpu, 1> rightFogArea{{
        AreaLightGpu{
            .centerAndHalfW = {1.8f, 0.0f, -0.5f, 0.60f},
            .rightAndHalfH = {0.0f, 0.0f, 1.0f, 0.60f},
            .upAndRange = {0.0f, 1.0f, 0.0f, 9.0f},
            .colorAndFlags = {0.05f, 12.0f, 24.0f,
                              std::bit_cast<float>(kAreaLightFlagAffectDirect | kAreaLightFlagTwoSided)},
        },
    }};
    std::vector<DrawItem> darkWallDraws{{.mesh = &backWallMesh, .material = &darkWallMat, .objectToWorld = idMat}};

    auto runVolFogArea = [&](const SceneSurfaceCacheUpload& cache, std::uint64_t sceneGen) {
      HdrColorTarget* lastFinalHdr = nullptr;
      for (int f = 0; f < 2; ++f) {
        writeCameraWithShAndFog(*camBuf.value(), cam, proj, {0.0f, 0.0f, 0.0f}, {});
        ViewEffectsSettings fx{};
        fx.diffuseGiMode = DiffuseGiMode::ProbeWorld;
        fx.specularGiMode = SpecularGiMode::Off;
        fx.blackSkyBackground = true;
        fx.volumetricFog.enabled = true;
        fx.volumetricFog.density = 0.22f;
        fx.volumetricFog.anisotropy = 0.15f;
        fx.volumetricFog.albedoRgb = {1.0f, 1.0f, 1.0f};
        fx.volumetricFog.heightFalloff = 0.0f;
        fx.volumetricFog.maxDistance = 12.0f;
        fx.volumetricFog.giContribution = 0.0f;
        fx.volumetricFog.sunScatteringScale = 0.0f;
        fx.volumetricFog.localLightScatteringScale = 1.0f;
        fx.volumetricFog.temporalBlend = 0.0f;  // Deterministic center-target BOM-DDA verification.
        auto prep = pipeline.prepareLiveView(
            view, LiveViewPrepareInput{
                      .extent = kExt,
                      .targetFormat = Format::Rgba8Unorm,
                      .renderPathRequest = RenderPath::Deferred,
                      .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
                      .effects = fx,
                      .hasEnvironment = false,
                      .drawItems = darkWallDraws,
                      .materialsAddedThisFrame = (f == 0),
                      .sceneGeneration = sceneGen,
                      .cameraIdentity = 1,
                      .enableDeferredPath = true,
                      .preserveSampleableDepth = true,
                      .diffuseGiSurfaceCache = &cache,
                      .diffuseGiAreaLights = rightFogArea,
                  });
        REQUIRE((prep.deferredActive && prep.deferredHasProbeWorldGi && prep.volumetricFog.has_value()));
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        REQUIRE((target.isOk() && cmd.isOk()));
        const auto endStates = pipeline.recordLiveView(
            view, prep, *cmd.value(), *target.value(),
            LiveViewRecordBindings{
                .cameraUniformBuffer = *camBuf.value(),
                .outputTransformPipeline = *outPipePtr,
                .drawItems = darkWallDraws,
                .shadowCasterDrawItems = darkWallDraws,
                .finalColorState = ResourceState::TransferSource,
                .blackSkyBackground = true,
            });
        lastFinalHdr = endStates.finalHdrColor;
        REQUIRE((gpu.submit(std::move(cmd.value()), *target.value()).isOk() && gpu.waitIdle().isOk()));
        pipeline.commitLiveView(view, prep, true);
      }
      REQUIRE(lastFinalHdr != nullptr);
      return readbackHdrLinear(gpu, *rbPipe.value(), *lastFinalHdr, *view.deferredLive.sampler, kExt);
    };

    const auto openFogHdr = runVolFogArea(cacheDarkClosed, 20U);
    const auto baffleFogHdr = runVolFogArea(cacheBaffleFog, 21U);
    for (const auto& px : baffleFogHdr) {
      REQUIRE((std::isfinite(px[0]) && std::isfinite(px[1]) && std::isfinite(px[2])));
    }
    const auto openLeft = hdrRegionMean(openFogHdr, kExt, 20, 40, 55, 80);
    const auto baffleLeft = hdrRegionMean(baffleFogHdr, kExt, 20, 40, 55, 80);
    const auto baffleRight = hdrRegionMean(baffleFogHdr, kExt, 105, 40, 140, 80);
    INFO("Wave 19 R2 VolFog BOM-DDA: openLeftB=" << openLeft[2] << " baffleLeftB=" << baffleLeft[2]
                                                  << " baffleRightB=" << baffleRight[2]);
    CHECK(baffleRight[2] > 0.15f);
    CHECK(openLeft[2] > 0.08f);
    CHECK(baffleLeft[2] < openLeft[2] * 0.35f);
    CHECK(baffleLeft[2] < baffleRight[2] * 0.35f);
  }

  view.retire();
  pipeline.shutdown();
  REQUIRE(gpu.waitIdle().isOk());
}
