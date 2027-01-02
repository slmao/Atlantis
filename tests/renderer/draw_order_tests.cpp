// Plan 0042 Milestone 3 (Spec 0042 R7/R8, ADR-0090 Decision 2): the draw
// order, the Mesh bounds centre it sorts by, and drawFrame()'s use of both
// -- all GPU-independent. computeDrawOrder() is tested on plain data;
// drawFrame() against FakeCommandList, whose recorded push constants
// identify each draw (PBR payloads are 112 bytes with objectToWorld first,
// shadow-pass payloads 64 bytes, the output transform's 4).

#include <atlantis/assert.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/draw_order.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>

#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <memory>
#include <optional>
#include <utility>
#include <vector>

#include <catch2/catch_test_macros.hpp>

#include "../../src/renderer/src/mesh_bounds.h"
#include "fake_command_list.h"

using atlantis::render_graph::test::FakeBuffer;
using atlantis::render_graph::test::FakeCommandList;
using atlantis::render_graph::test::FakeHdrColorTarget;
using atlantis::render_graph::test::FakePipeline;
using atlantis::render_graph::test::FakeRenderTarget;
using atlantis::render_graph::test::FakeSampler;
using atlantis::render_graph::test::FakeShadowMap;
using atlantis::render_graph::test::FakeTexture;
using atlantis::renderer::computeDrawOrder;
using atlantis::renderer::computeLocalBoundsCentre;
using atlantis::renderer::DrawItem;
using atlantis::renderer::DrawSortInput;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialAlphaMode;
using atlantis::renderer::MaterialEnvironmentBinding;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::Renderer;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;

namespace {

using Order = std::vector<std::uint32_t>;
constexpr std::optional<std::array<float, 3>> kCameraAtOrigin = std::array<float, 3>{0.0f, 0.0f, 0.0f};

[[nodiscard]] DrawSortInput opaqueAt(float x, float y, float z) { return {.blended = false, .worldSortPoint = {x, y, z}}; }
[[nodiscard]] DrawSortInput blendedAt(float x, float y, float z) { return {.blended = true, .worldSortPoint = {x, y, z}}; }

// Counts ATLANTIS_CHECK failures instead of aborting, for its scope.
class CountingFailureHandler {
 public:
  CountingFailureHandler()
      : previous_(atlantis::assertions::setFailureHandler(
            [this](const atlantis::AssertFailureInfo&) { ++failures; })) {}
  ~CountingFailureHandler() { atlantis::assertions::setFailureHandler(std::move(previous_)); }
  CountingFailureHandler(const CountingFailureHandler&) = delete;
  CountingFailureHandler& operator=(const CountingFailureHandler&) = delete;

  int failures = 0;

 private:
  atlantis::AssertFailureHandler previous_;
};

}  // namespace

// ---------------------------------------------------------------------------
// computeDrawOrder(): plain data in, indices out.
// ---------------------------------------------------------------------------

TEST_CASE("computeDrawOrder(): an all-opaque list keeps caller order, with or without a camera",
          "[renderer][draw_order][transparency]") {
  const std::vector<DrawSortInput> items{opaqueAt(0, 0, -50), opaqueAt(0, 0, -1), opaqueAt(0, 0, -20),
                                         opaqueAt(9, 9, 9)};
  CHECK(computeDrawOrder(items, kCameraAtOrigin) == Order{0, 1, 2, 3});
  CountingFailureHandler handler;
  CHECK(computeDrawOrder(items, std::nullopt) == Order{0, 1, 2, 3});
  CHECK(handler.failures == 0);  // the camera is never needed without a blended item
  CHECK(computeDrawOrder({}, std::nullopt).empty());
}

TEST_CASE("computeDrawOrder(): an all-blended list is farthest-first", "[renderer][draw_order][transparency]") {
  const std::vector<DrawSortInput> items{blendedAt(0, 0, -2), blendedAt(0, 0, -30), blendedAt(4, 0, 0),
                                         blendedAt(0, -10, 0)};
  // Squared distances 4, 900, 16, 100.
  CHECK(computeDrawOrder(items, kCameraAtOrigin) == Order{1, 3, 2, 0});
}

TEST_CASE("computeDrawOrder(): blended items follow every opaque item, which keep caller order",
          "[renderer][draw_order][transparency]") {
  const std::vector<DrawSortInput> items{blendedAt(0, 0, -3), opaqueAt(0, 0, -100), blendedAt(0, 0, -8),
                                         opaqueAt(0, 0, -1), blendedAt(0, 0, -5)};
  CHECK(computeDrawOrder(items, kCameraAtOrigin) == Order{1, 3, 2, 4, 0});
}

TEST_CASE("computeDrawOrder(): the key is the squared distance from the given camera, not from the origin",
          "[renderer][draw_order][transparency]") {
  const std::vector<DrawSortInput> items{blendedAt(0, 0, 0), blendedAt(0, 0, 10)};
  CHECK(computeDrawOrder(items, std::array<float, 3>{0, 0, -5}) == Order{1, 0});  // 225 vs 25
  CHECK(computeDrawOrder(items, std::array<float, 3>{0, 0, 15}) == Order{0, 1});  // 225 vs 25
}

TEST_CASE("computeDrawOrder(): equidistant blended items keep caller order (deterministic ties)",
          "[renderer][draw_order][transparency]") {
  // Four points on the same sphere around the camera, plus a farther and
  // a nearer one bracketing them.
  const std::vector<DrawSortInput> items{blendedAt(0, 0, -5), blendedAt(5, 0, 0), blendedAt(0, 0, -9),
                                         blendedAt(0, 5, 0),  blendedAt(-3, 0, -4), blendedAt(0, 0, -1)};
  const Order expected{2, 0, 1, 3, 4, 5};
  CHECK(computeDrawOrder(items, kCameraAtOrigin) == expected);
  // Reversing the tied items' caller order reverses them in the result too.
  const std::vector<DrawSortInput> reversedTies{blendedAt(-3, 0, -4), blendedAt(0, 5, 0), blendedAt(0, 0, -9),
                                                blendedAt(5, 0, 0),  blendedAt(0, 0, -5), blendedAt(0, 0, -1)};
  CHECK(computeDrawOrder(reversedTies, kCameraAtOrigin) == Order{2, 0, 1, 3, 4, 5});
  for (int run = 0; run < 3; ++run) CHECK(computeDrawOrder(items, kCameraAtOrigin) == expected);
}

TEST_CASE("computeDrawOrder(): a blended item with no camera position trips the check",
          "[renderer][draw_order][transparency]") {
  const std::vector<DrawSortInput> items{blendedAt(0, 0, -1), opaqueAt(0, 0, -2), blendedAt(0, 0, -9)};
  CountingFailureHandler handler;
  const Order order = computeDrawOrder(items, std::nullopt);
  CHECK(handler.failures == 1);
  // Handled without aborting: every index still appears exactly once.
  CHECK(order == Order{1, 0, 2});
}

TEST_CASE("computeDrawOrder(): sorts visible non-blended items by Opaque-before-Mask and first-seen state ranks",
          "[renderer][draw_order][state_sort]") {
  const std::vector<DrawSortInput> items{
      {.blended = false, .visible = true, .alphaMasked = true, .pipelineRank = 0, .materialRank = 0, .meshRank = 0},
      {.blended = false, .visible = true, .alphaMasked = false, .pipelineRank = 1, .materialRank = 1, .meshRank = 1},
      {.blended = false, .visible = false, .alphaMasked = false, .pipelineRank = 0, .materialRank = 0, .meshRank = 0},
      {.blended = true, .worldSortPoint = {0, 0, -2}, .visible = true},
      {.blended = false, .visible = true, .alphaMasked = false, .pipelineRank = 0, .materialRank = 2, .meshRank = 1},
      {.blended = false, .visible = true, .alphaMasked = false, .pipelineRank = 1, .materialRank = 1, .meshRank = 0},
      {.blended = true, .worldSortPoint = {0, 0, -9}, .visible = true},
      {.blended = true, .worldSortPoint = {0, 0, -50}, .visible = false},
      {.blended = false, .visible = true, .alphaMasked = false, .pipelineRank = 1, .materialRank = 1, .meshRank = 1},
  };
  // Opaque (alphaMasked=false):
  //   index 4: (pipe 0, mat 2, mesh 1)
  //   index 5: (pipe 1, mat 1, mesh 0)
  //   index 1: (pipe 1, mat 1, mesh 1)
  //   index 8: (pipe 1, mat 1, mesh 1)  -- stable tie after 1
  // Mask (alphaMasked=true):
  //   index 0: (pipe 0, mat 0, mesh 0)
  // Blend (farthest first):
  //   index 6 (z -9), index 3 (z -2)
  // Culled indices 2 and 7 omitted.
  CHECK(computeDrawOrder(items, kCameraAtOrigin) == Order{4, 5, 1, 8, 0, 6, 3});
}

TEST_CASE("computeShadowCasterOrder(): omits invisible casters and groups by meshRank stably",
          "[renderer][draw_order][shadow]") {
  using atlantis::renderer::computeShadowCasterOrder;
  using atlantis::renderer::ShadowCasterSortInput;
  const std::vector<ShadowCasterSortInput> casters{
      {.visible = true, .meshRank = 1},
      {.visible = false, .meshRank = 0},
      {.visible = true, .meshRank = 0},
      {.visible = true, .meshRank = 1},
      {.visible = true, .meshRank = 0},
  };
  CHECK(computeShadowCasterOrder(casters) == Order{2, 4, 0, 3});
}

// ---------------------------------------------------------------------------
// computeLocalBoundsCentre(): the createMesh() scan (Plan 0042 P4, Q2 A).
// ---------------------------------------------------------------------------

namespace {

struct TestVertex {
  float colour[3];
  float position[3];  // deliberately not at offset 0
  float uv[2];
};

[[nodiscard]] VertexInputLayout testVertexLayout() {
  return VertexInputLayout{.strideBytes = sizeof(TestVertex),
                           .attributes = {{.location = 1, .offsetBytes = 0, .format = VertexAttributeFormat::Float3},
                                          {.location = 0,
                                           .offsetBytes = static_cast<std::uint32_t>(offsetof(TestVertex, position)),
                                           .format = VertexAttributeFormat::Float3},
                                          {.location = 2,
                                           .offsetBytes = static_cast<std::uint32_t>(offsetof(TestVertex, uv)),
                                           .format = VertexAttributeFormat::Float2}}};
}

}  // namespace

TEST_CASE("computeLocalBoundsCentre(): the AABB centre of the location-0 positions, read at their offset",
          "[renderer][mesh][transparency]") {
  // Positions span x [-1, 3], y [2, 8], z [-7, -1]; the colour and UV
  // values are large decoys that must never be read as positions.
  const TestVertex vertices[4] = {{{100, 100, 100}, {-1, 2, -1}, {50, 50}},
                                  {{100, 100, 100}, {3, 5, -7}, {50, 50}},
                                  {{100, 100, 100}, {0, 8, -4}, {50, 50}},
                                  {{100, 100, 100}, {2, 4, -2}, {50, 50}}};
  CountingFailureHandler handler;
  const auto centre = computeLocalBoundsCentre(testVertexLayout(), vertices, sizeof(vertices));
  CHECK(handler.failures == 0);
  CHECK(centre == std::array<float, 3>{1.0f, 5.0f, -4.0f});

  const auto single = computeLocalBoundsCentre(testVertexLayout(), vertices, sizeof(TestVertex));
  CHECK(single == std::array<float, 3>{-1.0f, 2.0f, -1.0f});
  CHECK(computeLocalBoundsCentre(testVertexLayout(), vertices, 0) == std::array<float, 3>{0.0f, 0.0f, 0.0f});
  CHECK(handler.failures == 0);
}

TEST_CASE("computeLocalBoundsCentre(): a layout that cannot locate a Float3 position is a checked error",
          "[renderer][mesh][transparency]") {
  const TestVertex vertices[2] = {{{0, 0, 0}, {1, 1, 1}, {0, 0}}, {{0, 0, 0}, {3, 3, 3}, {0, 0}}};
  constexpr std::array<float, 3> kOrigin{0.0f, 0.0f, 0.0f};

  VertexInputLayout emptyLayout;  // stride 0, no attributes -- the pre-Q2-A test call sites
  VertexInputLayout noPosition = testVertexLayout();
  noPosition.attributes.erase(noPosition.attributes.begin() + 1);
  VertexInputLayout float2Position = testVertexLayout();
  float2Position.attributes[1].format = VertexAttributeFormat::Float2;
  VertexInputLayout positionPastStride = testVertexLayout();
  positionPastStride.attributes[1].offsetBytes = sizeof(TestVertex) - 8;

  for (const VertexInputLayout* layout : {&emptyLayout, &noPosition, &float2Position, &positionPastStride}) {
    CountingFailureHandler handler;
    CHECK(computeLocalBoundsCentre(*layout, vertices, sizeof(vertices)) == kOrigin);
    CHECK(handler.failures == 1);
  }

  CountingFailureHandler handler;
  CHECK(computeLocalBoundsCentre(testVertexLayout(), vertices, sizeof(vertices) - 4) == kOrigin);
  CHECK(handler.failures == 1);  // not a whole number of vertices
}

// ---------------------------------------------------------------------------
// drawFrame(): the order it issues draws in, and the shadow pass (R8).
// ---------------------------------------------------------------------------

namespace {

constexpr std::size_t kPbrPayloadBytes = 128;
constexpr std::size_t kShadowPayloadBytes = 64;

[[nodiscard]] std::array<float, 16> translation(float x, float y, float z) {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, z, 1};
}

[[nodiscard]] Mesh fakeMesh(std::array<float, 3> localBoundsCentre = {0.0f, 0.0f, 0.0f}) {
  return Mesh(std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Vertex, 0),
              std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Index, 0), 3, localBoundsCentre);
}

[[nodiscard]] Material fakePbrMaterial(MaterialAlphaMode alphaMode) {
  return Material(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, nullptr, nullptr,
                  {1.0f, 1.0f, 1.0f, 1.0f}, 1.0f, 1.0f, MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f,
                  {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, alphaMode);
}

// The x/z of objectToWorld's translation for every recorded push constant
// of the given size, in record order.
[[nodiscard]] std::vector<std::array<float, 2>> recordedTranslations(const FakeCommandList& commandList,
                                                                     std::size_t payloadBytes) {
  std::vector<std::array<float, 2>> result;
  for (const auto& data : commandList.pushConstantData) {
    if (data.size() != payloadBytes) continue;
    float objectToWorld[16];
    std::memcpy(objectToWorld, data.data(), sizeof(objectToWorld));
    result.push_back({objectToWorld[12], objectToWorld[14]});
  }
  return result;
}

struct FrameResources {
  FakeRenderTarget colorTarget{"color"};
  FakeTexture depthTarget{"depth"};
  FakeBuffer cameraBuffer{atlantis::rhi::BufferPurpose::Uniform, 0};
  FakeHdrColorTarget hdrColorTarget{"hdr"};
  FakeBuffer fullscreenVertexBuffer{atlantis::rhi::BufferPurpose::Vertex, 0};
  FakeBuffer fullscreenIndexBuffer{atlantis::rhi::BufferPurpose::Index, 0};
  FakePipeline outputTransformPipeline;
  FakeSampler outputTransformSampler{"output_transform_sampler"};
  FakeShadowMap shadowMap{"shadow_map"};
  FakeSampler shadowMapSampler{"shadow_map_sampler"};
  FakePipeline shadowCastPipeline;
  FakeBuffer shadowLightSpaceBuffer{atlantis::rhi::BufferPurpose::Uniform, 0};

  // Plan 0066 M3a: returns drawFrame()'s reported end states (ADR-0133 D3).
  atlantis::renderer::FrameEndStates draw(
      FakeCommandList& commandList, const std::vector<DrawItem>& drawItems, const std::vector<DrawItem>& shadowCasters,
      const std::optional<std::array<float, 3>>& cameraWorldPosition,
      atlantis::rhi::ResourceState finalColorState = atlantis::rhi::ResourceState::PresentSource) {
    Renderer renderer;
    return renderer.drawFrame(commandList, colorTarget, depthTarget, cameraBuffer, drawItems, finalColorState,
                              hdrColorTarget, fullscreenVertexBuffer, fullscreenIndexBuffer, outputTransformPipeline,
                              outputTransformSampler, 0.0f, nullptr, nullptr, shadowMap, shadowMapSampler,
                              shadowCastPipeline, shadowLightSpaceBuffer, shadowCasters, cameraWorldPosition);
  }
};

}  // namespace

TEST_CASE("drawFrame(): opaque items in caller order, then blended items farthest-first",
          "[renderer][draw_order][transparency]") {
  const Mesh mesh = fakeMesh();
  const Material opaque = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const Material mask = fakePbrMaterial(MaterialAlphaMode::Mask);
  const Material blend = fakePbrMaterial(MaterialAlphaMode::Blend);
  // x tags each item; z places it in front of a camera at the origin.
  const std::vector<DrawItem> drawItems{
      {.mesh = &mesh, .material = &blend, .objectToWorld = translation(1, 0, -2)},
      {.mesh = &mesh, .material = &opaque, .objectToWorld = translation(2, 0, -50)},
      {.mesh = &mesh, .material = &blend, .objectToWorld = translation(3, 0, -10)},
      {.mesh = &mesh, .material = &mask, .objectToWorld = translation(4, 0, -1)},
      {.mesh = &mesh, .material = &blend, .objectToWorld = translation(5, 0, -6)},
  };

  FakeCommandList commandList;
  FrameResources resources;
  resources.draw(commandList, drawItems, {}, kCameraAtOrigin);

  const auto draws = recordedTranslations(commandList, kPbrPayloadBytes);
  REQUIRE(draws.size() == 5);
  CHECK(draws[0][0] == 2.0f);  // opaque, caller order
  CHECK(draws[1][0] == 4.0f);  // mask is opaque-queue, caller order
  CHECK(draws[2][0] == 3.0f);  // blended, z -10
  CHECK(draws[3][0] == 5.0f);  // blended, z -6
  CHECK(draws[4][0] == 1.0f);  // blended, z -2
}

TEST_CASE("drawFrame(): an all-opaque list is issued in exactly caller order, with no camera position",
          "[renderer][draw_order][transparency]") {
  const Mesh mesh = fakeMesh();
  const Material opaque = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const std::vector<DrawItem> drawItems{{.mesh = &mesh, .material = &opaque, .objectToWorld = translation(1, 0, -1)},
                                        {.mesh = &mesh, .material = &opaque, .objectToWorld = translation(2, 0, -9)},
                                        {.mesh = &mesh, .material = &opaque, .objectToWorld = translation(3, 0, -5)}};
  FakeCommandList commandList;
  FrameResources resources;
  CountingFailureHandler handler;
  resources.draw(commandList, drawItems, {}, std::nullopt);
  CHECK(handler.failures == 0);
  const auto draws = recordedTranslations(commandList, kPbrPayloadBytes);
  REQUIRE(draws.size() == 3);
  CHECK(draws[0][0] == 1.0f);
  CHECK(draws[1][0] == 2.0f);
  CHECK(draws[2][0] == 3.0f);
}

TEST_CASE("drawFrame(): blended items sort by the Mesh's bounds centre, not the node origin",
          "[renderer][draw_order][transparency]") {
  // Same objectToWorld; the geometry of `nearMesh` sits 5 units toward the
  // camera from its origin, that of `farMesh` 5 units away from it.
  const Mesh nearMesh = fakeMesh({0.0f, 0.0f, 5.0f});
  const Mesh farMesh = fakeMesh({0.0f, 0.0f, -5.0f});
  const Material blend = fakePbrMaterial(MaterialAlphaMode::Blend);
  std::array<float, 16> tagNear = translation(0, 0, -20);
  std::array<float, 16> tagFar = translation(0, 0, -20);
  tagNear[13] = 1.0f;  // y tags which item was drawn; it does not change the z sort
  tagFar[13] = 2.0f;
  const std::vector<DrawItem> drawItems{{.mesh = &nearMesh, .material = &blend, .objectToWorld = tagNear},
                                        {.mesh = &farMesh, .material = &blend, .objectToWorld = tagFar}};
  FakeCommandList commandList;
  FrameResources resources;
  resources.draw(commandList, drawItems, {}, kCameraAtOrigin);

  std::vector<float> drawnTags;
  for (const auto& data : commandList.pushConstantData) {
    if (data.size() != kPbrPayloadBytes) continue;
    float objectToWorld[16];
    std::memcpy(objectToWorld, data.data(), sizeof(objectToWorld));
    drawnTags.push_back(objectToWorld[13]);
  }
  CHECK(drawnTags == std::vector<float>{2.0f, 1.0f});  // far (sort z -25) before near (sort z -15)
}

TEST_CASE("drawFrame(): the shadow pass skips blended casters; opaque and mask casters still cast (R8)",
          "[renderer][draw_order][transparency][shadow]") {
  const Mesh mesh = fakeMesh();
  const Material opaque = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const Material mask = fakePbrMaterial(MaterialAlphaMode::Mask);
  const Material blend = fakePbrMaterial(MaterialAlphaMode::Blend);
  const std::vector<DrawItem> drawItems{{.mesh = &mesh, .material = &blend, .objectToWorld = translation(1, 0, -3)},
                                        {.mesh = &mesh, .material = &opaque, .objectToWorld = translation(2, 0, -3)},
                                        {.mesh = &mesh, .material = &mask, .objectToWorld = translation(3, 0, -3)},
                                        {.mesh = &mesh, .material = &blend, .objectToWorld = translation(4, 0, -3)}};
  FakeCommandList commandList;
  FrameResources resources;
  resources.draw(commandList, drawItems, drawItems, kCameraAtOrigin);

  const auto shadowDraws = recordedTranslations(commandList, kShadowPayloadBytes);
  REQUIRE(shadowDraws.size() == 2);
  CHECK(shadowDraws[0][0] == 2.0f);
  CHECK(shadowDraws[1][0] == 3.0f);
  // Every item still draws in the main pass: 2 shadow + 4 main + 1 output transform.
  CHECK(recordedTranslations(commandList, kPbrPayloadBytes).size() == 4);
  CHECK(commandList.drawIndexedCounts.size() == 7);
}

TEST_CASE("drawFrame(): a blended draw item with no camera position trips the check",
          "[renderer][draw_order][transparency]") {
  const Mesh mesh = fakeMesh();
  const Material blend = fakePbrMaterial(MaterialAlphaMode::Blend);
  const std::vector<DrawItem> drawItems{{.mesh = &mesh, .material = &blend, .objectToWorld = translation(1, 0, -3)}};
  FakeCommandList commandList;
  FrameResources resources;
  CountingFailureHandler handler;
  resources.draw(commandList, drawItems, {}, std::nullopt);
  CHECK(handler.failures == 1);
}

// Plan 0066 M3a (ADR-0133 D3, extending ADR-0022): drawFrame() reports where it
// left its colour target (its finalColorState, whatever that is) and its depth
// (the scene draw pass's DepthAttachmentReadWrite) -- the states a later graph
// continues them from.
TEST_CASE("drawFrame(): returns its colour target's and depth's end states", "[renderer][end_states]") {
  const Mesh mesh = fakeMesh();
  const Material opaque = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const std::vector<DrawItem> drawItems{{.mesh = &mesh, .material = &opaque, .objectToWorld = translation(1, 0, -2)}};
  for (const auto finalColorState : {atlantis::rhi::ResourceState::PresentSource,
                                     atlantis::rhi::ResourceState::ColorAttachmentOutput,
                                     atlantis::rhi::ResourceState::ShaderRead}) {
    FakeCommandList commandList;
    FrameResources resources;
    const atlantis::renderer::FrameEndStates end =
        resources.draw(commandList, drawItems, {}, std::nullopt, finalColorState);
    CHECK(end.color == finalColorState);
    CHECK(end.depth == atlantis::rhi::ResourceState::DepthAttachmentReadWrite);
  }
}

TEST_CASE("drawFrame(): groups non-blended draws deterministically by Opaque-then-Mask, material, and mesh, and culls primary and shadow independently",
          "[renderer][draw_order][frustum_culling][state_sort]") {
  const atlantis::renderer::MeshLocalBounds unitBox{{-1.0f, -1.0f, -1.0f}, {1.0f, 1.0f, 1.0f}};
  const Mesh meshA(std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Vertex, 0),
                   std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Index, 0), 3, {0, 0, 0}, unitBox);
  const Mesh meshB(std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Vertex, 0),
                   std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Index, 0), 3, {0, 0, 0}, unitBox);
  const Material opaqueA = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const Material opaqueB = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const Material maskMat = fakePbrMaterial(MaterialAlphaMode::Mask);

  // 90 deg perspective looking down -Z (near 1, far 50).
  const std::array<float, 16> primaryClip{1, 0, 0, 0, 0, -1, 0, 0, 0, 0, -50.0f / 49.0f, -1, 0, 0, -50.0f / 49.0f, 0};
  // Orthographic shadow volume covering x/y in [-20, 20], z in [-50, 50] (includes behind-camera casters).
  const std::array<float, 16> shadowClip{1.0f / 20.0f, 0, 0, 0, 0, -1.0f / 20.0f, 0, 0,
                                         0, 0, -1.0f / 100.0f, 0, 0, 0, 0.5f, 1.0f};

  // Use y as an item ID tag (all y values stay well inside [-2, 2] at z = -10).
  auto tagged = [](float id, float x, float z) {
    auto m = translation(x, id * 0.01f, z);
    m[13] = id * 0.01f;
    return m;
  };
  const std::vector<DrawItem> drawItems{
      {.mesh = &meshB, .material = &maskMat, .objectToWorld = tagged(1, 0, -10)},   // visible mask
      {.mesh = &meshB, .material = &opaqueA, .objectToWorld = tagged(2, 0, -10)},   // visible opaqueA / meshB
      {.mesh = &meshA, .material = &opaqueB, .objectToWorld = tagged(3, 0, -10)},   // visible opaqueB / meshA
      {.mesh = &meshA, .material = &opaqueA, .objectToWorld = tagged(4, 0, -10)},   // visible opaqueA / meshA
      {.mesh = &meshA, .material = &opaqueA, .objectToWorld = tagged(5, 0, 10)},    // behind primary camera, INSIDE shadow
      {.mesh = &meshB, .material = &opaqueB, .objectToWorld = tagged(6, 0, -200)},  // outside BOTH primary and shadow
  };

  FakeCommandList commandList;
  FrameResources resources;
  Renderer renderer;
  const atlantis::renderer::FrameEndStates end = renderer.drawFrame(commandList, atlantis::renderer::FrameRenderParams{
      .colorTarget = resources.colorTarget,
      .depthTarget = resources.depthTarget,
      .cameraUniformBuffer = resources.cameraBuffer,
      .drawItems = drawItems,
      .finalColorState = atlantis::rhi::ResourceState::PresentSource,
      .hdrColorTarget = resources.hdrColorTarget,
      .fullscreenTriangleVertexBuffer = resources.fullscreenVertexBuffer,
      .fullscreenTriangleIndexBuffer = resources.fullscreenIndexBuffer,
      .outputTransformPipeline = resources.outputTransformPipeline,
      .outputTransformSampler = resources.outputTransformSampler,
      .shadowMap = resources.shadowMap,
      .shadowMapSampler = resources.shadowMapSampler,
      .shadowCastPipeline = resources.shadowCastPipeline,
      .shadowLightSpaceBuffer = resources.shadowLightSpaceBuffer,
      .shadowCasterDrawItems = drawItems,
      .cameraWorldPosition = kCameraAtOrigin,
      .primaryFrustumClip = primaryClip,
      .shadowFrustumClip = shadowClip,
  });

  CHECK(end.stats.primaryDrawn == 4U);
  CHECK(end.stats.primaryCulled == 2U);
  CHECK(end.stats.shadowCasterDrawn == 5U);
  CHECK(end.stats.shadowCasterCulled == 1U);

  auto extractIds = [&](std::size_t payloadBytes) {
    std::vector<int> ids;
    for (const auto& data : commandList.pushConstantData) {
      if (data.size() != payloadBytes) continue;
      float m[16];
      std::memcpy(m, data.data(), sizeof(m));
      ids.push_back(static_cast<int>(std::lround(m[13] * 100.0f)));
    }
    return ids;
  };

  // Primary: Opaque first (opaqueA seen before opaqueB; within opaqueA, meshB (rank 0) before meshA (rank 1)),
  // then Mask (id 1). Items 5 and 6 culled.
  CHECK(extractIds(kPbrPayloadBytes) == std::vector<int>{2, 4, 3, 1});
  // Shadow: items 1..5 visible (item 5 behind camera STILL casts shadow!), item 6 culled.
  // First-seen mesh order: meshB (rank 0: ids 1, 2), then meshA (rank 1: ids 3, 4, 5).
  CHECK(extractIds(kShadowPayloadBytes) == std::vector<int>{1, 2, 3, 4, 5});
  CHECK(end.stats.mainPassDrawCalls == 4U);
  CHECK(end.stats.shadowPassDrawCalls == 5U);
}

TEST_CASE("drawFrame(): hardware instancing coalesces contiguous >=2 runs, preserves Blend/single-item fallback, and breaks on capacity/alphaCutoff/aoExcluded",
          "[renderer][instancing]") {
  const Mesh meshA = fakeMesh();
  const Mesh meshB = fakeMesh();
  const Material opaqueA = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const Material opaqueB = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const Material blendMat = fakePbrMaterial(MaterialAlphaMode::Blend);

  FakePipeline instOpaqueA;
  FakePipeline instOpaqueB;
  FakePipeline instShadow;
  FakeBuffer instanceBuffer(atlantis::rhi::BufferPurpose::Vertex, 64U * 32U);

  const std::vector<DrawItem> drawItems{
      {.mesh = &meshA, .material = &opaqueA, .objectToWorld = translation(1, 0, -5)},
      {.mesh = &meshA, .material = &opaqueA, .objectToWorld = translation(2, 0, -5)},
      {.mesh = &meshA, .material = &opaqueA, .objectToWorld = translation(3, 0, -5)},
      {.mesh = &meshB, .material = &opaqueB, .objectToWorld = translation(4, 0, -5)},  // single -> push constant
      {.mesh = &meshA, .material = &blendMat, .objectToWorld = translation(5, 0, -10)},
      {.mesh = &meshA, .material = &blendMat, .objectToWorld = translation(6, 0, -8)},
  };
  const std::vector<atlantis::rhi::Pipeline*> instMainPipelines{
      &instOpaqueA, &instOpaqueA, &instOpaqueA, &instOpaqueB, nullptr, nullptr};

  SECTION("coalesces shadow and main passes and writes exact column-major matrices") {
    FakeCommandList cmd;
    FrameResources resources;
    Renderer renderer;
    const atlantis::renderer::InstancingInput instancing{
        .instanceBuffer = &instanceBuffer,
        .maxInstances = 32,
        .mainPipelinesByDrawItem = instMainPipelines,
        .shadowCastPipeline = &instShadow,
    };
    const auto end = renderer.drawFrame(cmd, atlantis::renderer::FrameRenderParams{
        .colorTarget = resources.colorTarget,
        .depthTarget = resources.depthTarget,
        .cameraUniformBuffer = resources.cameraBuffer,
        .drawItems = drawItems,
        .finalColorState = atlantis::rhi::ResourceState::PresentSource,
        .hdrColorTarget = resources.hdrColorTarget,
        .fullscreenTriangleVertexBuffer = resources.fullscreenVertexBuffer,
        .fullscreenTriangleIndexBuffer = resources.fullscreenIndexBuffer,
        .outputTransformPipeline = resources.outputTransformPipeline,
        .outputTransformSampler = resources.outputTransformSampler,
        .shadowMap = resources.shadowMap,
        .shadowMapSampler = resources.shadowMapSampler,
        .shadowCastPipeline = resources.shadowCastPipeline,
        .shadowLightSpaceBuffer = resources.shadowLightSpaceBuffer,
        .shadowCasterDrawItems = drawItems,
        .cameraWorldPosition = kCameraAtOrigin,
        .instancing = &instancing,
    });

    // Shadow: 3x meshA coalesced into 1 instanced draw + 1x meshB single draw (Blend skipped).
    CHECK(end.stats.shadowCasterDrawn == 4U);
    CHECK(end.stats.shadowPassDrawCalls == 2U);
    // Main: 3x (opaqueA, meshA) -> 1 instanced draw + 1x (opaqueB, meshB) single + 2x Blend single = 4 calls.
    CHECK(end.stats.primaryDrawn == 6U);
    CHECK(end.stats.mainPassDrawCalls == 4U);
    REQUIRE(cmd.instancedDraws.size() == 2U);
    CHECK(cmd.instancedDraws[0].instanceCount == 3U);
    CHECK(cmd.instancedDraws[0].firstInstance == 0U);
    CHECK(cmd.instancedDraws[1].instanceCount == 3U);
    CHECK(cmd.instancedDraws[1].firstInstance == 3U);
    CHECK(cmd.boundInstanceBuffers.size() == 2U);

    // Verify all 6 written matrices (3 shadow + 3 main) match item translations [1, 2, 3].
    const auto* floats = static_cast<const float*>(instanceBuffer.mappedData());
    for (std::uint32_t slot = 0; slot < 6U; ++slot) {
      CHECK(floats[slot * 16 + 12] == static_cast<float>((slot % 3U) + 1U));
    }
  }

  SECTION("falls back cleanly to single draws when maxInstances capacity is exhausted") {
    FakeCommandList cmd;
    FrameResources resources;
    Renderer renderer;
    const atlantis::renderer::InstancingInput smallInstancing{
        .instanceBuffer = &instanceBuffer,
        .maxInstances = 3,  // Fits shadow batch (3), forces main batch (3) to fall back to single draws.
        .mainPipelinesByDrawItem = instMainPipelines,
        .shadowCastPipeline = &instShadow,
    };
    const auto end = renderer.drawFrame(cmd, atlantis::renderer::FrameRenderParams{
        .colorTarget = resources.colorTarget,
        .depthTarget = resources.depthTarget,
        .cameraUniformBuffer = resources.cameraBuffer,
        .drawItems = drawItems,
        .finalColorState = atlantis::rhi::ResourceState::PresentSource,
        .hdrColorTarget = resources.hdrColorTarget,
        .fullscreenTriangleVertexBuffer = resources.fullscreenVertexBuffer,
        .fullscreenTriangleIndexBuffer = resources.fullscreenIndexBuffer,
        .outputTransformPipeline = resources.outputTransformPipeline,
        .outputTransformSampler = resources.outputTransformSampler,
        .shadowMap = resources.shadowMap,
        .shadowMapSampler = resources.shadowMapSampler,
        .shadowCastPipeline = resources.shadowCastPipeline,
        .shadowLightSpaceBuffer = resources.shadowLightSpaceBuffer,
        .shadowCasterDrawItems = drawItems,
        .cameraWorldPosition = kCameraAtOrigin,
        .instancing = &smallInstancing,
    });
    CHECK(end.stats.shadowPassDrawCalls == 2U);
    CHECK(end.stats.mainPassDrawCalls == 6U);
    REQUIRE(cmd.instancedDraws.size() == 1U);
  }

  SECTION("CSM Mask shadow batches break on alphaCutoff differences while coalescing matching runs") {
    atlantis::render_graph::test::FakeSampledTexture tex("albedo");
    FakeSampler sampler("s");
    Material maskA(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, &tex, &sampler,
                   {1, 1, 1, 1}, 1, 1, atlantis::renderer::MaterialEnvironmentBinding::None, nullptr, 0, 0, {0, 0, 0},
                   0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Mask, 0.3f);
    Material maskB(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, &tex, &sampler,
                   {1, 1, 1, 1}, 1, 1, atlantis::renderer::MaterialEnvironmentBinding::None, nullptr, 0, 0, {0, 0, 0},
                   0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Mask, 0.7f);
    const std::vector<DrawItem> maskItems{
        {.mesh = &meshA, .material = &maskA, .objectToWorld = translation(1, 0, 0)},
        {.mesh = &meshA, .material = &maskA, .objectToWorld = translation(2, 0, 0)},
        {.mesh = &meshA, .material = &maskB, .objectToWorld = translation(3, 0, 0)},
        {.mesh = &meshA, .material = &maskB, .objectToWorld = translation(4, 0, 0)},
    };
    FakeShadowMap atlas("csm");
    FakePipeline csmOpaque;
    FakePipeline csmMask;
    FakePipeline instCsmMask;
    const std::vector<atlantis::rhi::Pipeline*> singleMasks{&csmMask, &csmMask, &csmMask, &csmMask};
    const std::vector<atlantis::rhi::Pipeline*> instMasks{&instCsmMask, &instCsmMask, &instCsmMask, &instCsmMask};
    const std::array<float, 16> ortho{0.05f, 0, 0, 0, 0, 0.05f, 0, 0, 0, 0, 0.05f, 0, 0, 0, 0.5f, 1.0f};
    const atlantis::renderer::DirectionalShadowCascadeInput csm{
        .atlas = atlas,
        .opaquePipeline = csmOpaque,
        .cascadeViewProjections = {ortho, ortho, ortho, ortho},
        .tileSize = 512,
        .maskPipelinesByDrawItem = singleMasks,
    };
    FakeBuffer csmInstanceBuffer(atlantis::rhi::BufferPurpose::Vertex, 64U * 64U);
    const atlantis::renderer::InstancingInput instancing{
        .instanceBuffer = &csmInstanceBuffer,
        .maxInstances = 64,
        .cascadeMaskPipelinesByDrawItem = instMasks,
    };
    FakeCommandList cmd;
    FrameResources resources;
    Renderer renderer;
    const auto end = renderer.drawFrame(cmd, atlantis::renderer::FrameRenderParams{
        .colorTarget = resources.colorTarget,
        .depthTarget = resources.depthTarget,
        .cameraUniformBuffer = resources.cameraBuffer,
        .drawItems = maskItems,
        .finalColorState = atlantis::rhi::ResourceState::PresentSource,
        .hdrColorTarget = resources.hdrColorTarget,
        .fullscreenTriangleVertexBuffer = resources.fullscreenVertexBuffer,
        .fullscreenTriangleIndexBuffer = resources.fullscreenIndexBuffer,
        .outputTransformPipeline = resources.outputTransformPipeline,
        .outputTransformSampler = resources.outputTransformSampler,
        .shadowMap = resources.shadowMap,
        .shadowMapSampler = resources.shadowMapSampler,
        .shadowCastPipeline = resources.shadowCastPipeline,
        .shadowLightSpaceBuffer = resources.shadowLightSpaceBuffer,
        .shadowCasterDrawItems = maskItems,
        .cameraWorldPosition = kCameraAtOrigin,
        .directionalCascades = &csm,
        .instancing = &instancing,
    });
    // 4 cascades x 2 batches (2x maskA + 2x maskB) = 8 instanced shadow draws for 16 caster instances.
    CHECK(end.stats.shadowCasterDrawn == 16U);
    CHECK(end.stats.shadowPassDrawCalls == 8U);
    REQUIRE(cmd.instancedDraws.size() == 8U);
    for (const auto& draw : cmd.instancedDraws) {
      CHECK(draw.instanceCount == 2U);
    }
  }
}

TEST_CASE("drawFrame(): GPU skeletal skinning coalesces single-hero and crowd runs with 80B records and separates static items",
          "[renderer][skinning]") {
  const Mesh sharedMesh = fakeMesh();
  const Material opaqueMat = fakePbrMaterial(MaterialAlphaMode::Opaque);
  FakeBuffer skinBufA(atlantis::rhi::BufferPurpose::Vertex, 24U * 4U);
  FakeBuffer skinBufB(atlantis::rhi::BufferPurpose::Vertex, 24U * 4U);
  FakeBuffer skinInstBuf(atlantis::rhi::BufferPurpose::Vertex, sizeof(atlantis::renderer::SkinningInstanceRecord) * 32U);
  FakeBuffer jointPalette(atlantis::rhi::BufferPurpose::Storage, 48U * 64U);
  FakePipeline skinMainPipe;
  FakePipeline skinShadowPipe;

  // Mix 3 skinned crowd entities (skinBufA, different jointBase offsets), 1 single skinned hero (skinBufB),
  // and 1 static entity sharing the exact same Mesh* + Material*!
  const std::vector<DrawItem> drawItems{
      {.mesh = &sharedMesh, .material = &opaqueMat, .objectToWorld = translation(1, 0, -5), .skinBuffer = &skinBufA, .skinJointPaletteOffset = 13U},
      {.mesh = &sharedMesh, .material = &opaqueMat, .objectToWorld = translation(2, 0, -5), .skinBuffer = nullptr, .skinJointPaletteOffset = 0U},
      {.mesh = &sharedMesh, .material = &opaqueMat, .objectToWorld = translation(3, 0, -5), .skinBuffer = &skinBufA, .skinJointPaletteOffset = 26U},
      {.mesh = &sharedMesh, .material = &opaqueMat, .objectToWorld = translation(4, 0, -5), .skinBuffer = &skinBufB, .skinJointPaletteOffset = 39U},
      {.mesh = &sharedMesh, .material = &opaqueMat, .objectToWorld = translation(5, 0, -5), .skinBuffer = &skinBufA, .skinJointPaletteOffset = 52U},
  };
  const std::vector<atlantis::rhi::Pipeline*> skinMainPipes{
      &skinMainPipe, nullptr, &skinMainPipe, &skinMainPipe, &skinMainPipe};
  const atlantis::renderer::SkinningInput skinning{
      .instanceBuffer = &skinInstBuf,
      .maxInstances = 32U,
      .jointPaletteBuffer = &jointPalette,
      .mainPipelinesByDrawItem = skinMainPipes,
      .shadowCastPipeline = &skinShadowPipe,
  };

  FakeCommandList cmd;
  FrameResources resources;
  Renderer renderer;
  const auto end = renderer.drawFrame(cmd, atlantis::renderer::FrameRenderParams{
      .colorTarget = resources.colorTarget,
      .depthTarget = resources.depthTarget,
      .cameraUniformBuffer = resources.cameraBuffer,
      .drawItems = drawItems,
      .finalColorState = atlantis::rhi::ResourceState::PresentSource,
      .hdrColorTarget = resources.hdrColorTarget,
      .fullscreenTriangleVertexBuffer = resources.fullscreenVertexBuffer,
      .fullscreenTriangleIndexBuffer = resources.fullscreenIndexBuffer,
      .outputTransformPipeline = resources.outputTransformPipeline,
      .outputTransformSampler = resources.outputTransformSampler,
      .shadowMap = resources.shadowMap,
      .shadowMapSampler = resources.shadowMapSampler,
      .shadowCastPipeline = resources.shadowCastPipeline,
      .shadowLightSpaceBuffer = resources.shadowLightSpaceBuffer,
      .shadowCasterDrawItems = drawItems,
      .cameraWorldPosition = kCameraAtOrigin,
      .skinning = &skinning,
  });

  // Each pass: 3x skinBufA (1 instanced draw) + 1x static (1 push-constant draw) + 1x skinBufB hero (1 instanced draw) = 3 draws.
  CHECK(end.stats.primaryDrawn == 5U);
  CHECK(end.stats.mainPassDrawCalls == 3U);
  CHECK(end.stats.shadowCasterDrawn == 5U);
  CHECK(end.stats.shadowPassDrawCalls == 3U);
  REQUIRE(cmd.instancedDraws.size() == 4U);  // 2 shadow (3, 1) + 2 main (3, 1)
  CHECK(cmd.instancedDraws[0].instanceCount == 3U);
  CHECK(cmd.instancedDraws[1].instanceCount == 1U);
  CHECK(cmd.instancedDraws[2].instanceCount == 3U);
  CHECK(cmd.instancedDraws[3].instanceCount == 1U);
  CHECK(cmd.boundSecondaryVertexBuffers.size() == 4U);
  CHECK(cmd.boundStorageBuffers.size() >= 3U);

  const auto* recs = static_cast<const atlantis::renderer::SkinningInstanceRecord*>(skinInstBuf.mappedData());
  // First 3 shadow instances are the 3 skinBufA items with jointBase 13, 26, 52 and tx 1, 3, 5.
  CHECK(recs[0].jointBase == 13U);
  CHECK(recs[1].jointBase == 26U);
  CHECK(recs[2].jointBase == 52U);
  CHECK(recs[0].objectToWorld[12] == 1.0f);
  CHECK(recs[1].objectToWorld[12] == 3.0f);
  CHECK(recs[2].objectToWorld[12] == 5.0f);
  // 4th shadow instance is the single skinBufB hero with jointBase 39 and tx 4.
  CHECK(recs[3].jointBase == 39U);
  CHECK(recs[3].objectToWorld[12] == 4.0f);
}

TEST_CASE("computeDrawOrder(): 3-phase ordering places state-sorted Additive after back-to-front Blend",
          "[renderer][draw_order][transparency][spec0261]") {
  const std::vector<DrawSortInput> items{
      {.blended = false, .visible = true, .pipelineRank = 1, .materialRank = 2, .meshRank = 0, .additive = true},
      {.blended = true, .worldSortPoint = {0, 0, -2}, .visible = true},
      {.blended = false, .visible = true, .alphaMasked = true, .pipelineRank = 0, .materialRank = 0, .meshRank = 0},
      {.blended = false, .visible = true, .pipelineRank = 0, .materialRank = 1, .meshRank = 1, .additive = true},
      {.blended = false, .visible = true, .alphaMasked = false, .pipelineRank = 0, .materialRank = 0, .meshRank = 0},
      {.blended = true, .worldSortPoint = {0, 0, -9}, .visible = true},
      {.blended = false, .visible = true, .pipelineRank = 1, .materialRank = 2, .meshRank = 0, .additive = true},
      {.blended = false, .visible = false, .pipelineRank = 0, .materialRank = 0, .meshRank = 0, .additive = true},
  };
  // Phase 1: Opaque (4), Mask (2)
  // Phase 2: Blend back-to-front: 5 (z -9), 1 (z -2)
  // Phase 3: Additive state-sorted: 3 (pipe 0, mat 1), 0 (pipe 1, mat 2), 6 (pipe 1, mat 2, stable tie)
  CHECK(computeDrawOrder(items, kCameraAtOrigin) == Order{4, 2, 5, 1, 3, 0, 6});

  // Additive-only items do not require cameraWorldPosition.
  const std::vector<DrawSortInput> additiveOnly{
      {.visible = true, .pipelineRank = 0, .materialRank = 1, .meshRank = 0, .additive = true},
      {.visible = true, .pipelineRank = 0, .materialRank = 0, .meshRank = 0, .additive = true},
      {.visible = true, .pipelineRank = 0, .materialRank = 1, .meshRank = 0, .additive = true},
  };
  CountingFailureHandler handler;
  CHECK(computeDrawOrder(additiveOnly, std::nullopt) == Order{1, 0, 2});
  CHECK(handler.failures == 0);
}

TEST_CASE("drawFrame(): transparent hardware instancing coalesces Blend runs and Additive batches in Forward and DeferredBlend",
          "[renderer][instancing][transparency][spec0261]") {
  const Mesh mesh = fakeMesh();
  const Material opaqueMat = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const Material blendA = fakePbrMaterial(MaterialAlphaMode::Blend);
  const Material blendB = fakePbrMaterial(MaterialAlphaMode::Blend);
  const Material addA = fakePbrMaterial(MaterialAlphaMode::Additive);
  const Material addB = fakePbrMaterial(MaterialAlphaMode::Additive);

  // Depth layout for Blend: blendA(-10), blendA(-9) [contiguous run of 2], blendB(-5) [singleton], blendA(-2) [singleton].
  // Additive items interleaved across addA/addB at arbitrary depths collapse to 2 state-sorted batches (3x addA, 2x addB).
  const std::vector<DrawItem> drawItems{
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = translation(1, 0, -4)},
      {.mesh = &mesh, .material = &addA, .objectToWorld = translation(2, 0, -3)},
      {.mesh = &mesh, .material = &blendA, .objectToWorld = translation(3, 0, -2)},
      {.mesh = &mesh, .material = &addB, .objectToWorld = translation(4, 0, -7)},
      {.mesh = &mesh, .material = &blendA, .objectToWorld = translation(5, 0, -10)},
      {.mesh = &mesh, .material = &addA, .objectToWorld = translation(6, 0, -12)},
      {.mesh = &mesh, .material = &blendB, .objectToWorld = translation(7, 0, -5)},
      {.mesh = &mesh, .material = &addB, .objectToWorld = translation(8, 0, -1)},
      {.mesh = &mesh, .material = &blendA, .objectToWorld = translation(9, 0, -9)},
      {.mesh = &mesh, .material = &addA, .objectToWorld = translation(10, 0, -6)},
  };

  FakeBuffer instBuf(atlantis::rhi::BufferPurpose::Vertex, sizeof(float) * 16U * 32U);
  FakePipeline instBlendA, instAddA, instAddB;
  const std::vector<atlantis::rhi::Pipeline*> mainPipes{
      nullptr, &instAddA, &instBlendA, &instAddB, &instBlendA, &instAddA, nullptr, &instAddB, &instBlendA, &instAddA};
  const atlantis::renderer::InstancingInput instancing{
      .instanceBuffer = &instBuf,
      .maxInstances = 32U,
      .mainPipelinesByDrawItem = mainPipes,
  };

  // 1. Forward pass: 1 opaque draw + 1 instanced BlendA(2) + 1 single BlendB + 1 single BlendA +
  //    1 instanced AddA(3) + 1 instanced AddB(2) = 6 main draws for 10 visible items; 1 opaque shadow caster only.
  {
    FakeCommandList cmd;
    FrameResources resources;
    Renderer renderer;
    const auto end = renderer.drawFrame(cmd, atlantis::renderer::FrameRenderParams{
        .colorTarget = resources.colorTarget,
        .depthTarget = resources.depthTarget,
        .cameraUniformBuffer = resources.cameraBuffer,
        .drawItems = drawItems,
        .finalColorState = atlantis::rhi::ResourceState::PresentSource,
        .hdrColorTarget = resources.hdrColorTarget,
        .fullscreenTriangleVertexBuffer = resources.fullscreenVertexBuffer,
        .fullscreenTriangleIndexBuffer = resources.fullscreenIndexBuffer,
        .outputTransformPipeline = resources.outputTransformPipeline,
        .outputTransformSampler = resources.outputTransformSampler,
        .shadowMap = resources.shadowMap,
        .shadowMapSampler = resources.shadowMapSampler,
        .shadowCastPipeline = resources.shadowCastPipeline,
        .shadowLightSpaceBuffer = resources.shadowLightSpaceBuffer,
        .shadowCasterDrawItems = drawItems,
        .cameraWorldPosition = kCameraAtOrigin,
        .instancing = &instancing,
    });
    CHECK(end.stats.primaryDrawn == 10U);
    CHECK(end.stats.mainPassDrawCalls == 6U);
    CHECK(end.stats.shadowCasterDrawn == 1U);
    CHECK(end.stats.shadowPassDrawCalls == 1U);
    REQUIRE(cmd.instancedDraws.size() == 3U);
    CHECK(cmd.instancedDraws[0].instanceCount == 2U);  // BlendA (-10, -9)
    CHECK(cmd.instancedDraws[1].instanceCount == 3U);  // AddA (3 instances)
    CHECK(cmd.instancedDraws[2].instanceCount == 2U);  // AddB (2 instances)
  }

  // 2. DeferredBlend (drawBlends): exact same transparent coalescing after DeferredResolve.
  {
    FakeCommandList cmd;
    FrameResources resources;
    FakeTexture sampledDepth("sampled_depth", true);
    FakeHdrColorTarget rec0("r0"), rec1("r1"), rec2("r2"), blendHdr("deferred_blend_hdr");
    FakePipeline resolve, blendCopy;
    FakeSampler recSampler("rec_sampler");
    atlantis::renderer::DeferredFrameInput deferred{
        .records = {&rec0, &rec1, &rec2},
        .resolve = resolve,
        .recordSampler = recSampler,
        .constants = atlantis::renderer::DeferredFrameConstants{},
        .blendTarget = &blendHdr,
        .blendCopy = &blendCopy,
        .mixedMaterials = true,
    };
    Renderer renderer;
    const auto end = renderer.drawFrame(cmd, atlantis::renderer::FrameRenderParams{
        .colorTarget = resources.colorTarget,
        .depthTarget = sampledDepth,
        .cameraUniformBuffer = resources.cameraBuffer,
        .drawItems = drawItems,
        .finalColorState = atlantis::rhi::ResourceState::PresentSource,
        .hdrColorTarget = resources.hdrColorTarget,
        .fullscreenTriangleVertexBuffer = resources.fullscreenVertexBuffer,
        .fullscreenTriangleIndexBuffer = resources.fullscreenIndexBuffer,
        .outputTransformPipeline = resources.outputTransformPipeline,
        .outputTransformSampler = resources.outputTransformSampler,
        .shadowMap = resources.shadowMap,
        .shadowMapSampler = resources.shadowMapSampler,
        .shadowCastPipeline = resources.shadowCastPipeline,
        .shadowLightSpaceBuffer = resources.shadowLightSpaceBuffer,
        .shadowCasterDrawItems = {},
        .cameraWorldPosition = kCameraAtOrigin,
        .deferred = &deferred,
        .instancing = &instancing,
    });
    CHECK(end.stats.primaryDrawn == 10U);
    CHECK(end.stats.mainPassDrawCalls == 6U);
    REQUIRE(cmd.instancedDraws.size() == 3U);
    CHECK(cmd.instancedDraws[0].instanceCount == 2U);
    CHECK(cmd.instancedDraws[1].instanceCount == 3U);
    CHECK(cmd.instancedDraws[2].instanceCount == 2U);
  }
}

TEST_CASE("computeShadowCasterOrder(): groups by (pipelineRank, meshRank) stably while preserving pipelineRank=0 default",
          "[renderer][draw_order][shadows]") {
  using atlantis::renderer::computeShadowCasterOrder;
  using atlantis::renderer::ShadowCasterSortInput;
  using Order = std::vector<std::uint32_t>;

  // Interleaved standard (0), instanced (1), and skinned (2) shadow casters with unsorted meshRanks.
  const std::vector<ShadowCasterSortInput> casters{
      {.visible = true, .meshRank = 2, .pipelineRank = 0},
      {.visible = true, .meshRank = 1, .pipelineRank = 1},
      {.visible = true, .meshRank = 0, .pipelineRank = 0},
      {.visible = true, .meshRank = 0, .pipelineRank = 2},
      {.visible = true, .meshRank = 1, .pipelineRank = 1},
      {.visible = false, .meshRank = 0, .pipelineRank = 0},
      {.visible = true, .meshRank = 2, .pipelineRank = 0},
  };
  CHECK(computeShadowCasterOrder(casters) == Order{2, 0, 6, 1, 4, 3});
}

TEST_CASE("drawFrame(): pipeline-aware sorting eliminates interleaved instanced/non-instanced switches in main pass and 4-cascade CSM (Spec 0390)",
          "[renderer][draw_order][instancing][shadows]") {
  // Models HarborRush N1 after O2 static dedup: alternating single meshes and count=2 pairs sharing one PBR pipeline.
  const Mesh mSingle0 = fakeMesh();
  const Mesh mPairA = fakeMesh();
  const Mesh mSingle1 = fakeMesh();
  const Mesh mPairB = fakeMesh();
  const Mesh mSingle2 = fakeMesh();
  const Mesh mPairC = fakeMesh();
  const Mesh mFallbackSingle = fakeMesh();
  const Material opaqueMat = fakePbrMaterial(MaterialAlphaMode::Opaque);
  const Material blendMat = fakePbrMaterial(MaterialAlphaMode::Blend);

  FakePipeline instMain;
  FakePipeline csmOpaque;
  FakePipeline instCsmOpaque;
  FakeBuffer instanceBuffer(atlantis::rhi::BufferPurpose::Vertex, 64U * 128U);

  const std::vector<DrawItem> drawItems{
      {.mesh = &mSingle0, .material = &opaqueMat, .objectToWorld = translation(0, 0, -5)},
      {.mesh = &mPairA, .material = &opaqueMat, .objectToWorld = translation(1, 0, -5)},
      {.mesh = &mPairA, .material = &opaqueMat, .objectToWorld = translation(2, 0, -5)},
      {.mesh = &mSingle1, .material = &opaqueMat, .objectToWorld = translation(3, 0, -5)},
      {.mesh = &mPairB, .material = &opaqueMat, .objectToWorld = translation(4, 0, -5)},
      {.mesh = &mPairB, .material = &opaqueMat, .objectToWorld = translation(5, 0, -5)},
      {.mesh = &mSingle2, .material = &opaqueMat, .objectToWorld = translation(6, 0, -5)},
      {.mesh = &mPairC, .material = &opaqueMat, .objectToWorld = translation(7, 0, -5)},
      {.mesh = &mPairC, .material = &opaqueMat, .objectToWorld = translation(8, 0, -5)},
      // count==1 with non-null instanced pipeline: must fall back and stay grouped with standard opaque draws.
      {.mesh = &mFallbackSingle, .material = &opaqueMat, .objectToWorld = translation(9, 0, -5)},
      {.mesh = &mSingle0, .material = &blendMat, .objectToWorld = translation(10, 0, -4)},
      {.mesh = &mSingle0, .material = &blendMat, .objectToWorld = translation(11, 0, -9)},
  };
  const std::vector<atlantis::rhi::Pipeline*> instMainPipelines{
      nullptr, &instMain, &instMain, nullptr, &instMain, &instMain, nullptr, &instMain, &instMain, &instMain,
      nullptr, nullptr};

  FakeShadowMap atlas("csm");
  const std::array<float, 16> ortho{0.05f, 0, 0, 0, 0, 0.05f, 0, 0, 0, 0, 0.05f, 0, 0, 0, 0.5f, 1.0f};
  const atlantis::renderer::DirectionalShadowCascadeInput csm{
      .atlas = atlas,
      .opaquePipeline = csmOpaque,
      .cascadeViewProjections = {ortho, ortho, ortho, ortho},
      .tileSize = 512,
  };
  const atlantis::renderer::InstancingInput instancing{
      .instanceBuffer = &instanceBuffer,
      .maxInstances = 128,
      .mainPipelinesByDrawItem = instMainPipelines,
      .cascadeOpaquePipeline = &instCsmOpaque,
  };

  FakeCommandList cmd;
  FrameResources resources;
  Renderer renderer;
  const auto end = renderer.drawFrame(cmd, atlantis::renderer::FrameRenderParams{
      .colorTarget = resources.colorTarget,
      .depthTarget = resources.depthTarget,
      .cameraUniformBuffer = resources.cameraBuffer,
      .drawItems = drawItems,
      .finalColorState = atlantis::rhi::ResourceState::PresentSource,
      .hdrColorTarget = resources.hdrColorTarget,
      .fullscreenTriangleVertexBuffer = resources.fullscreenVertexBuffer,
      .fullscreenTriangleIndexBuffer = resources.fullscreenIndexBuffer,
      .outputTransformPipeline = resources.outputTransformPipeline,
      .outputTransformSampler = resources.outputTransformSampler,
      .shadowMap = resources.shadowMap,
      .shadowMapSampler = resources.shadowMapSampler,
      .shadowCastPipeline = resources.shadowCastPipeline,
      .shadowLightSpaceBuffer = resources.shadowLightSpaceBuffer,
      .shadowCasterDrawItems = drawItems,
      .cameraWorldPosition = kCameraAtOrigin,
      .directionalCascades = &csm,
      .instancing = &instancing,
  });

  // Shadow: 4 cascades x (4 single + 3 instanced pairs = 7 draws) = 28 draws for 40 casters.
  CHECK(end.stats.shadowCasterDrawn == 40U);
  CHECK(end.stats.shadowPassDrawCalls == 28U);
  // Main: 4 single opaque + 3 instanced opaque pairs + 2 Blend draws = 9 draws for 12 items.
  CHECK(end.stats.primaryDrawn == 12U);
  CHECK(end.stats.mainPassDrawCalls == 9U);

  // Count distinct contiguous pipeline runs across shadow & main opaque passes (before Spec 0390: 24 shadow + 6 main).
  std::uint32_t csmShadowBinds = 0U;
  std::uint32_t mainOpaqueTransitions = 0U;
  const atlantis::rhi::Pipeline* prevMain = nullptr;
  for (const atlantis::rhi::Pipeline* p : cmd.boundPipelines) {
    if (p == &csmOpaque || p == &instCsmOpaque) {
      ++csmShadowBinds;
    } else if (p == &opaqueMat.pipeline() || p == &instMain) {
      if (p != prevMain) {
        ++mainOpaqueTransitions;
        prevMain = p;
      }
    }
  }
  CHECK(csmShadowBinds == 8U);         // Exactly 2 per cascade (1 non-instanced + 1 instanced), zero ping-pong.
  CHECK(mainOpaqueTransitions == 2U);  // Exactly 1 non-instanced run (incl. count==1 fallback) + 1 instanced run.

  // Verify Blend back-to-front ordering (-9 before -4) stayed intact.
  const auto mainTranslations = recordedTranslations(cmd, kPbrPayloadBytes);
  REQUIRE(mainTranslations.size() >= 6U);
  CHECK(mainTranslations[mainTranslations.size() - 2U][1] == -9.0f);
  CHECK(mainTranslations[mainTranslations.size() - 1U][1] == -4.0f);
}
