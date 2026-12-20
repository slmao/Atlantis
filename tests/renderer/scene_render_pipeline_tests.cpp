#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/renderer/temporal_reprojection.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include "fake_command_list.h"

#include <array>
#include <cmath>
#include <memory>
#include <type_traits>
#include <vector>

namespace {

using atlantis::render_graph::test::FakeBuffer;
using atlantis::render_graph::test::FakeCommandList;
using atlantis::render_graph::test::FakeHdrColorTarget;
using atlantis::render_graph::test::FakePipeline;
using atlantis::render_graph::test::FakeRenderTarget;
using atlantis::render_graph::test::FakeSampledTexture;
using atlantis::render_graph::test::FakeSampler;
using atlantis::render_graph::test::FakeShadowMap;
using atlantis::render_graph::test::FakeTexture;
using atlantis::renderer::DeferredFrameConstants;
using atlantis::renderer::DeferredFrameInput;
using atlantis::renderer::DeferredKey;
using atlantis::renderer::DrawItem;
using atlantis::renderer::FrameRenderParams;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialAlphaMode;
using atlantis::renderer::MaterialEnvironmentBinding;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::Renderer;
using atlantis::renderer::SceneRenderPipeline;
using atlantis::renderer::SceneRenderView;
using atlantis::renderer::ViewEffectsSettings;

constexpr std::array<float, 16> kIdentity{
    1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};

}  // namespace

TEST_CASE("SceneRenderPipeline and SceneRenderView enforce move-only ownership semantics", "[renderer][pipeline]") {
  STATIC_REQUIRE_FALSE(std::is_copy_constructible_v<SceneRenderPipeline>);
  STATIC_REQUIRE_FALSE(std::is_copy_assignable_v<SceneRenderPipeline>);
  STATIC_REQUIRE(std::is_move_constructible_v<SceneRenderPipeline>);
  STATIC_REQUIRE(std::is_move_assignable_v<SceneRenderPipeline>);

  STATIC_REQUIRE_FALSE(std::is_copy_constructible_v<SceneRenderView>);
  STATIC_REQUIRE_FALSE(std::is_copy_assignable_v<SceneRenderView>);
  STATIC_REQUIRE(std::is_move_constructible_v<SceneRenderView>);
  STATIC_REQUIRE(std::is_move_assignable_v<SceneRenderView>);

  SceneRenderView view;
  CHECK_FALSE(view.hasExtendedPeakResidency());
  CHECK(view.liveDeferredOccupiedBytes() == 0);
  view.deferredLiveBytes = 1024;
  view.planarResources.colorBytes = 2048;
  CHECK(view.hasExtendedPeakResidency());
  CHECK(view.liveDeferredOccupiedBytes() == 3072);
  view.instanceCapacity = 1024;
  view.retire();
  CHECK_FALSE(view.hasExtendedPeakResidency());
  CHECK(view.liveDeferredOccupiedBytes() == 0);
  CHECK(view.instanceBuffer == nullptr);
  CHECK(view.instanceCapacity == 0);

  // Spec 0247 / ADR 0288 D1: withInstanceStream appends 64B column-major matrix at locations 4..7.
  const atlantis::rhi::VertexInputLayout base{32,
                                              {{0, 0, atlantis::rhi::VertexAttributeFormat::Float3},
                                               {1, 12, atlantis::rhi::VertexAttributeFormat::Float2},
                                               {2, 20, atlantis::rhi::VertexAttributeFormat::Float3}}};
  const auto instancedLayout = SceneRenderPipeline::withInstanceStream(base);
  CHECK(instancedLayout.strideBytes == 32);
  CHECK(instancedLayout.attributes == base.attributes);
  CHECK(instancedLayout.instanceStrideBytes == 64);
  REQUIRE(instancedLayout.instanceAttributes.size() == 4);
  for (std::uint32_t i = 0; i < 4; ++i) {
    CHECK(instancedLayout.instanceAttributes[i].location == 4U + i);
    CHECK(instancedLayout.instanceAttributes[i].offsetBytes == i * 16U);
    CHECK(instancedLayout.instanceAttributes[i].format == atlantis::rhi::VertexAttributeFormat::Float4);
  }
}

TEST_CASE("SceneRenderPipeline deferred refusal, shader selection, and AO disposition rules", "[renderer][pipeline]") {
  ViewEffectsSettings effects{};
  CHECK(SceneRenderPipeline::deferredRefusal(effects, {0, 1080}) == "extent");
  CHECK(SceneRenderPipeline::deferredRefusal(effects, {1920, 0}) == "extent");
  CHECK(SceneRenderPipeline::deferredRefusal(effects, {1921, 1080}) == "extent");
  CHECK(SceneRenderPipeline::deferredRefusal(effects, {1920, 1080}).empty());

  effects.screenSpaceDiffuseGi = true;
  effects.depthOfField.active = true;
  CHECK(SceneRenderPipeline::deferredRefusal(effects, {1920, 1080}) == "effect-ssgi-dof");
  effects.depthOfField.active = false;
  CHECK(SceneRenderPipeline::deferredRefusal(effects, {1920, 1080}).empty());

  CHECK(SceneRenderPipeline::describeAo(false, nullptr) == "off");
  CHECK(SceneRenderPipeline::describeAo(true, nullptr) == "none");

  CHECK(SceneRenderPipeline::isSrgbFormat(atlantis::rhi::Format::Bgra8Srgb));
  CHECK(SceneRenderPipeline::isSrgbFormat(atlantis::rhi::Format::Rgba8Srgb));
  CHECK_FALSE(SceneRenderPipeline::isSrgbFormat(atlantis::rhi::Format::Bgra8Unorm));
  CHECK_FALSE(SceneRenderPipeline::isSrgbFormat(atlantis::rhi::Format::Rgba8Unorm));

  DeferredKey a{.extent = {1280, 720}, .scene = 1, .blend = false, .lighting = 1};
  DeferredKey b = a;
  CHECK(a == b);
  b.lighting = 3;
  CHECK(a != b);

  FakeSampledTexture tex("t");
  FakeSampler sampler("s");
  Material pbrPlain(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, &tex, &sampler);
  CHECK(SceneRenderPipeline::deferredMaterialShader(pbrPlain, false) == "deferred/records_0");

  Material pbrAll(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, &tex, &sampler,
                  {1, 1, 1, 1}, 1, 1, MaterialEnvironmentBinding::Ibl, &tex, 0, 0, {0, 0, 0}, 0, 0, 0, {0, 0, 0},
                  MaterialAlphaMode::Opaque, 0, &tex, &tex, &tex);
  CHECK(SceneRenderPipeline::deferredMaterialShader(pbrAll, false) == "deferred/records_7");

  Material litMat(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::ObjectToWorldOnly, &tex, &sampler);
  litMat.setLitTextured();
  CHECK(SceneRenderPipeline::deferredMaterialShader(litMat, false) == "deferred/passthrough/lit_textured");
  CHECK(SceneRenderPipeline::deferredMaterialShader(litMat, true) ==
        "deferred/passthrough/local_shadow/lit_textured");
}

TEST_CASE("Renderer pure temporal reprojection math preserves invariants", "[renderer][pipeline][math]") {
  CHECK(atlantis::renderer::temporalHalton(1, 2) == Catch::Approx(0.5f));
  CHECK(atlantis::renderer::temporalHalton(2, 2) == Catch::Approx(0.25f));
  CHECK(atlantis::renderer::temporalHalton(2, 3) == Catch::Approx(2.0f / 3.0f));

  const auto same = atlantis::renderer::previousClipFromView(kIdentity, kIdentity, {0.0f, 0.0f, 0.0f});
  CHECK(same == kIdentity);

  auto moved = kIdentity;
  moved[12] = 0.5f;
  CHECK_FALSE(atlantis::renderer::temporalCut(kIdentity, moved, kIdentity, kIdentity));
  moved[12] = 1.5f;
  CHECK(atlantis::renderer::temporalCut(kIdentity, moved, kIdentity, kIdentity));

  const auto scaled = atlantis::renderer::temporalFrustumClip(kIdentity, 1920.0f, 1080.0f);
  CHECK(scaled[0] < 1.0f);
  CHECK(scaled[5] < 1.0f);
  CHECK(scaled[10] == Catch::Approx(1.0f));
}

TEST_CASE("Renderer pure planar reflection surface and frustum math", "[renderer][pipeline][math]") {
  const std::array<std::array<float, 3>, 4> quad{{{0, 0, 0}, {2, 0, 0}, {2, 2, 0}, {0, 2, 0}}};
  const std::array<std::uint32_t, 6> indices{0, 1, 2, 0, 2, 3};
  const auto surface = atlantis::renderer::findPlanarSurface(quad, indices);
  REQUIRE(surface.has_value());
  CHECK(surface->minimum[0] == Catch::Approx(0.0f));
  CHECK(surface->maximum[1] == Catch::Approx(2.0f));

  const std::array<std::array<float, 3>, 4> bent{{{0, 0, 0}, {2, 0, 0}, {2, 2, 0}, {0, 2, 1}}};
  CHECK_FALSE(atlantis::renderer::findPlanarSurface(bent, indices).has_value());

  const auto viewProj = atlantis::renderer::cameraViewProjection(kIdentity, kIdentity);
  CHECK(viewProj == kIdentity);
  CHECK(atlantis::renderer::overlapsPlanarFrustum(kIdentity, kIdentity, {-0.5f, -0.5f, 0.1f}, {0.5f, 0.5f, 0.9f}));
  CHECK_FALSE(atlantis::renderer::overlapsPlanarFrustum(kIdentity, kIdentity, {5.0f, 5.0f, 0.1f}, {6.0f, 6.0f, 0.9f}));
}

TEST_CASE("FrameRenderParams matches legacy positional drawFrame and supports DeferredFrameInput & opaqueOnly",
          "[renderer][pipeline][draw_frame]") {
  Mesh mesh(std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Vertex, 0),
            std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Index, 0), 6);
  Material opaqueMat(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit);
  Material blendMat(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, nullptr, nullptr,
                    {1, 1, 1, 0.5f}, 0.0f, 0.5f, MaterialEnvironmentBinding::None, nullptr, 0, 0,
                    {0, 0, 0}, 0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Blend);
  const std::array<DrawItem, 2> items{{
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = kIdentity},
      {.mesh = &mesh, .material = &blendMat, .objectToWorld = kIdentity},
  }};

  FakeRenderTarget color("color");
  FakeTexture depth("depth");
  FakeTexture sampledDepth("sampled_depth", true);
  FakeHdrColorTarget hdr("hdr");
  FakeBuffer camera(atlantis::rhi::BufferPurpose::Uniform, 0);
  FakeBuffer vertices(atlantis::rhi::BufferPurpose::Vertex, 0);
  FakeBuffer indices(atlantis::rhi::BufferPurpose::Index, 0);
  FakePipeline output, shadowCast, resolve;
  FakeSampler sampler("point");
  FakeShadowMap shadow("shadow");

  FakeCommandList positionalCmd, paramsCmd;
  const auto posEnd = Renderer{}.drawFrame(positionalCmd, color, depth, camera, items,
      atlantis::rhi::ResourceState::PresentSource, hdr, vertices, indices, output, sampler, 0.0f, nullptr, nullptr,
      shadow, sampler, shadowCast, camera, {}, std::array{0.0f, 0.0f, 5.0f}, nullptr, nullptr, nullptr, nullptr,
      nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, true);
  const auto structEnd = Renderer{}.drawFrame(paramsCmd, FrameRenderParams{
      .colorTarget = color,
      .depthTarget = depth,
      .cameraUniformBuffer = camera,
      .drawItems = items,
      .finalColorState = atlantis::rhi::ResourceState::PresentSource,
      .hdrColorTarget = hdr,
      .fullscreenTriangleVertexBuffer = vertices,
      .fullscreenTriangleIndexBuffer = indices,
      .outputTransformPipeline = output,
      .outputTransformSampler = sampler,
      .outputTransformExposureCompensationEv = 0.0f,
      .shadowMap = shadow,
      .shadowMapSampler = sampler,
      .shadowCastPipeline = shadowCast,
      .shadowLightSpaceBuffer = camera,
      .shadowCasterDrawItems = {},
      .cameraWorldPosition = std::array{0.0f, 0.0f, 5.0f},
      .blackSkyBackground = true,
  });
  CHECK(posEnd.color == structEnd.color);
  CHECK(posEnd.depth == structEnd.depth);
  CHECK(positionalCmd.drawIndexedCounts == paramsCmd.drawIndexedCounts);
  REQUIRE(paramsCmd.drawIndexedCounts == std::vector<std::uint32_t>{6, 6, 3});

  // opaqueOnly skips Blend items on Forward path (ADR 0222 probe arm).
  FakeCommandList opaqueCmd;
  static_cast<void>(Renderer{}.drawFrame(opaqueCmd, FrameRenderParams{
      .colorTarget = color,
      .depthTarget = depth,
      .cameraUniformBuffer = camera,
      .drawItems = items,
      .finalColorState = atlantis::rhi::ResourceState::PresentSource,
      .hdrColorTarget = hdr,
      .fullscreenTriangleVertexBuffer = vertices,
      .fullscreenTriangleIndexBuffer = indices,
      .outputTransformPipeline = output,
      .outputTransformSampler = sampler,
      .shadowMap = shadow,
      .shadowMapSampler = sampler,
      .shadowCastPipeline = shadowCast,
      .shadowLightSpaceBuffer = camera,
      .shadowCasterDrawItems = {},
      .cameraWorldPosition = std::array{0.0f, 0.0f, 5.0f},
      .opaqueOnly = true,
  }));
  CHECK(opaqueCmd.drawIndexedCounts == std::vector<std::uint32_t>{6, 3});

  // DeferredFrameInput records OpaqueRecords + DeferredResolve + output_transform unconditionally.
  FakeHdrColorTarget rec0("r0"), rec1("r1"), rec2("r2");
  DeferredFrameInput deferred{
      .records = {&rec0, &rec1, &rec2},
      .resolve = resolve,
      .recordSampler = sampler,
      .constants = DeferredFrameConstants{},
      .mixedMaterials = true,
  };
  FakeCommandList deferredCmd;
  static_cast<void>(Renderer{}.drawFrame(deferredCmd, FrameRenderParams{
      .colorTarget = color,
      .depthTarget = sampledDepth,
      .cameraUniformBuffer = camera,
      .drawItems = items,
      .finalColorState = atlantis::rhi::ResourceState::PresentSource,
      .hdrColorTarget = hdr,
      .fullscreenTriangleVertexBuffer = vertices,
      .fullscreenTriangleIndexBuffer = indices,
      .outputTransformPipeline = output,
      .outputTransformSampler = sampler,
      .shadowMap = shadow,
      .shadowMapSampler = sampler,
      .shadowCastPipeline = shadowCast,
      .shadowLightSpaceBuffer = camera,
      .shadowCasterDrawItems = {},
      .cameraWorldPosition = std::array{0.0f, 0.0f, 5.0f},
      .deferred = &deferred,
  }));
  // 1 opaque record draw (6), 1 DeferredResolve fullscreen (3), 1 output_transform fullscreen (3).
  CHECK(deferredCmd.drawIndexedCounts == std::vector<std::uint32_t>{6, 3, 3});
}

TEST_CASE("Spec 0228 R1/R2: classifyDeferredAo includes Mask PbrDirectLit+Ibl on Main depth",
          "[renderer][pipeline][deferred][ao][spec0228]") {
  FakeSampledTexture tex("t");
  FakeSampler sampler("s");
  Mesh mesh(std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Vertex, 64),
            std::make_unique<FakeBuffer>(atlantis::rhi::BufferPurpose::Index, 24), 6);

  Material opaqueIbl(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, &tex, &sampler,
                     {1, 1, 1, 1}, 0.0f, 0.5f, MaterialEnvironmentBinding::Ibl, nullptr, 0, 0, {0, 0, 0}, 0, 0, 0,
                     {0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f);
  Material maskIbl(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, &tex, &sampler,
                   {1, 1, 1, 1}, 0.0f, 0.5f, MaterialEnvironmentBinding::Ibl, nullptr, 0, 0, {0, 0, 0}, 0, 0, 0,
                   {0, 0, 0}, MaterialAlphaMode::Mask, 0.5f);
  Material blendIbl(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, &tex, &sampler,
                    {1, 1, 1, 0.5f}, 0.0f, 0.5f, MaterialEnvironmentBinding::Ibl, nullptr, 0, 0, {0, 0, 0}, 0, 0, 0,
                    {0, 0, 0}, MaterialAlphaMode::Blend, 0.0f);
  Material additiveIbl(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrDirectLit, &tex, &sampler,
                       {0, 0, 0, 0.8f}, 0.0f, 0.5f, MaterialEnvironmentBinding::Ibl, nullptr, 0, 0, {0, 0, 0}, 0, 0, 0,
                       {4, 2, 1}, MaterialAlphaMode::Additive, 0.0f);
  Material clearcoat(std::make_unique<FakePipeline>(), MaterialPushConstantLayout::PbrClearcoat, &tex, &sampler,
                     {1, 1, 1, 1}, 0.0f, 0.5f, MaterialEnvironmentBinding::Ibl, nullptr, 1.0f, 0.1f, {0, 0, 0}, 0, 0,
                     0, {0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f);

  atlantis::renderer::ViewCameraState camera{};
  camera.view = kIdentity;
  camera.projection = kIdentity;
  camera.worldMatrix = kIdentity;

  atlantis::renderer::DeferredAoDraws draws;

  // 1. Opaque + Mask + Blend + Additive PbrDirectLit+Ibl: Opaque and Mask receive AO; Blend/Additive do not; Main depth reused.
  const std::array<DrawItem, 4> opaqueMaskBlendAdditive{{
      {.mesh = &mesh, .material = &opaqueIbl, .objectToWorld = kIdentity},
      {.mesh = &mesh, .material = &maskIbl, .objectToWorld = kIdentity},
      {.mesh = &mesh, .material = &blendIbl, .objectToWorld = kIdentity},
      {.mesh = &mesh, .material = &additiveIbl, .objectToWorld = kIdentity},
  }};
  SceneRenderPipeline::classifyDeferredAo(draws, opaqueMaskBlendAdditive, camera, false);
  CHECK(draws.receivers == std::vector<std::uint8_t>{1, 1, 0, 0});
  CHECK(draws.depthMode == atlantis::renderer::DeferredAoDepth::Main);
  CHECK(draws.depthCasters.empty());
  const std::array<DrawItem, 1> additiveOnly{{
      {.mesh = &mesh, .material = &additiveIbl, .objectToWorld = kIdentity},
  }};
  CHECK_FALSE(SceneRenderPipeline::supportsDeferredGi(additiveOnly));

  // 2. Mask-only PbrDirectLit+Ibl scene still receives AO on Main depth.
  const std::array<DrawItem, 1> maskOnly{{
      {.mesh = &mesh, .material = &maskIbl, .objectToWorld = kIdentity},
  }};
  SceneRenderPipeline::classifyDeferredAo(draws, maskOnly, camera, false);
  CHECK(draws.receivers == std::vector<std::uint8_t>{1});
  CHECK(draws.depthMode == atlantis::renderer::DeferredAoDepth::Main);
  CHECK(draws.depthCasters.empty());

  // 3. Visible non-PbrDirectLit passthrough keeps Filtered depth with Opaque-only casters (position-only prepass).
  const std::array<DrawItem, 3> withPassthrough{{
      {.mesh = &mesh, .material = &opaqueIbl, .objectToWorld = kIdentity},
      {.mesh = &mesh, .material = &maskIbl, .objectToWorld = kIdentity},
      {.mesh = &mesh, .material = &clearcoat, .objectToWorld = kIdentity},
  }};
  SceneRenderPipeline::classifyDeferredAo(draws, withPassthrough, camera, false);
  CHECK(draws.receivers == std::vector<std::uint8_t>{1, 1, 0});
  CHECK(draws.depthMode == atlantis::renderer::DeferredAoDepth::Filtered);
  CHECK(draws.depthCasters == std::vector<std::uint32_t>{0, 2});
}

TEST_CASE("SceneRenderPipeline::withSkinnedInstanceStream appends 80B binding 1 and 24B binding 2 layouts",
          "[renderer][pipeline][skinning]") {
  const atlantis::rhi::VertexInputLayout base{
      60U,
      {
          {0U, 0U, atlantis::rhi::VertexAttributeFormat::Float3},
          {1U, 24U, atlantis::rhi::VertexAttributeFormat::Float2},
          {2U, 32U, atlantis::rhi::VertexAttributeFormat::Float3},
          {3U, 44U, atlantis::rhi::VertexAttributeFormat::Float4},
      }};
  const auto skinned = SceneRenderPipeline::withSkinnedInstanceStream(base);
  CHECK(skinned.strideBytes == 60U);
  CHECK(skinned.attributes == base.attributes);
  CHECK(skinned.instanceStrideBytes == sizeof(atlantis::renderer::SkinningInstanceRecord));
  REQUIRE(skinned.instanceAttributes.size() == 5U);
  CHECK(skinned.instanceAttributes[4].location == 8U);
  CHECK(skinned.instanceAttributes[4].offsetBytes == 64U);
  CHECK(skinned.instanceAttributes[4].format == atlantis::rhi::VertexAttributeFormat::Uint);
  CHECK(skinned.secondaryVertexStrideBytes == 24U);
  REQUIRE(skinned.secondaryVertexAttributes.size() == 2U);
  CHECK(skinned.secondaryVertexAttributes[0].location == 9U);
  CHECK(skinned.secondaryVertexAttributes[0].offsetBytes == 0U);
  CHECK(skinned.secondaryVertexAttributes[0].format == atlantis::rhi::VertexAttributeFormat::Uint16x4);
  CHECK(skinned.secondaryVertexAttributes[1].location == 10U);
  CHECK(skinned.secondaryVertexAttributes[1].offsetBytes == 8U);
  CHECK(skinned.secondaryVertexAttributes[1].format == atlantis::rhi::VertexAttributeFormat::Float4);
}
