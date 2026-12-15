#pragma once

#include <atlantis/remote/remote_client.h>

#include "codec.h"
#include "line_channel.h"
#include "os/socket.h"

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <map>
#include <memory>
#include <optional>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace atlantis::remote {

struct RemoteSession::State {
  State(LineChannel&& line, RemoteOptions remoteOptions)
      : channel(std::move(line)), options(std::move(remoteOptions)) {}

  LineChannel channel;
  RemoteOptions options;
  std::uint64_t nextId = 1;
  std::map<std::uint64_t, connection::json::Value> responses;  // by id: arrived, not yet taken
  std::optional<RemoteError> failure;
  atlantis::asset_system::AssetGuid scene;
  codec::OwnedSchema schema;
  std::unique_ptr<atlantis::connection::RuntimeConnection> connection;
  std::unique_ptr<atlantis::connection::RuntimeControl> control;
  std::unique_ptr<atlantis::connection::AuthoringConnection> authoring;  // Plan 0065
  std::unique_ptr<connection::AssetConnection> assets;
  codec::OwnedSchema authoringSchema;  // fetched at its first use
  bool authoringSchemaFetched = false;

  void fail(RemoteError error) {
    if (!failure) failure = error;
  }

  // Queues one request; its id, or 0 after a failure.
  std::uint64_t send(std::string_view method, connection::json::Value params) {
    if (failure) return 0;
    const std::uint64_t id = nextId++;
    connection::json::Value request = connection::json::Value::object();
    request.set("id", connection::json::Value::number(id));
    request.set("method", connection::json::Value::string(std::string(method)));
    request.set("params", std::move(params));
    if (!channel.queue(connection::json::write(request))) {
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
      auto parsed = connection::json::parse(line);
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
  std::optional<connection::json::Value> awaitResponse(std::uint64_t id) {
    if (failure || id == 0) return std::nullopt;
    const auto deadline =
        std::chrono::steady_clock::now() + std::chrono::milliseconds(options.responseTimeoutMilliseconds);
    while (true) {
      if (const auto found = responses.find(id); found != responses.end()) {
        connection::json::Value response = std::move(found->second);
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
  std::optional<connection::json::Value> awaitResult(std::uint64_t id) {
    std::optional<connection::json::Value> response = awaitResponse(id);
    if (!response) return std::nullopt;
    if (const connection::json::Value* result = response->find("result")) return *result;
    fail(RemoteError::ProtocolError);
    return std::nullopt;
  }

  std::optional<connection::json::Value> call(std::string_view method,
                                              connection::json::Value params = connection::json::Value::object()) {
    return awaitResult(send(method, std::move(params)));
  }
};

namespace detail {

// Decodes an in-band {"ok":...}/{"err":"..."} result.
template <typename T, typename E, typename DecodeOk, typename DecodeErr>
[[nodiscard]] inline std::optional<atlantis::Result<T, E>> decodeInBand(const connection::json::Value& value,
                                                                        DecodeOk decodeOk, DecodeErr decodeErr) {
  if (const connection::json::Value* ok = value.find("ok")) {
    std::optional<T> decoded = decodeOk(*ok);
    if (!decoded) return std::nullopt;
    return atlantis::Result<T, E>::Ok(std::move(*decoded));
  }
  if (const connection::json::Value* err = value.find("err")) {
    const std::optional<E> decoded = decodeErr(*err);
    if (!decoded) return std::nullopt;
    return atlantis::Result<T, E>::Err(*decoded);
  }
  return std::nullopt;
}

[[nodiscard]] inline std::optional<std::vector<schema::TypeId>> decodeTypeIds(const connection::json::Value& value) {
  if (!value.isArray()) return std::nullopt;
  std::vector<schema::TypeId> out;
  for (const connection::json::Value& item : value.asArray()) {
    const auto id = codec::decodeTypeId(item);
    if (!id) return std::nullopt;
    out.push_back(*id);
  }
  return out;
}

[[nodiscard]] std::unique_ptr<atlantis::connection::RuntimeControl> makeRemoteControl(RemoteSession::State& state);
[[nodiscard]] std::unique_ptr<atlantis::connection::AuthoringConnection> makeRemoteAuthoring(
    RemoteSession::State& state);

}  // namespace detail

}  // namespace atlantis::remote
