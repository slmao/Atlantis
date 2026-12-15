#pragma once

#include <atlantis/cli/command_layer.h>

#include <atlantis/connection/text.h>

#include <array>
#include <charconv>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <initializer_list>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace atlantis::cli {

struct CommandLayer::Pending {
  enum class Kind { Write, Transaction, Step, Apply, RenderDoc };  // Plan 0065: Apply awaits Applied{generation}
  Kind kind = Kind::Write;
  std::string command;  // tree path
  // Writes
  std::vector<atlantis::world::access::Command> commands;
  atlantis::world::access::TransactionTicket tickets;
  atlantis::connection::SubscriptionId subscription;
  std::vector<atlantis::world::access::Event> seen;
  // Steps: filled by the control's completion
  std::shared_ptr<std::optional<atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>>>
      step;
  std::shared_ptr<std::optional<atlantis::connection::RenderDocCaptureResult>> renderDoc;
  bool capture = false;
  std::optional<atlantis::connection::authoring::ApplyReceipt> receipt;
};

namespace detail {

namespace ac = atlantis::connection::authoring;
namespace access = atlantis::world::access;
namespace connection = atlantis::connection;
namespace json = atlantis::connection::json;
namespace text = atlantis::connection::text;
using atlantis::asset_system::EntityGuid;
using json::Value;
using schema::FieldDescriptor;
using schema::FieldFlags;
using schema::PrimitiveKind;
using schema::TypeDescriptor;
using schema::TypeId;
using schema::TypeKind;

struct CommandLayerContext {
  CommandLayer& owner;
  connection::RuntimeConnection& connection;
  connection::RuntimeControl* control;
  QueryBatch* batch;
  std::function<EntityGuid()>& guidSource;
  std::unique_ptr<CommandLayer::Pending>& pending;
  CommandLayer::AssetsProvider& assetsProvider;
};

struct Leaf {
  std::string path;  // "Light.intensity"
  const FieldDescriptor* field = nullptr;
};

constexpr std::array<std::pair<FieldFlags, std::string_view>, 5> kFlagNames = {{
    {FieldFlags::Serializable, "serializable"},
    {FieldFlags::Editable, "editable"},
    {FieldFlags::AssetReference, "assetref"},
    {FieldFlags::EntityReference, "entityref"},
    {FieldFlags::Optional, "optional"},
}};

[[nodiscard]] Value viewportStampJson(connection::ViewportStamp stamp);
[[nodiscard]] Value viewportVisibilityJson(const connection::ViewportVisibility& state);
[[nodiscard]] Value alignmentFacesJson(const connection::AlignmentFaces& value);

[[nodiscard]] std::string formatFloat(float value);
[[nodiscard]] std::string formatId(std::uint64_t id);
[[nodiscard]] std::string_view kindName(TypeKind kind);
[[nodiscard]] std::string_view primitiveName(PrimitiveKind kind);
[[nodiscard]] std::string flagNames(FieldFlags flags);
[[nodiscard]] Value typeIdentity(const TypeDescriptor& type);
[[nodiscard]] Value floatValue(float value);
[[nodiscard]] Value jsonValue(std::span<const TypeDescriptor> schema, const FieldDescriptor& leaf,
                              const access::PropertyValue& value);
[[nodiscard]] bool sameBits(const access::PropertyValue& a, const access::PropertyValue& b);
[[nodiscard]] std::optional<Leaf> leafOf(std::span<const TypeDescriptor> schema, TypeId component,
                                         schema::FieldId field);
[[nodiscard]] std::string typeName(std::span<const TypeDescriptor> schema, TypeId id);

[[nodiscard]] Value subject(std::initializer_list<std::pair<const char*, Value>> facts);
[[nodiscard]] CliError usageError(std::string_view usage);
[[nodiscard]] CliError textError(text::TextError why, std::string_view token);
[[nodiscard]] CliError refusedError(access::AccessError why, Value facts);
[[nodiscard]] CliError plainError(std::string code, ErrorCategory category, std::string message, Value facts = {});
[[nodiscard]] std::string_view meshMaterialPreviewHint(connection::assets::MeshMaterialPreviewError error);
[[nodiscard]] Reply failed(std::string command, CliError error);
[[nodiscard]] Reply done(std::string command, std::string human, Value result);

[[nodiscard]] Value receiptJson(const ac::ApplyReceipt& receipt);
[[nodiscard]] Value applyRecordJson(const ac::ApplyRecord& record, bool flat = false);
[[nodiscard]] std::string environmentApplyMessage(const ac::ApplyRecord& record);
[[nodiscard]] Value applySnapshotJson(const ac::ApplySnapshot& snapshot);

[[nodiscard]] bool produces(const access::Command& command, const access::Event& event);
[[nodiscard]] std::string eventText(std::span<const TypeDescriptor> schema, const access::Event& event);
[[nodiscard]] Value eventJson(std::span<const TypeDescriptor> schema, const access::Event& event);
[[nodiscard]] connection::EventFilter filterFor(const std::vector<access::Command>& commands);
[[nodiscard]] Reply inspectSchemaType(std::string command, std::span<const TypeDescriptor> schema,
                                      const TypeDescriptor* type);

[[nodiscard]] std::string stepText(const connection::FrameReport& report, bool capture);
[[nodiscard]] Value floats(std::span<const float> values);
[[nodiscard]] Value stepJson(const connection::FrameReport& report, bool capture);
[[nodiscard]] Value floatsJson(std::span<const float> values);
[[nodiscard]] CliError controlError(connection::ControlError why);
[[nodiscard]] CliError overlayError(connection::ControlError why);

template <std::size_t N>
[[nodiscard]] inline std::optional<std::array<float, N>> parseFloats(std::span<const std::string_view> t,
                                                                     std::size_t at) {
  if (at + N > t.size()) return std::nullopt;
  std::array<float, N> out{};
  for (std::size_t k = 0; k < N; ++k) {
    const std::string_view textValue = t[at + k];
    float value = 0.0f;
    const auto [end, error] = std::from_chars(textValue.data(), textValue.data() + textValue.size(), value);
    if (error != std::errc{} || end != textValue.data() + textValue.size() || !std::isfinite(value)) {
      return std::nullopt;
    }
    out[k] = value;
  }
  return out;
}

[[nodiscard]] std::optional<Reply> runAssetCommand(CommandLayerContext& ctx, std::span<const std::string_view> t,
                                                   std::string_view line);
[[nodiscard]] std::optional<Reply> runWorldCommand(CommandLayerContext& ctx, std::span<const std::string_view> t,
                                                   std::string_view line);
[[nodiscard]] std::optional<Reply> runRuntimeCommand(CommandLayerContext& ctx, std::span<const std::string_view> t,
                                                     std::string_view line);

}  // namespace detail

}  // namespace atlantis::cli
