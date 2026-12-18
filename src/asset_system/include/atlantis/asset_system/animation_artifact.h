#pragma once

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/result.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::asset_system {

// Binary companion skin (.askin v1) and animation clip (.aanim v1) codecs (Spec 0211 R1, ADR 0252).
inline constexpr std::uint32_t kSkinArtifactSchemaVersion = 1;
inline constexpr std::uint32_t kAnimationArtifactSchemaVersion = 1;
inline constexpr std::uint32_t kMaxSkinJoints = 256;
inline constexpr std::uint32_t kMaxAnimationClips = 128;
inline constexpr std::uint32_t kMaxAnimationChannels = 4096;

enum class AnimationArtifactError {
  TooSmall,
  BadMagic,
  UnsupportedSchema,
  MalformedData,
  InvalidJointHierarchy,
  InvalidWeight,
  InvalidKeyframe,
};

[[nodiscard]] std::string_view toString(AnimationArtifactError error) noexcept;

struct SkinJoint {
  std::string name;
  std::int32_t parentIndex = -1;
  std::array<float, 3> bindTranslation{0.0f, 0.0f, 0.0f};
  std::array<float, 4> bindRotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> bindScale{1.0f, 1.0f, 1.0f};
  std::array<float, 16> inverseBindMatrix{
      1.0f, 0.0f, 0.0f, 0.0f,
      0.0f, 1.0f, 0.0f, 0.0f,
      0.0f, 0.0f, 1.0f, 0.0f,
      0.0f, 0.0f, 0.0f, 1.0f,
  };
};

struct SkinVertexInfluence {
  std::array<std::uint16_t, 4> joints{0, 0, 0, 0};
  std::array<float, 4> weights{1.0f, 0.0f, 0.0f, 0.0f};
};

struct SkinAssetData {
  AssetId meshAssetId = 0;
  std::vector<SkinJoint> joints;
  std::vector<SkinVertexInfluence> vertices;
};

enum class AnimationTargetKind : std::uint8_t {
  SkinJoint = 0,
  SceneNode = 1,
};

enum class AnimationProperty : std::uint8_t {
  Translation = 0,
  Rotation = 1,
  Scale = 2,
};

enum class AnimationInterpolation : std::uint8_t {
  Step = 0,
  Linear = 1,
  CubicSpline = 2,
};

struct AnimationChannel {
  AnimationTargetKind targetKind = AnimationTargetKind::SkinJoint;
  std::uint32_t targetJointIndex = 0;
  std::string targetNodeName;
  AnimationProperty property = AnimationProperty::Translation;
  AnimationInterpolation interpolation = AnimationInterpolation::Linear;
  std::vector<float> times;
  std::vector<float> values;
};

struct AnimationClip {
  std::string name;
  float durationSeconds = 0.0f;
  std::vector<AnimationChannel> channels;
};

struct AnimationClipSet {
  std::vector<AnimationClip> clips;
};

[[nodiscard]] atlantis::Result<std::vector<std::byte>, AnimationArtifactError> encodeSkinArtifact(
    const SkinAssetData& skin);
[[nodiscard]] atlantis::Result<SkinAssetData, AnimationArtifactError> decodeSkinArtifact(
    std::span<const std::byte> bytes);

[[nodiscard]] atlantis::Result<std::vector<std::byte>, AnimationArtifactError> encodeAnimationArtifact(
    const AnimationClipSet& clipSet);
[[nodiscard]] atlantis::Result<AnimationClipSet, AnimationArtifactError> decodeAnimationArtifact(
    std::span<const std::byte> bytes);

}  // namespace atlantis::asset_system
