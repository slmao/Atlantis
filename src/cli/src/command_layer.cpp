#include "command_layer_detail.h"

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

using namespace detail;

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


namespace detail {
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

[[nodiscard]] CliError plainError(std::string code, ErrorCategory category, std::string message, Value facts) {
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
Value applyRecordJson(const ac::ApplyRecord& record, bool flat) {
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

}  // namespace detail

namespace {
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


Reply CommandLayer::run(std::span<const std::string_view> t, std::string_view line) {
  if (t.empty()) return failed("", plainError("EmptyCommand", ErrorCategory::Usage, "empty command"));
  if (pending_) {
    return failed("", plainError("WritePending", ErrorCategory::Usage, "the previous `entity set` has no outcome yet"));
  }

  // Plan 0065 P6: scene open | nodes | get | set | create | destroy | add |
  // remove | parent | camera | apply | save (scene tx is the invocation's).
  if (t[0] == "scene") return runScene(t, line);

  CommandLayerContext ctx{*this, connection_, control_, batch_, guidSource_, pending_, assetsProvider_};
  if (t[0] == "assets" || t[0] == "asset") {
    if (auto reply = runAssetCommand(ctx, t, line)) return *reply;
  }
  if (auto reply = runWorldCommand(ctx, t, line)) return *reply;
  if (t[0] == "runtime") {
    if (auto reply = runRuntimeCommand(ctx, t, line)) return *reply;
  }

  return failed("", plainError("UnknownCommand", ErrorCategory::Usage, "unknown command '" + std::string(line) + "'"));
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


}  // namespace atlantis::cli
