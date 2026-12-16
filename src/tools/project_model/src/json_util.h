#pragma once

#include <atlantis/result.h>

#include <cstddef>
#include <string>
#include <string_view>
#include <utility>
#include <variant>
#include <vector>

namespace atlantis::tools::project_model::detail {

class JsonValue;
using JsonArray = std::vector<JsonValue>;
using JsonObject = std::vector<std::pair<std::string, JsonValue>>;

// Minimal strict JSON DOM private to project_model.
class JsonValue {
 public:
  JsonValue() : storage_(nullptr) {}
  explicit JsonValue(std::nullptr_t) : storage_(nullptr) {}
  explicit JsonValue(bool v) : storage_(v) {}
  explicit JsonValue(double v) : storage_(v) {}
  explicit JsonValue(std::string v) : storage_(std::move(v)) {}
  explicit JsonValue(JsonArray v) : storage_(std::move(v)) {}
  explicit JsonValue(JsonObject v) : storage_(std::move(v)) {}

  [[nodiscard]] bool isNull() const noexcept { return std::holds_alternative<std::nullptr_t>(storage_); }
  [[nodiscard]] bool isBool() const noexcept { return std::holds_alternative<bool>(storage_); }
  [[nodiscard]] bool isNumber() const noexcept { return std::holds_alternative<double>(storage_); }
  [[nodiscard]] bool isString() const noexcept { return std::holds_alternative<std::string>(storage_); }
  [[nodiscard]] bool isArray() const noexcept { return std::holds_alternative<JsonArray>(storage_); }
  [[nodiscard]] bool isObject() const noexcept { return std::holds_alternative<JsonObject>(storage_); }

  [[nodiscard]] bool asBool() const { return std::get<bool>(storage_); }
  [[nodiscard]] double asNumber() const { return std::get<double>(storage_); }
  [[nodiscard]] const std::string& asString() const { return std::get<std::string>(storage_); }
  [[nodiscard]] const JsonArray& asArray() const { return std::get<JsonArray>(storage_); }
  [[nodiscard]] const JsonObject& asObject() const { return std::get<JsonObject>(storage_); }

  [[nodiscard]] const JsonValue* find(std::string_view key) const noexcept {
    if (!isObject()) return nullptr;
    for (const auto& [k, v] : std::get<JsonObject>(storage_)) {
      if (k == key) return &v;
    }
    return nullptr;
  }

 private:
  std::variant<std::nullptr_t, bool, double, std::string, JsonArray, JsonObject> storage_;
};

[[nodiscard]] atlantis::Result<JsonValue, std::string> parseJson(std::string_view input);
[[nodiscard]] std::string escapeJsonString(std::string_view text);

}  // namespace atlantis::tools::project_model::detail
