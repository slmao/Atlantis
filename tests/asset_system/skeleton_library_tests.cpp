// Unit tests for Spec 0273 A1 R1/R5: canonical skeleton signatures, joint remapping,
// palette compatibility, persistent ClipId reconciliation, and atlantis.anim_library/1 JSON codec.

#include <atlantis/asset_system/skeleton_library.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cmath>
#include <string>
#include <vector>

namespace as = atlantis::asset_system;

namespace {

[[nodiscard]] as::SkinAssetData makeTwoBoneSkin(bool reverseOrder = false, float ibmOffsetX = 0.0f) {
  as::SkinAssetData skin;
  as::SkinJoint hips;
  hips.name = "Hips";
  hips.parentIndex = reverseOrder ? -1 : -1;
  hips.bindTranslation = {0.0f, 1.0f, 0.0f};
  hips.bindRotation = {0.0f, 0.0f, 0.0f, 1.0f};
  hips.bindScale = {1.0f, 1.0f, 1.0f};
  hips.inverseBindMatrix[13] = -1.0f;

  as::SkinJoint spine;
  spine.name = "Spine";
  spine.parentIndex = reverseOrder ? 1 : 0;
  spine.bindTranslation = {0.0f, 0.5f, 0.0f};
  spine.bindRotation = {0.0f, 0.70710678f, 0.0f, 0.70710678f};
  spine.bindScale = {1.0f, 1.0f, 1.0f};
  spine.inverseBindMatrix[12] = ibmOffsetX;
  spine.inverseBindMatrix[13] = -1.5f;

  if (reverseOrder) {
    skin.joints = {spine, hips};
  } else {
    skin.joints = {hips, spine};
  }
  return skin;
}

}  // namespace

TEST_CASE("Skeleton signature is order-independent, sign-invariant, and disambiguates duplicate names",
          "[asset_system][skeleton][animation][a1]") {
  const auto skinA = makeTwoBoneSkin(false);
  const auto skinB = makeTwoBoneSkin(true);
  auto skinNegQuat = skinA;
  for (float& c : skinNegQuat.joints[1].bindRotation) c = -c;

  const auto descA = as::buildSkeletonDescriptor("hero", skinA.joints);
  const auto descB = as::buildSkeletonDescriptor("hero_reordered", skinB.joints);
  const auto descNeg = as::buildSkeletonDescriptor("hero_neg_q", skinNegQuat.joints);

  REQUIRE(descA.signature.starts_with("skel_"));
  REQUIRE(descA.signature.size() == 21u);
  CHECK(descA.bones[0].path == "Hips");
  CHECK(descA.bones[1].path == "Hips/Spine");
  CHECK(descB.bones[0].path == "Hips/Spine");
  CHECK(descB.bones[1].path == "Hips");
  CHECK(descA.signature == "skel_f89754c5f158a6c7");
  CHECK(descA.signature == descB.signature);
  CHECK(descA.signature == descNeg.signature);

  // Duplicate sibling names get stable deterministic path suffixes.
  std::vector<as::SkinJoint> dupJoints;
  dupJoints.push_back(as::SkinJoint{.name = "Root", .parentIndex = -1});
  dupJoints.push_back(as::SkinJoint{.name = "Leaf", .parentIndex = 0, .bindTranslation = {1.0f, 0.0f, 0.0f}});
  dupJoints.push_back(as::SkinJoint{.name = "Leaf", .parentIndex = 0, .bindTranslation = {-1.0f, 0.0f, 0.0f}});
  const auto dupDesc = as::buildSkeletonDescriptor("dup", dupJoints);
  CHECK(dupDesc.bones[1].path == "Root/Leaf");
  CHECK(dupDesc.bones[2].path == "Root/Leaf#1");

  const std::string cid1 = as::mintPersistentClipId("0047eeee-0000-4000-8000-000000000001", "Idle");
  const std::string cid2 = as::mintPersistentClipId("0047eeee-0000-4000-8000-000000000001", "Idle");
  const std::string cid3 = as::mintPersistentClipId("0047eeee-0000-4000-8000-000000000001", "Walk");
  CHECK(cid1.starts_with("clip_"));
  CHECK(cid1.size() == 21u);
  CHECK(cid1 == "clip_a0367517fc58f343");
  CHECK(cid1 == cid2);
  CHECK(cid1 != cid3);
}

TEST_CASE("computeSkeletonRemap maps reordered joints and reports exact bone-path diagnostics on mismatch",
          "[asset_system][skeleton][animation][a1]") {
  const auto target = as::buildSkeletonDescriptor("primary", makeTwoBoneSkin(false).joints);
  const auto reordered = as::buildSkeletonDescriptor("reordered", makeTwoBoneSkin(true).joints);

  const auto ok = as::computeSkeletonRemap(reordered, target);
  REQUIRE(ok.compatible);
  REQUIRE(ok.sourceToTarget == std::vector<std::int32_t>{1, 0});
  REQUIRE(ok.targetToSource == std::vector<std::int32_t>{1, 0});
  CHECK(ok.diagnostics.empty());

  // Remap a clip authored on reordered joints onto target skeleton indices.
  as::AnimationClip incomingClip;
  incomingClip.name = "Attack";
  incomingClip.durationSeconds = 1.0f;
  incomingClip.channels.push_back(as::AnimationChannel{
      .targetKind = as::AnimationTargetKind::SkinJoint,
      .targetJointIndex = 0,  // Spine in reordered -> 1 in target
      .property = as::AnimationProperty::Translation,
      .times = {0.0f, 1.0f},
      .values = {0.0f, 0.5f, 0.0f, 0.0f, 0.7f, 0.0f},
  });
  incomingClip.channels.push_back(as::AnimationChannel{
      .targetKind = as::AnimationTargetKind::SceneNode,
      .targetNodeName = "Weapon",
      .property = as::AnimationProperty::Translation,
      .times = {0.0f},
      .values = {1.0f, 2.0f, 3.0f},
  });
  const auto remapped = as::remapAnimationClipToSkeleton(incomingClip, ok);
  REQUIRE(remapped.channels.size() == 2u);
  CHECK(remapped.channels[0].targetJointIndex == 1u);
  CHECK(remapped.channels[1].targetNodeName == "Weapon");

  // Bind-pose mismatch reports exact failing bone path.
  auto badBindSkin = makeTwoBoneSkin(false);
  badBindSkin.joints[1].bindTranslation[1] = 0.75f;
  const auto badBind = as::buildSkeletonDescriptor("bad_bind", badBindSkin.joints);
  const auto badBindRemap = as::computeSkeletonRemap(badBind, target);
  CHECK_FALSE(badBindRemap.compatible);
  REQUIRE(badBindRemap.diagnostics.size() == 1u);
  CHECK(badBindRemap.diagnostics[0].status == as::SkeletonRemapStatus::BindPoseMismatch);
  CHECK(badBindRemap.diagnostics[0].bonePath == "Hips/Spine");

  // Missing bone reports exact missing path.
  auto extraBoneSkin = makeTwoBoneSkin(false);
  extraBoneSkin.joints.push_back(as::SkinJoint{.name = "Head", .parentIndex = 1});
  const auto extraDesc = as::buildSkeletonDescriptor("extra", extraBoneSkin.joints);
  const auto missingRemap = as::computeSkeletonRemap(extraDesc, target);
  CHECK_FALSE(missingRemap.compatible);
  REQUIRE_FALSE(missingRemap.diagnostics.empty());
  CHECK(missingRemap.diagnostics[0].status == as::SkeletonRemapStatus::MissingBone);
  CHECK(missingRemap.diagnostics[0].bonePath == "Hips/Spine/Head");

  // Explicit parent mismatch reports ParentMismatch.
  auto badParent = target;
  badParent.bones[1].parentIndex = -1;
  const auto parentRemap = as::computeSkeletonRemap(badParent, target);
  CHECK_FALSE(parentRemap.compatible);
  REQUIRE_FALSE(parentRemap.diagnostics.empty());
  CHECK(parentRemap.diagnostics[0].status == as::SkeletonRemapStatus::ParentMismatch);
  CHECK(parentRemap.diagnostics[0].bonePath == "Hips/Spine");
}

TEST_CASE("areSkinsPaletteCompatible verifies identical joint order, bind TRS, and IBM",
          "[asset_system][skeleton][animation][a1]") {
  const auto a = makeTwoBoneSkin(false, 0.0f);
  auto b = makeTwoBoneSkin(false, 0.0f);
  for (float& c : b.joints[1].bindRotation) c = -c;
  const auto reordered = makeTwoBoneSkin(true, 0.0f);
  const auto diffIbm = makeTwoBoneSkin(false, 0.05f);

  CHECK(as::areSkinsPaletteCompatible(a, b));
  CHECK_FALSE(as::areSkinsPaletteCompatible(a, reordered));
  CHECK_FALSE(as::areSkinsPaletteCompatible(a, diffIbm));
}

TEST_CASE("reconcileAnimationLibraryReimport preserves ClipId across reorder and flags missing/ambiguous",
          "[asset_system][skeleton][animation][a1]") {
  const auto skel = as::buildSkeletonDescriptor("hero", makeTwoBoneSkin(false).joints);
  as::AnimationLibraryManifest prev;
  prev.sourceGuid = "src-hero";
  prev.skeleton = skel;
  prev.clips = {
      {.clipId = "clip_0000000000000001", .sourceKey = "Idle", .name = "Idle", .durationSeconds = 1.0f, .skeletonSignature = skel.signature, .sourceClipIndex = 0},
      {.clipId = "clip_0000000000000002", .sourceKey = "Walk", .name = "Walk", .durationSeconds = 1.2f, .skeletonSignature = skel.signature, .sourceClipIndex = 1},
      {.clipId = "clip_0000000000000003", .sourceKey = "Run", .name = "Run", .durationSeconds = 0.8f, .skeletonSignature = skel.signature, .sourceClipIndex = 2},
  };

  // Reordered clips preserve every persistent ClipId and do not block publish.
  as::AnimationLibraryManifest reordered;
  reordered.sourceGuid = "src-hero";
  reordered.skeleton = skel;
  reordered.clips = {
      {.sourceKey = "Run", .name = "Run", .durationSeconds = 0.8f, .skeletonSignature = skel.signature, .sourceClipIndex = 0},
      {.sourceKey = "Walk", .name = "Walk", .durationSeconds = 1.2f, .skeletonSignature = skel.signature, .sourceClipIndex = 1},
      {.sourceKey = "Idle", .name = "Idle", .durationSeconds = 1.0f, .skeletonSignature = skel.signature, .sourceClipIndex = 2},
  };
  const auto diffReorder = as::reconcileAnimationLibraryReimport(prev, reordered);
  CHECK(diffReorder.skeletonCompatible);
  CHECK_FALSE(diffReorder.blocksPublish);
  CHECK(reordered.clips[0].clipId == "clip_0000000000000003");
  CHECK(reordered.clips[1].clipId == "clip_0000000000000002");
  CHECK(reordered.clips[2].clipId == "clip_0000000000000001");

  // Duplicate names with changed sourceKey are flagged Ambiguous (never guessed by array order), and missing clips block publish.
  as::AnimationLibraryManifest ambiguous;
  ambiguous.sourceGuid = "src-hero";
  ambiguous.skeleton = skel;
  ambiguous.clips = {
      {.sourceKey = "TakeA", .name = "Idle", .durationSeconds = 1.0f, .skeletonSignature = skel.signature, .sourceClipIndex = 0},
      {.sourceKey = "TakeB", .name = "Idle", .durationSeconds = 1.0f, .skeletonSignature = skel.signature, .sourceClipIndex = 1},
  };
  const auto diffAmb = as::reconcileAnimationLibraryReimport(prev, ambiguous);
  CHECK(diffAmb.blocksPublish);
  bool sawAmbiguous = false;
  bool sawMissing = false;
  for (const auto& e : diffAmb.entries) {
    if (e.status == as::ClipReimportStatus::Ambiguous) sawAmbiguous = true;
    if (e.status == as::ClipReimportStatus::Missing) sawMissing = true;
  }
  CHECK(sawAmbiguous);
  CHECK(sawMissing);
}

TEST_CASE("AnimationLibraryManifest JSON round-trip and validation", "[asset_system][skeleton][animation][a1]") {
  as::AnimationLibraryManifest m;
  m.sourceGuid = "0047eeee-0000-4000-8000-000000000001";
  m.skeleton = as::buildSkeletonDescriptor("hero", makeTwoBoneSkin(false).joints);
  m.parts.push_back({.meshAssetGuid = "11111111-1111-4111-8111-111111111111", .baseName = "hero_mesh_0_0", .paletteShareGroup = 0, .compatible = true, .jointRemap = {0, 1}});
  m.clips.push_back({.clipId = as::mintPersistentClipId(m.sourceGuid, "Idle"), .sourceKey = "Idle", .name = "Idle", .durationSeconds = 1.5f, .skeletonSignature = m.skeleton.signature, .loopDefault = true, .channelCount = 2, .targetKind = "skinned", .sourceClipIndex = 0});
  m.diagnostics.push_back({.code = "NormalizedHelperAncestor", .severity = "warning", .nodePath = "Hips/Helper/Spine", .message = "Composed static helper.", .suggestion = "Freeze transforms."});

  const std::string json = as::serializeAnimationLibraryManifest(m);
  const auto parsed = as::parseAnimationLibraryManifest(json);
  REQUIRE(parsed.isOk());
  const auto& r = parsed.value();
  CHECK(r.schemaVersion == as::kAnimationLibrarySchemaVersion);
  CHECK(r.sourceGuid == m.sourceGuid);
  CHECK(r.skeleton.signature == m.skeleton.signature);
  REQUIRE(r.skeleton.bones.size() == 2u);
  CHECK(r.skeleton.bones[1].path == "Hips/Spine");
  REQUIRE(r.parts.size() == 1u);
  CHECK(r.parts[0].jointRemap == std::vector<std::int32_t>{0, 1});
  REQUIRE(r.clips.size() == 1u);
  CHECK(r.clips[0].clipId == m.clips[0].clipId);
  CHECK(r.clips[0].durationSeconds == Catch::Approx(1.5f));
  REQUIRE(r.diagnostics.size() == 1u);
  CHECK(r.diagnostics[0].code == "NormalizedHelperAncestor");

  const auto badSchema = as::parseAnimationLibraryManifest(R"({"schemaVersion":"wrong/99"})");
  REQUIRE(badSchema.isErr());
  CHECK(badSchema.error() == as::AnimationLibraryParseError::UnsupportedSchema);
}

TEST_CASE("AnimationLibraryManifest round-trips optional artifactPath and contentHash (Spec 0303 R2)",
          "[asset_system][skeleton][animation][0303]") {
  as::AnimationLibraryManifest m;
  m.sourceGuid = "0303eeee-0000-4000-8000-000000000001";
  m.skeleton = as::buildSkeletonDescriptor("hero", makeTwoBoneSkin(false).joints);
  m.clips.push_back({
      .clipId = as::mintPersistentClipId(m.sourceGuid, "Celebrate"),
      .sourceKey = "Celebrate",
      .name = "Celebrate",
      .durationSeconds = 0.75f,
      .skeletonSignature = m.skeleton.signature,
      .loopDefault = false,
      .channelCount = 2,
      .targetKind = "skinned",
      .sourceClipIndex = 0,
      .artifactPath = "hero_celebrate.aanim",
      .contentHash = "sha256:0123456789abcdef",
  });
  m.clips.push_back({
      .clipId = as::mintPersistentClipId(m.sourceGuid, "Legacy"),
      .sourceKey = "Legacy",
      .name = "Legacy",
      .durationSeconds = 1.0f,
      .skeletonSignature = m.skeleton.signature,
      .loopDefault = true,
      .channelCount = 2,
      .targetKind = "skinned",
      .sourceClipIndex = 1,
  });

  const std::string json = as::serializeAnimationLibraryManifest(m);
  CHECK(json.find("\"artifactPath\": \"hero_celebrate.aanim\"") != std::string::npos);
  CHECK(json.find("\"contentHash\": \"sha256:0123456789abcdef\"") != std::string::npos);

  const auto parsed = as::parseAnimationLibraryManifest(json);
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().clips.size() == 2u);
  CHECK(parsed.value().clips[0].artifactPath == "hero_celebrate.aanim");
  CHECK(parsed.value().clips[0].contentHash == "sha256:0123456789abcdef");
  CHECK(parsed.value().clips[1].artifactPath.empty());
  CHECK(parsed.value().clips[1].contentHash.empty());
}
