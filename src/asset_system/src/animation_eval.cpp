#include <atlantis/asset_system/animation_eval.h>

#include <atlantis/asset_system/mesh_artifact.h>

#include <algorithm>
#include <cmath>
#include <cstring>

namespace atlantis::asset_system {

namespace {

using Mat4 = std::array<float, 16>;

[[nodiscard]] std::array<float, 4> normalizeQuat(std::array<float, 4> q) noexcept {
  const float len = std::sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
  if (len <= 1e-8f || !std::isfinite(len)) return {0.0f, 0.0f, 0.0f, 1.0f};
  const float inv = 1.0f / len;
  return {q[0] * inv, q[1] * inv, q[2] * inv, q[3] * inv};
}

[[nodiscard]] std::array<float, 4> slerpQuat(std::array<float, 4> a, std::array<float, 4> b, float t) noexcept {
  a = normalizeQuat(a);
  b = normalizeQuat(b);
  float dot = a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3];
  if (dot < 0.0f) {
    dot = -dot;
    for (float& c : b) c = -c;
  }
  if (dot > 0.9995f) {
    return normalizeQuat({
        a[0] + (b[0] - a[0]) * t,
        a[1] + (b[1] - a[1]) * t,
        a[2] + (b[2] - a[2]) * t,
        a[3] + (b[3] - a[3]) * t,
    });
  }
  const float theta = std::acos(std::clamp(dot, -1.0f, 1.0f));
  const float sinTheta = std::sin(theta);
  const float w0 = std::sin((1.0f - t) * theta) / sinTheta;
  const float w1 = std::sin(t * theta) / sinTheta;
  return normalizeQuat({
      w0 * a[0] + w1 * b[0],
      w0 * a[1] + w1 * b[1],
      w0 * a[2] + w1 * b[2],
      w0 * a[3] + w1 * b[3],
  });
}

[[nodiscard]] Mat4 composeTrsMat4(const JointPoseTrs& p) noexcept {
  const auto q = normalizeQuat(p.rotation);
  const float x = q[0], y = q[1], z = q[2], w = q[3];
  const float xx = x * x, yy = y * y, zz = z * z;
  const float xy = x * y, xz = x * z, yz = y * z;
  const float wx = w * x, wy = w * y, wz = w * z;

  const float sx = p.scale[0], sy = p.scale[1], sz = p.scale[2];
  return {
      (1.0f - 2.0f * (yy + zz)) * sx, (2.0f * (xy + wz)) * sx, (2.0f * (xz - wy)) * sx, 0.0f,
      (2.0f * (xy - wz)) * sy, (1.0f - 2.0f * (xx + zz)) * sy, (2.0f * (yz + wx)) * sy, 0.0f,
      (2.0f * (xz + wy)) * sz, (2.0f * (yz - wx)) * sz, (1.0f - 2.0f * (xx + yy)) * sz, 0.0f,
      p.translation[0], p.translation[1], p.translation[2], 1.0f,
  };
}

[[nodiscard]] Mat4 mulMat4(const Mat4& a, const Mat4& b) noexcept {
  Mat4 r{};
  for (int col = 0; col < 4; ++col) {
    for (int row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (int k = 0; k < 4; ++k) sum += a[static_cast<std::size_t>(k * 4 + row)] * b[static_cast<std::size_t>(col * 4 + k)];
      r[static_cast<std::size_t>(col * 4 + row)] = sum;
    }
  }
  return r;
}

template <std::size_t N>
[[nodiscard]] std::array<float, N> sampleChannelValues(const AnimationChannel& ch, float t) noexcept {
  std::array<float, N> out{};
  const std::size_t count = ch.times.size();
  if (count == 0) return out;
  const std::size_t stride = (ch.interpolation == AnimationInterpolation::CubicSpline) ? (3u * N) : N;
  const std::size_t valueOffset = (ch.interpolation == AnimationInterpolation::CubicSpline) ? N : 0u;

  if (count == 1 || t <= ch.times.front()) {
    for (std::size_t k = 0; k < N; ++k) out[k] = ch.values[valueOffset + k];
    return out;
  }
  if (t >= ch.times.back()) {
    const std::size_t base = (count - 1u) * stride + valueOffset;
    for (std::size_t k = 0; k < N; ++k) out[k] = ch.values[base + k];
    return out;
  }

  const auto it = std::upper_bound(ch.times.begin(), ch.times.end(), t);
  const std::size_t i1 = static_cast<std::size_t>(it - ch.times.begin());
  const std::size_t i0 = i1 - 1u;
  const float dt = ch.times[i1] - ch.times[i0];
  const float s = (dt > 1e-8f) ? std::clamp((t - ch.times[i0]) / dt, 0.0f, 1.0f) : 0.0f;

  switch (ch.interpolation) {
    case AnimationInterpolation::Step: {
      const std::size_t base = i0 * stride;
      for (std::size_t k = 0; k < N; ++k) out[k] = ch.values[base + k];
      break;
    }
    case AnimationInterpolation::Linear: {
      const std::size_t b0 = i0 * N;
      const std::size_t b1 = i1 * N;
      if constexpr (N == 4) {
        out = slerpQuat({ch.values[b0], ch.values[b0 + 1], ch.values[b0 + 2], ch.values[b0 + 3]},
                        {ch.values[b1], ch.values[b1 + 1], ch.values[b1 + 2], ch.values[b1 + 3]}, s);
      } else {
        for (std::size_t k = 0; k < N; ++k) out[k] = ch.values[b0 + k] + (ch.values[b1 + k] - ch.values[b0 + k]) * s;
      }
      break;
    }
    case AnimationInterpolation::CubicSpline: {
      const float s2 = s * s;
      const float s3 = s2 * s;
      const float h00 = 2.0f * s3 - 3.0f * s2 + 1.0f;
      const float h10 = s3 - 2.0f * s2 + s;
      const float h01 = -2.0f * s3 + 3.0f * s2;
      const float h11 = s3 - s2;
      const std::size_t b0 = i0 * stride;
      const std::size_t b1 = i1 * stride;
      for (std::size_t k = 0; k < N; ++k) {
        const float v0 = ch.values[b0 + N + k];
        const float m0 = ch.values[b0 + 2u * N + k] * dt;
        const float m1 = ch.values[b1 + k] * dt;
        const float v1 = ch.values[b1 + N + k];
        out[k] = h00 * v0 + h10 * m0 + h01 * v1 + h11 * m1;
      }
      if constexpr (N == 4) out = normalizeQuat(out);
      break;
    }
  }
  return out;
}

void normalizeVec3(float& x, float& y, float& z) noexcept {
  const float len = std::sqrt(x * x + y * y + z * z);
  if (len > 1e-8f && std::isfinite(len)) {
    const float inv = 1.0f / len;
    x *= inv;
    y *= inv;
    z *= inv;
  } else {
    x = 0.0f;
    y = 1.0f;
    z = 0.0f;
  }
}

}  // namespace

float wrapAnimationTime(float timeSeconds, float durationSeconds, bool looping) noexcept {
  if (!std::isfinite(timeSeconds) || !std::isfinite(durationSeconds) || durationSeconds <= 0.0f) return 0.0f;
  if (!looping) return std::clamp(timeSeconds, 0.0f, durationSeconds);
  float wrapped = std::fmod(timeSeconds, durationSeconds);
  if (wrapped < 0.0f) wrapped += durationSeconds;
  return wrapped;
}

void initializeBindPose(const SkinAssetData& skin, std::vector<JointPoseTrs>& outPose) {
  outPose.resize(skin.joints.size());
  for (std::size_t i = 0; i < skin.joints.size(); ++i) {
    outPose[i].translation = skin.joints[i].bindTranslation;
    outPose[i].rotation = normalizeQuat(skin.joints[i].bindRotation);
    outPose[i].scale = skin.joints[i].bindScale;
  }
}

void sampleSkinClip(const AnimationClip& clip, float timeSeconds, bool looping, std::vector<JointPoseTrs>& inOutPose) {
  const float t = wrapAnimationTime(timeSeconds, clip.durationSeconds, looping);
  for (const AnimationChannel& ch : clip.channels) {
    if (ch.targetKind != AnimationTargetKind::SkinJoint || ch.targetJointIndex >= inOutPose.size()) continue;
    JointPoseTrs& dst = inOutPose[ch.targetJointIndex];
    switch (ch.property) {
      case AnimationProperty::Translation:
        dst.translation = sampleChannelValues<3>(ch, t);
        break;
      case AnimationProperty::Rotation:
        dst.rotation = normalizeQuat(sampleChannelValues<4>(ch, t));
        break;
      case AnimationProperty::Scale:
        dst.scale = sampleChannelValues<3>(ch, t);
        break;
    }
  }
}

void blendSkinPoses(std::span<const JointPoseTrs> fromPose, std::span<const JointPoseTrs> toPose, float alpha,
                    std::vector<JointPoseTrs>& outPose) {
  const std::size_t n = std::min(fromPose.size(), toPose.size());
  const float w = std::clamp(alpha, 0.0f, 1.0f);
  outPose.resize(n);
  for (std::size_t i = 0; i < n; ++i) {
    for (int k = 0; k < 3; ++k) {
      outPose[i].translation[k] = fromPose[i].translation[k] + (toPose[i].translation[k] - fromPose[i].translation[k]) * w;
      outPose[i].scale[k] = fromPose[i].scale[k] + (toPose[i].scale[k] - fromPose[i].scale[k]) * w;
    }
    outPose[i].rotation = slerpQuat(fromPose[i].rotation, toPose[i].rotation, w);
  }
}

void blendSkinPosesMulti(std::span<const std::span<const JointPoseTrs>> poses, std::span<const float> weights,
                         std::vector<JointPoseTrs>& outPose) {
  const std::size_t count = std::min(poses.size(), weights.size());
  if (count == 0) {
    outPose.clear();
    return;
  }

  std::size_t activeIndices[8]{};
  float activeWeights[8]{};
  std::size_t activeCount = 0;
  float weightSum = 0.0f;
  std::size_t jointCount = 0;
  for (std::size_t i = 0; i < count && activeCount < 8; ++i) {
    const float w = weights[i];
    if (!std::isfinite(w) || w <= 0.0f || poses[i].empty()) continue;
    jointCount = (activeCount == 0) ? poses[i].size() : std::min(jointCount, poses[i].size());
    activeIndices[activeCount] = i;
    activeWeights[activeCount] = w;
    weightSum += w;
    ++activeCount;
  }
  if (activeCount == 0 || jointCount == 0 || weightSum <= 1e-8f) {
    outPose.clear();
    return;
  }
  if (activeCount == 1) {
    const auto src = poses[activeIndices[0]];
    outPose.assign(src.begin(), src.begin() + static_cast<std::ptrdiff_t>(jointCount));
    return;
  }
  if (activeCount == 2) {
    const float alpha = activeWeights[1] / weightSum;
    blendSkinPoses(poses[activeIndices[0]].first(jointCount), poses[activeIndices[1]].first(jointCount), alpha, outPose);
    return;
  }

  const float invSum = 1.0f / weightSum;
  outPose.resize(jointCount);
  for (std::size_t j = 0; j < jointCount; ++j) {
    float tx = 0.0f, ty = 0.0f, tz = 0.0f;
    float sx = 0.0f, sy = 0.0f, sz = 0.0f;
    float qx = 0.0f, qy = 0.0f, qz = 0.0f, qw = 0.0f;
    const auto& refQ = poses[activeIndices[0]][j].rotation;
    for (std::size_t a = 0; a < activeCount; ++a) {
      const float wn = activeWeights[a] * invSum;
      const JointPoseTrs& jp = poses[activeIndices[a]][j];
      tx += jp.translation[0] * wn;
      ty += jp.translation[1] * wn;
      tz += jp.translation[2] * wn;
      sx += jp.scale[0] * wn;
      sy += jp.scale[1] * wn;
      sz += jp.scale[2] * wn;
      const float dot = refQ[0] * jp.rotation[0] + refQ[1] * jp.rotation[1] +
                        refQ[2] * jp.rotation[2] + refQ[3] * jp.rotation[3];
      const float sign = (dot < 0.0f) ? -wn : wn;
      qx += jp.rotation[0] * sign;
      qy += jp.rotation[1] * sign;
      qz += jp.rotation[2] * sign;
      qw += jp.rotation[3] * sign;
    }
    outPose[j].translation = {tx, ty, tz};
    outPose[j].scale = {sx, sy, sz};
    outPose[j].rotation = normalizeQuat({qx, qy, qz, qw});
  }
}

std::vector<float> buildSubtreeBoneMask(const SkinAssetData& skin, std::string_view rootJointName,
                                        std::span<const std::string_view> excludedJointNames, float weight) {
  const std::size_t n = skin.joints.size();
  std::vector<float> mask(n, 0.0f);
  if (n == 0 || rootJointName.empty() || !std::isfinite(weight)) return mask;
  const float w = std::clamp(weight, 0.0f, 1.0f);
  if (w <= 0.0f) return mask;

  std::int32_t rootIdx = -1;
  std::vector<std::uint8_t> excluded(n, 0u);
  for (std::size_t i = 0; i < n; ++i) {
    if (skin.joints[i].name == rootJointName) rootIdx = static_cast<std::int32_t>(i);
    for (std::string_view ex : excludedJointNames) {
      if (!ex.empty() && skin.joints[i].name == ex) {
        excluded[i] = 1u;
        break;
      }
    }
  }
  if (rootIdx < 0) return mask;

  for (std::size_t i = 0; i < n; ++i) {
    std::int32_t cur = static_cast<std::int32_t>(i);
    bool hitExcluded = false;
    bool hitRoot = false;
    for (std::size_t hops = 0; hops < n && cur >= 0 && static_cast<std::size_t>(cur) < n; ++hops) {
      if (excluded[static_cast<std::size_t>(cur)]) {
        hitExcluded = true;
        break;
      }
      if (cur == rootIdx) {
        hitRoot = true;
        break;
      }
      cur = skin.joints[static_cast<std::size_t>(cur)].parentIndex;
    }
    if (hitRoot && !hitExcluded) mask[i] = w;
  }
  return mask;
}

void applyMaskedSkinPoseOverlay(std::span<const JointPoseTrs> basePose, std::span<const JointPoseTrs> overlayPose,
                                std::span<const float> jointWeights, float overlayWeight,
                                std::vector<JointPoseTrs>& outPose) {
  const std::size_t n = std::min(basePose.size(), overlayPose.size());
  outPose.resize(n);
  const float layerW = std::isfinite(overlayWeight) ? std::clamp(overlayWeight, 0.0f, 1.0f) : 0.0f;
  if (layerW <= 1e-6f) {
    for (std::size_t j = 0; j < n; ++j) outPose[j] = basePose[j];
    return;
  }
  const bool fullMask = jointWeights.empty();
  for (std::size_t j = 0; j < n; ++j) {
    const float rawMask = fullMask ? 1.0f : (j < jointWeights.size() ? jointWeights[j] : 0.0f);
    const float maskW = std::isfinite(rawMask) ? std::clamp(rawMask, 0.0f, 1.0f) : 0.0f;
    const float eff = std::clamp(layerW * maskW, 0.0f, 1.0f);
    if (eff <= 1e-6f) {
      outPose[j] = basePose[j];  // Bit-exact preservation of out-of-mask joints.
    } else if (eff >= 1.0f - 1e-6f) {
      outPose[j] = overlayPose[j];
    } else {
      for (int k = 0; k < 3; ++k) {
        outPose[j].translation[k] =
            basePose[j].translation[k] + (overlayPose[j].translation[k] - basePose[j].translation[k]) * eff;
        outPose[j].scale[k] = basePose[j].scale[k] + (overlayPose[j].scale[k] - basePose[j].scale[k]) * eff;
      }
      outPose[j].rotation = slerpQuat(basePose[j].rotation, overlayPose[j].rotation, eff);
    }
  }
}

float computeUnmaskedJointMaxDelta(std::span<const JointPoseTrs> poseA, std::span<const JointPoseTrs> poseB,
                                   std::span<const float> jointWeights) noexcept {
  if (jointWeights.empty()) return 0.0f;
  const std::size_t n = std::min(poseA.size(), poseB.size());
  float maxDelta = 0.0f;
  for (std::size_t j = 0; j < n; ++j) {
    const float w = (j < jointWeights.size() && std::isfinite(jointWeights[j])) ? jointWeights[j] : 0.0f;
    if (w > 1e-6f) continue;
    for (int k = 0; k < 3; ++k) {
      maxDelta = std::max(maxDelta, std::abs(poseA[j].translation[k] - poseB[j].translation[k]));
      maxDelta = std::max(maxDelta, std::abs(poseA[j].scale[k] - poseB[j].scale[k]));
    }
    const auto& qa = poseA[j].rotation;
    const auto& qb = poseB[j].rotation;
    const float dot = qa[0] * qb[0] + qa[1] * qb[1] + qa[2] * qb[2] + qa[3] * qb[3];
    const float sign = (dot < 0.0f) ? -1.0f : 1.0f;
    for (int k = 0; k < 4; ++k) maxDelta = std::max(maxDelta, std::abs(qa[k] - sign * qb[k]));
  }
  return maxDelta;
}

std::array<float, 16> evaluateSocketWorldMatrix(const std::array<float, 16>& entityWorldColMajor,
                                                std::span<const std::array<float, 16>> jointGlobals,
                                                std::uint32_t jointIndex,
                                                const JointPoseTrs& localOffset) noexcept {
  const Mat4 localMat = composeTrsMat4(localOffset);
  if (jointIndex >= jointGlobals.size()) return mulMat4(entityWorldColMajor, localMat);
  return mulMat4(entityWorldColMajor, mulMat4(jointGlobals[jointIndex], localMat));
}

JointPoseTrs decomposeAffineMat4ToTrs(const std::array<float, 16>& m) noexcept {
  JointPoseTrs out{};
  out.translation = {m[12], m[13], m[14]};
  const float sx = std::sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
  const float sy = std::sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
  const float sz = std::sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10]);
  out.scale = {sx, sy, sz};

  const float invX = sx > 1e-8f ? 1.0f / sx : 0.0f;
  const float invY = sy > 1e-8f ? 1.0f / sy : 0.0f;
  const float invZ = sz > 1e-8f ? 1.0f / sz : 0.0f;
  const float r00 = m[0] * invX, r10 = m[1] * invX, r20 = m[2] * invX;
  const float r01 = m[4] * invY, r11 = m[5] * invY, r21 = m[6] * invY;
  const float r02 = m[8] * invZ, r12 = m[9] * invZ, r22 = m[10] * invZ;

  // Standard Shepperd rotation-matrix-to-quaternion extraction.
  const float trace = r00 + r11 + r22;
  std::array<float, 4> q{0.0f, 0.0f, 0.0f, 1.0f};
  if (trace > 0.0f) {
    const float s = std::sqrt(trace + 1.0f) * 2.0f;
    q = {(r21 - r12) / s, (r02 - r20) / s, (r10 - r01) / s, 0.25f * s};
  } else if (r00 > r11 && r00 > r22) {
    const float s = std::sqrt(std::max(1e-12f, 1.0f + r00 - r11 - r22)) * 2.0f;
    q = {0.25f * s, (r01 + r10) / s, (r02 + r20) / s, (r21 - r12) / s};
  } else if (r11 > r22) {
    const float s = std::sqrt(std::max(1e-12f, 1.0f + r11 - r00 - r22)) * 2.0f;
    q = {(r01 + r10) / s, 0.25f * s, (r12 + r21) / s, (r02 - r20) / s};
  } else {
    const float s = std::sqrt(std::max(1e-12f, 1.0f + r22 - r00 - r11)) * 2.0f;
    q = {(r02 + r20) / s, (r12 + r21) / s, 0.25f * s, (r10 - r01) / s};
  }
  out.rotation = normalizeQuat(q);
  return out;
}

void computeSkinMatrices(const SkinAssetData& skin, std::span<const JointPoseTrs> localPose,
                         std::vector<std::array<float, 16>>& scratchGlobals,
                         std::vector<std::array<float, 16>>& outSkinMatrices) {
  const std::size_t n = std::min(skin.joints.size(), localPose.size());
  scratchGlobals.resize(n);
  outSkinMatrices.resize(n);
  std::array<std::uint8_t, kMaxSkinJoints> done{};

  auto evalJoint = [&](auto&& self, std::size_t idx) -> void {
    if (done[idx]) return;
    const Mat4 local = composeTrsMat4(localPose[idx]);
    const std::int32_t parent = skin.joints[idx].parentIndex;
    if (parent >= 0 && static_cast<std::size_t>(parent) < n) {
      self(self, static_cast<std::size_t>(parent));
      scratchGlobals[idx] = mulMat4(scratchGlobals[static_cast<std::size_t>(parent)], local);
    } else {
      scratchGlobals[idx] = local;
    }
    done[idx] = 1;
  };

  for (std::size_t i = 0; i < n; ++i) evalJoint(evalJoint, i);
  for (std::size_t i = 0; i < n; ++i) outSkinMatrices[i] = mulMat4(scratchGlobals[i], skin.joints[i].inverseBindMatrix);
}

bool evaluateLinearBlendSkinning(std::span<const std::byte> bindVertexBytes60, const SkinAssetData& skin,
                                 std::span<const std::array<float, 16>> skinMatrices,
                                 std::span<std::byte> outVertexBytes60) noexcept {
  const std::size_t vCount = skin.vertices.size();
  const std::size_t expectedBytes = vCount * kMeshArtifactVertexStrideBytes;
  if (bindVertexBytes60.size() != expectedBytes || outVertexBytes60.size() != expectedBytes ||
      skinMatrices.size() < skin.joints.size()) {
    return false;
  }
  std::memcpy(outVertexBytes60.data(), bindVertexBytes60.data(), expectedBytes);

  for (std::size_t i = 0; i < vCount; ++i) {
    const SkinVertexInfluence& inf = skin.vertices[i];
    const float wSum = inf.weights[0] + inf.weights[1] + inf.weights[2] + inf.weights[3];
    const float invSum = (wSum > 1e-8f) ? (1.0f / wSum) : 0.0f;

    float m[12]{};  // Blended 3x4 affine matrix (column-major: col*3 + row).
    for (int k = 0; k < 4; ++k) {
      const float w = inf.weights[k] * invSum;
      if (w <= 0.0f) continue;
      const Mat4& jm = skinMatrices[inf.joints[k]];
      for (int col = 0; col < 4; ++col) {
        m[col * 3 + 0] += jm[static_cast<std::size_t>(col * 4 + 0)] * w;
        m[col * 3 + 1] += jm[static_cast<std::size_t>(col * 4 + 1)] * w;
        m[col * 3 + 2] += jm[static_cast<std::size_t>(col * 4 + 2)] * w;
      }
    }

    const std::size_t off = i * kMeshArtifactVertexStrideBytes;
    float pos[3]{}, nrm[3]{}, tan[4]{};
    std::memcpy(pos, bindVertexBytes60.data() + off + kMeshArtifactPositionOffsetBytes, sizeof(pos));
    std::memcpy(nrm, bindVertexBytes60.data() + off + kMeshArtifactNormalOffsetBytes, sizeof(nrm));
    std::memcpy(tan, bindVertexBytes60.data() + off + kMeshArtifactTangentOffsetBytes, sizeof(tan));

    const float outPos[3] = {
        m[0] * pos[0] + m[3] * pos[1] + m[6] * pos[2] + m[9],
        m[1] * pos[0] + m[4] * pos[1] + m[7] * pos[2] + m[10],
        m[2] * pos[0] + m[5] * pos[1] + m[8] * pos[2] + m[11],
    };
    float outNrm[3] = {
        m[0] * nrm[0] + m[3] * nrm[1] + m[6] * nrm[2],
        m[1] * nrm[0] + m[4] * nrm[1] + m[7] * nrm[2],
        m[2] * nrm[0] + m[5] * nrm[1] + m[8] * nrm[2],
    };
    normalizeVec3(outNrm[0], outNrm[1], outNrm[2]);

    float outTan[4] = {
        m[0] * tan[0] + m[3] * tan[1] + m[6] * tan[2],
        m[1] * tan[0] + m[4] * tan[1] + m[7] * tan[2],
        m[2] * tan[0] + m[5] * tan[1] + m[8] * tan[2],
        tan[3],
    };
    normalizeVec3(outTan[0], outTan[1], outTan[2]);

    std::memcpy(outVertexBytes60.data() + off + kMeshArtifactPositionOffsetBytes, outPos, sizeof(outPos));
    std::memcpy(outVertexBytes60.data() + off + kMeshArtifactNormalOffsetBytes, outNrm, sizeof(outNrm));
    std::memcpy(outVertexBytes60.data() + off + kMeshArtifactTangentOffsetBytes, outTan, sizeof(outTan));
  }
  return true;
}

void sampleSceneNodeClip(const AnimationClip& clip, float timeSeconds, bool looping,
                         std::vector<NodePoseSample>& outNodes) {
  outNodes.clear();
  const float t = wrapAnimationTime(timeSeconds, clip.durationSeconds, looping);
  for (const AnimationChannel& ch : clip.channels) {
    if (ch.targetKind != AnimationTargetKind::SceneNode) continue;
    NodePoseSample* entry = nullptr;
    for (NodePoseSample& existing : outNodes) {
      if (existing.nodeName == ch.targetNodeName) {
        entry = &existing;
        break;
      }
    }
    if (entry == nullptr) {
      NodePoseSample sample{};
      sample.nodeName = ch.targetNodeName;
      outNodes.push_back(std::move(sample));
      entry = &outNodes.back();
    }
    switch (ch.property) {
      case AnimationProperty::Translation:
        entry->trs.translation = sampleChannelValues<3>(ch, t);
        entry->hasTranslation = true;
        break;
      case AnimationProperty::Rotation:
        entry->trs.rotation = normalizeQuat(sampleChannelValues<4>(ch, t));
        entry->hasRotation = true;
        break;
      case AnimationProperty::Scale:
        entry->trs.scale = sampleChannelValues<3>(ch, t);
        entry->hasScale = true;
        break;
    }
  }
}

std::array<float, 3> quaternionToEulerYxz(const std::array<float, 4>& xyzw) noexcept {
  const auto q = normalizeQuat(xyzw);
  const double x = q[0], y = q[1], z = q[2], w = q[3];
  const double r00 = 1.0 - 2.0 * (y * y + z * z);
  const double r02 = 2.0 * (x * z + y * w);
  const double r10 = 2.0 * (x * y + z * w);
  const double r11 = 1.0 - 2.0 * (x * x + z * z);
  const double r12 = 2.0 * (y * z - x * w);
  const double r20 = 2.0 * (x * z - y * w);
  const double r22 = 1.0 - 2.0 * (x * x + y * y);

  constexpr double kGimbalEps = 1e-9;
  const double sinPitch = std::clamp(-r12, -1.0, 1.0);
  const double pitch = std::asin(sinPitch);
  if (1.0 - std::abs(sinPitch) < kGimbalEps) {
    return {static_cast<float>(pitch), static_cast<float>(std::atan2(-r20, r00)), 0.0f};
  }
  return {static_cast<float>(pitch), static_cast<float>(std::atan2(r02, r22)), static_cast<float>(std::atan2(r10, r11))};
}

std::vector<ClipRootSample> sampleClipRootTrajectory(const SkinAssetData& skin, const AnimationClip& clip,
                                                     std::uint32_t sampleCount, float startSeconds, float endSeconds) {
  std::vector<ClipRootSample> out;
  if (skin.joints.empty() || sampleCount == 0u) return out;
  const float clipEnd = (endSeconds < 0.0f) ? clip.durationSeconds : std::clamp(endSeconds, 0.0f, clip.durationSeconds);
  const float clipStart = std::clamp(startSeconds, 0.0f, clipEnd);

  std::size_t rootJoint = 0;
  for (std::size_t i = 0; i < skin.joints.size(); ++i) {
    if (skin.joints[i].parentIndex < 0) {
      rootJoint = i;
      break;
    }
  }

  std::vector<JointPoseTrs> pose;
  std::vector<std::array<float, 16>> globals;
  std::vector<std::array<float, 16>> skinMats;
  out.reserve(sampleCount);
  for (std::uint32_t i = 0; i < sampleCount; ++i) {
    const float u = (sampleCount > 1u) ? (static_cast<float>(i) / static_cast<float>(sampleCount - 1u)) : 0.0f;
    const float t = clipStart + (clipEnd - clipStart) * u;
    initializeBindPose(skin, pose);
    sampleSkinClip(clip, t, false, pose);
    computeSkinMatrices(skin, pose, globals, skinMats);
    const auto& gm = globals[rootJoint];
    const auto euler = quaternionToEulerYxz(pose[rootJoint].rotation);
    out.push_back(ClipRootSample{
        .timeSeconds = t,
        .rootPosition = {gm[12], gm[13], gm[14]},
        .yawRadians = euler[1],
    });
  }
  return out;
}

ClipLoopSeamReport measureClipLoopSeam(const SkinAssetData& skin, const AnimationClip& clip, float startSeconds,
                                       float endSeconds, float translationThreshold, float rotationRadThreshold) {
  ClipLoopSeamReport report;
  if (skin.joints.empty()) return report;
  const float clipEnd = (endSeconds < 0.0f) ? clip.durationSeconds : std::clamp(endSeconds, 0.0f, clip.durationSeconds);
  const float clipStart = std::clamp(startSeconds, 0.0f, clipEnd);

  std::vector<JointPoseTrs> startPose;
  std::vector<JointPoseTrs> endPose;
  initializeBindPose(skin, startPose);
  sampleSkinClip(clip, clipStart, false, startPose);
  initializeBindPose(skin, endPose);
  sampleSkinClip(clip, clipEnd, false, endPose);

  for (std::size_t j = 0; j < startPose.size(); ++j) {
    const float dx = endPose[j].translation[0] - startPose[j].translation[0];
    const float dy = endPose[j].translation[1] - startPose[j].translation[1];
    const float dz = endPose[j].translation[2] - startPose[j].translation[2];
    const float tDelta = std::sqrt(dx * dx + dy * dy + dz * dz);
    if (tDelta > report.maxJointTranslationDelta) report.maxJointTranslationDelta = tDelta;

    const auto qa = normalizeQuat(startPose[j].rotation);
    const auto qb = normalizeQuat(endPose[j].rotation);
    const float dot = std::clamp(std::abs(qa[0] * qb[0] + qa[1] * qb[1] + qa[2] * qb[2] + qa[3] * qb[3]), 0.0f, 1.0f);
    const float angleRad = 2.0f * std::acos(dot);
    if (angleRad > report.maxJointRotationAngleRad) report.maxJointRotationAngleRad = angleRad;
  }
  report.hasLoopSeam =
      (report.maxJointTranslationDelta > translationThreshold) || (report.maxJointRotationAngleRad > rotationRadThreshold);
  return report;
}

}  // namespace atlantis::asset_system
