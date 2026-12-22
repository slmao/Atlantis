#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/animation_eval.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <vector>

namespace {

using namespace atlantis::asset_system;

[[nodiscard]] SkinAssetData makeTwoBoneSkin() {
  SkinAssetData skin;
  skin.meshAssetId = 0x123456789ABCDEF0ull;

  SkinJoint root;
  root.name = "Root";
  root.parentIndex = -1;
  root.bindTranslation = {0.0f, 0.0f, 0.0f};
  root.bindRotation = {0.0f, 0.0f, 0.0f, 1.0f};
  root.bindScale = {1.0f, 1.0f, 1.0f};

  SkinJoint tip;
  tip.name = "Tip";
  tip.parentIndex = 0;
  tip.bindTranslation = {0.0f, 1.0f, 0.0f};
  tip.bindRotation = {0.0f, 0.0f, 0.0f, 1.0f};
  tip.bindScale = {1.0f, 1.0f, 1.0f};
  // Inverse bind matrix translating by (0, -1, 0) in column-major layout.
  tip.inverseBindMatrix = {
      1.0f, 0.0f, 0.0f, 0.0f,
      0.0f, 1.0f, 0.0f, 0.0f,
      0.0f, 0.0f, 1.0f, 0.0f,
      0.0f, -1.0f, 0.0f, 1.0f,
  };

  skin.joints = {root, tip};
  skin.vertices = {
      SkinVertexInfluence{{0, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{0, 1, 0, 0}, {0.5f, 0.5f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
  };
  return skin;
}

[[nodiscard]] std::vector<std::byte> packVertex60(float px, float py, float pz, float r, float g, float b,
                                                  float u, float v, float nx, float ny, float nz,
                                                  float tx, float ty, float tz, float tw) {
  std::vector<std::byte> bytes(kMeshArtifactVertexStrideBytes);
  const float pos[3] = {px, py, pz};
  const float col[3] = {r, g, b};
  const float uv[2] = {u, v};
  const float nrm[3] = {nx, ny, nz};
  const float tan[4] = {tx, ty, tz, tw};
  std::memcpy(bytes.data() + kMeshArtifactPositionOffsetBytes, pos, sizeof(pos));
  std::memcpy(bytes.data() + kMeshArtifactColorOffsetBytes, col, sizeof(col));
  std::memcpy(bytes.data() + kMeshArtifactUv0OffsetBytes, uv, sizeof(uv));
  std::memcpy(bytes.data() + kMeshArtifactNormalOffsetBytes, nrm, sizeof(nrm));
  std::memcpy(bytes.data() + kMeshArtifactTangentOffsetBytes, tan, sizeof(tan));
  return bytes;
}

[[nodiscard]] float readF32(std::span<const std::byte> bytes, std::size_t off) {
  float v = 0.0f;
  std::memcpy(&v, bytes.data() + off, sizeof(float));
  return v;
}

}  // namespace

TEST_CASE("Skin artifact (.askin v1) round-trip and malformed rejection", "[asset_system][animation]") {
  const SkinAssetData skin = makeTwoBoneSkin();
  const auto encoded = encodeSkinArtifact(skin);
  REQUIRE(encoded.isOk());
  REQUIRE(encoded.value().size() > 24);

  const auto decoded = decodeSkinArtifact(encoded.value());
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().meshAssetId == skin.meshAssetId);
  REQUIRE(decoded.value().joints.size() == 2);
  CHECK(decoded.value().joints[0].name == "Root");
  CHECK(decoded.value().joints[0].parentIndex == -1);
  CHECK(decoded.value().joints[1].name == "Tip");
  CHECK(decoded.value().joints[1].parentIndex == 0);
  CHECK(decoded.value().joints[1].bindTranslation[1] == Catch::Approx(1.0f));
  CHECK(decoded.value().joints[1].inverseBindMatrix[13] == Catch::Approx(-1.0f));
  REQUIRE(decoded.value().vertices.size() == 3);
  CHECK(decoded.value().vertices[1].joints[1] == 1);
  CHECK(decoded.value().vertices[1].weights[0] == Catch::Approx(0.5f));
  CHECK(decoded.value().vertices[1].weights[1] == Catch::Approx(0.5f));

  // Malformed binary rejections: truncated, bad magic, bad version.
  CHECK(decodeSkinArtifact(std::span<const std::byte>(encoded.value().data(), 4)).error() ==
        AnimationArtifactError::TooSmall);
  auto badMagic = encoded.value();
  badMagic[0] = std::byte{'X'};
  CHECK(decodeSkinArtifact(badMagic).error() == AnimationArtifactError::BadMagic);
  auto badVer = encoded.value();
  badVer[4] = std::byte{99};
  CHECK(decodeSkinArtifact(badVer).error() == AnimationArtifactError::UnsupportedSchema);

  // Cyclic joint hierarchy rejected.
  SkinAssetData cyclic = skin;
  cyclic.joints[0].parentIndex = 1;
  cyclic.joints[1].parentIndex = 0;
  CHECK(encodeSkinArtifact(cyclic).error() == AnimationArtifactError::InvalidJointHierarchy);

  // Out-of-range joint reference and invalid weights rejected.
  SkinAssetData badJoint = skin;
  badJoint.vertices[0].joints[0] = 5;
  CHECK(encodeSkinArtifact(badJoint).error() == AnimationArtifactError::InvalidJointHierarchy);

  SkinAssetData zeroWeight = skin;
  zeroWeight.vertices[0].weights = {0.0f, 0.0f, 0.0f, 0.0f};
  CHECK(encodeSkinArtifact(zeroWeight).error() == AnimationArtifactError::InvalidWeight);

  SkinAssetData nanWeight = skin;
  nanWeight.vertices[0].weights[0] = std::numeric_limits<float>::quiet_NaN();
  CHECK(encodeSkinArtifact(nanWeight).error() == AnimationArtifactError::InvalidWeight);
}

TEST_CASE("Animation artifact (.aanim v1) round-trip and malformed rejection", "[asset_system][animation]") {
  AnimationClipSet set;
  AnimationClip clip;
  clip.name = "Walk";
  clip.durationSeconds = 1.0f;

  AnimationChannel chJoint;
  chJoint.targetKind = AnimationTargetKind::SkinJoint;
  chJoint.targetJointIndex = 1;
  chJoint.property = AnimationProperty::Translation;
  chJoint.interpolation = AnimationInterpolation::Linear;
  chJoint.times = {0.0f, 1.0f};
  chJoint.values = {0.0f, 1.0f, 0.0f, 2.0f, 1.0f, 0.0f};
  clip.channels.push_back(chJoint);

  AnimationChannel chNode;
  chNode.targetKind = AnimationTargetKind::SceneNode;
  chNode.targetNodeName = "Crystal";
  chNode.property = AnimationProperty::Rotation;
  chNode.interpolation = AnimationInterpolation::Step;
  chNode.times = {0.0f, 0.5f};
  chNode.values = {0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.70710678f, 0.0f, 0.70710678f};
  clip.channels.push_back(chNode);
  set.clips.push_back(clip);

  const auto encoded = encodeAnimationArtifact(set);
  REQUIRE(encoded.isOk());
  const auto decoded = decodeAnimationArtifact(encoded.value());
  REQUIRE(decoded.isOk());
  REQUIRE(decoded.value().clips.size() == 1);
  CHECK(decoded.value().clips[0].name == "Walk");
  CHECK(decoded.value().clips[0].durationSeconds == Catch::Approx(1.0f));
  REQUIRE(decoded.value().clips[0].channels.size() == 2);
  CHECK(decoded.value().clips[0].channels[0].targetKind == AnimationTargetKind::SkinJoint);
  CHECK(decoded.value().clips[0].channels[0].targetJointIndex == 1);
  CHECK(decoded.value().clips[0].channels[1].targetKind == AnimationTargetKind::SceneNode);
  CHECK(decoded.value().clips[0].channels[1].targetNodeName == "Crystal");

  auto badMagic = encoded.value();
  badMagic[0] = std::byte{'Z'};
  CHECK(decodeAnimationArtifact(badMagic).error() == AnimationArtifactError::BadMagic);

  // Unsorted keyframe times rejected.
  AnimationClipSet badTimes = set;
  badTimes.clips[0].channels[0].times = {1.0f, 0.5f};
  CHECK(encodeAnimationArtifact(badTimes).error() == AnimationArtifactError::InvalidKeyframe);

  // Wrong CubicSpline value count rejected (expects 3 * N * components).
  AnimationClipSet badCubic = set;
  badCubic.clips[0].channels[0].interpolation = AnimationInterpolation::CubicSpline;
  CHECK(encodeAnimationArtifact(badCubic).error() == AnimationArtifactError::InvalidKeyframe);
}

TEST_CASE("Clip sampling (Step/Linear/CubicSpline), cross-fade slerp, LBS 60B accuracy, and YXZ Euler",
          "[asset_system][animation]") {
  const SkinAssetData skin = makeTwoBoneSkin();
  const float halfPi = 1.57079632679f;
  const float s45 = std::sin(halfPi * 0.5f);
  const float c45 = std::cos(halfPi * 0.5f);

  // Clip A: Tip translates Linear (0,1,0) -> (2,1,0); Root rotates Step/Linear by +90 deg around Z.
  AnimationClip clipA;
  clipA.name = "A";
  clipA.durationSeconds = 1.0f;
  clipA.channels.push_back(AnimationChannel{
      .targetKind = AnimationTargetKind::SkinJoint,
      .targetJointIndex = 1,
      .property = AnimationProperty::Translation,
      .interpolation = AnimationInterpolation::Linear,
      .times = {0.0f, 1.0f},
      .values = {0.0f, 1.0f, 0.0f, 2.0f, 1.0f, 0.0f},
  });
  // Negated target quaternion tests shortest-arc slerp handling (q vs -q).
  clipA.channels.push_back(AnimationChannel{
      .targetKind = AnimationTargetKind::SkinJoint,
      .targetJointIndex = 0,
      .property = AnimationProperty::Rotation,
      .interpolation = AnimationInterpolation::Linear,
      .times = {0.0f, 1.0f},
      .values = {0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, -s45, -c45},
  });

  // CubicSpline clip: zero tangents from 0 to 1 over [0,1] evaluates to 0.5 at t=0.5.
  AnimationClip clipCubic;
  clipCubic.name = "Cubic";
  clipCubic.durationSeconds = 1.0f;
  clipCubic.channels.push_back(AnimationChannel{
      .targetKind = AnimationTargetKind::SkinJoint,
      .targetJointIndex = 1,
      .property = AnimationProperty::Scale,
      .interpolation = AnimationInterpolation::CubicSpline,
      .times = {0.0f, 1.0f},
      .values = {
          0.0f, 0.0f, 0.0f,  1.0f, 1.0f, 1.0f,  0.0f, 0.0f, 0.0f,  // key 0: in, val, out
          0.0f, 0.0f, 0.0f,  3.0f, 3.0f, 3.0f,  0.0f, 0.0f, 0.0f,  // key 1: in, val, out
      },
  });

  std::vector<JointPoseTrs> poseA;
  initializeBindPose(skin, poseA);
  sampleSkinClip(clipA, 0.5f, true, poseA);
  CHECK(poseA[1].translation[0] == Catch::Approx(1.0f).margin(1e-5f));
  // Shortest-arc midpoint between 0 and 90 deg around Z is +45 deg (z = sin(22.5 deg)).
  CHECK(std::abs(poseA[0].rotation[2]) == Catch::Approx(std::sin(halfPi * 0.25f)).margin(1e-4f));

  std::vector<JointPoseTrs> poseCubic;
  initializeBindPose(skin, poseCubic);
  sampleSkinClip(clipCubic, 0.5f, false, poseCubic);
  CHECK(poseCubic[1].scale[0] == Catch::Approx(2.0f).margin(1e-5f));

  // Cross-fade halfway between bind pose (tip x=0) and poseA at t=1 (tip x=2) -> x=1.
  std::vector<JointPoseTrs> bindPose;
  initializeBindPose(skin, bindPose);
  sampleSkinClip(clipA, 1.0f, false, poseA);
  std::vector<JointPoseTrs> blended;
  blendSkinPoses(bindPose, poseA, 0.5f, blended);
  CHECK(blended[1].translation[0] == Catch::Approx(1.0f).margin(1e-5f));

  // Evaluate LBS on 3 60-byte vertices: Root rotated +90 deg around Z, Tip translated by (+2, 1, 0) in Root space.
  std::vector<JointPoseTrs> lbsPose;
  initializeBindPose(skin, lbsPose);
  lbsPose[0].rotation = {0.0f, 0.0f, s45, c45};  // +90 deg around Z: (x,y,z) -> (-y, x, z)
  lbsPose[1].translation = {0.0f, 1.0f, 0.0f};   // bind offset unchanged -> Tip follows Root rotation.

  std::vector<std::array<float, 16>> globals, skinMats;
  computeSkinMatrices(skin, lbsPose, globals, skinMats);

  std::vector<std::byte> bindVerts;
  auto v0 = packVertex60(1.0f, 0.0f, 0.0f, 0.2f, 0.4f, 0.6f, 0.25f, 0.75f, 1.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, -1.0f);
  auto v1 = packVertex60(0.0f, 1.0f, 0.0f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.0f, 1.0f, 0.0f, 1.0f, 0.0f, 0.0f, 1.0f);
  auto v2 = packVertex60(0.0f, 2.0f, 0.0f, 0.9f, 0.1f, 0.3f, 1.0f, 0.0f, 0.0f, 0.0f, 1.0f, 1.0f, 0.0f, 0.0f, 1.0f);
  bindVerts.insert(bindVerts.end(), v0.begin(), v0.end());
  bindVerts.insert(bindVerts.end(), v1.begin(), v1.end());
  bindVerts.insert(bindVerts.end(), v2.begin(), v2.end());

  std::vector<std::byte> outVerts(bindVerts.size());
  REQUIRE(evaluateLinearBlendSkinning(bindVerts, skin, skinMats, outVerts));

  // Vertex 0 at (1,0,0) rotated +90 deg Z -> (0,1,0); normal (1,0,0) -> (0,1,0); tangent (0,1,0,-1) -> (-1,0,0,-1).
  CHECK(readF32(outVerts, kMeshArtifactPositionOffsetBytes + 0) == Catch::Approx(0.0f).margin(1e-5f));
  CHECK(readF32(outVerts, kMeshArtifactPositionOffsetBytes + 4) == Catch::Approx(1.0f).margin(1e-5f));
  CHECK(readF32(outVerts, kMeshArtifactNormalOffsetBytes + 0) == Catch::Approx(0.0f).margin(1e-5f));
  CHECK(readF32(outVerts, kMeshArtifactNormalOffsetBytes + 4) == Catch::Approx(1.0f).margin(1e-5f));
  CHECK(readF32(outVerts, kMeshArtifactTangentOffsetBytes + 0) == Catch::Approx(-1.0f).margin(1e-5f));
  CHECK(readF32(outVerts, kMeshArtifactTangentOffsetBytes + 12) == Catch::Approx(-1.0f).margin(1e-5f));
  // Color and UV0 preserved verbatim.
  CHECK(readF32(outVerts, kMeshArtifactColorOffsetBytes + 0) == Catch::Approx(0.2f));
  CHECK(readF32(outVerts, kMeshArtifactUv0OffsetBytes + 0) == Catch::Approx(0.25f));
  CHECK(readF32(outVerts, kMeshArtifactUv0OffsetBytes + 4) == Catch::Approx(0.75f));

  // Vertex 2 at (0,2,0) owned 100% by Tip -> rotated +90 deg Z -> (-2, 0, 0).
  const std::size_t v2Off = 2 * kMeshArtifactVertexStrideBytes;
  CHECK(readF32(outVerts, v2Off + kMeshArtifactPositionOffsetBytes + 0) == Catch::Approx(-2.0f).margin(1e-5f));
  CHECK(readF32(outVerts, v2Off + kMeshArtifactPositionOffsetBytes + 4) == Catch::Approx(0.0f).margin(1e-5f));

  // Quaternion -> ADR-0050 YXZ Euler check for +90 deg yaw around Y.
  const auto eulerYaw = quaternionToEulerYxz({0.0f, s45, 0.0f, c45});
  CHECK(eulerYaw[0] == Catch::Approx(0.0f).margin(1e-5f));
  CHECK(eulerYaw[1] == Catch::Approx(halfPi).margin(1e-5f));
  CHECK(eulerYaw[2] == Catch::Approx(0.0f).margin(1e-5f));
}

TEST_CASE("A2 R1: sampleClipRootTrajectory and measureClipLoopSeam detect drift and loop discontinuities",
          "[asset_system][animation][a2]") {
  const SkinAssetData skin = makeTwoBoneSkin();

  // Seamless loop clip: Root moves 0 -> 1 -> 0 across [0, 1].
  AnimationClip seamless;
  seamless.name = "IdleLoop";
  seamless.durationSeconds = 1.0f;
  seamless.channels.push_back(AnimationChannel{
      .targetKind = AnimationTargetKind::SkinJoint,
      .targetJointIndex = 0,
      .property = AnimationProperty::Translation,
      .interpolation = AnimationInterpolation::Linear,
      .times = {0.0f, 0.5f, 1.0f},
      .values = {0.0f, 0.0f, 0.0f, 0.0f, 0.5f, 0.0f, 0.0f, 0.0f, 0.0f},
  });
  const auto trajSeamless = sampleClipRootTrajectory(skin, seamless, 3u);
  REQUIRE(trajSeamless.size() == 3u);
  CHECK(trajSeamless[1].rootPosition[1] == Catch::Approx(0.5f).margin(1e-5f));
  const auto seamOk = measureClipLoopSeam(skin, seamless);
  CHECK_FALSE(seamOk.hasLoopSeam);
  CHECK(seamOk.maxJointTranslationDelta == Catch::Approx(0.0f).margin(1e-5f));

  // Drifting clip with loop jump: Root translates X from 0 -> 2 across [0, 1].
  AnimationClip drift;
  drift.name = "WalkDrift";
  drift.durationSeconds = 1.0f;
  drift.channels.push_back(AnimationChannel{
      .targetKind = AnimationTargetKind::SkinJoint,
      .targetJointIndex = 0,
      .property = AnimationProperty::Translation,
      .interpolation = AnimationInterpolation::Linear,
      .times = {0.0f, 1.0f},
      .values = {0.0f, 0.0f, 0.0f, 2.0f, 0.0f, 0.0f},
  });
  const auto trajDrift = sampleClipRootTrajectory(skin, drift, 5u, 0.0f, 1.0f);
  REQUIRE(trajDrift.size() == 5u);
  CHECK(trajDrift.back().rootPosition[0] == Catch::Approx(2.0f).margin(1e-5f));
  const auto seamBad = measureClipLoopSeam(skin, drift);
  CHECK(seamBad.hasLoopSeam);
  CHECK(seamBad.maxJointTranslationDelta == Catch::Approx(2.0f).margin(1e-5f));
}

TEST_CASE("A4 R1: blendSkinPosesMulti handles 0/0.5/1 weights, 3-way normalization, and antipodal quaternions",
          "[asset_system][animation][a4]") {
  const float halfPi = 1.57079632679f;
  const float s45 = std::sin(halfPi * 0.5f);
  const float c45 = std::cos(halfPi * 0.5f);

  std::vector<JointPoseTrs> pA(2);
  pA[0].translation = {0.0f, 0.0f, 0.0f};
  pA[0].rotation = {0.0f, 0.0f, 0.0f, 1.0f};
  pA[1].translation = {0.0f, 1.0f, 0.0f};

  std::vector<JointPoseTrs> pB(2);
  pB[0].translation = {2.0f, 0.0f, 0.0f};
  // Negated quaternion representing the exact same +90 deg Z rotation (antipodal hemisphere check).
  pB[0].rotation = {0.0f, 0.0f, -s45, -c45};
  pB[1].translation = {0.0f, 3.0f, 0.0f};

  std::vector<JointPoseTrs> pC(2);
  pC[0].translation = {4.0f, 0.0f, 0.0f};
  pC[0].rotation = {0.0f, 0.0f, 0.0f, 1.0f};
  pC[1].translation = {0.0f, 5.0f, 0.0f};

  std::array<std::span<const JointPoseTrs>, 2> twoPoses = {pA, pB};
  std::vector<JointPoseTrs> out;

  // Weight 0 / 1 boundary.
  std::array<float, 2> w10 = {1.0f, 0.0f};
  blendSkinPosesMulti(twoPoses, w10, out);
  REQUIRE(out.size() == 2u);
  CHECK(out[0].translation[0] == Catch::Approx(0.0f).margin(1e-5f));

  std::array<float, 2> w01 = {0.0f, 1.0f};
  blendSkinPosesMulti(twoPoses, w01, out);
  CHECK(out[0].translation[0] == Catch::Approx(2.0f).margin(1e-5f));

  // Equal 0.5 / 0.5 blend -> translation X=1.0, rotation=+45 deg Z despite antipodal input quaternion.
  std::array<float, 2> w55 = {0.5f, 0.5f};
  blendSkinPosesMulti(twoPoses, w55, out);
  CHECK(out[0].translation[0] == Catch::Approx(1.0f).margin(1e-5f));
  CHECK(out[1].translation[1] == Catch::Approx(2.0f).margin(1e-5f));
  const float qLen = std::sqrt(out[0].rotation[0] * out[0].rotation[0] + out[0].rotation[1] * out[0].rotation[1] +
                               out[0].rotation[2] * out[0].rotation[2] + out[0].rotation[3] * out[0].rotation[3]);
  CHECK(qLen == Catch::Approx(1.0f).margin(1e-5f));
  CHECK(std::abs(out[0].rotation[2]) == Catch::Approx(std::sin(halfPi * 0.25f)).margin(1e-4f));

  // 3-pose unnormalized weights (1, 2, 1) -> normalized (0.25, 0.5, 0.25) -> X = 0*0.25 + 2*0.5 + 4*0.25 = 2.0.
  std::array<std::span<const JointPoseTrs>, 3> threePoses = {pA, pB, pC};
  std::array<float, 3> w121 = {1.0f, 2.0f, 1.0f};
  blendSkinPosesMulti(threePoses, w121, out);
  REQUIRE(out.size() == 2u);
  CHECK(out[0].translation[0] == Catch::Approx(2.0f).margin(1e-5f));
  CHECK(out[1].translation[1] == Catch::Approx(3.0f).margin(1e-5f));
}

TEST_CASE("A5 R1: subtree bone mask, bit-preserving masked overlay, and pre-IBM socket world transform",
          "[asset_system][animation][a5]") {
  // 5-joint hierarchy: Hips(0) -> LeftLeg(1), Hips(0) -> Spine(2) -> RightArm(3) -> RightHand(4).
  SkinAssetData skin;
  skin.joints.push_back(SkinJoint{.name = "Hips", .parentIndex = -1, .bindTranslation = {0.0f, 1.0f, 0.0f}});
  skin.joints.push_back(SkinJoint{.name = "LeftLeg", .parentIndex = 0, .bindTranslation = {-0.2f, -0.5f, 0.0f}});
  skin.joints.push_back(SkinJoint{.name = "Spine", .parentIndex = 0, .bindTranslation = {0.0f, 0.4f, 0.0f}});
  skin.joints.push_back(SkinJoint{.name = "RightArm", .parentIndex = 2, .bindTranslation = {0.3f, 0.2f, 0.0f}});
  SkinJoint hand{.name = "RightHand", .parentIndex = 3, .bindTranslation = {0.5f, 0.0f, 0.0f}};
  // Non-identity IBM proving sockets use pre-IBM global transform, NOT skinMatrix!
  hand.inverseBindMatrix[12] = -0.8f;
  hand.inverseBindMatrix[13] = -1.6f;
  skin.joints.push_back(hand);

  const std::array<std::string_view, 1> excludes = {"RightHand"};
  const auto maskExcl = buildSubtreeBoneMask(skin, "Spine", excludes, 1.0f);
  REQUIRE(maskExcl.size() == 5u);
  CHECK(maskExcl[0] == 0.0f);  // Hips
  CHECK(maskExcl[1] == 0.0f);  // LeftLeg
  CHECK(maskExcl[2] == 1.0f);  // Spine
  CHECK(maskExcl[3] == 1.0f);  // RightArm
  CHECK(maskExcl[4] == 0.0f);  // RightHand excluded

  const auto upperMask = buildSubtreeBoneMask(skin, "Spine", {}, 1.0f);
  REQUIRE(upperMask.size() == 5u);
  CHECK(upperMask[0] == 0.0f);
  CHECK(upperMask[1] == 0.0f);
  CHECK(upperMask[2] == 1.0f);
  CHECK(upperMask[3] == 1.0f);
  CHECK(upperMask[4] == 1.0f);

  std::vector<JointPoseTrs> basePose, overlayPose, blended;
  initializeBindPose(skin, basePose);
  initializeBindPose(skin, overlayPose);
  basePose[1].translation = {-0.2f, -0.8f, 0.35f};     // Running leg stride
  overlayPose[1].translation = {99.0f, 99.0f, 99.0f};  // Must NEVER affect LeftLeg (mask=0)
  overlayPose[4].translation = {0.5f, 0.7f, 0.0f};     // Waving hand lift

  applyMaskedSkinPoseOverlay(basePose, overlayPose, upperMask, 0.5f, blended);
  REQUIRE(blended.size() == 5u);
  CHECK(computeUnmaskedJointMaxDelta(basePose, blended, upperMask) == 0.0f);
  CHECK(blended[1].translation[2] == 0.35f);
  CHECK(blended[4].translation[1] == Catch::Approx(0.35f).margin(1e-5f));

  // Full overlay weight=1.0 -> exact wave hand position while LeftLeg remains bit-exact.
  applyMaskedSkinPoseOverlay(basePose, overlayPose, upperMask, 1.0f, blended);
  CHECK(computeUnmaskedJointMaxDelta(basePose, blended, upperMask) == 0.0f);
  CHECK(blended[4].translation[1] == Catch::Approx(0.7f).margin(1e-5f));

  // Pre-IBM socket world transform: entity at (10, 0, 0), RightHand global = (0+0+0.3+0.5, 1+0.4+0.2+0.7, 0) = (0.8, 2.3, 0),
  // local offset = (0, 0, 0.25) -> expected world socket = (10.8, 2.3, 0.25).
  std::vector<std::array<float, 16>> globals, skinMats;
  computeSkinMatrices(skin, blended, globals, skinMats);
  const std::array<float, 16> entityWorld{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 10.0f, 0.0f, 0.0f, 1.0f};
  JointPoseTrs localOff{};
  localOff.translation = {0.0f, 0.0f, 0.25f};
  const auto sockMat = evaluateSocketWorldMatrix(entityWorld, globals, 4u, localOff);
  const JointPoseTrs sockTrs = decomposeAffineMat4ToTrs(sockMat);
  CHECK(sockTrs.translation[0] == Catch::Approx(10.8f).margin(1e-4f));
  CHECK(sockTrs.translation[1] == Catch::Approx(2.3f).margin(1e-4f));
  CHECK(sockTrs.translation[2] == Catch::Approx(0.25f).margin(1e-4f));
  // Confirm skinMatrix translation differs due to IBM (-0.8, -1.6), proving socket did NOT use skinMatrix.
  CHECK(std::abs(skinMats[4][12] - globals[4][12]) > 0.5f);
}
