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

Value encode(const connection::assets::AssetSummary& v) {
  Value out = Value::object();
  out.set("guid", encodeAsset(v.guid));
  out.set("type", Value::string(std::string(connection::assets::toString(v.type))));
  out.set("source", Value::string(v.source));
  if (v.logicalPath) out.set("logicalPath", Value::string(*v.logicalPath));
  if (v.displayName) out.set("displayName", Value::string(*v.displayName));
  if (v.isPrefab) out.set("isPrefab", Value::boolean(true));
  return out;
}
Value encode(const connection::assets::AssetDetails& v) {
  Value out = encode(connection::assets::AssetSummary{v.guid, v.type, v.source, v.displayName, v.logicalPath, v.isPrefab});
  out.set("artifactSchema", Value::number(static_cast<std::uint64_t>(v.artifactSchema)));
  out.set("sourceSchema", v.sourceSchema ? Value::number(static_cast<std::uint64_t>(*v.sourceSchema)) : Value());
  out.set("tool", Value::string(v.tool));
  Value deps = Value::array();
  for (const auto& guid : v.dependencies) deps.push(encodeAsset(guid));
  out.set("dependencies", std::move(deps));
  return out;
}
std::optional<connection::assets::AssetSummary> decodeAssetSummary(const Value& v) {
  const auto* g = v.find("guid");
  const auto* t = v.find("type");
  const auto* s = v.find("source");
  if (!g || !t || !s || !s->isString()) return std::nullopt;
  auto guid = decodeAsset(*g);
  if (!guid || *guid == asset_system::AssetGuid{}) return std::nullopt;
  const auto type = decodeAssetType(*t);
  if (!type) return std::nullopt;
  std::optional<std::string> displayName;
  for (const auto& [key, field] : v.asObject()) {
    if (key != "displayName") continue;
    if (displayName || *type != connection::assets::AssetType::Texture || !field.isString() ||
        !connection::assets::validImportName(field.asString())) return std::nullopt;
    displayName = field.asString();
  }
  std::optional<std::string> logicalPath;
  for (const auto& [key, field] : v.asObject()) {
    if (key != "logicalPath") continue;
    const std::string_view source = s->asString();
    constexpr std::string_view prefix = "content:texture_", suffix = "/source.png";
    if (logicalPath || *type != connection::assets::AssetType::Texture || !field.isString() ||
        !source.starts_with(prefix) || !source.ends_with(suffix) ||
        source.size() <= prefix.size() + suffix.size() ||
        !connection::assets::validImportName(source.substr(prefix.size(), source.size() - prefix.size() - suffix.size())) ||
        !connection::assets::validTextureLogicalPath(field.asString())) return std::nullopt;
    logicalPath = field.asString();
  }
  const auto* prefab = v.find("isPrefab");
  if (prefab && (!prefab->isBool() || *type != connection::assets::AssetType::Scene)) return std::nullopt;
  return connection::assets::AssetSummary{*guid, *type, s->asString(), std::move(displayName), std::move(logicalPath),
                                          prefab && prefab->asBool()};
}
std::optional<connection::assets::AssetDetails> decodeAssetDetails(const Value& v) {
  auto summary = decodeAssetSummary(v);
  const auto* a = v.find("artifactSchema");
  const auto* s = v.find("sourceSchema");
  const auto* t = v.find("tool");
  const auto* d = v.find("dependencies");
  if (!summary || !a || !s || !t || !t->isString() || !d || !d->isArray()) return std::nullopt;
  auto artifact = decodeUInt64(*a);
  if (!artifact || *artifact > UINT32_MAX) return std::nullopt;
  std::optional<std::uint32_t> source;
  if (!s->isNull()) {
    auto n = decodeUInt64(*s);
    if (!n || *n > UINT32_MAX) return std::nullopt;
    source = static_cast<std::uint32_t>(*n);
  }
  std::vector<asset_system::AssetGuid> deps;
  for (const auto& item : d->asArray()) {
    auto guid = decodeAsset(item);
    if (!guid || *guid == asset_system::AssetGuid{} || (!deps.empty() && !(deps.back() < *guid))) return std::nullopt;
    deps.push_back(*guid);
  }
  return connection::assets::AssetDetails{summary->guid, summary->type, summary->source,
      static_cast<std::uint32_t>(*artifact), source, t->asString(), std::move(deps), std::move(summary->displayName),
      std::move(summary->logicalPath), summary->isPrefab};
}
std::optional<connection::assets::AssetError> decodeAssetError(const Value& v) {
  if (!v.isString()) return std::nullopt;
  for (auto error : {connection::assets::AssetError::CatalogUnavailable, connection::assets::AssetError::UnknownAsset})
    if (v.asString() == connection::assets::toString(error)) return error;
  return std::nullopt;
}

namespace {
namespace ca = connection::assets;
template<class Enum>
std::optional<Enum> rebuildToken(const Value* value, Enum last) {
  if (!value || !value->isString()) return std::nullopt;
  for (unsigned i = 0; i <= static_cast<unsigned>(last); ++i) {
    auto token = static_cast<Enum>(i);
    if (value->asString() == ca::toString(token)) return token;
  }
  return std::nullopt;
}
std::optional<asset_system::AssetGuid> nonNilAsset(const Value* value) {
  if (!value) return std::nullopt;
  const auto guid = decodeAsset(*value);
  return guid && *guid != asset_system::AssetGuid{} ? guid : std::nullopt;
}
std::optional<ca::RebuildFailure> decodeRebuildFailure(const Value& value) {
  const auto stage = rebuildToken(value.find("stage"), ca::RebuildStage::Publication);
  const auto code = rebuildToken(value.find("code"), ca::RebuildFailureCode::TimedOut);
  const auto* diagnostic = value.find("diagnostic");
  if (!stage || !code || !ca::validFailure(*stage, *code) || !diagnostic ||
      !diagnostic->isString() || diagnostic->asString().size() > 4096) return std::nullopt;
  std::optional<std::uint32_t> exit;
  if (const auto* item = value.find("exitCode")) {
    const auto number = decodeUInt64(*item);
    if (!number || *number > UINT32_MAX) return std::nullopt;
    exit = static_cast<std::uint32_t>(*number);
  }
  return ca::RebuildFailure{*stage, *code, diagnostic->asString(), exit};
}
}  // namespace

Value encode(const ca::RebuildJob& job) {
  Value out = Value::object();
  out.set("id", encodeAsset(job.id.value));
  out.set("asset", encodeAsset(job.asset));
  out.set("state", Value::string(std::string(ca::toString(job.state))));
  if (job.generation) out.set("generation", encodeAsset(job.generation->value));
  if (job.failure) {
    Value f = Value::object();
    f.set("stage", Value::string(std::string(ca::toString(job.failure->stage))));
    f.set("code", Value::string(std::string(ca::toString(job.failure->code))));
    f.set("diagnostic", Value::string(job.failure->diagnostic));
    if (job.failure->exitCode) f.set("exitCode", Value::number(static_cast<std::uint64_t>(*job.failure->exitCode)));
    out.set("failure", std::move(f));
  }
  return out;
}
Value encode(const ca::RebuildStatus& status) {
  Value out = Value::object();
  out.set("activeGeneration", status.activeGeneration ? encodeAsset(status.activeGeneration->value) : Value());
  out.set("job", status.job ? encode(*status.job) : Value());
  return out;
}
std::optional<ca::RebuildJob> decodeRebuildJob(const Value& value) {
  const auto id = nonNilAsset(value.find("id"));
  const auto asset = nonNilAsset(value.find("asset"));
  const auto state = rebuildToken(value.find("state"), ca::RebuildState::Failed);
  const auto* generation = value.find("generation");
  const auto* failure = value.find("failure");
  if (!id || !asset || !state || (generation != nullptr) != (*state == ca::RebuildState::Succeeded) ||
      (failure != nullptr) != (*state == ca::RebuildState::Failed)) return std::nullopt;
  ca::RebuildJob job{{*id}, *asset, *state, {}, {}};
  if (generation) {
    const auto guid = nonNilAsset(generation);
    if (!guid) return std::nullopt;
    job.generation = ca::GenerationId{*guid};
  }
  if (failure && !(job.failure = decodeRebuildFailure(*failure))) return std::nullopt;
  return job;
}
std::optional<ca::RebuildStatus> decodeRebuildStatus(const Value& value) {
  const auto* active = value.find("activeGeneration");
  const auto* job = value.find("job");
  if (!active || !job) return std::nullopt;
  ca::RebuildStatus out;
  if (!active->isNull()) {
    const auto guid = nonNilAsset(active);
    if (!guid) return std::nullopt;
    out.activeGeneration = ca::GenerationId{*guid};
  }
  if (!job->isNull() && !(out.job = decodeRebuildJob(*job))) return std::nullopt;
  return out;
}
std::optional<ca::MoveTextureError> decodeMoveTextureError(const Value& value, bool) {
  if (!value.isString()) return std::nullopt;
  for (unsigned i = 0; i <= static_cast<unsigned>(ca::MoveTextureError::Unchanged); ++i) {
    const auto error = static_cast<ca::MoveTextureError>(i);
    if (value.asString() == ca::toString(error)) return error;
  }
  return std::nullopt;
}
std::optional<ca::RenameTextureError> decodeRenameTextureError(const Value& value, bool) {
  if (!value.isString()) return std::nullopt;
  for (unsigned i = 0; i <= static_cast<unsigned>(ca::RenameTextureError::Unchanged); ++i) {
    const auto error = static_cast<ca::RenameTextureError>(i);
    if (value.asString() == ca::toString(error)) return error;
  }
  return std::nullopt;
}
Value encode(const ca::TextureRemovalCheck& check) {
  Value out = Value::object();
  out.set("id", encodeAsset(check.id.value));
  out.set("asset", encodeAsset(check.target.asset));
  out.set("expectedGeneration", encodeAsset(check.target.expectedGeneration.value));
  out.set("state", Value::string(std::string(ca::toString(check.state))));
  Value blockers = Value::array();
  for (const auto& blocker : check.blockers) {
    Value entry = Value::object();
    entry.set("asset", encodeAsset(blocker.asset));
    entry.set("source", Value::string(blocker.source));
    entry.set("slot", blocker.slot ? Value::string(std::string(ca::toString(*blocker.slot))) : Value());
    blockers.push(std::move(entry));
  }
  out.set("blockers", std::move(blockers));
  out.set("truncated", Value::boolean(check.truncated));
  out.set("incomplete", Value::boolean(check.incomplete));
  out.set("diagnostic", Value::string(check.diagnostic));
  return out;
}

std::optional<ca::TextureRemovalCheck> decodeTextureRemovalCheck(const Value& value) {
  using S = ca::TextureRemovalState;
  const auto id = nonNilAsset(value.find("id"));
  const auto asset = nonNilAsset(value.find("asset"));
  const auto generation = nonNilAsset(value.find("expectedGeneration"));
  const auto state = rebuildToken(value.find("state"), S::StaleCheck);
  const auto* blockers = value.find("blockers");
  const auto* truncated = value.find("truncated");
  const auto* incomplete = value.find("incomplete");
  const auto* diagnostic = value.find("diagnostic");
  if (!value.isObject() || value.asObject().size() != 8 || !id || !asset || !generation || !state ||
      !blockers || !blockers->isArray() || blockers->asArray().size() > ca::kTextureRemovalBlockerLimit ||
      !truncated || !truncated->isBool() || !incomplete || !incomplete->isBool() ||
      !diagnostic || !diagnostic->isString() || diagnostic->asString().size() > 4096) return {};
  if ((*state == S::Referenced) != !blockers->asArray().empty() ||
      (truncated->asBool() && blockers->asArray().size() != ca::kTextureRemovalBlockerLimit) ||
      ((*state == S::Checking || *state == S::Ready) && (incomplete->asBool() || !diagnostic->asString().empty())) ||
      (*state == S::CheckIncomplete && !incomplete->asBool())) return {};
  ca::TextureRemovalCheck out{{*id}, {*asset, {*generation}}, *state, {},
                             truncated->asBool(), incomplete->asBool(), diagnostic->asString()};
  for (const auto& entry : blockers->asArray()) {
    const auto dependent = nonNilAsset(entry.find("asset"));
    const auto* source = entry.find("source");
    const auto* slot = entry.find("slot");
    if (!entry.isObject() || entry.asObject().size() != 3 || !dependent || !source ||
        !source->isString() || source->asString().empty() || source->asString().size() > 4096 || !slot) return {};
    const auto parsed = slot->isNull() ? std::nullopt : rebuildToken(slot, ca::TextureReferenceSlot::Emissive);
    if (!parsed && !slot->isNull()) return {};
    ca::TextureRemovalBlocker blocker{*dependent, source->asString(), parsed};
    if (std::ranges::find(out.blockers, blocker) != out.blockers.end()) return {};
    out.blockers.push_back(std::move(blocker));
  }
  return out;
}

std::optional<ca::TextureRemovalError> decodeTextureRemovalError(const Value& value, bool) {
  return rebuildToken(&value, ca::TextureRemovalError::UnknownCheck);
}
std::optional<ca::RebuildError> decodeRebuildError(const Value& value, bool start) {
  const auto error = rebuildToken(&value, ca::RebuildError::UnknownJob);
  if (!error || *error == ca::RebuildError::Unavailable) return error;
  return (*error == ca::RebuildError::UnknownJob) != start ? error : std::nullopt;
}

std::optional<ca::PreviewError> decodePreviewError(const Value& value) {
  return rebuildToken(&value, ca::PreviewError::RenderFailed);
}

std::optional<ca::MeshMaterialPreviewError> decodeMeshMaterialPreviewError(const Value& value) {
  return rebuildToken(&value, ca::MeshMaterialPreviewError::RenderFailed);
}

Value encode(const ca::ImportJob& job) {
  Value out = Value::object();
  out.set("id", encodeAsset(job.id.value));
  out.set("name", Value::string(job.name));
  out.set("mode", Value::string(std::string(ca::toString(job.mode))));
  out.set("state", Value::string(std::string(ca::toString(job.state))));
  if (job.rootGuid) out.set("rootGuid", encodeAsset(*job.rootGuid));
  if (job.generation) out.set("generation", encodeAsset(job.generation->value));
  if (job.failure) {
    const auto& failure = *job.failure;
    Value f = Value::object();
    f.set("stage", Value::string(std::string(ca::toString(failure.stage))));
    f.set("code", Value::string(std::string(ca::toString(failure.code))));
    f.set("diagnostic", Value::string(failure.diagnostic));
    f.set("registration", Value::string(std::string(ca::toString(failure.registration))));
    if (failure.exitCode) f.set("exitCode", Value::number(static_cast<std::uint64_t>(*failure.exitCode)));
    if (failure.registeredRootGuid) f.set("registeredRootGuid", encodeAsset(*failure.registeredRootGuid));
    out.set("failure", std::move(f));
  }
  return out;
}
Value encode(const ca::ImportStatus& status) {
  Value out = Value::object();
  out.set("activeGeneration", status.activeGeneration ? encodeAsset(status.activeGeneration->value) : Value());
  out.set("job", status.job ? encode(*status.job) : Value());
  return out;
}
std::optional<ca::ImportJob> decodeImportJob(const Value& value) {
  const auto id = nonNilAsset(value.find("id"));
  const auto* name = value.find("name");
  const auto mode = rebuildToken(value.find("mode"), ca::ImportMode::Resume);
  const auto state = rebuildToken(value.find("state"), ca::RebuildState::Failed);
  if (!id || !name || !name->isString() || !ca::validImportName(name->asString()) || !mode || !state)
    return std::nullopt;
  const auto* root = value.find("rootGuid");
  const auto* generation = value.find("generation");
  const auto* failure = value.find("failure");
  const bool success = *state == ca::RebuildState::Succeeded;
  if (static_cast<bool>(root) != success || static_cast<bool>(generation) != success ||
      static_cast<bool>(failure) != (*state == ca::RebuildState::Failed)) return std::nullopt;
  ca::ImportJob job{{*id}, name->asString(), *mode, *state, {}, {}, {}};
  if (success) {
    const auto selected = nonNilAsset(generation);
    job.rootGuid = nonNilAsset(root);
    if (!selected || !job.rootGuid) return std::nullopt;
    job.generation = ca::GenerationId{*selected};
  }
  if (failure) {
    const auto stage = rebuildToken(failure->find("stage"), ca::ImportStage::Publication);
    const auto code = rebuildToken(failure->find("code"), ca::ImportFailureCode::TimedOut);
    const auto registration = rebuildToken(failure->find("registration"), ca::RegistrationState::Unknown);
    const auto* diagnostic = failure->find("diagnostic");
    const auto* committed = failure->find("registeredRootGuid");
    const auto registeredRoot = nonNilAsset(committed);
    if (!stage || !code || !ca::validFailure(*stage, *code) || !registration || !diagnostic ||
        !diagnostic->isString() || diagnostic->asString().size() > 4096 ||
        static_cast<bool>(committed) != (*registration == ca::RegistrationState::Committed) ||
        (committed && !registeredRoot)) return std::nullopt;
    std::optional<std::uint32_t> exit;
    if (const auto* raw = failure->find("exitCode")) {
      const auto number = decodeUInt64(*raw);
      if (!number || *number > UINT32_MAX) return std::nullopt;
      exit = static_cast<std::uint32_t>(*number);
    }
    job.failure = ca::ImportFailure{*stage, *code, diagnostic->asString(), exit, *registration, registeredRoot};
  }
  return job;
}
std::optional<ca::ImportStatus> decodeImportStatus(const Value& value) {
  const auto* active = value.find("activeGeneration");
  const auto* job = value.find("job");
  if (!active || !job) return std::nullopt;
  ca::ImportStatus status;
  if (!active->isNull()) {
    const auto guid = nonNilAsset(active);
    if (!guid) return std::nullopt;
    status.activeGeneration = ca::GenerationId{*guid};
  }
  if (!job->isNull() && !(status.job = decodeImportJob(*job))) return std::nullopt;
  return status;
}
Value encode(const ca::TextureImportJob& job) {
  return encode(ca::ImportJob{{job.id.value}, job.name, job.mode, job.state, job.rootGuid, job.generation, job.failure});
}
Value encode(const ca::TextureImportStatus& status) {
  Value out = Value::object();
  out.set("activeGeneration", status.activeGeneration ? encodeAsset(status.activeGeneration->value) : Value());
  out.set("job", status.job ? encode(*status.job) : Value());
  out.set("workspaceNeedsRepair", Value::boolean(status.workspaceNeedsRepair));
  return out;
}
std::optional<ca::TextureImportJob> decodeTextureImportJob(const Value& value) {
  auto job = decodeImportJob(value);
  if (!job || !value.isObject() || value.asObject().size() !=
      (job->state == ca::RebuildState::Running ? 4u : job->state == ca::RebuildState::Succeeded ? 6u : 5u))
    return std::nullopt;
  if (job->failure) {
    const auto* failure = value.find("failure");
    if (!failure->isObject() || failure->asObject().size() !=
        (4u + (job->failure->exitCode ? 1u : 0u) + (job->failure->registeredRootGuid ? 1u : 0u)))
      return std::nullopt;
  }
  return ca::TextureImportJob{{job->id.value}, std::move(job->name), job->mode, job->state,
                              job->rootGuid, job->generation, std::move(job->failure)};
}
std::optional<ca::TextureImportStatus> decodeTextureImportStatus(const Value& value) {
  if (!value.isObject() || value.asObject().size() != 3) return std::nullopt;
  const auto* repair = value.find("workspaceNeedsRepair");
  const auto* job = value.find("job");
  const auto* generation = value.find("activeGeneration");
  if (!repair || !repair->isBool() || !job || !generation) return std::nullopt;
  ca::TextureImportStatus out{{}, {}, repair->asBool()};
  if (!generation->isNull()) {
    auto id = nonNilAsset(generation);
    if (!id) return std::nullopt;
    out.activeGeneration = ca::GenerationId{*id};
  }
  if (!job->isNull() && !(out.job = decodeTextureImportJob(*job))) return std::nullopt;
  return out;
}
std::optional<ca::ImportError> decodeImportError(const Value& value, bool start) {
  const auto error = rebuildToken(&value, ca::ImportError::UnknownJob);
  if (!error || *error == ca::ImportError::Unavailable) return error;
  return (*error == ca::ImportError::UnknownJob) != start ? error : std::nullopt;
}

}  // namespace atlantis::remote::codec
