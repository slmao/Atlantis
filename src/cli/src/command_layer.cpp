#include <atlantis/cli/command_layer.h>

#include <atlantis/connection/text.h>

#include <algorithm>
#include <array>
#include <charconv>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <limits>
#include <optional>
#include <random>
#include <span>
#include <string_view>
#include <type_traits>
#include <utility>
#include <variant>

namespace atlantis::cli {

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

std::string_view toString(ErrorCategory category) noexcept {
  switch (category) {
    case ErrorCategory::Text: return "text";
    case ErrorCategory::Usage: return "usage";
    case ErrorCategory::Refused: return "refused";
    case ErrorCategory::Connection: return "connection";
    case ErrorCategory::Runtime: return "runtime";
  }
  return "usage";
}

int exitCode(ErrorCategory category) noexcept {
  switch (category) {
    case ErrorCategory::Refused: return 1;
    case ErrorCategory::Text:
    case ErrorCategory::Usage: return 2;
    case ErrorCategory::Connection: return 3;
    case ErrorCategory::Runtime: return 4;
  }
  return 2;
}

std::vector<std::string_view> tokenize(std::string_view line) {
  std::vector<std::string_view> tokens;
  std::size_t i = 0;
  const auto isSpace = [](char c) { return c == ' ' || c == '\t' || c == '\r' || c == '\n'; };
  while (i < line.size()) {
    while (i < line.size() && isSpace(line[i])) ++i;
    const std::size_t start = i;
    while (i < line.size() && !isSpace(line[i])) ++i;
    if (i > start) tokens.push_back(line.substr(start, i - start));
  }
  return tokens;
}

namespace {

Value alignmentFacesJson(const connection::AlignmentFaces& value);

Value viewportStampJson(connection::ViewportStamp stamp) {
  auto out = Value::object();
  out.set("sceneGeneration", Value::number(stamp.sceneGeneration));
  out.set("revision", Value::number(stamp.revision));
  return out;
}

Value viewportVisibilityJson(const connection::ViewportVisibility& state) {
  auto out = viewportStampJson(state.stamp);
  out.set("presented", Value::boolean(state.presented));
  using O = connection::ViewportOwner;
  out.set("owner", Value::string(state.owner == O::Caller ? "Caller" : state.owner == O::Other ? "Other" : "None"));
  Value policy;
  if (state.policy) {
    const auto list = [](const auto& members) {
      auto result = Value::array();
      for (const auto& id : members) result.push(Value::string(text::formatEntity(id)));
      return result;
    };
    policy = Value::object();
    policy.set("hidden", list(state.policy->hidden));
    policy.set("locked", list(state.policy->locked));
    policy.set("isolated", state.policy->isolated ? list(*state.policy->isolated) : Value{});
  }
  out.set("policy",std::move(policy));
  return out;
}

// --- Formatting --------------------------------------------------------------

// %.9g, as Spec 0054's text forms print floats.
[[nodiscard]] std::string formatFloat(float value) {
  std::array<char, 32> buffer{};
  std::snprintf(buffer.data(), buffer.size(), "%.9g", static_cast<double>(value));
  return std::string(buffer.data());
}

[[nodiscard]] std::string formatId(std::uint64_t id) {
  std::array<char, 24> buffer{};
  std::snprintf(buffer.data(), buffer.size(), "0x%016llx", static_cast<unsigned long long>(id));
  return std::string(buffer.data());
}

[[nodiscard]] std::string_view kindName(TypeKind kind) {
  switch (kind) {
    case TypeKind::Primitive: return "primitive";
    case TypeKind::Struct: return "struct";
    case TypeKind::Enum: return "enum";
  }
  return "?";
}

[[nodiscard]] std::string_view primitiveName(PrimitiveKind kind) {
  switch (kind) {
    case PrimitiveKind::UInt64: return "uint64";
    case PrimitiveKind::Float32: return "float32";
    case PrimitiveKind::Vec3Float32: return "vec3";
    case PrimitiveKind::Vec4Float32: return "vec4";
    case PrimitiveKind::AssetGuid: return "assetguid";
    case PrimitiveKind::EntityGuid: return "entityguid";
  }
  return "?";
}

constexpr std::array<std::pair<FieldFlags, std::string_view>, 5> kFlagNames = {{
    {FieldFlags::Serializable, "serializable"},
    {FieldFlags::Editable, "editable"},
    {FieldFlags::AssetReference, "assetref"},
    {FieldFlags::EntityReference, "entityref"},
    {FieldFlags::Optional, "optional"},
}};

[[nodiscard]] std::string flagNames(FieldFlags flags) {
  std::string out;
  for (const auto& [flag, name] : kFlagNames) {
    if (!schema::hasFlags(flags, flag)) continue;
    if (!out.empty()) out += ',';
    out += name;
  }
  return out.empty() ? "-" : out;
}

// Spec 0055 ruling Q3: a type's identity.
[[nodiscard]] Value typeIdentity(const TypeDescriptor& type) {
  Value out = Value::object();
  out.set("name", Value::string(std::string(text::shortName(type.name))));
  out.set("qualified", Value::string(std::string(type.name)));
  out.set("typeId", Value::string(formatId(type.id.value)));
  return out;
}

[[nodiscard]] Value floatValue(float value) {
  if (!std::isfinite(value)) return Value::string(std::isnan(value) ? "nan" : (value > 0 ? "inf" : "-inf"));
  return Value::number(value);
}

// Spec 0055 ruling Q3's value table.
[[nodiscard]] Value jsonValue(std::span<const TypeDescriptor> schema, const FieldDescriptor& leaf,
                              const access::PropertyValue& value) {
  return std::visit(
      [&](const auto& v) -> Value {
        using V = std::decay_t<decltype(v)>;
        if constexpr (std::is_same_v<V, std::uint64_t>) {
          return Value::string(std::to_string(v));
        } else if constexpr (std::is_same_v<V, float>) {
          return floatValue(v);
        } else if constexpr (std::is_same_v<V, std::array<float, 3>> || std::is_same_v<V, std::array<float, 4>>) {
          Value out = Value::array();
          for (const float component : v) out.push(floatValue(component));
          return out;
        } else if constexpr (std::is_same_v<V, atlantis::asset_system::AssetGuid> || std::is_same_v<V, EntityGuid>) {
          return Value::string(v == V{} ? std::string("00000000-0000-0000-0000-000000000000")
                                        : atlantis::asset_system::toString(v));
        } else if constexpr (std::is_same_v<V, access::EnumValue>) {
          Value out = Value::object();
          std::string name;
          if (const TypeDescriptor* enumType = text::findType(schema, leaf.type)) {
            for (const auto& constant : enumType->constants) {
              if (constant.value == v.value) name = std::string(constant.name);
            }
          }
          out.set("name", name.empty() ? Value() : Value::string(name));
          out.set("value", Value::number(v.value));
          return out;
        } else {
          static_assert(std::is_same_v<V, access::Absent>);
          return Value();
        }
      },
      value);
}

// Bitwise equality (Plan 0055 P9, J5: float equality is bitwise after parse).
[[nodiscard]] bool sameBits(const access::PropertyValue& a, const access::PropertyValue& b) {
  if (a.index() != b.index()) return false;
  return std::visit(
      [&](const auto& x) {
        using V = std::decay_t<decltype(x)>;
        const V& y = std::get<V>(b);
        if constexpr (std::is_same_v<V, float> || std::is_same_v<V, std::array<float, 3>> ||
                      std::is_same_v<V, std::array<float, 4>>) {
          return std::memcmp(&x, &y, sizeof(V)) == 0;
        } else {
          return x == y;
        }
      },
      a);
}

struct Leaf {
  std::string path;  // "Light.intensity"
  const FieldDescriptor* field = nullptr;
};

[[nodiscard]] std::optional<Leaf> leafOf(std::span<const TypeDescriptor> schema, TypeId component,
                                         schema::FieldId field) {
  for (const text::LeafPath& leaf : text::leavesOf(schema, component)) {
    if (leaf.leaf->id == field) return Leaf{leaf.path, leaf.leaf};
  }
  return std::nullopt;
}

[[nodiscard]] std::string typeName(std::span<const TypeDescriptor> schema, TypeId id) {
  const TypeDescriptor* type = text::findType(schema, id);
  return type ? std::string(text::shortName(type->name)) : "?";
}

// --- Errors -------------------------------------------------------------------

[[nodiscard]] Value subject(std::initializer_list<std::pair<const char*, Value>> facts) {
  Value out = Value::object();
  for (const auto& [key, value] : facts) out.set(key, value);
  return out;
}

[[nodiscard]] CliError usageError(std::string_view usage) {
  return CliError{"Usage", ErrorCategory::Usage, std::string(usage),
                  subject({{"usage", Value::string(std::string(usage))}}), "error: usage: " + std::string(usage)};
}

[[nodiscard]] CliError textError(text::TextError why, std::string_view token) {
  return CliError{std::string(text::toString(why)), ErrorCategory::Text,
                  std::string(text::toString(why)) + " in '" + std::string(token) + "'",
                  subject({{"token", Value::string(std::string(token))}}),
                  "error: " + std::string(text::toString(why)) + " '" + std::string(token) + "'"};
}

[[nodiscard]] CliError refusedError(access::AccessError why, Value facts) {
  return CliError{std::string(access::toString(why)), ErrorCategory::Refused,
                  "the Runtime World refused it: " + std::string(access::toString(why)), std::move(facts),
                  "refused " + std::string(access::toString(why))};
}

[[nodiscard]] CliError plainError(std::string code, ErrorCategory category, std::string message, Value facts = {}) {
  std::string line = "error: " + message;
  return CliError{std::move(code), category, std::move(message), facts.isNull() ? Value::object() : std::move(facts),
                  std::move(line)};
}

[[nodiscard]] std::string_view meshMaterialPreviewHint(connection::assets::MeshMaterialPreviewError error) {
  using Error = connection::assets::MeshMaterialPreviewError;
  switch (error) {
    case Error::Unsupported: return "Connect to a Runtime with mesh and material preview support.";
    case Error::Unavailable: return "Reconnect to a Runtime with a usable preview renderer.";
    case Error::Busy: return "Retry when the Runtime is ready.";
    case Error::CatalogUnavailable: return "Repair the cooked catalog and restart the Runtime.";
    case Error::UnknownMesh:
    case Error::NotMesh: return "Choose a mesh GUID from asset list.";
    case Error::UnknownMaterial:
    case Error::NotMaterial: return "Choose a material GUID from asset list.";
    case Error::InvalidMesh: return "Repair or recook the mesh.";
    case Error::InvalidMaterial: return "Repair or recook the material.";
    case Error::UnsupportedMaterial: return "Choose opaque PbrDirectLit with one sRGB RGBA8 base-color texture.";
    case Error::DependencyUnavailable: return "Repair the cooked base-color texture dependency.";
    case Error::IncompatiblePair: return "Choose a mesh that can be framed with the required vertex layout.";
    case Error::TooLarge: return "Choose a mesh and material within the preview limits.";
    case Error::RenderFailed: return "Check the Runtime log before retrying.";
  }
  return {};
}

[[nodiscard]] Reply failed(std::string command, CliError error) {
  Reply reply;
  reply.command = std::move(command);
  reply.outcome = error.category == ErrorCategory::Refused ? Outcome::Refused : Outcome::Error;
  reply.text = error.text + "\n";
  reply.error = std::move(error);
  return reply;
}

[[nodiscard]] Reply done(std::string command, std::string human, Value result) {
  Reply reply;
  reply.command = std::move(command);
  reply.outcome = Outcome::Done;
  reply.text = std::move(human);
  reply.result = std::move(result);
  return reply;
}

Value receiptJson(const ac::ApplyReceipt& receipt) {
  Value out = Value::object(); out.set("id", Value::string(ac::toString(receipt.id)));
  out.set("documentRevision", Value::number(receipt.documentRevision)); return out;
}
Value applyRecordJson(const ac::ApplyRecord& record, bool flat = false) {
  Value out = flat ? receiptJson(record.receipt) : Value::object();
  if (!flat) out.set("receipt", receiptJson(record.receipt));
  out.set("state", Value::string(std::string(ac::toString(record.state))));
  if (record.generation) out.set("generation", Value::number(*record.generation));
  if (record.error) out.set("error", Value::string(std::string(ac::toString(*record.error))));
  if (record.environmentDetail) {
    const auto& detail = *record.environmentDetail;
    auto json = Value::object();
    json.set("requested", detail.requested.asset ? Value::string(asset_system::toString(*detail.requested.asset)) : Value());
    json.set("reason", Value::string(std::string(ac::toString(detail.failure))));
    out.set("environmentDetail", std::move(json));
  }
  if (record.supersededBy) out.set("supersededBy", Value::string(ac::toString(*record.supersededBy)));
  return out;
}
std::string environmentApplyMessage(const ac::ApplyRecord& record) {
  if (!record.environmentDetail) return {};
  const auto& detail = *record.environmentDetail;
  std::string text = " for scene environment " +
      (detail.requested.asset ? asset_system::toString(*detail.requested.asset) : "Inherit") +
      ": " + std::string(ac::toString(detail.failure));
  if (detail.failure == ac::SceneEnvironmentFailure::BuildOpenRequired)
    text += ". Save and activate it through independent Saved Scenes Build/Open.";
  return text;
}
Value applySnapshotJson(const ac::ApplySnapshot& snapshot) {
  Value out = Value::object();
  out.set("currentDocumentRevision", snapshot.currentDocumentRevision ? Value::number(*snapshot.currentDocumentRevision) : Value());
  out.set("request", snapshot.request ? applyRecordJson(*snapshot.request) : Value());
  Value projected;
  if (snapshot.projection) { projected = Value::object(); projected.set("receipt", receiptJson(snapshot.projection->receipt));
    projected.set("generation", Value::number(snapshot.projection->generation)); }
  out.set("projection", std::move(projected)); return out;
}

class SequentialQueries final : public QueryBatch {
 public:
  explicit SequentialQueries(connection::RuntimeConnection& connection) : connection_(connection) {}
  std::vector<atlantis::Result<std::vector<TypeId>, access::AccessError>> listComponents(
      std::span<const EntityGuid> entities) override {
    std::vector<atlantis::Result<std::vector<TypeId>, access::AccessError>> out;
    for (const EntityGuid& entity : entities) out.push_back(connection_.listComponents(entity));
    return out;
  }
  std::vector<atlantis::Result<access::PropertyValue, access::AccessError>> getProperties(
      std::span<const access::PropertyAddress> addresses) override {
    std::vector<atlantis::Result<access::PropertyValue, access::AccessError>> out;
    for (const access::PropertyAddress& address : addresses) out.push_back(connection_.getProperty(address));
    return out;
  }

 private:
  connection::RuntimeConnection& connection_;
};

// RFC 9562 version 4: 122 random bits.
[[nodiscard]] EntityGuid randomGuid() {
  std::random_device device;
  EntityGuid guid;
  for (std::size_t i = 0; i < guid.bytes.size(); i += 4) {
    const std::uint32_t bits = device();
    for (std::size_t b = 0; b < 4; ++b) guid.bytes[i + b] = static_cast<std::byte>((bits >> (b * 8)) & 0xFF);
  }
  guid.bytes[6] = static_cast<std::byte>((static_cast<unsigned>(guid.bytes[6]) & 0x0F) | 0x40);
  guid.bytes[8] = static_cast<std::byte>((static_cast<unsigned>(guid.bytes[8]) & 0x3F) | 0x80);
  return guid;
}

// --- Events -------------------------------------------------------------------

// Whether `event` is the one `command` produces when applied.
[[nodiscard]] bool produces(const access::Command& command, const access::Event& event) {
  return std::visit(
      [&](const auto& c) {
        using C = std::decay_t<decltype(c)>;
        if constexpr (std::is_same_v<C, access::CreateEntity>) {
          const auto* e = std::get_if<access::EntityCreated>(&event);
          return e != nullptr && e->entity == c.entity;
        } else if constexpr (std::is_same_v<C, access::DestroyEntity>) {
          const auto* e = std::get_if<access::EntityDestroyed>(&event);
          return e != nullptr && e->entity == c.entity;
        } else if constexpr (std::is_same_v<C, access::AddComponent>) {
          const auto* e = std::get_if<access::ComponentAdded>(&event);
          return e != nullptr && e->entity == c.entity && e->component == c.component;
        } else if constexpr (std::is_same_v<C, access::RemoveComponent>) {
          const auto* e = std::get_if<access::ComponentRemoved>(&event);
          return e != nullptr && e->entity == c.entity && e->component == c.component;
        } else {
          const auto* e = std::get_if<access::PropertyChanged>(&event);
          return e != nullptr && e->address == c.address && sameBits(e->value, c.value);
        }
      },
      command);
}

[[nodiscard]] std::string eventText(std::span<const TypeDescriptor> schema, const access::Event& event) {
  return std::visit(
      [&](const auto& e) -> std::string {
        using E = std::decay_t<decltype(e)>;
        if constexpr (std::is_same_v<E, access::EntityCreated>) {
          return "created " + text::formatEntity(e.entity);
        } else if constexpr (std::is_same_v<E, access::EntityDestroyed>) {
          return "destroyed " + text::formatEntity(e.entity);
        } else if constexpr (std::is_same_v<E, access::ComponentAdded>) {
          return "added " + text::formatEntity(e.entity) + " " + typeName(schema, e.component);
        } else if constexpr (std::is_same_v<E, access::ComponentRemoved>) {
          return "removed " + text::formatEntity(e.entity) + " " + typeName(schema, e.component);
        } else {
          const auto leaf = leafOf(schema, e.address.component, e.address.field);
          if (!leaf) return text::formatEntity(e.address.entity) + " ? = ?";
          return text::formatEntity(e.address.entity) + " " + leaf->path + " = " +
                 text::formatValue(schema, *leaf->field, e.value);
        }
      },
      event);
}

[[nodiscard]] Value eventJson(std::span<const TypeDescriptor> schema, const access::Event& event) {
  Value out = Value::object();
  std::visit(
      [&](const auto& e) {
        using E = std::decay_t<decltype(e)>;
        if constexpr (std::is_same_v<E, access::EntityCreated> || std::is_same_v<E, access::EntityDestroyed>) {
          out.set("kind", Value::string(std::is_same_v<E, access::EntityCreated> ? "EntityCreated" : "EntityDestroyed"));
          out.set("guid", Value::string(text::formatEntity(e.entity)));
        } else if constexpr (std::is_same_v<E, access::ComponentAdded> || std::is_same_v<E, access::ComponentRemoved>) {
          out.set("kind",
                  Value::string(std::is_same_v<E, access::ComponentAdded> ? "ComponentAdded" : "ComponentRemoved"));
          out.set("guid", Value::string(text::formatEntity(e.entity)));
          const TypeDescriptor* type = text::findType(schema, e.component);
          out.set("component", type ? typeIdentity(*type) : Value::string(formatId(e.component.value)));
        } else {
          out.set("kind", Value::string("PropertyChanged"));
          out.set("guid", Value::string(text::formatEntity(e.address.entity)));
          const auto leaf = leafOf(schema, e.address.component, e.address.field);
          out.set("path", leaf ? Value::string(leaf->path) : Value());
          out.set("value", leaf ? jsonValue(schema, *leaf->field, e.value) : Value());
        }
      },
      event);
  return out;
}

[[nodiscard]] connection::EventFilter filterFor(const std::vector<access::Command>& commands) {
  if (commands.size() != 1) return connection::EventFilter{};
  return std::visit(
      [](const auto& c) {
        using C = std::decay_t<decltype(c)>;
        if constexpr (std::is_same_v<C, access::SetProperty>) {
          return connection::EventFilter{connection::EventKindSet::only(connection::EventKind::PropertyChanged),
                                         c.address.entity, c.address.component};
        } else if constexpr (std::is_same_v<C, access::AddComponent> || std::is_same_v<C, access::RemoveComponent>) {
          return connection::EventFilter{connection::EventKindSet::all(), c.entity, c.component};
        } else {
          return connection::EventFilter{connection::EventKindSet::all(), c.entity, std::nullopt};
        }
      },
      commands.front());
}

[[nodiscard]] Reply inspectSchemaType(std::string command, std::span<const TypeDescriptor> schema,
                                      const TypeDescriptor* type) {
  std::string human = std::string(text::shortName(type->name)) + " " + std::string(kindName(type->kind)) + " (" +
                      std::string(type->name) + ") v" + std::to_string(type->schemaVersion) + "\n";
  Value result = typeIdentity(*type);
  result.set("kind", Value::string(std::string(kindName(type->kind))));
  result.set("version", Value::number(static_cast<std::uint64_t>(type->schemaVersion)));
  Value fields = Value::array();
  for (const FieldDescriptor& field : type->fields) {
    human += "  " + std::string(field.name) + " ";
    Value f = Value::object();
    f.set("name", Value::string(std::string(field.name)));
    if (field.kind == TypeKind::Primitive) {
      human += std::string(primitiveName(field.primitive));
      f.set("kind", Value::string(std::string(primitiveName(field.primitive))));
    } else {
      const TypeDescriptor* referenced = text::findType(schema, field.type);
      human += std::string(kindName(field.kind)) + " " +
               std::string(referenced ? text::shortName(referenced->name) : "?");
      f.set("kind", Value::string(std::string(kindName(field.kind))));
      f.set("type", referenced ? typeIdentity(*referenced) : Value());
    }
    human += " " + flagNames(field.flags);
    if (!field.targetAssetType.empty()) {
      human += " target=" + std::string(field.targetAssetType);
      f.set("targetAssetType", Value::string(std::string(field.targetAssetType)));
    }
    human += "\n";
    Value flags = Value::array();
    for (const auto& [flag, name] : kFlagNames) {
      if (schema::hasFlags(field.flags, flag)) flags.push(Value::string(std::string(name)));
    }
    f.set("flags", std::move(flags));
    fields.push(std::move(f));
  }
  Value constants = Value::array();
  for (const auto& constant : type->constants) {
    human += "  " + std::string(constant.name) + " = " + std::to_string(constant.value) + "\n";
    Value c = Value::object();
    c.set("name", Value::string(std::string(constant.name)));
    c.set("value", Value::number(constant.value));
    constants.push(std::move(c));
  }
  if (type->kind == TypeKind::Enum) {
    result.set("constants", std::move(constants));
  } else {
    result.set("fields", std::move(fields));
  }
  return done(std::move(command), std::move(human), std::move(result));
}

}  // namespace

// --- The pending write or step --------------------------------------------------

struct CommandLayer::Pending {
  enum class Kind { Write, Transaction, Step, Apply, RenderDoc };  // Plan 0065: Apply awaits Applied{generation}
  Kind kind = Kind::Write;
  std::string command;  // tree path
  // Writes
  std::vector<access::Command> commands;
  access::TransactionTicket tickets;
  connection::SubscriptionId subscription;
  std::vector<access::Event> seen;
  // Steps: filled by the control's completion
  std::shared_ptr<std::optional<atlantis::Result<connection::FrameReport, connection::ControlError>>> step;
  std::shared_ptr<std::optional<connection::RenderDocCaptureResult>> renderDoc;
  bool capture = false;
  std::optional<ac::ApplyReceipt> receipt;
};

namespace {

[[nodiscard]] std::string stepText(const connection::FrameReport& report, bool capture) {
  std::string out = "frame " + std::to_string(report.frame) + "\n";
  if (!capture) return out;
  const auto vec = [](const std::array<float, 3>& v) {
    return formatFloat(v[0]) + " " + formatFloat(v[1]) + " " + formatFloat(v[2]);
  };
  for (const auto& light : report.data.directionalLights) {
    out += "directional direction " + vec(light.direction) + " color " + vec(light.color) + " intensity " +
           formatFloat(light.intensity) + "\n";
  }
  for (const auto& light : report.data.pointLights) {
    out += "point position " + vec(light.position) + " color " + vec(light.color) + " intensity " +
           formatFloat(light.intensity) + " range " + formatFloat(light.range) + "\n";
  }
  out += "draw items " + std::to_string(report.data.drawItemCount) + "\n";
  if (report.data.exposureCompensationEv)
    out += "exposure EV " + formatFloat(*report.data.exposureCompensationEv) + "\n";
  if (report.image) {
    out += "image " + report.image->path + " " + std::to_string(report.image->width) + "x" +
           std::to_string(report.image->height) + "\n";
  }
  return out;
}

[[nodiscard]] Value floats(std::span<const float> values) {
  Value out = Value::array();
  for (const float v : values) out.push(floatValue(v));
  return out;
}

[[nodiscard]] Value stepJson(const connection::FrameReport& report, bool capture) {
  Value out = Value::object();
  out.set("frame", Value::number(report.frame));
  out.set("applied", Value::boolean(report.applied));
  if (!capture) return out;
  Value directional = Value::array();
  for (const auto& light : report.data.directionalLights) {
    Value l = Value::object();
    l.set("direction", floats(light.direction));
    l.set("color", floats(light.color));
    l.set("intensity", floatValue(light.intensity));
    directional.push(std::move(l));
  }
  Value points = Value::array();
  for (const auto& light : report.data.pointLights) {
    Value l = Value::object();
    l.set("position", floats(light.position));
    l.set("color", floats(light.color));
    l.set("intensity", floatValue(light.intensity));
    l.set("range", floatValue(light.range));
    points.push(std::move(l));
  }
  Value frameData = Value::object();
  frameData.set("directionalLights", std::move(directional));
  frameData.set("pointLights", std::move(points));
  frameData.set("view", floats(report.data.view));
  frameData.set("projection", floats(report.data.projection));
  frameData.set("drawItemCount", Value::number(report.data.drawItemCount));
  if (report.data.exposureCompensationEv)
    frameData.set("exposureCompensationEv", floatValue(*report.data.exposureCompensationEv));
  Value captureValue = Value::object();
  captureValue.set("frameData", std::move(frameData));
  if (report.image) {
    Value image = Value::object();
    image.set("path", Value::string(report.image->path));
    image.set("width", Value::number(static_cast<std::uint64_t>(report.image->width)));
    image.set("height", Value::number(static_cast<std::uint64_t>(report.image->height)));
    captureValue.set("image", std::move(image));
  }
  out.set("capture", std::move(captureValue));
  return out;
}

// Spec 0064 / ADR-0128 (Plan 0064 P3): `count` finite decimal numbers from
// t[at, at + count).
template <std::size_t N>
[[nodiscard]] std::optional<std::array<float, N>> parseFloats(std::span<const std::string_view> t, std::size_t at) {
  if (at + N > t.size()) return std::nullopt;
  std::array<float, N> out{};
  for (std::size_t k = 0; k < N; ++k) {
    const std::string_view text = t[at + k];
    float value = 0.0f;
    const auto [end, error] = std::from_chars(text.data(), text.data() + text.size(), value);
    if (error != std::errc{} || end != text.data() + text.size() || !std::isfinite(value)) return std::nullopt;
    out[k] = value;
  }
  return out;
}

[[nodiscard]] Value floatsJson(std::span<const float> values) {
  Value out = Value::array();
  for (const float v : values) out.push(Value::number(v));
  return out;
}

[[nodiscard]] CliError controlError(connection::ControlError why) {
  return plainError(std::string(connection::toString(why)), ErrorCategory::Runtime,
                    "the Runtime could not complete the step: " + std::string(connection::toString(why)));
}

// Plan 0066 P2: InvalidRequest -- not well formed or over its limits (Plan 0066 J6).
[[nodiscard]] CliError overlayError(connection::ControlError why) {
  return plainError(std::string(connection::toString(why)), ErrorCategory::Runtime,
                    "the Runtime refused the overlay: " + std::string(connection::toString(why)));
}

Value alignmentFacesJson(const connection::AlignmentFaces& value) {
    auto faces = Value::array();
    for (const auto& face : value.faces) {
      auto entry = Value::object();
      entry.set("entity",Value::string(text::formatEntity(face.entity)));
      entry.set("mesh",Value::string(asset_system::toString(face.mesh)));
      auto triangles = Value::array();
      for (auto triangle : face.triangles) triangles.push(Value::number(std::uint64_t{triangle}));
      entry.set("triangles",std::move(triangles));
      entry.set("distance",Value::number(face.distance));
      auto corners = Value::array();
      for (const auto& corner : face.corners) corners.push(floatsJson(corner));
      entry.set("corners",std::move(corners));
      entry.set("normal",floatsJson(face.normal));
      entry.set("worldMatrix",floatsJson(face.worldMatrix));
      faces.push(std::move(entry));
    }
    auto data = Value::object();
    data.set("sceneGeneration",Value::number(value.sceneGeneration));
    data.set("faces",std::move(faces));
  return data;
}

}  // namespace

CommandLayer::CommandLayer(connection::RuntimeConnection& connection, connection::RuntimeControl* control,
                           QueryBatch* batch)
    : connection_(connection),
      control_(control),
      batch_(batch),
      sequential_(std::make_unique<SequentialQueries>(connection)),
      guidSource_(&randomGuid) {
  if (batch_ == nullptr) batch_ = sequential_.get();
}

CommandLayer::~CommandLayer() { abandon(); }

bool CommandLayer::hasPending() const noexcept { return pending_ != nullptr; }

void CommandLayer::abandon() {
  if (pending_ && (pending_->kind == Pending::Kind::Write || pending_->kind == Pending::Kind::Transaction)) {
    (void)connection_.unsubscribe(pending_->subscription);
  }
  pending_.reset();
}

void CommandLayer::deferApply() {
  if (!pending_ || pending_->kind != Pending::Kind::Apply) return;
  deferredApply_ = pending_->receipt;
  pending_.reset();
}

std::optional<ac::ApplyReceipt> CommandLayer::takeDeferredApply() {
  if (auto replaced = std::exchange(replacedApply_, std::nullopt)) {
    // The command being reported already carries the newer acceptance.
    deferredApply_.reset();
    return replaced->receipt;
  }
  return std::exchange(deferredApply_, std::nullopt);
}

Reply CommandLayer::applyOutcome(const ac::ApplyReceipt& receipt) {
  const auto status = authoring_->applyStatus(receipt.id);
  const std::string id = ac::toString(receipt.id);
  if (status.isErr()) {
    auto reply = failed("scene apply", plainError("UnknownApply", ErrorCategory::Runtime,
        "apply " + id + " completion unknown", receiptJson(receipt)));
    reply.result = receiptJson(receipt); return reply;
  }
  const auto& record = *status.value().request;
  auto result = applyRecordJson(record, true);
  if (record.state == ac::ApplyState::Pending) {
    Reply reply; reply.command = "scene apply"; reply.outcome = Outcome::Submitted;
    reply.result = std::move(result); return reply;
  }
  if (record.state == ac::ApplyState::Applied)
    return done("scene apply", "applied generation " + std::to_string(*record.generation) + " (apply " + id + ", revision " + std::to_string(receipt.documentRevision) + ")\n", std::move(result));
  const std::string why = record.state == ac::ApplyState::Failed ? std::string(ac::toString(*record.error))
      : "Superseded by " + ac::toString(*record.supersededBy);
  auto reply = failed("scene apply", plainError("Apply" + std::string(ac::toString(record.state)),
      ErrorCategory::Runtime, "apply " + id + " " + why + environmentApplyMessage(record), result));
  reply.result = std::move(result); return reply;
}
std::optional<Reply> CommandLayer::deferredApplyOutcome() {
  if (auto replaced = std::exchange(replacedApply_, std::nullopt)) return std::move(replaced->outcome);
  if (!deferredApply_ || !authoring_) return std::nullopt;
  Reply outcome = applyOutcome(*deferredApply_);
  if (outcome.outcome == Outcome::Submitted) return std::nullopt;
  deferredApply_.reset(); return outcome;
}

void CommandLayer::setGuidSource(std::function<EntityGuid()> source) { guidSource_ = std::move(source); }

atlantis::Result<std::vector<access::Command>, CliError> CommandLayer::parseWrite(
    std::span<const std::string_view> t) {
  using ResultT = atlantis::Result<std::vector<access::Command>, CliError>;
  const std::span<const TypeDescriptor> schema = connection_.schema();
  const auto entityAt = [&](std::size_t i) { return text::parseEntity(t[i]); };
  const auto componentAt = [&](std::size_t i) -> atlantis::Result<TypeId, CliError> {
    const TypeDescriptor* type = text::findType(schema, t[i]);
    if (type == nullptr || type->kind != TypeKind::Struct) {
      return atlantis::Result<TypeId, CliError>::Err(textError(text::TextError::UnknownType, t[i]));
    }
    return atlantis::Result<TypeId, CliError>::Ok(type->id);
  };
  if (t.size() >= 2 && t[0] == "entity" && t[1] == "create") {
    std::optional<EntityGuid> guid;
    std::vector<TypeId> components;
    for (std::size_t i = 2; i < t.size(); ++i) {
      if (t[i] == "--component") {
        if (i + 1 >= t.size()) return ResultT::Err(usageError("entity create [<guid>] [--component <Type>]..."));
        auto component = componentAt(++i);
        if (component.isErr()) return ResultT::Err(component.error());
        components.push_back(component.value());
      } else if (!guid && !t[i].starts_with("--")) {
        const auto parsed = entityAt(i);
        if (parsed.isErr()) return ResultT::Err(textError(parsed.error(), t[i]));
        guid = parsed.value();
      } else {
        return ResultT::Err(usageError("entity create [<guid>] [--component <Type>]..."));
      }
    }
    const EntityGuid entity = guid.value_or(guidSource_());
    std::vector<access::Command> commands{access::CreateEntity{entity}};
    for (const TypeId component : components) commands.push_back(access::AddComponent{entity, component});
    return ResultT::Ok(std::move(commands));
  }
  if (t.size() >= 2 && t[0] == "entity" && t[1] == "destroy") {
    if (t.size() != 3) return ResultT::Err(usageError("entity destroy <guid>"));
    const auto entity = entityAt(2);
    if (entity.isErr()) return ResultT::Err(textError(entity.error(), t[2]));
    return ResultT::Ok(std::vector<access::Command>{access::DestroyEntity{entity.value()}});
  }
  if (t.size() >= 2 && t[0] == "component" && (t[1] == "add" || t[1] == "remove")) {
    if (t.size() != 4) return ResultT::Err(usageError("component " + std::string(t[1]) + " <guid> <Type>"));
    const auto entity = entityAt(2);
    if (entity.isErr()) return ResultT::Err(textError(entity.error(), t[2]));
    auto component = componentAt(3);
    if (component.isErr()) return ResultT::Err(component.error());
    if (t[1] == "add") {
      return ResultT::Ok(std::vector<access::Command>{access::AddComponent{entity.value(), component.value()}});
    }
    return ResultT::Ok(std::vector<access::Command>{access::RemoveComponent{entity.value(), component.value()}});
  }
  if (t.size() >= 2 && ((t[0] == "property" && t[1] == "set") || (t[0] == "entity" && t[1] == "set"))) {
    if (t.size() < 5) {
      return ResultT::Err(usageError(std::string(t[0]) + " set <guid> <Type>.<field> <value...>"));
    }
    const auto entity = entityAt(2);
    if (entity.isErr()) return ResultT::Err(textError(entity.error(), t[2]));
    const auto path = text::parsePath(schema, t[3]);
    if (path.isErr()) return ResultT::Err(textError(path.error(), t[3]));
    const std::span<const std::string_view> valueTokens = t.subspan(4);
    const auto value = text::parseValue(schema, *path.value().leaf, valueTokens);
    if (value.isErr()) return ResultT::Err(textError(value.error(), t[4]));
    return ResultT::Ok(std::vector<access::Command>{access::SetProperty{
        {entity.value(), path.value().component, path.value().leaf->id}, value.value()}});
  }
  return ResultT::Err(plainError("NotAWrite", ErrorCategory::Usage,
                                 "not a write command: entity create|destroy, component add|remove, property set"));
}

Reply CommandLayer::run(std::span<const std::string_view> t, std::string_view line) {
  const std::span<const TypeDescriptor> schema = connection_.schema();
  if (t.empty()) return failed("", plainError("EmptyCommand", ErrorCategory::Usage, "empty command"));
  if (pending_) {
    return failed("", plainError("WritePending", ErrorCategory::Usage, "the previous `entity set` has no outcome yet"));
  }
  const auto is = [&](std::string_view a, std::string_view b) { return t.size() >= 2 && t[0] == a && t[1] == b; };

  // Plan 0065 P6: scene open | nodes | get | set | create | destroy | add |
  // remove | parent | camera | apply | save (scene tx is the invocation's).
  if (t[0] == "scene") return runScene(t, line);
  if (t[0] == "assets") {
    namespace ca = connection::assets;
    const std::string command = t.size() > 1 ? "assets " + std::string(t[1]) : "assets";
    auto verb = t.size() > 1 ? t[1] : std::string_view{};
    constexpr std::string_view mapsSuffix = "-with-maps", packedSuffix = "-with-metallic-roughness",
                               occlusionSuffix = "-with-occlusion", combinedSuffix = "-with-combined-maps";
    const bool withMaps = verb.ends_with(mapsSuffix);
    const bool withPacked = verb.ends_with(packedSuffix);
    if (withMaps) verb.remove_suffix(mapsSuffix.size());
    const bool withOcclusion = verb.ends_with(occlusionSuffix);
    const bool combined = verb.ends_with(combinedSuffix);
    if (combined) verb.remove_suffix(combinedSuffix.size());
    else if (withOcclusion) verb.remove_suffix(occlusionSuffix.size());
    else if (withPacked) verb.remove_suffix(packedSuffix.size());
    if (verb == "material-read" || verb == "material-save" || verb == "preview-material-draft" ||
        (!withMaps && !withPacked && !withOcclusion && !combined && verb == "material-status")) {
      const auto version = combined ? ca::MaterialRecipeVersion::WithCombinedMaps :
          withOcclusion ? ca::MaterialRecipeVersion::WithOcclusion :
          withPacked ? ca::MaterialRecipeVersion::WithMetallicRoughness :
          withMaps ? ca::MaterialRecipeVersion::WithMaps : ca::MaterialRecipeVersion::Basic;
      const auto usage = [&] { return failed(command, usageError(
          "assets material-read <GUID> | assets material-save <JSON> | assets material-status [<JobId>] | "
          "assets preview-material-draft <MeshGuid> <RecipeJSON>")); };
      const auto refusal = [&](ca::MaterialError error) {
        const std::string token(ca::toString(error));
        return failed(command, plainError(token, ErrorCategory::Refused, token));
      };
      auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
      const auto payload = [&](std::size_t first) -> std::optional<Value> {
        if (t.size() <= first) return {};
        std::string encoded;
        for (auto field : t.subspan(first)) {
          if (!encoded.empty()) encoded += ' ';
          encoded += field;
        }
        auto value = json::parse(encoded);
        return value.isOk() ? std::optional{std::move(value.value())} : std::nullopt;
      };
      const auto result = [&](Value body) {
        auto human = json::write(body) + "\n";
        return done(command, std::move(human), std::move(body));
      };
      if (verb == "material-save") {
        const auto encoded = payload(2);
        auto request = encoded ? ca::decodeMaterialSave(*encoded, version) : std::nullopt;
        if (!request) return usage();
        if (!endpoint) return refusal(ca::MaterialError::Unavailable);
        const auto saved = combined ? endpoint->materialSaveWithCombinedMaps(*request) :
            withOcclusion ? endpoint->materialSaveWithOcclusion(*request) :
            withPacked ? endpoint->materialSaveWithMetallicRoughness(*request) :
            withMaps ? endpoint->materialSaveWithMaps(*request) : endpoint->materialSave(*request);
        if (saved.isOk()) return result(ca::encodeMaterialJob(saved.value()));
        auto reply = refusal(saved.error());
        if (saved.error() == ca::MaterialError::Unavailable) {
          const auto target = ca::materialTarget(*request);
          auto context = Value::object();
          context.set("mode", Value::string(std::string(ca::toString(target.mode))));
          context.set("target", Value::string(target.name.empty()
              ? asset_system::toString(*target.material) : target.name));
          reply.result = std::move(context);
        }
        return reply;
      }
      if (verb == "material-status") {
        if (t.size() > 3) return usage();
        std::optional<ca::MaterialJobId> id;
        if (t.size() == 3) {
          auto guid = asset_system::parseAssetGuid(t[2]);
          if (guid.isErr()) return usage();
          id = ca::MaterialJobId{guid.value()};
        }
        if (!endpoint) return refusal(ca::MaterialError::Unavailable);
        const auto status = endpoint->materialStatus(id);
        if (status.isErr()) {
          auto reply = refusal(status.error());
          if (id) {
            reply.result = Value::object();
            reply.result.set("jobId", Value::string(asset_system::toString(id->value)));
          }
          return reply;
        }
        auto jsonStatus = ca::encodeMaterialStatus(status.value());
        if (status.value().job && status.value().job->failure) {
          const auto& failure = *status.value().job->failure;
          auto reply = failed(command, plainError(std::string(ca::toString(failure.code)),
                                                  ErrorCategory::Refused, failure.diagnostic));
          reply.text = json::write(jsonStatus) + "\n";
          reply.result = std::move(jsonStatus);
          return reply;
        }
        return result(std::move(jsonStatus));
      }
      if (t.size() < 3) return usage();
      const auto guid = asset_system::parseAssetGuid(t[2]);
      if (guid.isErr()) return usage();
      if (verb == "material-read") {
        if (t.size() != 3) return usage();
        if (!endpoint) return refusal(ca::MaterialError::CatalogUnavailable);
        const auto read = combined ? endpoint->materialReadWithCombinedMaps(guid.value()) :
            withOcclusion ? endpoint->materialReadWithOcclusion(guid.value()) :
            withPacked ? endpoint->materialReadWithMetallicRoughness(guid.value()) :
            withMaps ? endpoint->materialReadWithMaps(guid.value()) : endpoint->materialRead(guid.value());
        return read.isOk() ? result(ca::encodeMaterialRead(read.value(), version)) : refusal(read.error());
      }
      const auto encoded = payload(3);
      auto recipe = encoded ? ca::decodeMaterialRecipe(*encoded, version) : std::nullopt;
      if (!recipe) return usage();
      if (!endpoint) return refusal(ca::MaterialError::Unsupported);
      const auto image = combined ? endpoint->previewMaterialDraftWithCombinedMaps(guid.value(), *recipe) :
            withOcclusion ? endpoint->previewMaterialDraftWithOcclusion(guid.value(), *recipe) :
          withPacked ? endpoint->previewMaterialDraftWithMetallicRoughness(guid.value(), *recipe) :
          withMaps ? endpoint->previewMaterialDraftWithMaps(guid.value(), *recipe)
                   : endpoint->previewMaterialDraft(guid.value(), *recipe);
      if (image.isErr()) return refusal(image.error());
      auto png = ca::encodeMaterialDraftPreview(image.value(), version);
      if (!png) return refusal(ca::MaterialError::RenderFailed);
      return done(command, "Draft material preview: " + std::to_string(image.value().png.size()) +
                           " bytes (image/png; use --json for bytes)\n", std::move(*png));
    }
    if (t.size() > 1 && (t[1] == "check-texture-removal" ||
        t[1] == "texture-removal-check-status" || t[1] == "remove-texture")) {
      const bool status = t[1] == "texture-removal-check-status";
      const bool removing = t[1] == "remove-texture";
      const auto usage = "assets check-texture-removal <GUID> <ExpectedGeneration> | "
          "assets texture-removal-check-status <CheckId> | assets remove-texture <GUID> <ExpectedGeneration> <CheckId>";
      if (t.size() != (status ? 3u : removing ? 5u : 4u)) return failed(command, usageError(usage));
      const auto guid = [](std::string_view text) -> std::optional<asset_system::AssetGuid> {
        auto parsed = asset_system::parseAssetGuid(text);
        return parsed.isOk() && asset_system::toString(parsed.value()) == text
            ? std::optional{parsed.value()} : std::nullopt;
      };
      const auto asset = status ? std::nullopt : guid(t[2]);
      const auto generation = status ? std::nullopt : guid(t[3]);
      const auto check = status ? guid(t[2]) : removing ? guid(t[4]) : std::nullopt;
      if ((!status && (!asset || !generation)) || ((status || removing) && !check))
        return failed(command, usageError(usage));
      auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
      const auto refused = [&](ca::TextureRemovalError error) {
        const auto text = std::string(ca::toString(error));
        auto reply = failed(command, plainError(text, ErrorCategory::Refused, text));
        reply.result = Value::object();
        if (asset) reply.result.set("asset", Value::string(asset_system::toString(*asset)));
        if (generation) reply.result.set("expectedGeneration", Value::string(asset_system::toString(*generation)));
        if (check) reply.result.set("checkId", Value::string(asset_system::toString(*check)));
        return reply;
      };
      if (!endpoint) return refused(ca::TextureRemovalError::Unavailable);
      if (removing) {
        auto accepted = endpoint->removeTexture({*asset, {*generation}}, {*check});
        if (accepted.isErr()) return refused(accepted.error());
        Value out = Value::object();
        out.set("id", Value::string(asset_system::toString(accepted.value().id.value)));
        out.set("asset", Value::string(asset_system::toString(*asset)));
        out.set("state", Value::string("Running"));
        auto human = json::write(out) + "\n";
        return done(command, std::move(human), std::move(out));
      }
      const auto result = status ? endpoint->textureRemovalCheckStatus({*check})
                                 : endpoint->checkTextureRemoval({*asset, {*generation}});
      if (result.isErr()) return refused(result.error());
      const auto& receipt = result.value();
      Value out = Value::object();
      out.set("id", Value::string(asset_system::toString(receipt.id.value)));
      out.set("asset", Value::string(asset_system::toString(receipt.target.asset)));
      out.set("expectedGeneration", Value::string(asset_system::toString(receipt.target.expectedGeneration.value)));
      out.set("state", Value::string(std::string(ca::toString(receipt.state))));
      Value blockers = Value::array();
      for (const auto& blocker : receipt.blockers) {
        Value entry = Value::object();
        entry.set("asset", Value::string(asset_system::toString(blocker.asset)));
        entry.set("source", Value::string(blocker.source));
        entry.set("slot", blocker.slot ? Value::string(std::string(ca::toString(*blocker.slot))) : Value());
        blockers.push(std::move(entry));
      }
      out.set("blockers", std::move(blockers));
      out.set("truncated", Value::boolean(receipt.truncated));
      out.set("incomplete", Value::boolean(receipt.incomplete));
      out.set("diagnostic", Value::string(receipt.diagnostic));
      auto human = json::write(out) + "\n";
      if (receipt.state == ca::TextureRemovalState::Checking || receipt.state == ca::TextureRemovalState::Ready)
        return done(command, std::move(human), std::move(out));
      const auto state = std::string(ca::toString(receipt.state));
      auto reply = failed(command, plainError(state, ErrorCategory::Refused,
          receipt.diagnostic.empty() ? state : receipt.diagnostic));
      reply.text = std::move(human);
      reply.result = std::move(out);
      return reply;
    }
    const bool rebuild = t.size() > 1 && t[1] == "rebuild";
    const bool gltfReview = t.size() > 1 && t[1] == "static-group-reimport-review";
    const bool gltfConfirm = t.size() > 1 && t[1] == "static-group-reimport-confirm";
    const bool move = t.size() > 1 && t[1] == "move-texture";
    const bool rename = t.size() > 1 && t[1] == "rename-texture";
    const bool rebuildStatus = t.size() > 1 && t[1] == "rebuild-status";
    const bool import = t.size() > 1 && t[1] == "import";
    const bool importStatus = t.size() > 1 && t[1] == "import-status";
    const bool normalImport = t.size() > 1 && t[1] == "normal-map-import";
    const bool normalStatus = t.size() > 1 && t[1] == "normal-map-import-status";
    const bool packedImport = t.size() > 1 && t[1] == "metallic-roughness-import";
    const bool packedStatus = t.size() > 1 && t[1] == "metallic-roughness-import-status";
    const bool occlusionImport = t.size() > 1 && t[1] == "occlusion-import";
    const bool occlusionStatus = t.size() > 1 && t[1] == "occlusion-import-status";
    const bool texture = occlusionImport || normalImport || packedImport || (t.size() > 1 && t[1] == "texture-import");
    const bool textureStatus = occlusionStatus || normalStatus || packedStatus || (t.size() > 1 && t[1] == "texture-import-status");
    const auto mode = t.size() == 4 && t[3] == "--resume" ? ca::ImportMode::Resume : ca::ImportMode::Register;
    if (!((move && t.size() == 6) || (rename && t.size() == 5) || ((rebuild || gltfConfirm) && t.size() == 3) ||
          (gltfReview && t.size() == 4) || ((rebuildStatus || importStatus || textureStatus) && t.size() <= 3) ||
          ((import || texture) && ((t.size() == 3) || mode == ca::ImportMode::Resume) && ca::validImportName(t[2]))))
      return failed(command, usageError("assets move-texture <GUID> <ExpectedGeneration> <ExpectedPath> <DestinationPath> | "
                                         "assets rename-texture <GUID> <ExpectedGeneration> <DisplayName> | "
                                         "assets rebuild <GUID> | assets rebuild-status [<JobId>] | "
                                         "assets import <name> [--resume] | assets import-status [<JobId>] | "
                                         "assets texture-import <name> [--resume] | assets texture-import-status [<JobId>] | "
                                         "assets normal-map-import <name> [--resume] | assets normal-map-import-status [<JobId>]"));
    std::optional<asset_system::AssetGuid> id;
    if (!import && !texture && t.size() == 3) {
      const auto parsed = asset_system::parseAssetGuid(t[2]);
      if (parsed.isErr()) return failed(command, usageError("expected a non-nil canonical GUID"));
      id = parsed.value();
    }
    auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
    const auto refuse = [&](auto error) {
      const std::string text(ca::toString(error));
      return failed(command, plainError(text, ErrorCategory::Refused, text));
    };
    if (!endpoint) return refuse(ca::RebuildError::Unavailable);
    const auto jobJson = [](const auto& job) {
      Value result = Value::object();
      result.set("id", Value::string(asset_system::toString(job.id.value)));
      if constexpr (requires { job.asset; }) {
        result.set("asset", Value::string(asset_system::toString(job.asset)));
      } else {
        result.set("name", Value::string(job.name));
        result.set("mode", Value::string(std::string(ca::toString(job.mode))));
        if (job.rootGuid) result.set("rootGuid", Value::string(asset_system::toString(*job.rootGuid)));
      }
      result.set("state", Value::string(std::string(ca::toString(job.state))));
      if (job.generation) result.set("generation", Value::string(asset_system::toString(job.generation->value)));
      if (job.failure) {
        const auto& failure = *job.failure;
        Value detail = Value::object();
        detail.set("stage", Value::string(std::string(ca::toString(failure.stage))));
        detail.set("code", Value::string(std::string(ca::toString(failure.code))));
        detail.set("diagnostic", Value::string(failure.diagnostic));
        if (failure.exitCode) detail.set("exitCode", Value::number(static_cast<std::uint64_t>(*failure.exitCode)));
        if constexpr (requires { failure.registration; }) {
          detail.set("registration", Value::string(std::string(ca::toString(failure.registration))));
          if (failure.registeredRootGuid)
            detail.set("registeredRootGuid", Value::string(asset_system::toString(*failure.registeredRootGuid)));
        }
        result.set("failure", std::move(detail));
      }
      return result;
    };
    const auto renderStart = [&](const auto& accepted) {
      if (accepted.isErr()) return refuse(accepted.error());
      auto result = jobJson(accepted.value());
      auto human = json::write(result) + "\n";
      return done(command, std::move(human), std::move(result));
    };
    const auto renderStatus = [&](const auto& queried) {
      if (queried.isErr()) return refuse(queried.error());
      const auto& status = queried.value();
      Value result = Value::object();
      result.set("activeGeneration", status.activeGeneration
          ? Value::string(asset_system::toString(status.activeGeneration->value)) : Value());
      result.set("job", status.job ? jobJson(*status.job) : Value());
      if constexpr (requires { status.workspaceNeedsRepair; })
        result.set("workspaceNeedsRepair", Value::boolean(status.workspaceNeedsRepair));
      auto human = json::write(result) + "\n";
      if (status.job && status.job->failure) {
        const auto& failure = *status.job->failure;
        auto reply = failed(command, plainError(std::string(ca::toString(failure.code)), ErrorCategory::Refused,
                                                failure.diagnostic));
        reply.result = std::move(result);
        reply.text = std::move(human);
        return reply;
      }
      return done(command, std::move(human), std::move(result));
    };
    if (rename) {
      const auto asset = asset_system::parseAssetGuid(t[2]);
      const auto generation = asset_system::parseAssetGuid(t[3]);
      if (asset.isErr() || generation.isErr() || asset_system::toString(asset.value()) != t[2] ||
          asset_system::toString(generation.value()) != t[3])
        return failed(command, usageError("assets rename-texture <GUID> <ExpectedGeneration> <DisplayName>"));
      auto reply = renderStart(endpoint->renameTexture({asset.value(), {generation.value()}, std::string(t[4])}));
      if (reply.error) {
        reply.result = Value::object();
        reply.result.set("asset", Value::string(std::string(t[2])));
        reply.result.set("expectedGeneration", Value::string(std::string(t[3])));
        reply.result.set("displayName", Value::string(std::string(t[4])));
      }
      return reply;
    }
    if (move) {
      const auto asset = asset_system::parseAssetGuid(t[2]);
      const auto generation = asset_system::parseAssetGuid(t[3]);
      if (asset.isErr() || generation.isErr() || asset_system::toString(asset.value()) != t[2] ||
          asset_system::toString(generation.value()) != t[3])
        return failed(command, usageError("assets move-texture <GUID> <ExpectedGeneration> <ExpectedPath> <DestinationPath>"));
      auto reply = renderStart(endpoint->moveTexture({asset.value(), {generation.value()}, std::string(t[4]), std::string(t[5])}));
      if (reply.error) {
        reply.result = Value::object();
        reply.result.set("asset", Value::string(std::string(t[2])));
        reply.result.set("expectedGeneration", Value::string(std::string(t[3])));
        reply.result.set("destinationLogicalPath", Value::string(std::string(t[5])));
      }
      return reply;
    }
    if (gltfReview || gltfConfirm) {
      using Mode = ca::StaticGroupReviewMode;
      const auto usage = [&] { return failed(command, usageError(gltfConfirm ?
          "assets static-group-reimport-confirm <review-id>" :
          "assets static-group-reimport-review begin|read|cancel <guid>")); };
      const auto token = gltfConfirm ? t[2] : t[3];
      const auto guid = asset_system::parseAssetGuid(token);
      if (guid.isErr() || guid.value() == asset_system::AssetGuid{} || asset_system::toString(guid.value()) != token) return usage();
      if (gltfConfirm) {
        auto reply = renderStart(endpoint->commitStaticGroupReimport(guid.value()));
        if (reply.error) reply.result = Value::object().set("reviewId", Value::string(std::string(token)));
        return reply;
      }
      if (t[2] != "begin" && t[2] != "read" && t[2] != "cancel") return usage();
      const auto result = endpoint->staticGroupReimportReview({t[2] == "begin" ? Mode::Begin : t[2] == "read" ? Mode::Read : Mode::Cancel,
                                                                guid.value()});
      if (result.isErr()) return refuse(result.error());
      auto encoded = ca::encodeStaticGroupReview(result.value());
      if (!encoded) return refuse(ca::RebuildError::Unavailable);
      auto human = json::write(*encoded) + "\n";
      return done(command, std::move(human), std::move(*encoded));
    }
    if (rebuild) return renderStart(endpoint->rebuild(*id));
    if (import) return renderStart(endpoint->importAsset(t[2], mode));
    if (importStatus) return renderStatus(endpoint->importStatus(id ? std::optional{ca::ImportId{*id}} : std::nullopt));
    if (texture) {
      auto reply = renderStart(occlusionImport ? endpoint->occlusionImport(t[2], mode) :
          packedImport ? endpoint->metallicRoughnessImport(t[2], mode) :
          normalImport ? endpoint->normalMapImport(t[2], mode) : endpoint->textureImport(t[2], mode));
      if (reply.error) {
        reply.result = Value::object();
        reply.result.set("target", Value::string(std::string(t[2])));
        reply.result.set("mode", Value::string(std::string(ca::toString(mode))));
      }
      return reply;
    }
    if (textureStatus) {
      const auto job = id ? std::optional{ca::TextureImportId{*id}} : std::nullopt;
      auto reply = renderStatus(occlusionStatus ? endpoint->occlusionImportStatus(job) :
          packedStatus ? endpoint->metallicRoughnessImportStatus(job) :
          normalStatus ? endpoint->normalMapImportStatus(job) : endpoint->textureImportStatus(job));
      if (reply.error && id && !reply.result.isObject()) {
        reply.result = Value::object();
        reply.result.set("id", Value::string(asset_system::toString(*id)));
      }
      return reply;
    }
    auto reply = renderStatus(endpoint->rebuildStatus(id ? std::optional{ca::RebuildId{*id}} : std::nullopt));
    if (id && reply.error && !reply.result.isObject()) {
      reply.result = Value::object();
      reply.result.set("id", Value::string(asset_system::toString(*id)));
    }
    return reply;
  }
  if (t[0] == "asset") {
    const std::string command = t.size() > 1 ? "asset " + std::string(t[1]) : "asset";
    if (t.size() > 1 && (t[1] == "scan-project" || t[1] == "project-scan-status")) {
      namespace ca = connection::assets;
      const bool start = t[1] == "scan-project";
      const auto usage = start ? "asset scan-project" : "asset project-scan-status <scan-id>";
      if (t.size() != (start ? 2u : 3u)) return failed(command, usageError(usage));
      asset_system::AssetGuid id{};
      if (!start) {
        const auto parsed = asset_system::parseAssetGuid(t[2]);
        if (parsed.isErr() || parsed.value() == id || asset_system::toString(parsed.value()) != t[2])
          return failed(command, usageError(usage));
        id = parsed.value();
      }
      auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
      const auto result = endpoint ? (start ? endpoint->scanProject() : endpoint->projectScanStatus(id))
          : ca::ProjectScanResult::Err(ca::ProjectScanError::Unsupported);
      if (result.isErr()) {
        const std::string name(ca::toString(result.error()));
        return failed(command, plainError(name, ErrorCategory::Refused, name));
      }
      auto value = ca::encodeProjectScan(result.value());
      auto output = connection::json::write(value) + "\n";
      return done(command, std::move(output), std::move(value));
    }
    if (t.size() > 1 && t[1] == "content-metrics") {
      namespace ca = connection::assets;
      const std::string usage = "asset content-metrics <GUID> [<GUID> ...] (up to 32 distinct GUIDs)";
      if (t.size() < 3 || t.size() > 2 + ca::kContentMetricsLimit) return failed(command, usageError(usage));
      auto array = Value::array();
      for (std::size_t i = 2; i < t.size(); ++i) array.push(Value::string(std::string(t[i])));
      const auto guids = ca::decodeContentMetricsGuids(array);
      if (!guids) return failed(command, usageError(usage));
      auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
      auto result = endpoint ? endpoint->contentMetrics(*guids) :
          ca::ContentMetricsResult::Err(ca::ContentMetricsError::Unsupported);
      if (result.isErr()) {
        const std::string name(ca::toString(result.error()));
        return failed(command, plainError(name, ErrorCategory::Refused, name));
      }
      auto value = ca::encodeContentMetrics(result.value(), *guids);
      if (!value) return failed(command, plainError("InvalidResult", ErrorCategory::Refused, "Invalid content metrics result."));
      auto output = connection::json::write(*value) + "\n";
      return done(command, std::move(output), std::move(*value));
    }
    if (t.size() > 1 && (t[1] == "static-group" || t[1] == "prefab" || t[1] == "prefab-revision")) {
      namespace ca = connection::assets;
      const bool prefab = t[1] == "prefab";
      const std::string_view usage = t[1] == "prefab-revision" ? "asset prefab-revision <prefab-guid>" :
          prefab ? "asset prefab <non-nil canonical prefab-guid>" :
                                              "asset static-group <non-nil canonical scene-guid>";
      if (t.size() != 3) return failed(command, usageError(std::string(usage)));
      const auto guid = asset_system::parseAssetGuid(t[2]);
      if (guid.isErr() || guid.value() == asset_system::AssetGuid{} || asset_system::toString(guid.value()) != t[2])
        return failed(command, usageError(std::string(usage)));
      const auto refuse = [&](ca::StaticGroupError error) {
        const std::string name(ca::toString(error));
        return failed(command, plainError(name, ErrorCategory::Refused, name));
      };
      auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
      if (!endpoint) return refuse(ca::StaticGroupError::Unsupported);
      if (t[1] == "prefab-revision") {
        const auto revision = endpoint->prefabRevision(guid.value());
        if (revision.isErr()) return refuse(revision.error());
        auto result = Value::object();
        result.set("prefab", Value::string(std::string(t[2])));
        result.set("revision", Value::string(revision.value().revision));
        return done(command, revision.value().revision + "\n", std::move(result));
      }
      const auto group = prefab ? endpoint->prefab(guid.value()) : endpoint->staticGroup(guid.value());
      if (group.isErr()) return refuse(group.error());
      auto result = ca::encodeStaticGroup(group.value(), guid.value(), prefab);
      if (!result) return refuse(ca::StaticGroupError::InvalidGroup);
      auto human = json::write(*result) + "\n";
      return done(command, std::move(human), std::move(*result));
    }
    if (t.size() > 1 && t[1] == "preview-material") {
      namespace ca = connection::assets;
      using Error = ca::MeshMaterialPreviewError;
      constexpr std::string_view usage = "asset preview-material <non-nil canonical mesh-guid> <non-nil canonical material-guid>";
      if (t.size() != 4) return failed(command, usageError(std::string(usage)));
      const auto meshGuid = asset_system::parseAssetGuid(t[2]);
      const auto materialGuid = asset_system::parseAssetGuid(t[3]);
      if (meshGuid.isErr() || materialGuid.isErr()) return failed(command, usageError(std::string(usage)));
      const auto refuse = [&](Error error) {
        const std::string name(ca::toString(error));
        return failed(command, plainError(name, ErrorCategory::Refused,
                                          name + ". " + std::string(meshMaterialPreviewHint(error))));
      };
      auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
      if (!endpoint) return refuse(Error::Unsupported);
      const auto preview = endpoint->previewMeshMaterial(meshGuid.value(), materialGuid.value());
      if (preview.isErr()) return refuse(preview.error());
      const auto& image = preview.value();
      auto result = ca::encodeMeshMaterialPreview(image, meshGuid.value(), materialGuid.value());
      if (!result) return refuse(Error::RenderFailed);
      std::string human = command + " " + asset_system::toString(image.meshGuid) + " " +
                          asset_system::toString(image.materialGuid) + " " + std::to_string(image.width) + "x" +
                          std::to_string(image.height) + " image/png (" + std::to_string(image.png.size()) + " bytes)\n";
      return done(command, std::move(human), std::move(*result));
    }
    if (t.size() > 1 && t[1] == "preview") {
      namespace ca = connection::assets;
      if (t.size() != 3) return failed(command, usageError("asset preview <non-nil canonical mesh-guid>"));
      const auto guid = asset_system::parseAssetGuid(t[2]);
      if (guid.isErr()) return failed(command, usageError("asset preview <non-nil canonical mesh-guid>"));
      const auto refuse = [&](ca::PreviewError error) {
        const std::string name(ca::toString(error));
        return failed(command, plainError(name, ErrorCategory::Refused, name));
      };
      auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
      if (!endpoint) return refuse(ca::PreviewError::Unsupported);
      const auto preview = endpoint->previewMesh(guid.value());
      if (preview.isErr()) return refuse(preview.error());
      auto result = ca::encodeMeshPreview(preview.value(), guid.value());
      if (!result) return refuse(ca::PreviewError::RenderFailed);
      const auto& image = preview.value();
      std::string human = "asset preview " + asset_system::toString(image.guid) + " " +
                          std::to_string(image.width) + "x" + std::to_string(image.height) +
                          " image/png (" + std::to_string(image.png.size()) + " bytes)\n";
      return done(command, std::move(human), std::move(*result));
    }
    if (!((t.size() == 2 && t[1] == "list") || (t.size() == 3 && t[1] == "get")))
      return failed(command, usageError("asset list | asset get <asset-guid> | asset content-metrics <GUID>... | asset preview <mesh-guid> | "
                                        "asset preview-material <mesh-guid> <material-guid> | asset static-group <scene-guid>"));
    std::optional<asset_system::AssetGuid> guid;
    if (t[1] == "get") {
      auto parsed = asset_system::parseAssetGuid(t[2]);
      if (parsed.isErr()) return failed(command, usageError("asset get <non-nil canonical asset-guid>"));
      guid = parsed.value();
    }
    auto* endpoint = assetsProvider_ ? assetsProvider_() : nullptr;
    if (!endpoint) return failed(command, plainError("NoAssets", ErrorCategory::Runtime, "this host serves no asset catalog"));
    const auto summaryJson = [](const auto& v) {
      Value out = Value::object();
      out.set("guid", Value::string(asset_system::toString(v.guid)));
      out.set("type", Value::string(std::string(connection::assets::toString(v.type))));
      out.set("source", Value::string(v.source));
      if (v.displayName) out.set("displayName", Value::string(*v.displayName));
      if (v.logicalPath) out.set("logicalPath", Value::string(*v.logicalPath));
      if (v.isPrefab) out.set("isPrefab", Value::boolean(true));
      return out;
    };
    if (guid) {
      const auto result = endpoint->getAsset(*guid);
      if (result.isErr()) return failed(command, plainError(std::string(connection::assets::toString(result.error())), ErrorCategory::Refused, std::string(connection::assets::toString(result.error()))));
      const auto& d = result.value();
      Value out = summaryJson(d);
      out.set("artifactSchema", Value::number(static_cast<std::uint64_t>(d.artifactSchema)));
      out.set("sourceSchema", d.sourceSchema ? Value::number(static_cast<std::uint64_t>(*d.sourceSchema)) : Value());
      out.set("tool", Value::string(d.tool));
      Value deps = Value::array(); for (const auto& dep : d.dependencies) deps.push(Value::string(asset_system::toString(dep)));
      out.set("dependencies", std::move(deps));
      std::string human = json::write(out) + "\n";
      return done(command, std::move(human), std::move(out));
    }
    const auto result = endpoint->listAssets();
    if (result.isErr()) return failed(command, plainError(std::string(connection::assets::toString(result.error())), ErrorCategory::Refused, std::string(connection::assets::toString(result.error()))));
    Value items = Value::array(); std::string human;
    for (const auto& item : result.value()) {
      items.push(summaryJson(item));
      human += asset_system::toString(item.guid) + " " + std::string(connection::assets::toString(item.type)) + " " + item.source +
          (item.displayName ? "  (display: " + *item.displayName + ")" : "") +
          (item.logicalPath ? "  (location: " + *item.logicalPath + ")" : "") + "\n";
    }
    return done(command, std::move(human), std::move(items));
  }


  // schema list | schema inspect <Type>
  if (t.size() == 2 && is("schema", "list")) {
    std::string human;
    Value result = Value::array();
    for (const TypeDescriptor& type : schema) {
      human += std::string(text::shortName(type.name)) + " " + std::string(kindName(type.kind)) + "\n";
      result.push(typeIdentity(type));
    }
    return done("schema list", std::move(human), std::move(result));
  }
  if (is("schema", "inspect")) {
    if (t.size() != 3) return failed("schema inspect", usageError("schema inspect <Type>"));
    const TypeDescriptor* type = text::findType(schema, t[2]);
    if (type == nullptr) return failed("schema inspect", textError(text::TextError::UnknownType, t[2]));
    return inspectSchemaType("schema inspect", schema, type);
  }

  // world list | world inspect
  const auto statusOrNull = [&]() -> std::optional<connection::RuntimeStatus> {
    if (control_ == nullptr) return std::nullopt;
    return control_->status();
  };
  if (t.size() == 2 && is("world", "list")) {
    const std::vector<EntityGuid> entities = connection_.listEntities();
    const auto status = statusOrNull();
    const std::string scene = status ? atlantis::asset_system::toString(status->scene) : std::string("-");
    Value world = Value::object();
    world.set("scene", status ? Value::string(scene) : Value());
    world.set("entities", Value::number(static_cast<std::uint64_t>(entities.size())));
    Value result = Value::array();
    result.push(std::move(world));
    return done("world list", scene + " " + std::to_string(entities.size()) + "\n", std::move(result));
  }
  if (t.size() == 2 && is("world", "inspect")) {
    const std::vector<EntityGuid> entities = connection_.listEntities();
    const auto components = batch_->listComponents(entities);
    std::vector<std::uint64_t> counts(schema.size(), 0);
    for (const auto& list : components) {
      if (list.isErr()) continue;
      for (const TypeId component : list.value()) {
        for (std::size_t i = 0; i < schema.size(); ++i) {
          if (schema[i].id == component) ++counts[i];
        }
      }
    }
    const auto status = statusOrNull();
    std::string human = "scene " + (status ? atlantis::asset_system::toString(status->scene) : std::string("-")) +
                        "\nentities " + std::to_string(entities.size()) + "\ncomponents ";
    Value componentCounts = Value::object();
    bool first = true;
    for (std::size_t i = 0; i < schema.size(); ++i) {
      if (counts[i] == 0) continue;
      const std::string name(text::shortName(schema[i].name));
      human += (first ? "" : ",") + name + "=" + std::to_string(counts[i]);
      first = false;
      componentCounts.set(name, Value::number(counts[i]));
    }
    human += (first ? "-" : "") + std::string("\npaused ") +
             (status ? (status->paused ? "true" : "false") : "-") + "\nframe " +
             (status ? std::to_string(status->frame) : std::string("-")) + "\n";
    Value result = Value::object();
    result.set("scene", status ? Value::string(atlantis::asset_system::toString(status->scene)) : Value());
    result.set("entities", Value::number(static_cast<std::uint64_t>(entities.size())));
    result.set("components", std::move(componentCounts));
    result.set("paused", status ? Value::boolean(status->paused) : Value());
    result.set("frame", status ? Value::number(status->frame) : Value());
    return done("world inspect", std::move(human), std::move(result));
  }

  // entity list [--with <Type>]... [--where <Type>.<field>=<value>]...  (alias: world entities)
  if ((t.size() == 2 && is("world", "entities")) || is("entity", "list")) {
    std::vector<TypeId> with;
    struct Where {
      access::PropertyAddress address;  // entity filled per candidate
      access::PropertyValue value;
    };
    std::vector<Where> where;
    for (std::size_t i = 2; i < t.size(); ++i) {
      if ((t[i] != "--with" && t[i] != "--where") || i + 1 >= t.size()) {
        return failed("entity list", usageError("entity list [--with <Type>]... [--where <Type>.<field>=<value>]..."));
      }
      const std::string_view argument = t[++i];
      if (t[i - 1] == "--with") {
        const TypeDescriptor* type = text::findType(schema, argument);
        if (type == nullptr || type->kind != TypeKind::Struct) {
          return failed("entity list", textError(text::TextError::UnknownType, argument));
        }
        with.push_back(type->id);
        continue;
      }
      const auto equals = argument.find('=');
      if (equals == std::string_view::npos) {
        return failed("entity list", usageError("entity list [--with <Type>]... [--where <Type>.<field>=<value>]..."));
      }
      const std::string_view pathText = argument.substr(0, equals);
      const std::string_view valueText = argument.substr(equals + 1);
      const auto path = text::parsePath(schema, pathText);
      if (path.isErr()) return failed("entity list", textError(path.error(), pathText));
      std::vector<std::string_view> valueTokens;
      std::size_t start = 0;
      while (true) {  // J5: vectors are comma-separated
        const auto comma = valueText.find(',', start);
        valueTokens.push_back(valueText.substr(start, comma == std::string_view::npos ? std::string_view::npos
                                                                                      : comma - start));
        if (comma == std::string_view::npos) break;
        start = comma + 1;
      }
      const auto value = text::parseValue(schema, *path.value().leaf, valueTokens);
      if (value.isErr()) return failed("entity list", textError(value.error(), valueText));
      where.push_back(Where{{EntityGuid{}, path.value().component, path.value().leaf->id}, value.value()});
    }
    const std::vector<EntityGuid> entities = connection_.listEntities();
    const auto components = batch_->listComponents(entities);
    // Candidates: alive, with every --with type and every --where component.
    std::vector<std::size_t> candidates;
    for (std::size_t e = 0; e < entities.size(); ++e) {
      if (components[e].isErr()) continue;
      const auto& has = components[e].value();
      const auto contains = [&](TypeId id) { return std::find(has.begin(), has.end(), id) != has.end(); };
      bool keep = std::all_of(with.begin(), with.end(), contains);
      for (const Where& w : where) keep = keep && contains(w.address.component);
      if (keep) candidates.push_back(e);
    }
    if (!where.empty()) {
      std::vector<access::PropertyAddress> addresses;
      for (const std::size_t e : candidates) {
        for (const Where& w : where) addresses.push_back({entities[e], w.address.component, w.address.field});
      }
      const auto values = batch_->getProperties(addresses);
      std::vector<std::size_t> matched;
      for (std::size_t c = 0; c < candidates.size(); ++c) {
        bool keep = true;
        for (std::size_t w = 0; w < where.size(); ++w) {
          const auto& value = values[c * where.size() + w];
          keep = keep && value.isOk() && sameBits(value.value(), where[w].value);
        }
        if (keep) matched.push_back(candidates[c]);
      }
      candidates = std::move(matched);
    }
    std::string human;
    Value result = Value::array();
    for (const std::size_t e : candidates) {
      std::string names;
      Value componentNames = Value::array();
      for (const TypeId component : components[e].value()) {
        const std::string name = typeName(schema, component);
        if (!names.empty()) names += ',';
        names += name;
        componentNames.push(Value::string(name));
      }
      human += text::formatEntity(entities[e]) + " " + (names.empty() ? "-" : names) + "\n";
      Value entry = Value::object();
      entry.set("guid", Value::string(text::formatEntity(entities[e])));
      entry.set("components", std::move(componentNames));
      result.push(std::move(entry));
    }
    return done("entity list", std::move(human), std::move(result));
  }

  // entity inspect <guid>
  if (is("entity", "inspect")) {
    if (t.size() != 3) return failed("entity inspect", usageError("entity inspect <guid>"));
    const auto entity = text::parseEntity(t[2]);
    if (entity.isErr()) return failed("entity inspect", textError(entity.error(), t[2]));
    const auto components = connection_.listComponents(entity.value());
    if (components.isErr()) {
      return failed("entity inspect", refusedError(components.error(), subject({{"guid", Value::string(std::string(t[2]))}})));
    }
    std::vector<access::PropertyAddress> addresses;
    std::vector<std::pair<TypeId, text::LeafPath>> leaves;
    for (const TypeId component : components.value()) {
      for (text::LeafPath& leaf : text::leavesOf(schema, component)) {
        addresses.push_back({entity.value(), component, leaf.leaf->id});
        leaves.emplace_back(component, std::move(leaf));
      }
    }
    const auto values = batch_->getProperties(addresses);
    std::string human = text::formatEntity(entity.value()) + "\n";
    Value componentValues = Value::object();
    for (std::size_t i = 0; i < leaves.size(); ++i) {
      const auto& [component, leaf] = leaves[i];
      human += "  " + leaf.path + " = ";
      const std::string name = typeName(schema, component);
      if (componentValues.find(name) == nullptr) componentValues.set(name, Value::object());
      Value fieldValue;
      if (values[i].isOk()) {
        human += text::formatValue(schema, *leaf.leaf, values[i].value());
        fieldValue = jsonValue(schema, *leaf.leaf, values[i].value());
      } else {
        human += "(refused " + std::string(access::toString(values[i].error())) + ")";
      }
      human += "\n";
      Value updated = *componentValues.find(name);
      updated.set(leaf.path.substr(name.size() + 1), std::move(fieldValue));
      componentValues.set(name, std::move(updated));
    }
    Value result = Value::object();
    result.set("guid", Value::string(text::formatEntity(entity.value())));
    result.set("components", std::move(componentValues));
    return done("entity inspect", std::move(human), std::move(result));
  }

  // property get <guid> <Type>.<field>  (alias: entity get)
  if (is("property", "get") || is("entity", "get")) {
    if (t.size() != 4) return failed("property get", usageError(std::string(t[0]) + " get <guid> <Type>.<field>"));
    const auto entity = text::parseEntity(t[2]);
    if (entity.isErr()) return failed("property get", textError(entity.error(), t[2]));
    const auto path = text::parsePath(schema, t[3]);
    if (path.isErr()) return failed("property get", textError(path.error(), t[3]));
    const auto value = connection_.getProperty({entity.value(), path.value().component, path.value().leaf->id});
    const auto leaf = leafOf(schema, path.value().component, path.value().leaf->id);
    const std::string canonical = leaf ? leaf->path : std::string(t[3]);
    if (value.isErr()) {
      return failed("property get", refusedError(value.error(), subject({{"guid", Value::string(std::string(t[2]))},
                                                                          {"path", Value::string(canonical)}})));
    }
    Value result = Value::object();
    result.set("guid", Value::string(text::formatEntity(entity.value())));
    result.set("path", Value::string(canonical));
    result.set("value", jsonValue(schema, *path.value().leaf, value.value()));
    return done("property get", text::formatValue(schema, *path.value().leaf, value.value()) + "\n", std::move(result));
  }

  // Writes (Spec 0055 ruling Q4, T-a): one ticketed submission each.
  const bool isWrite = is("entity", "create") || is("entity", "destroy") || is("component", "add") ||
                       is("component", "remove") || is("property", "set") || is("entity", "set");
  if (isWrite) {
    std::string command = is("entity", "set") ? "property set" : std::string(t[0]) + " " + std::string(t[1]);
    auto parsed = parseWrite(t);
    if (parsed.isErr()) return failed(command, parsed.error());
    std::vector<access::Command> commands = std::move(parsed.value());
    auto pending = std::make_unique<Pending>();
    pending->command = command;
    pending->subscription = connection_.subscribe(filterFor(commands));
    if (commands.size() == 1) {
      const access::CommandTicket ticket = connection_.submit(commands.front());
      pending->tickets = access::TransactionTicket{ticket, 1};
    } else {
      pending->tickets = connection_.submitTransaction(commands);
    }
    pending->commands = std::move(commands);
    pending_ = std::move(pending);
    Reply reply;
    reply.command = std::move(command);
    reply.outcome = Outcome::Submitted;
    reply.result = Value::object();
    reply.result.set("ticket", Value::number(pending_->tickets.first.value));
    if (pending_->tickets.count > 1) reply.result.set("count", Value::number(pending_->tickets.count));
    return reply;
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "capture-directional-shadow-diagnostic") {
    const std::string command = "runtime capture-directional-shadow-diagnostic";
    const auto malformed = [&] { return failed(command, usageError("runtime capture-directional-shadow-diagnostic <manifest>")); };
    if (t.size() != 3) return malformed();
    if (!control_ || !control_->status().supportsDirectionalShadowDiagnosticCapture)
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "update Runtime for directional shadow diagnostics"));
    std::ifstream file(std::string(t[2]), std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (!file || size <= 0 || size > 8192) return malformed();
    file.seekg(0);
    std::string row;
    const auto read = [&] {
      if (!std::getline(file, row)) return false;
      if (!row.empty() && row.back() == '\r') row.pop_back();
      return true;
    };
    const auto integer = [](std::string_view token, auto& output) {
      const auto end = token.data() + token.size();
      const auto result = std::from_chars(token.data(), end, output);
      return result.ec == std::errc{} && result.ptr == end;
    };
    connection::DirectionalShadowDiagnosticRequest request{};
    if (!read()) return malformed();
    auto fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "document" || !integer(fields[2], request.document.documentRevision))
      return malformed();
    const auto document = text::parseEntity(fields[1]);
    if (document.isErr()) return malformed();
    request.document.documentId = document.value();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "projection" || !integer(fields[2], request.generation)) return malformed();
    const auto apply = ac::parseApplyId(fields[1]);
    if (apply.isErr()) return malformed();
    request.apply = apply.value();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 20 || fields[0] != "camera") return malformed();
    const auto matrix = parseFloats<16>(fields, 1);
    const auto lens = parseFloats<3>(fields, 17);
    if (!matrix || !lens) return malformed();
    request.camera = {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]};
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "extent" || !integer(fields[1], request.extent.width) ||
        !integer(fields[2], request.extent.height) || !request.extent.valid()) return malformed();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (!fields.empty() && fields[0] == "viewport") {
      connection::ViewportStamp stamp{};
      if (fields.size() != 3 || !integer(fields[1], stamp.sceneGeneration) ||
          !integer(fields[2], stamp.revision) || stamp.sceneGeneration != request.generation || !read()) return malformed();
      request.viewport = stamp;
    }
    for (std::size_t i = 0; i < request.paths.size(); ++i) {
      if ((i != 0 && !read()) || !row.starts_with("output ") || row.size() <= 7) return malformed();
      request.paths[i] = row.substr(7);
    }
    if (read()) return malformed();
    const auto captured = control_->captureDirectionalShadowDiagnostic(request);
    if (captured.isErr()) {
      const std::string code(connection::toString(captured.error()));
      auto reply = failed(command, plainError(code, ErrorCategory::Refused, "directional shadow diagnostic refused: " + code));
      if (captured.error() == connection::RenderLookCaptureError::CaptureFailed) {
        reply.result = Value::object();
        reply.result.set("normalPath", Value::string(request.paths[0]));
        reply.result.set("withoutDirectionalShadowsPath", Value::string(request.paths[1]));
      }
      return reply;
    }
    const auto& pair = captured.value();
    Value result = Value::object(), doc = Value::object();
    doc.set("documentId", Value::string(text::formatEntity(pair.document.documentId)));
    doc.set("documentRevision", Value::number(pair.document.documentRevision));
    result.set("document", std::move(doc));
    result.set("applyId", Value::string(ac::toString(pair.apply)));
    result.set("generation", Value::number(pair.generation));
    result.set("activeCamera", Value::string(text::formatEntity(pair.activeCamera)));
    result.set("normal", stepJson({0, false, pair.frame, pair.images[0]}, true));
    result.set("withoutDirectionalShadows", stepJson({0, false, pair.frame, pair.images[1]}, true));
    return done(command, "Captured normal shading and shading without directional shadows.\n", std::move(result));
  }

  if (t.size() >= 2 && t[0] == "runtime" &&
      (t[1] == "pick-glass-material-binding" || t[1] == "capture-glass-diagnostic")) {
    const bool capture = t[1] == "capture-glass-diagnostic";
    const std::string command = "runtime " + std::string(t[1]);
    const auto malformed = [&] { return failed(command, usageError(command + " <manifest>")); };
    if (t.size() != 3) return malformed();
    if (!control_ || !control_->status().supportsGlassDiagnosticCapture)
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "update Runtime for glass diagnostics"));

    std::ifstream file(std::string(t[2]), std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (!file || size <= 0 || size > 8192) return malformed();
    file.seekg(0);
    std::string row;
    const auto read = [&] {
      if (!std::getline(file, row)) return false;
      if (!row.empty() && row.back() == '\r') row.pop_back();
      return true;
    };
    const auto integer = [](std::string_view token, auto& output) {
      const auto end = token.data() + token.size();
      const auto parsed = std::from_chars(token.data(), end, output);
      return parsed.ec == std::errc{} && parsed.ptr == end;
    };
    connection::GlassDiagnosticRequest request{};
    auto& basis = request.observation;
    if (!read()) return malformed();
    auto field = tokenize(row);
    if (field.size() != 3 || field[0] != "document" || !integer(field[2], basis.document.documentRevision))
      return malformed();
    const auto document = text::parseEntity(field[1]);
    if (document.isErr()) return malformed();
    basis.document.documentId = document.value();

    if (!read()) return malformed();
    field = tokenize(row);
    if (field.size() != 3 || field[0] != "projection" || !integer(field[2], basis.generation)) return malformed();
    const auto apply = ac::parseApplyId(field[1]);
    if (apply.isErr()) return malformed();
    basis.apply = apply.value();

    if (!read()) return malformed();
    field = tokenize(row);
    if (field.size() != 20 || field[0] != "camera") return malformed();
    const auto matrix = parseFloats<16>(field, 1);
    const auto lens = parseFloats<3>(field, 17);
    if (!matrix || !lens) return malformed();
    basis.camera = {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]};

    if (!read()) return malformed();
    field = tokenize(row);
    if (field.size() != 3 || field[0] != "extent" || !integer(field[1], basis.extent.width) ||
        !integer(field[2], basis.extent.height)) return malformed();
    if (!read()) return malformed();
    field = tokenize(row);
    if (field.size() != 3 || field[0] != "pixel" || !integer(field[1], basis.pixel[0]) ||
        !integer(field[2], basis.pixel[1])) return malformed();

    bool extra = read();
    field = extra ? tokenize(row) : decltype(field){};
    if (!field.empty() && field[0] == "viewport") {
      connection::ViewportStamp stamp{};
      if (field.size() != 3 || !integer(field[1], stamp.sceneGeneration) || !integer(field[2], stamp.revision))
        return malformed();
      basis.viewport = stamp;
      extra = read();
    }
    if (!basis.valid()) return malformed();
    const auto resultFor = [&](const connection::MaterialDiagnosticTarget& binding) {
      Value result = Value::object(), target = Value::object(), doc = Value::object(), pixel = Value::array();
      doc.set("documentId", Value::string(text::formatEntity(basis.document.documentId)));
      doc.set("documentRevision", Value::number(basis.document.documentRevision));
      result.set("document", std::move(doc));
      result.set("applyId", Value::string(ac::toString(basis.apply)));
      result.set("generation", Value::number(basis.generation));
      for (const auto coordinate : basis.pixel) pixel.push(Value::number(static_cast<std::uint64_t>(coordinate)));
      result.set("pixel", std::move(pixel));
      target.set("entity", Value::string(text::formatEntity(binding.entity)));
      target.set("mesh", Value::string(asset_system::toString(binding.mesh)));
      target.set("material", Value::string(asset_system::toString(binding.material)));
      target.set("slot", Value::string(std::string(connection::kMaterialBindingSlot)));
      result.set("target", std::move(target));
      return result;
    };
    if (!capture) {
      if (extra) return malformed();
      const auto pick = control_->pickGlassMaterialBinding(basis);
      if (pick.isErr()) {
        const std::string code(connection::toString(pick.error()));
        return failed(command, plainError(code, ErrorCategory::Refused, "glass binding refused: " + code));
      }
      auto result = resultFor(pick.value().target);
      result.set("distance", Value::number(pick.value().distance));
      return done(command, "Located front glass binding.\n", std::move(result));
    }
    if (!extra) return malformed();
    field = tokenize(row);
    if (field.size() != 4 || field[0] != "target") return malformed();
    const auto entity = text::parseEntity(field[1]);
    const auto mesh = asset_system::parseAssetGuid(field[2]);
    const auto material = asset_system::parseAssetGuid(field[3]);
    if (entity.isErr() || mesh.isErr() || material.isErr()) return malformed();
    request.target = {entity.value(), mesh.value(), material.value()};
    for (auto& path : request.paths) {
      if (!read() || !row.starts_with("output ") || row.size() <= 7) return malformed();
      path = row.substr(7);
    }
    if (read()) return malformed();

    const auto captured = control_->captureGlassDiagnostic(request);
    if (captured.isErr()) {
      const std::string code(connection::toString(captured.error()));
      if (captured.error() == connection::RenderLookCaptureError::OutcomeUnknown) {
        return failed(command, plainError(code, ErrorCategory::Connection,
            "glass capture outcome unknown. Check both paths and confirm the request finished before retry: " +
            request.paths[0] + ", " + request.paths[1]));
      }
      return failed(command, plainError(code, ErrorCategory::Refused, "glass diagnostic refused: " + code));
    }
    const auto& pair = captured.value();
    auto result = resultFor(pair.target);
    result.set("baseColorTexture", Value::string(asset_system::toString(pair.baseColorTexture)));
    result.set("alphaMode", Value::string("Blend"));
    result.set("factorAlpha", Value::number(pair.factorAlpha));
    result.set("normal", stepJson({0, false, pair.frames[0], pair.images[0]}, true));
    result.set("blendAlpha", stepJson({0, false, pair.frames[1], pair.images[1]}, true));
    return done(command, "Captured normal shading and Blend Alpha.\n", std::move(result));
  }

  if (t.size() >= 2 && t[0] == "runtime" &&
      (t[1] == "capture-material-diagnostic" || t[1] == "capture-normal-roughness-diagnostic" ||
       t[1] == "capture-metallic-environment-diagnostic")) {
    const bool metallic = t[1] == "capture-metallic-environment-diagnostic";
    const bool triplet = metallic || t[1] == "capture-normal-roughness-diagnostic";
    const std::string command = "runtime " + std::string(t[1]);
    const auto malformed = [&] { return failed(command, usageError(command + " <manifest>")); };
    if (t.size() != 3) return malformed();
    const auto status = control_ ? control_->status() : connection::RuntimeStatus{};
    if (!(metallic ? status.supportsMetallicEnvironmentDiagnosticCapture :
          (triplet ? status.supportsNormalRoughnessDiagnosticCapture : status.supportsMaterialDiagnosticCapture)))
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "update Runtime for material diagnostics"));
    std::ifstream file(std::string(t[2]), std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (!file || size <= 0 || size > 8192) return malformed();
    file.seekg(0);
    std::string row;
    const auto read = [&] {
      if (!std::getline(file, row)) return false;
      if (!row.empty() && row.back() == '\r') row.pop_back();
      return true;
    };
    const auto integer = [](std::string_view token, auto& output) {
      const auto end = token.data() + token.size();
      const auto result = std::from_chars(token.data(), end, output);
      return result.ec == std::errc{} && result.ptr == end;
    };
    connection::NormalRoughnessDiagnosticRequest request{};
    if (!read()) return malformed();
    auto fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "document" || !integer(fields[2], request.document.documentRevision))
      return malformed();
    const auto document = text::parseEntity(fields[1]);
    if (document.isErr()) return malformed();
    request.document.documentId = document.value();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "projection" || !integer(fields[2], request.generation)) return malformed();
    const auto apply = ac::parseApplyId(fields[1]);
    if (apply.isErr()) return malformed();
    request.apply = apply.value();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 20 || fields[0] != "camera") return malformed();
    const auto matrix = parseFloats<16>(fields, 1);
    const auto lens = parseFloats<3>(fields, 17);
    if (!matrix || !lens) return malformed();
    request.camera = {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]};
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "extent" || !integer(fields[1], request.extent.width) ||
        !integer(fields[2], request.extent.height) || !request.extent.valid()) return malformed();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 4 || fields[0] != "target") return malformed();
    const auto entity = text::parseEntity(fields[1]);
    const auto mesh = asset_system::parseAssetGuid(fields[2]);
    const auto material = asset_system::parseAssetGuid(fields[3]);
    if (entity.isErr() || mesh.isErr() || material.isErr()) return malformed();
    request.target = {entity.value(), mesh.value(), material.value()};
    if (!read()) return malformed();
    fields = tokenize(row);
    if (!fields.empty() && fields[0] == "viewport") {
      connection::ViewportStamp stamp{};
      if (fields.size() != 3 || !integer(fields[1], stamp.sceneGeneration) ||
          !integer(fields[2], stamp.revision) || stamp.sceneGeneration != request.generation || !read()) return malformed();
      request.viewport = stamp;
    }
    for (std::size_t i = 0; i < (triplet ? 3u : 2u); ++i) {
      if ((i != 0 && !read()) || !row.starts_with("output ") || row.size() <= 7) return malformed();
      request.paths[i] = row.substr(7);
    }
    if (read()) return malformed();
    const auto identity = [](const auto& captured) {
      Value result = Value::object(), target = Value::object(), document = Value::object();
      document.set("documentId", Value::string(text::formatEntity(captured.document.documentId)));
      document.set("documentRevision", Value::number(captured.document.documentRevision));
      result.set("document", std::move(document));
      result.set("applyId", Value::string(ac::toString(captured.apply)));
      result.set("generation", Value::number(captured.generation));
      target.set("entity", Value::string(text::formatEntity(captured.target.entity)));
      target.set("mesh", Value::string(asset_system::toString(captured.target.mesh)));
      target.set("material", Value::string(asset_system::toString(captured.target.material)));
      result.set("target", std::move(target));
      return result;
    };
    if (metallic) {
      const auto captured = control_->captureMetallicEnvironmentDiagnostic({request.document, request.apply,
          request.generation, request.camera, request.extent, request.target, request.paths, request.viewport});
      if (captured.isErr()) {
        const std::string code(connection::toString(captured.error()));
        if (captured.error() == connection::RenderLookCaptureError::OutcomeUnknown)
          return failed(command, plainError(code, ErrorCategory::Connection,
              "Metallic environment capture outcome unknown. Confirm the request finished and check the paths before retrying: " +
              request.paths[0] + ", " + request.paths[1] + ", " + request.paths[2]));
        return failed(command, plainError(code, ErrorCategory::Refused, "metallic environment diagnostic refused: " + code));
      }
      const auto& set = captured.value();
      auto result = identity(set);
      result.set("packedMap", set.packedMap ? Value::string(asset_system::toString(*set.packedMap)) : Value());
      result.set("metallicFactor", Value::number(set.metallicFactor));
      auto environment = Value::object();
      environment.set("state", Value::string(set.usesEnvironmentSpecular ? "Ibl" : "NoEnvironment"));
      environment.set("asset", set.environmentAsset ? Value::string(asset_system::toString(*set.environmentAsset)) : Value());
      result.set("environment", std::move(environment));
      for (std::size_t i = 0; i < set.images.size(); ++i)
        result.set(std::string(connection::kMetallicEnvironmentRoles[i]), stepJson({0, false, set.frames[i], set.images[i]}, true));
      return done(command, "Captured shading, target environment specular control and metallic.\n", std::move(result));
    }
    if (triplet) {
      const auto captured = control_->captureNormalRoughnessDiagnostic(request);
      if (captured.isErr()) {
        const std::string code(connection::toString(captured.error()));
        auto reply = failed(command, plainError(code, ErrorCategory::Refused, "normal and roughness diagnostic refused: " + code));
        if (captured.error() == connection::RenderLookCaptureError::CaptureFailed) {
          Value paths = Value::array();
          for (const auto& path : request.paths) paths.push(Value::string(path));
          reply.result = Value::object();
          reply.result.set("outputs", std::move(paths));
        }
        return reply;
      }
      const auto& set = captured.value();
      auto result = identity(set);
      result.set("normalMap", set.normalMap ? Value::string(asset_system::toString(*set.normalMap)) : Value());
      result.set("packedMap", set.packedMap ? Value::string(asset_system::toString(*set.packedMap)) : Value());
      result.set("roughnessFactor", Value::number(set.roughnessFactor));
      for (std::size_t i = 0; i < set.images.size(); ++i)
        result.set(std::string(connection::kNormalRoughnessRoles[i]), stepJson({0, false, set.frames[i], set.images[i]}, true));
      return done(command, "Captured normal shading, shading normal and roughness.\n", std::move(result));
    }
    const auto captured = control_->captureMaterialDiagnostic({request.document, request.apply, request.generation,
        request.camera, request.extent, request.target, {request.paths[0], request.paths[1]}, request.viewport});
    if (captured.isErr()) {
      const std::string code(connection::toString(captured.error()));
      auto reply = failed(command, plainError(code, ErrorCategory::Refused, "material diagnostic refused: " + code));
      if (captured.error() == connection::RenderLookCaptureError::CaptureFailed) {
        reply.result = Value::object();
        reply.result.set("normalPath", Value::string(request.paths[0]));
        reply.result.set("baseColorPath", Value::string(request.paths[1]));
      }
      return reply;
    }
    const auto& pair = captured.value();
    auto result = identity(pair);
    Value factor = Value::array();
    result.set("texture", Value::string(asset_system::toString(pair.texture)));
    for (const float component : pair.factor) factor.push(Value::number(component));
    result.set("factor", std::move(factor));
    result.set("normal", stepJson({0, false, pair.frames[0], pair.images[0]}, true));
    result.set("baseColor", stepJson({0, false, pair.frames[1], pair.images[1]}, true));
    return done(command, "Captured normal shading and base color.\n", std::move(result));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "capture-look") {
    const std::string command = "runtime capture-look";
    const auto malformed = [&] { return failed(command, usageError("runtime capture-look <manifest>")); };
    if (t.size() != 3) return malformed();
    const auto capabilities = control_ != nullptr ? control_->status() : connection::RuntimeStatus{};
    if (!capabilities.supportsRenderLookCapture)
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "render look capture is unavailable"));
    std::ifstream file(std::string(t[2]), std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (!file || size <= 0 || size > 512 * 1024) return malformed();
    file.seekg(0);
    std::string row;
    std::uint64_t unusedEnd = 0;
    if (!std::getline(file, row)) return malformed();
    auto guardCommand = parseSceneWrite(tokenize(row), unusedEnd, row);
    if (guardCommand.isErr() || guardCommand.value().size() != 1) return malformed();
    const auto* guard = std::get_if<ac::RequireRenderLookDocument>(&guardCommand.value().front());
    if (!guard || !std::getline(file, row)) return malformed();
    const auto basis = tokenize(row);
    if (basis.size() != 3 || basis[0] != "projection") return malformed();
    const auto apply = ac::parseApplyId(basis[1]);
    std::uint64_t generation = 0;
    const auto parsed = std::from_chars(basis[2].data(), basis[2].data() + basis[2].size(), generation);
    if (apply.isErr() || parsed.ec != std::errc{} || parsed.ptr != basis[2].data() + basis[2].size() ||
        !std::getline(file, row)) return malformed();
    const auto lens = tokenize(row);
    if (lens.size() != 20 || lens[0] != "camera") return malformed();
    const auto matrix = parseFloats<16>(lens, 1);
    const auto limits = parseFloats<3>(lens, 17);
    if (!matrix || !limits) return malformed();

    connection::RenderLookCaptureRequest request{guard->expectedDocument, apply.value(), generation, guard->basis,
        {*matrix, (*limits)[0], (*limits)[1], (*limits)[2]}, {}, {}};
    const auto read = [&] {
      if (!std::getline(file, row)) return false;
      if (!row.empty() && row.back() == '\r') row.pop_back();
      return true;
    };
    if (!read()) return malformed();
    const auto extent = tokenize(row);
    if (!extent.empty() && extent[0] == "extent") {
      const auto dimension = [](std::string_view token, std::uint32_t& output) {
        const auto end = token.data() + token.size();
        const auto result = std::from_chars(token.data(), end, output);
        return result.ec == std::errc{} && result.ptr == end;
      };
      if (extent.size() != 3 || !dimension(extent[1], request.extent.width) ||
          !dimension(extent[2], request.extent.height) || !request.extent.valid()) return malformed();
      if (request.extent != connection::RenderLookExtent{} && !capabilities.supportsRenderLookCaptureExtent)
        return failed(command, plainError("Unsupported", ErrorCategory::Refused, "update Runtime for this capture extent"));
      if (!read()) return malformed();
    }
    const std::size_t count = 8 + 3 * request.basis.lightRoster.size();
    for (std::size_t i = 0; i < request.looks.size(); ++i) {
      if ((i != 0 && !read()) || !row.starts_with("output ") || row.size() <= 7) return malformed();
      request.paths[i] = row.substr(7);
      for (std::size_t field = 0; field < count; ++field) {
        if (!read()) return malformed();
        auto writeCommand = parseSceneWrite(tokenize(row), unusedEnd, row);
        if (writeCommand.isErr() || writeCommand.value().size() != 1) return malformed();
        const auto* value = std::get_if<ac::SetProperty>(&writeCommand.value().front());
        if (!value) return malformed();
        request.looks[i].push_back(*value);
      }
    }
    if (read()) return malformed();
    const auto captured = control_->captureRenderLook(request);
    if (captured.isErr()) {
      const std::string code(connection::toString(captured.error()));
      return failed(command, plainError(code, ErrorCategory::Refused, "render look capture refused: " + code));
    }
    const auto& pair = captured.value();
    Value result = Value::object();
    result.set("applyId", Value::string(ac::toString(pair.apply)));
    result.set("generation", Value::number(pair.generation));
    result.set("activeCamera", Value::string(text::formatEntity(pair.activeCamera)));
    result.set("A", stepJson({0, false, pair.frames[0], pair.images[0]}, true));
    result.set("B", stepJson({0, false, pair.frames[1], pair.images[1]}, true));
    return done(command, "Captured A and B.\n", std::move(result));
  }

  // runtime pause | resume | step [--frames <n>] [--capture [<path>]]
  if (t.size() >= 2 && t[0] == "runtime" && (t[1] == "pause" || t[1] == "resume" || t[1] == "step")) {
    const std::string command = "runtime " + std::string(t[1]);
    if (control_ == nullptr) {
      return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                        "this connection carries no Runtime control"));
    }
    if (t[1] != "step") {
      if (t.size() != 2) return failed(command, usageError(command));
      if (t[1] == "pause") {
        control_->pause();
      } else {
        control_->resume();
      }
      Value result = Value::object();
      result.set("paused", Value::boolean(t[1] == "pause"));
      return done(command, t[1] == "pause" ? "paused\n" : "running\n", std::move(result));
    }
    connection::StepRequest request;
    bool capture = false;
    for (std::size_t i = 2; i < t.size(); ++i) {
      if (t[i] == "--frames" && i + 1 < t.size()) {
        const std::string_view n = t[++i];
        std::uint64_t frames = 0;
        bool valid = !n.empty() && n.size() <= 9;
        for (const char c : n) {
          valid = valid && c >= '0' && c <= '9';
          if (valid) frames = frames * 10 + static_cast<std::uint64_t>(c - '0');
        }
        if (!valid || frames == 0) return failed(command, textError(text::TextError::MalformedNumber, n));
        request.frames = static_cast<std::uint32_t>(frames);
      } else if (t[i] == "--with-overlay") {
        request.withOverlay = true;  // Plan 0066 P2 (Spec 0066 R5): only this client's own overlay
      } else if (t[i] == "--capture") {
        capture = true;
        if (i + 1 < t.size() && !t[i + 1].starts_with("--")) {
          // The Runtime writes the image, in its own working directory:
          // the path goes as an absolute one. A directory gets capture.png.
          std::error_code error;
          std::filesystem::path path = std::filesystem::absolute(std::filesystem::path(t[++i]), error);
          if (std::filesystem::is_directory(path, error)) path /= "capture.png";
          request.imagePath = path.lexically_normal().string();
        }
      } else {
        return failed(command, usageError("runtime step [--frames <n>] [--capture [<path>] [--with-overlay]]"));
      }
    }
    if (request.withOverlay && !capture) {
      return failed(command, usageError("runtime step [--frames <n>] [--capture [<path>] [--with-overlay]]"));
    }
    auto pending = std::make_unique<Pending>();
    pending->kind = Pending::Kind::Step;
    pending->command = command;
    pending->capture = capture;
    pending->step = std::make_shared<std::optional<atlantis::Result<connection::FrameReport, connection::ControlError>>>();
    control_->step(request, [slot = pending->step](atlantis::Result<connection::FrameReport, connection::ControlError> r) {
      *slot = std::move(r);
    });
    pending_ = std::move(pending);
    if (pending_->step->has_value()) return poll();  // a remote control completes the step before returning
    Reply reply;
    reply.command = command;
    reply.outcome = Outcome::Submitted;
    return reply;
  }

  // Spec 0192 / ADR-0233 D1: runtime capture-renderdoc [--output <prefix>] [--title <text>] [--with-overlay]
  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "capture-renderdoc") {
    const std::string command = "runtime capture-renderdoc";
    constexpr std::string_view kUsage = "runtime capture-renderdoc [--output <prefix>] [--title <text>] [--with-overlay]";
    if (control_ == nullptr) {
      return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                        "this connection carries no Runtime control"));
    }
    connection::RenderDocCaptureRequest request;
    for (std::size_t i = 2; i < t.size(); ++i) {
      if (t[i] == "--output" && i + 1 < t.size()) {
        std::error_code ec;
        std::filesystem::path path = std::filesystem::absolute(std::filesystem::path(t[++i]), ec);
        request.outputPathPrefix = path.lexically_normal().string();
      } else if (t[i] == "--title" && i + 1 < t.size()) {
        request.title = std::string(t[++i]);
      } else if (t[i] == "--with-overlay") {
        request.withOverlay = true;
      } else {
        return failed(command, usageError(kUsage));
      }
    }
    auto pending = std::make_unique<Pending>();
    pending->kind = Pending::Kind::RenderDoc;
    pending->command = command;
    pending->renderDoc = std::make_shared<std::optional<connection::RenderDocCaptureResult>>();
    control_->captureRenderDoc(request, [slot = pending->renderDoc](connection::RenderDocCaptureResult r) {
      *slot = std::move(r);
    });
    pending_ = std::move(pending);
    if (pending_->renderDoc->has_value()) return poll();
    Reply reply;
    reply.command = command;
    reply.outcome = Outcome::Submitted;
    return reply;
  }

  // Plan 0066 P2 (Spec 0066 R2, R6; ADR-0132 D2): this client's Viewport overlay.
  //   runtime overlay select <guid>...   (a selection-only overlay, outlined by the Runtime)
  //   runtime overlay clear
  //   runtime overlay set <file|->        (the JSON form; read by the invocation, see setViewportOverlay())
  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "overlay") {
    const std::string command = t.size() >= 3 ? "runtime overlay " + std::string(t[2]) : "runtime overlay";
    constexpr std::string_view kUsage = "runtime overlay set <file|-> | runtime overlay select <guid>... | runtime overlay clear";
    if (control_ == nullptr) {
      return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                        "this connection carries no Runtime control"));
    }
    if (t.size() == 3 && t[2] == "clear") {
      const auto cleared = control_->setViewportOverlay(std::nullopt);
      if (cleared.isErr()) return failed(command, overlayError(cleared.error()));
      Value result = Value::object();
      result.set("overlay", Value());
      return done(command, "overlay cleared\n", std::move(result));
    }
    if (t.size() >= 4 && t[2] == "select") {
      connection::ViewportOverlay overlay;
      for (std::size_t i = 3; i < t.size(); ++i) {
        const auto entity = text::parseEntity(t[i]);
        if (entity.isErr()) return failed(command, textError(entity.error(), t[i]));
        overlay.selection.push_back(entity.value());
      }
      const auto set = control_->setViewportOverlay(overlay);
      if (set.isErr()) return failed(command, overlayError(set.error()));
      Value selection = Value::array();
      for (const auto& entity : overlay.selection) selection.push(Value::string(text::formatEntity(entity)));
      Value result = Value::object();
      result.set("selection", std::move(selection));
      return done(command, "overlay selects " + std::to_string(overlay.selection.size()) + "\n", std::move(result));
    }
    return failed(command, usageError(std::string(kUsage)));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "playtest") {
    using namespace connection;
    const std::string command = "runtime playtest";
    const auto usage = [&] { return failed(command, usageError(
        "runtime playtest status [INTENT] | begin INTENT DOCUMENT REVISION APPLY GENERATION [START_CAMERA] | "
        "pose INTENT GENERATION SEQUENCE --camera <16 matrix values> FOV NEAR FAR | end INTENT")); };
    if (t.size() < 3) return usage();
    if (!control_) return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                                      "this connection carries no Runtime control"));
    const auto number = [](std::string_view token) -> std::optional<std::uint64_t> {
      std::uint64_t value = 0;
      const auto end = token.data() + token.size();
      const auto result = std::from_chars(token.data(), end, value);
      return result.ec == std::errc{} && result.ptr == end ? std::optional{value} : std::nullopt;
    };
    const auto intent = t.size() > 3 ? number(t[3]) : std::nullopt;
    PlaytestRequest request;
    if (t[2] == "status" && (t.size() == 3 || (t.size() == 4 && intent && *intent != 0))) {
      request = PlaytestStatusRequest{intent};
    } else {
      if (!intent || *intent == 0) return usage();
      if (t[2] == "end" && t.size() == 4) {
        request = PlaytestEnd{*intent};
      } else if (t[2] == "begin" && (t.size() == 8 || t.size() == 9)) {
        const auto document = text::parseEntity(t[4]);
        const auto revision = number(t[5]);
        const auto apply = ac::parseApplyId(t[6]);
        const auto generation = number(t[7]);
        if (document.isErr() || !revision || apply.isErr() || !generation) return usage();
        std::optional<EntityGuid> start;
        if (t.size() == 9) {
          const auto camera = text::parseEntity(t[8]);
          if (camera.isErr() || camera.value() == EntityGuid{}) return usage();
          start = camera.value();
        }
        request = PlaytestBegin{*intent, {document.value(), *revision}, apply.value(), *generation, start};
      } else if (t[2] == "pose" && t.size() == 26 && t[6] == "--camera") {
        const auto generation = number(t[4]), sequence = number(t[5]);
        const auto matrix = parseFloats<16>(t, 7);
        const auto lens = parseFloats<3>(t, 23);
        if (!generation || !sequence || *sequence == 0 || !matrix || !lens) return usage();
        request = PlaytestPose{*intent, *generation, *sequence, {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]}};
      } else return usage();
    }
    const auto result = control_->playtestView(request);
    if (result.isErr()) {
      using E = PlaytestError;
      constexpr std::array names{
          "Unsupported", "Unavailable", "InvalidRequest", "StaleProjection", "Busy", "NotOwner",
          "InvalidStart", "InvalidPose", "StaleIntent", "StalePose", "TransportFailure", "ProtocolFailure", "RpcFailure"};
      const auto error = result.error();
      const auto category = error == E::TransportFailure || error == E::ProtocolFailure
          ? ErrorCategory::Connection : ErrorCategory::Refused;
      const std::string name = names[static_cast<std::size_t>(error)];
      return failed(command, plainError(name, category, "playtest view: " + name));
    }
    const auto& status = result.value();
    constexpr std::array phases{"Idle", "Busy", "Starting", "Playing", "Stopping", "Stopped", "Invalidated"};
    auto data = Value::object();
    data.set("phase", Value::string(phases[static_cast<std::size_t>(status.phase)]));
    data.set("intent", Value::number(status.intent));
    data.set("generation", Value::number(status.generation));
    data.set("sequence", Value::number(status.sequence));
    data.set("marker", status.marker ? Value::number(*status.marker) : Value{});
    Value start;
    if (status.start) {
      start = Value::object();
      auto matrix = Value::array();
      for (const float coordinate : status.start->worldMatrix) matrix.push(Value::number(coordinate));
      start.set("worldMatrix", std::move(matrix));
      start.set("fovYRadians", Value::number(status.start->fovYRadians));
      start.set("nearZ", Value::number(status.start->nearZ));
      start.set("farZ", Value::number(status.start->farZ));
    }
    data.set("start", std::move(start));
    auto description = json::write(data) + "\n";
    return done(command, std::move(description), std::move(data));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "visibility") {
    const std::string command = "runtime visibility";
    const auto usage = [&] { return failed(command, usageError(
        "runtime visibility status | clear GEN REV | set GEN REV [--hide GUID] [--lock GUID] [--keep GUID] | "
        "pick GEN REV selection|alignment --origin X Y Z --direction X Y Z [<second ray>] | "
        "rectangle GEN REV WIDTH HEIGHT LEFT TOP RIGHT BOTTOM --camera <16 matrix values> FOV NEAR FAR")); };
    if (t.size() < 3) return usage();
    if (!control_) return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                                      "this connection carries no Runtime control"));
    const auto refusal = [&](const connection::ViewportVisibilityFailure& error) {
      using E = connection::ViewportVisibilityError;
      const auto category = error.code == E::TransportFailure || error.code == E::ProtocolFailure
          ? ErrorCategory::Connection : ErrorCategory::Refused;
      std::string reason = "viewport operation refused";
      if (error.face) {
        reason += ": ";
        reason += connection::toString(error.face->code);
        if (error.face->rayIndex) reason += " at ray " + std::to_string(*error.face->rayIndex);
      }
      return failed(command, plainError(std::string(connection::toString(error.code)), category, std::move(reason)));
    };
    const auto reply = [&](Value value) {
      auto description = json::write(value) + "\n";
      return done(command, std::move(description), std::move(value));
    };
    if (t.size() == 3 && t[2] == "status") {
      const auto status = control_->viewportVisibility();
      return status.isOk() ? reply(viewportVisibilityJson(status.value())) : refusal(status.error());
    }
    if (t.size() < 5) return usage();
    const auto parse = [](std::string_view value) -> std::optional<std::uint64_t> {
      std::uint64_t count = 0;
      const auto result = std::from_chars(value.data(), value.data() + value.size(), count);
      if (result.ec != std::errc{} || result.ptr != value.data() + value.size()) return {};
      return count;
    };
    const auto generation = parse(t[3]), revision = parse(t[4]);
    if (!generation || !revision) return usage();
    const connection::ViewportStamp stamp{*generation, *revision};
    if (t[2] == "set" || t[2] == "clear") {
      if ((t[2] == "clear" && t.size() != 5) || (t.size() - 5) % 2 != 0) return usage();
      if ((t.size() - 5) / 2 > connection::kViewportVisibilityEntries)
        return refusal({connection::ViewportVisibilityError::TooLarge});
      std::optional<connection::ViewportPolicy> policy;
      if (t[2] == "set") {
        policy.emplace();
        for (std::size_t i = 5; i < t.size(); i += 2) {
          const auto id = text::parseEntity(t[i+1]);
          if (id.isErr() || text::formatEntity(id.value()) != t[i+1]) return usage();
          if (t[i] == "--hide") policy->hidden.push_back(id.value());
          else if (t[i] == "--lock") policy->locked.push_back(id.value());
          else if (t[i] == "--keep") {
            if (!policy->isolated) policy->isolated.emplace();
            policy->isolated->push_back(id.value());
          } else return usage();
        }
        std::ranges::sort(policy->hidden);
        std::ranges::sort(policy->locked);
        if (policy->isolated) std::ranges::sort(*policy->isolated);
        if (const auto error = connection::validateViewportPolicy(*policy)) return refusal({*error});
      }
      const auto state = control_->setViewportVisibility(stamp, std::move(policy));
      return state.isOk() ? reply(viewportVisibilityJson(state.value())) : refusal(state.error());
    }
    if (t[2] == "rectangle") {
      if (t.size() != 31 || t[11] != "--camera") return usage();
      std::array<std::uint32_t, 6> pixels{};
      for (std::size_t j = 0; j < pixels.size(); ++j) {
        const auto n = parse(t[5 + j]);
        if (!n || *n > UINT32_MAX) return usage();
        pixels[j] = static_cast<std::uint32_t>(*n);
      }
      const auto matrix = parseFloats<16>(t, 12);
      const auto lens = parseFloats<3>(t, 28);
      if (!matrix || !lens) return usage();
      const auto [width, height, left, top, right, bottom] = pixels;
      const connection::ViewportRectangleRequest request{stamp, {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]},
                                                          width, height, {left, top, right, bottom}};
      if (!request.valid()) return usage();
      const auto result = control_->pickViewportRectangle(request);
      if (result.isErr()) return refusal(result.error());
      const auto& basis = result.value().basis;
      auto data = Value::object();
      data.set("viewport", viewportStampJson(basis.stamp));
      auto camera = Value::object();
      camera.set("worldMatrix", floatsJson(basis.camera.worldMatrix));
      camera.set("fovYRadians", Value::number(basis.camera.fovYRadians));
      camera.set("nearZ", Value::number(basis.camera.nearZ));
      camera.set("farZ", Value::number(basis.camera.farZ));
      data.set("camera", std::move(camera));
      auto extent = Value::object();
      extent.set("width", Value::number(static_cast<std::uint64_t>(basis.width)));
      extent.set("height", Value::number(static_cast<std::uint64_t>(basis.height)));
      data.set("extent", std::move(extent));
      auto rectangle = Value::object();
      rectangle.set("left", Value::number(static_cast<std::uint64_t>(basis.rectangle.left)));
      rectangle.set("top", Value::number(static_cast<std::uint64_t>(basis.rectangle.top)));
      rectangle.set("right", Value::number(static_cast<std::uint64_t>(basis.rectangle.right)));
      rectangle.set("bottom", Value::number(static_cast<std::uint64_t>(basis.rectangle.bottom)));
      data.set("rectangle", std::move(rectangle));
      auto nodes = Value::array();
      for (const auto& node : result.value().nodes) nodes.push(Value::string(text::formatEntity(node)));
      data.set("nodes", std::move(nodes));
      return reply(std::move(data));
    }
    if (t[2] != "pick" || (t.size() != 14 && t.size() != 22) ||
        (t[5] != "selection" && t[5] != "alignment") || (t[5] == "selection" && t.size() != 14))
      return usage();
    const auto kind = t[5] == "alignment" ? connection::ViewportPickKind::Alignment : connection::ViewportPickKind::Selection;
    std::vector<connection::Ray> rays;
    for (std::size_t i = 6; i < t.size(); i += 8) {
      const auto origin = parseFloats<3>(t, i+1);
      const auto direction = parseFloats<3>(t, i+5);
      if (t[i] != "--origin" || t[i+4] != "--direction" || !origin || !direction ||
          !connection::validAlignmentRay({*origin, *direction})) return usage();
      rays.push_back({*origin, *direction});
    }
    const auto result = control_->pickViewport(stamp, kind, rays);
    if (result.isErr()) return refusal(result.error());
    auto data = viewportStampJson(result.value().stamp);
    const auto* hit = std::get_if<std::optional<connection::RayHit>>(&result.value().value);
    if (hit) {
      Value out;
      if (*hit) {
        out = Value::object();
        out.set("entity", Value::string(text::formatEntity((*hit)->entity)));
        out.set("distance", Value::number((*hit)->distance));
      }
      data.set("hit", std::move(out));
    } else data.set("alignment", alignmentFacesJson(std::get<connection::AlignmentFaces>(result.value().value)));
    return reply(std::move(data));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "material-binding") {
    constexpr std::string_view command = "runtime material-binding";
    const auto usage = [&] { return failed(std::string(command), usageError(
        "runtime material-binding GEN MIN MAX --origin X Y Z --direction X Y Z [--viewport REV]")); };
    if ((t.size() != 13 && t.size() != 15) || t[5] != "--origin" || t[9] != "--direction") return usage();
    if (!control_) return failed(std::string(command), plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                                                  "this connection carries no Runtime control"));
    const auto integer = [](std::string_view value) -> std::optional<std::uint64_t> {
      std::uint64_t out = 0;
      const auto [end, error] = std::from_chars(value.data(), value.data()+value.size(), out);
      return error == std::errc{} && end == value.data()+value.size() ? std::optional{out} : std::nullopt;
    };
    const auto generation = integer(t[2]);
    const auto distances = parseFloats<2>(t, 3);
    const auto origin = parseFloats<3>(t, 6);
    const auto direction = parseFloats<3>(t, 10);
    if (!generation || !distances || !origin || !direction) return usage();
    std::optional<connection::ViewportStamp> viewport;
    if (t.size() == 15) {
      const auto revision = integer(t[14]);
      if (t[13] != "--viewport" || !revision) return usage();
      viewport = connection::ViewportStamp{*generation, *revision};
    }
    const connection::MaterialBindingPickRequest request{{*origin, *direction}, (*distances)[0], (*distances)[1],
                                                         *generation, viewport};
    if (!connection::validMaterialBindingPick(request)) return usage();
    const auto result = control_->pickMaterialBinding(request);
    if (result.isErr()) {
      using E = connection::MaterialBindingPickError;
      const auto category = result.error() == E::TransportFailure || result.error() == E::ProtocolFailure
          ? ErrorCategory::Connection : ErrorCategory::Refused;
      return failed(std::string(command), plainError(std::string(connection::toString(result.error())), category,
          "material binding query refused"));
    }
    const auto& hit = result.value();
    auto data = Value::object();
    data.set("sceneGeneration", Value::number(hit.sceneGeneration));
    if (hit.viewport) {
      auto stamp = Value::object();
      stamp.set("sceneGeneration", Value::number(hit.viewport->sceneGeneration));
      stamp.set("revision", Value::number(hit.viewport->revision));
      data.set("viewport", std::move(stamp));
    }
    data.set("entity", Value::string(text::formatEntity(hit.entity)));
    data.set("mesh", Value::string(asset_system::toString(hit.mesh)));
    data.set("material", Value::string(asset_system::toString(hit.material)));
    data.set("distance", Value::number(hit.distance));
    data.set("slot", Value::string(std::string(connection::kMaterialBindingSlot)));
    auto description = json::write(data) + "\n";
    return done(std::string(command), std::move(description), std::move(data));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "alignment") {
    constexpr std::string_view usage =
        "runtime alignment faces --origin X Y Z --direction X Y Z [--origin X Y Z --direction X Y Z]";
    constexpr std::string_view command = "runtime alignment faces";
    if ((t.size() != 11 && t.size() != 19) || t[2] != "faces")
      return failed(std::string(command), usageError(std::string(usage)));
    if (!control_)
      return failed(std::string(command), plainError("NoRuntimeControl", ErrorCategory::Runtime,
          "this connection carries no Runtime control"));
    std::vector<connection::Ray> rays;
    for (std::size_t i = 3; i < t.size(); i += 8) {
      const auto origin = parseFloats<3>(t, i+1);
      const auto direction = parseFloats<3>(t, i+5);
      if (t[i] != "--origin" || t[i+4] != "--direction" || !origin || !direction ||
          !connection::validAlignmentRay({*origin,*direction}))
        return failed(std::string(command), usageError(std::string(usage)));
      rays.push_back({*origin,*direction});
    }
    const auto result = control_->pickAlignmentFaces(rays);
    if (result.isErr()) {
      const auto& error = result.error();
      return failed(std::string(command), plainError(std::string(connection::toString(error.code)), ErrorCategory::Runtime,
          error.rayIndex ? "alignment face refused for ray " + std::to_string(*error.rayIndex) : "alignment face query refused"));
    }
    auto data = alignmentFacesJson(result.value());
    auto description = connection::json::write(data) + "\n";
    return done(std::string(command), std::move(description), std::move(data));
  }

  // Spec 0064 / ADR-0128 D1-D3 (Plan 0064 P3): the Viewport camera and the
  // ray-cast -- the same RuntimeControl calls Atlantis Editor App makes.
  //   runtime camera set --matrix <16 numbers> --fov <rad> --near <n> --far <f>
  //   runtime camera clear
  //   runtime raycast --origin <x> <y> <z> --direction <x> <y> <z>
  if (t.size() >= 2 && t[0] == "runtime" && (t[1] == "camera" || t[1] == "raycast")) {
    const std::string command = t[1] == "camera" && t.size() >= 3 ? "runtime camera " + std::string(t[2])
                                                                   : "runtime " + std::string(t[1]);
    if (control_ == nullptr) {
      return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                        "this connection carries no Runtime control"));
    }
    if (t[1] == "camera") {
      if (t.size() >= 3 && t[2] == "navigation") {
        constexpr std::string_view usage = "runtime camera navigation [GUID ...]";
        if (t.size() - 3 > connection::kMaxViewportNavigationTargets) {
          return failed(command, usageError(std::string(usage)));
        }
        std::vector<EntityGuid> targets;
        for (std::size_t i = 3; i < t.size(); ++i) {
          const auto entity = text::parseEntity(t[i]);
          if (entity.isErr()) return failed(command, usageError(std::string(usage)));
          targets.push_back(entity.value());
        }
        if (!connection::validViewportNavigationTargets(targets)) return failed(command, usageError(std::string(usage)));
        const auto result = control_->viewportNavigation(targets);
        if (result.isErr()) {
          const auto& error = result.error();
          return failed(command, plainError(std::string(connection::toString(error.code)), ErrorCategory::Runtime,
              error.target ? "viewport navigation failed for " + text::formatEntity(*error.target)
                           : "viewport navigation failed"));
        }
        const auto& value = result.value();
        Value camera = Value::object();
        camera.set("worldMatrix", floatsJson(value.sceneCamera.worldMatrix));
        camera.set("fovYRadians", Value::number(value.sceneCamera.fovYRadians));
        camera.set("nearZ", Value::number(value.sceneCamera.nearZ));
        camera.set("farZ", Value::number(value.sceneCamera.farZ));
        Value bounds = Value::array();
        for (const auto& bound : value.bounds) {
          Value item = Value::object();
          item.set("entity", Value::string(text::formatEntity(bound.entity)));
          item.set("kind", Value::string(bound.kind == connection::ViewportBoundsKind::Mesh ? "mesh" : "origin"));
          item.set("min", floatsJson(bound.min));
          item.set("max", floatsJson(bound.max));
          bounds.push(std::move(item));
        }
        Value navigation = Value::object();
        navigation.set("sceneGeneration", Value::number(value.sceneGeneration));
        navigation.set("sceneCamera", std::move(camera));
        navigation.set("bounds", std::move(bounds));
        const std::string description = connection::json::write(navigation) + "\n";
        return done(command, description, std::move(navigation));
      }
      constexpr std::string_view kUsage =
          "runtime camera set --matrix <16 numbers> --fov <rad> --near <n> --far <f> | runtime camera clear";
      if (t.size() == 3 && t[2] == "clear") {
        control_->setViewportCamera(std::nullopt);
        Value result = Value::object();
        result.set("camera", Value());
        return done(command, "camera cleared\n", std::move(result));
      }
      if (t.size() < 3 || t[2] != "set") return failed(command, usageError(std::string(kUsage)));
      std::optional<std::array<float, 16>> matrix;
      std::optional<float> fov, nearZ, farZ;
      for (std::size_t i = 3; i < t.size();) {
        if (t[i] == "--matrix") {
          matrix = parseFloats<16>(t, i + 1);
          if (!matrix) return failed(command, usageError(std::string(kUsage)));
          i += 17;
        } else if (t[i] == "--fov" || t[i] == "--near" || t[i] == "--far") {
          const auto one = parseFloats<1>(t, i + 1);
          if (!one) return failed(command, usageError(std::string(kUsage)));
          (t[i] == "--fov" ? fov : t[i] == "--near" ? nearZ : farZ) = (*one)[0];
          i += 2;
        } else {
          return failed(command, usageError(std::string(kUsage)));
        }
      }
      if (!matrix || !fov || !nearZ || !farZ) return failed(command, usageError(std::string(kUsage)));
      const connection::ViewportCamera camera{*matrix, *fov, *nearZ, *farZ};
      control_->setViewportCamera(camera);
      Value cameraJson = Value::object();
      cameraJson.set("worldMatrix", floatsJson(camera.worldMatrix));
      cameraJson.set("fovYRadians", Value::number(camera.fovYRadians));
      cameraJson.set("nearZ", Value::number(camera.nearZ));
      cameraJson.set("farZ", Value::number(camera.farZ));
      Value result = Value::object();
      result.set("camera", std::move(cameraJson));
      return done(command, "camera set\n", std::move(result));
    }
    constexpr std::string_view kUsage = "runtime raycast --origin <x> <y> <z> --direction <x> <y> <z>";
    std::optional<std::array<float, 3>> origin, direction;
    for (std::size_t i = 2; i < t.size();) {
      if (t[i] == "--origin" || t[i] == "--direction") {
        const auto three = parseFloats<3>(t, i + 1);
        if (!three) return failed(command, usageError(std::string(kUsage)));
        (t[i] == "--origin" ? origin : direction) = *three;
        i += 4;
      } else {
        return failed(command, usageError(std::string(kUsage)));
      }
    }
    if (!origin || !direction) return failed(command, usageError(std::string(kUsage)));
    // The direction is normalized here; the call takes a unit direction.
    const float length =
        std::sqrt((*direction)[0] * (*direction)[0] + (*direction)[1] * (*direction)[1] + (*direction)[2] * (*direction)[2]);
    if (!(length > 0.0f)) return failed(command, usageError(std::string(kUsage)));
    const connection::Ray ray{*origin, {(*direction)[0] / length, (*direction)[1] / length, (*direction)[2] / length}};
    const auto hit = control_->raycast(ray);
    if (hit.isErr()) {
      return failed(command, plainError(std::string(connection::toString(hit.error())), ErrorCategory::Runtime,
                                        "the Runtime could not ray-cast: " + std::string(connection::toString(hit.error()))));
    }
    Value result = Value::object();
    if (!hit.value().has_value()) {
      result.set("hit", Value());
      return done(command, "no hit\n", std::move(result));
    }
    Value hitJson = Value::object();
    hitJson.set("guid", Value::string(text::formatEntity(hit.value()->entity)));
    hitJson.set("distance", Value::number(hit.value()->distance));
    result.set("hit", std::move(hitJson));
    char distance[32];
    std::snprintf(distance, sizeof(distance), "%g", static_cast<double>(hit.value()->distance));
    return done(command, text::formatEntity(hit.value()->entity) + " " + distance + "\n", std::move(result));
  }

  return failed("", plainError("UnknownCommand", ErrorCategory::Usage, "unknown command '" + std::string(line) + "'"));
}

Reply CommandLayer::submitTransaction(std::vector<access::Command> commands) {
  auto pending = std::make_unique<Pending>();
  pending->kind = Pending::Kind::Transaction;
  pending->command = "tx";
  pending->subscription = connection_.subscribe(connection::EventFilter{});
  pending->tickets = connection_.submitTransaction(commands);
  Value ticket = Value::object();
  ticket.set("first", Value::number(pending->tickets.first.value));
  ticket.set("count", Value::number(pending->tickets.count));
  pending->commands = std::move(commands);
  pending_ = std::move(pending);
  Reply reply;
  reply.command = "tx";
  reply.outcome = Outcome::Submitted;
  reply.result = Value::object();
  reply.result.set("ticket", std::move(ticket));
  return reply;
}

Reply CommandLayer::setViewportOverlay(std::string_view jsonText) {
  const std::string command = "runtime overlay set";
  if (control_ == nullptr) {
    return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime, "this connection carries no Runtime control"));
  }
  const auto parsed = json::parse(jsonText);
  const auto overlay = parsed.isOk() ? connection::overlayFromJson(parsed.value()) : std::nullopt;
  if (!overlay) {
    return failed(command, plainError("MalformedOverlay", ErrorCategory::Text,
                                      "not a Viewport overlay in its JSON form (remote_protocol.md 6.6)"));
  }
  const auto set = control_->setViewportOverlay(*overlay);
  if (set.isErr()) return failed(command, overlayError(set.error()));
  std::size_t segments = 0;
  std::size_t triangles = 0;
  std::size_t points = 0;
  for (const auto& group : overlay->groups) {
    segments += group.segments.size();
    triangles += group.triangles.size();
    points += group.points.size();
  }
  Value result = Value::object();
  result.set("groups", Value::number(static_cast<std::uint64_t>(overlay->groups.size())));
  result.set("selection", Value::number(static_cast<std::uint64_t>(overlay->selection.size())));
  result.set("segments", Value::number(static_cast<std::uint64_t>(segments)));
  result.set("triangles", Value::number(static_cast<std::uint64_t>(triangles)));
  result.set("points", Value::number(static_cast<std::uint64_t>(points)));
  return done(command,
              "overlay set: " + std::to_string(overlay->groups.size()) + " groups, " + std::to_string(overlay->selection.size()) +
                  " selected\n",
              std::move(result));
}

Reply CommandLayer::poll() {
  if (!pending_) return done("", "", Value());
  Pending& pending = *pending_;
  const std::span<const TypeDescriptor> schema = connection_.schema();

  // Plan 0065 P6 (ADR-0131 D3, D5): an apply's outcome is the Runtime's swap,
  // reported as Applied{generation}.
  if (pending.kind == Pending::Kind::Apply) {
    Reply reply = applyOutcome(*pending.receipt);
    if (reply.outcome != Outcome::Submitted) pending_.reset();
    return reply;
  }

  if (pending.kind == Pending::Kind::Step) {
    if (!pending.step->has_value()) {
      Reply reply;
      reply.command = pending.command;
      reply.outcome = Outcome::Submitted;
      return reply;
    }
    const auto result = std::move(**pending.step);
    const std::string command = pending.command;
    const bool capture = pending.capture;
    pending_.reset();
    if (result.isErr()) return failed(command, controlError(result.error()));
    return done(command, stepText(result.value(), capture), stepJson(result.value(), capture));
  }

  if (pending.kind == Pending::Kind::RenderDoc) {
    if (!pending.renderDoc->has_value()) {
      Reply reply;
      reply.command = pending.command;
      reply.outcome = Outcome::Submitted;
      return reply;
    }
    const auto result = std::move(**pending.renderDoc);
    const std::string command = pending.command;
    pending_.reset();
    if (result.isErr()) {
      return failed(command, plainError(std::string(connection::toString(result.error())), ErrorCategory::Runtime,
                                        "RenderDoc capture failed: " + std::string(connection::toString(result.error()))));
    }
    const auto& report = result.value();
    Value data = Value::object();
    data.set("path", Value::string(report.path));
    data.set("frame", Value::number(report.frame));
    data.set("sceneGeneration", Value::number(report.sceneGeneration));
    return done(command, "renderdoc " + report.path + " frame " + std::to_string(report.frame) + "\n", std::move(data));
  }

  // A transaction is empty when it has no commands; it then has no outcome.
  const bool isTransaction = pending.kind == Pending::Kind::Transaction;
  const auto tickets = pending.tickets;
  const auto ticketValue = [&] {
    if (isTransaction) {
      Value ticket = Value::object();
      ticket.set("first", Value::number(tickets.first.value));
      ticket.set("count", Value::number(tickets.count));
      return ticket;
    }
    return Value::number(tickets.first.value);
  };
  for (const access::CommandFailure& failure : connection_.drainFailures()) {
    if (!tickets.contains(failure.ticket)) continue;
    const std::string command = pending.command;
    const std::uint64_t at = failure.ticket.value - tickets.first.value;
    Value facts = Value::object();
    facts.set("ticket", Value::number(failure.ticket.value));
    if (tickets.count > 1) facts.set("at", Value::number(at));
    CliError error = refusedError(failure.error, std::move(facts));
    Value result = Value::object();
    if (isTransaction) {
      result.set("ticket", ticketValue());
      result.set("committed", Value::boolean(false));
      result.set("at", Value::number(at));
      result.set("error", Value::string(std::string(access::toString(failure.error))));
      error.text += " at " + std::to_string(at);
    } else {
      Value refused = Value::object();
      refused.set("code", Value::string(std::string(access::toString(failure.error))));
      if (tickets.count > 1) refused.set("at", Value::number(at));
      Value outcome = Value::object();
      outcome.set("refused", std::move(refused));
      result.set("ticket", Value::number(tickets.first.value));
      if (tickets.count > 1) result.set("count", Value::number(tickets.count));
      result.set("outcome", std::move(outcome));
    }
    abandon();
    Reply reply = failed(command, std::move(error));
    reply.result = std::move(result);
    return reply;
  }
  const auto events = connection_.drainEvents(pending.subscription);
  if (events.isOk()) {
    for (const access::Event& event : events.value()) pending.seen.push_back(event);
  }
  // The write's events: one per command, in order, contiguous (a
  // transaction applies whole, Spec 0053).
  const std::size_t n = pending.commands.size();
  for (std::size_t start = 0; n > 0 && start + n <= pending.seen.size(); ++start) {
    bool match = true;
    for (std::size_t i = 0; i < n && match; ++i) match = produces(pending.commands[i], pending.seen[start + i]);
    if (!match) continue;
    std::string human;
    Value eventValues = Value::array();
    for (std::size_t i = 0; i < n; ++i) {
      human += "ok " + eventText(schema, pending.seen[start + i]) + "\n";
      eventValues.push(eventJson(schema, pending.seen[start + i]));
    }
    Value result = Value::object();
    if (isTransaction) {
      result.set("ticket", ticketValue());
      result.set("committed", Value::boolean(true));
      result.set("events", std::move(eventValues));
      human += "committed " + std::to_string(n) + "\n";
    } else {
      Value outcome = Value::object();
      outcome.set("events", std::move(eventValues));
      result.set("ticket", Value::number(tickets.first.value));
      if (tickets.count > 1) result.set("count", Value::number(tickets.count));
      result.set("outcome", std::move(outcome));
    }
    const std::string command = pending.command;
    abandon();
    return done(command, std::move(human), std::move(result));
  }
  if (n == 0) {  // an empty transaction: nothing to apply
    Value result = Value::object();
    result.set("ticket", ticketValue());
    result.set("committed", Value::boolean(true));
    result.set("events", Value::array());
    abandon();
    return done("tx", "committed 0\n", std::move(result));
  }
  Reply reply;
  reply.command = pending.command;
  reply.outcome = Outcome::Submitted;
  return reply;
}

// --- Plan 0065 P6: the `scene` group (Spec 0065 Q5, S-a; ADR-0130 D3) -------------

namespace {


[[nodiscard]] CliError refusedAuthoring(ac::Error why, Value facts) {
  return CliError{std::string(ac::toString(why)), ErrorCategory::Refused,
                  "the authoring document refused it: " + std::string(ac::toString(why)), std::move(facts),
                  "refused " + std::string(ac::toString(why))};
}

[[nodiscard]] std::string optionalEntityText(const std::optional<EntityGuid>& entity) {
  return entity ? text::formatEntity(*entity) : std::string("none");
}
[[nodiscard]] Value optionalEntityJson(const std::optional<EntityGuid>& entity) {
  return entity ? Value::string(text::formatEntity(*entity)) : Value();
}

[[nodiscard]] std::string sceneEventText(std::span<const TypeDescriptor> schema, const ac::Event& event) {
  return std::visit(
      [&](const auto& e) -> std::string {
        using E = std::decay_t<decltype(e)>;
        if constexpr (std::is_same_v<E, ac::PropertyChanged>) {
          const auto leaf = leafOf(schema, e.address.component, e.address.field);
          if (!leaf) return text::formatEntity(e.address.node) + " ? = ?";
          return text::formatEntity(e.address.node) + " " + leaf->path + " = " +
                 text::formatValue(schema, *leaf->field, e.value);
        } else if constexpr (std::is_same_v<E, ac::NodeCreated>) {
          return "created " + text::formatEntity(e.node) + " at " + std::to_string(e.position);
        } else if constexpr (std::is_same_v<E, ac::NodeDestroyed>) {
          return "destroyed " + text::formatEntity(e.node);
        } else if constexpr (std::is_same_v<E, ac::ComponentAdded>) {
          return "added " + text::formatEntity(e.node) + " " + typeName(schema, e.component);
        } else if constexpr (std::is_same_v<E, ac::ComponentRemoved>) {
          return "removed " + text::formatEntity(e.node) + " " + typeName(schema, e.component);
        } else if constexpr (std::is_same_v<E, ac::ParentChanged>) {
          return "parent " + text::formatEntity(e.node) + " " + optionalEntityText(e.parent);
        } else if constexpr (std::is_same_v<E, ac::NodeNameChanged>) {
          return "name " + text::formatEntity(e.node) + " " + json::write(Value::string(e.name));
        } else if constexpr (std::is_same_v<E, ac::ActiveCameraChanged>) {
          return "camera " + optionalEntityText(e.camera);
        } else if constexpr (std::is_same_v<E, ac::DocumentReopened>) {
          return "reopened " + atlantis::asset_system::toString(e.scene);
        } else if constexpr (std::is_same_v<E, ac::NodeOrderChanged>) {
          return "swapped " + text::formatEntity(e.node) + " and " + text::formatEntity(e.sibling) +
                 " at revision " + std::to_string(e.revision);
        } else if constexpr (std::is_same_v<E, ac::NodeMovedInSiblingOrder>) {
          return "moved " + text::formatEntity(e.node) + " from slot " + std::to_string(e.fromPosition) +
                 " to " + std::to_string(e.position) + " at revision " + std::to_string(e.revision);
        } else {
          static_assert(std::is_same_v<E, ac::Applied>);
          return "applied generation " + std::to_string(e.generation);
        }
      },
      event);
}

[[nodiscard]] Value sceneEventJson(std::span<const TypeDescriptor> schema, const ac::Event& event) {
  Value out = Value::object();
  std::visit(
      [&](const auto& e) {
        using E = std::decay_t<decltype(e)>;
        if constexpr (std::is_same_v<E, ac::PropertyChanged>) {
          out.set("kind", Value::string("PropertyChanged"));
          out.set("guid", Value::string(text::formatEntity(e.address.node)));
          const auto leaf = leafOf(schema, e.address.component, e.address.field);
          out.set("path", leaf ? Value::string(leaf->path) : Value());
          out.set("value", leaf ? jsonValue(schema, *leaf->field, e.value) : Value());
        } else if constexpr (std::is_same_v<E, ac::NodeCreated>) {
          out.set("kind", Value::string("NodeCreated"));
          out.set("guid", Value::string(text::formatEntity(e.node)));
          out.set("position", Value::number(e.position));
        } else if constexpr (std::is_same_v<E, ac::NodeDestroyed>) {
          out.set("kind", Value::string("NodeDestroyed"));
          out.set("guid", Value::string(text::formatEntity(e.node)));
        } else if constexpr (std::is_same_v<E, ac::ComponentAdded> || std::is_same_v<E, ac::ComponentRemoved>) {
          out.set("kind", Value::string(std::is_same_v<E, ac::ComponentAdded> ? "ComponentAdded" : "ComponentRemoved"));
          out.set("guid", Value::string(text::formatEntity(e.node)));
          const TypeDescriptor* type = text::findType(schema, e.component);
          out.set("component", type ? typeIdentity(*type) : Value::string(formatId(e.component.value)));
        } else if constexpr (std::is_same_v<E, ac::ParentChanged>) {
          out.set("kind", Value::string("ParentChanged"));
          out.set("guid", Value::string(text::formatEntity(e.node)));
          out.set("parent", optionalEntityJson(e.parent));
        } else if constexpr (std::is_same_v<E, ac::NodeNameChanged>) {
          out.set("kind", Value::string("NodeNameChanged"));
          out.set("guid", Value::string(text::formatEntity(e.node)));
          out.set("name", Value::string(e.name));
        } else if constexpr (std::is_same_v<E, ac::ActiveCameraChanged>) {
          out.set("kind", Value::string("ActiveCameraChanged"));
          out.set("camera", optionalEntityJson(e.camera));
        } else if constexpr (std::is_same_v<E, ac::DocumentReopened>) {
          out.set("kind", Value::string("DocumentReopened"));
          out.set("scene", Value::string(atlantis::asset_system::toString(e.scene)));
        } else if constexpr (std::is_same_v<E, ac::NodeOrderChanged>) {
          out.set("kind", Value::string("NodeOrderChanged"));
          out.set("guid", Value::string(text::formatEntity(e.node)));
          out.set("sibling", Value::string(text::formatEntity(e.sibling)));
          out.set("position", Value::number(e.position));
          out.set("siblingPosition", Value::number(e.siblingPosition));
          out.set("revision", Value::number(e.revision));
        } else if constexpr (std::is_same_v<E, ac::NodeMovedInSiblingOrder>) {
          out.set("kind", Value::string("NodeMovedInSiblingOrder"));
          out.set("guid", Value::string(text::formatEntity(e.node)));
          out.set("parent", optionalEntityJson(e.parent));
          out.set("fromPosition", Value::number(e.fromPosition));
          out.set("position", Value::number(e.position));
          out.set("revision", Value::number(e.revision));
        } else {
          static_assert(std::is_same_v<E, ac::Applied>);
          out.set("kind", Value::string("Applied"));
          out.set("generation", Value::number(e.generation));
        }
      },
      event);
  return out;
}

[[nodiscard]] Value documentJson(const ac::DocumentInfo& document) {
  Value out = Value::object();
  out.set("scene", Value::string(atlantis::asset_system::toString(document.scene)));
  out.set("provenance",
          Value::string(document.provenance == ac::Provenance::Imported ? "imported" : "hand-authored"));
  out.set("source", Value::string(document.sourcePath));
  out.set("nodeCount", Value::number(document.nodeCount));
  return out;
}

}  // namespace

void CommandLayer::setAuthoring(AuthoringProvider provider) {
  authoringProvider_ = std::move(provider);
  authoring_ = nullptr;
  authoringEvents_.reset();
}

std::vector<ac::Event> CommandLayer::drainSceneEvents() {
  auto events = authoring_->drainEvents(*authoringEvents_);
  if (events.isErr()) return {};
  return std::move(events.value());
}

connection::AuthoringConnection* CommandLayer::authoring(bool observe) {
  if (authoring_ == nullptr && authoringProvider_) authoring_ = authoringProvider_();
  if (observe && authoring_ != nullptr && !authoringEvents_)
    authoringEvents_ = authoring_->subscribe(ac::EventFilter{ac::EventKindSet::withSiblingMove(), {}, {}});
  return authoring_;
}

std::uint64_t CommandLayer::sceneNodeCount() {
  connection::AuthoringConnection* a = authoring();
  if (a == nullptr) return 0;
  const auto document = a->document();
  return document ? document->nodeCount : 0;
}

atlantis::Result<std::vector<ac::Command>, CliError> CommandLayer::parseSceneWrite(std::span<const std::string_view> t,
                                                                                   std::uint64_t& end, std::string_view line) {
  using ResultT = atlantis::Result<std::vector<ac::Command>, CliError>;
  if (!t.empty() && t[0] == "scene") t = t.subspan(1);
  connection::AuthoringConnection* a = authoring();
  if (a == nullptr) {
    return ResultT::Err(plainError("NoAuthoring", ErrorCategory::Runtime, "this Runtime serves no authoring session"));
  }
  const std::span<const TypeDescriptor> schema = a->schema();
  const auto entityAt = [&](std::size_t i) { return text::parseEntity(t[i]); };
  const auto optionalEntityAt = [&](std::size_t i) -> atlantis::Result<std::optional<EntityGuid>, CliError> {
    using R = atlantis::Result<std::optional<EntityGuid>, CliError>;
    if (t[i] == "none") return R::Ok(std::nullopt);
    const auto entity = entityAt(i);
    if (entity.isErr()) return R::Err(textError(entity.error(), t[i]));
    return R::Ok(entity.value());
  };
  const auto componentAt = [&](std::size_t i) -> atlantis::Result<TypeId, CliError> {
    const TypeDescriptor* type = text::findType(schema, t[i]);
    if (type == nullptr || type->kind != TypeKind::Struct) {
      return atlantis::Result<TypeId, CliError>::Err(textError(text::TextError::UnknownType, t[i]));
    }
    return atlantis::Result<TypeId, CliError>::Ok(type->id);
  };
  const std::string_view verb = t.empty() ? std::string_view() : t[0];
  if (verb == "set") {
    if (t.size() < 4) return ResultT::Err(usageError("scene set <guid> <Type>.<field> <value...>"));
    const auto node = entityAt(1);
    if (node.isErr()) return ResultT::Err(textError(node.error(), t[1]));
    const auto path = text::parsePath(schema, t[2]);
    if (path.isErr()) return ResultT::Err(textError(path.error(), t[2]));
    const auto value = text::parseValue(schema, *path.value().leaf, t.subspan(3));
    if (value.isErr()) return ResultT::Err(textError(value.error(), t[3]));
    return ResultT::Ok(std::vector<ac::Command>{
        ac::SetProperty{{node.value(), path.value().component, path.value().leaf->id}, value.value()}});
  }
  if (verb == "name") {
    constexpr std::string_view usage = "scene name <guid> <json-string>";
    if (t.size() < 3) return ResultT::Err(usageError(usage));
    const auto node = entityAt(1);
    if (node.isErr()) return ResultT::Err(textError(node.error(), t[1]));
    std::string_view encoded;
    if (line.empty()) {
      if (t.size() != 3) return ResultT::Err(usageError(usage));
      encoded = t[2];
    } else {
      // Only the fixed prefix is tokenized; JSON keeps its exact spaces/escapes.
      const auto words = tokenize(line);
      std::size_t at = 0;
      const unsigned prefixWords = !words.empty() && words[0] == "scene" ? 3 : 2;
      for (unsigned i = 0; i < prefixWords; ++i) {
        at = line.find_first_not_of(" \t\r\n", at);
        if (at == std::string_view::npos) return ResultT::Err(usageError(usage));
        at = line.find_first_of(" \t\r\n", at);
        if (at == std::string_view::npos) return ResultT::Err(usageError(usage));
      }
      encoded = line.substr(at);
    }
    const auto parsed = json::parse(encoded);
    if (parsed.isErr() || !parsed.value().isString()) return ResultT::Err(usageError(usage));
    return ResultT::Ok(std::vector<ac::Command>{ac::SetNodeName{node.value(), parsed.value().asString()}});
  }
  if (verb == "prefab-origin") {
    constexpr std::string_view usage = "prefab-origin <node-guid> <prefab-guid> (guarded scene tx)";
    if (t.size() != 3) return ResultT::Err(usageError(usage));
    const auto node = entityAt(1);
    if (node.isErr()) return ResultT::Err(textError(node.error(), t[1]));
    const auto prefab = asset_system::parseAssetGuid(t[2]);
    if (prefab.isErr() || prefab.value() == asset_system::AssetGuid{} || asset_system::toString(prefab.value()) != t[2])
      return ResultT::Err(usageError(usage));
    return ResultT::Ok(std::vector<ac::Command>{ac::SetPrefabOrigin{node.value(), prefab.value()}});
  }
  if (verb == "create") {
    const std::string_view usage = "scene create [<guid>] [--at <position>] [--component <Type>]...";
    ac::CreateNode create;
    std::optional<std::uint64_t> at;
    for (std::size_t i = 1; i < t.size(); ++i) {
      if (t[i] == "--component") {
        if (i + 1 >= t.size()) return ResultT::Err(usageError(usage));
        auto component = componentAt(++i);
        if (component.isErr()) return ResultT::Err(component.error());
        create.components.push_back(component.value());
      } else if (t[i] == "--at") {
        std::uint64_t position = 0;
        if (i + 1 >= t.size()) return ResultT::Err(usageError(usage));
        const std::string_view token = t[++i];
        const auto parsed = std::from_chars(token.data(), token.data() + token.size(), position);
        if (parsed.ec != std::errc{} || parsed.ptr != token.data() + token.size()) {
          return ResultT::Err(textError(text::TextError::MalformedNumber, token));
        }
        at = position;
      } else if (!create.node && !t[i].starts_with("--")) {
        const auto parsed = entityAt(i);
        if (parsed.isErr()) return ResultT::Err(textError(parsed.error(), t[i]));
        create.node = parsed.value();
      } else {
        return ResultT::Err(usageError(usage));
      }
    }
    create.position = at.value_or(end);
    ++end;
    return ResultT::Ok(std::vector<ac::Command>{std::move(create)});
  }
  if (verb == "destroy") {
    if (t.size() != 2) return ResultT::Err(usageError("scene destroy <guid>"));
    const auto node = entityAt(1);
    if (node.isErr()) return ResultT::Err(textError(node.error(), t[1]));
    return ResultT::Ok(std::vector<ac::Command>{ac::DestroyNode{node.value()}});
  }
  if (verb == "add" || verb == "remove") {
    if (t.size() != 3) return ResultT::Err(usageError("scene " + std::string(verb) + " <guid> <Type>"));
    const auto node = entityAt(1);
    if (node.isErr()) return ResultT::Err(textError(node.error(), t[1]));
    auto component = componentAt(2);
    if (component.isErr()) return ResultT::Err(component.error());
    if (verb == "add") return ResultT::Ok(std::vector<ac::Command>{ac::AddComponent{node.value(), component.value()}});
    return ResultT::Ok(std::vector<ac::Command>{ac::RemoveComponent{node.value(), component.value()}});
  }
  if (verb == "parent") {
    if (t.size() != 3) return ResultT::Err(usageError("scene parent <guid> <parent-guid>|none"));
    const auto node = entityAt(1);
    if (node.isErr()) return ResultT::Err(textError(node.error(), t[1]));
    auto parent = optionalEntityAt(2);
    if (parent.isErr()) return ResultT::Err(parent.error());
    return ResultT::Ok(std::vector<ac::Command>{ac::SetParent{node.value(), parent.value()}});
  }
  if (verb == "require-name-document") {
    if (t.size() != 3) return ResultT::Err(usageError("require-name-document <document-guid> <revision> (first line of scene tx)"));
    const auto id = entityAt(1);
    if (id.isErr()) return ResultT::Err(textError(id.error(), t[1]));
    if (id.value() == EntityGuid{} || text::formatEntity(id.value()) != t[1])
      return ResultT::Err(usageError("the document ID must be canonical and non-nil"));
    std::uint64_t revision{};
    const auto parsed = std::from_chars(t[2].data(), t[2].data() + t[2].size(), revision);
    if (parsed.ec != std::errc{} || parsed.ptr != t[2].data() + t[2].size() || revision == 0)
      return ResultT::Err(textError(text::TextError::MalformedNumber, t[2]));
    return ResultT::Ok(std::vector<ac::Command>{ac::RequireNameBatchDocument{{id.value(), revision}}});
  }
  if (verb == "require-render-look-document") {
    constexpr std::string_view usage =
        "require-render-look-document <document> <revision> <camera> <placement-signature> [light-guid ...]";
    if (t.size() < 5 || t.size() > 5 + ac::kMaxRenderLookLights || t[4].empty() ||
        t[4].size() > ac::kMaxRenderLookPlacementBytes) return ResultT::Err(usageError(usage));
    const auto id = entityAt(1);
    if (id.isErr()) return ResultT::Err(textError(id.error(), t[1]));
    const auto camera = entityAt(3);
    if (camera.isErr()) return ResultT::Err(textError(camera.error(), t[3]));
    std::uint64_t revision{};
    const auto parsed = std::from_chars(t[2].data(), t[2].data() + t[2].size(), revision);
    if (parsed.ec != std::errc{} || parsed.ptr != t[2].data() + t[2].size() || revision == 0)
      return ResultT::Err(textError(text::TextError::MalformedNumber, t[2]));
    ac::RenderLookBasis basis{camera.value(), {}, std::string(t[4])};
    for (std::size_t i = 5; i < t.size(); ++i) {
      const auto light = entityAt(i);
      if (light.isErr()) return ResultT::Err(textError(light.error(), t[i]));
      if (light.value() == camera.value() || (!basis.lightRoster.empty() && basis.lightRoster.back() >= light.value()))
        return ResultT::Err(usageError("light GUIDs must be distinct and in canonical ascending order"));
      basis.lightRoster.push_back(light.value());
    }
    return ResultT::Ok(std::vector<ac::Command>{ac::RequireRenderLookDocument{{id.value(), revision}, std::move(basis)}});
  }
  if (verb == "require-revision" || verb == "require-transform-revision" || verb == "require-duplicate-revision") {
    if (t.size() != 2) return ResultT::Err(usageError(std::string(verb) + " <revision> (first line of scene tx)"));
    std::uint64_t revision{};
    const auto parsed = std::from_chars(t[1].data(), t[1].data() + t[1].size(), revision);
    if (parsed.ec != std::errc{} || parsed.ptr != t[1].data() + t[1].size())
      return ResultT::Err(textError(text::TextError::MalformedNumber, t[1]));
    if (verb == "require-transform-revision")
      return ResultT::Ok(std::vector<ac::Command>{ac::RequireTransformBatchRevision{revision}});
    if (verb == "require-duplicate-revision")
      return ResultT::Ok(std::vector<ac::Command>{ac::RequireDuplicateBatchRevision{revision}});
    return ResultT::Ok(std::vector<ac::Command>{ac::RequireDocumentRevision{revision}});
  }
  if (verb == "swap-siblings" || verb == "move-sibling") {
    const bool relative = verb == "move-sibling";
    const std::string_view usage = relative ? "scene move-sibling <node> <anchor> <parent>|none before|after <revision>"
                                           : "scene swap-siblings <node> <sibling> <parent>|none up|down <revision>";
    if (t.size() != 6 || (relative ? t[4] != "before" && t[4] != "after" : t[4] != "up" && t[4] != "down"))
      return ResultT::Err(usageError(usage));
    const auto node = entityAt(1);
    if (node.isErr()) return ResultT::Err(textError(node.error(), t[1]));
    const auto sibling = entityAt(2);
    if (sibling.isErr()) return ResultT::Err(textError(sibling.error(), t[2]));
    const auto parent = optionalEntityAt(3);
    if (parent.isErr()) return ResultT::Err(parent.error());
    std::uint64_t revision = 0;
    const auto parsed = std::from_chars(t[5].data(), t[5].data() + t[5].size(), revision);
    if (parsed.ec != std::errc{} || parsed.ptr != t[5].data() + t[5].size())
      return ResultT::Err(textError(text::TextError::MalformedNumber, t[5]));
    if (relative) return ResultT::Ok(std::vector<ac::Command>{ac::MoveSiblingRelative{
        node.value(), sibling.value(), parent.value(),
        t[4] == "before" ? ac::SiblingPlacement::Before : ac::SiblingPlacement::After, revision}});
    return ResultT::Ok(std::vector<ac::Command>{ac::SwapAdjacentSiblings{
        node.value(), sibling.value(), parent.value(),
        t[4] == "up" ? ac::SiblingDirection::Up : ac::SiblingDirection::Down, revision}});
  }
  if (verb == "camera" && t.size() == 2) {
    auto camera = optionalEntityAt(1);
    if (camera.isErr()) return ResultT::Err(camera.error());
    return ResultT::Ok(std::vector<ac::Command>{ac::SetActiveCamera{camera.value()}});
  }
  return ResultT::Err(plainError("NotAWrite", ErrorCategory::Usage,
                                 "not a scene write: set, name, create, destroy, add, remove, parent, swap-siblings, move-sibling, camera <guid>|none"));
}

Reply CommandLayer::submitSceneTransaction(std::vector<ac::Command> commands, std::string command) {
  connection::AuthoringConnection* a = authoring();
  if (a == nullptr) {
    return failed(command, plainError("NoAuthoring", ErrorCategory::Runtime, "this Runtime serves no authoring session"));
  }
  const std::span<const TypeDescriptor> schema = a->schema();
  std::optional<std::pair<ac::EntityGuid, ac::EntityGuid>> orderPair;
  bool relative = false;
  for (const auto& edit : commands) {
    if (const auto* sibling = std::get_if<ac::SwapAdjacentSiblings>(&edit)) {
      orderPair.emplace(sibling->node, sibling->sibling);
      break;
    }
    if (const auto* move = std::get_if<ac::MoveSiblingRelative>(&edit)) {
      orderPair.emplace(move->node, move->anchor);
      relative = true;
      break;
    }
  }
  if (orderPair && !(relative ? a->supportsSiblingMove() : a->supportsSiblingOrder()))
    return failed(command, plainError("SiblingOrderUnavailable", ErrorCategory::Refused,
                                      "this Runtime does not support sibling order changes"));
  const bool isTransaction = command == "scene tx";
  const bool propertyGuard = std::ranges::any_of(commands, [](const auto& edit) {
    return std::holds_alternative<ac::RequireDocumentRevision>(edit);
  });
  const bool transformGuard = std::ranges::any_of(commands, [](const auto& edit) {
    return std::holds_alternative<ac::RequireTransformBatchRevision>(edit);
  });
  const bool duplicateGuard = std::ranges::any_of(commands, [](const auto& edit) {
    return std::holds_alternative<ac::RequireDuplicateBatchRevision>(edit);
  });
  const bool prefab = std::ranges::any_of(commands, [](const auto& edit) {
    return std::holds_alternative<ac::SetPrefabOrigin>(edit);
  });
  if (prefab && !duplicateGuard)
    return failed(command, usageError("prefab-origin requires a guarded scene tx"));
  const bool nameGuard = std::ranges::any_of(commands, [](const auto& edit) {
    return std::holds_alternative<ac::RequireNameBatchDocument>(edit);
  });
  const bool renderLookGuard = std::ranges::any_of(commands, [](const auto& edit) {
    return std::holds_alternative<ac::RequireRenderLookDocument>(edit);
  });
  const bool guarded = propertyGuard || transformGuard || duplicateGuard || nameGuard || renderLookGuard;
  Value batchTargets = Value::array();
  std::string batchField;
  if (guarded) {
    const auto info = a->document();
    if (renderLookGuard && (!info || !info->supportsGuardedRenderLookTransactions))
      return failed(command, plainError("GuardedRenderLookUnavailable", ErrorCategory::Refused,
                                        "the open document does not support guarded render look transactions"));
    if (nameGuard && (!info || !info->supportsGuardedNameTransactions))
      return failed(command, plainError("GuardedNameBatchUnavailable", ErrorCategory::Refused,
                                        "the open document does not support guarded name transactions"));
    if (duplicateGuard && (!info || !info->supportsGuardedDuplicateTransactions))
      return failed(command, plainError("GuardedDuplicateBatchUnavailable", ErrorCategory::Refused,
                                        "the open document does not support guarded duplicate transactions"));
    if (prefab && !info->supportsPrefabOrigin)
      return failed(command, plainError("PrefabOriginUnavailable", ErrorCategory::Refused,
                                        "the open document does not support Prefab provenance"));
    if (transformGuard && (!info || !info->supportsGuardedTransformTransactions))
      return failed(command, plainError("GuardedTransformBatchUnavailable", ErrorCategory::Refused,
                                        "the open document does not support guarded Transform transactions"));
    if (propertyGuard && (!info || !info->supportsGuardedPropertyTransactions))
      return failed(command, plainError("GuardedPropertyBatchUnavailable", ErrorCategory::Refused,
                                        "the open document does not support guarded property transactions"));
    for (const auto& edit : commands) {
      if (nameGuard) {
        if (const auto* write = std::get_if<ac::SetNodeName>(&edit))
          batchTargets.push(Value::string(text::formatEntity(write->node)));
        continue;
      }
      if (duplicateGuard) {
        if (const auto* create = std::get_if<ac::CreateNode>(&edit); create && create->node)
          batchTargets.push(Value::string(text::formatEntity(*create->node)));
        if (const auto* destroy = std::get_if<ac::DestroyNode>(&edit))
          batchTargets.push(Value::string(text::formatEntity(destroy->node)));
        continue;
      }
      const auto* write = std::get_if<ac::SetProperty>(&edit);
      if (!write) continue;
      batchTargets.push(Value::string(text::formatEntity(write->address.node)));
      if (const auto leaf = leafOf(schema, write->address.component, write->address.field)) batchField = leaf->path;
    }
    if (transformGuard) batchField = "Transform";
    if (renderLookGuard) batchField = "RenderLook";
  }
  (void)drainSceneEvents();  // only this submission's events below
  (void)a->drainFailures();
  const std::size_t n = commands.size();
  access::TransactionTicket tickets;
  if (!guarded && !orderPair && !isTransaction && n == 1) {
    tickets = access::TransactionTicket{a->submit(std::move(commands.front())), 1};
  } else {
    tickets = a->submitTransaction(std::move(commands));
  }
  const auto drained = a->drainFailures();
  const bool validTicket = tickets.first.value != 0 && tickets.count != 0 && tickets.count == n &&
      tickets.count - 1 <= std::numeric_limits<std::uint64_t>::max() - tickets.first.value;
  const bool knownRefusal = validTicket && std::any_of(drained.begin(), drained.end(), [&](const auto& failure) {
    return tickets.contains(failure.ticket);
  });
  if (guarded && (!validTicket || (!knownRefusal && (!authoringEvents_ || a->applyStatus().isErr())))) {
    if (duplicateGuard) {
      std::string message = "Guarded duplicate batch outcome unknown";
      std::string_view separator = " for ";
      for (const auto& node : batchTargets.asArray()) {
        message += separator;
        message += node.asString();
        separator = ", ";
      }
      message += ". Reconnect and inspect the document with scene nodes, then confirm the prior request ended before retrying.";
      return failed(command, plainError("GuardedDuplicateBatchUnknown", ErrorCategory::Runtime,
          std::move(message), subject({{"nodes", std::move(batchTargets)}})));
    }
    if (nameGuard)
      return failed(command, plainError("GuardedNameBatchUnknown", ErrorCategory::Runtime,
          "Guarded name batch outcome unknown. Reconnect, inspect the target GUIDs with scene nodes, and confirm the prior request ended before retrying.",
          subject({{"nodes", std::move(batchTargets)}})));
    std::string message = "Guarded property batch outcome unknown";
    if (!batchField.empty()) message += " for " + batchField;
    message += ". Reconnect and inspect the addressed properties before retrying.";
    return failed(command, plainError("GuardedPropertyBatchUnknown", ErrorCategory::Runtime, std::move(message),
        subject({{"field", Value::string(batchField)}, {"nodes", std::move(batchTargets)}})));
  }
  if (orderPair && (!validTicket || (!knownRefusal && (!authoringEvents_ || a->applyStatus().isErr())))) {
    const std::string node = text::formatEntity(orderPair->first);
    const std::string sibling = text::formatEntity(orderPair->second);
    return failed(command, plainError("SiblingOrderUnknown", ErrorCategory::Runtime,
        std::string(relative ? "sibling move" : "sibling swap") + " outcome unknown for " + node + " and " + sibling +
        ". Reconnect and inspect their order with scene nodes before retrying.",
        subject({{"node", Value::string(node)}, {relative ? "anchor" : "sibling", Value::string(sibling)}})));
  }
  const auto ticketValue = [&] {
    if (isTransaction) {
      Value ticket = Value::object();
      ticket.set("first", Value::number(tickets.first.value));
      ticket.set("count", Value::number(tickets.count));
      return ticket;
    }
    return Value::number(tickets.first.value);
  };
  for (const ac::CommandFailure& failure : drained) {
    if (!tickets.contains(failure.ticket)) continue;
    const std::uint64_t at = failure.ticket.value - tickets.first.value;
    Value facts = Value::object();
    facts.set("ticket", Value::number(failure.ticket.value));
    if (n > 1) facts.set("at", Value::number(at));
    CliError error = refusedAuthoring(failure.error, std::move(facts));
    Value result = Value::object();
    result.set("ticket", ticketValue());
    if (isTransaction) {
      result.set("committed", Value::boolean(false));
      result.set("at", Value::number(at));
      result.set("error", Value::string(std::string(ac::toString(failure.error))));
      error.text += " at " + std::to_string(at);
    } else {
      Value refused = Value::object();
      refused.set("code", Value::string(std::string(ac::toString(failure.error))));
      if (n > 1) refused.set("at", Value::number(at));
      Value outcome = Value::object();
      outcome.set("refused", std::move(refused));
      result.set("outcome", std::move(outcome));
    }
    Reply reply = failed(command, std::move(error));
    reply.result = std::move(result);
    return reply;
  }
  std::string human;
  Value eventValues = Value::array();
  if (const auto events = a->drainEvents(*authoringEvents_); events.isOk()) {
    for (const ac::Event& event : events.value()) {
      human += "ok " + sceneEventText(schema, event) + "\n";
      eventValues.push(sceneEventJson(schema, event));
    }
  }
  Value result = Value::object();
  result.set("ticket", ticketValue());
  if (isTransaction) {
    result.set("committed", Value::boolean(true));
    result.set("events", std::move(eventValues));
    human += "committed " + std::to_string(n) + "\n";
  } else {
    Value outcome = Value::object();
    outcome.set("events", std::move(eventValues));
    result.set("outcome", std::move(outcome));
  }
  return done(command, std::move(human), std::move(result));
}

Reply CommandLayer::runScene(std::span<const std::string_view> t, std::string_view line) {
  const std::string command = t.size() >= 2 ? "scene " + std::string(t[1]) : std::string("scene");
  const bool createsSource = t.size() == 3 && t[1] == "create" && !t[2].starts_with("--") &&
                             text::parseEntity(t[2]).isErr();
  const bool documentCall = t.size() >= 2 && (t[1] == "document-state" || t[1] == "save-if-current" || t[1] == "reopen-if-current");
  const bool recoveryCall = t.size() >= 2 &&
      (t[1] == "recovery-status" || t[1] == "restore-recovery" || t[1] == "discard-recovery");
  connection::AuthoringConnection* a = authoring(!createsSource && !documentCall && !recoveryCall);
  if (a == nullptr) {
    return failed(command, plainError("NoAuthoring", ErrorCategory::Runtime, "this Runtime serves no authoring session"));
  }
  if (t.size() < 2) {
    return failed(command, usageError("scene schema|open|nodes|get|set|create|destroy|add|remove|parent|swap-siblings|move-sibling|camera|apply|save|tx"));
  }
  // A sole logical name is disjoint from the existing entity GUID and option forms.
  if (createsSource) {
    const auto created = a->createScene(t[2]);
    if (created.isErr()) {
      const std::string code(ac::toString(created.error()));
      if (created.error() == ac::CreateSceneError::UnknownOutcome)
        return failed(command, plainError(code, ErrorCategory::Runtime,
            "Create Scene outcome unknown for " + ac::saveAsSource(t[2]) +
            ". Inspect both files and confirm settlement before retrying."));
      const auto category = created.error() == ac::CreateSceneError::NoAuthoring ? ErrorCategory::Runtime : ErrorCategory::Refused;
      return failed(command, plainError(code, category, "Create Scene refused: " + code));
    }
    const auto& unit = created.value();
    Value result = Value::object();
    const auto guid = atlantis::asset_system::toString(unit.scene);
    result.set("scene", Value::string(guid));
    result.set("source", Value::string(unit.source));
    return done(command, "created " + unit.source + " (" + guid + "); current scene unchanged. Configure a separate "
                "build with -DATLANTIS_SAVED_SCENE=" + std::string(t[2]) +
                ", build atlantis_runtime and launch --scene saved_scene.\n", std::move(result));
  }
  const std::string_view verb = t[1];
  if (documentCall) {
    const bool saving = verb == "save-if-current";
    const bool reading = verb == "document-state";
    const bool fingerprint = reading && t.size() == 3 && t[2] == "--with-source-fingerprint";
    std::optional<ac::DocumentToken> expected;
    if (reading) {
      if (t.size() != 2 && !fingerprint) return failed(command, usageError("scene document-state [--with-source-fingerprint]"));
    } else if (t.size() == 4) {
      const auto id = text::parseEntity(t[2]);
      std::uint64_t revision = 0;
      const auto parsed = std::from_chars(t[3].data(), t[3].data() + t[3].size(), revision);
      if (id.isErr() || id.value() == ac::EntityGuid{} || atlantis::asset_system::toString(id.value()) != t[2] ||
          parsed.ec != std::errc{} || parsed.ptr != t[3].data() + t[3].size() || revision == 0)
        return failed(command, usageError(command + " <document-id> <document-revision>"));
      expected = ac::DocumentToken{id.value(), revision};
    } else if (saving || t.size() != 3 || t[2] != "--if-absent") {
      return failed(command, usageError(command + " <document-id> <document-revision>" + (saving ? "" : " | --if-absent")));
    }

    auto refusal = [&](const ac::DocumentFailure& failure) {
      using E = ac::DocumentError;
      const std::string code(ac::toString(failure.error));
      const auto category = failure.error == E::ProtocolFailure || failure.error == E::TransportFailure
          ? ErrorCategory::Connection : ErrorCategory::Refused;
      std::string message = code;
      Value facts = Value::object();
      facts.set("outcomeUnknown", Value::boolean(failure.outcomeUnknown));
      if (failure.outcomeUnknown) {
        message += ". Outcome unknown for ";
        if (expected) {
          auto id = atlantis::asset_system::toString(expected->documentId);
          facts.set("documentId", Value::string(id));
          facts.set("documentRevision", Value::number(expected->documentRevision));
          message += id + ", revision " + std::to_string(expected->documentRevision);
        } else message += "the first open";
        message += ". Check document state on the original Runtime before retrying.";
      }
      return failed(command, plainError(code, category, message, std::move(facts)));
    };
    auto success = [&](const ac::DocumentState& state) {
      Value result = Value::object();
      result.set("documentId", Value::string(atlantis::asset_system::toString(state.token.documentId)));
      result.set("documentRevision", Value::number(state.token.documentRevision));
      result.set("lastPersistedRevision", Value::number(state.lastPersistedRevision));
      result.set("scene", Value::string(atlantis::asset_system::toString(state.scene)));
      result.set("source", Value::string(state.source));
      result.set("provenance", Value::string(state.provenance == ac::Provenance::Imported ? "Imported" : "HandAuthored"));
      result.set("dirty", Value::boolean(state.dirty));
      if (fingerprint)
        result.set("sourceFingerprint", state.sourceFingerprint ? Value::string(*state.sourceFingerprint) : Value{});
      return done(command, state.source + (state.dirty ? " (unsaved), " : " (saved), ") +
          atlantis::asset_system::toString(state.token.documentId) + " revision " +
          std::to_string(state.token.documentRevision) + "\n" +
          (fingerprint ? "Source fingerprint: " + state.sourceFingerprint.value_or("unavailable") + "\n" :
                         std::string{}), std::move(result));
    };
    if (reading) {
      const auto view = fingerprint ? a->documentStateWithSourceFingerprint() : a->documentState();
      if (view.isErr()) return refusal(view.error());
      return view.value() ? success(*view.value()) : done(command, "No open document\n", Value());
    }
    const auto result = saving ? a->saveIfCurrent(*expected) : a->reopenIfCurrent(expected);
    return result.isErr() ? refusal(result.error()) : success(result.value());
  }
  if (recoveryCall) {
    using atlantis::asset_system::toString;
    using E = ac::RecoveryError;
    const bool reading = verb == "recovery-status";
    const bool restoring = verb == "restore-recovery";
    const std::string usage = command + (reading ? " [copy-id]" : " <copy-id> <document-id> <revision>");
    if ((reading && t.size() > 3) || (!reading && t.size() != 5)) return failed(command, usageError(usage));
    std::optional<ac::EntityGuid> copyId;
    if (t.size() >= 3) {
      const auto id = atlantis::asset_system::parseEntityGuid(t[2]);
      if (id.isErr()) return failed(command, usageError(usage));
      copyId = id.value();
    }
    auto refusal = [&](const ac::RecoveryFailure& error) {
      const std::string code(ac::toString(error.error));
      auto category = ErrorCategory::Refused;
      if (error.error == E::TransportFailure || error.error == E::ProtocolFailure) category = ErrorCategory::Connection;
      if (error.error == E::NoAuthoring) category = ErrorCategory::Runtime;
      std::string message = code;
      Value facts = Value::object();
      if (error.outcomeUnknown && copyId) {
        facts.set("outcomeUnknown", Value::boolean(true));
        facts.set("copyId", Value::string(toString(*copyId)));
        message += ". Outcome unknown for recovery copy " + toString(*copyId) +
                   ". Check the copy and document state on the original Runtime before retrying.";
      }
      return failed(command, plainError(code, category, message, std::move(facts)));
    };
    if (reading) {
      const auto response = a->recoveryStatus(copyId);
      if (response.isErr()) return refusal(response.error());
      const auto& status = response.value();
      Value result = Value::object();
      result.set("capture", Value::string(std::string(ac::toString(status.capture))));
      result.set("protectedRevision", status.protectedRevision ? Value::number(*status.protectedRevision) : Value());
      Value copy, preview;
      std::string output = "Recovery capture: " + std::string(ac::toString(status.capture)) + "\n";
      if (status.protectedRevision) output += "Protected revision: " + std::to_string(*status.protectedRevision) + "\n";
      if (status.copy) {
        const auto& entry = *status.copy;
        copy = Value::object();
        copy.set("id", Value::string(toString(entry.id)));
        copy.set("revision", Value::number(entry.revision));
        copy.set("capturedUnixSeconds", Value::number(entry.capturedUnixSeconds));
        copy.set("pending", Value::boolean(entry.pending));
        output += (entry.pending ? "Pending copy " : "Live copy ") + toString(entry.id) +
                  " · revision " + std::to_string(entry.revision) + "\n";
      }
      if (status.preview) {
        const auto& view = *status.preview;
        preview = Value::object();
        preview.set("source", Value::string(std::string(ac::toString(view.source))));
        preview.set("sourceNodes", view.sourceNodes ? Value::number(*view.sourceNodes) : Value());
        preview.set("copyNodes", Value::number(view.copyNodes));
        preview.set("truncated", Value::boolean(view.truncated));
        Value before = Value::array(), after = Value::array();
        output += "Source comparison: " + std::string(ac::toString(view.source)) + "\nCurrent source\n";
        for (const auto& excerpt : view.sourceLines) { before.push(Value::string(excerpt)); output += excerpt + "\n"; }
        output += "Recovery copy\n";
        for (const auto& excerpt : view.copyLines) { after.push(Value::string(excerpt)); output += excerpt + "\n"; }
        if (view.truncated) output += "Preview truncated\n";
        preview.set("sourceLines", std::move(before));
        preview.set("copyLines", std::move(after));
      }
      result.set("copy", std::move(copy));
      result.set("preview", std::move(preview));
      return done(command, std::move(output), std::move(result));
    }
    const auto documentId = atlantis::asset_system::parseEntityGuid(t[3]);
    std::uint64_t rev = 0;
    const auto parsed = std::from_chars(t[4].data(), t[4].data() + t[4].size(), rev);
    if (documentId.isErr() || parsed.ec != std::errc{} || parsed.ptr != t[4].data() + t[4].size() || rev == 0)
      return failed(command, usageError(usage));
    const ac::DocumentToken expected{documentId.value(), rev};
    const auto response = restoring ? a->restoreRecovery(expected, *copyId) : a->discardRecovery(expected, *copyId);
    if (response.isErr()) return refusal(response.error());
    const auto& receipt = response.value();
    if (restoring) (void)drainSceneEvents();
    Value result = Value::object();
    result.set("copyId", Value::string(toString(receipt.copyId)));
    result.set("documentId", Value::string(toString(receipt.document.token.documentId)));
    result.set("documentRevision", Value::number(receipt.document.token.documentRevision));
    result.set("source", Value::string(receipt.document.source));
    result.set("scene", Value::string(toString(receipt.document.scene)));
    result.set("lastPersistedRevision", Value::number(receipt.document.lastPersistedRevision));
    result.set("dirty", Value::boolean(receipt.document.dirty));
    return done(command, restoring ? "Restored unsaved document. Use explicit Apply or Save.\n" :
                                    "Discarded the reviewed recovery copy.\n", std::move(result));
  }
  const std::span<const TypeDescriptor> schema = a->schema();

  if (verb == "schema") {
    if (t.size() != 3) return failed(command, usageError("scene schema <Type>"));
    const TypeDescriptor* type = text::findType(schema, t[2]);
    if (!type) return failed(command, textError(text::TextError::UnknownType, t[2]));
    return inspectSchemaType(command, schema, type);
  }

  if (verb == "open") {
    if (t.size() != 2) return failed(command, usageError("scene open"));
    const auto opened = a->open();
    if (opened.isErr()) {
      const std::string code(ac::toString(opened.error()));
      return failed(command, plainError(code, ErrorCategory::Runtime, "the scene's source cannot be opened: " + code));
    }
    (void)drainSceneEvents();
    const auto document = a->document();
    if (!document) return failed(command, plainError("NoDocument", ErrorCategory::Runtime, "no document after open"));
    return done(command,
                "opened " + atlantis::asset_system::toString(document->scene) + " " +
                    (document->provenance == ac::Provenance::Imported ? "imported " : "hand-authored ") +
                    document->sourcePath + " (" + std::to_string(document->nodeCount) + " nodes)\n",
                documentJson(*document));
  }
  if (verb == "nodes") {
    if (t.size() != 2) return failed(command, usageError("scene nodes"));
    const auto nodes = a->listNodes();
    if (nodes.isErr()) return failed(command, refusedAuthoring(nodes.error(), Value::object()));
    std::string human;
    Value list = Value::array();
    for (const ac::NodeSummary& node : nodes.value()) {
      human += text::formatEntity(node.node) + " parent=" + optionalEntityText(node.parent) +
               " name=" + json::write(Value::string(node.name)) + "\n";
      Value item = Value::object();
      item.set("guid", Value::string(text::formatEntity(node.node)));
      item.set("parent", optionalEntityJson(node.parent));
      item.set("name", Value::string(node.name));
      if (node.prefabOrigin) item.set("prefabOrigin", Value::string(asset_system::toString(*node.prefabOrigin)));
      if (node.prefabBaseline) item.set("prefabBaseline", Value::string(*node.prefabBaseline));
      list.push(std::move(item));
    }
    Value result = Value::object();
    result.set("nodes", std::move(list));
    return done(command, std::move(human), std::move(result));
  }
  if (verb == "get") {
    if (t.size() != 4) return failed(command, usageError("scene get <guid> <Type>.<field>"));
    const auto node = text::parseEntity(t[2]);
    if (node.isErr()) return failed(command, textError(node.error(), t[2]));
    const auto path = text::parsePath(schema, t[3]);
    if (path.isErr()) return failed(command, textError(path.error(), t[3]));
    const auto value = a->getProperty({node.value(), path.value().component, path.value().leaf->id});
    const auto leaf = leafOf(schema, path.value().component, path.value().leaf->id);
    const std::string canonical = leaf ? leaf->path : std::string(t[3]);
    if (value.isErr()) {
      return failed(command, refusedAuthoring(value.error(), subject({{"guid", Value::string(std::string(t[2]))},
                                                                      {"path", Value::string(canonical)}})));
    }
    Value result = Value::object();
    result.set("guid", Value::string(text::formatEntity(node.value())));
    result.set("path", Value::string(canonical));
    result.set("value", jsonValue(schema, *path.value().leaf, value.value()));
    return done(command, text::formatValue(schema, *path.value().leaf, value.value()) + "\n", std::move(result));
  }
  if (verb == "camera" && t.size() == 2) {  // the active camera; `scene camera <guid>|none` sets it
    const auto camera = a->activeCamera();
    if (camera.isErr()) return failed(command, refusedAuthoring(camera.error(), Value::object()));
    Value result = Value::object();
    result.set("camera", optionalEntityJson(camera.value()));
    return done(command, optionalEntityText(camera.value()) + "\n", std::move(result));
  }
  if (verb == "sky-background") {
    const auto usage = [&] {
      return failed(command, usageError("scene sky-background [<default|black> <document-id> <revision>]"));
    };
    if (t.size() != 2 && (t.size() != 5 || (t[2] != "default" && t[2] != "black"))) return usage();
    const auto effective = control_ ? control_->status().sceneBlackSkyBackground : std::nullopt;
    if (control_ && !effective)
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "scene sky background unavailable"));
    const auto query = a->documentStateWithSkyBackground();
    if (query.isErr()) {
      const auto code = query.error().error;
      const auto category = code == ac::DocumentError::TransportFailure || code == ac::DocumentError::ProtocolFailure
          ? ErrorCategory::Connection : ErrorCategory::Refused;
      return failed(command, plainError(std::string(ac::toString(code)), category, "cannot read sky background"));
    }
    if (!query.value() || !query.value()->blackSkyBackground)
      return failed(command, plainError("NoDocument", ErrorCategory::Refused, "there is no open scene"));
    const auto& current = *query.value();
    const auto name = [](bool black) { return std::string(black ? "black" : "default"); };
    auto result = Value::object();
    result.set("documentId", Value::string(asset_system::toString(current.token.documentId)));
    if (t.size() == 2) {
      auto human = "Document sky background: " + name(*current.blackSkyBackground) + "\n";
      result.set("authored", Value::string(name(*current.blackSkyBackground)));
      result.set("documentRevision", Value::number(current.token.documentRevision));
      if (effective) {
        result.set("effective", Value::string(name(*effective)));
        human += "Effective sky background: " + name(*effective) + "\n";
      }
      return done(command, std::move(human), std::move(result));
    }
    const auto document = asset_system::parseEntityGuid(t[3]);
    std::uint64_t revision = 0;
    const auto [end, error] = std::from_chars(t[4].data(), t[4].data() + t[4].size(), revision);
    if (document.isErr() || error != std::errc{} || end != t[4].data() + t[4].size() || !revision) return usage();
    const ac::DocumentToken expected{document.value(), revision};
    if (current.token != expected)
      return failed(command, refusedAuthoring(ac::Error::SceneEnvironmentStaleDocument, Value::object()));
    const bool black = t[2] == "black";
    const bool changed = *current.blackSkyBackground != black;
    (void)a->drainFailures();
    const auto ticket = a->submitTransaction({ac::SetSceneSkyBackground{expected, black}});
    const auto unknown = [&] {
      return failed(command, plainError("SceneEnvironmentUnknown", ErrorCategory::Connection,
          "Sky background outcome unknown. Check the original document before retrying."));
    };
    if (!ticket.first.value || ticket.count != 1) return unknown();
    for (const auto& refusal : a->drainFailures()) {
      if (refusal.ticket == ticket.first)
        return failed(command, refusedAuthoring(refusal.error, Value::object()));
    }
    const auto after = a->documentStateWithSkyBackground();
    if (after.isErr() || !after.value() || after.value()->token.documentId != expected.documentId ||
        (changed && revision == std::numeric_limits<std::uint64_t>::max()) ||
        after.value()->token.documentRevision != revision + (changed ? 1 : 0) || after.value()->blackSkyBackground != black)
      return unknown();
    result.set("authored", Value::string(name(black)));
    result.set("changed", Value::boolean(changed));
    result.set("documentRevision", Value::number(after.value()->token.documentRevision));
    return done(command, changed ? "Sky background committed. Use scene apply and scene save explicitly.\n"
                                 : "Sky background unchanged.\n", std::move(result));
  }
  if (verb == "environment") {
    const auto usage = [&] {
      return failed(command, usageError("scene environment [<inherit|asset-guid> <document-id> <revision>]"));
    };
    if (t.size() != 2 && t.size() != 5) return usage();
    const auto effective = control_ ? control_->status().sceneEnvironment : std::nullopt;
    if (control_ && !effective)
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "the Runtime does not support scene environments"));
    const auto query = a->documentStateWithEnvironment();
    if (query.isErr()) {
      using E = ac::DocumentError;
      const auto code = query.error().error;
      const auto category = code == E::TransportFailure || code == E::ProtocolFailure ? ErrorCategory::Connection
                                                                                    : ErrorCategory::Refused;
      return failed(command, plainError(std::string(ac::toString(code)), category, "cannot read scene environment"));
    }
    if (!query.value() || !query.value()->environment)
      return failed(command, plainError("NoDocument", ErrorCategory::Refused, "there is no open scene environment"));
    const auto& current = *query.value();
    const auto assetText = [](const std::optional<ac::AssetGuid>& asset) {
      return asset ? asset_system::toString(*asset) : std::string("inherit");
    };
    const auto encodeChoice = [](const std::optional<ac::AssetGuid>& asset) {
      return asset ? Value::string(asset_system::toString(*asset)) : Value();
    };
    if (t.size() == 2) {
      auto result = Value::object();
      result.set("authored", encodeChoice(current.environment->asset));
      result.set("documentId", Value::string(asset_system::toString(current.token.documentId)));
      result.set("documentRevision", Value::number(current.token.documentRevision));
      std::string human = "Document environment: " + assetText(current.environment->asset) + "\n";
      if (effective) {
        auto observed = Value::object();
        observed.set("enabled", Value::boolean(effective->enabled));
        observed.set("asset", encodeChoice(effective->asset));
        result.set("effective", std::move(observed));
        human += "Effective environment: " + (effective->enabled ? (effective->asset ? assetText(effective->asset)
                                                                                     : "startup default") : "none") + "\n";
      }
      return done(command, std::move(human), std::move(result));
    }
    const auto document = asset_system::parseEntityGuid(t[3]);
    std::uint64_t revision = 0;
    const auto [end, error] = std::from_chars(t[4].data(), t[4].data() + t[4].size(), revision);
    if (document.isErr() || error != std::errc{} || end != t[4].data() + t[4].size() || !revision) return usage();
    ac::SceneEnvironmentChoice wanted;
    if (t[2] != "inherit") {
      const auto asset = asset_system::parseAssetGuid(t[2]);
      if (asset.isErr()) return usage();
      wanted.asset = asset.value();
    }
    const ac::DocumentToken expected{document.value(), revision};
    if (current.token != expected)
      return failed(command, refusedAuthoring(ac::Error::SceneEnvironmentStaleDocument, Value::object()));
    (void)a->drainFailures();
    const auto ticket = a->submitTransaction({ac::SetSceneEnvironment{expected, wanted}});
    const auto unknown = [&](ErrorCategory category) {
      return failed(command, plainError("SceneEnvironmentUnknown", category,
          "Environment outcome unknown for " + assetText(wanted.asset) +
          ". Check document and Apply status on the original Runtime before retrying."));
    };
    if (!ticket.first.value || ticket.count != 1) return unknown(ErrorCategory::Connection);
    for (const auto& refusal : a->drainFailures()) {
      if (refusal.ticket == ticket.first)
        return failed(command, refusedAuthoring(refusal.error, Value::object()));
    }
    const auto after = a->documentStateWithEnvironment();
    const bool changed = *current.environment != wanted;
    if (after.isErr()) return unknown(ErrorCategory::Connection);
    if (!after.value() || after.value()->token.documentId != expected.documentId ||
        (changed && revision == std::numeric_limits<std::uint64_t>::max()) ||
        after.value()->token.documentRevision != revision + (changed ? 1 : 0) || after.value()->environment != wanted)
      return unknown(ErrorCategory::Runtime);
    auto result = Value::object();
    result.set("changed", Value::boolean(changed));
    result.set("authored", encodeChoice(wanted.asset));
    result.set("documentRevision", Value::number(after.value()->token.documentRevision));
    return done(command, changed ? "Environment committed. Use scene apply and scene save explicitly.\n"
                                  : "Environment unchanged.\n", std::move(result));
  }
  if (verb == "apply") {
    if (t.size() != 2) return failed(command, usageError("scene apply"));
    (void)drainSceneEvents();
    if (replacedApply_) return failed(command, plainError("PendingApplyOutcome", ErrorCategory::Runtime, "report the previous deferred outcome first"));
    const auto applied = a->applyTracked();
    if (applied.isErr()) {
      const std::string code(ac::toString(applied.error()));
      const ErrorCategory category =
          applied.error() == ac::ApplyError::NoDocument ? ErrorCategory::Refused : ErrorCategory::Runtime;
      return failed(command, plainError(code, category, "the document cannot be applied: " + code));
    }
    auto pending = std::make_unique<Pending>();
    pending->kind = Pending::Kind::Apply;
    pending->command = command;
    pending->receipt = applied.value();
    if (deferredApply_) {
      // New acceptance displaced the old request, or it already completed. Query
      // its exact id before dropping the local waiter; never infer from generation.
      replacedApply_ = ReplacedApply{*deferredApply_, applyOutcome(*deferredApply_)};
      deferredApply_.reset();
    }
    pending_ = std::move(pending);
    Reply reply;
    reply.command = command;
    reply.outcome = Outcome::Submitted;
    reply.result = receiptJson(applied.value());
    reply.result.set("state", Value::string("Pending"));
    return reply;
  }
  if (verb == "apply-status") {
    if (t.size() > 3) return failed(command, usageError("scene apply-status [id]"));
    std::optional<ac::ApplyId> id;
    if (t.size() == 3) {
      const auto parsed = ac::parseApplyId(t[2]);
      if (parsed.isErr()) return failed(command, usageError("scene apply-status [canonical non-nil id]"));
      id = parsed.value();
    }
    const auto view = a->applyStatus(id);
    if (view.isErr()) {
      Value facts = Value::object(); if (id) facts.set("id", Value::string(ac::toString(*id)));
      auto reply = failed(command, plainError("UnknownApply", ErrorCategory::Runtime, "apply completion unknown", facts));
      reply.result = std::move(facts); return reply;
    }
    const auto& snapshot = view.value(); Value result = applySnapshotJson(snapshot);
    if (!snapshot.request) return done(command, "No accepted apply\n", std::move(result));
    const auto& record = *snapshot.request;
    const std::string state(ac::toString(record.state));
    std::string human = state + " apply " + ac::toString(record.receipt.id) + ", revision " + std::to_string(record.receipt.documentRevision);
    if (record.generation) human += ", generation " + std::to_string(*record.generation);
    if (record.error) human += ": " + std::string(ac::toString(*record.error)) + environmentApplyMessage(record);
    if (record.supersededBy) human += " by " + ac::toString(*record.supersededBy);
    if (record.state == ac::ApplyState::Failed || record.state == ac::ApplyState::Superseded) {
      auto reply = failed(command, plainError("Apply" + state, ErrorCategory::Runtime, human, result));
      reply.result = std::move(result); return reply;
    }
    return done(command, human + "\n", std::move(result));
  }
  if (verb == "prefab-update" || verb == "prefab-sync" || verb == "prefab-replay") {
    const auto usage = [&] {
      return failed(command, usageError(
          "scene prefab-update <donor> <document> <revision> <source-sha256> <prefab>; "
          "scene prefab-sync <root> <document> <revision> <source-sha256> [prefab-to-instantiate]; "
          "scene prefab-replay <root> <document> <revision> <before-json> <after-json>"));
    };
    const bool update = verb == "prefab-update", replay = verb == "prefab-replay";
    if (t.size() < 6 || t.size() > 7 || ((update || replay) && t.size() != 7)) return usage();
    const auto root = asset_system::parseEntityGuid(t[2]), document = asset_system::parseEntityGuid(t[3]);
    std::uint64_t revision = 0;
    const auto [end, ec] = std::from_chars(t[4].data(), t[4].data() + t[4].size(), revision);
    if (root.isErr() || root.value() == ac::EntityGuid{} || document.isErr() ||
        document.value() == ac::EntityGuid{} || ec != std::errc{} || end != t[4].data() + t[4].size())
      return usage();
    const ac::DocumentToken expected{document.value(), revision};
    std::optional<ac::AssetGuid> prefab;
    if (!replay) {
      if (!ac::validPrefabDigest(t[5])) return usage();
      if (t.size() == 7) {
        const auto guid = asset_system::parseAssetGuid(t[6]);
        if (guid.isErr() || guid.value() == ac::AssetGuid{}) return usage();
        prefab = guid.value();
      }
    }

    if (update) {
      const auto reply = a->updatePrefab(*prefab, t[5], root.value(), expected);
      if (reply.isErr()) {
        const std::string error(ac::toString(reply.error()));
        if (reply.error() == ac::SaveAsError::UnknownOutcome)
          return failed(command, plainError(error, ErrorCategory::Runtime, "Prefab " + asset_system::toString(*prefab) +
              " update outcome unknown. Check its registered source path and confirm settlement before retrying."));
        return failed(command, plainError(error, ErrorCategory::Refused, "Prefab update refused: " + error));
      }
      const auto& value = reply.value();
      auto registration = Value::object();
      registration.set("prefab", Value::string(asset_system::toString(value.registration.prefab)));
      registration.set("source", Value::string(value.registration.source));
      registration.set("documentRevision", Value::number(value.registration.documentRevision));
      auto result = Value::object();
      result.set("registration", std::move(registration));
      result.set("previousRevision", Value::string(value.previousRevision));
      result.set("revision", Value::string(value.revision));
      result.set("changed", Value::boolean(value.changed));
      return done(command, value.changed ? "Updated Prefab source. Explicitly Build and Open to activate it.\n" :
                                          "Prefab source is unchanged.\n", std::move(result));
    }
    const auto decode = [](std::string_view input) -> std::optional<ac::PrefabSubtree> {
      const auto parsed = json::parse(input);
      if (parsed.isErr()) return std::nullopt;
      const auto& value = parsed.value();
      const auto* source = value.find("source");
      const auto* parent = value.find("parent");
      const auto* slots = value.find("slots");
      const auto* order = value.find("order");
      if (!value.isObject() || value.asObject().size() != 4 || !source || !source->isString() ||
          source->asString().size() > 64 * 1024 || !parent || !slots || !slots->isArray() ||
          slots->asArray().size() > ac::kMaxGuardedDuplicateNodes || !order || !order->isString() ||
          !ac::validPrefabDigest(order->asString())) return std::nullopt;
      ac::PrefabSubtree result{source->asString(), {}, {}, order->asString()};
      if (!parent->isNull()) {
        if (!parent->isString()) return std::nullopt;
        const auto guid = asset_system::parseEntityGuid(parent->asString());
        if (guid.isErr()) return std::nullopt;
        result.parent = guid.value();
      }
      for (const auto& slot : slots->asArray()) {
        std::uint64_t index = 0;
        if (!slot.toUInt64(index) || (!result.slots.empty() && index <= result.slots.back())) return std::nullopt;
        result.slots.push_back(index);
      }
      return result;
    };
    auto reply = ac::PrefabEditResult::Err(ac::PrefabEditError::InvalidInstance);
    if (replay) {
      const auto before = decode(t[5]), after = decode(t[6]);
      if (!before || !after) return usage();
      reply = a->replayPrefab(root.value(), *before, *after, expected);
    } else {
      reply = a->syncPrefab(root.value(), t[5], expected, prefab);
    }
    if (reply.isErr()) {
      const std::string error(ac::toString(reply.error()));
      if (reply.error() == ac::PrefabEditError::UnknownOutcome)
        return failed(command, plainError(error, ErrorCategory::Runtime, "Prefab edit outcome unknown at root " +
            std::string(t[2]) + ". Inspect the document and confirm settlement before retrying."));
      return failed(command, plainError(error, ErrorCategory::Refused, "Prefab edit refused: " + error));
    }
    const auto encode = [](const ac::PrefabSubtree& subtree) {
      auto result = Value::object();
      result.set("source", Value::string(subtree.source));
      result.set("parent", subtree.parent ? Value::string(asset_system::toString(*subtree.parent)) : Value());
      auto slots = Value::array();
      for (auto slot : subtree.slots) slots.push(Value::number(slot));
      result.set("slots", std::move(slots));
      result.set("order", Value::string(subtree.order));
      return result;
    };
    const auto& edit = reply.value();
    auto result = Value::object();
    auto token = Value::object();
    token.set("documentId", Value::string(asset_system::toString(edit.document.documentId)));
    token.set("documentRevision", Value::number(edit.document.documentRevision));
    result.set("document", std::move(token));
    result.set("before", encode(edit.before));
    result.set("after", encode(edit.after));
    result.set("changed", Value::boolean(edit.changed));
    result.set("affectsProjection", Value::boolean(edit.affectsProjection));
    return done(command, edit.changed ? "Prefab edit committed. Runtime Apply is separate.\n" :
                                       "Prefab instance is already current.\n", std::move(result));
  }
  if (verb == "create-prefab") {
    const auto usage = [&] {
      return failed(command, usageError("scene create-prefab <name> <node-guid> <document-guid> <revision>"));
    };
    if (t.size() != 6 || !ac::validSaveAsName(t[2])) return usage();
    const auto node = asset_system::parseEntityGuid(t[3]);
    const auto document = asset_system::parseEntityGuid(t[4]);
    std::uint64_t revision = 0;
    const auto [end, error] = std::from_chars(t[5].data(), t[5].data() + t[5].size(), revision);
    if (node.isErr() || document.isErr() || node.value() == ac::EntityGuid{} || document.value() == ac::EntityGuid{} ||
        error != std::errc{} || end != t[5].data() + t[5].size()) return usage();
    const auto created = a->createPrefab(t[2], node.value(), {document.value(), revision});
    if (created.isErr()) {
      const std::string code(ac::toString(created.error()));
      if (created.error() == ac::SaveAsError::UnknownOutcome)
        return failed(command, plainError(code, ErrorCategory::Runtime,
            "Prefab registration outcome unknown at " + ac::prefabSource(t[2]) +
            ". Check source.scene.txt and catalog-source.txt and confirm settlement before retrying."));
      return failed(command, plainError(code, ErrorCategory::Refused, "Prefab registration refused: " + code));
    }
    const auto& receipt = created.value();
    Value result = Value::object();
    result.set("prefab", Value::string(asset_system::toString(receipt.prefab)));
    result.set("source", Value::string(receipt.source));
    result.set("documentRevision", Value::number(receipt.documentRevision));
    return done(command, "registered " + receipt.source + ". Build and Open the saved scene to use it.\n", std::move(result));
  }
  if (verb == "save-as") {
    if (t.size() != 3) return failed(command, usageError("scene save-as <name>"));
    auto saved = a->saveAs(t[2]);
    if (saved.isErr()) {
      const std::string code(ac::toString(saved.error()));
      if (saved.error() == ac::SaveAsError::UnknownOutcome)
        return failed(command, plainError(code, ErrorCategory::Runtime,
            "Save As outcome unknown. Inspect the destination and confirm settlement before retrying."));
      return failed(command, plainError(code, ErrorCategory::Refused, "Save As refused: " + code));
    }
    const auto& copy = saved.value();
    Value result = Value::object();
    result.set("scene", Value::string(atlantis::asset_system::toString(copy.scene)));
    result.set("source", Value::string(copy.source));
    result.set("documentRevision", Value::number(copy.documentRevision));
    return done(command, "saved copy " + copy.source + "\n", std::move(result));
  }
  if (verb == "save") {
    if (t.size() != 2) return failed(command, usageError("scene save"));
    const auto saved = a->save();
    if (saved.isErr()) {
      const std::string code(ac::toString(saved.error()));
      const ErrorCategory category =
          saved.error() == ac::SaveError::WriteFailed ? ErrorCategory::Runtime : ErrorCategory::Refused;
      return failed(command, plainError(code, category, "the document cannot be saved: " + code));
    }
    const auto document = a->document();
    Value result = Value::object();
    result.set("source", document ? Value::string(document->sourcePath) : Value());
    return done(command, "saved " + (document ? document->sourcePath : std::string()) + "\n", std::move(result));
  }
  if (verb == "tx") {
    return failed(command, usageError("scene tx <file|-> (a command of its own, as tx is)"));
  }
  std::uint64_t end = sceneNodeCount();
  auto commands = parseSceneWrite(t, end, line);
  if (commands.isErr()) return failed(command, commands.error());
  return submitSceneTransaction(std::move(commands.value()), command);
}

}  // namespace atlantis::cli
