#include "codec_detail.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <type_traits>
#include <utility>
#include <variant>

namespace atlantis::remote::codec {

using namespace detail;

namespace {

constexpr std::array kAuthoringErrors = {
    authoring::Error::NoDocument,           authoring::Error::UnknownNode,
    authoring::Error::UnknownComponentType, authoring::Error::ComponentMissing,
    authoring::Error::ComponentAlreadyPresent, authoring::Error::ComponentRequired,
    authoring::Error::UnknownField,         authoring::Error::KindMismatch,
    authoring::Error::EnumValueOutOfRange,  authoring::Error::NodePositionOutOfRange,
    authoring::Error::FieldOutOfDomain,     authoring::Error::NonEmptyDocument,
    authoring::Error::NodeGuidNonNil,       authoring::Error::NodeGuidUnique,
    authoring::Error::ParentExists,         authoring::Error::ParentAcyclic,
    authoring::Error::ActiveCameraExists,   authoring::Error::ActiveCameraHasCamera,
    authoring::Error::ComponentExclusivity, authoring::Error::LightRangeMatchesKind,
    authoring::Error::MaxDirectionalLights, authoring::Error::MaxPointLights,
    authoring::Error::InvalidLocalShadowSelection,
    authoring::Error::CookRefused,          authoring::Error::NotRepresentableInSource,
    authoring::Error::InvalidNodeName,
    authoring::Error::SiblingOrderStaleRevision, authoring::Error::SiblingOrderRequiresHandAuthored,
    authoring::Error::InvalidSiblingSwap, authoring::Error::InvalidSiblingMove,
    authoring::Error::InvalidGuardedPropertyBatch, authoring::Error::PropertyBatchStaleRevision,
    authoring::Error::InvalidGuardedDuplicateBatch, authoring::Error::DuplicateBatchStaleRevision,
    authoring::Error::InvalidGuardedNameBatch, authoring::Error::NameBatchStaleDocument,
    authoring::Error::InvalidSceneEnvironment, authoring::Error::SceneEnvironmentStaleDocument,
    authoring::Error::SceneEnvironmentUnavailable,
    authoring::Error::InvalidGuardedRenderLook, authoring::Error::RenderLookStaleDocument,
    authoring::Error::RenderLookTargetChanged,
};
constexpr std::array kOpenErrors = {authoring::OpenError::SourceUnreadable, authoring::OpenError::SourceParseFailed,
                                    authoring::OpenError::SourceInvalid};
constexpr std::array kSaveErrors = {authoring::SaveError::NoDocument, authoring::SaveError::ImportedSceneNotSavable,
                                    authoring::SaveError::WriteFailed};
constexpr std::array kApplyErrors = {authoring::ApplyError::NoDocument, authoring::ApplyError::NoSceneSink,
                                     authoring::ApplyError::CookFailed, authoring::ApplyError::DecodeFailed,
                                     authoring::ApplyError::ReloadRefused};

constexpr std::array<std::pair<authoring::EventKind, std::string_view>, 12> kAuthoringEventKinds = {{
    {authoring::EventKind::PropertyChanged, "PropertyChanged"},
    {authoring::EventKind::NodeCreated, "NodeCreated"},
    {authoring::EventKind::NodeDestroyed, "NodeDestroyed"},
    {authoring::EventKind::ComponentAdded, "ComponentAdded"},
    {authoring::EventKind::ComponentRemoved, "ComponentRemoved"},
    {authoring::EventKind::ParentChanged, "ParentChanged"},
    {authoring::EventKind::ActiveCameraChanged, "ActiveCameraChanged"},
    {authoring::EventKind::DocumentReopened, "DocumentReopened"},
    {authoring::EventKind::Applied, "Applied"},
    {authoring::EventKind::NodeNameChanged, "NodeNameChanged"},
    {authoring::EventKind::NodeOrderChanged, "NodeOrderChanged"},
    {authoring::EventKind::NodeMovedInSiblingOrder, "NodeMovedInSiblingOrder"},
}};

// Remote checks name values without depending on the scene schema module.
[[nodiscard]] bool validNodeName(std::string_view text) {
  if (text.size() > 255) return false;
  for (std::size_t at = 0; at < text.size();) {
    const auto first = static_cast<unsigned char>(text[at++]);
    std::uint32_t cp = first;
    std::uint32_t minimum = 0;
    unsigned more = 0;
    if (first >= 0xC2 && first <= 0xDF) { cp = first & 0x1F; minimum = 0x80; more = 1; }
    else if (first >= 0xE0 && first <= 0xEF) { cp = first & 0x0F; minimum = 0x800; more = 2; }
    else if (first >= 0xF0 && first <= 0xF4) { cp = first & 0x07; minimum = 0x10000; more = 3; }
    else if (first >= 0x80) return false;
    if (text.size() - at < more) return false;
    for (unsigned i = 0; i < more; ++i) {
      const auto byte = static_cast<unsigned char>(text[at++]);
      if ((byte & 0xC0) != 0x80) return false;
      cp = (cp << 6) | (byte & 0x3F);
    }
    if (cp < minimum || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF) ||
        cp <= 0x1F || (cp >= 0x7F && cp <= 0x9F) || cp == 0x2028 || cp == 0x2029) return false;
  }
  return true;
}

template <typename E, std::size_t N>
[[nodiscard]] std::optional<E> enumeratorNamed(const Value& value, const std::array<E, N>& all) {
  if (!value.isString()) return std::nullopt;
  for (const E e : all) {
    if (value.asString() == authoring::toString(e)) return e;
  }
  return std::nullopt;
}

// An EntityGuid or null.
[[nodiscard]] Value encodeOptionalEntity(const std::optional<EntityGuid>& entity) {
  return entity ? encodeEntity(*entity) : Value();
}
// Present and either null or a GUID; nullopt (outer) if malformed.
[[nodiscard]] std::optional<std::optional<EntityGuid>> optionalEntityMember(const Value& value, std::string_view key) {
  const Value* member = value.find(key);
  if (member == nullptr) return std::nullopt;
  if (member->isNull()) return std::optional<EntityGuid>{};
  const auto entity = decodeEntity(*member);
  if (!entity) return std::nullopt;
  return std::optional<EntityGuid>{*entity};
}
[[nodiscard]] std::optional<EntityGuid> nodeMember(const Value& value) {
  const Value* node = value.find("node");
  if (node == nullptr) return std::nullopt;
  return decodeEntity(*node);
}
[[nodiscard]] std::optional<schema::TypeId> componentMember(const Value& value) {
  const Value* component = value.find("component");
  if (component == nullptr) return std::nullopt;
  return decodeTypeId(*component);
}
[[nodiscard]] std::optional<std::pair<authoring::PropertyAddress, access::PropertyValue>> sceneAddressValueOf(
    const Value& value) {
  const Value* address = value.find("address");
  const Value* v = value.find("value");
  if (address == nullptr || v == nullptr) return std::nullopt;
  const auto a = decodeSceneAddress(*address);
  const auto pv = decodePropertyValue(*v);
  if (!a || !pv) return std::nullopt;
  return std::make_pair(*a, *pv);
}

}  // namespace

Value encode(const authoring::PropertyAddress& address) {
  Value out = Value::object();
  out.set("node", encodeEntity(address.node));
  out.set("component", encodeTypeId(address.component));
  out.set("field", encodeId(address.field.value));
  return out;
}

std::optional<authoring::PropertyAddress> decodeSceneAddress(const Value& value) {
  const auto node = nodeMember(value);
  const auto component = componentMember(value);
  const Value* field = value.find("field");
  if (!node || !component || field == nullptr) return std::nullopt;
  const auto f = decodeId(*field);
  if (!f) return std::nullopt;
  return authoring::PropertyAddress{*node, *component, schema::FieldId{*f}};
}

Value encode(const authoring::Command& command) {
  return std::visit(
      [](const auto& c) {
        using C = std::decay_t<decltype(c)>;
        Value out = Value::object();
        if constexpr (std::is_same_v<C, authoring::SetProperty>) {
          out.set("kind", Value::string("SetProperty"));
          out.set("address", encode(c.address));
          out.set("value", encode(c.value));
        } else if constexpr (std::is_same_v<C, authoring::CreateNode>) {
          out.set("kind", Value::string("CreateNode"));
          out.set("node", encodeOptionalEntity(c.node));
          out.set("position", Value::number(c.position));
          Value components = Value::array();
          for (const schema::TypeId component : c.components) components.push(encodeTypeId(component));
          out.set("components", std::move(components));
        } else if constexpr (std::is_same_v<C, authoring::DestroyNode>) {
          out.set("kind", Value::string("DestroyNode"));
          out.set("node", encodeEntity(c.node));
        } else if constexpr (std::is_same_v<C, authoring::AddComponent> ||
                             std::is_same_v<C, authoring::RemoveComponent>) {
          out.set("kind", Value::string(std::is_same_v<C, authoring::AddComponent> ? "AddComponent" : "RemoveComponent"));
          out.set("node", encodeEntity(c.node));
          out.set("component", encodeTypeId(c.component));
        } else if constexpr (std::is_same_v<C, authoring::SetParent>) {
          out.set("kind", Value::string("SetParent"));
          out.set("node", encodeEntity(c.node));
          out.set("parent", encodeOptionalEntity(c.parent));
        } else if constexpr (std::is_same_v<C, authoring::SetPrefabOrigin>) {
          out.set("kind", Value::string("SetPrefabOrigin"));
          out.set("node", encodeEntity(c.node));
          out.set("prefab", encodeAsset(c.prefab));
        } else if constexpr (std::is_same_v<C, authoring::SetNodeName>) {
          out.set("kind", Value::string("SetNodeName"));
          out.set("node", encodeEntity(c.node));
          out.set("name", Value::string(c.name));
        } else if constexpr (std::is_same_v<C, authoring::SwapAdjacentSiblings>) {
          out.set("kind", Value::string("SwapAdjacentSiblings"));
          out.set("node", encodeEntity(c.node));
          out.set("sibling", encodeEntity(c.sibling));
          out.set("parent", encodeOptionalEntity(c.parent));
          out.set("direction", Value::string(c.direction == authoring::SiblingDirection::Up ? "Up" : "Down"));
          out.set("expectedRevision", Value::number(c.expectedRevision));
        } else if constexpr (std::is_same_v<C, authoring::MoveSiblingRelative>) {
          out.set("kind", Value::string("MoveSiblingRelative"));
          out.set("node", encodeEntity(c.node));
          out.set("anchor", encodeEntity(c.anchor));
          out.set("parent", encodeOptionalEntity(c.parent));
          out.set("placement", Value::string(c.placement == authoring::SiblingPlacement::Before ? "Before" : "After"));
          out.set("expectedRevision", Value::number(c.expectedRevision));
        } else if constexpr (std::is_same_v<C, authoring::RequireTransformBatchRevision>) {
          out.set("kind", Value::string("RequireTransformBatchRevision"));
          out.set("expectedRevision", Value::number(c.expectedRevision));
        } else if constexpr (std::is_same_v<C, authoring::RequireNameBatchDocument>) {
          out.set("kind", Value::string("RequireNameBatchDocument"));
          out.set("expectedDocument", encode(c.expectedDocument));
        } else if constexpr (std::is_same_v<C, authoring::RequireRenderLookDocument>) {
          out.set("kind", Value::string("RequireRenderLookDocument"));
          out.set("expectedDocument", encode(c.expectedDocument));
          out.set("activeCamera", encodeEntity(c.basis.activeCamera));
          Value roster = Value::array();
          for (const auto& light : c.basis.lightRoster) roster.push(encodeEntity(light));
          out.set("lightRoster", std::move(roster));
          out.set("placementSignature", Value::string(c.basis.placementSignature));
        } else if constexpr (std::is_same_v<C, authoring::RequireDuplicateBatchRevision>) {
          out.set("kind", Value::string("RequireDuplicateBatchRevision"));
          out.set("expectedRevision", Value::number(c.expectedRevision));
        } else if constexpr (std::is_same_v<C, authoring::RequireDocumentRevision>) {
          out.set("kind", Value::string("RequireDocumentRevision"));
          out.set("expectedRevision", Value::number(c.expectedRevision));
        } else if constexpr (std::is_same_v<C, authoring::SetSceneSkyBackground>) {
          out.set("kind", Value::string("SetSceneSkyBackground"));
          out.set("expectedDocument", encode(c.expectedDocument));
          out.set("skyBackground", encodeSky(c.black));
        } else if constexpr (std::is_same_v<C, authoring::SetSceneEnvironment>) {
          out.set("kind", Value::string("SetSceneEnvironment"));
          out.set("expectedDocument", encode(c.expectedDocument));
          out.set("environment", encodeEnvironmentChoice(c.choice));
        } else {
          static_assert(std::is_same_v<C, authoring::SetActiveCamera>);
          out.set("kind", Value::string("SetActiveCamera"));
          out.set("camera", encodeOptionalEntity(c.camera));
        }
        return out;
      },
      command);
}

std::optional<authoring::Command> decodeAuthoringCommand(const Value& value) {
  const auto kind = kindOf(value);
  if (!kind) return std::nullopt;
  if (*kind == "SetProperty") {
    const auto av = sceneAddressValueOf(value);
    if (!av) return std::nullopt;
    return authoring::Command(authoring::SetProperty{av->first, av->second});
  }
  if (*kind == "CreateNode") {
    const auto node = optionalEntityMember(value, "node");
    const Value* position = value.find("position");
    const Value* components = value.find("components");
    if (!node || position == nullptr || components == nullptr || !components->isArray()) return std::nullopt;
    const auto p = decodeUInt64(*position);
    if (!p) return std::nullopt;
    authoring::CreateNode create{*node, *p, {}};
    for (const Value& item : components->asArray()) {
      const auto component = decodeTypeId(item);
      if (!component) return std::nullopt;
      create.components.push_back(*component);
    }
    return authoring::Command(std::move(create));
  }
  if (*kind == "DestroyNode") {
    const auto node = nodeMember(value);
    if (!node) return std::nullopt;
    return authoring::Command(authoring::DestroyNode{*node});
  }
  if (*kind == "AddComponent" || *kind == "RemoveComponent") {
    const auto node = nodeMember(value);
    const auto component = componentMember(value);
    if (!node || !component) return std::nullopt;
    if (*kind == "AddComponent") return authoring::Command(authoring::AddComponent{*node, *component});
    return authoring::Command(authoring::RemoveComponent{*node, *component});
  }
  if (*kind == "SetParent") {
    const auto node = nodeMember(value);
    const auto parent = optionalEntityMember(value, "parent");
    if (!node || !parent) return std::nullopt;
    return authoring::Command(authoring::SetParent{*node, *parent});
  }
  if (*kind == "SetPrefabOrigin") {
    const auto node = nodeMember(value);
    const auto* field = value.find("prefab");
    const auto prefab = field ? decodeAsset(*field) : std::nullopt;
    if (!node || !prefab || *prefab == asset_system::AssetGuid{}) return std::nullopt;
    return authoring::Command(authoring::SetPrefabOrigin{*node, *prefab});
  }
  if (*kind == "SetNodeName") {
    const auto node = nodeMember(value);
    const Value* name = value.find("name");
    if (!node || name == nullptr || !name->isString()) return std::nullopt;
    // Domain errors keep the authoring transaction's ticket/refusal semantics.
    return authoring::Command(authoring::SetNodeName{*node, name->asString()});
  }
  if (*kind == "SwapAdjacentSiblings") {
    const auto node = nodeMember(value);
    const auto sibling = optionalEntityMember(value, "sibling");
    const auto parent = optionalEntityMember(value, "parent");
    const Value* direction = value.find("direction");
    const Value* revision = value.find("expectedRevision");
    if (!node || !sibling || !*sibling || !parent || !direction || !direction->isString() || !revision)
      return std::nullopt;
    const auto d = direction->asString();
    const auto r = decodeUInt64(*revision);
    if (!r || (d != "Up" && d != "Down")) return std::nullopt;
    return authoring::Command(authoring::SwapAdjacentSiblings{
        *node, **sibling, *parent, d == "Up" ? authoring::SiblingDirection::Up : authoring::SiblingDirection::Down, *r});
  }
  if (*kind == "MoveSiblingRelative") {
    const auto node = nodeMember(value);
    const auto anchor = optionalEntityMember(value, "anchor");
    const auto parent = optionalEntityMember(value, "parent");
    const Value* placement = value.find("placement");
    const Value* revision = value.find("expectedRevision");
    if (!node || !anchor || !*anchor || !parent || !placement || !placement->isString() || !revision)
      return std::nullopt;
    const auto p = placement->asString();
    const auto r = decodeUInt64(*revision);
    if (!r || (p != "Before" && p != "After")) return std::nullopt;
    return authoring::Command(authoring::MoveSiblingRelative{
        *node, **anchor, *parent, p == "Before" ? authoring::SiblingPlacement::Before : authoring::SiblingPlacement::After, *r});
  }
  if (*kind == "RequireTransformBatchRevision") {
    const auto* revision = value.find("expectedRevision");
    const auto expected = revision ? decodeUInt64(*revision) : std::nullopt;
    if (!expected) return std::nullopt;
    return authoring::Command(authoring::RequireTransformBatchRevision{*expected});
  }
  if (*kind == "RequireNameBatchDocument") {
    const auto* token = value.find("expectedDocument");
    if (value.asObject().size() != 2 || !token || !token->isObject() || token->asObject().size() != 2)
      return std::nullopt;
    const auto expected = decodeDocumentToken(*token);
    return expected ? std::optional<authoring::Command>{authoring::RequireNameBatchDocument{*expected}} : std::nullopt;
  }
  if (*kind == "RequireRenderLookDocument") {
    const auto* token = value.find("expectedDocument");
    const auto* camera = value.find("activeCamera");
    const auto* roster = value.find("lightRoster");
    const auto* signature = value.find("placementSignature");
    if (value.asObject().size() != 5 || !token || !token->isObject() || token->asObject().size() != 2 ||
        !camera || !roster || !roster->isArray() || roster->asArray().size() > authoring::kMaxRenderLookLights ||
        !signature || !signature->isString() || signature->asString().empty() ||
        signature->asString().size() > authoring::kMaxRenderLookPlacementBytes) return std::nullopt;
    const auto expected = decodeDocumentToken(*token);
    const auto active = decodeEntity(*camera);
    if (!expected || !active) return std::nullopt;
    authoring::RenderLookBasis basis{*active, {}, std::string(signature->asString())};
    for (const auto& entry : roster->asArray()) {
      const auto light = decodeEntity(entry);
      if (!light || *light == *active || (!basis.lightRoster.empty() && basis.lightRoster.back() >= *light))
        return std::nullopt;
      basis.lightRoster.push_back(*light);
    }
    return authoring::Command(authoring::RequireRenderLookDocument{*expected, std::move(basis)});
  }
  if (*kind == "RequireDuplicateBatchRevision") {
    const auto* revision = value.find("expectedRevision");
    const auto expected = revision ? decodeUInt64(*revision) : std::nullopt;
    if (!expected) return std::nullopt;
    return authoring::Command(authoring::RequireDuplicateBatchRevision{*expected});
  }
  if (*kind == "RequireDocumentRevision") {
    const auto* revision = value.find("expectedRevision");
    const auto expected = revision ? decodeUInt64(*revision) : std::nullopt;
    if (!expected) return std::nullopt;
    return authoring::Command(authoring::RequireDocumentRevision{*expected});
  }
  if (*kind == "SetSceneSkyBackground") {
    const auto* token = value.find("expectedDocument");
    const auto expected = token ? decodeDocumentToken(*token) : std::nullopt;
    const auto black = decodeSky(value.find("skyBackground"));
    if (value.asObject().size() != 3 || !expected || token->asObject().size() != 2 || !black)
      return std::nullopt;
    return authoring::Command(authoring::SetSceneSkyBackground{*expected, *black});
  }
  if (*kind == "SetSceneEnvironment") {
    const auto* token = value.find("expectedDocument");
    const auto* environment = value.find("environment");
    const auto expected = token ? decodeDocumentToken(*token) : std::nullopt;
    const auto choice = environment ? decodeEnvironmentChoice(*environment) : std::nullopt;
    if (value.asObject().size() != 3 || !expected || token->asObject().size() != 2 || !choice)
      return std::nullopt;
    return authoring::Command(authoring::SetSceneEnvironment{*expected, *choice});
  }
  if (*kind == "SetActiveCamera") {
    const auto camera = optionalEntityMember(value, "camera");
    if (!camera) return std::nullopt;
    return authoring::Command(authoring::SetActiveCamera{*camera});
  }
  return std::nullopt;
}

Value encode(const authoring::Event& event) {
  return std::visit(
      [](const auto& e) {
        using E = std::decay_t<decltype(e)>;
        Value out = Value::object();
        if constexpr (std::is_same_v<E, authoring::PropertyChanged>) {
          out.set("kind", Value::string("PropertyChanged"));
          out.set("address", encode(e.address));
          out.set("value", encode(e.value));
        } else if constexpr (std::is_same_v<E, authoring::NodeCreated>) {
          out.set("kind", Value::string("NodeCreated"));
          out.set("node", encodeEntity(e.node));
          out.set("position", Value::number(e.position));
          if (e.prefabOrigin) out.set("prefabOrigin", encodeAsset(*e.prefabOrigin));
        } else if constexpr (std::is_same_v<E, authoring::NodeDestroyed>) {
          out.set("kind", Value::string("NodeDestroyed"));
          out.set("node", encodeEntity(e.node));
        } else if constexpr (std::is_same_v<E, authoring::ComponentAdded> ||
                             std::is_same_v<E, authoring::ComponentRemoved>) {
          out.set("kind",
                  Value::string(std::is_same_v<E, authoring::ComponentAdded> ? "ComponentAdded" : "ComponentRemoved"));
          out.set("node", encodeEntity(e.node));
          out.set("component", encodeTypeId(e.component));
        } else if constexpr (std::is_same_v<E, authoring::ParentChanged>) {
          out.set("kind", Value::string("ParentChanged"));
          out.set("node", encodeEntity(e.node));
          out.set("parent", encodeOptionalEntity(e.parent));
        } else if constexpr (std::is_same_v<E, authoring::ActiveCameraChanged>) {
          out.set("kind", Value::string("ActiveCameraChanged"));
          out.set("camera", encodeOptionalEntity(e.camera));
        } else if constexpr (std::is_same_v<E, authoring::DocumentReopened>) {
          out.set("kind", Value::string("DocumentReopened"));
          out.set("scene", encodeAsset(e.scene));
        } else if constexpr (std::is_same_v<E, authoring::NodeNameChanged>) {
          out.set("kind", Value::string("NodeNameChanged"));
          out.set("node", encodeEntity(e.node));
          out.set("name", Value::string(e.name));
        } else if constexpr (std::is_same_v<E, authoring::NodeOrderChanged>) {
          out.set("kind", Value::string("NodeOrderChanged"));
          out.set("node", encodeEntity(e.node));
          out.set("sibling", encodeEntity(e.sibling));
          out.set("position", Value::number(e.position));
          out.set("siblingPosition", Value::number(e.siblingPosition));
          out.set("revision", Value::number(e.revision));
        } else if constexpr (std::is_same_v<E, authoring::NodeMovedInSiblingOrder>) {
          out.set("kind", Value::string("NodeMovedInSiblingOrder"));
          out.set("node", encodeEntity(e.node));
          out.set("parent", encodeOptionalEntity(e.parent));
          out.set("fromPosition", Value::number(e.fromPosition));
          out.set("position", Value::number(e.position));
          out.set("revision", Value::number(e.revision));
        } else {
          static_assert(std::is_same_v<E, authoring::Applied>);
          out.set("kind", Value::string("Applied"));
          out.set("generation", Value::number(e.generation));
        }
        return out;
      },
      event);
}

std::optional<authoring::Event> decodeAuthoringEvent(const Value& value) {
  const auto kind = kindOf(value);
  if (!kind) return std::nullopt;
  if (*kind == "PropertyChanged") {
    const auto av = sceneAddressValueOf(value);
    if (!av) return std::nullopt;
    return authoring::Event(authoring::PropertyChanged{av->first, av->second});
  }
  if (*kind == "NodeCreated") {
    const auto node = nodeMember(value);
    const Value* position = value.find("position");
    if (!node || position == nullptr) return std::nullopt;
    const auto p = decodeUInt64(*position);
    if (!p) return std::nullopt;
    const auto* field = value.find("prefabOrigin");
    const auto prefab = field ? decodeAsset(*field) : std::nullopt;
    if (field && (!prefab || *prefab == asset_system::AssetGuid{})) return std::nullopt;
    return authoring::Event(authoring::NodeCreated{*node, *p, prefab});
  }
  if (*kind == "NodeDestroyed") {
    const auto node = nodeMember(value);
    if (!node) return std::nullopt;
    return authoring::Event(authoring::NodeDestroyed{*node});
  }
  if (*kind == "ComponentAdded" || *kind == "ComponentRemoved") {
    const auto node = nodeMember(value);
    const auto component = componentMember(value);
    if (!node || !component) return std::nullopt;
    if (*kind == "ComponentAdded") return authoring::Event(authoring::ComponentAdded{*node, *component});
    return authoring::Event(authoring::ComponentRemoved{*node, *component});
  }
  if (*kind == "ParentChanged") {
    const auto node = nodeMember(value);
    const auto parent = optionalEntityMember(value, "parent");
    if (!node || !parent) return std::nullopt;
    return authoring::Event(authoring::ParentChanged{*node, *parent});
  }
  if (*kind == "ActiveCameraChanged") {
    const auto camera = optionalEntityMember(value, "camera");
    if (!camera) return std::nullopt;
    return authoring::Event(authoring::ActiveCameraChanged{*camera});
  }
  if (*kind == "DocumentReopened") {
    const Value* scene = value.find("scene");
    if (scene == nullptr) return std::nullopt;
    const auto s = decodeAsset(*scene);
    if (!s) return std::nullopt;
    return authoring::Event(authoring::DocumentReopened{*s});
  }
  if (*kind == "NodeNameChanged") {
    const auto node = nodeMember(value);
    const Value* name = value.find("name");
    if (!node || name == nullptr || !name->isString() || !validNodeName(name->asString())) return std::nullopt;
    return authoring::Event(authoring::NodeNameChanged{*node, name->asString()});
  }
  if (*kind == "NodeOrderChanged") {
    const auto node = nodeMember(value);
    const auto sibling = optionalEntityMember(value, "sibling");
    const Value* position = value.find("position");
    const Value* siblingPosition = value.find("siblingPosition");
    const Value* revision = value.find("revision");
    if (!node || !sibling || !*sibling || !position || !siblingPosition || !revision) return std::nullopt;
    const auto p = decodeUInt64(*position);
    const auto sp = decodeUInt64(*siblingPosition);
    const auto r = decodeUInt64(*revision);
    if (!p || !sp || !r || *node == **sibling || *p == *sp || *r == 0) return std::nullopt;
    return authoring::Event(authoring::NodeOrderChanged{*node, **sibling, *p, *sp, *r});
  }
  if (*kind == "NodeMovedInSiblingOrder") {
    const auto node = nodeMember(value);
    const auto parent = optionalEntityMember(value, "parent");
    const Value* from = value.find("fromPosition");
    const Value* position = value.find("position");
    const Value* revision = value.find("revision");
    if (!node || !parent || !from || !position || !revision) return std::nullopt;
    const auto f = decodeUInt64(*from);
    const auto p = decodeUInt64(*position);
    const auto r = decodeUInt64(*revision);
    if (!f || !p || !r || *f == *p || *r == 0) return std::nullopt;
    return authoring::Event(authoring::NodeMovedInSiblingOrder{*node, *parent, *f, *p, *r});
  }
  if (*kind == "Applied") {
    const Value* generation = value.find("generation");
    if (generation == nullptr) return std::nullopt;
    const auto g = decodeUInt64(*generation);
    if (!g) return std::nullopt;
    return authoring::Event(authoring::Applied{*g});
  }
  return std::nullopt;
}

Value encode(const authoring::EventFilter& filter) {
  Value kinds = Value::array();
  for (const auto& [kind, name] : kAuthoringEventKinds) {
    if (filter.kinds.contains(kind)) kinds.push(Value::string(std::string(name)));
  }
  Value out = Value::object();
  out.set("kinds", std::move(kinds));
  out.set("node", encodeOptionalEntity(filter.node));
  out.set("component", filter.component ? encodeTypeId(*filter.component) : Value());
  return out;
}

std::optional<authoring::EventFilter> decodeAuthoringFilter(const Value& value) {
  const Value* kinds = value.find("kinds");
  const auto node = optionalEntityMember(value, "node");
  const Value* component = value.find("component");
  if (kinds == nullptr || !kinds->isArray() || !node || component == nullptr) return std::nullopt;
  authoring::EventFilter filter;
  filter.kinds = authoring::EventKindSet();
  for (const Value& name : kinds->asArray()) {
    if (!name.isString()) return std::nullopt;
    bool known = false;
    for (const auto& [kind, kindText] : kAuthoringEventKinds) {
      if (name.asString() == kindText) {
        filter.kinds = filter.kinds.with(kind);
        known = true;
      }
    }
    if (!known) return std::nullopt;
  }
  filter.node = *node;
  if (!component->isNull()) {
    const auto c = decodeTypeId(*component);
    if (!c) return std::nullopt;
    filter.component = *c;
  }
  return filter;
}

Value encode(const authoring::CommandFailure& failure) {
  Value out = Value::object();
  out.set("ticket", Value::number(failure.ticket.value));
  out.set("error", encodeAuthoringError(failure.error));
  return out;
}

std::optional<authoring::CommandFailure> decodeAuthoringFailure(const Value& value) {
  const Value* ticket = value.find("ticket");
  const Value* error = value.find("error");
  if (ticket == nullptr || error == nullptr) return std::nullopt;
  const auto t = decodeUInt64(*ticket);
  const auto e = decodeAuthoringError(*error);
  if (!t || !e) return std::nullopt;
  return authoring::CommandFailure{access::CommandTicket{*t}, *e};
}

Value encode(const authoring::DocumentInfo& document) {
  Value out = Value::object();
  out.set("scene", encodeAsset(document.scene));
  out.set("provenance",
          Value::string(document.provenance == authoring::Provenance::Imported ? "Imported" : "HandAuthored"));
  out.set("source", Value::string(document.sourcePath));
  out.set("nodeCount", Value::number(document.nodeCount));
  if (document.supportsGuardedPropertyTransactions) out.set("supportsGuardedPropertyTransactions", Value::boolean(true));
  if (document.supportsGuardedTransformTransactions) out.set("supportsGuardedTransformTransactions", Value::boolean(true));
  if (document.supportsGuardedDuplicateTransactions) out.set("supportsGuardedDuplicateTransactions", Value::boolean(true));
  if (document.supportsGuardedNameTransactions) out.set("supportsGuardedNameTransactions", Value::boolean(true));
  if (document.supportsGuardedRenderLookTransactions) out.set("supportsGuardedRenderLookTransactions", Value::boolean(true));
  if (document.supportsPrefabOrigin) out.set("supportsPrefabOrigin", Value::boolean(true));
  if (document.supportsPrefabSync) out.set("supportsPrefabSync", Value::boolean(true));
  if (document.supportsPrefabRegistration) out.set("supportsPrefabRegistration", Value::boolean(true));
  return out;
}

std::optional<authoring::DocumentInfo> decodeDocumentInfo(const Value& value) {
  const Value* scene = value.find("scene");
  const Value* provenance = value.find("provenance");
  const Value* source = value.find("source");
  const Value* nodeCount = value.find("nodeCount");
  if (scene == nullptr || provenance == nullptr || !provenance->isString() || source == nullptr ||
      !source->isString() || nodeCount == nullptr) {
    return std::nullopt;
  }
  const auto s = decodeAsset(*scene);
  const auto n = decodeUInt64(*nodeCount);
  if (!s || !n) return std::nullopt;
  authoring::DocumentInfo out{*s, authoring::Provenance::HandAuthored, source->asString(), *n};
  const auto* capability = value.find("supportsGuardedPropertyTransactions");
  out.supportsGuardedPropertyTransactions = capability && capability->isBool() && capability->asBool();
  const auto* transform = value.find("supportsGuardedTransformTransactions");
  out.supportsGuardedTransformTransactions = transform && transform->isBool() && transform->asBool();
  const auto* duplicate = value.find("supportsGuardedDuplicateTransactions");
  out.supportsGuardedDuplicateTransactions = duplicate && duplicate->isBool() && duplicate->asBool();
  const auto* prefab = value.find("supportsPrefabOrigin");
  const auto* registration = value.find("supportsPrefabRegistration");
  if ((prefab && !prefab->isBool()) || (registration && !registration->isBool())) return std::nullopt;
  const auto* sync = value.find("supportsPrefabSync");
  if (sync && !sync->isBool()) return std::nullopt;
  out.supportsPrefabSync = sync && sync->asBool();
  out.supportsPrefabOrigin = prefab && prefab->asBool();
  out.supportsPrefabRegistration = registration && registration->asBool();
  if (provenance->asString() == "Imported") {
    out.provenance = authoring::Provenance::Imported;
  } else if (provenance->asString() != "HandAuthored") {
    return std::nullopt;
  }
  const auto* names = value.find("supportsGuardedNameTransactions");
  out.supportsGuardedNameTransactions = out.provenance == authoring::Provenance::HandAuthored &&
                                        names && names->isBool() && names->asBool();
  const auto* look = value.find("supportsGuardedRenderLookTransactions");
  out.supportsGuardedRenderLookTransactions = out.provenance == authoring::Provenance::HandAuthored &&
                                              look && look->isBool() && look->asBool();
  return out;
}

Value encode(const authoring::DocumentToken& token) {
  Value out = Value::object();
  out.set("documentId", encodeEntity(token.documentId));
  out.set("documentRevision", Value::number(token.documentRevision));
  return out;
}

std::optional<authoring::DocumentToken> decodeDocumentToken(const Value& value) {
  const auto* id = value.find("documentId");
  const auto* rev = value.find("documentRevision");
  if (!id || !rev || !id->isString()) return std::nullopt;
  const auto guid = decodeEntity(*id);
  const auto revision = decodeUInt64(*rev);
  if (!guid || *guid == EntityGuid{} || asset_system::toString(*guid) != id->asString() || !revision || *revision == 0)
    return std::nullopt;
  return authoring::DocumentToken{*guid, *revision};
}

Value encode(const authoring::DocumentState& state, bool withSourceFingerprint) {
  Value out = encode(state.token);
  out.set("scene", encodeAsset(state.scene));
  out.set("source", Value::string(state.source));
  out.set("provenance", Value::string(state.provenance == authoring::Provenance::Imported ? "Imported" : "HandAuthored"));
  out.set("lastPersistedRevision", Value::number(state.lastPersistedRevision));
  out.set("dirty", Value::boolean(state.dirty));
  if (state.blackSkyBackground) out.set("skyBackground", encodeSky(*state.blackSkyBackground));
  if (state.environment) out.set("environment", encodeEnvironmentChoice(*state.environment));
  if (withSourceFingerprint) out.set("sourceFingerprint", state.sourceFingerprint ? Value::string(*state.sourceFingerprint) : Value{});
  return out;
}

std::optional<authoring::DocumentState> decodeDocumentState(const Value& value, bool withSourceFingerprint) {
  const auto* environment = value.find("environment");
  const auto* fingerprint = value.find("sourceFingerprint");
  const auto* sky = value.find("skyBackground");
  if (sky && (!decodeSky(sky) || environment || withSourceFingerprint)) return std::nullopt;
  if (!value.isObject() || value.asObject().size() != (environment || sky || withSourceFingerprint ? 8u : 7u) ||
      (fingerprint != nullptr) != withSourceFingerprint || (environment && withSourceFingerprint)) return std::nullopt;
  const auto choice = environment ? decodeEnvironmentChoice(*environment) : std::nullopt;
  if (environment && !choice) return std::nullopt;
  const auto token = decodeDocumentToken(value);
  const auto* scene = value.find("scene");
  const auto* source = value.find("source");
  const auto* provenance = value.find("provenance");
  const auto* persisted = value.find("lastPersistedRevision");
  const auto* dirty = value.find("dirty");
  if (!token || !scene || !scene->isString() || !source || !source->isString() || source->asString().empty() ||
      !provenance || !provenance->isString() || !persisted || !dirty || !dirty->isBool()) return std::nullopt;
  const auto guid = decodeAsset(*scene);
  const auto revision = decodeUInt64(*persisted);
  if (!guid || *guid == AssetGuid{} || asset_system::toString(*guid) != scene->asString() || !revision ||
      *revision == 0 || *revision > token->documentRevision || (*revision == token->documentRevision && dirty->asBool()))
    return std::nullopt;
  const auto type = provenance->asString();
  if (type != "Imported" && type != "HandAuthored") return std::nullopt;
  std::optional<std::string> digest;
  if (fingerprint && !fingerprint->isNull()) {
    if (!fingerprint->isString() || type != "HandAuthored" || fingerprint->asString().size() != 64 ||
        !std::ranges::all_of(fingerprint->asString(), [](char c) {
          return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
        })) return std::nullopt;
    digest = fingerprint->asString();
  }
  return authoring::DocumentState{*token, *guid, source->asString(),
      type == "Imported" ? authoring::Provenance::Imported : authoring::Provenance::HandAuthored, *revision,
      dirty->asBool(), choice, std::move(digest), decodeSky(sky)};
}

std::optional<authoring::DocumentError> decodeDocumentError(const Value& value, bool saving) {
  using E = authoring::DocumentError;
  constexpr E shared[]{E::NoDocument, E::StaleDocument};
  constexpr E saves[]{E::ImportedSceneNotSavable, E::WriteFailed};
  constexpr E opens[]{E::SourceUnreadable, E::SourceParseFailed, E::SourceInvalid};
  if (!value.isString()) return std::nullopt;
  for (E error : shared) if (value.asString() == authoring::toString(error)) return error;
  for (E error : saving ? std::span<const E>(saves) : std::span<const E>(opens))
    if (value.asString() == authoring::toString(error)) return error;
  return std::nullopt;
}

namespace {
template <typename T, std::size_t N>
std::optional<T> decodeRecoveryName(const Value* value, const T (&known)[N]) {
  if (!value || !value->isString()) return std::nullopt;
  for (const T item : known) if (value->asString() == authoring::toString(item)) return item;
  return std::nullopt;
}

const Value* required(const Value& object, std::string_view name, bool (Value::*isType)() const noexcept) {
  const auto* member = object.find(name);
  return member && (member->*isType)() ? member : nullptr;
}

std::optional<std::uint64_t> recoveryNumber(const Value& object, std::string_view key) {
  const auto* member = object.find(key);
  return member ? decodeUInt64(*member) : std::nullopt;
}

std::optional<std::vector<std::string>> recoveryLines(const Value* value) {
  if (!value || !value->isArray() || value->asArray().size() > authoring::kRecoveryPreviewLines) return std::nullopt;
  std::vector<std::string> lines;
  for (const Value& line : value->asArray()) {
    if (!line.isString()) return std::nullopt;
    const auto& text = line.asString();
    const auto scalars = std::count_if(text.begin(), text.end(),
        [](unsigned char byte) { return (byte & 0xc0) != 0x80; });
    if (static_cast<std::size_t>(scalars) > authoring::kRecoveryPreviewScalars ||
        text.size() > 4 * authoring::kRecoveryPreviewScalars || text.find_first_of("\r\n") != std::string::npos)
      return std::nullopt;
    lines.emplace_back(text);
  }
  return lines;
}
}  // namespace

Value encode(const authoring::RecoveryStatus& status) {
  Value out = Value::object();
  out.set("capture", Value::string(std::string(authoring::toString(status.capture))));
  out.set("protectedRevision", status.protectedRevision ? Value::number(*status.protectedRevision) : Value());
  Value copy;
  if (status.copy) {
    copy = Value::object();
    copy.set("id", encodeEntity(status.copy->id));
    copy.set("revision", Value::number(status.copy->revision));
    copy.set("capturedUnixSeconds", Value::number(status.copy->capturedUnixSeconds));
    copy.set("pending", Value::boolean(status.copy->pending));
  }
  out.set("copy", std::move(copy));
  Value preview;
  if (status.preview) {
    const auto& source = *status.preview;
    preview = Value::object();
    preview.set("source", Value::string(std::string(authoring::toString(source.source))));
    preview.set("copyNodes", Value::number(source.copyNodes));
    preview.set("sourceNodes", source.sourceNodes ? Value::number(*source.sourceNodes) : Value());
    Value before = Value::array(), after = Value::array();
    for (const auto& line : source.sourceLines) before.push(Value::string(line));
    for (const auto& line : source.copyLines) after.push(Value::string(line));
    preview.set("sourceLines", std::move(before));
    preview.set("copyLines", std::move(after));
    preview.set("truncated", Value::boolean(source.truncated));
  }
  out.set("preview", std::move(preview));
  return out;
}

std::optional<authoring::RecoveryStatus> decodeRecoveryStatus(const Value& value) {
  using C = authoring::RecoveryCapture;
  using S = authoring::RecoverySource;
  constexpr C captures[]{C::Idle, C::Writing, C::Failed, C::Unavailable};
  constexpr S sources[]{S::Matches, S::Changed, S::Unreadable, S::AlreadySaved, S::DirtyDocument};
  if (!value.isObject() || value.asObject().size() != 4) return std::nullopt;
  const auto capture = decodeRecoveryName(value.find("capture"), captures);
  const auto* revision = value.find("protectedRevision");
  const auto* copy = value.find("copy");
  const auto* preview = value.find("preview");
  if (!capture || !revision || !copy || !preview) return std::nullopt;
  authoring::RecoveryStatus out{*capture, {}, {}, {}};
  if (!revision->isNull()) {
    out.protectedRevision = decodeUInt64(*revision);
    if (!out.protectedRevision || *out.protectedRevision == 0) return std::nullopt;
  }
  if (!copy->isNull()) {
    if (!copy->isObject() || copy->asObject().size() != 4) return std::nullopt;
    const auto* id = copy->find("id");
    const auto guid = id ? decodeEntity(*id) : std::nullopt;
    const auto rev = recoveryNumber(*copy, "revision");
    const auto time = recoveryNumber(*copy, "capturedUnixSeconds");
    const auto* pending = required(*copy, "pending", &Value::isBool);
    if (!guid || !rev || *rev == 0 || !time || *time == 0 || *time > 253402300799ull || !pending) return std::nullopt;
    out.copy = authoring::RecoveryCopy{*guid, *rev, *time, pending->asBool()};
  }
  if (out.protectedRevision && (!out.copy || out.copy->pending)) return std::nullopt;
  if (!preview->isNull()) {
    if (!out.copy || !out.copy->pending || !preview->isObject() || preview->asObject().size() != 6) return std::nullopt;
    const auto source = decodeRecoveryName(preview->find("source"), sources);
    const auto count = recoveryNumber(*preview, "copyNodes");
    const auto* official = preview->find("sourceNodes");
    auto before = recoveryLines(preview->find("sourceLines"));
    auto after = recoveryLines(preview->find("copyLines"));
    const auto* truncated = required(*preview, "truncated", &Value::isBool);
    if (!source || !count || !official || !before || !after || !truncated) return std::nullopt;
    const auto sourceCount = official->isNull() ? std::nullopt : decodeUInt64(*official);
    if ((*source == S::Unreadable) != official->isNull() || (!official->isNull() && !sourceCount)) return std::nullopt;
    out.preview = authoring::RecoveryPreview{*source, *count, sourceCount, std::move(*before), std::move(*after),
                                              truncated->asBool()};
  }
  return out;
}

Value encode(const authoring::RecoveryReceipt& receipt) {
  Value out = Value::object();
  out.set("copyId", encodeEntity(receipt.copyId));
  out.set("document", encode(receipt.document));
  return out;
}

std::optional<authoring::RecoveryReceipt> decodeRecoveryReceipt(const Value& value) {
  if (!value.isObject() || value.asObject().size() != 2) return std::nullopt;
  const auto* id = value.find("copyId");
  const auto* document = value.find("document");
  const auto guid = id ? decodeEntity(*id) : std::nullopt;
  const auto state = document ? decodeDocumentState(*document) : std::nullopt;
  if (!guid || !state || state->provenance != authoring::Provenance::HandAuthored) return std::nullopt;
  return authoring::RecoveryReceipt{*guid, *state};
}

std::optional<authoring::RecoveryError> decodeRecoveryError(const Value& value) {
  using E = authoring::RecoveryError;
  constexpr E errors[]{E::NoDocument, E::Busy, E::Unavailable, E::StaleDocument, E::StaleCopy,
      E::DirtyDocument, E::SourceChanged, E::SourceUnreadable, E::InvalidCopy, E::IoFailed};
  return decodeRecoveryName(&value, errors);
}

Value encode(const authoring::NodeSummary& node) {
  Value out = Value::object();
  out.set("node", encodeEntity(node.node));
  out.set("parent", encodeOptionalEntity(node.parent));
  out.set("name", Value::string(node.name));
  if (node.prefabOrigin) out.set("prefabOrigin", encodeAsset(*node.prefabOrigin));
  if (node.prefabBaseline) out.set("prefabBaseline", Value::string(*node.prefabBaseline));
  return out;
}

std::optional<authoring::NodeSummary> decodeNodeSummary(const Value& value) {
  const auto node = nodeMember(value);
  const auto parent = optionalEntityMember(value, "parent");
  if (!node || !parent) return std::nullopt;
  const Value* name = value.find("name");
  if (name != nullptr && (!name->isString() || !validNodeName(name->asString()))) return std::nullopt;
  const auto* field = value.find("prefabOrigin");
  const auto prefab = field ? decodeAsset(*field) : std::nullopt;
  if (field && (!prefab || *prefab == asset_system::AssetGuid{})) return std::nullopt;
  const auto* baseline = value.find("prefabBaseline");
  if (baseline && (!prefab || !baseline->isString() || !authoring::validPrefabDigest(baseline->asString())))
    return std::nullopt;
  return authoring::NodeSummary{*node, *parent, name == nullptr ? std::string() : name->asString(), prefab,
      baseline ? std::optional<std::string>{baseline->asString()} : std::nullopt};
}

Value encodeAuthoringError(authoring::Error error) { return Value::string(std::string(authoring::toString(error))); }
std::optional<authoring::Error> decodeAuthoringError(const Value& value) {
  return enumeratorNamed(value, kAuthoringErrors);
}
Value encodeOpenError(authoring::OpenError error) { return Value::string(std::string(authoring::toString(error))); }
std::optional<authoring::OpenError> decodeOpenError(const Value& value) { return enumeratorNamed(value, kOpenErrors); }
Value encodeSaveError(authoring::SaveError error) { return Value::string(std::string(authoring::toString(error))); }
std::optional<authoring::SaveError> decodeSaveError(const Value& value) { return enumeratorNamed(value, kSaveErrors); }
Value encode(const authoring::CreatedScene& scene) {
  Value out = Value::object();
  out.set("scene", Value::string(asset_system::toString(scene.scene)));
  out.set("source", Value::string(scene.source));
  return out;
}
std::optional<authoring::CreatedScene> decodeCreatedScene(const Value& value) {
  const auto* scene = value.find("scene");
  const auto* source = value.find("source");
  if (!scene || !scene->isString() || !source || !source->isString()) return std::nullopt;
  const auto guid = asset_system::parseAssetGuid(scene->asString());
  const std::string_view path = source->asString();
  constexpr std::string_view prefix = "scenes/saved/save_", suffix = "/scene.scene.txt";
  if (guid.isErr() || guid.value() == asset_system::AssetGuid{} || asset_system::toString(guid.value()) != scene->asString() ||
      !path.starts_with(prefix) || !path.ends_with(suffix) || path.size() < prefix.size() + suffix.size() ||
      !authoring::validSaveAsName(path.substr(prefix.size(), path.size() - prefix.size() - suffix.size()))) return std::nullopt;
  return authoring::CreatedScene{guid.value(), std::string(path)};
}
Value encodeCreateSceneError(authoring::CreateSceneError error) { return Value::string(std::string(authoring::toString(error))); }
std::optional<authoring::CreateSceneError> decodeCreateSceneError(const Value& value) {
  using E = authoring::CreateSceneError;
  constexpr std::array errors{E::Unavailable, E::InvalidName, E::UnsafeTarget, E::Busy, E::NameConflict,
                              E::IdentityConflict, E::WriteFailed};
  return enumeratorNamed(value, errors);
}
Value encode(const authoring::SavedScene& scene) {
  Value out = Value::object();
  out.set("scene", Value::string(asset_system::toString(scene.scene)));
  out.set("source", Value::string(scene.source));
  out.set("documentRevision", Value::number(scene.documentRevision));
  return out;
}
std::optional<authoring::SavedScene> decodeSavedScene(const Value& value) {
  const auto* scene = value.find("scene");
  const auto* source = value.find("source");
  const auto* revision = value.find("documentRevision");
  if (!scene || !scene->isString() || !source || !source->isString() || !revision) return std::nullopt;
  const auto guid = asset_system::parseAssetGuid(scene->asString());
  const auto number = decodeUInt64(*revision);
  constexpr std::string_view prefix = "scenes/saved/save_", suffix = "/scene.scene.txt";
  const std::string_view path = source->asString();
  if (guid.isErr() || guid.value() == asset_system::AssetGuid{} || asset_system::toString(guid.value()) != scene->asString() ||
      !number || !path.starts_with(prefix) || !path.ends_with(suffix) || path.size() < prefix.size() + suffix.size() ||
      !authoring::validSaveAsName(path.substr(prefix.size(), path.size() - prefix.size() - suffix.size()))) return std::nullopt;
  return authoring::SavedScene{guid.value(), std::string(path), *number};
}
Value encodeSaveAsError(authoring::SaveAsError error) { return Value::string(std::string(authoring::toString(error))); }
Value encode(const authoring::PrefabRegistration& registration) {
  Value out = Value::object();
  out.set("prefab", encodeAsset(registration.prefab));
  out.set("source", Value::string(registration.source));
  out.set("documentRevision", Value::number(registration.documentRevision));
  return out;
}
std::optional<authoring::PrefabRegistration> decodePrefabRegistration(const Value& value) {
  const auto* prefab = value.find("prefab");
  const auto* source = value.find("source");
  const auto* revision = value.find("documentRevision");
  if (!value.isObject() || value.asObject().size() != 3 || !prefab || !source || !source->isString() || !revision)
    return std::nullopt;
  const auto guid = decodeAsset(*prefab);
  const auto number = decodeUInt64(*revision);
  if (!guid || *guid == asset_system::AssetGuid{} || !number) return std::nullopt;
  return authoring::PrefabRegistration{*guid, source->asString(), *number};
}
Value encode(const authoring::PrefabUpdate& update) {
  Value out = Value::object();
  out.set("registration", encode(update.registration));
  out.set("previousRevision", Value::string(update.previousRevision));
  out.set("revision", Value::string(update.revision));
  out.set("changed", Value::boolean(update.changed));
  return out;
}
std::optional<authoring::PrefabUpdate> decodePrefabUpdate(const Value& value) {
  const auto* registration = value.find("registration");
  const auto* previous = value.find("previousRevision");
  const auto* revision = value.find("revision");
  const auto* changed = value.find("changed");
  if (!value.isObject() || value.asObject().size() != 4 || !registration ||
      !previous || !previous->isString() || !authoring::validPrefabDigest(previous->asString()) ||
      !revision || !revision->isString() || !authoring::validPrefabDigest(revision->asString()) ||
      !changed || !changed->isBool() || changed->asBool() != (previous->asString() != revision->asString()))
    return std::nullopt;
  const auto parsed = decodePrefabRegistration(*registration);
  if (!parsed) return std::nullopt;
  return authoring::PrefabUpdate{*parsed, previous->asString(), revision->asString(), changed->asBool()};
}
Value encode(const authoring::PrefabSubtree& subtree) {
  Value slots = Value::array();
  for (auto slot : subtree.slots) slots.push(Value::number(slot));
  Value out = Value::object();
  out.set("source", Value::string(subtree.source));
  out.set("parent", subtree.parent ? encodeEntity(*subtree.parent) : Value());
  out.set("slots", std::move(slots));
  out.set("order", Value::string(subtree.order));
  return out;
}
std::optional<authoring::PrefabSubtree> decodePrefabSubtree(const Value& value) {
  const auto* source = value.find("source");
  const auto parent = optionalEntityMember(value, "parent");
  const auto* slots = value.find("slots");
  const auto* order = value.find("order");
  if (!value.isObject() || value.asObject().size() != 4 || !source || !source->isString() ||
      source->asString().size() > 64 * 1024 || !parent || !slots || !slots->isArray() ||
      slots->asArray().size() > authoring::kMaxGuardedDuplicateNodes || !order || !order->isString() ||
      !authoring::validPrefabDigest(order->asString()) ||
      source->asString().empty() != slots->asArray().empty()) return std::nullopt;
  authoring::PrefabSubtree result{source->asString(), *parent, {}, order->asString()};
  for (const auto& slot : slots->asArray()) {
    const auto n = decodeUInt64(slot);
    if (!n || (!result.slots.empty() && result.slots.back() >= *n)) return std::nullopt;
    result.slots.push_back(*n);
  }
  return result;
}
Value encode(const authoring::PrefabEdit& edit) {
  Value out = Value::object();
  out.set("document", encode(edit.document));
  out.set("before", encode(edit.before));
  out.set("after", encode(edit.after));
  out.set("changed", Value::boolean(edit.changed));
  out.set("affectsProjection", Value::boolean(edit.affectsProjection));
  return out;
}
std::optional<authoring::PrefabEdit> decodePrefabEdit(const Value& value) {
  const auto* document = value.find("document");
  const auto* before = value.find("before");
  const auto* after = value.find("after");
  const auto* changed = value.find("changed");
  const auto* projection = value.find("affectsProjection");
  if (!value.isObject() || value.asObject().size() != 5 || !document || !before || !after ||
      !changed || !changed->isBool() || !projection || !projection->isBool()) return std::nullopt;
  auto token = decodeDocumentToken(*document);
  auto a = decodePrefabSubtree(*before);
  auto b = decodePrefabSubtree(*after);
  if (!token || !a || !b || changed->asBool() != (*a != *b) ||
      (!changed->asBool() && projection->asBool())) return std::nullopt;
  return authoring::PrefabEdit{*token, std::move(*a), std::move(*b), changed->asBool(), projection->asBool()};
}
std::optional<authoring::PrefabEditError> decodePrefabEditError(const Value& value) {
  using E = authoring::PrefabEditError;
  constexpr std::array values{E::Unsupported, E::NoDocument, E::StaleDocument, E::StaleSource, E::InvalidInstance,
                              E::LocalConflict, E::BaselineUnavailable, E::ReplayConflict};
  return enumeratorNamed(value, values);
}
std::optional<authoring::SaveAsError> decodeSaveAsError(const Value& value) {
  using E = authoring::SaveAsError;
  constexpr std::array errors{E::Unavailable, E::InvalidName, E::NoDocument, E::ImportedSceneNotSavable, E::UnsafeTarget,
                              E::Busy, E::NameConflict, E::IdentityConflict, E::WriteFailed, E::StaleDocument,
                              E::UnsupportedSubtree, E::StaleSource, E::UnknownOutcome};
  return enumeratorNamed(value, errors);
}
Value encodeApplyError(authoring::ApplyError error) { return Value::string(std::string(authoring::toString(error))); }
std::optional<authoring::ApplyError> decodeApplyError(const Value& value) {
  return enumeratorNamed(value, kApplyErrors);
}

Value encode(const authoring::ApplyReceipt& receipt) {
  Value out = Value::object();
  out.set("id", Value::string(authoring::toString(receipt.id)));
  out.set("documentRevision", Value::number(receipt.documentRevision));
  return out;
}
std::optional<authoring::ApplyReceipt> decodeApplyReceipt(const Value& value) {
  const auto* id = value.find("id"); const auto* revision = value.find("documentRevision");
  if (!id || !id->isString() || !revision) return std::nullopt;
  auto parsed = authoring::parseApplyId(id->asString()); auto number = decodeUInt64(*revision);
  if (parsed.isErr() || !number || *number == 0) return std::nullopt;
  return authoring::ApplyReceipt{parsed.value(), *number};
}
Value encode(const authoring::ApplyRecord& record) {
  Value out = Value::object(); out.set("receipt", encode(record.receipt));
  out.set("state", Value::string(std::string(authoring::toString(record.state))));
  if (record.generation) out.set("generation", Value::number(*record.generation));
  if (record.error) out.set("error", Value::string(std::string(authoring::toString(*record.error))));
  if (record.environmentDetail) {
    auto detail = Value::object();
    detail.set("requested", encodeEnvironmentChoice(record.environmentDetail->requested));
    detail.set("reason", Value::string(std::string(authoring::toString(record.environmentDetail->failure))));
    out.set("environmentDetail", std::move(detail));
  }
  if (record.supersededBy) out.set("supersededBy", Value::string(authoring::toString(*record.supersededBy)));
  return out;
}
std::optional<authoring::ApplyRecord> decodeApplyRecord(const Value& value) {
  const auto* receipt = value.find("receipt"); const auto* state = value.find("state");
  if (!receipt || !state) return std::nullopt;
  auto decoded = decodeApplyReceipt(*receipt);
  auto named = enumeratorNamed(*state, std::array{authoring::ApplyState::Pending, authoring::ApplyState::Applied,
      authoring::ApplyState::Failed, authoring::ApplyState::Superseded});
  if (!decoded || !named) return std::nullopt;
  authoring::ApplyRecord out{*decoded, *named, {}, {}, {}};
  const auto* gen = value.find("generation"); const auto* error = value.find("error"); const auto* by = value.find("supersededBy");
  if ((*named != authoring::ApplyState::Applied && gen) || (*named != authoring::ApplyState::Failed && error) ||
      (*named != authoring::ApplyState::Superseded && by)) return std::nullopt;
  if (*named == authoring::ApplyState::Applied) {
    out.generation = gen ? decodeUInt64(*gen) : std::nullopt;
    if (!out.generation || *out.generation == 0) return std::nullopt;
  } else if (*named == authoring::ApplyState::Failed) {
    if (!error) return std::nullopt;
    out.error = enumeratorNamed(*error, std::array{authoring::ReloadError::ScenePreparationFailed,
        authoring::ReloadError::RenderPreparationFailed, authoring::ReloadError::RuntimeStopped});
    if (!out.error) return std::nullopt;
  } else if (*named == authoring::ApplyState::Superseded) {
    if (!by || !by->isString()) return std::nullopt;
    const auto id = authoring::parseApplyId(by->asString());
    if (id.isErr() || id.value() == out.receipt.id) return std::nullopt;
    out.supersededBy = id.value();
  }
  if (const auto* detail = value.find("environmentDetail")) {
    const auto* requested = detail->find("requested");
    const auto* reason = detail->find("reason");
    const auto choice = requested ? decodeEnvironmentChoice(*requested) : std::nullopt;
    const auto failure = reason ? enumeratorNamed(*reason, std::array{authoring::SceneEnvironmentFailure::Unavailable,
        authoring::SceneEnvironmentFailure::BuildOpenRequired, authoring::SceneEnvironmentFailure::PreparationFailed})
        : std::nullopt;
    if (*named != authoring::ApplyState::Failed || !detail->isObject() || detail->asObject().size() != 2 ||
        !choice || !failure) return std::nullopt;
    out.environmentDetail = authoring::SceneEnvironmentApplyDetail{*choice, *failure};
  }
  return out;
}
Value encode(const authoring::ApplySnapshot& snapshot) {
  Value out = Value::object();
  out.set("currentDocumentRevision", snapshot.currentDocumentRevision ? Value::number(*snapshot.currentDocumentRevision) : Value());
  out.set("request", snapshot.request ? encode(*snapshot.request) : Value());
  Value projection;
  if (snapshot.projection) {
    projection = Value::object(); projection.set("receipt", encode(snapshot.projection->receipt));
    projection.set("generation", Value::number(snapshot.projection->generation));
  }
  out.set("projection", std::move(projection)); return out;
}
std::optional<authoring::ApplySnapshot> decodeApplySnapshot(const Value& value) {
  const auto* rev = value.find("currentDocumentRevision"); const auto* request = value.find("request");
  const auto* projection = value.find("projection");
  if (!rev || !request || !projection) return std::nullopt;
  authoring::ApplySnapshot out;
  if (!rev->isNull()) { out.currentDocumentRevision = decodeUInt64(*rev); if (!out.currentDocumentRevision || *out.currentDocumentRevision == 0) return std::nullopt; }
  if (!request->isNull()) { out.request = decodeApplyRecord(*request); if (!out.request) return std::nullopt; }
  if (!projection->isNull()) {
    const auto* receipt = projection->find("receipt"); const auto* gen = projection->find("generation");
    auto decoded = receipt ? decodeApplyReceipt(*receipt) : std::nullopt; auto number = gen ? decodeUInt64(*gen) : std::nullopt;
    if (!decoded || !number || *number == 0) return std::nullopt;
    out.projection = authoring::ApplyProjection{*decoded, *number};
  }
  if ((!out.currentDocumentRevision && (out.request || out.projection)) || (!out.request && out.projection)) return std::nullopt;
  if (out.request && out.request->receipt.documentRevision > *out.currentDocumentRevision) return std::nullopt;
  if (out.projection && out.projection->receipt.documentRevision > *out.currentDocumentRevision) return std::nullopt;
  if (out.request && out.projection && out.request->receipt.id == out.projection->receipt.id &&
      (out.request->state != authoring::ApplyState::Applied || out.request->receipt != out.projection->receipt ||
       out.request->generation != out.projection->generation)) return std::nullopt;
  return out;
}
Value encodeApplyLookupError(authoring::ApplyLookupError error) { return Value::string(std::string(authoring::toString(error))); }
std::optional<authoring::ApplyLookupError> decodeApplyLookupError(const Value& value) {
  return enumeratorNamed(value, std::array{authoring::ApplyLookupError::UnknownApply});
}

}  // namespace atlantis::remote::codec
