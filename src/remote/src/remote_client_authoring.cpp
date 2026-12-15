#include "remote_client_detail.h"

#include <algorithm>
#include <cstdint>
#include <type_traits>
#include <utility>

namespace atlantis::remote {

namespace json = connection::json;
namespace access = atlantis::world::access;
using atlantis::asset_system::AssetGuid;
using atlantis::asset_system::EntityGuid;
using detail::decodeInBand;
using detail::decodeTypeIds;
using json::Value;

namespace {

namespace ac = atlantis::connection::authoring;

class RemoteAuthoring final : public atlantis::connection::AuthoringConnection {
 public:
  explicit RemoteAuthoring(RemoteSession::State& state) : state_(&state) {}

  std::optional<ac::DocumentInfo> document() const override {
    const auto result = state_->call("authoring.document");
    if (!result) return failed(std::optional<ac::DocumentInfo>{});
    if (result->isNull()) return std::nullopt;
    auto document = codec::decodeDocumentInfo(*result);
    if (!document) return failed(std::optional<ac::DocumentInfo>{});
    return document;
  }
  atlantis::Result<std::vector<ac::NodeSummary>, ac::Error> listNodes() const override {
    using ResultT = atlantis::Result<std::vector<ac::NodeSummary>, ac::Error>;
    return inBand<std::vector<ac::NodeSummary>>(
        state_->call("authoring.listNodes"),
        [](const Value& v) -> std::optional<std::vector<ac::NodeSummary>> {
          if (!v.isArray()) return std::nullopt;
          std::vector<ac::NodeSummary> out;
          for (const Value& item : v.asArray()) {
            auto node = codec::decodeNodeSummary(item);
            if (!node) return std::nullopt;
            out.push_back(*node);
          }
          return out;
        },
        ResultT::Err(ac::Error::NoDocument));
  }
  atlantis::Result<std::vector<schema::TypeId>, ac::Error> listComponents(const EntityGuid& node) const override {
    using ResultT = atlantis::Result<std::vector<schema::TypeId>, ac::Error>;
    Value params = Value::object();
    params.set("node", codec::encodeEntity(node));
    return inBand<std::vector<schema::TypeId>>(state_->call("authoring.listComponents", std::move(params)),
                                               &decodeTypeIds, ResultT::Err(ac::Error::UnknownNode));
  }
  atlantis::Result<access::PropertyValue, ac::Error> getProperty(const ac::PropertyAddress& address) const override {
    using ResultT = atlantis::Result<access::PropertyValue, ac::Error>;
    Value params = Value::object();
    params.set("address", codec::encode(address));
    return inBand<access::PropertyValue>(state_->call("authoring.getProperty", std::move(params)),
                                         &codec::decodePropertyValue, ResultT::Err(ac::Error::UnknownNode));
  }
  atlantis::Result<std::optional<EntityGuid>, ac::Error> activeCamera() const override {
    using ResultT = atlantis::Result<std::optional<EntityGuid>, ac::Error>;
    return inBand<std::optional<EntityGuid>>(
        state_->call("authoring.activeCamera"),
        [](const Value& v) -> std::optional<std::optional<EntityGuid>> {
          if (v.isNull()) return std::optional<EntityGuid>{};
          const auto camera = codec::decodeEntity(v);
          if (!camera) return std::nullopt;
          return std::optional<EntityGuid>{*camera};
        },
        ResultT::Err(ac::Error::NoDocument));
  }
  std::span<const schema::TypeDescriptor> schema() const override {
    if (!state_->authoringSchemaFetched) {
      state_->authoringSchemaFetched = true;
      const auto result = state_->call("authoring.schema");
      if (!result || !state_->authoringSchema.decode(*result)) state_->fail(RemoteError::ProtocolError);
    }
    return state_->authoringSchema.types();
  }

  access::CommandTicket submit(ac::Command command) override {
    if (std::holds_alternative<ac::SetSceneSkyBackground>(command) ||
        std::holds_alternative<ac::SwapAdjacentSiblings>(command) || std::holds_alternative<ac::MoveSiblingRelative>(command) ||
        std::holds_alternative<ac::RequireDocumentRevision>(command) ||
        std::holds_alternative<ac::RequireTransformBatchRevision>(command) ||
        std::holds_alternative<ac::RequireDuplicateBatchRevision>(command) ||
        std::holds_alternative<ac::RequireNameBatchDocument>(command) ||
        std::holds_alternative<ac::RequireRenderLookDocument>(command))
      return submitTransaction({std::move(command)}).first;
    Value params = Value::object();
    params.set("command", codec::encode(command));
    const auto result = state_->call("authoring.submit", std::move(params));
    const auto ticket = result ? codec::decodeUInt64(*result) : std::nullopt;
    if (!ticket) return failed(access::CommandTicket{});
    return access::CommandTicket{*ticket};
  }
  access::TransactionTicket submitTransaction(std::vector<ac::Command> commands) override {
    if (std::ranges::any_of(commands, [](const auto& c) { return std::holds_alternative<ac::SetSceneSkyBackground>(c); })) {
      if (commands.size() != 1) return {};
      const auto reply = state_->call("control.status");
      const auto status = reply ? codec::decodeStatus(*reply) : std::nullopt;
      if (!status || !status->sceneBlackSkyBackground) return {};
    }
    const bool property = std::ranges::any_of(commands, [](const ac::Command& command) {
      return std::holds_alternative<ac::RequireDocumentRevision>(command);
    });
    const bool transform = std::ranges::any_of(commands, [](const ac::Command& command) {
      return std::holds_alternative<ac::RequireTransformBatchRevision>(command);
    });
    const bool duplicate = std::ranges::any_of(commands, [](const ac::Command& command) {
      return std::holds_alternative<ac::RequireDuplicateBatchRevision>(command);
    });
    const bool names = std::ranges::any_of(commands, [](const ac::Command& command) {
      return std::holds_alternative<ac::RequireNameBatchDocument>(command);
    });
    const bool looks = std::ranges::any_of(commands, [](const ac::Command& command) {
      return std::holds_alternative<ac::RequireRenderLookDocument>(command);
    });
    if (property || transform || duplicate || names || looks) {
      const auto info = document();
      if (!info || (property && !info->supportsGuardedPropertyTransactions) ||
          (transform && !info->supportsGuardedTransformTransactions) ||
          (duplicate && !info->supportsGuardedDuplicateTransactions) ||
          (names && !info->supportsGuardedNameTransactions) ||
          (looks && !info->supportsGuardedRenderLookTransactions)) return {};
    }
    if (std::any_of(commands.begin(), commands.end(), [](const ac::Command& command) {
          return std::holds_alternative<ac::MoveSiblingRelative>(command);
        }) && !supportsSiblingMove())
      return {};
    if (std::any_of(commands.begin(), commands.end(), [](const ac::Command& command) {
          return std::holds_alternative<ac::SwapAdjacentSiblings>(command);
        }) && !supportsSiblingOrder())
      return {};
    Value list = Value::array();
    for (const ac::Command& command : commands) list.push(codec::encode(command));
    Value params = Value::object();
    params.set("commands", std::move(list));
    const auto result = state_->call("authoring.submitTransaction", std::move(params));
    const auto ticket = result ? codec::decodeTransactionTicket(*result) : std::nullopt;
    if (!ticket) return failed(access::TransactionTicket{});
    return *ticket;
  }

  bool supportsSiblingOrder() override {
    return probeSiblingOrder() >= 1;
  }

  bool supportsSiblingMove() override {
    return probeSiblingOrder() == 2;
  }

  atlantis::connection::SubscriptionId subscribe(ac::EventFilter filter) override {
    using Id = atlantis::connection::SubscriptionId;
    constexpr std::array kinds{ac::EventKindSet::legacy(), ac::EventKindSet::all(), ac::EventKindSet::withSiblingMove()};
    const int requested = filter.node || filter.component ? 0 :
        filter.kinds == kinds[2] ? 2 : filter.kinds == kinds[1] ? 1 : 0;
    if (requested == 0 || siblingOrderTier_) {
      if (requested != 0) filter.kinds = kinds[std::min(requested, *siblingOrderTier_)];
      Value params = Value::object();
      params.set("filter", codec::encode(filter));
      const auto result = state_->call("authoring.subscribe", std::move(params));
      const auto id = result ? codec::decodeUInt64(*result) : std::nullopt;
      return id && *id != 0 ? Id{*id} : failed(Id{});
    }

    for (int tier = requested; tier >= 0; --tier) {
      filter.kinds = kinds[tier];
      Value params = Value::object();
      params.set("filter", codec::encode(filter));
      const auto envelope = state_->awaitResponse(state_->send("authoring.subscribe", std::move(params)));
      if (!envelope) break;
      const auto* result = envelope->find("result");
      const auto* error = envelope->find("error");
      if (result && !error) {
        if (const auto id = codec::decodeUInt64(*result); id && *id != 0) {
          // An explicit 0104 subscription does not establish whether 0105 is supported.
          if (requested == 2 || tier == 0) siblingOrderTier_ = tier;
          return Id{*id};
        }
        break;
      }
      if (tier == 0 || result || !error || !error->isObject() || error->asObject().size() != 2) break;
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (!code || !code->isString() || code->asString() != "BadRequest" ||
          !message || !message->isString() || message->asString() != "malformed or missing filter") break;
    }
    return failed(Id{});
  }
  atlantis::Result<std::monostate, atlantis::connection::ConnectionError> unsubscribe(
      atlantis::connection::SubscriptionId subscription) override {
    using ResultT = atlantis::Result<std::monostate, atlantis::connection::ConnectionError>;
    const auto result = state_->call("authoring.unsubscribe", subscriptionParams(subscription));
    const auto decoded = result ? decodeInBand<std::monostate, atlantis::connection::ConnectionError>(
                                      *result,
                                      [](const Value& v) -> std::optional<std::monostate> {
                                        if (!v.isNull()) return std::nullopt;
                                        return std::monostate{};
                                      },
                                      &codec::decodeConnectionError)
                                : std::nullopt;
    if (!decoded) return failed(ResultT::Err(atlantis::connection::ConnectionError::UnknownSubscription));
    return *decoded;
  }
  atlantis::Result<std::vector<ac::Event>, atlantis::connection::ConnectionError> drainEvents(
      atlantis::connection::SubscriptionId subscription) override {
    using ResultT = atlantis::Result<std::vector<ac::Event>, atlantis::connection::ConnectionError>;
    const auto result = state_->call("authoring.drainEvents", subscriptionParams(subscription));
    const auto decoded = result ? decodeInBand<std::vector<ac::Event>, atlantis::connection::ConnectionError>(
                                      *result,
                                      [](const Value& v) -> std::optional<std::vector<ac::Event>> {
                                        if (!v.isArray()) return std::nullopt;
                                        std::vector<ac::Event> events;
                                        for (const Value& item : v.asArray()) {
                                          auto event = codec::decodeAuthoringEvent(item);
                                          if (!event) return std::nullopt;
                                          events.push_back(std::move(*event));
                                        }
                                        return events;
                                      },
                                      &codec::decodeConnectionError)
                                : std::nullopt;
    if (!decoded) return failed(ResultT::Err(atlantis::connection::ConnectionError::UnknownSubscription));
    return *decoded;
  }
  std::vector<ac::CommandFailure> drainFailures() override {
    const auto result = state_->call("authoring.drainFailures");
    std::vector<ac::CommandFailure> out;
    if (!result || !result->isArray()) return failed(out);
    for (const Value& item : result->asArray()) {
      const auto failure = codec::decodeAuthoringFailure(item);
      if (!failure) return failed(std::vector<ac::CommandFailure>{});
      out.push_back(*failure);
    }
    return out;
  }

  atlantis::Result<std::monostate, ac::OpenError> open() override {
    using ResultT = atlantis::Result<std::monostate, ac::OpenError>;
    return sessionCall<ac::OpenError>("authoring.open", &codec::decodeOpenError,
                                      ResultT::Err(ac::OpenError::SourceUnreadable));
  }
  atlantis::Result<std::monostate, ac::ApplyError> apply() override {
    using ResultT = atlantis::Result<std::monostate, ac::ApplyError>;
    return sessionCall<ac::ApplyError>("authoring.apply", &codec::decodeApplyError,
                                       ResultT::Err(ac::ApplyError::NoDocument));
  }
  Result<ac::ApplyReceipt, ac::ApplyError> applyTracked() override {
    const auto result = state_->call("authoring.applyTracked");
    const auto decoded = result ? decodeInBand<ac::ApplyReceipt, ac::ApplyError>(*result,
        &codec::decodeApplyReceipt, &codec::decodeApplyError) : std::nullopt;
    if (!decoded) return failed(Result<ac::ApplyReceipt, ac::ApplyError>::Err(ac::ApplyError::ReloadRefused));
    return *decoded;
  }
  Result<ac::ApplySnapshot, ac::ApplyLookupError> applyStatus(std::optional<ac::ApplyId> id) const override {
    Value params = Value::object(); if (id) params.set("id", Value::string(ac::toString(*id)));
    const auto result = state_->call("authoring.applyStatus", std::move(params));
    const auto decoded = result ? decodeInBand<ac::ApplySnapshot, ac::ApplyLookupError>(*result,
        &codec::decodeApplySnapshot, &codec::decodeApplyLookupError) : std::nullopt;
    if (!decoded) return failed(Result<ac::ApplySnapshot, ac::ApplyLookupError>::Err(ac::ApplyLookupError::UnknownApply));
    if (decoded->isOk() && id && (!decoded->value().request || decoded->value().request->receipt.id != *id))
      return failed(Result<ac::ApplySnapshot, ac::ApplyLookupError>::Err(ac::ApplyLookupError::UnknownApply));
    return *decoded;
  }
  atlantis::Result<std::monostate, ac::SaveError> save() override {
    using ResultT = atlantis::Result<std::monostate, ac::SaveError>;
    return sessionCall<ac::SaveError>("authoring.save", &codec::decodeSaveError,
                                      ResultT::Err(ac::SaveError::NoDocument));
  }
  Result<std::optional<ac::DocumentState>, ac::DocumentFailure> documentState() const override {
    return readDocumentState({});
  }
  Result<std::optional<ac::DocumentState>, ac::DocumentFailure> documentStateWithEnvironment() const override {
    return readDocumentState("withEnvironment");
  }
  Result<std::optional<ac::DocumentState>, ac::DocumentFailure> documentStateWithSkyBackground() const override {
    return readDocumentState("withSkyBackground");
  }
  Result<std::optional<ac::DocumentState>, ac::DocumentFailure> documentStateWithSourceFingerprint() const override {
    return readDocumentState("withSourceFingerprint");
  }
  Result<std::optional<ac::DocumentState>, ac::DocumentFailure> readDocumentState(std::string_view option) const {
    using R = Result<std::optional<ac::DocumentState>, ac::DocumentFailure>;
    auto params = Value::object();
    if (!option.empty()) params.set(std::string(option), Value::boolean(true));
    const auto response = documentCall("authoring.documentState", std::move(params), false);
    if (response.isErr()) return R::Err(response.error());
    const auto* ok = response.value().find("ok");
    if (ok && ok->isNull()) return R::Ok(std::nullopt);
    if (ok) if (auto view = codec::decodeDocumentState(*ok, option == "withSourceFingerprint");
                view && (option == "withEnvironment") == view->environment.has_value() &&
                (option == "withSkyBackground") == view->blackSkyBackground.has_value())
      return R::Ok(std::move(view));
    return failed(R::Err({ac::DocumentError::ProtocolFailure}));
  }
  Result<ac::DocumentState, ac::DocumentFailure> saveIfCurrent(const ac::DocumentToken& token) override {
    return mutateDocument(token, true);
  }
  Result<ac::DocumentState, ac::DocumentFailure> reopenIfCurrent(std::optional<ac::DocumentToken> token) override {
    return mutateDocument(token, false);
  }
  Result<ac::RecoveryStatus, ac::RecoveryFailure> recoveryStatus(
      std::optional<ac::EntityGuid> id) const override {
    using R = Result<ac::RecoveryStatus, ac::RecoveryFailure>;
    using E = ac::RecoveryError;
    if (id && *id == ac::EntityGuid{}) return R::Err({E::InvalidRequest});
    Value params = Value::object();
    if (id) params.set("copyId", codec::encodeEntity(*id));
    const auto response = documentCall("authoring.recoveryStatus", std::move(params), false);
    if (response.isErr()) return R::Err(recoveryFailure(response.error()));
    if (const auto* err = response.value().find("err"))
      if (const auto error = codec::decodeRecoveryError(*err)) return R::Err({*error});
    if (const auto* ok = response.value().find("ok")) {
      auto view = codec::decodeRecoveryStatus(*ok);
      if (view && ((!id && !view->preview) || (id && view->preview && view->copy && view->copy->id == id)))
        return R::Ok(std::move(*view));
    }
    return failed(R::Err({E::ProtocolFailure}));
  }

  Result<ac::RecoveryReceipt, ac::RecoveryFailure> restoreRecovery(
      const ac::DocumentToken& token, const ac::EntityGuid& id) override { return resolveRecovery(token, id, true); }

  Result<ac::RecoveryReceipt, ac::RecoveryFailure> discardRecovery(
      const ac::DocumentToken& token, const ac::EntityGuid& id) override { return resolveRecovery(token, id, false); }

  Result<ac::SavedScene, ac::SaveAsError> saveAs(std::string_view name) override {
    using E = ac::SaveAsError;
    using R = Result<ac::SavedScene, E>;
    if (!ac::validSaveAsName(name)) return R::Err(E::InvalidName);
    Value params = Value::object();
    params.set("name", Value::string(std::string(name)));
    const auto envelope = state_->awaitResponse(state_->send("authoring.saveAs", std::move(params)));
    if (envelope) {
      const auto* result = envelope->find("result");
      const auto* error = envelope->find("error");
      if (result && !error && (result->find("ok") != nullptr) != (result->find("err") != nullptr)) {
        const auto decoded = decodeInBand<ac::SavedScene, E>(*result, &codec::decodeSavedScene, &codec::decodeSaveAsError);
        if (decoded && (!decoded->isOk() || decoded->value().source == ac::saveAsSource(name))) return *decoded;
      } else if (error && !result) {
        const auto* code = error->find("code");
        const auto* message = error->find("message");
        if (code && code->isString() && code->asString() == "BadRequest" && message && message->isString() &&
            message->asString() == "unknown method authoring.saveAs") return R::Err(E::Unsupported);
      }
    }
    return failed(R::Err(E::UnknownOutcome));
  }

  ac::PrefabUpdateResult updatePrefab(const AssetGuid& prefab, std::string_view revision,
      const EntityGuid& node, const ac::DocumentToken& token) override {
    using R = ac::PrefabUpdateResult;
    using E = ac::SaveAsError;
    if (prefab == AssetGuid{} || node == EntityGuid{} || !ac::validPrefabDigest(revision)) return R::Err(E::StaleSource);
    Value params = prefabParams(node, token);
    params.set("prefab", codec::encodeAsset(prefab));
    params.set("revision", Value::string(std::string(revision)));
    const auto id = state_->send("authoring.updatePrefab", std::move(params));
    const auto envelope = state_->awaitResponse(id);
    if (envelope) {
      if (const auto* result = envelope->find("result"); result && !envelope->find("error") &&
          result->isObject() && result->asObject().size() == 1) {
        auto decoded = decodeInBand<ac::PrefabUpdate, E>(*result, &codec::decodePrefabUpdate, &codec::decodeSaveAsError);
        if (decoded && (decoded->isErr() || (decoded->value().registration.prefab == prefab &&
            decoded->value().registration.documentRevision == token.documentRevision &&
            validPrefabPath(decoded->value().registration.source) && decoded->value().previousRevision == revision)))
          return *decoded;
      }
      if (prefabCallError(*envelope, "authoring.updatePrefab") == ac::PrefabEditError::Unsupported)
        return R::Err(E::Unsupported);
      if (prefabCallError(*envelope, "authoring.updatePrefab") == ac::PrefabEditError::NoDocument)
        return R::Err(E::NoDocument);
    }
    return failed(R::Err(id == 0 ? E::Unavailable : E::UnknownOutcome));
  }

  ac::PrefabEditResult syncPrefab(const EntityGuid& root, std::string_view revision, const ac::DocumentToken& token,
                                  std::optional<AssetGuid> instantiate) override {
    using E = ac::PrefabEditError;
    if (root == EntityGuid{} || !ac::validPrefabDigest(revision)) return ac::PrefabEditResult::Err(E::InvalidInstance);
    Value params = prefabParams(root, token);
    params.set("revision", Value::string(std::string(revision)));
    if (instantiate) params.set("prefab", codec::encodeAsset(*instantiate));
    return prefabEdit("authoring.syncPrefab", std::move(params), token);
  }

  ac::PrefabEditResult replayPrefab(const EntityGuid& root, const ac::PrefabSubtree& before,
      const ac::PrefabSubtree& after, const ac::DocumentToken& token) override {
    Value params = prefabParams(root, token);
    params.set("before", codec::encode(before));
    params.set("after", codec::encode(after));
    auto result = prefabEdit("authoring.replayPrefab", std::move(params), token);
    if (result.isOk() && (result.value().before != before || result.value().after != after))
      return failed(ac::PrefabEditResult::Err(ac::PrefabEditError::UnknownOutcome));
    return result;
  }

  Result<ac::PrefabRegistration, ac::SaveAsError> createPrefab(
      std::string_view name, const ac::EntityGuid& node, const ac::DocumentToken& token) override {
    using E = ac::SaveAsError;
    using R = Result<ac::PrefabRegistration, E>;
    if (!ac::validSaveAsName(name)) return R::Err(E::InvalidName);
    Value params = Value::object();
    params.set("name", Value::string(std::string(name)));
    params.set("node", codec::encodeEntity(node));
    params.set("expected", codec::encode(token));
    const auto id = state_->send("authoring.createPrefab", std::move(params));
    const auto envelope = state_->awaitResponse(id);
    if (envelope) {
      const auto* result = envelope->find("result");
      const auto* error = envelope->find("error");
      if (result && !error && result->isObject() && result->asObject().size() == 1) {
        const auto decoded = decodeInBand<ac::PrefabRegistration, E>(
            *result, &codec::decodePrefabRegistration, &codec::decodeSaveAsError);
        if (decoded && (decoded->isErr() || (decoded->value().source == ac::prefabSource(name) &&
                                            decoded->value().documentRevision == token.documentRevision))) return *decoded;
      } else if (error && !result) {
        const auto* code = error->find("code");
        const auto* message = error->find("message");
        if (code && code->isString() && code->asString() == "NoAuthoring") return R::Err(E::NoDocument);
        if (code && code->isString() && code->asString() == "BadRequest" && message && message->isString() &&
            message->asString() == "unknown method authoring.createPrefab") return R::Err(E::Unsupported);
      }
    }
    return failed(R::Err(id == 0 ? E::Unavailable : E::UnknownOutcome));
  }

  Result<ac::CreatedScene, ac::CreateSceneError> createScene(std::string_view name) override {
    using E = ac::CreateSceneError;
    using R = Result<ac::CreatedScene, E>;
    if (!ac::validSaveAsName(name)) return R::Err(E::InvalidName);
    Value params = Value::object();
    params.set("name", Value::string(std::string(name)));
    const auto envelope = state_->awaitResponse(state_->send("authoring.createScene", std::move(params)));
    if (envelope) {
      const auto* result = envelope->find("result");
      const auto* error = envelope->find("error");
      if (result && !error && (result->find("ok") != nullptr) != (result->find("err") != nullptr)) {
        const auto decoded = decodeInBand<ac::CreatedScene, E>(*result, &codec::decodeCreatedScene, &codec::decodeCreateSceneError);
        if (decoded && (!decoded->isOk() || decoded->value().source == ac::saveAsSource(name))) return *decoded;
      } else if (error && !result) {
        const auto* code = error->find("code");
        const auto* message = error->find("message");
        if (code && code->isString() && code->asString() == "BadRequest" && message && message->isString() &&
            message->asString() == "unknown method authoring.createScene") return R::Err(E::Unsupported);
        if (code && code->isString() && code->asString() == "NoAuthoring") return R::Err(E::NoAuthoring);
      }
    }
    return failed(R::Err(E::UnknownOutcome));
  }

 private:
  Result<Value, ac::DocumentFailure> documentCall(std::string_view method, Value params, bool mutation) const {
    using R = Result<Value, ac::DocumentFailure>;
    using E = ac::DocumentError;
    const bool fingerprint = method == "authoring.documentState" && params.find("withSourceFingerprint");
    const auto id = state_->send(method, std::move(params));
    const auto reply = state_->awaitResponse(id);
    if (!reply) return R::Err({state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure,
                                mutation && id != 0});
    const auto* result = reply->find("result");
    const auto* error = reply->find("error");
    if (result && !error && result->isObject() && result->asObject().size() == 1 &&
        ((result->find("ok") != nullptr) != (result->find("err") != nullptr))) return R::Ok(*result);
    if (error && !result) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString()) {
        if (code->asString() == "NoAuthoring") return R::Err({E::NoAuthoring});
        if (code->asString() == "BadRequest" && message && message->isString()) {
          if (message->asString() == "unknown method " + std::string(method) ||
              (fingerprint &&
               (message->asString() == "malformed or missing expected empty parameters" ||
                message->asString() == "malformed or missing expected empty parameters or withEnvironment")))
            return R::Err({E::Unsupported});
          return R::Err({E::InvalidRequest});
        }
      }
    }
    return failed(R::Err({E::ProtocolFailure, mutation}));
  }

  static ac::RecoveryFailure recoveryFailure(const ac::DocumentFailure& failure) {
    using E = ac::RecoveryError;
    using D = ac::DocumentError;
    switch (failure.error) {
      case D::Unsupported: return {E::Unsupported};
      case D::NoAuthoring: return {E::NoAuthoring};
      case D::InvalidRequest: return {E::InvalidRequest};
      case D::TransportFailure: return {E::TransportFailure, failure.outcomeUnknown};
      default: return {E::ProtocolFailure, failure.outcomeUnknown};
    }
  }

  Result<ac::RecoveryReceipt, ac::RecoveryFailure> resolveRecovery(
      const ac::DocumentToken& token, const ac::EntityGuid& id, bool restoring) {
    using R = Result<ac::RecoveryReceipt, ac::RecoveryFailure>;
    using E = ac::RecoveryError;
    if (id == ac::EntityGuid{} || token.documentId == ac::EntityGuid{} || token.documentRevision == 0)
      return R::Err({E::InvalidRequest});
    Value params = Value::object();
    params.set("expected", codec::encode(token));
    params.set("copyId", codec::encodeEntity(id));
    const auto response = documentCall(restoring ? "authoring.restoreRecovery" : "authoring.discardRecovery",
                                       std::move(params), true);
    if (response.isErr()) return R::Err(recoveryFailure(response.error()));
    if (const auto* err = response.value().find("err"))
      if (const auto error = codec::decodeRecoveryError(*err)) return R::Err({*error});
    if (const auto* ok = response.value().find("ok")) {
      const auto receipt = codec::decodeRecoveryReceipt(*ok);
      if (receipt && receipt->copyId == id) {
        const auto& doc = receipt->document;
        if (restoring ? doc.dirty && doc.token.documentId != token.documentId &&
                          doc.token.documentRevision > token.documentRevision &&
                          doc.token.documentRevision - token.documentRevision == 1
                      : doc.token == token) return R::Ok(*receipt);
      }
    }
    return failed(R::Err({E::ProtocolFailure, true}));
  }

  Result<ac::DocumentState, ac::DocumentFailure> mutateDocument(std::optional<ac::DocumentToken> token, bool saving) {
    using R = Result<ac::DocumentState, ac::DocumentFailure>;
    using E = ac::DocumentError;
    if (token && (token->documentId == ac::EntityGuid{} || token->documentRevision == 0)) return R::Err({E::InvalidRequest});
    Value params = Value::object();
    params.set("expected", token ? codec::encode(*token) : Value());
    const auto response = documentCall(saving ? "authoring.saveIfCurrent" : "authoring.reopenIfCurrent",
                                       std::move(params), true);
    if (response.isErr()) return R::Err(response.error());
    if (const auto* err = response.value().find("err"))
      if (const auto error = codec::decodeDocumentError(*err, saving)) return R::Err({*error});
    if (const auto* ok = response.value().find("ok")) {
      const auto view = codec::decodeDocumentState(*ok);
      if (view && !view->dirty && view->lastPersistedRevision == view->token.documentRevision) {
        if (saving && view->token == token && view->provenance == ac::Provenance::HandAuthored) return R::Ok(*view);
        const auto before = token ? token->documentRevision : 0;
        if (!saving && (!token || view->token.documentId != token->documentId) &&
            view->token.documentRevision > before && view->token.documentRevision - before == 1) return R::Ok(*view);
      }
    }
    return failed(R::Err({E::ProtocolFailure, true}));
  }

  template <typename T>
  T failed(T empty) const {
    state_->fail(RemoteError::ProtocolError);  // no-op if a failure is already recorded
    return empty;
  }
  static Value prefabParams(const EntityGuid& node, const ac::DocumentToken& token) {
    Value params = Value::object();
    params.set("node", codec::encodeEntity(node));
    params.set("expected", codec::encode(token));
    return params;
  }

  static bool validPrefabPath(std::string_view path) {
    constexpr std::string_view prefix = "prefabs/prefab_", suffix = "/source.scene.txt";
    return path.size() > prefix.size() + suffix.size() && path.starts_with(prefix) && path.ends_with(suffix) &&
           ac::validSaveAsName(path.substr(prefix.size(), path.size() - prefix.size() - suffix.size()));
  }

  static std::optional<ac::PrefabEditError> prefabCallError(const Value& envelope, std::string_view method) {
    using E = ac::PrefabEditError;
    const auto* error = envelope.find("error");
    if (!error || envelope.find("result")) return std::nullopt;
    const auto* code = error->find("code");
    const auto* message = error->find("message");
    if (code && code->isString()) {
      if (code->asString() == "NoAuthoring") return E::NoDocument;
      if (code->asString() == "BadRequest" && message && message->isString() &&
          message->asString() == "unknown method " + std::string(method)) return E::Unsupported;
    }
    return std::nullopt;
  }

  ac::PrefabEditResult prefabEdit(std::string_view method, Value params, const ac::DocumentToken& token) {
    using R = ac::PrefabEditResult;
    using E = ac::PrefabEditError;
    const auto id = state_->send(method, std::move(params));
    const auto envelope = state_->awaitResponse(id);
    if (envelope) {
      if (const auto error = prefabCallError(*envelope, method)) return R::Err(*error);
      if (const auto* result = envelope->find("result"); result && !envelope->find("error") &&
          result->isObject() && result->asObject().size() == 1) {
        auto decoded = decodeInBand<ac::PrefabEdit, E>(*result, &codec::decodePrefabEdit, &codec::decodePrefabEditError);
        if (decoded) {
          if (decoded->isErr()) return *decoded;
          const auto& reply = decoded->value();
          if (reply.document.documentId == token.documentId &&
              reply.document.documentRevision >= token.documentRevision &&
              reply.document.documentRevision - token.documentRevision == static_cast<std::uint64_t>(reply.changed))
            return *decoded;
        }
      }
    }
    return failed(R::Err(id == 0 ? E::Unsupported : E::UnknownOutcome));
  }

  template <typename T, typename DecodeOk>
  atlantis::Result<T, ac::Error> inBand(const std::optional<Value>& result, DecodeOk decodeOk,
                                        atlantis::Result<T, ac::Error> onFailure) const {
    const auto decoded =
        result ? decodeInBand<T, ac::Error>(*result, decodeOk, &codec::decodeAuthoringError) : std::nullopt;
    if (!decoded) return failed(std::move(onFailure));
    return *decoded;
  }
  template <typename E, typename DecodeErr>
  atlantis::Result<std::monostate, E> sessionCall(std::string_view method, DecodeErr decodeErr,
                                                  atlantis::Result<std::monostate, E> onFailure) {
    const auto result = state_->call(method);
    const auto decoded = result ? decodeInBand<std::monostate, E>(
                                      *result,
                                      [](const Value& v) -> std::optional<std::monostate> {
                                        if (!v.isNull()) return std::nullopt;
                                        return std::monostate{};
                                      },
                                      decodeErr)
                                : std::nullopt;
    if (!decoded) return failed(std::move(onFailure));
    return *decoded;
  }
  static Value subscriptionParams(atlantis::connection::SubscriptionId subscription) {
    Value params = Value::object();
    params.set("subscription", Value::number(subscription.value));
    return params;
  }

  RemoteSession::State* state_;
  std::optional<int> siblingOrderTier_;

  int probeSiblingOrder() {
    if (!siblingOrderTier_) {
      const auto probe = subscribe(ac::EventFilter{ac::EventKindSet::withSiblingMove(), {}, {}});
      if (probe.value == 0 || unsubscribe(probe).isErr()) return 0;
    }
    return siblingOrderTier_.value_or(0);
  }
};


}  // namespace

namespace detail {

std::unique_ptr<atlantis::connection::AuthoringConnection> makeRemoteAuthoring(RemoteSession::State& state) {
  return std::make_unique<RemoteAuthoring>(state);
}

}  // namespace detail

}  // namespace atlantis::remote
