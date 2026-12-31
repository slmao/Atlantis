#include "snapshot_and_digest.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <thread>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Jolt.h>
#endif

namespace atlantis::physics::detail {

namespace {

inline constexpr std::uint8_t kApsnMagic[4] = {'A', 'P', 'S', 'N'};

[[nodiscard]] std::uint32_t canonicalFloatToBits(float v) noexcept {
  if (std::isnan(v)) return 0x7FC00000u;
  const float c = (v == 0.0f) ? 0.0f : v;
  std::uint32_t bits = 0u;
  std::memcpy(&bits, &c, sizeof(bits));
  return bits;
}

void writeCachedIdentity(BinaryWriter& w, const CachedBodyIdentity& id) {
  w.writeBodyHandleNoWorld(id.handle);
  w.writeEntityRef(id.entity);
  w.writeU32(id.tagId);
  w.writeU32(id.colliderId);
  w.writeU8(id.isTrigger ? 1u : 0u);
}

[[nodiscard]] CachedBodyIdentity readCachedIdentity(BinaryReader& r, std::uint32_t worldId) noexcept {
  CachedBodyIdentity id{};
  id.handle = r.readBodyHandleNoWorld(worldId);
  id.entity = r.readEntityRef();
  id.tagId = r.readU32();
  id.colliderId = r.readU32();
  id.isTrigger = (r.readU8() != 0u);
  return id;
}

}  // namespace

void Fnv1a64::updateBytes(const void* data, std::size_t size) noexcept {
  const auto* bytes = static_cast<const std::uint8_t*>(data);
  for (std::size_t i = 0u; i < size; ++i) {
    hash_ ^= static_cast<std::uint64_t>(bytes[i]);
    hash_ *= 1099511628211ull;
  }
}

void Fnv1a64::updateU8(std::uint8_t v) noexcept { updateBytes(&v, 1u); }

void Fnv1a64::updateU32(std::uint32_t v) noexcept {
  const std::uint8_t b[4] = {
      static_cast<std::uint8_t>(v & 0xFFu),
      static_cast<std::uint8_t>((v >> 8u) & 0xFFu),
      static_cast<std::uint8_t>((v >> 16u) & 0xFFu),
      static_cast<std::uint8_t>((v >> 24u) & 0xFFu),
  };
  updateBytes(b, 4u);
}

void Fnv1a64::updateI32(std::int32_t v) noexcept { updateU32(static_cast<std::uint32_t>(v)); }

void Fnv1a64::updateU64(std::uint64_t v) noexcept {
  const std::uint8_t b[8] = {
      static_cast<std::uint8_t>(v & 0xFFu),
      static_cast<std::uint8_t>((v >> 8u) & 0xFFu),
      static_cast<std::uint8_t>((v >> 16u) & 0xFFu),
      static_cast<std::uint8_t>((v >> 24u) & 0xFFu),
      static_cast<std::uint8_t>((v >> 32u) & 0xFFu),
      static_cast<std::uint8_t>((v >> 40u) & 0xFFu),
      static_cast<std::uint8_t>((v >> 48u) & 0xFFu),
      static_cast<std::uint8_t>((v >> 56u) & 0xFFu),
  };
  updateBytes(b, 8u);
}

void Fnv1a64::updateFloat(float v) noexcept { updateU32(canonicalFloatToBits(v)); }

void Fnv1a64::updateFloat3(const std::array<float, 3>& v) noexcept {
  updateFloat(v[0]);
  updateFloat(v[1]);
  updateFloat(v[2]);
}

void Fnv1a64::updateFloat4(const std::array<float, 4>& v) noexcept {
  updateFloat(v[0]);
  updateFloat(v[1]);
  updateFloat(v[2]);
  updateFloat(v[3]);
}

void Fnv1a64::updateEntityRef(const EntityRef& e) noexcept {
  updateBytes(e.guid.bytes.data(), e.guid.bytes.size());
  updateU64(e.generation);
}

void BinaryWriter::writeU8(std::uint8_t v) { out_.push_back(v); }

void BinaryWriter::writeU16(std::uint16_t v) {
  out_.push_back(static_cast<std::uint8_t>(v & 0xFFu));
  out_.push_back(static_cast<std::uint8_t>((v >> 8u) & 0xFFu));
}

void BinaryWriter::writeU32(std::uint32_t v) {
  out_.push_back(static_cast<std::uint8_t>(v & 0xFFu));
  out_.push_back(static_cast<std::uint8_t>((v >> 8u) & 0xFFu));
  out_.push_back(static_cast<std::uint8_t>((v >> 16u) & 0xFFu));
  out_.push_back(static_cast<std::uint8_t>((v >> 24u) & 0xFFu));
}

void BinaryWriter::writeI32(std::int32_t v) { writeU32(static_cast<std::uint32_t>(v)); }

void BinaryWriter::writeU64(std::uint64_t v) {
  writeU32(static_cast<std::uint32_t>(v & 0xFFFFFFFFu));
  writeU32(static_cast<std::uint32_t>((v >> 32u) & 0xFFFFFFFFu));
}

void BinaryWriter::writeFloat(float v) {
  std::uint32_t bits = 0u;
  std::memcpy(&bits, &v, sizeof(bits));
  writeU32(bits);
}

void BinaryWriter::writeFloat3(const std::array<float, 3>& v) {
  writeFloat(v[0]);
  writeFloat(v[1]);
  writeFloat(v[2]);
}

void BinaryWriter::writeFloat4(const std::array<float, 4>& v) {
  writeFloat(v[0]);
  writeFloat(v[1]);
  writeFloat(v[2]);
  writeFloat(v[3]);
}

void BinaryWriter::writeBytes(const void* data, std::size_t size) {
  if (size == 0u) return;
  const auto* p = static_cast<const std::uint8_t*>(data);
  out_.insert(out_.end(), p, p + size);
}

void BinaryWriter::writeEntityRef(const EntityRef& e) {
  writeBytes(e.guid.bytes.data(), e.guid.bytes.size());
  writeU64(e.generation);
}

void BinaryWriter::writeBodyHandleNoWorld(const BodyHandle& h) {
  writeU8(h.isValid() ? 1u : 0u);
  writeU32(h.slot);
  writeU32(h.generation);
}

std::uint8_t BinaryReader::readU8() noexcept {
  if (failed_ || pos_ + 1u > data_.size()) {
    failed_ = true;
    return 0u;
  }
  return data_[pos_++];
}

std::uint16_t BinaryReader::readU16() noexcept {
  if (failed_ || pos_ + 2u > data_.size()) {
    failed_ = true;
    return 0u;
  }
  const std::uint16_t v = static_cast<std::uint16_t>(data_[pos_]) |
                          static_cast<std::uint16_t>(static_cast<std::uint16_t>(data_[pos_ + 1u]) << 8u);
  pos_ += 2u;
  return v;
}

std::uint32_t BinaryReader::readU32() noexcept {
  if (failed_ || pos_ + 4u > data_.size()) {
    failed_ = true;
    return 0u;
  }
  const std::uint32_t v = static_cast<std::uint32_t>(data_[pos_]) |
                          (static_cast<std::uint32_t>(data_[pos_ + 1u]) << 8u) |
                          (static_cast<std::uint32_t>(data_[pos_ + 2u]) << 16u) |
                          (static_cast<std::uint32_t>(data_[pos_ + 3u]) << 24u);
  pos_ += 4u;
  return v;
}

std::int32_t BinaryReader::readI32() noexcept { return static_cast<std::int32_t>(readU32()); }

std::uint64_t BinaryReader::readU64() noexcept {
  const std::uint64_t lo = readU32();
  const std::uint64_t hi = readU32();
  return lo | (hi << 32u);
}

float BinaryReader::readFloat() noexcept {
  const std::uint32_t bits = readU32();
  float v = 0.0f;
  std::memcpy(&v, &bits, sizeof(v));
  return v;
}

std::array<float, 3> BinaryReader::readFloat3() noexcept {
  const float x = readFloat();
  const float y = readFloat();
  const float z = readFloat();
  return {x, y, z};
}

std::array<float, 4> BinaryReader::readFloat4() noexcept {
  const float x = readFloat();
  const float y = readFloat();
  const float z = readFloat();
  const float w = readFloat();
  return {x, y, z, w};
}

bool BinaryReader::readBytes(void* dst, std::size_t size) noexcept {
  if (failed_ || size > data_.size() - pos_) {
    failed_ = true;
    return false;
  }
  if (size > 0u) {
    std::memcpy(dst, data_.data() + pos_, size);
    pos_ += size;
  }
  return true;
}

EntityRef BinaryReader::readEntityRef() noexcept {
  EntityRef e{};
  readBytes(e.guid.bytes.data(), e.guid.bytes.size());
  e.generation = readU64();
  return e;
}

BodyHandle BinaryReader::readBodyHandleNoWorld(std::uint32_t worldId) noexcept {
  const std::uint8_t valid = readU8();
  const std::uint32_t slot = readU32();
  const std::uint32_t gen = readU32();
  if (valid == 0u || gen == 0u) return BodyHandle{};
  return BodyHandle{worldId, slot, gen};
}

bool resolveWorkerThreadCount(std::uint32_t requested,
                              std::uint32_t maxAllowed,
                              std::uint32_t& outResolved) noexcept {
  if (requested == 0u) {
    outResolved = 0u;
    return true;
  }
  if (requested == kAutoPhysicsWorkerThreads) {
    const unsigned int hw = std::thread::hardware_concurrency();
    const std::uint32_t autoCount = (hw > 1u) ? static_cast<std::uint32_t>(hw - 1u) : 1u;
    outResolved = std::clamp(autoCount, 1u, maxAllowed);
    return true;
  }
  if (requested <= maxAllowed) {
    outResolved = requested;
    return true;
  }
  return false;
}

PhysicsDeterminismInfo buildDeterminismInfo(std::uint32_t workerThreadCount) {
  PhysicsDeterminismInfo info{};
  info.joltVersionMajor = 5u;
  info.joltVersionMinor = 7u;
  info.joltVersionPatch = 0u;
  info.workerThreadCount = workerThreadCount;
  info.joltCommitSha = "cf16769bb0ede9c45d57d06068ff0689e9702f5c";
#if defined(JPH_CROSS_PLATFORM_DETERMINISTIC)
  info.crossPlatformDeterministic = true;
#else
  info.crossPlatformDeterministic = false;
#endif
#if defined(JPH_DOUBLE_PRECISION)
  info.doublePrecision = true;
#else
  info.doublePrecision = false;
#endif
#if defined(_MSC_VER)
  info.compilerId = "msvc";
#elif defined(__clang__)
  info.compilerId = "clang";
#elif defined(__GNUC__)
  info.compilerId = "gcc";
#else
  info.compilerId = "unknown";
#endif
#if defined(__aarch64__) || defined(_M_ARM64)
  info.targetArch = "arm64";
#elif defined(__x86_64__) || defined(_M_X64)
  info.targetArch = "x86_64";
#else
  info.targetArch = "unknown";
#endif
#if defined(NDEBUG)
  info.buildConfig = "release";
#else
  info.buildConfig = "debug";
#endif
  return info;
}

void writeApsnHeader(std::span<std::uint8_t> dst64, const SnapshotInfo& info) noexcept {
  std::vector<std::uint8_t> tmp;
  tmp.reserve(kApsnHeaderBytes);
  BinaryWriter w(tmp);
  w.writeBytes(kApsnMagic, 4u);
  w.writeU16(static_cast<std::uint16_t>(info.formatVersion));
  w.writeU16(static_cast<std::uint16_t>(kApsnHeaderBytes));
  w.writeU32(info.flags | (info.hasStepped ? kApsnFlagHasStepped : 0u));
  w.writeU32(info.joltPayloadBytes);
  w.writeU64(info.topologyHash);
  w.writeU64(info.stepCount);
  w.writeU64(info.lastTickIndex);
  w.writeU64(info.stateDigest);
  w.writeU32(info.characterPayloadBytes);
  w.writeU32(info.atlantisPayloadBytes);
  w.writeU64(info.payloadChecksum);
  std::memcpy(dst64.data(), tmp.data(), kApsnHeaderBytes);
}

Result<SnapshotInfo, PhysicsError> parseAndValidateApsnSnapshot(std::span<const std::uint8_t> snapshot) {
  using R = Result<SnapshotInfo, PhysicsError>;
  if (snapshot.size() < kApsnHeaderBytes) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "APSN snapshot buffer is smaller than the 64-byte header."});
  }
  if (std::memcmp(snapshot.data(), kApsnMagic, 4u) != 0) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "APSN snapshot header magic mismatch."});
  }
  BinaryReader r(snapshot.subspan(4u, kApsnHeaderBytes - 4u));
  SnapshotInfo info{};
  info.formatVersion = r.readU16();
  info.headerSize = r.readU16();
  info.flags = r.readU32();
  info.hasStepped = (info.flags & kApsnFlagHasStepped) != 0u;
  info.joltPayloadBytes = r.readU32();
  info.topologyHash = r.readU64();
  info.stepCount = r.readU64();
  info.lastTickIndex = r.readU64();
  info.stateDigest = r.readU64();
  info.characterPayloadBytes = r.readU32();
  info.atlantisPayloadBytes = r.readU32();
  info.payloadChecksum = r.readU64();
  if (!r.ok() || info.headerSize != kApsnHeaderBytes) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "APSN snapshot has invalid header size."});
  }
  if (info.formatVersion != kSnapshotFormatVersion) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "Unsupported APSN snapshot formatVersion (expected " +
                                   std::to_string(kSnapshotFormatVersion) + ", got " +
                                   std::to_string(info.formatVersion) + ")."});
  }
  const std::uint64_t expectedTotal = static_cast<std::uint64_t>(kApsnHeaderBytes) +
                                      static_cast<std::uint64_t>(info.joltPayloadBytes) +
                                      static_cast<std::uint64_t>(info.characterPayloadBytes) +
                                      static_cast<std::uint64_t>(info.atlantisPayloadBytes);
  if (expectedTotal != snapshot.size()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "APSN snapshot byte length does not match header section sizes."});
  }
  Fnv1a64 checksum;
  checksum.updateBytes(snapshot.data() + kApsnHeaderBytes, snapshot.size() - kApsnHeaderBytes);
  if (checksum.value() != info.payloadChecksum) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "APSN snapshot payload checksum mismatch."});
  }
  return R::Ok(info);
}

void serializeReconcilerState(BinaryWriter& writer, const ReconcilerSnapshotState& state) {
  writer.writeU32(static_cast<std::uint32_t>(state.activeSubContacts.size()));
  for (const auto& [sk, geom] : state.activeSubContacts) {
    writer.writeBodyHandleNoWorld(sk.a);
    writer.writeBodyHandleNoWorld(sk.b);
    writer.writeU32(sk.subA);
    writer.writeU32(sk.subB);
    writer.writeFloat3(geom.point);
    writer.writeFloat3(geom.normal);
    writer.writeFloat(geom.penetrationDepth);
    writer.writeFloat(geom.normalImpulse);
  }
  writer.writeU32(static_cast<std::uint32_t>(state.prevActiveContactPairs.size()));
  for (const BodyPairKey& pk : state.prevActiveContactPairs) {
    writer.writeBodyHandleNoWorld(pk.a);
    writer.writeBodyHandleNoWorld(pk.b);
  }
  writer.writeU32(static_cast<std::uint32_t>(state.prevTriggerPairs.size()));
  for (const BodyPairKey& tk : state.prevTriggerPairs) {
    writer.writeBodyHandleNoWorld(tk.a);
    writer.writeBodyHandleNoWorld(tk.b);
  }
  writer.writeU32(static_cast<std::uint32_t>(state.pairIdentities.size()));
  for (const auto& [pk, ids] : state.pairIdentities) {
    writer.writeBodyHandleNoWorld(pk.a);
    writer.writeBodyHandleNoWorld(pk.b);
    writeCachedIdentity(writer, ids.first);
    writeCachedIdentity(writer, ids.second);
  }
  writer.writeU32(static_cast<std::uint32_t>(state.triggerPairIdentities.size()));
  for (const auto& [tk, ids] : state.triggerPairIdentities) {
    writer.writeBodyHandleNoWorld(tk.a);
    writer.writeBodyHandleNoWorld(tk.b);
    writeCachedIdentity(writer, ids.first);
    writeCachedIdentity(writer, ids.second);
  }
}

bool deserializeReconcilerState(BinaryReader& reader,
                                std::uint32_t targetWorldId,
                                ReconcilerSnapshotState& outState) {
  outState = {};
  const std::uint32_t subCount = reader.readU32();
  if (!reader.ok() || subCount > reader.remaining() / 58u) return false;
  outState.activeSubContacts.reserve(subCount);
  for (std::uint32_t i = 0u; i < subCount; ++i) {
    SubShapeContactKey sk{};
    sk.a = reader.readBodyHandleNoWorld(targetWorldId);
    sk.b = reader.readBodyHandleNoWorld(targetWorldId);
    sk.subA = reader.readU32();
    sk.subB = reader.readU32();
    ContactGeometry geom{};
    geom.point = reader.readFloat3();
    geom.normal = reader.readFloat3();
    geom.penetrationDepth = reader.readFloat();
    geom.normalImpulse = reader.readFloat();
    if (!reader.ok()) return false;
    outState.activeSubContacts.emplace_back(sk, geom);
  }

  const std::uint32_t prevContactCount = reader.readU32();
  if (!reader.ok() || prevContactCount > reader.remaining() / 18u) return false;
  outState.prevActiveContactPairs.reserve(prevContactCount);
  for (std::uint32_t i = 0u; i < prevContactCount; ++i) {
    BodyPairKey pk{};
    pk.a = reader.readBodyHandleNoWorld(targetWorldId);
    pk.b = reader.readBodyHandleNoWorld(targetWorldId);
    if (!reader.ok()) return false;
    outState.prevActiveContactPairs.push_back(pk);
  }

  const std::uint32_t prevTrigCount = reader.readU32();
  if (!reader.ok() || prevTrigCount > reader.remaining() / 18u) return false;
  outState.prevTriggerPairs.reserve(prevTrigCount);
  for (std::uint32_t i = 0u; i < prevTrigCount; ++i) {
    BodyPairKey tk{};
    tk.a = reader.readBodyHandleNoWorld(targetWorldId);
    tk.b = reader.readBodyHandleNoWorld(targetWorldId);
    if (!reader.ok()) return false;
    outState.prevTriggerPairs.push_back(tk);
  }

  const std::uint32_t pairIdCount = reader.readU32();
  if (!reader.ok() || pairIdCount > reader.remaining() / 90u) return false;
  outState.pairIdentities.reserve(pairIdCount);
  for (std::uint32_t i = 0u; i < pairIdCount; ++i) {
    BodyPairKey pk{};
    pk.a = reader.readBodyHandleNoWorld(targetWorldId);
    pk.b = reader.readBodyHandleNoWorld(targetWorldId);
    CachedBodyIdentity idA = readCachedIdentity(reader, targetWorldId);
    CachedBodyIdentity idB = readCachedIdentity(reader, targetWorldId);
    if (!reader.ok()) return false;
    outState.pairIdentities.emplace_back(pk, std::make_pair(idA, idB));
  }

  const std::uint32_t trigIdCount = reader.readU32();
  if (!reader.ok() || trigIdCount > reader.remaining() / 90u) return false;
  outState.triggerPairIdentities.reserve(trigIdCount);
  for (std::uint32_t i = 0u; i < trigIdCount; ++i) {
    BodyPairKey tk{};
    tk.a = reader.readBodyHandleNoWorld(targetWorldId);
    tk.b = reader.readBodyHandleNoWorld(targetWorldId);
    CachedBodyIdentity idA = readCachedIdentity(reader, targetWorldId);
    CachedBodyIdentity idB = readCachedIdentity(reader, targetWorldId);
    if (!reader.ok()) return false;
    outState.triggerPairIdentities.emplace_back(tk, std::make_pair(idA, idB));
  }
  return reader.ok();
}

}  // namespace atlantis::physics::detail
