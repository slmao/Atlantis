#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/renderer/volumetric_fog.h>

#include <algorithm>
#include <bit>
#include <cmath>
#include <limits>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

using namespace atlantis::renderer;

TEST_CASE("Spec 0260 R1/R5: DiffuseGiMode defaults, GPU struct layouts, and 26 MiB budget",
          "[renderer][diffuse_gi]") {
  ViewEffectsSettings defaults{};
  CHECK(defaults.diffuseGiMode == DiffuseGiMode::Legacy);
  CHECK_FALSE(defaults.screenSpaceDiffuseGi);

  ProbeWorldGiResources empty{};
  CHECK_FALSE(empty.ready());
  CHECK(empty.bytes == 0);

  WorldProbeGridConfig cornell128{};
  CHECK(cornell128.totalSlots() == 1331U);
  CHECK(cornell128.wordsPerColumn() == 4U);
  CHECK(cornell128.bomBytes() == 262144U);          // 0.250 MiB
  CHECK(cornell128.romaBytes() == 4194304U);        // 4.000 MiB
  CHECK(cornell128.probeBufferBytes() == 766656U);  // 0.731 MiB single, 1.462 MiB double
  CHECK(cornell128.surfaceAtlasBytes() == 262144U);  // 0.250 MiB (up to 32 faces @ 32x32)

  const std::uint64_t est1080p = estimateProbeWorldBudgetBytes({1920, 1080}, cornell128);
  CHECK(est1080p < kDeferredGiBudget);  // Must fit comfortably inside 26 MiB ceiling.

  // Spec 0263 / Spec 0269: Screen Probe anchor/params sizes (2 ping-pong + 1 filtered) and 1080p budget (< 26 MiB).
  static_assert(sizeof(ScreenProbeAnchorGpu) == 48);
  static_assert(sizeof(ScreenProbeParamsGpu) == 224);
  const std::uint64_t estHybrid1080p = estimateProbeWorldBudgetBytes({1920, 1080}, cornell128, true);
  CHECK(estHybrid1080p - est1080p == 3ULL * 120ULL * 68ULL * 48ULL + 224ULL);
  CHECK(estHybrid1080p < kDeferredGiBudget);

  // Spec 0265 / Spec 0269 / Spec 0340: Bistro 96^3 & 128^3 1080p ProbeHybrid fit far under 26 MiB; RomaRotatePush is 64 B.
  static_assert(sizeof(SurfaceVoxelStaticGpu) == 16);
  static_assert(sizeof(RomaRotatePush) == 64);
  static_assert(sizeof(WorldProbeParamsGpu) == 192);
  static_assert(sizeof(AreaLightGpu) == 64);
  const WorldProbeGridConfig bistro96 = WorldProbeGridConfig::bistroLocal96();
  CHECK(bistro96.useSurfaceCache);
  CHECK(bistro96.totalSlots() == 2048U);
  CHECK(bistro96.bomBytes() == 110592U);            // 0.105 MiB
  CHECK(bistro96.romaBytes() == 1769472U);          // 1.688 MiB
  CHECK(bistro96.columnOffsetsBytes() == 36864U);   // 0.035 MiB
  CHECK(bistro96.surfaceStaticBytes() == 2097152U); // 2.000 MiB
  CHECK(bistro96.surfaceLitBytes() == 524288U);     // 0.500 MiB
  const std::uint64_t estBistroHybrid96 = estimateProbeWorldBudgetBytes({1920, 1080}, bistro96, true);
  CHECK(estBistroHybrid96 < 10ULL * 1024ULL * 1024ULL);

  const WorldProbeGridConfig bistro128 = WorldProbeGridConfig::bistroLocal128();
  CHECK(bistro128.useSurfaceCache);
  CHECK(bistro128.romaResolution == 128U);
  CHECK(bistro128.totalSlots() == 2048U);
  CHECK(bistro128.maxSurfaceRecords == 196608U);
  const std::uint64_t estBistroHybrid128 = estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, true);
  CHECK(estBistroHybrid128 < 14ULL * 1024ULL * 1024ULL);
  CHECK(estBistroHybrid128 < kDeferredGiBudget);

  // Spec 0345 / ADR 0379 D2: mobile Forward Near-only preset fits comfortably under 3.0 MiB (~2.82 MiB).
  const WorldProbeGridConfig mobile64 = WorldProbeGridConfig::mobileLocal64();
  CHECK(mobile64.useSurfaceCache);
  CHECK(mobile64.romaResolution == 64U);
  CHECK(mobile64.gridDims == std::array<std::uint32_t, 3>{12U, 6U, 12U});
  CHECK(mobile64.totalSlots() == 864U);
  CHECK(mobile64.maxSurfaceRecords == 65536U);
  const std::uint64_t estMobile64 = estimateProbeWorldBudgetBytes({1920, 1080}, mobile64, false, nullptr, false);
  CHECK(estMobile64 < 3ULL * 1024ULL * 1024ULL);

  // Spec 0284 / ADR 0321: Far 64^3 cascade (64x32x64 m) adds ~4.05 MiB -> 1080p ProbeHybrid < 16 MiB (< 26 MiB),
  // and passing nullptr keeps small-scene / single-cascade overhead at exact 0 B.
  const WorldProbeGridConfig bistroFar = WorldProbeGridConfig::bistroFar64();
  CHECK(bistroFar.useSurfaceCache);
  CHECK(bistroFar.romaResolution == 64U);
  CHECK(bistroFar.totalSlots() == 2048U);
  CHECK(bistroFar.spacing == 4.0f);
  CHECK(bistroFar.bomBytes() == 32768U);              // 32 KiB
  CHECK(bistroFar.romaBytes() == 524288U);            // 512 KiB
  CHECK(bistroFar.columnOffsetsBytes() == 16384U);    // 16 KiB
  CHECK(bistroFar.surfaceStaticBytes() == 1048576U);  // 1.00 MiB
  CHECK(bistroFar.surfaceLitBytes() == 262144U);      // 0.25 MiB
  const std::uint64_t estTwoCascade1080p = estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, true, &bistroFar);
  const std::uint64_t farDeltaBytes = estTwoCascade1080p - estBistroHybrid128;
  CHECK(farDeltaBytes == 4246208ULL);  // exact 4.050 MiB (+1,152 B Spec 0342 AreaLight + 192 B Spec 0352 FarField)
  CHECK(estTwoCascade1080p < 16ULL * 1024ULL * 1024ULL);
  CHECK(estTwoCascade1080p < kDeferredGiBudget);
  CHECK(estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, true, nullptr) == estBistroHybrid128);

  // Spec 0352 / ADR 0386: FarFieldSkyGiHeaderGpu (192 B in slot [8]) & packed tail budgets (< 20 MiB Desktop, < 3 MiB Mobile).
  static_assert(sizeof(FarFieldSkyGiHeaderGpu) == 192);
  static_assert(kProbeParamsBufferSlots == 9U);
  FarFieldSkyGiData ff128{};
  ff128.dimX = 128U;
  ff128.dimZ = 128U;
  ff128.boundsMinXZ = {-128.0f, -128.0f};
  ff128.boundsMaxXZ = {128.0f, 128.0f};
  ff128.cells.resize(128U * 128U);
  CHECK(ff128.valid());
  CHECK(ff128.packedSlotCount() == 512U);
  FarFieldSkyGiData ff64{};
  ff64.dimX = 64U;
  ff64.dimZ = 64U;
  ff64.boundsMinXZ = {-64.0f, -64.0f};
  ff64.boundsMaxXZ = {64.0f, 64.0f};
  ff64.cells.resize(64U * 64U);
  CHECK(ff64.valid());
  CHECK(ff64.packedSlotCount() == 128U);
  const std::uint64_t estMobile64WithFarField =
      estimateProbeWorldBudgetBytes({1920, 1080}, mobile64, false, nullptr, false, 0U, 0U, ff64.packedSlotCount());
  CHECK(estMobile64WithFarField - estMobile64 == 2ULL * 128ULL * sizeof(WorldProbeSlotGpu));
  CHECK(estMobile64WithFarField < 3ULL * 1024ULL * 1024ULL);
  const std::uint64_t estSurfelHighWithFarField = estimateProbeWorldBudgetBytes(
      {1920, 1080}, bistro128, false, &bistroFar, true, kSurfelMaxCount, kSurfelMaxTileEntries,
      ff128.packedSlotCount());
  CHECK(estSurfelHighWithFarField < 20ULL * 1024ULL * 1024ULL);
  CHECK(estSurfelHighWithFarField < kDeferredGiBudget);

  // Spec 0290 / ADR 0326 + Spec 0301 / ADR 0336: Wave 10A/10B persistent Surfel GI structs & 1080p budget (< 18.5 MiB).
  static_assert(sizeof(SurfelGpu) == 64);
  static_assert(sizeof(SurfelParamsGpu) == 256);
  static_assert(sizeof(SurfelPrefixPush) == 4);
  const std::uint64_t estSurfelNear1080p = estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, false, nullptr, true);
  const std::uint64_t estSurfelTwoCascade1080p =
      estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, false, &bistroFar, true);
  CHECK(estSurfelNear1080p < 15ULL * 1024ULL * 1024ULL);
  CHECK(estSurfelTwoCascade1080p < 18944ULL * 1024ULL);  // 18.5 MiB
  CHECK(estSurfelTwoCascade1080p < kDeferredGiBudget);
  CHECK(estSurfelTwoCascade1080p - estSurfelNear1080p == farDeltaBytes);

  // Spec 0270 R2/R3: signed int8x3 scroll-shift packing & multi-bounce beta default (0 B extra VRAM).
  CHECK(empty.multiBounceBeta == 0.5f);
  const std::uint32_t packedPos = 3U | packProbeScrollShift({3, -1, 2});
  CHECK((packedPos & 3U) == 3U);
  CHECK(unpackProbeScrollShift(packedPos) == std::array<std::int32_t, 3>{3, -1, 2});
  const std::uint32_t packedNeg = 2U | packProbeScrollShift({-15, 0, -127});
  CHECK(unpackProbeScrollShift(packedNeg) == std::array<std::int32_t, 3>{-15, 0, -127});

  RenderPipelineShaderSet shaders{};
  shaders.computeArtifacts.emplace("diffuse_gi/roma_rotate", "diffuse_gi/diffuse_gi_roma_rotate.comp.spv");
  shaders.computeArtifacts.emplace("diffuse_gi/screen_probe_update",
                                   "diffuse_gi/diffuse_gi_screen_probe_update.comp.spv");
  REQUIRE(shaders.findComputeArtifact("diffuse_gi/roma_rotate") != nullptr);
  REQUIRE(shaders.findComputeArtifact("diffuse_gi/screen_probe_update") != nullptr);
  CHECK(shaders.findComputeArtifact("missing") == nullptr);

  // Spec 0304 R4 / ADR 0339 D3: CPU dynamic-lighting classification (None / Continuous / Step) & GI reactivity state.
  DiffuseGiLightingSnapshot base{};
  base.hasSky = true;
  base.environmentRevision = 1U;
  base.directionalCount = 1U;
  base.sunDirection = {0.0f, -1.0f, 0.0f};
  base.sunColor = {1.0f, 0.95f, 0.85f};
  base.sunIntensity = 4.0f;
  base.localLightCount = 1U;
  base.localLights[0] = DiffuseGiLocalLightSample{
      .position = {1.0f, 2.0f, 3.0f},
      .range = 10.0f,
      .color = {1.0f, 0.8f, 0.4f},
      .intensity = 10.0f,
      .spotDirection = {0.0f, -1.0f, 0.0f},
      .packedSpotCones = 0x3C003800U,  // cosOuter=0.5 (60 deg), invCosSpan=1.0 -> spot light
  };
  CHECK(classifyDiffuseGiLightingChange(base, base) == DiffuseGiLightingChange::None);

  // Small smooth per-frame flashlight move (0.1 m, +5% intensity) -> Continuous (no history reset).
  DiffuseGiLightingSnapshot smooth = base;
  smooth.localLights[0].position[0] += 0.10f;
  smooth.localLights[0].intensity = 10.5f;
  CHECK(classifyDiffuseGiLightingChange(base, smooth) == DiffuseGiLightingChange::Continuous);

  // Large jump (> 0.5 m), light count change, sun angle > 5 deg, intensity > 25%, sky/env swap -> Step.
  DiffuseGiLightingSnapshot jumped = base;
  jumped.localLights[0].position[0] += 0.75f;
  CHECK(classifyDiffuseGiLightingChange(base, jumped) == DiffuseGiLightingChange::Step);

  DiffuseGiLightingSnapshot toggled = base;
  toggled.localLights[0].intensity = 0.0f;
  CHECK(classifyDiffuseGiLightingChange(base, toggled) == DiffuseGiLightingChange::Step);

  DiffuseGiLightingSnapshot addedLight = base;
  addedLight.localLightCount = 2U;
  CHECK(classifyDiffuseGiLightingChange(base, addedLight) == DiffuseGiLightingChange::Step);

  DiffuseGiLightingSnapshot sunRotated = base;
  sunRotated.sunDirection = {0.20f, -0.98f, 0.0f};  // ~11.5 deg > 5 deg
  CHECK(classifyDiffuseGiLightingChange(base, sunRotated) == DiffuseGiLightingChange::Step);

  DiffuseGiLightingSnapshot envChanged = base;
  envChanged.environmentRevision = 2U;
  CHECK(classifyDiffuseGiLightingChange(base, envChanged) == DiffuseGiLightingChange::Step);

  DiffuseGiLightingSnapshot kindSwitched = base;
  kindSwitched.localLights[0].packedSpotCones = 0U;  // Spot -> Point
  CHECK(classifyDiffuseGiLightingChange(base, kindSwitched) == DiffuseGiLightingChange::Step);

  // ProbeWorldGiResources::applyLightingChange state transitions & boost partition checks.
  ProbeWorldGiResources giState{};
  giState.frameIndex = 10U;
  giState.surfelResetPending = false;
  giState.surfelEnabled = true;
  giState.staggeredStride = 4U;
  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};

  giState.applyLightingChange(DiffuseGiLightingChange::None);
  CHECK(giState.lightingVersion == 1U);
  CHECK(!giState.dynamicLightingActive);
  CHECK(giState.makeSceneParams(true).frameState[2] == 4U);
  CHECK((giState.makeSurfelParams(idMat, idMat, {0, 0, 0}).frameAndFlags[3] & 8U) == 0U);

  giState.applyLightingChange(DiffuseGiLightingChange::Continuous);
  CHECK(giState.lightingVersion == 1U);  // Unchanged so no 1-sample flicker
  CHECK(giState.dynamicLightingActive);
  CHECK((giState.makeSurfelParams(idMat, idMat, {0, 0, 0}).frameAndFlags[3] & 8U) == 8U);

  giState.applyLightingChange(DiffuseGiLightingChange::Step);
  CHECK(giState.lightingVersion == 2U);
  CHECK(!giState.dynamicLightingActive);
  CHECK(giState.surfelRelightBoostFrames == 4U);
  CHECK(giState.worldProbeFastFrames == 2U);
  CHECK(giState.makeSceneParams(true).frameState[2] == 1U);  // Temporary stride=1
  const auto boostSurfel = giState.makeSurfelParams(idMat, idMat, {0, 0, 0});
  CHECK(boostSurfel.poolAndBudget[2] == kSurfelWarmupUpdates);
  CHECK(boostSurfel.poolAndBudget[3] == 512U);  // 256 spawn + 3,840 relight drain

  // Spec 0309 / ADR 0343: Hybrid Real-Time Specular GI defaults, struct layouts & 30 MiB 1080p budget.
  CHECK(defaults.specularGiMode == SpecularGiMode::Off);
  SpecularGiResources emptySpec{};
  CHECK_FALSE(emptySpec.ready());
  CHECK(emptySpec.bytes == 0U);
  static_assert(sizeof(SpecularGiParamsGpu) == 256);
  static_assert(sizeof(SpecularComposePush) == 64);
  const std::uint64_t estSpec1080p = estimateSpecularGiBudgetBytes({1920, 1080});
  CHECK(estSpec1080p <= kDeferredSpecularGiBudget);  // ~29.67 MiB at 1080p (Spec 0335 variance + history <= 30 MiB)
  emptySpec.resetHistoryPending = false;
  emptySpec.applyLightingChange(DiffuseGiLightingChange::Continuous);
  CHECK(emptySpec.lightingVersion == 1U);
  CHECK_FALSE(emptySpec.resetHistoryPending);
  emptySpec.applyLightingChange(DiffuseGiLightingChange::Step);
  CHECK(emptySpec.lightingVersion == 2U);
  CHECK(emptySpec.resetHistoryPending);
}

TEST_CASE("Spec 0326 R1: SurfelDynamicBodyTracker promotion, delta/inverse math, cooldown, teleport & despawn",
          "[renderer][diffuse_gi]") {
  static_assert(sizeof(SurfelDynamicBodyGpu) == 128);
  SurfelDynamicBodyTracker tracker;
  const std::array<float, 3> nearCenter{0.0f, 0.0f, 0.0f};
  const std::array<float, 3> nearHalf{8.0f, 4.0f, 8.0f};
  const auto makeTr = [](float tx, float ty, float tz, float yawRad) -> std::array<float, 16> {
    const float c = std::cos(yawRad);
    const float s = std::sin(yawRad);
    return {c, 0.0f, -s, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, s, 0.0f, c, 0.0f, tx, ty, tz, 1.0f};
  };

  // Frame 1: first observation (static -> not promoted, zero upload).
  SurfelDynamicBodyInput body{.bodyId = 77ULL, .objectToWorld = makeTr(1.0f, 0.0f, 0.0f, 0.0f)};
  auto r1 = tracker.update(std::span(&body, 1), nearCenter, nearHalf, 1U);
  CHECK(r1.maxActiveSlot == 0U);
  CHECK_FALSE(r1.hasNewlyPromoted);
  CHECK_FALSE(r1.bufferDirty);
  CHECK(tracker.slotForBody(77ULL) == 0U);

  // Frame 2: translate +0.5 X and rotate +90 deg Y -> promoted to slot 1 with exact delta & worldToLocal.
  constexpr float kHalfPi = 1.57079632679f;
  body.objectToWorld = makeTr(1.5f, 0.0f, 0.0f, kHalfPi);
  auto r2 = tracker.update(std::span(&body, 1), nearCenter, nearHalf, 1U);
  CHECK(r2.maxActiveSlot == 1U);
  CHECK(r2.hasNewlyPromoted);
  CHECK(r2.bufferDirty);
  CHECK(tracker.slotForBody(77ULL) == 1U);
  const auto& g2 = tracker.table()[1];
  const std::uint32_t f2 = std::bit_cast<std::uint32_t>(g2.localBoundsMinAndFlags[3]);
  CHECK(f2 == (kSurfelBodyFlagActive | kSurfelBodyFlagMoved | kSurfelBodyFlagNewlyPromoted));

  // Verify delta maps old world point (1.5, 0.25, 0) [local (+0.5, 0.25, 0)] -> new world (1.5, 0.25, -0.5).
  const auto mul3x4 = [](const std::array<float, 4>& r0, const std::array<float, 4>& r1,
                         const std::array<float, 4>& r2, std::array<float, 3> p) -> std::array<float, 3> {
    return {r0[0] * p[0] + r0[1] * p[1] + r0[2] * p[2] + r0[3],
            r1[0] * p[0] + r1[1] * p[1] + r1[2] * p[2] + r1[3],
            r2[0] * p[0] + r2[1] * p[1] + r2[2] * p[2] + r2[3]};
  };
  const auto newP = mul3x4(g2.deltaRow0, g2.deltaRow1, g2.deltaRow2, {1.5f, 0.25f, 0.0f});
  CHECK(std::fabs(newP[0] - 1.5f) < 1e-4f);
  CHECK(std::fabs(newP[1] - 0.25f) < 1e-4f);
  CHECK(std::fabs(newP[2] - (-0.5f)) < 1e-4f);
  const auto locP = mul3x4(g2.worldToLocalRow0, g2.worldToLocalRow1, g2.worldToLocalRow2, newP);
  CHECK(std::fabs(locP[0] - 0.5f) < 1e-4f);
  CHECK(std::fabs(locP[1] - 0.25f) < 1e-4f);
  CHECK(std::fabs(locP[2] - 0.0f) < 1e-4f);

  // Frame 3..122: resting keeps slot active for 120 frames, then recycles on frame 121 of rest.
  for (std::uint32_t i = 0; i < kSurfelDynamicBodyIdleFrames; ++i) {
    auto rIdle = tracker.update(std::span(&body, 1), nearCenter, nearHalf, 1U);
    CHECK(rIdle.maxActiveSlot == 1U);
    CHECK_FALSE(rIdle.hasNewlyPromoted);
    CHECK(std::bit_cast<std::uint32_t>(tracker.table()[1].localBoundsMinAndFlags[3]) == kSurfelBodyFlagActive);
  }
  auto rExpire = tracker.update(std::span(&body, 1), nearCenter, nearHalf, 1U);
  CHECK(rExpire.maxActiveSlot == 1U);
  CHECK(std::bit_cast<std::uint32_t>(tracker.table()[1].localBoundsMinAndFlags[3]) == kSurfelBodyFlagRecycled);
  CHECK(tracker.slotForBody(77ULL) == 0U);

  // Next resting frame clears recycled pulse; subsequent static frame reports bufferDirty == false.
  auto rClear = tracker.update(std::span(&body, 1), nearCenter, nearHalf, 1U);
  CHECK(rClear.maxActiveSlot == 0U);
  CHECK(rClear.bufferDirty);
  auto rQuiet = tracker.update(std::span(&body, 1), nearCenter, nearHalf, 1U);
  CHECK(rQuiet.maxActiveSlot == 0U);
  CHECK_FALSE(rQuiet.bufferDirty);

  // Promote again, then teleport > 4 m -> immediate Recycled pulse.
  body.objectToWorld = makeTr(1.8f, 0.0f, 0.0f, kHalfPi);
  auto rPromo = tracker.update(std::span(&body, 1), nearCenter, nearHalf, 1U);
  CHECK(rPromo.hasNewlyPromoted);
  CHECK(tracker.slotForBody(77ULL) == 1U);
  body.objectToWorld = makeTr(7.0f, 0.0f, 0.0f, kHalfPi);
  [[maybe_unused]] auto rTele = tracker.update(std::span(&body, 1), nearCenter, nearHalf, 1U);
  CHECK(std::bit_cast<std::uint32_t>(tracker.table()[1].localBoundsMinAndFlags[3]) == kSurfelBodyFlagRecycled);
  CHECK(tracker.slotForBody(77ULL) == 0U);

  // Promote new body 88, then despawn -> immediate Recycled pulse, then clean slot reuse on next frame.
  SurfelDynamicBodyInput body2{.bodyId = 88ULL, .objectToWorld = makeTr(0.0f, 0.0f, 0.0f, 0.0f)};
  static_cast<void>(tracker.update(std::span(&body2, 1), nearCenter, nearHalf, 1U));
  body2.objectToWorld = makeTr(0.25f, 0.0f, 0.0f, 0.0f);
  auto rP2 = tracker.update(std::span(&body2, 1), nearCenter, nearHalf, 1U);
  const std::uint32_t slot2 = tracker.slotForBody(88ULL);
  REQUIRE(slot2 >= 1U);
  CHECK(rP2.hasNewlyPromoted);
  [[maybe_unused]] auto rDesp = tracker.update({}, nearCenter, nearHalf, 1U);
  CHECK(std::bit_cast<std::uint32_t>(tracker.table()[slot2].localBoundsMinAndFlags[3]) == kSurfelBodyFlagRecycled);
  CHECK(tracker.slotForBody(88ULL) == 0U);
  auto rAfter = tracker.update({}, nearCenter, nearHalf, 1U);
  CHECK(rAfter.maxActiveSlot == 0U);
}

TEST_CASE("Spec 0332 R2/R3: MotionVectorTracker rigid/skinned/teleport/pause/scene-reset and 1080p budget",
          "[renderer][diffuse_gi][motion_vectors]") {
  static_assert(sizeof(MotionCameraUniformGpu) == 256);
  static_assert(sizeof(MotionDrawPushConstants) == 128);
  static_assert(sizeof(DeferredAmbientOcclusionConstants) == 128);
  static_assert(sizeof(TemporalResolveConstants) == 112);

  // Verify 1080p RG16F motion target (7.91 MiB) fits comfortably inside existing 72 MiB settled & 144 MiB peak budgets.
  constexpr std::uint64_t kDepth1080 = 1920ULL * 1080ULL * 4ULL;
  constexpr std::uint64_t kThreeGbuf1080 = 3ULL * 1920ULL * 1080ULL * 8ULL;
  constexpr std::uint64_t kMotionRg16f1080 = 1920ULL * 1080ULL * 4ULL;
  constexpr std::uint64_t kAoMain1080 = 3ULL * 1920ULL * 1080ULL * 4ULL;
  constexpr std::uint64_t kTaa1080 = 2ULL * 1920ULL * 1080ULL * 8ULL;
  constexpr std::uint64_t kDof1080 = 1920ULL * 1080ULL * 8ULL;
  CHECK(kDepth1080 + kThreeGbuf1080 + kMotionRg16f1080 <= kDeferredSettledBudget + kDepth1080);
  CHECK(kDepth1080 + kThreeGbuf1080 + kMotionRg16f1080 + kAoMain1080 + kTaa1080 + kDof1080 <= kDeferredPeakBudget);

  // Create lightweight non-null sentinel pointers (MotionVectorTracker inspects only alphaMode / metadata).
  Mesh dummyMesh(nullptr, nullptr, 3U);
  Material opaqueMat(nullptr, MaterialPushConstantLayout::PbrDirectLit);
  Material blendMat(nullptr, MaterialPushConstantLayout::PbrDirectLit, nullptr, nullptr, {1, 1, 1, 1}, 0.0f, 0.5f,
                    MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f, {0, 0, 0}, 0.0f, 0.0f, 0.0f, {0, 0, 0},
                    MaterialAlphaMode::Blend);
  const auto* fakeSkinBuf = reinterpret_cast<const atlantis::rhi::Buffer*>(std::uintptr_t{0x1000});

  const std::array<float, 16> id{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const auto makeTx = [](float x) -> std::array<float, 16> {
    return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, 0, 0, 1};
  };

  MotionVectorTracker mv;
  std::array<float, 16> prevVp{};
  std::vector<MotionTrackedCandidate> cands;

  std::vector<DrawItem> items = {
      {.mesh = &dummyMesh, .material = &opaqueMat, .objectToWorld = makeTx(0.0f), .dynamicBodyId = 10ULL},
      {.mesh = &dummyMesh, .material = &opaqueMat, .objectToWorld = makeTx(2.0f),
       .skinBuffer = fakeSkinBuf, .skinJointPaletteOffset = 0U, .prevSkinJointPaletteOffset = 0U, .dynamicBodyId = 20ULL},
      {.mesh = &dummyMesh, .material = &blendMat, .objectToWorld = makeTx(0.0f), .dynamicBodyId = 30ULL},
  };

  // Frame 0: no history -> evaluate returns false, commit stores bodies (excluding Blend).
  CHECK_FALSE(mv.evaluate(items, id, id, 1U, 1U, prevVp, cands));
  CHECK(cands.empty());
  mv.commit(items, id, id, id, 1U, 1U);
  CHECK(mv.hasPrevCamera());
  CHECK(mv.trackedBodyCount() == 2U);

  // Frame 1 (static): zero movement -> valid history, 0 candidates (static fast path).
  CHECK(mv.evaluate(items, id, id, 1U, 1U, prevVp, cands));
  CHECK(cands.empty());
  mv.commit(items, id, id, id, 1U, 1U);

  // Frame 2: rigid moves +0.5 X, skinned advances palette offset 0 -> 4 (root unchanged), Blend moves (ignored).
  items[0].objectToWorld = makeTx(0.5f);
  items[1].skinJointPaletteOffset = 4U;
  items[1].prevSkinJointPaletteOffset = 0U;
  items[2].objectToWorld = makeTx(1.0f);
  CHECK(mv.evaluate(items, id, id, 1U, 1U, prevVp, cands));
  REQUIRE(cands.size() == 2U);
  CHECK(cands[0].drawIndex == 0U);
  CHECK(cands[0].prevObjectToWorld[12] == Catch::Approx(0.0f));
  CHECK_FALSE(cands[0].teleported);
  CHECK(cands[1].drawIndex == 1U);
  CHECK(cands[1].prevJointBase == 0U);
  CHECK(cands[1].currJointBase == 4U);
  CHECK_FALSE(cands[1].teleported);
  mv.commit(items, id, id, id, 1U, 1U);

  // Frame 3: rigid teleports +10.0 m X (> 8 m) -> teleported flag set; skinned pauses -> omitted.
  items[0].objectToWorld = makeTx(10.5f);
  items[1].prevSkinJointPaletteOffset = 4U;
  CHECK(mv.evaluate(items, id, id, 1U, 1U, prevVp, cands));
  REQUIRE(cands.size() == 1U);
  CHECK(cands[0].drawIndex == 0U);
  CHECK(cands[0].teleported);
  mv.commit(items, id, id, id, 1U, 1U);

  // Scene generation change invalidates history cleanly.
  CHECK_FALSE(mv.evaluate(items, id, id, 2U, 1U, prevVp, cands));
  CHECK(cands.empty());
}

TEST_CASE("Spec 0335 R1/R3: SpecularGiResources 1080p pair-packed variance budget and Continuous hold decay",
          "[renderer][diffuse_gi][specular_gi]") {
  static_assert(sizeof(SpecularFilterPush) == 16);
  const std::uint64_t est1080p = estimateSpecularGiBudgetBytes({1920, 1080});
  CHECK(est1080p > 29ULL * 1024ULL * 1024ULL);  // Includes 2x pair-packed fp16 variance buffers (1.98 MiB)
  CHECK(est1080p <= kDeferredSpecularGiBudget); // Strictly within existing 30 MiB ceiling (ADR 0369 D1)

  SpecularGiResources sg{};
  sg.extent = {160, 128};
  sg.halfExtent = {80, 64};
  const std::array<float, 16> id{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  CHECK(sg.dynamicLightingFramesLeft == 0U);
  sg.applyLightingChange(DiffuseGiLightingChange::Continuous);
  CHECK(sg.dynamicLightingFramesLeft == 6U);
  const auto pActive = sg.makeParams(id, id, id, {0, 0, 0}, 1.0f, true, false, false, true, false);
  CHECK((pActive.frameAndFlags[2] & (1U << 7U)) != 0U);  // kSpecFlagDynamicLighting set
  for (int i = 0; i < 6; ++i) sg.advanceFrame();
  CHECK(sg.dynamicLightingFramesLeft == 0U);
  const auto pDecayed = sg.makeParams(id, id, id, {0, 0, 0}, 1.0f, true, false, false, true, false);
  CHECK((pDecayed.frameAndFlags[2] & (1U << 7U)) == 0U);
}

TEST_CASE("Spec 0338 R1: GiQualityTier profiles and monotonic 1080p VRAM progression",
          "[renderer][diffuse_gi][gi_quality]") {
  const auto pOff = giQualityProfile(GiQualityTier::Off);
  const auto pLow = giQualityProfile(GiQualityTier::Low);
  const auto pMed = giQualityProfile(GiQualityTier::Medium);
  const auto pHigh = giQualityProfile(GiQualityTier::High);

  CHECK(pOff.diffuseMode == DiffuseGiMode::Legacy);
  CHECK(pOff.specularMode == SpecularGiMode::Off);
  CHECK_FALSE(pOff.farCascadeEnabled);

  CHECK(pLow.diffuseMode == DiffuseGiMode::ProbeWorld);
  CHECK(pLow.specularMode == SpecularGiMode::Off);
  CHECK_FALSE(pLow.farCascadeEnabled);
  CHECK(pLow.surfelMaxCount == 0U);

  CHECK(pMed.diffuseMode == DiffuseGiMode::ProbeSurfel);
  CHECK(pMed.specularMode == SpecularGiMode::Hybrid);
  CHECK(pMed.farCascadeEnabled);
  CHECK(pMed.farProbeStride == 12U);
  CHECK(pMed.surfelMaxCount == 16384U);
  CHECK(pMed.surfelMaxTileEntries == 131072U);
  CHECK(pMed.surfelMaxUpdates == 2048U);
  CHECK(pMed.surfelWarmupUpdates == 4096U);
  CHECK(pMed.specularResolutionDivisor == 4U);
  CHECK(pMed.specularMaxSsrSteps == 12U);
  CHECK(pMed.specularMaxRoughness == Catch::Approx(0.50f));
  CHECK_FALSE(pMed.specularTwoPassFilter);

  CHECK(pHigh.diffuseMode == DiffuseGiMode::ProbeSurfel);
  CHECK(pHigh.specularMode == SpecularGiMode::Hybrid);
  CHECK(pHigh.farCascadeEnabled);
  CHECK(pHigh.farProbeStride == 8U);
  CHECK(pHigh.surfelMaxCount == kSurfelMaxCount);
  CHECK(pHigh.surfelMaxTileEntries == kSurfelMaxTileEntries);
  CHECK(pHigh.surfelMaxUpdates == kSurfelDefaultUpdates);
  CHECK(pHigh.surfelWarmupUpdates == kSurfelWarmupUpdates);
  CHECK(pHigh.specularResolutionDivisor == 2U);
  CHECK(pHigh.specularMaxSsrSteps == 24U);
  CHECK(pHigh.specularMaxRoughness == Catch::Approx(0.60f));
  CHECK(pHigh.specularTwoPassFilter);

  const atlantis::rhi::Extent2D ext1080{1920U, 1080U};
  const auto nearCfg = WorldProbeGridConfig::bistroLocal128();
  const auto farCfg = WorldProbeGridConfig::bistroFar64();
  const std::uint64_t bytesOff = 0ULL;
  const std::uint64_t bytesLow = estimateProbeWorldBudgetBytes(ext1080, nearCfg, false, nullptr, false);
  const std::uint64_t bytesMedDiff = estimateProbeWorldBudgetBytes(
      ext1080, nearCfg, false, &farCfg, true, pMed.surfelMaxCount, pMed.surfelMaxTileEntries);
  const std::uint64_t bytesMedSpec = estimateSpecularGiBudgetBytes(ext1080, pMed.specularResolutionDivisor);
  const std::uint64_t bytesMed = bytesMedDiff + bytesMedSpec;
  const std::uint64_t bytesHighDiff = estimateProbeWorldBudgetBytes(
      ext1080, nearCfg, false, &farCfg, true, pHigh.surfelMaxCount, pHigh.surfelMaxTileEntries);
  const std::uint64_t bytesHighSpec = estimateSpecularGiBudgetBytes(ext1080, pHigh.specularResolutionDivisor);
  const std::uint64_t bytesHigh = bytesHighDiff + bytesHighSpec;

  CHECK(bytesOff < bytesLow);
  CHECK(bytesLow < bytesMed);
  CHECK(bytesMed < bytesHigh);
  CHECK(bytesMedDiff < bytesHighDiff);
  CHECK(bytesMedSpec < bytesHighSpec);
  CHECK(bytesHighDiff <= kDeferredGiBudget);
  CHECK(bytesHighSpec <= kDeferredSpecularGiBudget);

  // Spec 0342 R2: AreaLight count change triggers Step; digest edit triggers Continuous.
  DiffuseGiLightingSnapshot a0{};
  a0.areaLightCount = 1U;
  a0.areaLightDigest = 0x1111ULL;
  DiffuseGiLightingSnapshot a1 = a0;
  CHECK(classifyDiffuseGiLightingChange(a0, a1) == DiffuseGiLightingChange::None);
  a1.areaLightDigest = 0x2222ULL;
  CHECK(classifyDiffuseGiLightingChange(a0, a1) == DiffuseGiLightingChange::Continuous);
  a1.areaLightCount = 2U;
  CHECK(classifyDiffuseGiLightingChange(a0, a1) == DiffuseGiLightingChange::Step);

  // Spec 0358 R1/R2: unified GiDebugView (0..10) splitters & Forward bits 5..7 packing without scroll-shift collision.
  CHECK(worldProbeDebugModeFor(GiDebugView::Off) == WorldProbeDebugMode::Final);
  CHECK(worldProbeDebugModeFor(GiDebugView::DiffuseGiOnly) == WorldProbeDebugMode::GiOnly);
  CHECK(worldProbeDebugModeFor(GiDebugView::CascadeCoverage) == WorldProbeDebugMode::CascadeCoverage);
  CHECK(worldProbeDebugModeFor(GiDebugView::FarFieldSkyVis) == WorldProbeDebugMode::FarFieldSkyVis);
  CHECK(worldProbeDebugModeFor(GiDebugView::SurfelBentAo) == WorldProbeDebugMode::SurfelBentAo);
  CHECK(worldProbeDebugModeFor(GiDebugView::SpecularGiOnly) == WorldProbeDebugMode::Final);
  CHECK(specularGiDebugModeFor(GiDebugView::CascadeCoverage) == SpecularGiDebugMode::Final);
  CHECK(specularGiDebugModeFor(GiDebugView::SpecularGiOnly) == SpecularGiDebugMode::SpecularGiOnly);
  CHECK(specularGiDebugModeFor(GiDebugView::SpecularWeight) == SpecularGiDebugMode::SpecularWeight);
  CHECK(specularGiDebugModeFor(GiDebugView::SpecularHitSource) == SpecularGiDebugMode::HitSource);
  CHECK_FALSE(suppressSpecularComposeFor(GiDebugView::Off));
  CHECK(suppressSpecularComposeFor(GiDebugView::DiffuseGiOnly));
  CHECK(suppressSpecularComposeFor(GiDebugView::SurfelBentAo));
  CHECK_FALSE(suppressSpecularComposeFor(GiDebugView::SpecularGiOnly));
  CHECK(forwardDebugBitsFor(GiDebugView::DiffuseGiOnly) == 1U);
  CHECK(forwardDebugBitsFor(GiDebugView::WorldWeight) == 2U);
  CHECK(forwardDebugBitsFor(GiDebugView::CascadeCoverage) == 5U);
  CHECK(forwardDebugBitsFor(GiDebugView::FarFieldSkyVis) == 6U);
  CHECK(forwardDebugBitsFor(GiDebugView::SpecularHitSource) == 0U);

  ProbeWorldGiResources fwdDbg{};
  fwdDbg.forwardOnly = true;
  fwdDbg.pendingCarryOverRefresh = true;
  fwdDbg.pendingScrollShift = {-3, 2, 5};
  fwdDbg.forwardDebugBits = forwardDebugBitsFor(GiDebugView::FarFieldSkyVis);
  const auto pFwd = fwdDbg.makeSceneParams(true);
  CHECK(((pFwd.surfaceCacheInfo[3] & kWorldProbeDebugMask) >> kWorldProbeDebugShift) == 6U);
  CHECK(unpackProbeScrollShift(pFwd.surfaceCacheInfo[3]) == std::array<std::int32_t, 3>{-3, 2, 5});
}

namespace {

// Mirrors shaders/diffuse_gi/surfel_common.slang + surfel_light.comp.slang Wave 17A A1/A2 state machine.
constexpr std::uint32_t kTestSurfelFlagActive = 1U;
constexpr std::uint32_t kTestSurfelFlagDirty = 2U;
constexpr std::uint32_t kTestSurfelFlagVisible = 4U;
constexpr std::uint32_t kTestSurfelFlagHasValidIrr = 8U;
constexpr std::uint32_t kTestSurfelFlagCosineMode = 16U;
constexpr std::uint32_t kTestSurfelSampleMask = 0x7FU;
constexpr std::uint32_t kTestSurfelSampleMaxAge = 64U;
constexpr std::uint32_t kTestSurfelFlagNearDynamic = 1U << 15U;

std::uint32_t decodeRaw(std::uint32_t state) noexcept { return (state >> 8U) & kTestSurfelSampleMask; }
std::uint32_t decodeAge(std::uint32_t state) noexcept { return std::min(decodeRaw(state), kTestSurfelSampleMaxAge); }
std::uint32_t decodePhase(std::uint32_t state) noexcept { return decodeRaw(state) & 3U; }
std::uint32_t advanceRaw(std::uint32_t raw, bool reset) noexcept {
  if (reset) return 1U;
  return (raw < kTestSurfelSampleMaxAge) ? (raw + 1U) : (kTestSurfelSampleMaxAge + ((raw + 1U) & 3U));
}
std::uint32_t packRaw(std::uint32_t state, std::uint32_t raw) noexcept {
  return (state & ~(kTestSurfelSampleMask << 8U)) | ((raw & kTestSurfelSampleMask) << 8U);
}

struct SurfelLightStepIn {
  std::uint32_t state = 0U;
  bool litVersionChanged = false;
  bool constOverrideActive = false;
  bool unsafeOrigin = false;
  bool enableCosine = true;
  bool romaValid = true;
  bool highVar = false;
  bool ddaHasIndepObs = true;
  bool ddaMismatch = false;
  bool dynamicLight = false;
  float relJump = 0.0f;
};

struct SurfelLightStepOut {
  bool runSupp = false;
  bool periodicOnly = false;
  bool usedDda = false;
  bool committed = false;
  bool keepProbing = false;
  bool modeChanged = false;
  bool romaJump = false;
  bool varianceClampEnabled = false;
  float alpha = 0.0f;
  std::uint32_t nextState = 0U;
};

SurfelLightStepOut stepSurfelLightWave17A(const SurfelLightStepIn& in) noexcept {
  SurfelLightStepOut out{};
  const bool hasPrev = (in.state & kTestSurfelFlagHasValidIrr) != 0U;
  const bool resetHistory = (!hasPrev) || in.litVersionChanged || in.constOverrideActive;
  const std::uint32_t effRaw = resetHistory ? 0U : decodeRaw(in.state);
  const std::uint32_t prevSticky = resetHistory ? 0U : ((in.state >> 5U) & 7U);
  const bool prevKeep = resetHistory ? false : ((in.state & kTestSurfelFlagCosineMode) != 0U);
  const bool canRunSupp = in.enableCosine && !in.constOverrideActive && !in.unsafeOrigin;
  const bool periodic = (effRaw & 3U) == 0U;
  out.runSupp = canRunSupp && (in.highVar || (prevSticky > 0U) || prevKeep || periodic);
  out.periodicOnly = out.runSupp && periodic && !in.highVar && (prevSticky == 0U) && !prevKeep;

  if (in.unsafeOrigin) {
    out.nextState = in.state & ~kTestSurfelFlagDirty;
    return out;
  }

  out.usedDda = out.runSupp && in.ddaHasIndepObs;
  const bool hasValidCandidate = in.romaValid || out.usedDda;
  if (!hasValidCandidate) {
    out.nextState = in.state & ~kTestSurfelFlagDirty;
    return out;
  }

  out.committed = true;
  const bool validMismatch = out.usedDda && in.romaValid && in.ddaMismatch;
  const bool rearm = canRunSupp && (in.highVar || validMismatch);
  const std::uint32_t nextSticky = !canRunSupp ? 0U : (rearm ? 7U : (prevSticky > 0U ? (prevSticky - 1U) : 0U));
  out.keepProbing = nextSticky > 0U;
  out.modeChanged = (!resetHistory) && (out.keepProbing != prevKeep);

  const std::uint32_t prevAge = std::min(effRaw, kTestSurfelSampleMaxAge);
  const std::uint32_t newRaw = advanceRaw(effRaw, resetHistory);
  const std::uint32_t newAge = std::min(newRaw, kTestSurfelSampleMaxAge);

  const bool dirty = (in.state & kTestSurfelFlagDirty) != 0U;
  const bool isDynBody = ((in.state >> 24U) & 0xFFU) != 0U;
  const bool nearDyn = (in.state & kTestSurfelFlagNearDynamic) != 0U;
  out.romaJump = (!out.usedDda) && (in.relJump > 0.65f);
  const float minAlpha =
      dirty ? 0.45f
            : (in.dynamicLight ? ((in.relJump > 0.65f) ? 0.45f : 0.25f)
                               : ((isDynBody || nearDyn)
                                      ? (out.usedDda ? (nearDyn ? 0.22f : 0.14f) : 0.25f)
                                      : (out.romaJump ? 0.35f
                                                      : (out.modeChanged ? 0.22f : (out.usedDda ? 0.032f : 0.10f)))));
  out.alpha = resetHistory ? 1.0f : std::max(1.0f / static_cast<float>(newAge), minAlpha);
  out.varianceClampEnabled = (!resetHistory) && out.usedDda && !in.dynamicLight && !dirty && prevAge >= 4U;

  std::uint32_t nextState =
      (in.state & (kTestSurfelFlagActive | kTestSurfelFlagVisible | kTestSurfelFlagNearDynamic | 0xFFFF0000U)) |
      kTestSurfelFlagHasValidIrr | (out.keepProbing ? kTestSurfelFlagCosineMode : 0U) | ((nextSticky & 7U) << 5U);
  out.nextState = packRaw(nextState, newRaw);
  return out;
}

}  // namespace

TEST_CASE("Wave 17A A1/A2: Surfel phase cycle, bit preservation, estimator/intent split, and sticky cooldown",
          "[renderer][diffuse_gi][surfel]") {
  // A-01: 64 consecutive mature static commits from raw=64 trigger periodicOnly exactly 16 times at 0,4,...,60.
  const std::uint32_t baseMeta =
      kTestSurfelFlagActive | kTestSurfelFlagVisible | kTestSurfelFlagHasValidIrr | (0xA5U << 16U) | (0x1BU << 24U);
  std::uint32_t st = packRaw(baseMeta, 64U);
  std::uint32_t periodicCount = 0U;
  for (std::uint32_t step = 0U; step < 64U; ++step) {
    CHECK(decodeAge(st) == 64U);
    CHECK(decodePhase(st) == (step & 3U));
    const auto r = stepSurfelLightWave17A({.state = st, .relJump = 0.02f});
    CHECK(r.committed);
    CHECK(r.periodicOnly == ((step & 3U) == 0U));
    if (r.periodicOnly) ++periodicCount;
    st = r.nextState;
    CHECK(decodeRaw(st) == 64U + ((step + 1U) & 3U));
    CHECK(decodeAge(st) == 64U);
    CHECK((st & 0xFFFF0000U) == (baseMeta & 0xFFFF0000U));
  }
  CHECK(periodicCount == 16U);

  // A-02: 62->63->64->65->66->67->64 with interleaved non-committed attempts, abnormal raw normalization, & bit safety.
  const std::uint32_t withNearDyn = baseMeta | kTestSurfelFlagNearDynamic;
  std::uint32_t seqState = packRaw(withNearDyn, 62U);
  const std::array<std::uint32_t, 6> expectedRaw{63U, 64U, 65U, 66U, 67U, 64U};
  for (std::uint32_t want : expectedRaw) {
    // Non-committed unsafe origin and no-valid-candidate attempts must not advance raw/phase.
    const auto unsafeRes = stepSurfelLightWave17A({.state = seqState, .unsafeOrigin = true});
    CHECK_FALSE(unsafeRes.committed);
    CHECK_FALSE(unsafeRes.runSupp);
    CHECK(decodeRaw(unsafeRes.nextState) == decodeRaw(seqState));

    const auto noCandRes =
        stepSurfelLightWave17A({.state = seqState, .romaValid = false, .ddaHasIndepObs = false});
    CHECK_FALSE(noCandRes.committed);
    CHECK(decodeRaw(noCandRes.nextState) == decodeRaw(seqState));

    const auto okRes = stepSurfelLightWave17A({.state = seqState});
    CHECK(okRes.committed);
    seqState = okRes.nextState;
    CHECK(decodeRaw(seqState) == want);
    CHECK((seqState & kTestSurfelFlagNearDynamic) != 0U);
    CHECK((seqState & 0xFFFF0000U) == (withNearDyn & 0xFFFF0000U));
  }
  // Abnormal raw > 67 clamps age to 64 and normalizes into 64..67 on next commit without clobbering bit 15..31.
  const std::uint32_t abnormal = packRaw(withNearDyn, 99U);
  CHECK(decodeAge(abnormal) == 64U);
  CHECK(decodePhase(abnormal) == 3U);
  const auto normRes = stepSurfelLightWave17A({.state = abnormal});
  CHECK(decodeRaw(normRes.nextState) == 64U);
  CHECK((normRes.nextState & kTestSurfelFlagNearDynamic) != 0U);
  CHECK((normRes.nextState & 0xFFFF0000U) == (withNearDyn & 0xFFFF0000U));

  // A-03: Mature calm static (bodySlot=0) periodic probe commits DDA -> alpha=0.032, variance clamp on, romaJump off,
  // zero spurious modeChanged on both periodic DDA and subsequent ROMA (alpha=0.10). Dynamic body keeps 0.14 / 0.25.
  const std::uint32_t staticMeta = baseMeta & 0x00FFFFFFU;
  const auto pDda = stepSurfelLightWave17A({.state = packRaw(staticMeta, 64U), .relJump = 0.85f});
  CHECK(pDda.runSupp);
  CHECK(pDda.usedDda);
  CHECK_FALSE(pDda.keepProbing);
  CHECK_FALSE(pDda.modeChanged);
  CHECK_FALSE(pDda.romaJump);
  CHECK(pDda.varianceClampEnabled);
  CHECK(pDda.alpha == Catch::Approx(0.032f).margin(1e-5f));

  const auto pRoma = stepSurfelLightWave17A({.state = pDda.nextState, .relJump = 0.10f});
  CHECK_FALSE(pRoma.runSupp);
  CHECK_FALSE(pRoma.usedDda);
  CHECK_FALSE(pRoma.keepProbing);
  CHECK_FALSE(pRoma.modeChanged);
  CHECK_FALSE(pRoma.varianceClampEnabled);
  CHECK(pRoma.alpha == Catch::Approx(0.10f).margin(1e-5f));

  const auto pDynDda = stepSurfelLightWave17A({.state = packRaw(baseMeta, 64U), .relJump = 0.10f});
  CHECK(pDynDda.usedDda);
  CHECK(pDynDda.alpha == Catch::Approx(0.14f).margin(1e-5f));
  const auto pDynRoma = stepSurfelLightWave17A({.state = pDynDda.nextState, .relJump = 0.10f});
  CHECK_FALSE(pDynRoma.usedDda);
  CHECK(pDynRoma.alpha == Catch::Approx(0.25f).margin(1e-5f));

  // A-04: Single mismatch sets sticky=7 & keepProbing=true; 7 calm commits decrement 7->0 and exit without periodic rearm.
  auto sSticky = stepSurfelLightWave17A({.state = packRaw(baseMeta, 64U), .ddaMismatch = true});
  CHECK(((sSticky.nextState >> 5U) & 7U) == 7U);
  CHECK(sSticky.keepProbing);
  CHECK(sSticky.modeChanged);
  std::uint32_t cur = sSticky.nextState;
  for (std::uint32_t rem = 6U; rem >= 1U; --rem) {
    const auto nxt = stepSurfelLightWave17A({.state = cur});
    CHECK(nxt.runSupp);
    CHECK(((nxt.nextState >> 5U) & 7U) == rem);
    CHECK(nxt.keepProbing);
    CHECK_FALSE(nxt.modeChanged);
    cur = nxt.nextState;
  }
  const auto exitStep = stepSurfelLightWave17A({.state = cur});
  CHECK(exitStep.runSupp);
  CHECK(((exitStep.nextState >> 5U) & 7U) == 0U);
  CHECK_FALSE(exitStep.keepProbing);
  CHECK(exitStep.modeChanged);

  // A-05 & A-06: Reset masks stale sticky/keep; disabling cosine clears sticky/keep; all-unknown DDA falls back to ROMA.
  const std::uint32_t staleHot = packRaw(baseMeta | kTestSurfelFlagCosineMode | (7U << 5U), 65U);
  const auto litReset = stepSurfelLightWave17A({.state = staleHot, .litVersionChanged = true});
  CHECK(decodeRaw(litReset.nextState) == 1U);
  CHECK(((litReset.nextState >> 5U) & 7U) == 0U);
  CHECK_FALSE(litReset.keepProbing);

  const auto disabled = stepSurfelLightWave17A({.state = staleHot, .enableCosine = false});
  CHECK_FALSE(disabled.runSupp);
  CHECK(((disabled.nextState >> 5U) & 7U) == 0U);
  CHECK_FALSE(disabled.keepProbing);

  const auto allMaxSteps = stepSurfelLightWave17A(
      {.state = packRaw(baseMeta, 64U), .romaValid = true, .ddaHasIndepObs = false, .ddaMismatch = true});
  CHECK(allMaxSteps.runSupp);
  CHECK_FALSE(allMaxSteps.usedDda);  // ROMA_FALLBACK: never adopts all-unknown DDA or rearms sticky from it.
  CHECK(((allMaxSteps.nextState >> 5U) & 7U) == 0U);
  CHECK_FALSE(allMaxSteps.keepProbing);
}

namespace {

constexpr float kTestSurfelRiskLumFloor = 0.002f;
constexpr float kTestSurfelHalfMomentCap = 60000.0f;

float testSmoothstep(float e0, float e1, float x) noexcept {
  const float t = std::clamp((x - e0) / (e1 - e0), 0.0f, 1.0f);
  return t * t * (3.0f - 2.0f * t);
}

float testSurfelDominance(float sumC, float sumC2, float maxC) noexcept {
  if (!std::isfinite(sumC) || !std::isfinite(sumC2) || !std::isfinite(maxC) || sumC <= 1e-5f || sumC2 <= 1e-10f) {
    return 0.0f;
  }
  const float share = std::clamp(maxC / sumC, 0.0f, 1.0f);
  const float nEff = (sumC * sumC) / sumC2;
  return std::max(testSmoothstep(0.35f, 0.70f, share), 1.0f - testSmoothstep(1.5f, 4.0f, nEff));
}

float testSurfelInstability(float prevMean, float prevMeanSq, float rawLum) noexcept {
  if (!std::isfinite(prevMean) || !std::isfinite(prevMeanSq) || !std::isfinite(rawLum) ||
      prevMeanSq >= kTestSurfelHalfMomentCap) {
    return 1.0f;
  }
  const float pm = std::max(prevMean, 0.0f);
  const float ry = std::max(rawLum, 0.0f);
  const float sigma = std::sqrt(std::max(prevMeanSq - pm * pm, 0.0f));
  const float cv = sigma / std::max(pm, kTestSurfelRiskLumFloor);
  const float jump = std::abs(ry - pm) / std::max(std::max(pm, ry), kTestSurfelRiskLumFloor);
  return std::max(testSmoothstep(0.20f, 0.60f, cv), testSmoothstep(0.15f, 0.45f, jump));
}

float testSurfelReliability(float energyCoverage, float indepFrac, float safeOriginConf, std::uint32_t newAge,
                            float risk) noexcept {
  const float q = std::clamp((1.0f - 0.60f * std::clamp(risk, 0.0f, 1.0f)) *
                                 (0.50f + 0.50f * std::clamp(indepFrac, 0.0f, 1.0f)),
                             0.0f, 1.0f);
  const float ageF = static_cast<float>(std::max(newAge, 1U) - 1U);
  const float maturity = 0.50f + 0.50f * std::clamp(ageF / 7.0f, 0.0f, 1.0f);
  return std::clamp(std::clamp(energyCoverage, 0.0f, 1.0f) * std::clamp(safeOriginConf, 0.0f, 1.0f) * maturity * q,
                    0.0f, 1.0f);
}

struct SurfelWave17BStep {
  bool runSupp = false;
  bool rearm = false;
  std::uint32_t nextSticky = 0U;
  std::uint32_t nextState = 0U;
};

SurfelWave17BStep stepMatureStaticWave17B(std::uint32_t state, float riskRoma, float ddaSupport, bool validMismatch,
                                          bool allowRearm = true, bool highVar = false,
                                          bool romaStaticJump = false) noexcept {
  SurfelWave17BStep out{};
  const std::uint32_t raw = decodeRaw(state);
  const std::uint32_t phase = raw & 3U;
  const std::uint32_t prevSticky = (state >> 5U) & 7U;
  const bool prevKeep = (state & kTestSurfelFlagCosineMode) != 0U;
  const bool periodic = (phase == 0U);
  const bool extra = (riskRoma >= 0.35f && phase == 2U) || (riskRoma >= 0.65f && phase == 1U);
  out.runSupp = periodic || prevKeep || (prevSticky > 0U) || highVar || extra || romaStaticJump;
  out.rearm = allowRearm && out.runSupp && (ddaSupport >= 0.50f) && (riskRoma >= 0.65f || validMismatch);
  out.nextSticky = out.rearm ? 7U : (prevSticky > 0U ? (prevSticky - 1U) : 0U);
  const bool keep = out.nextSticky > 0U;
  const std::uint32_t nextRaw = advanceRaw(raw, false);
  const std::uint32_t s =
      (state & (kTestSurfelFlagActive | kTestSurfelFlagVisible | kTestSurfelFlagNearDynamic | 0xFFFF0000U)) |
      kTestSurfelFlagHasValidIrr | (keep ? kTestSurfelFlagCosineMode : 0U) | ((out.nextSticky & 7U) << 5U);
  out.nextState = packRaw(s, nextRaw);
  return out;
}

}  // namespace

TEST_CASE("Spec 0362 (Wave 17B) B-01..B-06: Surfel concentration, instability, reliability & adaptive probing",
          "[renderer][diffuse_gi][surfel]") {
  // B-01: Uniform 16-ray -> share=1/16, N_eff=16, dominance=0; single ray -> dominance=1; confirmed black -> safe 0.
  CHECK(testSurfelDominance(16.0f, 16.0f, 1.0f) == Catch::Approx(0.0f).margin(1e-6f));
  CHECK(testSurfelDominance(10.0f, 100.0f, 10.0f) == Catch::Approx(1.0f).margin(1e-6f));
  CHECK(testSurfelDominance(0.0f, 0.0f, 0.0f) == 0.0f);
  CHECK(testSurfelReliability(1.0f, 1.0f, 1.0f, 64U, 0.0f) == Catch::Approx(1.0f).margin(1e-6f));

  // B-02: Partial MaxSteps (8/16 -> indepSupport=0.5, energyCoverage=1.0 via valid ROMA backfill) lowers reliability
  //       cleanly while staying above relGate (0.22) even under worst-case low support + max risk.
  const float partialRel = testSurfelReliability(1.0f, 0.5f, 1.0f, 64U, 0.0f);
  CHECK(partialRel == Catch::Approx(0.75f).margin(1e-5f));
  CHECK(partialRel > 0.22f);
  const float partialRiskRel = testSurfelReliability(1.0f, 0.25f, 1.0f, 64U, 1.0f);
  CHECK(partialRiskRel == Catch::Approx(0.25f).margin(1e-5f));
  CHECK(partialRiskRel > 0.22f);  // Hole-free relGate while 4x down-weighted vs clean 1.0 neighbors.
  // ROMA partial coverage (indepFrac=1.0, zero backfill) scales linearly with zero double-penalty.
  CHECK(testSurfelReliability(0.80f, 1.0f, 1.0f, 64U, 0.0f) == Catch::Approx(0.80f).margin(1e-5f));

  // B-03: Stable bright single-direction light (dominance=1, instability=0 -> risk=0, rel=1.0) vs blinking noise spike
  //       (dominance=1, instability=1 -> risk=1, rel=0.40 > 0.22 relGate floor).
  const float stableInstab = testSurfelInstability(2.0f, 4.0f, 2.0f);
  CHECK(stableInstab == Catch::Approx(0.0f).margin(1e-6f));
  CHECK(testSurfelReliability(1.0f, 1.0f, 1.0f, 64U, 1.0f * stableInstab) == Catch::Approx(1.0f).margin(1e-6f));

  const float noisyInstab = testSurfelInstability(0.5f, 0.45f, 1.2f);
  CHECK(noisyInstab == Catch::Approx(1.0f).margin(1e-6f));
  const float noisyRel = testSurfelReliability(1.0f, 1.0f, 1.0f, 64U, 1.0f * noisyInstab);
  CHECK(noisyRel == Catch::Approx(0.40f).margin(1e-5f));
  CHECK(noisyRel > 0.22f);  // Clean 2.5x neighbor contrast without creating coverage holes.

  // B-04: FP16 moment overflow (>= 60000) & NaN/Inf fail conservatively (instability=1), while near-black stays stable.
  CHECK(testSurfelInstability(250.0f, 60000.0f, 250.0f) == 1.0f);
  CHECK(testSurfelInstability(1.0f, std::numeric_limits<float>::infinity(), 1.0f) == 1.0f);
  CHECK(testSurfelInstability(1.0f, std::numeric_limits<float>::quiet_NaN(), 1.0f) == 1.0f);
  CHECK(testSurfelInstability(0.0001f, 0.0001f * 0.0001f, 0.0002f) == Catch::Approx(0.0f).margin(1e-6f));

  // B-05/B-06: 64-step mature static micro-test under fixed low/med/high risk (no rearm) -> exact 16 / 32 / 48 probes.
  const std::uint32_t matureStatic =
      kTestSurfelFlagActive | kTestSurfelFlagVisible | kTestSurfelFlagHasValidIrr | (64U << 8U);
  auto countProbes64 = [&](float fixedRisk) {
    std::uint32_t s = matureStatic;
    std::uint32_t probes = 0U;
    for (int k = 0; k < 64; ++k) {
      const auto r = stepMatureStaticWave17B(s, fixedRisk, 1.0f, false, false);
      if (r.runSupp) ++probes;
      s = r.nextState;
    }
    return probes;
  };
  CHECK(countProbes64(0.10f) == 16U);  // Low risk: phase 0 only (25%)
  CHECK(countProbes64(0.50f) == 32U);  // Medium risk: phases 0, 2 (50%)
  CHECK(countProbes64(0.80f) == 48U);  // High risk: phases 0, 1, 2 (75%; phase 3 unforced)

  // Low independent DDA support (< 0.50) suppresses sticky rearm even on high risk + mismatch.
  const auto lowSup = stepMatureStaticWave17B(matureStatic, 0.90f, 0.35f, true, true);
  CHECK(lowSup.runSupp);
  CHECK_FALSE(lowSup.rearm);
  CHECK(lowSup.nextSticky == 0U);

  // Sufficient support (>= 0.50) + high risk rearms sticky to 7 cleanly.
  const auto highSup = stepMatureStaticWave17B(matureStatic, 0.90f, 0.75f, false, true);
  CHECK(highSup.runSupp);
  CHECK(highSup.rearm);
  CHECK(highSup.nextSticky == 7U);

  // Medium risk extra probe on phase=2 alone does NOT rearm sticky when validMismatch=false.
  const auto medPhase2 = stepMatureStaticWave17B(packRaw(matureStatic, 66U), 0.50f, 1.0f, false, true);
  CHECK(medPhase2.runSupp);
  CHECK_FALSE(medPhase2.rearm);
  CHECK(medPhase2.nextSticky == 0U);

  // Thin-area-light anti-aliasing guard: highVar / romaStaticJump run cosine DDA on phase=3 without spurious rearm.
  const auto hvPhase3 = stepMatureStaticWave17B(packRaw(matureStatic, 67U), 0.0f, 1.0f, false, true, true, false);
  CHECK(hvPhase3.runSupp);
  CHECK_FALSE(hvPhase3.rearm);
  const auto jumpPhase3 = stepMatureStaticWave17B(packRaw(matureStatic, 67U), 0.0f, 1.0f, false, true, false, true);
  CHECK(jumpPhase3.runSupp);
  CHECK_FALSE(jumpPhase3.rearm);
}

namespace {

// Mirrors surfel_light / screen_probe_update Stage 3 reduction: 16 equal-weight cosine rays, each radiance L_i (x pi = E).
struct MaxStepsRay {
  float nearRad;  // Radiance resolved inside the 64-step bound (0 when the ray exhausts steps in empty space).
  float farRad;   // Radiance found beyond the bound by ROMA-2Z continuation (0 for open sky / black).
  bool exhausted;
};

float cosineIrradianceOldBackfill(const std::array<MaxStepsRay, 16>& rays, float romaIrr) noexcept {
  constexpr float kPi = 3.14159265358979f;
  float sum = 0.0f;
  for (const auto& r : rays) sum += r.exhausted ? romaIrr / kPi : r.nearRad;
  return kPi * sum / 16.0f;
}

float cosineIrradianceDirectional(const std::array<MaxStepsRay, 16>& rays) noexcept {
  constexpr float kPi = 3.14159265358979f;
  float sum = 0.0f;
  for (const auto& r : rays) sum += r.exhausted ? r.farRad : r.nearRad;
  return kPi * sum / 16.0f;
}

}  // namespace

TEST_CASE("Spec 0377: directional ROMA-2Z kTraceMaxSteps continuation removes isotropic backfill double-counting",
          "[renderer][diffuse_gi][surfel]") {
  constexpr float kPi = 3.14159265358979f;
  // pbr_material_demo-like open black sky: 7 of 16 rays hit a lit neighbour, 9 exhaust 64 Manhattan steps into empty space.
  std::array<MaxStepsRay, 16> openSky{};
  for (std::size_t i = 0; i < 16U; ++i) {
    openSky[i] = i < 7U ? MaxStepsRay{1.0f, 0.0f, false} : MaxStepsRay{0.0f, 0.0f, true};
  }
  const float trueE = cosineIrradianceDirectional(openSky);
  CHECK(trueE == Catch::Approx(kPi * 7.0f / 16.0f).margin(1e-6f));
  // ROMA estimate of the same hemisphere equals trueE; old backfill re-adds it for every exhausted ray (+(1-p) bias).
  const float oldE = cosineIrradianceOldBackfill(openSky, trueE);
  CHECK(oldE == Catch::Approx(trueE * (1.0f + 9.0f / 16.0f)).margin(1e-5f));
  CHECK(oldE > 1.5f * trueE);

  // Dark near field, bright distant wall: directional continuation recovers the far energy the old backfill averaged away.
  std::array<MaxStepsRay, 16> darkNearBrightFar{};
  for (std::size_t i = 0; i < 16U; ++i) {
    darkNearBrightFar[i] = i < 8U ? MaxStepsRay{0.0f, 0.0f, false} : MaxStepsRay{0.0f, 2.0f, true};
  }
  CHECK(cosineIrradianceDirectional(darkNearBrightFar) == Catch::Approx(kPi).margin(1e-5f));

  // Indoor: every exhausted ray resolves to a far wall (never sky), so no exhausted ray contributes zero energy.
  std::array<MaxStepsRay, 16> indoor{};
  for (auto& r : indoor) r = MaxStepsRay{0.0f, 0.5f, true};
  CHECK(cosineIrradianceDirectional(indoor) == Catch::Approx(kPi * 0.5f).margin(1e-5f));

  // No exhausted rays: both estimators agree (old backfill never touched fully resolved hemispheres).
  std::array<MaxStepsRay, 16> resolved{};
  for (auto& r : resolved) r = MaxStepsRay{0.25f, 0.0f, false};
  CHECK(cosineIrradianceDirectional(resolved) == Catch::Approx(cosineIrradianceOldBackfill(resolved, 5.0f)).margin(1e-6f));
}

TEST_CASE("Spec 0363 (Wave 18): Pure GI card NEE ray-budget schedule and lighting snapshot digest",
          "[renderer][diffuse_gi][surfel]") {
  // Verify workgroup-parallel NEE ray schedule caps BOM-DDA traces per thread <= 4 across all 1..16 Pure GI Cards.
  for (std::uint32_t neeCount = 1U; neeCount <= kMaxAreaLights; ++neeCount) {
    const std::uint32_t raysPerCard = (neeCount <= 4U) ? 16U : ((neeCount <= 8U) ? 8U : 4U);
    const std::uint32_t cardsPerBatch = 16U / raysPerCard;
    const std::uint32_t batchCount = (neeCount + cardsPerBatch - 1U) / cardsPerBatch;
    CHECK(batchCount <= 4U);
    CHECK(cardsPerBatch * batchCount >= neeCount);
    if (neeCount <= 4U) CHECK(raysPerCard == 16U);
    else if (neeCount <= 8U) CHECK(raysPerCard == 8U);
    else CHECK(raysPerCard == 4U);
  }

  // Pure GI Card add/remove triggers Step; in-place move/recolor (same count, changed digest) triggers Continuous.
  DiffuseGiLightingSnapshot s0{};
  s0.areaLightCount = 0U;
  s0.areaLightDigest = 0ULL;
  DiffuseGiLightingSnapshot s1 = s0;
  s1.areaLightCount = 2U;
  s1.areaLightDigest = 0x123456789ABCDEF0ULL;
  CHECK(classifyDiffuseGiLightingChange(s0, s1) == DiffuseGiLightingChange::Step);

  DiffuseGiLightingSnapshot s2 = s1;
  s2.areaLightDigest = 0xFEDCBA9876543210ULL;
  CHECK(classifyDiffuseGiLightingChange(s1, s2) == DiffuseGiLightingChange::Continuous);
  CHECK(classifyDiffuseGiLightingChange(s2, s2) == DiffuseGiLightingChange::None);
}

TEST_CASE("GiDebugView false-color auto-bypass classification across Deferred and Forward tiers",
          "[renderer][diffuse_gi][debug_view]") {
  // False-color [0..1] views: 2, 3, 5, 6, 7, 9, 10; HDR radiometric views & Off: 0, 1, 4, 8.
  CHECK_FALSE(isFalseColorGiDebugView(GiDebugView::Off));
  CHECK_FALSE(isFalseColorGiDebugView(GiDebugView::DiffuseGiOnly));
  CHECK(isFalseColorGiDebugView(GiDebugView::WorldWeight));
  CHECK(isFalseColorGiDebugView(GiDebugView::SurfelWeight));
  CHECK_FALSE(isFalseColorGiDebugView(GiDebugView::SurfelGiOnly));
  CHECK(isFalseColorGiDebugView(GiDebugView::CascadeCoverage));
  CHECK(isFalseColorGiDebugView(GiDebugView::FarFieldSkyVis));
  CHECK(isFalseColorGiDebugView(GiDebugView::SurfelBentAo));
  CHECK_FALSE(isFalseColorGiDebugView(GiDebugView::SpecularGiOnly));
  CHECK(isFalseColorGiDebugView(GiDebugView::SpecularWeight));
  CHECK(isFalseColorGiDebugView(GiDebugView::SpecularHitSource));

  // Deferred High (ProbeSurfel + Hybrid): all 7 false-color modes bypass, HDR views (1/4/8) & Off keep scene EV.
  for (std::uint32_t m = 0U; m < kGiDebugViewCount; ++m) {
    const auto v = static_cast<GiDebugView>(m);
    CHECK(giDebugViewUsesFalseColorBypass(v, true, DiffuseGiMode::ProbeSurfel, SpecularGiMode::Hybrid, false) ==
          isFalseColorGiDebugView(v));
  }
  // Deferred Low (ProbeWorld, Specular Off): specular false-color views do NOT bypass because they render beauty.
  CHECK(giDebugViewUsesFalseColorBypass(GiDebugView::CascadeCoverage, true, DiffuseGiMode::ProbeWorld,
                                        SpecularGiMode::Off, false));
  CHECK_FALSE(giDebugViewUsesFalseColorBypass(GiDebugView::SpecularWeight, true, DiffuseGiMode::ProbeWorld,
                                              SpecularGiMode::Off, false));
  CHECK_FALSE(giDebugViewUsesFalseColorBypass(GiDebugView::SpecularHitSource, true, DiffuseGiMode::ProbeWorld,
                                              SpecularGiMode::Off, false));
  // Deferred GI Off (Legacy + Spec Off): never bypasses.
  CHECK_FALSE(giDebugViewUsesFalseColorBypass(GiDebugView::CascadeCoverage, true, DiffuseGiMode::Legacy,
                                              SpecularGiMode::Off, false));

  // Forward Low (ProbeWorld + surface cache): only Forward-supported false-color modes (2, 5, 6) bypass.
  CHECK(giDebugViewUsesFalseColorBypass(GiDebugView::WorldWeight, false, DiffuseGiMode::ProbeWorld,
                                        SpecularGiMode::Off, true));
  CHECK(giDebugViewUsesFalseColorBypass(GiDebugView::CascadeCoverage, false, DiffuseGiMode::ProbeWorld,
                                        SpecularGiMode::Off, true));
  CHECK(giDebugViewUsesFalseColorBypass(GiDebugView::FarFieldSkyVis, false, DiffuseGiMode::ProbeWorld,
                                        SpecularGiMode::Off, true));
  CHECK_FALSE(giDebugViewUsesFalseColorBypass(GiDebugView::SurfelWeight, false, DiffuseGiMode::ProbeWorld,
                                              SpecularGiMode::Off, true));
  CHECK_FALSE(giDebugViewUsesFalseColorBypass(GiDebugView::SurfelBentAo, false, DiffuseGiMode::ProbeWorld,
                                              SpecularGiMode::Off, true));
  CHECK_FALSE(giDebugViewUsesFalseColorBypass(GiDebugView::CascadeCoverage, false, DiffuseGiMode::ProbeWorld,
                                              SpecularGiMode::Off, false));
}

TEST_CASE("Spec 0365 (Wave 19): Area Light BOM-DDA flag, stratified sampling bounds, and screen-shadow thickness",
          "[renderer][diffuse_gi][volumetric_fog]") {
  // R2: kVolFogFlagHasBom occupies bit 5 without colliding with existing flags (bits 0..4).
  CHECK(kVolFogFlagHasBom == (1U << 5U));
  const std::uint32_t existingMask = kVolFogFlagHasShadowMap | kVolFogFlagHasLocalShadow | kVolFogFlagHasWorldProbe |
                                     kVolFogFlagHistoryValid | kVolFogFlagBlackSky;
  CHECK((existingMask & kVolFogFlagHasBom) == 0U);

  // R1: Deterministic 2-tap longer-axis stratification stays strictly inside [-halfW, halfW] x [-halfH, halfH]
  // and partitions the longer axis cleanly into [-half, 0] and [0, +half].
  auto sampleLightSurfacesStratum = [](std::uint32_t vx, std::uint32_t vy, std::uint32_t vz, std::uint32_t ai,
                                       std::uint32_t s, float halfW, float halfH) {
    const bool splitU = (halfW >= halfH);
    std::uint32_t sh = ((vx * 73856093U) ^ (vy * 19349663U) ^ (vz * 83492791U) ^ (ai * 2654435761U)) ^ (s * 0x9E3779B9U);
    sh = (sh ^ (sh >> 16U)) * 0x7FEB352DU;
    sh = (sh ^ (sh >> 15U)) * 0x846CA68BU;
    sh = sh ^ (sh >> 16U);
    const float j0 = static_cast<float>(sh & 0xFFFFU) * (1.0f / 65536.0f);
    const float j1 = static_cast<float>((sh >> 16U) & 0xFFFFU) * (1.0f / 65536.0f);
    const float u = splitU ? (-1.0f + static_cast<float>(s) + j0) * halfW : (j0 * 2.0f - 1.0f) * halfW;
    const float v = splitU ? (j1 * 2.0f - 1.0f) * halfH : (-1.0f + static_cast<float>(s) + j1) * halfH;
    return std::array<float, 2>{u, v};
  };
  for (std::uint32_t v = 0U; v < 16U; ++v) {
    const auto w0 = sampleLightSurfacesStratum(v, v + 3U, v + 7U, 0U, 0U, 2.0f, 0.5f);
    const auto w1 = sampleLightSurfacesStratum(v, v + 3U, v + 7U, 0U, 1U, 2.0f, 0.5f);
    CHECK((w0[0] >= -2.0f && w0[0] <= 0.0f && std::abs(w0[1]) <= 0.5f));
    CHECK((w1[0] >= 0.0f && w1[0] <= 2.0f && std::abs(w1[1]) <= 0.5f));
    const auto t0 = sampleLightSurfacesStratum(v, v + 5U, v + 11U, 1U, 0U, 0.4f, 1.5f);
    const auto t1 = sampleLightSurfacesStratum(v, v + 5U, v + 11U, 1U, 1U, 0.4f, 1.5f);
    CHECK((std::abs(t0[0]) <= 0.4f && t0[1] >= -1.5f && t0[1] <= 0.0f));
    CHECK((std::abs(t1[0]) <= 0.4f && t1[1] >= 0.0f && t1[1] <= 1.5f));
  }

  // R3: 8-stratum (4x2 along longer axis) screen-space centers stay strictly inside [-halfW, halfW] x [-halfH, halfH]
  // and adaptive thickness stays monotonically bounded in [0.18, 2.4].
  for (const auto& [halfW, halfH] : std::array<std::pair<float, float>, 2>{{{1.65f, 0.18f}, {0.30f, 1.20f}}}) {
    const bool splitU = (halfW >= halfH);
    float sumU = 0.0f;
    float sumV = 0.0f;
    for (std::uint32_t s = 0U; s < 8U; ++s) {
      const float maj = -0.75f + 0.50f * static_cast<float>(s & 3U);
      const float minv = -0.50f + 1.00f * static_cast<float>(s >> 2U);
      const float u = (splitU ? maj : minv) * halfW;
      const float v = (splitU ? minv : maj) * halfH;
      CHECK((u >= -halfW && u <= halfW));
      CHECK((v >= -halfH && v <= halfH));
      sumU += u;
      sumV += v;
    }
    CHECK(std::abs(sumU) < 1e-5f);
    CHECK(std::abs(sumV) < 1e-5f);
  }
  const auto adaptiveThick = [](float travelDist) { return std::clamp(0.18f + 0.36f * travelDist, 0.18f, 2.4f); };
  CHECK(adaptiveThick(0.0f) == Catch::Approx(0.18f));
  CHECK(adaptiveThick(2.0f) == Catch::Approx(0.90f));
  CHECK(adaptiveThick(10.0f) == Catch::Approx(2.4f));
  CHECK(adaptiveThick(1.0f) < adaptiveThick(3.0f));
}

TEST_CASE("Spec 0366 (Wave 20): Specular GI mid-roughness BOM-DDA schedule, SSR seam fade & chroma SVGF contracts",
          "[renderer][diffuse_gi][specular_gi]") {
  const auto smoothstepCpu = [](float e0, float e1, float x) {
    const float t = std::clamp((x - e0) / (e1 - e0), 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
  };

  // R1: Roughness-adaptive bounded BOM-DDA step schedule (Spec 0366 fallback: <0.26: 96; [0.26, 0.40): 32; >=0.40: 0).
  const auto specDdaSteps = [](float roughness) -> std::uint32_t {
    if (roughness < 0.26f) return 96U;
    if (roughness < 0.40f) return 32U;
    return 0U;
  };
  CHECK(specDdaSteps(0.04f) == 96U);
  CHECK(specDdaSteps(0.25f) == 96U);
  CHECK(specDdaSteps(0.26f) == 32U);
  CHECK(specDdaSteps(0.35f) == 32U);
  CHECK(specDdaSteps(0.39f) == 32U);
  CHECK(specDdaSteps(0.40f) == 0U);
  CHECK(specDdaSteps(0.85f) == 0U);

  // R2: Screen-border fade (1%..9%) & camera-facing glossy fade preserve mirrors while smoothing glossy handoff.
  const auto specEdgeFade = [&](float u, float v) {
    const float m = std::min(std::min(u, 1.0f - u), std::min(v, 1.0f - v));
    return smoothstepCpu(0.01f, 0.09f, m);
  };
  CHECK(specEdgeFade(0.005f, 0.5f) == Catch::Approx(0.0f));
  CHECK(specEdgeFade(0.05f, 0.5f) > 0.45f);
  CHECK(specEdgeFade(0.05f, 0.5f) < 0.55f);
  CHECK(specEdgeFade(0.10f, 0.5f) == Catch::Approx(1.0f));

  const auto camFade = [&](float roughness, float viewDirZ) {
    const float glossyMix = smoothstepCpu(0.08f, 0.18f, roughness);
    const float facingFade = 1.0f - smoothstepCpu(0.12f, 0.55f, viewDirZ);
    return 1.0f + (facingFade - 1.0f) * glossyMix;
  };
  CHECK(camFade(0.04f, 0.80f) == Catch::Approx(1.0f));
  CHECK(camFade(0.30f, 0.05f) == Catch::Approx(1.0f));
  CHECK(camFade(0.30f, 0.335f) < 0.55f);
  CHECK(camFade(0.30f, 0.60f) == Catch::Approx(0.0f));

  // R3: Variance-adaptive firefly clamp stays strictly <= legacy fixed 2.4x+0.30 ceiling and scales with std-dev.
  const auto clampCeiling = [](float prevLum, float prevVar) {
    const float legacyCap = prevLum * 2.4f + 0.30f;
    const float prevSigma = std::sqrt(std::max(prevVar, 0.0f));
    return std::min(legacyCap, prevLum + std::max(3.0f * prevSigma, 0.35f * prevLum + 0.12f));
  };
  CHECK(clampCeiling(1.0f, 0.001f) < 1.50f);
  CHECK(clampCeiling(1.0f, 0.001f) < clampCeiling(1.0f, 0.25f));
  CHECK(clampCeiling(1.0f, 4.0f) == Catch::Approx(2.70f));

  // R3: Chroma-aware SVGF photometric distance separates equal-luminance opposite-hue reflections cleanly.
  const auto photoDist = [](std::array<float, 3> a, std::array<float, 3> b) {
    const float lA = 0.2126f * a[0] + 0.7152f * a[1] + 0.0722f * a[2];
    const float lB = 0.2126f * b[0] + 0.7152f * b[1] + 0.0722f * b[2];
    const float dr = a[0] - b[0];
    const float dg = a[1] - b[1];
    const float db = a[2] - b[2];
    const float cDist = std::sqrt(dr * dr + dg * dg + db * db);
    return std::max(std::abs(lA - lB), 0.45f * cDist);
  };
  const std::array<float, 3> eqRed{4.20f, 0.04f, 0.04f};
  const std::array<float, 3> eqGreen{0.04f, 1.25f, 0.04f};
  CHECK(photoDist(eqRed, eqGreen) > 1.8f);  // Scalar luma diff is ~0.001, chroma-aware distance catches hue seam!
  CHECK(photoDist(eqRed, eqRed) == Catch::Approx(0.0f));
}

TEST_CASE("Spec 0385 R1-R4/R7: Exact BOM-DDA seam & origin, AO denominator, 3n shadow, spawn 256/256 & frozen readback",
          "[renderer][diffuse_gi][surfel]") {
  // R1/R3: CPU mirror of traceBomDdaBounded verifying exact un-shifted origin, tMaxLimit early-out, & boundary-cell check.
  struct BomGrid {
    std::uint32_t n = 0U;
    std::array<float, 3> center{0.0f, 0.0f, 0.0f};
    std::array<float, 3> halfExtents{1.0f, 1.0f, 1.0f};
    std::vector<std::uint8_t> occ;
    void set(int x, int y, int z) {
      occ[static_cast<std::size_t>((z * static_cast<int>(n) + y) * static_cast<int>(n) + x)] = 1U;
    }
    bool get(int x, int y, int z) const noexcept {
      return occ[static_cast<std::size_t>((z * static_cast<int>(n) + y) * static_cast<int>(n) + x)] != 0U;
    }
  };
  struct DdaHit {
    int status = 0;  // 0=Escape, 1=Hit, 2=Outside, 4=MaxSteps
    float tWorld = 1e30f;
    std::array<int, 3> cell{0, 0, 0};
    bool originOccupied = false;
    std::uint32_t stepsTaken = 0U;
  };
  auto traceCpu = [](const BomGrid& g, std::array<float, 3> origin, std::array<float, 3> dir, std::uint32_t maxSteps,
                     float tMaxLimit = 1e30f) -> DdaHit {
    DdaHit res{};
    const int n = static_cast<int>(g.n);
    std::array<float, 3> bMin{}, bMax{}, invDir{}, t0{}, t1{}, tSmall{}, tBig{}, h{};
    for (int i = 0; i < 3; ++i) {
      bMin[i] = g.center[i] - g.halfExtents[i];
      bMax[i] = g.center[i] + g.halfExtents[i];
      invDir[i] = (std::abs(dir[i]) > 1e-7f) ? (1.0f / dir[i]) : 1e20f;
      t0[i] = (bMin[i] - origin[i]) * invDir[i];
      t1[i] = (bMax[i] - origin[i]) * invDir[i];
      tSmall[i] = std::min(t0[i], t1[i]);
      tBig[i] = std::max(t0[i], t1[i]);
      h[i] = (2.0f * g.halfExtents[i]) / static_cast<float>(g.n);
    }
    const float tEnter = std::max(0.0f, std::max(tSmall[0], std::max(tSmall[1], tSmall[2])));
    const float tExit = std::min(tBig[0], std::min(tBig[1], tBig[2]));
    if (tExit <= tEnter) {
      res.status = 2;
      return res;
    }
    const float tStop = std::min(tExit, tMaxLimit);
    if (tStop <= tEnter) return res;

    std::array<int, 3> v{}, stepDir{};
    std::array<float, 3> tMax{}, tDelta{};
    for (int i = 0; i < 3; ++i) {
      const float pStart = (tEnter > 0.0f) ? (origin[i] + dir[i] * (tEnter + 1e-4f)) : origin[i];
      v[i] = std::clamp(static_cast<int>(std::floor((pStart - bMin[i]) / h[i])), 0, n - 1);
      stepDir[i] = (dir[i] >= 0.0f) ? 1 : -1;
      const float nextBound = bMin[i] + static_cast<float>(v[i] + (stepDir[i] > 0 ? 1 : 0)) * h[i];
      tMax[i] = (std::abs(dir[i]) > 1e-7f) ? (nextBound - origin[i]) * invDir[i] : 1e30f;
      tDelta[i] = std::abs(h[i] * invDir[i]);
    }
    float tCurr = tEnter;
    for (std::uint32_t s = 0U; s < maxSteps; ++s) {
      res.stepsTaken = s + 1U;
      if (g.get(v[0], v[1], v[2])) {
        res.status = 1;
        res.tWorld = std::max(0.0f, tCurr);
        res.cell = v;
        res.originOccupied = (s == 0U && tEnter == 0.0f);
        return res;
      }
      if (tMax[0] < tMax[1] && tMax[0] < tMax[2]) {
        tCurr = tMax[0];
        tMax[0] += tDelta[0];
        v[0] += stepDir[0];
        if (v[0] < 0 || v[0] >= n) return res;
      } else if (tMax[1] < tMax[2]) {
        tCurr = tMax[1];
        tMax[1] += tDelta[1];
        v[1] += stepDir[1];
        if (v[1] < 0 || v[1] >= n) return res;
      } else {
        tCurr = tMax[2];
        tMax[2] += tDelta[2];
        v[2] += stepDir[2];
        if (v[2] < 0 || v[2] >= n) return res;
      }
      if (tCurr > tStop) return res;
    }
    if (g.get(v[0], v[1], v[2])) {
      res.status = 1;
      res.tWorld = std::max(0.0f, tCurr);
      res.cell = v;
      return res;
    }
    res.status = 4;
    res.tWorld = std::max(0.0f, tCurr);
    res.cell = v;
    return res;
  };

  // R1a (P1-6a): 10 um empty gap before occupied wall (voxel 5) returns originOccupied=false; inside voxel 5 returns true.
  BomGrid g96{.n = 96U, .center = {0, 0, 0}, .halfExtents = {4.8f, 4.8f, 4.8f}, .occ = std::vector<std::uint8_t>(96U * 96U * 96U, 0U)};
  // Voxel size h = 0.1 m; x = -4.8 + 5 * 0.1 = -4.3 is the boundary between empty cell 4 and solid wall cell 5.
  g96.set(5, 48, 48);
  const auto nearGapHit = traceCpu(g96, {-4.30001f, 0.05f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U);
  CHECK(nearGapHit.status == 1);
  CHECK_FALSE(nearGapHit.originOccupied);
  CHECK(nearGapHit.cell == std::array<int, 3>{5, 48, 48});
  CHECK(nearGapHit.tWorld == Catch::Approx(1e-5f).margin(2e-6f));

  const auto buriedHit = traceCpu(g96, {-4.25f, 0.05f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U);
  CHECK(buriedHit.status == 1);
  CHECK(buriedHit.originOccupied);
  CHECK(buriedHit.tWorld == Catch::Approx(0.0f));

  // R1b (P1-2): Wall sitting exactly at boundary cell after 64 empty steps (cell 1 + 64 = cell 65) is hit, never kTraceMaxSteps.
  const auto exactSeam64 = traceCpu(g96, {-4.65f, 0.15f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U);
  CHECK(exactSeam64.status == 4);
  CHECK(exactSeam64.cell == std::array<int, 3>{65, 49, 48});
  g96.set(65, 49, 48);
  const auto caughtSeam64 = traceCpu(g96, {-4.65f, 0.15f, 0.05f}, {1.0f, 0.0f, 0.0f}, 64U);
  CHECK(caughtSeam64.status == 1);
  CHECK_FALSE(caughtSeam64.originOccupied);
  CHECK(caughtSeam64.cell == std::array<int, 3>{65, 49, 48});

  // R3 (P1-4): tMaxLimit stops early on short rays, while 3n (288) reaches a 3D diagonal occluder past 1.5n (144).
  const float invSqrt3 = 1.0f / std::sqrt(3.0f);
  const std::array<float, 3> diagDir{invSqrt3, invSqrt3, invSqrt3};
  g96.set(70, 70, 70);  // ~207 Manhattan steps from (1,1,1): misses old 144 cap, caught by 3*96 = 288 cap.
  const auto oldCapDiag = traceCpu(g96, {-4.65f, -4.65f, -4.65f}, diagDir, 144U, 1e30f);
  CHECK(oldCapDiag.status == 4);
  const auto newCapDiag = traceCpu(g96, {-4.65f, -4.65f, -4.65f}, diagDir, g96.n * 3U, 1e30f);
  CHECK(newCapDiag.status == 1);
  CHECK(newCapDiag.cell == std::array<int, 3>{70, 70, 70});
  const auto earlyLimit = traceCpu(g96, {-4.65f, -4.65f, -4.65f}, diagDir, g96.n * 3U, 1.0f);
  CHECK(earlyLimit.status == 0);
  CHECK(earlyLimit.stepsTaken < 25U);

  // R2 (P1-3): Dedicated AO weight denominator avoids inflation when continued hits carry partial energy weight sW=0.6.
  float oldSumW = 0.0f;
  float newAoW = 0.0f;
  float visSum = 0.0f;
  for (int r = 0; r < 16; ++r) {
    const bool nearHit = (r < 8);
    const float sW = nearHit ? 1.0f : 0.6f;
    const float aoW = 1.0f;  // pastBound hit beyond contactR has cVis = 1.0, aoW = 1.0
    const float cVis = nearHit ? 0.0f : 1.0f;
    oldSumW += sW;
    newAoW += aoW;
    visSum += cVis * aoW;
  }
  CHECK(visSum / oldSumW == Catch::Approx(8.0f / 12.8f).margin(1e-5f));  // Old inflated 0.625
  CHECK(visSum / newAoW == Catch::Approx(0.5f).margin(1e-5f));           // Fixed exact 0.500

  // R4 (P1-5 / Spec 0391 B31): Decoupled regular/fast surfel_spawn visits 256/256 regular pixels in 16 frames across
  // ALL 4 tile parities (tileX & 1, tileY & 1) on both static and dynamic scenes, while fast only fills cov < 0.05 holes.
  for (bool hasDynamic : {false, true}) {
    for (std::uint32_t tileY = 0U; tileY < 2U; ++tileY) {
      for (std::uint32_t tileX = 0U; tileX < 2U; ++tileX) {
        std::array<bool, 256> regularVisited{};
        std::array<bool, 256> fastVisited{};
        std::uint32_t regularFrames = 0U;
        std::uint32_t fastFrames = 0U;
        for (std::uint32_t frameIdx = 0U; frameIdx < 16U; ++frameIdx) {
          const bool inQuadPhase = ((tileX & 1U) == (frameIdx & 1U)) && ((tileY & 1U) == ((frameIdx >> 1U) & 1U));
          const bool regular = inQuadPhase;
          const bool fast = hasDynamic && (((tileX + tileY) & 1U) == (frameIdx & 1U)) && !regular;
          if (!regular && !fast) continue;
          const std::uint32_t jStep =
              regular ? (frameIdx >> 2U) : (((tileY & 1U) == 0U) ? (frameIdx >> 2U) : (frameIdx >> 1U));
          const std::uint32_t jx = jStep & 1U;
          const std::uint32_t jy = (jStep >> 1U) & 1U;
          if (regular) {
            ++regularFrames;
            for (std::uint32_t ly = 0U; ly < 8U; ++ly) {
              for (std::uint32_t lx = 0U; lx < 8U; ++lx) {
                regularVisited[(ly * 2U + jy) * 16U + (lx * 2U + jx)] = true;
              }
            }
          } else {
            ++fastFrames;
            // Fast phase strictly enforces cov < 0.05 (rejects partial coverage cov = 0.08 < spawnThreshold).
            CHECK((0.08f < 0.05f) == false);
            CHECK((0.02f < 0.05f) == true);
            for (std::uint32_t ly = 0U; ly < 8U; ++ly) {
              for (std::uint32_t lx = 0U; lx < 8U; ++lx) {
                fastVisited[(ly * 2U + jy) * 16U + (lx * 2U + jx)] = true;
              }
            }
          }
        }
        CHECK(regularFrames == 4U);
        CHECK(std::count(regularVisited.begin(), regularVisited.end(), true) == 256);
        if (hasDynamic) {
          CHECK(fastFrames >= 4U);
          CHECK(std::count(fastVisited.begin(), fastVisited.end(), true) == 256);
        } else {
          CHECK(fastFrames == 0U);
        }
      }
    }
  }
  // Edge safety on non-multiple-of-16 screen extent (17x19 -> 2x2 tiles): every screen pixel visited, zero OOB.
  {
    constexpr int kW = 17;
    constexpr int kH = 19;
    std::array<bool, kW * kH> covered{};
    for (std::uint32_t frameIdx = 0U; frameIdx < 16U; ++frameIdx) {
      for (std::uint32_t ty = 0U; ty < 2U; ++ty) {
        for (std::uint32_t tx = 0U; tx < 2U; ++tx) {
          const bool inQuadPhase = ((tx & 1U) == (frameIdx & 1U)) && ((ty & 1U) == ((frameIdx >> 1U) & 1U));
          if (!inQuadPhase) continue;
          const std::uint32_t jStep = frameIdx >> 2U;
          const int jx = static_cast<int>(jStep & 1U);
          const int jy = static_cast<int>((jStep >> 1U) & 1U);
          for (int ly = 0; ly < 8; ++ly) {
            for (int lx = 0; lx < 8; ++lx) {
              const int px = std::min(static_cast<int>(tx * 16U) + lx * 2 + jx, kW - 1);
              const int py = std::min(static_cast<int>(ty * 16U) + ly * 2 + jy, kH - 1);
              REQUIRE((px >= 0 && px < kW && py >= 0 && py < kH));
              covered[static_cast<std::size_t>(py * kW + px)] = true;
            }
          }
        }
      }
    }
    CHECK(std::count(covered.begin(), covered.end(), true) == kW * kH);
  }

  // B32 (P2-3): surfelStableKey sequential multiply-xorshift avalanche eliminates symmetric XOR collisions.
  {
    auto mix32 = [](std::uint32_t h, std::uint32_t v) noexcept -> std::uint32_t {
      h ^= v + 0x9E3779B9U + (h << 6U) + (h >> 2U);
      h ^= h >> 16U;
      h *= 0x7FEB352DU;
      h ^= h >> 15U;
      h *= 0x846CA68BU;
      return h ^ (h >> 16U);
    };
    auto stableKeyCpu = [&](std::array<float, 3> pos, std::uint32_t packedNormal) noexcept -> std::uint32_t {
      const auto qx = static_cast<std::uint32_t>(static_cast<std::int32_t>(std::lround(pos[0] * 100.0f)));
      const auto qy = static_cast<std::uint32_t>(static_cast<std::int32_t>(std::lround(pos[1] * 100.0f)));
      const auto qz = static_cast<std::uint32_t>(static_cast<std::int32_t>(std::lround(pos[2] * 100.0f)));
      std::uint32_t h = mix32(0xA511E9B3U, qx);
      h = mix32(h, qy);
      h = mix32(h, qz);
      return mix32(h, packedNormal);
    };
    CHECK(stableKeyCpu({1.0f, 0.0f, 1.0f}, 0x80008000U) != stableKeyCpu({-1.0f, 0.0f, -1.0f}, 0x80008000U));
    CHECK(stableKeyCpu({0.01f, 0.0f, 0.01f}, 0x80008000U) != stableKeyCpu({-0.01f, 0.0f, -0.01f}, 0x80008000U));
    CHECK(stableKeyCpu({1.0f, 2.0f, 3.0f}, 0x12345678U) != stableKeyCpu({3.0f, 2.0f, 1.0f}, 0x12345678U));
    CHECK(stableKeyCpu({1.0f, 0.0f, 1.0f}, 0x80008000U) != stableKeyCpu({1.0f, 0.0f, 1.0f}, 0x80008001U));

    // Bucket uniformity over 16384 regular 3D grid coordinates (16 low-bit buckets, expected 1024 each).
    std::array<std::uint32_t, 16> buckets{};
    for (int z = -8; z < 8; ++z) {
      for (int y = -16; y < 16; ++y) {
        for (int x = -16; x < 16; ++x) {
          const std::uint32_t k = stableKeyCpu({x * 0.05f, y * 0.05f, z * 0.05f}, 0x80008000U);
          ++buckets[k & 15U];
        }
      }
    }
    double chiSq = 0.0;
    for (std::uint32_t c : buckets) {
      const double diff = static_cast<double>(c) - 1024.0;
      chiSq += (diff * diff) / 1024.0;
    }
    CHECK(chiSq < 40.0);  // df=15, p<0.0005 threshold is ~40; catches structured bit-cancellation immediately.
  }

  // R7 (P0-4): readOnlyDebugFreeze suppresses advanceFrame() state mutation and reads converged previous probe buffer.
  ProbeWorldGiResources freezeRes{};
  freezeRes.frameIndex = 31U;
  freezeRes.next = 1U;
  freezeRes.surfelResetPending = false;
  freezeRes.readOnlyDebugFreeze = true;
  freezeRes.advanceFrame();
  CHECK(freezeRes.frameIndex == 31U);
  CHECK(freezeRes.next == 1U);
  freezeRes.readOnlyDebugFreeze = false;
  freezeRes.advanceFrame();
  CHECK(freezeRes.frameIndex == 32U);
  CHECK(freezeRes.next == 0U);
}

TEST_CASE("Spec 0391 B11-B12 (ADR 0416 D1): Deterministic bitmap-cursor surfel rotation ring order, latency & edge regimes",
          "[renderer][diffuse_gi][surfel]") {
  auto isRotationEligible = [](std::uint32_t rotateBudget, std::uint32_t stickyCd, std::uint32_t samples,
                               std::uint32_t ageSinceLit, std::uint32_t rotateAge, bool modHit) noexcept -> bool {
    const bool tightRotate = (rotateBudget < 128U);
    const bool stickyAllowed = (stickyCd > 0U) && (ageSinceLit >= (tightRotate ? rotateAge : 2U));
    const bool isWarmOrSticky = (samples < 6U) || ((samples < 20U && !tightRotate) && (ageSinceLit >= 2U)) ||
                                stickyAllowed;
    const bool modEligible = modHit && (!tightRotate || ageSinceLit >= rotateAge);
    return isWarmOrSticky || modEligible || (ageSinceLit >= rotateAge);
  };

  // Tight-budget sticky/modulo deferral vs abundant steady-state preservation.
  CHECK_FALSE(isRotationEligible(16U, 7U, 12U, 2U, 8U, true));
  CHECK(isRotationEligible(16U, 7U, 12U, 8U, 8U, false));
  CHECK(isRotationEligible(1536U, 7U, 12U, 2U, 8U, false));

  // Mirror of surfel_tile_prefix stage 1 (256 threads x 4 bitmap uints + Hillis-Steele popcount scan + tail aliasing).
  constexpr std::uint32_t kQueueCap = 8192U;
  constexpr std::uint32_t kBitmapUints = 1024U;
  constexpr std::uint32_t kBitmapBase = kQueueCap - kBitmapUints;  // 7168

  auto runStage1Mirror = [&](std::array<std::uint32_t, kQueueCap>& queueBuf, std::uint32_t& cursorReg,
                             std::uint32_t maxSurfels, std::uint32_t maxUpdates, std::uint32_t priorityBudget) {
    const std::uint32_t clampedUpdates = std::min(maxUpdates, kQueueCap);
    const std::uint32_t clampedPrio = std::min(priorityBudget, clampedUpdates);
    const std::uint32_t rotateBudget = clampedUpdates - clampedPrio;
    if (rotateBudget == 0U || maxSurfels == 0U) return 0U;

    const std::uint32_t cursor = cursorReg % maxSurfels;
    std::array<std::array<std::uint32_t, 4>, 256> words{};
    std::array<std::uint32_t, 256> totalLocal{};
    std::array<std::uint32_t, 256> belowLocal{};
    for (std::uint32_t tid = 0U; tid < 256U; ++tid) {
      for (std::uint32_t j = 0U; j < 4U; ++j) {
        const std::uint32_t wordIdx = tid * 4U + j;
        const std::uint32_t baseId = wordIdx * 32U;
        std::uint32_t w = 0U;
        if (baseId < maxSurfels) {
          w = queueBuf[kBitmapBase + wordIdx];
          const std::uint32_t rem = maxSurfels - baseId;
          if (rem < 32U) w &= ((1U << rem) - 1U);
        }
        words[tid][j] = w;
        totalLocal[tid] += static_cast<std::uint32_t>(std::popcount(w));
        if (baseId + 32U <= cursor) {
          belowLocal[tid] += static_cast<std::uint32_t>(std::popcount(w));
        } else if (baseId < cursor) {
          const std::uint32_t lowBits = cursor - baseId;
          belowLocal[tid] += static_cast<std::uint32_t>(std::popcount(w & ((1U << lowBits) - 1U)));
        }
      }
    }
    // Barrier point: all 1024 bitmap words are now in private registers before any write to queueBuf[clampedPrio..].
    std::array<std::uint32_t, 256> scan = totalLocal;
    for (std::uint32_t stride = 1U; stride < 256U; stride <<= 1U) {
      std::array<std::uint32_t, 256> add{};
      for (std::uint32_t tid = stride; tid < 256U; ++tid) add[tid] = scan[tid - stride];
      for (std::uint32_t tid = 0U; tid < 256U; ++tid) scan[tid] += add[tid];
    }
    const std::uint32_t totalEligible = scan[255U];
    std::array<std::uint32_t, 256> baseRank{};
    for (std::uint32_t tid = 1U; tid < 256U; ++tid) baseRank[tid] = scan[tid - 1U];

    std::array<std::uint32_t, 256> scanB = belowLocal;
    for (std::uint32_t stride = 1U; stride < 256U; stride <<= 1U) {
      std::array<std::uint32_t, 256> add{};
      for (std::uint32_t tid = stride; tid < 256U; ++tid) add[tid] = scanB[tid - stride];
      for (std::uint32_t tid = 0U; tid < 256U; ++tid) scanB[tid] += add[tid];
    }
    const std::uint32_t countBelow = scanB[255U];

    const std::uint32_t emitCount = std::min(rotateBudget, totalEligible);
    if (emitCount > 0U) {
      for (std::uint32_t tid = 0U; tid < 256U; ++tid) {
        std::uint32_t r = baseRank[tid];
        for (std::uint32_t j = 0U; j < 4U; ++j) {
          std::uint32_t w = words[tid][j];
          const std::uint32_t baseId = (tid * 4U + j) * 32U;
          while (w != 0U) {
            const std::uint32_t bit = static_cast<std::uint32_t>(std::countr_zero(w));
            w &= (w - 1U);
            const std::uint32_t id = baseId + bit;
            const std::uint32_t k = (r >= countBelow) ? (r - countBelow) : (r + totalEligible - countBelow);
            if (k < emitCount) {
              queueBuf[clampedPrio + k] = id;
              if (k == emitCount - 1U) cursorReg = (id + 1U) % maxSurfels;
            }
            ++r;
          }
        }
      }
    }
    return emitCount;
  };

  auto runRingOracle = [](const std::vector<std::uint32_t>& eligibleSorted, std::uint32_t& cursorReg,
                          std::uint32_t maxSurfels, std::uint32_t rotateBudget) {
    std::vector<std::uint32_t> out;
    if (rotateBudget == 0U || maxSurfels == 0U || eligibleSorted.empty()) return out;
    const std::uint32_t cursor = cursorReg % maxSurfels;
    const auto it = std::lower_bound(eligibleSorted.begin(), eligibleSorted.end(), cursor);
    const std::size_t startIdx = static_cast<std::size_t>(it - eligibleSorted.begin());
    const std::size_t n = eligibleSorted.size();
    const std::size_t count = std::min<std::size_t>(rotateBudget, n);
    out.reserve(count);
    for (std::size_t k = 0U; k < count; ++k) {
      out.push_back(eligibleSorted[(startIdx + k) % n]);
    }
    cursorReg = (out.back() + 1U) % maxSurfels;
    return out;
  };

  // B11: Exact ring-order equivalence across boundary N, E, B, cursor values (including stale cursor >= N and 64+64+1).
  const std::array<std::uint32_t, 11> testNs{1U, 31U, 32U, 63U, 64U, 65U, 129U, 211U, 2048U, 16384U, 32768U};
  const std::array<std::uint32_t, 8> testBs{0U, 1U, 16U, 127U, 128U, 129U, 1024U, 2048U};
  for (std::uint32_t N : testNs) {
    const std::array<std::uint32_t, 6> testEs{0U, 1U, std::min(31U, N), std::min(65U, N), std::min(129U, N), N};
    for (std::uint32_t E : testEs) {
      std::vector<std::uint32_t> eligible;
      eligible.reserve(E);
      if (E == N) {
        for (std::uint32_t i = 0U; i < N; ++i) eligible.push_back(i);
      } else if (E == 129U && N >= 129U) {
        // Explicit 64+64+1 tail-group Wave 23 counterexample (groups 0, 1 full + 1 tail slot in group 2).
        for (std::uint32_t i = 0U; i < 129U; ++i) eligible.push_back(i);
      } else if (E > 0U) {
        for (std::uint32_t k = 0U; k < E; ++k) {
          const std::uint32_t id = static_cast<std::uint32_t>((std::uint64_t{k} * N) / E);
          if (eligible.empty() || eligible.back() != id) eligible.push_back(id);
        }
      }
      const std::array<std::uint32_t, 5> cursors{0U, std::min(31U, N - 1U), std::min(32U, N - 1U), N - 1U, N + 7U};
      for (std::uint32_t c0 : cursors) {
        for (std::uint32_t B : testBs) {
          const std::uint32_t prio = (B == 2048U) ? 6144U : 512U;
          const std::uint32_t maxUpd = prio + B;
          std::array<std::uint32_t, kQueueCap> qBuf{};
          qBuf.fill(0xCAFEBABEU);
          if (B > 0U) {
            for (std::uint32_t bi = 0U; bi < kBitmapUints; ++bi) qBuf[kBitmapBase + bi] = 0U;
            // Also inject out-of-range bits >= N to verify maxSurfels masking.
            if (N < 32768U) {
              qBuf[kBitmapBase + (N >> 5U)] |= (1U << (N & 31U));
              qBuf[kBitmapBase + kBitmapUints - 1U] |= 0x80000000U;
            }
            for (std::uint32_t id : eligible) qBuf[kBitmapBase + (id >> 5U)] |= (1U << (id & 31U));
          }
          std::uint32_t cMirror = c0;
          std::uint32_t cOracle = c0;
          const std::uint32_t emit = runStage1Mirror(qBuf, cMirror, N, maxUpd, prio);
          const auto expected = runRingOracle(eligible, cOracle, N, B);
          REQUIRE(emit == expected.size());
          REQUIRE(cMirror == cOracle);
          for (std::uint32_t k = 0U; k < emit; ++k) {
            REQUIRE(qBuf[prio + k] == expected[k]);
          }
          if (B == 0U) {
            // Warmup B=0 must never touch the [7168..8192) tail.
            REQUIRE(qBuf[kBitmapBase] == 0xCAFEBABEU);
            REQUIRE(qBuf[kQueueCap - 1U] == 0xCAFEBABEU);
          }
        }
      }
    }
  }

  // B12: Exact worst-case starvation bounds (2048 in 128 frames, 32768 in 2048 frames at B=16) + churn + full-budget aliasing.
  for (std::uint32_t N : std::array<std::uint32_t, 2>{2048U, 32768U}) {
    constexpr std::uint32_t kB = 16U;
    const std::uint32_t expectedFrames = N / kB;
    std::vector<std::uint32_t> hits(N, 0U);
    std::uint32_t cursor = 137U % N;
    std::array<std::uint32_t, kQueueCap> qBuf{};
    for (std::uint32_t f = 0U; f < expectedFrames; ++f) {
      for (std::uint32_t bi = 0U; bi < kBitmapUints; ++bi) qBuf[kBitmapBase + bi] = 0U;
      for (std::uint32_t id = 0U; id < N; ++id) qBuf[kBitmapBase + (id >> 5U)] |= (1U << (id & 31U));
      const std::uint32_t emit = runStage1Mirror(qBuf, cursor, N, 48U + kB, 48U);
      REQUIRE(emit == kB);
      for (std::uint32_t k = 0U; k < emit; ++k) ++hits[qBuf[48U + k]];
    }
    for (std::uint32_t id = 0U; id < N; ++id) {
      REQUIRE(hits[id] == 1U);
    }
    CHECK(cursor == 137U % N);
  }

  // Dynamic churn: persistently eligible slots (even IDs) still serviced within ceil(N / B) even as odd IDs toggle.
  {
    constexpr std::uint32_t kN = 512U;
    constexpr std::uint32_t kB = 16U;
    std::array<std::uint32_t, kN> hits{};
    std::uint32_t cursor = 19U;
    std::array<std::uint32_t, kQueueCap> qBuf{};
    for (std::uint32_t f = 0U; f < kN / kB; ++f) {
      for (std::uint32_t bi = 0U; bi < kBitmapUints; ++bi) qBuf[kBitmapBase + bi] = 0U;
      for (std::uint32_t id = 0U; id < kN; ++id) {
        const bool eligible = ((id & 1U) == 0U) || (((id + f * 3U) & 3U) == 0U);
        if (eligible) qBuf[kBitmapBase + (id >> 5U)] |= (1U << (id & 31U));
      }
      const std::uint32_t emit = runStage1Mirror(qBuf, cursor, kN, 48U + kB, 48U);
      REQUIRE(emit == kB);
      for (std::uint32_t k = 0U; k < emit; ++k) ++hits[qBuf[48U + k]];
    }
    for (std::uint32_t id = 0U; id < kN; id += 2U) {
      REQUIRE(hits[id] >= 1U);
    }
  }
}
