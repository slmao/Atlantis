#include <atlantis/asset_system/vfx_artifact.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>
#include <unordered_set>

namespace atlantis::asset_system {
namespace {

constexpr std::array<std::byte, 4> kMagic{
    std::byte{'A'}, std::byte{'V'}, std::byte{'F'}, std::byte{'X'}};
constexpr std::size_t kHeaderSizeBytes = 32U;
constexpr std::size_t kMaxIdLength = 128U;

[[nodiscard]] bool isFiniteFloat(float v) noexcept {
  return std::isfinite(v);
}

void writeU8(std::vector<std::byte>& out, std::uint8_t value) {
  out.push_back(static_cast<std::byte>(value));
}

void writeU32(std::vector<std::byte>& out, std::uint32_t value) {
  out.push_back(static_cast<std::byte>(value & 0xFFU));
  out.push_back(static_cast<std::byte>((value >> 8U) & 0xFFU));
  out.push_back(static_cast<std::byte>((value >> 16U) & 0xFFU));
  out.push_back(static_cast<std::byte>((value >> 24U) & 0xFFU));
}

void writeF32(std::vector<std::byte>& out, float value) {
  std::uint32_t bits = 0;
  std::memcpy(&bits, &value, sizeof(bits));
  writeU32(out, bits);
}

void writeString(std::vector<std::byte>& out, std::string_view text) {
  writeU32(out, static_cast<std::uint32_t>(text.size()));
  for (char c : text) {
    out.push_back(static_cast<std::byte>(static_cast<unsigned char>(c)));
  }
}

class ByteReader {
 public:
  explicit ByteReader(std::span<const std::byte> data) noexcept : data_(data) {}

  [[nodiscard]] bool readU8(std::uint8_t& out) noexcept {
    if (offset_ + 1U > data_.size()) return false;
    out = std::to_integer<std::uint8_t>(data_[offset_]);
    offset_ += 1U;
    return true;
  }

  [[nodiscard]] bool readU32(std::uint32_t& out) noexcept {
    if (offset_ + 4U > data_.size()) return false;
    const auto b0 = static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(data_[offset_]));
    const auto b1 = static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(data_[offset_ + 1U]));
    const auto b2 = static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(data_[offset_ + 2U]));
    const auto b3 = static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(data_[offset_ + 3U]));
    out = b0 | (b1 << 8U) | (b2 << 16U) | (b3 << 24U);
    offset_ += 4U;
    return true;
  }

  [[nodiscard]] bool readF32(float& out) noexcept {
    std::uint32_t bits = 0;
    if (!readU32(bits)) return false;
    std::memcpy(&out, &bits, sizeof(out));
    return true;
  }

  [[nodiscard]] bool readString(std::string& out, std::size_t maxLen) {
    std::uint32_t len = 0;
    if (!readU32(len) || len > maxLen || offset_ + len > data_.size()) return false;
    out.resize(len);
    if (len > 0U) {
      std::memcpy(out.data(), data_.data() + offset_, len);
    }
    offset_ += len;
    return true;
  }

  [[nodiscard]] std::size_t remaining() const noexcept { return data_.size() - offset_; }

 private:
  std::span<const std::byte> data_;
  std::size_t offset_ = 0;
};

[[nodiscard]] bool validIdentifier(std::string_view s, std::size_t maxLen) noexcept {
  if (s.empty() || s.size() > maxLen) return false;
  for (char c : s) {
    const unsigned char uc = static_cast<unsigned char>(c);
    const bool ok = (uc >= 'a' && uc <= 'z') || (uc >= 'A' && uc <= 'Z') ||
                    (uc >= '0' && uc <= '9') || uc == '.' || uc == '_' || uc == '-';
    if (!ok) return false;
  }
  return true;
}

[[nodiscard]] bool usesF4Features(const VfxEmitterProgram& e) noexcept {
  if (e.renderMode == VfxRenderMode::Mesh || e.collisionMode != VfxCollisionMode::None ||
      e.meshShape != VfxMeshShape::None || e.turbulenceStrength != 0.0f ||
      e.vortexStrength != 0.0f || e.vortexPull != 0.0f) {
    return true;
  }
  for (const auto& rule : e.subEmitters) {
    if (rule.trigger == VfxSubEmitterTrigger::OnCollision) return true;
  }
  return false;
}

[[nodiscard]] bool usesF5Features(const VfxEmitterProgram& e) noexcept {
  return e.simulationTier != VfxSimulationTier::CpuDeterministic ||
         e.depthCollisionMode != VfxDepthCollisionMode::Off ||
         e.customMeshAssetGuid != AssetGuid{};
}

[[nodiscard]] atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeWithSchema(
    const VfxProgram& program, std::uint32_t schemaVersion) {
  using R = atlantis::Result<std::vector<std::byte>, VfxArtifactError>;
  const auto valid = validateVfxProgram(program);
  if (valid.isErr()) return R::Err(valid.error());

  if (schemaVersion == kVfxArtifactSchemaVersionV1) {
    for (const auto& e : program.emitters) {
      if (e.renderMode == VfxRenderMode::Ribbon || !e.subEmitters.empty() || e.triggeredOnly ||
          e.lightingInfluence != 0.0f || e.fogInfluence != 0.0f || usesF4Features(e) || usesF5Features(e)) {
        return R::Err(VfxArtifactError::InvalidEmitter);
      }
    }
  } else if (schemaVersion == kVfxArtifactSchemaVersionV2) {
    for (const auto& e : program.emitters) {
      if (!e.subEmitters.empty() || e.triggeredOnly || e.lightingInfluence != 0.0f || e.fogInfluence != 0.0f ||
          usesF4Features(e) || usesF5Features(e)) {
        return R::Err(VfxArtifactError::InvalidEmitter);
      }
    }
  } else if (schemaVersion == kVfxArtifactSchemaVersionV3) {
    for (const auto& e : program.emitters) {
      if (usesF4Features(e) || usesF5Features(e)) {
        return R::Err(VfxArtifactError::InvalidEmitter);
      }
    }
  } else if (schemaVersion == kVfxArtifactSchemaVersionV4) {
    for (const auto& e : program.emitters) {
      if (usesF5Features(e)) {
        return R::Err(VfxArtifactError::InvalidEmitter);
      }
    }
  } else if (schemaVersion != kVfxArtifactSchemaVersion) {
    return R::Err(VfxArtifactError::UnsupportedSchema);
  }

  std::vector<std::byte> out;
  out.reserve(512U + program.emitters.size() * 640U);

  // Header (32 B).
  out.insert(out.end(), kMagic.begin(), kMagic.end());
  writeU32(out, schemaVersion);
  writeU32(out, program.tickHz);
  writeU32(out, program.defaultSeed);
  writeU32(out, static_cast<std::uint32_t>(program.parameters.size()));
  writeU32(out, static_cast<std::uint32_t>(program.emitters.size()));
  writeU32(out, 0U);  // flags
  writeU32(out, 0U);  // reserved

  writeString(out, program.id);
  for (float v : program.boundsMin) writeF32(out, v);
  for (float v : program.boundsMax) writeF32(out, v);

  for (const auto& p : program.parameters) {
    writeString(out, p.id);
    writeU8(out, static_cast<std::uint8_t>(p.type));
    writeU8(out, 0U);
    writeU8(out, 0U);
    writeU8(out, 0U);
    for (float v : p.defaultValue) writeF32(out, v);
    writeF32(out, p.minValue);
    writeF32(out, p.maxValue);
  }

  for (const auto& e : program.emitters) {
    const std::uint32_t hash = e.stableHash != 0U ? e.stableHash : computeVfxStableHash(e.id);
    writeString(out, e.id);
    writeU32(out, hash);
    writeU8(out, e.enabled ? 1U : 0U);
    writeU8(out, static_cast<std::uint8_t>(e.space));
    writeU8(out, static_cast<std::uint8_t>(e.emitShape));
    writeU8(out, static_cast<std::uint8_t>(e.renderMode));
    writeU8(out, static_cast<std::uint8_t>(e.blendMode));
    writeU8(out, static_cast<std::uint8_t>(e.proceduralShape));
    writeU8(out, e.flipbookCols);
    writeU8(out, e.flipbookRows);

    writeU32(out, e.startTick);
    writeU32(out, e.burstCount);
    writeF32(out, e.ratePerSecond);
    writeU32(out, e.emitDurationTicks);
    writeU32(out, e.loopCount);
    writeU32(out, e.loopPeriodTicks);
    writeU32(out, e.capacity);

    for (float v : e.localOffset) writeF32(out, v);
    writeF32(out, e.shapeRadius);
    writeF32(out, e.coneAngleRadians);
    writeF32(out, e.speedMin);
    writeF32(out, e.speedMax);
    writeF32(out, e.tiltMinRadians);
    writeF32(out, e.tiltMaxRadians);
    writeU32(out, e.lifeTicksMin);
    writeU32(out, e.lifeTicksMax);
    writeF32(out, e.sizeMin);
    writeF32(out, e.sizeMax);
    writeF32(out, e.rotationMinRadians);
    writeF32(out, e.rotationMaxRadians);
    for (float v : e.baseColorRgba) writeF32(out, v);

    writeF32(out, e.hdrIntensity);
    for (float v : e.gravity) writeF32(out, v);
    writeF32(out, e.drag);
    writeF32(out, e.angularVelocityMin);
    writeF32(out, e.angularVelocityMax);
    writeF32(out, e.stretchFactor);
    writeF32(out, e.stretchMinLength);
    writeF32(out, e.flipbookFps);
    writeF32(out, e.buoyancy);
    for (float v : e.sizeOverLifeLut) writeF32(out, v);
    for (float v : e.colorOverLifeLut) writeF32(out, v);

    writeU32(out, e.textureSlotIndex);
    writeF32(out, e.intensityParamWeight);
    writeF32(out, e.tintParamWeight);
    writeU32(out, 0U);
    writeU32(out, 0U);

    if (schemaVersion >= kVfxArtifactSchemaVersionV2) {
      // Spec 0288 F2 extension block (32 B per emitter).
      writeU8(out, e.flipbookBlend ? 1U : 0U);
      writeU8(out, 0U);
      writeU8(out, 0U);
      writeU8(out, 0U);
      writeF32(out, e.softFadeMeters);
      writeU32(out, e.ribbonMaxPoints);
      writeF32(out, e.ribbonMinSegmentDist);
      writeF32(out, e.ribbonTeleportDist);
      writeF32(out, e.ribbonUvTileLength);
      writeF32(out, e.ribbonWidth);
      writeU32(out, 0U);
    }

    if (schemaVersion >= kVfxArtifactSchemaVersionV3) {
      // Spec 0289 F3 extension block (16 B header + 20 B per sub-emitter rule).
      writeU8(out, e.triggeredOnly ? 1U : 0U);
      writeU8(out, static_cast<std::uint8_t>(e.subEmitters.size()));
      writeU8(out, 0U);
      writeU8(out, 0U);
      writeF32(out, e.lightingInfluence);
      writeF32(out, e.fogInfluence);
      writeU32(out, 0U);
      for (const auto& rule : e.subEmitters) {
        writeU8(out, static_cast<std::uint8_t>(rule.trigger));
        writeU8(out, rule.inheritColor ? 1U : 0U);
        writeU8(out, 0U);
        writeU8(out, 0U);
        writeU32(out, rule.targetEmitterIndex);
        writeU32(out, rule.spawnCount);
        writeF32(out, rule.probability);
        writeF32(out, rule.inheritVelocity);
      }
    }

    if (schemaVersion >= kVfxArtifactSchemaVersionV4) {
      // Spec 0290 F4 extension block (64 B per emitter).
      writeU8(out, static_cast<std::uint8_t>(e.collisionMode));
      writeU8(out, static_cast<std::uint8_t>(e.meshShape));
      writeU8(out, 0U);
      writeU8(out, 0U);
      writeF32(out, e.turbulenceStrength);
      writeF32(out, e.turbulenceFrequency);
      writeF32(out, e.turbulenceScrollSpeed);
      writeF32(out, e.vortexStrength);
      writeF32(out, e.vortexPull);
      writeF32(out, e.collisionPlaneY);
      writeF32(out, e.collisionBounce);
      writeF32(out, e.collisionFriction);
      writeF32(out, e.collisionRadius);
      for (float v : e.meshScale) writeF32(out, v);
      for (float v : e.spinAxis) writeF32(out, v);
    }

    if (schemaVersion >= kVfxArtifactSchemaVersion) {
      // Spec 0291 F5 extension block (24 B per emitter).
      writeU8(out, static_cast<std::uint8_t>(e.simulationTier));
      writeU8(out, static_cast<std::uint8_t>(e.depthCollisionMode));
      writeU8(out, 0U);
      writeU8(out, 0U);
      writeF32(out, e.depthCollisionThickness);
      for (std::byte b : e.customMeshAssetGuid.bytes) out.push_back(b);
    }
  }

  return R::Ok(std::move(out));
}

}  // namespace

std::string_view toString(VfxArtifactError error) noexcept {
  switch (error) {
    case VfxArtifactError::TooSmall:
      return "TooSmall";
    case VfxArtifactError::BadMagic:
      return "BadMagic";
    case VfxArtifactError::UnsupportedSchema:
      return "UnsupportedSchema";
    case VfxArtifactError::MalformedData:
      return "MalformedData";
    case VfxArtifactError::InvalidParameter:
      return "InvalidParameter";
    case VfxArtifactError::InvalidEmitter:
      return "InvalidEmitter";
    case VfxArtifactError::InvalidValue:
      return "InvalidValue";
  }
  return "Unknown";
}

std::uint32_t computeVfxStableHash(std::string_view text) noexcept {
  std::uint32_t hash = 2166136261U;
  for (char c : text) {
    hash ^= static_cast<std::uint8_t>(c);
    hash *= 16777619U;
  }
  return hash == 0U ? 1U : hash;
}

std::array<float, kVfxCurveSampleCount * 4U> makeIdentityVfxColorLut() noexcept {
  std::array<float, kVfxCurveSampleCount * 4U> lut{};
  for (std::size_t i = 0; i < lut.size(); ++i) {
    lut[i] = 1.0f;
  }
  return lut;
}

atlantis::Result<bool, VfxArtifactError> validateVfxProgram(const VfxProgram& program) noexcept {
  using R = atlantis::Result<bool, VfxArtifactError>;
  if (!validIdentifier(program.id, kMaxIdLength)) return R::Err(VfxArtifactError::InvalidValue);
  // Spec 0302 R4 / ADR 0337 D3: V1 locks tickHz strictly to 60 Hz across CPU evaluator, GPU shader, and preview capture.
  if (program.tickHz != 60U) return R::Err(VfxArtifactError::InvalidValue);
  if (program.parameters.size() > kVfxMaxParameters) return R::Err(VfxArtifactError::InvalidParameter);
  if (program.emitters.empty() || program.emitters.size() > kVfxMaxEmitters) return R::Err(VfxArtifactError::InvalidEmitter);

  for (std::size_t i = 0; i < 3U; ++i) {
    if (!isFiniteFloat(program.boundsMin[i]) || !isFiniteFloat(program.boundsMax[i]) ||
        program.boundsMin[i] > program.boundsMax[i]) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
  }

  std::unordered_set<std::string_view> paramIds;
  paramIds.reserve(program.parameters.size());
  for (const auto& p : program.parameters) {
    if (!validIdentifier(p.id, 64U) || !paramIds.insert(p.id).second) {
      return R::Err(VfxArtifactError::InvalidParameter);
    }
    if (p.type != VfxParameterType::Float && p.type != VfxParameterType::LinearRgb) {
      return R::Err(VfxArtifactError::InvalidParameter);
    }
    if (!isFiniteFloat(p.minValue) || !isFiniteFloat(p.maxValue) || p.minValue > p.maxValue) {
      return R::Err(VfxArtifactError::InvalidParameter);
    }
    for (float v : p.defaultValue) {
      if (!isFiniteFloat(v)) return R::Err(VfxArtifactError::InvalidParameter);
    }
  }

  std::unordered_set<std::string_view> emitterIds;
  emitterIds.reserve(program.emitters.size());
  for (const auto& e : program.emitters) {
    if (!validIdentifier(e.id, 64U) || !emitterIds.insert(e.id).second) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.space != VfxSimulationSpace::World && e.space != VfxSimulationSpace::Local) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.emitShape != VfxEmitShape::Point && e.emitShape != VfxEmitShape::Sphere &&
        e.emitShape != VfxEmitShape::Cone) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.renderMode != VfxRenderMode::Billboard && e.renderMode != VfxRenderMode::StretchedBillboard &&
        e.renderMode != VfxRenderMode::Ribbon && e.renderMode != VfxRenderMode::Mesh) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.blendMode != VfxBlendMode::PremultipliedAlpha && e.blendMode != VfxBlendMode::Additive) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (static_cast<std::uint8_t>(e.proceduralShape) > static_cast<std::uint8_t>(VfxProceduralShape::SoftSmokePuff)) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.flipbookCols == 0U || e.flipbookCols > 32U || e.flipbookRows == 0U || e.flipbookRows > 32U) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.capacity == 0U || e.capacity > kVfxMaxEmitterCapacity || e.burstCount > kVfxMaxEmitterCapacity) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.loopCount != 1U && e.loopPeriodTicks == 0U) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (!isFiniteFloat(e.ratePerSecond) || e.ratePerSecond < 0.0f) return R::Err(VfxArtifactError::InvalidValue);
    if (e.lifeTicksMin == 0U || e.lifeTicksMax < e.lifeTicksMin) return R::Err(VfxArtifactError::InvalidValue);
    for (float v : e.localOffset) {
      if (!isFiniteFloat(v)) return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.shapeRadius) || e.shapeRadius < 0.0f) return R::Err(VfxArtifactError::InvalidValue);
    if (!isFiniteFloat(e.coneAngleRadians) || e.coneAngleRadians < 0.0f || e.coneAngleRadians > 3.1415927f) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.speedMin) || !isFiniteFloat(e.speedMax) || e.speedMin < 0.0f || e.speedMax < e.speedMin) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.tiltMinRadians) || !isFiniteFloat(e.tiltMaxRadians) || e.tiltMaxRadians < e.tiltMinRadians) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.sizeMin) || !isFiniteFloat(e.sizeMax) || e.sizeMin <= 0.0f || e.sizeMax < e.sizeMin) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.rotationMinRadians) || !isFiniteFloat(e.rotationMaxRadians) ||
        e.rotationMaxRadians < e.rotationMinRadians) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    for (std::size_t c = 0; c < 4U; ++c) {
      if (!isFiniteFloat(e.baseColorRgba[c]) || e.baseColorRgba[c] < 0.0f) return R::Err(VfxArtifactError::InvalidValue);
    }
    if (e.baseColorRgba[3] > 1.0f) return R::Err(VfxArtifactError::InvalidValue);
    if (!isFiniteFloat(e.hdrIntensity) || e.hdrIntensity < 0.0f) return R::Err(VfxArtifactError::InvalidValue);
    for (float g : e.gravity) {
      if (!isFiniteFloat(g)) return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.drag) || e.drag < 0.0f) return R::Err(VfxArtifactError::InvalidValue);
    if (!isFiniteFloat(e.angularVelocityMin) || !isFiniteFloat(e.angularVelocityMax) ||
        e.angularVelocityMax < e.angularVelocityMin) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.stretchFactor) || e.stretchFactor < 0.0f ||
        !isFiniteFloat(e.stretchMinLength) || e.stretchMinLength < 0.0f ||
        !isFiniteFloat(e.flipbookFps) || e.flipbookFps < 0.0f ||
        !isFiniteFloat(e.buoyancy)) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    for (float s : e.sizeOverLifeLut) {
      if (!isFiniteFloat(s) || s < 0.0f) return R::Err(VfxArtifactError::InvalidValue);
    }
    for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
      for (std::size_t c = 0; c < 4U; ++c) {
        const float v = e.colorOverLifeLut[i * 4U + c];
        if (!isFiniteFloat(v) || v < 0.0f) return R::Err(VfxArtifactError::InvalidValue);
        if (c == 3U && v > 1.0f) return R::Err(VfxArtifactError::InvalidValue);
      }
    }
    if (!isFiniteFloat(e.intensityParamWeight) || !isFiniteFloat(e.tintParamWeight)) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.softFadeMeters) || e.softFadeMeters < 0.0f) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (e.ribbonMaxPoints < 2U || e.ribbonMaxPoints > kVfxMaxRibbonPoints) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (!isFiniteFloat(e.ribbonMinSegmentDist) || e.ribbonMinSegmentDist < 0.0f ||
        !isFiniteFloat(e.ribbonTeleportDist) || e.ribbonTeleportDist < 0.0f ||
        !isFiniteFloat(e.ribbonUvTileLength) || e.ribbonUvTileLength <= 0.0f ||
        !isFiniteFloat(e.ribbonWidth) || e.ribbonWidth <= 0.0f) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (!isFiniteFloat(e.lightingInfluence) || e.lightingInfluence < 0.0f || e.lightingInfluence > 1.0f ||
        !isFiniteFloat(e.fogInfluence) || e.fogInfluence < 0.0f || e.fogInfluence > 1.0f) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (e.subEmitters.size() > kVfxMaxSubEmittersPerEmitter) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (static_cast<std::uint8_t>(e.collisionMode) > static_cast<std::uint8_t>(VfxCollisionMode::Kill)) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (static_cast<std::uint8_t>(e.meshShape) > static_cast<std::uint8_t>(VfxMeshShape::Ring)) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.renderMode == VfxRenderMode::Mesh && e.meshShape == VfxMeshShape::None &&
        e.customMeshAssetGuid == AssetGuid{}) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (e.customMeshAssetGuid != AssetGuid{} && e.renderMode != VfxRenderMode::Mesh) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (static_cast<std::uint8_t>(e.simulationTier) > static_cast<std::uint8_t>(VfxSimulationTier::GpuCompute)) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (static_cast<std::uint8_t>(e.depthCollisionMode) > static_cast<std::uint8_t>(VfxDepthCollisionMode::Kill)) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (!isFiniteFloat(e.depthCollisionThickness) || e.depthCollisionThickness < 0.01f ||
        e.depthCollisionThickness > 10.0f) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    if (e.simulationTier == VfxSimulationTier::GpuCompute &&
        ((e.renderMode != VfxRenderMode::Billboard && e.renderMode != VfxRenderMode::StretchedBillboard) ||
         !e.subEmitters.empty() || e.triggeredOnly)) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    if (!isFiniteFloat(e.turbulenceStrength) || e.turbulenceStrength < 0.0f ||
        !isFiniteFloat(e.turbulenceFrequency) || e.turbulenceFrequency <= 0.0f ||
        !isFiniteFloat(e.turbulenceScrollSpeed) || e.turbulenceScrollSpeed < 0.0f ||
        !isFiniteFloat(e.vortexStrength) || !isFiniteFloat(e.vortexPull) ||
        !isFiniteFloat(e.collisionPlaneY) ||
        !isFiniteFloat(e.collisionBounce) || e.collisionBounce < 0.0f || e.collisionBounce > 1.0f ||
        !isFiniteFloat(e.collisionFriction) || e.collisionFriction < 0.0f || e.collisionFriction > 1.0f ||
        !isFiniteFloat(e.collisionRadius) || e.collisionRadius < 0.0f) {
      return R::Err(VfxArtifactError::InvalidValue);
    }
    for (float s : e.meshScale) {
      if (!isFiniteFloat(s) || s <= 0.0f) return R::Err(VfxArtifactError::InvalidValue);
    }
    for (float a : e.spinAxis) {
      if (!isFiniteFloat(a)) return R::Err(VfxArtifactError::InvalidValue);
    }
  }

  // Spec 0289-0290 R1 / ADR 0326-0327: validate sub-emitter targets, ranges, acyclicity, and maxDepth <= 2.
  const std::size_t emitterCount = program.emitters.size();
  for (std::size_t i = 0; i < emitterCount; ++i) {
    for (const auto& rule : program.emitters[i].subEmitters) {
      if (rule.trigger != VfxSubEmitterTrigger::OnBirth &&
          rule.trigger != VfxSubEmitterTrigger::OnDeath &&
          rule.trigger != VfxSubEmitterTrigger::OnCollision) {
        return R::Err(VfxArtifactError::InvalidEmitter);
      }
      if (rule.targetEmitterIndex >= emitterCount || rule.targetEmitterIndex == i) {
        return R::Err(VfxArtifactError::InvalidEmitter);
      }
      if (program.emitters[rule.targetEmitterIndex].renderMode == VfxRenderMode::Ribbon ||
          program.emitters[rule.targetEmitterIndex].simulationTier == VfxSimulationTier::GpuCompute) {
        return R::Err(VfxArtifactError::InvalidEmitter);
      }
      if (rule.spawnCount == 0U || rule.spawnCount > kVfxMaxSubEmitterSpawnCount) {
        return R::Err(VfxArtifactError::InvalidValue);
      }
      if (!isFiniteFloat(rule.probability) || rule.probability < 0.0f || rule.probability > 1.0f ||
          !isFiniteFloat(rule.inheritVelocity) || rule.inheritVelocity < 0.0f || rule.inheritVelocity > 1.0f) {
        return R::Err(VfxArtifactError::InvalidValue);
      }
    }
  }

  std::array<std::uint8_t, kVfxMaxEmitters> visitState{};
  std::array<std::uint32_t, kVfxMaxEmitters> longestChain{};
  auto dfs = [&](auto&& self, std::size_t node) -> bool {
    visitState[node] = 1U;
    std::uint32_t maxDepth = 0U;
    for (const auto& rule : program.emitters[node].subEmitters) {
      const std::size_t next = rule.targetEmitterIndex;
      if (visitState[next] == 1U) return false;  // cycle detected
      if (visitState[next] == 0U) {
        if (!self(self, next)) return false;
      }
      const std::uint32_t candidate = 1U + longestChain[next];
      if (candidate > maxDepth) maxDepth = candidate;
    }
    if (maxDepth > kVfxMaxSubEmitterDepth) return false;
    longestChain[node] = maxDepth;
    visitState[node] = 2U;
    return true;
  };
  for (std::size_t i = 0; i < emitterCount; ++i) {
    if (visitState[i] == 0U && !dfs(dfs, i)) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
  }
  return R::Ok(true);
}

atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifact(const VfxProgram& program) {
  return encodeWithSchema(program, kVfxArtifactSchemaVersion);
}

atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifactV4(const VfxProgram& program) {
  return encodeWithSchema(program, kVfxArtifactSchemaVersionV4);
}

atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifactV3(const VfxProgram& program) {
  return encodeWithSchema(program, kVfxArtifactSchemaVersionV3);
}

atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifactV2(const VfxProgram& program) {
  return encodeWithSchema(program, kVfxArtifactSchemaVersionV2);
}

atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifactV1(const VfxProgram& program) {
  return encodeWithSchema(program, kVfxArtifactSchemaVersionV1);
}

atlantis::Result<VfxProgram, VfxArtifactError> decodeVfxArtifact(std::span<const std::byte> bytes) {
  using R = atlantis::Result<VfxProgram, VfxArtifactError>;
  if (bytes.size() < kHeaderSizeBytes) return R::Err(VfxArtifactError::TooSmall);
  if (std::memcmp(bytes.data(), kMagic.data(), kMagic.size()) != 0) return R::Err(VfxArtifactError::BadMagic);

  ByteReader reader(bytes.subspan(4U));
  std::uint32_t schemaVersion = 0;
  std::uint32_t tickHz = 0;
  std::uint32_t defaultSeed = 0;
  std::uint32_t paramCount = 0;
  std::uint32_t emitterCount = 0;
  std::uint32_t flags = 0;
  std::uint32_t reserved = 0;
  if (!reader.readU32(schemaVersion) || !reader.readU32(tickHz) || !reader.readU32(defaultSeed) ||
      !reader.readU32(paramCount) || !reader.readU32(emitterCount) || !reader.readU32(flags) ||
      !reader.readU32(reserved)) {
    return R::Err(VfxArtifactError::TooSmall);
  }
  if (schemaVersion != kVfxArtifactSchemaVersionV1 && schemaVersion != kVfxArtifactSchemaVersionV2 &&
      schemaVersion != kVfxArtifactSchemaVersionV3 && schemaVersion != kVfxArtifactSchemaVersionV4 &&
      schemaVersion != kVfxArtifactSchemaVersion) {
    return R::Err(VfxArtifactError::UnsupportedSchema);
  }
  if (flags != 0U || reserved != 0U) return R::Err(VfxArtifactError::MalformedData);
  if (paramCount > kVfxMaxParameters) return R::Err(VfxArtifactError::InvalidParameter);
  if (emitterCount == 0U || emitterCount > kVfxMaxEmitters) return R::Err(VfxArtifactError::InvalidEmitter);

  VfxProgram program{};
  program.tickHz = tickHz;
  program.defaultSeed = defaultSeed;
  if (!reader.readString(program.id, kMaxIdLength)) return R::Err(VfxArtifactError::MalformedData);
  for (float& v : program.boundsMin) {
    if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
  }
  for (float& v : program.boundsMax) {
    if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
  }

  program.parameters.resize(paramCount);
  for (auto& p : program.parameters) {
    std::uint8_t typeByte = 0;
    std::uint8_t pad = 0;
    if (!reader.readString(p.id, 64U) || !reader.readU8(typeByte) || !reader.readU8(pad) ||
        !reader.readU8(pad) || !reader.readU8(pad)) {
      return R::Err(VfxArtifactError::MalformedData);
    }
    if (typeByte > static_cast<std::uint8_t>(VfxParameterType::LinearRgb)) {
      return R::Err(VfxArtifactError::InvalidParameter);
    }
    p.type = static_cast<VfxParameterType>(typeByte);
    for (float& v : p.defaultValue) {
      if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
    }
    if (!reader.readF32(p.minValue) || !reader.readF32(p.maxValue)) return R::Err(VfxArtifactError::MalformedData);
  }

  const std::uint8_t maxRenderByte = schemaVersion == kVfxArtifactSchemaVersionV1 ? 1U
                                     : (schemaVersion < kVfxArtifactSchemaVersionV4 ? 2U : 3U);
  program.emitters.resize(emitterCount);
  for (auto& e : program.emitters) {
    std::uint8_t enabledByte = 0;
    std::uint8_t spaceByte = 0;
    std::uint8_t shapeByte = 0;
    std::uint8_t renderByte = 0;
    std::uint8_t blendByte = 0;
    std::uint8_t procByte = 0;
    if (!reader.readString(e.id, 64U) || !reader.readU32(e.stableHash) || !reader.readU8(enabledByte) ||
        !reader.readU8(spaceByte) || !reader.readU8(shapeByte) || !reader.readU8(renderByte) ||
        !reader.readU8(blendByte) || !reader.readU8(procByte) || !reader.readU8(e.flipbookCols) ||
        !reader.readU8(e.flipbookRows)) {
      return R::Err(VfxArtifactError::MalformedData);
    }
    if (enabledByte > 1U || spaceByte > 1U || shapeByte > 2U || renderByte > maxRenderByte ||
        blendByte > 1U || procByte > 3U) {
      return R::Err(VfxArtifactError::InvalidEmitter);
    }
    e.enabled = enabledByte != 0U;
    e.space = static_cast<VfxSimulationSpace>(spaceByte);
    e.emitShape = static_cast<VfxEmitShape>(shapeByte);
    e.renderMode = static_cast<VfxRenderMode>(renderByte);
    e.blendMode = static_cast<VfxBlendMode>(blendByte);
    e.proceduralShape = static_cast<VfxProceduralShape>(procByte);
    if (e.stableHash == 0U) e.stableHash = computeVfxStableHash(e.id);

    if (!reader.readU32(e.startTick) || !reader.readU32(e.burstCount) || !reader.readF32(e.ratePerSecond) ||
        !reader.readU32(e.emitDurationTicks) || !reader.readU32(e.loopCount) ||
        !reader.readU32(e.loopPeriodTicks) || !reader.readU32(e.capacity)) {
      return R::Err(VfxArtifactError::MalformedData);
    }
    for (float& v : e.localOffset) {
      if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
    }
    if (!reader.readF32(e.shapeRadius) || !reader.readF32(e.coneAngleRadians) ||
        !reader.readF32(e.speedMin) || !reader.readF32(e.speedMax) ||
        !reader.readF32(e.tiltMinRadians) || !reader.readF32(e.tiltMaxRadians) ||
        !reader.readU32(e.lifeTicksMin) || !reader.readU32(e.lifeTicksMax) ||
        !reader.readF32(e.sizeMin) || !reader.readF32(e.sizeMax) ||
        !reader.readF32(e.rotationMinRadians) || !reader.readF32(e.rotationMaxRadians)) {
      return R::Err(VfxArtifactError::MalformedData);
    }
    for (float& v : e.baseColorRgba) {
      if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
    }
    if (!reader.readF32(e.hdrIntensity)) return R::Err(VfxArtifactError::MalformedData);
    for (float& v : e.gravity) {
      if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
    }
    if (!reader.readF32(e.drag) || !reader.readF32(e.angularVelocityMin) || !reader.readF32(e.angularVelocityMax) ||
        !reader.readF32(e.stretchFactor) || !reader.readF32(e.stretchMinLength) ||
        !reader.readF32(e.flipbookFps) || !reader.readF32(e.buoyancy)) {
      return R::Err(VfxArtifactError::MalformedData);
    }
    for (float& v : e.sizeOverLifeLut) {
      if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
    }
    for (float& v : e.colorOverLifeLut) {
      if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
    }
    std::uint32_t res0 = 0;
    std::uint32_t res1 = 0;
    if (!reader.readU32(e.textureSlotIndex) || !reader.readF32(e.intensityParamWeight) ||
        !reader.readF32(e.tintParamWeight) || !reader.readU32(res0) || !reader.readU32(res1)) {
      return R::Err(VfxArtifactError::MalformedData);
    }
    if (res0 != 0U || res1 != 0U) return R::Err(VfxArtifactError::MalformedData);

    if (schemaVersion >= kVfxArtifactSchemaVersionV2) {
      std::uint8_t flipBlendByte = 0;
      std::uint8_t pad0 = 0;
      std::uint8_t pad1 = 0;
      std::uint8_t pad2 = 0;
      std::uint32_t f2Res = 0;
      if (!reader.readU8(flipBlendByte) || !reader.readU8(pad0) || !reader.readU8(pad1) || !reader.readU8(pad2) ||
          !reader.readF32(e.softFadeMeters) || !reader.readU32(e.ribbonMaxPoints) ||
          !reader.readF32(e.ribbonMinSegmentDist) || !reader.readF32(e.ribbonTeleportDist) ||
          !reader.readF32(e.ribbonUvTileLength) || !reader.readF32(e.ribbonWidth) || !reader.readU32(f2Res)) {
        return R::Err(VfxArtifactError::MalformedData);
      }
      if (flipBlendByte > 1U || pad0 != 0U || pad1 != 0U || pad2 != 0U || f2Res != 0U) {
        return R::Err(VfxArtifactError::MalformedData);
      }
      e.flipbookBlend = flipBlendByte != 0U;
    }

    if (schemaVersion >= kVfxArtifactSchemaVersionV3) {
      std::uint8_t trigOnlyByte = 0;
      std::uint8_t subCount = 0;
      std::uint8_t pad0 = 0;
      std::uint8_t pad1 = 0;
      std::uint32_t f3Res = 0;
      if (!reader.readU8(trigOnlyByte) || !reader.readU8(subCount) || !reader.readU8(pad0) || !reader.readU8(pad1) ||
          !reader.readF32(e.lightingInfluence) || !reader.readF32(e.fogInfluence) || !reader.readU32(f3Res)) {
        return R::Err(VfxArtifactError::MalformedData);
      }
      if (trigOnlyByte > 1U || subCount > kVfxMaxSubEmittersPerEmitter || pad0 != 0U || pad1 != 0U || f3Res != 0U) {
        return R::Err(VfxArtifactError::MalformedData);
      }
      e.triggeredOnly = trigOnlyByte != 0U;
      e.subEmitters.resize(subCount);
      const std::uint8_t maxTriggerByte = schemaVersion >= kVfxArtifactSchemaVersionV4 ? 3U : 2U;
      for (auto& rule : e.subEmitters) {
        std::uint8_t trigByte = 0;
        std::uint8_t inhColorByte = 0;
        std::uint8_t rPad0 = 0;
        std::uint8_t rPad1 = 0;
        if (!reader.readU8(trigByte) || !reader.readU8(inhColorByte) || !reader.readU8(rPad0) ||
            !reader.readU8(rPad1) || !reader.readU32(rule.targetEmitterIndex) || !reader.readU32(rule.spawnCount) ||
            !reader.readF32(rule.probability) || !reader.readF32(rule.inheritVelocity)) {
          return R::Err(VfxArtifactError::MalformedData);
        }
        if (trigByte == 0U || trigByte > maxTriggerByte || inhColorByte > 1U || rPad0 != 0U || rPad1 != 0U) {
          return R::Err(VfxArtifactError::MalformedData);
        }
        rule.trigger = static_cast<VfxSubEmitterTrigger>(trigByte);
        rule.inheritColor = inhColorByte != 0U;
      }
    }

    if (schemaVersion >= kVfxArtifactSchemaVersionV4) {
      std::uint8_t colByte = 0;
      std::uint8_t meshByte = 0;
      std::uint8_t f4Pad0 = 0;
      std::uint8_t f4Pad1 = 0;
      if (!reader.readU8(colByte) || !reader.readU8(meshByte) || !reader.readU8(f4Pad0) || !reader.readU8(f4Pad1) ||
          !reader.readF32(e.turbulenceStrength) || !reader.readF32(e.turbulenceFrequency) ||
          !reader.readF32(e.turbulenceScrollSpeed) || !reader.readF32(e.vortexStrength) ||
          !reader.readF32(e.vortexPull) || !reader.readF32(e.collisionPlaneY) ||
          !reader.readF32(e.collisionBounce) || !reader.readF32(e.collisionFriction) ||
          !reader.readF32(e.collisionRadius)) {
        return R::Err(VfxArtifactError::MalformedData);
      }
      for (float& v : e.meshScale) {
        if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
      }
      for (float& v : e.spinAxis) {
        if (!reader.readF32(v)) return R::Err(VfxArtifactError::MalformedData);
      }
      if (colByte > static_cast<std::uint8_t>(VfxCollisionMode::Kill) ||
          meshByte > static_cast<std::uint8_t>(VfxMeshShape::Ring) ||
          f4Pad0 != 0U || f4Pad1 != 0U) {
        return R::Err(VfxArtifactError::MalformedData);
      }
      e.collisionMode = static_cast<VfxCollisionMode>(colByte);
      e.meshShape = static_cast<VfxMeshShape>(meshByte);
    }

    if (schemaVersion >= kVfxArtifactSchemaVersion) {
      std::uint8_t tierByte = 0;
      std::uint8_t depthColByte = 0;
      std::uint8_t f5Pad0 = 0;
      std::uint8_t f5Pad1 = 0;
      if (!reader.readU8(tierByte) || !reader.readU8(depthColByte) || !reader.readU8(f5Pad0) || !reader.readU8(f5Pad1) ||
          !reader.readF32(e.depthCollisionThickness)) {
        return R::Err(VfxArtifactError::MalformedData);
      }
      for (std::byte& b : e.customMeshAssetGuid.bytes) {
        std::uint8_t raw = 0;
        if (!reader.readU8(raw)) return R::Err(VfxArtifactError::MalformedData);
        b = static_cast<std::byte>(raw);
      }
      if (tierByte > static_cast<std::uint8_t>(VfxSimulationTier::GpuCompute) ||
          depthColByte > static_cast<std::uint8_t>(VfxDepthCollisionMode::Kill) ||
          f5Pad0 != 0U || f5Pad1 != 0U) {
        return R::Err(VfxArtifactError::MalformedData);
      }
      e.simulationTier = static_cast<VfxSimulationTier>(tierByte);
      e.depthCollisionMode = static_cast<VfxDepthCollisionMode>(depthColByte);
    }
  }

  if (reader.remaining() != 0U) return R::Err(VfxArtifactError::MalformedData);
  const auto valid = validateVfxProgram(program);
  if (valid.isErr()) return R::Err(valid.error());
  return R::Ok(std::move(program));
}

VfxProgram makeImpactMetalProgram(std::uint32_t smokeCount, std::uint32_t smokeLifeTicks) {
  VfxProgram p{};
  p.id = "fx.impact_metal";
  p.tickHz = 60U;
  p.defaultSeed = 42U;
  p.boundsMin = {-4.0f, -0.25f, -4.0f};
  p.boundsMax = {4.0f, 4.5f, 4.0f};
  p.parameters = {
      {.id = "intensity", .type = VfxParameterType::Float, .defaultValue = {1.0f, 0.0f, 0.0f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
      {.id = "tint", .type = VfxParameterType::LinearRgb, .defaultValue = {1.0f, 0.8f, 0.55f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
  };

  VfxEmitterProgram flash{};
  flash.id = "flash";
  flash.stableHash = computeVfxStableHash(flash.id);
  flash.space = VfxSimulationSpace::World;
  flash.emitShape = VfxEmitShape::Point;
  flash.renderMode = VfxRenderMode::Billboard;
  flash.blendMode = VfxBlendMode::Additive;
  flash.proceduralShape = VfxProceduralShape::SoftRadialGlow;
  flash.startTick = 0U;
  flash.burstCount = 1U;
  flash.loopCount = 1U;
  flash.loopPeriodTicks = 72U;
  flash.capacity = 4U;
  flash.localOffset = {0.0f, 0.08f, 0.0f};
  flash.lifeTicksMin = 6U;
  flash.lifeTicksMax = 6U;
  flash.sizeMin = 1.45f;
  flash.sizeMax = 1.45f;
  flash.baseColorRgba = {1.0f, 0.88f, 0.62f, 1.0f};
  flash.hdrIntensity = 4.5f;
  flash.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    flash.sizeOverLifeLut[i] = 0.75f + 0.65f * u;
    flash.colorOverLifeLut[i * 4U + 3U] = std::pow(1.0f - u, 1.6f);
  }

  VfxEmitterProgram sparks{};
  sparks.id = "sparks";
  sparks.stableHash = computeVfxStableHash(sparks.id);
  sparks.space = VfxSimulationSpace::World;
  sparks.emitShape = VfxEmitShape::Cone;
  sparks.renderMode = VfxRenderMode::StretchedBillboard;
  sparks.blendMode = VfxBlendMode::Additive;
  sparks.proceduralShape = VfxProceduralShape::SparkStreak;
  sparks.startTick = 0U;
  sparks.burstCount = 48U;
  sparks.loopCount = 1U;
  sparks.loopPeriodTicks = 72U;
  sparks.capacity = 128U;
  sparks.localOffset = {0.0f, 0.04f, 0.0f};
  sparks.coneAngleRadians = 1.2f;
  sparks.speedMin = 2.7f;
  sparks.speedMax = 14.5f;
  sparks.tiltMinRadians = 0.08f;
  sparks.tiltMaxRadians = 1.20f;
  sparks.lifeTicksMin = 36U;
  sparks.lifeTicksMax = 36U;
  sparks.sizeMin = 0.035f;
  sparks.sizeMax = 0.075f;
  sparks.baseColorRgba = {1.0f, 0.62f, 0.16f, 1.0f};
  sparks.hdrIntensity = 5.0f;
  sparks.gravity = {0.0f, -18.0f, 0.0f};
  sparks.drag = 1.4f;
  sparks.stretchFactor = 0.055f;
  sparks.stretchMinLength = 0.08f;
  sparks.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    sparks.sizeOverLifeLut[i] = 1.0f - 0.35f * u;
    sparks.colorOverLifeLut[i * 4U + 0U] = 1.0f;
    sparks.colorOverLifeLut[i * 4U + 1U] = std::max(0.25f, 1.0f - 0.55f * u);
    sparks.colorOverLifeLut[i * 4U + 2U] = std::max(0.05f, 0.85f - 0.80f * u);
    sparks.colorOverLifeLut[i * 4U + 3U] = std::max(0.0f, 1.0f - std::pow(u, 2.1f));
  }

  VfxEmitterProgram smoke{};
  smoke.id = "smoke";
  smoke.stableHash = computeVfxStableHash(smoke.id);
  smoke.space = VfxSimulationSpace::World;
  smoke.emitShape = VfxEmitShape::Sphere;
  smoke.renderMode = VfxRenderMode::Billboard;
  smoke.blendMode = VfxBlendMode::PremultipliedAlpha;
  smoke.proceduralShape = VfxProceduralShape::SoftSmokePuff;
  smoke.startTick = 0U;
  smoke.burstCount = smokeCount;
  smoke.loopCount = 1U;
  smoke.loopPeriodTicks = 72U;
  smoke.capacity = std::max<std::uint32_t>(64U, smokeCount);
  smoke.localOffset = {0.0f, 0.12f, 0.0f};
  smoke.shapeRadius = 0.22f;
  smoke.speedMin = 0.7f;
  smoke.speedMax = 2.6f;
  smoke.tiltMinRadians = 0.12f;
  smoke.tiltMaxRadians = 1.15f;
  smoke.lifeTicksMin = std::max<std::uint32_t>(1U, smokeLifeTicks);
  smoke.lifeTicksMax = std::max<std::uint32_t>(1U, smokeLifeTicks);
  smoke.sizeMin = 0.45f;
  smoke.sizeMax = 0.95f;
  smoke.rotationMinRadians = 0.0f;
  smoke.rotationMaxRadians = 6.2831853f;
  smoke.baseColorRgba = {0.36f, 0.40f, 0.46f, 0.68f};
  smoke.hdrIntensity = 1.0f;
  smoke.gravity = {0.25f, 0.35f, 0.0f};
  smoke.drag = 2.6f;
  smoke.angularVelocityMin = -1.1f;
  smoke.angularVelocityMax = 1.1f;
  smoke.buoyancy = 0.55f;
  smoke.tintParamWeight = 0.25f;
  smoke.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    smoke.sizeOverLifeLut[i] = 0.55f + 1.15f * (1.0f - std::exp(-u * 3.1f));
    smoke.colorOverLifeLut[i * 4U + 3U] = std::pow(1.0f - u, 1.5f);
  }

  p.emitters = {std::move(flash), std::move(sparks), std::move(smoke)};
  return p;
}

VfxProgram makeSmokeColumnProgram() {
  VfxProgram p{};
  p.id = "fx.smoke_column";
  p.tickHz = 60U;
  p.defaultSeed = 101U;
  p.boundsMin = {-2.5f, 0.0f, -2.5f};
  p.boundsMax = {2.5f, 8.0f, 2.5f};

  VfxEmitterProgram plume{};
  plume.id = "plume";
  plume.stableHash = computeVfxStableHash(plume.id);
  plume.space = VfxSimulationSpace::World;
  plume.emitShape = VfxEmitShape::Sphere;
  plume.renderMode = VfxRenderMode::Billboard;
  plume.blendMode = VfxBlendMode::PremultipliedAlpha;
  plume.proceduralShape = VfxProceduralShape::SoftSmokePuff;
  plume.startTick = 0U;
  plume.burstCount = 0U;
  plume.ratePerSecond = 15.0f;
  plume.emitDurationTicks = 60U;
  plume.loopCount = 0U;
  plume.loopPeriodTicks = 60U;
  plume.capacity = 64U;
  plume.shapeRadius = 0.25f;
  plume.speedMin = 0.4f;
  plume.speedMax = 1.1f;
  plume.tiltMinRadians = 1.1f;
  plume.tiltMaxRadians = 1.55f;
  plume.lifeTicksMin = 90U;
  plume.lifeTicksMax = 120U;
  plume.sizeMin = 0.45f;
  plume.sizeMax = 0.85f;
  plume.rotationMinRadians = 0.0f;
  plume.rotationMaxRadians = 6.2831853f;
  plume.baseColorRgba = {0.30f, 0.33f, 0.38f, 0.60f};
  plume.gravity = {0.3f, 0.6f, 0.0f};
  plume.drag = 0.9f;
  plume.angularVelocityMin = -0.6f;
  plume.angularVelocityMax = 0.6f;
  plume.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    plume.sizeOverLifeLut[i] = 0.6f + 1.4f * u;
    const float fadeIn = std::min(1.0f, u * 5.0f);
    const float fadeOut = std::pow(1.0f - u, 1.4f);
    plume.colorOverLifeLut[i * 4U + 3U] = fadeIn * fadeOut;
  }

  p.emitters = {std::move(plume)};
  return p;
}

VfxProgram makeRibbonTrailProgram() {
  VfxProgram p{};
  p.id = "fx.ribbon_trail";
  p.tickHz = 60U;
  p.defaultSeed = 77U;
  p.boundsMin = {-8.0f, -2.0f, -8.0f};
  p.boundsMax = {8.0f, 6.0f, 8.0f};
  p.parameters = {
      {.id = "intensity", .type = VfxParameterType::Float, .defaultValue = {1.0f, 0.0f, 0.0f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
      {.id = "tint", .type = VfxParameterType::LinearRgb, .defaultValue = {0.35f, 0.85f, 1.0f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
  };

  VfxEmitterProgram trail{};
  trail.id = "trail";
  trail.stableHash = computeVfxStableHash(trail.id);
  trail.space = VfxSimulationSpace::World;
  trail.emitShape = VfxEmitShape::Point;
  trail.renderMode = VfxRenderMode::Ribbon;
  trail.blendMode = VfxBlendMode::Additive;
  trail.proceduralShape = VfxProceduralShape::Texture;
  trail.startTick = 0U;
  trail.burstCount = 0U;
  trail.ratePerSecond = 0.0f;
  trail.emitDurationTicks = 60U;
  trail.loopCount = 0U;
  trail.loopPeriodTicks = 60U;
  trail.capacity = 64U;
  trail.lifeTicksMin = 30U;
  trail.lifeTicksMax = 30U;
  trail.sizeMin = 0.30f;
  trail.sizeMax = 0.30f;
  trail.baseColorRgba = {0.35f, 0.85f, 1.0f, 0.95f};
  trail.hdrIntensity = 2.6f;
  trail.ribbonMaxPoints = 48U;
  trail.ribbonMinSegmentDist = 0.08f;
  trail.ribbonTeleportDist = 3.5f;
  trail.ribbonUvTileLength = 1.0f;
  trail.ribbonWidth = 0.32f;
  trail.softFadeMeters = 0.0f;
  trail.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    trail.sizeOverLifeLut[i] = std::max(0.08f, 1.0f - 0.85f * u);
    trail.colorOverLifeLut[i * 4U + 3U] = std::pow(1.0f - u, 1.3f);
  }

  p.emitters = {std::move(trail)};
  return p;
}

VfxProgram makeFireworkBurstProgram() {
  VfxProgram p{};
  p.id = "fx.firework_burst";
  p.tickHz = 60U;
  p.defaultSeed = 108U;
  p.boundsMin = {-6.0f, -0.5f, -6.0f};
  p.boundsMax = {6.0f, 9.0f, 6.0f};
  p.parameters = {
      {.id = "intensity", .type = VfxParameterType::Float, .defaultValue = {1.0f, 0.0f, 0.0f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
      {.id = "tint", .type = VfxParameterType::LinearRgb, .defaultValue = {1.0f, 0.72f, 0.35f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
  };

  // [0]: Rising firework shell -> triggers sub_sparks (idx 1) and smoke_puff (idx 2) on death at tick 18.
  VfxEmitterProgram shell{};
  shell.id = "shell";
  shell.stableHash = computeVfxStableHash(shell.id);
  shell.space = VfxSimulationSpace::World;
  shell.emitShape = VfxEmitShape::Point;
  shell.renderMode = VfxRenderMode::StretchedBillboard;
  shell.blendMode = VfxBlendMode::Additive;
  shell.proceduralShape = VfxProceduralShape::SparkStreak;
  shell.startTick = 0U;
  shell.burstCount = 1U;
  shell.loopCount = 1U;
  shell.loopPeriodTicks = 72U;
  shell.capacity = 4U;
  shell.localOffset = {0.0f, 0.1f, 0.0f};
  shell.speedMin = 9.0f;
  shell.speedMax = 9.0f;
  shell.tiltMinRadians = 1.48f;
  shell.tiltMaxRadians = 1.57f;
  shell.lifeTicksMin = 18U;
  shell.lifeTicksMax = 18U;
  shell.sizeMin = 0.30f;
  shell.sizeMax = 0.30f;
  shell.baseColorRgba = {1.0f, 0.85f, 0.45f, 1.0f};
  shell.hdrIntensity = 4.2f;
  shell.gravity = {0.0f, -6.0f, 0.0f};
  shell.drag = 0.25f;
  shell.stretchFactor = 0.07f;
  shell.stretchMinLength = 0.25f;
  shell.fogInfluence = 0.35f;
  shell.colorOverLifeLut = makeIdentityVfxColorLut();
  shell.subEmitters = {
      {.trigger = VfxSubEmitterTrigger::OnDeath,
       .targetEmitterIndex = 1U,
       .spawnCount = 24U,
       .probability = 1.0f,
       .inheritVelocity = 0.20f,
       .inheritColor = true},
      {.trigger = VfxSubEmitterTrigger::OnDeath,
       .targetEmitterIndex = 2U,
       .spawnCount = 8U,
       .probability = 1.0f,
       .inheritVelocity = 0.10f,
       .inheritColor = false},
  };

  // [1]: Triggered radial sparks burst (child of shell OnDeath).
  VfxEmitterProgram subSparks{};
  subSparks.id = "sub_sparks";
  subSparks.stableHash = computeVfxStableHash(subSparks.id);
  subSparks.space = VfxSimulationSpace::World;
  subSparks.emitShape = VfxEmitShape::Sphere;
  subSparks.renderMode = VfxRenderMode::StretchedBillboard;
  subSparks.blendMode = VfxBlendMode::Additive;
  subSparks.proceduralShape = VfxProceduralShape::SparkStreak;
  subSparks.triggeredOnly = true;
  subSparks.capacity = 128U;
  subSparks.shapeRadius = 0.12f;
  subSparks.speedMin = 3.2f;
  subSparks.speedMax = 6.4f;
  subSparks.tiltMinRadians = -1.2f;
  subSparks.tiltMaxRadians = 1.2f;
  subSparks.lifeTicksMin = 22U;
  subSparks.lifeTicksMax = 30U;
  subSparks.sizeMin = 0.16f;
  subSparks.sizeMax = 0.24f;
  subSparks.baseColorRgba = {1.0f, 0.65f, 0.28f, 1.0f};
  subSparks.hdrIntensity = 3.8f;
  subSparks.gravity = {0.0f, -9.8f, 0.0f};
  subSparks.drag = 1.2f;
  subSparks.stretchFactor = 0.06f;
  subSparks.stretchMinLength = 0.14f;
  subSparks.fogInfluence = 0.50f;
  subSparks.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    subSparks.sizeOverLifeLut[i] = 1.0f - 0.55f * u;
    subSparks.colorOverLifeLut[i * 4U + 3U] = std::pow(1.0f - u, 1.35f);
  }

  // [2]: Triggered lit + fogged soft smoke puff (child of shell OnDeath).
  VfxEmitterProgram smokePuff{};
  smokePuff.id = "smoke_puff";
  smokePuff.stableHash = computeVfxStableHash(smokePuff.id);
  smokePuff.space = VfxSimulationSpace::World;
  smokePuff.emitShape = VfxEmitShape::Sphere;
  smokePuff.renderMode = VfxRenderMode::Billboard;
  smokePuff.blendMode = VfxBlendMode::PremultipliedAlpha;
  smokePuff.proceduralShape = VfxProceduralShape::SoftSmokePuff;
  smokePuff.triggeredOnly = true;
  smokePuff.capacity = 64U;
  smokePuff.shapeRadius = 0.25f;
  smokePuff.speedMin = 0.4f;
  smokePuff.speedMax = 1.2f;
  smokePuff.tiltMinRadians = -1.0f;
  smokePuff.tiltMaxRadians = 1.2f;
  smokePuff.lifeTicksMin = 36U;
  smokePuff.lifeTicksMax = 44U;
  smokePuff.sizeMin = 0.85f;
  smokePuff.sizeMax = 1.35f;
  smokePuff.rotationMinRadians = 0.0f;
  smokePuff.rotationMaxRadians = 6.2831853f;
  smokePuff.baseColorRgba = {0.58f, 0.60f, 0.65f, 0.72f};
  smokePuff.hdrIntensity = 1.0f;
  smokePuff.buoyancy = 0.85f;
  smokePuff.drag = 1.8f;
  smokePuff.softFadeMeters = 0.35f;
  smokePuff.lightingInfluence = 0.85f;
  smokePuff.fogInfluence = 0.90f;
  smokePuff.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    smokePuff.sizeOverLifeLut[i] = 0.65f + 1.15f * u;
    const float fadeIn = std::min(1.0f, u * 5.0f);
    const float fadeOut = std::pow(1.0f - u, 1.5f);
    smokePuff.colorOverLifeLut[i * 4U + 3U] = fadeIn * fadeOut;
  }

  p.emitters = {std::move(shell), std::move(subSparks), std::move(smokePuff)};
  return p;
}

VfxProgram makeArcaneVortexProgram() {
  VfxProgram p{};
  p.id = "fx.arcane_vortex";
  p.tickHz = 60U;
  p.defaultSeed = 204U;
  p.boundsMin = {-6.0f, -0.5f, -6.0f};
  p.boundsMax = {6.0f, 8.0f, 6.0f};
  p.parameters = {
      {.id = "intensity", .type = VfxParameterType::Float, .defaultValue = {1.0f, 0.0f, 0.0f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
      {.id = "tint", .type = VfxParameterType::LinearRgb, .defaultValue = {0.35f, 0.72f, 1.0f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
  };

  VfxEmitterProgram embers{};
  embers.id = "vortex_embers";
  embers.stableHash = computeVfxStableHash(embers.id);
  embers.space = VfxSimulationSpace::World;
  embers.emitShape = VfxEmitShape::Sphere;
  embers.renderMode = VfxRenderMode::StretchedBillboard;
  embers.blendMode = VfxBlendMode::Additive;
  embers.proceduralShape = VfxProceduralShape::SparkStreak;
  embers.startTick = 0U;
  embers.burstCount = 16U;
  embers.ratePerSecond = 45.0f;
  embers.emitDurationTicks = 60U;
  embers.loopCount = 0U;
  embers.loopPeriodTicks = 60U;
  embers.capacity = 256U;
  embers.localOffset = {0.0f, 0.25f, 0.0f};
  embers.shapeRadius = 1.6f;
  embers.speedMin = 0.6f;
  embers.speedMax = 1.8f;
  embers.tiltMinRadians = 0.1f;
  embers.tiltMaxRadians = 1.0f;
  embers.lifeTicksMin = 48U;
  embers.lifeTicksMax = 72U;
  embers.sizeMin = 0.09f;
  embers.sizeMax = 0.18f;
  embers.baseColorRgba = {0.38f, 0.78f, 1.0f, 1.0f};
  embers.hdrIntensity = 3.6f;
  embers.buoyancy = 1.4f;
  embers.drag = 0.85f;
  embers.stretchFactor = 0.06f;
  embers.stretchMinLength = 0.12f;
  embers.fogInfluence = 0.35f;
  embers.turbulenceStrength = 4.2f;
  embers.turbulenceFrequency = 0.85f;
  embers.turbulenceScrollSpeed = 0.65f;
  embers.vortexStrength = 9.5f;
  embers.vortexPull = 3.2f;
  embers.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    embers.sizeOverLifeLut[i] = 0.7f + 0.5f * std::sin(u * 3.14159265f);
    const float fadeIn = std::min(1.0f, u * 5.0f);
    const float fadeOut = std::pow(1.0f - u, 1.4f);
    embers.colorOverLifeLut[i * 4U + 3U] = fadeIn * fadeOut;
  }

  VfxEmitterProgram shards{};
  shards.id = "crystal_shards";
  shards.stableHash = computeVfxStableHash(shards.id);
  shards.space = VfxSimulationSpace::World;
  shards.emitShape = VfxEmitShape::Sphere;
  shards.renderMode = VfxRenderMode::Mesh;
  shards.blendMode = VfxBlendMode::PremultipliedAlpha;
  shards.proceduralShape = VfxProceduralShape::Texture;
  shards.startTick = 0U;
  shards.burstCount = 8U;
  shards.ratePerSecond = 12.0f;
  shards.emitDurationTicks = 60U;
  shards.loopCount = 0U;
  shards.loopPeriodTicks = 60U;
  shards.capacity = 96U;
  shards.localOffset = {0.0f, 0.4f, 0.0f};
  shards.shapeRadius = 1.4f;
  shards.speedMin = 0.5f;
  shards.speedMax = 1.6f;
  shards.tiltMinRadians = 0.15f;
  shards.tiltMaxRadians = 0.9f;
  shards.lifeTicksMin = 60U;
  shards.lifeTicksMax = 84U;
  shards.sizeMin = 0.20f;
  shards.sizeMax = 0.34f;
  shards.rotationMinRadians = 0.0f;
  shards.rotationMaxRadians = 6.2831853f;
  shards.baseColorRgba = {0.46f, 0.68f, 1.0f, 0.92f};
  shards.hdrIntensity = 1.8f;
  shards.buoyancy = 0.9f;
  shards.drag = 0.6f;
  shards.angularVelocityMin = -3.8f;
  shards.angularVelocityMax = 3.8f;
  shards.lightingInfluence = 0.85f;
  shards.fogInfluence = 0.75f;
  shards.turbulenceStrength = 2.4f;
  shards.turbulenceFrequency = 0.7f;
  shards.turbulenceScrollSpeed = 0.5f;
  shards.vortexStrength = 7.0f;
  shards.vortexPull = 2.2f;
  shards.meshShape = VfxMeshShape::Octahedron;
  shards.meshScale = {0.65f, 1.35f, 0.65f};
  shards.spinAxis = {0.0f, 0.0f, 0.0f};
  shards.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    shards.sizeOverLifeLut[i] = 0.6f + 0.55f * std::sin(u * 3.14159265f);
    shards.colorOverLifeLut[i * 4U + 3U] = std::min(1.0f, u * 6.0f) * std::pow(1.0f - u, 1.2f);
  }

  VfxEmitterProgram rings{};
  rings.id = "arcane_rings";
  rings.stableHash = computeVfxStableHash(rings.id);
  rings.space = VfxSimulationSpace::World;
  rings.emitShape = VfxEmitShape::Point;
  rings.renderMode = VfxRenderMode::Mesh;
  rings.blendMode = VfxBlendMode::Additive;
  rings.proceduralShape = VfxProceduralShape::Texture;
  rings.startTick = 0U;
  rings.burstCount = 2U;
  rings.ratePerSecond = 3.0f;
  rings.emitDurationTicks = 60U;
  rings.loopCount = 0U;
  rings.loopPeriodTicks = 60U;
  rings.capacity = 32U;
  rings.localOffset = {0.0f, 0.35f, 0.0f};
  rings.speedMin = 0.25f;
  rings.speedMax = 0.55f;
  rings.tiltMinRadians = 1.45f;
  rings.tiltMaxRadians = 1.57f;
  rings.lifeTicksMin = 54U;
  rings.lifeTicksMax = 66U;
  rings.sizeMin = 0.75f;
  rings.sizeMax = 1.05f;
  rings.baseColorRgba = {0.55f, 0.35f, 1.0f, 0.85f};
  rings.hdrIntensity = 2.8f;
  rings.buoyancy = 0.75f;
  rings.drag = 0.45f;
  rings.angularVelocityMin = 2.4f;
  rings.angularVelocityMax = 3.6f;
  rings.lightingInfluence = 0.25f;
  rings.fogInfluence = 0.30f;
  rings.meshShape = VfxMeshShape::Ring;
  rings.meshScale = {1.8f, 0.35f, 1.8f};
  rings.spinAxis = {0.0f, 1.0f, 0.0f};
  rings.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    rings.sizeOverLifeLut[i] = 0.65f + 0.9f * u;
    rings.colorOverLifeLut[i * 4U + 3U] = std::min(1.0f, u * 5.0f) * std::pow(1.0f - u, 1.35f);
  }

  p.emitters = {std::move(embers), std::move(shards), std::move(rings)};
  return p;
}

VfxProgram makeDebrisShatterProgram() {
  VfxProgram p{};
  p.id = "fx.debris_shatter";
  p.tickHz = 60U;
  p.defaultSeed = 307U;
  p.boundsMin = {-6.0f, -0.5f, -6.0f};
  p.boundsMax = {6.0f, 6.0f, 6.0f};
  p.parameters = {
      {.id = "intensity", .type = VfxParameterType::Float, .defaultValue = {1.0f, 0.0f, 0.0f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
      {.id = "tint", .type = VfxParameterType::LinearRgb, .defaultValue = {0.92f, 0.68f, 0.48f, 1.0f}, .minValue = 0.0f, .maxValue = 4.0f},
  };

  // [0]: Lit tumbling 3D rock shards that bounce off y=0 and trigger impact_sparks + impact_dust OnCollision.
  VfxEmitterProgram shards{};
  shards.id = "rock_shards";
  shards.stableHash = computeVfxStableHash(shards.id);
  shards.space = VfxSimulationSpace::World;
  shards.emitShape = VfxEmitShape::Cone;
  shards.renderMode = VfxRenderMode::Mesh;
  shards.blendMode = VfxBlendMode::PremultipliedAlpha;
  shards.proceduralShape = VfxProceduralShape::Texture;
  shards.startTick = 0U;
  shards.burstCount = 20U;
  shards.loopCount = 1U;
  shards.loopPeriodTicks = 120U;
  shards.capacity = 64U;
  shards.localOffset = {0.0f, 1.4f, 0.0f};
  shards.shapeRadius = 0.25f;
  shards.coneAngleRadians = 1.05f;
  shards.speedMin = 3.2f;
  shards.speedMax = 6.8f;
  shards.tiltMinRadians = 0.35f;
  shards.tiltMaxRadians = 1.15f;
  shards.lifeTicksMin = 75U;
  shards.lifeTicksMax = 105U;
  shards.sizeMin = 0.22f;
  shards.sizeMax = 0.42f;
  shards.rotationMinRadians = 0.0f;
  shards.rotationMaxRadians = 6.2831853f;
  shards.baseColorRgba = {0.58f, 0.50f, 0.44f, 1.0f};
  shards.hdrIntensity = 1.0f;
  shards.gravity = {0.0f, -14.0f, 0.0f};
  shards.drag = 0.25f;
  shards.angularVelocityMin = -6.5f;
  shards.angularVelocityMax = 6.5f;
  shards.lightingInfluence = 0.95f;
  shards.fogInfluence = 0.85f;
  shards.collisionMode = VfxCollisionMode::Bounce;
  shards.collisionPlaneY = 0.0f;
  shards.collisionBounce = 0.48f;
  shards.collisionFriction = 0.32f;
  shards.collisionRadius = 0.14f;
  shards.meshShape = VfxMeshShape::Shard;
  shards.meshScale = {0.85f, 1.35f, 0.65f};
  shards.spinAxis = {0.0f, 0.0f, 0.0f};
  shards.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    shards.sizeOverLifeLut[i] = 1.0f - 0.25f * std::pow(u, 2.0f);
    shards.colorOverLifeLut[i * 4U + 3U] = u < 0.85f ? 1.0f : std::max(0.0f, (1.0f - u) / 0.15f);
  }
  shards.subEmitters = {
      {.trigger = VfxSubEmitterTrigger::OnCollision,
       .targetEmitterIndex = 1U,
       .spawnCount = 4U,
       .probability = 1.0f,
       .inheritVelocity = 0.25f,
       .inheritColor = false},
      {.trigger = VfxSubEmitterTrigger::OnCollision,
       .targetEmitterIndex = 2U,
       .spawnCount = 2U,
       .probability = 1.0f,
       .inheritVelocity = 0.10f,
       .inheritColor = false},
  };

  // [1]: Triggered impact sparks on collision (killed on plane).
  VfxEmitterProgram sparks{};
  sparks.id = "impact_sparks";
  sparks.stableHash = computeVfxStableHash(sparks.id);
  sparks.space = VfxSimulationSpace::World;
  sparks.emitShape = VfxEmitShape::Sphere;
  sparks.renderMode = VfxRenderMode::StretchedBillboard;
  sparks.blendMode = VfxBlendMode::Additive;
  sparks.proceduralShape = VfxProceduralShape::SparkStreak;
  sparks.triggeredOnly = true;
  sparks.capacity = 256U;
  sparks.shapeRadius = 0.06f;
  sparks.speedMin = 2.0f;
  sparks.speedMax = 5.5f;
  sparks.tiltMinRadians = 0.25f;
  sparks.tiltMaxRadians = 1.25f;
  sparks.lifeTicksMin = 14U;
  sparks.lifeTicksMax = 24U;
  sparks.sizeMin = 0.06f;
  sparks.sizeMax = 0.12f;
  sparks.baseColorRgba = {1.0f, 0.70f, 0.22f, 1.0f};
  sparks.hdrIntensity = 4.2f;
  sparks.gravity = {0.0f, -12.0f, 0.0f};
  sparks.drag = 1.2f;
  sparks.stretchFactor = 0.06f;
  sparks.stretchMinLength = 0.10f;
  sparks.fogInfluence = 0.35f;
  sparks.collisionMode = VfxCollisionMode::Kill;
  sparks.collisionPlaneY = -0.02f;
  sparks.collisionRadius = 0.02f;
  sparks.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    sparks.sizeOverLifeLut[i] = 1.0f - 0.5f * u;
    sparks.colorOverLifeLut[i * 4U + 3U] = std::pow(1.0f - u, 1.5f);
  }

  // [2]: Triggered turbulent dust puff on collision.
  VfxEmitterProgram dust{};
  dust.id = "impact_dust";
  dust.stableHash = computeVfxStableHash(dust.id);
  dust.space = VfxSimulationSpace::World;
  dust.emitShape = VfxEmitShape::Sphere;
  dust.renderMode = VfxRenderMode::Billboard;
  dust.blendMode = VfxBlendMode::PremultipliedAlpha;
  dust.proceduralShape = VfxProceduralShape::SoftSmokePuff;
  dust.triggeredOnly = true;
  dust.capacity = 128U;
  dust.shapeRadius = 0.18f;
  dust.speedMin = 0.35f;
  dust.speedMax = 1.1f;
  dust.tiltMinRadians = 0.15f;
  dust.tiltMaxRadians = 0.95f;
  dust.lifeTicksMin = 30U;
  dust.lifeTicksMax = 44U;
  dust.sizeMin = 0.55f;
  dust.sizeMax = 0.95f;
  dust.rotationMinRadians = 0.0f;
  dust.rotationMaxRadians = 6.2831853f;
  dust.baseColorRgba = {0.62f, 0.58f, 0.52f, 0.65f};
  dust.hdrIntensity = 1.0f;
  dust.buoyancy = 0.45f;
  dust.drag = 2.4f;
  dust.softFadeMeters = 0.30f;
  dust.lightingInfluence = 0.85f;
  dust.fogInfluence = 0.90f;
  dust.turbulenceStrength = 1.8f;
  dust.turbulenceFrequency = 1.2f;
  dust.turbulenceScrollSpeed = 0.4f;
  dust.colorOverLifeLut = makeIdentityVfxColorLut();
  for (std::size_t i = 0; i < kVfxCurveSampleCount; ++i) {
    const float u = static_cast<float>(i) / static_cast<float>(kVfxCurveSampleCount - 1U);
    dust.sizeOverLifeLut[i] = 0.55f + 1.25f * u;
    dust.colorOverLifeLut[i * 4U + 3U] = std::min(1.0f, u * 5.0f) * std::pow(1.0f - u, 1.5f);
  }

  p.emitters = {std::move(shards), std::move(sparks), std::move(dust)};
  return p;
}

}  // namespace atlantis::asset_system
