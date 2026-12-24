#include <atlantis/asset_system/skeleton_library.h>

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <iomanip>
#include <sstream>
#include <unordered_map>
#include <unordered_set>

namespace atlantis::asset_system {

namespace {

constexpr std::uint64_t kFnvOffsetBasis = 0xcbf29ce484222325ull;
constexpr std::uint64_t kFnvPrime = 0x100000001b3ull;

void fnvAppend(std::uint64_t& h, std::string_view s) noexcept {
  for (char c : s) {
    h ^= static_cast<std::uint8_t>(c);
    h *= kFnvPrime;
  }
}

[[nodiscard]] std::string toHex16(std::uint64_t v) {
  char buf[17];
  std::snprintf(buf, sizeof(buf), "%016llx", static_cast<unsigned long long>(v));
  return std::string(buf, 16);
}

[[nodiscard]] std::array<float, 4> canonicalQuat(std::array<float, 4> q) noexcept {
  const float len = std::sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
  if (len <= 1e-8f || !std::isfinite(len)) return {0.0f, 0.0f, 0.0f, 1.0f};
  const float inv = 1.0f / len;
  for (float& c : q) c *= inv;
  for (float c : q) {
    if (std::abs(c) > 1e-6f) {
      if (c < 0.0f) {
        for (float& x : q) x = -x;
      }
      break;
    }
  }
  return q;
}

[[nodiscard]] long long quantizeMilli(float v) noexcept {
  if (!std::isfinite(v) || std::abs(v) < 0.0005f) return 0;
  return std::llround(static_cast<double>(v) * 1000.0);
}

[[nodiscard]] std::string parentPathOf(std::string_view path) {
  const std::size_t slash = path.rfind('/');
  return slash == std::string_view::npos ? std::string() : std::string(path.substr(0, slash));
}

void assignCanonicalPaths(std::vector<SkeletonBone>& bones) {
  const std::size_t n = bones.size();
  std::vector<std::uint8_t> done(n, 0);
  std::unordered_map<std::string, int> pathCounts;

  auto resolve = [&](auto&& self, std::size_t i) -> void {
    if (done[i]) return;
    done[i] = 1;
    std::string base = bones[i].name.empty() ? ("joint_" + std::to_string(i)) : bones[i].name;
    const std::int32_t p = bones[i].parentIndex;
    std::string raw;
    if (p >= 0 && static_cast<std::size_t>(p) < n && static_cast<std::size_t>(p) != i) {
      self(self, static_cast<std::size_t>(p));
      raw = bones[static_cast<std::size_t>(p)].path + "/" + base;
    } else {
      raw = base;
    }
    const int count = pathCounts[raw]++;
    bones[i].path = (count == 0) ? raw : (raw + "#" + std::to_string(count));
  };
  for (std::size_t i = 0; i < n; ++i) resolve(resolve, i);
}

[[nodiscard]] bool bindPosesCompatible(const SkeletonBone& a, const SkeletonBone& b) noexcept {
  for (int k = 0; k < 3; ++k) {
    if (std::abs(a.bindTranslation[k] - b.bindTranslation[k]) > kSkeletonBindTranslationTolerance) return false;
    if (std::abs(a.bindScale[k] - b.bindScale[k]) > kSkeletonBindScaleTolerance) return false;
  }
  const auto qa = canonicalQuat(a.bindRotation);
  const auto qb = canonicalQuat(b.bindRotation);
  const float dot = std::abs(qa[0] * qb[0] + qa[1] * qb[1] + qa[2] * qb[2] + qa[3] * qb[3]);
  return dot >= kSkeletonBindRotationDotMin;
}

void appendJsonString(std::string& out, std::string_view s) {
  out.push_back('"');
  for (unsigned char c : s) {
    switch (c) {
      case '"': out += "\\\""; break;
      case '\\': out += "\\\\"; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (c < 0x20u) {
          char esc[8];
          std::snprintf(esc, sizeof(esc), "\\u%04x", static_cast<unsigned>(c));
          out += esc;
        } else {
          out.push_back(static_cast<char>(c));
        }
        break;
    }
  }
  out.push_back('"');
}

void appendJsonFloat(std::string& out, float v) {
  if (!std::isfinite(v)) {
    out += "0";
    return;
  }
  std::ostringstream oss;
  oss << std::setprecision(7) << (std::abs(v) == 0.0f ? 0.0f : v);
  out += oss.str();
}

// Minimal strict JSON cursor for atlantis.anim_library/1 (keeps AssetSystem dependency-free per ADR-0043).
class JsonCursor {
 public:
  explicit JsonCursor(std::string_view text) : text_(text) {}

  void skipWs() noexcept {
    while (pos_ < text_.size() && (text_[pos_] == ' ' || text_[pos_] == '\t' || text_[pos_] == '\r' || text_[pos_] == '\n')) {
      ++pos_;
    }
  }

  bool consume(char ch) noexcept {
    skipWs();
    if (pos_ < text_.size() && text_[pos_] == ch) {
      ++pos_;
      return true;
    }
    return false;
  }

  bool peek(char ch) noexcept {
    skipWs();
    return pos_ < text_.size() && text_[pos_] == ch;
  }

  bool readString(std::string& out) {
    skipWs();
    if (pos_ >= text_.size() || text_[pos_] != '"') return false;
    ++pos_;
    out.clear();
    while (pos_ < text_.size()) {
      const char c = text_[pos_++];
      if (c == '"') return true;
      if (c == '\\') {
        if (pos_ >= text_.size()) return false;
        const char e = text_[pos_++];
        switch (e) {
          case '"': out.push_back('"'); break;
          case '\\': out.push_back('\\'); break;
          case '/': out.push_back('/'); break;
          case 'b': out.push_back('\b'); break;
          case 'f': out.push_back('\f'); break;
          case 'n': out.push_back('\n'); break;
          case 'r': out.push_back('\r'); break;
          case 't': out.push_back('\t'); break;
          case 'u': {
            if (pos_ + 4 > text_.size()) return false;
            unsigned code = 0;
            for (int k = 0; k < 4; ++k) {
              const char h = text_[pos_++];
              code <<= 4;
              if (h >= '0' && h <= '9') code |= static_cast<unsigned>(h - '0');
              else if (h >= 'a' && h <= 'f') code |= static_cast<unsigned>(h - 'a' + 10);
              else if (h >= 'A' && h <= 'F') code |= static_cast<unsigned>(h - 'A' + 10);
              else return false;
            }
            out.push_back(static_cast<char>(code & 0x7Fu));
            break;
          }
          default: return false;
        }
      } else {
        out.push_back(c);
      }
    }
    return false;
  }

  bool readBool(bool& out) noexcept {
    skipWs();
    if (text_.substr(pos_, 4) == "true") {
      pos_ += 4;
      out = true;
      return true;
    }
    if (text_.substr(pos_, 5) == "false") {
      pos_ += 5;
      out = false;
      return true;
    }
    return false;
  }

  bool readNumberToken(std::string& token) {
    skipWs();
    const std::size_t start = pos_;
    if (pos_ < text_.size() && text_[pos_] == '-') ++pos_;
    while (pos_ < text_.size() &&
           ((text_[pos_] >= '0' && text_[pos_] <= '9') || text_[pos_] == '.' ||
            text_[pos_] == 'e' || text_[pos_] == 'E' || text_[pos_] == '+' || text_[pos_] == '-')) {
      ++pos_;
    }
    if (pos_ == start) return false;
    token = std::string(text_.substr(start, pos_ - start));
    return true;
  }

  bool readFloat(float& out) {
    std::string tok;
    if (!readNumberToken(tok)) return false;
    char* end = nullptr;
    const float v = std::strtof(tok.c_str(), &end);
    if (end == tok.c_str() || *end != '\0' || !std::isfinite(v)) return false;
    out = v;
    return true;
  }

  bool readI32(std::int32_t& out) {
    std::string tok;
    if (!readNumberToken(tok)) return false;
    char* end = nullptr;
    const long v = std::strtol(tok.c_str(), &end, 10);
    if (end == tok.c_str() || *end != '\0') return false;
    out = static_cast<std::int32_t>(v);
    return true;
  }

  bool readU32(std::uint32_t& out) {
    std::string tok;
    if (!readNumberToken(tok)) return false;
    char* end = nullptr;
    const unsigned long v = std::strtoul(tok.c_str(), &end, 10);
    if (end == tok.c_str() || *end != '\0') return false;
    out = static_cast<std::uint32_t>(v);
    return true;
  }

  bool skipValue() {
    skipWs();
    if (pos_ >= text_.size()) return false;
    const char c = text_[pos_];
    if (c == '"') {
      std::string dummy;
      return readString(dummy);
    }
    if (c == '{') {
      ++pos_;
      if (consume('}')) return true;
      while (true) {
        std::string key;
        if (!readString(key) || !consume(':') || !skipValue()) return false;
        if (consume('}')) return true;
        if (!consume(',')) return false;
      }
    }
    if (c == '[') {
      ++pos_;
      if (consume(']')) return true;
      while (true) {
        if (!skipValue()) return false;
        if (consume(']')) return true;
        if (!consume(',')) return false;
      }
    }
    if (text_.substr(pos_, 4) == "null") { pos_ += 4; return true; }
    bool b = false;
    if (readBool(b)) return true;
    std::string num;
    return readNumberToken(num);
  }

  template <std::size_t N>
  bool readFloatArray(std::array<float, N>& out) {
    if (!consume('[')) return false;
    for (std::size_t i = 0; i < N; ++i) {
      if (i > 0 && !consume(',')) return false;
      if (!readFloat(out[i])) return false;
    }
    return consume(']');
  }

 private:
  std::string_view text_;
  std::size_t pos_ = 0;
};

[[nodiscard]] std::string_view reimportStatusName(ClipReimportStatus st) noexcept {
  switch (st) {
    case ClipReimportStatus::Matched: return "matched";
    case ClipReimportStatus::Reordered: return "reordered";
    case ClipReimportStatus::Added: return "added";
    case ClipReimportStatus::Missing: return "missing";
    case ClipReimportStatus::Ambiguous: return "ambiguous";
    case ClipReimportStatus::IncompatibleSkeleton: return "incompatibleSkeleton";
  }
  return "matched";
}

}  // namespace

SkeletonDescriptor buildSkeletonDescriptor(std::string skeletonId, std::span<const SkinJoint> joints) {
  SkeletonDescriptor desc;
  desc.skeletonId = std::move(skeletonId);
  desc.bones.reserve(joints.size());
  for (const SkinJoint& j : joints) {
    SkeletonBone b;
    b.name = j.name;
    b.parentIndex = j.parentIndex;
    b.bindTranslation = j.bindTranslation;
    b.bindRotation = canonicalQuat(j.bindRotation);
    b.bindScale = j.bindScale;
    desc.bones.push_back(std::move(b));
  }
  assignCanonicalPaths(desc.bones);
  desc.signature = computeSkeletonSignature(desc.bones);
  return desc;
}

std::string computeSkeletonSignature(std::span<const SkeletonBone> bones) {
  if (bones.empty()) return {};
  std::vector<SkeletonBone> copy(bones.begin(), bones.end());
  bool anyEmptyPath = false;
  for (const SkeletonBone& b : copy) {
    if (b.path.empty()) { anyEmptyPath = true; break; }
  }
  if (anyEmptyPath) assignCanonicalPaths(copy);

  std::vector<std::string> lines;
  lines.reserve(copy.size());
  for (const SkeletonBone& b : copy) {
    const auto q = canonicalQuat(b.bindRotation);
    const std::string pPath = (b.parentIndex >= 0 && static_cast<std::size_t>(b.parentIndex) < copy.size())
                                  ? copy[static_cast<std::size_t>(b.parentIndex)].path
                                  : parentPathOf(b.path);
    char buf[192];
    std::snprintf(buf, sizeof(buf), "|%lld,%lld,%lld|%lld,%lld,%lld,%lld|%lld,%lld,%lld",
                  quantizeMilli(b.bindTranslation[0]), quantizeMilli(b.bindTranslation[1]),
                  quantizeMilli(b.bindTranslation[2]), quantizeMilli(q[0]), quantizeMilli(q[1]),
                  quantizeMilli(q[2]), quantizeMilli(q[3]), quantizeMilli(b.bindScale[0]),
                  quantizeMilli(b.bindScale[1]), quantizeMilli(b.bindScale[2]));
    lines.push_back(b.path + "|" + pPath + buf);
  }
  std::sort(lines.begin(), lines.end());

  std::uint64_t h = kFnvOffsetBasis;
  fnvAppend(h, "atlantis.skel/1\n");
  for (const std::string& line : lines) {
    fnvAppend(h, line);
    fnvAppend(h, "\n");
  }
  return "skel_" + toHex16(h);
}

std::string mintPersistentClipId(std::string_view sourceGuid, std::string_view sourceKey) {
  std::uint64_t h = kFnvOffsetBasis;
  fnvAppend(h, "atlantis.clip/1\n");
  fnvAppend(h, sourceGuid);
  fnvAppend(h, "\n");
  fnvAppend(h, sourceKey);
  fnvAppend(h, "\n");
  return "clip_" + toHex16(h);
}

SkeletonRemapTable computeSkeletonRemap(const SkeletonDescriptor& source, const SkeletonDescriptor& target) {
  SkeletonRemapTable out;
  if (source.bones.empty() || target.bones.empty()) {
    out.diagnostics.push_back({SkeletonRemapStatus::EmptySkeleton, "", "Source or target skeleton has zero bones."});
    return out;
  }

  out.sourceToTarget.assign(source.bones.size(), -1);
  out.targetToSource.assign(target.bones.size(), -1);
  std::vector<bool> targetSeen(target.bones.size(), false);

  std::unordered_map<std::string, std::size_t> targetByPath;
  targetByPath.reserve(target.bones.size());
  for (std::size_t t = 0; t < target.bones.size(); ++t) targetByPath[target.bones[t].path] = t;

  bool ok = true;
  for (std::size_t s = 0; s < source.bones.size(); ++s) {
    const SkeletonBone& sb = source.bones[s];
    const auto it = targetByPath.find(sb.path);
    if (it == targetByPath.end()) {
      ok = false;
      out.diagnostics.push_back({SkeletonRemapStatus::MissingBone, sb.path,
                                 "Bone path '" + sb.path + "' not found in target skeleton."});
      continue;
    }
    const std::size_t t = it->second;
    targetSeen[t] = true;
    const SkeletonBone& tb = target.bones[t];
    const std::string sParent =
        (sb.parentIndex >= 0 && static_cast<std::size_t>(sb.parentIndex) < source.bones.size())
            ? source.bones[static_cast<std::size_t>(sb.parentIndex)].path
            : std::string();
    const std::string tParent =
        (tb.parentIndex >= 0 && static_cast<std::size_t>(tb.parentIndex) < target.bones.size())
            ? target.bones[static_cast<std::size_t>(tb.parentIndex)].path
            : std::string();
    if (sParent != tParent) {
      ok = false;
      out.diagnostics.push_back({SkeletonRemapStatus::ParentMismatch, sb.path,
                                 "Parent mismatch on '" + sb.path + "': source '" + sParent + "' vs target '" + tParent + "'."});
      continue;
    }
    if (!bindPosesCompatible(sb, tb)) {
      ok = false;
      out.diagnostics.push_back({SkeletonRemapStatus::BindPoseMismatch, sb.path,
                                 "Reference bind TRS mismatch on '" + sb.path + "'."});
      continue;
    }
    out.sourceToTarget[s] = static_cast<std::int32_t>(t);
    out.targetToSource[t] = static_cast<std::int32_t>(s);
  }

  for (std::size_t t = 0; t < target.bones.size(); ++t) {
    if (!targetSeen[t]) {
      ok = false;
      out.diagnostics.push_back({SkeletonRemapStatus::MissingBone, target.bones[t].path,
                                 "Target bone path '" + target.bones[t].path + "' missing in source skeleton."});
    }
  }
  out.compatible = ok;
  return out;
}

bool areSkinsPaletteCompatible(const SkinAssetData& a, const SkinAssetData& b) noexcept {
  if (a.joints.size() != b.joints.size() || a.joints.empty()) return false;
  for (std::size_t i = 0; i < a.joints.size(); ++i) {
    const SkinJoint& ja = a.joints[i];
    const SkinJoint& jb = b.joints[i];
    if (ja.name != jb.name || ja.parentIndex != jb.parentIndex) return false;
    for (int k = 0; k < 3; ++k) {
      if (std::abs(ja.bindTranslation[k] - jb.bindTranslation[k]) > kSkeletonBindTranslationTolerance) return false;
      if (std::abs(ja.bindScale[k] - jb.bindScale[k]) > kSkeletonBindScaleTolerance) return false;
    }
    const auto qa = canonicalQuat(ja.bindRotation);
    const auto qb = canonicalQuat(jb.bindRotation);
    if (std::abs(qa[0] * qb[0] + qa[1] * qb[1] + qa[2] * qb[2] + qa[3] * qb[3]) < kSkeletonBindRotationDotMin) {
      return false;
    }
    for (int k = 0; k < 16; ++k) {
      if (std::abs(ja.inverseBindMatrix[k] - jb.inverseBindMatrix[k]) > kSkinPaletteIbmTolerance) return false;
    }
  }
  return true;
}

AnimationClip remapAnimationClipToSkeleton(const AnimationClip& clip, const SkeletonRemapTable& remap) {
  AnimationClip out;
  out.name = clip.name;
  out.durationSeconds = clip.durationSeconds;
  out.channels.reserve(clip.channels.size());
  for (const AnimationChannel& ch : clip.channels) {
    if (ch.targetKind == AnimationTargetKind::SkinJoint) {
      if (ch.targetJointIndex >= remap.sourceToTarget.size()) continue;
      const std::int32_t mapped = remap.sourceToTarget[ch.targetJointIndex];
      if (mapped < 0) continue;
      AnimationChannel remapped = ch;
      remapped.targetJointIndex = static_cast<std::uint32_t>(mapped);
      out.channels.push_back(std::move(remapped));
    } else {
      out.channels.push_back(ch);
    }
  }
  return out;
}

AnimationReimportDiff reconcileAnimationLibraryReimport(const AnimationLibraryManifest& previous,
                                                        AnimationLibraryManifest& incoming) {
  AnimationReimportDiff diff;
  if (!previous.skeleton.bones.empty() && !incoming.skeleton.bones.empty()) {
    const SkeletonRemapTable remap = computeSkeletonRemap(incoming.skeleton, previous.skeleton);
    diff.skeletonCompatible = remap.compatible;
    diff.skeletonDiagnostics = remap.diagnostics;
    if (!remap.compatible) diff.blocksPublish = true;
  }

  std::unordered_map<std::string, std::vector<std::size_t>> prevBySourceKey;
  std::unordered_map<std::string, std::vector<std::size_t>> prevByName;
  for (std::size_t i = 0; i < previous.clips.size(); ++i) {
    prevBySourceKey[previous.clips[i].sourceKey].push_back(i);
    prevByName[previous.clips[i].name].push_back(i);
  }
  std::unordered_map<std::string, std::size_t> incomingNameCounts;
  for (const AnimationLibraryClip& c : incoming.clips) incomingNameCounts[c.name]++;

  std::vector<bool> prevMatched(previous.clips.size(), false);
  std::unordered_set<std::string> usedIds;

  // Pass 1: exact unique sourceKey match (immune to array order swaps).
  std::vector<std::int32_t> incomingToPrev(incoming.clips.size(), -1);
  for (std::size_t i = 0; i < incoming.clips.size(); ++i) {
    const auto it = prevBySourceKey.find(incoming.clips[i].sourceKey);
    if (it != prevBySourceKey.end() && it->second.size() == 1 && !prevMatched[it->second[0]]) {
      const std::size_t p = it->second[0];
      if (!previous.clips[p].skeletonSignature.empty() && !incoming.clips[i].skeletonSignature.empty() &&
          previous.clips[p].skeletonSignature != incoming.clips[i].skeletonSignature) {
        diff.entries.push_back({ClipReimportStatus::IncompatibleSkeleton, previous.clips[p].clipId,
                                incoming.clips[i].sourceKey, incoming.clips[i].name,
                                static_cast<std::int32_t>(previous.clips[p].sourceClipIndex),
                                static_cast<std::int32_t>(incoming.clips[i].sourceClipIndex),
                                "Skeleton signature changed across reimport."});
        diff.blocksPublish = true;
        prevMatched[p] = true;
        continue;
      }
      incomingToPrev[i] = static_cast<std::int32_t>(p);
      prevMatched[p] = true;
      incoming.clips[i].clipId = previous.clips[p].clipId;
      usedIds.insert(incoming.clips[i].clipId);
      const bool moved = previous.clips[p].sourceClipIndex != incoming.clips[i].sourceClipIndex;
      diff.entries.push_back({moved ? ClipReimportStatus::Reordered : ClipReimportStatus::Matched,
                              incoming.clips[i].clipId, incoming.clips[i].sourceKey, incoming.clips[i].name,
                              static_cast<std::int32_t>(previous.clips[p].sourceClipIndex),
                              static_cast<std::int32_t>(incoming.clips[i].sourceClipIndex),
                              moved ? "Clip order changed; persistent ClipId preserved." : "Matched by sourceKey."});
    }
  }

  // Pass 2: unique name + compatible skeletonSignature (never guess by array index).
  for (std::size_t i = 0; i < incoming.clips.size(); ++i) {
    if (incomingToPrev[i] >= 0) continue;
    AnimationLibraryClip& inc = incoming.clips[i];
    const auto it = prevByName.find(inc.name);
    if (it != prevByName.end()) {
      std::vector<std::size_t> candidates;
      for (std::size_t p : it->second) {
        if (!prevMatched[p]) candidates.push_back(p);
      }
      if (candidates.size() == 1 && incomingNameCounts[inc.name] == 1) {
        const std::size_t p = candidates[0];
        if (!previous.clips[p].skeletonSignature.empty() && !inc.skeletonSignature.empty() &&
            previous.clips[p].skeletonSignature != inc.skeletonSignature) {
          diff.entries.push_back({ClipReimportStatus::IncompatibleSkeleton, previous.clips[p].clipId,
                                  inc.sourceKey, inc.name,
                                  static_cast<std::int32_t>(previous.clips[p].sourceClipIndex),
                                  static_cast<std::int32_t>(inc.sourceClipIndex),
                                  "Skeleton signature incompatible for name match."});
          diff.blocksPublish = true;
          prevMatched[p] = true;
          continue;
        }
        incomingToPrev[i] = static_cast<std::int32_t>(p);
        prevMatched[p] = true;
        inc.clipId = previous.clips[p].clipId;
        usedIds.insert(inc.clipId);
        const bool moved = previous.clips[p].sourceClipIndex != inc.sourceClipIndex;
        diff.entries.push_back({moved ? ClipReimportStatus::Reordered : ClipReimportStatus::Matched,
                                inc.clipId, inc.sourceKey, inc.name,
                                static_cast<std::int32_t>(previous.clips[p].sourceClipIndex),
                                static_cast<std::int32_t>(inc.sourceClipIndex),
                                "Matched by unique name + compatible skeleton."});
        continue;
      }
      if (candidates.size() > 1 || (candidates.size() == 1 && incomingNameCounts[inc.name] > 1)) {
        diff.entries.push_back({ClipReimportStatus::Ambiguous, "", inc.sourceKey, inc.name, -1,
                                static_cast<std::int32_t>(inc.sourceClipIndex),
                                "Duplicate clip name requires explicit mapping; array order is never guessed."});
        diff.blocksPublish = true;
        continue;
      }
    }

    if (inc.clipId.empty() || usedIds.contains(inc.clipId)) {
      std::string key = inc.sourceKey;
      for (int suffix = 0;; ++suffix) {
        std::string candidate = mintPersistentClipId(incoming.sourceGuid, suffix == 0 ? key : (key + "#" + std::to_string(suffix)));
        if (!usedIds.contains(candidate)) {
          inc.clipId = std::move(candidate);
          break;
        }
      }
    }
    usedIds.insert(inc.clipId);
    diff.entries.push_back({ClipReimportStatus::Added, inc.clipId, inc.sourceKey, inc.name, -1,
                            static_cast<std::int32_t>(inc.sourceClipIndex), "New clip added."});
  }

  for (std::size_t p = 0; p < previous.clips.size(); ++p) {
    if (!prevMatched[p]) {
      diff.entries.push_back({ClipReimportStatus::Missing, previous.clips[p].clipId, previous.clips[p].sourceKey,
                              previous.clips[p].name, static_cast<std::int32_t>(previous.clips[p].sourceClipIndex), -1,
                              "Previously imported clip missing from incoming source."});
      diff.blocksPublish = true;
    }
  }
  return diff;
}

std::string serializeAnimationLibraryManifest(const AnimationLibraryManifest& m) {
  std::string o;
  o.reserve(1024);
  o += "{\n  \"schemaVersion\": ";
  appendJsonString(o, m.schemaVersion);
  o += ",\n  \"sourceGuid\": ";
  appendJsonString(o, m.sourceGuid);
  o += ",\n  \"skeleton\": {\n    \"skeletonId\": ";
  appendJsonString(o, m.skeleton.skeletonId);
  o += ",\n    \"signature\": ";
  appendJsonString(o, m.skeleton.signature);
  o += ",\n    \"bones\": [";
  for (std::size_t i = 0; i < m.skeleton.bones.size(); ++i) {
    const SkeletonBone& b = m.skeleton.bones[i];
    o += (i == 0 ? "\n      {" : ",\n      {");
    o += "\"name\": "; appendJsonString(o, b.name);
    o += ", \"path\": "; appendJsonString(o, b.path);
    o += ", \"parentIndex\": " + std::to_string(b.parentIndex);
    o += ", \"bindTranslation\": [";
    appendJsonFloat(o, b.bindTranslation[0]); o += ", ";
    appendJsonFloat(o, b.bindTranslation[1]); o += ", ";
    appendJsonFloat(o, b.bindTranslation[2]);
    o += "], \"bindRotation\": [";
    appendJsonFloat(o, b.bindRotation[0]); o += ", ";
    appendJsonFloat(o, b.bindRotation[1]); o += ", ";
    appendJsonFloat(o, b.bindRotation[2]); o += ", ";
    appendJsonFloat(o, b.bindRotation[3]);
    o += "], \"bindScale\": [";
    appendJsonFloat(o, b.bindScale[0]); o += ", ";
    appendJsonFloat(o, b.bindScale[1]); o += ", ";
    appendJsonFloat(o, b.bindScale[2]);
    o += "]}";
  }
  o += m.skeleton.bones.empty() ? "]\n  }" : "\n    ]\n  }";

  o += ",\n  \"parts\": [";
  for (std::size_t i = 0; i < m.parts.size(); ++i) {
    const AnimationLibraryPart& p = m.parts[i];
    o += (i == 0 ? "\n    {" : ",\n    {");
    o += "\"meshAssetGuid\": "; appendJsonString(o, p.meshAssetGuid);
    o += ", \"baseName\": "; appendJsonString(o, p.baseName);
    o += ", \"paletteShareGroup\": " + std::to_string(p.paletteShareGroup);
    o += ", \"compatible\": "; o += (p.compatible ? "true" : "false");
    o += ", \"jointRemap\": [";
    for (std::size_t k = 0; k < p.jointRemap.size(); ++k) {
      if (k > 0) o += ", ";
      o += std::to_string(p.jointRemap[k]);
    }
    o += "], \"diagnostic\": "; appendJsonString(o, p.diagnostic);
    o += "}";
  }
  o += m.parts.empty() ? "]" : "\n  ]";

  o += ",\n  \"clips\": [";
  for (std::size_t i = 0; i < m.clips.size(); ++i) {
    const AnimationLibraryClip& c = m.clips[i];
    o += (i == 0 ? "\n    {" : ",\n    {");
    o += "\"clipId\": "; appendJsonString(o, c.clipId);
    o += ", \"sourceKey\": "; appendJsonString(o, c.sourceKey);
    o += ", \"name\": "; appendJsonString(o, c.name);
    o += ", \"durationSeconds\": "; appendJsonFloat(o, c.durationSeconds);
    o += ", \"skeletonSignature\": "; appendJsonString(o, c.skeletonSignature);
    o += ", \"loopDefault\": "; o += (c.loopDefault ? "true" : "false");
    o += ", \"channelCount\": " + std::to_string(c.channelCount);
    o += ", \"targetKind\": "; appendJsonString(o, c.targetKind);
    o += ", \"sourceClipIndex\": " + std::to_string(c.sourceClipIndex);
    if (!c.artifactPath.empty()) { o += ", \"artifactPath\": "; appendJsonString(o, c.artifactPath); }
    if (!c.contentHash.empty()) { o += ", \"contentHash\": "; appendJsonString(o, c.contentHash); }
    o += "}";
  }
  o += m.clips.empty() ? "]" : "\n  ]";

  o += ",\n  \"diagnostics\": [";
  for (std::size_t i = 0; i < m.diagnostics.size(); ++i) {
    const AnimationImportDiagnostic& d = m.diagnostics[i];
    o += (i == 0 ? "\n    {" : ",\n    {");
    o += "\"code\": "; appendJsonString(o, d.code);
    o += ", \"severity\": "; appendJsonString(o, d.severity);
    o += ", \"nodePath\": "; appendJsonString(o, d.nodePath);
    o += ", \"message\": "; appendJsonString(o, d.message);
    o += ", \"suggestion\": "; appendJsonString(o, d.suggestion);
    o += "}";
  }
  o += m.diagnostics.empty() ? "]\n}\n" : "\n  ]\n}\n";
  return o;
}

atlantis::Result<AnimationLibraryManifest, AnimationLibraryParseError>
parseAnimationLibraryManifest(std::string_view jsonText) {
  using R = atlantis::Result<AnimationLibraryManifest, AnimationLibraryParseError>;
  JsonCursor cur(jsonText);
  if (!cur.consume('{')) return R::Err(AnimationLibraryParseError::MalformedJson);

  AnimationLibraryManifest m;
  m.schemaVersion.clear();
  if (!cur.peek('}')) {
    while (true) {
      std::string key;
      if (!cur.readString(key) || !cur.consume(':')) return R::Err(AnimationLibraryParseError::MalformedJson);
      if (key == "schemaVersion") {
        if (!cur.readString(m.schemaVersion)) return R::Err(AnimationLibraryParseError::MalformedJson);
      } else if (key == "sourceGuid") {
        if (!cur.readString(m.sourceGuid)) return R::Err(AnimationLibraryParseError::MalformedJson);
      } else if (key == "skeleton") {
        if (!cur.consume('{')) return R::Err(AnimationLibraryParseError::MalformedJson);
        if (!cur.peek('}')) {
          while (true) {
            std::string sk;
            if (!cur.readString(sk) || !cur.consume(':')) return R::Err(AnimationLibraryParseError::MalformedJson);
            if (sk == "skeletonId") {
              if (!cur.readString(m.skeleton.skeletonId)) return R::Err(AnimationLibraryParseError::MalformedJson);
            } else if (sk == "signature") {
              if (!cur.readString(m.skeleton.signature)) return R::Err(AnimationLibraryParseError::MalformedJson);
            } else if (sk == "bones") {
              if (!cur.consume('[')) return R::Err(AnimationLibraryParseError::MalformedJson);
              if (!cur.peek(']')) {
                while (true) {
                  if (!cur.consume('{')) return R::Err(AnimationLibraryParseError::MalformedJson);
                  SkeletonBone b;
                  if (!cur.peek('}')) {
                    while (true) {
                      std::string bk;
                      if (!cur.readString(bk) || !cur.consume(':')) return R::Err(AnimationLibraryParseError::MalformedJson);
                      if (bk == "name") { if (!cur.readString(b.name)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                      else if (bk == "path") { if (!cur.readString(b.path)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                      else if (bk == "parentIndex") { if (!cur.readI32(b.parentIndex)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                      else if (bk == "bindTranslation") { if (!cur.readFloatArray(b.bindTranslation)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                      else if (bk == "bindRotation") { if (!cur.readFloatArray(b.bindRotation)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                      else if (bk == "bindScale") { if (!cur.readFloatArray(b.bindScale)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                      else if (!cur.skipValue()) return R::Err(AnimationLibraryParseError::MalformedJson);
                      if (cur.consume('}')) break;
                      if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
                    }
                  } else {
                    cur.consume('}');
                  }
                  m.skeleton.bones.push_back(std::move(b));
                  if (cur.consume(']')) break;
                  if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
                }
              } else {
                cur.consume(']');
              }
            } else if (!cur.skipValue()) {
              return R::Err(AnimationLibraryParseError::MalformedJson);
            }
            if (cur.consume('}')) break;
            if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
          }
        } else {
          cur.consume('}');
        }
      } else if (key == "parts") {
        if (!cur.consume('[')) return R::Err(AnimationLibraryParseError::MalformedJson);
        if (!cur.peek(']')) {
          while (true) {
            if (!cur.consume('{')) return R::Err(AnimationLibraryParseError::MalformedJson);
            AnimationLibraryPart p;
            if (!cur.peek('}')) {
              while (true) {
                std::string pk;
                if (!cur.readString(pk) || !cur.consume(':')) return R::Err(AnimationLibraryParseError::MalformedJson);
                if (pk == "meshAssetGuid") { if (!cur.readString(p.meshAssetGuid)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (pk == "baseName") { if (!cur.readString(p.baseName)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (pk == "paletteShareGroup") { if (!cur.readU32(p.paletteShareGroup)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (pk == "compatible") { if (!cur.readBool(p.compatible)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (pk == "diagnostic") { if (!cur.readString(p.diagnostic)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (pk == "jointRemap") {
                  if (!cur.consume('[')) return R::Err(AnimationLibraryParseError::MalformedJson);
                  if (!cur.peek(']')) {
                    while (true) {
                      std::int32_t v = -1;
                      if (!cur.readI32(v)) return R::Err(AnimationLibraryParseError::MalformedJson);
                      p.jointRemap.push_back(v);
                      if (cur.consume(']')) break;
                      if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
                    }
                  } else {
                    cur.consume(']');
                  }
                } else if (!cur.skipValue()) {
                  return R::Err(AnimationLibraryParseError::MalformedJson);
                }
                if (cur.consume('}')) break;
                if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
              }
            } else {
              cur.consume('}');
            }
            m.parts.push_back(std::move(p));
            if (cur.consume(']')) break;
            if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
          }
        } else {
          cur.consume(']');
        }
      } else if (key == "clips") {
        if (!cur.consume('[')) return R::Err(AnimationLibraryParseError::MalformedJson);
        if (!cur.peek(']')) {
          while (true) {
            if (!cur.consume('{')) return R::Err(AnimationLibraryParseError::MalformedJson);
            AnimationLibraryClip c;
            if (!cur.peek('}')) {
              while (true) {
                std::string ck;
                if (!cur.readString(ck) || !cur.consume(':')) return R::Err(AnimationLibraryParseError::MalformedJson);
                if (ck == "clipId") { if (!cur.readString(c.clipId)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "sourceKey") { if (!cur.readString(c.sourceKey)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "name") { if (!cur.readString(c.name)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "durationSeconds") { if (!cur.readFloat(c.durationSeconds)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "skeletonSignature") { if (!cur.readString(c.skeletonSignature)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "loopDefault") { if (!cur.readBool(c.loopDefault)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "channelCount") { if (!cur.readU32(c.channelCount)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "targetKind") { if (!cur.readString(c.targetKind)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "sourceClipIndex") { if (!cur.readU32(c.sourceClipIndex)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "artifactPath") { if (!cur.readString(c.artifactPath)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (ck == "contentHash") { if (!cur.readString(c.contentHash)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (!cur.skipValue()) return R::Err(AnimationLibraryParseError::MalformedJson);
                if (cur.consume('}')) break;
                if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
              }
            } else {
              cur.consume('}');
            }
            m.clips.push_back(std::move(c));
            if (cur.consume(']')) break;
            if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
          }
        } else {
          cur.consume(']');
        }
      } else if (key == "diagnostics") {
        if (!cur.consume('[')) return R::Err(AnimationLibraryParseError::MalformedJson);
        if (!cur.peek(']')) {
          while (true) {
            if (!cur.consume('{')) return R::Err(AnimationLibraryParseError::MalformedJson);
            AnimationImportDiagnostic d;
            if (!cur.peek('}')) {
              while (true) {
                std::string dk;
                if (!cur.readString(dk) || !cur.consume(':')) return R::Err(AnimationLibraryParseError::MalformedJson);
                if (dk == "code") { if (!cur.readString(d.code)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (dk == "severity") { if (!cur.readString(d.severity)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (dk == "nodePath") { if (!cur.readString(d.nodePath)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (dk == "message") { if (!cur.readString(d.message)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (dk == "suggestion") { if (!cur.readString(d.suggestion)) return R::Err(AnimationLibraryParseError::MalformedJson); }
                else if (!cur.skipValue()) return R::Err(AnimationLibraryParseError::MalformedJson);
                if (cur.consume('}')) break;
                if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
              }
            } else {
              cur.consume('}');
            }
            m.diagnostics.push_back(std::move(d));
            if (cur.consume(']')) break;
            if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
          }
        } else {
          cur.consume(']');
        }
      } else if (!cur.skipValue()) {
        return R::Err(AnimationLibraryParseError::MalformedJson);
      }
      if (cur.consume('}')) break;
      if (!cur.consume(',')) return R::Err(AnimationLibraryParseError::MalformedJson);
    }
  } else {
    cur.consume('}');
  }

  if (m.schemaVersion.empty()) return R::Err(AnimationLibraryParseError::MissingRequiredField);
  if (m.schemaVersion != kAnimationLibrarySchemaVersion) return R::Err(AnimationLibraryParseError::UnsupportedSchema);
  return R::Ok(std::move(m));
}

std::string serializeAnimationReimportDiff(const AnimationReimportDiff& diff) {
  std::string o;
  o.reserve(512);
  o += "{\n  \"skeletonCompatible\": ";
  o += (diff.skeletonCompatible ? "true" : "false");
  o += ",\n  \"blocksPublish\": ";
  o += (diff.blocksPublish ? "true" : "false");
  o += ",\n  \"entries\": [";
  for (std::size_t i = 0; i < diff.entries.size(); ++i) {
    const ClipReimportDiffEntry& e = diff.entries[i];
    o += (i == 0 ? "\n    {" : ",\n    {");
    o += "\"status\": "; appendJsonString(o, reimportStatusName(e.status));
    o += ", \"clipId\": "; appendJsonString(o, e.clipId);
    o += ", \"sourceKey\": "; appendJsonString(o, e.sourceKey);
    o += ", \"name\": "; appendJsonString(o, e.name);
    o += ", \"previousIndex\": " + std::to_string(e.previousIndex);
    o += ", \"currentIndex\": " + std::to_string(e.currentIndex);
    o += ", \"detail\": "; appendJsonString(o, e.detail);
    o += "}";
  }
  o += diff.entries.empty() ? "]\n}\n" : "\n  ]\n}\n";
  return o;
}

}  // namespace atlantis::asset_system
