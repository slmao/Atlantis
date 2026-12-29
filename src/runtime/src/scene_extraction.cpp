#include <atlantis/runtime/scene_extraction.h>

#include <atlantis/assert.h>
#include <atlantis/world/ecs/world_components.h>
#include <atlantis/world/world_matrix.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <limits>
#include <utility>

namespace atlantis::runtime {

namespace {

constexpr float kDegenerateLengthEpsilon = 1e-6f;  // this codebase's own scenes operate at a roughly
                                                     // 1-10 world-unit scale -- see Plan 0014 Deviations
                                                     // for why this exact value is not further tuned

// Plan 0019 Section P7: this file's own Vec3 struct moved to
// scene_extraction.h (now atlantis::runtime::Vec3) -- these helpers
// operate on that single, public definition.
[[nodiscard]] float length(const Vec3& v) {
  return std::sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
}

[[nodiscard]] Vec3 cross(const Vec3& a, const Vec3& b) {
  return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}

[[nodiscard]] float dot(const Vec3& a, const Vec3& b) {
  return a.x * b.x + a.y * b.y + a.z * b.z;
}

[[nodiscard]] Vec3 normalize(const Vec3& v, float len) {
  return {v.x / len, v.y / len, v.z / len};
}

// Plan 0023 Milestone 7: small Vec3 arithmetic helpers, added alongside
// length()/cross()/dot()/normalize() above -- computePbrDirectLighting()'s
// own BRDF math (ADR-0067 D-1) is significantly more component-wise
// arithmetic than computeLambertianDiffuse()'s, so these keep it
// readable without introducing operator overloads Vec3 itself does not
// declare.
[[nodiscard]] Vec3 vecAdd(const Vec3& a, const Vec3& b) {
  return {a.x + b.x, a.y + b.y, a.z + b.z};
}

[[nodiscard]] Vec3 vecSub(const Vec3& a, const Vec3& b) {
  return {a.x - b.x, a.y - b.y, a.z - b.z};
}

[[nodiscard]] Vec3 vecScale(const Vec3& v, float s) {
  return {v.x * s, v.y * s, v.z * s};
}

[[nodiscard]] Vec3 vecMul(const Vec3& a, const Vec3& b) {
  return {a.x * b.x, a.y * b.y, a.z * b.z};
}

[[nodiscard]] Vec3 vecLerp(const Vec3& a, const Vec3& b, float t) {
  return vecAdd(vecScale(a, 1.0f - t), vecScale(b, t));
}

}  // namespace

Mat4 identityMatrix() {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
}

// Duplicated -- not shared -- from every other composition root's own
// copy (examples/minimal_renderer_demo, minimal_cube_fixture.cpp,
// runtime_application.cpp before this file), matching this codebase's
// own long-standing "duplicated, not shared" precedent for exactly this
// kind of small camera-math helper.
Mat4 lookAtMatrix(float eyeX, float eyeY, float eyeZ, float centerX, float centerY, float centerZ) {
  float fx = centerX - eyeX, fy = centerY - eyeY, fz = centerZ - eyeZ;
  const float fLen = std::sqrt(fx * fx + fy * fy + fz * fz);
  fx /= fLen;
  fy /= fLen;
  fz /= fLen;

  const float upX = 0.0f, upY = 1.0f, upZ = 0.0f;
  float sx = fy * upZ - fz * upY;
  float sy = fz * upX - fx * upZ;
  float sz = fx * upY - fy * upX;
  const float sLen = std::sqrt(sx * sx + sy * sy + sz * sz);
  sx /= sLen;
  sy /= sLen;
  sz /= sLen;

  const float ux = sy * fz - sz * fy;
  const float uy = sz * fx - sx * fz;
  const float uz = sx * fy - sy * fx;

  Mat4 result = identityMatrix();
  result[0] = sx;
  result[4] = sy;
  result[8] = sz;
  result[1] = ux;
  result[5] = uy;
  result[9] = uz;
  result[2] = -fx;
  result[6] = -fy;
  result[10] = -fz;
  result[12] = -(sx * eyeX + sy * eyeY + sz * eyeZ);
  result[13] = -(ux * eyeX + uy * eyeY + uz * eyeZ);
  result[14] = fx * eyeX + fy * eyeY + fz * eyeZ;
  return result;
}

// Vulkan clip-space convention: right-handed, depth range [0, 1], Y
// flipped relative to the classic OpenGL convention.
Mat4 perspectiveMatrix(float fovYRadians, float aspect, float nearZ, float farZ) {
  const float f = 1.0f / std::tan(fovYRadians * 0.5f);
  Mat4 result{};
  result[0] = f / aspect;
  result[5] = -f;
  result[10] = farZ / (nearZ - farZ);
  result[11] = -1.0f;
  result[14] = (nearZ * farZ) / (nearZ - farZ);
  return result;
}

atlantis::Result<CameraMatrices, SceneExtractionError> extractCameraMatrices(const Mat4& cameraWorldMatrix,
                                                                              float fovYRadians, float nearZ,
                                                                              float farZ, float aspect) {
  // (1) forward = normalize(-column 2 of cameraWorldMatrix).
  const Vec3 negColumn2{-cameraWorldMatrix[8], -cameraWorldMatrix[9], -cameraWorldMatrix[10]};
  const float forwardLen = length(negColumn2);
  if (forwardLen < kDegenerateLengthEpsilon) {
    return atlantis::Result<CameraMatrices, SceneExtractionError>::Err(SceneExtractionError::DegenerateCameraForward);
  }
  const Vec3 forward{negColumn2.x / forwardLen, negColumn2.y / forwardLen, negColumn2.z / forwardLen};

  // (2) eye = column 3 (translation) of cameraWorldMatrix.
  const Vec3 eye{cameraWorldMatrix[12], cameraWorldMatrix[13], cameraWorldMatrix[14]};

  // (3) right = cross(forward, world-up); degenerate if forward is
  // (near-)parallel to world-up. This check runs before calling
  // lookAtMatrix(), which performs the identical cross product
  // internally without a guard.
  const Vec3 worldUp{0.0f, 1.0f, 0.0f};
  const Vec3 right = cross(forward, worldUp);
  if (length(right) < kDegenerateLengthEpsilon) {
    return atlantis::Result<CameraMatrices, SceneExtractionError>::Err(SceneExtractionError::DegenerateCameraBasis);
  }

  // (4) On success.
  CameraMatrices result;
  result.view = lookAtMatrix(eye.x, eye.y, eye.z, eye.x + forward.x, eye.y + forward.y, eye.z + forward.z);
  result.projection = perspectiveMatrix(fovYRadians, aspect, nearZ, farZ);
  return atlantis::Result<CameraMatrices, SceneExtractionError>::Ok(result);
}

namespace {

// The directional light sets the width of the origin-centered square.
// The sunward offset shifts both depth planes together, preserving the
// original span and the default 0.1 to 30.0 interval.
constexpr float kShadowNearZ = 0.1f;
constexpr float kShadowFarZ = 30.0f;

}  // namespace

CameraMatrices computeShadowLightSpaceMatrices(const Vec3& direction, float depthOffset, float width) {
  // P11: a deliberate, disclosed new choice, not a reuse of
  // lookAtMatrix()'s own hardcoded world-up -- fail-fast (as
  // extractCameraMatrices() above does for a degenerate camera basis)
  // is not appropriate here, so this falls back to a second fixed
  // up-vector instead of erroring.
  Vec3 up{0.0f, 1.0f, 0.0f};
  if (length(cross(direction, up)) < kDegenerateLengthEpsilon) {
    up = Vec3{0.0f, 0.0f, 1.0f};
  }

  // light eye = center - direction * (far - near) / 2 (center is the
  // fixed volume's own origin, so this reduces to eye = -direction *
  // (far - near) / 2); light forward = direction.
  const float eyeDistance = (kShadowFarZ - kShadowNearZ) * 0.5f;
  const Vec3 eye{-direction.x * eyeDistance, -direction.y * eyeDistance, -direction.z * eyeDistance};

  const Vec3 right = cross(direction, up);
  const float rightLen = length(right);
  const Vec3 rightUnit = normalize(right, rightLen);
  const Vec3 camUp = cross(rightUnit, direction);

  CameraMatrices result;
  result.view = identityMatrix();
  result.view[0] = rightUnit.x;
  result.view[4] = rightUnit.y;
  result.view[8] = rightUnit.z;
  result.view[1] = camUp.x;
  result.view[5] = camUp.y;
  result.view[9] = camUp.z;
  result.view[2] = -direction.x;
  result.view[6] = -direction.y;
  result.view[10] = -direction.z;
  result.view[12] = -dot(rightUnit, eye);
  result.view[13] = -dot(camUp, eye);
  result.view[14] = dot(direction, eye);

  // Vulkan clip-space convention: right-handed, depth range [0, 1], Y
  // flipped -- mirrors perspectiveMatrix()'s own identical convention,
  // applied to a fixed, symmetric orthographic volume instead of a
  // perspective frustum.
  result.projection = Mat4{};
  result.projection[0] = 2.0f / width;
  result.projection[5] = -2.0f / width;
  result.projection[10] = -1.0f / (kShadowFarZ - kShadowNearZ);
  result.projection[14] = (depthOffset - kShadowNearZ) / (kShadowFarZ - kShadowNearZ);
  result.projection[15] = 1.0f;

  return result;
}

DirectionalShadowCascadeData computeDirectionalShadowCascades(const CameraMatrices& unjitteredCamera,
                                                              const Vec3& lightDirection, float maxShadowDistance,
                                                              std::uint32_t tileResolution) {
  DirectionalShadowCascadeData out{};
  const float tileSize = static_cast<float>(std::max(tileResolution, 1U));
  const float atlasSize = tileSize * 2.0f;
  out.params[0] = tileSize;
  out.params[1] = 1.0f / atlasSize;
  out.params[2] = 0.0f;
  out.params[3] = 0.0f;

  const Mat4& view = unjitteredCamera.view;
  const Mat4& proj = unjitteredCamera.projection;
  const Vec3 camRight{view[0], view[4], view[8]};
  const Vec3 camUp{view[1], view[5], view[9]};
  const Vec3 camForward{-view[2], -view[6], -view[10]};
  const Vec3 eye{
      camRight.x * (-view[12]) + camUp.x * (-view[13]) + camForward.x * view[14],
      camRight.y * (-view[12]) + camUp.y * (-view[13]) + camForward.y * view[14],
      camRight.z * (-view[12]) + camUp.z * (-view[13]) + camForward.z * view[14],
  };

  const float invProjX = std::abs(proj[0]) > kDegenerateLengthEpsilon ? 1.0f / std::abs(proj[0]) : 1.0f;
  const float invProjY = std::abs(proj[5]) > kDegenerateLengthEpsilon ? 1.0f / std::abs(proj[5]) : 1.0f;
  const float nearZ =
      std::abs(proj[10]) > kDegenerateLengthEpsilon ? std::max(0.01f, proj[14] / proj[10]) : 0.1f;
  const float farZ = std::abs(proj[10] + 1.0f) > kDegenerateLengthEpsilon
                         ? std::max(nearZ + 1.0f, proj[14] / (proj[10] + 1.0f))
                         : std::max(nearZ + 1.0f, maxShadowDistance);
  const float zMax = std::clamp(maxShadowDistance, nearZ + 0.5f, farZ);

  const float dirLen = length(lightDirection);
  const Vec3 dir = dirLen >= kDegenerateLengthEpsilon ? normalize(lightDirection, dirLen) : Vec3{0.0f, -1.0f, 0.0f};
  Vec3 up{0.0f, 1.0f, 0.0f};
  if (length(cross(dir, up)) < kDegenerateLengthEpsilon) {
    up = Vec3{0.0f, 0.0f, 1.0f};
  }
  const Vec3 right = cross(dir, up);
  const Vec3 rightUnit = normalize(right, length(right));
  const Vec3 lightUp = cross(rightUnit, dir);

  const auto multiplyMat4 = [](const Mat4& a, const Mat4& b) {
    Mat4 r{};
    for (std::size_t col = 0; col < 4; ++col) {
      for (std::size_t row = 0; row < 4; ++row) {
        float sum = 0.0f;
        for (std::size_t k = 0; k < 4; ++k) sum += a[k * 4 + row] * b[col * 4 + k];
        r[col * 4 + row] = sum;
      }
    }
    return r;
  };

  const float kCornerSq = invProjX * invProjX + invProjY * invProjY;
  float sliceNear = nearZ;
  for (std::uint32_t c = 0; c < kDirectionalShadowCascadeCount; ++c) {
    const float sliceFar = nearZ + (zMax - nearZ) * kDirectionalShadowSplitRatios[c];
    out.splits[c] = sliceFar;

    // Exact closed-form minimal enclosing sphere of frustum slice [sliceNear, sliceFar]
    // along the camera axis; strictly invariant to camera orientation.
    float axisDist = 0.5f * (sliceNear + sliceFar) * (1.0f + kCornerSq);
    if (axisDist > sliceFar) axisDist = sliceFar;
    const float rawRadius =
        std::sqrt((sliceFar - axisDist) * (sliceFar - axisDist) + sliceFar * sliceFar * kCornerSq);
    // Inflate by 2 shadow texels so worst-case XY texel snapping never clips any frustum corner.
    const float radius = std::max(0.25f, rawRadius * (1.0f + 2.0f / tileSize));
    const float texelWorldSize = (2.0f * radius) / tileSize;

    const Vec3 center = vecAdd(eye, vecScale(camForward, axisDist));
    const float cx = std::floor(dot(rightUnit, center) / texelWorldSize) * texelWorldSize;
    const float cy = std::floor(dot(lightUp, center) / texelWorldSize) * texelWorldSize;
    const float cz = dot(dir, center);
    const Vec3 snappedCenter = vecAdd(vecAdd(vecScale(rightUnit, cx), vecScale(lightUp, cy)), vecScale(dir, cz));

    const float pullback = std::max(100.0f, 2.0f * radius);
    const float backExtent = radius + 16.0f;
    const float depthSpan = pullback + backExtent;
    const Vec3 lightEye = vecSub(snappedCenter, vecScale(dir, pullback));

    Mat4 lightView = identityMatrix();
    lightView[0] = rightUnit.x;
    lightView[4] = rightUnit.y;
    lightView[8] = rightUnit.z;
    lightView[1] = lightUp.x;
    lightView[5] = lightUp.y;
    lightView[9] = lightUp.z;
    lightView[2] = -dir.x;
    lightView[6] = -dir.y;
    lightView[10] = -dir.z;
    lightView[12] = -dot(rightUnit, lightEye);
    lightView[13] = -dot(lightUp, lightEye);
    lightView[14] = dot(dir, lightEye);

    Mat4 lightProj{};
    lightProj[0] = 1.0f / radius;
    lightProj[5] = -1.0f / radius;
    lightProj[10] = -1.0f / depthSpan;
    lightProj[14] = 0.0f;
    lightProj[15] = 1.0f;

    out.viewProjection[c] = multiplyMat4(lightProj, lightView);
    out.texelWorldSize[c] = texelWorldSize;
    out.depthSpan[c] = depthSpan;
    sliceNear = sliceFar;
  }

  return out;
}

CameraWorldPositionData extractCameraWorldPosition(const Mat4& cameraWorldMatrix) {
  // Mirrors extractCameraMatrices()'s own `eye` derivation above (column
  // 3 / indices 12,13,14) -- deliberately independent, not shared
  // through a common helper, matching this function's own infallible
  // contract (extractCameraMatrices() may fail on a degenerate forward
  // or basis; a plain translation read never can).
  CameraWorldPositionData result;
  result.x = cameraWorldMatrix[12];
  result.y = cameraWorldMatrix[13];
  result.z = cameraWorldMatrix[14];
  return result;
}

FogData extractFogData(const atlantis::world::CameraFog& fog) {
  FogData result;
  result.color[0] = fog.color.x;
  result.color[1] = fog.color.y;
  result.color[2] = fog.color.z;
  result.density = fog.density;
  result.height = fog.height;
  result.heightFalloff = fog.heightFalloff;
  result.maxOpacity = fog.maxOpacity;
  return result;
}

atlantis::Result<std::monostate, SceneExtractionError> resolveMeshAsset(
    atlantis::asset_system::AssetId requested, const std::vector<atlantis::asset_system::AssetId>& knownIds) {
  if (std::find(knownIds.begin(), knownIds.end(), requested) == knownIds.end()) {
    return atlantis::Result<std::monostate, SceneExtractionError>::Err(SceneExtractionError::UnresolvedMeshAsset);
  }
  return atlantis::Result<std::monostate, SceneExtractionError>::Ok({});
}

atlantis::Result<std::monostate, SceneExtractionError> resolveMaterialAsset(
    atlantis::asset_system::AssetId requested, const std::vector<atlantis::asset_system::AssetId>& knownIds) {
  if (std::find(knownIds.begin(), knownIds.end(), requested) == knownIds.end()) {
    return atlantis::Result<std::monostate, SceneExtractionError>::Err(SceneExtractionError::UnresolvedMaterialAsset);
  }
  return atlantis::Result<std::monostate, SceneExtractionError>::Ok({});
}

// Plan 0019 Section P8: a direct transcription of Spec 0019 D2. Iterates
// `lights` once, in the caller-supplied order, writing the first
// Directional entry into directionalLights[0] (identical
// -column2/normalize/degenerate-check formula extractCameraMatrices()
// uses for a camera's own forward vector, reusing the same
// kDegenerateLengthEpsilon constant verbatim) and every Point entry
// (up to four) into pointLights[] via its own translation column
// (column 3, always well-defined -- no degenerate case for a raw
// position). A lights vector violating either cap (a second Directional,
// a fifth Point) is a programmer error -- unreachable from any real
// cook/decode-validated scene, both of which already independently cap
// this count (P3/P4) -- so ATLANTIS_CHECK_MSG aborts immediately, in
// both Debug and Release, before either fixed-size array could ever be
// written past.
atlantis::Result<FrameLightingData, SceneExtractionError> extractFrameLightingData(
    const std::vector<LightExtractionInput>& lights, float* directionalShadowDepthOffset, float* directionalShadowWidth,
    float* directionalShadowCascadeDistance) {
  FrameLightingData data{};
  if (directionalShadowDepthOffset) *directionalShadowDepthOffset = 0.0f;
  if (directionalShadowWidth) *directionalShadowWidth = 16.0f;
  if (directionalShadowCascadeDistance) *directionalShadowCascadeDistance = 0.0f;

  for (const LightExtractionInput& input : lights) {
    if (input.light.kind == atlantis::world::LightKind::Area) continue;
    if (input.light.kind == atlantis::world::LightKind::Directional) {
      if (data.directionalLightCount >= 1) {
        // Reached only if a caller bypasses both real gates (P3's
        // parseSceneSource(), P4's decodeSceneArtifact()) entirely --
        // e.g. hand-constructed World::setLight() calls, in a test or
        // some future, not-yet-existing code path. ATLANTIS_CHECK_MSG's
        // default handler aborts the process here, in both Debug and
        // Release (assert.h); the `continue` below is a defense-in-depth
        // guard so that even a caller that has replaced the failure
        // handler with a non-aborting one (assertions::setFailureHandler())
        // still can never write past directionalLights[0] -- the
        // "never an out-of-bounds write" guarantee holds unconditionally,
        // not only under the default handler.
        ATLANTIS_CHECK_MSG(false,
                            "extractFrameLightingData(): a second Directional light reached this function -- "
                            "both parseSceneSource() (P3) and decodeSceneArtifact() (P4) already cap this at "
                            "one; this is a programmer error (e.g. World::setLight() called directly, "
                            "bypassing both gates), not a recoverable runtime condition");
        continue;
      }
      const Mat4& m = input.worldMatrix;
      const Vec3 negColumn2{-m[8], -m[9], -m[10]};
      const float len = length(negColumn2);
      if (len < kDegenerateLengthEpsilon) {
        return atlantis::Result<FrameLightingData, SceneExtractionError>::Err(
            SceneExtractionError::DegenerateLightDirection);
      }
      const Vec3 direction = normalize(negColumn2, len);
      FrameLightingData::DirectionalLightGpu& gpu = data.directionalLights[0];
      gpu.direction[0] = direction.x;
      gpu.direction[1] = direction.y;
      gpu.direction[2] = direction.z;
      gpu.shadowPcf = input.light.shadowPcf ? 1.0f : 0.0f;
      gpu.color[0] = input.light.color.x;
      gpu.color[1] = input.light.color.y;
      gpu.color[2] = input.light.color.z;
      gpu.intensity = input.light.intensity;
      if (directionalShadowDepthOffset) *directionalShadowDepthOffset = input.light.shadowDepthOffset;
      if (directionalShadowWidth) *directionalShadowWidth = input.light.shadowWidth;
      if (directionalShadowCascadeDistance) *directionalShadowCascadeDistance = input.light.shadowCascadeDistance;
      data.directionalLightCount = 1;
    } else {
      if (data.pointLightCount >= kMaxPointLights) {
        // Identical reasoning to the Directional branch above, applied
        // to the pointLights[kMaxPointLights] bound (Plan 0040: 64).
        ATLANTIS_CHECK_MSG(false,
                            "extractFrameLightingData(): a 65th Point light reached this function -- both "
                            "parseSceneSource() (P3) and decodeSceneArtifact() (P4) already cap this at "
                            "sixty-four; this is a programmer error (e.g. World::setLight() called directly, "
                            "bypassing both gates), not a recoverable runtime condition");
        continue;
      }
      const Mat4& m = input.worldMatrix;
      FrameLightingData::PointLightGpu& gpu = data.pointLights[data.pointLightCount];
      gpu.position[0] = m[12];
      gpu.position[1] = m[13];
      gpu.position[2] = m[14];
      gpu.range = input.light.range;
      gpu.color[0] = input.light.color.x;
      gpu.color[1] = input.light.color.y;
      gpu.color[2] = input.light.color.z;
      gpu.intensity = input.light.intensity;
      ++data.pointLightCount;
      if (input.localShadowSelected && std::isfinite(gpu.range) && gpu.range >= 0.001f &&
          std::isfinite(gpu.intensity) && gpu.intensity > 0.0f &&
          (gpu.color[0] > 0.0f || gpu.color[1] > 0.0f || gpu.color[2] > 0.0f) &&
          std::isfinite(gpu.position[0]) && std::isfinite(gpu.position[1]) && std::isfinite(gpu.position[2])) {
        data.localShadowPointSlot = data.pointLightCount;
      }
    }
  }

  return atlantis::Result<FrameLightingData, SceneExtractionError>::Ok(data);
}

atlantis::Result<std::monostate, SceneExtractionError> checkInvertibleNormalTransform(const Mat4& worldMatrix) {
  using ResultT = atlantis::Result<std::monostate, SceneExtractionError>;
  // ADR-0134 D2's coplanarity bound (see the header).
  constexpr float kCoplanarRatio = 1e-4f;
  const Vec3 col0{worldMatrix[0], worldMatrix[1], worldMatrix[2]};
  const Vec3 col1{worldMatrix[4], worldMatrix[5], worldMatrix[6]};
  const Vec3 col2{worldMatrix[8], worldMatrix[9], worldMatrix[10]};
  const float len0 = length(col0);
  const float len1 = length(col1);
  const float len2 = length(col2);
  if (!std::isfinite(len0 * len1 * len2) || !(len0 >= kDegenerateLengthEpsilon) ||
      !(len1 >= kDegenerateLengthEpsilon) || !(len2 >= kDegenerateLengthEpsilon)) {
    return ResultT::Err(SceneExtractionError::DegenerateWorldTransform);  // NaN and infinity too
  }
  const float det = dot(col0, cross(col1, col2));
  if (!(std::abs(det) >= kCoplanarRatio * len0 * len1 * len2)) {
    return ResultT::Err(SceneExtractionError::DegenerateWorldTransform);
  }
  return ResultT::Ok({});
}

// Plan 0019 Section P14: a direct, line-for-line C++ transcription of
// lit_textured.slang's own fragmentMain() accumulation loop (P11) --
// the texture-color multiply and the final clamp are deliberately NOT
// part of this function (they are the caller's own concern, mirroring
// exactly how the shader itself applies them only once, after this
// accumulation, never per-light) -- this returns only the accumulated
// per-fragment lighting contribution.
Vec3 computeLambertianDiffuse(const Vec3& worldPosition, const Vec3& worldNormal, const FrameLightingData& lighting) {
  const Vec3 N = normalize(worldNormal, length(worldNormal));
  Vec3 accumulated{0.0f, 0.0f, 0.0f};  // no ambient term -- explicit, see D6

  for (std::uint32_t i = 0; i < lighting.directionalLightCount; ++i) {
    const FrameLightingData::DirectionalLightGpu& dl = lighting.directionalLights[i];
    const Vec3 L{-dl.direction[0], -dl.direction[1], -dl.direction[2]};
    const float ndotl = std::max(dot(N, L), 0.0f);
    accumulated.x += dl.color[0] * dl.intensity * ndotl;
    accumulated.y += dl.color[1] * dl.intensity * ndotl;
    accumulated.z += dl.color[2] * dl.intensity * ndotl;
  }

  for (std::uint32_t j = 0; j < lighting.pointLightCount; ++j) {
    const FrameLightingData::PointLightGpu& pl = lighting.pointLights[j];
    const Vec3 toLight{pl.position[0] - worldPosition.x, pl.position[1] - worldPosition.y,
                        pl.position[2] - worldPosition.z};
    const float dist = std::max(length(toLight), kPointLightDistanceEpsilon);
    const Vec3 L = normalize(toLight, dist);
    const float ndotl = std::max(dot(N, L), 0.0f);
    const float atten = std::clamp(1.0f - dist / pl.range, 0.0f, 1.0f);
    accumulated.x += pl.color[0] * pl.intensity * ndotl * atten;
    accumulated.y += pl.color[1] * pl.intensity * ndotl * atten;
    accumulated.z += pl.color[2] * pl.intensity * ndotl * atten;
  }

  return accumulated;
}

// Plan 0023 Milestone 7 (ADR-0067 D-1/D-2): a direct, line-for-line C++
// transcription of pbr_direct_lit.slang's own fragmentMain() BRDF
// accumulation loop -- see this function's own header comment for the
// full contract (texture sampling/final clamp are the caller's own
// concern, matching computeLambertianDiffuse()'s own convention).
Vec3 computePbrDirectLighting(const Vec3& worldPosition, const Vec3& worldNormal, const Vec3& cameraWorldPosition,
                               const Vec3& baseColor, float metallicFactor, float roughnessFactor,
                               const FrameLightingData& lighting, std::uint64_t pointLightMask) {
  const float metallic = std::clamp(metallicFactor, 0.0f, 1.0f);
  const float roughness = std::clamp(roughnessFactor, 0.0f, 1.0f);
  const float alpha = std::max(roughness * roughness, kMinAlpha);
  const Vec3 F0 = vecLerp(Vec3{0.04f, 0.04f, 0.04f}, baseColor, metallic);
  const Vec3 diffuseColor = vecScale(baseColor, 1.0f - metallic);

  const Vec3 N = normalize(worldNormal, length(worldNormal));
  const Vec3 toCamera = vecSub(cameraWorldPosition, worldPosition);
  const Vec3 V = normalize(toCamera, length(toCamera));
  Vec3 accumulated{0.0f, 0.0f, 0.0f};  // no ambient term, matching every other MaterialKind

  // Shared per-light BRDF terms -- one lambda, called identically from
  // both loops below, matching pbr_direct_lit.slang's own duplication
  // of this same block per light kind (never factored into a shared
  // Slang function either, D-1's own pseudocode shape).
  const auto accumulateLight = [&](const Vec3& L, const Vec3& radiance) {
    const float NdotL = std::max(dot(N, L), 0.0f);
    if (NdotL <= 0.0f) return;  // branch, not a trailing multiply -- D/G/F can independently produce NaN

    const float NdotV = std::max(dot(N, V), kMinDot);
    const Vec3 H = normalize(vecAdd(L, V), length(vecAdd(L, V)));
    const float NdotH = std::max(dot(N, H), 0.0f);
    const float VdotH = std::max(dot(V, H), 0.0f);

    const float D = (alpha * alpha) / (kPi * std::pow(NdotH * NdotH * (alpha * alpha - 1.0f) + 1.0f, 2.0f));

    // Karis's own DIRECT-LIGHTING remap, using roughness directly --
    // never alpha (alpha/2 is his IBL remap, not used here).
    const float k = (roughness + 1.0f) * (roughness + 1.0f) / 8.0f;
    const float G1V = NdotV / (NdotV * (1.0f - k) + k);
    const float G1L = NdotL / (NdotL * (1.0f - k) + k);
    const float G = G1V * G1L;

    const Vec3 F = vecAdd(F0, vecScale(vecSub(Vec3{1.0f, 1.0f, 1.0f}, F0), std::pow(1.0f - VdotH, 5.0f)));

    const float specularScalar = (D * G) / std::max(4.0f * NdotV * NdotL, kMinDot);
    const Vec3 specular = vecScale(F, specularScalar);
    const Vec3 kD = vecScale(vecSub(Vec3{1.0f, 1.0f, 1.0f}, F), 1.0f - metallic);

    const Vec3 diffuseTerm = vecScale(vecMul(kD, diffuseColor), 1.0f / kPi);
    const Vec3 lightContribution = vecScale(vecMul(vecAdd(diffuseTerm, specular), radiance), NdotL);
    accumulated = vecAdd(accumulated, lightContribution);
  };

  for (std::uint32_t i = 0; i < lighting.directionalLightCount; ++i) {
    const FrameLightingData::DirectionalLightGpu& dl = lighting.directionalLights[i];
    const Vec3 L{-dl.direction[0], -dl.direction[1], -dl.direction[2]};
    const Vec3 radiance = vecScale(Vec3{dl.color[0], dl.color[1], dl.color[2]}, dl.intensity);
    accumulateLight(L, radiance);
  }

  for (std::uint32_t j = 0; j < lighting.pointLightCount; ++j) {
    // Plan 0061 Stage 2 (ADR-0122 D3): the cluster's mask, walked in ascending index.
    if (((pointLightMask >> j) & 1u) == 0) continue;
    const FrameLightingData::PointLightGpu& pl = lighting.pointLights[j];
    const Vec3 toLight{pl.position[0] - worldPosition.x, pl.position[1] - worldPosition.y,
                        pl.position[2] - worldPosition.z};
    const float dist = std::max(length(toLight), kPointLightDistanceEpsilon);
    const Vec3 L = normalize(toLight, dist);
    const float atten = std::clamp(1.0f - dist / pl.range, 0.0f, 1.0f);
    const Vec3 radiance = vecScale(Vec3{pl.color[0], pl.color[1], pl.color[2]}, pl.intensity * atten);
    // Plan 0061 M3 (ADR-0121 D1): the shaders' atten > 0 rejection; accumulateLight's own
    // NdotL <= 0 return is the other half of their predicate.
    if (atten > 0.0f) accumulateLight(L, radiance);
  }

  return accumulated;
}

// Plan 0061 Stage 2 (ADR-0122 D1, D4): the cluster masks.
namespace {

struct ClusterFrame {
  Vec3 eye, right, up, back;   // camera basis, from the view matrix's rows
  float sx = 0.0f, sy = 0.0f;  // ndc.x = sx * vx / depth, ndc.y = sy * vy / depth (sy < 0: y flipped)
  float zNear = 0.0f, zFar = 0.0f;
  std::array<float, kClusterGridZ + 1> sliceBound{};  // slice k spans [sliceBound[k], sliceBound[k + 1]]
};

ClusterFrame clusterFrameOf(const CameraMatrices& camera, ClusterLightData& data) {
  const Mat4& v = camera.view;
  const Mat4& p = camera.projection;
  ClusterFrame f;
  f.right = {v[0], v[4], v[8]};
  f.up = {v[1], v[5], v[9]};
  f.back = {v[2], v[6], v[10]};
  f.eye = {-(v[12] * f.right.x + v[13] * f.up.x + v[14] * f.back.x),
           -(v[12] * f.right.y + v[13] * f.up.y + v[14] * f.back.y),
           -(v[12] * f.right.z + v[13] * f.up.z + v[14] * f.back.z)};
  f.sx = p[0];
  f.sy = p[5];
  // perspectiveMatrix(): p[10] = far / (near - far), p[14] = near * far / (near - far).
  f.zNear = p[14] / p[10];
  f.zFar = p[14] / (p[10] + 1.0f);
  const float z1 = kClusterNearSliceFarZ;
  const float logScale = static_cast<float>(kClusterGridZ - 1) / std::log(f.zFar / z1);
  data.slicing[0] = f.zNear;
  data.slicing[1] = z1;
  data.slicing[2] = f.zFar;
  data.slicing[3] = logScale;
  // The shader's slice function, z = d < z1 ? 0 : clamp(1 + floor(ln(d / z1) * logScale), 1, Cz - 1), gives
  // slice k >= 1 the depths [z1 * e^((k - 1) / logScale), z1 * e^(k / logScale)); the outer ends widen by 1e-3
  // so the first and last slices hold every fragment that survives clipping.
  f.sliceBound[0] = std::min(f.zNear, z1) * (1.0f - 1e-3f);
  for (std::uint32_t k = 1; k < kClusterGridZ; ++k) {
    f.sliceBound[k] = z1 * std::exp(static_cast<float>(k - 1) / logScale);
  }
  f.sliceBound[kClusterGridZ] = std::max(f.zFar, z1) * (1.0f + 1e-3f);
  return f;
}

// Tile index of an ndc coordinate, clamped into [0, count - 1].
std::uint32_t tileOf(float ndc, std::uint32_t count) {
  const float t = std::floor((ndc * 0.5f + 0.5f) * static_cast<float>(count));
  return static_cast<std::uint32_t>(std::clamp(t, 0.0f, static_cast<float>(count - 1)));
}

void setMaskBit(ClusterLightData& data, std::uint32_t cluster, std::uint32_t light) {
  data.masks[2 * cluster + (light >> 5)] |= 1u << (light & 31u);
}

}  // namespace

ClusterLightData buildClusterLightData(const FrameLightingData& lighting, const CameraMatrices& camera) {
  ClusterLightData data;
  const ClusterFrame f = clusterFrameOf(camera, data);
  if (lighting.pointLightCount == 0) return data;

  // The tile boundaries' half-spaces. A cluster lies in ndc.x >= L, i.e. sx * vx - L * depth >= 0 for depth > 0
  // (a plane through the eye); likewise for y with sy. The planes' unit-normal scale is 1 / sqrt(k^2 + L^2).
  std::array<float, kClusterGridX + 1> boundX{}, scaleX{};
  std::array<float, kClusterGridY + 1> boundY{}, scaleY{};
  for (std::uint32_t i = 0; i <= kClusterGridX; ++i) {
    boundX[i] = -1.0f + 2.0f * static_cast<float>(i) / static_cast<float>(kClusterGridX);
    scaleX[i] = 1.0f / std::sqrt(f.sx * f.sx + boundX[i] * boundX[i]);
  }
  for (std::uint32_t i = 0; i <= kClusterGridY; ++i) {
    boundY[i] = -1.0f + 2.0f * static_cast<float>(i) / static_cast<float>(kClusterGridY);
    scaleY[i] = 1.0f / std::sqrt(f.sy * f.sy + boundY[i] * boundY[i]);
  }

  // A slice's screen bounds that lie wholly outside the viewport by more than this contribute no cluster.
  constexpr float kNdcSlack = 1e-3f;
  for (std::uint32_t j = 0; j < lighting.pointLightCount; ++j) {
    const auto& pl = lighting.pointLights[j];
    if (pl.intensity == 0.0f) continue;
    const float radius = pl.range * (1.0f + 1e-3f) + 0.01f;  // ADR-0122 D4
    const Vec3 rel{pl.position[0] - f.eye.x, pl.position[1] - f.eye.y, pl.position[2] - f.eye.z};
    const float vx = dot(rel, f.right);
    const float vy = dot(rel, f.up);
    const float depth = -dot(rel, f.back);
    const float dNear = depth - radius;
    const float dFar = depth + radius;
    if (dFar < f.sliceBound[0] || dNear > f.sliceBound[kClusterGridZ]) continue;

    // Tile columns and rows the sphere can reach: it must meet both bounding half-spaces of the tile (a
    // necessary condition for meeting the cluster, so conservative).
    std::array<bool, kClusterGridX> columnReached{};
    std::array<bool, kClusterGridY> rowReached{};
    float previous = (f.sx * vx - boundX[0] * depth) * scaleX[0];
    for (std::uint32_t x = 0; x < kClusterGridX; ++x) {
      const float next = (f.sx * vx - boundX[x + 1] * depth) * scaleX[x + 1];
      columnReached[x] = previous >= -radius && next <= radius;
      previous = next;
    }
    previous = (f.sy * vy - boundY[0] * depth) * scaleY[0];
    for (std::uint32_t y = 0; y < kClusterGridY; ++y) {
      const float next = (f.sy * vy - boundY[y + 1] * depth) * scaleY[y + 1];
      rowReached[y] = previous >= -radius && next <= radius;
      previous = next;
    }

    // Candidate slices: every slice whose depth range meets [dNear, dFar].
    std::uint32_t zMin = 0;
    while (zMin + 1 < kClusterGridZ && f.sliceBound[zMin + 1] < dNear) ++zMin;
    std::uint32_t zMax = zMin;
    while (zMax + 1 < kClusterGridZ && f.sliceBound[zMax + 1] <= dFar) ++zMax;

    for (std::uint32_t z = zMin; z <= zMax; ++z) {
      // The part of the sphere inside slice z lies in the box [vx +- r] x [vy +- r] x [a, b]; its screen bounds
      // are that box's extreme ratios. a >= sliceBound[0] > 0, so the ratios are always defined.
      const float a = std::max(f.sliceBound[z], dNear);
      const float b = std::min(f.sliceBound[z + 1], dFar);
      const float xs[4] = {f.sx * (vx - radius) / a, f.sx * (vx - radius) / b, f.sx * (vx + radius) / a,
                           f.sx * (vx + radius) / b};
      const float ys[4] = {f.sy * (vy - radius) / a, f.sy * (vy - radius) / b, f.sy * (vy + radius) / a,
                           f.sy * (vy + radius) / b};
      const float xLo = std::min(std::min(xs[0], xs[1]), std::min(xs[2], xs[3]));
      const float xHi = std::max(std::max(xs[0], xs[1]), std::max(xs[2], xs[3]));
      const float yLo = std::min(std::min(ys[0], ys[1]), std::min(ys[2], ys[3]));
      const float yHi = std::max(std::max(ys[0], ys[1]), std::max(ys[2], ys[3]));
      if (xHi < -1.0f - kNdcSlack || xLo > 1.0f + kNdcSlack || yHi < -1.0f - kNdcSlack || yLo > 1.0f + kNdcSlack) {
        continue;
      }
      const std::uint32_t xMin = tileOf(xLo, kClusterGridX), xMax = tileOf(xHi, kClusterGridX);
      const std::uint32_t yMin = tileOf(yLo, kClusterGridY), yMax = tileOf(yHi, kClusterGridY);
      for (std::uint32_t y = yMin; y <= yMax; ++y) {
        if (!rowReached[y]) continue;
        for (std::uint32_t x = xMin; x <= xMax; ++x) {
          if (columnReached[x]) setMaskBit(data, x + kClusterGridX * (y + kClusterGridY * z), j);
        }
      }
    }
  }
  return data;
}

ClusterLightData allLightsClusterLightData(const FrameLightingData& lighting, const CameraMatrices& camera) {
  ClusterLightData data;
  (void)clusterFrameOf(camera, data);
  const std::uint32_t count = std::min(lighting.pointLightCount, kMaxPointLights);
  const std::uint64_t all = count >= 64 ? ~std::uint64_t{0} : ((std::uint64_t{1} << count) - 1);
  for (std::uint32_t c = 0; c < kClusterCount; ++c) {
    data.masks[2 * c] = static_cast<std::uint32_t>(all);
    data.masks[2 * c + 1] = static_cast<std::uint32_t>(all >> 32);
  }
  return data;
}

namespace {

// Node order (Plan 0051 P3): a fresh baked world's index() is node order, and
// an entity created later sorts after every scene entity.
template <typename Input>
[[nodiscard]] std::vector<Input> inNodeOrder(std::vector<std::pair<atlantis::world::ecs::EntityId, Input>> collected) {
  std::stable_sort(collected.begin(), collected.end(),
                   [](const auto& lhs, const auto& rhs) { return lhs.first.index() < rhs.first.index(); });
  std::vector<Input> ordered;
  ordered.reserve(collected.size());
  for (auto& [entity, input] : collected) ordered.push_back(std::move(input));
  return ordered;
}

}  // namespace

std::optional<ActiveCameraInput> collectActiveCamera(const atlantis::world::BakedScene& scene) {
  if (!scene.activeCamera.has_value() || !scene.world.isValid(*scene.activeCamera)) return std::nullopt;
  const auto camera = scene.world.get<atlantis::world::Camera>(*scene.activeCamera);
  const auto worldMatrix = scene.world.get<atlantis::world::WorldMatrix>(*scene.activeCamera);
  ATLANTIS_CHECK_MSG(camera.isOk() && worldMatrix.isOk(),
                      "collectActiveCamera(): the active camera entity has no Camera or WorldMatrix");
  return ActiveCameraInput{camera.value(), atlantis::world::toColumnMajor(worldMatrix.value())};
}

std::vector<LightExtractionInput> collectLights(
    atlantis::world::BakedScene& scene, std::optional<atlantis::world::ecs::EntityId> localShadowLight,
    const std::function<bool(atlantis::world::ecs::EntityId)>& activeFilter) {
  std::vector<std::pair<atlantis::world::ecs::EntityId, LightExtractionInput>> collected;
  scene.world.query<const atlantis::world::Light, const atlantis::world::WorldMatrix>(
      [&collected, localShadowLight, &activeFilter](atlantis::world::ecs::EntityId id,
                                                    const atlantis::world::Light& light,
                                                    const atlantis::world::WorldMatrix& worldMatrix) {
        if (activeFilter && !activeFilter(id)) return;
        collected.push_back({id, LightExtractionInput{light, atlantis::world::toColumnMajor(worldMatrix),
                                                      id == localShadowLight}});
      });
  return inNodeOrder(std::move(collected));
}

std::vector<RenderableExtractionInput> collectRenderables(atlantis::world::BakedScene& scene) {
  std::vector<std::pair<atlantis::world::ecs::EntityId, RenderableExtractionInput>> collected;
  scene.world.query<const atlantis::world::Renderable, const atlantis::world::WorldMatrix>(
      [&collected](atlantis::world::ecs::EntityId id, const atlantis::world::Renderable& renderable,
                   const atlantis::world::WorldMatrix& worldMatrix) {
        collected.push_back({id, RenderableExtractionInput{renderable, atlantis::world::toColumnMajor(worldMatrix), id}});
      });
  return inNodeOrder(std::move(collected));
}

std::vector<std::pair<atlantis::world::ecs::EntityId, RenderableExtractionInput>>
collectCaptureRenderableOccurrences(atlantis::world::BakedScene& scene) {
  std::vector<std::pair<atlantis::world::ecs::EntityId, RenderableExtractionInput>> collected;
  scene.world.query<const atlantis::world::Renderable, const atlantis::world::WorldMatrix>(
      [&collected](auto id, const auto& renderable, const auto& worldMatrix) {
        collected.emplace_back(id, RenderableExtractionInput{renderable, atlantis::world::toColumnMajor(worldMatrix), id});
      });
  std::stable_sort(collected.begin(), collected.end(),
                   [](const auto& lhs, const auto& rhs) { return lhs.first.index() < rhs.first.index(); });
  return collected;
}

std::vector<RenderableExtractionInput> collectVisibleRenderables(atlantis::world::BakedScene& scene,
    const std::function<bool(atlantis::world::ecs::EntityId)>& visible) {
  std::vector<std::pair<atlantis::world::ecs::EntityId, RenderableExtractionInput>> collected;
  scene.world.query<const atlantis::world::Renderable, const atlantis::world::WorldMatrix>(
      [&](atlantis::world::ecs::EntityId id, const atlantis::world::Renderable& renderable,
          const atlantis::world::WorldMatrix& worldMatrix) {
        if (visible(id)) collected.push_back({id, {renderable, atlantis::world::toColumnMajor(worldMatrix), id}});
      });
  return inNodeOrder(std::move(collected));
}

std::vector<atlantis::asset_system::AssetId> collectReferencedMaterialIds(
    std::span<const RenderableExtractionInput> renderables) {
  std::vector<atlantis::asset_system::AssetId> referenced;
  for (const RenderableExtractionInput& input : renderables) {
    if (const auto& materialAsset = input.renderable.materialAsset; materialAsset.has_value()) {
      if (std::find(referenced.begin(), referenced.end(), *materialAsset) == referenced.end()) {
        referenced.push_back(*materialAsset);
      }
    }
  }
  return referenced;
}

std::array<float, 36> computeProceduralSkyIrradianceSh(const SkyAtmosphereData& sky, const Vec3& sunDirToLight,
                                                       const std::array<float, 3>& sunColor, float sunIntensity,
                                                       bool hasSun) noexcept {
  // Mirrors shaders/common/procedural_sky.slang Rayleigh/Mie/Ground sky without the solar disk delta.
  constexpr int kSamples = 256;
  constexpr double kGoldenAngle = 2.39996322972865332;
  const float sunLen = length(sunDirToLight);
  const Vec3 toSun = (hasSun && sunLen > 1e-6f) ? normalize(sunDirToLight, sunLen) : Vec3{0.0f, 1.0f, 0.0f};
  const float sunScale = hasSun ? std::max(sunIntensity, 0.0f) : 0.0f;

  const float turbidity = std::clamp(sky.skyParams0[1], 1.0f, 10.0f);
  const float rayleighScale = std::max(sky.skyParams0[2], 0.0f);
  const float mieScale = std::max(sky.skyParams0[3], 0.0f);
  const float mieG = std::clamp(sky.skyParams1[0], 0.0f, 0.95f) * 0.65f;  // soften forward peak for diffuse L2 SH
  const float exposure = std::clamp(sky.skyParams1[3], 0.05f, 8.0f);
  const float sunElev = std::clamp(toSun.y, 0.0f, 1.0f);

  const float rayleighZenith[3] = {
      0.20f * std::max(sky.skyParams2[0], 0.0f) * rayleighScale,
      0.48f * std::max(sky.skyParams2[1], 0.0f) * rayleighScale,
      1.00f * std::max(sky.skyParams2[2], 0.0f) * rayleighScale,
  };
  const float turbMix = 0.45f + 0.55f * std::clamp(turbidity * 0.25f, 0.0f, 1.0f);
  const float horizonBase[3] = {
      std::max(sky.skyParams3[0], 0.0f) * turbMix,
      std::max(sky.skyParams3[1], 0.0f) * turbMix,
      std::max(sky.skyParams3[2], 0.0f) * turbMix,
  };
  const float groundScale = 0.25f + 0.75f * sunElev;
  const float groundCol[3] = {
      std::max(sky.skyParams4[0], 0.0f) * groundScale,
      std::max(sky.skyParams4[1], 0.0f) * groundScale,
      std::max(sky.skyParams4[2], 0.0f) * groundScale,
  };
  const float cloudBlend = std::clamp(sky.cloudParams0[0], 0.0f, 1.0f) * std::clamp(sky.skyParams3[3], 0.0f, 1.0f);
  const float blendWidth = std::max(sky.skyParams2[3], 0.02f);

  std::array<std::array<double, 3>, 9> sums{};
  for (int i = 0; i < kSamples; ++i) {
    const double y = 1.0 - (2.0 * (static_cast<double>(i) + 0.5)) / static_cast<double>(kSamples);
    const double r = std::sqrt(std::max(0.0, 1.0 - y * y));
    const double phi = static_cast<double>(i) * kGoldenAngle;
    const float dx = static_cast<float>(r * std::cos(phi));
    const float dy = static_cast<float>(y);
    const float dz = static_cast<float>(r * std::sin(phi));

    const float muY = std::max(dy, 0.0f);
    const float airmass = 1.0f / (muY + 0.15f * std::pow(std::max(muY + 0.06f, 0.01f), 0.72f));
    const float horizonMix = 1.0f - std::exp(-airmass * 0.185f * turbidity);
    const float cosSun = dx * toSun.x + dy * toSun.y + dz * toSun.z;
    const float duskWarmth = (1.0f - sunElev) * (1.0f - sunElev) * std::clamp(cosSun * 0.5f + 0.5f, 0.0f, 1.0f);

    float rgb[3];
    for (int c = 0; c < 3; ++c) {
      const float warmCol = horizonBase[c] * std::max(sunColor[c], 0.2f) * 1.35f;
      const float hCol = horizonBase[c] + (warmCol - horizonBase[c]) * (duskWarmth * 0.65f);
      rgb[c] = rayleighZenith[c] + (hCol - rayleighZenith[c]) * horizonMix;
      if (dy < 0.0f) {
        const float t = std::clamp((-dy) / blendWidth, 0.0f, 1.0f);
        const float gMix = t * t * (3.0f - 2.0f * t);
        rgb[c] = hCol + (groundCol[c] - hCol) * gMix;
      }
    }
    if (dy >= 0.0f && sunScale > 0.0f && mieScale > 0.0f) {
      const float g2 = mieG * mieG;
      const float denom = std::max(1.0f + g2 - 2.0f * mieG * cosSun, 1e-3f);
      const float phase = (1.0f - g2) / (4.0f * kPi * denom * std::sqrt(denom));
      const float mieAir = 1.0f - std::exp(-airmass * 0.12f * turbidity);
      const float mieAmt = sunScale * 0.045f * mieScale * phase * (0.35f + 0.65f * mieAir);
      for (int c = 0; c < 3; ++c) rgb[c] += sunColor[c] * mieAmt;
    }
    if (dy > 0.012f && cloudBlend > 1e-4f) {
      const float t = std::clamp((dy - 0.012f) / (0.17f - 0.012f), 0.0f, 1.0f);
      const float distFade = t * t * (3.0f - 2.0f * t);
      const float alpha = std::clamp(cloudBlend * distFade * 0.65f, 0.0f, 1.0f);
      for (int c = 0; c < 3; ++c) {
        const float cloudAmb = rayleighZenith[c] * 0.55f + (horizonBase[c] * 0.72f - rayleighZenith[c] * 0.55f) * 0.65f;
        const float cloudLit = cloudAmb + sunColor[c] * (sunScale * 0.09f);
        rgb[c] = rgb[c] + (cloudLit - rgb[c]) * alpha;
      }
    }
    for (int c = 0; c < 3; ++c) rgb[c] = std::max(rgb[c] * exposure, 0.0f);

    // Basis order matches shaders/deferred_opaque_probe/diffuse_lighting.slang & environment_processing.cpp.
    const double basis[9] = {
        0.282095,
        0.488603 * dz,
        0.488603 * dy,
        0.488603 * dx,
        1.092548 * dx * dz,
        1.092548 * dz * dy,
        0.315392 * (3.0 * dy * dy - 1.0),
        1.092548 * dx * dy,
        0.546274 * (dx * dx - dz * dz),
    };
    for (int b = 0; b < 9; ++b) {
      for (int c = 0; c < 3; ++c) sums[b][c] += static_cast<double>(rgb[c]) * basis[b];
    }
  }

  std::array<float, 36> out{};
  const double solidAngleScale = (4.0 * static_cast<double>(kPi)) / static_cast<double>(kSamples);
  for (int b = 0; b < 9; ++b) {
    const double conv = (b == 0) ? static_cast<double>(kPi)
                                 : (b <= 3 ? (2.0 * static_cast<double>(kPi) / 3.0) : (static_cast<double>(kPi) / 4.0));
    for (int c = 0; c < 3; ++c) {
      out[static_cast<std::size_t>(b) * 4 + static_cast<std::size_t>(c)] =
          static_cast<float>(sums[b][c] * solidAngleScale * conv);
    }
    out[static_cast<std::size_t>(b) * 4 + 3] = 0.0f;
  }
  return out;
}

}  // namespace atlantis::runtime
