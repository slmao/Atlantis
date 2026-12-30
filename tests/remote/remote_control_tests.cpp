#include "remote_fixture.h"
#include "codec.h"

#include <atlantis/connection/runtime_control.h>

#include <catch2/catch_test_macros.hpp>

#include <cstdint>
#include <deque>
#include <optional>
#include <string>
#include <utility>
#include <vector>

// Plan 0055 M3 (Spec 0055 R3; ADR-0106 D3): RuntimeControl over the wire --
// status, pause/resume, diagnostics, and a step that the server parks until
// its frame completes it. A fake control stands in for the Runtime: each of
// the client's waits runs one "frame" (the fake's) and one server poll.

namespace {

namespace connection = atlantis::connection;
using atlantis::remote::test::cookAndDecodeScene;
using atlantis::remote::test::kSceneSource;
using atlantis::remote::test::ServedWorld;
using StepResult = atlantis::Result<connection::FrameReport, connection::ControlError>;

class FakeControl final : public connection::RuntimeControl {
 public:
  bool renderDocAttached = false;
  bool supportsGiDebugView = false;
  connection::GiState giStateValue{true, 4u, 3u, 1u, 0u, 0x1Fu, 19519232ULL, 31327488ULL, 128u, 101914u, 40492u,
                                   128u, 128u, 512u, 32768u, 0u};
  struct PendingRenderDoc {
    connection::RenderDocCaptureRequest request;
    std::function<void(connection::RenderDocCaptureResult)> done;
  };
  std::optional<PendingRenderDoc> pendingRenderDoc;
  std::vector<connection::RenderDocCaptureRequest> renderDocRequests;

  connection::RuntimeStatus status() override {
    connection::RuntimeStatus s{paused_, frame_, {}};
    s.renderDocAttached = renderDocAttached;
    s.supportsGiDebugView = supportsGiDebugView;
    return s;
  }
  connection::GiStateResult giState() override {
    if (!supportsGiDebugView) return RuntimeControl::giState();
    return connection::GiStateResult::Ok(giStateValue);
  }
  connection::GiStateResult setGiView(const connection::SetGiViewRequest& req) override {
    if (!supportsGiDebugView) return RuntimeControl::setGiView(req);
    if (req.debugView.has_value() && *req.debugView > 10u) {
      return connection::GiStateResult::Err(connection::GiControlError::InvalidRequest);
    }
    if (req.qualityTier.has_value() && (*req.qualityTier < 1u || *req.qualityTier > 4u)) {
      return connection::GiStateResult::Err(connection::GiControlError::InvalidRequest);
    }
    if (req.debugView.has_value()) giStateValue.debugView = *req.debugView;
    if (req.qualityTier.has_value()) giStateValue.qualityTier = *req.qualityTier;
    return connection::GiStateResult::Ok(giStateValue);
  }
  void captureRenderDoc(connection::RenderDocCaptureRequest request,
                        std::function<void(connection::RenderDocCaptureResult)> done) override {
    renderDocRequests.push_back(request);
    if (!renderDocAttached) {
      done(connection::RenderDocCaptureResult::Err(connection::RenderDocCaptureError::NotAttached));
      return;
    }
    if (pendingRenderDoc.has_value()) {
      done(connection::RenderDocCaptureResult::Err(connection::RenderDocCaptureError::Busy));
      return;
    }
    pendingRenderDoc = PendingRenderDoc{std::move(request), std::move(done)};
  }
  void pause() override { paused_ = true; }
  void resume() override { paused_ = false; }
  void step(connection::StepRequest request, std::function<void(StepResult)> done) override {
    if (request.frames == 0) {
      done(StepResult::Err(connection::ControlError::InvalidRequest));
      return;
    }
    stepRequests.push_back(request);
    steps_.push_back({std::move(request), std::move(done), 0});
  }
  std::vector<connection::StepRequest> stepRequests;  // Plan 0066: as the server handed them over
  connection::DiagnosticBatch diagnostics(std::uint64_t after, std::size_t max) override {
    connection::DiagnosticBatch batch{{}, 3, 7};
    for (std::uint64_t s = after + 1; s <= 3 && batch.entries.size() < max; ++s) {
      batch.entries.push_back({s, connection::DiagnosticSeverity::Error, "message " + std::to_string(s)});
    }
    return batch;
  }

  // Spec 0064 / ADR-0128 (Plan 0064 M2): the camera last set, and the answer
  // raycast() gives (NoGeometry unless a test scripts a hit or a miss).
  void setViewportCamera(std::optional<connection::ViewportCamera> camera) override {
    viewportCamera = std::move(camera);
    ++viewportCameraCalls;
  }
  connection::ViewportNavigationResult viewportNavigation(
      std::span<const atlantis::asset_system::EntityGuid> targets) override {
    if (!navigation) return RuntimeControl::viewportNavigation(targets);
    auto result = *navigation;
    for (const auto& target : targets) result.bounds.push_back(
        {target, connection::ViewportBoundsKind::Origin, {1, 2, 3}, {1, 2, 3}});
    return connection::ViewportNavigationResult::Ok(std::move(result));
  }
  // Plan 0066 (Spec 0066 R2): the Viewport overlay last set (for a transport's fake, the union), and how often.
  atlantis::Result<std::monostate, connection::ControlError> setViewportOverlay(
      std::optional<connection::ViewportOverlay> overlay) override {
    viewportOverlay = std::move(overlay);
    ++viewportOverlayCalls;
    return atlantis::Result<std::monostate, connection::ControlError>::Ok(std::monostate{});
  }
  atlantis::Result<std::optional<connection::RayHit>, connection::ControlError> raycast(
      const connection::Ray& ray) override {
    lastRay = ray;
    if (!rayAnswer.has_value()) {
      return atlantis::Result<std::optional<connection::RayHit>, connection::ControlError>::Err(
          connection::ControlError::NoGeometry);
    }
    return atlantis::Result<std::optional<connection::RayHit>, connection::ControlError>::Ok(*rayAnswer);
  }
  bool hostedVisibility = false;
  connection::ViewportStamp policyStamp{4, 0};
  std::optional<connection::ViewportPolicy> policy;
  bool presented = true;
  connection::ViewportVisibilityResult viewportVisibility() override {
    if (!hostedVisibility) return RuntimeControl::viewportVisibility();
    return connection::ViewportVisibilityResult::Ok(
        {policyStamp, presented, policy ? connection::ViewportOwner::Caller : connection::ViewportOwner::None, policy});
  }
  connection::ViewportVisibilityResult setViewportVisibility(connection::ViewportStamp stamp,
      std::optional<connection::ViewportPolicy> replacement) override {
    using E = connection::ViewportVisibilityError;
    if (stamp.sceneGeneration != policyStamp.sceneGeneration) return connection::ViewportVisibilityResult::Err({E::StaleGeneration});
    if (stamp.revision != policyStamp.revision) return connection::ViewportVisibilityResult::Err({E::StaleRevision});
    policy = std::move(replacement);
    ++policyStamp.revision;
    presented = false;
    return viewportVisibility();
  }
  connection::ViewportPickResult pickViewport(connection::ViewportStamp stamp,
      connection::ViewportPickKind, std::span<const connection::Ray>) override {
    using E = connection::ViewportVisibilityError;
    if (stamp != policyStamp) return connection::ViewportPickResult::Err({E::StaleRevision});
    if (!presented) return connection::ViewportPickResult::Err({E::NotPresented});
    return connection::ViewportPickResult::Ok({stamp, std::optional<connection::RayHit>{}});
  }
  connection::ViewportRectangleResult pickViewportRectangle(
      const connection::ViewportRectangleRequest& request) override {
    using R = connection::ViewportRectangleResult;
    using E = connection::ViewportVisibilityError;
    if (request.stamp.sceneGeneration != policyStamp.sceneGeneration) return R::Err({E::StaleGeneration});
    if (request.stamp.revision != policyStamp.revision) return R::Err({E::StaleRevision});
    if (!presented) return R::Err({E::NotPresented});
    return R::Ok({request, {}});
  }
  std::optional<connection::ViewportCamera> viewportCamera;
  std::optional<connection::ViewportNavigation> navigation;
  int viewportCameraCalls = 0;
  std::optional<connection::ViewportOverlay> viewportOverlay;
  int viewportOverlayCalls = 0;
  std::optional<connection::Ray> lastRay;
  std::optional<std::optional<connection::RayHit>> rayAnswer;

  void runFrame() {
    ++frame_;
    if (pendingRenderDoc.has_value()) {
      auto pending = std::move(*pendingRenderDoc);
      pendingRenderDoc.reset();
      const std::string prefix = pending.request.outputPathPrefix.value_or("C:/temp/capture");
      pending.done(connection::RenderDocCaptureResult::Ok(
          connection::RenderDocCaptureReport{prefix + "_frame" + std::to_string(frame_) + ".rdc", frame_, 2}));
    }
    if (steps_.empty()) return;
    Pending& current = steps_.front();
    if (++current.ran < current.request.frames) return;
    connection::FrameReport report;
    report.frame = frame_;
    report.applied = true;
    report.data.pointLights.push_back({{-39.615f, 3.255f, -5.032f}, {1.0f, 0.8f, 0.55f}, 24.0f, 6.0f});
    report.data.view[0] = 1.0f;
    report.data.drawItemCount = 42;
    report.data.exposureCompensationEv = -1.25f;
    if (current.request.imagePath) report.image = connection::CapturedImage{*current.request.imagePath, 640, 480};
    auto done = std::move(current.done);
    steps_.pop_front();
    done(StepResult::Ok(std::move(report)));
  }

 private:
  struct Pending {
    connection::StepRequest request;
    std::function<void(StepResult)> done;
    std::uint32_t ran = 0;
  };
  bool paused_ = false;
  std::uint64_t frame_ = 0;
  std::deque<Pending> steps_;
};

}  // namespace

TEST_CASE("remote control: viewport navigation preserves target order and legacy controls", "[remote][control][camera]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  FakeControl control;
  ServedWorld world(scene, {}, &control);
  const auto session = world.attach();
  auto& remote = session->control();
  using Error = connection::ViewportNavigationError;
  REQUIRE(remote.viewportNavigation({}).error().code == Error::Unsupported);
  CHECK_FALSE(session->failure().has_value());
  const auto first = atlantis::asset_system::parseEntityGuid("01090109-0001-4109-8109-000000000002").value();
  const auto second = atlantis::asset_system::parseEntityGuid("01090109-0001-4109-8109-000000000001").value();
  connection::ViewportCamera camera{{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 10, 1}, 1.0f, 0.25f, 100.0f};
  control.navigation = connection::ViewportNavigation{7, camera, {}};
  remote.pause();
  remote.setViewportCamera(camera);
  const std::array targets{first, second};
  const auto result = remote.viewportNavigation(targets);
  REQUIRE(result.isOk());
  CHECK(result.value().sceneGeneration == 7);
  CHECK(result.value().sceneCamera == camera);
  REQUIRE(result.value().bounds.size() == 2);
  CHECK(result.value().bounds[0].entity == first);
  CHECK(result.value().bounds[1].entity == second);
  CHECK(remote.viewportNavigation(std::array{first, first}).error().code == Error::InvalidRequest);
  CHECK(remote.status().paused);
  CHECK(control.viewportCameraCalls == 1);
}

TEST_CASE("remote control: status, pause, resume and diagnostics cross the wire", "[remote][control]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  FakeControl control;
  ServedWorld world(scene, {}, &control);
  const auto session = world.attach();
  connection::RuntimeControl& remote = session->control();
  CHECK_FALSE(remote.status().paused);
  remote.pause();
  CHECK(remote.status().paused);
  remote.resume();
  CHECK_FALSE(remote.status().paused);

  const connection::DiagnosticBatch batch = remote.diagnostics(1, 10);
  CHECK(batch.latest == 3);
  CHECK(batch.dropped == 7);
  CHECK(batch.entries == std::vector<connection::Diagnostic>{{2, connection::DiagnosticSeverity::Error, "message 2"},
                                                              {3, connection::DiagnosticSeverity::Error, "message 3"}});
  CHECK_FALSE(session->failure().has_value());
}

TEST_CASE("remote control: a step is parked until its frames complete, and its report arrives whole",
          "[remote][control]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  FakeControl control;
  ServedWorld world(scene, {}, &control);
  atlantis::remote::RemoteOptions options;
  options.whileWaiting = [&] {
    control.runFrame();
    world.server->poll();
  };
  auto connected = atlantis::remote::connectRemote(world.server->session(), options);
  REQUIRE(connected.isOk());
  const auto& session = connected.value();
  const std::uint64_t before = session->control().status().frame;

  std::optional<StepResult> result;
  session->control().step(connection::StepRequest{3, std::string("out.png")}, [&](StepResult r) { result = std::move(r); });
  REQUIRE(result.has_value());  // the remote step returns once done
  REQUIRE(result->isOk());
  const connection::FrameReport& report = result->value();
  CHECK(report.frame >= before + 3);
  CHECK(report.applied);
  REQUIRE(report.data.pointLights.size() == 1);
  CHECK(report.data.pointLights[0] ==
        connection::FramePointLight{{-39.615f, 3.255f, -5.032f}, {1.0f, 0.8f, 0.55f}, 24.0f, 6.0f});
  CHECK(report.data.view[0] == 1.0f);
  CHECK(report.data.drawItemCount == 42);
  CHECK(report.data.exposureCompensationEv == -1.25f);
  CHECK(report.image == connection::CapturedImage{"out.png", 640, 480});

  std::optional<StepResult> refused;
  session->control().step(connection::StepRequest{0, std::nullopt}, [&](StepResult r) { refused = std::move(r); });
  REQUIRE(refused.has_value());
  CHECK(refused->error() == connection::ControlError::InvalidRequest);
}

TEST_CASE("remote frame data distinguishes omitted exposure, zero and malformed exposure", "[remote][control]") {
  namespace codec = atlantis::remote::codec;
  namespace json = atlantis::connection::json;
  connection::FrameData frame;
  auto legacy = codec::encode(frame);
  REQUIRE(codec::decodeFrameData(legacy));
  CHECK_FALSE(codec::decodeFrameData(legacy)->exposureCompensationEv);
  frame.exposureCompensationEv = 0.0f;
  auto known = codec::decodeFrameData(codec::encode(frame));
  REQUIRE(known);
  CHECK(known->exposureCompensationEv == 0.0f);
  for (const auto value : {"null", "\"nan\"", "\"inf\"", "\"0\"", "1e40"}) {
    auto invalid = codec::encode(frame);
    invalid.set("exposureCompensationEv", json::parse(value).value());
    CHECK_FALSE(codec::decodeFrameData(invalid));
  }
}

TEST_CASE("remote control: without a control, control.* is refused", "[remote][control]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  ServedWorld world(scene);
  const auto session = world.attach();
  (void)session->control().status();
  CHECK(session->failure() == atlantis::remote::RemoteError::ProtocolError);
}

// Spec 0064 / ADR-0128 D1-D3 (Plan 0064 M3; J2): the camera and the ray-cast
// cross the wire; the camera is cleared when the client that set it goes.
TEST_CASE("remote control: the viewport camera and the ray-cast cross the wire", "[remote][control][camera]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  FakeControl control;
  ServedWorld world(scene, {}, &control);
  auto session = world.attach();
  connection::RuntimeControl& remote = session->control();

  connection::ViewportCamera camera;
  for (std::size_t i = 0; i < 16; ++i) camera.worldMatrix[i] = i % 5 == 0 ? 1.0f : 0.0f;
  camera.worldMatrix[14] = 10.0f;
  camera.fovYRadians = 1.0472f;
  camera.nearZ = 0.1f;
  camera.farZ = 100.0f;
  remote.setViewportCamera(camera);
  (void)remote.status();  // a round trip: the server has handled the set
  REQUIRE(control.viewportCamera.has_value());
  CHECK(*control.viewportCamera == camera);
  remote.setViewportCamera(std::nullopt);
  (void)remote.status();
  CHECK_FALSE(control.viewportCamera.has_value());

  const connection::Ray ray{{0.0f, 1.0f, 5.0f}, {0.0f, 0.0f, -1.0f}};
  auto refused = remote.raycast(ray);  // the fake keeps no geometry until told
  REQUIRE(refused.isErr());
  CHECK(refused.error() == connection::ControlError::NoGeometry);
  CHECK(control.lastRay == ray);
  const auto entity = atlantis::asset_system::parseEntityGuid("52052052-0001-4052-8052-000000000001").value();
  control.rayAnswer = std::optional<connection::RayHit>{connection::RayHit{entity, 4.5f}};
  auto hit = remote.raycast(ray);
  REQUIRE(hit.isOk());
  REQUIRE(hit.value().has_value());
  CHECK(*hit.value() == connection::RayHit{entity, 4.5f});
  control.rayAnswer = std::optional<connection::RayHit>{};
  auto miss = remote.raycast(ray);
  REQUIRE(miss.isOk());
  CHECK_FALSE(miss.value().has_value());

  // The setter goes away: its camera goes with it.
  remote.setViewportCamera(camera);
  (void)remote.status();
  REQUIRE(control.viewportCamera.has_value());
  session.reset();
  for (int i = 0; i < 20 && control.viewportCamera.has_value(); ++i) world.server->poll();
  CHECK_FALSE(control.viewportCamera.has_value());
  CHECK(world.server->clientCount() == 0);
}

// Plan 0066 P2 (Spec 0066 R2, R5; ADR-0132 D2; J2, J3): one overlay per client, replaced by its next; the host is
// handed their union on every change and on a client's disconnect; null clears; a refused overlay changes nothing;
// a capture is handed no overlay unless withOverlay, and then only the requester's own.
TEST_CASE("remote control: per-client Viewport overlays, their union, and a capture's own overlay",
          "[remote][control][overlay]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  FakeControl control;
  ServedWorld world(scene, {}, &control);
  atlantis::remote::RemoteOptions options;
  options.whileWaiting = [&] {
    control.runFrame();
    world.server->poll();
  };
  auto a = atlantis::remote::connectRemote(world.server->session(), options);
  auto b = atlantis::remote::connectRemote(world.server->session(), options);
  REQUIRE(a.isOk());
  REQUIRE(b.isOk());
  connection::RuntimeControl& ca = a.value()->control();
  connection::RuntimeControl& cb = b.value()->control();
  const auto guid = [](std::string_view text) { return atlantis::asset_system::parseEntityGuid(text).value(); };
  const auto e1 = guid("52052052-0001-4052-8052-000000000001");
  const auto e2 = guid("52052052-0002-4052-8052-000000000002");
  const auto e3 = guid("52052052-0003-4052-8052-000000000003");

  connection::ViewportOverlay own;
  own.selection = {e1};
  connection::OverlayGroup group;
  group.segments.push_back({{0, 0, 0}, {1, 0, 0}, {1, 0.5f, 0, 1}, connection::OverlayDepth::OnTop, 2.0f});
  own.groups.push_back(group);
  REQUIRE(ca.setViewportOverlay(own).isOk());
  REQUIRE(control.viewportOverlay.has_value());
  CHECK(*control.viewportOverlay == own);

  connection::ViewportOverlay theirs;
  theirs.selection = {e2};
  REQUIRE(cb.setViewportOverlay(theirs).isOk());
  CHECK(control.viewportOverlay->selection == std::vector{e1, e2});
  CHECK(control.viewportOverlay->groups == own.groups);
  theirs.selection = {e3};
  REQUIRE(cb.setViewportOverlay(theirs).isOk());  // replaced, not added to
  CHECK(control.viewportOverlay->selection == std::vector{e1, e3});
  const int calls = control.viewportOverlayCalls;

  // Refused: over a limit, or not well formed -- nothing changes.
  connection::ViewportOverlay tooMany;
  tooMany.groups.resize(connection::kMaxOverlayGroups + 1);
  auto refused = cb.setViewportOverlay(tooMany);
  REQUIRE(refused.isErr());
  CHECK(refused.error() == connection::ControlError::InvalidRequest);
  connection::ViewportOverlay zeroWidth = own;
  zeroWidth.groups[0].segments[0].widthPixels = 0.0f;
  CHECK(cb.setViewportOverlay(zeroWidth).isErr());
  CHECK(control.viewportOverlayCalls == calls);
  CHECK(control.viewportOverlay->selection == std::vector{e1, e3});
  CHECK_FALSE(b.value()->failure().has_value());

  // Captures: none without withOverlay (even one the client fills in: it never crosses the wire), else its own.
  const auto step = [&](connection::RuntimeControl& c, connection::StepRequest request) {
    std::optional<StepResult> result;
    c.step(std::move(request), [&](StepResult r) { result = std::move(r); });
    REQUIRE(result.has_value());
    CHECK(result->isOk());
    REQUIRE_FALSE(control.stepRequests.empty());
    return control.stepRequests.back();
  };
  connection::StepRequest plain{1, std::string("b.png")};
  plain.captureOverlay = own;
  CHECK_FALSE(step(cb, plain).captureOverlay.has_value());
  connection::StepRequest withOverlay{1, std::string("b.png")};
  withOverlay.withOverlay = true;
  const connection::StepRequest handed = step(cb, withOverlay);
  CHECK(handed.withOverlay);
  CHECK(handed.captureOverlay == std::optional<connection::ViewportOverlay>{theirs});
  CHECK(step(ca, withOverlay).captureOverlay == std::optional<connection::ViewportOverlay>{own});

  // null clears this client's; the union is the other's alone. A client with none gets none for its capture.
  REQUIRE(ca.setViewportOverlay(std::nullopt).isOk());
  CHECK(control.viewportOverlay == std::optional<connection::ViewportOverlay>{theirs});
  CHECK_FALSE(step(ca, withOverlay).captureOverlay.has_value());
  const int afterClear = control.viewportOverlayCalls;
  REQUIRE(ca.setViewportOverlay(std::nullopt).isOk());  // nothing to clear: the host is not called
  CHECK(control.viewportOverlayCalls == afterClear);

  // The other client goes: its overlay goes with it.
  b.value().reset();
  for (int i = 0; i < 20 && control.viewportOverlay.has_value(); ++i) world.server->poll();
  CHECK_FALSE(control.viewportOverlay.has_value());
  CHECK(world.server->clientCount() == 1);
}


TEST_CASE("hosted viewport uses exclusive stamped policy across two clients", "[remote][visibility]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  FakeControl control;
  ServedWorld world(scene, {}, &control);
  auto editor = world.attach();
  const auto observer = world.attach();
  using E = connection::ViewportVisibilityError;
  using O = connection::ViewportOwner;
  REQUIRE(editor->control().viewportVisibility().error().code == E::Unsupported);
  CHECK_FALSE(editor->failure().has_value());
  const std::array<float, 16> matrix{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  connection::ViewportRectangleRequest box{control.policyStamp, {matrix, 1, 0.125f, 16}, 160, 90, {10, 12, 50, 40}};
  CHECK(editor->control().pickViewportRectangle(box).error().code == E::Unsupported);
  CHECK_FALSE(editor->failure().has_value());
  control.hostedVisibility = true;
  const auto entity = atlantis::asset_system::parseEntityGuid("01360136-0136-4136-8136-013600000001").value();
  const connection::ViewportPolicy policy{{entity}, {entity}, {}};
  const auto initial = editor->control().viewportVisibility();
  REQUIRE(initial.isOk());
  const auto active = editor->control().setViewportVisibility(initial.value().stamp, policy);
  REQUIRE(active.isOk());
  CHECK(active.value().owner == O::Caller);
  CHECK(active.value().policy == policy);
  const auto peer = observer->control().viewportVisibility();
  REQUIRE(peer.isOk());
  CHECK(peer.value().owner == O::Other);
  CHECK_FALSE(peer.value().policy);
  CHECK(observer->control().setViewportVisibility(peer.value().stamp, std::nullopt).error().code == E::NotOwner);
  const std::array rays{connection::Ray{}};
  CHECK(observer->control().pickViewport(peer.value().stamp, connection::ViewportPickKind::Selection, rays).error().code == E::NotOwner);
  CHECK(editor->control().pickViewport(active.value().stamp, connection::ViewportPickKind::Selection, rays).error().code == E::NotPresented);
  box.stamp = active.value().stamp;
  CHECK(observer->control().pickViewportRectangle(box).error().code == E::NotOwner);
  CHECK(editor->control().pickViewportRectangle(box).error().code == E::NotPresented);
  control.presented = true;
  const auto empty = editor->control().pickViewportRectangle(box);
  REQUIRE(empty.isOk());
  CHECK(empty.value().basis == box);
  CHECK(empty.value().nodes.empty());
  auto staleBox = box;
  --staleBox.stamp.revision;
  CHECK(editor->control().pickViewportRectangle(staleBox).error().code == E::StaleRevision);
  --staleBox.stamp.sceneGeneration;
  CHECK(editor->control().pickViewportRectangle(staleBox).error().code == E::StaleGeneration);
  CHECK(editor->control().pickViewport(active.value().stamp, connection::ViewportPickKind::Selection, rays).isOk());
  CHECK(editor->control().setViewportVisibility(initial.value().stamp, std::nullopt).error().code == E::StaleRevision);
  CHECK(control.policy == policy);
  const auto restored = editor->control().setViewportVisibility(active.value().stamp, std::nullopt);
  REQUIRE(restored.isOk());
  CHECK(restored.value().owner == O::None);
  REQUIRE(observer->control().setViewportVisibility(restored.value().stamp, policy).isOk());
  CHECK(editor->control().viewportVisibility().value().owner == O::Other);
}

TEST_CASE("viewport visibility wire bounds and presented stamps are exact", "[remote][visibility]") {
  namespace codec = atlantis::remote::codec;
  namespace json = atlantis::connection::json;
  using E = connection::ViewportVisibilityError;
  connection::ViewportPolicy policy{};
  for (std::size_t i = 1; i <= connection::kViewportVisibilityEntries; ++i) {
    atlantis::asset_system::EntityGuid id;
    id.bytes[14] = static_cast<std::byte>(i >> 8);
    id.bytes[15] = static_cast<std::byte>(i & 255);
    policy.hidden.push_back(id);
  }
  CHECK_FALSE(connection::validateViewportPolicy(policy));
  E refusal{};
  CHECK(codec::decodeViewportPolicy(codec::encode(policy), refusal) == policy);
  policy.locked.push_back(policy.hidden.back());
  CHECK_FALSE(codec::decodeViewportPolicy(codec::encode(policy), refusal));
  CHECK(refusal == E::TooLarge);
  policy.locked.clear();
  policy.hidden.erase(policy.hidden.begin() + 1, policy.hidden.end());
  policy.isolated.emplace();
  CHECK_FALSE(codec::decodeViewportPolicy(codec::encode(policy), refusal));
  CHECK(refusal == E::InvalidRequest);
  const connection::ViewportStamp stamp{5, 8};
  const std::array rays{connection::Ray{}};
  const auto miss = codec::encode(connection::ViewportPick{stamp, std::optional<connection::RayHit>{}});
  CHECK(codec::decodeViewportPick(miss, stamp, connection::ViewportPickKind::Selection, rays));
  CHECK_FALSE(codec::decodeViewportPick(miss, {5, 7}, connection::ViewportPickKind::Selection, rays));
  const auto malformed = json::parse(R"({"sceneGeneration":5,"revision":8,"hit":{"entity":"01360136-0136-4136-8136-013600000001","distance":-1}})");
  REQUIRE(malformed.isOk());
  CHECK_FALSE(codec::decodeViewportPick(malformed.value(), stamp, connection::ViewportPickKind::Selection, rays));
}

TEST_CASE("RenderDoc capture status, immediate refusal, and parked single-frame settlement", "[remote][renderdoc]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  FakeControl control;
  ServedWorld world(scene, {}, &control);
  atlantis::remote::RemoteOptions options;
  options.whileWaiting = [&] {
    control.runFrame();
    world.server->poll();
  };
  auto connected = atlantis::remote::connectRemote(world.server->session(), options);
  REQUIRE(connected.isOk());
  const auto& session = connected.value();

  // Unattached Runtime advertises renderDocAttached == false and immediately refuses with NotAttached.
  CHECK_FALSE(session->control().status().renderDocAttached);
  std::optional<connection::RenderDocCaptureResult> refused;
  session->control().captureRenderDoc({}, [&](connection::RenderDocCaptureResult r) { refused = std::move(r); });
  REQUIRE(refused.has_value());
  REQUIRE(refused->isErr());
  CHECK(refused->error() == connection::RenderDocCaptureError::NotAttached);
  CHECK_FALSE(session->failure().has_value());

  // Attached Runtime advertises renderDocAttached == true and parks until the captured frame completes.
  control.renderDocAttached = true;
  CHECK(session->control().status().renderDocAttached);
  const connection::RenderDocCaptureRequest req{
      std::string("C:/temp/bistro_shot"), std::string("Bistro Deferred"), false};
  std::optional<connection::RenderDocCaptureResult> captured;
  session->control().captureRenderDoc(req, [&](connection::RenderDocCaptureResult r) { captured = std::move(r); });
  REQUIRE(captured.has_value());
  REQUIRE(captured->isOk());
  CHECK(captured->value().path.starts_with("C:/temp/bistro_shot_frame"));
  CHECK(captured->value().path.ends_with(".rdc"));
  CHECK(captured->value().frame >= 1);
  CHECK(captured->value().sceneGeneration == 2);
  REQUIRE_FALSE(control.renderDocRequests.empty());
  CHECK(control.renderDocRequests.back() == req);
  CHECK_FALSE(session->failure().has_value());
}

TEST_CASE("Spec 0358 remote GI debug view & telemetry control crosses the wire cleanly", "[remote][control][gi]") {
  const auto scene = cookAndDecodeScene(kSceneSource);
  FakeControl control;
  ServedWorld world(scene, {}, &control);
  const auto session = world.attach();
  auto& remote = session->control();

  // Disabled host advertises supportsGiDebugView == false and returns Unsupported.
  CHECK_FALSE(remote.status().supportsGiDebugView);
  CHECK(remote.giState().error() == connection::GiControlError::Unsupported);
  CHECK(remote.setGiView({5u, std::nullopt}).error() == connection::GiControlError::Unsupported);
  CHECK_FALSE(session->failure().has_value());

  // Enabled host advertises supportsGiDebugView == true, reads GiState, applies debugView + qualityTier, rejects bad inputs.
  control.supportsGiDebugView = true;
  CHECK(remote.status().supportsGiDebugView);
  const auto s0 = remote.giState();
  REQUIRE(s0.isOk());
  CHECK(s0.value() == control.giStateValue);

  const auto s1 = remote.setGiView({6u, 3u});
  REQUIRE(s1.isOk());
  CHECK(s1.value().debugView == 6u);
  CHECK(s1.value().qualityTier == 3u);
  CHECK(remote.setGiView({99u, std::nullopt}).error() == connection::GiControlError::InvalidRequest);
  CHECK(remote.setGiView({std::nullopt, 0u}).error() == connection::GiControlError::InvalidRequest);
  CHECK_FALSE(session->failure().has_value());
}
