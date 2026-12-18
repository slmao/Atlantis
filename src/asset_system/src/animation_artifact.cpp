#include <atlantis/asset_system/animation_artifact.h>

#include <bit>
#include <cmath>
#include <limits>
#include <optional>

namespace atlantis::asset_system {

namespace {

constexpr std::array<std::uint8_t, 4> kSkinMagic{'A', 'S', 'K', 'N'};
constexpr std::array<std::uint8_t, 4> kAnimMagic{'A', 'A', 'N', 'M'};

void writeU8(std::vector<std::byte>& out, std::uint8_t v) { out.push_back(static_cast<std::byte>(v)); }

void writeU16(std::vector<std::byte>& out, std::uint16_t v) {
  out.push_back(static_cast<std::byte>(v & 0xFFu));
  out.push_back(static_cast<std::byte>((v >> 8) & 0xFFu));
}

void writeU32(std::vector<std::byte>& out, std::uint32_t v) {
  for (int i = 0; i < 4; ++i) out.push_back(static_cast<std::byte>((v >> (i * 8)) & 0xFFu));
}

void writeI32(std::vector<std::byte>& out, std::int32_t v) { writeU32(out, std::bit_cast<std::uint32_t>(v)); }

void writeU64(std::vector<std::byte>& out, std::uint64_t v) {
  for (int i = 0; i < 8; ++i) out.push_back(static_cast<std::byte>((v >> (i * 8)) & 0xFFu));
}

void writeF32(std::vector<std::byte>& out, float v) { writeU32(out, std::bit_cast<std::uint32_t>(v)); }

void writeString(std::vector<std::byte>& out, std::string_view s) {
  writeU32(out, static_cast<std::uint32_t>(s.size()));
  for (char c : s) out.push_back(static_cast<std::byte>(static_cast<std::uint8_t>(c)));
}

class Reader {
 public:
  explicit Reader(std::span<const std::byte> data) : data_(data) {}

  [[nodiscard]] std::size_t remaining() const noexcept { return data_.size() - pos_; }

  bool readU8(std::uint8_t& out) noexcept {
    if (remaining() < 1) return false;
    out = std::to_integer<std::uint8_t>(data_[pos_++]);
    return true;
  }

  bool readU16(std::uint16_t& out) noexcept {
    if (remaining() < 2) return false;
    const auto b0 = std::to_integer<std::uint16_t>(data_[pos_++]);
    const auto b1 = std::to_integer<std::uint16_t>(data_[pos_++]);
    out = static_cast<std::uint16_t>(b0 | (b1 << 8));
    return true;
  }

  bool readU32(std::uint32_t& out) noexcept {
    if (remaining() < 4) return false;
    std::uint32_t v = 0;
    for (int i = 0; i < 4; ++i) v |= static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(data_[pos_++])) << (i * 8);
    out = v;
    return true;
  }

  bool readI32(std::int32_t& out) noexcept {
    std::uint32_t raw = 0;
    if (!readU32(raw)) return false;
    out = std::bit_cast<std::int32_t>(raw);
    return true;
  }

  bool readU64(std::uint64_t& out) noexcept {
    if (remaining() < 8) return false;
    std::uint64_t v = 0;
    for (int i = 0; i < 8; ++i) v |= static_cast<std::uint64_t>(std::to_integer<std::uint8_t>(data_[pos_++])) << (i * 8);
    out = v;
    return true;
  }

  bool readF32(float& out) noexcept {
    std::uint32_t raw = 0;
    if (!readU32(raw)) return false;
    out = std::bit_cast<float>(raw);
    return true;
  }

  bool readString(std::string& out, std::uint32_t maxLen = 1024u) {
    std::uint32_t len = 0;
    if (!readU32(len) || len > maxLen || remaining() < len) return false;
    out.resize(len);
    for (std::uint32_t i = 0; i < len; ++i) out[i] = static_cast<char>(std::to_integer<std::uint8_t>(data_[pos_++]));
    return true;
  }

 private:
  std::span<const std::byte> data_;
  std::size_t pos_ = 0;
};

[[nodiscard]] bool allFinite(std::span<const float> vals) noexcept {
  for (float v : vals) {
    if (!std::isfinite(v)) return false;
  }
  return true;
}

[[nodiscard]] std::size_t valueComponents(AnimationProperty prop) noexcept {
  switch (prop) {
    case AnimationProperty::Translation:
    case AnimationProperty::Scale:
      return 3;
    case AnimationProperty::Rotation:
      return 4;
  }
  return 3;
}

[[nodiscard]] std::optional<AnimationArtifactError> validateSkin(const SkinAssetData& skin) noexcept {
  if (skin.joints.empty() || skin.joints.size() > kMaxSkinJoints || skin.vertices.empty()) {
    return AnimationArtifactError::MalformedData;
  }
  const std::size_t jointCount = skin.joints.size();
  for (std::size_t i = 0; i < jointCount; ++i) {
    const SkinJoint& j = skin.joints[i];
    if (j.parentIndex < -1 || j.parentIndex >= static_cast<std::int32_t>(jointCount) ||
        j.parentIndex == static_cast<std::int32_t>(i)) {
      return AnimationArtifactError::InvalidJointHierarchy;
    }
    if (!allFinite(j.bindTranslation) || !allFinite(j.bindRotation) || !allFinite(j.bindScale) ||
        !allFinite(j.inverseBindMatrix)) {
      return AnimationArtifactError::MalformedData;
    }
    // Verify acyclic parent chain for each joint.
    std::int32_t cur = j.parentIndex;
    for (std::size_t hops = 0; cur >= 0; ++hops) {
      if (hops >= jointCount) return AnimationArtifactError::InvalidJointHierarchy;
      cur = skin.joints[static_cast<std::size_t>(cur)].parentIndex;
    }
  }
  for (const SkinVertexInfluence& v : skin.vertices) {
    float sum = 0.0f;
    for (std::size_t k = 0; k < 4; ++k) {
      if (v.joints[k] >= jointCount) return AnimationArtifactError::InvalidJointHierarchy;
      if (!std::isfinite(v.weights[k]) || v.weights[k] < 0.0f) return AnimationArtifactError::InvalidWeight;
      sum += v.weights[k];
    }
    if (!std::isfinite(sum) || sum <= 1e-6f) return AnimationArtifactError::InvalidWeight;
  }
  return std::nullopt;
}

[[nodiscard]] std::optional<AnimationArtifactError> validateClipSet(const AnimationClipSet& clipSet) noexcept {
  if (clipSet.clips.size() > kMaxAnimationClips) return AnimationArtifactError::MalformedData;
  for (const AnimationClip& clip : clipSet.clips) {
    if (clip.name.empty() || !std::isfinite(clip.durationSeconds) || clip.durationSeconds < 0.0f ||
        clip.channels.size() > kMaxAnimationChannels) {
      return AnimationArtifactError::MalformedData;
    }
    for (const AnimationChannel& ch : clip.channels) {
      if (ch.targetKind == AnimationTargetKind::SceneNode && ch.targetNodeName.empty()) {
        return AnimationArtifactError::MalformedData;
      }
      if (ch.times.empty()) return AnimationArtifactError::InvalidKeyframe;
      float prevTime = -std::numeric_limits<float>::infinity();
      for (float t : ch.times) {
        if (!std::isfinite(t) || t < 0.0f || t < prevTime) return AnimationArtifactError::InvalidKeyframe;
        prevTime = t;
      }
      const std::size_t comps = valueComponents(ch.property);
      const std::size_t mult = (ch.interpolation == AnimationInterpolation::CubicSpline) ? 3u : 1u;
      if (ch.values.size() != ch.times.size() * comps * mult || !allFinite(ch.values)) {
        return AnimationArtifactError::InvalidKeyframe;
      }
    }
  }
  return std::nullopt;
}

}  // namespace

std::string_view toString(AnimationArtifactError error) noexcept {
  switch (error) {
    case AnimationArtifactError::TooSmall:
      return "TooSmall";
    case AnimationArtifactError::BadMagic:
      return "BadMagic";
    case AnimationArtifactError::UnsupportedSchema:
      return "UnsupportedSchema";
    case AnimationArtifactError::MalformedData:
      return "MalformedData";
    case AnimationArtifactError::InvalidJointHierarchy:
      return "InvalidJointHierarchy";
    case AnimationArtifactError::InvalidWeight:
      return "InvalidWeight";
    case AnimationArtifactError::InvalidKeyframe:
      return "InvalidKeyframe";
  }
  return "Unknown";
}

atlantis::Result<std::vector<std::byte>, AnimationArtifactError> encodeSkinArtifact(const SkinAssetData& skin) {
  using R = atlantis::Result<std::vector<std::byte>, AnimationArtifactError>;
  if (const auto err = validateSkin(skin)) return R::Err(*err);

  std::vector<std::byte> out;
  out.reserve(24 + skin.joints.size() * 128 + skin.vertices.size() * 24);
  for (std::uint8_t b : kSkinMagic) writeU8(out, b);
  writeU32(out, kSkinArtifactSchemaVersion);
  writeU64(out, skin.meshAssetId);
  writeU32(out, static_cast<std::uint32_t>(skin.joints.size()));
  writeU32(out, static_cast<std::uint32_t>(skin.vertices.size()));

  for (const SkinJoint& j : skin.joints) {
    writeString(out, j.name);
    writeI32(out, j.parentIndex);
    for (float f : j.bindTranslation) writeF32(out, f);
    for (float f : j.bindRotation) writeF32(out, f);
    for (float f : j.bindScale) writeF32(out, f);
    for (float f : j.inverseBindMatrix) writeF32(out, f);
  }
  for (const SkinVertexInfluence& v : skin.vertices) {
    for (std::uint16_t j : v.joints) writeU16(out, j);
    for (float w : v.weights) writeF32(out, w);
  }
  return R::Ok(std::move(out));
}

atlantis::Result<SkinAssetData, AnimationArtifactError> decodeSkinArtifact(std::span<const std::byte> bytes) {
  using R = atlantis::Result<SkinAssetData, AnimationArtifactError>;
  if (bytes.size() < 24) return R::Err(AnimationArtifactError::TooSmall);
  Reader r(bytes);
  for (std::uint8_t expected : kSkinMagic) {
    std::uint8_t b = 0;
    if (!r.readU8(b) || b != expected) return R::Err(AnimationArtifactError::BadMagic);
  }
  std::uint32_t schema = 0;
  if (!r.readU32(schema) || schema != kSkinArtifactSchemaVersion) {
    return R::Err(AnimationArtifactError::UnsupportedSchema);
  }
  SkinAssetData skin;
  std::uint32_t jointCount = 0;
  std::uint32_t vertexCount = 0;
  if (!r.readU64(skin.meshAssetId) || !r.readU32(jointCount) || !r.readU32(vertexCount) ||
      jointCount == 0 || jointCount > kMaxSkinJoints || vertexCount == 0) {
    return R::Err(AnimationArtifactError::MalformedData);
  }
  skin.joints.resize(jointCount);
  for (SkinJoint& j : skin.joints) {
    if (!r.readString(j.name) || !r.readI32(j.parentIndex)) return R::Err(AnimationArtifactError::MalformedData);
    for (float& f : j.bindTranslation) if (!r.readF32(f)) return R::Err(AnimationArtifactError::MalformedData);
    for (float& f : j.bindRotation) if (!r.readF32(f)) return R::Err(AnimationArtifactError::MalformedData);
    for (float& f : j.bindScale) if (!r.readF32(f)) return R::Err(AnimationArtifactError::MalformedData);
    for (float& f : j.inverseBindMatrix) if (!r.readF32(f)) return R::Err(AnimationArtifactError::MalformedData);
  }
  if (r.remaining() != static_cast<std::size_t>(vertexCount) * 24u) {
    return R::Err(AnimationArtifactError::MalformedData);
  }
  skin.vertices.resize(vertexCount);
  for (SkinVertexInfluence& v : skin.vertices) {
    for (std::uint16_t& j : v.joints) if (!r.readU16(j)) return R::Err(AnimationArtifactError::MalformedData);
    for (float& w : v.weights) if (!r.readF32(w)) return R::Err(AnimationArtifactError::MalformedData);
  }
  if (const auto err = validateSkin(skin)) return R::Err(*err);
  return R::Ok(std::move(skin));
}

atlantis::Result<std::vector<std::byte>, AnimationArtifactError> encodeAnimationArtifact(
    const AnimationClipSet& clipSet) {
  using R = atlantis::Result<std::vector<std::byte>, AnimationArtifactError>;
  if (const auto err = validateClipSet(clipSet)) return R::Err(*err);

  std::vector<std::byte> out;
  for (std::uint8_t b : kAnimMagic) writeU8(out, b);
  writeU32(out, kAnimationArtifactSchemaVersion);
  writeU32(out, static_cast<std::uint32_t>(clipSet.clips.size()));
  for (const AnimationClip& clip : clipSet.clips) {
    writeString(out, clip.name);
    writeF32(out, clip.durationSeconds);
    writeU32(out, static_cast<std::uint32_t>(clip.channels.size()));
    for (const AnimationChannel& ch : clip.channels) {
      writeU8(out, static_cast<std::uint8_t>(ch.targetKind));
      writeU8(out, static_cast<std::uint8_t>(ch.property));
      writeU8(out, static_cast<std::uint8_t>(ch.interpolation));
      writeU8(out, 0u);
      writeU32(out, ch.targetJointIndex);
      writeString(out, ch.targetNodeName);
      writeU32(out, static_cast<std::uint32_t>(ch.times.size()));
      for (float t : ch.times) writeF32(out, t);
      writeU32(out, static_cast<std::uint32_t>(ch.values.size()));
      for (float v : ch.values) writeF32(out, v);
    }
  }
  return R::Ok(std::move(out));
}

atlantis::Result<AnimationClipSet, AnimationArtifactError> decodeAnimationArtifact(std::span<const std::byte> bytes) {
  using R = atlantis::Result<AnimationClipSet, AnimationArtifactError>;
  if (bytes.size() < 12) return R::Err(AnimationArtifactError::TooSmall);
  Reader r(bytes);
  for (std::uint8_t expected : kAnimMagic) {
    std::uint8_t b = 0;
    if (!r.readU8(b) || b != expected) return R::Err(AnimationArtifactError::BadMagic);
  }
  std::uint32_t schema = 0;
  std::uint32_t clipCount = 0;
  if (!r.readU32(schema) || schema != kAnimationArtifactSchemaVersion) {
    return R::Err(AnimationArtifactError::UnsupportedSchema);
  }
  if (!r.readU32(clipCount) || clipCount > kMaxAnimationClips) return R::Err(AnimationArtifactError::MalformedData);

  AnimationClipSet set;
  set.clips.resize(clipCount);
  for (AnimationClip& clip : set.clips) {
    std::uint32_t chCount = 0;
    if (!r.readString(clip.name) || !r.readF32(clip.durationSeconds) || !r.readU32(chCount) ||
        chCount > kMaxAnimationChannels) {
      return R::Err(AnimationArtifactError::MalformedData);
    }
    clip.channels.resize(chCount);
    for (AnimationChannel& ch : clip.channels) {
      std::uint8_t tk = 0, prop = 0, interp = 0, pad = 0;
      if (!r.readU8(tk) || !r.readU8(prop) || !r.readU8(interp) || !r.readU8(pad) ||
          tk > 1 || prop > 2 || interp > 2) {
        return R::Err(AnimationArtifactError::MalformedData);
      }
      ch.targetKind = static_cast<AnimationTargetKind>(tk);
      ch.property = static_cast<AnimationProperty>(prop);
      ch.interpolation = static_cast<AnimationInterpolation>(interp);
      std::uint32_t timeCount = 0, valCount = 0;
      if (!r.readU32(ch.targetJointIndex) || !r.readString(ch.targetNodeName) || !r.readU32(timeCount) ||
          timeCount == 0 || r.remaining() < static_cast<std::size_t>(timeCount) * 4u) {
        return R::Err(AnimationArtifactError::MalformedData);
      }
      ch.times.resize(timeCount);
      for (float& t : ch.times) if (!r.readF32(t)) return R::Err(AnimationArtifactError::MalformedData);
      if (!r.readU32(valCount) || r.remaining() < static_cast<std::size_t>(valCount) * 4u) {
        return R::Err(AnimationArtifactError::MalformedData);
      }
      ch.values.resize(valCount);
      for (float& v : ch.values) if (!r.readF32(v)) return R::Err(AnimationArtifactError::MalformedData);
    }
  }
  if (r.remaining() != 0) return R::Err(AnimationArtifactError::MalformedData);
  if (const auto err = validateClipSet(set)) return R::Err(*err);
  return R::Ok(std::move(set));
}

}  // namespace atlantis::asset_system
