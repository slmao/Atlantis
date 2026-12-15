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

Reply CommandLayer::setViewportOverlay(std::string_view jsonText) {
  const std::string command = "runtime overlay set";
  if (control_ == nullptr) {
    return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime, "this connection carries no Runtime control"));
  }
  const auto parsed = json::parse(jsonText);
  const auto overlay = parsed.isOk() ? connection::overlayFromJson(parsed.value()) : std::nullopt;
  if (!overlay) {
    return failed(command, plainError("MalformedOverlay", ErrorCategory::Text,
                                      "not a Viewport overlay in its JSON form (remote_protocol.md 6.6)"));
  }
  const auto set = control_->setViewportOverlay(*overlay);
  if (set.isErr()) return failed(command, overlayError(set.error()));
  std::size_t segments = 0;
  std::size_t triangles = 0;
  std::size_t points = 0;
  for (const auto& group : overlay->groups) {
    segments += group.segments.size();
    triangles += group.triangles.size();
    points += group.points.size();
  }
  Value result = Value::object();
  result.set("groups", Value::number(static_cast<std::uint64_t>(overlay->groups.size())));
  result.set("selection", Value::number(static_cast<std::uint64_t>(overlay->selection.size())));
  result.set("segments", Value::number(static_cast<std::uint64_t>(segments)));
  result.set("triangles", Value::number(static_cast<std::uint64_t>(triangles)));
  result.set("points", Value::number(static_cast<std::uint64_t>(points)));
  return done(command,
              "overlay set: " + std::to_string(overlay->groups.size()) + " groups, " + std::to_string(overlay->selection.size()) +
                  " selected\n",
              std::move(result));
}


namespace detail {

std::optional<Reply> runRuntimeCommand(CommandLayerContext& ctx, std::span<const std::string_view> t,
                                       std::string_view /*line*/) {
  using Pending = CommandLayer::Pending;
  const auto is = [&](std::string_view a, std::string_view b) { return t.size() >= 2 && t[0] == a && t[1] == b; };
  (void)is;
  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "capture-directional-shadow-diagnostic") {
    const std::string command = "runtime capture-directional-shadow-diagnostic";
    const auto malformed = [&] { return failed(command, usageError("runtime capture-directional-shadow-diagnostic <manifest>")); };
    if (t.size() != 3) return malformed();
    if (!ctx.control || !ctx.control->status().supportsDirectionalShadowDiagnosticCapture)
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "update Runtime for directional shadow diagnostics"));
    std::ifstream file(std::string(t[2]), std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (!file || size <= 0 || size > 8192) return malformed();
    file.seekg(0);
    std::string row;
    const auto read = [&] {
      if (!std::getline(file, row)) return false;
      if (!row.empty() && row.back() == '\r') row.pop_back();
      return true;
    };
    const auto integer = [](std::string_view token, auto& output) {
      const auto end = token.data() + token.size();
      const auto result = std::from_chars(token.data(), end, output);
      return result.ec == std::errc{} && result.ptr == end;
    };
    connection::DirectionalShadowDiagnosticRequest request{};
    if (!read()) return malformed();
    auto fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "document" || !integer(fields[2], request.document.documentRevision))
      return malformed();
    const auto document = text::parseEntity(fields[1]);
    if (document.isErr()) return malformed();
    request.document.documentId = document.value();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "projection" || !integer(fields[2], request.generation)) return malformed();
    const auto apply = ac::parseApplyId(fields[1]);
    if (apply.isErr()) return malformed();
    request.apply = apply.value();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 20 || fields[0] != "camera") return malformed();
    const auto matrix = parseFloats<16>(fields, 1);
    const auto lens = parseFloats<3>(fields, 17);
    if (!matrix || !lens) return malformed();
    request.camera = {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]};
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "extent" || !integer(fields[1], request.extent.width) ||
        !integer(fields[2], request.extent.height) || !request.extent.valid()) return malformed();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (!fields.empty() && fields[0] == "viewport") {
      connection::ViewportStamp stamp{};
      if (fields.size() != 3 || !integer(fields[1], stamp.sceneGeneration) ||
          !integer(fields[2], stamp.revision) || stamp.sceneGeneration != request.generation || !read()) return malformed();
      request.viewport = stamp;
    }
    for (std::size_t i = 0; i < request.paths.size(); ++i) {
      if ((i != 0 && !read()) || !row.starts_with("output ") || row.size() <= 7) return malformed();
      request.paths[i] = row.substr(7);
    }
    if (read()) return malformed();
    const auto captured = ctx.control->captureDirectionalShadowDiagnostic(request);
    if (captured.isErr()) {
      const std::string code(connection::toString(captured.error()));
      auto reply = failed(command, plainError(code, ErrorCategory::Refused, "directional shadow diagnostic refused: " + code));
      if (captured.error() == connection::RenderLookCaptureError::CaptureFailed) {
        reply.result = Value::object();
        reply.result.set("normalPath", Value::string(request.paths[0]));
        reply.result.set("withoutDirectionalShadowsPath", Value::string(request.paths[1]));
      }
      return reply;
    }
    const auto& pair = captured.value();
    Value result = Value::object(), doc = Value::object();
    doc.set("documentId", Value::string(text::formatEntity(pair.document.documentId)));
    doc.set("documentRevision", Value::number(pair.document.documentRevision));
    result.set("document", std::move(doc));
    result.set("applyId", Value::string(ac::toString(pair.apply)));
    result.set("generation", Value::number(pair.generation));
    result.set("activeCamera", Value::string(text::formatEntity(pair.activeCamera)));
    result.set("normal", stepJson({0, false, pair.frame, pair.images[0]}, true));
    result.set("withoutDirectionalShadows", stepJson({0, false, pair.frame, pair.images[1]}, true));
    return done(command, "Captured normal shading and shading without directional shadows.\n", std::move(result));
  }

  if (t.size() >= 2 && t[0] == "runtime" &&
      (t[1] == "pick-glass-material-binding" || t[1] == "capture-glass-diagnostic")) {
    const bool capture = t[1] == "capture-glass-diagnostic";
    const std::string command = "runtime " + std::string(t[1]);
    const auto malformed = [&] { return failed(command, usageError(command + " <manifest>")); };
    if (t.size() != 3) return malformed();
    if (!ctx.control || !ctx.control->status().supportsGlassDiagnosticCapture)
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "update Runtime for glass diagnostics"));

    std::ifstream file(std::string(t[2]), std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (!file || size <= 0 || size > 8192) return malformed();
    file.seekg(0);
    std::string row;
    const auto read = [&] {
      if (!std::getline(file, row)) return false;
      if (!row.empty() && row.back() == '\r') row.pop_back();
      return true;
    };
    const auto integer = [](std::string_view token, auto& output) {
      const auto end = token.data() + token.size();
      const auto parsed = std::from_chars(token.data(), end, output);
      return parsed.ec == std::errc{} && parsed.ptr == end;
    };
    connection::GlassDiagnosticRequest request{};
    auto& basis = request.observation;
    if (!read()) return malformed();
    auto field = tokenize(row);
    if (field.size() != 3 || field[0] != "document" || !integer(field[2], basis.document.documentRevision))
      return malformed();
    const auto document = text::parseEntity(field[1]);
    if (document.isErr()) return malformed();
    basis.document.documentId = document.value();

    if (!read()) return malformed();
    field = tokenize(row);
    if (field.size() != 3 || field[0] != "projection" || !integer(field[2], basis.generation)) return malformed();
    const auto apply = ac::parseApplyId(field[1]);
    if (apply.isErr()) return malformed();
    basis.apply = apply.value();

    if (!read()) return malformed();
    field = tokenize(row);
    if (field.size() != 20 || field[0] != "camera") return malformed();
    const auto matrix = parseFloats<16>(field, 1);
    const auto lens = parseFloats<3>(field, 17);
    if (!matrix || !lens) return malformed();
    basis.camera = {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]};

    if (!read()) return malformed();
    field = tokenize(row);
    if (field.size() != 3 || field[0] != "extent" || !integer(field[1], basis.extent.width) ||
        !integer(field[2], basis.extent.height)) return malformed();
    if (!read()) return malformed();
    field = tokenize(row);
    if (field.size() != 3 || field[0] != "pixel" || !integer(field[1], basis.pixel[0]) ||
        !integer(field[2], basis.pixel[1])) return malformed();

    bool extra = read();
    field = extra ? tokenize(row) : decltype(field){};
    if (!field.empty() && field[0] == "viewport") {
      connection::ViewportStamp stamp{};
      if (field.size() != 3 || !integer(field[1], stamp.sceneGeneration) || !integer(field[2], stamp.revision))
        return malformed();
      basis.viewport = stamp;
      extra = read();
    }
    if (!basis.valid()) return malformed();
    const auto resultFor = [&](const connection::MaterialDiagnosticTarget& binding) {
      Value result = Value::object(), target = Value::object(), doc = Value::object(), pixel = Value::array();
      doc.set("documentId", Value::string(text::formatEntity(basis.document.documentId)));
      doc.set("documentRevision", Value::number(basis.document.documentRevision));
      result.set("document", std::move(doc));
      result.set("applyId", Value::string(ac::toString(basis.apply)));
      result.set("generation", Value::number(basis.generation));
      for (const auto coordinate : basis.pixel) pixel.push(Value::number(static_cast<std::uint64_t>(coordinate)));
      result.set("pixel", std::move(pixel));
      target.set("entity", Value::string(text::formatEntity(binding.entity)));
      target.set("mesh", Value::string(asset_system::toString(binding.mesh)));
      target.set("material", Value::string(asset_system::toString(binding.material)));
      target.set("slot", Value::string(std::string(connection::kMaterialBindingSlot)));
      result.set("target", std::move(target));
      return result;
    };
    if (!capture) {
      if (extra) return malformed();
      const auto pick = ctx.control->pickGlassMaterialBinding(basis);
      if (pick.isErr()) {
        const std::string code(connection::toString(pick.error()));
        return failed(command, plainError(code, ErrorCategory::Refused, "glass binding refused: " + code));
      }
      auto result = resultFor(pick.value().target);
      result.set("distance", Value::number(pick.value().distance));
      return done(command, "Located front glass binding.\n", std::move(result));
    }
    if (!extra) return malformed();
    field = tokenize(row);
    if (field.size() != 4 || field[0] != "target") return malformed();
    const auto entity = text::parseEntity(field[1]);
    const auto mesh = asset_system::parseAssetGuid(field[2]);
    const auto material = asset_system::parseAssetGuid(field[3]);
    if (entity.isErr() || mesh.isErr() || material.isErr()) return malformed();
    request.target = {entity.value(), mesh.value(), material.value()};
    for (auto& path : request.paths) {
      if (!read() || !row.starts_with("output ") || row.size() <= 7) return malformed();
      path = row.substr(7);
    }
    if (read()) return malformed();

    const auto captured = ctx.control->captureGlassDiagnostic(request);
    if (captured.isErr()) {
      const std::string code(connection::toString(captured.error()));
      if (captured.error() == connection::RenderLookCaptureError::OutcomeUnknown) {
        return failed(command, plainError(code, ErrorCategory::Connection,
            "glass capture outcome unknown. Check both paths and confirm the request finished before retry: " +
            request.paths[0] + ", " + request.paths[1]));
      }
      return failed(command, plainError(code, ErrorCategory::Refused, "glass diagnostic refused: " + code));
    }
    const auto& pair = captured.value();
    auto result = resultFor(pair.target);
    result.set("baseColorTexture", Value::string(asset_system::toString(pair.baseColorTexture)));
    result.set("alphaMode", Value::string("Blend"));
    result.set("factorAlpha", Value::number(pair.factorAlpha));
    result.set("normal", stepJson({0, false, pair.frames[0], pair.images[0]}, true));
    result.set("blendAlpha", stepJson({0, false, pair.frames[1], pair.images[1]}, true));
    return done(command, "Captured normal shading and Blend Alpha.\n", std::move(result));
  }

  if (t.size() >= 2 && t[0] == "runtime" &&
      (t[1] == "capture-material-diagnostic" || t[1] == "capture-normal-roughness-diagnostic" ||
       t[1] == "capture-metallic-environment-diagnostic")) {
    const bool metallic = t[1] == "capture-metallic-environment-diagnostic";
    const bool triplet = metallic || t[1] == "capture-normal-roughness-diagnostic";
    const std::string command = "runtime " + std::string(t[1]);
    const auto malformed = [&] { return failed(command, usageError(command + " <manifest>")); };
    if (t.size() != 3) return malformed();
    const auto status = ctx.control ? ctx.control->status() : connection::RuntimeStatus{};
    if (!(metallic ? status.supportsMetallicEnvironmentDiagnosticCapture :
          (triplet ? status.supportsNormalRoughnessDiagnosticCapture : status.supportsMaterialDiagnosticCapture)))
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "update Runtime for material diagnostics"));
    std::ifstream file(std::string(t[2]), std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (!file || size <= 0 || size > 8192) return malformed();
    file.seekg(0);
    std::string row;
    const auto read = [&] {
      if (!std::getline(file, row)) return false;
      if (!row.empty() && row.back() == '\r') row.pop_back();
      return true;
    };
    const auto integer = [](std::string_view token, auto& output) {
      const auto end = token.data() + token.size();
      const auto result = std::from_chars(token.data(), end, output);
      return result.ec == std::errc{} && result.ptr == end;
    };
    connection::NormalRoughnessDiagnosticRequest request{};
    if (!read()) return malformed();
    auto fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "document" || !integer(fields[2], request.document.documentRevision))
      return malformed();
    const auto document = text::parseEntity(fields[1]);
    if (document.isErr()) return malformed();
    request.document.documentId = document.value();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "projection" || !integer(fields[2], request.generation)) return malformed();
    const auto apply = ac::parseApplyId(fields[1]);
    if (apply.isErr()) return malformed();
    request.apply = apply.value();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 20 || fields[0] != "camera") return malformed();
    const auto matrix = parseFloats<16>(fields, 1);
    const auto lens = parseFloats<3>(fields, 17);
    if (!matrix || !lens) return malformed();
    request.camera = {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]};
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 3 || fields[0] != "extent" || !integer(fields[1], request.extent.width) ||
        !integer(fields[2], request.extent.height) || !request.extent.valid()) return malformed();
    if (!read()) return malformed();
    fields = tokenize(row);
    if (fields.size() != 4 || fields[0] != "target") return malformed();
    const auto entity = text::parseEntity(fields[1]);
    const auto mesh = asset_system::parseAssetGuid(fields[2]);
    const auto material = asset_system::parseAssetGuid(fields[3]);
    if (entity.isErr() || mesh.isErr() || material.isErr()) return malformed();
    request.target = {entity.value(), mesh.value(), material.value()};
    if (!read()) return malformed();
    fields = tokenize(row);
    if (!fields.empty() && fields[0] == "viewport") {
      connection::ViewportStamp stamp{};
      if (fields.size() != 3 || !integer(fields[1], stamp.sceneGeneration) ||
          !integer(fields[2], stamp.revision) || stamp.sceneGeneration != request.generation || !read()) return malformed();
      request.viewport = stamp;
    }
    for (std::size_t i = 0; i < (triplet ? 3u : 2u); ++i) {
      if ((i != 0 && !read()) || !row.starts_with("output ") || row.size() <= 7) return malformed();
      request.paths[i] = row.substr(7);
    }
    if (read()) return malformed();
    const auto identity = [](const auto& captured) {
      Value result = Value::object(), target = Value::object(), document = Value::object();
      document.set("documentId", Value::string(text::formatEntity(captured.document.documentId)));
      document.set("documentRevision", Value::number(captured.document.documentRevision));
      result.set("document", std::move(document));
      result.set("applyId", Value::string(ac::toString(captured.apply)));
      result.set("generation", Value::number(captured.generation));
      target.set("entity", Value::string(text::formatEntity(captured.target.entity)));
      target.set("mesh", Value::string(asset_system::toString(captured.target.mesh)));
      target.set("material", Value::string(asset_system::toString(captured.target.material)));
      result.set("target", std::move(target));
      return result;
    };
    if (metallic) {
      const auto captured = ctx.control->captureMetallicEnvironmentDiagnostic({request.document, request.apply,
          request.generation, request.camera, request.extent, request.target, request.paths, request.viewport});
      if (captured.isErr()) {
        const std::string code(connection::toString(captured.error()));
        if (captured.error() == connection::RenderLookCaptureError::OutcomeUnknown)
          return failed(command, plainError(code, ErrorCategory::Connection,
              "Metallic environment capture outcome unknown. Confirm the request finished and check the paths before retrying: " +
              request.paths[0] + ", " + request.paths[1] + ", " + request.paths[2]));
        return failed(command, plainError(code, ErrorCategory::Refused, "metallic environment diagnostic refused: " + code));
      }
      const auto& set = captured.value();
      auto result = identity(set);
      result.set("packedMap", set.packedMap ? Value::string(asset_system::toString(*set.packedMap)) : Value());
      result.set("metallicFactor", Value::number(set.metallicFactor));
      auto environment = Value::object();
      environment.set("state", Value::string(set.usesEnvironmentSpecular ? "Ibl" : "NoEnvironment"));
      environment.set("asset", set.environmentAsset ? Value::string(asset_system::toString(*set.environmentAsset)) : Value());
      result.set("environment", std::move(environment));
      for (std::size_t i = 0; i < set.images.size(); ++i)
        result.set(std::string(connection::kMetallicEnvironmentRoles[i]), stepJson({0, false, set.frames[i], set.images[i]}, true));
      return done(command, "Captured shading, target environment specular control and metallic.\n", std::move(result));
    }
    if (triplet) {
      const auto captured = ctx.control->captureNormalRoughnessDiagnostic(request);
      if (captured.isErr()) {
        const std::string code(connection::toString(captured.error()));
        auto reply = failed(command, plainError(code, ErrorCategory::Refused, "normal and roughness diagnostic refused: " + code));
        if (captured.error() == connection::RenderLookCaptureError::CaptureFailed) {
          Value paths = Value::array();
          for (const auto& path : request.paths) paths.push(Value::string(path));
          reply.result = Value::object();
          reply.result.set("outputs", std::move(paths));
        }
        return reply;
      }
      const auto& set = captured.value();
      auto result = identity(set);
      result.set("normalMap", set.normalMap ? Value::string(asset_system::toString(*set.normalMap)) : Value());
      result.set("packedMap", set.packedMap ? Value::string(asset_system::toString(*set.packedMap)) : Value());
      result.set("roughnessFactor", Value::number(set.roughnessFactor));
      for (std::size_t i = 0; i < set.images.size(); ++i)
        result.set(std::string(connection::kNormalRoughnessRoles[i]), stepJson({0, false, set.frames[i], set.images[i]}, true));
      return done(command, "Captured normal shading, shading normal and roughness.\n", std::move(result));
    }
    const auto captured = ctx.control->captureMaterialDiagnostic({request.document, request.apply, request.generation,
        request.camera, request.extent, request.target, {request.paths[0], request.paths[1]}, request.viewport});
    if (captured.isErr()) {
      const std::string code(connection::toString(captured.error()));
      auto reply = failed(command, plainError(code, ErrorCategory::Refused, "material diagnostic refused: " + code));
      if (captured.error() == connection::RenderLookCaptureError::CaptureFailed) {
        reply.result = Value::object();
        reply.result.set("normalPath", Value::string(request.paths[0]));
        reply.result.set("baseColorPath", Value::string(request.paths[1]));
      }
      return reply;
    }
    const auto& pair = captured.value();
    auto result = identity(pair);
    Value factor = Value::array();
    result.set("texture", Value::string(asset_system::toString(pair.texture)));
    for (const float component : pair.factor) factor.push(Value::number(component));
    result.set("factor", std::move(factor));
    result.set("normal", stepJson({0, false, pair.frames[0], pair.images[0]}, true));
    result.set("baseColor", stepJson({0, false, pair.frames[1], pair.images[1]}, true));
    return done(command, "Captured normal shading and base color.\n", std::move(result));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "capture-look") {
    const std::string command = "runtime capture-look";
    const auto malformed = [&] { return failed(command, usageError("runtime capture-look <manifest>")); };
    if (t.size() != 3) return malformed();
    const auto capabilities = ctx.control != nullptr ? ctx.control->status() : connection::RuntimeStatus{};
    if (!capabilities.supportsRenderLookCapture)
      return failed(command, plainError("Unsupported", ErrorCategory::Refused, "render look capture is unavailable"));
    std::ifstream file(std::string(t[2]), std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (!file || size <= 0 || size > 512 * 1024) return malformed();
    file.seekg(0);
    std::string row;
    std::uint64_t unusedEnd = 0;
    if (!std::getline(file, row)) return malformed();
    auto guardCommand = ctx.owner.parseSceneWrite(tokenize(row), unusedEnd, row);
    if (guardCommand.isErr() || guardCommand.value().size() != 1) return malformed();
    const auto* guard = std::get_if<ac::RequireRenderLookDocument>(&guardCommand.value().front());
    if (!guard || !std::getline(file, row)) return malformed();
    const auto basis = tokenize(row);
    if (basis.size() != 3 || basis[0] != "projection") return malformed();
    const auto apply = ac::parseApplyId(basis[1]);
    std::uint64_t generation = 0;
    const auto parsed = std::from_chars(basis[2].data(), basis[2].data() + basis[2].size(), generation);
    if (apply.isErr() || parsed.ec != std::errc{} || parsed.ptr != basis[2].data() + basis[2].size() ||
        !std::getline(file, row)) return malformed();
    const auto lens = tokenize(row);
    if (lens.size() != 20 || lens[0] != "camera") return malformed();
    const auto matrix = parseFloats<16>(lens, 1);
    const auto limits = parseFloats<3>(lens, 17);
    if (!matrix || !limits) return malformed();

    connection::RenderLookCaptureRequest request{guard->expectedDocument, apply.value(), generation, guard->basis,
        {*matrix, (*limits)[0], (*limits)[1], (*limits)[2]}, {}, {}};
    const auto read = [&] {
      if (!std::getline(file, row)) return false;
      if (!row.empty() && row.back() == '\r') row.pop_back();
      return true;
    };
    if (!read()) return malformed();
    const auto extent = tokenize(row);
    if (!extent.empty() && extent[0] == "extent") {
      const auto dimension = [](std::string_view token, std::uint32_t& output) {
        const auto end = token.data() + token.size();
        const auto result = std::from_chars(token.data(), end, output);
        return result.ec == std::errc{} && result.ptr == end;
      };
      if (extent.size() != 3 || !dimension(extent[1], request.extent.width) ||
          !dimension(extent[2], request.extent.height) || !request.extent.valid()) return malformed();
      if (request.extent != connection::RenderLookExtent{} && !capabilities.supportsRenderLookCaptureExtent)
        return failed(command, plainError("Unsupported", ErrorCategory::Refused, "update Runtime for this capture extent"));
      if (!read()) return malformed();
    }
    const std::size_t count = 8 + 3 * request.basis.lightRoster.size();
    for (std::size_t i = 0; i < request.looks.size(); ++i) {
      if ((i != 0 && !read()) || !row.starts_with("output ") || row.size() <= 7) return malformed();
      request.paths[i] = row.substr(7);
      for (std::size_t field = 0; field < count; ++field) {
        if (!read()) return malformed();
        auto writeCommand = ctx.owner.parseSceneWrite(tokenize(row), unusedEnd, row);
        if (writeCommand.isErr() || writeCommand.value().size() != 1) return malformed();
        const auto* value = std::get_if<ac::SetProperty>(&writeCommand.value().front());
        if (!value) return malformed();
        request.looks[i].push_back(*value);
      }
    }
    if (read()) return malformed();
    const auto captured = ctx.control->captureRenderLook(request);
    if (captured.isErr()) {
      const std::string code(connection::toString(captured.error()));
      return failed(command, plainError(code, ErrorCategory::Refused, "render look capture refused: " + code));
    }
    const auto& pair = captured.value();
    Value result = Value::object();
    result.set("applyId", Value::string(ac::toString(pair.apply)));
    result.set("generation", Value::number(pair.generation));
    result.set("activeCamera", Value::string(text::formatEntity(pair.activeCamera)));
    result.set("A", stepJson({0, false, pair.frames[0], pair.images[0]}, true));
    result.set("B", stepJson({0, false, pair.frames[1], pair.images[1]}, true));
    return done(command, "Captured A and B.\n", std::move(result));
  }

  // runtime pause | resume | step [--frames <n>] [--capture [<path>]]
  if (t.size() >= 2 && t[0] == "runtime" && (t[1] == "pause" || t[1] == "resume" || t[1] == "step")) {
    const std::string command = "runtime " + std::string(t[1]);
    if (ctx.control == nullptr) {
      return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                        "this connection carries no Runtime control"));
    }
    if (t[1] != "step") {
      if (t.size() != 2) return failed(command, usageError(command));
      if (t[1] == "pause") {
        ctx.control->pause();
      } else {
        ctx.control->resume();
      }
      Value result = Value::object();
      result.set("paused", Value::boolean(t[1] == "pause"));
      return done(command, t[1] == "pause" ? "paused\n" : "running\n", std::move(result));
    }
    connection::StepRequest request;
    bool capture = false;
    for (std::size_t i = 2; i < t.size(); ++i) {
      if (t[i] == "--frames" && i + 1 < t.size()) {
        const std::string_view n = t[++i];
        std::uint64_t frames = 0;
        bool valid = !n.empty() && n.size() <= 9;
        for (const char c : n) {
          valid = valid && c >= '0' && c <= '9';
          if (valid) frames = frames * 10 + static_cast<std::uint64_t>(c - '0');
        }
        if (!valid || frames == 0) return failed(command, textError(text::TextError::MalformedNumber, n));
        request.frames = static_cast<std::uint32_t>(frames);
      } else if (t[i] == "--with-overlay") {
        request.withOverlay = true;  // Plan 0066 P2 (Spec 0066 R5): only this client's own overlay
      } else if (t[i] == "--capture") {
        capture = true;
        if (i + 1 < t.size() && !t[i + 1].starts_with("--")) {
          // The Runtime writes the image, in its own working directory:
          // the path goes as an absolute one. A directory gets capture.png.
          std::error_code error;
          std::filesystem::path path = std::filesystem::absolute(std::filesystem::path(t[++i]), error);
          if (std::filesystem::is_directory(path, error)) path /= "capture.png";
          request.imagePath = path.lexically_normal().string();
        }
      } else {
        return failed(command, usageError("runtime step [--frames <n>] [--capture [<path>] [--with-overlay]]"));
      }
    }
    if (request.withOverlay && !capture) {
      return failed(command, usageError("runtime step [--frames <n>] [--capture [<path>] [--with-overlay]]"));
    }
    auto pending = std::make_unique<Pending>();
    pending->kind = Pending::Kind::Step;
    pending->command = command;
    pending->capture = capture;
    pending->step = std::make_shared<std::optional<atlantis::Result<connection::FrameReport, connection::ControlError>>>();
    ctx.control->step(request, [slot = pending->step](atlantis::Result<connection::FrameReport, connection::ControlError> r) {
      *slot = std::move(r);
    });
    ctx.pending = std::move(pending);
    if (ctx.pending->step->has_value()) return ctx.owner.poll();  // a remote control completes the step before returning
    Reply reply;
    reply.command = command;
    reply.outcome = Outcome::Submitted;
    return reply;
  }

  // Spec 0192 / ADR-0233 D1: runtime capture-renderdoc [--output <prefix>] [--title <text>] [--with-overlay]
  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "capture-renderdoc") {
    const std::string command = "runtime capture-renderdoc";
    constexpr std::string_view kUsage = "runtime capture-renderdoc [--output <prefix>] [--title <text>] [--with-overlay]";
    if (ctx.control == nullptr) {
      return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                        "this connection carries no Runtime control"));
    }
    connection::RenderDocCaptureRequest request;
    for (std::size_t i = 2; i < t.size(); ++i) {
      if (t[i] == "--output" && i + 1 < t.size()) {
        std::error_code ec;
        std::filesystem::path path = std::filesystem::absolute(std::filesystem::path(t[++i]), ec);
        request.outputPathPrefix = path.lexically_normal().string();
      } else if (t[i] == "--title" && i + 1 < t.size()) {
        request.title = std::string(t[++i]);
      } else if (t[i] == "--with-overlay") {
        request.withOverlay = true;
      } else {
        return failed(command, usageError(kUsage));
      }
    }
    auto pending = std::make_unique<Pending>();
    pending->kind = Pending::Kind::RenderDoc;
    pending->command = command;
    pending->renderDoc = std::make_shared<std::optional<connection::RenderDocCaptureResult>>();
    ctx.control->captureRenderDoc(request, [slot = pending->renderDoc](connection::RenderDocCaptureResult r) {
      *slot = std::move(r);
    });
    ctx.pending = std::move(pending);
    if (ctx.pending->renderDoc->has_value()) return ctx.owner.poll();
    Reply reply;
    reply.command = command;
    reply.outcome = Outcome::Submitted;
    return reply;
  }

  // Plan 0066 P2 (Spec 0066 R2, R6; ADR-0132 D2): this client's Viewport overlay.
  //   runtime overlay select <guid>...   (a selection-only overlay, outlined by the Runtime)
  //   runtime overlay clear
  //   runtime overlay set <file|->        (the JSON form; read by the invocation, see setViewportOverlay())
  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "overlay") {
    const std::string command = t.size() >= 3 ? "runtime overlay " + std::string(t[2]) : "runtime overlay";
    constexpr std::string_view kUsage = "runtime overlay set <file|-> | runtime overlay select <guid>... | runtime overlay clear";
    if (ctx.control == nullptr) {
      return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                        "this connection carries no Runtime control"));
    }
    if (t.size() == 3 && t[2] == "clear") {
      const auto cleared = ctx.control->setViewportOverlay(std::nullopt);
      if (cleared.isErr()) return failed(command, overlayError(cleared.error()));
      Value result = Value::object();
      result.set("overlay", Value());
      return done(command, "overlay cleared\n", std::move(result));
    }
    if (t.size() >= 4 && t[2] == "select") {
      connection::ViewportOverlay overlay;
      for (std::size_t i = 3; i < t.size(); ++i) {
        const auto entity = text::parseEntity(t[i]);
        if (entity.isErr()) return failed(command, textError(entity.error(), t[i]));
        overlay.selection.push_back(entity.value());
      }
      const auto set = ctx.control->setViewportOverlay(overlay);
      if (set.isErr()) return failed(command, overlayError(set.error()));
      Value selection = Value::array();
      for (const auto& entity : overlay.selection) selection.push(Value::string(text::formatEntity(entity)));
      Value result = Value::object();
      result.set("selection", std::move(selection));
      return done(command, "overlay selects " + std::to_string(overlay.selection.size()) + "\n", std::move(result));
    }
    return failed(command, usageError(std::string(kUsage)));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "playtest") {
    using namespace connection;
    const std::string command = "runtime playtest";
    const auto usage = [&] { return failed(command, usageError(
        "runtime playtest status [INTENT] | begin INTENT DOCUMENT REVISION APPLY GENERATION [START_CAMERA] | "
        "pose INTENT GENERATION SEQUENCE --camera <16 matrix values> FOV NEAR FAR | end INTENT")); };
    if (t.size() < 3) return usage();
    if (!ctx.control) return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                                      "this connection carries no Runtime control"));
    const auto number = [](std::string_view token) -> std::optional<std::uint64_t> {
      std::uint64_t value = 0;
      const auto end = token.data() + token.size();
      const auto result = std::from_chars(token.data(), end, value);
      return result.ec == std::errc{} && result.ptr == end ? std::optional{value} : std::nullopt;
    };
    const auto intent = t.size() > 3 ? number(t[3]) : std::nullopt;
    PlaytestRequest request;
    if (t[2] == "status" && (t.size() == 3 || (t.size() == 4 && intent && *intent != 0))) {
      request = PlaytestStatusRequest{intent};
    } else {
      if (!intent || *intent == 0) return usage();
      if (t[2] == "end" && t.size() == 4) {
        request = PlaytestEnd{*intent};
      } else if (t[2] == "begin" && (t.size() == 8 || t.size() == 9)) {
        const auto document = text::parseEntity(t[4]);
        const auto revision = number(t[5]);
        const auto apply = ac::parseApplyId(t[6]);
        const auto generation = number(t[7]);
        if (document.isErr() || !revision || apply.isErr() || !generation) return usage();
        std::optional<EntityGuid> start;
        if (t.size() == 9) {
          const auto camera = text::parseEntity(t[8]);
          if (camera.isErr() || camera.value() == EntityGuid{}) return usage();
          start = camera.value();
        }
        request = PlaytestBegin{*intent, {document.value(), *revision}, apply.value(), *generation, start};
      } else if (t[2] == "pose" && t.size() == 26 && t[6] == "--camera") {
        const auto generation = number(t[4]), sequence = number(t[5]);
        const auto matrix = parseFloats<16>(t, 7);
        const auto lens = parseFloats<3>(t, 23);
        if (!generation || !sequence || *sequence == 0 || !matrix || !lens) return usage();
        request = PlaytestPose{*intent, *generation, *sequence, {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]}};
      } else return usage();
    }
    const auto result = ctx.control->playtestView(request);
    if (result.isErr()) {
      using E = PlaytestError;
      constexpr std::array names{
          "Unsupported", "Unavailable", "InvalidRequest", "StaleProjection", "Busy", "NotOwner",
          "InvalidStart", "InvalidPose", "StaleIntent", "StalePose", "TransportFailure", "ProtocolFailure", "RpcFailure"};
      const auto error = result.error();
      const auto category = error == E::TransportFailure || error == E::ProtocolFailure
          ? ErrorCategory::Connection : ErrorCategory::Refused;
      const std::string name = names[static_cast<std::size_t>(error)];
      return failed(command, plainError(name, category, "playtest view: " + name));
    }
    const auto& status = result.value();
    constexpr std::array phases{"Idle", "Busy", "Starting", "Playing", "Stopping", "Stopped", "Invalidated"};
    auto data = Value::object();
    data.set("phase", Value::string(phases[static_cast<std::size_t>(status.phase)]));
    data.set("intent", Value::number(status.intent));
    data.set("generation", Value::number(status.generation));
    data.set("sequence", Value::number(status.sequence));
    data.set("marker", status.marker ? Value::number(*status.marker) : Value{});
    Value start;
    if (status.start) {
      start = Value::object();
      auto matrix = Value::array();
      for (const float coordinate : status.start->worldMatrix) matrix.push(Value::number(coordinate));
      start.set("worldMatrix", std::move(matrix));
      start.set("fovYRadians", Value::number(status.start->fovYRadians));
      start.set("nearZ", Value::number(status.start->nearZ));
      start.set("farZ", Value::number(status.start->farZ));
    }
    data.set("start", std::move(start));
    auto description = json::write(data) + "\n";
    return done(command, std::move(description), std::move(data));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "visibility") {
    const std::string command = "runtime visibility";
    const auto usage = [&] { return failed(command, usageError(
        "runtime visibility status | clear GEN REV | set GEN REV [--hide GUID] [--lock GUID] [--keep GUID] | "
        "pick GEN REV selection|alignment --origin X Y Z --direction X Y Z [<second ray>] | "
        "rectangle GEN REV WIDTH HEIGHT LEFT TOP RIGHT BOTTOM --camera <16 matrix values> FOV NEAR FAR")); };
    if (t.size() < 3) return usage();
    if (!ctx.control) return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                                      "this connection carries no Runtime control"));
    const auto refusal = [&](const connection::ViewportVisibilityFailure& error) {
      using E = connection::ViewportVisibilityError;
      const auto category = error.code == E::TransportFailure || error.code == E::ProtocolFailure
          ? ErrorCategory::Connection : ErrorCategory::Refused;
      std::string reason = "viewport operation refused";
      if (error.face) {
        reason += ": ";
        reason += connection::toString(error.face->code);
        if (error.face->rayIndex) reason += " at ray " + std::to_string(*error.face->rayIndex);
      }
      return failed(command, plainError(std::string(connection::toString(error.code)), category, std::move(reason)));
    };
    const auto reply = [&](Value value) {
      auto description = json::write(value) + "\n";
      return done(command, std::move(description), std::move(value));
    };
    if (t.size() == 3 && t[2] == "status") {
      const auto status = ctx.control->viewportVisibility();
      return status.isOk() ? reply(viewportVisibilityJson(status.value())) : refusal(status.error());
    }
    if (t.size() < 5) return usage();
    const auto parse = [](std::string_view value) -> std::optional<std::uint64_t> {
      std::uint64_t count = 0;
      const auto result = std::from_chars(value.data(), value.data() + value.size(), count);
      if (result.ec != std::errc{} || result.ptr != value.data() + value.size()) return {};
      return count;
    };
    const auto generation = parse(t[3]), revision = parse(t[4]);
    if (!generation || !revision) return usage();
    const connection::ViewportStamp stamp{*generation, *revision};
    if (t[2] == "set" || t[2] == "clear") {
      if ((t[2] == "clear" && t.size() != 5) || (t.size() - 5) % 2 != 0) return usage();
      if ((t.size() - 5) / 2 > connection::kViewportVisibilityEntries)
        return refusal({connection::ViewportVisibilityError::TooLarge});
      std::optional<connection::ViewportPolicy> policy;
      if (t[2] == "set") {
        policy.emplace();
        for (std::size_t i = 5; i < t.size(); i += 2) {
          const auto id = text::parseEntity(t[i+1]);
          if (id.isErr() || text::formatEntity(id.value()) != t[i+1]) return usage();
          if (t[i] == "--hide") policy->hidden.push_back(id.value());
          else if (t[i] == "--lock") policy->locked.push_back(id.value());
          else if (t[i] == "--keep") {
            if (!policy->isolated) policy->isolated.emplace();
            policy->isolated->push_back(id.value());
          } else return usage();
        }
        std::ranges::sort(policy->hidden);
        std::ranges::sort(policy->locked);
        if (policy->isolated) std::ranges::sort(*policy->isolated);
        if (const auto error = connection::validateViewportPolicy(*policy)) return refusal({*error});
      }
      const auto state = ctx.control->setViewportVisibility(stamp, std::move(policy));
      return state.isOk() ? reply(viewportVisibilityJson(state.value())) : refusal(state.error());
    }
    if (t[2] == "rectangle") {
      if (t.size() != 31 || t[11] != "--camera") return usage();
      std::array<std::uint32_t, 6> pixels{};
      for (std::size_t j = 0; j < pixels.size(); ++j) {
        const auto n = parse(t[5 + j]);
        if (!n || *n > UINT32_MAX) return usage();
        pixels[j] = static_cast<std::uint32_t>(*n);
      }
      const auto matrix = parseFloats<16>(t, 12);
      const auto lens = parseFloats<3>(t, 28);
      if (!matrix || !lens) return usage();
      const auto [width, height, left, top, right, bottom] = pixels;
      const connection::ViewportRectangleRequest request{stamp, {*matrix, (*lens)[0], (*lens)[1], (*lens)[2]},
                                                          width, height, {left, top, right, bottom}};
      if (!request.valid()) return usage();
      const auto result = ctx.control->pickViewportRectangle(request);
      if (result.isErr()) return refusal(result.error());
      const auto& basis = result.value().basis;
      auto data = Value::object();
      data.set("viewport", viewportStampJson(basis.stamp));
      auto camera = Value::object();
      camera.set("worldMatrix", floatsJson(basis.camera.worldMatrix));
      camera.set("fovYRadians", Value::number(basis.camera.fovYRadians));
      camera.set("nearZ", Value::number(basis.camera.nearZ));
      camera.set("farZ", Value::number(basis.camera.farZ));
      data.set("camera", std::move(camera));
      auto extent = Value::object();
      extent.set("width", Value::number(static_cast<std::uint64_t>(basis.width)));
      extent.set("height", Value::number(static_cast<std::uint64_t>(basis.height)));
      data.set("extent", std::move(extent));
      auto rectangle = Value::object();
      rectangle.set("left", Value::number(static_cast<std::uint64_t>(basis.rectangle.left)));
      rectangle.set("top", Value::number(static_cast<std::uint64_t>(basis.rectangle.top)));
      rectangle.set("right", Value::number(static_cast<std::uint64_t>(basis.rectangle.right)));
      rectangle.set("bottom", Value::number(static_cast<std::uint64_t>(basis.rectangle.bottom)));
      data.set("rectangle", std::move(rectangle));
      auto nodes = Value::array();
      for (const auto& node : result.value().nodes) nodes.push(Value::string(text::formatEntity(node)));
      data.set("nodes", std::move(nodes));
      return reply(std::move(data));
    }
    if (t[2] != "pick" || (t.size() != 14 && t.size() != 22) ||
        (t[5] != "selection" && t[5] != "alignment") || (t[5] == "selection" && t.size() != 14))
      return usage();
    const auto kind = t[5] == "alignment" ? connection::ViewportPickKind::Alignment : connection::ViewportPickKind::Selection;
    std::vector<connection::Ray> rays;
    for (std::size_t i = 6; i < t.size(); i += 8) {
      const auto origin = parseFloats<3>(t, i+1);
      const auto direction = parseFloats<3>(t, i+5);
      if (t[i] != "--origin" || t[i+4] != "--direction" || !origin || !direction ||
          !connection::validAlignmentRay({*origin, *direction})) return usage();
      rays.push_back({*origin, *direction});
    }
    const auto result = ctx.control->pickViewport(stamp, kind, rays);
    if (result.isErr()) return refusal(result.error());
    auto data = viewportStampJson(result.value().stamp);
    const auto* hit = std::get_if<std::optional<connection::RayHit>>(&result.value().value);
    if (hit) {
      Value out;
      if (*hit) {
        out = Value::object();
        out.set("entity", Value::string(text::formatEntity((*hit)->entity)));
        out.set("distance", Value::number((*hit)->distance));
      }
      data.set("hit", std::move(out));
    } else data.set("alignment", alignmentFacesJson(std::get<connection::AlignmentFaces>(result.value().value)));
    return reply(std::move(data));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "material-binding") {
    constexpr std::string_view command = "runtime material-binding";
    const auto usage = [&] { return failed(std::string(command), usageError(
        "runtime material-binding GEN MIN MAX --origin X Y Z --direction X Y Z [--viewport REV]")); };
    if ((t.size() != 13 && t.size() != 15) || t[5] != "--origin" || t[9] != "--direction") return usage();
    if (!ctx.control) return failed(std::string(command), plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                                                  "this connection carries no Runtime control"));
    const auto integer = [](std::string_view value) -> std::optional<std::uint64_t> {
      std::uint64_t out = 0;
      const auto [end, error] = std::from_chars(value.data(), value.data()+value.size(), out);
      return error == std::errc{} && end == value.data()+value.size() ? std::optional{out} : std::nullopt;
    };
    const auto generation = integer(t[2]);
    const auto distances = parseFloats<2>(t, 3);
    const auto origin = parseFloats<3>(t, 6);
    const auto direction = parseFloats<3>(t, 10);
    if (!generation || !distances || !origin || !direction) return usage();
    std::optional<connection::ViewportStamp> viewport;
    if (t.size() == 15) {
      const auto revision = integer(t[14]);
      if (t[13] != "--viewport" || !revision) return usage();
      viewport = connection::ViewportStamp{*generation, *revision};
    }
    const connection::MaterialBindingPickRequest request{{*origin, *direction}, (*distances)[0], (*distances)[1],
                                                         *generation, viewport};
    if (!connection::validMaterialBindingPick(request)) return usage();
    const auto result = ctx.control->pickMaterialBinding(request);
    if (result.isErr()) {
      using E = connection::MaterialBindingPickError;
      const auto category = result.error() == E::TransportFailure || result.error() == E::ProtocolFailure
          ? ErrorCategory::Connection : ErrorCategory::Refused;
      return failed(std::string(command), plainError(std::string(connection::toString(result.error())), category,
          "material binding query refused"));
    }
    const auto& hit = result.value();
    auto data = Value::object();
    data.set("sceneGeneration", Value::number(hit.sceneGeneration));
    if (hit.viewport) {
      auto stamp = Value::object();
      stamp.set("sceneGeneration", Value::number(hit.viewport->sceneGeneration));
      stamp.set("revision", Value::number(hit.viewport->revision));
      data.set("viewport", std::move(stamp));
    }
    data.set("entity", Value::string(text::formatEntity(hit.entity)));
    data.set("mesh", Value::string(asset_system::toString(hit.mesh)));
    data.set("material", Value::string(asset_system::toString(hit.material)));
    data.set("distance", Value::number(hit.distance));
    data.set("slot", Value::string(std::string(connection::kMaterialBindingSlot)));
    auto description = json::write(data) + "\n";
    return done(std::string(command), std::move(description), std::move(data));
  }

  if (t.size() >= 2 && t[0] == "runtime" && t[1] == "alignment") {
    constexpr std::string_view usage =
        "runtime alignment faces --origin X Y Z --direction X Y Z [--origin X Y Z --direction X Y Z]";
    constexpr std::string_view command = "runtime alignment faces";
    if ((t.size() != 11 && t.size() != 19) || t[2] != "faces")
      return failed(std::string(command), usageError(std::string(usage)));
    if (!ctx.control)
      return failed(std::string(command), plainError("NoRuntimeControl", ErrorCategory::Runtime,
          "this connection carries no Runtime control"));
    std::vector<connection::Ray> rays;
    for (std::size_t i = 3; i < t.size(); i += 8) {
      const auto origin = parseFloats<3>(t, i+1);
      const auto direction = parseFloats<3>(t, i+5);
      if (t[i] != "--origin" || t[i+4] != "--direction" || !origin || !direction ||
          !connection::validAlignmentRay({*origin,*direction}))
        return failed(std::string(command), usageError(std::string(usage)));
      rays.push_back({*origin,*direction});
    }
    const auto result = ctx.control->pickAlignmentFaces(rays);
    if (result.isErr()) {
      const auto& error = result.error();
      return failed(std::string(command), plainError(std::string(connection::toString(error.code)), ErrorCategory::Runtime,
          error.rayIndex ? "alignment face refused for ray " + std::to_string(*error.rayIndex) : "alignment face query refused"));
    }
    auto data = alignmentFacesJson(result.value());
    auto description = connection::json::write(data) + "\n";
    return done(std::string(command), std::move(description), std::move(data));
  }

  // Spec 0064 / ADR-0128 D1-D3 (Plan 0064 P3): the Viewport camera and the
  // ray-cast -- the same RuntimeControl calls Atlantis Editor App makes.
  //   runtime camera set --matrix <16 numbers> --fov <rad> --near <n> --far <f>
  //   runtime camera clear
  //   runtime raycast --origin <x> <y> <z> --direction <x> <y> <z>
  if (t.size() >= 2 && t[0] == "runtime" && (t[1] == "camera" || t[1] == "raycast")) {
    const std::string command = t[1] == "camera" && t.size() >= 3 ? "runtime camera " + std::string(t[2])
                                                                   : "runtime " + std::string(t[1]);
    if (ctx.control == nullptr) {
      return failed(command, plainError("NoRuntimeControl", ErrorCategory::Runtime,
                                        "this connection carries no Runtime control"));
    }
    if (t[1] == "camera") {
      if (t.size() >= 3 && t[2] == "navigation") {
        constexpr std::string_view usage = "runtime camera navigation [GUID ...]";
        if (t.size() - 3 > connection::kMaxViewportNavigationTargets) {
          return failed(command, usageError(std::string(usage)));
        }
        std::vector<EntityGuid> targets;
        for (std::size_t i = 3; i < t.size(); ++i) {
          const auto entity = text::parseEntity(t[i]);
          if (entity.isErr()) return failed(command, usageError(std::string(usage)));
          targets.push_back(entity.value());
        }
        if (!connection::validViewportNavigationTargets(targets)) return failed(command, usageError(std::string(usage)));
        const auto result = ctx.control->viewportNavigation(targets);
        if (result.isErr()) {
          const auto& error = result.error();
          return failed(command, plainError(std::string(connection::toString(error.code)), ErrorCategory::Runtime,
              error.target ? "viewport navigation failed for " + text::formatEntity(*error.target)
                           : "viewport navigation failed"));
        }
        const auto& value = result.value();
        Value camera = Value::object();
        camera.set("worldMatrix", floatsJson(value.sceneCamera.worldMatrix));
        camera.set("fovYRadians", Value::number(value.sceneCamera.fovYRadians));
        camera.set("nearZ", Value::number(value.sceneCamera.nearZ));
        camera.set("farZ", Value::number(value.sceneCamera.farZ));
        Value bounds = Value::array();
        for (const auto& bound : value.bounds) {
          Value item = Value::object();
          item.set("entity", Value::string(text::formatEntity(bound.entity)));
          item.set("kind", Value::string(bound.kind == connection::ViewportBoundsKind::Mesh ? "mesh" : "origin"));
          item.set("min", floatsJson(bound.min));
          item.set("max", floatsJson(bound.max));
          bounds.push(std::move(item));
        }
        Value navigation = Value::object();
        navigation.set("sceneGeneration", Value::number(value.sceneGeneration));
        navigation.set("sceneCamera", std::move(camera));
        navigation.set("bounds", std::move(bounds));
        const std::string description = connection::json::write(navigation) + "\n";
        return done(command, description, std::move(navigation));
      }
      constexpr std::string_view kUsage =
          "runtime camera set --matrix <16 numbers> --fov <rad> --near <n> --far <f> | runtime camera clear";
      if (t.size() == 3 && t[2] == "clear") {
        ctx.control->setViewportCamera(std::nullopt);
        Value result = Value::object();
        result.set("camera", Value());
        return done(command, "camera cleared\n", std::move(result));
      }
      if (t.size() < 3 || t[2] != "set") return failed(command, usageError(std::string(kUsage)));
      std::optional<std::array<float, 16>> matrix;
      std::optional<float> fov, nearZ, farZ;
      for (std::size_t i = 3; i < t.size();) {
        if (t[i] == "--matrix") {
          matrix = parseFloats<16>(t, i + 1);
          if (!matrix) return failed(command, usageError(std::string(kUsage)));
          i += 17;
        } else if (t[i] == "--fov" || t[i] == "--near" || t[i] == "--far") {
          const auto one = parseFloats<1>(t, i + 1);
          if (!one) return failed(command, usageError(std::string(kUsage)));
          (t[i] == "--fov" ? fov : t[i] == "--near" ? nearZ : farZ) = (*one)[0];
          i += 2;
        } else {
          return failed(command, usageError(std::string(kUsage)));
        }
      }
      if (!matrix || !fov || !nearZ || !farZ) return failed(command, usageError(std::string(kUsage)));
      const connection::ViewportCamera camera{*matrix, *fov, *nearZ, *farZ};
      ctx.control->setViewportCamera(camera);
      Value cameraJson = Value::object();
      cameraJson.set("worldMatrix", floatsJson(camera.worldMatrix));
      cameraJson.set("fovYRadians", Value::number(camera.fovYRadians));
      cameraJson.set("nearZ", Value::number(camera.nearZ));
      cameraJson.set("farZ", Value::number(camera.farZ));
      Value result = Value::object();
      result.set("camera", std::move(cameraJson));
      return done(command, "camera set\n", std::move(result));
    }
    constexpr std::string_view kUsage = "runtime raycast --origin <x> <y> <z> --direction <x> <y> <z>";
    std::optional<std::array<float, 3>> origin, direction;
    for (std::size_t i = 2; i < t.size();) {
      if (t[i] == "--origin" || t[i] == "--direction") {
        const auto three = parseFloats<3>(t, i + 1);
        if (!three) return failed(command, usageError(std::string(kUsage)));
        (t[i] == "--origin" ? origin : direction) = *three;
        i += 4;
      } else {
        return failed(command, usageError(std::string(kUsage)));
      }
    }
    if (!origin || !direction) return failed(command, usageError(std::string(kUsage)));
    // The direction is normalized here; the call takes a unit direction.
    const float length =
        std::sqrt((*direction)[0] * (*direction)[0] + (*direction)[1] * (*direction)[1] + (*direction)[2] * (*direction)[2]);
    if (!(length > 0.0f)) return failed(command, usageError(std::string(kUsage)));
    const connection::Ray ray{*origin, {(*direction)[0] / length, (*direction)[1] / length, (*direction)[2] / length}};
    const auto hit = ctx.control->raycast(ray);
    if (hit.isErr()) {
      return failed(command, plainError(std::string(connection::toString(hit.error())), ErrorCategory::Runtime,
                                        "the Runtime could not ray-cast: " + std::string(connection::toString(hit.error()))));
    }
    Value result = Value::object();
    if (!hit.value().has_value()) {
      result.set("hit", Value());
      return done(command, "no hit\n", std::move(result));
    }
    Value hitJson = Value::object();
    hitJson.set("guid", Value::string(text::formatEntity(hit.value()->entity)));
    hitJson.set("distance", Value::number(hit.value()->distance));
    result.set("hit", std::move(hitJson));
    char distance[32];
    std::snprintf(distance, sizeof(distance), "%g", static_cast<double>(hit.value()->distance));
    return done(command, text::formatEntity(hit.value()->entity) + " " + distance + "\n", std::move(result));
  }

  return std::nullopt;
}

}  // namespace detail

}  // namespace atlantis::cli
