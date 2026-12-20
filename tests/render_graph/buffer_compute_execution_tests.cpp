#include <atlantis/assert.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>

#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

#include "fake_command_list.h"

namespace {

using atlantis::render_graph::RenderGraphBuilder;
using atlantis::render_graph::ResourceBinding;
using atlantis::render_graph::test::FakeBuffer;
using atlantis::render_graph::test::FakeCommandList;
using atlantis::render_graph::test::FakeRenderTarget;
using atlantis::render_graph::test::FakeTexture;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::ResourceState;

struct ScopedFailureCapture {
  std::vector<std::string> messages;
  atlantis::AssertFailureHandler previous;

  ScopedFailureCapture()
      : previous(atlantis::assertions::setFailureHandler(
            [this](const atlantis::AssertFailureInfo& info) { messages.emplace_back(info.message); })) {}
  ~ScopedFailureCapture() { atlantis::assertions::setFailureHandler(std::move(previous)); }
};

}  // namespace

TEST_CASE("RenderGraph executes buffer upload -> compute -> fragment chain with trailing finalState",
          "[render_graph][compute]") {
  RenderGraphBuilder builder;
  const auto bufRes = builder.declareResource("ssbo");
  const auto targetRes = builder.declareResource("color");

  const auto uploadPass = builder.declarePass("upload");
  const auto computePass = builder.declarePass("compute");
  const auto drawPass = builder.declarePass("draw");

  builder.writes(uploadPass, bufRes, ResourceState::TransferDestination);
  builder.reads(computePass, bufRes, ResourceState::ComputeShaderRead);
  builder.reads(drawPass, bufRes, ResourceState::FragmentStorageRead);
  builder.writes(drawPass, targetRes, ResourceState::ColorAttachmentOutput);

  auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeBuffer buffer(BufferPurpose::StorageReadWrite, 256);
  FakeRenderTarget target("color");
  FakeCommandList cmd;

  const std::vector<ResourceBinding> bindings = {
      {.resource = compiled.value().resourceAt(0),
       .incomingState = ResourceState::Undefined,
       .finalState = ResourceState::ComputeShaderRead,
       .buffer = &buffer},
      {.resource = compiled.value().resourceAt(1),
       .target = &target,
       .incomingState = ResourceState::Undefined,
       .finalState = ResourceState::PresentSource},
  };

  const auto endStates = atlantis::render_graph::execute(compiled.value(), bindings, cmd);
  REQUIRE(endStates.size() == 2);
  CHECK(endStates[0] == ResourceState::ComputeShaderRead);
  CHECK(endStates[1] == ResourceState::PresentSource);

  REQUIRE(cmd.beginRenderingCalls.size() == 1);
  REQUIRE(cmd.bufferTransitions.size() == 4);
  CHECK(cmd.bufferTransitions[0].before == ResourceState::Undefined);
  CHECK(cmd.bufferTransitions[0].after == ResourceState::TransferDestination);
  CHECK(cmd.bufferTransitions[1].before == ResourceState::TransferDestination);
  CHECK(cmd.bufferTransitions[1].after == ResourceState::ComputeShaderRead);
  CHECK(cmd.bufferTransitions[2].before == ResourceState::ComputeShaderRead);
  CHECK(cmd.bufferTransitions[2].after == ResourceState::FragmentStorageRead);
  CHECK(cmd.bufferTransitions[3].before == ResourceState::FragmentStorageRead);
  CHECK(cmd.bufferTransitions[3].after == ResourceState::ComputeShaderRead);
}

TEST_CASE("RenderGraph emits same-state write hazard barrier across aliased SSA buffer handles",
          "[render_graph][compute]") {
  RenderGraphBuilder builder;
  const auto r0 = builder.declareResource("buf_v0");
  const auto r1 = builder.declareResource("buf_v1");

  const auto passA = builder.declarePass("cs_write_a");
  const auto passB = builder.declarePass("cs_write_b");
  builder.writes(passA, r0, ResourceState::ComputeShaderWrite);
  builder.reads(passB, r0);  // ordering edge without conflicting same-handle write
  builder.writes(passB, r1, ResourceState::ComputeShaderWrite);

  auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeBuffer physicalBuf(BufferPurpose::StorageReadWrite, 256);
  FakeCommandList cmd;
  const std::vector<ResourceBinding> bindings = {
      {.resource = compiled.value().resourceAt(0), .incomingState = ResourceState::Undefined, .buffer = &physicalBuf},
      {.resource = compiled.value().resourceAt(1),
       .incomingState = ResourceState::ComputeShaderWrite,
       .finalState = ResourceState::TransferSource,
       .buffer = &physicalBuf},
  };

  const auto endStates = atlantis::render_graph::execute(compiled.value(), bindings, cmd);
  REQUIRE(endStates.size() == 2);
  CHECK(endStates[1] == ResourceState::TransferSource);
  REQUIRE(cmd.bufferTransitions.size() == 3);
  CHECK(cmd.bufferTransitions[0].before == ResourceState::Undefined);
  CHECK(cmd.bufferTransitions[0].after == ResourceState::ComputeShaderWrite);
  CHECK(cmd.bufferTransitions[1].before == ResourceState::ComputeShaderWrite);
  CHECK(cmd.bufferTransitions[1].after == ResourceState::ComputeShaderWrite);
  CHECK(cmd.bufferTransitions[2].before == ResourceState::ComputeShaderWrite);
  CHECK(cmd.bufferTransitions[2].after == ResourceState::TransferSource);
}

TEST_CASE("RenderGraph Guard 0 rejects mixed buffer+target binding and accepts compute depth read",
          "[render_graph][compute]") {
  RenderGraphBuilder builder;
  const auto colorRes = builder.declareResource("color");
  const auto depthRes = builder.declareResource("depth");
  const auto drawPass = builder.declarePass("draw");
  const auto csPass = builder.declarePass("cs_sample");

  builder.writes(drawPass, colorRes, ResourceState::ColorAttachmentOutput);
  builder.writes(drawPass, depthRes, ResourceState::DepthAttachmentReadWrite);
  builder.reads(csPass, depthRes, ResourceState::ComputeShaderSampledRead);

  auto compiled = builder.compile();
  REQUIRE(compiled.isOk());

  FakeRenderTarget target("color");
  FakeTexture depth("depth", true);
  FakeBuffer buf(BufferPurpose::StorageReadWrite, 64);

  {
    ScopedFailureCapture capture;
    FakeCommandList cmd;
    const std::vector<ResourceBinding> bad = {
        {.resource = compiled.value().resourceAt(0), .target = &target, .buffer = &buf},
        {.resource = compiled.value().resourceAt(1), .depthTexture = &depth},
    };
    static_cast<void>(atlantis::render_graph::execute(compiled.value(), bad, cmd));
    REQUIRE_FALSE(capture.messages.empty());
  }

  {
    ScopedFailureCapture capture;
    FakeCommandList cmd;
    const std::vector<ResourceBinding> ok = {
        {.resource = compiled.value().resourceAt(0), .target = &target},
        {.resource = compiled.value().resourceAt(1), .depthTexture = &depth},
    };
    static_cast<void>(atlantis::render_graph::execute(compiled.value(), ok, cmd));
    REQUIRE(capture.messages.empty());
    REQUIRE(cmd.textureTransitions.size() == 2);
    CHECK(cmd.textureTransitions[1].before == ResourceState::DepthAttachmentReadWrite);
    CHECK(cmd.textureTransitions[1].after == ResourceState::ComputeShaderSampledRead);
  }
}
