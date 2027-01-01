#include "gi_reference_io.h"

#include <algorithm>
#include <atomic>
#include <bit>
#include <charconv>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <iomanip>
#include <locale>
#include <sstream>

namespace atlantis::gi_reference {

namespace {

constexpr std::uint64_t kFnvPrime = 1099511628211ULL;

std::string hex64(std::uint64_t v) {
  char buf[17];
  std::snprintf(buf, sizeof(buf), "%016llx", static_cast<unsigned long long>(v));
  return std::string(buf, 16);
}

std::string jsonEscape(std::string_view s) {
  std::string out;
  out.reserve(s.size() + 8);
  for (unsigned char c : s) {
    switch (c) {
      case '"': out += "\\\""; break;
      case '\\': out += "\\\\"; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (c < 0x20U) {
          char esc[7];
          std::snprintf(esc, sizeof(esc), "\\u%04x", static_cast<unsigned>(c));
          out += esc;
        } else {
          out.push_back(static_cast<char>(c));
        }
    }
  }
  return out;
}

// Lossless shortest IEEE-754 decimal round-trip so compare.py can recompute input_id bit-for-bit (ADR 0404 D2).
std::string fmtFloat(float v) {
  if (v == 0.0f) v = 0.0f;  // normalize -0.0
  char buf[32];
  const auto res = std::to_chars(buf, buf + sizeof(buf), v, std::chars_format::general);
  if (res.ec == std::errc{}) return std::string(buf, res.ptr);
  std::ostringstream oss;
  oss.imbue(std::locale::classic());
  oss << std::setprecision(9) << v;
  return oss.str();
}

std::string fmtDouble(double v) {
  if (v == 0.0) v = 0.0;  // normalize -0.0
  char buf[48];
  const auto res = std::to_chars(buf, buf + sizeof(buf), v, std::chars_format::general);
  if (res.ec == std::errc{}) return std::string(buf, res.ptr);
  std::ostringstream oss;
  oss.imbue(std::locale::classic());
  oss << std::setprecision(17) << v;
  return oss.str();
}

bool writeBinaryChecked(const std::filesystem::path& path, const void* data, std::size_t bytes, std::string& outError) {
  std::error_code ec;
  if (path.has_parent_path()) {
    std::filesystem::create_directories(path.parent_path(), ec);
    if (ec) {
      outError = "Failed to create directory for " + path.string() + ": " + ec.message();
      return false;
    }
  }
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  if (!out.is_open()) {
    outError = "Failed to open for writing: " + path.string();
    return false;
  }
  if (bytes > 0) {
    out.write(static_cast<const char*>(data), static_cast<std::streamsize>(bytes));
  }
  out.flush();
  if (!out.good()) {
    outError = "Write failed: " + path.string();
    return false;
  }
  return true;
}

}  // namespace

void Fnv1a64::updateBytes(const void* data, std::size_t size) noexcept {
  const auto* p = static_cast<const std::uint8_t*>(data);
  for (std::size_t i = 0; i < size; ++i) {
    hash_ ^= static_cast<std::uint64_t>(p[i]);
    hash_ *= kFnvPrime;
  }
}

void Fnv1a64::updateString(std::string_view s) noexcept {
  updateUint64(static_cast<std::uint64_t>(s.size()));
  if (!s.empty()) updateBytes(s.data(), s.size());
}

void Fnv1a64::updateUint32(std::uint32_t v) noexcept {
  const std::uint8_t le[4] = {
      static_cast<std::uint8_t>(v & 0xFFU),
      static_cast<std::uint8_t>((v >> 8U) & 0xFFU),
      static_cast<std::uint8_t>((v >> 16U) & 0xFFU),
      static_cast<std::uint8_t>((v >> 24U) & 0xFFU),
  };
  updateBytes(le, 4);
}

void Fnv1a64::updateInt32(std::int32_t v) noexcept {
  updateUint32(std::bit_cast<std::uint32_t>(v));
}

void Fnv1a64::updateUint64(std::uint64_t v) noexcept {
  std::uint8_t le[8];
  for (int i = 0; i < 8; ++i) {
    le[i] = static_cast<std::uint8_t>((v >> (i * 8)) & 0xFFULL);
  }
  updateBytes(le, 8);
}

void Fnv1a64::updateFloat(float v) noexcept {
  if (v == 0.0f) v = 0.0f;
  updateUint32(std::bit_cast<std::uint32_t>(v));
}

void Fnv1a64::updateDouble(double v) noexcept {
  if (v == 0.0) v = 0.0;
  updateUint64(std::bit_cast<std::uint64_t>(v));
}

std::string Fnv1a64::finishHex() const {
  return hex64(hash_);
}

std::string fnv1a64HexBytes(const void* data, std::size_t size) {
  Fnv1a64 h;
  h.updateBytes(data, size);
  return h.finishHex();
}

std::string computeCornellGeometryDigest(const atlantis::diffuse_gi_oracle::CornellScene& scene,
                                         double partitionThickness) {
  Fnv1a64 h;
  h.updateString("cornell_rects_v1");
  h.updateDouble(partitionThickness);
  h.updateUint32(static_cast<std::uint32_t>(scene.rects.size()));
  for (const auto& r : scene.rects) {
    h.updateInt32(r.surfaceId);
    h.updateDouble(r.center.x);
    h.updateDouble(r.center.y);
    h.updateDouble(r.center.z);
    h.updateDouble(r.u.x);
    h.updateDouble(r.u.y);
    h.updateDouble(r.u.z);
    h.updateDouble(r.v.x);
    h.updateDouble(r.v.y);
    h.updateDouble(r.v.z);
    h.updateDouble(r.normal.x);
    h.updateDouble(r.normal.y);
    h.updateDouble(r.normal.z);
    h.updateDouble(r.halfU);
    h.updateDouble(r.halfV);
    h.updateDouble(r.albedo.x);
    h.updateDouble(r.albedo.y);
    h.updateDouble(r.albedo.z);
  }
  return h.finishHex();
}

std::string computeInputId(const CaptureInputIdentity& id) {
  Fnv1a64 h;
  h.updateString(kCaptureSchema);
  h.updateString(id.caseName);
  h.updateString(id.cameraName);
  h.updateInt32(id.width);
  h.updateInt32(id.height);
  for (float m : id.viewMatrix) h.updateFloat(m);
  for (float m : id.projectionMatrix) h.updateFloat(m);
  h.updateDouble(id.nearZ);
  h.updateDouble(id.farZ);
  h.updateString(id.units);
  h.updateString(id.pixelCenter);
  h.updateString(id.colorSpace);
  h.updateString(id.channelLayout);
  h.updateString(id.materialPolicy);
  h.updateString(id.normalPolicy);
  h.updateString(id.integratorModel);
  h.updateString(id.directLightPolicy);
  h.updateString(id.geometryDigest);
  h.updateDouble(id.lightScale);
  h.updateDouble(id.partitionThickness);
  h.updateUint32(static_cast<std::uint32_t>(id.areaLights.size()));
  for (const auto& l : id.areaLights) {
    for (double x : l.center) h.updateDouble(x);
    for (double x : l.u) h.updateDouble(x);
    for (double x : l.v) h.updateDouble(x);
    for (double x : l.normal) h.updateDouble(x);
    h.updateDouble(l.halfU);
    h.updateDouble(l.halfV);
    for (double x : l.radiance) h.updateDouble(x);
    h.updateDouble(l.range);
    h.updateUint32(l.twoSided ? 1U : 0U);
  }
  // Only append directional/point lights when present so Wave 21A Cornell input_id remains byte-identical.
  if (!id.directionalLights.empty() || !id.pointLights.empty()) {
    h.updateUint32(static_cast<std::uint32_t>(id.directionalLights.size()));
    for (const auto& dl : id.directionalLights) {
      for (double x : dl.direction) h.updateDouble(x);
      for (double x : dl.color) h.updateDouble(x);
      h.updateDouble(dl.intensity);
    }
    h.updateUint32(static_cast<std::uint32_t>(id.pointLights.size()));
    for (const auto& pl : id.pointLights) {
      for (double x : pl.position) h.updateDouble(x);
      h.updateDouble(pl.range);
      for (double x : pl.color) h.updateDouble(x);
      h.updateDouble(pl.intensity);
    }
  }
  return h.finishHex();
}

bool writeFloat32Array(const std::filesystem::path& path, std::span<const float> data, CaptureFileEntry& outEntry,
                       std::string_view semantic, int channels, std::string& outError) {
  for (std::size_t i = 0; i < data.size(); ++i) {
    if (!std::isfinite(data[i])) {
      outError = "Non-finite float at index " + std::to_string(i) + " while writing " + path.string();
      return false;
    }
  }
  const std::size_t bytes = data.size() * sizeof(float);
  if (!writeBinaryChecked(path, data.data(), bytes, outError)) return false;
  outEntry = CaptureFileEntry{
      .name = path.filename().string(),
      .dtype = "f32",
      .channels = channels,
      .bytes = static_cast<std::uint64_t>(bytes),
      .fnv1a64 = fnv1a64HexBytes(data.data(), bytes),
      .semantic = std::string(semantic),
      .complete = true,
  };
  return true;
}

bool writeInt32Array(const std::filesystem::path& path, std::span<const std::int32_t> data, CaptureFileEntry& outEntry,
                     std::string_view semantic, std::string& outError) {
  const std::size_t bytes = data.size() * sizeof(std::int32_t);
  if (!writeBinaryChecked(path, data.data(), bytes, outError)) return false;
  outEntry = CaptureFileEntry{
      .name = path.filename().string(),
      .dtype = "i32",
      .channels = 1,
      .bytes = static_cast<std::uint64_t>(bytes),
      .fnv1a64 = fnv1a64HexBytes(data.data(), bytes),
      .semantic = std::string(semantic),
      .complete = true,
  };
  return true;
}

bool writeUint8Array(const std::filesystem::path& path, std::span<const std::uint8_t> data, CaptureFileEntry& outEntry,
                     std::string_view semantic, std::string& outError) {
  const std::size_t bytes = data.size();
  if (!writeBinaryChecked(path, data.data(), bytes, outError)) return false;
  outEntry = CaptureFileEntry{
      .name = path.filename().string(),
      .dtype = "u8",
      .channels = 1,
      .bytes = static_cast<std::uint64_t>(bytes),
      .fnv1a64 = fnv1a64HexBytes(data.data(), bytes),
      .semantic = std::string(semantic),
      .complete = true,
  };
  return true;
}

bool readFloat32Array(const std::filesystem::path& path, std::size_t expectedCount, std::vector<float>& outData,
                      std::string& outError) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in.is_open()) {
    outError = "Failed to open " + path.string();
    return false;
  }
  const std::streamoff size = in.tellg();
  const std::size_t expectedBytes = expectedCount * sizeof(float);
  if (size < 0 || static_cast<std::size_t>(size) != expectedBytes) {
    outError = "Unexpected byte size for " + path.string();
    return false;
  }
  in.seekg(0);
  outData.resize(expectedCount);
  if (expectedBytes > 0 && !in.read(reinterpret_cast<char*>(outData.data()), size).good()) {
    outError = "Read failed for " + path.string();
    return false;
  }
  for (std::size_t i = 0; i < outData.size(); ++i) {
    if (!std::isfinite(outData[i])) {
      outError = "Non-finite float at index " + std::to_string(i) + " in " + path.string();
      return false;
    }
  }
  return true;
}

bool readInt32Array(const std::filesystem::path& path, std::size_t expectedCount, std::vector<std::int32_t>& outData,
                    std::string& outError) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in.is_open()) {
    outError = "Failed to open " + path.string();
    return false;
  }
  const std::streamoff size = in.tellg();
  const std::size_t expectedBytes = expectedCount * sizeof(std::int32_t);
  if (size < 0 || static_cast<std::size_t>(size) != expectedBytes) {
    outError = "Unexpected byte size for " + path.string();
    return false;
  }
  in.seekg(0);
  outData.resize(expectedCount);
  if (expectedBytes > 0 && !in.read(reinterpret_cast<char*>(outData.data()), size).good()) {
    outError = "Read failed for " + path.string();
    return false;
  }
  return true;
}

bool readUint8Array(const std::filesystem::path& path, std::size_t expectedCount, std::vector<std::uint8_t>& outData,
                    std::string& outError) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in.is_open()) {
    outError = "Failed to open " + path.string();
    return false;
  }
  const std::streamoff size = in.tellg();
  if (size < 0 || static_cast<std::size_t>(size) != expectedCount) {
    outError = "Unexpected byte size for " + path.string();
    return false;
  }
  in.seekg(0);
  outData.resize(expectedCount);
  if (expectedCount > 0 && !in.read(reinterpret_cast<char*>(outData.data()), size).good()) {
    outError = "Read failed for " + path.string();
    return false;
  }
  return true;
}

AlignmentDiffReport computeAlignmentDiff(std::span<const std::int32_t> refIds, std::span<const std::int32_t> gpuIds,
                                         int width, int height) {
  AlignmentDiffReport r{};
  if (width <= 0 || height <= 0) return r;
  const std::size_t total = static_cast<std::size_t>(width) * static_cast<std::size_t>(height);
  if (refIds.size() != total || gpuIds.size() != total) return r;
  r.totalPixels = static_cast<std::uint64_t>(total);

  for (int y = 0; y < height; ++y) {
    for (int x = 0; x < width; ++x) {
      const std::size_t idx = static_cast<std::size_t>(y) * static_cast<std::size_t>(width) + static_cast<std::size_t>(x);
      const std::int32_t refId = refIds[idx];
      const std::int32_t gpuId = gpuIds[idx];

      bool isBoundary = false;
      for (int dy = -1; dy <= 1 && !isBoundary; ++dy) {
        const int ny = y + dy;
        if (ny < 0 || ny >= height) continue;
        for (int dx = -1; dx <= 1; ++dx) {
          if (dx == 0 && dy == 0) continue;
          const int nx = x + dx;
          if (nx < 0 || nx >= width) continue;
          const std::size_t nIdx =
              static_cast<std::size_t>(ny) * static_cast<std::size_t>(width) + static_cast<std::size_t>(nx);
          if (refIds[nIdx] != refId) {
            isBoundary = true;
            break;
          }
        }
      }

      const bool mismatch = (refId != gpuId);
      if (mismatch) {
        ++r.fullMismatchCount;
        if (r.firstMismatches.size() < 8U) {
          r.firstMismatches.push_back(AlignmentMismatchSample{x, y, refId, gpuId});
        }
      }
      if (isBoundary) {
        ++r.boundaryPixels;
      } else {
        ++r.interiorPixels;
        if (mismatch) ++r.interiorMismatchCount;
      }
    }
  }
  r.interiorMatchRate =
      (r.interiorPixels > 0U) ? static_cast<double>(r.interiorPixels - r.interiorMismatchCount) /
                                    static_cast<double>(r.interiorPixels)
                              : 0.0;
  return r;
}

std::string formatManifestJson(const CaptureManifest& m, const std::optional<RegionIds>& regions) {
  std::ostringstream o;
  o.imbue(std::locale::classic());
  auto writeFloatArr = [&](const auto& arr) {
    o << "[";
    for (std::size_t i = 0; i < arr.size(); ++i) o << (i ? ", " : "") << fmtFloat(arr[i]);
    o << "]";
  };
  auto writeDoubleArr = [&](const auto& arr) {
    o << "[";
    for (std::size_t i = 0; i < arr.size(); ++i) o << (i ? ", " : "") << fmtDouble(arr[i]);
    o << "]";
  };

  o << "{\n";
  o << "  \"schema\": \"" << jsonEscape(m.schema) << "\",\n";
  o << "  \"input_id\": \"" << jsonEscape(m.inputId) << "\",\n";
  o << "  \"input\": {\n";
  o << "    \"case\": \"" << jsonEscape(m.input.caseName) << "\",\n";
  o << "    \"camera\": \"" << jsonEscape(m.input.cameraName) << "\",\n";
  o << "    \"width\": " << m.input.width << ",\n";
  o << "    \"height\": " << m.input.height << ",\n";
  o << "    \"view_matrix\": ";
  writeFloatArr(m.input.viewMatrix);
  o << ",\n    \"projection_matrix\": ";
  writeFloatArr(m.input.projectionMatrix);
  o << ",\n    \"near_z\": " << fmtDouble(m.input.nearZ) << ",\n";
  o << "    \"far_z\": " << fmtDouble(m.input.farZ) << ",\n";
  o << "    \"units\": \"" << jsonEscape(m.input.units) << "\",\n";
  o << "    \"pixel_center\": \"" << jsonEscape(m.input.pixelCenter) << "\",\n";
  o << "    \"color_space\": \"" << jsonEscape(m.input.colorSpace) << "\",\n";
  o << "    \"channel_layout\": \"" << jsonEscape(m.input.channelLayout) << "\",\n";
  o << "    \"material_policy\": \"" << jsonEscape(m.input.materialPolicy) << "\",\n";
  o << "    \"normal_policy\": \"" << jsonEscape(m.input.normalPolicy) << "\",\n";
  o << "    \"integrator_model\": \"" << jsonEscape(m.input.integratorModel) << "\",\n";
  o << "    \"direct_light_policy\": \"" << jsonEscape(m.input.directLightPolicy) << "\",\n";
  o << "    \"geometry_digest\": \"" << jsonEscape(m.input.geometryDigest) << "\",\n";
  o << "    \"light_scale\": " << fmtDouble(m.input.lightScale) << ",\n";
  o << "    \"partition_thickness\": " << fmtDouble(m.input.partitionThickness) << ",\n";
  o << "    \"lights\": [\n";
  bool wroteAnyLight = false;
  for (const auto& l : m.input.areaLights) {
    if (wroteAnyLight) o << ",\n";
    wroteAnyLight = true;
    o << "      {\"type\": \"rect_area\", \"center\": ";
    writeDoubleArr(l.center);
    o << ", \"u\": ";
    writeDoubleArr(l.u);
    o << ", \"v\": ";
    writeDoubleArr(l.v);
    o << ", \"normal\": ";
    writeDoubleArr(l.normal);
    o << ", \"half_u\": " << fmtDouble(l.halfU) << ", \"half_v\": " << fmtDouble(l.halfV);
    o << ", \"radiance\": ";
    writeDoubleArr(l.radiance);
    o << ", \"range\": " << fmtDouble(l.range) << ", \"two_sided\": " << (l.twoSided ? "true" : "false") << "}";
  }
  for (const auto& dl : m.input.directionalLights) {
    if (wroteAnyLight) o << ",\n";
    wroteAnyLight = true;
    o << "      {\"type\": \"directional\", \"direction\": ";
    writeDoubleArr(dl.direction);
    o << ", \"color\": ";
    writeDoubleArr(dl.color);
    o << ", \"intensity\": " << fmtDouble(dl.intensity) << "}";
  }
  for (const auto& pl : m.input.pointLights) {
    if (wroteAnyLight) o << ",\n";
    wroteAnyLight = true;
    o << "      {\"type\": \"point\", \"position\": ";
    writeDoubleArr(pl.position);
    o << ", \"range\": " << fmtDouble(pl.range) << ", \"color\": ";
    writeDoubleArr(pl.color);
    o << ", \"intensity\": " << fmtDouble(pl.intensity) << "}";
  }
  if (wroteAnyLight) o << "\n";
  o << "    ]";
  if (regions.has_value()) {
    o << ",\n    \"region_ids\": {"
      << "\"red_wall\": " << regions->redWallId << ", \"green_wall\": " << regions->greenWallId
      << ", \"ceiling\": " << regions->ceilingId << ", \"floor\": " << regions->floorId
      << ", \"back_wall\": " << regions->backWallId << ", \"tall_box_red\": " << regions->tallBoxRedFacingId
      << ", \"tall_box_green\": " << regions->tallBoxGreenFacingId
      << ", \"short_box_green\": " << regions->shortBoxGreenFacingId << "}";
  }
  o << "\n  },\n";

  const auto& g = m.generation;
  o << "  \"generation\": {\n";
  o << "    \"kind\": \"" << jsonEscape(g.kind) << "\",\n";
  o << "    \"git_sha\": \"" << jsonEscape(g.gitSha) << "\",\n";
  o << "    \"build_config\": \"" << jsonEscape(g.buildConfig) << "\",\n";
  o << "    \"platform\": \"" << jsonEscape(g.platform) << "\",\n";
  o << "    \"compiler\": \"" << jsonEscape(g.compiler) << "\",\n";
  o << "    \"backend\": \"" << jsonEscape(g.backend) << "\",\n";
  if (!g.directMode.empty()) {
    o << "    \"direct_mode\": \"" << jsonEscape(g.directMode) << "\",\n";
  }
  if (!g.diagnosticsReplay.empty()) {
    o << "    \"diagnostics_replay\": \"" << jsonEscape(g.diagnosticsReplay) << "\",\n";
  }
  o << "    \"seed\": " << g.seed << ",\n";
  o << "    \"spp\": " << g.spp << ",\n";
  o << "    \"gpu_name\": \"" << jsonEscape(g.gpuName) << "\",\n";
  o << "    \"driver_info\": \"" << jsonEscape(g.driverInfo) << "\",\n";
  o << "    \"variant\": \"" << jsonEscape(g.variant) << "\",\n";
  o << "    \"frame\": " << g.frame << ",\n";
  o << "    \"total_frames\": " << g.totalFrames << ",\n";
  o << "    \"reset_policy\": \"" << jsonEscape(g.resetPolicy) << "\",\n";
  o << "    \"diffuse_gi_mode\": \"" << jsonEscape(g.diffuseGiMode) << "\",\n";
  o << "    \"use_surface_cache\": " << (g.useSurfaceCache ? "true" : "false") << ",\n";
  o << "    \"roma_resolution\": " << g.romaResolution << ",\n";
  o << "    \"probe_dims\": [" << g.probeDims[0] << ", " << g.probeDims[1] << ", " << g.probeDims[2] << "],\n";
  o << "    \"probe_spacing\": " << fmtFloat(g.probeSpacing) << ",\n";
  if (g.volumeHalfExtents[0] > 0.0f && g.volumeHalfExtents[1] > 0.0f && g.volumeHalfExtents[2] > 0.0f) {
    o << "    \"volume_half_extents\": [" << fmtFloat(g.volumeHalfExtents[0]) << ", " << fmtFloat(g.volumeHalfExtents[1])
      << ", " << fmtFloat(g.volumeHalfExtents[2]) << "],\n";
  }
  if (g.voxelSizeXyz[0] > 0.0f && g.voxelSizeXyz[1] > 0.0f && g.voxelSizeXyz[2] > 0.0f) {
    o << "    \"voxel_size_xyz\": [" << fmtFloat(g.voxelSizeXyz[0]) << ", " << fmtFloat(g.voxelSizeXyz[1]) << ", "
      << fmtFloat(g.voxelSizeXyz[2]) << "],\n";
  }
  o << "    \"staggered_stride\": " << g.staggeredStride << ",\n";
  o << "    \"multi_bounce_beta\": " << fmtFloat(g.multiBounceBeta) << ",\n";
  o << "    \"trace_mode\": " << g.traceMode << ",\n";
  o << "    \"surfel_enabled\": " << (g.surfelEnabled ? "true" : "false") << ",\n";
  o << "    \"screen_probe_enabled\": " << (g.screenProbeEnabled ? "true" : "false") << ",\n";
  o << "    \"surfel_cosine_supplement\": " << (g.surfelCosineSupplement ? "true" : "false") << ",\n";
  o << "    \"surfel_capacity\": " << g.surfelCapacity << ",\n";
  o << "    \"active_surfels\": " << g.activeSurfels << ",\n";
  o << "    \"surfel_overflow\": " << g.surfelOverflow << ",\n";
  o << "    \"fallback_or_downgrade\": " << (g.fallbackOrDowngrade ? "true" : "false") << ",\n";
  o << "    \"light_sequence\": \"" << jsonEscape(g.lightSequence) << "\",\n";
  o << "    \"light_shadow_pairing\": \"" << jsonEscape(g.lightShadowPairing) << "\",\n";
  if (g.constantFieldOverride.has_value()) {
    o << "    \"constant_field_override\": " << fmtFloat(*g.constantFieldOverride) << ",\n";
  } else {
    o << "    \"constant_field_override\": null,\n";
  }
  o << "    \"primary_semantic\": \"" << jsonEscape(g.primarySemantic) << "\"\n";
  o << "  },\n";

  if (m.alignment.has_value()) {
    const auto& a = *m.alignment;
    o << "  \"alignment\": {\n";
    o << "    \"total_pixels\": " << a.totalPixels << ",\n";
    o << "    \"full_mismatch_count\": " << a.fullMismatchCount << ",\n";
    o << "    \"boundary_pixels\": " << a.boundaryPixels << ",\n";
    o << "    \"interior_pixels\": " << a.interiorPixels << ",\n";
    o << "    \"interior_mismatch_count\": " << a.interiorMismatchCount << ",\n";
    o << "    \"interior_match_rate\": " << fmtDouble(a.interiorMatchRate) << ",\n";
    o << "    \"first_mismatches\": [";
    for (std::size_t i = 0; i < a.firstMismatches.size(); ++i) {
      const auto& s = a.firstMismatches[i];
      o << (i ? ", " : "") << "{\"x\": " << s.x << ", \"y\": " << s.y << ", \"ref_id\": " << s.refId
        << ", \"gpu_id\": " << s.gpuId << "}";
    }
    o << "]\n  },\n";
  }

  o << "  \"files\": [\n";
  for (std::size_t i = 0; i < m.files.size(); ++i) {
    const auto& f = m.files[i];
    o << "    {\"name\": \"" << jsonEscape(f.name) << "\", \"dtype\": \"" << jsonEscape(f.dtype)
      << "\", \"channels\": " << f.channels << ", \"bytes\": " << f.bytes << ", \"fnv1a64\": \""
      << jsonEscape(f.fnv1a64) << "\", \"semantic\": \"" << jsonEscape(f.semantic)
      << "\", \"complete\": " << (f.complete ? "true" : "false") << "}";
    o << (i + 1 < m.files.size() ? ",\n" : "\n");
  }
  o << "  ]\n";
  o << "}\n";
  return o.str();
}

bool writeManifestAtomic(const std::filesystem::path& dir, const CaptureManifest& manifest, std::string& outError,
                         const std::optional<RegionIds>& regions) {
  std::error_code ec;
  std::filesystem::create_directories(dir, ec);
  if (ec) {
    outError = "Failed to create manifest dir " + dir.string() + ": " + ec.message();
    return false;
  }
  const std::filesystem::path tmpPath = dir / "manifest.json.tmp";
  const std::filesystem::path dstPath = dir / "manifest.json";
  const std::string json = formatManifestJson(manifest, regions);
  if (!writeBinaryChecked(tmpPath, json.data(), json.size(), outError)) return false;

  std::filesystem::rename(tmpPath, dstPath, ec);
  if (ec) {
    // Windows rename fails if destination already exists; remove then retry atomically.
    std::error_code rmEc;
    std::filesystem::remove(dstPath, rmEc);
    ec.clear();
    std::filesystem::rename(tmpPath, dstPath, ec);
    if (ec) {
      outError = "Failed to finalize manifest " + dstPath.string() + ": " + ec.message();
      return false;
    }
  }
  return true;
}

void invalidateManifestIfExists(const std::filesystem::path& targetDir) noexcept {
  if (targetDir.empty()) return;
  std::error_code ec;
  std::filesystem::remove(targetDir / "manifest.json", ec);
}

StagedBundleDir::~StagedBundleDir() {
  if (!active_ || committed_) return;
  std::error_code ec;
  if (!stagingDir_.empty()) std::filesystem::remove_all(stagingDir_, ec);
  if (!targetDir_.empty()) std::filesystem::remove(targetDir_ / "manifest.json", ec);
}

bool StagedBundleDir::begin(const std::filesystem::path& targetDir, std::string& outError) {
  static std::atomic<std::uint64_t> counter{0};
  const std::filesystem::path parent = targetDir.has_parent_path() ? targetDir.parent_path() : std::filesystem::path(".");
  std::error_code ec;
  std::filesystem::create_directories(parent, ec);
  if (ec) {
    outError = "Failed to create parent directory " + parent.string() + ": " + ec.message();
    return false;
  }
  // Invalidate any stale manifest at target immediately so aborted reruns never leave prior data reusable.
  std::filesystem::remove(targetDir / "manifest.json", ec);
  ec.clear();

  const std::uint64_t tick = static_cast<std::uint64_t>(
      std::chrono::steady_clock::now().time_since_epoch().count());
  const std::uint64_t seq = counter.fetch_add(1U, std::memory_order_relaxed);
  const std::string leaf = targetDir.filename().empty() ? "bundle" : targetDir.filename().string();
  stagingDir_ = parent / (".tmp_" + leaf + "_" + std::to_string(tick) + "_" + std::to_string(seq));
  targetDir_ = targetDir;
  std::filesystem::create_directories(stagingDir_, ec);
  if (ec) {
    outError = "Failed to create staging directory " + stagingDir_.string() + ": " + ec.message();
    stagingDir_.clear();
    return false;
  }
  active_ = true;
  committed_ = false;
  return true;
}

bool StagedBundleDir::commit(std::string& outError) {
  if (!active_ || committed_) {
    outError = "StagedBundleDir::commit called in invalid state";
    return false;
  }
  std::error_code ec;
  std::filesystem::path backupDir;
  const bool existed = std::filesystem::exists(targetDir_, ec);
  ec.clear();
  if (existed) {
    backupDir = stagingDir_;
    backupDir += ".old";
    std::filesystem::rename(targetDir_, backupDir, ec);
    if (ec) {
      std::error_code rmEc;
      std::filesystem::remove_all(targetDir_, rmEc);
      backupDir.clear();
      ec.clear();
    }
  }
  std::filesystem::rename(stagingDir_, targetDir_, ec);
  if (ec) {
    if (!backupDir.empty()) {
      std::error_code rmEc;
      std::filesystem::remove_all(backupDir, rmEc);
    }
    outError = "Failed to publish staged bundle to " + targetDir_.string() + ": " + ec.message();
    return false;
  }
  if (!backupDir.empty()) {
    std::error_code rmEc;
    std::filesystem::remove_all(backupDir, rmEc);
  }
  committed_ = true;
  return true;
}

std::string detectBuildConfig() noexcept {
#if defined(NDEBUG)
  return "Release";
#else
  return "Debug";
#endif
}

std::string detectPlatform() noexcept {
#if defined(_WIN32)
  return "win-x64";
#elif defined(__linux__)
  return "linux-x64";
#elif defined(__APPLE__)
  return "macos";
#else
  return "unknown";
#endif
}

std::string detectCompiler() noexcept {
#if defined(_MSC_VER)
  return "msvc-" + std::to_string(_MSC_VER);
#elif defined(__clang__)
  return "clang-" + std::to_string(__clang_major__) + "." + std::to_string(__clang_minor__);
#elif defined(__GNUC__)
  return "gcc-" + std::to_string(__GNUC__) + "." + std::to_string(__GNUC_MINOR__);
#else
  return "unknown";
#endif
}

CaptureInputIdentity makeCornellInputIdentity(const atlantis::diffuse_gi_oracle::CornellScene& scene,
                                              std::string_view caseName, std::string_view cameraName,
                                              const atlantis::diffuse_gi_oracle::CornellCamera& cam, int width,
                                              int height, double lightScale, double partitionThickness) {
  const double aspect = static_cast<double>(width) / static_cast<double>(height);
  CaptureInputIdentity id{};
  id.caseName = std::string(caseName);
  id.cameraName = std::string(cameraName);
  id.width = width;
  id.height = height;
  id.viewMatrix = cam.viewMatrix();
  id.projectionMatrix = cam.projectionMatrix(aspect);
  id.nearZ = cam.nearZ;
  id.farZ = cam.farZ;
  id.geometryDigest = computeCornellGeometryDigest(scene, partitionThickness);
  id.lightScale = lightScale;
  id.partitionThickness = partitionThickness;
  id.areaLights.push_back(CaptureAreaLightMeta{
      .center = {scene.light.center.x, scene.light.center.y, scene.light.center.z},
      .u = {scene.light.u.x, scene.light.u.y, scene.light.u.z},
      .v = {scene.light.v.x, scene.light.v.y, scene.light.v.z},
      .normal = {scene.light.normal.x, scene.light.normal.y, scene.light.normal.z},
      .halfU = scene.light.halfU,
      .halfV = scene.light.halfV,
      .radiance = {scene.light.radiance.x * lightScale, scene.light.radiance.y * lightScale,
                   scene.light.radiance.z * lightScale},
      .range = 1024.0,
      .twoSided = false,
  });
  return id;
}

RegionIds extractCornellRegionIds(const atlantis::diffuse_gi_oracle::CornellScene& scene) noexcept {
  return RegionIds{
      .redWallId = scene.redWallId,
      .greenWallId = scene.greenWallId,
      .ceilingId = scene.ceilingId,
      .floorId = scene.floorId,
      .backWallId = scene.backWallId,
      .tallBoxRedFacingId = scene.tallBoxRedFacingId,
      .tallBoxGreenFacingId = scene.tallBoxGreenFacingId,
      .shortBoxGreenFacingId = scene.shortBoxGreenFacingId,
  };
}

}  // namespace atlantis::gi_reference
