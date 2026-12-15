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
