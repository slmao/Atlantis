#pragma once

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/result.h>

#include <array>
#include <cstdint>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::asset_system {

// Canonical skeleton descriptor, bone-path signature, joint remap, and atlantis.anim_library/1 manifest (Spec 0273 / ADR 0310).
inline constexpr std::string_view kAnimationLibrarySchemaVersion = "atlantis.anim_library/1";
inline constexpr float kSkeletonBindTranslationTolerance = 1e-3f;
inline constexpr float kSkeletonBindScaleTolerance = 1e-3f;
inline constexpr float kSkeletonBindRotationDotMin = 0.9995f;
inline constexpr float kSkinPaletteIbmTolerance = 1e-5f;

struct SkeletonBone {
  std::string name;
  std::string path;  // Slash-delimited canonical path from skeleton root (disambiguates duplicate leaf names).
  std::int32_t parentIndex = -1;
  std::array<float, 3> bindTranslation{0.0f, 0.0f, 0.0f};
  std::array<float, 4> bindRotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> bindScale{1.0f, 1.0f, 1.0f};
};

struct SkeletonDescriptor {
  std::string skeletonId;
  std::string signature;  // "skel_<16hex>" FNV-1a over sorted canonical bone paths + quantized bind TRS.
  std::vector<SkeletonBone> bones;
};

enum class SkeletonRemapStatus {
  Compatible,
  EmptySkeleton,
  MissingBone,
  ParentMismatch,
  BindPoseMismatch,
};

struct SkeletonRemapDiagnostic {
  SkeletonRemapStatus status = SkeletonRemapStatus::Compatible;
  std::string bonePath;
  std::string message;
};

struct SkeletonRemapTable {
  bool compatible = false;
  std::vector<std::int32_t> sourceToTarget;  // Indexed by source joint; -1 when unmapped.
  std::vector<std::int32_t> targetToSource;  // Indexed by target joint; -1 when unmapped.
  std::vector<SkeletonRemapDiagnostic> diagnostics;
};

struct AnimationLibraryPart {
  std::string meshAssetGuid;
  std::string baseName;
  std::uint32_t paletteShareGroup = 0;
  bool compatible = true;
  std::vector<std::int32_t> jointRemap;  // Maps part joint index -> primary skeleton joint index.
  std::string diagnostic;
};

struct AnimationLibraryClip {
  std::string clipId;      // Persistent "clip_<16hex>" preserved across clip reordering.
  std::string sourceKey;   // Stable source identifier (disambiguated glTF animation key).
  std::string name;
  float durationSeconds = 0.0f;
  std::string skeletonSignature;
  bool loopDefault = true;
  std::uint32_t channelCount = 0;
  std::string targetKind = "skinned";  // "skinned" or "rigid"
  std::uint32_t sourceClipIndex = 0;
  std::string artifactPath;            // Optional relative .aanim path beside .animlib.json (Spec 0303 R2).
  std::string contentHash;             // Optional clip artifact content hash.
};

struct AnimationImportDiagnostic {
  std::string code;
  std::string severity = "warning";  // "info", "warning", "error"
  std::string nodePath;
  std::string message;
  std::string suggestion;
};

struct AnimationLibraryManifest {
  std::string schemaVersion = std::string(kAnimationLibrarySchemaVersion);
  std::string sourceGuid;
  SkeletonDescriptor skeleton;
  std::vector<AnimationLibraryPart> parts;
  std::vector<AnimationLibraryClip> clips;
  std::vector<AnimationImportDiagnostic> diagnostics;
};

enum class ClipReimportStatus {
  Matched,
  Reordered,
  Added,
  Missing,
  Ambiguous,
  IncompatibleSkeleton,
};

struct ClipReimportDiffEntry {
  ClipReimportStatus status = ClipReimportStatus::Matched;
  std::string clipId;
  std::string sourceKey;
  std::string name;
  std::int32_t previousIndex = -1;
  std::int32_t currentIndex = -1;
  std::string detail;
};

struct AnimationReimportDiff {
  bool skeletonCompatible = true;
  bool blocksPublish = false;
  std::vector<ClipReimportDiffEntry> entries;
  std::vector<SkeletonRemapDiagnostic> skeletonDiagnostics;
};

enum class AnimationLibraryParseError {
  MalformedJson,
  UnsupportedSchema,
  MissingRequiredField,
};

// Populates canonical slash-delimited paths and computes deterministic "skel_<16hex>" signature.
[[nodiscard]] SkeletonDescriptor buildSkeletonDescriptor(std::string skeletonId,
                                                         std::span<const SkinJoint> joints);
[[nodiscard]] std::string computeSkeletonSignature(std::span<const SkeletonBone> bones);
[[nodiscard]] std::string mintPersistentClipId(std::string_view sourceGuid, std::string_view sourceKey);

// Maps source skeleton joints onto target skeleton by canonical bone path and checks reference-pose compatibility.
[[nodiscard]] SkeletonRemapTable computeSkeletonRemap(const SkeletonDescriptor& source,
                                                      const SkeletonDescriptor& target);

// True iff two skins share identical joint order, hierarchy, bind TRS, and inverse bind matrices (Tier-1 GPU palette sharing).
[[nodiscard]] bool areSkinsPaletteCompatible(const SkinAssetData& a, const SkinAssetData& b) noexcept;

// Remaps SkinJoint channels of an incoming clip via sourceToTarget; unmapped channels are dropped.
[[nodiscard]] AnimationClip remapAnimationClipToSkeleton(const AnimationClip& clip,
                                                         const SkeletonRemapTable& remap);

// Preserves persistent ClipIds across reimport by matching sourceKey -> unique name + compatible skeletonSignature.
[[nodiscard]] AnimationReimportDiff reconcileAnimationLibraryReimport(const AnimationLibraryManifest& previous,
                                                                      AnimationLibraryManifest& incoming);

// Canonical JSON serialization and parsing for atlantis.anim_library/1 and reimport diff reports.
[[nodiscard]] std::string serializeAnimationLibraryManifest(const AnimationLibraryManifest& manifest);
[[nodiscard]] atlantis::Result<AnimationLibraryManifest, AnimationLibraryParseError>
parseAnimationLibraryManifest(std::string_view jsonText);
[[nodiscard]] std::string serializeAnimationReimportDiff(const AnimationReimportDiff& diff);

}  // namespace atlantis::asset_system
