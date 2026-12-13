#include <atlantis/remote/remote_client.h>

#include <atlantis/assert.h>

#include "codec.h"
#include "line_channel.h"
#include "os/socket.h"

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

struct RemoteSession::State {
  State(LineChannel&& line, RemoteOptions remoteOptions)
      : channel(std::move(line)), options(std::move(remoteOptions)) {}

  LineChannel channel;
  RemoteOptions options;
  std::uint64_t nextId = 1;
  std::map<std::uint64_t, Value> responses;  // by id: arrived, not yet taken
  std::optional<RemoteError> failure;
  atlantis::asset_system::AssetGuid scene;
  codec::OwnedSchema schema;
  std::unique_ptr<atlantis::connection::RuntimeConnection> connection;
  std::unique_ptr<atlantis::connection::RuntimeControl> control;
  std::unique_ptr<atlantis::connection::AuthoringConnection> authoring;  // Plan 0065
  std::unique_ptr<connection::AssetConnection> assets;
  codec::OwnedSchema authoringSchema;                                     // fetched at its first use
  bool authoringSchemaFetched = false;

  void fail(RemoteError error) {
    if (!failure) failure = error;
  }

  // Queues one request; its id, or 0 after a failure.
  std::uint64_t send(std::string_view method, Value params) {
    if (failure) return 0;
    const std::uint64_t id = nextId++;
    Value request = Value::object();
    request.set("id", Value::number(id));
    request.set("method", Value::string(std::string(method)));
    request.set("params", std::move(params));
    if (!channel.queue(json::write(request))) {
      fail(RemoteError::ProtocolError);
      return 0;
    }
    return id;
  }

  // Takes in every complete response line; false if the channel failed.
  bool receive() {
    std::vector<std::string> lines;
    const LineChannel::ReadStatus status = channel.read(lines);
    for (const std::string& line : lines) {
      auto parsed = json::parse(line);
      std::uint64_t id = 0;
      if (parsed.isErr() || !parsed.value().isObject() || parsed.value().find("id") == nullptr ||
          !parsed.value().find("id")->toUInt64(id)) {
        fail(RemoteError::ProtocolError);
        return false;
      }
      responses.insert_or_assign(id, std::move(parsed.value()));
    }
    if (status != LineChannel::ReadStatus::Ok) {
      fail(status == LineChannel::ReadStatus::Closed ? RemoteError::Disconnected : RemoteError::ProtocolError);
      return false;
    }
    return true;
  }

  // The whole response object for `id`, once it arrives; nullopt on failure.
  std::optional<Value> awaitResponse(std::uint64_t id) {
    if (failure || id == 0) return std::nullopt;
    const auto deadline =
        std::chrono::steady_clock::now() + std::chrono::milliseconds(options.responseTimeoutMilliseconds);
    while (true) {
      if (const auto found = responses.find(id); found != responses.end()) {
        Value response = std::move(found->second);
        responses.erase(found);
        return response;
      }
      if (!channel.flush()) {
        fail(RemoteError::Disconnected);
        return std::nullopt;
      }
      const bool alive = receive();
      if (responses.count(id) != 0) continue;
      if (!alive) return std::nullopt;
      const auto now = std::chrono::steady_clock::now();
      if (now >= deadline) {
        fail(RemoteError::Timeout);
        return std::nullopt;
      }
      if (options.whileWaiting) {
        options.whileWaiting();
      } else {
        const auto remaining = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - now).count();
        (void)os::waitReadable(channel.socket(), static_cast<int>(std::min<long long>(remaining, 50)));
      }
    }
  }

  // The result of `id`; nullopt (and a failure) for an error response.
  std::optional<Value> awaitResult(std::uint64_t id) {
    std::optional<Value> response = awaitResponse(id);
    if (!response) return std::nullopt;
    if (const Value* result = response->find("result")) return *result;
    fail(RemoteError::ProtocolError);
    return std::nullopt;
  }

  std::optional<Value> call(std::string_view method, Value params = Value::object()) {
    return awaitResult(send(method, std::move(params)));
  }
};

namespace {

// Decodes an in-band {"ok":...}/{"err":"..."} result.
template <typename T, typename E, typename DecodeOk, typename DecodeErr>
[[nodiscard]] std::optional<atlantis::Result<T, E>> decodeInBand(const Value& value, DecodeOk decodeOk,
                                                                  DecodeErr decodeErr) {
  if (const Value* ok = value.find("ok")) {
    std::optional<T> decoded = decodeOk(*ok);
    if (!decoded) return std::nullopt;
    return atlantis::Result<T, E>::Ok(std::move(*decoded));
  }
  if (const Value* err = value.find("err")) {
    const std::optional<E> decoded = decodeErr(*err);
    if (!decoded) return std::nullopt;
    return atlantis::Result<T, E>::Err(*decoded);
  }
  return std::nullopt;
}

[[nodiscard]] std::optional<std::vector<schema::TypeId>> decodeTypeIds(const Value& value) {
  if (!value.isArray()) return std::nullopt;
  std::vector<schema::TypeId> out;
  for (const Value& item : value.asArray()) {
    const auto id = codec::decodeTypeId(item);
    if (!id) return std::nullopt;
    out.push_back(*id);
  }
  return out;
}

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
class RemoteControl final : public atlantis::connection::RuntimeControl {
 public:
  explicit RemoteControl(RemoteSession::State& state) : state_(&state) {}

  atlantis::connection::RuntimeStatus status() override {
    const auto result = state_->call("control.status");
    const auto status = result ? codec::decodeStatus(*result) : std::nullopt;
    if (!status) {
      state_->fail(RemoteError::ProtocolError);
      return {};
    }
    return *status;
  }
  void pause() override { (void)state_->call("control.pause"); }
  atlantis::connection::DirectionalShadowDiagnosticResult captureDirectionalShadowDiagnostic(
      const atlantis::connection::DirectionalShadowDiagnosticRequest& request) override {
    using R = atlantis::connection::DirectionalShadowDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsDirectionalShadowDiagnosticCapture) return R::Err(E::Unsupported);
    const auto wire = state_->call("control.captureDirectionalShadowDiagnostic", codec::encode(request));
    if (!wire) return R::Err(E::CaptureFailed);
    if (wire->isObject() && wire->asObject().size() == 1) {
      if (const auto* ok = wire->find("ok"))
        if (auto pair = codec::decodeDirectionalShadowDiagnosticPair(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = wire->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::CaptureFailed);
  }
  atlantis::connection::MaterialDiagnosticResult captureMaterialDiagnostic(
      const atlantis::connection::MaterialDiagnosticRequest& request) override {
    using R = atlantis::connection::MaterialDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsMaterialDiagnosticCapture) return R::Err(E::Unsupported);
    const auto wire = state_->call("control.captureMaterialDiagnostic", codec::encode(request));
    if (!wire) return R::Err(E::CaptureFailed);
    if (wire->isObject() && wire->asObject().size() == 1) {
      if (const auto* ok = wire->find("ok"))
        if (auto pair = codec::decodeMaterialDiagnosticPair(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = wire->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::CaptureFailed);
  }
  atlantis::connection::GlassBindingPickResult pickGlassMaterialBinding(
      const atlantis::connection::GlassObservation& observation) override {
    using R = atlantis::connection::GlassBindingPickResult;
    using E = atlantis::connection::MaterialBindingPickError;
    if (!observation.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsGlassDiagnosticCapture)
      return R::Err(state_->failure ? E::TransportFailure : E::Unsupported);
    const auto id = state_->send("control.pickGlassMaterialBinding", codec::encode(observation));
    const auto envelope = state_->awaitResponse(id);
    if (!envelope) return R::Err(state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure);
    const auto* result = envelope->find("result");
    if (result && !envelope->find("error") && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto pick = codec::decodeGlassBindingPick(*ok, observation)) return R::Ok(std::move(*pick));
      if (const auto* err = result->find("err"))
        if (auto failure = codec::decodeMaterialBindingPickError(*err)) return R::Err(*failure);
    }
    if (!result && envelope->find("error")) return R::Err(E::RpcFailure);
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::ProtocolFailure);
  }

  atlantis::connection::GlassDiagnosticResult captureGlassDiagnostic(
      const atlantis::connection::GlassDiagnosticRequest& request) override {
    using R = atlantis::connection::GlassDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.observation.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsGlassDiagnosticCapture)
      return R::Err(state_->failure ? E::Unavailable : E::Unsupported);
    const auto id = state_->send("control.captureGlassDiagnostic", codec::encode(request));
    if (id == 0) return R::Err(E::Unavailable);
    const auto envelope = state_->awaitResponse(id);
    const auto* result = envelope ? envelope->find("result") : nullptr;
    if (result && !envelope->find("error") && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto pair = codec::decodeGlassDiagnosticPair(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = result->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
      state_->fail(RemoteError::ProtocolError);
    }
    return R::Err(E::OutcomeUnknown);
  }

  atlantis::connection::MetallicEnvironmentDiagnosticResult captureMetallicEnvironmentDiagnostic(
      const atlantis::connection::MetallicEnvironmentDiagnosticRequest& request) override {
    using R = atlantis::connection::MetallicEnvironmentDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsMetallicEnvironmentDiagnosticCapture)
      return R::Err(state_->failure ? E::Unavailable : E::Unsupported);
    const auto id = state_->send("control.captureMetallicEnvironmentDiagnostic", codec::encode(request));
    if (id == 0) return R::Err(E::Unavailable);
    const auto envelope = state_->awaitResponse(id);
    const auto* result = envelope ? envelope->find("result") : nullptr;
    if (result && !envelope->find("error") && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto pair = codec::decodeMetallicEnvironmentDiagnosticTriplet(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = result->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
      state_->fail(RemoteError::ProtocolError);
    }
    return R::Err(E::OutcomeUnknown);
  }

  atlantis::connection::NormalRoughnessDiagnosticResult captureNormalRoughnessDiagnostic(
      const atlantis::connection::NormalRoughnessDiagnosticRequest& request) override {
    using R = atlantis::connection::NormalRoughnessDiagnosticResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    if (!status().supportsNormalRoughnessDiagnosticCapture) return R::Err(E::Unsupported);
    const auto wire = state_->call("control.captureNormalRoughnessDiagnostic", codec::encode(request));
    if (!wire) return R::Err(E::CaptureFailed);
    if (wire->isObject() && wire->asObject().size() == 1) {
      if (const auto* ok = wire->find("ok"))
        if (auto pair = codec::decodeNormalRoughnessDiagnosticTriplet(*ok, request)) return R::Ok(std::move(*pair));
      if (const auto* err = wire->find("err"))
        if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::CaptureFailed);
  }
  atlantis::connection::RenderLookCaptureResult captureRenderLook(
      const atlantis::connection::RenderLookCaptureRequest& request) override {
    using R = atlantis::connection::RenderLookCaptureResult;
    using E = atlantis::connection::RenderLookCaptureError;
    if (!request.extent.valid()) return R::Err(E::InvalidRequest);
    const auto capabilities = status();
    if (!capabilities.supportsRenderLookCapture ||
        (request.extent != atlantis::connection::RenderLookExtent{} && !capabilities.supportsRenderLookCaptureExtent))
      return R::Err(E::Unsupported);
    const auto wire = state_->call("control.captureRenderLook", codec::encode(request));
    if (!wire || !wire->isObject() || wire->asObject().size() != 1) return R::Err(E::CaptureFailed);
    if (const auto* ok = wire->find("ok"))
      if (auto pair = codec::decodeRenderLookCapturedPair(*ok, request)) return R::Ok(std::move(*pair));
    if (const auto* err = wire->find("err"))
      if (const auto failure = codec::decodeRenderLookCaptureError(*err)) return R::Err(*failure);
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::CaptureFailed);
  }
  void resume() override { (void)state_->call("control.resume"); }
  void step(atlantis::connection::StepRequest request,
            std::function<void(atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>)>
                done) override {
    using ResultT = atlantis::Result<atlantis::connection::FrameReport, atlantis::connection::ControlError>;
    Value params = Value::object();
    params.set("request", codec::encode(request));
    const auto result = state_->call("control.step", std::move(params));
    const auto decoded = result ? decodeInBand<atlantis::connection::FrameReport, atlantis::connection::ControlError>(
                                      *result, &codec::decodeFrameReport, &codec::decodeControlError)
                                : std::nullopt;
    if (!decoded) {
      state_->fail(RemoteError::ProtocolError);
      done(ResultT::Err(atlantis::connection::ControlError::Stopped));
      return;
    }
    done(*decoded);
  }
  void captureRenderDoc(atlantis::connection::RenderDocCaptureRequest request,
                        std::function<void(atlantis::connection::RenderDocCaptureResult)> done) override {
    using ResultT = atlantis::connection::RenderDocCaptureResult;
    using E = atlantis::connection::RenderDocCaptureError;
    Value params = Value::object();
    params.set("request", codec::encode(request));
    const auto envelope = state_->awaitResponse(state_->send("control.captureRenderDoc", std::move(params)));
    if (!envelope) {
      done(ResultT::Err(E::Stopped));
      return;
    }
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString() &&
          code->asString() == "BadRequest" && message->asString() == "unknown method control.captureRenderDoc") {
        done(ResultT::Err(E::Unsupported));
        return;
      }
      done(ResultT::Err(E::InvalidRequest));
      return;
    }
    const auto decoded = result
        ? decodeInBand<atlantis::connection::RenderDocCaptureReport, E>(
              *result, &codec::decodeRenderDocCaptureReport, &codec::decodeRenderDocCaptureError)
        : std::nullopt;
    if (!decoded) {
      state_->fail(RemoteError::ProtocolError);
      done(ResultT::Err(E::Stopped));
      return;
    }
    done(*decoded);
  }
  atlantis::connection::DiagnosticBatch diagnostics(std::uint64_t afterSequence, std::size_t max) override {
    Value params = Value::object();
    params.set("after", Value::number(afterSequence));
    params.set("max", Value::number(static_cast<std::uint64_t>(max)));
    const auto result = state_->call("control.diagnostics", std::move(params));
    const auto batch = result ? codec::decodeDiagnosticBatch(*result) : std::nullopt;
    if (!batch) {
      state_->fail(RemoteError::ProtocolError);
      return {};
    }
    return *batch;
  }
  // Spec 0064 / ADR-0128 D1, D2.
  void setViewportCamera(std::optional<atlantis::connection::ViewportCamera> camera) override {
    Value params = Value::object();
    params.set("camera", camera.has_value() ? codec::encode(*camera) : Value());
    (void)state_->call("control.setViewportCamera", std::move(params));
  }
  connection::PlaytestResult playtestView(const connection::PlaytestRequest& request,
                                         std::uint64_t) override {
    using R = connection::PlaytestResult;
    using E = connection::PlaytestError;
    constexpr std::string_view method = "control.playtestView";
    const auto envelope = state_->awaitResponse(state_->send(method, codec::encode(request)));
    if (!envelope) return R::Err(state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure);
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString())
        return R::Err(code->asString() == "BadRequest" && message->asString() == "unknown method control.playtestView"
                          ? E::Unsupported : E::RpcFailure);
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (const auto status = codec::decodePlaytestStatus(*ok)) return R::Ok(*status);
      if (const auto* err = result->find("err"))
        if (const auto failure = codec::decodePlaytestError(*err)) return R::Err(*failure);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::ProtocolFailure);
  }

  atlantis::connection::ViewportVisibilityResult viewportVisibility() override {
    return requestViewport<atlantis::connection::ViewportVisibilityResult>(
        "control.viewportVisibility", Value::object(), codec::decodeViewportVisibility);
  }

  atlantis::connection::ViewportVisibilityResult setViewportVisibility(atlantis::connection::ViewportStamp stamp,
      std::optional<atlantis::connection::ViewportPolicy> policy) override {
    using R = atlantis::connection::ViewportVisibilityResult;
    if (policy) {
      if (const auto error = atlantis::connection::validateViewportPolicy(*policy)) return R::Err({*error});
    }
    auto params = codec::encode(stamp);
    params.set("policy", policy ? codec::encode(*policy) : Value{});
    return requestViewport<R>("control.setViewportVisibility", std::move(params), [stamp, &policy](const auto& value) {
      auto result = codec::decodeViewportVisibility(value);
      if (!result || result->stamp.sceneGeneration != stamp.sceneGeneration || result->policy != policy ||
          result->owner != (policy ? atlantis::connection::ViewportOwner::Caller : atlantis::connection::ViewportOwner::None) ||
          result->stamp.revision < stamp.revision || (policy && result->stamp.revision == stamp.revision))
        return decltype(result){};
      return result;
    });
  }

  atlantis::connection::ViewportPickResult pickViewport(atlantis::connection::ViewportStamp stamp,
      atlantis::connection::ViewportPickKind kind, std::span<const atlantis::connection::Ray> rays) override {
    using namespace atlantis::connection;
    if (rays.empty() || rays.size() > (kind == ViewportPickKind::Alignment ? 2u : 1u) ||
        !std::ranges::all_of(rays, validAlignmentRay)) return ViewportPickResult::Err({ViewportVisibilityError::InvalidRequest});
    auto params = codec::encode(stamp);
    params.set("kind", Value::string(kind == ViewportPickKind::Alignment ? "Alignment" : "Selection"));
    auto items = Value::array();
    for (const auto& ray : rays) items.push(codec::encode(ray));
    params.set("rays", std::move(items));
    return requestViewport<ViewportPickResult>("control.pickViewport", std::move(params),
        [&](const auto& v) { return codec::decodeViewportPick(v, stamp, kind, rays); },
        kind == ViewportPickKind::Alignment ? rays.size() : 0);
  }

  atlantis::connection::ViewportRectangleResult pickViewportRectangle(
      const atlantis::connection::ViewportRectangleRequest& request) override {
    using namespace atlantis::connection;
    if (!request.valid()) return ViewportRectangleResult::Err({ViewportVisibilityError::InvalidRequest});
    return requestViewport<ViewportRectangleResult>("control.pickViewportRectangle", codec::encode(request),
        [&](const auto& value) { return codec::decodeViewportRectanglePick(value, request); });
  }

  atlantis::connection::MaterialBindingPickResult pickMaterialBinding(
      const atlantis::connection::MaterialBindingPickRequest& request) override {
    using R = atlantis::connection::MaterialBindingPickResult;
    using E = atlantis::connection::MaterialBindingPickError;
    if (!atlantis::connection::validMaterialBindingPick(request)) return R::Err(E::InvalidRequest);
    const auto envelope = state_->awaitResponse(state_->send("control.pickMaterialBinding", codec::encode(request)));
    if (!envelope) return R::Err(state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure);
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString())
        return R::Err(code->asString() == "BadRequest" && message->asString() == "unknown method control.pickMaterialBinding"
            ? E::Unsupported : E::RpcFailure);
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto decoded = codec::decodeMaterialBindingPick(*ok, request)) return R::Ok(std::move(*decoded));
      if (const auto* err = result->find("err"))
        if (const auto refusal = codec::decodeMaterialBindingPickError(*err)) return R::Err(*refusal);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err(E::ProtocolFailure);
  }

  atlantis::connection::AlignmentFacesResult pickAlignmentFaces(
      std::span<const atlantis::connection::Ray> rays) override {
    using R = atlantis::connection::AlignmentFacesResult;
    using E = atlantis::connection::AlignmentFaceError;
    if (rays.empty() || rays.size() > atlantis::connection::kAlignmentRayLimit ||
        !std::ranges::all_of(rays, atlantis::connection::validAlignmentRay)) return R::Err({E::InvalidRequest});
    auto params = Value::object();
    auto items = Value::array();
    for (const auto& ray : rays) items.push(codec::encode(ray));
    params.set("rays", std::move(items));
    const auto envelope = state_->awaitResponse(state_->send("control.pickAlignmentFaces", std::move(params)));
    if (!envelope)
      return R::Err({state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure});
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString())
        return R::Err({code->asString() == "BadRequest" && message->asString() == "unknown method control.pickAlignmentFaces"
            ? E::Unsupported : E::RpcFailure});
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto decoded = codec::decodeAlignmentFaces(*ok, rays)) return R::Ok(std::move(*decoded));
      if (const auto* err = result->find("err"))
        if (const auto refusal = codec::decodeAlignmentFaceFailure(*err, rays.size())) return R::Err(*refusal);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err({E::ProtocolFailure});
  }
  atlantis::connection::ViewportNavigationResult viewportNavigation(
      std::span<const atlantis::asset_system::EntityGuid> targets) override {
    using ResultT = atlantis::connection::ViewportNavigationResult;
    using Error = atlantis::connection::ViewportNavigationError;
    if (!atlantis::connection::validViewportNavigationTargets(targets)) return ResultT::Err({Error::InvalidRequest});
    Value params = Value::object();
    Value items = Value::array();
    for (const auto& target : targets) items.push(codec::encodeEntity(target));
    params.set("targets", std::move(items));
    const auto envelope = state_->awaitResponse(state_->send("control.viewportNavigation", std::move(params)));
    if (!envelope) {
      return ResultT::Err({state_->failure == RemoteError::ProtocolError ? Error::ProtocolFailure : Error::TransportFailure});
    }
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString()) {
        return ResultT::Err({code->asString() == "BadRequest" && message->asString() == "unknown method control.viewportNavigation"
                                ? Error::Unsupported : Error::RpcFailure});
      }
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok")) {
        const auto value = codec::decodeViewportNavigation(*ok);
        if (value && std::ranges::equal(targets, value->bounds, {}, std::identity{}, &atlantis::connection::ViewportBounds::entity)) {
          return ResultT::Ok(*value);
        }
      }
      if (const auto* err = result->find("err")) {
        const auto failure = codec::decodeViewportNavigationFailure(*err);
        if (failure && (!failure->target || std::ranges::find(targets, *failure->target) != targets.end())) {
          return ResultT::Err(*failure);
        }
      }
    }
    state_->fail(RemoteError::ProtocolError);
    return ResultT::Err({Error::ProtocolFailure});
  }
  // Spec 0066 / ADR-0132 D2.
  atlantis::Result<std::monostate, atlantis::connection::ControlError> setViewportOverlay(
      std::optional<atlantis::connection::ViewportOverlay> overlay) override {
    using ResultT = atlantis::Result<std::monostate, atlantis::connection::ControlError>;
    Value params = Value::object();
    params.set("overlay", overlay.has_value() ? codec::encode(*overlay) : Value());
    const auto result = state_->call("control.setViewportOverlay", std::move(params));
    if (result) {
      if (const Value* ok = result->find("ok"); ok != nullptr && ok->isNull()) return ResultT::Ok(std::monostate{});
      if (const Value* err = result->find("err"); err != nullptr) {
        if (const auto error = codec::decodeControlError(*err)) return ResultT::Err(*error);
      }
    }
    state_->fail(RemoteError::ProtocolError);
    return ResultT::Err(atlantis::connection::ControlError::Stopped);
  }
  atlantis::Result<std::optional<atlantis::connection::RayHit>, atlantis::connection::ControlError> raycast(
      const atlantis::connection::Ray& ray) override {
    using ResultT = atlantis::Result<std::optional<atlantis::connection::RayHit>, atlantis::connection::ControlError>;
    Value params = Value::object();
    params.set("ray", codec::encode(ray));
    const auto result = state_->call("control.raycast", std::move(params));
    if (result) {
      if (const Value* ok = result->find("ok"); ok != nullptr) {
        if (ok->isNull()) return ResultT::Ok(std::nullopt);
        if (const auto hit = codec::decodeRayHit(*ok)) return ResultT::Ok(*hit);
      } else if (const Value* err = result->find("err"); err != nullptr) {
        if (const auto error = codec::decodeControlError(*err)) return ResultT::Err(*error);
      }
    }
    state_->fail(RemoteError::ProtocolError);
    return ResultT::Err(atlantis::connection::ControlError::Stopped);
  }

 private:
  template <typename R, typename Decode>
  R requestViewport(std::string_view method, Value params, Decode decode, std::size_t rayCount = 0) {
    using E = atlantis::connection::ViewportVisibilityError;
    const auto envelope = state_->awaitResponse(state_->send(method, std::move(params)));
    if (!envelope) return R::Err({state_->failure == RemoteError::ProtocolError ? E::ProtocolFailure : E::TransportFailure});
    const auto* result = envelope->find("result");
    const auto* error = envelope->find("error");
    if (error && !result && error->isObject() && error->asObject().size() == 2) {
      const auto* code = error->find("code");
      const auto* message = error->find("message");
      if (code && code->isString() && message && message->isString())
        return R::Err({code->asString() == "BadRequest" && message->asString() == "unknown method " + std::string(method)
            ? E::Unsupported : E::RpcFailure});
    }
    if (result && !error && result->isObject() && result->asObject().size() == 1) {
      if (const auto* ok = result->find("ok"))
        if (auto value = decode(*ok)) return R::Ok(std::move(*value));
      if (const auto* err = result->find("err"))
        if (const auto refusal = codec::decodeViewportVisibilityFailure(*err, rayCount)) return R::Err(*refusal);
    }
    state_->fail(RemoteError::ProtocolError);
    return R::Err({E::ProtocolFailure});
  }

  RemoteSession::State* state_;
};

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
  state->control = std::make_unique<RemoteControl>(*state);
  state->authoring = std::make_unique<RemoteAuthoring>(*state);
  return ResultT::Ok(std::make_unique<RemoteSession>(std::move(state)));
}

}  // namespace atlantis::remote
