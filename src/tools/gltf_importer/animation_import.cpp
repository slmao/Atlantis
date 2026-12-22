#include "animation_import.h"

#include <cgltf.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <unordered_map>
#include <unordered_set>

namespace atlantis::gltf_importer::detail {

namespace {

using namespace atlantis::asset_system;
using Mat4 = std::array<float, 16>;

[[nodiscard]] bool isAccessorSafe(const cgltf_accessor& acc) noexcept {
  if (acc.is_sparse || acc.buffer_view == nullptr || acc.buffer_view->buffer == nullptr) return false;
  const cgltf_buffer_view* view = acc.buffer_view;
  if (view->offset > view->buffer->size || view->size > view->buffer->size - view->offset) return false;
  if (acc.count == 0) return true;
  const cgltf_size elem = cgltf_calc_size(acc.type, acc.component_type);
  const cgltf_size stride = acc.stride != 0 ? acc.stride : elem;
  if (elem == 0 || acc.offset > view->size) return false;
  const cgltf_size avail = view->size - acc.offset;
  return elem <= avail && (acc.count - 1) <= (avail - elem) / stride;
}

[[nodiscard]] std::string nodeLabel(const cgltf_data& data, const cgltf_node* node) {
  if (node == nullptr) return "";
  if (node->name != nullptr && node->name[0] != '\0') return std::string(node->name);
  return "node_" + std::to_string(static_cast<std::size_t>(node - data.nodes));
}

[[nodiscard]] std::string fullNodePath(const cgltf_data& data, const cgltf_node* node) {
  std::vector<std::string> parts;
  for (const cgltf_node* cur = node; cur != nullptr; cur = cur->parent) parts.push_back(nodeLabel(data, cur));
  std::reverse(parts.begin(), parts.end());
  std::string out;
  for (std::size_t i = 0; i < parts.size(); ++i) {
    if (i > 0) out.push_back('/');
    out += parts[i];
  }
  return out;
}

[[nodiscard]] Mat4 identityMat4() noexcept {
  return {1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f,
          0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f};
}

[[nodiscard]] Mat4 mulMat4(const Mat4& a, const Mat4& b) noexcept {
  Mat4 r{};
  for (int col = 0; col < 4; ++col) {
    for (int row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (int k = 0; k < 4; ++k) {
        sum += a[static_cast<std::size_t>(k * 4 + row)] * b[static_cast<std::size_t>(col * 4 + k)];
      }
      r[static_cast<std::size_t>(col * 4 + row)] = sum;
    }
  }
  return r;
}

[[nodiscard]] Mat4 nodeLocalMat4(const cgltf_node& node) noexcept {
  Mat4 m = identityMat4();
  cgltf_node_transform_local(&node, m.data());
  return m;
}

[[nodiscard]] bool isMat4Identity(const Mat4& m) noexcept {
  const Mat4 id = identityMat4();
  for (std::size_t i = 0; i < 16; ++i) {
    if (std::abs(m[i] - id[i]) > 1e-5f) return false;
  }
  return true;
}

// Decomposes an affine TRS column-major 4x4 matrix (rejects zero-scale, shear, or mirrored determinant).
[[nodiscard]] bool decomposeAffineTrs(const Mat4& m, std::array<float, 3>& outT,
                                      std::array<float, 4>& outR, std::array<float, 3>& outS) noexcept {
  for (float v : m) {
    if (!std::isfinite(v)) return false;
  }
  outT = {m[12], m[13], m[14]};
  const float sx = std::sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
  const float sy = std::sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
  const float sz = std::sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10]);
  if (sx <= 1e-7f || sy <= 1e-7f || sz <= 1e-7f) return false;

  const float r00 = m[0] / sx, r10 = m[1] / sx, r20 = m[2] / sx;
  const float r01 = m[4] / sy, r11 = m[5] / sy, r21 = m[6] / sy;
  const float r02 = m[8] / sz, r12 = m[9] / sz, r22 = m[10] / sz;

  // Reject mirrored transforms or non-orthogonal shear.
  const float det = r00 * (r11 * r22 - r12 * r21) - r01 * (r10 * r22 - r12 * r20) + r02 * (r10 * r21 - r11 * r20);
  if (det < 0.99f || det > 1.01f) return false;
  const float dot01 = r00 * r01 + r10 * r11 + r20 * r21;
  const float dot02 = r00 * r02 + r10 * r12 + r20 * r22;
  const float dot12 = r01 * r02 + r11 * r12 + r21 * r22;
  if (std::abs(dot01) > 1e-2f || std::abs(dot02) > 1e-2f || std::abs(dot12) > 1e-2f) return false;

  outS = {sx, sy, sz};
  const float trace = r00 + r11 + r22;
  float qx = 0.0f, qy = 0.0f, qz = 0.0f, qw = 1.0f;
  if (trace > 0.0f) {
    const float s = std::sqrt(trace + 1.0f) * 2.0f;
    qw = 0.25f * s;
    qx = (r21 - r12) / s;
    qy = (r02 - r20) / s;
    qz = (r10 - r01) / s;
  } else if (r00 > r11 && r00 > r22) {
    const float s = std::sqrt(1.0f + r00 - r11 - r22) * 2.0f;
    qw = (r21 - r12) / s;
    qx = 0.25f * s;
    qy = (r01 + r10) / s;
    qz = (r02 + r20) / s;
  } else if (r11 > r22) {
    const float s = std::sqrt(1.0f + r11 - r00 - r22) * 2.0f;
    qw = (r02 - r20) / s;
    qx = (r01 + r10) / s;
    qy = 0.25f * s;
    qz = (r12 + r21) / s;
  } else {
    const float s = std::sqrt(1.0f + r22 - r00 - r11) * 2.0f;
    qw = (r10 - r01) / s;
    qx = (r02 + r20) / s;
    qy = (r12 + r21) / s;
    qz = 0.25f * s;
  }
  const float qLen = std::sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
  if (qLen <= 1e-8f) return false;
  outR = {qx / qLen, qy / qLen, qz / qLen, qw / qLen};
  return true;
}

[[nodiscard]] std::unordered_set<const cgltf_node*> collectAnimatedNodes(const cgltf_data& data) {
  std::unordered_set<const cgltf_node*> animated;
  for (cgltf_size a = 0; a < data.animations_count; ++a) {
    for (cgltf_size c = 0; c < data.animations[a].channels_count; ++c) {
      if (data.animations[a].channels[c].target_node != nullptr) {
        animated.insert(data.animations[a].channels[c].target_node);
      }
    }
  }
  return animated;
}

[[nodiscard]] SkinJoint buildNormalizedJoint(
    const cgltf_data& data, const cgltf_node* node,
    const std::unordered_map<const cgltf_node*, std::int32_t>& nodeToJoint,
    const std::unordered_set<const cgltf_node*>& animatedNodes,
    std::vector<AnimationImportDiagnostic>* outDiagnostics) {
  SkinJoint joint;
  joint.name = nodeLabel(data, node);
  joint.parentIndex = -1;

  // Walk past static intermediate non-joint helper nodes to recover the nearest ancestor joint (Spec 0272 R3).
  std::vector<const cgltf_node*> helpers;
  for (const cgltf_node* cur = node->parent; cur != nullptr; cur = cur->parent) {
    if (const auto it = nodeToJoint.find(cur); it != nodeToJoint.end()) {
      joint.parentIndex = it->second;
      break;
    }
    helpers.push_back(cur);
  }

  if (helpers.empty()) {
    if (node->has_translation) {
      joint.bindTranslation = {node->translation[0], node->translation[1], node->translation[2]};
    }
    if (node->has_rotation) {
      joint.bindRotation = {node->rotation[0], node->rotation[1], node->rotation[2], node->rotation[3]};
    }
    if (node->has_scale) {
      joint.bindScale = {node->scale[0], node->scale[1], node->scale[2]};
    }
    if (node->has_matrix) {
      Mat4 m = nodeLocalMat4(*node);
      (void)decomposeAffineTrs(m, joint.bindTranslation, joint.bindRotation, joint.bindScale);
    }
    return joint;
  }

  std::reverse(helpers.begin(), helpers.end());
  Mat4 helperChain = identityMat4();
  for (const cgltf_node* h : helpers) {
    if (outDiagnostics != nullptr && animatedNodes.contains(h)) {
      outDiagnostics->push_back({
          .code = "AnimatedHelperNode",
          .severity = "warning",
          .nodePath = fullNodePath(data, h),
          .message = "Intermediate non-joint helper node '" + fullNodePath(data, h) + "' is animated.",
          .suggestion = "Bake helper motion into child joint channels or include the node in skin.joints.",
      });
    }
    helperChain = mulMat4(helperChain, nodeLocalMat4(*h));
  }

  const bool helperNonIdentity = !isMat4Identity(helperChain);
  const Mat4 combined = mulMat4(helperChain, nodeLocalMat4(*node));
  if (decomposeAffineTrs(combined, joint.bindTranslation, joint.bindRotation, joint.bindScale)) {
    if (outDiagnostics != nullptr && helperNonIdentity) {
      const bool isRootHelper = (joint.parentIndex < 0);
      outDiagnostics->push_back({
          .code = isRootHelper ? "NonIdentitySkeletonRoot" : "NormalizedHelperAncestor",
          .severity = "info",
          .nodePath = fullNodePath(data, node),
          .message = isRootHelper
                         ? ("Normalized non-identity ancestor transform above root joint '" + fullNodePath(data, node) + "'.")
                         : ("Collapsed static helper node(s) above joint '" + fullNodePath(data, node) + "' into parent joint."),
          .suggestion = isRootHelper ? "Freeze root transforms at identity in DCC for cleanest export." : "",
      });
    }
  } else {
    if (node->has_translation) {
      joint.bindTranslation = {node->translation[0], node->translation[1], node->translation[2]};
    }
    if (node->has_rotation) {
      joint.bindRotation = {node->rotation[0], node->rotation[1], node->rotation[2], node->rotation[3]};
    }
    if (node->has_scale) {
      joint.bindScale = {node->scale[0], node->scale[1], node->scale[2]};
    }
    if (outDiagnostics != nullptr) {
      outDiagnostics->push_back({
          .code = "NonNormalizableHelperNode",
          .severity = "warning",
          .nodePath = fullNodePath(data, node),
          .message = "Ancestor transform above '" + fullNodePath(data, node) + "' has shear/mirroring and cannot be folded into TRS.",
          .suggestion = "Apply/freeze scale and rotation on helper/root nodes in DCC before exporting.",
      });
    }
  }
  return joint;
}

[[nodiscard]] atlantis::Result<AnimationClipSet, GltfImportError> extractAnimationClipSetCore(
    const cgltf_data& data,
    const std::unordered_map<const cgltf_node*, std::uint32_t>& nodeToJoint,
    bool skinnedMode,
    const cgltf_mesh* filterMesh) {
  using R = atlantis::Result<AnimationClipSet, GltfImportError>;
  AnimationClipSet set;
  if (data.animations_count == 0) return R::Ok(std::move(set));

  std::unordered_map<const cgltf_node*, bool> meshTargetNodes;
  if (!skinnedMode && filterMesh != nullptr) {
    for (cgltf_size i = 0; i < data.nodes_count; ++i) {
      if (data.nodes[i].mesh != filterMesh) continue;
      for (const cgltf_node* cur = &data.nodes[i]; cur != nullptr; cur = cur->parent) {
        meshTargetNodes[cur] = true;
      }
    }
  }

  for (cgltf_size a = 0; a < data.animations_count; ++a) {
    const cgltf_animation& anim = data.animations[a];
    AnimationClip clip;
    clip.name = (anim.name != nullptr && anim.name[0] != '\0')
                    ? std::string(anim.name)
                    : ("clip_" + std::to_string(a));
    clip.durationSeconds = 0.0f;

    for (cgltf_size c = 0; c < anim.channels_count; ++c) {
      const cgltf_animation_channel& ch = anim.channels[c];
      if (ch.target_node == nullptr || ch.sampler == nullptr ||
          ch.sampler->input == nullptr || ch.sampler->output == nullptr) {
        continue;
      }
      AnimationProperty prop = AnimationProperty::Translation;
      std::size_t comps = 3;
      switch (ch.target_path) {
        case cgltf_animation_path_type_translation:
          prop = AnimationProperty::Translation;
          comps = 3;
          break;
        case cgltf_animation_path_type_rotation:
          prop = AnimationProperty::Rotation;
          comps = 4;
          break;
        case cgltf_animation_path_type_scale:
          prop = AnimationProperty::Scale;
          comps = 3;
          break;
        case cgltf_animation_path_type_weights:
        case cgltf_animation_path_type_invalid:
        case cgltf_animation_path_type_max_enum:
          continue;
      }
      AnimationInterpolation interp = AnimationInterpolation::Linear;
      switch (ch.sampler->interpolation) {
        case cgltf_interpolation_type_step: interp = AnimationInterpolation::Step; break;
        case cgltf_interpolation_type_linear: interp = AnimationInterpolation::Linear; break;
        case cgltf_interpolation_type_cubic_spline: interp = AnimationInterpolation::CubicSpline; break;
        case cgltf_interpolation_type_max_enum: return R::Err(GltfImportError::MalformedGltf);
      }

      const cgltf_accessor& inAcc = *ch.sampler->input;
      const cgltf_accessor& outAcc = *ch.sampler->output;
      if (!isAccessorSafe(inAcc) || !isAccessorSafe(outAcc) || inAcc.count == 0) {
        return R::Err(GltfImportError::OutOfRangeAccessor);
      }
      const std::size_t mult = (interp == AnimationInterpolation::CubicSpline) ? 3u : 1u;
      if (outAcc.count != inAcc.count * mult) return R::Err(GltfImportError::AttributeCountMismatch);

      AnimationChannel outCh;
      outCh.property = prop;
      outCh.interpolation = interp;
      if (const auto it = nodeToJoint.find(ch.target_node); it != nodeToJoint.end()) {
        outCh.targetKind = AnimationTargetKind::SkinJoint;
        outCh.targetJointIndex = it->second;
      } else if (skinnedMode) {
        continue;
      } else if (filterMesh != nullptr && !meshTargetNodes.contains(ch.target_node)) {
        continue;
      } else {
        outCh.targetKind = AnimationTargetKind::SceneNode;
        outCh.targetNodeName = nodeLabel(data, ch.target_node);
      }

      outCh.times.resize(inAcc.count);
      for (cgltf_size k = 0; k < inAcc.count; ++k) {
        float t = 0.0f;
        if (cgltf_accessor_read_float(&inAcc, k, &t, 1) != 1 || !std::isfinite(t) || t < 0.0f) {
          return R::Err(GltfImportError::MalformedGltf);
        }
        outCh.times[k] = t;
        if (t > clip.durationSeconds) clip.durationSeconds = t;
      }
      outCh.values.resize(outAcc.count * comps);
      for (cgltf_size k = 0; k < outAcc.count; ++k) {
        float buf[4]{0.0f, 0.0f, 0.0f, 0.0f};
        if (cgltf_accessor_read_float(&outAcc, k, buf, comps) != 1) {
          return R::Err(GltfImportError::OutOfRangeAccessor);
        }
        for (std::size_t j = 0; j < comps; ++j) {
          if (!std::isfinite(buf[j])) return R::Err(GltfImportError::NonFiniteVertex);
          outCh.values[k * comps + j] = buf[j];
        }
      }
      clip.channels.push_back(std::move(outCh));
    }
    if (!clip.channels.empty()) set.clips.push_back(std::move(clip));
  }
  return R::Ok(std::move(set));
}

}  // namespace

const cgltf_skin* findSkinForMesh(
    const cgltf_data& data, std::size_t meshIndex,
    std::vector<AnimationImportDiagnostic>* outDiagnostics) {
  if (meshIndex >= data.meshes_count) return nullptr;
  const cgltf_mesh* targetMesh = &data.meshes[meshIndex];
  const cgltf_skin* firstSkin = nullptr;
  std::string firstNodePath;
  std::unordered_set<const cgltf_skin*> distinctSkins;

  for (cgltf_size i = 0; i < data.nodes_count; ++i) {
    const cgltf_node& node = data.nodes[i];
    if (node.mesh == targetMesh && node.skin != nullptr) {
      if (firstSkin == nullptr) {
        firstSkin = node.skin;
        firstNodePath = fullNodePath(data, &node);
      }
      if (distinctSkins.insert(node.skin).second && distinctSkins.size() > 1 && outDiagnostics != nullptr) {
        outDiagnostics->push_back({
            .code = "MultiSkinSharedMesh",
            .severity = "warning",
            .nodePath = fullNodePath(data, &node),
            .message = "Mesh shared across multiple distinct skins (first on '" + firstNodePath +
                       "', another on '" + fullNodePath(data, &node) + "').",
            .suggestion = "Duplicate the mesh per skin in DCC or bind all parts to a single shared skin.",
        });
      }
    }
  }
  return firstSkin;
}

atlantis::Result<std::vector<SkinVertexInfluence>, GltfImportError> readPrimitiveSkinInfluences(
    const cgltf_primitive& primitive, std::size_t jointCount) {
  using R = atlantis::Result<std::vector<SkinVertexInfluence>, GltfImportError>;
  const cgltf_accessor* jointsAcc = nullptr;
  const cgltf_accessor* weightsAcc = nullptr;
  for (cgltf_size i = 0; i < primitive.attributes_count; ++i) {
    const cgltf_attribute& attr = primitive.attributes[i];
    if (attr.type == cgltf_attribute_type_joints && attr.index == 0) jointsAcc = attr.data;
    if (attr.type == cgltf_attribute_type_weights && attr.index == 0) weightsAcc = attr.data;
  }
  if (jointsAcc == nullptr || weightsAcc == nullptr) return R::Ok({});
  if (!isAccessorSafe(*jointsAcc) || !isAccessorSafe(*weightsAcc)) return R::Err(GltfImportError::OutOfRangeAccessor);
  if (jointsAcc->count != weightsAcc->count || jointsAcc->type != cgltf_type_vec4 ||
      weightsAcc->type != cgltf_type_vec4) {
    return R::Err(GltfImportError::AttributeCountMismatch);
  }

  std::vector<SkinVertexInfluence> out;
  out.reserve(static_cast<std::size_t>(jointsAcc->count));
  for (cgltf_size v = 0; v < jointsAcc->count; ++v) {
    cgltf_uint rawJoints[4]{0, 0, 0, 0};
    cgltf_float rawWeights[4]{0.0f, 0.0f, 0.0f, 0.0f};
    if (cgltf_accessor_read_uint(jointsAcc, v, rawJoints, 4) != 1 ||
        cgltf_accessor_read_float(weightsAcc, v, rawWeights, 4) != 1) {
      return R::Err(GltfImportError::OutOfRangeAccessor);
    }
    SkinVertexInfluence inf;
    float sum = 0.0f;
    for (int k = 0; k < 4; ++k) {
      if (rawJoints[k] >= jointCount) return R::Err(GltfImportError::OutOfRangeIndex);
      if (!std::isfinite(rawWeights[k]) || rawWeights[k] < 0.0f) return R::Err(GltfImportError::NonFiniteVertex);
      inf.joints[k] = static_cast<std::uint16_t>(rawJoints[k]);
      inf.weights[k] = rawWeights[k];
      sum += rawWeights[k];
    }
    if (sum <= 1e-6f) {
      inf.joints = {0, 0, 0, 0};
      inf.weights = {1.0f, 0.0f, 0.0f, 0.0f};
    } else {
      const float inv = 1.0f / sum;
      for (float& w : inf.weights) w *= inv;
    }
    out.push_back(inf);
  }
  return R::Ok(std::move(out));
}

atlantis::Result<SkinAssetData, GltfImportError> buildSkinAssetData(
    const cgltf_data& data, const cgltf_skin& skin, AssetId meshAssetId,
    std::vector<SkinVertexInfluence> influences,
    std::vector<AnimationImportDiagnostic>* outDiagnostics) {
  using R = atlantis::Result<SkinAssetData, GltfImportError>;
  if (skin.joints_count == 0 || skin.joints_count > kMaxSkinJoints || influences.empty()) {
    return R::Err(GltfImportError::MalformedGltf);
  }
  if (skin.inverse_bind_matrices != nullptr) {
    if (!isAccessorSafe(*skin.inverse_bind_matrices) ||
        skin.inverse_bind_matrices->type != cgltf_type_mat4 ||
        skin.inverse_bind_matrices->count < skin.joints_count) {
      return R::Err(GltfImportError::OutOfRangeAccessor);
    }
  }

  std::unordered_map<const cgltf_node*, std::int32_t> nodeToJoint;
  nodeToJoint.reserve(skin.joints_count);
  for (cgltf_size i = 0; i < skin.joints_count; ++i) {
    nodeToJoint[skin.joints[i]] = static_cast<std::int32_t>(i);
  }
  const auto animatedNodes = collectAnimatedNodes(data);

  SkinAssetData out;
  out.meshAssetId = meshAssetId;
  out.joints.resize(skin.joints_count);
  for (cgltf_size i = 0; i < skin.joints_count; ++i) {
    const cgltf_node* node = skin.joints[i];
    if (node == nullptr) return R::Err(GltfImportError::MalformedGltf);
    SkinJoint joint = buildNormalizedJoint(data, node, nodeToJoint, animatedNodes, outDiagnostics);
    if (skin.inverse_bind_matrices != nullptr) {
      float m[16]{};
      if (cgltf_accessor_read_float(skin.inverse_bind_matrices, i, m, 16) != 1) {
        return R::Err(GltfImportError::OutOfRangeAccessor);
      }
      for (int k = 0; k < 16; ++k) {
        if (!std::isfinite(m[k])) return R::Err(GltfImportError::InvalidNodeTransform);
        joint.inverseBindMatrix[k] = m[k];
      }
    } else {
      joint.inverseBindMatrix = identityMat4();
    }
    out.joints[i] = std::move(joint);
  }
  out.vertices = std::move(influences);
  return R::Ok(std::move(out));
}

atlantis::Result<AnimationClipSet, GltfImportError> extractAnimationClipSet(
    const cgltf_data& data, const cgltf_skin* skin, const cgltf_mesh* filterMesh) {
  std::unordered_map<const cgltf_node*, std::uint32_t> nodeToJoint;
  if (skin != nullptr) {
    for (cgltf_size i = 0; i < skin->joints_count; ++i) {
      nodeToJoint[skin->joints[i]] = static_cast<std::uint32_t>(i);
    }
  }
  return extractAnimationClipSetCore(data, nodeToJoint, skin != nullptr, filterMesh);
}

SkeletonDescriptor extractSkeletonForAnimationOnly(
    const cgltf_data& data, std::string skeletonId, std::vector<const cgltf_node*>& outJointNodes,
    std::vector<AnimationImportDiagnostic>* outDiagnostics) {
  outJointNodes.clear();
  if (data.skins_count > 0 && data.skins[0].joints_count > 0) {
    const cgltf_skin& skin = data.skins[0];
    outJointNodes.reserve(skin.joints_count);
    for (cgltf_size i = 0; i < skin.joints_count; ++i) {
      if (skin.joints[i] != nullptr) outJointNodes.push_back(skin.joints[i]);
    }
  } else {
    // Meshless animation-only glTF without skin: collect all non-mesh nodes in document order.
    outJointNodes.reserve(data.nodes_count);
    for (cgltf_size i = 0; i < data.nodes_count; ++i) {
      if (data.nodes[i].mesh == nullptr && data.nodes[i].camera == nullptr && data.nodes[i].light == nullptr) {
        outJointNodes.push_back(&data.nodes[i]);
      }
    }
  }

  std::unordered_map<const cgltf_node*, std::int32_t> nodeToJoint;
  nodeToJoint.reserve(outJointNodes.size());
  for (std::size_t i = 0; i < outJointNodes.size(); ++i) {
    nodeToJoint[outJointNodes[i]] = static_cast<std::int32_t>(i);
  }
  const auto animatedNodes = collectAnimatedNodes(data);

  std::vector<SkinJoint> joints;
  joints.reserve(outJointNodes.size());
  for (const cgltf_node* node : outJointNodes) {
    joints.push_back(buildNormalizedJoint(data, node, nodeToJoint, animatedNodes, outDiagnostics));
  }
  return buildSkeletonDescriptor(std::move(skeletonId), joints);
}

atlantis::Result<AnimationClipSet, GltfImportError> extractAnimationClipSetForNodes(
    const cgltf_data& data, const std::vector<const cgltf_node*>& jointNodes) {
  std::unordered_map<const cgltf_node*, std::uint32_t> nodeToJoint;
  nodeToJoint.reserve(jointNodes.size());
  for (std::size_t i = 0; i < jointNodes.size(); ++i) {
    nodeToJoint[jointNodes[i]] = static_cast<std::uint32_t>(i);
  }
  return extractAnimationClipSetCore(data, nodeToJoint, /*skinnedMode=*/true, nullptr);
}

std::vector<AnimationLibraryClip> buildLibraryClipEntries(
    std::string_view sourceGuid, std::string_view skeletonSignature,
    const AnimationClipSet& clipSet, bool isSkinned) {
  std::vector<AnimationLibraryClip> out;
  out.reserve(clipSet.clips.size());
  std::unordered_map<std::string, int> nameSeen;
  for (std::size_t i = 0; i < clipSet.clips.size(); ++i) {
    const AnimationClip& c = clipSet.clips[i];
    const int occ = nameSeen[c.name]++;
    std::string sourceKey = (occ == 0) ? c.name : (c.name + "#" + std::to_string(occ));
    AnimationLibraryClip entry;
    entry.sourceKey = sourceKey;
    entry.clipId = mintPersistentClipId(sourceGuid, sourceKey);
    entry.name = c.name;
    entry.durationSeconds = c.durationSeconds;
    entry.skeletonSignature = isSkinned ? std::string(skeletonSignature) : std::string();
    entry.loopDefault = true;
    entry.channelCount = static_cast<std::uint32_t>(c.channels.size());
    entry.targetKind = isSkinned ? "skinned" : "rigid";
    entry.sourceClipIndex = static_cast<std::uint32_t>(i);
    out.push_back(std::move(entry));
  }
  return out;
}

}  // namespace atlantis::gltf_importer::detail
