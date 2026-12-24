#include <atlantis/asset_system/vfx_source.h>

#include <cmath>
#include <cstddef>
#include <cstdlib>
#include <limits>
#include <map>
#include <optional>
#include <string>
#include <variant>
#include <vector>

namespace atlantis::asset_system {
namespace {

struct JsonVal;
using JsonObj = std::map<std::string, JsonVal, std::less<>>;
using JsonArr = std::vector<JsonVal>;

struct JsonVal {
  std::variant<std::monostate, bool, double, std::string, JsonArr, JsonObj> data;

  [[nodiscard]] bool isNull() const noexcept { return std::holds_alternative<std::monostate>(data); }
  [[nodiscard]] bool isBool() const noexcept { return std::holds_alternative<bool>(data); }
  [[nodiscard]] bool isNumber() const noexcept { return std::holds_alternative<double>(data); }
  [[nodiscard]] bool isString() const noexcept { return std::holds_alternative<std::string>(data); }
  [[nodiscard]] bool isArray() const noexcept { return std::holds_alternative<JsonArr>(data); }
  [[nodiscard]] bool isObject() const noexcept { return std::holds_alternative<JsonObj>(data); }
};

class JsonParser {
 public:
  explicit JsonParser(std::string_view src) noexcept : src_(src) {}

  [[nodiscard]] std::optional<JsonVal> parseRoot() {
    // Skip optional UTF-8 BOM.
    if (src_.size() >= 3U && static_cast<unsigned char>(src_[0]) == 0xEFU &&
        static_cast<unsigned char>(src_[1]) == 0xBBU && static_cast<unsigned char>(src_[2]) == 0xBFU) {
      pos_ = 3U;
    }
    skipWs();
    auto val = parseValue(0);
    if (!val) return std::nullopt;
    skipWs();
    if (pos_ != src_.size()) return std::nullopt;
    return val;
  }

 private:
  static constexpr int kMaxDepth = 32;

  void skipWs() noexcept {
    while (pos_ < src_.size()) {
      const char c = src_[pos_];
      if (c == ' ' || c == '\t' || c == '\r' || c == '\n') {
        ++pos_;
      } else {
        break;
      }
    }
  }

  [[nodiscard]] std::optional<JsonVal> parseValue(int depth) {
    if (depth > kMaxDepth || pos_ >= src_.size()) return std::nullopt;
    skipWs();
    if (pos_ >= src_.size()) return std::nullopt;
    const char c = src_[pos_];
    if (c == '{') return parseObject(depth + 1);
    if (c == '[') return parseArray(depth + 1);
    if (c == '"') {
      auto s = parseString();
      if (!s) return std::nullopt;
      return JsonVal{std::move(*s)};
    }
    if (c == 't' && src_.substr(pos_, 4U) == "true") {
      pos_ += 4U;
      return JsonVal{true};
    }
    if (c == 'f' && src_.substr(pos_, 5U) == "false") {
      pos_ += 5U;
      return JsonVal{false};
    }
    if (c == 'n' && src_.substr(pos_, 4U) == "null") {
      pos_ += 4U;
      return JsonVal{std::monostate{}};
    }
    if (c == '-' || (c >= '0' && c <= '9')) {
      return parseNumber();
    }
    return std::nullopt;
  }

  [[nodiscard]] std::optional<JsonVal> parseObject(int depth) {
    ++pos_;  // '{'
    skipWs();
    JsonObj obj;
    if (pos_ < src_.size() && src_[pos_] == '}') {
      ++pos_;
      return JsonVal{std::move(obj)};
    }
    while (pos_ < src_.size()) {
      skipWs();
      if (pos_ >= src_.size() || src_[pos_] != '"') return std::nullopt;
      auto key = parseString();
      if (!key) return std::nullopt;
      skipWs();
      if (pos_ >= src_.size() || src_[pos_] != ':') return std::nullopt;
      ++pos_;
      auto val = parseValue(depth);
      if (!val) return std::nullopt;
      obj.insert_or_assign(std::move(*key), std::move(*val));
      skipWs();
      if (pos_ >= src_.size()) return std::nullopt;
      if (src_[pos_] == '}') {
        ++pos_;
        return JsonVal{std::move(obj)};
      }
      if (src_[pos_] != ',') return std::nullopt;
      ++pos_;
    }
    return std::nullopt;
  }

  [[nodiscard]] std::optional<JsonVal> parseArray(int depth) {
    ++pos_;  // '['
    skipWs();
    JsonArr arr;
    if (pos_ < src_.size() && src_[pos_] == ']') {
      ++pos_;
      return JsonVal{std::move(arr)};
    }
    while (pos_ < src_.size()) {
      auto val = parseValue(depth);
      if (!val) return std::nullopt;
      arr.push_back(std::move(*val));
      skipWs();
      if (pos_ >= src_.size()) return std::nullopt;
      if (src_[pos_] == ']') {
        ++pos_;
        return JsonVal{std::move(arr)};
      }
      if (src_[pos_] != ',') return std::nullopt;
      ++pos_;
    }
    return std::nullopt;
  }

  [[nodiscard]] std::optional<std::string> parseString() {
    if (pos_ >= src_.size() || src_[pos_] != '"') return std::nullopt;
    ++pos_;
    std::string out;
    while (pos_ < src_.size()) {
      const char c = src_[pos_++];
      if (c == '"') return out;
      if (static_cast<unsigned char>(c) < 0x20U) return std::nullopt;
      if (c == '\\') {
        if (pos_ >= src_.size()) return std::nullopt;
        const char esc = src_[pos_++];
        switch (esc) {
          case '"': out.push_back('"'); break;
          case '\\': out.push_back('\\'); break;
          case '/': out.push_back('/'); break;
          case 'b': out.push_back('\b'); break;
          case 'f': out.push_back('\f'); break;
          case 'n': out.push_back('\n'); break;
          case 'r': out.push_back('\r'); break;
          case 't': out.push_back('\t'); break;
          case 'u': {
            if (pos_ + 4U > src_.size()) return std::nullopt;
            std::uint32_t code = 0;
            for (std::size_t i = 0; i < 4U; ++i) {
              const char h = src_[pos_++];
              code <<= 4U;
              if (h >= '0' && h <= '9') code |= static_cast<std::uint32_t>(h - '0');
              else if (h >= 'a' && h <= 'f') code |= static_cast<std::uint32_t>(h - 'a' + 10);
              else if (h >= 'A' && h <= 'F') code |= static_cast<std::uint32_t>(h - 'A' + 10);
              else return std::nullopt;
            }
            if (code <= 0x7FU) {
              out.push_back(static_cast<char>(code));
            } else if (code <= 0x7FFU) {
              out.push_back(static_cast<char>(0xC0U | (code >> 6U)));
              out.push_back(static_cast<char>(0x80U | (code & 0x3FU)));
            } else {
              out.push_back(static_cast<char>(0xE0U | (code >> 12U)));
              out.push_back(static_cast<char>(0x80U | ((code >> 6U) & 0x3FU)));
              out.push_back(static_cast<char>(0x80U | (code & 0x3FU)));
            }
            break;
          }
          default:
            return std::nullopt;
        }
      } else {
        out.push_back(c);
      }
    }
    return std::nullopt;
  }

  [[nodiscard]] std::optional<JsonVal> parseNumber() {
    const std::size_t start = pos_;
    if (src_[pos_] == '-') ++pos_;
    if (pos_ >= src_.size()) return std::nullopt;
    if (src_[pos_] == '0') {
      ++pos_;
    } else if (src_[pos_] >= '1' && src_[pos_] <= '9') {
      while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
    } else {
      return std::nullopt;
    }
    if (pos_ < src_.size() && src_[pos_] == '.') {
      ++pos_;
      if (pos_ >= src_.size() || src_[pos_] < '0' || src_[pos_] > '9') return std::nullopt;
      while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
    }
    if (pos_ < src_.size() && (src_[pos_] == 'e' || src_[pos_] == 'E')) {
      ++pos_;
      if (pos_ < src_.size() && (src_[pos_] == '+' || src_[pos_] == '-')) ++pos_;
      if (pos_ >= src_.size() || src_[pos_] < '0' || src_[pos_] > '9') return std::nullopt;
      while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
    }
    const std::string token(src_.substr(start, pos_ - start));
    char* endPtr = nullptr;
    const double val = std::strtod(token.c_str(), &endPtr);
    if (endPtr != token.c_str() + token.size() || !std::isfinite(val)) return std::nullopt;
    return JsonVal{val};
  }

  std::string_view src_;
  std::size_t pos_ = 0;
};

[[nodiscard]] const JsonVal* findField(const JsonObj& obj, std::string_view name) noexcept {
  const auto it = obj.find(name);
  return it == obj.end() ? nullptr : &it->second;
}

[[nodiscard]] bool readOptBool(const JsonObj& obj, std::string_view name, bool& out) noexcept {
  const auto* v = findField(obj, name);
  if (!v) return true;
  if (!v->isBool()) return false;
  out = std::get<bool>(v->data);
  return true;
}

[[nodiscard]] bool readOptFloat(const JsonObj& obj, std::string_view name, float& out) noexcept {
  const auto* v = findField(obj, name);
  if (!v) return true;
  if (!v->isNumber()) return false;
  const double d = std::get<double>(v->data);
  if (!std::isfinite(d)) return false;
  out = static_cast<float>(d);
  return true;
}

[[nodiscard]] bool readOptU32(const JsonObj& obj, std::string_view name, std::uint32_t& out) noexcept {
  const auto* v = findField(obj, name);
  if (!v) return true;
  if (!v->isNumber()) return false;
  const double d = std::get<double>(v->data);
  if (!std::isfinite(d) || d < 0.0 || d > static_cast<double>(std::numeric_limits<std::uint32_t>::max()) ||
      std::floor(d) != d) {
    return false;
  }
  out = static_cast<std::uint32_t>(d);
  return true;
}

[[nodiscard]] bool readOptU8(const JsonObj& obj, std::string_view name, std::uint8_t& out) noexcept {
  std::uint32_t tmp = out;
  if (!readOptU32(obj, name, tmp) || tmp > 255U) return false;
  out = static_cast<std::uint8_t>(tmp);
  return true;
}

[[nodiscard]] bool readOptString(const JsonObj& obj, std::string_view name, std::string& out) {
  const auto* v = findField(obj, name);
  if (!v) return true;
  if (!v->isString()) return false;
  out = std::get<std::string>(v->data);
  return true;
}

template <std::size_t N>
[[nodiscard]] bool readOptFloatArray(const JsonObj& obj, std::string_view name, std::array<float, N>& out) noexcept {
  const auto* v = findField(obj, name);
  if (!v) return true;
  if (!v->isArray()) return false;
  const auto& arr = std::get<JsonArr>(v->data);
  if (arr.size() != N) return false;
  for (std::size_t i = 0; i < N; ++i) {
    if (!arr[i].isNumber()) return false;
    const double d = std::get<double>(arr[i].data);
    if (!std::isfinite(d)) return false;
    out[i] = static_cast<float>(d);
  }
  return true;
}

[[nodiscard]] bool parseParamType(const JsonVal& v, VfxParameterType& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "float" || s == "Float") { out = VfxParameterType::Float; return true; }
    if (s == "linearRgb" || s == "LinearRgb") { out = VfxParameterType::LinearRgb; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxParameterType::Float; return true; }
    if (d == 1.0) { out = VfxParameterType::LinearRgb; return true; }
  }
  return false;
}

[[nodiscard]] bool parseSpace(const JsonVal& v, VfxSimulationSpace& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "world" || s == "World") { out = VfxSimulationSpace::World; return true; }
    if (s == "local" || s == "Local") { out = VfxSimulationSpace::Local; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxSimulationSpace::World; return true; }
    if (d == 1.0) { out = VfxSimulationSpace::Local; return true; }
  }
  return false;
}

[[nodiscard]] bool parseEmitShape(const JsonVal& v, VfxEmitShape& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "point" || s == "Point") { out = VfxEmitShape::Point; return true; }
    if (s == "sphere" || s == "Sphere") { out = VfxEmitShape::Sphere; return true; }
    if (s == "cone" || s == "Cone") { out = VfxEmitShape::Cone; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxEmitShape::Point; return true; }
    if (d == 1.0) { out = VfxEmitShape::Sphere; return true; }
    if (d == 2.0) { out = VfxEmitShape::Cone; return true; }
  }
  return false;
}

[[nodiscard]] bool parseSimulationTier(const JsonVal& v, VfxSimulationTier& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "cpu_deterministic" || s == "cpuDeterministic" || s == "CpuDeterministic" || s == "cpu") {
      out = VfxSimulationTier::CpuDeterministic;
      return true;
    }
    if (s == "gpu_compute" || s == "gpuCompute" || s == "GpuCompute" || s == "gpu") {
      out = VfxSimulationTier::GpuCompute;
      return true;
    }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxSimulationTier::CpuDeterministic; return true; }
    if (d == 1.0) { out = VfxSimulationTier::GpuCompute; return true; }
  }
  return false;
}

[[nodiscard]] bool parseDepthCollisionMode(const JsonVal& v, VfxDepthCollisionMode& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "off" || s == "Off" || s == "none" || s == "None") {
      out = VfxDepthCollisionMode::Off;
      return true;
    }
    if (s == "bounce" || s == "Bounce") {
      out = VfxDepthCollisionMode::Bounce;
      return true;
    }
    if (s == "kill" || s == "Kill") {
      out = VfxDepthCollisionMode::Kill;
      return true;
    }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxDepthCollisionMode::Off; return true; }
    if (d == 1.0) { out = VfxDepthCollisionMode::Bounce; return true; }
    if (d == 2.0) { out = VfxDepthCollisionMode::Kill; return true; }
  }
  return false;
}

[[nodiscard]] bool parseRenderMode(const JsonVal& v, VfxRenderMode& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "billboard" || s == "Billboard") { out = VfxRenderMode::Billboard; return true; }
    if (s == "stretchedBillboard" || s == "StretchedBillboard") { out = VfxRenderMode::StretchedBillboard; return true; }
    if (s == "ribbon" || s == "Ribbon") { out = VfxRenderMode::Ribbon; return true; }
    if (s == "mesh" || s == "Mesh") { out = VfxRenderMode::Mesh; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxRenderMode::Billboard; return true; }
    if (d == 1.0) { out = VfxRenderMode::StretchedBillboard; return true; }
    if (d == 2.0) { out = VfxRenderMode::Ribbon; return true; }
    if (d == 3.0) { out = VfxRenderMode::Mesh; return true; }
  }
  return false;
}

[[nodiscard]] bool parseCollisionMode(const JsonVal& v, VfxCollisionMode& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "none" || s == "None") { out = VfxCollisionMode::None; return true; }
    if (s == "bounce" || s == "Bounce") { out = VfxCollisionMode::Bounce; return true; }
    if (s == "kill" || s == "Kill") { out = VfxCollisionMode::Kill; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxCollisionMode::None; return true; }
    if (d == 1.0) { out = VfxCollisionMode::Bounce; return true; }
    if (d == 2.0) { out = VfxCollisionMode::Kill; return true; }
  }
  return false;
}

[[nodiscard]] bool parseMeshShape(const JsonVal& v, VfxMeshShape& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "none" || s == "None") { out = VfxMeshShape::None; return true; }
    if (s == "cube" || s == "Cube") { out = VfxMeshShape::Cube; return true; }
    if (s == "octahedron" || s == "Octahedron") { out = VfxMeshShape::Octahedron; return true; }
    if (s == "shard" || s == "Shard") { out = VfxMeshShape::Shard; return true; }
    if (s == "ring" || s == "Ring") { out = VfxMeshShape::Ring; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxMeshShape::None; return true; }
    if (d == 1.0) { out = VfxMeshShape::Cube; return true; }
    if (d == 2.0) { out = VfxMeshShape::Octahedron; return true; }
    if (d == 3.0) { out = VfxMeshShape::Shard; return true; }
    if (d == 4.0) { out = VfxMeshShape::Ring; return true; }
  }
  return false;
}

[[nodiscard]] bool parseBlendMode(const JsonVal& v, VfxBlendMode& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "premultipliedAlpha" || s == "PremultipliedAlpha") { out = VfxBlendMode::PremultipliedAlpha; return true; }
    if (s == "additive" || s == "Additive") { out = VfxBlendMode::Additive; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxBlendMode::PremultipliedAlpha; return true; }
    if (d == 1.0) { out = VfxBlendMode::Additive; return true; }
  }
  return false;
}

[[nodiscard]] bool parseProceduralShape(const JsonVal& v, VfxProceduralShape& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "texture" || s == "Texture") { out = VfxProceduralShape::Texture; return true; }
    if (s == "softRadialGlow" || s == "SoftRadialGlow") { out = VfxProceduralShape::SoftRadialGlow; return true; }
    if (s == "sparkStreak" || s == "SparkStreak") { out = VfxProceduralShape::SparkStreak; return true; }
    if (s == "softSmokePuff" || s == "SoftSmokePuff") { out = VfxProceduralShape::SoftSmokePuff; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 0.0) { out = VfxProceduralShape::Texture; return true; }
    if (d == 1.0) { out = VfxProceduralShape::SoftRadialGlow; return true; }
    if (d == 2.0) { out = VfxProceduralShape::SparkStreak; return true; }
    if (d == 3.0) { out = VfxProceduralShape::SoftSmokePuff; return true; }
  }
  return false;
}

[[nodiscard]] bool parseSubEmitterTrigger(const JsonVal& v, VfxSubEmitterTrigger& out) noexcept {
  if (v.isString()) {
    const auto& s = std::get<std::string>(v.data);
    if (s == "onBirth" || s == "OnBirth") { out = VfxSubEmitterTrigger::OnBirth; return true; }
    if (s == "onDeath" || s == "OnDeath") { out = VfxSubEmitterTrigger::OnDeath; return true; }
    if (s == "onCollision" || s == "OnCollision") { out = VfxSubEmitterTrigger::OnCollision; return true; }
    return false;
  }
  if (v.isNumber()) {
    const double d = std::get<double>(v.data);
    if (d == 1.0) { out = VfxSubEmitterTrigger::OnBirth; return true; }
    if (d == 2.0) { out = VfxSubEmitterTrigger::OnDeath; return true; }
    if (d == 3.0) { out = VfxSubEmitterTrigger::OnCollision; return true; }
  }
  return false;
}

struct PendingSubEmitterRef {
  std::size_t emitterIndex = 0;
  std::size_t ruleIndex = 0;
  std::string targetEmitterId;
};

}  // namespace

std::string_view toString(VfxSourceParseError error) noexcept {
  switch (error) {
    case VfxSourceParseError::InvalidJson:
      return "InvalidJson";
    case VfxSourceParseError::UnsupportedSchema:
      return "UnsupportedSchema";
    case VfxSourceParseError::InvalidFieldType:
      return "InvalidFieldType";
    case VfxSourceParseError::InvalidEnum:
      return "InvalidEnum";
    case VfxSourceParseError::InvalidProgram:
      return "InvalidProgram";
  }
  return "Unknown";
}

atlantis::Result<VfxProgram, VfxSourceParseError> parseVfxSource(std::string_view jsonText) {
  using R = atlantis::Result<VfxProgram, VfxSourceParseError>;
  JsonParser parser(jsonText);
  auto rootVal = parser.parseRoot();
  if (!rootVal || !rootVal->isObject()) return R::Err(VfxSourceParseError::InvalidJson);
  const auto& root = std::get<JsonObj>(rootVal->data);

  const auto* schemaVal = findField(root, "schema");
  if (!schemaVal || !schemaVal->isString() || std::get<std::string>(schemaVal->data) != "atlantis.vfx/1") {
    return R::Err(VfxSourceParseError::UnsupportedSchema);
  }

  VfxProgram prog{};
  if (!readOptString(root, "id", prog.id) ||
      !readOptU32(root, "tickHz", prog.tickHz) ||
      !readOptU32(root, "seed", prog.defaultSeed) ||
      !readOptFloatArray(root, "boundsMin", prog.boundsMin) ||
      !readOptFloatArray(root, "boundsMax", prog.boundsMax)) {
    return R::Err(VfxSourceParseError::InvalidFieldType);
  }

  if (const auto* paramsVal = findField(root, "parameters")) {
    if (!paramsVal->isArray()) return R::Err(VfxSourceParseError::InvalidFieldType);
    for (const auto& pv : std::get<JsonArr>(paramsVal->data)) {
      if (!pv.isObject()) return R::Err(VfxSourceParseError::InvalidFieldType);
      const auto& po = std::get<JsonObj>(pv.data);
      VfxParameterDecl decl{};
      if (!readOptString(po, "id", decl.id) ||
          !readOptFloatArray(po, "defaultValue", decl.defaultValue) ||
          !readOptFloat(po, "minValue", decl.minValue) ||
          !readOptFloat(po, "maxValue", decl.maxValue)) {
        return R::Err(VfxSourceParseError::InvalidFieldType);
      }
      if (const auto* tv = findField(po, "type")) {
        if (!parseParamType(*tv, decl.type)) return R::Err(VfxSourceParseError::InvalidEnum);
      }
      prog.parameters.push_back(std::move(decl));
    }
  }

  const auto* emittersVal = findField(root, "emitters");
  if (!emittersVal || !emittersVal->isArray()) return R::Err(VfxSourceParseError::InvalidFieldType);
  std::vector<PendingSubEmitterRef> pendingSubRefs;
  for (const auto& ev : std::get<JsonArr>(emittersVal->data)) {
    if (!ev.isObject()) return R::Err(VfxSourceParseError::InvalidFieldType);
    const auto& eo = std::get<JsonObj>(ev.data);
    VfxEmitterProgram e{};
    e.colorOverLifeLut = makeIdentityVfxColorLut();
    if (!readOptString(eo, "id", e.id) ||
        !readOptBool(eo, "enabled", e.enabled) ||
        !readOptU8(eo, "flipbookCols", e.flipbookCols) ||
        !readOptU8(eo, "flipbookRows", e.flipbookRows) ||
        !readOptU32(eo, "startTick", e.startTick) ||
        !readOptU32(eo, "burstCount", e.burstCount) ||
        !readOptFloat(eo, "ratePerSecond", e.ratePerSecond) ||
        !readOptU32(eo, "emitDurationTicks", e.emitDurationTicks) ||
        !readOptU32(eo, "loopCount", e.loopCount) ||
        !readOptU32(eo, "loopPeriodTicks", e.loopPeriodTicks) ||
        !readOptU32(eo, "capacity", e.capacity) ||
        !readOptFloatArray(eo, "localOffset", e.localOffset) ||
        !readOptFloat(eo, "shapeRadius", e.shapeRadius) ||
        !readOptFloat(eo, "coneAngleRadians", e.coneAngleRadians) ||
        !readOptFloat(eo, "speedMin", e.speedMin) ||
        !readOptFloat(eo, "speedMax", e.speedMax) ||
        !readOptFloat(eo, "tiltMinRadians", e.tiltMinRadians) ||
        !readOptFloat(eo, "tiltMaxRadians", e.tiltMaxRadians) ||
        !readOptU32(eo, "lifeTicksMin", e.lifeTicksMin) ||
        !readOptU32(eo, "lifeTicksMax", e.lifeTicksMax) ||
        !readOptFloat(eo, "sizeMin", e.sizeMin) ||
        !readOptFloat(eo, "sizeMax", e.sizeMax) ||
        !readOptFloat(eo, "rotationMinRadians", e.rotationMinRadians) ||
        !readOptFloat(eo, "rotationMaxRadians", e.rotationMaxRadians) ||
        !readOptFloatArray(eo, "baseColorRgba", e.baseColorRgba) ||
        !readOptFloat(eo, "hdrIntensity", e.hdrIntensity) ||
        !readOptFloatArray(eo, "gravity", e.gravity) ||
        !readOptFloat(eo, "drag", e.drag) ||
        !readOptFloat(eo, "angularVelocityMin", e.angularVelocityMin) ||
        !readOptFloat(eo, "angularVelocityMax", e.angularVelocityMax) ||
        !readOptFloat(eo, "stretchFactor", e.stretchFactor) ||
        !readOptFloat(eo, "stretchMinLength", e.stretchMinLength) ||
        !readOptFloat(eo, "flipbookFps", e.flipbookFps) ||
        !readOptFloat(eo, "buoyancy", e.buoyancy) ||
        !readOptFloatArray(eo, "sizeOverLifeLut", e.sizeOverLifeLut) ||
        !readOptFloatArray(eo, "colorOverLifeLut", e.colorOverLifeLut) ||
        !readOptU32(eo, "textureSlotIndex", e.textureSlotIndex) ||
        !readOptFloat(eo, "intensityParamWeight", e.intensityParamWeight) ||
        !readOptFloat(eo, "tintParamWeight", e.tintParamWeight) ||
        !readOptBool(eo, "flipbookBlend", e.flipbookBlend) ||
        !readOptFloat(eo, "softFadeMeters", e.softFadeMeters) ||
        !readOptU32(eo, "ribbonMaxPoints", e.ribbonMaxPoints) ||
        !readOptFloat(eo, "ribbonMinSegmentDist", e.ribbonMinSegmentDist) ||
        !readOptFloat(eo, "ribbonTeleportDist", e.ribbonTeleportDist) ||
        !readOptFloat(eo, "ribbonUvTileLength", e.ribbonUvTileLength) ||
        !readOptFloat(eo, "ribbonWidth", e.ribbonWidth) ||
        !readOptBool(eo, "triggeredOnly", e.triggeredOnly) ||
        !readOptFloat(eo, "lightingInfluence", e.lightingInfluence) ||
        !readOptFloat(eo, "fogInfluence", e.fogInfluence) ||
        !readOptFloat(eo, "turbulenceStrength", e.turbulenceStrength) ||
        !readOptFloat(eo, "turbulenceFrequency", e.turbulenceFrequency) ||
        !readOptFloat(eo, "turbulenceScrollSpeed", e.turbulenceScrollSpeed) ||
        !readOptFloat(eo, "vortexStrength", e.vortexStrength) ||
        !readOptFloat(eo, "vortexPull", e.vortexPull) ||
        !readOptFloat(eo, "collisionPlaneY", e.collisionPlaneY) ||
        !readOptFloat(eo, "collisionBounce", e.collisionBounce) ||
        !readOptFloat(eo, "collisionFriction", e.collisionFriction) ||
        !readOptFloat(eo, "collisionRadius", e.collisionRadius) ||
        !readOptFloatArray(eo, "meshScale", e.meshScale) ||
        !readOptFloatArray(eo, "spinAxis", e.spinAxis) ||
        !readOptFloat(eo, "depthCollisionThickness", e.depthCollisionThickness)) {
      return R::Err(VfxSourceParseError::InvalidFieldType);
    }
    std::string customMeshGuidText;
    if (!readOptString(eo, "customMeshAssetGuid", customMeshGuidText)) {
      return R::Err(VfxSourceParseError::InvalidFieldType);
    }
    if (!customMeshGuidText.empty()) {
      const auto parsed = parseAssetGuid(customMeshGuidText);
      if (parsed.isErr()) return R::Err(VfxSourceParseError::InvalidProgram);
      e.customMeshAssetGuid = parsed.value();
    }
    if (const auto* sv = findField(eo, "space"); sv && !parseSpace(*sv, e.space)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* sv = findField(eo, "emitShape"); sv && !parseEmitShape(*sv, e.emitShape)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* sv = findField(eo, "renderMode"); sv && !parseRenderMode(*sv, e.renderMode)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* sv = findField(eo, "blendMode"); sv && !parseBlendMode(*sv, e.blendMode)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* sv = findField(eo, "proceduralShape"); sv && !parseProceduralShape(*sv, e.proceduralShape)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* sv = findField(eo, "collisionMode"); sv && !parseCollisionMode(*sv, e.collisionMode)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* sv = findField(eo, "meshShape"); sv && !parseMeshShape(*sv, e.meshShape)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* sv = findField(eo, "simulationTier"); sv && !parseSimulationTier(*sv, e.simulationTier)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* sv = findField(eo, "depthCollisionMode"); sv && !parseDepthCollisionMode(*sv, e.depthCollisionMode)) {
      return R::Err(VfxSourceParseError::InvalidEnum);
    }
    if (const auto* subVal = findField(eo, "subEmitters")) {
      if (!subVal->isArray()) return R::Err(VfxSourceParseError::InvalidFieldType);
      for (const auto& rv : std::get<JsonArr>(subVal->data)) {
        if (!rv.isObject()) return R::Err(VfxSourceParseError::InvalidFieldType);
        const auto& ro = std::get<JsonObj>(rv.data);
        VfxSubEmitterRule rule{};
        if (const auto* tv = findField(ro, "trigger")) {
          if (!parseSubEmitterTrigger(*tv, rule.trigger)) return R::Err(VfxSourceParseError::InvalidEnum);
        }
        if (!readOptU32(ro, "targetEmitterIndex", rule.targetEmitterIndex) ||
            !readOptU32(ro, "spawnCount", rule.spawnCount) ||
            !readOptFloat(ro, "probability", rule.probability) ||
            !readOptFloat(ro, "inheritVelocity", rule.inheritVelocity) ||
            !readOptBool(ro, "inheritColor", rule.inheritColor)) {
          return R::Err(VfxSourceParseError::InvalidFieldType);
        }
        std::string targetId;
        if (!readOptString(ro, "targetEmitterId", targetId)) {
          return R::Err(VfxSourceParseError::InvalidFieldType);
        }
        if (!targetId.empty()) {
          pendingSubRefs.push_back(PendingSubEmitterRef{
              .emitterIndex = prog.emitters.size(),
              .ruleIndex = e.subEmitters.size(),
              .targetEmitterId = std::move(targetId),
          });
        }
        e.subEmitters.push_back(rule);
      }
    }
    e.stableHash = computeVfxStableHash(e.id);
    prog.emitters.push_back(std::move(e));
  }

  for (const auto& ref : pendingSubRefs) {
    bool found = false;
    for (std::size_t idx = 0; idx < prog.emitters.size(); ++idx) {
      if (prog.emitters[idx].id == ref.targetEmitterId) {
        prog.emitters[ref.emitterIndex].subEmitters[ref.ruleIndex].targetEmitterIndex =
            static_cast<std::uint32_t>(idx);
        found = true;
        break;
      }
    }
    if (!found) return R::Err(VfxSourceParseError::InvalidProgram);
  }

  if (validateVfxProgram(prog).isErr()) return R::Err(VfxSourceParseError::InvalidProgram);
  return R::Ok(std::move(prog));
}

}  // namespace atlantis::asset_system
