#include "json_util.h"

#include <charconv>
#include <cstdint>

namespace atlantis::tools::project_model::detail {

namespace {

constexpr std::size_t kMaxInputBytes = 4u * 1024u * 1024u;
constexpr std::size_t kMaxDepth = 32u;

using JsonRes = atlantis::Result<JsonValue, std::string>;
using StrRes = atlantis::Result<std::string, std::string>;

class Parser {
 public:
  explicit Parser(std::string_view src) : src_(src) {}

  JsonRes parse() {
    if (src_.size() > kMaxInputBytes) return JsonRes::Err("JSON input exceeds size limit");
    skipWs();
    if (pos_ >= src_.size()) return JsonRes::Err("empty JSON input");
    auto val = parseValue(0);
    if (val.isErr()) return val;
    skipWs();
    if (pos_ != src_.size()) return JsonRes::Err("trailing content after JSON value");
    return val;
  }

 private:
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

  JsonRes parseValue(std::size_t depth) {
    if (depth > kMaxDepth) return JsonRes::Err("JSON nesting too deep");
    skipWs();
    if (pos_ >= src_.size()) return JsonRes::Err("unexpected end of JSON input");
    const char c = src_[pos_];
    if (c == '{') return parseObject(depth + 1);
    if (c == '[') return parseArray(depth + 1);
    if (c == '"') {
      auto s = parseString();
      if (s.isErr()) return JsonRes::Err(s.error());
      return JsonRes::Ok(JsonValue(std::move(s.value())));
    }
    if (c == 't') return parseLiteral("true", JsonValue(true));
    if (c == 'f') return parseLiteral("false", JsonValue(false));
    if (c == 'n') return parseLiteral("null", JsonValue(nullptr));
    if (c == '-' || (c >= '0' && c <= '9')) return parseNumber();
    return JsonRes::Err("unexpected JSON token");
  }

  JsonRes parseLiteral(std::string_view lit, JsonValue value) {
    if (src_.substr(pos_, lit.size()) != lit) return JsonRes::Err("invalid JSON literal");
    pos_ += lit.size();
    return JsonRes::Ok(std::move(value));
  }

  StrRes parseString() {
    ++pos_;  // consume opening quote
    std::string out;
    while (pos_ < src_.size()) {
      const char c = src_[pos_++];
      if (c == '"') return StrRes::Ok(std::move(out));
      if (static_cast<unsigned char>(c) < 0x20u) return StrRes::Err("unescaped control character");
      if (c != '\\') {
        out.push_back(c);
        continue;
      }
      if (pos_ >= src_.size()) return StrRes::Err("unterminated escape sequence");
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
        default: return StrRes::Err("unsupported escape sequence");
      }
    }
    return StrRes::Err("unterminated JSON string");
  }

  JsonRes parseNumber() {
    const std::size_t start = pos_;
    if (src_[pos_] == '-') ++pos_;
    if (pos_ >= src_.size() || src_[pos_] < '0' || src_[pos_] > '9') {
      return JsonRes::Err("invalid JSON number");
    }
    if (src_[pos_] == '0') {
      ++pos_;
    } else {
      while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
    }
    if (pos_ < src_.size() && src_[pos_] == '.') {
      ++pos_;
      if (pos_ >= src_.size() || src_[pos_] < '0' || src_[pos_] > '9') {
        return JsonRes::Err("invalid JSON fractional number");
      }
      while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
    }
    if (pos_ < src_.size() && (src_[pos_] == 'e' || src_[pos_] == 'E')) {
      ++pos_;
      if (pos_ < src_.size() && (src_[pos_] == '+' || src_[pos_] == '-')) ++pos_;
      if (pos_ >= src_.size() || src_[pos_] < '0' || src_[pos_] > '9') {
        return JsonRes::Err("invalid JSON exponent");
      }
      while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
    }
    double value = 0.0;
    const auto [ptr, ec] = std::from_chars(src_.data() + start, src_.data() + pos_, value);
    if (ec != std::errc{} || ptr != src_.data() + pos_) {
      return JsonRes::Err("JSON number out of range");
    }
    return JsonRes::Ok(JsonValue(value));
  }

  JsonRes parseArray(std::size_t depth) {
    ++pos_;  // consume '['
    JsonArray items;
    skipWs();
    if (pos_ < src_.size() && src_[pos_] == ']') {
      ++pos_;
      return JsonRes::Ok(JsonValue(std::move(items)));
    }
    while (pos_ < src_.size()) {
      auto item = parseValue(depth);
      if (item.isErr()) return item;
      items.push_back(std::move(item.value()));
      skipWs();
      if (pos_ < src_.size() && src_[pos_] == ',') {
        ++pos_;
        continue;
      }
      if (pos_ < src_.size() && src_[pos_] == ']') {
        ++pos_;
        return JsonRes::Ok(JsonValue(std::move(items)));
      }
      return JsonRes::Err("expected ',' or ']' in JSON array");
    }
    return JsonRes::Err("unterminated JSON array");
  }

  JsonRes parseObject(std::size_t depth) {
    ++pos_;  // consume '{'
    JsonObject members;
    skipWs();
    if (pos_ < src_.size() && src_[pos_] == '}') {
      ++pos_;
      return JsonRes::Ok(JsonValue(std::move(members)));
    }
    while (pos_ < src_.size()) {
      skipWs();
      if (pos_ >= src_.size() || src_[pos_] != '"') return JsonRes::Err("expected JSON object key");
      auto key = parseString();
      if (key.isErr()) return JsonRes::Err(key.error());
      skipWs();
      if (pos_ >= src_.size() || src_[pos_] != ':') return JsonRes::Err("expected ':' after key");
      ++pos_;
      auto value = parseValue(depth);
      if (value.isErr()) return value;
      bool replaced = false;
      for (auto& [k, v] : members) {
        if (k == key.value()) {
          v = std::move(value.value());
          replaced = true;
          break;
        }
      }
      if (!replaced) members.emplace_back(std::move(key.value()), std::move(value.value()));
      skipWs();
      if (pos_ < src_.size() && src_[pos_] == ',') {
        ++pos_;
        continue;
      }
      if (pos_ < src_.size() && src_[pos_] == '}') {
        ++pos_;
        return JsonRes::Ok(JsonValue(std::move(members)));
      }
      return JsonRes::Err("expected ',' or '}' in JSON object");
    }
    return JsonRes::Err("unterminated JSON object");
  }

  std::string_view src_;
  std::size_t pos_ = 0;
};

}  // namespace

atlantis::Result<JsonValue, std::string> parseJson(std::string_view input) {
  Parser parser(input);
  return parser.parse();
}

std::string escapeJsonString(std::string_view text) {
  std::string out;
  out.reserve(text.size() + 2);
  out.push_back('"');
  for (const unsigned char c : text) {
    switch (c) {
      case '"': out.append("\\\""); break;
      case '\\': out.append("\\\\"); break;
      case '\b': out.append("\\b"); break;
      case '\f': out.append("\\f"); break;
      case '\n': out.append("\\n"); break;
      case '\r': out.append("\\r"); break;
      case '\t': out.append("\\t"); break;
      default:
        if (c < 0x20u) {
          static constexpr char kHex[] = "0123456789abcdef";
          out.append("\\u00");
          out.push_back(kHex[(c >> 4u) & 0x0Fu]);
          out.push_back(kHex[c & 0x0Fu]);
        } else {
          out.push_back(static_cast<char>(c));
        }
        break;
    }
  }
  out.push_back('"');
  return out;
}

}  // namespace atlantis::tools::project_model::detail
