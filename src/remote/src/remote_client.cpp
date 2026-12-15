#include <atlantis/remote/remote_client.h>

#include <atlantis/assert.h>

#include "codec.h"
#include "remote_client_detail.h"
#include <algorithm>
#include <chrono>
#include <cstdint>
#include <fstream>
#include <iterator>
#include <map>
#include <system_error>
#include <type_traits>
#include <utility>

namespace atlantis::remote {

namespace json = connection::json;
namespace access = atlantis::world::access;
using atlantis::asset_system::EntityGuid;
using atlantis::asset_system::AssetGuid;
using json::Value;

using detail::decodeInBand;
using detail::decodeTypeIds;
std::filesystem::path resolveSessionPath(const std::optional<std::string>& explicitPath, const char* environmentValue) {
  if (explicitPath.has_value()) return std::filesystem::path(*explicitPath);
  if (environmentValue != nullptr && *environmentValue != '\0') return std::filesystem::path(environmentValue);
  return defaultSessionPath();
}

atlantis::Result<SessionInfo, SessionFileError> readSessionFile(const std::filesystem::path& path) {
  using ResultT = atlantis::Result<SessionInfo, SessionFileError>;
  std::error_code error;
  if (!std::filesystem::exists(path, error)) return ResultT::Err(SessionFileError::NotFound);
  std::ifstream in(path, std::ios::binary);
  if (!in) return ResultT::Err(SessionFileError::Unreadable);
  const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  return parseSession(text);
}

std::string_view toString(RemoteError error) noexcept {
  switch (error) {
    case RemoteError::ConnectFailed: return "ConnectFailed";
    case RemoteError::BadToken: return "BadToken";
    case RemoteError::WrongProtocol: return "WrongProtocol";
    case RemoteError::Disconnected: return "Disconnected";
    case RemoteError::Timeout: return "Timeout";
    case RemoteError::ProtocolError: return "ProtocolError";
  }
  ATLANTIS_CHECK_MSG(false, "toString(RemoteError): unhandled enumerator");
  return "(unrecognized RemoteError)";
}

namespace {

constexpr std::size_t kMaxResponseLineBytes = 256 * 1024 * 1024;  // a large scene's listEntities
constexpr std::size_t kMaxPendingRequestBytes = 64 * 1024 * 1024;

class RemoteConnection;

}  // namespace


namespace {

using ComponentsResult = atlantis::Result<std::vector<schema::TypeId>, access::AccessError>;
using PropertyResult = atlantis::Result<access::PropertyValue, access::AccessError>;

[[nodiscard]] Value entityParams(const EntityGuid& entity) {
  Value params = Value::object();
  params.set("entity", codec::encodeEntity(entity));
  return params;
}

[[nodiscard]] Value addressParams(const access::PropertyAddress& address) {
  Value params = Value::object();
  params.set("address", codec::encode(address));
  return params;
}

// Plan 0055 P2: RuntimeConnection over the wire. Each call is one request;
// its result decodes into the interface's own value types.
class RemoteConnection final : public atlantis::connection::RuntimeConnection {
 public:
  explicit RemoteConnection(RemoteSession::State& state) : state_(&state) {}

  bool findEntity(const EntityGuid& entity) const override {
    const auto result = state_->call("connection.findEntity", entityParams(entity));
    if (!result || !result->isBool()) return failed(false);
    return result->asBool();
  }
  std::vector<EntityGuid> listEntities() const override {
    const auto result = state_->call("connection.listEntities");
    std::vector<EntityGuid> out;
    if (!result || !result->isArray()) return failed(out);
    for (const Value& item : result->asArray()) {
      const auto entity = codec::decodeEntity(item);
      if (!entity) return failed(std::vector<EntityGuid>{});
      out.push_back(*entity);
    }
    return out;
  }
  ComponentsResult listComponents(const EntityGuid& entity) const override {
    return decodeComponents(state_->call("connection.listComponents", entityParams(entity)));
  }
  PropertyResult getProperty(const access::PropertyAddress& address) const override {
    return decodeProperty(state_->call("connection.getProperty", addressParams(address)));
  }
  std::span<const schema::TypeDescriptor> schema() const override { return state_->schema.types(); }

  access::CommandTicket submit(access::Command command) override {
    Value params = Value::object();
    params.set("command", codec::encode(command));
    const auto result = state_->call("connection.submit", std::move(params));
    const auto ticket = result ? codec::decodeUInt64(*result) : std::nullopt;
    if (!ticket) return failed(access::CommandTicket{});
    return access::CommandTicket{*ticket};
  }
  access::TransactionTicket submitTransaction(std::vector<access::Command> commands) override {
    Value list = Value::array();
    for (const access::Command& command : commands) list.push(codec::encode(command));
    Value params = Value::object();
    params.set("commands", std::move(list));
    const auto result = state_->call("connection.submitTransaction", std::move(params));
    const auto ticket = result ? codec::decodeTransactionTicket(*result) : std::nullopt;
    if (!ticket) return failed(access::TransactionTicket{});
    return *ticket;
  }

  atlantis::connection::SubscriptionId subscribe(atlantis::connection::EventFilter filter) override {
    Value params = Value::object();
    params.set("filter", codec::encode(filter));
    const auto result = state_->call("connection.subscribe", std::move(params));
    const auto id = result ? codec::decodeUInt64(*result) : std::nullopt;
    if (!id) return failed(atlantis::connection::SubscriptionId{});
    return atlantis::connection::SubscriptionId{*id};
  }
  atlantis::Result<std::monostate, atlantis::connection::ConnectionError> unsubscribe(
      atlantis::connection::SubscriptionId subscription) override {
    using ResultT = atlantis::Result<std::monostate, atlantis::connection::ConnectionError>;
    const auto result = state_->call("connection.unsubscribe", subscriptionParams(subscription));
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
  atlantis::Result<std::vector<access::Event>, atlantis::connection::ConnectionError> drainEvents(
      atlantis::connection::SubscriptionId subscription) override {
    using ResultT = atlantis::Result<std::vector<access::Event>, atlantis::connection::ConnectionError>;
    const auto result = state_->call("connection.drainEvents", subscriptionParams(subscription));
    const auto decoded = result ? decodeInBand<std::vector<access::Event>, atlantis::connection::ConnectionError>(
                                      *result,
                                      [](const Value& v) -> std::optional<std::vector<access::Event>> {
                                        if (!v.isArray()) return std::nullopt;
                                        std::vector<access::Event> events;
                                        for (const Value& item : v.asArray()) {
                                          auto event = codec::decodeEvent(item);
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
  std::vector<access::CommandFailure> drainFailures() override {
    const auto result = state_->call("connection.drainFailures");
    std::vector<access::CommandFailure> out;
    if (!result || !result->isArray()) return failed(out);
    for (const Value& item : result->asArray()) {
      const auto failure = codec::decodeFailure(item);
      if (!failure) return failed(std::vector<access::CommandFailure>{});
      out.push_back(*failure);
    }
    return out;
  }

  ComponentsResult decodeComponents(const std::optional<Value>& result) const {
    const auto decoded = result ? decodeInBand<std::vector<schema::TypeId>, access::AccessError>(
                                      *result, &decodeTypeIds, &codec::decodeAccessError)
                                : std::nullopt;
    if (!decoded) return failed(ComponentsResult::Err(access::AccessError::UnknownEntity));
    return *decoded;
  }
  PropertyResult decodeProperty(const std::optional<Value>& result) const {
    const auto decoded = result ? decodeInBand<access::PropertyValue, access::AccessError>(
                                      *result, &codec::decodePropertyValue, &codec::decodeAccessError)
                                : std::nullopt;
    if (!decoded) return failed(PropertyResult::Err(access::AccessError::UnknownEntity));
    return *decoded;
  }

 private:
  // The empty value a call returns once the session has failed; a result
  // that does not decode is itself a failure.
  template <typename T>
  T failed(T empty) const {
    state_->fail(RemoteError::ProtocolError);  // no-op if a failure is already recorded
    return empty;
  }
  static Value subscriptionParams(atlantis::connection::SubscriptionId subscription) {
    Value params = Value::object();
    params.set("subscription", Value::number(subscription.value));
    return params;
  }

  RemoteSession::State* state_;
};

// Plan 0055 P5: RuntimeControl over the wire.
namespace ca = connection::assets;
class RemoteAssets final : public connection::AssetConnection {
 public:
  explicit RemoteAssets(RemoteSession::State& state) : state_(state) {}
  Result<std::vector<ca::AssetSummary>, ca::AssetError> listAssets() const override {
    return query<std::vector<ca::AssetSummary>>("assets.list", Value::object(), [](const Value& v) -> std::optional<std::vector<ca::AssetSummary>> {
      if (!v.isArray()) return std::nullopt;
      std::vector<ca::AssetSummary> list;
      for (const auto& item : v.asArray()) {
        auto d = codec::decodeAssetSummary(item);
        if (!d || (!list.empty() && !(list.back().guid < d->guid))) return std::nullopt;
        list.push_back(std::move(*d));
      }
      return list;
    });
  }
  Result<ca::AssetDetails, ca::AssetError> getAsset(const AssetGuid& guid) const override {
    ATLANTIS_CHECK(guid != AssetGuid{});
    Value p = Value::object(); p.set("guid", codec::encodeAsset(guid));
    return query<ca::AssetDetails>("assets.get", std::move(p), [&guid](const Value& v) {
      auto d = codec::decodeAssetDetails(v);
      return d && d->guid == guid ? d : std::nullopt;
    });
  }
  ca::ContentMetricsResult contentMetrics(std::span<const AssetGuid> guids) const override {
    using R = ca::ContentMetricsResult;
    using E = ca::ContentMetricsError;
    if (!ca::validContentMetricsRequest(guids)) return R::Err(E::InvalidRequest);
    auto ids = Value::array();
    for (const auto& guid : guids) ids.push(codec::encodeAsset(guid));
    auto params = Value::object();
    params.set("guids", std::move(ids));
    const auto envelope = state_.awaitResponse(state_.send("assets.contentMetrics", std::move(params)));
    if (!envelope) return R::Err(E::CatalogUnavailable);
    if (envelope->isObject() && envelope->asObject().size() == 2 && memberCount(*envelope, "id") == 1) {
      if (const auto* result = envelope->find("result"); result && result->isObject() && result->asObject().size() == 1) {
        if (const auto* ok = result->find("ok")) {
          if (auto rows = ca::decodeContentMetrics(*ok, guids)) return R::Ok(std::move(*rows));
        } else if (const auto* err = result->find("err"); err && err->isString()) {
          if (auto error = ca::contentMetricsError(err->asString()); error && *error != E::InvalidRequest)
            return R::Err(*error);
        }
      } else if (const auto* error = envelope->find("error"); error && error->isObject()) {
        const auto* code = error->find("code");
        if (legacyAssetRefusal(*error) || (code && code->isString() && code->asString() == "UnknownMethod"))
          return R::Err(E::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(E::CatalogUnavailable);
  }
  ca::StaticGroupResult staticGroup(const AssetGuid& guid) const override {
    return readGroup(guid, false);
  }
  ca::StaticGroupResult prefab(const AssetGuid& guid) const override {
    return readGroup(guid, true);
  }
  ca::ProjectScanResult scanProject() override { return readProjectScan(std::nullopt); }
  ca::ProjectScanResult projectScanStatus(const AssetGuid& id) const override { return readProjectScan(id); }
  ca::ProjectScanResult readProjectScan(std::optional<AssetGuid> id) const {
    using R = ca::ProjectScanResult;
    using E = ca::ProjectScanError;
    auto params = Value::object();
    if (id) params.set("id", codec::encodeAsset(*id));
    const auto envelope = state_.awaitResponse(state_.send(id ? "assets.projectScanStatus" : "assets.scanProject",
        std::move(params)));
    if (!envelope || !envelope->isObject() || envelope->asObject().size() != 2 || memberCount(*envelope, "id") != 1)
      return R::Err(E::Unavailable);
    if (const auto* result = envelope->find("result"); result && result->isObject() && result->asObject().size() == 1) {
      if (const auto* value = result->find("ok")) {
        auto scan = ca::decodeProjectScan(*value);
        if (scan && (id ? scan->id == *id : scan->pending)) return R::Ok(std::move(*scan));
      } else if (const auto* refusal = result->find("err"); refusal && refusal->isString()) {
        if (const auto error = ca::projectScanError(refusal->asString())) return R::Err(*error);
      }
    } else if (const auto* error = envelope->find("error"); error && error->isObject()) {
      const auto* code = error->find("code");
      if (legacyAssetRefusal(*error) || (code && code->isString() && code->asString() == "UnknownMethod"))
        return R::Err(E::Unsupported);
    }
    return R::Err(E::Unavailable);
  }
  ca::PrefabRevisionResult prefabRevision(const AssetGuid& guid) const override {
    using R = ca::PrefabRevisionResult;
    using E = ca::StaticGroupError;
    const auto method = "assets.prefabRevision";
    Value params = Value::object();
    params.set("guid", codec::encodeAsset(guid));
    const auto envelope = state_.awaitResponse(state_.send(method, std::move(params)));
    if (!envelope) return R::Err(E::CatalogUnavailable);
    if (const auto* result = envelope->find("result"); result && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"); ok && ok->isObject() && ok->asObject().size() == 2) {
        const auto* prefab = ok->find("prefab");
        const auto* revision = ok->find("revision");
        if (prefab && codec::decodeAsset(*prefab) == guid && revision && revision->isString() &&
            connection::authoring::validPrefabDigest(revision->asString())) return R::Ok({guid, revision->asString()});
      }
      if (const auto* err = result->find("err"); err && err->isString())
        if (const auto decoded = ca::staticGroupError(err->asString())) return R::Err(*decoded);
    } else if (const auto* error = envelope->find("error"); error && error->isObject()) {
      const auto* message = error->find("message");
      if (message && message->isString() &&
          (message->asString() == "unknown method assets.prefabRevision" ||
           message->asString() == "unknown or malformed asset query"))
        return R::Err(E::Unsupported);
    }
    return R::Err(E::InvalidGroup);
  }
  ca::StaticGroupResult readGroup(const AssetGuid& guid, bool prefab) const {
    using R = ca::StaticGroupResult;
    using E = ca::StaticGroupError;
    ATLANTIS_CHECK(guid != AssetGuid{});
    auto params = Value::object();
    params.set("guid", codec::encodeAsset(guid));
    const auto envelope = state_.awaitResponse(state_.send(prefab ? "assets.prefab" : "assets.staticGroup", std::move(params)));
    if (envelope && envelope->isObject() && envelope->asObject().size() == 2 && memberCount(*envelope, "id") == 1) {
      if (const auto* result = envelope->find("result"); result && result->isObject() && result->asObject().size() == 1) {
        if (const auto* ok = result->find("ok")) {
          if (auto group = ca::decodeStaticGroup(*ok, guid, prefab)) return R::Ok(std::move(*group));
        } else if (const auto* err = result->find("err"); err && err->isString()) {
          if (auto error = ca::staticGroupError(err->asString())) return R::Err(*error);
        }
      } else if (const auto* error = envelope->find("error"); error && error->isObject() &&
                 error->asObject().size() == 2 && memberCount(*error, "code") == 1 && memberCount(*error, "message") == 1) {
        const auto* code = error->find("code");
        if (legacyAssetRefusal(*error) || (code->isString() && code->asString() == "UnknownMethod"))
          return R::Err(E::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(E::CatalogUnavailable);
  }

  ca::MeshPreviewResult previewMesh(const AssetGuid& guid) override {
    ATLANTIS_CHECK(guid != AssetGuid{});
    Value params = Value::object();
    params.set("guid", codec::encodeAsset(guid));
    const auto envelope = state_.awaitResponse(state_.send("assets.previewMesh", std::move(params)));
    if (envelope) {
      const auto* result = envelope->find("result");
      const auto* error = envelope->find("error");
      if (result && !error) {
        const auto* ok = result->find("ok");
        const auto* err = result->find("err");
        if (ok && !err) {
          if (auto image = ca::decodeMeshPreview(*ok, guid)) return ca::MeshPreviewResult::Ok(std::move(*image));
        } else if (err && !ok) {
          if (auto e = codec::decodePreviewError(*err)) return ca::MeshPreviewResult::Err(*e);
        }
      } else if (error && !result && legacyAssetRefusal(*error)) {
        return ca::MeshPreviewResult::Err(ca::PreviewError::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return ca::MeshPreviewResult::Err(ca::PreviewError::Unavailable);
  }
  ca::MeshMaterialPreviewResult previewMeshMaterial(const AssetGuid& meshGuid, const AssetGuid& materialGuid) override {
    using R = ca::MeshMaterialPreviewResult;
    using E = ca::MeshMaterialPreviewError;
    ATLANTIS_CHECK(meshGuid != AssetGuid{} && materialGuid != AssetGuid{});
    Value params = Value::object();
    params.set("meshGuid", codec::encodeAsset(meshGuid));
    params.set("materialGuid", codec::encodeAsset(materialGuid));
    const auto envelope = state_.awaitResponse(state_.send("assets.previewMeshMaterial", std::move(params)));
    if (envelope && envelope->isObject() && envelope->asObject().size() == 2 && memberCount(*envelope, "id") == 1 &&
        memberCount(*envelope, "result") + memberCount(*envelope, "error") == 1) {
      if (const auto* result = envelope->find("result")) {
        if (memberCount(*result, "ok") + memberCount(*result, "err") == 1) {
          if (const auto* ok = result->find("ok")) {
            if (auto image = ca::decodeMeshMaterialPreview(*ok, meshGuid, materialGuid)) return R::Ok(std::move(*image));
          } else if (auto error = codec::decodeMeshMaterialPreviewError(*result->find("err"))) {
            return R::Err(*error);
          }
        }
      } else if (const auto* error = envelope->find("error");
                 error && error->isObject() && error->asObject().size() == 2 &&
                 memberCount(*error, "code") == 1 && memberCount(*error, "message") == 1 &&
                 legacyAssetRefusal(*error)) {
        return R::Err(E::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(E::Unavailable);
  }
  ca::RebuildStartResult rebuild(const AssetGuid& guid) override {
    ATLANTIS_CHECK(guid != AssetGuid{});
    Value params = Value::object();
    params.set("asset", codec::encodeAsset(guid));
    return jobRequest<ca::RebuildJob>("assets.rebuild", std::move(params), true, codec::decodeRebuildError, [&guid](const Value& value) {
      auto job = codec::decodeRebuildJob(value);
      return job && job->asset == guid && job->state == ca::RebuildState::Running ? job : std::nullopt;
    });
  }
  static std::optional<ca::RebuildError> decodeStaticGroupReimportError(const Value& value, bool start) {
    if (value.isString() && value.asString() == "UnknownJob") return ca::RebuildError::UnknownJob;
    return codec::decodeRebuildError(value, start);
  }
  ca::StaticGroupReviewResult staticGroupReimportReview(const ca::StaticGroupReviewRequest& request) override {
    using Mode = ca::StaticGroupReviewMode;
    ATLANTIS_CHECK(request.target != AssetGuid{});
    const bool begin = request.mode == Mode::Begin;
    auto params = Value::object();
    params.set("mode", Value::string(begin ? "begin" : request.mode == Mode::Read ? "read" : "cancel"));
    params.set(begin ? "scene" : "id", codec::encodeAsset(request.target));
    return jobRequest<ca::StaticGroupReview>("assets.staticGroupReimportReview", std::move(params), true,
        decodeStaticGroupReimportError, [&](const Value& value) {
          auto result = ca::decodeStaticGroupReview(value);
          if (!result || (begin ? result->scene : result->id) != request.target ||
              (begin && result->state != ca::StaticGroupReviewState::Pending) ||
              (request.mode == Mode::Cancel && result->state != ca::StaticGroupReviewState::Expired))
            result.reset();
          return result;
        });
  }
  ca::RebuildStartResult commitStaticGroupReimport(const AssetGuid& id) override {
    ATLANTIS_CHECK(id != AssetGuid{});
    auto params = Value::object();
    params.set("id", codec::encodeAsset(id));
    return jobRequest<ca::RebuildJob>("assets.commitStaticGroupReimport", std::move(params), true,
        decodeStaticGroupReimportError, [](const Value& value) {
          auto job = codec::decodeRebuildJob(value);
          return job && job->state == ca::RebuildState::Running ? job : std::nullopt;
        });
  }
  ca::RenameTextureResult renameTexture(const ca::RenameTextureRequest& request) override {
    ATLANTIS_CHECK(request.asset != AssetGuid{} && request.expectedGeneration.value != AssetGuid{});
    Value params = Value::object();
    params.set("asset", codec::encodeAsset(request.asset));
    params.set("expectedGeneration", codec::encodeAsset(request.expectedGeneration.value));
    params.set("displayName", Value::string(request.displayName));
    using R = ca::RenameTextureResult;
    using E = ca::RenameTextureError;
    const auto envelope = state_.awaitResponse(state_.send("assets.renameTexture", std::move(params)));
    if (envelope && envelope->isObject() && envelope->asObject().size() == 2 && memberCount(*envelope, "id") == 1) {
      if (const auto* result = envelope->find("result"); result && result->isObject() && result->asObject().size() == 1) {
        if (const auto* ok = result->find("ok")) {
          auto job = codec::decodeRebuildJob(*ok);
          if (job && job->asset == request.asset && job->state == ca::RebuildState::Running) return R::Ok(std::move(*job));
        } else if (const auto* err = result->find("err")) {
          if (auto reason = codec::decodeRenameTextureError(*err, true)) return R::Err(*reason);
        }
      } else if (const auto* err = envelope->find("error"); err && err->isObject() && err->asObject().size() == 2 &&
                 memberCount(*err, "code") == 1 && memberCount(*err, "message") == 1 && legacyAssetRefusal(*err)) {
        return R::Err(E::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(E::Unavailable);
  }
  ca::MoveTextureResult moveTexture(const ca::MoveTextureRequest& request) override {
    ATLANTIS_CHECK(request.asset != AssetGuid{} && request.expectedGeneration.value != AssetGuid{});
    Value params = Value::object();
    params.set("asset", codec::encodeAsset(request.asset));
    params.set("expectedGeneration", codec::encodeAsset(request.expectedGeneration.value));
    params.set("expectedLogicalPath", Value::string(request.expectedLogicalPath));
    params.set("destinationLogicalPath", Value::string(request.destinationLogicalPath));
    using R = ca::MoveTextureResult;
    using E = ca::MoveTextureError;
    const auto envelope = state_.awaitResponse(state_.send("assets.moveTexture", std::move(params)));
    if (envelope && envelope->isObject() && envelope->asObject().size() == 2 && memberCount(*envelope, "id") == 1) {
      if (const auto* result = envelope->find("result"); result && result->isObject() && result->asObject().size() == 1) {
        if (const auto* ok = result->find("ok")) {
          auto job = codec::decodeRebuildJob(*ok);
          if (job && job->asset == request.asset && job->state == ca::RebuildState::Running) return R::Ok(std::move(*job));
        } else if (const auto* err = result->find("err")) {
          if (auto reason = codec::decodeMoveTextureError(*err, true)) return R::Err(*reason);
        }
      } else if (const auto* err = envelope->find("error"); err && err->isObject() && err->asObject().size() == 2 &&
                 memberCount(*err, "code") == 1 && memberCount(*err, "message") == 1 && legacyAssetRefusal(*err)) {
        return R::Err(E::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(E::Unavailable);
  }
  ca::TextureRemovalCheckResult checkTextureRemoval(const ca::TextureRemovalTarget& target) override {
    ATLANTIS_CHECK(target.asset != AssetGuid{} && target.expectedGeneration.value != AssetGuid{});
    Value params = Value::object();
    params.set("asset", codec::encodeAsset(target.asset));
    params.set("expectedGeneration", codec::encodeAsset(target.expectedGeneration.value));
    return jobRequest<ca::TextureRemovalCheck>("assets.checkTextureRemoval", std::move(params), true,
        codec::decodeTextureRemovalError, [&](const Value& value) {
          auto check = codec::decodeTextureRemovalCheck(value);
          return check && check->target == target && check->state == ca::TextureRemovalState::Checking
              ? check : std::nullopt;
        });
  }
  ca::TextureRemovalCheckResult textureRemovalCheckStatus(ca::TextureRemovalCheckId id) const override {
    ATLANTIS_CHECK(id.value != AssetGuid{});
    Value params = Value::object();
    params.set("checkId", codec::encodeAsset(id.value));
    return jobRequest<ca::TextureRemovalCheck>("assets.textureRemovalCheckStatus", std::move(params), false,
        codec::decodeTextureRemovalError, [&](const Value& value) {
          auto check = codec::decodeTextureRemovalCheck(value);
          return check && check->id == id ? check : std::nullopt;
        });
  }
  ca::RemoveTextureResult removeTexture(
      const ca::TextureRemovalTarget& target, ca::TextureRemovalCheckId id) override {
    ATLANTIS_CHECK(target.asset != AssetGuid{} && target.expectedGeneration.value != AssetGuid{} && id.value != AssetGuid{});
    Value params = Value::object();
    params.set("asset", codec::encodeAsset(target.asset));
    params.set("expectedGeneration", codec::encodeAsset(target.expectedGeneration.value));
    params.set("checkId", codec::encodeAsset(id.value));
    return jobRequest<ca::RebuildJob>("assets.removeTexture", std::move(params), true,
        codec::decodeTextureRemovalError, [&](const Value& value) {
          auto job = codec::decodeRebuildJob(value);
          return job && job->asset == target.asset && job->state == ca::RebuildState::Running ? job : std::nullopt;
        });
  }
  ca::RebuildStatusResult rebuildStatus(std::optional<ca::RebuildId> id) const override {
    ATLANTIS_CHECK(!id || id->value != AssetGuid{});
    Value params = Value::object();
    if (id) params.set("jobId", codec::encodeAsset(id->value));
    return jobRequest<ca::RebuildStatus>("assets.rebuildStatus", std::move(params), false, codec::decodeRebuildError, [id](const Value& value) {
      auto status = codec::decodeRebuildStatus(value);
      return status && (!id || (status->job && status->job->id == *id)) ? status : std::nullopt;
    });
  }
  ca::ImportStartResult importAsset(std::string_view name, ca::ImportMode mode) override {
    ATLANTIS_CHECK(ca::validImportName(name));
    Value params = Value::object();
    params.set("name", Value::string(std::string(name)));
    params.set("mode", Value::string(std::string(ca::toString(mode))));
    return jobRequest<ca::ImportJob>("assets.import", std::move(params), true, codec::decodeImportError,
        [name, mode](const Value& value) {
          auto job = codec::decodeImportJob(value);
          return job && job->name == name && job->mode == mode && job->state == ca::RebuildState::Running
              ? job : std::nullopt;
        });
  }
  ca::ImportStatusResult importStatus(std::optional<ca::ImportId> id) const override {
    ATLANTIS_CHECK(!id || id->value != AssetGuid{});
    Value params = Value::object();
    if (id) params.set("jobId", codec::encodeAsset(id->value));
    return jobRequest<ca::ImportStatus>("assets.importStatus", std::move(params), false, codec::decodeImportError,
        [id](const Value& value) {
          auto status = codec::decodeImportStatus(value);
          return status && (!id || (status->job && status->job->id == *id)) ? status : std::nullopt;
        });
  }
  ca::TextureImportStartResult textureImport(std::string_view name, ca::ImportMode mode) override {
    return importTexture("assets.textureImport", name, mode);
  }
  ca::TextureImportStartResult normalMapImport(std::string_view name, ca::ImportMode mode) override {
    return importTexture("assets.normalMapImport", name, mode);
  }
  ca::TextureImportStartResult metallicRoughnessImport(std::string_view name, ca::ImportMode mode) override {
    return importTexture("assets.metallicRoughnessImport", name, mode);
  }
  ca::TextureImportStartResult occlusionImport(std::string_view name, ca::ImportMode mode) override {
    return importTexture("assets.occlusionImport", name, mode);
  }
  ca::TextureImportStartResult importTexture(std::string_view method, std::string_view name, ca::ImportMode mode) {
    ATLANTIS_CHECK(ca::validImportName(name));
    auto params = Value::object();
    params.set("name", Value::string(std::string(name)));
    params.set("mode", Value::string(std::string(ca::toString(mode))));
    return textureRequest<ca::TextureImportJob>(method, std::move(params), true, [name, mode](const Value& v) {
      auto job = codec::decodeTextureImportJob(v);
      return job && job->name == name && job->mode == mode && job->state == ca::RebuildState::Running ? job : std::nullopt;
    });
  }
  ca::TextureImportStatusResult textureImportStatus(std::optional<ca::TextureImportId> id) const override {
    return importTextureStatus("assets.textureImportStatus", id);
  }
  ca::TextureImportStatusResult normalMapImportStatus(std::optional<ca::TextureImportId> id) const override {
    return importTextureStatus("assets.normalMapImportStatus", id);
  }
  ca::TextureImportStatusResult metallicRoughnessImportStatus(std::optional<ca::TextureImportId> id) const override {
    return importTextureStatus("assets.metallicRoughnessImportStatus", id);
  }
  ca::TextureImportStatusResult occlusionImportStatus(std::optional<ca::TextureImportId> id) const override {
    return importTextureStatus("assets.occlusionImportStatus", id);
  }
  ca::TextureImportStatusResult importTextureStatus(std::string_view method, std::optional<ca::TextureImportId> id) const {
    ATLANTIS_CHECK(!id || id->value != AssetGuid{});
    auto params = Value::object();
    if (id) params.set("jobId", codec::encodeAsset(id->value));
    return textureRequest<ca::TextureImportStatus>(method, std::move(params), false, [id](const Value& v) {
      auto status = codec::decodeTextureImportStatus(v);
      return status && (!id || (status->job && status->job->id == *id)) ? status : std::nullopt;
    });
  }
  ca::MaterialReadResult materialRead(const AssetGuid& material) const override {
    return readMaterial(material, ca::MaterialRecipeVersion::Basic);
  }
  ca::MaterialReadResult materialReadWithMaps(const AssetGuid& material) const override {
    return readMaterial(material, ca::MaterialRecipeVersion::WithMaps);
  }
  ca::MaterialReadResult materialReadWithMetallicRoughness(const AssetGuid& material) const override {
    return readMaterial(material, ca::MaterialRecipeVersion::WithMetallicRoughness);
  }
  ca::MaterialReadResult materialReadWithOcclusion(const AssetGuid& material) const override {
    return readMaterial(material, ca::MaterialRecipeVersion::WithOcclusion);
  }
  ca::MaterialReadResult materialReadWithCombinedMaps(const AssetGuid& material) const override {
    return readMaterial(material, ca::MaterialRecipeVersion::WithCombinedMaps);
  }
  ca::MaterialReadResult readMaterial(const AssetGuid& material, ca::MaterialRecipeVersion version) const {
    if (material == AssetGuid{}) return ca::MaterialReadResult::Err(ca::MaterialError::UnknownMaterial);
    auto params = Value::object();
    params.set("material", codec::encodeAsset(material));
    const auto method = version == ca::MaterialRecipeVersion::WithCombinedMaps ? "assets.materialReadWithCombinedMaps"
        : version == ca::MaterialRecipeVersion::WithOcclusion ? "assets.materialReadWithOcclusion"
        : version == ca::MaterialRecipeVersion::WithMetallicRoughness ? "assets.materialReadWithMetallicRoughness"
        : version == ca::MaterialRecipeVersion::WithMaps ? "assets.materialReadWithMaps" : "assets.materialRead";
    return materialRequest<ca::MaterialRead>(method, std::move(params), [material, version](const Value& v) {
      auto read = ca::decodeMaterialRead(v, version);
      return read && read->material == material ? read : std::nullopt;
    });
  }
  ca::MaterialSaveResult materialSave(const ca::MaterialSave& request) override {
    return saveMaterial(request, ca::MaterialRecipeVersion::Basic);
  }
  ca::MaterialSaveResult materialSaveWithMaps(const ca::MaterialSave& request) override {
    return saveMaterial(request, ca::MaterialRecipeVersion::WithMaps);
  }
  ca::MaterialSaveResult materialSaveWithMetallicRoughness(const ca::MaterialSave& request) override {
    return saveMaterial(request, ca::MaterialRecipeVersion::WithMetallicRoughness);
  }
  ca::MaterialSaveResult materialSaveWithOcclusion(const ca::MaterialSave& request) override {
    return saveMaterial(request, ca::MaterialRecipeVersion::WithOcclusion);
  }
  ca::MaterialSaveResult materialSaveWithCombinedMaps(const ca::MaterialSave& request) override {
    return saveMaterial(request, ca::MaterialRecipeVersion::WithCombinedMaps);
  }
  ca::MaterialSaveResult saveMaterial(const ca::MaterialSave& request, ca::MaterialRecipeVersion version) {
    const auto validValues = [version](const auto& values) {
      return ca::validMaterialValues(values) &&
          ca::representsMaterialValues(values, version);
    };
    const bool valid = std::visit([&](const auto& input) {
      using T = std::decay_t<decltype(input)>;
      if constexpr (std::is_same_v<T, ca::EditMaterial>)
        return validValues(input.values) && validValues(input.expected);
      else if constexpr (!std::is_same_v<T, ca::ResumeMaterial>)
        return validValues(input.values);
      else
        return true;
    }, request);
    if (!valid) return ca::MaterialSaveResult::Err(ca::MaterialError::InvalidRecipe);
    auto params = ca::encodeMaterialSave(request, version);
    if (!ca::decodeMaterialSave(params, version)) return ca::MaterialSaveResult::Err(ca::MaterialError::InvalidRecipe);
    const auto target = ca::materialTarget(request);
    const auto method = version == ca::MaterialRecipeVersion::WithCombinedMaps ? "assets.materialSaveWithCombinedMaps"
        : version == ca::MaterialRecipeVersion::WithOcclusion ? "assets.materialSaveWithOcclusion"
        : version == ca::MaterialRecipeVersion::WithMetallicRoughness ? "assets.materialSaveWithMetallicRoughness"
        : version == ca::MaterialRecipeVersion::WithMaps ? "assets.materialSaveWithMaps" : "assets.materialSave";
    return materialRequest<ca::MaterialJob>(method, std::move(params), [&target](const Value& v) {
      auto job = ca::decodeMaterialJob(v);
      return job && job->target == target && job->state == ca::RebuildState::Running ? job : std::nullopt;
    });
  }
  ca::MaterialStatusResult materialStatus(std::optional<ca::MaterialJobId> id) const override {
    if (id && id->value == AssetGuid{}) return ca::MaterialStatusResult::Err(ca::MaterialError::UnknownJob);
    auto params = Value::object();
    if (id) params.set("jobId", codec::encodeAsset(id->value));
    return materialRequest<ca::MaterialStatus>("assets.materialStatus", std::move(params), [id](const Value& v) {
      auto status = ca::decodeMaterialStatus(v);
      return status && (!id || (status->job && status->job->id == *id)) ? status : std::nullopt;
    });
  }
  ca::MaterialDraftPreviewResult previewMaterialDraft(const AssetGuid& mesh, const ca::MaterialRecipe& recipe) override {
    return previewDraft(mesh, recipe, ca::MaterialRecipeVersion::Basic);
  }
  ca::MaterialDraftPreviewResult previewMaterialDraftWithMaps(const AssetGuid& mesh,
      const ca::MaterialRecipe& recipe) override {
    return previewDraft(mesh, recipe, ca::MaterialRecipeVersion::WithMaps);
  }
  ca::MaterialDraftPreviewResult previewMaterialDraftWithMetallicRoughness(const AssetGuid& mesh,
      const ca::MaterialRecipe& recipe) override {
    return previewDraft(mesh, recipe, ca::MaterialRecipeVersion::WithMetallicRoughness);
  }
  ca::MaterialDraftPreviewResult previewMaterialDraftWithOcclusion(const AssetGuid& mesh,
      const ca::MaterialRecipe& recipe) override {
    return previewDraft(mesh, recipe, ca::MaterialRecipeVersion::WithOcclusion);
  }
  ca::MaterialDraftPreviewResult previewMaterialDraftWithCombinedMaps(const AssetGuid& mesh,
      const ca::MaterialRecipe& recipe) override {
    return previewDraft(mesh, recipe, ca::MaterialRecipeVersion::WithCombinedMaps);
  }
  ca::MaterialDraftPreviewResult previewDraft(const AssetGuid& mesh, const ca::MaterialRecipe& recipe,
      ca::MaterialRecipeVersion version) {
    if (mesh == AssetGuid{} || !ca::validMaterialRecipe(recipe) ||
        !ca::representsMaterialValues(recipe.values, version))
      return ca::MaterialDraftPreviewResult::Err(ca::MaterialError::InvalidRecipe);
    auto params = Value::object();
    params.set("mesh", codec::encodeAsset(mesh));
    params.set("recipe", ca::encodeMaterialRecipe(recipe, version));
    const auto method = version == ca::MaterialRecipeVersion::WithCombinedMaps ? "assets.previewMaterialDraftWithCombinedMaps"
        : version == ca::MaterialRecipeVersion::WithOcclusion ? "assets.previewMaterialDraftWithOcclusion"
        : version == ca::MaterialRecipeVersion::WithMetallicRoughness ? "assets.previewMaterialDraftWithMetallicRoughness"
        : version == ca::MaterialRecipeVersion::WithMaps ? "assets.previewMaterialDraftWithMaps" : "assets.previewMaterialDraft";
    return materialRequest<ca::MaterialDraftPreview>(method, std::move(params),
        [&](const Value& v) { return ca::decodeMaterialDraftPreview(v, mesh, recipe, version); });
  }
 private:
  static std::size_t memberCount(const Value& value, std::string_view key) {
    if (!value.isObject()) return 0;
    return static_cast<std::size_t>(std::ranges::count_if(
        value.asObject(), [key](const auto& member) { return member.first == key; }));
  }

  static bool legacyAssetRefusal(const Value& error) {
    const auto* code = error.find("code");
    const auto* message = error.find("message");
    return code && code->isString() && code->asString() == "BadRequest" &&
           message && message->isString() && message->asString() == "unknown or malformed asset query";
  }

  template<class T, class Decode>
  Result<T, ca::ImportError> textureRequest(std::string_view method, Value params, bool start, Decode decode) const {
    using R = Result<T, ca::ImportError>;
    const auto envelope = state_.awaitResponse(state_.send(method, std::move(params)));
    if (envelope && envelope->isObject() && envelope->asObject().size() == 2 && memberCount(*envelope, "id") == 1) {
      if (const auto* result = envelope->find("result"); result && result->isObject() && result->asObject().size() == 1) {
        if (const auto* ok = result->find("ok")) {
          if (auto value = decode(*ok)) return R::Ok(std::move(*value));
        } else if (const auto* err = result->find("err")) {
          if (auto error = codec::decodeImportError(*err, start)) return R::Err(*error);
        }
      } else if (const auto* error = envelope->find("error"); error && error->isObject() &&
                 error->asObject().size() == 2 && memberCount(*error, "code") == 1 &&
                 memberCount(*error, "message") == 1 && legacyAssetRefusal(*error)) {
        return R::Err(ca::ImportError::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(ca::ImportError::Unavailable);
  }

  template<class T, class Decode>
  Result<T, ca::MaterialError> materialRequest(std::string_view method, Value params, Decode decode) const {
    using E = ca::MaterialError;
    using R = Result<T, E>;
    const auto envelope = state_.awaitResponse(state_.send(method, std::move(params)));
    if (envelope && envelope->isObject() && envelope->asObject().size() == 2 && memberCount(*envelope, "id") == 1 &&
        memberCount(*envelope, "result") + memberCount(*envelope, "error") == 1) {
      if (const auto* result = envelope->find("result")) {
        if (result->isObject() && result->asObject().size() == 1) {
          if (const auto* ok = result->find("ok")) {
            if (auto value = decode(*ok)) return R::Ok(std::move(*value));
          } else if (const auto* err = result->find("err")) {
            if (auto error = ca::decodeMaterialError(*err);
                error && (*error != E::Unsupported || (!method.ends_with("WithMaps") && !method.ends_with("WithMetallicRoughness") && !method.ends_with("WithOcclusion") && !method.ends_with("WithCombinedMaps")))) return R::Err(*error);
          }
        }
      } else if (const auto* error = envelope->find("error"); error &&
                 error->isObject() && error->asObject().size() == 2 &&
                 memberCount(*error, "code") == 1 && memberCount(*error, "message") == 1 &&
                 legacyAssetRefusal(*error)) {
        return R::Err(E::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(E::Unavailable);
  }

  template<class T, class E, class Decode>
  Result<T, E> jobRequest(std::string_view method, Value params, bool start,
                         std::optional<E> (*decodeError)(const Value&, bool), Decode decode) const {
    using R = Result<T, E>;
    const auto envelope = state_.awaitResponse(state_.send(method, std::move(params)));
    if (envelope) {
      const auto* result = envelope->find("result");
      const auto* error = envelope->find("error");
      if (result && !error) {
        const auto* ok = result->find("ok");
        const auto* err = result->find("err");
        if (ok && !err) { if (auto v = decode(*ok)) return R::Ok(std::move(*v)); }
        if (err && !ok) { if (auto e = decodeError(*err, start)) return R::Err(*e); }
      } else if (error && !result) {
        const auto* code = error->find("code");
        const bool reimport = method == "assets.staticGroupReimportReview" || method == "assets.commitStaticGroupReimport";
        if (legacyAssetRefusal(*error) || (reimport && code && code->isString() && code->asString() == "UnknownMethod"))
          return R::Err(E::Unsupported);
      }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(E::Unavailable);
  }
  template<class T, class Decode> Result<T, ca::AssetError> query(std::string_view method, Value params, Decode decode) const {
    using R = Result<T, ca::AssetError>;
    const auto v = state_.call(method, std::move(params));
    if (v) {
      const auto* ok = v->find("ok"); const auto* err = v->find("err");
      if (ok && !err) { if (auto d = decode(*ok)) return R::Ok(std::move(*d)); }
      if (err && !ok) { if (auto e = codec::decodeAssetError(*err)) return R::Err(*e); }
    }
    state_.fail(RemoteError::ProtocolError);
    return R::Err(ca::AssetError::CatalogUnavailable);
  }
  RemoteSession::State& state_;
};

// Plan 0065 P6 (ADR-0130 D3): AuthoringConnection over the wire (authoring.*).
// Each call is one request; refusals arrive in band.
}  // namespace

RemoteSession::RemoteSession(std::unique_ptr<State> state) : state_(std::move(state)) {}

RemoteSession::~RemoteSession() = default;

atlantis::connection::RuntimeConnection& RemoteSession::connection() noexcept { return *state_->connection; }

atlantis::connection::RuntimeControl& RemoteSession::control() noexcept { return *state_->control; }

atlantis::connection::AuthoringConnection& RemoteSession::authoring() noexcept { return *state_->authoring; }

connection::AssetConnection& RemoteSession::assets() noexcept {
  if (!state_->assets) state_->assets = std::make_unique<RemoteAssets>(*state_);
  return *state_->assets;
}

const atlantis::asset_system::AssetGuid& RemoteSession::scene() const noexcept { return state_->scene; }

std::optional<RemoteError> RemoteSession::failure() const noexcept { return state_->failure; }

std::vector<atlantis::Result<std::vector<schema::TypeId>, access::AccessError>> RemoteSession::listComponents(
    std::span<const EntityGuid> entities) {
  std::vector<std::uint64_t> ids;
  ids.reserve(entities.size());
  for (const EntityGuid& entity : entities) ids.push_back(state_->send("connection.listComponents", entityParams(entity)));
  auto& connection = static_cast<RemoteConnection&>(*state_->connection);
  std::vector<ComponentsResult> out;
  out.reserve(ids.size());
  for (const std::uint64_t id : ids) out.push_back(connection.decodeComponents(state_->awaitResult(id)));
  return out;
}

std::vector<atlantis::Result<access::PropertyValue, access::AccessError>> RemoteSession::getProperties(
    std::span<const access::PropertyAddress> addresses) {
  std::vector<std::uint64_t> ids;
  ids.reserve(addresses.size());
  for (const access::PropertyAddress& address : addresses) {
    ids.push_back(state_->send("connection.getProperty", addressParams(address)));
  }
  auto& connection = static_cast<RemoteConnection&>(*state_->connection);
  std::vector<PropertyResult> out;
  out.reserve(ids.size());
  for (const std::uint64_t id : ids) out.push_back(connection.decodeProperty(state_->awaitResult(id)));
  return out;
}

atlantis::Result<std::unique_ptr<RemoteSession>, RemoteError> connectRemote(const SessionInfo& session,
                                                                           RemoteOptions options) {
  using ResultT = atlantis::Result<std::unique_ptr<RemoteSession>, RemoteError>;
  auto socket = os::connectLoopback(session.port, options.connectTimeoutMilliseconds);
  if (socket.isErr()) return ResultT::Err(RemoteError::ConnectFailed);
  auto state = std::make_unique<RemoteSession::State>(
      LineChannel(std::move(socket.value()), kMaxResponseLineBytes, kMaxPendingRequestBytes), std::move(options));

  Value hello = Value::object();
  hello.set("protocol", Value::string(std::string(kProtocol)));
  hello.set("token", Value::string(session.token));
  const std::optional<Value> response = state->awaitResponse(state->send("hello", std::move(hello)));
  if (!response) return ResultT::Err(state->failure.value_or(RemoteError::Disconnected));
  if (const Value* error = response->find("error")) {
    const Value* code = error->find("code");
    if (code != nullptr && code->isString() && code->asString() == "BadToken") return ResultT::Err(RemoteError::BadToken);
    if (code != nullptr && code->isString() && code->asString() == "WrongProtocol") {
      return ResultT::Err(RemoteError::WrongProtocol);
    }
    return ResultT::Err(RemoteError::ProtocolError);
  }
  const Value* result = response->find("result");
  const Value* scene = result != nullptr ? result->find("scene") : nullptr;
  const auto sceneGuid = scene != nullptr ? codec::decodeAsset(*scene) : std::nullopt;
  if (!sceneGuid) return ResultT::Err(RemoteError::ProtocolError);
  state->scene = *sceneGuid;

  const std::optional<Value> schema = state->call("connection.schema");
  if (!schema || !state->schema.decode(*schema)) return ResultT::Err(state->failure.value_or(RemoteError::ProtocolError));
  state->connection = std::make_unique<RemoteConnection>(*state);
  state->control = detail::makeRemoteControl(*state);
  state->authoring = detail::makeRemoteAuthoring(*state);
  return ResultT::Ok(std::make_unique<RemoteSession>(std::move(state)));
}

}  // namespace atlantis::remote
