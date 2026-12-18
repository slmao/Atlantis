#include "animation_import.h"

#include <cgltf.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <unordered_map>

namespace atlantis::gltf_importer::detail {

namespace {

using namespace atlantis::asset_system;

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

[[nodiscard]] std::array<float, 16> identityMat4() noexcept {
  return {1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f,
          0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f};
}

}  // namespace

const cgltf_skin* findSkinForMesh(const cgltf_data& data, std::size_t meshIndex) noexcept {
  if (meshIndex >= data.meshes_count) return nullptr;
  const cgltf_mesh* targetMesh = &data.meshes[meshIndex];
  for (cgltf_size i = 0; i < data.nodes_count; ++i) {
    const cgltf_node& node = data.nodes[i];
    if (node.mesh == targetMesh && node.skin != nullptr) return node.skin;
  }
  return nullptr;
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
    std::vector<SkinVertexInfluence> influences) {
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

  SkinAssetData out;
  out.meshAssetId = meshAssetId;
  out.joints.resize(skin.joints_count);
  for (cgltf_size i = 0; i < skin.joints_count; ++i) {
    const cgltf_node* node = skin.joints[i];
    if (node == nullptr) return R::Err(GltfImportError::MalformedGltf);
    SkinJoint& joint = out.joints[i];
    joint.name = nodeLabel(data, node);
    joint.parentIndex = -1;
    if (node->parent != nullptr) {
      if (const auto it = nodeToJoint.find(node->parent); it != nodeToJoint.end()) joint.parentIndex = it->second;
    }
    if (node->has_translation) {
      joint.bindTranslation = {node->translation[0], node->translation[1], node->translation[2]};
    }
    if (node->has_rotation) {
      joint.bindRotation = {node->rotation[0], node->rotation[1], node->rotation[2], node->rotation[3]};
    }
    if (node->has_scale) {
      joint.bindScale = {node->scale[0], node->scale[1], node->scale[2]};
    }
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
  }
  out.vertices = std::move(influences);
  return R::Ok(std::move(out));
}

atlantis::Result<AnimationClipSet, GltfImportError> extractAnimationClipSet(
    const cgltf_data& data, const cgltf_skin* skin, const cgltf_mesh* filterMesh) {
  using R = atlantis::Result<AnimationClipSet, GltfImportError>;
  AnimationClipSet set;
  if (data.animations_count == 0) return R::Ok(std::move(set));

  std::unordered_map<const cgltf_node*, std::uint32_t> nodeToJoint;
  if (skin != nullptr) {
    for (cgltf_size i = 0; i < skin->joints_count; ++i) {
      nodeToJoint[skin->joints[i]] = static_cast<std::uint32_t>(i);
    }
  }
  std::unordered_map<const cgltf_node*, bool> meshTargetNodes;
  if (skin == nullptr && filterMesh != nullptr) {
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
        case cgltf_interpolation_type_step:
          interp = AnimationInterpolation::Step;
          break;
        case cgltf_interpolation_type_linear:
          interp = AnimationInterpolation::Linear;
          break;
        case cgltf_interpolation_type_cubic_spline:
          interp = AnimationInterpolation::CubicSpline;
          break;
        case cgltf_interpolation_type_max_enum:
          return R::Err(GltfImportError::MalformedGltf);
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
      } else if (skin != nullptr) {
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

}  // namespace atlantis::gltf_importer::detail
