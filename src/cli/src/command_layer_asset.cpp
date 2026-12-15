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

namespace detail {

std::optional<Reply> runAssetCommand(CommandLayerContext& ctx, std::span<const std::string_view> t,
                                     std::string_view /*line*/) {
  const auto is = [&](std::string_view a, std::string_view b) { return t.size() >= 2 && t[0] == a && t[1] == b; };
  (void)is;
  if (t[0] == "assets") {
    namespace ca = connection::assets;
    const std::string command = t.size() > 1 ? "assets " + std::string(t[1]) : "assets";
    auto verb = t.size() > 1 ? t[1] : std::string_view{};
    constexpr std::string_view mapsSuffix = "-with-maps", packedSuffix = "-with-metallic-roughness",
                               occlusionSuffix = "-with-occlusion", combinedSuffix = "-with-combined-maps";
    const bool withMaps = verb.ends_with(mapsSuffix);
    const bool withPacked = verb.ends_with(packedSuffix);
    if (withMaps) verb.remove_suffix(mapsSuffix.size());
    const bool withOcclusion = verb.ends_with(occlusionSuffix);
    const bool combined = verb.ends_with(combinedSuffix);
    if (combined) verb.remove_suffix(combinedSuffix.size());
    else if (withOcclusion) verb.remove_suffix(occlusionSuffix.size());
    else if (withPacked) verb.remove_suffix(packedSuffix.size());
    if (verb == "material-read" || verb == "material-save" || verb == "preview-material-draft" ||
        (!withMaps && !withPacked && !withOcclusion && !combined && verb == "material-status")) {
      const auto version = combined ? ca::MaterialRecipeVersion::WithCombinedMaps :
          withOcclusion ? ca::MaterialRecipeVersion::WithOcclusion :
          withPacked ? ca::MaterialRecipeVersion::WithMetallicRoughness :
          withMaps ? ca::MaterialRecipeVersion::WithMaps : ca::MaterialRecipeVersion::Basic;
      const auto usage = [&] { return failed(command, usageError(
          "assets material-read <GUID> | assets material-save <JSON> | assets material-status [<JobId>] | "
          "assets preview-material-draft <MeshGuid> <RecipeJSON>")); };
      const auto refusal = [&](ca::MaterialError error) {
        const std::string token(ca::toString(error));
        return failed(command, plainError(token, ErrorCategory::Refused, token));
      };
      auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
      const auto payload = [&](std::size_t first) -> std::optional<Value> {
        if (t.size() <= first) return {};
        std::string encoded;
        for (auto field : t.subspan(first)) {
          if (!encoded.empty()) encoded += ' ';
          encoded += field;
        }
        auto value = json::parse(encoded);
        return value.isOk() ? std::optional{std::move(value.value())} : std::nullopt;
      };
      const auto result = [&](Value body) {
        auto human = json::write(body) + "\n";
        return done(command, std::move(human), std::move(body));
      };
      if (verb == "material-save") {
        const auto encoded = payload(2);
        auto request = encoded ? ca::decodeMaterialSave(*encoded, version) : std::nullopt;
        if (!request) return usage();
        if (!endpoint) return refusal(ca::MaterialError::Unavailable);
        const auto saved = combined ? endpoint->materialSaveWithCombinedMaps(*request) :
            withOcclusion ? endpoint->materialSaveWithOcclusion(*request) :
            withPacked ? endpoint->materialSaveWithMetallicRoughness(*request) :
            withMaps ? endpoint->materialSaveWithMaps(*request) : endpoint->materialSave(*request);
        if (saved.isOk()) return result(ca::encodeMaterialJob(saved.value()));
        auto reply = refusal(saved.error());
        if (saved.error() == ca::MaterialError::Unavailable) {
          const auto target = ca::materialTarget(*request);
          auto context = Value::object();
          context.set("mode", Value::string(std::string(ca::toString(target.mode))));
          context.set("target", Value::string(target.name.empty()
              ? asset_system::toString(*target.material) : target.name));
          reply.result = std::move(context);
        }
        return reply;
      }
      if (verb == "material-status") {
        if (t.size() > 3) return usage();
        std::optional<ca::MaterialJobId> id;
        if (t.size() == 3) {
          auto guid = asset_system::parseAssetGuid(t[2]);
          if (guid.isErr()) return usage();
          id = ca::MaterialJobId{guid.value()};
        }
        if (!endpoint) return refusal(ca::MaterialError::Unavailable);
        const auto status = endpoint->materialStatus(id);
        if (status.isErr()) {
          auto reply = refusal(status.error());
          if (id) {
            reply.result = Value::object();
            reply.result.set("jobId", Value::string(asset_system::toString(id->value)));
          }
          return reply;
        }
        auto jsonStatus = ca::encodeMaterialStatus(status.value());
        if (status.value().job && status.value().job->failure) {
          const auto& failure = *status.value().job->failure;
          auto reply = failed(command, plainError(std::string(ca::toString(failure.code)),
                                                  ErrorCategory::Refused, failure.diagnostic));
          reply.text = json::write(jsonStatus) + "\n";
          reply.result = std::move(jsonStatus);
          return reply;
        }
        return result(std::move(jsonStatus));
      }
      if (t.size() < 3) return usage();
      const auto guid = asset_system::parseAssetGuid(t[2]);
      if (guid.isErr()) return usage();
      if (verb == "material-read") {
        if (t.size() != 3) return usage();
        if (!endpoint) return refusal(ca::MaterialError::CatalogUnavailable);
        const auto read = combined ? endpoint->materialReadWithCombinedMaps(guid.value()) :
            withOcclusion ? endpoint->materialReadWithOcclusion(guid.value()) :
            withPacked ? endpoint->materialReadWithMetallicRoughness(guid.value()) :
            withMaps ? endpoint->materialReadWithMaps(guid.value()) : endpoint->materialRead(guid.value());
        return read.isOk() ? result(ca::encodeMaterialRead(read.value(), version)) : refusal(read.error());
      }
      const auto encoded = payload(3);
      auto recipe = encoded ? ca::decodeMaterialRecipe(*encoded, version) : std::nullopt;
      if (!recipe) return usage();
      if (!endpoint) return refusal(ca::MaterialError::Unsupported);
      const auto image = combined ? endpoint->previewMaterialDraftWithCombinedMaps(guid.value(), *recipe) :
            withOcclusion ? endpoint->previewMaterialDraftWithOcclusion(guid.value(), *recipe) :
          withPacked ? endpoint->previewMaterialDraftWithMetallicRoughness(guid.value(), *recipe) :
          withMaps ? endpoint->previewMaterialDraftWithMaps(guid.value(), *recipe)
                   : endpoint->previewMaterialDraft(guid.value(), *recipe);
      if (image.isErr()) return refusal(image.error());
      auto png = ca::encodeMaterialDraftPreview(image.value(), version);
      if (!png) return refusal(ca::MaterialError::RenderFailed);
      return done(command, "Draft material preview: " + std::to_string(image.value().png.size()) +
                           " bytes (image/png; use --json for bytes)\n", std::move(*png));
    }
    if (t.size() > 1 && (t[1] == "check-texture-removal" ||
        t[1] == "texture-removal-check-status" || t[1] == "remove-texture")) {
      const bool status = t[1] == "texture-removal-check-status";
      const bool removing = t[1] == "remove-texture";
      const auto usage = "assets check-texture-removal <GUID> <ExpectedGeneration> | "
          "assets texture-removal-check-status <CheckId> | assets remove-texture <GUID> <ExpectedGeneration> <CheckId>";
      if (t.size() != (status ? 3u : removing ? 5u : 4u)) return failed(command, usageError(usage));
      const auto guid = [](std::string_view text) -> std::optional<asset_system::AssetGuid> {
        auto parsed = asset_system::parseAssetGuid(text);
        return parsed.isOk() && asset_system::toString(parsed.value()) == text
            ? std::optional{parsed.value()} : std::nullopt;
      };
      const auto asset = status ? std::nullopt : guid(t[2]);
      const auto generation = status ? std::nullopt : guid(t[3]);
      const auto check = status ? guid(t[2]) : removing ? guid(t[4]) : std::nullopt;
      if ((!status && (!asset || !generation)) || ((status || removing) && !check))
        return failed(command, usageError(usage));
      auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
      const auto refused = [&](ca::TextureRemovalError error) {
        const auto text = std::string(ca::toString(error));
        auto reply = failed(command, plainError(text, ErrorCategory::Refused, text));
        reply.result = Value::object();
        if (asset) reply.result.set("asset", Value::string(asset_system::toString(*asset)));
        if (generation) reply.result.set("expectedGeneration", Value::string(asset_system::toString(*generation)));
        if (check) reply.result.set("checkId", Value::string(asset_system::toString(*check)));
        return reply;
      };
      if (!endpoint) return refused(ca::TextureRemovalError::Unavailable);
      if (removing) {
        auto accepted = endpoint->removeTexture({*asset, {*generation}}, {*check});
        if (accepted.isErr()) return refused(accepted.error());
        Value out = Value::object();
        out.set("id", Value::string(asset_system::toString(accepted.value().id.value)));
        out.set("asset", Value::string(asset_system::toString(*asset)));
        out.set("state", Value::string("Running"));
        auto human = json::write(out) + "\n";
        return done(command, std::move(human), std::move(out));
      }
      const auto result = status ? endpoint->textureRemovalCheckStatus({*check})
                                 : endpoint->checkTextureRemoval({*asset, {*generation}});
      if (result.isErr()) return refused(result.error());
      const auto& receipt = result.value();
      Value out = Value::object();
      out.set("id", Value::string(asset_system::toString(receipt.id.value)));
      out.set("asset", Value::string(asset_system::toString(receipt.target.asset)));
      out.set("expectedGeneration", Value::string(asset_system::toString(receipt.target.expectedGeneration.value)));
      out.set("state", Value::string(std::string(ca::toString(receipt.state))));
      Value blockers = Value::array();
      for (const auto& blocker : receipt.blockers) {
        Value entry = Value::object();
        entry.set("asset", Value::string(asset_system::toString(blocker.asset)));
        entry.set("source", Value::string(blocker.source));
        entry.set("slot", blocker.slot ? Value::string(std::string(ca::toString(*blocker.slot))) : Value());
        blockers.push(std::move(entry));
      }
      out.set("blockers", std::move(blockers));
      out.set("truncated", Value::boolean(receipt.truncated));
      out.set("incomplete", Value::boolean(receipt.incomplete));
      out.set("diagnostic", Value::string(receipt.diagnostic));
      auto human = json::write(out) + "\n";
      if (receipt.state == ca::TextureRemovalState::Checking || receipt.state == ca::TextureRemovalState::Ready)
        return done(command, std::move(human), std::move(out));
      const auto state = std::string(ca::toString(receipt.state));
      auto reply = failed(command, plainError(state, ErrorCategory::Refused,
          receipt.diagnostic.empty() ? state : receipt.diagnostic));
      reply.text = std::move(human);
      reply.result = std::move(out);
      return reply;
    }
    const bool rebuild = t.size() > 1 && t[1] == "rebuild";
    const bool gltfReview = t.size() > 1 && t[1] == "static-group-reimport-review";
    const bool gltfConfirm = t.size() > 1 && t[1] == "static-group-reimport-confirm";
    const bool move = t.size() > 1 && t[1] == "move-texture";
    const bool rename = t.size() > 1 && t[1] == "rename-texture";
    const bool rebuildStatus = t.size() > 1 && t[1] == "rebuild-status";
    const bool import = t.size() > 1 && t[1] == "import";
    const bool importStatus = t.size() > 1 && t[1] == "import-status";
    const bool normalImport = t.size() > 1 && t[1] == "normal-map-import";
    const bool normalStatus = t.size() > 1 && t[1] == "normal-map-import-status";
    const bool packedImport = t.size() > 1 && t[1] == "metallic-roughness-import";
    const bool packedStatus = t.size() > 1 && t[1] == "metallic-roughness-import-status";
    const bool occlusionImport = t.size() > 1 && t[1] == "occlusion-import";
    const bool occlusionStatus = t.size() > 1 && t[1] == "occlusion-import-status";
    const bool texture = occlusionImport || normalImport || packedImport || (t.size() > 1 && t[1] == "texture-import");
    const bool textureStatus = occlusionStatus || normalStatus || packedStatus || (t.size() > 1 && t[1] == "texture-import-status");
    const auto mode = t.size() == 4 && t[3] == "--resume" ? ca::ImportMode::Resume : ca::ImportMode::Register;
    if (!((move && t.size() == 6) || (rename && t.size() == 5) || ((rebuild || gltfConfirm) && t.size() == 3) ||
          (gltfReview && t.size() == 4) || ((rebuildStatus || importStatus || textureStatus) && t.size() <= 3) ||
          ((import || texture) && ((t.size() == 3) || mode == ca::ImportMode::Resume) && ca::validImportName(t[2]))))
      return failed(command, usageError("assets move-texture <GUID> <ExpectedGeneration> <ExpectedPath> <DestinationPath> | "
                                         "assets rename-texture <GUID> <ExpectedGeneration> <DisplayName> | "
                                         "assets rebuild <GUID> | assets rebuild-status [<JobId>] | "
                                         "assets import <name> [--resume] | assets import-status [<JobId>] | "
                                         "assets texture-import <name> [--resume] | assets texture-import-status [<JobId>] | "
                                         "assets normal-map-import <name> [--resume] | assets normal-map-import-status [<JobId>]"));
    std::optional<asset_system::AssetGuid> id;
    if (!import && !texture && t.size() == 3) {
      const auto parsed = asset_system::parseAssetGuid(t[2]);
      if (parsed.isErr()) return failed(command, usageError("expected a non-nil canonical GUID"));
      id = parsed.value();
    }
    auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
    const auto refuse = [&](auto error) {
      const std::string text(ca::toString(error));
      return failed(command, plainError(text, ErrorCategory::Refused, text));
    };
    if (!endpoint) return refuse(ca::RebuildError::Unavailable);
    const auto jobJson = [](const auto& job) {
      Value result = Value::object();
      result.set("id", Value::string(asset_system::toString(job.id.value)));
      if constexpr (requires { job.asset; }) {
        result.set("asset", Value::string(asset_system::toString(job.asset)));
      } else {
        result.set("name", Value::string(job.name));
        result.set("mode", Value::string(std::string(ca::toString(job.mode))));
        if (job.rootGuid) result.set("rootGuid", Value::string(asset_system::toString(*job.rootGuid)));
      }
      result.set("state", Value::string(std::string(ca::toString(job.state))));
      if (job.generation) result.set("generation", Value::string(asset_system::toString(job.generation->value)));
      if (job.failure) {
        const auto& failure = *job.failure;
        Value detail = Value::object();
        detail.set("stage", Value::string(std::string(ca::toString(failure.stage))));
        detail.set("code", Value::string(std::string(ca::toString(failure.code))));
        detail.set("diagnostic", Value::string(failure.diagnostic));
        if (failure.exitCode) detail.set("exitCode", Value::number(static_cast<std::uint64_t>(*failure.exitCode)));
        if constexpr (requires { failure.registration; }) {
          detail.set("registration", Value::string(std::string(ca::toString(failure.registration))));
          if (failure.registeredRootGuid)
            detail.set("registeredRootGuid", Value::string(asset_system::toString(*failure.registeredRootGuid)));
        }
        result.set("failure", std::move(detail));
      }
      return result;
    };
    const auto renderStart = [&](const auto& accepted) {
      if (accepted.isErr()) return refuse(accepted.error());
      auto result = jobJson(accepted.value());
      auto human = json::write(result) + "\n";
      return done(command, std::move(human), std::move(result));
    };
    const auto renderStatus = [&](const auto& queried) {
      if (queried.isErr()) return refuse(queried.error());
      const auto& status = queried.value();
      Value result = Value::object();
      result.set("activeGeneration", status.activeGeneration
          ? Value::string(asset_system::toString(status.activeGeneration->value)) : Value());
      result.set("job", status.job ? jobJson(*status.job) : Value());
      if constexpr (requires { status.workspaceNeedsRepair; })
        result.set("workspaceNeedsRepair", Value::boolean(status.workspaceNeedsRepair));
      auto human = json::write(result) + "\n";
      if (status.job && status.job->failure) {
        const auto& failure = *status.job->failure;
        auto reply = failed(command, plainError(std::string(ca::toString(failure.code)), ErrorCategory::Refused,
                                                failure.diagnostic));
        reply.result = std::move(result);
        reply.text = std::move(human);
        return reply;
      }
      return done(command, std::move(human), std::move(result));
    };
    if (rename) {
      const auto asset = asset_system::parseAssetGuid(t[2]);
      const auto generation = asset_system::parseAssetGuid(t[3]);
      if (asset.isErr() || generation.isErr() || asset_system::toString(asset.value()) != t[2] ||
          asset_system::toString(generation.value()) != t[3])
        return failed(command, usageError("assets rename-texture <GUID> <ExpectedGeneration> <DisplayName>"));
      auto reply = renderStart(endpoint->renameTexture({asset.value(), {generation.value()}, std::string(t[4])}));
      if (reply.error) {
        reply.result = Value::object();
        reply.result.set("asset", Value::string(std::string(t[2])));
        reply.result.set("expectedGeneration", Value::string(std::string(t[3])));
        reply.result.set("displayName", Value::string(std::string(t[4])));
      }
      return reply;
    }
    if (move) {
      const auto asset = asset_system::parseAssetGuid(t[2]);
      const auto generation = asset_system::parseAssetGuid(t[3]);
      if (asset.isErr() || generation.isErr() || asset_system::toString(asset.value()) != t[2] ||
          asset_system::toString(generation.value()) != t[3])
        return failed(command, usageError("assets move-texture <GUID> <ExpectedGeneration> <ExpectedPath> <DestinationPath>"));
      auto reply = renderStart(endpoint->moveTexture({asset.value(), {generation.value()}, std::string(t[4]), std::string(t[5])}));
      if (reply.error) {
        reply.result = Value::object();
        reply.result.set("asset", Value::string(std::string(t[2])));
        reply.result.set("expectedGeneration", Value::string(std::string(t[3])));
        reply.result.set("destinationLogicalPath", Value::string(std::string(t[5])));
      }
      return reply;
    }
    if (gltfReview || gltfConfirm) {
      using Mode = ca::StaticGroupReviewMode;
      const auto usage = [&] { return failed(command, usageError(gltfConfirm ?
          "assets static-group-reimport-confirm <review-id>" :
          "assets static-group-reimport-review begin|read|cancel <guid>")); };
      const auto token = gltfConfirm ? t[2] : t[3];
      const auto guid = asset_system::parseAssetGuid(token);
      if (guid.isErr() || guid.value() == asset_system::AssetGuid{} || asset_system::toString(guid.value()) != token) return usage();
      if (gltfConfirm) {
        auto reply = renderStart(endpoint->commitStaticGroupReimport(guid.value()));
        if (reply.error) reply.result = Value::object().set("reviewId", Value::string(std::string(token)));
        return reply;
      }
      if (t[2] != "begin" && t[2] != "read" && t[2] != "cancel") return usage();
      const auto result = endpoint->staticGroupReimportReview({t[2] == "begin" ? Mode::Begin : t[2] == "read" ? Mode::Read : Mode::Cancel,
                                                                guid.value()});
      if (result.isErr()) return refuse(result.error());
      auto encoded = ca::encodeStaticGroupReview(result.value());
      if (!encoded) return refuse(ca::RebuildError::Unavailable);
      auto human = json::write(*encoded) + "\n";
      return done(command, std::move(human), std::move(*encoded));
    }
    if (rebuild) return renderStart(endpoint->rebuild(*id));
    if (import) return renderStart(endpoint->importAsset(t[2], mode));
    if (importStatus) return renderStatus(endpoint->importStatus(id ? std::optional{ca::ImportId{*id}} : std::nullopt));
    if (texture) {
      auto reply = renderStart(occlusionImport ? endpoint->occlusionImport(t[2], mode) :
          packedImport ? endpoint->metallicRoughnessImport(t[2], mode) :
          normalImport ? endpoint->normalMapImport(t[2], mode) : endpoint->textureImport(t[2], mode));
      if (reply.error) {
        reply.result = Value::object();
        reply.result.set("target", Value::string(std::string(t[2])));
        reply.result.set("mode", Value::string(std::string(ca::toString(mode))));
      }
      return reply;
    }
    if (textureStatus) {
      const auto job = id ? std::optional{ca::TextureImportId{*id}} : std::nullopt;
      auto reply = renderStatus(occlusionStatus ? endpoint->occlusionImportStatus(job) :
          packedStatus ? endpoint->metallicRoughnessImportStatus(job) :
          normalStatus ? endpoint->normalMapImportStatus(job) : endpoint->textureImportStatus(job));
      if (reply.error && id && !reply.result.isObject()) {
        reply.result = Value::object();
        reply.result.set("id", Value::string(asset_system::toString(*id)));
      }
      return reply;
    }
    auto reply = renderStatus(endpoint->rebuildStatus(id ? std::optional{ca::RebuildId{*id}} : std::nullopt));
    if (id && reply.error && !reply.result.isObject()) {
      reply.result = Value::object();
      reply.result.set("id", Value::string(asset_system::toString(*id)));
    }
    return reply;
  }
  if (t[0] == "asset") {
    const std::string command = t.size() > 1 ? "asset " + std::string(t[1]) : "asset";
    if (t.size() > 1 && (t[1] == "scan-project" || t[1] == "project-scan-status")) {
      namespace ca = connection::assets;
      const bool start = t[1] == "scan-project";
      const auto usage = start ? "asset scan-project" : "asset project-scan-status <scan-id>";
      if (t.size() != (start ? 2u : 3u)) return failed(command, usageError(usage));
      asset_system::AssetGuid id{};
      if (!start) {
        const auto parsed = asset_system::parseAssetGuid(t[2]);
        if (parsed.isErr() || parsed.value() == id || asset_system::toString(parsed.value()) != t[2])
          return failed(command, usageError(usage));
        id = parsed.value();
      }
      auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
      const auto result = endpoint ? (start ? endpoint->scanProject() : endpoint->projectScanStatus(id))
          : ca::ProjectScanResult::Err(ca::ProjectScanError::Unsupported);
      if (result.isErr()) {
        const std::string name(ca::toString(result.error()));
        return failed(command, plainError(name, ErrorCategory::Refused, name));
      }
      auto value = ca::encodeProjectScan(result.value());
      auto output = connection::json::write(value) + "\n";
      return done(command, std::move(output), std::move(value));
    }
    if (t.size() > 1 && t[1] == "content-metrics") {
      namespace ca = connection::assets;
      const std::string usage = "asset content-metrics <GUID> [<GUID> ...] (up to 32 distinct GUIDs)";
      if (t.size() < 3 || t.size() > 2 + ca::kContentMetricsLimit) return failed(command, usageError(usage));
      auto array = Value::array();
      for (std::size_t i = 2; i < t.size(); ++i) array.push(Value::string(std::string(t[i])));
      const auto guids = ca::decodeContentMetricsGuids(array);
      if (!guids) return failed(command, usageError(usage));
      auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
      auto result = endpoint ? endpoint->contentMetrics(*guids) :
          ca::ContentMetricsResult::Err(ca::ContentMetricsError::Unsupported);
      if (result.isErr()) {
        const std::string name(ca::toString(result.error()));
        return failed(command, plainError(name, ErrorCategory::Refused, name));
      }
      auto value = ca::encodeContentMetrics(result.value(), *guids);
      if (!value) return failed(command, plainError("InvalidResult", ErrorCategory::Refused, "Invalid content metrics result."));
      auto output = connection::json::write(*value) + "\n";
      return done(command, std::move(output), std::move(*value));
    }
    if (t.size() > 1 && (t[1] == "static-group" || t[1] == "prefab" || t[1] == "prefab-revision")) {
      namespace ca = connection::assets;
      const bool prefab = t[1] == "prefab";
      const std::string_view usage = t[1] == "prefab-revision" ? "asset prefab-revision <prefab-guid>" :
          prefab ? "asset prefab <non-nil canonical prefab-guid>" :
                                              "asset static-group <non-nil canonical scene-guid>";
      if (t.size() != 3) return failed(command, usageError(std::string(usage)));
      const auto guid = asset_system::parseAssetGuid(t[2]);
      if (guid.isErr() || guid.value() == asset_system::AssetGuid{} || asset_system::toString(guid.value()) != t[2])
        return failed(command, usageError(std::string(usage)));
      const auto refuse = [&](ca::StaticGroupError error) {
        const std::string name(ca::toString(error));
        return failed(command, plainError(name, ErrorCategory::Refused, name));
      };
      auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
      if (!endpoint) return refuse(ca::StaticGroupError::Unsupported);
      if (t[1] == "prefab-revision") {
        const auto revision = endpoint->prefabRevision(guid.value());
        if (revision.isErr()) return refuse(revision.error());
        auto result = Value::object();
        result.set("prefab", Value::string(std::string(t[2])));
        result.set("revision", Value::string(revision.value().revision));
        return done(command, revision.value().revision + "\n", std::move(result));
      }
      const auto group = prefab ? endpoint->prefab(guid.value()) : endpoint->staticGroup(guid.value());
      if (group.isErr()) return refuse(group.error());
      auto result = ca::encodeStaticGroup(group.value(), guid.value(), prefab);
      if (!result) return refuse(ca::StaticGroupError::InvalidGroup);
      auto human = json::write(*result) + "\n";
      return done(command, std::move(human), std::move(*result));
    }
    if (t.size() > 1 && t[1] == "preview-material") {
      namespace ca = connection::assets;
      using Error = ca::MeshMaterialPreviewError;
      constexpr std::string_view usage = "asset preview-material <non-nil canonical mesh-guid> <non-nil canonical material-guid>";
      if (t.size() != 4) return failed(command, usageError(std::string(usage)));
      const auto meshGuid = asset_system::parseAssetGuid(t[2]);
      const auto materialGuid = asset_system::parseAssetGuid(t[3]);
      if (meshGuid.isErr() || materialGuid.isErr()) return failed(command, usageError(std::string(usage)));
      const auto refuse = [&](Error error) {
        const std::string name(ca::toString(error));
        return failed(command, plainError(name, ErrorCategory::Refused,
                                          name + ". " + std::string(meshMaterialPreviewHint(error))));
      };
      auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
      if (!endpoint) return refuse(Error::Unsupported);
      const auto preview = endpoint->previewMeshMaterial(meshGuid.value(), materialGuid.value());
      if (preview.isErr()) return refuse(preview.error());
      const auto& image = preview.value();
      auto result = ca::encodeMeshMaterialPreview(image, meshGuid.value(), materialGuid.value());
      if (!result) return refuse(Error::RenderFailed);
      std::string human = command + " " + asset_system::toString(image.meshGuid) + " " +
                          asset_system::toString(image.materialGuid) + " " + std::to_string(image.width) + "x" +
                          std::to_string(image.height) + " image/png (" + std::to_string(image.png.size()) + " bytes)\n";
      return done(command, std::move(human), std::move(*result));
    }
    if (t.size() > 1 && t[1] == "preview") {
      namespace ca = connection::assets;
      if (t.size() != 3) return failed(command, usageError("asset preview <non-nil canonical mesh-guid>"));
      const auto guid = asset_system::parseAssetGuid(t[2]);
      if (guid.isErr()) return failed(command, usageError("asset preview <non-nil canonical mesh-guid>"));
      const auto refuse = [&](ca::PreviewError error) {
        const std::string name(ca::toString(error));
        return failed(command, plainError(name, ErrorCategory::Refused, name));
      };
      auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
      if (!endpoint) return refuse(ca::PreviewError::Unsupported);
      const auto preview = endpoint->previewMesh(guid.value());
      if (preview.isErr()) return refuse(preview.error());
      auto result = ca::encodeMeshPreview(preview.value(), guid.value());
      if (!result) return refuse(ca::PreviewError::RenderFailed);
      const auto& image = preview.value();
      std::string human = "asset preview " + asset_system::toString(image.guid) + " " +
                          std::to_string(image.width) + "x" + std::to_string(image.height) +
                          " image/png (" + std::to_string(image.png.size()) + " bytes)\n";
      return done(command, std::move(human), std::move(*result));
    }
    if (!((t.size() == 2 && t[1] == "list") || (t.size() == 3 && t[1] == "get")))
      return failed(command, usageError("asset list | asset get <asset-guid> | asset content-metrics <GUID>... | asset preview <mesh-guid> | "
                                        "asset preview-material <mesh-guid> <material-guid> | asset static-group <scene-guid>"));
    std::optional<asset_system::AssetGuid> guid;
    if (t[1] == "get") {
      auto parsed = asset_system::parseAssetGuid(t[2]);
      if (parsed.isErr()) return failed(command, usageError("asset get <non-nil canonical asset-guid>"));
      guid = parsed.value();
    }
    auto* endpoint = ctx.assetsProvider ? ctx.assetsProvider() : nullptr;
    if (!endpoint) return failed(command, plainError("NoAssets", ErrorCategory::Runtime, "this host serves no asset catalog"));
    const auto summaryJson = [](const auto& v) {
      Value out = Value::object();
      out.set("guid", Value::string(asset_system::toString(v.guid)));
      out.set("type", Value::string(std::string(connection::assets::toString(v.type))));
      out.set("source", Value::string(v.source));
      if (v.displayName) out.set("displayName", Value::string(*v.displayName));
      if (v.logicalPath) out.set("logicalPath", Value::string(*v.logicalPath));
      if (v.isPrefab) out.set("isPrefab", Value::boolean(true));
      return out;
    };
    if (guid) {
      const auto result = endpoint->getAsset(*guid);
      if (result.isErr()) return failed(command, plainError(std::string(connection::assets::toString(result.error())), ErrorCategory::Refused, std::string(connection::assets::toString(result.error()))));
      const auto& d = result.value();
      Value out = summaryJson(d);
      out.set("artifactSchema", Value::number(static_cast<std::uint64_t>(d.artifactSchema)));
      out.set("sourceSchema", d.sourceSchema ? Value::number(static_cast<std::uint64_t>(*d.sourceSchema)) : Value());
      out.set("tool", Value::string(d.tool));
      Value deps = Value::array(); for (const auto& dep : d.dependencies) deps.push(Value::string(asset_system::toString(dep)));
      out.set("dependencies", std::move(deps));
      std::string human = json::write(out) + "\n";
      return done(command, std::move(human), std::move(out));
    }
    const auto result = endpoint->listAssets();
    if (result.isErr()) return failed(command, plainError(std::string(connection::assets::toString(result.error())), ErrorCategory::Refused, std::string(connection::assets::toString(result.error()))));
    Value items = Value::array(); std::string human;
    for (const auto& item : result.value()) {
      items.push(summaryJson(item));
      human += asset_system::toString(item.guid) + " " + std::string(connection::assets::toString(item.type)) + " " + item.source +
          (item.displayName ? "  (display: " + *item.displayName + ")" : "") +
          (item.logicalPath ? "  (location: " + *item.logicalPath + ")" : "") + "\n";
    }
    return done(command, std::move(human), std::move(items));
  }

  return std::nullopt;
}

}  // namespace detail

}  // namespace atlantis::cli
