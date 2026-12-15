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


namespace detail {

std::optional<Reply> runWorldCommand(CommandLayerContext& ctx, std::span<const std::string_view> t,
                                     std::string_view /*line*/) {
  using Pending = CommandLayer::Pending;
  const std::span<const TypeDescriptor> schema = ctx.connection.schema();
  const auto is = [&](std::string_view a, std::string_view b) { return t.size() >= 2 && t[0] == a && t[1] == b; };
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
    if (ctx.control == nullptr) return std::nullopt;
    return ctx.control->status();
  };
  if (t.size() == 2 && is("world", "list")) {
    const std::vector<EntityGuid> entities = ctx.connection.listEntities();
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
    const std::vector<EntityGuid> entities = ctx.connection.listEntities();
    const auto components = ctx.batch->listComponents(entities);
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
    const std::vector<EntityGuid> entities = ctx.connection.listEntities();
    const auto components = ctx.batch->listComponents(entities);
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
      const auto values = ctx.batch->getProperties(addresses);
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
    const auto components = ctx.connection.listComponents(entity.value());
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
    const auto values = ctx.batch->getProperties(addresses);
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
    const auto value = ctx.connection.getProperty({entity.value(), path.value().component, path.value().leaf->id});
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
    auto parsed = ctx.owner.parseWrite(t);
    if (parsed.isErr()) return failed(command, parsed.error());
    std::vector<access::Command> commands = std::move(parsed.value());
    auto pending = std::make_unique<Pending>();
    pending->command = command;
    pending->subscription = ctx.connection.subscribe(filterFor(commands));
    if (commands.size() == 1) {
      const access::CommandTicket ticket = ctx.connection.submit(commands.front());
      pending->tickets = access::TransactionTicket{ticket, 1};
    } else {
      pending->tickets = ctx.connection.submitTransaction(commands);
    }
    pending->commands = std::move(commands);
    ctx.pending = std::move(pending);
    Reply reply;
    reply.command = std::move(command);
    reply.outcome = Outcome::Submitted;
    reply.result = Value::object();
    reply.result.set("ticket", Value::number(ctx.pending->tickets.first.value));
    if (ctx.pending->tickets.count > 1) reply.result.set("count", Value::number(ctx.pending->tickets.count));
    return reply;
  }

  return std::nullopt;
}

}  // namespace detail

}  // namespace atlantis::cli
