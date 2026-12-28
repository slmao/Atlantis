#include <atlantis/asset_system/scene_source.h>

#include <atlantis/assert.h>
#include <atlantis/asset_system/scene_semantic_schema.h>

#include <algorithm>
#include <array>
#include <bit>
#include <charconv>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <system_error>

namespace atlantis::asset_system {

namespace {

// Plan 0031: version 4 adds the optional camera_exposure_ev= token
// (15-token node case, below). Plan 0043: version 5 adds the optional
// camera fog group (kFogPrefix, below). Plan 0044: version 6 adds the
// optional camera bloom group (kBloomPrefix, below). Versions 1-5 are all
// rejected outright by the version-line check immediately below -- no
// dual-version reader.
// Plan 0047 P9: version 7 adds guid=<entity guid> after node_id= and makes
// mesh=/material= AssetGuids.
constexpr std::string_view kVersionLine = "atlantis_scene_source_version: 8";
constexpr std::string_view kLegacyVersionLine = "atlantis_scene_source_version: 7";
constexpr std::string_view kPrefabVersionLine = "atlantis_scene_source_version: 9";
constexpr std::string_view kPrefabBaselineVersionLine = "atlantis_scene_source_version: 10";
constexpr std::string_view kEnvironmentVersionLine = "atlantis_scene_source_version: 11";
constexpr std::string_view kLocalShadowVersionLine = "atlantis_scene_source_version: 12";
constexpr std::string_view kPlanarReflectionVersionLine = "atlantis_scene_source_version: 13";
constexpr std::string_view kAmbientOcclusionVersionLine = "atlantis_scene_source_version: 16";
constexpr std::string_view kAmbientOcclusionPrefix = "ambient_occlusion=";
constexpr std::string_view kTemporalAntialiasingVersionLine = "atlantis_scene_source_version: 17";
constexpr std::string_view kTemporalAntialiasingPrefix = "temporal_antialiasing=";
constexpr std::string_view kScreenSpaceDiffuseGiVersionLine = "atlantis_scene_source_version: 18";
constexpr std::string_view kLookLutVersionLine = "atlantis_scene_source_version: 19";
constexpr std::string_view kDepthOfFieldVersionLine = "atlantis_scene_source_version: 20";
constexpr std::string_view kDepthOfFieldPrefix = "depth_of_field=";
constexpr std::string_view kLookLutPrefix = "look_lut=";
constexpr std::string_view kScreenSpaceDiffuseGiPrefix = "screen_space_diffuse_gi=";
constexpr std::string_view kBlackSkyVersionLine = "atlantis_scene_source_version: 22";
constexpr std::string_view kShadowPcfVersionLine = "atlantis_scene_source_version: 23";
constexpr std::string_view kLensVersionLine = "atlantis_scene_source_version: 24";
constexpr std::string_view kAmbientOcclusionParamsVersionLine = "atlantis_scene_source_version: 25";
constexpr std::string_view kShadowCascadesVersionLine = "atlantis_scene_source_version: 26";
constexpr std::string_view kAreaLightEmissiveVersionLine = "atlantis_scene_source_version: 27";
constexpr std::string_view kVignettePrefix = "vignette=";
constexpr std::string_view kChromaticAberrationPrefix = "chromatic_aberration=";
constexpr std::string_view kAmbientOcclusionParamsPrefix = "ambient_occlusion_params=";
constexpr std::string_view kShadowPcfToken = "shadow_pcf=1";
constexpr std::string_view kShadowCascadeDistancePrefix = "shadow_cascade_distance=";
constexpr std::string_view kBlackSkyLine = "sky_background: black";
constexpr std::string_view kShadowCoverageVersionLine = "atlantis_scene_source_version: 21";
constexpr std::string_view kShadowWidthPrefix = "shadow_width=";
constexpr std::string_view kShadowDepthOffsetVersionLine = "atlantis_scene_source_version: 15";
constexpr std::string_view kShadowDepthOffsetPrefix = "shadow_depth_offset=";
constexpr std::string_view kShadowGradeVersionLine = "atlantis_scene_source_version: 14";
constexpr std::string_view kShadowGradePrefix = "shadow_grade=";
constexpr std::size_t kShadowGradeTokenCount = 4;
constexpr std::string_view kPlanarReflectionToken = "planar_reflection=1";
constexpr std::string_view kLocalShadowToken = "local_shadow=1";
constexpr std::string_view kEnvironmentPrefix = "environment: ";
constexpr std::string_view kPrefabPrefix = "prefab=";
constexpr std::string_view kBaselinePrefix = "prefabBaseline=";
constexpr std::string_view kNodeCountPrefix = "node_count: ";
constexpr std::string_view kActiveCameraPrefix = "active_camera: ";
constexpr std::string_view kNodePrefix = "node: ";
constexpr std::string_view kNoneToken = "none";

// node: line field prefixes, fixed order (Plan 0015 Section D3's own
// literal grammar example) -- the first 11 tokens are always present;
// a 12th/13th group is optional: either exactly {"mesh="}, exactly
// {"mesh=", "material="} (Plan 0018 Section P6 -- material is never
// valid without mesh in the same line, a structural, not runtime,
// property of this grammar), or exactly {"camera_fov_y=",
// "camera_near_z=", "camera_far_z="}. position/rotation/scale each
// carry ONE prefix on their first value, followed by two bare floats --
// matching MeshSourceVertex's own "vertex: x y z r g b"
// single-prefix-then-bare-values style; camera_fov_y/near_z/far_z are
// each individually prefixed, per D3's own example.
constexpr std::string_view kNodeIdPrefix = "node_id=";
constexpr std::string_view kGuidPrefix = "guid=";
constexpr std::string_view kParentPrefix = "parent=";
constexpr std::string_view kPositionPrefix = "position=";
constexpr std::string_view kRotationPrefix = "rotation=";
constexpr std::string_view kScalePrefix = "scale=";
constexpr std::string_view kMeshPrefix = "mesh=";
constexpr std::string_view kMaterialPrefix = "material=";
constexpr std::string_view kCameraFovYPrefix = "camera_fov_y=";
constexpr std::string_view kCameraNearZPrefix = "camera_near_z=";
constexpr std::string_view kCameraFarZPrefix = "camera_far_z=";
// Plan 0031: optional 4th camera field, a 15th token -- absent means
// exposureCompensationEv stays its own default 0.0f (Requirement 3).
constexpr std::string_view kCameraExposureEvPrefix = "camera_exposure_ev=";

// Plan 0043 P1: the optional camera fog group, seven tokens, all or
// nothing, trailing the camera fields (and exposure, when present):
//   fog=<density> <height> <height_falloff> <max_opacity> fog_color=<r> <g> <b>
// It is found by its fog= prefix and removed BEFORE the token-count
// dispatch below, which tells a camera (14/15) from a light (16/17) by
// count alone -- so a line without the group parses, and fails,
// exactly as in v4. Only non-numbers are rejected here; the value
// domain is checked at cook and decode (P2).
constexpr std::string_view kFogPrefix = "fog=";
constexpr std::string_view kFogColorPrefix = "fog_color=";
constexpr std::size_t kFogGroupTokenCount = 7;

// Plan 0044 P1: the optional camera bloom group, two tokens, all or
// nothing, after the fog group when both are present:
//   bloom=<strength> <threshold>
// The trailing groups come in the fixed order [fog][bloom] and end the
// line; the pre-pass below strips them before the count dispatch, as
// Plan 0043 P1 did for fog alone.
constexpr std::string_view kBloomPrefix = "bloom=";
constexpr std::size_t kBloomGroupTokenCount = 2;

// Spec 0019 D3/P2: light=<directional|point> color=<r> <g> <b>
// intensity=<f> [range=<f>] -- a fifth, disjoint trailing-group shape,
// 16 tokens total for directional (11 base + 5), 17 for point (11 + 6).
constexpr std::string_view kLightPrefix = "light=";
constexpr std::string_view kColorPrefix = "color=";
constexpr std::string_view kIntensityPrefix = "intensity=";
constexpr std::string_view kRangePrefix = "range=";
constexpr std::string_view kDirectionalToken = "directional";
constexpr std::string_view kPointToken = "point";
constexpr std::string_view kAreaToken = "area";
constexpr std::string_view kAreaSizePrefix = "area_size=";
constexpr std::string_view kAreaTwoSidedToken = "area_two_sided=1";
constexpr std::string_view kAreaModePrefix = "area_mode=";
constexpr std::string_view kAreaModeGiOnlyToken = "gi_only";
constexpr std::string_view kAreaModeDirectOnlyToken = "direct_only";
constexpr std::string_view kEmissiveOverridePrefix = "emissive_override=";

// mesh_source.cpp's own established helpers, duplicated here rather
// than shared -- both source files keep these file-local (anonymous
// namespace, not exported), matching that file's own precedent for
// exactly this class of small helper.
[[nodiscard]] std::vector<std::string_view> splitLines(std::string_view text) {
  if (text.empty()) return {};

  std::string_view body = text;
  if (body.back() == '\n') body.remove_suffix(1);

  std::vector<std::string_view> lines;
  std::size_t start = 0;
  for (std::size_t i = 0; i <= body.size(); ++i) {
    if (i == body.size() || body[i] == '\n') {
      std::string_view line = body.substr(start, i - start);
      if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
      lines.push_back(line);
      start = i + 1;
    }
  }
  return lines;
}

[[nodiscard]] std::vector<std::string_view> splitOnSpace(std::string_view s) {
  std::vector<std::string_view> tokens;
  std::size_t start = 0;
  for (std::size_t i = 0; i <= s.size(); ++i) {
    if (i == s.size() || s[i] == ' ') {
      tokens.push_back(s.substr(start, i - start));
      start = i + 1;
    }
  }
  return tokens;
}

[[nodiscard]] bool parseUnsigned(std::string_view token, std::uint32_t& out) {
  if (token.empty()) return false;
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
}

[[nodiscard]] bool parseFloatToken(std::string_view token, float& out) {
  if (token.empty()) return false;
  const auto result = std::from_chars(token.data(), token.data() + token.size(), out, std::chars_format::general);
  return result.ec == std::errc{} && result.ptr == token.data() + token.size();
}

[[nodiscard]] bool consumePrefixedFloat(std::string_view token, std::string_view prefix, float& out) {
  if (token.substr(0, prefix.size()) != prefix) return false;
  return parseFloatToken(token.substr(prefix.size()), out);
}

// Plan 0065 P1 (Spec 0065 Correction 2026-10-22, ruling J10): the shortest text
// that parses back to the same float -- std::to_chars with no format argument,
// fixed or scientific, whichever is shorter (0, 1.0472, 1e-07); -0 stays -0.
// parseFloatToken() reads every such form (std::chars_format::general).
[[nodiscard]] std::string formatFloat(float value) {
  std::array<char, 32> buffer{};
  const auto result = std::to_chars(buffer.data(), buffer.data() + buffer.size(), value);
  ATLANTIS_CHECK_MSG(result.ec == std::errc{}, "formatFloat(): std::to_chars failed");
  return std::string(buffer.data(), result.ptr);
}

// Plan 0065 P1 (Spec 0065 second Correction 2026-10-22): a camera's fog or bloom
// group is written unless it equals the no-group default -- the value an absent
// group parses as -- every value compared bit for bit, so a -0 where the default
// is 0 is written and kept.
[[nodiscard]] bool sameBits(float a, float b) {
  return std::bit_cast<std::uint32_t>(a) == std::bit_cast<std::uint32_t>(b);
}

[[nodiscard]] bool isNoGroupDefault(const DecodedCameraFog& fog) {
  const DecodedCameraFog none{};
  return sameBits(fog.colorR, none.colorR) && sameBits(fog.colorG, none.colorG) && sameBits(fog.colorB, none.colorB) &&
         sameBits(fog.density, none.density) && sameBits(fog.height, none.height) &&
         sameBits(fog.heightFalloff, none.heightFalloff) && sameBits(fog.maxOpacity, none.maxOpacity);
}

[[nodiscard]] bool isNoGroupDefault(const DecodedCameraBloom& bloom) {
  const DecodedCameraBloom none{};
  return sameBits(bloom.strength, none.strength) && sameBits(bloom.threshold, none.threshold);
}

}  // namespace

atlantis::Result<ParsedSceneSource, SceneSourceParseError> parseSceneSource(std::string_view text) {
  using ResultT = atlantis::Result<ParsedSceneSource, SceneSourceParseError>;

  const std::vector<std::string_view> lines = splitLines(text);
  std::size_t lineIndex = 0;

  if (lineIndex >= lines.size() || (lines[lineIndex] != kVersionLine && lines[lineIndex] != kLegacyVersionLine &&
                                  lines[lineIndex] != kPrefabVersionLine && lines[lineIndex] != kPrefabBaselineVersionLine &&
                                  lines[lineIndex] != kEnvironmentVersionLine && lines[lineIndex] != kLocalShadowVersionLine &&
                                  lines[lineIndex] != kPlanarReflectionVersionLine && lines[lineIndex] != kShadowGradeVersionLine &&
                                  lines[lineIndex] != kShadowDepthOffsetVersionLine &&
                                  lines[lineIndex] != kAmbientOcclusionVersionLine &&
                                  lines[lineIndex] != kTemporalAntialiasingVersionLine &&
                                  lines[lineIndex] != kScreenSpaceDiffuseGiVersionLine &&
                                  lines[lineIndex] != kLookLutVersionLine &&
                                  lines[lineIndex] != kDepthOfFieldVersionLine &&
                                  lines[lineIndex] != kShadowCoverageVersionLine && lines[lineIndex] != kBlackSkyVersionLine &&
                                  lines[lineIndex] != kShadowPcfVersionLine && lines[lineIndex] != kLensVersionLine &&
                                  lines[lineIndex] != kAmbientOcclusionParamsVersionLine &&
                                  lines[lineIndex] != kShadowCascadesVersionLine &&
                                  lines[lineIndex] != kAreaLightEmissiveVersionLine)) {
    return ResultT::Err(SceneSourceParseError::UnknownSourceVersion);
  }
  const bool legacy = lines[lineIndex] == kLegacyVersionLine;
  const bool hasEnvironment = lines[lineIndex] == kEnvironmentVersionLine;
  const bool requiresAreaLightEmissive = lines[lineIndex] == kAreaLightEmissiveVersionLine;
  const bool supportsAreaLightEmissive = requiresAreaLightEmissive;
  const bool requiresShadowCascades = lines[lineIndex] == kShadowCascadesVersionLine;
  const bool supportsShadowCascades = supportsAreaLightEmissive || requiresShadowCascades;
  const bool requiresAmbientOcclusionParams = lines[lineIndex] == kAmbientOcclusionParamsVersionLine;
  const bool supportsAmbientOcclusionParams = supportsShadowCascades || requiresAmbientOcclusionParams;
  const bool requiresLens = lines[lineIndex] == kLensVersionLine;
  const bool supportsLens = supportsAmbientOcclusionParams || requiresLens;
  const bool requiresShadowPcf = lines[lineIndex] == kShadowPcfVersionLine;
  const bool supportsShadowPcf = supportsLens || requiresShadowPcf;
  const bool requiresBlackSky = lines[lineIndex] == kBlackSkyVersionLine;
  const bool supportsShadowCoverage = requiresBlackSky || supportsShadowPcf || lines[lineIndex] == kShadowCoverageVersionLine;
  const bool supportsDepthOfField = supportsShadowCoverage || lines[lineIndex] == kDepthOfFieldVersionLine;
  const bool supportsLookLut = supportsDepthOfField || lines[lineIndex] == kLookLutVersionLine;
  const bool supportsScreenSpaceDiffuseGi = supportsLookLut || lines[lineIndex] == kScreenSpaceDiffuseGiVersionLine;
  const bool supportsTemporalAntialiasing = supportsScreenSpaceDiffuseGi || lines[lineIndex] == kTemporalAntialiasingVersionLine;
  const bool supportsAmbientOcclusion = supportsTemporalAntialiasing || lines[lineIndex] == kAmbientOcclusionVersionLine;
  const bool supportsShadowDepthOffset = supportsAmbientOcclusion || lines[lineIndex] == kShadowDepthOffsetVersionLine;
  const bool supportsShadowGrade = supportsShadowDepthOffset || lines[lineIndex] == kShadowGradeVersionLine;
  const bool supportsPlanarReflection = supportsShadowGrade || lines[lineIndex] == kPlanarReflectionVersionLine;
  const bool supportsLocalShadow = supportsPlanarReflection || lines[lineIndex] == kLocalShadowVersionLine;
  const bool supportsBaseline = hasEnvironment || supportsLocalShadow || lines[lineIndex] == kPrefabBaselineVersionLine;
  const bool supportsOrigin = supportsBaseline || lines[lineIndex] == kPrefabVersionLine;
  ++lineIndex;

  if (lineIndex >= lines.size()) return ResultT::Err(SceneSourceParseError::MissingField);
  if (lines[lineIndex].substr(0, kNodeCountPrefix.size()) != kNodeCountPrefix) {
    return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
  }
  std::uint32_t nodeCount = 0;
  if (!parseUnsigned(lines[lineIndex].substr(kNodeCountPrefix.size()), nodeCount)) {
    return ResultT::Err(SceneSourceParseError::MalformedNumber);
  }
  ++lineIndex;

  if (lineIndex >= lines.size()) return ResultT::Err(SceneSourceParseError::MissingField);
  if (lines[lineIndex].substr(0, kActiveCameraPrefix.size()) != kActiveCameraPrefix) {
    return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
  }
  std::optional<std::uint32_t> activeCameraNodeId;
  {
    const std::string_view value = lines[lineIndex].substr(kActiveCameraPrefix.size());
    if (value != kNoneToken) {
      std::uint32_t parsedValue = 0;
      if (!parseUnsigned(value, parsedValue)) return ResultT::Err(SceneSourceParseError::InvalidParentToken);
      activeCameraNodeId = parsedValue;
    }
  }
  ++lineIndex;

  std::optional<AssetGuid> environment;
  if (hasEnvironment || (supportsLocalShadow && lineIndex < lines.size() && lines[lineIndex].starts_with(kEnvironmentPrefix))) {
    if (lineIndex >= lines.size()) return ResultT::Err(SceneSourceParseError::MissingField);
    if (!lines[lineIndex].starts_with(kEnvironmentPrefix))
      return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
    const auto guid = parseAssetGuid(lines[lineIndex++].substr(kEnvironmentPrefix.size()));
    if (guid.isErr()) return ResultT::Err(SceneSourceParseError::MalformedGuid);
    environment = guid.value();
  }

  const bool blackSky = requiresBlackSky ||
      (supportsShadowPcf && lineIndex < lines.size() && lines[lineIndex] == kBlackSkyLine);
  if (blackSky) {
    if (lineIndex == lines.size()) return ResultT::Err(SceneSourceParseError::MissingField);
    if (lines[lineIndex++] != kBlackSkyLine) return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
  }

  // Bound before allocating -- mirrors parseMeshSource()'s own
  // index_count guard (itself fixed in Plan 0012's own post-merge
  // review, D3's own note above): a declared node_count with no
  // plausible way to be satisfied by the lines actually remaining is
  // rejected now, before reserve(), rather than after failing partway
  // through the loop below.
  const std::size_t remainingLinesForNodes = lines.size() - lineIndex;
  if (nodeCount > remainingLinesForNodes) return ResultT::Err(SceneSourceParseError::MissingField);

  ParsedSceneSource parsed;
  parsed.activeCameraNodeId = activeCameraNodeId;
  parsed.environment = environment;
  parsed.blackSkyBackground = blackSky;
  parsed.nodes.reserve(nodeCount);

  for (std::uint32_t i = 0; i < nodeCount; ++i) {
    if (lineIndex >= lines.size()) return ResultT::Err(SceneSourceParseError::MissingField);
    const std::string_view line = lines[lineIndex];
    if (line.substr(0, kNodePrefix.size()) != kNodePrefix) {
      return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
    }
    const std::string_view body = line.substr(kNodePrefix.size());
    auto tokens = splitOnSpace(body);
    std::string name;
    std::string withoutName;
    // Only source8's slot immediately after guid= is quoted. Strip it before
    // the existing component-token grammar, keeping legacy fields unchanged.
    if (tokens.size() >= 2) {
      const std::size_t afterGuid = static_cast<std::size_t>(tokens[1].data() - body.data()) + tokens[1].size();
      std::size_t at = afterGuid;
      while (at < body.size() && body[at] == ' ') ++at;
      if (body.substr(at).starts_with("name=")) {
        if (legacy) return ResultT::Err(SceneSourceParseError::InvalidNodeName);
        at += 5;
        if (at == body.size() || body[at++] != '"') return ResultT::Err(SceneSourceParseError::InvalidNodeName);
        bool closed = false;
        while (at < body.size()) {
          char c = body[at++];
          if (c == '"') { closed = true; break; }
          if (c == '\\') {
            if (at == body.size()) return ResultT::Err(SceneSourceParseError::InvalidNodeName);
            c = body[at++];
            if (c != '"' && c != '\\') return ResultT::Err(SceneSourceParseError::InvalidNodeName);
          }
          name += c;
          if (name.size() > scene::kMaxNodeNameBytes) return ResultT::Err(SceneSourceParseError::InvalidNodeName);
        }
        if (!closed || (at < body.size() && body[at] != ' ') || !scene::isValidNodeName(name)) {
          return ResultT::Err(SceneSourceParseError::InvalidNodeName);
        }
        withoutName = std::string(body.substr(0, afterGuid)) + std::string(body.substr(at));
        tokens = splitOnSpace(withoutName);
      }
    }

    std::optional<AssetGuid> prefabOrigin;
    if (tokens.size() > 2 && tokens[2].starts_with(kPrefabPrefix)) {
      if (!supportsOrigin) return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
      const auto guid = parseAssetGuid(tokens[2].substr(kPrefabPrefix.size()));
      if (guid.isErr() || guid.value() == AssetGuid{} ||
          toString(guid.value()) != tokens[2].substr(kPrefabPrefix.size()))
        return ResultT::Err(SceneSourceParseError::MalformedGuid);
      prefabOrigin = guid.value();
      tokens.erase(tokens.begin() + 2);
    }

    std::optional<std::string> prefabBaseline;
    if (tokens.size() > 2 && tokens[2].starts_with(kBaselinePrefix)) {
      const auto baseline = tokens[2].substr(kBaselinePrefix.size());
      if (!supportsBaseline || !prefabOrigin || baseline.size() != 64 ||
          baseline.find_first_not_of("0123456789abcdef") != std::string_view::npos)
        return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
      prefabBaseline = std::string(baseline);
      tokens.erase(tokens.begin() + 2);
    }

    // Plan 0047 P9: guid= is the second token. It is taken out here so the
    // v6 token positions below are unchanged. A nil value is syntactically
    // fine; cookScene() reports NilEntityGuid.
    EntityGuid entityGuid;
    if (tokens.size() < 2 || tokens[1].substr(0, kGuidPrefix.size()) != kGuidPrefix) {
      return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
    }
    {
      const auto parsedGuid = parseEntityGuid(tokens[1].substr(kGuidPrefix.size()));
      if (parsedGuid.isOk()) {
        entityGuid = parsedGuid.value();
      } else if (parsedGuid.error() != GuidParseError::NilGuid) {
        return ResultT::Err(SceneSourceParseError::MalformedGuid);
      }
    }
    tokens.erase(tokens.begin() + 1);

    // Plan 0043 P1 / Plan 0044 P1: the trailing-group pre-pass. The base
    // 11 tokens are never scanned, so their own prefix errors keep their
    // v4 precedence. From the first fog= or bloom= token, the fog group
    // (if there) then the bloom group (if there) must exactly reach the
    // end of the line; anything else -- out of order, truncated, or
    // trailing tokens -- is InvalidComponentGroup.
    const auto hasPrefix = [](std::string_view token, std::string_view prefix) {
      return token.substr(0, prefix.size()) == prefix;
    };
    std::vector<std::string_view> fogTokens;
    std::vector<std::string_view> bloomTokens;
    std::vector<std::string_view> shadowGradeTokens;
    std::optional<bool> ambientOcclusion;
    std::optional<bool> temporalAntialiasing;
    std::optional<bool> screenSpaceDiffuseGi;
    std::optional<AssetGuid> lookLutAsset;
    std::optional<float> lookLutStrength;
    std::optional<DecodedCameraDepthOfField> depthOfField;
    std::optional<DecodedCameraLens> cameraLens;
    std::optional<DecodedCameraAmbientOcclusion> ambientOcclusionParams;
    for (std::size_t t = 11; t < tokens.size(); ++t) {
      if (!hasPrefix(tokens[t], kFogPrefix) && !hasPrefix(tokens[t], kBloomPrefix) &&
          !hasPrefix(tokens[t], kShadowGradePrefix) && !hasPrefix(tokens[t], kAmbientOcclusionPrefix) &&
          !hasPrefix(tokens[t], kTemporalAntialiasingPrefix) && !hasPrefix(tokens[t], kScreenSpaceDiffuseGiPrefix) &&
          !hasPrefix(tokens[t], kLookLutPrefix) && !hasPrefix(tokens[t], kDepthOfFieldPrefix) &&
          !hasPrefix(tokens[t], kVignettePrefix) && !hasPrefix(tokens[t], kChromaticAberrationPrefix) &&
          !hasPrefix(tokens[t], kAmbientOcclusionParamsPrefix)) continue;
      std::size_t cursor = t;
      if (hasPrefix(tokens[cursor], kFogPrefix)) {
        if (tokens.size() - cursor < kFogGroupTokenCount) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        const auto first = tokens.begin() + static_cast<std::ptrdiff_t>(cursor);
        fogTokens.assign(first, first + static_cast<std::ptrdiff_t>(kFogGroupTokenCount));
        cursor += kFogGroupTokenCount;
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kBloomPrefix)) {
        if (tokens.size() - cursor < kBloomGroupTokenCount) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        const auto first = tokens.begin() + static_cast<std::ptrdiff_t>(cursor);
        bloomTokens.assign(first, first + static_cast<std::ptrdiff_t>(kBloomGroupTokenCount));
        cursor += kBloomGroupTokenCount;
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kShadowGradePrefix)) {
        if (!supportsShadowGrade || tokens.size() - cursor < kShadowGradeTokenCount)
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        const auto first = tokens.begin() + static_cast<std::ptrdiff_t>(cursor);
        shadowGradeTokens.assign(first, first + kShadowGradeTokenCount);
        cursor += kShadowGradeTokenCount;
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kAmbientOcclusionPrefix)) {
        const auto value = tokens[cursor++].substr(kAmbientOcclusionPrefix.size());
        if (!supportsAmbientOcclusion || (value != "0" && value != "1"))
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        ambientOcclusion = value == "1";
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kTemporalAntialiasingPrefix)) {
        const auto value = tokens[cursor++].substr(kTemporalAntialiasingPrefix.size());
        if (!supportsTemporalAntialiasing || (value != "0" && value != "1"))
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        temporalAntialiasing = value == "1";
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kScreenSpaceDiffuseGiPrefix)) {
        const auto value = tokens[cursor++].substr(kScreenSpaceDiffuseGiPrefix.size());
        if (!supportsScreenSpaceDiffuseGi || (value != "0" && value != "1"))
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        screenSpaceDiffuseGi = value == "1";
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kLookLutPrefix)) {
        const auto value = tokens[cursor++].substr(kLookLutPrefix.size());
        float strength = 0.0f;
        if (!supportsLookLut || cursor == tokens.size() ||
            !parseFloatToken(tokens[cursor++], strength) || !std::isfinite(strength) ||
            strength < 0.0f || strength > 1.0f) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        if (value != "none") {
          const auto guid = parseAssetGuid(value);
          if (guid.isErr() || guid.value() == AssetGuid{}) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
          lookLutAsset = guid.value();
        }
        lookLutStrength = strength;
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kDepthOfFieldPrefix)) {
        if (!supportsDepthOfField || tokens.size() - cursor < 4)
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        const auto mode = tokens[cursor++].substr(kDepthOfFieldPrefix.size());
        DecodedCameraDepthOfField lens;
        lens.enabled = mode == "on";
        if ((mode != "off" && !lens.enabled) ||
            !parseFloatToken(tokens[cursor++], lens.focusDistance) ||
            !parseFloatToken(tokens[cursor++], lens.farTransition) ||
            !parseFloatToken(tokens[cursor++], lens.farBlurRadius) || !lens.isValid())
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        depthOfField = lens;
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kVignettePrefix)) {
        if (!supportsLens || tokens.size() - cursor < 4)
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        DecodedCameraLens lens = cameraLens.value_or(DecodedCameraLens{});
        if (!consumePrefixedFloat(tokens[cursor++], kVignettePrefix, lens.vignetteIntensity) ||
            !parseFloatToken(tokens[cursor++], lens.vignetteSmoothness) ||
            !parseFloatToken(tokens[cursor++], lens.vignetteRoundness))
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        const std::string_view roundedTok = tokens[cursor++];
        if (roundedTok != "0" && roundedTok != "1")
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        lens.vignetteRounded = roundedTok == "1";
        if (!lens.isVignetteValid())
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        cameraLens = lens;
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kChromaticAberrationPrefix)) {
        if (!supportsLens)
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        DecodedCameraLens lens = cameraLens.value_or(DecodedCameraLens{});
        if (!consumePrefixedFloat(tokens[cursor++], kChromaticAberrationPrefix, lens.chromaticAberrationIntensity) ||
            !lens.isChromaticAberrationValid())
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        cameraLens = lens;
      }
      if (cursor < tokens.size() && hasPrefix(tokens[cursor], kAmbientOcclusionParamsPrefix)) {
        if (!supportsAmbientOcclusionParams || tokens.size() - cursor < 3)
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        DecodedCameraAmbientOcclusion params;
        if (!consumePrefixedFloat(tokens[cursor++], kAmbientOcclusionParamsPrefix, params.intensity) ||
            !parseFloatToken(tokens[cursor++], params.radius) ||
            !parseFloatToken(tokens[cursor++], params.maxRadiusPixels) || !params.isValid())
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        ambientOcclusionParams = params;
      }
      if (cursor != tokens.size()) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      tokens.resize(t);
      break;
    }

    if (tokens.size() != 11 && tokens.size() != 12 && tokens.size() != 13 && tokens.size() != 14 &&
        tokens.size() != 15 && tokens.size() != 16 && tokens.size() != 17 &&
        !(supportsLocalShadow && tokens.size() == 18) && !(supportsShadowPcf && tokens.size() == 19) &&
        !(supportsShadowCascades && tokens.size() == 20) && !(supportsAreaLightEmissive && tokens.size() == 21)) {
      return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
    }

    ParsedSceneNode node;
    if (supportsPlanarReflection &&
        (tokens.size() == 14 || (supportsAreaLightEmissive && tokens.size() == 18)) &&
        tokens.back() == kPlanarReflectionToken) {
      node.planarReflection = true;
      tokens.pop_back();
    }
    if (supportsAreaLightEmissive && (tokens.size() == 16 || tokens.size() == 17) &&
        tokens[11].starts_with(kMeshPrefix) && hasPrefix(tokens[tokens.size() - 4], kEmissiveOverridePrefix)) {
      const std::size_t base = tokens.size() - 4;
      const std::string_view mode = tokens[base].substr(kEmissiveOverridePrefix.size());
      if (mode != "0" && mode != "1") return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      DecodedRenderableEmissive em;
      em.enabled = mode == "1";
      if (!parseFloatToken(tokens[base + 1], em.colorR) || !parseFloatToken(tokens[base + 2], em.colorG) ||
          !parseFloatToken(tokens[base + 3], em.colorB)) {
        return ResultT::Err(SceneSourceParseError::MalformedNumber);
      }
      if (!em.isValid() || em.isDefault()) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      node.emissiveOverride = em;
      tokens.resize(base);
    }
    node.entityGuid = entityGuid;
    node.name = std::move(name);
    node.prefabOrigin = prefabOrigin;
    node.prefabBaseline = std::move(prefabBaseline);

    if (tokens[0].substr(0, kNodeIdPrefix.size()) != kNodeIdPrefix) {
      return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
    }
    if (!parseUnsigned(tokens[0].substr(kNodeIdPrefix.size()), node.nodeId)) {
      return ResultT::Err(SceneSourceParseError::MalformedNumber);
    }

    if (tokens[1].substr(0, kParentPrefix.size()) != kParentPrefix) {
      return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
    }
    {
      const std::string_view value = tokens[1].substr(kParentPrefix.size());
      if (value != kNoneToken) {
        std::uint32_t parentId = 0;
        if (!parseUnsigned(value, parentId)) return ResultT::Err(SceneSourceParseError::InvalidParentToken);
        node.parentNodeId = parentId;
      }
    }

    // position=<f> <f> <f>  rotation=<f> <f> <f>  scale=<f> <f> <f> --
    // tokens[2..4], tokens[5..7], tokens[8..10]. Each group's first
    // token carries the prefix; the remaining two are bare floats,
    // matching MeshSourceVertex's own "vertex: x y z r g b" style.
    const struct {
      std::string_view prefix;
      float* x;
      float* y;
      float* z;
    } vec3Groups[3] = {
        {kPositionPrefix, &node.transform.positionX, &node.transform.positionY, &node.transform.positionZ},
        {kRotationPrefix, &node.transform.eulerXRadians, &node.transform.eulerYRadians,
         &node.transform.eulerZRadians},
        {kScalePrefix, &node.transform.scaleX, &node.transform.scaleY, &node.transform.scaleZ},
    };
    for (std::size_t g = 0; g < 3; ++g) {
      const std::size_t base = 2 + g * 3;
      if (tokens[base].substr(0, vec3Groups[g].prefix.size()) != vec3Groups[g].prefix) {
        return ResultT::Err(SceneSourceParseError::FieldOrderMismatch);
      }
      float x = 0.0f, y = 0.0f, z = 0.0f;
      if (!consumePrefixedFloat(tokens[base], vec3Groups[g].prefix, x) || !parseFloatToken(tokens[base + 1], y) ||
          !parseFloatToken(tokens[base + 2], z)) {
        return ResultT::Err(SceneSourceParseError::MalformedNumber);
      }
      *vec3Groups[g].x = x;
      *vec3Groups[g].y = y;
      *vec3Groups[g].z = z;
    }

    if (tokens.size() == 12 || tokens.size() == 13) {
      if (tokens[11].substr(0, kMeshPrefix.size()) != kMeshPrefix) {
        return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      const std::string_view meshValue = tokens[11].substr(kMeshPrefix.size());
      if (meshValue.empty()) return ResultT::Err(SceneSourceParseError::MissingField);
      const auto meshGuid = parseAssetGuid(meshValue);
      if (meshGuid.isErr()) return ResultT::Err(SceneSourceParseError::MalformedGuid);
      node.meshAsset = meshGuid.value();

      if (tokens.size() == 13) {
        if (tokens[12].substr(0, kMaterialPrefix.size()) != kMaterialPrefix) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        const std::string_view materialValue = tokens[12].substr(kMaterialPrefix.size());
        if (materialValue.empty()) return ResultT::Err(SceneSourceParseError::MissingField);
        const auto materialGuid = parseAssetGuid(materialValue);
        if (materialGuid.isErr()) return ResultT::Err(SceneSourceParseError::MalformedGuid);
        node.materialAsset = materialGuid.value();
      }
    } else if (tokens.size() == 14 || tokens.size() == 15) {
      DecodedCamera camera;
      const std::pair<std::string_view, float*> cameraFields[3] = {
          {kCameraFovYPrefix, &camera.fovYRadians}, {kCameraNearZPrefix, &camera.nearZ},
          {kCameraFarZPrefix, &camera.farZ}};
      for (std::size_t f = 0; f < 3; ++f) {
        float value = 0.0f;
        if (!consumePrefixedFloat(tokens[11 + f], cameraFields[f].first, value)) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        *cameraFields[f].second = value;
      }
      // Plan 0031: the optional 15th token, camera_exposure_ev=<f> --
      // absent (14 tokens) leaves exposureCompensationEv at its own
      // default 0.0f.
      if (tokens.size() == 15) {
        float exposureEv = 0.0f;
        if (!consumePrefixedFloat(tokens[14], kCameraExposureEvPrefix, exposureEv)) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        camera.exposureCompensationEv = exposureEv;
      }
      node.camera = camera;
    } else if (tokens.size() == 16 || tokens.size() == 17 || (supportsLocalShadow && tokens.size() == 18) ||
               (supportsShadowPcf && tokens.size() == 19) || (supportsShadowCascades && tokens.size() == 20) ||
               (supportsAreaLightEmissive && tokens.size() == 21)) {
      // Spec 0019 D3/P3 & Spec 0346 R1: light=<directional|point|area> color=<r> <g> <b> intensity=<f> ...
      if (tokens[11].substr(0, kLightPrefix.size()) != kLightPrefix) {
        return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      const std::string_view kindToken = tokens[11].substr(kLightPrefix.size());
      DecodedLight light;
      if (kindToken == kDirectionalToken) {
        light.kind = DecodedLightKind::Directional;
      } else if (kindToken == kPointToken) {
        light.kind = DecodedLightKind::Point;
      } else if (supportsAreaLightEmissive && kindToken == kAreaToken) {
        light.kind = DecodedLightKind::Area;
      } else {
        return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      if (light.kind == DecodedLightKind::Directional) {
        std::size_t next = 16;
        if (supportsShadowDepthOffset && next < tokens.size() && tokens[next].starts_with(kShadowDepthOffsetPrefix)) {
          if (!consumePrefixedFloat(tokens[next++], kShadowDepthOffsetPrefix, light.shadowDepthOffset) ||
              !isValidDirectionalShadowDepthOffset(light.shadowDepthOffset, true) ||
              (!supportsShadowCoverage && light.shadowDepthOffset > kLegacyMaxDirectionalShadowDepthOffset))
            return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        if (supportsShadowCoverage && next < tokens.size() && tokens[next].starts_with(kShadowWidthPrefix)) {
          if (!consumePrefixedFloat(tokens[next++], kShadowWidthPrefix, light.shadowWidth) ||
              !isValidDirectionalShadowWidth(light.shadowWidth, true))
            return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        if (supportsShadowPcf && next < tokens.size() && tokens[next] == kShadowPcfToken) {
          light.shadowPcf = true;
          ++next;
        }
        if (supportsShadowCascades && next < tokens.size() &&
            tokens[next].starts_with(kShadowCascadeDistancePrefix)) {
          if (!consumePrefixedFloat(tokens[next++], kShadowCascadeDistancePrefix, light.shadowCascadeDistance) ||
              !isValidDirectionalShadowCascadeDistance(light.shadowCascadeDistance, true) ||
              light.shadowCascadeDistance == 0.0f)
            return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        if (next != tokens.size()) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      // Point lights require range, followed by the optional v12 mark.
      if (kindToken == kPointToken && (tokens.size() < 17 || tokens.size() > 18)) {
        return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      if (kindToken == kPointToken && tokens.size() == 18) {
        if (tokens[17] != kLocalShadowToken) return ResultT::Err(SceneSourceParseError::InvalidLocalShadowSelection);
        light.castLocalShadow = true;
      }
      if (light.kind == DecodedLightKind::Area) {
        if (tokens.size() < 19 || tokens.size() > 21) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        if (!tokens[17].starts_with(kAreaSizePrefix)) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        if (!consumePrefixedFloat(tokens[17], kAreaSizePrefix, light.areaWidth) ||
            !parseFloatToken(tokens[18], light.areaHeight)) {
          return ResultT::Err(SceneSourceParseError::MalformedNumber);
        }
        if (!std::isfinite(light.areaWidth) || light.areaWidth <= 0.0f || !std::isfinite(light.areaHeight) ||
            light.areaHeight <= 0.0f) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        std::size_t next = 19;
        if (next < tokens.size() && tokens[next] == kAreaTwoSidedToken) {
          light.areaTwoSided = true;
          ++next;
        }
        if (next < tokens.size() && tokens[next].starts_with(kAreaModePrefix)) {
          const std::string_view mode = tokens[next++].substr(kAreaModePrefix.size());
          if (mode == kAreaModeGiOnlyToken) {
            light.areaMode = DecodedAreaEmissionMode::GiOnly;
          } else if (mode == kAreaModeDirectOnlyToken) {
            light.areaMode = DecodedAreaEmissionMode::DirectOnly;
          } else {
            return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
          }
        }
        if (next != tokens.size()) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }

      if (tokens[12].substr(0, kColorPrefix.size()) != kColorPrefix) {
        return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      float r = 0.0f, g = 0.0f, b = 0.0f;
      if (!consumePrefixedFloat(tokens[12], kColorPrefix, r) || !parseFloatToken(tokens[13], g) ||
          !parseFloatToken(tokens[14], b)) {
        return ResultT::Err(SceneSourceParseError::MalformedNumber);
      }
      if (!std::isfinite(r) || r < 0.0f || r > 1.0f || !std::isfinite(g) || g < 0.0f || g > 1.0f ||
          !std::isfinite(b) || b < 0.0f || b > 1.0f) {
        return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      light.colorR = r;
      light.colorG = g;
      light.colorB = b;

      float intensity = 0.0f;
      if (!consumePrefixedFloat(tokens[15], kIntensityPrefix, intensity)) {
        return ResultT::Err(SceneSourceParseError::MalformedNumber);
      }
      // Note: intensity >= 0.0f alone would incorrectly accept
      // +Infinity (true under IEEE-754) -- the separate isfinite()
      // check is load-bearing, not redundant with the range check.
      if (!std::isfinite(intensity) || intensity < 0.0f) {
        return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      light.intensity = intensity;

      if (light.kind == DecodedLightKind::Point || light.kind == DecodedLightKind::Area) {
        float range = 0.0f;
        if (!consumePrefixedFloat(tokens[16], kRangePrefix, range)) {
          return ResultT::Err(SceneSourceParseError::MalformedNumber);
        }
        if (!std::isfinite(range) || range <= 0.0f) {
          return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
        }
        light.range = range;
      }

      node.light = light;
    }

    if (!fogTokens.empty()) {
      if (!node.camera.has_value()) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      if (fogTokens[4].substr(0, kFogColorPrefix.size()) != kFogColorPrefix) {
        return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      }
      DecodedCameraFog& fog = node.camera->fog;
      if (!consumePrefixedFloat(fogTokens[0], kFogPrefix, fog.density) || !parseFloatToken(fogTokens[1], fog.height) ||
          !parseFloatToken(fogTokens[2], fog.heightFalloff) || !parseFloatToken(fogTokens[3], fog.maxOpacity) ||
          !consumePrefixedFloat(fogTokens[4], kFogColorPrefix, fog.colorR) ||
          !parseFloatToken(fogTokens[5], fog.colorG) || !parseFloatToken(fogTokens[6], fog.colorB)) {
        return ResultT::Err(SceneSourceParseError::MalformedNumber);
      }
    }

    if (!bloomTokens.empty()) {
      if (!node.camera.has_value()) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      DecodedCameraBloom& bloom = node.camera->bloom;
      if (!consumePrefixedFloat(bloomTokens[0], kBloomPrefix, bloom.strength) ||
          !parseFloatToken(bloomTokens[1], bloom.threshold)) {
        return ResultT::Err(SceneSourceParseError::MalformedNumber);
      }
    }

    if (!shadowGradeTokens.empty()) {
      if (!node.camera) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      const auto mode = shadowGradeTokens[0].substr(kShadowGradePrefix.size());
      if (mode != "0" && mode != "1") return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      auto& grade = node.camera->shadowGrade;
      grade.enabled = mode == "1";
      if (!parseFloatToken(shadowGradeTokens[1], grade.strength) ||
          !parseFloatToken(shadowGradeTokens[2], grade.lower) ||
          !parseFloatToken(shadowGradeTokens[3], grade.upper)) {
        return ResultT::Err(SceneSourceParseError::MalformedNumber);
      }
    }

    if (ambientOcclusion.has_value()) {
      if (!node.camera) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      node.camera->ambientOcclusion = *ambientOcclusion;
    }
    if (temporalAntialiasing) {
      if (!node.camera) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      node.camera->temporalAntialiasing = *temporalAntialiasing;
    }
    if (screenSpaceDiffuseGi) {
      if (!node.camera) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      node.camera->screenSpaceDiffuseGi = *screenSpaceDiffuseGi;
    }
    if (lookLutStrength) {
      if (!node.camera) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      node.camera->lookLutAsset = lookLutAsset;
      node.camera->lookLutStrength = *lookLutStrength;
    }
    if (depthOfField) {
      if (!node.camera) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      node.camera->depthOfField = *depthOfField;
    }
    if (cameraLens) {
      if (!node.camera) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      node.camera->lens = *cameraLens;
    }
    if (ambientOcclusionParams) {
      if (!node.camera) return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
      node.camera->ambientOcclusionParams = *ambientOcclusionParams;
    }
    parsed.nodes.push_back(std::move(node));
    ++lineIndex;
  }

  // Spec 0019 D3/finding 4: a whole-scene, post-node-collection check --
  // never a per-node one, and a hard, structural error, never a silent,
  // deterministic truncation. Checked before TrailingContent below, so a
  // scene that is both over-cap and has trailing garbage reports the cap
  // violation first, matching this function's own established "earlier
  // checks take precedence" ordering throughout.
  std::uint32_t directionalCount = 0;
  std::uint32_t pointCount = 0;
  std::uint32_t areaCount = 0;
  std::uint32_t localShadowCount = 0;
  for (const ParsedSceneNode& n : parsed.nodes) {
    if (!n.light.has_value()) continue;
    if (n.light->castLocalShadow) ++localShadowCount;
    if (n.light->kind == DecodedLightKind::Directional) {
      ++directionalCount;
    } else if (n.light->kind == DecodedLightKind::Point) {
      ++pointCount;
    } else {
      ++areaCount;
    }
  }
  if (directionalCount > 1 || pointCount > kMaxPointLightsPerScene || areaCount > kMaxAreaLightsPerScene) {
    return ResultT::Err(SceneSourceParseError::TooManyLights);
  }
  if (std::ranges::count_if(parsed.nodes, [](const auto& node) { return node.planarReflection; }) > 1)
    return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
  if (requiresShadowPcf && !std::ranges::any_of(parsed.nodes, [](const auto& node) {
        return node.light && node.light->shadowPcf;
      }))
    return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
  if (requiresLens && !std::ranges::any_of(parsed.nodes, [](const auto& node) {
        return node.camera && !node.camera->lens.isDefault();
      }))
    return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
  if (requiresAmbientOcclusionParams && !std::ranges::any_of(parsed.nodes, [](const auto& node) {
        return node.camera && !node.camera->ambientOcclusionParams.isDefault();
      }))
    return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
  if (requiresShadowCascades && !std::ranges::any_of(parsed.nodes, [](const auto& node) {
        return node.light && node.light->shadowCascadeDistance != 0.0f;
      }))
    return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
  if (requiresAreaLightEmissive && !std::ranges::any_of(parsed.nodes, [](const auto& node) {
        return (node.light && node.light->kind == DecodedLightKind::Area) ||
               (node.meshAsset && !node.emissiveOverride.isDefault());
      }))
    return ResultT::Err(SceneSourceParseError::InvalidComponentGroup);
  if (localShadowCount > 1) return ResultT::Err(SceneSourceParseError::InvalidLocalShadowSelection);

  if (lineIndex != lines.size()) return ResultT::Err(SceneSourceParseError::TrailingContent);

  return ResultT::Ok(std::move(parsed));
}

std::string serializeSceneSource(const ParsedSceneSource& source) {
  std::string out;
  if (std::ranges::any_of(source.nodes, [](const auto& node) {
        return (node.light && node.light->kind == DecodedLightKind::Area) ||
               (node.meshAsset && !node.emissiveOverride.isDefault());
      }))
    out += kAreaLightEmissiveVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) {
        return node.light && node.light->shadowCascadeDistance != 0.0f;
      }))
    out += kShadowCascadesVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) {
        return node.camera && !node.camera->ambientOcclusionParams.isDefault();
      }))
    out += kAmbientOcclusionParamsVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.camera && !node.camera->lens.isDefault(); }))
    out += kLensVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.light && node.light->shadowPcf; }))
    out += kShadowPcfVersionLine;
  else if (source.blackSkyBackground)
    out += kBlackSkyVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.light && node.light->needsShadowCoverageVersion(); }))
    out += kShadowCoverageVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.camera && !node.camera->depthOfField.isDefault(); }))
    out += kDepthOfFieldVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.camera && node.camera->hasLookLutSettings(); }))
    out += kLookLutVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.camera && node.camera->screenSpaceDiffuseGi; }))
    out += kScreenSpaceDiffuseGiVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.camera && node.camera->temporalAntialiasing; }))
    out += kTemporalAntialiasingVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.camera && node.camera->ambientOcclusion; }))
    out += kAmbientOcclusionVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.light && node.light->shadowDepthOffset != 0.0f; }))
    out += kShadowDepthOffsetVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.camera && !node.camera->shadowGrade.isDefault(); }))
    out += kShadowGradeVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.planarReflection; }))
    out += kPlanarReflectionVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.light && node.light->castLocalShadow; }))
    out += kLocalShadowVersionLine;
  else if (source.environment)
    out += kEnvironmentVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.prefabBaseline.has_value(); }))
    out += kPrefabBaselineVersionLine;
  else if (std::ranges::any_of(source.nodes, [](const auto& node) { return node.prefabOrigin.has_value(); }))
    out += kPrefabVersionLine;
  else
    out += kVersionLine;
  out += '\n';
  out += kNodeCountPrefix;
  out += std::to_string(source.nodes.size());
  out += '\n';
  out += kActiveCameraPrefix;
  out += source.activeCameraNodeId.has_value() ? std::to_string(*source.activeCameraNodeId)
                                                : std::string(kNoneToken);
  out += '\n';
  if (source.environment) {
    out += kEnvironmentPrefix;
    out += toString(*source.environment);
    out += '\n';
  }
  if (source.blackSkyBackground) {
    out += kBlackSkyLine;
    out += '\n';
  }

  for (const ParsedSceneNode& node : source.nodes) {
    out += kNodePrefix;
    out += std::string(kNodeIdPrefix) + std::to_string(node.nodeId);
    out += ' ';
    out += std::string(kGuidPrefix) + toString(node.entityGuid);
    if (!node.name.empty()) {
      out += " name=\"";
      for (const char c : node.name) {
        if (c == '"' || c == '\\') out += '\\';
        out += c;
      }
      out += '"';
    }
    if (node.prefabOrigin) {
      out += ' ';
      out += kPrefabPrefix;
      out += toString(*node.prefabOrigin);
      if (node.prefabBaseline) {
        out += ' ';
        out += kBaselinePrefix;
        out += *node.prefabBaseline;
      }
    }
    out += ' ';
    out += std::string(kParentPrefix) +
           (node.parentNodeId.has_value() ? std::to_string(*node.parentNodeId) : std::string(kNoneToken));
    out += ' ';
    out += std::string(kPositionPrefix) + formatFloat(node.transform.positionX) + ' ' +
           formatFloat(node.transform.positionY) + ' ' + formatFloat(node.transform.positionZ);
    out += ' ';
    out += std::string(kRotationPrefix) + formatFloat(node.transform.eulerXRadians) + ' ' +
           formatFloat(node.transform.eulerYRadians) + ' ' + formatFloat(node.transform.eulerZRadians);
    out += ' ';
    out += std::string(kScalePrefix) + formatFloat(node.transform.scaleX) + ' ' + formatFloat(node.transform.scaleY) +
           ' ' + formatFloat(node.transform.scaleZ);

    if (node.meshAsset.has_value()) {
      out += ' ';
      out += std::string(kMeshPrefix) + toString(*node.meshAsset);
      if (node.materialAsset.has_value()) {
        out += ' ';
        out += std::string(kMaterialPrefix) + toString(*node.materialAsset);
      }
      if (!node.emissiveOverride.isDefault()) {
        out += ' ';
        out += std::string(kEmissiveOverridePrefix) + (node.emissiveOverride.enabled ? "1" : "0") + ' ' +
               formatFloat(node.emissiveOverride.colorR) + ' ' + formatFloat(node.emissiveOverride.colorG) + ' ' +
               formatFloat(node.emissiveOverride.colorB);
      }
    } else if (node.camera.has_value()) {
      out += ' ';
      out += std::string(kCameraFovYPrefix) + formatFloat(node.camera->fovYRadians) + ' ' +
             std::string(kCameraNearZPrefix) + formatFloat(node.camera->nearZ) + ' ' +
             std::string(kCameraFarZPrefix) + formatFloat(node.camera->farZ) + ' ' +
             std::string(kCameraExposureEvPrefix) + formatFloat(node.camera->exposureCompensationEv);
      // Plan 0065 P1 (Spec 0065 Corrections 2026-10-22; fixes Plan 0049 F5): the
      // fog group is written unless it equals the no-group default, so a group
      // that is off (density 0) keeps its other values, and an absent group
      // reads back as exactly what was there.
      const DecodedCameraFog& fog = node.camera->fog;
      if (!isNoGroupDefault(fog)) {
        out += ' ';
        out += std::string(kFogPrefix) + formatFloat(fog.density) + ' ' + formatFloat(fog.height) + ' ' +
               formatFloat(fog.heightFalloff) + ' ' + formatFloat(fog.maxOpacity) + ' ' +
               std::string(kFogColorPrefix) + formatFloat(fog.colorR) + ' ' + formatFloat(fog.colorG) + ' ' +
               formatFloat(fog.colorB);
      }
      // Likewise the bloom group.
      const DecodedCameraBloom& bloom = node.camera->bloom;
      if (!isNoGroupDefault(bloom)) {
        out += ' ';
        out += std::string(kBloomPrefix) + formatFloat(bloom.strength) + ' ' + formatFloat(bloom.threshold);
      }
      const auto& grade = node.camera->shadowGrade;
      if (!grade.isDefault()) {
        out += ' ';
        out += std::string(kShadowGradePrefix) + (grade.enabled ? "1" : "0") + ' ' +
               formatFloat(grade.strength) + ' ' + formatFloat(grade.lower) + ' ' + formatFloat(grade.upper);
      }
      if (node.camera->ambientOcclusion) out += " ambient_occlusion=1";
      if (node.camera->temporalAntialiasing) out += " temporal_antialiasing=1";
      if (node.camera->screenSpaceDiffuseGi) out += " screen_space_diffuse_gi=1";
      if (node.camera->hasLookLutSettings()) {
        const auto& asset = node.camera->lookLutAsset;
        out += std::string(" look_lut=") + (asset ? toString(*asset) : "none") + ' ' +
               formatFloat(node.camera->lookLutStrength);
      }
      const auto& lens = node.camera->depthOfField;
      if (!lens.isDefault()) {
        out += " " + std::string(kDepthOfFieldPrefix) +
               (lens.enabled ? "on" : "off") + ' ' + formatFloat(lens.focusDistance) + ' ' +
               formatFloat(lens.farTransition) + ' ' + formatFloat(lens.farBlurRadius);
      }
      const auto& camLens = node.camera->lens;
      if (!camLens.isVignetteDefault()) {
        out += " " + std::string(kVignettePrefix) + formatFloat(camLens.vignetteIntensity) + ' ' +
               formatFloat(camLens.vignetteSmoothness) + ' ' + formatFloat(camLens.vignetteRoundness) + ' ' +
               (camLens.vignetteRounded ? "1" : "0");
      }
      if (!camLens.isChromaticAberrationDefault()) {
        out += " " + std::string(kChromaticAberrationPrefix) + formatFloat(camLens.chromaticAberrationIntensity);
      }
      const auto& aoParams = node.camera->ambientOcclusionParams;
      if (!aoParams.isDefault()) {
        out += " " + std::string(kAmbientOcclusionParamsPrefix) + formatFloat(aoParams.intensity) + ' ' +
               formatFloat(aoParams.radius) + ' ' + formatFloat(aoParams.maxRadiusPixels);
      }
    } else if (node.light.has_value()) {
      out += ' ';
      out += std::string(kLightPrefix) +
             (node.light->kind == DecodedLightKind::Directional ? std::string(kDirectionalToken)
              : node.light->kind == DecodedLightKind::Point     ? std::string(kPointToken)
                                                                : std::string(kAreaToken));
      out += ' ';
      out += std::string(kColorPrefix) + formatFloat(node.light->colorR) + ' ' + formatFloat(node.light->colorG) + ' ' +
             formatFloat(node.light->colorB);
      out += ' ';
      out += std::string(kIntensityPrefix) + formatFloat(node.light->intensity);
      if (node.light->kind == DecodedLightKind::Point || node.light->kind == DecodedLightKind::Area) {
        out += ' ';
        out += std::string(kRangePrefix) + formatFloat(node.light->range);
      }
      if (node.light->kind == DecodedLightKind::Area) {
        out += ' ';
        out += std::string(kAreaSizePrefix) + formatFloat(node.light->areaWidth) + ' ' +
               formatFloat(node.light->areaHeight);
        if (node.light->areaTwoSided) {
          out += ' ';
          out += kAreaTwoSidedToken;
        }
        if (node.light->areaMode == DecodedAreaEmissionMode::GiOnly) {
          out += ' ';
          out += std::string(kAreaModePrefix) + std::string(kAreaModeGiOnlyToken);
        } else if (node.light->areaMode == DecodedAreaEmissionMode::DirectOnly) {
          out += ' ';
          out += std::string(kAreaModePrefix) + std::string(kAreaModeDirectOnlyToken);
        }
      }
      if (node.light->shadowDepthOffset != 0.0f) {
        out += ' ';
        out += std::string(kShadowDepthOffsetPrefix) + formatFloat(node.light->shadowDepthOffset);
      }
      if (node.light->shadowWidth != kDefaultDirectionalShadowWidth) {
        out += ' ';
        out += std::string(kShadowWidthPrefix) + formatFloat(node.light->shadowWidth);
      }
      if (node.light->shadowPcf) {
        out += ' ';
        out += kShadowPcfToken;
      }
      if (node.light->shadowCascadeDistance != 0.0f) {
        out += ' ';
        out += std::string(kShadowCascadeDistancePrefix) + formatFloat(node.light->shadowCascadeDistance);
      }
      if (node.light->castLocalShadow) {
        out += ' ';
        out += kLocalShadowToken;
      }
    }

    if (node.planarReflection) {
      out += ' ';
      out += kPlanarReflectionToken;
    }
    out += '\n';
  }

  return out;
}

}  // namespace atlantis::asset_system
