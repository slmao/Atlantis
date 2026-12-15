// Plan 0065 M5 (P6; Spec 0065 Q5, S-a; ADR-0130 D3): the CLI's `scene` group
// over an AuthoringConnection -- its cli/1 envelopes, exit codes and text,
// against a real authoring session (the fixture scene of the other CLI tests).

#include "cli_tree_fixture.h"

#include <atlantis/asset_system/authoring_scene_mapping.h>
#include <atlantis/asset_system/scene_source.h>
#include <atlantis/authoring/authoring_session.h>
#include <atlantis/connection/json.h>

#include <fstream>
#include <iterator>
#include <limits>

namespace {

using atlantis::cli::Invocation;
using atlantis::cli::InvocationOptions;
using atlantis::cli::test::Cli;
using atlantis::cli::test::kSceneSource;
namespace json = atlantis::connection::json;
namespace fs = std::filesystem;
namespace ac = atlantis::connection::authoring;
namespace access = atlantis::world::access;
namespace connection = atlantis::connection;
namespace schema = atlantis::schema;
using atlantis::Result;

constexpr std::string_view kNode1 = "52052052-0001-4052-8052-000000000001";
constexpr std::string_view kNode3 = "52052052-0003-4052-8052-000000000003";
constexpr std::string_view kNode4 = "52052052-0004-4052-8052-000000000004";

[[nodiscard]] fs::path writtenSource() {
  static int counter = 0;
  const fs::path dir = fs::temp_directory_path() / "atlantis_cli_scene_tests";
  fs::create_directories(dir);
  const fs::path path = dir / (std::to_string(std::random_device{}()) + "_" + std::to_string(counter++) + ".scene.txt");
  std::ofstream(path, std::ios::binary | std::ios::trunc) << kSceneSource;
  return path;
}

[[nodiscard]] std::string readText(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
}

// The CLI with the `scene` group served by an authoring session; a frame that
// applies commands reports Applied after an accepted apply, as
// atlantis_runtime's host does (a paused frame holds the reload: Spec 0065
// third Correction).
struct SceneCli {
  explicit SceneCli(bool json = false, bool serve = true,
                    std::chrono::milliseconds timeout = std::chrono::milliseconds(2000))
      : source(writtenSource()),
        session(atlantis::authoring::DocumentSource{
            atlantis::asset_system::parseAssetGuid(atlantis::cli::test::kScene).value(),
            atlantis::authoring::HandAuthored{source}}),
        authoring(session.connect()),
        cli(json) {
    session.setSceneSink([this](atlantis::connection::authoring::ApplyId id, atlantis::asset_system::ValidatedSceneData) {
      if (std::exchange(refuseNextApply, false)) return atlantis::Result<std::optional<atlantis::connection::authoring::ApplyId>, std::monostate>::Err({});
      const auto previous = pendingApply;
      pendingApply = id; reloadRequested = true;
      if (previous && disconnectOnReplacement) disconnected = true;
      return atlantis::Result<std::optional<atlantis::connection::authoring::ApplyId>, std::monostate>::Ok(previous);
    });
    InvocationOptions options;
    options.json = json;
    options.outcomeTimeout = timeout;
    options.transportFailure = [this]() -> std::optional<atlantis::cli::CliError> {
      if (!disconnected) return std::nullopt;
      atlantis::cli::CliError error;
      error.code = "ConnectionLost";
      error.category = atlantis::cli::ErrorCategory::Connection;
      error.message = "connection lost";
      return error;
    };
    options.awaitFrame = [this] {
      const bool applies = cli.runtime.appliesNextFrame();
      cli.runtime.frame();
      if (reloadRequested && applies && !holdReload) {
        reloadRequested = false;
        using R = atlantis::Result<std::uint64_t, atlantis::connection::authoring::ReloadError>;
        session.reportReload(*pendingApply, reloadError ? R::Err(*std::exchange(reloadError, std::nullopt)) : R::Ok(++generation));
        pendingApply.reset();
      }
    };
    invocation = std::make_unique<Invocation>(*cli.connection, &cli.runtime, nullptr, cli.out, cli.err, options);
    if (serve) invocation->setAuthoring([this] { return authoring.get(); });
  }
  ~SceneCli() {
    invocation.reset();
    authoring.reset();
    std::error_code ec;
    fs::remove(source, ec);
  }
  SceneCli(const SceneCli&) = delete;
  SceneCli& operator=(const SceneCli&) = delete;

  int run(std::string_view line) {
    cli.out.str({});
    cli.err.str({});
    std::vector<std::string> args;
    std::istringstream words{std::string(line)};
    for (std::string word; words >> word;) args.push_back(word);
    return invocation->run(args);
  }
  [[nodiscard]] json::Value envelope() const {
    const auto parsed = json::parse(cli.out.str());
    REQUIRE(parsed.isOk());
    return parsed.value();
  }

  fs::path source;
  atlantis::authoring::AuthoringSession session;
  std::unique_ptr<atlantis::connection::AuthoringConnection> authoring;
  Cli cli;
  std::unique_ptr<Invocation> invocation;
  std::optional<atlantis::connection::authoring::ApplyId> pendingApply;
  bool reloadRequested = false;
  bool refuseNextApply = false;
  bool disconnected = false;
  bool disconnectOnReplacement = false;
  bool holdReload = false;
  std::optional<atlantis::connection::authoring::ReloadError> reloadError;
  std::uint64_t generation = 0;
};

// Run the real transaction and alter only the ticket delivered to the CLI.
class DuplicateReceiptFault final : public connection::AuthoringConnection {
 public:
  enum class Mode { Overflow, LastAtMax, Disconnect };

  DuplicateReceiptFault(SceneCli& scene, Mode mode) : scene_(scene), mode_(mode) {
    scene_.invocation->setAuthoring([this] { return this; });
  }

  std::optional<ac::DocumentInfo> document() const override { return inner().document(); }
  Result<std::vector<ac::NodeSummary>, ac::Error> listNodes() const override { return inner().listNodes(); }
  Result<std::vector<schema::TypeId>, ac::Error> listComponents(const ac::EntityGuid& node) const override {
    return inner().listComponents(node);
  }
  Result<ac::PropertyValue, ac::Error> getProperty(const ac::PropertyAddress& address) const override {
    return inner().getProperty(address);
  }
  Result<std::optional<ac::EntityGuid>, ac::Error> activeCamera() const override { return inner().activeCamera(); }
  std::span<const schema::TypeDescriptor> schema() const override { return inner().schema(); }
  access::CommandTicket submit(ac::Command command) override { return inner().submit(std::move(command)); }
  access::TransactionTicket submitTransaction(std::vector<ac::Command> commands) override {
    auto receipt = inner().submitTransaction(std::move(commands));
    REQUIRE(receipt.count == 2);
    if (mode_ == Mode::Disconnect) {
      scene_.disconnected = true;
      return {};
    }
    constexpr auto maxTicket = std::numeric_limits<std::uint64_t>::max();
    receipt.first.value = mode_ == Mode::Overflow ? maxTicket : maxTicket - 1;
    return receipt;
  }
  connection::SubscriptionId subscribe(ac::EventFilter filter) override { return inner().subscribe(filter); }
  Result<std::monostate, connection::ConnectionError> unsubscribe(connection::SubscriptionId id) override {
    return inner().unsubscribe(id);
  }
  Result<std::vector<ac::Event>, connection::ConnectionError> drainEvents(connection::SubscriptionId id) override {
    return inner().drainEvents(id);
  }
  std::vector<ac::CommandFailure> drainFailures() override {
    return scene_.disconnected ? std::vector<ac::CommandFailure>{} : inner().drainFailures();
  }
  Result<std::monostate, ac::OpenError> open() override { return inner().open(); }
  Result<std::monostate, ac::ApplyError> apply() override { return inner().apply(); }
  Result<ac::ApplyReceipt, ac::ApplyError> applyTracked() override { return inner().applyTracked(); }
  Result<ac::ApplySnapshot, ac::ApplyLookupError> applyStatus(std::optional<ac::ApplyId> id) const override {
    return inner().applyStatus(id);
  }
  Result<std::monostate, ac::SaveError> save() override { return inner().save(); }
  Result<ac::SavedScene, ac::SaveAsError> saveAs(std::string_view name) override { return inner().saveAs(name); }

 private:
  connection::AuthoringConnection& inner() const { return *scene_.authoring; }
  SceneCli& scene_;
  Mode mode_;
};

constexpr std::string_view kDuplicateTarget = "52052052-0099-4052-8052-000000000099";

int runDuplicate(SceneCli& scene, std::uint64_t revision) {
  auto script = scene.source;
  script += ".tx";
  std::ofstream(script, std::ios::binary) << "require-duplicate-revision " << revision << "\n"
                                         << "create " << kDuplicateTarget << "\n";
  const int code = scene.run("scene tx " + script.generic_string());
  std::error_code ignored;
  fs::remove(script, ignored);
  return code;
}

[[nodiscard]] std::string member(const json::Value& value, std::string_view key) {
  const json::Value* found = value.find(key);
  REQUIRE(found != nullptr);
  return json::write(*found);
}

}  // namespace

TEST_CASE("cli scene: a logical name creates a source while node creation stays structural", "[cli][scene]") {
  namespace ac = atlantis::connection::authoring;
  SceneCli scene(true);
  REQUIRE(scene.run("scene create a89_starter") == 1);
  CHECK(member(*scene.envelope().find("error"), "code") == "\"Unavailable\"");
  std::size_t creations = 0;
  scene.session.setCreateSceneSink([&](std::string_view name, auto guid, std::string) {
    ++creations;
    return atlantis::Result<ac::CreatedScene, ac::CreateSceneError>::Ok({guid, ac::saveAsSource(name)});
  });
  REQUIRE(scene.run("scene create a89_starter") == 0);
  CHECK(member(*scene.envelope().find("result"), "source") == "\"scenes/saved/save_a89_starter/scene.scene.txt\"");
  CHECK(creations == 1);
  REQUIRE(scene.run("scene open") == 0);
  REQUIRE(scene.run("scene create --component Camera") == 0);
  CHECK(creations == 1);
  scene.session.setCreateSceneSink([&](std::string_view, auto, std::string) {
    scene.disconnected = true;
    return atlantis::Result<ac::CreatedScene, ac::CreateSceneError>::Err(ac::CreateSceneError::UnknownOutcome);
  });
  REQUIRE(scene.run("scene create lost_starter") != 0);
  CHECK(scene.cli.out.str().find("scenes/saved/save_lost_starter/scene.scene.txt") != std::string::npos);
  CHECK(scene.cli.out.str().find("confirm settlement") != std::string::npos);
}

TEST_CASE("cli scene: inspect shared target types without opening the document", "[cli][scene][schema]") {
  SceneCli scene(true);
  REQUIRE(scene.run("scene schema Renderable") == 0);
  const auto response = scene.envelope();
  const auto* result = response.find("result");
  REQUIRE(result);
  const auto* fields = result->find("fields");
  REQUIRE(fields);
  const auto schema = scene.authoring->schema();
  const atlantis::schema::TypeDescriptor* renderable = nullptr;
  for (const auto& type : schema) {
    if (type.name == "asset_system::scene::Renderable") renderable = &type;
  }
  REQUIRE(renderable != nullptr);
  REQUIRE(fields->asArray().size() == renderable->fields.size());
  REQUIRE(fields->asArray().size() >= 2);
  CHECK(member(fields->asArray()[0], "targetAssetType") == "\"mesh\"");
  CHECK(member(fields->asArray()[1], "targetAssetType") == "\"material\"");
  CHECK(scene.session.document() == nullptr);
  REQUIRE(scene.run("scene schema Transform") == 0);
  CHECK(scene.cli.out.str().find("targetAssetType") == std::string::npos);
  SceneCli text;
  REQUIRE(text.run("scene schema asset_system::scene::Renderable") == 0);
  CHECK(text.cli.out.str().find("target=mesh") != std::string::npos);
  CHECK(text.cli.out.str().find("target=material") != std::string::npos);
}

TEST_CASE("cli scene: source fingerprint is opt-in", "[cli][scene][persistence]") {
  SceneCli scene(/*json=*/true);
  REQUIRE(scene.run("scene document-state --with-source-fingerprint") == 0);
  CHECK(member(scene.envelope(), "result") == "null");
  REQUIRE(scene.run("scene reopen-if-current --if-absent") == 0);
  REQUIRE(scene.run("scene document-state") == 0);
  CHECK_FALSE(scene.envelope().find("result")->find("sourceFingerprint"));
  REQUIRE(scene.run("scene document-state --with-source-fingerprint") == 0);
  CHECK(member(*scene.envelope().find("result"), "sourceFingerprint") == "null");
  CHECK(scene.run("scene document-state --with-source-fingerprint extra") != 0);
}

TEST_CASE("cli scene: guarded persistence leaves rejected revisions untouched", "[cli][scene][persistence]") {
  SceneCli scene;
  REQUIRE(scene.run("scene document-state") == 0);
  REQUIRE(scene.run("scene reopen-if-current --if-absent") == 0);
  CHECK(scene.run("scene reopen-if-current --if-absent") != 0);
  const auto first = scene.authoring->documentState().value()->token;
  const std::string id = atlantis::asset_system::toString(first.documentId);
  (void)scene.authoring->submit(ac::SetNodeName{
      atlantis::asset_system::parseEntityGuid(kNode1).value(), "prepared"});
  REQUIRE(scene.authoring->drainFailures().empty());
  CHECK(scene.run("scene save-if-current " + id + " 1") != 0);
  CHECK(scene.run("scene save-if-current " + id + " 18446744073709551616") != 0);
  CHECK(scene.run("scene save-if-current " + id + " 2") == 0);
  CHECK(scene.run("scene reopen-if-current " + id + " 2") == 0);
  CHECK(scene.authoring->listNodes().value().front().name == "prepared");
}

TEST_CASE("cli scene: open, nodes, get and camera read the document", "[cli][scene]") {
  SceneCli scene(/*json=*/true);
  REQUIRE(scene.run("scene open") == 0);
  json::Value open = scene.envelope();
  CHECK(member(open, "atlantis") == "\"cli/1\"");
  CHECK(member(open, "command") == "\"scene open\"");
  CHECK(member(open, "ok") == "true");
  CHECK(member(*open.find("result"), "provenance") == "\"hand-authored\"");
  CHECK(member(*open.find("result"), "nodeCount") == "5");

  REQUIRE(scene.run("scene nodes") == 0);
  const json::Value listed = scene.envelope();
  const json::Value* nodes = listed.find("result")->find("nodes");
  REQUIRE(nodes != nullptr);
  REQUIRE(nodes->asArray().size() == 5);
  CHECK(member(nodes->asArray()[2], "parent") == "\"" + std::string(kNode1) + "\"");

  REQUIRE(scene.run("scene get " + std::string(kNode3) + " Light.intensity") == 0);
  CHECK(member(*scene.envelope().find("result"), "value") == "3");
  REQUIRE(scene.run("scene camera") == 0);
  CHECK(member(*scene.envelope().find("result"), "camera") == "\"" + std::string(kNode4) + "\"");
}

TEST_CASE("cli scene: writes report their events, refusals exit 1, a transaction commits whole", "[cli][scene]") {
  SceneCli scene;
  REQUIRE(scene.run("scene open") == 0);
  CHECK(scene.cli.out.str().starts_with("opened "));

  CHECK(scene.run("scene set " + std::string(kNode3) + " Light.intensity 7") == 0);
  CHECK(scene.cli.out.str() == "ok " + std::string(kNode3) + " Light.intensity = 7\n");
  CHECK(scene.session.document()->nodes[2].light->intensity == 7.0f);

  CHECK(scene.run("scene parent " + std::string(kNode1) + " " + std::string(kNode3)) == 1);
  CHECK(scene.cli.err.str() == "refused ParentAcyclic\n");

  CHECK(scene.run("scene create --component Camera") == 0);
  const std::string created = scene.cli.out.str();
  CHECK(created.starts_with("ok created "));
  CHECK(created.find(" at 5\nok added ") != std::string::npos);
  CHECK(scene.session.document()->nodes.size() == 6);

  CHECK(scene.run("scene camera none") == 0);
  CHECK(scene.cli.out.str() == "ok camera none\n");

  // scene tx: every line parsed first, then one transaction.
  const fs::path script = scene.source.parent_path() / (scene.source.filename().string() + ".tx");
  std::ofstream(script, std::ios::binary) << "# two edits\nset " << kNode3 << " Light.intensity 2\nscene camera "
                                          << kNode4 << "\n";
  CHECK(scene.run("scene tx " + script.string()) == 0);
  CHECK(scene.cli.out.str().ends_with("committed 2\n"));
  CHECK(scene.session.document()->activeCamera.has_value());
  std::ofstream(script, std::ios::binary | std::ios::trunc) << "set " << kNode3 << " Light.intensity 5\nparent "
                                                            << kNode1 << " " << kNode3 << "\n";
  CHECK(scene.run("scene tx " + script.string()) == 1);
  CHECK(scene.cli.err.str() == "refused ParentAcyclic at 0\n");  // a validity refusal names the first command
  CHECK(scene.session.document()->nodes[2].light->intensity == 2.0f);  // nothing of the refused one
  std::error_code ec;
  fs::remove(script, ec);
}

TEST_CASE("cli scene: apply waits for Applied; save writes the source", "[cli][scene]") {
  SceneCli scene(/*json=*/true);
  REQUIRE(scene.run("scene open") == 0);
  REQUIRE(scene.run("scene set " + std::string(kNode3) + " Light.intensity 9") == 0);
  REQUIRE(scene.run("scene apply") == 0);
  CHECK(member(*scene.envelope().find("result"), "generation") == "1");
  REQUIRE(scene.run("scene save") == 0);
  const auto saved = atlantis::asset_system::scene::toParsedSceneSource(*scene.session.document());
  REQUIRE(saved.isOk());
  CHECK(readText(scene.source) == atlantis::asset_system::serializeSceneSource(saved.value()));
}

TEST_CASE("cli scene: swap-siblings submits one guarded transaction and reports its order event",
          "[cli][scene][sibling_order]") {
  namespace ac = atlantis::connection::authoring;
  SceneCli scene(true);
  REQUIRE(scene.run("scene open") == 0);
  const std::string second = "52052052-0002-4052-8052-000000000002";
  const auto status = scene.authoring->applyStatus().value();
  REQUIRE(status.currentDocumentRevision);
  const auto names = std::string(kNode1) + " " + second + " none down ";
  const auto command = "scene swap-siblings " + names + std::to_string(*status.currentDocumentRevision);
  REQUIRE(scene.run(command) == 0);
  CHECK(scene.cli.out.str().find("NodeOrderChanged") != std::string::npos);
  const auto rows = scene.authoring->listNodes().value();
  CHECK(atlantis::asset_system::toString(rows[0].node) == second);
  CHECK(atlantis::asset_system::toString(rows[1].node) == kNode1);
  CHECK(scene.run(command) != 0);
  CHECK(scene.cli.out.str().find(toString(ac::Error::SiblingOrderStaleRevision)) != std::string::npos);
  CHECK(scene.authoring->listNodes().value() == rows);
}

TEST_CASE("cli scene: guarded property and Transform files use one shared transaction", "[cli][scene]") {
  SceneCli scene(true);
  REQUIRE(scene.run("scene open") == 0);
  const auto revision = scene.authoring->applyStatus().value().currentDocumentRevision.value();
  auto script = scene.source;
  script += ".tx";
  bool transform = false;
  SECTION("same property") { transform = false; }
  SECTION("mixed Transform fields") { transform = true; }
  std::ofstream(script, std::ios::binary)
      << (transform ? "require-transform-revision " : "require-revision ") << revision << "\n"
      << "set " << kNode1 << " Transform.localScale 2 2 2\n"
      << "set " << kNode3 << (transform ? " Transform.localPosition 3 3 3\n" : " Transform.localScale 3 3 3\n");
  const auto line = "scene tx " + script.generic_string();
  const int success = scene.run(line);
  const auto result = scene.envelope();
  const int stale = scene.run(line);
  std::error_code ignored;
  fs::remove(script, ignored);
  CHECK(success == 0);
  CHECK(member(*result.find("result"), "committed") == "true");
  CHECK(scene.authoring->applyStatus().value().currentDocumentRevision == revision + 1);
  CHECK(stale != 0);
  CHECK(scene.cli.out.str().find("PropertyBatchStaleRevision") != std::string::npos);
}

TEST_CASE("cli scene: guarded duplicate uses an ordinary transaction file", "[cli][scene]") {
  SceneCli scene(true);
  REQUIRE(scene.run("scene open") == 0);
  const auto revision = scene.authoring->applyStatus().value().currentDocumentRevision.value();
  auto script = scene.source;
  script += ".tx";
  std::ofstream(script, std::ios::binary) << "require-duplicate-revision " << revision << "\n"
      << "create 52052052-0099-4052-8052-000000000099\n"
      << "name 52052052-0099-4052-8052-000000000099 \"Copy\"\n";
  const auto line = "scene tx " + script.generic_string();
  CHECK(scene.run(line) == 0);
  CHECK(member(*scene.envelope().find("result"), "committed") == "true");
  CHECK(scene.authoring->listNodes().value().back().name == "Copy");
  CHECK(scene.run(line) == 1);
  CHECK(scene.cli.out.str().find("DuplicateBatchStaleRevision") != std::string::npos);
  std::error_code ignored;
  fs::remove(script, ignored);
}

TEST_CASE("cli scene: guarded duplicate checks the entire ticket range", "[cli][scene]") {
  SceneCli scene(true);
  REQUIRE(scene.run("scene open") == 0);
  const auto revision = scene.authoring->applyStatus().value().currentDocumentRevision.value();
  const auto rows = scene.authoring->listNodes().value();
  using Mode = DuplicateReceiptFault::Mode;
  SECTION("overflow cannot hide a real refusal") {
    DuplicateReceiptFault fault(scene, Mode::Overflow);
    REQUIRE(runDuplicate(scene, revision - 1) != 0);
    const auto reply = scene.envelope();
    REQUIRE(reply.find("error"));
    CHECK(member(*reply.find("error"), "code") == "\"GuardedDuplicateBatchUnknown\"");
    CHECK(reply.find("result")->isNull());
    CHECK(scene.authoring->applyStatus().value().currentDocumentRevision == revision);
    CHECK(scene.authoring->listNodes().value() == rows);
  }
  SECTION("a range ending exactly at the maximum is valid") {
    DuplicateReceiptFault fault(scene, Mode::LastAtMax);
    REQUIRE(runDuplicate(scene, revision) == 0);
    CHECK(member(*scene.envelope().find("result"), "committed") == "true");
    CHECK(scene.authoring->applyStatus().value().currentDocumentRevision == revision + 1);
  }
}

TEST_CASE("cli scene: guarded duplicate reports its target on disconnect after submit", "[cli][scene]") {
  for (bool jsonOutput : {false, true}) {
    CAPTURE(jsonOutput);
    SceneCli scene(jsonOutput);
    REQUIRE(scene.run("scene open") == 0);
    const auto revision = scene.authoring->applyStatus().value().currentDocumentRevision.value();
    DuplicateReceiptFault fault(scene, DuplicateReceiptFault::Mode::Disconnect);
    REQUIRE(runDuplicate(scene, revision) == 3);
    CHECK(scene.authoring->applyStatus().value().currentDocumentRevision == revision + 1);
    CHECK(scene.authoring->listNodes().value().back().node == atlantis::asset_system::parseEntityGuid(kDuplicateTarget).value());
    if (jsonOutput) {
      const auto reply = scene.envelope();
      REQUIRE(reply.find("error"));
      const auto& error = *reply.find("error");
      CHECK(member(error, "code") == "\"ConnectionLost\"");
      CHECK(member(error, "category") == "\"connection\"");
      REQUIRE(error.find("subject"));
      CHECK(member(*error.find("subject"), "nodes") == "[\"" + std::string(kDuplicateTarget) + "\"]");
    }
    const auto message = jsonOutput ? scene.cli.out.str() : scene.cli.err.str();
    CHECK(message.find("outcome unknown") != std::string::npos);
    CHECK(message.find(kDuplicateTarget) != std::string::npos);
    CHECK(message.find("scene nodes") != std::string::npos);
    CHECK(message.find("confirm the prior request ended before retrying") != std::string::npos);
  }
}

TEST_CASE("cli scene: move-sibling rotates occupied slots and reports one move event",
          "[cli][scene][sibling_order]") {
  namespace ac = atlantis::connection::authoring;
  SceneCli scene(true);
  REQUIRE(scene.run("scene open") == 0);
  const auto initial = scene.authoring->listNodes().value();
  REQUIRE(initial.size() == 5);
  const auto revision = scene.authoring->applyStatus().value().currentDocumentRevision.value();
  const auto command = "scene move-sibling " + std::string(kNode1) + " " + std::string(kNode4) +
      " none after " + std::to_string(revision);
  REQUIRE(scene.run(command) == 0);
  CHECK(scene.cli.out.str().find("NodeMovedInSiblingOrder") != std::string::npos);
  const auto rows = scene.authoring->listNodes().value();
  CHECK(rows == std::vector<ac::NodeSummary>{initial[1], initial[3], initial[2], initial[0], initial[4]});
  CHECK(scene.run(command) != 0);
  CHECK(scene.cli.out.str().find(toString(ac::Error::SiblingOrderStaleRevision)) != std::string::npos);
  CHECK(scene.authoring->listNodes().value() == rows);
}

TEST_CASE("cli scene: usage, no document and no authoring session", "[cli][scene]") {
  SceneCli scene(/*json=*/true);
  CHECK(scene.run("scene") == 2);
  CHECK(scene.run("scene nodes") == 1);  // before open
  CHECK(member(*scene.envelope().find("error"), "code") == "\"NoDocument\"");
  CHECK(scene.run("scene set nonsense Light.intensity 1") == 2);

  SceneCli unserved(/*json=*/true, /*serve=*/false);
  CHECK(unserved.run("scene open") == 4);
  CHECK(member(*unserved.envelope().find("error"), "code") == "\"NoAuthoring\"");
}

// Plan 0065 M5 (Spec 0065 third Correction): while the Runtime is paused,
// `scene apply` does not wait -- it returns its pending outcome at once, as a
// write under pause does -- and its Applied{generation} is reported, once,
// after the command that lets the reload happen (the step).
TEST_CASE("cli scene: apply while paused is pending at once; Applied follows the step", "[cli][scene][pause]") {
  SceneCli scene;
  REQUIRE(scene.run("scene open") == 0);
  REQUIRE(scene.run("scene set " + std::string(kNode3) + " Light.intensity 9") == 0);
  REQUIRE(scene.run("runtime pause") == 0);
  CHECK(scene.run("scene apply") == 0);
  REQUIRE(scene.pendingApply);
  const std::string id = atlantis::connection::authoring::toString(*scene.pendingApply);
  CHECK(scene.cli.out.str().starts_with("pending apply " + id + ", revision "));
  CHECK(scene.cli.out.str().ends_with("(the Runtime is paused; it reloads at the next step)\n"));
  CHECK(scene.reloadRequested);  // accepted by the sink, waiting
  CHECK(scene.generation == 0);

  CHECK(scene.run("scene get " + std::string(kNode3) + " Light.intensity") == 0);
  CHECK(scene.cli.out.str() == "9\n");  // other commands run; nothing applied yet

  CHECK(scene.run("runtime step") == 0);
  CHECK(scene.generation == 1);
  CHECK(scene.cli.out.str().find("applied generation 1 (apply " + id) != std::string::npos);
  CHECK(scene.run("scene camera") == 0);
  CHECK(scene.cli.out.str().find("applied") == std::string::npos);  // reported once

  SceneCli machine(/*json=*/true);
  REQUIRE(machine.run("scene open") == 0);
  REQUIRE(machine.run("runtime pause") == 0);
  REQUIRE(machine.run("scene apply") == 0);
  const json::Value pending = machine.envelope();
  CHECK(member(pending, "command") == "\"scene apply\"");
  CHECK(member(*pending.find("result"), "outcome") == R"({"pending":true})");
  REQUIRE(machine.run("runtime step") == 0);
  const std::string lines = machine.cli.out.str();
  const auto second = lines.find('\n') + 1;
  REQUIRE(second < lines.size());
  const auto applied = json::parse(lines.substr(second));
  REQUIRE(applied.isOk());
  CHECK(member(applied.value(), "command") == "\"scene apply\"");
  CHECK(member(*applied.value().find("result"), "generation") == "1");
}

TEST_CASE("cli scene: names preserve JSON strings through argv repl and transaction lines", "[cli][scene][name]") {
  SceneCli scene(/*json=*/true);
  REQUIRE(scene.run("scene open") == 0);
  const auto runName = [&](const std::string& name) {
    scene.cli.out.str({});
    scene.cli.err.str({});
    const std::vector<std::string> argv{"scene", "name", std::string(kNode1), json::write(json::Value::string(name))};
    return scene.invocation->run(argv);
  };
  const std::string label = " 鍦烘櫙  \"quoted\" \\ end ";
  REQUIRE(runName(label) == 0);
  CHECK(scene.session.document()->nodes[0].name == label);
  const auto renamed = scene.envelope();
  const auto* outcome = renamed.find("result")->find("outcome");
  REQUIRE(outcome != nullptr);
  const auto* events = outcome->find("events");
  REQUIRE(events != nullptr);
  REQUIRE(events->asArray().size() == 1);
  const auto& first = events->asArray().front();
  CHECK(member(first, "kind") == "\"NodeNameChanged\"");
  CHECK(member(first, "name") == json::write(json::Value::string(label)));
  REQUIRE(scene.run("scene nodes") == 0);
  CHECK(scene.envelope().find("result")->find("nodes")->asArray()[0].find("name")->asString() == label);
  CHECK(runName(std::string(256, 'x')) == 1);
  CHECK(member(*scene.envelope().find("error"), "code") == "\"InvalidNodeName\"");
  CHECK(scene.session.document()->nodes[0].name == label);
  CHECK(scene.run("scene name " + std::string(kNode1) + " 42") == 2);
  CHECK(scene.session.document()->nodes[0].name == label);

  const std::string replLabel = "repl  exact   spaces \"quoted\"";
  std::istringstream input("scene name " + std::string(kNode1) + " " +
                           json::write(json::Value::string(replLabel)) + "\nquit\n");
  CHECK(scene.invocation->repl(input) == 0);
  CHECK(scene.session.document()->nodes[0].name == replLabel);

  const fs::path script = scene.source.parent_path() / (scene.source.filename().string() + ".tx");
  const std::string txLabel = "tx   exact spaces 鍦烘櫙";
  std::ofstream(script, std::ios::binary) << "name " << kNode1 << " " << json::write(json::Value::string(txLabel))
                                        << "\nscene name " << kNode3 << " \"\"\n";
  REQUIRE(scene.run("scene tx " + script.string()) == 0);
  CHECK(scene.session.document()->nodes[0].name == txLabel);
  CHECK(scene.session.document()->nodes[2].name.empty());
  std::ofstream(script, std::ios::binary | std::ios::trunc)
      << "name " << kNode1 << " \"would change\"\nname " << kNode3 << " "
      << json::write(json::Value::string(std::string(256, 'x'))) << "\n";
  CHECK(scene.run("scene tx " + script.string()) == 1);
  CHECK(scene.session.document()->nodes[0].name == txLabel);
  REQUIRE(scene.run("scene save") == 0);
  REQUIRE(scene.run("scene open") == 0);
  CHECK(scene.session.document()->nodes[0].name == txLabel);
  CHECK(runName("") == 0);
  CHECK(scene.session.document()->nodes[0].name.empty());
  std::error_code ec;
  fs::remove(script, ec);
}

TEST_CASE("cli scene: matched deferred replacement/failure preserves receipts and exit result", "[cli][scene][apply_outcomes]") {
  namespace a = atlantis::connection::authoring;
  SceneCli scene;
  REQUIRE(scene.run("scene open") == 0);
  REQUIRE(scene.run("runtime pause") == 0);
  REQUIRE(scene.run("scene apply") == 0);
  const auto first = *scene.pendingApply;
  const auto id = a::toString(first);
  CHECK(scene.run("scene apply-status " + id) == 0);
  CHECK(scene.cli.out.str().starts_with("Pending apply " + id));
  scene.refuseNextApply = true;
  CHECK(scene.run("scene apply") != 0);
  CHECK(scene.pendingApply == first);
  CHECK(scene.authoring->applyStatus(first).value().request->state == a::ApplyState::Pending);
  CHECK(scene.run("scene apply") != 0);  // B pending plus A's deferred Superseded, independently reported.
  const auto second = *scene.pendingApply;
  CHECK(first != second);
  CHECK(scene.cli.out.str().find("pending apply " + a::toString(second)) != std::string::npos);
  CHECK(scene.cli.err.str().find(id) != std::string::npos);
  CHECK(scene.run("scene apply-status " + id) != 0);
  CHECK(scene.cli.err.str().find("Superseded") != std::string::npos);
  scene.reloadError = a::ReloadError::ScenePreparationFailed;
  CHECK(scene.run("runtime step") != 0);
  CHECK(scene.generation == 0);
  CHECK(scene.cli.err.str().find(a::toString(second)) != std::string::npos);
  CHECK(scene.cli.err.str().find("ScenePreparationFailed") != std::string::npos);
  CHECK(scene.run("scene apply-status " + a::toString(second)) != 0);
  CHECK(scene.cli.err.str().find("Failed") != std::string::npos);
}

TEST_CASE("cli scene: transport loss while stepping preserves deferred apply identity", "[cli][scene][apply_outcomes]") {
  SceneCli scene(true);
  REQUIRE(scene.run("scene open") == 0);
  REQUIRE(scene.run("runtime pause") == 0);
  REQUIRE(scene.run("scene apply") == 0);
  const std::string id = atlantis::connection::authoring::toString(*scene.pendingApply);
  scene.disconnected = true;
  CHECK(scene.run("runtime step") == 3);
  const auto envelope = scene.envelope();
  const auto* error = envelope.find("error");
  REQUIRE(error);
  CHECK(json::write(*error).find(id) != std::string::npos);
  CHECK(json::write(*error).find("completion unknown") != std::string::npos);
}

TEST_CASE("cli scene: REPL exit includes deferred apply failures and supersessions", "[cli][scene][apply_outcomes]") {
  namespace a = atlantis::connection::authoring;
  SceneCli scene;
  std::string lastCommand;
  std::string expected;
  SECTION("reload failed") {
    scene.reloadError = a::ReloadError::ScenePreparationFailed;
    lastCommand = "runtime step";
    expected = "ScenePreparationFailed";
  }
  SECTION("request superseded") {
    lastCommand = "scene apply";
    expected = "Superseded";
  }
  std::istringstream input("scene open\nruntime pause\nscene apply\n" + lastCommand + "\nworld list\nquit\n");
  CHECK(scene.invocation->repl(input) == atlantis::cli::exitCode(atlantis::cli::ErrorCategory::Runtime));
  CHECK(scene.cli.err.str().find(expected) != std::string::npos);
}

TEST_CASE("cli scene: disconnect during replacement lookup reports both receipts as unknown",
          "[cli][scene][apply_outcomes]") {
  namespace a = atlantis::connection::authoring;
  SceneCli scene(true);
  REQUIRE(scene.run("scene open") == 0);
  REQUIRE(scene.run("runtime pause") == 0);
  REQUIRE(scene.run("scene apply") == 0);
  const auto old = *scene.pendingApply;
  scene.disconnectOnReplacement = true;
  scene.cli.out.str({});
  std::istringstream input("scene apply\nquit\n");
  CHECK(scene.invocation->repl(input) == atlantis::cli::exitCode(atlantis::cli::ErrorCategory::Connection));
  REQUIRE(scene.pendingApply);
  const auto envelope = scene.envelope();
  const auto* error = envelope.find("error");
  REQUIRE(error);
  const auto* subject = error->find("subject");
  REQUIRE(subject);
  CHECK(member(*error, "code") == "\"ConnectionLost\"");
  CHECK(member(*subject, "id") == json::write(json::Value::string(a::toString(*scene.pendingApply))));
  const auto* deferred = subject->find("deferredApply");
  REQUIRE(deferred);
  CHECK(member(*deferred, "id") == json::write(json::Value::string(a::toString(old))));
  const auto* message = error->find("message");
  REQUIRE(message);
  CHECK(message->asString().find(a::toString(old) + " completion unknown") != std::string::npos);
  CHECK(message->asString().find(a::toString(*scene.pendingApply) + " completion unknown") != std::string::npos);
}

TEST_CASE("cli scene: timing out preserves the receipt without retrying or failing the request",
          "[cli][scene][apply_outcomes]") {
  SceneCli scene(true, true, std::chrono::milliseconds(2));
  REQUIRE(scene.run("scene open") == 0);
  scene.holdReload = true;
  CHECK(scene.run("scene apply") != 0);
  REQUIRE(scene.pendingApply);
  const auto id = *scene.pendingApply;
  const auto errorEnvelope = scene.envelope();
  const auto* error = errorEnvelope.find("error");
  REQUIRE(error);
  CHECK(member(*error, "code") == "\"OutcomeTimeout\"");
  CHECK(json::write(*error).find(atlantis::connection::authoring::toString(id)) != std::string::npos);
  CHECK(json::write(*error).find("completion unknown") != std::string::npos);
  CHECK(scene.authoring->applyStatus(id).value().request->state ==
        atlantis::connection::authoring::ApplyState::Pending);
}

TEST_CASE("scene recovery uses explicit guards and does not auto-open an old host", "[cli][scene][recovery]") {
  SceneCli scene(true);
  CHECK(scene.run("scene recovery-status") == 1);
  CHECK_FALSE(scene.authoring->document());
  CHECK(scene.run("scene restore-recovery " + std::string(kNode1) + " " + std::string(kNode3) +
                  " 18446744073709551616") == 2);
  CHECK_FALSE(scene.authoring->document());
  REQUIRE(scene.run("scene open") == 0);
  const auto original = scene.authoring->documentState().value();
  REQUIRE(original.has_value());
  CHECK(scene.run("scene discard-recovery " + std::string(kNode1) + " " +
                  atlantis::asset_system::toString(original->token.documentId) + " 1") == 1);
  CHECK(scene.authoring->documentState().value() == original);
}
