#include "material_import.h"

#include "material_conversion.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/logical_path.h>
#include <atlantis/asset_system/material_source.h>

#include <cgltf.h>

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <map>
#include <optional>
#include <set>
#include <string_view>
#include <system_error>

// Plan 0037 Milestone 4: glTF materials -> .material.txt v6 (ADR-0083 D3)
// and their textures -> cook_manifest.txt lines for the unmodified
// atlantis_asset_cooker (D4; the DDS file's DXGI format stays the colour-space
// authority). Every material imports as pbr_direct_lit.

namespace atlantis::gltf_importer::detail {

namespace {

namespace fs = std::filesystem;
using atlantis::asset_system::MaterialAlphaMode;
using atlantis::asset_system::MaterialKind;
using atlantis::asset_system::MaterialSamplerAddressMode;
using atlantis::asset_system::MaterialSamplerFilter;
using atlantis::asset_system::ParsedMaterialSource;

using CheckResult = atlantis::Result<std::monostate, GltfImportError>;

constexpr std::string_view kWhiteFallbackRelative = "_importer/white_4x4_bc7.dds";
constexpr std::size_t kMaxEmbeddedImageBytes = 32u * 1024u * 1024u;

enum class TextureUsage { Color, Data };

// Where a referenced texture's file is and how the cooker must be told
// about it. Texture logical paths are "<content-root dir name>/<uri>" and
// are cooked with --asset-root=<content root's parent>, so the path the
// cooker hashes is exactly the string the material names. Embedded GLB
// bufferView images (Spec 0240 R3) carry embeddedImageIndex instead of uri
// and are staged under {import_dir}/<name>/_importer/embedded_image_<idx>.<ext>.
struct ResolvedTexture {
  std::string uri;  // decoded, relative to the content root (empty when embedded)
  std::optional<std::size_t> embeddedImageIndex;
  const cgltf_image* embeddedImage = nullptr;
  bool isDds = false;
  const cgltf_sampler* sampler = nullptr;
};

struct EmbeddedImagePayload {
  const unsigned char* bytes = nullptr;
  std::size_t size = 0;
  std::string_view extension;
};

[[nodiscard]] std::string embeddedImageSubKey(std::size_t imageIndex) {
  return "embedded_image/" + std::to_string(imageIndex);
}

[[nodiscard]] atlantis::Result<EmbeddedImagePayload, GltfImportError> validateEmbeddedImage(
    const cgltf_data& data, const cgltf_image& image) {
  using R = atlantis::Result<EmbeddedImagePayload, GltfImportError>;
  const cgltf_buffer_view* view = image.buffer_view;
  if (view == nullptr || view->buffer == nullptr) return R::Err(GltfImportError::TextureWithoutSource);

  const unsigned char* base = static_cast<const unsigned char*>(view->buffer->data);
  std::size_t bufSize = view->buffer->size;
  if (base == nullptr && data.bin != nullptr && data.buffers_count > 0 && view->buffer == &data.buffers[0]) {
    base = static_cast<const unsigned char*>(data.bin);
    bufSize = data.bin_size;
  }
  if (view->offset > bufSize || view->size > bufSize - view->offset) {
    return R::Err(GltfImportError::OutOfRangeAccessor);
  }
  if (view->size == 0 || base == nullptr) return R::Err(GltfImportError::TextureWithoutSource);
  if (view->size > kMaxEmbeddedImageBytes) return R::Err(GltfImportError::UnsupportedTextureFeature);

  const unsigned char* bytes = base + view->offset;
  const std::size_t size = view->size;
  const std::string_view mime =
      (image.mime_type != nullptr && image.mime_type[0] != '\0') ? std::string_view(image.mime_type) : std::string_view{};

  static constexpr unsigned char kPngMagic[8] = {0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A};
  if (size >= sizeof(kPngMagic) && std::memcmp(bytes, kPngMagic, sizeof(kPngMagic)) == 0) {
    if (!mime.empty() && mime != "image/png") return R::Err(GltfImportError::UnsupportedTextureFeature);
    return R::Ok(EmbeddedImagePayload{bytes, size, ".png"});
  }
  if (size >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) {
    if (!mime.empty() && mime != "image/jpeg") return R::Err(GltfImportError::UnsupportedTextureFeature);
    return R::Ok(EmbeddedImagePayload{bytes, size, ".jpg"});
  }
  return R::Err(GltfImportError::UnsupportedTextureFeature);
}

[[nodiscard]] bool jsonIntMember(const char* json, const char* key, long long& out) {
  if (json == nullptr) return false;
  const std::string needle = std::string("\"") + key + "\"";
  const char* p = std::strstr(json, needle.c_str());
  if (p == nullptr) return false;
  p = std::strchr(p + needle.size(), ':');
  if (p == nullptr) return false;
  ++p;
  while (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r') ++p;
  char* end = nullptr;
  out = std::strtoll(p, &end, 10);
  return end != p;
}

[[nodiscard]] std::optional<std::string> decodedUri(const cgltf_image* image) {
  if (image == nullptr || image->uri == nullptr) return std::nullopt;
  std::string uri = image->uri;
  if (uri.rfind("data:", 0) == 0) return std::nullopt;
  std::vector<char> buffer(uri.begin(), uri.end());
  buffer.push_back('\0');
  cgltf_decode_uri(buffer.data());
  return std::string(buffer.data());
}

// MSFT_texture_dds (read through cgltf's generic extension pass-through,
// ADR-0082) wins over the core source image, which in Bistro names PNG/JPG
// files that do not exist upstream.
[[nodiscard]] std::optional<ResolvedTexture> resolveTexture(const cgltf_data& data, const cgltf_texture& texture) {
  ResolvedTexture resolved;
  resolved.sampler = texture.sampler;
  for (cgltf_size e = 0; e < texture.extensions_count; ++e) {
    if (std::strcmp(texture.extensions[e].name, "MSFT_texture_dds") != 0) continue;
    long long source = -1;
    if (!jsonIntMember(texture.extensions[e].data, "source", source) || source < 0 ||
        static_cast<cgltf_size>(source) >= data.images_count) {
      return std::nullopt;
    }
    const auto uri = decodedUri(&data.images[source]);
    if (!uri) return std::nullopt;
    resolved.uri = *uri;
    resolved.isDds = true;
    return resolved;
  }
  const auto uri = decodedUri(texture.image);
  if (uri) {
    resolved.uri = *uri;
    std::string lower = resolved.uri;
    std::transform(lower.begin(), lower.end(), lower.begin(),
                   [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    resolved.isDds = lower.size() > 4 && lower.compare(lower.size() - 4, 4, ".dds") == 0;
    return resolved;
  }
  if (texture.image != nullptr && texture.image->uri == nullptr && texture.image->buffer_view != nullptr &&
      data.images != nullptr && texture.image >= data.images && texture.image < data.images + data.images_count) {
    resolved.embeddedImageIndex = static_cast<std::size_t>(texture.image - data.images);
    resolved.embeddedImage = texture.image;
    resolved.isDds = false;
    return resolved;
  }
  return std::nullopt;
}

// The only material extensions in scope are the three Spec 0037 found in
// Bistro; cgltf parses the other Khronos ones into typed flags, and anything
// it does not know lands in extensions[].
[[nodiscard]] bool hasOutOfScopeExtension(const cgltf_material& m) {
  return m.has_clearcoat || m.has_volume || m.has_ior || m.has_specular || m.has_sheen || m.has_emissive_strength ||
         m.has_iridescence || m.has_diffuse_transmission || m.has_anisotropy || m.has_dispersion || m.unlit ||
         m.extensions_count > 0;
}

struct MaterialTextures {
  const cgltf_texture_view* baseColor = nullptr;
  const cgltf_texture_view* normal = nullptr;
  // Plan 0046 Milestone 1 (ADR-0096): set only when the texture is mapped --
  // a non-zero, in-range emissiveFactor beside it (mapsEmissiveTexture()).
  const cgltf_texture_view* emissive = nullptr;
  // Spec 0288 / ADR 0325: mapped on standard (non-managed) non-spec-gloss,
  // non-BLEND, non-transmission materials.
  const cgltf_texture_view* metallicRoughness = nullptr;
  const cgltf_texture_view* occlusion = nullptr;
};

// Plan 0046 Milestone 1 (ADR-0096, Plan 0046 P5): glTF's emissive is
// factor x texture, so a texture maps exactly when its factor does -- a
// non-zero factor inside [0, 65504]. A zero factor leaves it inert.
[[nodiscard]] bool emissiveFactorInRange(const cgltf_material& m) {
  for (int c = 0; c < 3; ++c) {
    const float component = m.emissive_factor[c];
    if (!std::isfinite(component) || component < 0.0f || component > 65504.0f) return false;
  }
  return true;
}

[[nodiscard]] bool hasNonZeroEmissiveFactor(const cgltf_material& m) {
  return m.emissive_factor[0] != 0.0f || m.emissive_factor[1] != 0.0f || m.emissive_factor[2] != 0.0f;
}

[[nodiscard]] bool mapsEmissiveTexture(const cgltf_material& m) {
  return m.emissive_texture.texture != nullptr && hasNonZeroEmissiveFactor(m) && emissiveFactorInRange(m);
}

[[nodiscard]] bool hasActiveTransmission(const cgltf_material& m) {
  if (!m.has_transmission) return false;
  const float t = m.transmission.transmission_factor;
  return std::isfinite(t) && t > 0.0f && t <= 1.0f;
}

[[nodiscard]] bool mapsPbrDataMaps(const cgltf_material& m) {
  return !m.has_pbr_specular_glossiness && !hasActiveTransmission(m) && m.alpha_mode != cgltf_alpha_mode_blend;
}

[[nodiscard]] MaterialTextures usedTextures(const cgltf_material& m) {
  MaterialTextures used;
  const cgltf_texture_view& base =
      m.has_pbr_specular_glossiness ? m.pbr_specular_glossiness.diffuse_texture : m.pbr_metallic_roughness.base_color_texture;
  if (base.texture != nullptr) used.baseColor = &base;
  if (m.normal_texture.texture != nullptr) used.normal = &m.normal_texture;
  if (mapsEmissiveTexture(m)) used.emissive = &m.emissive_texture;
  if (mapsPbrDataMaps(m)) {
    if (m.pbr_metallic_roughness.metallic_roughness_texture.texture != nullptr) {
      used.metallicRoughness = &m.pbr_metallic_roughness.metallic_roughness_texture;
    }
    if (m.occlusion_texture.texture != nullptr) {
      used.occlusion = &m.occlusion_texture;
    }
  }
  return used;
}

[[nodiscard]] fs::path contentRootDirectory(const fs::path& contentRoot) {
  fs::path root = contentRoot.lexically_normal();
  if (root.filename().empty()) root = root.parent_path();
  return root;
}

[[nodiscard]] std::string textureLogicalPath(const fs::path& contentRoot, const std::string& uri) {
  return contentRootDirectory(contentRoot).filename().string() + "/" + uri;
}

std::optional<std::string> textureSubKey(const fs::path& contentRoot, const std::string& logicalPath) {
  const auto normalized = atlantis::asset_system::normalizeLogicalPath(logicalPath);
  const std::string prefix = contentRootDirectory(contentRoot).filename().string() + "/";
  if (normalized.isErr() || !normalized.value().starts_with(prefix)) return std::nullopt;
  return "texture/" + normalized.value().substr(prefix.size());
}

auto textureAssetGuid(const fs::path& contentRoot, const std::string& logicalPath,
                      const atlantis::asset_system::AssetGuid& root) {
  using GuidResult = atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError>;
  const auto key = textureSubKey(contentRoot, logicalPath);
  return key ? deriveImportAssetGuid(root, *key) : GuidResult::Err(GltfImportError::InvalidAssetSubKey);
}

[[nodiscard]] CheckResult checkTextureView(const cgltf_data& data, const cgltf_texture_view& view,
                                           const fs::path& contentRoot) {
  if (view.texcoord != 0 || view.has_transform) return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
  const auto resolved = resolveTexture(data, *view.texture);
  if (!resolved) return CheckResult::Err(GltfImportError::TextureWithoutSource);
  if (resolved->embeddedImageIndex.has_value()) {
    const auto payload = validateEmbeddedImage(data, *resolved->embeddedImage);
    if (payload.isErr()) return CheckResult::Err(payload.error());
  } else {
    if (atlantis::asset_system::normalizeLogicalPath(textureLogicalPath(contentRoot, resolved->uri)).isErr()) {
      return CheckResult::Err(GltfImportError::TextureWithoutSource);
    }
    std::error_code ec;
    if (!fs::is_regular_file(contentRoot / resolved->uri, ec)) return CheckResult::Err(GltfImportError::MissingTextureFile);
  }
  if (const cgltf_sampler* s = resolved->sampler) {
    if (s->wrap_s != s->wrap_t || s->wrap_s == cgltf_wrap_mode_mirrored_repeat) {
      return CheckResult::Err(GltfImportError::UnsupportedSamplerWrap);
    }
  }
  return CheckResult::Ok(std::monostate{});
}

namespace textured = atlantis::asset_system::textured_gltf;

auto typedTextureViews(const cgltf_material& material) {
  const auto& pbr = material.pbr_metallic_roughness;
  return std::array{&pbr.base_color_texture, &material.normal_texture, &pbr.metallic_roughness_texture};
}

bool supportedManagedSampler(const cgltf_sampler* sampler) {
  if (!sampler) return true;
  const auto minFilter = sampler->min_filter;
  const auto magFilter = sampler->mag_filter;
  return sampler->extensions_count == 0 && sampler->wrap_s == cgltf_wrap_mode_repeat &&
         sampler->wrap_t == cgltf_wrap_mode_repeat &&
         (minFilter == cgltf_filter_type_undefined || minFilter == cgltf_filter_type_linear ||
          minFilter == cgltf_filter_type_linear_mipmap_linear) &&
         (magFilter == cgltf_filter_type_undefined || magFilter == cgltf_filter_type_linear);
}

CheckResult checkTexturedMaterials(const cgltf_data& data, const fs::path& contentRoot) {
  if (data.images_count == 0 || data.images_count > 63 * textured::kRoles.size() || data.textures_count == 0)
    return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
  std::map<std::string, std::size_t> rolesByUri;
  std::set<const cgltf_image*> images;
  std::set<const cgltf_texture*> textures;
  std::uint64_t totalBytes = 0, totalPixels = 0;
  for (std::size_t i = 0; i < data.materials_count; ++i) {
    const auto& m = data.materials[i];
    if (m.alpha_cutoff != 0.5f || (m.normal_texture.texture && m.normal_texture.scale != 1.0f) ||
        m.occlusion_texture.texture || m.emissive_texture.texture)
      return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
    const auto views = typedTextureViews(m);
    for (std::size_t role = 0; role < views.size(); ++role) {
      const auto& view = *views[role];
      if (!view.texture) continue;
      const auto& t = *view.texture;
      if (view.texcoord != 0 || view.has_transform || t.extensions_count || t.has_basisu || t.has_webp ||
          !supportedManagedSampler(t.sampler)) return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
      const auto* image = t.image;
      if (!image || !image->uri || image->buffer_view || image->extensions_count ||
          (image->mime_type && std::string_view(image->mime_type) != "image/png") || !textured::imagePath(image->uri))
        return CheckResult::Err(GltfImportError::TextureWithoutSource);
      textures.insert(&t);
      images.insert(image);
      const auto [entry, inserted] = rolesByUri.emplace(image->uri, role);
      if (!inserted) {
        if (entry->second != role) return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
        continue;
      }
      if (rolesByUri.size() > textured::kMaxImages) return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
      std::error_code ec;
      fs::path path = contentRoot;
      for (const auto& component : fs::path(image->uri)) {
        path /= component;
        if (fs::is_symlink(fs::symlink_status(path, ec)) || ec)
          return CheckResult::Err(GltfImportError::MissingTextureFile);
      }
      if (!fs::is_regular_file(path, ec) || ec) return CheckResult::Err(GltfImportError::MissingTextureFile);
      const auto bytes = fs::file_size(path, ec);
      if (ec || bytes == 0 || bytes > textured::kPngBytes || bytes > textured::kAllPngBytes - totalBytes)
        return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
      std::vector<unsigned char> png(static_cast<std::size_t>(bytes));
      std::ifstream input(path, std::ios::binary);
      if (!input.read(reinterpret_cast<char*>(png.data()), static_cast<std::streamsize>(bytes)) ||
          input.peek() != std::char_traits<char>::eof())
        return CheckResult::Err(GltfImportError::MissingTextureFile);
      const auto info = textured::managedPng(png);
      if (!info) return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
      totalBytes += bytes;
      totalPixels += static_cast<std::uint64_t>(info->width) * info->height;
      if (totalPixels > textured::kTotalPixels) return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
    }
  }
  if (textures.size() != data.textures_count || images.size() != data.images_count)
    return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
  return CheckResult::Ok(std::monostate{});
}

[[nodiscard]] bool isUnitFactor(float value) { return std::isfinite(value) && value >= 0.0f && value <= 1.0f; }

// Maps a glTF sampler onto v6's single per-material filter/address pair.
// No sampler at all (every Bistro texture) means glTF's default: filtering
// is implementation-defined -- Atlantis picks linear -- and wrap is REPEAT.
void applySampler(const cgltf_sampler* sampler, ParsedMaterialSource& source) {
  source.filter = MaterialSamplerFilter::Linear;
  source.addressMode = MaterialSamplerAddressMode::Repeat;
  if (sampler == nullptr) return;
  if (sampler->mag_filter == cgltf_filter_type_nearest) source.filter = MaterialSamplerFilter::Nearest;
  if (sampler->wrap_s == cgltf_wrap_mode_clamp_to_edge) source.addressMode = MaterialSamplerAddressMode::ClampToEdge;
}

// Reads a DDS file's DXGI format from its DX10 header; nullopt for a legacy
// (non-DX10) header or an unreadable file. Heuristic use only (Ruling 4) --
// the cooker's own parser remains the authority.
[[nodiscard]] std::optional<std::uint32_t> ddsDxgiFormat(const fs::path& file) {
  std::ifstream in(file, std::ios::binary);
  unsigned char header[148] = {};
  if (!in.read(reinterpret_cast<char*>(header), sizeof header)) return std::nullopt;
  if (std::memcmp(header + 84, "DX10", 4) != 0) return std::nullopt;
  return static_cast<std::uint32_t>(header[128]) | (static_cast<std::uint32_t>(header[129]) << 8) |
         (static_cast<std::uint32_t>(header[130]) << 16) | (static_cast<std::uint32_t>(header[131]) << 24);
}

[[nodiscard]] std::string formatFloat(double value) {
  char buffer[32];
  std::snprintf(buffer, sizeof buffer, "%.4g", value);
  return buffer;
}

// The texture cook names its artifact after the --stamp stem. Short and
// unique by the texture's manifest position: flattening the whole logical
// path overflows Windows' 260-character path limit for Bistro's deepest
// textures once the cooker appends its metadata/temp suffixes.
[[nodiscard]] std::string stampStem(std::size_t index, const std::string& logicalPath) {
  std::string basename = logicalPath.substr(logicalPath.rfind('/') + 1);
  const auto dot = basename.rfind('.');
  if (dot != std::string::npos) basename.resize(dot);
  char prefix[32];
  std::snprintf(prefix, sizeof prefix, "t%03zu_", index);
  return prefix + basename;
}

[[nodiscard]] bool writeFile(const fs::path& path, const void* data, std::size_t size) {
  std::error_code ec;
  fs::create_directories(path.parent_path(), ec);
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  if (!out.is_open()) return false;
  out.write(static_cast<const char*>(data), static_cast<std::streamsize>(size));
  out.flush();
  return out.good();
}

}  // namespace

std::string materialLogicalPath(const std::string& name, std::size_t index) {
  return name + "/materials/" + std::to_string(index) + ".material.txt";
}

std::vector<unsigned char> whiteFallbackDds() {
  std::vector<unsigned char> bytes(148 + 16, 0);
  auto put32 = [&](std::size_t offset, std::uint32_t value) {
    for (int b = 0; b < 4; ++b) bytes[offset + b] = static_cast<unsigned char>(value >> (8 * b));
  };
  std::memcpy(bytes.data(), "DDS ", 4);
  put32(4, 124);          // dwSize
  put32(8, 0x00081007);   // CAPS | HEIGHT | WIDTH | PIXELFORMAT | LINEARSIZE
  put32(12, 4);           // height
  put32(16, 4);           // width
  put32(20, 16);          // linear size: one 16-byte block
  put32(76, 32);          // DDPIXELFORMAT.dwSize
  put32(80, 0x4);         // DDPF_FOURCC
  std::memcpy(bytes.data() + 84, "DX10", 4);
  put32(108, 0x1000);     // DDSCAPS_TEXTURE
  put32(128, 100);        // DXGI_FORMAT_BC7_UNORM_SRGB: a base-colour stand-in (Spec 0046 Q8)
  put32(132, 3);          // D3D10_RESOURCE_DIMENSION_TEXTURE2D
  put32(140, 1);          // arraySize
  // One BC7 mode-6 block: all eight 7-bit endpoints 127 with both p-bits 1
  // (so every endpoint channel is 255) and all indices 0 -> opaque white.
  const unsigned char block[16] = {0xC0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01, 0, 0, 0, 0, 0, 0, 0};
  std::memcpy(bytes.data() + 148, block, sizeof block);
  return bytes;
}

atlantis::Result<std::monostate, GltfImportError> checkMaterials(const cgltf_data& data, const fs::path& contentRoot,
                                                                 bool texturedGroup) {
  std::map<std::string, TextureUsage> usageByUri;
  for (cgltf_size i = 0; i < data.materials_count; ++i) {
    const cgltf_material& m = data.materials[i];
    if (hasOutOfScopeExtension(m)) return CheckResult::Err(GltfImportError::UnsupportedMaterialExtension);

    const float* factors[] = {m.pbr_metallic_roughness.base_color_factor, m.pbr_specular_glossiness.diffuse_factor};
    for (const float* f : factors) {
      for (int c = 0; c < 4; ++c) {
        if (!isUnitFactor(f[c])) return CheckResult::Err(GltfImportError::InvalidMaterialFactor);
      }
    }
    for (int c = 0; c < 3; ++c) {
      if (!isUnitFactor(m.pbr_specular_glossiness.specular_factor[c])) {
        return CheckResult::Err(GltfImportError::InvalidMaterialFactor);
      }
    }
    if (!isUnitFactor(m.pbr_metallic_roughness.metallic_factor) ||
        !isUnitFactor(m.pbr_metallic_roughness.roughness_factor) ||
        !isUnitFactor(m.pbr_specular_glossiness.glossiness_factor)) {
      return CheckResult::Err(GltfImportError::InvalidMaterialFactor);
    }

    if (texturedGroup) continue;
    const MaterialTextures used = usedTextures(m);
    for (const auto& [view, usage] : {std::pair{used.baseColor, TextureUsage::Color},
                                      std::pair{used.normal, TextureUsage::Data},
                                      std::pair{used.emissive, TextureUsage::Color},
                                      std::pair{used.metallicRoughness, TextureUsage::Data},
                                      std::pair{used.occlusion, TextureUsage::Data}}) {
      if (view == nullptr) continue;
      const auto check = checkTextureView(data, *view, contentRoot);
      if (check.isErr()) return check;
      // A PNG/JPG is cooked with an explicit colour space, and one logical
      // path can only carry one; a DDS decides its own (DXGI) and is exempt.
      const auto resolved = resolveTexture(data, *view->texture);
      if (!resolved->isDds) {
        const std::string usageKey = resolved->embeddedImageIndex.has_value()
                                         ? ("#" + embeddedImageSubKey(*resolved->embeddedImageIndex))
                                         : resolved->uri;
        const auto [it, inserted] = usageByUri.emplace(usageKey, usage);
        if (!inserted && it->second != usage) return CheckResult::Err(GltfImportError::UnsupportedTextureFeature);
      }
    }
  }
  if (texturedGroup) return checkTexturedMaterials(data, contentRoot);
  return CheckResult::Ok(std::monostate{});
}

CheckResult collectMaterialAssetGuids(const cgltf_data& data, const fs::path& contentRoot,
                                     const atlantis::asset_system::AssetGuid& root,
                                     std::vector<atlantis::asset_system::AssetGuid>& guids,
                                     const ManagedImportKeys* keys) {
  for (cgltf_size i = 0; i < data.materials_count; ++i) {
    guids.push_back(atlantis::asset_system::deriveAssetGuid(root, materialSubKey(i, keys)));
    const auto used = usedTextures(data.materials[i]);
    if (!used.baseColor) guids.push_back(atlantis::asset_system::deriveAssetGuid(root, "fallback/white"));
    if (keys && keys->textured) {
      const auto views = typedTextureViews(data.materials[i]);
      for (std::size_t role = 0; role < views.size(); ++role) {
        if (const auto* texture = views[role]->texture)
          guids.push_back(atlantis::asset_system::deriveAssetGuid(root, textured::textureKey(role, texture->image->uri)));
      }
      continue;
    }
    for (const auto* view : {used.baseColor, used.normal, used.emissive, used.metallicRoughness, used.occlusion}) {
      if (!view) continue;
      const auto resolved = resolveTexture(data, *view->texture);
      if (!resolved) return CheckResult::Err(GltfImportError::TextureWithoutSource);
      if (resolved->embeddedImageIndex.has_value()) {
        const auto guid = deriveImportAssetGuid(root, embeddedImageSubKey(*resolved->embeddedImageIndex));
        if (guid.isErr()) return CheckResult::Err(guid.error());
        guids.push_back(guid.value());
      } else {
        const auto guid = textureAssetGuid(contentRoot, textureLogicalPath(contentRoot, resolved->uri), root);
        if (guid.isErr()) return CheckResult::Err(guid.error());
        guids.push_back(guid.value());
      }
    }
  }
  return CheckResult::Ok(std::monostate{});
}

atlantis::Result<std::monostate, GltfImportError> writeMaterials(const cgltf_data& data, const fs::path& contentRoot,
                                                                 const fs::path& stagingDir, const std::string& name,
                                                                 const atlantis::asset_system::AssetGuid& importRoot,
                                                                 const std::string& importRootId,
                                                                 GltfImportSummary& summary,
                                                                 std::vector<std::string>& reportLines,
                                                                 std::vector<std::string>& manifestLines,
                                                                 const ManagedImportKeys* keys) {
  // Textures in first-reference order, deduplicated by logical path.
  struct TextureEntry {
    std::string logicalPath;
    std::string source;     // manifest --source (placeholder-prefixed)
    std::string assetRoot;  // manifest --asset-root placeholder
    bool isDds = false;
    TextureUsage usage = TextureUsage::Color;
    atlantis::asset_system::AssetGuid guid;
    std::string typedKey{};
    std::string explicitSubKey{};
    bool isNormal = false;
  };
  std::vector<TextureEntry> textures;
  std::map<std::string, std::size_t> textureIndex;
  auto addTexture = [&](TextureEntry entry) {
    const auto [it, inserted] = textureIndex.emplace(entry.logicalPath, textures.size());
    if (inserted) {
      textures.push_back(std::move(entry));
    } else if (!entry.isNormal) {
      textures[it->second].isNormal = false;
    }
  };
  std::set<std::size_t> writtenEmbeddedImages;
  auto bindResolvedTexture = [&](const ResolvedTexture& resolved, TextureUsage usage, bool isNormal = false)
      -> atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError> {
    using GuidResult = atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError>;
    if (resolved.embeddedImageIndex.has_value()) {
      const std::size_t imgIdx = *resolved.embeddedImageIndex;
      const auto payload = validateEmbeddedImage(data, *resolved.embeddedImage);
      if (payload.isErr()) return GuidResult::Err(payload.error());
      const std::string subKey = embeddedImageSubKey(imgIdx);
      const auto guid = deriveImportAssetGuid(importRoot, subKey);
      if (guid.isErr()) return GuidResult::Err(guid.error());
      const std::string logical =
          name + "/_importer/embedded_image_" + std::to_string(imgIdx) + std::string(payload.value().extension);
      if (writtenEmbeddedImages.insert(imgIdx).second) {
        if (!writeFile(stagingDir / logical, payload.value().bytes, payload.value().size)) {
          return GuidResult::Err(GltfImportError::OutputWriteFailed);
        }
      }
      addTexture({logical, "{import_dir}/" + logical, "{import_dir}", false, usage, guid.value(), {}, subKey,
                  isNormal});
      return GuidResult::Ok(guid.value());
    }
    const std::string logical = textureLogicalPath(contentRoot, resolved.uri);
    const auto guid = textureAssetGuid(contentRoot, logical, importRoot);
    if (guid.isErr()) return GuidResult::Err(guid.error());
    addTexture({logical, "{content_parent}/" + logical, "{content_parent}", resolved.isDds, usage, guid.value(), {},
                {}, isNormal});
    return GuidResult::Ok(guid.value());
  };

  std::vector<std::string> materialManifest;
  const std::string whiteLogical = name + "/" + std::string(kWhiteFallbackRelative);
  const auto whiteGuid = deriveImportAssetGuid(importRoot, "fallback/white");
  if (whiteGuid.isErr()) return CheckResult::Err(whiteGuid.error());
  const bool texturedGroup = keys && keys->textured;
  const auto addTypedTexture = [&](const cgltf_texture_view& view, std::size_t role) {
    const std::string uri = view.texture->image->uri;
    const auto logical = textureLogicalPath(contentRoot, uri);
    const auto key = textured::textureKey(role, uri);
    const auto guid = atlantis::asset_system::deriveAssetGuid(importRoot, key);
    addTexture({logical, "{content_parent}/" + logical, "{content_parent}", false,
                role == 0 ? TextureUsage::Color : TextureUsage::Data, guid, key});
    return guid;
  };
  std::size_t samplerDefaulted = 0;

  for (cgltf_size i = 0; i < data.materials_count; ++i) {
    const cgltf_material& m = data.materials[i];
    const std::string label = "material_" + std::to_string(i) + (m.name != nullptr ? std::string(" (") + m.name + ")" : "");
    const MaterialTextures used = usedTextures(m);

    ParsedMaterialSource source;
    source.kind = MaterialKind::PbrDirectLit;
    const auto subKey = materialSubKey(i, keys);
    const auto materialGuid = deriveImportAssetGuid(importRoot, subKey);
    if (materialGuid.isErr()) return CheckResult::Err(materialGuid.error());
    std::vector<std::string> dropped;

    if (m.has_pbr_specular_glossiness) {
      const auto& sg = m.pbr_specular_glossiness;
      if (sg.specular_glossiness_texture.texture != nullptr) {
        // Ruling 2: the formula works on factors only, and with a texture
        // present those are multipliers (default 1) that would make the
        // material a pure metal. Dielectric fallback, texture dropped.
        for (int c = 0; c < 4; ++c) source.baseColorFactor[c] = sg.diffuse_factor[c];
        source.metallicFactor = 0.0f;
        source.roughnessFactor = std::clamp(1.0f - sg.glossiness_factor, 0.0f, 1.0f);
        summary.materialsSpecGlossTextureFallback += 1;
        reportLines.push_back(label + ": specularGlossinessTexture dropped; dielectric fallback metallic=0 roughness=" +
                              formatFloat(source.roughnessFactor) + " (Ruling 2)");
      } else {
        SpecularGlossinessFactors in;
        for (int c = 0; c < 4; ++c) in.diffuse[c] = sg.diffuse_factor[c];
        for (int c = 0; c < 3; ++c) in.specular[c] = sg.specular_factor[c];
        in.glossiness = sg.glossiness_factor;
        const MetallicRoughnessFactors out = convertSpecularGlossiness(in);
        for (int c = 0; c < 4; ++c) source.baseColorFactor[c] = out.baseColor[c];
        source.metallicFactor = out.metallic;
        source.roughnessFactor = out.roughness;
        summary.materialsSpecGlossFormula += 1;
        reportLines.push_back(label + ": spec-gloss factors converted (D3, Khronos formula): metallic=" +
                              formatFloat(out.metallic) + " roughness=" + formatFloat(out.roughness));
      }
    } else {
      const auto& mr = m.pbr_metallic_roughness;
      for (int c = 0; c < 4; ++c) source.baseColorFactor[c] = mr.base_color_factor[c];
      source.metallicFactor = mr.metallic_factor;
      source.roughnessFactor = mr.roughness_factor;
      summary.materialsMetallicRoughness += 1;
      if (!texturedGroup && mr.metallic_roughness_texture.texture != nullptr && used.metallicRoughness == nullptr) {
        dropped.push_back("metallicRoughnessTexture");
      }
    }

    // Spec 0046 ruling Q3 (Plan 0046 P6): transmission renders as blend at
    // alpha 1 - transmissionFactor -- ADR-0083 D3's mapping with its value
    // supplied, closing Spec 0042 O3. Bistro's glass is glTF OPAQUE, so this
    // is decided here, not by the alphaMode block below. A zero factor is
    // no transmission and changes nothing; the texture stays dropped.
    if (m.has_transmission) {
      summary.materialsTransmission += 1;
      const float transmission = m.transmission.transmission_factor;
      if (std::isfinite(transmission) && transmission > 0.0f && transmission <= 1.0f) {
        source.alphaMode = MaterialAlphaMode::Blend;
        source.baseColorFactor[3] *= 1.0f - transmission;
        reportLines.push_back(label + ": KHR_materials_transmission factor " + formatFloat(transmission) +
                              " mapped to BLEND, baseColorFactor alpha " + formatFloat(source.baseColorFactor[3]) +
                              " (alpha x (1 - transmission), Spec 0046 Q3)");
      } else {
        reportLines.push_back(label + ": KHR_materials_transmission factor " + formatFloat(transmission) +
                              " not mapped (outside (0, 1]); imported opaque (Spec 0046 Q3)");
      }
      if (m.transmission.transmission_texture.texture != nullptr) dropped.push_back("transmissionTexture");
    }

    // Base colour texture, or the white fallback (Ruling 7).
    const cgltf_sampler* sampler = nullptr;
    if (texturedGroup && used.baseColor) {
      source.textureAsset = addTypedTexture(*used.baseColor, 0);
    } else if (used.baseColor != nullptr) {
      const ResolvedTexture resolved = *resolveTexture(data, *used.baseColor->texture);
      const auto guid = bindResolvedTexture(resolved, TextureUsage::Color);
      if (guid.isErr()) return CheckResult::Err(guid.error());
      source.textureAsset = guid.value();
      sampler = resolved.sampler;
    } else {
      source.textureAsset = whiteGuid.value();
      summary.materialsWhiteFallback += 1;
      reportLines.push_back(label + ": no base-color texture; white 4x4 BC7 fallback (Ruling 7)");
      addTexture({whiteLogical, "{import_dir}/" + whiteLogical, "{import_dir}", true, TextureUsage::Color,
                  whiteGuid.value(), {}, "fallback/white"});
    }
    if (texturedGroup && used.normal) {
      source.normalMapAsset = addTypedTexture(*used.normal, 1);
    } else if (used.normal != nullptr) {
      const ResolvedTexture resolved = *resolveTexture(data, *used.normal->texture);
      const auto guid = bindResolvedTexture(resolved, TextureUsage::Data, /*isNormal=*/true);
      if (guid.isErr()) return CheckResult::Err(guid.error());
      source.normalMapAsset = guid.value();
      if (sampler == nullptr) sampler = resolved.sampler;
      if (m.normal_texture.scale != 1.0f) dropped.push_back("normalTexture.scale=" + formatFloat(m.normal_texture.scale));
    }
    if (texturedGroup && m.pbr_metallic_roughness.metallic_roughness_texture.texture) {
      source.metallicRoughnessMapAsset = addTypedTexture(m.pbr_metallic_roughness.metallic_roughness_texture, 2);
    } else if (!texturedGroup) {
      if (used.metallicRoughness != nullptr) {
        const ResolvedTexture resolved = *resolveTexture(data, *used.metallicRoughness->texture);
        const auto guid = bindResolvedTexture(resolved, TextureUsage::Data);
        if (guid.isErr()) return CheckResult::Err(guid.error());
        source.metallicRoughnessMapAsset = guid.value();
        if (sampler == nullptr) sampler = resolved.sampler;
        const std::string labelPath = resolved.embeddedImageIndex.has_value()
                                          ? embeddedImageSubKey(*resolved.embeddedImageIndex)
                                          : textureLogicalPath(contentRoot, resolved.uri);
        reportLines.push_back(label + ": metallicRoughnessTexture mapped " + labelPath + " (Spec 0288)");
      }
      if (used.occlusion != nullptr) {
        const ResolvedTexture resolved = *resolveTexture(data, *used.occlusion->texture);
        const auto guid = bindResolvedTexture(resolved, TextureUsage::Data);
        if (guid.isErr()) return CheckResult::Err(guid.error());
        source.occlusionMapAsset = guid.value();
        if (sampler == nullptr) sampler = resolved.sampler;
        const std::string labelPath = resolved.embeddedImageIndex.has_value()
                                          ? embeddedImageSubKey(*resolved.embeddedImageIndex)
                                          : textureLogicalPath(contentRoot, resolved.uri);
        reportLines.push_back(label + ": occlusionTexture mapped " + labelPath + " (Spec 0288)");
        if (m.occlusion_texture.scale != 1.0f) {
          dropped.push_back("occlusionTexture.strength=" + formatFloat(m.occlusion_texture.scale));
        }
      }
    }
    if (sampler == nullptr) samplerDefaulted += 1;
    applySampler(sampler, source);

    // Spec 0041 Requirement 8 (rulings O3, Q3), widened by Plan 0046
    // Milestone 1 (ADR-0096, Plan 0046 P5): material v9 has both
    // destinations, emissiveFactor and emissive_texture. An in-range factor
    // is mapped, with its texture when it has one; a factor outside
    // [0, 65504] (or non-finite) is dropped with its texture rather than
    // failing the whole cook later. A texture with a zero factor is inert
    // under glTF's factor x texture rule and is not mapped. Each case gets
    // its own report line.
    const bool hasEmissiveFactor = hasNonZeroEmissiveFactor(m);
    const bool hasEmissiveTexture = m.emissive_texture.texture != nullptr;
    if (hasEmissiveFactor) {
      const std::string factorText = "emissiveFactor=(" + formatFloat(m.emissive_factor[0]) + "," +
                                     formatFloat(m.emissive_factor[1]) + "," + formatFloat(m.emissive_factor[2]) + ")";
      if (!emissiveFactorInRange(m)) {
        reportLines.push_back(label + ": " + factorText + " dropped" +
                              (hasEmissiveTexture ? std::string(" with its emissiveTexture") : std::string()) +
                              ", outside the emissive range [0, 65504] (Spec 0041 R8)");
      } else {
        for (int c = 0; c < 3; ++c) source.emissiveFactor[c] = m.emissive_factor[c];
        if (used.emissive != nullptr) {
          const ResolvedTexture resolved = *resolveTexture(data, *used.emissive->texture);
          const auto guid = bindResolvedTexture(resolved, TextureUsage::Color);
          if (guid.isErr()) return CheckResult::Err(guid.error());
          source.emissiveTextureAsset = guid.value();
          const std::string labelPath = resolved.embeddedImageIndex.has_value()
                                            ? embeddedImageSubKey(*resolved.embeddedImageIndex)
                                            : textureLogicalPath(contentRoot, resolved.uri);
          reportLines.push_back(label + ": " + factorText + " mapped with emissiveTexture " + labelPath + " (ADR-0096)");
        } else {
          reportLines.push_back(label + ": " + factorText + " mapped (Spec 0041 R8)");
        }
      }
    } else if (hasEmissiveTexture) {
      reportLines.push_back(label + ": emissiveTexture inert (emissiveFactor 0), not mapped (ADR-0096)");
    }

    // Spec 0042 Requirement 9 (ruling O1): MASK -> Mask + alphaCutoff
    // (cgltf fills glTF's 0.5 default when the file omits it), BLEND ->
    // Blend, and a cutoff outside [0, 1] keeps the 0.5 default rather than
    // failing the whole cook later. A transmission material's mode was
    // already decided above (Spec 0046 Q3), so its alphaMode is not mapped.
    // Each case gets its own report line.
    if (m.alpha_mode == cgltf_alpha_mode_mask || m.alpha_mode == cgltf_alpha_mode_blend) {
      const bool isMask = m.alpha_mode == cgltf_alpha_mode_mask;
      const std::string modeText = isMask ? "alphaMode=MASK alphaCutoff=" + formatFloat(m.alpha_cutoff)
                                          : std::string("alphaMode=BLEND");
      if (m.has_transmission) {
        reportLines.push_back(label + ": " + modeText + " not mapped, transmission decides the mode (Spec 0046 Q3)");
      } else if (!isMask) {
        source.alphaMode = MaterialAlphaMode::Blend;
        reportLines.push_back(label + ": " + modeText + " mapped (Spec 0042 R9)");
      } else {
        source.alphaMode = MaterialAlphaMode::Mask;
        const float cutoff = m.alpha_cutoff;
        if (std::isfinite(cutoff) && cutoff >= 0.0f && cutoff <= 1.0f) {
          source.alphaCutoff = cutoff;
          reportLines.push_back(label + ": " + modeText + " mapped (Spec 0042 R9)");
        } else {
          reportLines.push_back(label + ": " + modeText +
                                " mapped as MASK, cutoff outside [0, 1] replaced by 0.5 (Spec 0042 R9)");
        }
      }
    }

    // Spec 0288 / ADR 0241: doubleSided on standard masked normal-mapped PBR materials
    // maps to backface_normal: mirror; all other doubleSided cases keep Ruling 3 reporting.
    if (m.double_sided) {
      if (!texturedGroup && source.kind == MaterialKind::PbrDirectLit &&
          source.alphaMode == MaterialAlphaMode::Mask && source.normalMapAsset.has_value()) {
        source.mirrorBackfaceNormal = true;
        reportLines.push_back(label + ": doubleSided mapped to backface_normal=mirror (Spec 0288)");
      } else {
        dropped.push_back("doubleSided");
      }
    }
    if (m.occlusion_texture.texture != nullptr && (texturedGroup || used.occlusion == nullptr)) {
      dropped.push_back("occlusionTexture");
    }
    if (!dropped.empty()) {
      std::string line = label + ": no v9 destination, dropped (Ruling 3):";
      for (const std::string& d : dropped) line += " " + d;
      reportLines.push_back(line);
    }

    const std::string text = atlantis::asset_system::serializeMaterialSource(source);
    const std::string logical = keys ? name + "/materials/key_" + keys->materials[i] + ".material.txt"
                                     : materialLogicalPath(name, i);
    if (!writeFile(stagingDir / logical, text.data(), text.size())) {
      return CheckResult::Err(GltfImportError::OutputWriteFailed);
    }
    materialManifest.push_back("--kind=material --source={import_dir}/" + logical +
                               " --asset-root={import_dir} --output-dir={cooked_dir} --guid=" +
                               atlantis::asset_system::toString(materialGuid.value()) + " --catalog-id=" +
                               importRootId + "#" + subKey);
    summary.materialCount += 1;
  }

  if (summary.materialsWhiteFallback > 0) {
    const std::vector<unsigned char> dds = whiteFallbackDds();
    if (!writeFile(stagingDir / whiteLogical, dds.data(), dds.size())) {
      return CheckResult::Err(GltfImportError::OutputWriteFailed);
    }
  }

  if (samplerDefaulted > 0) {
    reportLines.push_back("sampler: " + std::to_string(samplerDefaulted) +
                          " materials' textures reference no glTF sampler; glTF default applied -> filter linear "
                          "(implementation-defined in glTF), address repeat");
  }

  // Plan 0037 Ruling 4, narrowed by Spec 0046 Q8 (ruled 2026-09-26): a DDS
  // mapped as colour (base colour or emissive) holds sRGB-encoded colour
  // whatever its DXGI tag, so its cook line carries --color-space=srgb; one
  // tagged BC7_UNORM (99) is reported as overridden. A normal map keeps its
  // file's tag (no flag).
  const fs::path contentParent = contentRootDirectory(contentRoot).parent_path();
  for (const TextureEntry& t : textures) {
    if (!t.isDds || t.usage != TextureUsage::Color || t.assetRoot != "{content_parent}") continue;
    const auto dxgi = ddsDxgiFormat(contentParent / t.logicalPath);
    if (dxgi && *dxgi == 100) continue;
    summary.colorSpaceWarnings += 1;
    reportLines.push_back("colour-space override (Spec 0046 Q8): " + t.logicalPath + " is DXGI " +
                          (dxgi ? std::to_string(*dxgi) : std::string("unknown")) +
                          ", not BC7_UNORM_SRGB (100); used as colour, so cooked as sRGB");
  }

  for (std::size_t i = 0; i < textures.size(); ++i) {
    const TextureEntry& t = textures[i];
    const auto stamp = t.typedKey.empty() ? stampStem(i, t.logicalPath) : "t-" + atlantis::asset_system::toString(t.guid);
    std::string line = "--kind=texture --source=" + t.source + " --asset-root=" + t.assetRoot +
                       " --output-dir={cooked_dir} --stamp={cooked_dir}/" + stamp + ".stamp";
    if (!t.isDds) {
      line += t.usage == TextureUsage::Color ? " --color-space=srgb" : " --color-space=unorm";
      if (t.isNormal) line += " --texture-usage=normal";
    } else if (t.usage == TextureUsage::Color) {
      line += " --color-space=srgb";  // Spec 0046 Q8: overrides a DXGI 99 tag
    }
    line += " --guid=" + atlantis::asset_system::toString(t.guid);  // Plan 0047 P7
    // Plan 0047 P12: the sub-key the GUID was derived from (texture/<uri>
    // was already checked when the GUID was derived).
    const auto key = t.typedKey.empty()
        ? (!t.explicitSubKey.empty() ? t.explicitSubKey : *textureSubKey(contentRoot, t.logicalPath))
        : t.typedKey;
    line += " --catalog-id=" + importRootId + "#" + key;
    manifestLines.push_back(line);
  }
  summary.texturesReferenced += static_cast<std::uint32_t>(textures.size());
  manifestLines.insert(manifestLines.end(), materialManifest.begin(), materialManifest.end());

  reportLines.push_back("materials: " + std::to_string(summary.materialCount) + " (spec-gloss formula " +
                        std::to_string(summary.materialsSpecGlossFormula) + ", spec-gloss texture fallback " +
                        std::to_string(summary.materialsSpecGlossTextureFallback) + ", metallic-roughness " +
                        std::to_string(summary.materialsMetallicRoughness) + "; transmission " +
                        std::to_string(summary.materialsTransmission) + ", white base-color fallback " +
                        std::to_string(summary.materialsWhiteFallback) + "); textures referenced " +
                        std::to_string(summary.texturesReferenced) + "; colour-space warnings " +
                        std::to_string(summary.colorSpaceWarnings));
  return CheckResult::Ok(std::monostate{});
}

}  // namespace atlantis::gltf_importer::detail
