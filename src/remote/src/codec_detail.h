#pragma once

#include "codec.h"

#include <array>
#include <cstddef>
#include <optional>
#include <string>
#include <string_view>

namespace atlantis::remote::codec::detail {

using atlantis::asset_system::AssetGuid;
using atlantis::asset_system::EntityGuid;

constexpr std::string_view kNilGuid = "00000000-0000-0000-0000-000000000000";

[[nodiscard]] inline const Value* member(const Value& object, std::string_view key) { return object.find(key); }

[[nodiscard]] inline std::optional<std::string_view> kindOf(const Value& value) {
  const Value* kind = member(value, "kind");
  if (kind == nullptr || !kind->isString()) return std::nullopt;
  return std::string_view(kind->asString());
}

template <std::size_t N>
[[nodiscard]] inline Value encodeVector(const std::array<float, N>& v) {
  Value out = Value::array();
  for (const float x : v) out.push(encodeFloat(x));
  return out;
}

template <std::size_t N>
[[nodiscard]] inline std::optional<std::array<float, N>> decodeVector(const Value& value) {
  if (!value.isArray() || value.asArray().size() != N) return std::nullopt;
  std::array<float, N> out{};
  for (std::size_t i = 0; i < N; ++i) {
    const auto x = decodeFloat(value.asArray()[i]);
    if (!x) return std::nullopt;
    out[i] = *x;
  }
  return out;
}

template <std::size_t N>
[[nodiscard]] inline Value encodeFloats(const std::array<float, N>& values) {
  return encodeVector(values);
}

[[nodiscard]] inline std::optional<float> floatMember(const Value& object, std::string_view key) {
  const Value* value = member(object, key);
  if (value == nullptr) return std::nullopt;
  return decodeFloat(*value);
}

template <std::size_t N>
[[nodiscard]] inline std::optional<std::array<float, N>> floatsMember(const Value& object, std::string_view key) {
  const Value* value = member(object, key);
  if (value == nullptr) return std::nullopt;
  return decodeVector<N>(*value);
}

[[nodiscard]] inline Value encodeSky(bool black) { return Value::string(black ? "black" : "default"); }

[[nodiscard]] inline std::optional<bool> decodeSky(const Value* field) {
  if (field && field->isString()) {
    if (field->asString() == "black") return true;
    if (field->asString() == "default") return false;
  }
  return std::nullopt;
}

[[nodiscard]] inline Value encodeEnvironmentChoice(const authoring::SceneEnvironmentChoice& choice) {
  return choice.asset ? encodeAsset(*choice.asset) : Value();
}

[[nodiscard]] inline std::optional<authoring::SceneEnvironmentChoice> decodeEnvironmentChoice(const Value& value) {
  if (value.isNull()) return authoring::SceneEnvironmentChoice{};
  const auto asset = decodeAsset(value);
  if (!asset || *asset == AssetGuid{}) return std::nullopt;
  return authoring::SceneEnvironmentChoice{*asset};
}

[[nodiscard]] inline std::optional<connection::assets::AssetType> decodeAssetType(const Value& value) {
  if (!value.isString()) return std::nullopt;
  using connection::assets::AssetType;
  for (const auto type :
       {AssetType::Mesh, AssetType::Texture, AssetType::Material, AssetType::Scene, AssetType::Environment}) {
    if (value.asString() == connection::assets::toString(type)) return type;
  }
  return std::nullopt;
}

}  // namespace atlantis::remote::codec::detail
