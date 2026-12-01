#include <atlantis/cli/invocation.h>

#include <atlantis/connection/json.h>

#include <algorithm>
#include <fstream>
#include <iostream>
#include <iterator>
#include <limits>
#include <sstream>
#include <utility>

namespace atlantis::cli {

namespace connection = atlantis::connection;
namespace json = atlantis::connection::json;
using json::Value;

namespace {

constexpr std::size_t kDiagnosticsPerCommand = 64;

constexpr std::string_view kUsage =
    "usage: atlantis [--json] [--diagnostics=json] [--session <path>] <command>\n"
    "\n"
    "  schema list | schema inspect <Type>\n"
    "  world list | world inspect\n"
    "  entity list [--with <Type>]... [--where <Type>.<field>=<value>]...\n"
    "  entity inspect <guid> | entity create [<guid>] [--component <Type>]... | entity destroy <guid>\n"
    "  component add <guid> <Type> | component remove <guid> <Type>\n"
    "  property get <guid> <Type>.<field> | property set <guid> <Type>.<field> <value...>\n"
    "  runtime pause | runtime resume | runtime step [--frames <n>] [--capture [<path>] [--with-overlay]]\n"
    "  runtime camera set --matrix <16 numbers> --fov <rad> --near <n> --far <f> | runtime camera clear\n"
    "  runtime capture-look <manifest>     capture two complete looks without Apply\n"
    "  runtime capture-directional-shadow-diagnostic <manifest>     compare directional shadows\n"
    "  runtime capture-material-diagnostic <manifest>     capture normal shading and base color\n"
    "  runtime pick-glass-material-binding <manifest>       locate front glass at a saved view pixel\n"
    "  runtime capture-glass-diagnostic <manifest>          capture shading and Blend Alpha\n"
    "  runtime capture-metallic-environment-diagnostic <manifest>   capture target environment specular and metallic\n"
    "  runtime capture-normal-roughness-diagnostic <manifest>   capture shading, normal and roughness\n"
    "  runtime material-binding GEN MIN MAX --origin X Y Z --direction X Y Z [--viewport REV]\n"
    "  runtime raycast --origin <x> <y> <z> --direction <x> <y> <z>\n"
    "  runtime playtest status [INTENT] | begin INTENT DOCUMENT REVISION APPLY GENERATION [START_CAMERA]\n"
    "  runtime playtest pose INTENT GENERATION SEQUENCE --camera <16 matrix values> FOV NEAR FAR | end INTENT\n"
    "    Keep the same REPL connection through Play, pose and Stop.\n"
    "  runtime visibility status | set GEN REV [--hide GUID] [--lock GUID] [--keep GUID] | clear GEN REV\n"
    "  runtime visibility pick GEN REV selection|alignment --origin X Y Z --direction X Y Z [<second ray>]\n"
    "  runtime visibility rectangle GEN REV WIDTH HEIGHT LEFT TOP RIGHT BOTTOM --camera <16 matrix values> FOV NEAR FAR\n"
    "  runtime alignment faces --origin <x> <y> <z> --direction <x> <y> <z> [<second ray>]\n"
    "  runtime camera navigation [GUID ...]\n"
    "  runtime overlay set <file|-> | runtime overlay select <guid>... | runtime overlay clear\n"
    "  tx <file|->       write commands, one per line, submitted as one transaction\n"
    "  scene schema <Type> | scene open | scene nodes | scene get <guid> <Type>.<field> | scene camera [<guid>|none]\n"
    "  scene set <guid> <Type>.<field> <value...> | scene create [<guid>] [--at <n>] [--component <Type>]...\n"
    "  scene destroy <guid> | scene add|remove <guid> <Type> | scene parent <guid> <parent-guid>|none\n"
    "  asset list | asset get <asset-guid>   cooked catalog discovery\n"
    "  asset static-group <scene-guid>      ordered cooked nodes of a managed glTF group\n"
    "  asset scan-project          begin a checked Project source scan\n"
    "  asset project-scan-status <scan-id>  read its result\n"
    "  asset prefab-revision <prefab-guid>  frozen Prefab SHA-256\n"
    "  asset prefab <prefab-guid>           ordered nodes of a built static Prefab\n"
    "  asset preview <mesh-guid>            read-only mesh PNG preview (--json for bytes)\n"
    "  asset preview-material <mesh-guid> <material-guid>   read-only pair PNG preview (--json for bytes)\n"
    "  assets move-texture <GUID> <ExpectedGeneration> <ExpectedPath> <DestinationPath>\n"
    "  assets rename-texture <GUID> <ExpectedGeneration> <DisplayName>\n"
    "  assets check-texture-removal <GUID> <ExpectedGeneration>\n"
    "  assets texture-removal-check-status <CheckId>\n"
    "  assets remove-texture <GUID> <ExpectedGeneration> <CheckId>\n"
    "  assets rebuild <GUID> | assets rebuild-status [<JobId>]   managed asset rebuild\n"
    "  assets static-group-reimport-review begin|read|cancel <GUID> | assets static-group-reimport-confirm <ReviewId>\n"
    "  assets material-read <GUID> | assets material-save <JSON> | assets material-status [<JobId>]\n"
    "  assets texture-import <name> [--resume] | assets texture-import-status [<JobId>]\n"
    "  assets normal-map-import <name> [--resume] | assets normal-map-import-status [<JobId>]\n"
    "  assets preview-material-draft <MeshGuid> <RecipeJSON>   read-only PNG (--json for bytes)\n"
    "  assets material-read-with-maps <GUID> | assets material-save-with-maps <JSON>\n"
    "  assets preview-material-draft-with-maps <MeshGuid> <RecipeJSON>\n"
    "  assets metallic-roughness-import <name> [--resume] | assets metallic-roughness-import-status [<JobId>]\n"
    "  assets material-read-with-metallic-roughness <GUID> | assets material-save-with-metallic-roughness <JSON>\n"
    "  assets preview-material-draft-with-metallic-roughness <MeshGuid> <RecipeJSON>\n"
    "  assets occlusion-import <name> [--resume] | assets occlusion-import-status [<JobId>]\n"
    "  assets material-read-with-combined-maps <GUID> | assets material-save-with-combined-maps <JSON>\n"
    "  assets preview-material-draft-with-combined-maps <MeshGuid> <RecipeJSON>\n"
    "  assets material-read-with-occlusion <GUID> | assets material-save-with-occlusion <JSON>\n"
    "  assets preview-material-draft-with-occlusion <MeshGuid> <RecipeJSON>\n"
    "  assets import <name> [--resume] | assets import-status [<JobId>]   managed import\n"
    "  scene name <guid> <json-string> (empty string clears the name)\n"
    "  scene apply | scene apply-status [id] | scene save | scene tx <file|->   the authoring document (Spec 0065);\n"
    "                    require-duplicate-revision <revision> leads a guarded scene tx (Spec 0108)\n"
    "                    require-name-document <document-guid> <revision> leads a guarded name tx (Spec 0141)\n"
    "                    require-render-look-document <document> <revision> <camera> <placement-signature> [light-guid ...]\n"
    "  scene create <name>    create a camera-only scene source (Spec 0089); GUID/option forms create nodes\n"
    "  scene save-as <name>   create an independent hand-authored scene copy (Spec 0088);\n"
    "  scene prefab-update <donor> <document> <revision> <source-sha256> <prefab>\n"
    "  scene prefab-sync <root> <document> <revision> <source-sha256> [prefab-to-instantiate]\n"
    "  scene prefab-replay <root> <document> <revision> <before-json> <after-json>\n"
    "  scene create-prefab <name> <node-guid> <document-guid> <revision>\n"
    "  scene document-state [--with-source-fingerprint] | scene save-if-current <document-id> <revision>\n"
    "  scene reopen-if-current <document-id> <revision> | scene reopen-if-current --if-absent\n"
    "  scene environment [<inherit|asset-guid> <document-id> <revision>]\n"
    "  scene recovery-status [copy-id]\n"
    "  scene restore-recovery|discard-recovery <copy-id> <document-id> <revision>\n"
    "                    while the Runtime is paused, scene apply is pending until the next step\n"
    "  repl              one command per line until exit, quit or end of input\n"
    "\n"
    "The session comes from --session, else ATLANTIS_SESSION, else ./.atlantis/runtime.session.json.\n"
    "Exit codes: 0 ok, 1 refused, 2 usage or text error, 3 connection error, 4 runtime error.\n";

[[nodiscard]] Value errorJson(const CliError& error) {
  Value out = Value::object();
  out.set("code", Value::string(error.code));
  out.set("category", Value::string(std::string(toString(error.category))));
  out.set("message", Value::string(error.message));
  out.set("subject", error.subject.isNull() ? Value::object() : error.subject);
  return out;
}

[[nodiscard]] Value diagnosticJson(const connection::Diagnostic& diagnostic) {
  Value out = Value::object();
  out.set("sequence", Value::number(diagnostic.sequence));
  out.set("severity", Value::string(std::string(connection::toString(diagnostic.severity))));
  out.set("message", Value::string(diagnostic.message));
  return out;
}

void print(const Reply& reply, const std::vector<connection::Diagnostic>& diagnostics,
           const InvocationOptions& options, std::ostream& out, std::ostream& err) {
  const bool ok = !reply.error.has_value();
  if (options.json) {
    Value envelope = Value::object();
    envelope.set("atlantis", Value::string(std::string(kEnvelopeVersion)));
    envelope.set("command", Value::string(reply.command));
    envelope.set("ok", Value::boolean(ok));
    envelope.set("result", reply.result);
    if (!ok) envelope.set("error", errorJson(*reply.error));
    Value list = Value::array();
    for (const connection::Diagnostic& diagnostic : diagnostics) list.push(diagnosticJson(diagnostic));
    envelope.set("diagnostics", std::move(list));
    out << json::write(envelope) << '\n';
  } else if (ok) {
    out << reply.text;
  } else {
    err << reply.text;
  }
  if (options.diagnosticsJson) {
    if (!ok) err << json::write(errorJson(*reply.error)) << '\n';
    for (const connection::Diagnostic& diagnostic : diagnostics) {
      Value facts = Value::object();
      facts.set("sequence", Value::number(diagnostic.sequence));
      facts.set("severity", Value::string(std::string(connection::toString(diagnostic.severity))));
      err << json::write(errorJson(CliError{"RuntimeDiagnostic", ErrorCategory::Runtime, diagnostic.message,
                                            std::move(facts), {}}))
          << '\n';
    }
  } else if (!options.json) {
    for (const connection::Diagnostic& diagnostic : diagnostics) {
      err << "runtime " << connection::toString(diagnostic.severity) << ": " << diagnostic.message << '\n';
    }
  }
  out.flush();
  err.flush();
}

[[nodiscard]] Reply errorReply(std::string command, CliError error) {
  Reply reply;
  reply.command = std::move(command);
  reply.outcome = Outcome::Error;
  reply.text = error.text + "\n";
  reply.error = std::move(error);
  return reply;
}

[[nodiscard]] CliError usage(std::string message) {
  CliError error;
  error.code = "Usage";
  error.category = ErrorCategory::Usage;
  error.message = message;
  error.subject = Value::object();
  error.text = "error: " + message;
  return error;
}

}  // namespace

std::string_view usageText() noexcept { return kUsage; }

atlantis::Result<Arguments, CliError> parseArguments(std::span<const std::string_view> arguments) {
  using ResultT = atlantis::Result<Arguments, CliError>;
  Arguments parsed;
  for (std::size_t i = 0; i < arguments.size(); ++i) {
    const std::string_view argument = arguments[i];
    if (argument == "--json") {
      parsed.json = true;
    } else if (argument == "--diagnostics=json") {
      parsed.diagnosticsJson = true;
    } else if (argument == "--help") {
      parsed.help = true;
    } else if (argument == "--session") {
      if (i + 1 >= arguments.size()) return ResultT::Err(usage("--session requires a path"));
      parsed.session = std::string(arguments[++i]);
    } else if (argument.starts_with("--diagnostics")) {
      return ResultT::Err(usage("--diagnostics takes the form --diagnostics=json"));
    } else {
      parsed.command.emplace_back(argument);
    }
  }
  return ResultT::Ok(std::move(parsed));
}

Invocation::Invocation(connection::RuntimeConnection& connection, connection::RuntimeControl* control,
                       QueryBatch* batch, std::ostream& out, std::ostream& err, InvocationOptions options)
    : layer_(connection, control, batch), control_(control), out_(out), err_(err), options_(std::move(options)) {
  if (control_ != nullptr) {
    diagnosticCursor_ = control_->diagnostics(std::numeric_limits<std::uint64_t>::max(), 0).latest;
  }
}

int Invocation::reportError(const CliError& error, std::string_view command, const InvocationOptions& options,
                            std::ostream& out, std::ostream& err) {
  print(errorReply(std::string(command), error), {}, options, out, err);
  return exitCode(error.category);
}

int Invocation::run(std::span<const std::string> command) {
  std::vector<std::string_view> tokens(command.begin(), command.end());
  std::string line;
  for (const std::string& token : command) line += (line.empty() ? "" : " ") + token;
  return runTokens(tokens, line);
}

int Invocation::runTokens(std::span<const std::string_view> tokens, std::string_view line) {
  if (!tokens.empty() && tokens[0] == "tx") return runTransaction(tokens);
  if (tokens.size() >= 2 && tokens[0] == "scene" && tokens[1] == "tx") return runSceneTransaction(tokens);
  if (tokens.size() >= 3 && tokens[0] == "runtime" && tokens[1] == "overlay" && tokens[2] == "set") {
    return runOverlaySet(tokens);
  }
  if (!tokens.empty() && tokens[0] == "repl") {
    return finish(errorReply("repl", usage("repl is a session of its own, not a command within one")));
  }
  return finish(awaitOutcome(layer_.run(tokens, line)));
}

int Invocation::runTransaction(std::span<const std::string_view> tokens) {
  if (tokens.size() != 2) return finish(errorReply("tx", usage("usage: tx <file|->")));
  std::string source;
  if (tokens[1] == "-") {
    source.assign(std::istreambuf_iterator<char>(std::cin), std::istreambuf_iterator<char>());
  } else {
    std::ifstream in{std::string(tokens[1]), std::ios::binary};
    if (!in) {
      CliError error = usage("cannot read " + std::string(tokens[1]));
      error.code = "Unreadable";
      error.subject.set("file", Value::string(std::string(tokens[1])));
      return finish(errorReply("tx", std::move(error)));
    }
    source.assign(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
  }
  // Plan 0055 P9: every line is parsed before anything is submitted.
  std::vector<atlantis::world::access::Command> commands;
  std::istringstream lines(source);
  std::string text;
  std::uint64_t number = 0;
  while (std::getline(lines, text)) {
    ++number;
    const auto lineTokens = tokenize(text);
    if (lineTokens.empty() || lineTokens.front().starts_with("#")) continue;
    auto parsed = layer_.parseWrite(lineTokens);
    if (parsed.isErr()) {
      CliError error = parsed.error();
      error.subject.set("line", Value::number(number));
      error.text += " (line " + std::to_string(number) + ")";
      return finish(errorReply("tx", std::move(error)));
    }
    for (auto& command : parsed.value()) commands.push_back(std::move(command));
  }
  return finish(awaitOutcome(layer_.submitTransaction(std::move(commands))));
}

// Plan 0065 P6: scene write commands, one per line (with or without `scene`),
// parsed whole, then submitted as one authoring transaction.
// Plan 0066 P2: `runtime overlay set <file|->` -- the overlay's JSON text, from a file or standard input.
int Invocation::runOverlaySet(std::span<const std::string_view> tokens) {
  if (tokens.size() != 4) return finish(errorReply("runtime overlay set", usage("usage: runtime overlay set <file|->")));
  std::string source;
  if (tokens[3] == "-") {
    source.assign(std::istreambuf_iterator<char>(std::cin), std::istreambuf_iterator<char>());
  } else {
    std::ifstream in{std::string(tokens[3]), std::ios::binary};
    if (!in) {
      CliError error = usage("cannot read " + std::string(tokens[3]));
      error.code = "Unreadable";
      error.subject.set("file", Value::string(std::string(tokens[3])));
      return finish(errorReply("runtime overlay set", std::move(error)));
    }
    source.assign(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
  }
  return finish(layer_.setViewportOverlay(source));
}

int Invocation::runSceneTransaction(std::span<const std::string_view> tokens) {
  if (tokens.size() != 3) return finish(errorReply("scene tx", usage("usage: scene tx <file|->")));
  std::string source;
  if (tokens[2] == "-") {
    source.assign(std::istreambuf_iterator<char>(std::cin), std::istreambuf_iterator<char>());
  } else {
    std::ifstream in{std::string(tokens[2]), std::ios::binary};
    if (!in) {
      CliError error = usage("cannot read " + std::string(tokens[2]));
      error.code = "Unreadable";
      error.subject.set("file", Value::string(std::string(tokens[2])));
      return finish(errorReply("scene tx", std::move(error)));
    }
    source.assign(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
  }
  std::vector<atlantis::connection::authoring::Command> commands;
  std::uint64_t end = layer_.sceneNodeCount();
  std::istringstream lines(source);
  std::string text;
  std::uint64_t number = 0;
  while (std::getline(lines, text)) {
    ++number;
    const auto lineTokens = tokenize(text);
    if (lineTokens.empty() || lineTokens.front().starts_with("#")) continue;
    auto parsed = layer_.parseSceneWrite(lineTokens, end, text);
    if (parsed.isErr()) {
      CliError error = parsed.error();
      error.subject.set("line", Value::number(number));
      error.text += " (line " + std::to_string(number) + ")";
      return finish(errorReply("scene tx", std::move(error)));
    }
    for (auto& command : parsed.value()) commands.push_back(std::move(command));
  }
  return finish(layer_.submitSceneTransaction(std::move(commands), "scene tx"));
}

Reply Invocation::awaitOutcome(Reply reply) {
  if (reply.outcome != Outcome::Submitted) return reply;
  if (reply.command == "scene apply" && options_.transportFailure && options_.transportFailure()) return reply;
  const bool isStep = reply.command == "runtime step";
  // Plan 0065 P6 (Spec 0065 third Correction): an apply while the Runtime is
  // paused reloads only at a step or on resume, like a write: it is not
  // awaited, and its Applied{generation} is reported after the command that
  // lets it arrive (finish()).
  if (reply.command == "scene apply" && control_ != nullptr && control_->status().paused) {
    layer_.deferApply();
    Reply pending = std::move(reply);
    pending.outcome = Outcome::Done;
    pending.text = "pending apply " + pending.result.find("id")->asString() + ", revision " + json::write(*pending.result.find("documentRevision")) + " (the Runtime is paused; it reloads at the next step)\n";
    Value outcome = Value::object();
    outcome.set("pending", Value::boolean(true));
    pending.result.set("outcome", std::move(outcome));
    return pending;
  }
  // A write submitted while the Runtime is paused applies only at a step:
  // its outcome is not awaited (it stays pending in the Runtime).
  if (!isStep && control_ != nullptr && control_->status().paused) {
    layer_.abandon();
    Reply pending = std::move(reply);
    pending.outcome = Outcome::Done;
    const Value* ticket = pending.result.find("ticket");
    pending.text = "pending " + (ticket != nullptr ? json::write(*ticket) : std::string("?")) +
                   " (the Runtime is paused; it applies at the next step)\n";
    Value outcome = Value::object();
    outcome.set("pending", Value::boolean(true));
    pending.result.set("outcome", std::move(outcome));
    return pending;
  }
  const auto deadline = std::chrono::steady_clock::now() + options_.outcomeTimeout;
  while (reply.outcome == Outcome::Submitted) {
    if (options_.transportFailure && options_.transportFailure()) break;
    if (std::chrono::steady_clock::now() >= deadline) {
      const std::string command = reply.command;
      layer_.abandon();
      CliError error;
      error.code = "OutcomeTimeout";
      error.category = ErrorCategory::Runtime;
      error.message = "no outcome within " + std::to_string(options_.outcomeTimeout.count()) + " ms";
      error.subject = reply.result.isNull() ? Value::object() : reply.result;
      if (command == "scene apply") {
        if (const auto* id = reply.result.find("id"); id && id->isString())
          error.message = "apply " + id->asString() + " completion unknown: " + error.message;
      }
      error.text = "error: " + error.message;
      return errorReply(command, std::move(error));
    }
    if (options_.awaitFrame) options_.awaitFrame();
    reply = layer_.poll();
  }
  return reply;
}

int Invocation::finish(Reply reply) {
  const auto transportFailure = [&](const Reply& checked) -> std::optional<int> {
    if (!options_.transportFailure) return std::nullopt;
    auto failure = options_.transportFailure();
    if (!failure) return std::nullopt;
    layer_.abandon();
    if (checked.command.starts_with("scene apply")) {
      failure->subject = checked.result;
      const auto* id = checked.result.find("id");
      if (checked.command == "scene apply" && id && id->isString()) {
        failure->subject = Value::object();
        failure->subject.set("id", *id);
        if (const auto* revision = checked.result.find("documentRevision"))
          failure->subject.set("documentRevision", *revision);
      }
      failure->message += id && id->isString() ? "; apply " + id->asString() + " completion unknown" : "; apply completion unknown";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "scene create" && checked.error && checked.error->code == "UnknownOutcome") {
      failure->message += "; " + checked.error->message;
      failure->text = "error: " + failure->message;
    }
    if (checked.error && (checked.command == "scene save-if-current" || checked.command == "scene reopen-if-current" ||
                          checked.command == "scene restore-recovery" || checked.command == "scene discard-recovery")) {
      const auto* unknown = checked.error->subject.find("outcomeUnknown");
      if (unknown && unknown->isBool() && unknown->asBool()) {
        failure->subject = checked.error->subject;
        failure->message += "; " + checked.error->message;
        failure->text = "error: " + failure->message;
      }
    }
    if (checked.error && (checked.error->code == "SiblingOrderUnknown" ||
                          checked.error->code == "GuardedPropertyBatchUnknown" ||
                          checked.error->code == "GuardedDuplicateBatchUnknown")) {
      if (!failure->subject.isObject()) failure->subject = Value::object();
      for (const auto& [key, value] : checked.error->subject.asObject()) failure->subject.set(key, value);
      failure->message += "; " + checked.error->message;
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "assets import" || checked.command == "assets import-status") {
      failure->message += checked.command == "assets import" ? "; import admission unknown" : "; import outcome unknown";
      failure->text = "error: " + failure->message;
    }
    const bool normalTexture = checked.command == "assets normal-map-import" ||
                               checked.command == "assets normal-map-import-status";
    const bool packedTexture = checked.command == "assets metallic-roughness-import" ||
                               checked.command == "assets metallic-roughness-import-status";
    const bool occlusionTexture = checked.command == "assets occlusion-import" ||
                                  checked.command == "assets occlusion-import-status";
    if (occlusionTexture || normalTexture || packedTexture || checked.command == "assets texture-import" ||
        checked.command == "assets texture-import-status") {
      const std::string kind = occlusionTexture ? "Occlusion map" : packedTexture ? "metallic-roughness map" : normalTexture ? "normal map" : "texture";
      failure->subject = checked.result;
      const auto* target = checked.result.find("target");
      failure->message += target ? "; " + kind + " import outcome unknown for " + target->asString() +
          ". Inspect the registered texture and complete generations and confirm settlement before retrying."
          : "; " + kind + " job outcome unknown. Retain the job ID and query after reconnecting.";
      failure->text = "error: " + failure->message;
    }
    if ((checked.command == "assets material-save" || checked.command == "assets material-save-with-maps" ||
         checked.command == "assets material-save-with-metallic-roughness" ||
         checked.command == "assets material-save-with-occlusion" ||
         checked.command == "assets material-save-with-combined-maps") &&
        checked.result.find("target")) {
      failure->subject = checked.result;
      failure->message += "; material save outcome unknown for " + checked.result.find("target")->asString() +
          ". Verify the durable source and generation, and confirm the previous request settled before retrying.";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "assets material-status" && checked.error) {
      failure->subject = checked.result;
      failure->message += "; material job outcome unknown; retain the job ID and query it after reconnecting";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "runtime capture-directional-shadow-diagnostic" && checked.result.find("normalPath")) {
      failure->subject = checked.result;
      failure->message += "; directional shadow diagnostic outcome unknown. Verify both output paths and the current projection before retrying.";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "runtime capture-normal-roughness-diagnostic" && checked.result.find("outputs")) {
      failure->subject = checked.result;
      failure->message += ". Capture outcome unknown. Verify all three output paths and the current projection before retrying.";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "runtime capture-material-diagnostic" && checked.result.find("normalPath")) {
      failure->subject = checked.result;
      failure->message += "; material diagnostic outcome unknown. Verify both output paths and the current projection before retrying.";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "assets move-texture" && checked.result.find("asset")) {
      failure->subject = checked.result;
      failure->message += "; texture move outcome unknown for " + checked.result.find("asset")->asString() +
          " in generation " + checked.result.find("expectedGeneration")->asString() + " to '" +
          checked.result.find("destinationLogicalPath")->asString() +
          "'. Inspect the workspace and generations and confirm settlement before retrying.";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "assets rename-texture" && checked.result.find("asset")) {
      failure->subject = checked.result;
      failure->message += "; texture rename outcome unknown for " + checked.result.find("asset")->asString() +
          " in generation " + checked.result.find("expectedGeneration")->asString() + " to '" +
          checked.result.find("displayName")->asString() +
          "'. Inspect the workspace and generations and confirm settlement before retrying.";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "assets remove-texture" && checked.result.find("asset")) {
      failure->subject = checked.result;
      failure->message += "; texture removal outcome unknown for " + checked.result.find("asset")->asString() +
          " in generation " + checked.result.find("expectedGeneration")->asString() +
          ". Inspect the workspace and generations and confirm settlement before checking again.";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "assets static-group-reimport-confirm") {
      if (const auto* id = checked.result.find("reviewId"); id && id->isString()) failure->subject = checked.result;
      failure->message += "; static glTF reimport admission unknown. Inspect the job and generations before retrying.";
      failure->text = "error: " + failure->message;
    }
    if (checked.command == "assets rebuild" || checked.command == "assets rebuild-status") {
      if (const auto* id = checked.result.find("id"); checked.command == "assets rebuild-status" && id && id->isString()) {
        failure->subject = checked.result;
        failure->message += "; asset job " + id->asString() + " outcome unknown. Retain the ID and check settlement.";
      } else {
        failure->message += checked.command == "assets rebuild" ? "; rebuild admission unknown"
                                                              : "; rebuild outcome unknown";
      }
      failure->text = "error: " + failure->message;
    }
    if (const auto deferred = layer_.takeDeferredApply()) {
      const std::string id = connection::authoring::toString(deferred->id);
      if (!failure->subject.isObject()) failure->subject = Value::object();
      Value receipt = Value::object();
      receipt.set("id", Value::string(id));
      receipt.set("documentRevision", Value::number(deferred->documentRevision));
      failure->subject.set("deferredApply", std::move(receipt));
      failure->message += "; deferred apply " + id + " completion unknown";
      failure->text = "error: " + failure->message;
      deferredApplyExitCode_ = std::max(deferredApplyExitCode_, exitCode(failure->category));
    }
    return reportError(*failure, checked.command, options_, out_, err_);
  };
  if (const auto transport = transportFailure(reply)) return *transport;
  std::vector<connection::Diagnostic> diagnostics;
  if (control_ != nullptr) {
    connection::DiagnosticBatch batch = control_->diagnostics(diagnosticCursor_, kDiagnosticsPerCommand);
    diagnostics = std::move(batch.entries);
    diagnosticCursor_ = std::max(diagnosticCursor_, batch.latest);
  }
  print(reply, diagnostics, options_, out_, err_);
  // Plan 0065 P6: a deferred apply's outcome, once its reload has swapped.
  int code = reply.error ? exitCode(reply.error->category) : 0;
  while (const std::optional<Reply> applied = layer_.deferredApplyOutcome()) {
    if (const auto transport = transportFailure(*applied)) {
      deferredApplyExitCode_ = std::max(deferredApplyExitCode_, *transport);
      return *transport;
    }
    print(*applied, {}, options_, out_, err_);
    if (applied->error) {
      const int deferredCode = exitCode(applied->error->category);
      deferredApplyExitCode_ = std::max(deferredApplyExitCode_, deferredCode);
      code = std::max(code, deferredCode);
    }
  }
  return code;
}

int Invocation::repl(std::istream& in) {
  deferredApplyExitCode_ = 0;
  int rebuildExitCode = 0;
  std::string line;
  while (true) {
    err_ << "atlantis> " << std::flush;
    if (!std::getline(in, line)) break;
    const std::vector<std::string_view> tokens = tokenize(line);
    if (tokens.empty()) continue;
    if (tokens.size() == 1 && (tokens[0] == "exit" || tokens[0] == "quit")) break;
    const int code = runTokens(tokens, line);
    if (tokens[0] == "assets") rebuildExitCode = std::max(rebuildExitCode, code);
  }
  err_ << '\n' << std::flush;
  return std::max(deferredApplyExitCode_, rebuildExitCode);
}

}  // namespace atlantis::cli
