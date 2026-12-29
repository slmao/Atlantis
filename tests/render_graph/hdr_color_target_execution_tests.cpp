#include <atlantis/render_graph/execution.h>

#include <atlantis/assert.h>
#include <atlantis/render_graph/compiled_graph.h>
#include <atlantis/render_graph/handles.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/rhi/types.h>

#include <algorithm>
#include <string>
#include <utility>
#include <vector>

#include <catch2/catch_test_macros.hpp>

#include "fake_command_list.h"

// Plan 0024 Milestone 8 (ADR-0068 D-1/D-3): ResourceBinding's
// hdrColorTarget field and execute()'s own widened Guard 0/dispatch --
// mirrors sampled_texture_execution_tests.cpp's own identical shape
// (Spec 0016's two-to-three-kind widening is this file's own direct
// template, ADR-0068 D-3's own explicit citation), widened one further
// kind, to four. No Vulkan device anywhere in this test binary.

namespace {

using atlantis::render_graph::PassHandle;
using atlantis::render_graph::RenderGraphBuilder;
using atlantis::render_graph::ResourceBinding;
using atlantis::render_graph::ResourceHandle;
using atlantis::render_graph::execute;
using atlantis::render_graph::test::FakeCommandList;
using atlantis::render_graph::test::FakeHdrColorTarget;
using atlantis::render_graph::test::FakeRenderTarget;
using atlantis::render_graph::test::FakeSampledTexture;
using atlantis::render_graph::test::FakeSampler;
using atlantis::render_graph::test::FakeTexture;
using atlantis::rhi::ResourceState;

struct RecordedFailure {
  std::string expression;
  std::string message;
};

// Same RAII pattern as sampled_texture_execution_tests.cpp's own
// ScopedFailureHandler.
class ScopedFailureHandler {
 public:
  explicit ScopedFailureHandler(std::vector<RecordedFailure>& recorded)
      : previous_(atlantis::assertions::setFailureHandler([&recorded](const atlantis::AssertFailureInfo& info) {
          recorded.push_back({std::string(info.expression), std::string(info.message)});
        })) {}

  ~ScopedFailureHandler() { atlantis::assertions::setFailureHandler(std::move(previous_)); }

  ScopedFailureHandler(const ScopedFailureHandler&) = delete;
  ScopedFailureHandler& operator=(const ScopedFailureHandler&) = delete;

 private:
  atlantis::AssertFailureHandler previous_;
};

}  // namespace

TEST_CASE("execute() Guard 0 rejects a ResourceBinding with none of target/depthTexture/sampledTexture/"
          "hdrColorTarget set",
          "[render_graph][execution][hdr_color_target]") {
  RenderGraphBuilder builder;
  const ResourceHandle resource = builder.declareResource("orphan");
  static_cast<void>(resource);

  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeCommandList commandList;
  std::vector<RecordedFailure> failures;
  ScopedFailureHandler handler(failures);

  ResourceBinding malformed{};
  malformed.resource = compiled.value().resourceAt(0);
  execute(compiled.value(), {malformed}, commandList);

  REQUIRE_FALSE(failures.empty());
}

TEST_CASE("execute() Guard 0 rejects a ResourceBinding with both target and hdrColorTarget set",
          "[render_graph][execution][hdr_color_target]") {
  RenderGraphBuilder builder;
  const ResourceHandle resource = builder.declareResource("both");
  static_cast<void>(resource);

  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeRenderTarget fakeTarget("both-target");
  FakeHdrColorTarget fakeHdr("both-hdr");
  FakeCommandList commandList;
  std::vector<RecordedFailure> failures;
  ScopedFailureHandler handler(failures);

  ResourceBinding malformed{};
  malformed.resource = compiled.value().resourceAt(0);
  malformed.target = &fakeTarget;
  malformed.hdrColorTarget = &fakeHdr;
  execute(compiled.value(), {malformed}, commandList);

  REQUIRE_FALSE(failures.empty());
}

TEST_CASE("execute() Guard 0 rejects a ResourceBinding with both depthTexture and hdrColorTarget set",
          "[render_graph][execution][hdr_color_target]") {
  RenderGraphBuilder builder;
  const ResourceHandle resource = builder.declareResource("both");
  static_cast<void>(resource);

  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeTexture fakeDepth("both-depth");
  FakeHdrColorTarget fakeHdr("both-hdr");
  FakeCommandList commandList;
  std::vector<RecordedFailure> failures;
  ScopedFailureHandler handler(failures);

  ResourceBinding malformed{};
  malformed.resource = compiled.value().resourceAt(0);
  malformed.depthTexture = &fakeDepth;
  malformed.hdrColorTarget = &fakeHdr;
  execute(compiled.value(), {malformed}, commandList);

  REQUIRE_FALSE(failures.empty());
}

TEST_CASE("execute() Guard 0 rejects a ResourceBinding with both sampledTexture and hdrColorTarget set",
          "[render_graph][execution][hdr_color_target]") {
  RenderGraphBuilder builder;
  const ResourceHandle resource = builder.declareResource("both");
  static_cast<void>(resource);

  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeSampledTexture fakeSampled("both-sampled");
  FakeHdrColorTarget fakeHdr("both-hdr");
  FakeCommandList commandList;
  std::vector<RecordedFailure> failures;
  ScopedFailureHandler handler(failures);

  ResourceBinding malformed{};
  malformed.resource = compiled.value().resourceAt(0);
  malformed.sampledTexture = &fakeSampled;
  malformed.hdrColorTarget = &fakeHdr;
  execute(compiled.value(), {malformed}, commandList);

  REQUIRE_FALSE(failures.empty());
}

TEST_CASE("execute() never recognizes an hdrColorTarget-carrying pass with no depth as a RenderTarget draw pass",
          "[render_graph][execution][hdr_color_target]") {
  // Mirrors sampled_texture_execution_tests.cpp's own identical "never
  // recognized as a draw pass" test -- here confirming the OPPOSITE
  // direction: an hdrColorTarget-carrying pass IS its own, distinct
  // draw-pass overload (beginRendering(HdrColorTarget&, ...)), never
  // silently dispatched through the RenderTarget-shaped
  // beginRendering(RenderTarget&, ...) overload.
  RenderGraphBuilder builder;
  const ResourceHandle resource = builder.declareResource("hdr-write");
  const PassHandle geometry = builder.declarePass("Geometry");
  builder.writes(geometry, resource, ResourceState::ColorAttachmentOutput);

  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeHdrColorTarget fakeHdr("hdr");
  FakeCommandList commandList;

  ResourceBinding binding{};
  binding.resource = compiled.value().resourceAt(0);
  binding.hdrColorTarget = &fakeHdr;
  execute(compiled.value(), {binding}, commandList);

  REQUIRE(commandList.beginRenderingCalls.empty());
  REQUIRE(commandList.beginRenderingHdrCalls.size() == 1);
  REQUIRE(commandList.beginRenderingHdrCalls[0].color == &fakeHdr);
  REQUIRE(commandList.beginRenderingHdrCalls[0].depth == nullptr);
}

// Plan 0024 Milestone 8 (ADR-0068 D-1/D-3): the real, two-pass shape
// Renderer::drawFrame() itself builds -- a "geometry" pass writes
// ColorAttachmentOutput into hdrColorTarget, and a downstream "output-
// transform" pass reads it (ShaderRead) and writes ColorAttachmentOutput
// into the caller's own final RenderTarget, sampling hdrColorTarget via
// bindTexture() inside its own executeFn (mirroring exactly what
// Renderer's real output-transform pass callback does). Confirms the
// full real transition sequence (Undefined -> ColorAttachmentOutput ->
// ShaderRead) and dispatch, all with no Vulkan device or Renderer
// anywhere in this test binary -- the dependency ordering itself
// (geometry pass before output-transform pass) is derived automatically
// from the shared resource's own write-then-read usage declarations
// (ADR-0017/ADR-0018), never asserted here as an assumption.
TEST_CASE("execute() runs a real two-pass HDR graph: geometry pass writes hdrColorTarget, output-transform pass "
          "reads it and writes the final RenderTarget",
          "[render_graph][execution][hdr_color_target]") {
  RenderGraphBuilder builder;
  const ResourceHandle hdrResource = builder.declareResource("hdr-color");
  const ResourceHandle finalResource = builder.declareResource("final-color");

  FakeHdrColorTarget fakeHdr("hdr");
  FakeRenderTarget fakeFinal("final");
  FakeSampler fakeSampler("output-transform-sampler");
  FakeCommandList commandList;

  bool geometryRan = false;
  bool outputTransformRan = false;
  std::size_t hdrTransitionsWhenOutputTransformRan = static_cast<std::size_t>(-1);

  const PassHandle geometry = builder.declarePass("Geometry");
  builder.writes(geometry, hdrResource, ResourceState::ColorAttachmentOutput);
  builder.setExecute(geometry, [&](atlantis::rhi::CommandList&) { geometryRan = true; });

  const PassHandle outputTransform = builder.declarePass("OutputTransform");
  builder.reads(outputTransform, hdrResource, ResourceState::ShaderRead);
  builder.writes(outputTransform, finalResource, ResourceState::ColorAttachmentOutput);
  builder.setExecute(outputTransform, [&](atlantis::rhi::CommandList& cmd) {
    outputTransformRan = true;
    hdrTransitionsWhenOutputTransformRan = commandList.hdrColorTargetTransitions.size();
    cmd.bindTexture(0, fakeHdr, fakeSampler);
  });

  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  const std::vector<ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0), .hdrColorTarget = &fakeHdr},
      {.resource = compiled.value().resourceAt(1), .target = &fakeFinal},
  };
  execute(compiled.value(), bindings, commandList);

  REQUIRE(geometryRan);
  REQUIRE(outputTransformRan);

  // Both of hdrColorTarget's own transitions -- geometry's Undefined ->
  // ColorAttachmentOutput, AND the output-transform pass's own declared
  // ShaderRead usage's ColorAttachmentOutput -> ShaderRead -- have
  // already landed by the time the output-transform pass's own
  // callback runs. Unlike sampled_texture_execution_tests.cpp's own
  // "only the first transition lands before the callback" case (there,
  // the second transition is a trailing ResourceBinding::finalState,
  // applied only after every pass's own callback has run), here the
  // ShaderRead transition is a declared usage ON the output-transform
  // pass itself -- execute()'s own real algorithm records every one of
  // a pass's declared-usage transitions before invoking THAT pass's own
  // callback, so hdrColorTarget is already correctly in ShaderRead
  // layout by the time this callback's own bindTexture() call runs.
  REQUIRE(hdrTransitionsWhenOutputTransformRan == 2);

  // The full real sequence: Undefined -> ColorAttachmentOutput
  // (geometry pass writes), then ColorAttachmentOutput -> ShaderRead
  // (output-transform pass reads) -- no trailing transition (no
  // finalState set on the hdrColorTarget binding, matching Renderer's
  // own real usage: the intermediate is never read outside this one
  // drawFrame() call).
  REQUIRE(commandList.hdrColorTargetTransitions.size() == 2);
  REQUIRE(commandList.hdrColorTargetTransitions[0].target == &fakeHdr);
  REQUIRE(commandList.hdrColorTargetTransitions[0].before == ResourceState::Undefined);
  REQUIRE(commandList.hdrColorTargetTransitions[0].after == ResourceState::ColorAttachmentOutput);
  REQUIRE(commandList.hdrColorTargetTransitions[1].target == &fakeHdr);
  REQUIRE(commandList.hdrColorTargetTransitions[1].before == ResourceState::ColorAttachmentOutput);
  REQUIRE(commandList.hdrColorTargetTransitions[1].after == ResourceState::ShaderRead);

  // Dispatch correctness: the geometry pass used the HdrColorTarget-
  // shaped beginRendering() overload; the output-transform pass used
  // the ordinary RenderTarget-shaped one -- never crossed.
  REQUIRE(commandList.beginRenderingHdrCalls.size() == 1);
  REQUIRE(commandList.beginRenderingHdrCalls[0].color == &fakeHdr);
  REQUIRE(commandList.beginRenderingCalls.size() == 1);
  REQUIRE(commandList.beginRenderingCalls[0].color == &fakeFinal);

  // The output-transform pass's own real bindTexture(HdrColorTarget&,
  // Sampler&) call, recorded via the HdrColorTarget-shaped overload,
  // never the SampledTexture-shaped one.
  REQUIRE(commandList.boundHdrTextures.size() == 1);
  REQUIRE(commandList.boundHdrTextures[0].binding == 0);
  REQUIRE(commandList.boundHdrTextures[0].texture == &fakeHdr);
  REQUIRE(commandList.boundHdrTextures[0].sampler == &fakeSampler);
  REQUIRE(commandList.boundTextures.empty());

  // Pass order itself: execute() invokes every pass's own executeFn in
  // exactly the compiled order, geometry strictly before output-
  // transform -- derived automatically from the shared hdrResource's
  // own write-then-read declarations, never asserted here as a given.
  const auto geometryBeginIt =
      std::find(commandList.events.begin(), commandList.events.end(), FakeCommandList::EventKind::BeginRenderingHdr);
  const auto outputTransformBeginIt =
      std::find(commandList.events.begin(), commandList.events.end(), FakeCommandList::EventKind::BeginRendering);
  REQUIRE(geometryBeginIt != commandList.events.end());
  REQUIRE(outputTransformBeginIt != commandList.events.end());
  REQUIRE(geometryBeginIt < outputTransformBeginIt);
}

TEST_CASE("TAA loads a sampled depth producer read-only after resolve", "[render_graph][execution][taa]") {
  RenderGraphBuilder graph;
  auto depth = graph.declareResource("current depth");
  auto hdr = graph.declareResource("current HDR");
  auto history = graph.declareResource("next history");
  auto composed = graph.declareResource("composed HDR");
  auto opaque = graph.declarePass("opaque");
  graph.writes(opaque, depth, ResourceState::DepthAttachmentReadWrite);
  graph.writes(opaque, hdr, ResourceState::ColorAttachmentOutput);
  auto resolve = graph.declarePass("resolve");
  graph.reads(resolve, depth, ResourceState::ShaderRead);
  graph.reads(resolve, hdr, ResourceState::ShaderRead);
  graph.writes(resolve, history, ResourceState::ColorAttachmentOutput);
  auto blend = graph.declarePass("blend");
  graph.reads(blend, history, ResourceState::ShaderRead);
  graph.reads(blend, depth, ResourceState::DepthAttachmentReadOnly);
  graph.writes(blend, composed, ResourceState::ColorAttachmentOutput);
  const auto compiled = graph.compile();
  REQUIRE(compiled.isOk());
  FakeTexture fakeDepth("depth", true);
  FakeHdrColorTarget current("opaque"), next("history"), final("blend");
  FakeCommandList commands;
  const auto& g = compiled.value();
  const auto end = execute(g, {{.resource = g.resourceAt(0), .depthTexture = &fakeDepth},
                              {.resource = g.resourceAt(1), .hdrColorTarget = &current},
                              {.resource = g.resourceAt(2), .hdrColorTarget = &next},
                              {.resource = g.resourceAt(3), .hdrColorTarget = &final}}, commands);
  REQUIRE(commands.textureTransitions.size() == 3);
  CHECK(commands.textureTransitions[1].after == ResourceState::ShaderRead);
  CHECK(commands.textureTransitions[2].after == ResourceState::DepthAttachmentReadOnly);
  CHECK(commands.readOnlyDepth == &fakeDepth);
  CHECK(end[0] == ResourceState::DepthAttachmentReadOnly);
}

TEST_CASE("forward diffuse GI preserves colour output order through its consumers",
          "[render_graph][execution][ssgi]") {
  RenderGraphBuilder graph;
  const auto hdr = graph.declareResource("HDR");
  const auto depth = graph.declareResource("depth");
  const auto fallback = graph.declareResource("fallback");
  const auto response = graph.declareResource("response");
  const auto trace = graph.declareResource("trace");
  const auto opaque = graph.declarePass("GI opaque");
  graph.writes(opaque, hdr, ResourceState::ColorAttachmentOutput);
  graph.writes(opaque, depth, ResourceState::DepthAttachmentReadWrite);
  graph.writes(opaque, response, ResourceState::ColorAttachmentOutput);
  graph.writes(opaque, fallback, ResourceState::ColorAttachmentOutput);
  const auto tracePass = graph.declarePass("trace");
  graph.reads(tracePass, fallback, ResourceState::ShaderRead);
  graph.reads(tracePass, depth, ResourceState::ShaderRead);
  graph.writes(tracePass, trace, ResourceState::ColorAttachmentOutput);
  const auto compiled = graph.compile();
  REQUIRE(compiled.isOk());
  FakeHdrColorTarget colorImage("HDR"), responseImage("response"), fallbackImage("fallback"), traceImage("trace");
  FakeTexture depthImage("depth", true);
  FakeCommandList commands;
  const auto& g = compiled.value();
  const auto end = execute(g, {{.resource = g.resourceAt(4), .hdrColorTarget = &traceImage},
                              {.resource = g.resourceAt(1), .depthTexture = &depthImage},
                              {.resource = g.resourceAt(2), .hdrColorTarget = &fallbackImage},
                              {.resource = g.resourceAt(0), .hdrColorTarget = &colorImage},
                              {.resource = g.resourceAt(3), .hdrColorTarget = &responseImage}}, commands);
  const std::vector<atlantis::rhi::HdrColorTarget*> expected{&colorImage,&responseImage,&fallbackImage};
  CHECK(commands.threeColorAttachments == expected);
  CHECK(end[1] == ResourceState::ShaderRead);
  CHECK(end[2] == ResourceState::ShaderRead);
  CHECK(end[0] == ResourceState::ColorAttachmentOutput);

  FakeCommandList legacy;
  legacy.beginDiffuseGiRendering(colorImage, responseImage, fallbackImage, depthImage, {}, 1.0f);
  CHECK(legacy.threeColorAttachments == expected);
  legacy.endRendering();
}

TEST_CASE("An invalid three-color scope stops before its transitions and consumers",
          "[render_graph][execution][three_color]") {
  enum class DepthAccess { Writable, Missing, ReadOnly };
  std::size_t colorCount = 3;
  auto depthAccess = DepthAccess::Writable;
  auto load = atlantis::rhi::AttachmentLoad::Clear;
  bool aliasRead = false;
  bool aliasWrite = false;
  bool extentMismatch = false;
  bool wrongType = false;
  SECTION("two colors") { colorCount = 2; }
  SECTION("four colors") { colorCount = 4; }
  SECTION("read-only depth") { depthAccess = DepthAccess::ReadOnly; }
  SECTION("mismatched extent") { extentMismatch = true; }
  SECTION("wrong color target type") { wrongType = true; }
  SECTION("an image bound under two color resources") { aliasWrite = true; }
  SECTION("an attachment also read through another logical resource") { aliasRead = true; }
  SECTION("attachment load") { load = atlantis::rhi::AttachmentLoad::Load; }

  RenderGraphBuilder builder;
  const auto first = builder.declareResource("first");
  const auto depth = builder.declareResource("depth");
  const auto second = builder.declareResource("second");
  const auto third = builder.declareResource("third");
  const auto fourth = builder.declareResource("fourth");
  const auto alias = builder.declareResource("alias");
  const auto opaque = builder.declarePass("opaque");
  builder.writes(opaque, first, ResourceState::ColorAttachmentOutput);
  if (depthAccess == DepthAccess::Writable) builder.writes(opaque, depth, ResourceState::DepthAttachmentReadWrite);
  if (depthAccess == DepthAccess::ReadOnly) builder.reads(opaque, depth, ResourceState::DepthAttachmentReadOnly);
  builder.writes(opaque, second, ResourceState::ColorAttachmentOutput);
  if (colorCount >= 3) builder.writes(opaque, third, ResourceState::ColorAttachmentOutput);
  if (colorCount == 4) builder.writes(opaque, fourth, ResourceState::ColorAttachmentOutput);
  if (aliasRead) builder.reads(opaque, alias, ResourceState::ShaderRead);
  const auto downstream = builder.declarePass("consumer");
  builder.reads(downstream, first, ResourceState::ShaderRead);
  bool recorded = false;
  builder.setExecute(opaque, [&](auto&) { recorded = true; });
  builder.setExecute(downstream, [&](auto&) { recorded = true; });
  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeHdrColorTarget a("first"), b("second"), c("third", {extentMismatch ? 2u : 1u, 1u}), d("fourth");
  FakeRenderTarget wrongColor("wrong color type");
  FakeTexture depthImage("depth", true);
  const auto& graph = compiled.value();
  const std::vector<ResourceBinding> bindings{
      {.resource = graph.resourceAt(0), .hdrColorTarget = &a},
      {.resource = graph.resourceAt(1), .depthTexture = &depthImage},
      {.resource = graph.resourceAt(2), .hdrColorTarget = aliasWrite ? &a : &b,
       .incomingState = ResourceState::ColorAttachmentOutput, .load = load},
      {.resource = graph.resourceAt(3), .target = wrongType ? &wrongColor : nullptr,
       .hdrColorTarget = wrongType ? nullptr : &c},
      {.resource = graph.resourceAt(4), .hdrColorTarget = &d},
      {.resource = graph.resourceAt(5), .hdrColorTarget = &a, .incomingState = ResourceState::ShaderRead},
  };
  std::vector<RecordedFailure> failures;
  ScopedFailureHandler handler(failures);
  FakeCommandList commands;
  const auto states = execute(graph, bindings, commands);
  CHECK_FALSE(failures.empty());
  CHECK_FALSE(recorded);
  CHECK(commands.events.empty());
  CHECK(commands.threeColorAttachments.empty());
  REQUIRE(states.size() == bindings.size());
  CHECK(states[0] == ResourceState::Undefined);
}

TEST_CASE("Depthless three-color HDR pass executes and transitions cleanly for DBuffer (Spec 0352)",
          "[render_graph][execution][three_color]") {
  RenderGraphBuilder builder;
  const auto depth = builder.declareResource("scene_depth");
  const auto dbuf0 = builder.declareResource("dbuf_albedo");
  const auto dbuf1 = builder.declareResource("dbuf_normal");
  const auto dbuf2 = builder.declareResource("dbuf_rma");
  const auto consumerOut = builder.declareResource("consumer_out");

  const auto opaque = builder.declarePass("OpaqueDepth");
  builder.writes(opaque, depth, ResourceState::DepthAttachmentReadWrite);

  const auto accum = builder.declarePass("DeferredDecalsAccum");
  builder.reads(accum, depth, ResourceState::ShaderRead);
  builder.writes(accum, dbuf0, ResourceState::ColorAttachmentOutput);
  builder.writes(accum, dbuf1, ResourceState::ColorAttachmentOutput);
  builder.writes(accum, dbuf2, ResourceState::ColorAttachmentOutput);

  const auto apply = builder.declarePass("DeferredDecalsApply");
  builder.reads(apply, dbuf0, ResourceState::ShaderRead);
  builder.reads(apply, dbuf1, ResourceState::ShaderRead);
  builder.reads(apply, dbuf2, ResourceState::ShaderRead);
  builder.writes(apply, consumerOut, ResourceState::ColorAttachmentOutput);

  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());
  FakeTexture fakeDepth("depth", true);
  FakeHdrColorTarget a("dbuf0"), b("dbuf1"), c("dbuf2"), out("out");
  FakeCommandList commands;
  const auto& g = compiled.value();
  const auto end = execute(g, {{.resource = g.resourceAt(0), .depthTexture = &fakeDepth},
                               {.resource = g.resourceAt(1), .hdrColorTarget = &a},
                               {.resource = g.resourceAt(2), .hdrColorTarget = &b},
                               {.resource = g.resourceAt(3), .hdrColorTarget = &c},
                               {.resource = g.resourceAt(4), .hdrColorTarget = &out}}, commands);
  const std::vector<atlantis::rhi::HdrColorTarget*> expected{&a, &b, &c};
  CHECK(commands.threeColorAttachments == expected);
  REQUIRE(commands.beginRenderingHdrCalls.size() == 2);
  CHECK(commands.beginRenderingHdrCalls[0].depth == nullptr);
  CHECK(end[1] == ResourceState::ShaderRead);
  CHECK(end[2] == ResourceState::ShaderRead);
  CHECK(end[3] == ResourceState::ShaderRead);
}
