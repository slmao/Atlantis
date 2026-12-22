#pragma once

#include <atlantis/asset_system/animation_artifact.h>

#include <array>
#include <cstddef>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::asset_system {

// Pure deterministic CPU pose sampling, cross-fade, and 60-byte linear-blend skinning (Spec 0211 R1).
struct JointPoseTrs {
  std::array<float, 3> translation{0.0f, 0.0f, 0.0f};
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> scale{1.0f, 1.0f, 1.0f};
};

struct NodePoseSample {
  std::string nodeName;
  bool hasTranslation = false;
  bool hasRotation = false;
  bool hasScale = false;
  JointPoseTrs trs;
};

[[nodiscard]] float wrapAnimationTime(float timeSeconds, float durationSeconds, bool looping) noexcept;

void initializeBindPose(const SkinAssetData& skin, std::vector<JointPoseTrs>& outPose);

void sampleSkinClip(const AnimationClip& clip, float timeSeconds, bool looping, std::vector<JointPoseTrs>& inOutPose);

void blendSkinPoses(std::span<const JointPoseTrs> fromPose, std::span<const JointPoseTrs> toPose, float alpha,
                    std::vector<JointPoseTrs>& outPose);

// Spec 0279 A4 R1: normalized multi-clip TRS blend with hemisphere-aligned shortest-path quaternions.
void blendSkinPosesMulti(std::span<const std::span<const JointPoseTrs>> poses, std::span<const float> weights,
                         std::vector<JointPoseTrs>& outPose);

// Spec 0282 A5 R1: subtree bone masks, bit-preserving masked overlay blend, and pre-IBM socket transforms.
[[nodiscard]] std::vector<float> buildSubtreeBoneMask(const SkinAssetData& skin, std::string_view rootJointName,
                                                      std::span<const std::string_view> excludedJointNames = {},
                                                      float weight = 1.0f);

void applyMaskedSkinPoseOverlay(std::span<const JointPoseTrs> basePose, std::span<const JointPoseTrs> overlayPose,
                                std::span<const float> jointWeights, float overlayWeight,
                                std::vector<JointPoseTrs>& outPose);

[[nodiscard]] float computeUnmaskedJointMaxDelta(std::span<const JointPoseTrs> poseA,
                                                 std::span<const JointPoseTrs> poseB,
                                                 std::span<const float> jointWeights) noexcept;

[[nodiscard]] std::array<float, 16> evaluateSocketWorldMatrix(const std::array<float, 16>& entityWorldColMajor,
                                                              std::span<const std::array<float, 16>> jointGlobals,
                                                              std::uint32_t jointIndex,
                                                              const JointPoseTrs& localOffset) noexcept;

[[nodiscard]] JointPoseTrs decomposeAffineMat4ToTrs(const std::array<float, 16>& colMajor) noexcept;

void computeSkinMatrices(const SkinAssetData& skin, std::span<const JointPoseTrs> localPose,
                         std::vector<std::array<float, 16>>& scratchGlobals,
                         std::vector<std::array<float, 16>>& outSkinMatrices);

// Transforms 60-byte .amesh vertices (pos/normal/tangent.xyz) into caller-owned outVertexBytes60 with zero allocations.
[[nodiscard]] bool evaluateLinearBlendSkinning(std::span<const std::byte> bindVertexBytes60, const SkinAssetData& skin,
                                               std::span<const std::array<float, 16>> skinMatrices,
                                               std::span<std::byte> outVertexBytes60) noexcept;

void sampleSceneNodeClip(const AnimationClip& clip, float timeSeconds, bool looping,
                         std::vector<NodePoseSample>& outNodes);

// Converts xyzw quaternion into Atlantis ADR-0050 Euler radians (Ry * Rx * Rz).
[[nodiscard]] std::array<float, 3> quaternionToEulerYxz(const std::array<float, 4>& xyzw) noexcept;

// Spec 0276 A2 R1: root joint trajectory & loop-seam diagnostics for Clip Preview.
struct ClipRootSample {
  float timeSeconds = 0.0f;
  std::array<float, 3> rootPosition{0.0f, 0.0f, 0.0f};
  float yawRadians = 0.0f;
};

struct ClipLoopSeamReport {
  float maxJointTranslationDelta = 0.0f;
  float maxJointRotationAngleRad = 0.0f;
  bool hasLoopSeam = false;
};

[[nodiscard]] std::vector<ClipRootSample> sampleClipRootTrajectory(
    const SkinAssetData& skin, const AnimationClip& clip, std::uint32_t sampleCount,
    float startSeconds = 0.0f, float endSeconds = -1.0f);

[[nodiscard]] ClipLoopSeamReport measureClipLoopSeam(
    const SkinAssetData& skin, const AnimationClip& clip, float startSeconds = 0.0f, float endSeconds = -1.0f,
    float translationThreshold = 1e-2f, float rotationRadThreshold = 0.05f);

}  // namespace atlantis::asset_system
