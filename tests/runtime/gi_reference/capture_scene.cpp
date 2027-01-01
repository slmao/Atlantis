#include "capture_scene.h"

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
#include <cstdio>
#include <cstring>
#include <fstream>
#include <memory>
#include <set>
#include <span>
#include <vector>

#include "cornell_scene.h"
#include "diffuse_gi_voxelizer.h"

namespace atlantis::gi_reference {

namespace {

using namespace atlantis::rhi;
using namespace atlantis::renderer;
using namespace atlantis::render_graph;
using namespace atlantis::diffuse_gi_oracle;
using atlantis::runtime::PickMeshGeometry;
using atlantis::runtime::detail::VoxelMeshInstance;
using atlantis::runtime::detail::voxelizeStaticScene;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 14816;
constexpr std::uint32_t kAreaLightFlagAffectDirect = 2U;
constexpr std::uint32_t kAreaLightFlagAffectGi = 4U;

struct MeshVertex60 {
  float pos[3];
  float color[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(MeshVertex60) == atlantis::asset_system::kMeshArtifactVertexStrideBytes);

bool readSpirvFile(const std::filesystem::path& path, std::vector<std::uint32_t>& outWords, std::string& outError) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in.is_open()) {
    outError = "Failed to open SPIR-V: " + path.string();
    return false;
  }
  const auto bytes = in.tellg();
  if (bytes <= 0 || (bytes % 4) != 0) {
    outError = "Invalid SPIR-V byte length: " + path.string();
    return false;
  }
  in.seekg(0);
  outWords.resize(static_cast<std::size_t>(bytes) / 4U);
  if (!in.read(reinterpret_cast<char*>(outWords.data()), bytes).good()) {
    outError = "Failed to read SPIR-V: " + path.string();
    return false;
  }
  return true;
}

VertexInputLayout pbrLayout60() {
  using namespace atlantis::asset_system;
  return {sizeof(MeshVertex60),
          {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3},
           {1, kMeshArtifactUv0OffsetBytes, VertexAttributeFormat::Float2},
           {2, kMeshArtifactNormalOffsetBytes, VertexAttributeFormat::Float3}}};
}

bool buildShaderSet(const ShaderManifest& manifest, RenderPipelineShaderSet& outSet, std::string& outError) {
  RenderPipelineShaderSet s{};
  for (const auto& e : manifest.entries) {
    s.artifacts[e.id] = {manifest.rootDirectory / e.vertexSpirv, manifest.rootDirectory / e.fragmentSpirv};
  }
  for (const auto& c : manifest.computeEntries) {
    s.computeArtifacts[c.id] = manifest.rootDirectory / c.computeSpirv;
  }
  auto loadPair = [&](const char* id, const VertexInputLayout& layout, ShaderPairBlob& dst) -> bool {
    const auto vp = manifest.resolveVertexSpirv(id);
    const auto fp = manifest.resolveFragmentSpirv(id);
    if (!vp.has_value() || !fp.has_value()) {
      outError = std::string("Missing shader manifest entry: ") + id;
      return false;
    }
    dst.layout = layout;
    return readSpirvFile(*vp, dst.vertexSpirv, outError) && readSpirvFile(*fp, dst.fragmentSpirv, outError);
  };
  const VertexInputLayout posOnly{sizeof(MeshVertex60), {{0, 0, VertexAttributeFormat::Float3}}};
  const VertexInputLayout fsLayout{sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
  if (!loadPair("pbr_direct_lit", pbrLayout60(), s.pbrDirectLit)) return false;
  if (!loadPair("shadow_cast", posOnly, s.shadowCast)) return false;
  if (!loadPair("output_transform_unorm", fsLayout, s.outputTransformUnorm)) return false;
  if (!loadPair("output_transform_srgb", fsLayout, s.outputTransformSrgb)) return false;
  s.cameraUniformBufferBytes = kCameraUniformBytes;
  outSet = std::move(s);
  return true;
}

bool uploadSolid2d(Device& device, std::array<std::uint8_t, 4> px, std::unique_ptr<SampledTexture>& outTex,
                   std::string& outError) {
  auto tex = device.createSampledTexture(
      {.extent = {1, 1}, .format = SampledTextureFormat::Rgba8Srgb, .mipLevelCount = 1});
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 4U});
  auto cmd = device.createCommandList();
  if (tex.isErr() || staging.isErr() || cmd.isErr()) {
    outError = "Failed to allocate 1x1 solid texture resources";
    return false;
  }
  std::memcpy(staging.value()->mappedData(), px.data(), 4U);
  RenderGraphBuilder g;
  const auto r = g.declareResource("solid_2d");
  const auto p = g.declarePass("upload_2d");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) { c.copyBufferToTexture(*staging.value(), *tex.value()); });
  const auto compiled = g.compile();
  if (compiled.isErr()) {
    outError = "Failed to compile solid texture upload graph";
    return false;
  }
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .sampledTexture = tex.value().get(),
            .finalState = ResourceState::ShaderRead}},
          *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    outError = "Failed to submit solid texture upload";
    return false;
  }
  outTex = std::move(tex.value());
  return true;
}

std::array<float, 16> cameraWorldFromView(const std::array<float, 16>& view, Vec3 eye) noexcept {
  return {view[0], view[4], view[8],  0.0f, view[1], view[5], view[9],  0.0f,
          view[2], view[6], view[10], 0.0f, float(eye.x), float(eye.y), float(eye.z), 1.0f};
}

void writeCameraNoLights(Buffer& cameraBuf, Buffer& shadowLightBuf, const CornellCamera& cam, double aspect) noexcept {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  const auto view = cam.viewMatrix();
  const auto proj = cam.projectionMatrix(aspect);
  const std::array<float, 3> eye{float(cam.eye.x), float(cam.eye.y), float(cam.eye.z)};
  std::memcpy(dst + 0, view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  std::memcpy(dst + 2224, eye.data(), 12);
  // Zero directional/point lights; area light enters exclusively through diffuseGiAreaLights.
  const std::array<float, 16> id{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::memcpy(dst + 2384, id.data(), 64);
  std::memcpy(dst + 2448, id.data(), 64);
  if (shadowLightBuf.mappedData() != nullptr && shadowLightBuf.sizeBytes() >= 128) {
    auto* sDst = static_cast<std::uint8_t*>(shadowLightBuf.mappedData());
    std::memcpy(sDst + 0, id.data(), 64);
    std::memcpy(sDst + 64, id.data(), 64);
  }
}

bool readbackLinearHdr(Device& device, ComputePipeline& readbackPipe, HdrColorTarget& hdr, Sampler& sampler,
                       Extent2D extent, std::vector<std::array<float, 4>>& outRgba, std::string& outError) {
  const std::size_t count = static_cast<std::size_t>(extent.width) * static_cast<std::size_t>(extent.height);
  const std::size_t bytes = count * 4U * sizeof(float);
  auto gpuOut = device.createBuffer(
      {.purpose = BufferPurpose::StorageReadWrite, .sizeBytes = bytes, .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto readback = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = device.createCommandList();
  if (gpuOut.isErr() || readback.isErr() || cmd.isErr()) {
    outError = "Failed to allocate HDR linear readback buffers";
    return false;
  }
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
  if (compiled.isErr()) {
    outError = "Failed to compile HDR linear readback graph";
    return false;
  }
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .hdrColorTarget = &hdr,
            .incomingState = ResourceState::ShaderRead,
            .finalState = ResourceState::ShaderRead},
           {.resource = compiled.value().resourceAt(1), .buffer = gpuOut.value().get()}},
          *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    outError = "Failed to submit HDR linear readback";
    return false;
  }
  outRgba.resize(count);
  std::memcpy(outRgba.data(), readback.value()->mappedData(), bytes);
  return true;
}

bool readbackSurfelMetaHeader(Device& device, Buffer& metaBuf, std::array<std::uint32_t, 16>& outHeader,
                              std::string& outError) {
  constexpr std::size_t kBytes = 16U * sizeof(std::uint32_t);
  auto rb = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = kBytes});
  auto cmd = device.createCommandList();
  if (rb.isErr() || cmd.isErr()) {
    outError = "Failed to allocate surfel meta readback";
    return false;
  }
  RenderGraphBuilder g;
  const auto rMeta = g.declareResource("meta_src");
  const auto pCopy = g.declarePass("meta_copy");
  g.reads(pCopy, rMeta, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(metaBuf, *rb.value(), kBytes, 0U, 0U); });
  const auto compiled = g.compile();
  if (compiled.isErr()) {
    outError = "Failed to compile surfel meta readback graph";
    return false;
  }
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .incomingState = ResourceState::ComputeShaderRead,
            .finalState = ResourceState::ComputeShaderRead,
            .buffer = &metaBuf}},
          *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    outError = "Failed to submit surfel meta readback";
    return false;
  }
  std::memcpy(outHeader.data(), rb.value()->mappedData(), kBytes);
  return true;
}

WorldProbeGridConfig makeCornellSurfaceCacheConfig() noexcept {
  WorldProbeGridConfig cfg{};
  cfg.gridDims = {11U, 11U, 11U};
  cfg.spacing = 0.5f;
  cfg.gridOrigin = {-2.5f, -2.5f, -2.5f};
  cfg.volumeCenter = {0.0f, 0.0f, 0.0f};
  cfg.volumeHalfExtent = 3.0f;
  cfg.volumeHalfExtents = {3.0f, 3.0f, 3.0f};
  cfg.romaResolution = 96U;
  cfg.maxSurfaceRects = 0U;
  cfg.surfaceAtlasRes = 0U;
  cfg.surfaceCount = 0U;
  cfg.useSurfaceCache = true;
  cfg.maxSurfaceRecords = 65536U;
  cfg.dMax = 1.0f;
  cfg.normalBias = 0.12f;
  cfg.viewBias = 0.06f;
  return cfg;
}

AreaLightGpu makeCornellAreaLightGpu(const CornellScene& scene, double lightScale) noexcept {
  AreaLightGpu l{};
  l.centerAndHalfW = {static_cast<float>(scene.light.center.x), static_cast<float>(scene.light.center.y),
                      static_cast<float>(scene.light.center.z), static_cast<float>(scene.light.halfU)};
  // cross(+X, +Z) = -Y matches CornellAreaLight::normal = (0, -1, 0).
  l.rightAndHalfH = {static_cast<float>(scene.light.u.x), static_cast<float>(scene.light.u.y),
                     static_cast<float>(scene.light.u.z), static_cast<float>(scene.light.halfV)};
  l.upAndRange = {static_cast<float>(scene.light.v.x), static_cast<float>(scene.light.v.y),
                  static_cast<float>(scene.light.v.z), 1024.0f};
  const std::uint32_t flags = kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi;
  l.colorAndFlags = {static_cast<float>(scene.light.radiance.x * lightScale),
                     static_cast<float>(scene.light.radiance.y * lightScale),
                     static_cast<float>(scene.light.radiance.z * lightScale), std::bit_cast<float>(flags)};
  return l;
}

struct BuiltCornellFace {
  int surfaceId = -1;
  std::array<float, 3> albedo{};
  PickMeshGeometry pickGeom;
  std::unique_ptr<Mesh> gpuMesh;
};

// Triangulates every CornellRect once with verified CCW front winding matching rect.normal.
bool buildCornellFaces(Device& gpu, const CornellScene& scene, std::vector<BuiltCornellFace>& outFaces,
                       std::string& outError) {
  outFaces.clear();
  outFaces.reserve(scene.rects.size());
  const auto layout = pbrLayout60();
  for (const auto& r : scene.rects) {
    Vec3 c0 = r.center - r.u * r.halfU - r.v * r.halfV;
    Vec3 c1 = r.center + r.u * r.halfU - r.v * r.halfV;
    Vec3 c2 = r.center + r.u * r.halfU + r.v * r.halfV;
    Vec3 c3 = r.center - r.u * r.halfU + r.v * r.halfV;
    if ((c1 - c0).cross(c2 - c0).dot(r.normal) < 0.0) {
      std::swap(c1, c3);
    }

    const std::array<Vec3, 4> pts{c0, c1, c2, c3};
    const std::array<std::array<float, 2>, 4> uvs{{{0.0f, 0.0f}, {1.0f, 0.0f}, {1.0f, 1.0f}, {0.0f, 1.0f}}};
    const Vec3 tanDir = (c1 - c0).normalized();

    BuiltCornellFace face{};
    face.surfaceId = r.surfaceId;
    face.albedo = {static_cast<float>(r.albedo.x), static_cast<float>(r.albedo.y), static_cast<float>(r.albedo.z)};
    face.pickGeom.positions.reserve(4);
    face.pickGeom.indices = {0U, 1U, 2U, 0U, 2U, 3U};
    face.pickGeom.localMin = {1e30f, 1e30f, 1e30f};
    face.pickGeom.localMax = {-1e30f, -1e30f, -1e30f};

    std::array<MeshVertex60, 4> verts{};
    for (std::size_t i = 0; i < 4; ++i) {
      const float x = static_cast<float>(pts[i].x);
      const float y = static_cast<float>(pts[i].y);
      const float z = static_cast<float>(pts[i].z);
      face.pickGeom.positions.push_back({x, y, z});
      face.pickGeom.localMin = {std::min(face.pickGeom.localMin[0], x), std::min(face.pickGeom.localMin[1], y),
                                std::min(face.pickGeom.localMin[2], z)};
      face.pickGeom.localMax = {std::max(face.pickGeom.localMax[0], x), std::max(face.pickGeom.localMax[1], y),
                                std::max(face.pickGeom.localMax[2], z)};
      verts[i] = MeshVertex60{
          .pos = {x, y, z},
          .color = {1.0f, 1.0f, 1.0f},
          .uv = {uvs[i][0], uvs[i][1]},
          .normal = {static_cast<float>(r.normal.x), static_cast<float>(r.normal.y), static_cast<float>(r.normal.z)},
          .tangent = {static_cast<float>(tanDir.x), static_cast<float>(tanDir.y), static_cast<float>(tanDir.z), 1.0f},
      };
    }

    const std::array<std::uint16_t, 6> idx16{0, 1, 2, 0, 2, 3};
    auto meshRes = createMesh(gpu, layout, verts.data(), sizeof(verts), idx16.data(), 6U);
    if (meshRes.isErr()) {
      outError = "Failed to create Cornell GPU mesh for surface " + std::to_string(r.surfaceId);
      return false;
    }
    face.gpuMesh = std::make_unique<Mesh>(std::move(meshRes.value()));
    outFaces.push_back(std::move(face));
  }
  return true;
}

std::string formatFrameDirName(int frame) {
  char buf[16];
  std::snprintf(buf, sizeof(buf), "f%04d", frame);
  return std::string(buf);
}

void stripAlphaToRgb(const std::vector<std::array<float, 4>>& rgba, std::vector<float>& outRgb) {
  outRgb.resize(rgba.size() * 3U);
  for (std::size_t i = 0; i < rgba.size(); ++i) {
    outRgb[i * 3U + 0U] = rgba[i][0];
    outRgb[i * 3U + 1U] = rgba[i][1];
    outRgb[i * 3U + 2U] = rgba[i][2];
  }
}

void extractRedChannel(const std::vector<std::array<float, 4>>& rgba, std::vector<float>& outScalar) {
  outScalar.resize(rgba.size());
  for (std::size_t i = 0; i < rgba.size(); ++i) outScalar[i] = rgba[i][0];
}

double meanLuminanceRgb(const std::vector<float>& rgb) noexcept {
  const std::size_t n = rgb.size() / 3U;
  if (n == 0U) return 0.0;
  double sum = 0.0;
  for (std::size_t i = 0; i < n; ++i) {
    sum += 0.2126 * rgb[i * 3U + 0U] + 0.7152 * rgb[i * 3U + 1U] + 0.0722 * rgb[i * 3U + 2U];
  }
  return sum / static_cast<double>(n);
}

std::vector<std::int32_t> renderAnalyticSurfaceIds(const CornellScene& scene, const CornellCamera& cam, int width,
                                                   int height) {
  const std::size_t total = static_cast<std::size_t>(width) * static_cast<std::size_t>(height);
  std::vector<std::int32_t> ids(total, -1);
  const double aspect = static_cast<double>(width) / static_cast<double>(height);
  for (int py = 0; py < height; ++py) {
    for (int px = 0; px < width; ++px) {
      const Vec3 dir = cam.generateRay((px + 0.5) / width, (py + 0.5) / height, aspect);
      const RayHit hit = scene.intersect(cam.eye, dir);
      if (hit.hit()) {
        ids[static_cast<std::size_t>(py) * static_cast<std::size_t>(width) + static_cast<std::size_t>(px)] =
            hit.surfaceId;
      }
    }
  }
  return ids;
}

}  // namespace

bool parseCaptureVariant(std::string_view text, CaptureVariant& out) noexcept {
  if (text == "W-DDA") {
    out = CaptureVariant::WDda;
    return true;
  }
  if (text == "W-ROMA") {
    out = CaptureVariant::WRoma;
    return true;
  }
  if (text == "S-ROMA") {
    out = CaptureVariant::SRoma;
    return true;
  }
  if (text == "S-ADAPT") {
    out = CaptureVariant::SAdapt;
    return true;
  }
  if (text == "S-DDA") {
    out = CaptureVariant::SDda;
    return true;
  }
  return false;
}

std::string_view captureVariantName(CaptureVariant v) noexcept {
  switch (v) {
    case CaptureVariant::WDda: return "W-DDA";
    case CaptureVariant::WRoma: return "W-ROMA";
    case CaptureVariant::SRoma: return "S-ROMA";
    case CaptureVariant::SAdapt: return "S-ADAPT";
    case CaptureVariant::SDda: return "S-DDA";
  }
  return "unknown";
}

bool parseCaptureFrameList(std::string_view spec, int maxFrames, std::vector<int>& outFrames, std::string& outError) {
  if (maxFrames <= 0) {
    outError = "frames must be > 0";
    return false;
  }
  if (spec.empty()) {
    outFrames = {maxFrames};
    return true;
  }
  std::set<int> unique;
  std::size_t pos = 0;
  while (pos < spec.size()) {
    std::size_t comma = spec.find(',', pos);
    if (comma == std::string_view::npos) comma = spec.size();
    const std::string_view token = spec.substr(pos, comma - pos);
    if (token.empty()) {
      outError = "Empty entry in --capture-frames";
      return false;
    }
    const std::size_t dash = token.find('-');
    auto parseOne = [&](std::string_view s, int& v) -> bool {
      try {
        std::size_t idx = 0;
        const std::string tmp(s);
        v = std::stoi(tmp, &idx);
        return idx == tmp.size() && v >= 1 && v <= maxFrames;
      } catch (...) {
        return false;
      }
    };
    if (dash == std::string_view::npos) {
      int f = 0;
      if (!parseOne(token, f)) {
        outError = "Invalid or out-of-range frame in --capture-frames: " + std::string(token);
        return false;
      }
      unique.insert(f);
    } else {
      int a = 0;
      int b = 0;
      if (!parseOne(token.substr(0, dash), a) || !parseOne(token.substr(dash + 1), b) || a > b) {
        outError = "Invalid frame range in --capture-frames: " + std::string(token);
        return false;
      }
      for (int f = a; f <= b; ++f) unique.insert(f);
    }
    pos = (comma < spec.size()) ? (comma + 1) : spec.size();
  }
  outFrames.assign(unique.begin(), unique.end());
  return !outFrames.empty();
}

bool runCornellGpuCapture(const CaptureRunOptions& opts, CaptureRunSummary& outSummary, std::string& outError) {
  if (opts.scene != "cornell" && opts.scene != "cornell_partition") {
    outError = "Unsupported Wave 21A scene '" + opts.scene + "'";
    return false;
  }
  if (opts.camera != "front" && opts.camera != "offscreen_red") {
    outError = "Unsupported camera '" + opts.camera + "'";
    return false;
  }
  if (opts.sequence != "static" && opts.sequence != "light-step") {
    outError = "Unsupported --sequence '" + opts.sequence + "' (expected 'static' or 'light-step')";
    return false;
  }
  if (opts.width <= 0 || opts.height <= 0 || opts.frames <= 0) {
    outError = "width, height, and frames must all be positive";
    return false;
  }
  if (!std::isfinite(opts.lightScale) || opts.lightScale < 0.0) {
    outError = "light-scale must be finite and >= 0";
    return false;
  }
  if (opts.outRoot.empty()) {
    outError = "Missing required --out directory";
    return false;
  }

  CaptureVariant variant{};
  if (!opts.alignmentOnly && !parseCaptureVariant(opts.variant, variant)) {
    outError = "Unsupported --variant '" + opts.variant + "'";
    return false;
  }

  std::vector<int> captureFrames = opts.captureFrames;
  if (captureFrames.empty()) captureFrames.push_back(opts.frames);
  for (int f : captureFrames) {
    if (f < 1 || f > opts.frames) {
      outError = "Capture frame " + std::to_string(f) + " out of range [1, " + std::to_string(opts.frames) + "]";
      return false;
    }
  }
  std::sort(captureFrames.begin(), captureFrames.end());
  captureFrames.erase(std::unique(captureFrames.begin(), captureFrames.end()), captureFrames.end());

  double partThick = opts.partitionThickness;
  if (partThick < 0.0) partThick = (opts.scene == "cornell_partition") ? (6.0 / 96.0) : 0.0;
  if (!std::isfinite(partThick) || partThick < 0.0 || (opts.scene == "cornell_partition" && partThick <= 0.0)) {
    outError = "Invalid partition-thickness";
    return false;
  }

  const auto manifestRes = loadShaderManifest(opts.shaderManifestPath);
  if (manifestRes.isErr()) {
    outError = "Failed to load shader manifest: " + opts.shaderManifestPath.string();
    return false;
  }
  RenderPipelineShaderSet shaders{};
  if (!buildShaderSet(manifestRes.value(), shaders, outError)) return false;

  std::vector<std::uint32_t> readbackSpv;
  if (!readSpirvFile(opts.computeFixtureShaderDir / "hdr_linear_readback.comp.spv", readbackSpv, outError)) {
    return false;
  }

  auto devRes = atlantis::vulkan_backend::createDevice({
      .applicationName = "Atlantis GI Reference Capture (Wave 21A)",
      .enableValidationLayers = opts.enableValidation,
      .enablePresentation = false,
  });
  if (devRes.isErr()) {
    outError = "Failed to create headless Vulkan device";
    return false;
  }
  Device& gpu = *devRes.value();

  auto pipeRes = SceneRenderPipeline::create(gpu, shaders, false);
  if (pipeRes.isErr()) {
    outError = "Failed to create SceneRenderPipeline";
    return false;
  }
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  if (!outPipe) {
    outError = "Failed to create OutputTransform pipeline";
    return false;
  }
  Pipeline* outPipePtr = outPipe.get();
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  const std::array<ComputeBindingDesc, 2> rbBindings = {{
      {.binding = 0, .type = ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto rbPipe = gpu.createComputePipeline({
      .computeShader = {readbackSpv.data(), readbackSpv.size()},
      .bindings = rbBindings,
      .pushConstantSizeBytes = 8,
  });
  if (rbPipe.isErr()) {
    outError = "Failed to create HDR linear readback compute pipeline";
    return false;
  }

  std::unique_ptr<SampledTexture> whiteTex;
  std::unique_ptr<SampledTexture> blackTex;
  if (!uploadSolid2d(gpu, {255, 255, 255, 255}, whiteTex, outError)) return false;
  if (!uploadSolid2d(gpu, {0, 0, 0, 255}, blackTex, outError)) return false;
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  if (matSampler.isErr()) {
    outError = "Failed to create sampler";
    return false;
  }

  auto makeMat = [&](std::array<float, 3> albedo, SampledTexture* emissiveTex, std::unique_ptr<Material>& outMat) {
    auto p = gpu.createPipeline({
        .vertexShader = {shaders.pbrDirectLit.vertexSpirv.data(), shaders.pbrDirectLit.vertexSpirv.size()},
        .fragmentShader = {shaders.pbrDirectLit.fragmentSpirv.data(), shaders.pbrDirectLit.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 3,
    });
    if (p.isErr()) {
      outError = "Failed to create PbrDirectLit material pipeline";
      return false;
    }
    outMat = std::make_unique<Material>(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                                        matSampler.value().get(),
                                        std::array<float, 4>{albedo[0], albedo[1], albedo[2], 1.0f}, 0.0f, 1.0f,
                                        MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f,
                                        std::array<float, 3>{0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
                                        std::array<float, 3>{0.0f, 0.0f, 0.0f}, MaterialAlphaMode::Opaque, 0.0f,
                                        emissiveTex);
    return true;
  };

  const CornellScene scene = makeCanonicalCornellScene(partThick);
  const CornellCamera& cam = (opts.camera == "front") ? scene.camFront : scene.camOffscreenRed;
  const std::string caseName = opts.caseName.empty() ? opts.scene : opts.caseName;
  const CaptureInputIdentity inputMeta =
      makeCornellInputIdentity(scene, caseName, opts.camera, cam, opts.width, opts.height, opts.lightScale, partThick);
  const std::string inputId = computeInputId(inputMeta);
  const RegionIds regionIds = extractCornellRegionIds(scene);

  std::vector<BuiltCornellFace> faces;
  if (!buildCornellFaces(gpu, scene, faces, outError)) return false;

  std::vector<std::unique_ptr<Material>> faceMaterials(faces.size());
  std::unique_ptr<Material> alignMat;
  if (!makeMat({0.0f, 0.0f, 0.0f}, whiteTex.get(), alignMat)) return false;

  const std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> drawItems;
  std::vector<DrawItem> alignDrawItems;
  std::vector<VoxelMeshInstance> voxelInstances;
  drawItems.reserve(faces.size());
  alignDrawItems.reserve(faces.size());
  voxelInstances.reserve(faces.size());

  for (std::size_t i = 0; i < faces.size(); ++i) {
    if (!makeMat(faces[i].albedo, blackTex.get(), faceMaterials[i])) return false;
    drawItems.push_back(DrawItem{
        .mesh = faces[i].gpuMesh.get(),
        .material = faceMaterials[i].get(),
        .objectToWorld = kIdentity,
    });
    alignDrawItems.push_back(DrawItem{
        .mesh = faces[i].gpuMesh.get(),
        .material = alignMat.get(),
        .objectToWorld = kIdentity,
        .emissiveOverride = {static_cast<float>(faces[i].surfaceId + 1), 0.0f, 0.0f},
        .hasEmissiveOverride = true,
    });
    voxelInstances.push_back(VoxelMeshInstance{
        .geometry = &faces[i].pickGeom,
        .worldMatrix = kIdentity,
        .linearAlbedo = faces[i].albedo,
        .linearEmissive = {0.0f, 0.0f, 0.0f},
        .worldMin = faces[i].pickGeom.localMin,
        .worldMax = faces[i].pickGeom.localMax,
        .hasWorldBounds = true,
        .pureMetal = false,
        .blendTransparent = false,
        .doubleSided = false,
        .isPureGiCard = false,
    });
  }

  const Extent2D ext{static_cast<unsigned int>(opts.width), static_cast<unsigned int>(opts.height)};
  const double aspect = static_cast<double>(opts.width) / static_cast<double>(opts.height);
  const auto viewM = cam.viewMatrix();
  const auto projM = cam.projectionMatrix(aspect);
  const ViewCameraState camState{viewM, projM, cameraWorldFromView(viewM, cam.eye),
                                 {static_cast<float>(cam.eye.x), static_cast<float>(cam.eye.y),
                                  static_cast<float>(cam.eye.z)}};

  auto camBuf = gpu.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = ext, .format = Format::Rgba8Unorm});
  if (camBuf.isErr() || offscreen.isErr()) {
    outError = "Failed to allocate camera uniform or offscreen render target";
    return false;
  }
  writeCameraNoLights(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, aspect);

  CaptureRunSummary summary{};
  summary.inputId = inputId;

  // Independent unlit surface-ID alignment pass (decoupled from GI history).
  if (opts.alignment || opts.alignmentOnly) {
    SceneRenderView alignView;
    pipeline.ensureLiveAttachments(alignView, ext, false, RenderPath::Deferred, true);
    ViewEffectsSettings fx{};
    fx.diffuseGiMode = DiffuseGiMode::Legacy;
    fx.blackSkyBackground = true;
    auto prep = pipeline.prepareLiveView(alignView, LiveViewPrepareInput{
                                                        .extent = ext,
                                                        .targetFormat = Format::Rgba8Unorm,
                                                        .renderPathRequest = RenderPath::Deferred,
                                                        .camera = camState,
                                                        .effects = fx,
                                                        .hasEnvironment = false,
                                                        .hasDirectionalLight = false,
                                                        .drawItems = alignDrawItems,
                                                        .materialsAddedThisFrame = true,
                                                        .sceneGeneration = 100U,
                                                        .cameraIdentity = 1U,
                                                    });
    if (!prep.deferredActive) {
      outError = "Alignment pass failed to activate Deferred path";
      return false;
    }
    auto target = offscreen.value()->acquireTarget();
    auto cmd = gpu.createCommandList();
    if (target.isErr() || cmd.isErr()) {
      outError = "Alignment pass failed to acquire target/command list";
      return false;
    }
    static_cast<void>(pipeline.recordLiveView(alignView, prep, *cmd.value(), *target.value(),
                                              LiveViewRecordBindings{
                                                  .cameraUniformBuffer = *camBuf.value(),
                                                  .outputTransformPipeline = *outPipePtr,
                                                  .drawItems = alignDrawItems,
                                                  .shadowCasterDrawItems = alignDrawItems,
                                                  .finalColorState = ResourceState::TransferSource,
                                              }));
    if (gpu.submit(std::move(cmd.value()), *target.value()).isErr() || gpu.waitIdle().isErr()) {
      outError = "Alignment pass submission failed";
      return false;
    }
    pipeline.commitLiveView(alignView, prep, true);

    std::vector<std::array<float, 4>> hdrRgba;
    if (!readbackLinearHdr(gpu, *rbPipe.value(), *alignView.hdrColorTarget, *alignView.deferredLive.sampler, ext,
                           hdrRgba, outError)) {
      return false;
    }
    std::vector<std::int32_t> gpuIds(hdrRgba.size(), -1);
    for (std::size_t i = 0; i < hdrRgba.size(); ++i) {
      const float r = hdrRgba[i][0];
      if (!std::isfinite(r)) {
        outError = "Non-finite value in alignment HDR readback";
        return false;
      }
      gpuIds[i] = (r >= 0.5f) ? (static_cast<std::int32_t>(std::lround(r)) - 1) : -1;
    }
    const auto refIds = renderAnalyticSurfaceIds(scene, cam, opts.width, opts.height);
    const AlignmentDiffReport diff = computeAlignmentDiff(refIds, gpuIds, opts.width, opts.height);

    // 0 = match, 1 = boundary mismatch, 2 = interior mismatch.
    std::vector<std::uint8_t> diffImg(hdrRgba.size(), 0U);
    for (int y = 0; y < opts.height; ++y) {
      for (int x = 0; x < opts.width; ++x) {
        const std::size_t idx =
            static_cast<std::size_t>(y) * static_cast<std::size_t>(opts.width) + static_cast<std::size_t>(x);
        if (refIds[idx] == gpuIds[idx]) continue;
        bool isBound = false;
        for (int dy = -1; dy <= 1 && !isBound; ++dy) {
          const int ny = y + dy;
          if (ny < 0 || ny >= opts.height) continue;
          for (int dx = -1; dx <= 1; ++dx) {
            if (dx == 0 && dy == 0) continue;
            const int nx = x + dx;
            if (nx < 0 || nx >= opts.width) continue;
            if (refIds[static_cast<std::size_t>(ny) * static_cast<std::size_t>(opts.width) +
                       static_cast<std::size_t>(nx)] != refIds[idx]) {
              isBound = true;
              break;
            }
          }
        }
        diffImg[idx] = isBound ? 1U : 2U;
      }
    }

    const std::filesystem::path alignDir = opts.outRoot / caseName / opts.camera / "alignment";
    CaptureManifest aMan{};
    aMan.input = inputMeta;
    aMan.inputId = inputId;
    aMan.generation.kind = "alignment";
    aMan.generation.gitSha = opts.gitSha;
    aMan.generation.buildConfig = detectBuildConfig();
    aMan.generation.platform = detectPlatform();
    aMan.generation.compiler = detectCompiler();
    aMan.generation.backend = "vulkan_deferred_unlit_id";
    aMan.generation.primarySemantic = std::string(kSemanticSurfaceId);
    aMan.alignment = diff;

    CaptureFileEntry fe{};
    if (!writeInt32Array(alignDir / "surface_id.i32.bin", gpuIds, fe, kSemanticSurfaceId, outError)) return false;
    aMan.files.push_back(fe);
    if (!writeUint8Array(alignDir / "id_diff.u8.bin", diffImg, fe, "alignment_id_diff", outError)) return false;
    aMan.files.push_back(fe);
    if (!writeManifestAtomic(alignDir, aMan, outError, regionIds)) return false;

    summary.alignmentReport = diff;
    summary.lastOutputDir = alignDir;
    alignView.retire();
    if (opts.alignmentOnly) {
      outSummary = std::move(summary);
      return true;
    }
  }

  // Real CPU SAT voxelization via production voxelizeStaticScene() (allowDowngrade = false).
  const WorldProbeGridConfig gridCfg = makeCornellSurfaceCacheConfig();
  constexpr std::uint64_t kSceneGen = 1U;
  const SceneSurfaceCacheUpload surfaceUpload =
      voxelizeStaticScene(voxelInstances, gridCfg, kSceneGen, /*allowDowngrade=*/false, /*uploadRevision=*/1U);
  if (!surfaceUpload.refusal.empty() || surfaceUpload.surfaceStatic.empty() || surfaceUpload.bomWords.empty() ||
      surfaceUpload.config.romaResolution != 96U) {
    outError = "voxelizeStaticScene failed or downgraded: refusal='" + std::string(surfaceUpload.refusal) +
               "' roma=" + std::to_string(surfaceUpload.config.romaResolution) +
               " records=" + std::to_string(surfaceUpload.surfaceStatic.size());
    return false;
  }
  summary.romaResolution = surfaceUpload.config.romaResolution;
  summary.surfaceRecordCount = static_cast<std::uint32_t>(surfaceUpload.surfaceStatic.size());

  const bool isSurfel =
      (variant == CaptureVariant::SRoma || variant == CaptureVariant::SAdapt || variant == CaptureVariant::SDda);
  const DiffuseGiMode giMode = isSurfel ? DiffuseGiMode::ProbeSurfel : DiffuseGiMode::ProbeWorld;
  const std::uint32_t traceMode = (variant == CaptureVariant::WDda || variant == CaptureVariant::SDda) ? 1U : 0U;
  const bool cosineSupp = (variant == CaptureVariant::SAdapt);
  const float constOverride = opts.constantFieldOverride.value_or(-1.0f);

  const AreaLightGpu fullAreaLight = makeCornellAreaLightGpu(scene, opts.lightScale);

  struct ReplayStats {
    std::uint32_t activeSurfels = 0;
    std::uint32_t surfelOverflow = 0;
    std::uint32_t surfelCapacity = 0;
    std::array<std::uint32_t, 3> probeDims{};
    float probeSpacing = 0.0f;
  };

  auto runFreshSequence = [&](int stopFrame, const std::set<int>& readFrames, WorldProbeDebugMode finalReadMode,
                              std::vector<std::pair<int, std::vector<std::array<float, 4>>>>& captured,
                              ReplayStats& stats) -> bool {
    SceneRenderView view;
    pipeline.ensureLiveAttachments(view, ext, false, RenderPath::Deferred, true);
    bool materialsAdded = true;
    for (int f = 1; f <= stopFrame; ++f) {
      std::array<AreaLightGpu, 1> lightArr{fullAreaLight};
      std::span<const AreaLightGpu> activeLights{};
      DiffuseGiLightingChange lightChange = DiffuseGiLightingChange::None;
      if (opts.sequence == "light-step") {
        if (f >= 17 && opts.lightScale > 0.0) {
          activeLights = lightArr;
          if (f == 17) lightChange = DiffuseGiLightingChange::Step;
        }
      } else if (opts.lightScale > 0.0) {
        activeLights = lightArr;
      }

      ViewEffectsSettings fx{};
      fx.diffuseGiMode = giMode;
      fx.specularGiMode = SpecularGiMode::Off;
      fx.giQualityTier = GiQualityTier::High;
      fx.blackSkyBackground = true;

      auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                     .extent = ext,
                                                     .targetFormat = Format::Rgba8Unorm,
                                                     .renderPathRequest = RenderPath::Deferred,
                                                     .camera = camState,
                                                     .effects = fx,
                                                     .hasEnvironment = false,
                                                     .hasDirectionalLight = false,
                                                     .drawItems = drawItems,
                                                     .materialsAddedThisFrame = materialsAdded,
                                                     .sceneGeneration = kSceneGen,
                                                     .cameraIdentity = 1U,
                                                     .diffuseGiSurfaceCache = &surfaceUpload,
                                                     .diffuseGiLightingChange = lightChange,
                                                     .diffuseGiAreaLights = activeLights,
                                                 });
      materialsAdded = false;
      if (!prep.deferredActive || !prep.deferredHasProbeWorldGi) {
        outError = "GPU path fell back (deferredActive=" + std::to_string(prep.deferredActive) +
                   " deferredHasProbeWorldGi=" + std::to_string(prep.deferredHasProbeWorldGi) + ")";
        view.retire();
        return false;
      }

      auto& pw = view.deferredLive.probeWorld;
      if (!pw.useSurfaceCache || pw.config.romaResolution != 96U || pw.surfelEnabled != isSurfel ||
          pw.screenProbeEnabled) {
        outError = "Unexpected ProbeWorldGiResources configuration (useSurfaceCache=" +
                   std::to_string(pw.useSurfaceCache) + " roma=" + std::to_string(pw.config.romaResolution) +
                   " surfel=" + std::to_string(pw.surfelEnabled) +
                   " screenProbe=" + std::to_string(pw.screenProbeEnabled) + ")";
        view.retire();
        return false;
      }

      pw.staggeredStride = 1U;
      pw.multiBounceBeta = 0.0f;
      pw.traceMode = traceMode;
      pw.surfelCosineSupplement = cosineSupp;
      const float worldBlend = (constOverride >= 0.0f) ? 0.0f : (pw.dynamicLightingActive ? 0.55f : 0.75f);
      pw.writeParams(pw.makeSceneParams(false, worldBlend, constOverride));
      if (pw.surfelEnabled) {
        pw.writeSurfelParams(pw.makeSurfelParams(viewM, projM, camState.worldPosition, kSceneGen, constOverride, 1.0f,
                                                 prep.deferredHasMotionVectors));
      }
      prep.probeWorldDebugMode = (f == stopFrame) ? finalReadMode : WorldProbeDebugMode::GiOnly;

      auto target = offscreen.value()->acquireTarget();
      auto cmd = gpu.createCommandList();
      if (target.isErr() || cmd.isErr()) {
        outError = "Failed to acquire offscreen target or command list at frame " + std::to_string(f);
        view.retire();
        return false;
      }
      static_cast<void>(pipeline.recordLiveView(view, prep, *cmd.value(), *target.value(),
                                                LiveViewRecordBindings{
                                                    .cameraUniformBuffer = *camBuf.value(),
                                                    .outputTransformPipeline = *outPipePtr,
                                                    .drawItems = drawItems,
                                                    .shadowCasterDrawItems = drawItems,
                                                    .finalColorState = ResourceState::TransferSource,
                                                }));
      if (pw.staggeredStride != 1U || pw.multiBounceBeta != 0.0f || pw.traceMode != traceMode ||
          pw.surfelCosineSupplement != cosineSupp) {
        outError = "ProbeWorldGiResources override was mutated during recordLiveView";
        view.retire();
        return false;
      }
      if (gpu.submit(std::move(cmd.value()), *target.value()).isErr() || gpu.waitIdle().isErr()) {
        outError = "Failed to submit GPU frame " + std::to_string(f);
        view.retire();
        return false;
      }
      pipeline.commitLiveView(view, prep, true);

      if (readFrames.count(f) > 0U) {
        std::vector<std::array<float, 4>> hdrRgba;
        if (!readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *view.deferredLive.sampler, ext, hdrRgba,
                               outError)) {
          view.retire();
          return false;
        }
        captured.emplace_back(f, std::move(hdrRgba));
      }

      if (f == stopFrame) {
        stats.probeDims = pw.config.gridDims;
        stats.probeSpacing = pw.config.spacing;
        stats.surfelCapacity = pw.surfelEnabled ? pw.surfelMaxCount : 0U;
        if (pw.surfelEnabled && pw.surfelMetaBuffer) {
          std::array<std::uint32_t, 16> meta{};
          if (!readbackSurfelMetaHeader(gpu, *pw.surfelMetaBuffer, meta, outError)) {
            view.retire();
            return false;
          }
          stats.activeSurfels = meta[5];
          stats.surfelOverflow = meta[12];
        }
      }
    }
    view.retire();
    return true;
  };

  const std::set<int> primaryFrames(captureFrames.begin(), captureFrames.end());
  std::vector<std::pair<int, std::vector<std::array<float, 4>>>> primaryCaps;
  ReplayStats stats{};
  if (!runFreshSequence(opts.frames, primaryFrames, WorldProbeDebugMode::GiOnly, primaryCaps, stats)) return false;

  if (isSurfel && (stats.activeSurfels == 0U || stats.surfelOverflow != 0U)) {
    outError = "Surfel invariant failed: activeSurfels=" + std::to_string(stats.activeSurfels) +
               " overflow=" + std::to_string(stats.surfelOverflow);
    return false;
  }
  summary.activeSurfels = stats.activeSurfels;
  summary.surfelOverflow = stats.surfelOverflow;

  // Same-logical-frame diagnostic replays on the last captured frame (fresh view, zero history leakage).
  const int diagFrame = captureFrames.back();
  std::vector<float> diagWw;
  std::vector<float> diagWs;
  std::vector<float> diagSurfelGi;
  if (opts.diagnostics) {
    std::vector<std::pair<int, std::vector<std::array<float, 4>>>> tmp;
    ReplayStats dummyStats{};
    const std::set<int> onlyDiag{diagFrame};

    if (!runFreshSequence(diagFrame, onlyDiag, WorldProbeDebugMode::WorldWeight, tmp, dummyStats)) return false;
    extractRedChannel(tmp.back().second, diagWw);
    tmp.clear();

    if (!runFreshSequence(diagFrame, onlyDiag, WorldProbeDebugMode::ScreenWeight, tmp, dummyStats)) return false;
    extractRedChannel(tmp.back().second, diagWs);
    tmp.clear();

    if (isSurfel) {
      if (!runFreshSequence(diagFrame, onlyDiag, WorldProbeDebugMode::ScreenOnlyGi, tmp, dummyStats)) return false;
      stripAlphaToRgb(tmp.back().second, diagSurfelGi);
      tmp.clear();
    }

    for (float w : diagWs) {
      if (w > 0.05f) ++summary.wsCoveredPixels;
    }
    if (isSurfel && summary.wsCoveredPixels == 0U) {
      outError = "Surfel variant produced zero pixels with ws > 0.05";
      return false;
    }
  }

  const std::string variantStr(captureVariantName(variant));
  for (const auto& [frameNum, rgba] : primaryCaps) {
    std::vector<float> giRgb;
    stripAlphaToRgb(rgba, giRgb);

    const std::filesystem::path fDir =
        opts.outRoot / caseName / opts.camera / "gpu" / variantStr / formatFrameDirName(frameNum);
    CaptureManifest man{};
    man.input = inputMeta;
    man.inputId = inputId;
    man.generation.kind = "gpu";
    man.generation.gitSha = opts.gitSha;
    man.generation.buildConfig = detectBuildConfig();
    man.generation.platform = detectPlatform();
    man.generation.compiler = detectCompiler();
    man.generation.backend = "vulkan_deferred_probe_gi";
    man.generation.gpuName = "vulkan_device";
    man.generation.variant = variantStr;
    man.generation.frame = frameNum;
    man.generation.totalFrames = opts.frames;
    man.generation.diffuseGiMode = isSurfel ? "ProbeSurfel" : "ProbeWorld";
    man.generation.useSurfaceCache = true;
    man.generation.romaResolution = summary.romaResolution;
    man.generation.probeDims = stats.probeDims;
    man.generation.probeSpacing = stats.probeSpacing;
    man.generation.staggeredStride = 1U;
    man.generation.multiBounceBeta = 0.0f;
    man.generation.traceMode = traceMode;
    man.generation.surfelEnabled = isSurfel;
    man.generation.screenProbeEnabled = false;
    man.generation.surfelCosineSupplement = cosineSupp;
    man.generation.surfelCapacity = stats.surfelCapacity;
    man.generation.activeSurfels = stats.activeSurfels;
    man.generation.surfelOverflow = stats.surfelOverflow;
    man.generation.fallbackOrDowngrade = false;
    man.generation.lightSequence = opts.sequence;
    man.generation.constantFieldOverride = opts.constantFieldOverride;
    man.generation.primarySemantic = std::string(kSemanticDiffuseIndirect);

    CaptureFileEntry fe{};
    if (!writeFloat32Array(fDir / "gi.f32.bin", giRgb, fe, kSemanticDiffuseIndirect, 3, outError)) return false;
    man.files.push_back(fe);

    if (opts.diagnostics && frameNum == diagFrame) {
      if (!writeFloat32Array(fDir / "ww.f32.bin", diagWw, fe, kSemanticWorldWeight, 1, outError)) return false;
      man.files.push_back(fe);
      if (!writeFloat32Array(fDir / "ws.f32.bin", diagWs, fe, kSemanticSurfelWeight, 1, outError)) return false;
      man.files.push_back(fe);
      if (isSurfel) {
        if (!writeFloat32Array(fDir / "surfel_gi.f32.bin", diagSurfelGi, fe, kSemanticSurfelWeighted, 3, outError)) {
          return false;
        }
        man.files.push_back(fe);
      }
    }

    if (!writeManifestAtomic(fDir, man, outError, regionIds)) return false;
    summary.lastOutputDir = fDir;
    summary.lastMeanLuminance = meanLuminanceRgb(giRgb);
  }

  outSummary = std::move(summary);
  return true;
}

}  // namespace atlantis::gi_reference
