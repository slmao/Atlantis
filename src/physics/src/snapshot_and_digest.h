#pragma once

#include <atlantis/physics/physics_types.h>
#include <atlantis/result.h>

#include "contact_reconciler.h"

#include <cstdint>
#include <span>
#include <vector>

namespace atlantis::physics::detail {

inline constexpr std::uint32_t kApsnHeaderBytes = 64u;
inline constexpr std::uint32_t kApsnFlagHasStepped = 1u << 0;

// Deterministic incremental 64-bit FNV-1a hasher with IEEE-754 -0.0f canonicalization (Spec 0361 R3 / ADR 0395 D3).
class Fnv1a64 {
 public:
  void updateBytes(const void* data, std::size_t size) noexcept;
  void updateU8(std::uint8_t v) noexcept;
  void updateU32(std::uint32_t v) noexcept;
  void updateI32(std::int32_t v) noexcept;
  void updateU64(std::uint64_t v) noexcept;
  void updateFloat(float v) noexcept;
  void updateFloat3(const std::array<float, 3>& v) noexcept;
  void updateFloat4(const std::array<float, 4>& v) noexcept;
  void updateEntityRef(const EntityRef& e) noexcept;
  [[nodiscard]] std::uint64_t value() const noexcept { return hash_; }

 private:
  std::uint64_t hash_ = 14695981039346656037ull;
};

// Little-endian binary serializer with explicit field writes (zero struct-padding UB).
class BinaryWriter {
 public:
  explicit BinaryWriter(std::vector<std::uint8_t>& out) noexcept : out_(out) {}

  void writeU8(std::uint8_t v);
  void writeU16(std::uint16_t v);
  void writeU32(std::uint32_t v);
  void writeI32(std::int32_t v);
  void writeU64(std::uint64_t v);
  void writeFloat(float v);
  void writeFloat3(const std::array<float, 3>& v);
  void writeFloat4(const std::array<float, 4>& v);
  void writeBytes(const void* data, std::size_t size);
  void writeEntityRef(const EntityRef& e);
  void writeBodyHandleNoWorld(const BodyHandle& h);

 private:
  std::vector<std::uint8_t>& out_;
};

// Bounds-checked little-endian binary reader (never allocates unbounded memory on corrupt input).
class BinaryReader {
 public:
  explicit BinaryReader(std::span<const std::uint8_t> data) noexcept : data_(data) {}

  [[nodiscard]] bool ok() const noexcept { return !failed_; }
  [[nodiscard]] std::size_t remaining() const noexcept { return failed_ ? 0u : (data_.size() - pos_); }
  [[nodiscard]] bool atEnd() const noexcept { return !failed_ && pos_ == data_.size(); }

  [[nodiscard]] std::uint8_t readU8() noexcept;
  [[nodiscard]] std::uint16_t readU16() noexcept;
  [[nodiscard]] std::uint32_t readU32() noexcept;
  [[nodiscard]] std::int32_t readI32() noexcept;
  [[nodiscard]] std::uint64_t readU64() noexcept;
  [[nodiscard]] float readFloat() noexcept;
  [[nodiscard]] std::array<float, 3> readFloat3() noexcept;
  [[nodiscard]] std::array<float, 4> readFloat4() noexcept;
  bool readBytes(void* dst, std::size_t size) noexcept;
  [[nodiscard]] EntityRef readEntityRef() noexcept;
  [[nodiscard]] BodyHandle readBodyHandleNoWorld(std::uint32_t worldId) noexcept;

 private:
  std::span<const std::uint8_t> data_;
  std::size_t pos_ = 0u;
  bool failed_ = false;
};

[[nodiscard]] bool resolveWorkerThreadCount(std::uint32_t requested,
                                            std::uint32_t maxAllowed,
                                            std::uint32_t& outResolved) noexcept;

[[nodiscard]] PhysicsDeterminismInfo buildDeterminismInfo(std::uint32_t workerThreadCount);

void writeApsnHeader(std::span<std::uint8_t> dst64, const SnapshotInfo& info) noexcept;

[[nodiscard]] Result<SnapshotInfo, PhysicsError> parseAndValidateApsnSnapshot(
    std::span<const std::uint8_t> snapshot);

void serializeReconcilerState(BinaryWriter& writer, const ReconcilerSnapshotState& state);

[[nodiscard]] bool deserializeReconcilerState(BinaryReader& reader,
                                              std::uint32_t targetWorldId,
                                              ReconcilerSnapshotState& outState);

}  // namespace atlantis::physics::detail
