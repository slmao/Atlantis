#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/runtime/vfx_evaluator.h>
#include <atlantis/runtime/vfx_host.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cmath>
#include <cstdint>
#include <vector>

using namespace atlantis::asset_system;
using namespace atlantis::runtime;

namespace {

[[nodiscard]] std::uint32_t countEmitterParticles(const VfxSimulationSnapshot& snap, std::uint32_t emitterIndex) {
  std::uint32_t count = 0U;
  for (const auto& p : snap.particles) {
    if (p.emitterIndex == emitterIndex) ++count;
  }
  return count;
}

}  // namespace

TEST_CASE("Spec 0278 R3 / Plan Table 8.1: Impact_Metal A vs B exact particle counts, cumulative particle-ticks, and inter-emitter RNG isolation",
          "[runtime][vfx]") {
  const VfxProgram draftA = makeImpactMetalProgram(24U, 54U);
  const VfxProgram proposalB = makeImpactMetalProgram(12U, 36U);

  struct CheckRow {
    std::uint32_t tick;
    std::uint32_t totalA;
    std::uint32_t totalB;
    std::uint32_t flashCount;
    std::uint32_t sparksCount;
    std::uint32_t smokeA;
    std::uint32_t smokeB;
  };

  const std::array<CheckRow, 7> kTable = {{
      {0U, 73U, 61U, 1U, 48U, 24U, 12U},
      {6U, 72U, 60U, 0U, 48U, 24U, 12U},
      {10U, 72U, 60U, 0U, 48U, 24U, 12U},
      {35U, 72U, 60U, 0U, 48U, 24U, 12U},
      {36U, 24U, 0U, 0U, 0U, 24U, 0U},
      {54U, 0U, 0U, 0U, 0U, 0U, 0U},
      {72U, 0U, 0U, 0U, 0U, 0U, 0U},
  }};

  for (const auto& row : kTable) {
    const VfxSimulationSnapshot snapA = VfxEvaluator::evaluateProgramAtTick(draftA, row.tick);
    const VfxSimulationSnapshot snapB = VfxEvaluator::evaluateProgramAtTick(proposalB, row.tick);
    INFO("tick=" << row.tick);
    CHECK(snapA.liveParticles == row.totalA);
    CHECK(snapB.liveParticles == row.totalB);
    CHECK(countEmitterParticles(snapA, 0U) == row.flashCount);
    CHECK(countEmitterParticles(snapB, 0U) == row.flashCount);
    CHECK(countEmitterParticles(snapA, 1U) == row.sparksCount);
    CHECK(countEmitterParticles(snapB, 1U) == row.sparksCount);
    CHECK(countEmitterParticles(snapA, 2U) == row.smokeA);
    CHECK(countEmitterParticles(snapB, 2U) == row.smokeB);

    // Inter-emitter RNG isolation: changing smoke count/life leaves flash and sparks bit-identical!
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(snapA, 0U) ==
          VfxEvaluator::computeEmitterTrajectoryHash(snapB, 0U));
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(snapA, 1U) ==
          VfxEvaluator::computeEmitterTrajectoryHash(snapB, 1U));
  }

  // Exact cumulative particle-ticks over [0, 72]:
  // Draft A: flash 6 + sparks 48*36 (1728) + smoke 24*54 (1296) = 3030
  // Proposal B: flash 6 + sparks 1728 + smoke 12*36 (432) = 2166 (-28.5% total, -66.7% smoke)
  std::uint64_t smokeTicksA = 0U;
  std::uint64_t smokeTicksB = 0U;
  std::uint64_t totalTicksA = 0U;
  std::uint64_t totalTicksB = 0U;
  for (std::uint32_t t = 0U; t <= 72U; ++t) {
    const auto a = VfxEvaluator::evaluateProgramAtTick(draftA, t);
    const auto b = VfxEvaluator::evaluateProgramAtTick(proposalB, t);
    smokeTicksA += countEmitterParticles(a, 2U);
    smokeTicksB += countEmitterParticles(b, 2U);
    totalTicksA += a.liveParticles;
    totalTicksB += b.liveParticles;
  }
  CHECK(smokeTicksA == 1296U);
  CHECK(smokeTicksB == 432U);
  CHECK(totalTicksA == 3030U);
  CHECK(totalTicksB == 2166U);

  // One-shot instance finishes automatically once all particles die.
  const auto endA = VfxEvaluator::evaluateProgramAtTick(draftA, 54U);
  CHECK(endA.activeInstances == 0U);
}

TEST_CASE("Spec 0278 R3 / Plan R01: Fixed-step determinism across 0/1/N substeps and exact scrub parity",
          "[runtime][vfx]") {
  const VfxProgram program = makeImpactMetalProgram(24U, 54U);

  // Path 1: single 1-tick steps via stepExactTicks(1) with interleaved 0-tick steps.
  VfxEvaluator eval1;
  const auto h1 = eval1.spawnInstance(&program, 1U, {}, false, 42U, true);
  REQUIRE(h1.has_value());
  eval1.stepExactTicks(0U);  // zero-tick no-op must not advance
  for (int i = 0; i < 11; ++i) {
    eval1.stepExactTicks(1U);
    eval1.stepExactTicks(0U);
  }
  // Tick index after 11 calls (tick 0 evaluated on call #1, then 10 more ticks -> tick 10).
  const auto snap1 = eval1.snapshot();

  // Path 2: batched multi-tick steps (3 + 4 + 4 = 11 calls).
  VfxEvaluator eval2;
  const auto h2 = eval2.spawnInstance(&program, 1U, {}, false, 42U, true);
  REQUIRE(h2.has_value());
  eval2.stepExactTicks(3U);
  eval2.stepExactTicks(4U);
  eval2.stepExactTicks(4U);
  const auto snap2 = eval2.snapshot();

  // Path 3: fixed-seconds accumulator with fractional frames summing to exactly 11/60 s.
  VfxEvaluator eval3;
  const auto h3 = eval3.spawnInstance(&program, 1U, {}, false, 42U, true);
  REQUIRE(h3.has_value());
  std::uint32_t stepped = 0U;
  stepped += eval3.stepFixedSeconds(0.0);  // 0 seconds -> 0 ticks
  for (int i = 0; i < 11; ++i) {
    stepped += eval3.stepFixedSeconds(1.0 / 60.0);
  }
  REQUIRE(stepped == 11U);
  const auto snap3 = eval3.snapshot();

  // Path 4: direct stateless scrub to tick 10.
  const auto snapScrub = VfxEvaluator::evaluateProgramAtTick(program, 10U);

  CHECK(snap1.liveParticles == 72U);
  CHECK(snap2.liveParticles == 72U);
  CHECK(snap3.liveParticles == 72U);
  CHECK(snapScrub.liveParticles == 72U);

  for (std::uint32_t e = 0U; e < 3U; ++e) {
    const std::uint64_t refHash = VfxEvaluator::computeEmitterTrajectoryHash(snapScrub, e);
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(snap1, e) == refHash);
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(snap2, e) == refHash);
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(snap3, e) == refHash);
  }
}

TEST_CASE("Spec 0278 R3 / Plan R02: Per-view read-only extraction sorts opposite cameras independently without advancing clocks",
          "[runtime][vfx]") {
  VfxHost host;
  const auto prog = host.registerProgram(makeImpactMetalProgram(12U, 36U));
  REQUIRE(prog.has_value());

  // Spawn two identical smoke-bearing effects separated along Z (-4 and +4).
  const auto hNear = host.playOneShot(*prog, VfxTransform{.position = {0.0f, 0.0f, -4.0f}}, 42U, true);
  const auto hFar = host.playOneShot(*prog, VfxTransform{.position = {0.0f, 0.0f, +4.0f}}, 42U, true);
  REQUIRE(hNear.has_value());
  REQUIRE(hFar.has_value());
  host.stepExactTicks(10U);

  const std::uint64_t ticksBefore = host.snapshot().totalTicksStepped;
  const std::uint64_t hashBefore = VfxEvaluator::computeEmitterTrajectoryHash(host.snapshot(), 2U);

  // Camera A sits at Z = -12 looking +Z; Camera B sits at Z = +12 looking -Z.
  const PreparedVfxViewCpu viewA = host.buildPreparedViewCpu({0.0f, 1.0f, -12.0f});
  const PreparedVfxViewCpu viewB = host.buildPreparedViewCpu({0.0f, 1.0f, +12.0f});

  // Simulation state & RNG strictly untouched by rendering extraction.
  CHECK(host.snapshot().totalTicksStepped == ticksBefore);
  CHECK(VfxEvaluator::computeEmitterTrajectoryHash(host.snapshot(), 2U) == hashBefore);

  REQUIRE(viewA.blendEntries.size() == 24U);
  REQUIRE(viewB.blendEntries.size() == 24U);
  // Both views must be strictly sorted descending by distanceSq from their own camera.
  for (std::size_t i = 1; i < viewA.blendEntries.size(); ++i) {
    CHECK(viewA.blendEntries[i - 1].sortDistanceSq >= viewA.blendEntries[i].sortDistanceSq);
  }
  for (std::size_t i = 1; i < viewB.blendEntries.size(); ++i) {
    CHECK(viewB.blendEntries[i - 1].sortDistanceSq >= viewB.blendEntries[i].sortDistanceSq);
  }
  // Farthest smoke particle for Camera A is around Z = +4, while farthest for Camera B is around Z = -4.
  const float farAZ = viewA.instances[viewA.blendEntries.front().instanceIndex].centerWidth[2];
  const float farBZ = viewB.instances[viewB.blendEntries.front().instanceIndex].centerWidth[2];
  CHECK(farAZ > 0.0f);
  CHECK(farBZ < 0.0f);

  // Additive sparks & flash batch into additiveBatches.
  CHECK(!viewA.additiveBatches.empty());
  CHECK(viewA.visibleParticles == viewA.instances.size());
}

TEST_CASE("Spec 0278 R3 / Plan R07: Pool cap rejection, Drain vs Kill, scene generation invalidation, and handle reuse safety",
          "[runtime][vfx]") {
  // 1. World particle capacity exhaustion increments spawnRejected cleanly without crashing.
  {
    VfxEvaluator capped(20U);
    const VfxProgram impact = makeImpactMetalProgram(24U, 54U);
    REQUIRE(capped.spawnInstance(&impact, 1U, {}, false, 42U, true).has_value());
    capped.stepExactTicks(1U);
    CHECK(capped.snapshot().liveParticles == 20U);
    CHECK(capped.snapshot().spawnRejected == 53U);  // 73 requested - 20 admitted
  }

  // 2. Drain stops new emissions while existing particles finish; Kill immediately clears.
  {
    VfxHost host;
    const auto smokeProg = host.registerProgram(makeSmokeColumnProgram());
    REQUIRE(smokeProg.has_value());
    const auto h1 = host.playLooping(*smokeProg, {});
    REQUIRE(h1.has_value());
    host.stepExactTicks(30U);
    const std::uint32_t liveBeforeDrain = host.snapshot().liveParticles;
    REQUIRE(liveBeforeDrain > 0U);

    REQUIRE(host.stop(*h1, VfxStopMode::Drain));
    // Existing particles persist on next tick, no new particles beyond existing lifetime.
    host.stepExactTicks(1U);
    CHECK(host.snapshot().liveParticles > 0U);
    // After 130 ticks (> max smoke life 120), all drained particles expire and handle becomes invalid.
    host.stepExactTicks(130U);
    CHECK(host.snapshot().liveParticles == 0U);
    CHECK(host.snapshot().activeInstances == 0U);
    CHECK_FALSE(host.stop(*h1, VfxStopMode::Kill));

    // Kill immediately removes all particles.
    const auto h2 = host.playLooping(*smokeProg, {});
    REQUIRE(h2.has_value());
    host.stepExactTicks(20U);
    REQUIRE(host.snapshot().liveParticles > 0U);
    REQUIRE(host.stop(*h2, VfxStopMode::Kill));
    CHECK(host.snapshot().liveParticles == 0U);
    CHECK(host.snapshot().activeInstances == 0U);
  }

  // 3. Scene generation swap invalidates prior instance handles and clears particles.
  {
    VfxHost host;
    const auto impactProg = host.registerProgram(makeImpactMetalProgram());
    REQUIRE(impactProg.has_value());
    const auto inst = host.playOneShot(*impactProg, {});
    REQUIRE(inst.has_value());
    host.stepExactTicks(1U);
    REQUIRE(host.snapshot().liveParticles == 73U);

    host.setSceneGeneration(2U);
    CHECK(host.snapshot().liveParticles == 0U);
    CHECK(host.snapshot().activeInstances == 0U);
    CHECK_FALSE(host.setFloatParam(*inst, "intensity", 2.0f));
    CHECK_FALSE(host.stop(*inst, VfxStopMode::Kill));
  }

  // 4. Program & texture generational handles reject stale handles after release & reuse.
  {
    VfxHost host;
    const auto p1 = host.registerProgram(makeImpactMetalProgram());
    REQUIRE(p1.has_value());
    CHECK(host.isValidProgramHandle(*p1));
    REQUIRE(host.releaseProgram(*p1));
    CHECK_FALSE(host.isValidProgramHandle(*p1));
    CHECK_FALSE(host.releaseProgram(*p1));
    const auto p2 = host.registerProgram(makeImpactMetalProgram());
    REQUIRE(p2.has_value());
    CHECK(*p2 != *p1);
    CHECK_FALSE(host.isValidProgramHandle(*p1));

    const std::array<std::uint8_t, 16> px{255, 255, 255, 255, 255, 255, 255, 255,
                                          255, 255, 255, 255, 255, 255, 255, 255};
    const auto t1 = host.registerTextureRgba8(2U, 2U, px);
    REQUIRE(t1.has_value());
    REQUIRE(host.releaseTexture(*t1));
    CHECK_FALSE(host.isValidTextureHandle(*t1));
    const auto t2 = host.registerTextureRgba8(2U, 2U, px);
    REQUIRE(t2.has_value());
    CHECK(*t2 != *t1);
  }

  // 5. Parameter overrides (intensity & tint) scale live particle HDR RGB deterministically.
  {
    VfxHost host;
    const auto prog = host.registerProgram(makeImpactMetalProgram());
    REQUIRE(prog.has_value());
    const auto inst = host.playOneShot(*prog, {}, 42U, true);
    REQUIRE(inst.has_value());
    host.stepExactTicks(1U);
    const float redBefore = host.snapshot().particles[0].rgb[0];
    REQUIRE(host.setFloatParam(*inst, "intensity", 2.0f));
    REQUIRE(host.setColorParam(*inst, "tint", {1.0f, 0.5f, 0.25f}));
    host.evaluator().rebuildSnapshot();
    CHECK(host.snapshot().particles[0].rgb[0] == Catch::Approx(redBefore * 2.0f).margin(1e-3f));
  }
}

TEST_CASE("Spec 0285 R2-R4: Flipbook blend math, Ribbon teleport break & Drain, camera-parallel fallback, and soft degradation",
          "[runtime][vfx]") {
  // 1. Flipbook frame blending computes exact nextUvOffset & fractional blendFactor.
  {
    VfxProgram p{};
    p.id = "fx.flip_test";
    p.tickHz = 60U;
    VfxEmitterProgram e{};
    e.id = "cell";
    e.stableHash = computeVfxStableHash(e.id);
    e.burstCount = 1U;
    e.capacity = 4U;
    e.lifeTicksMin = 60U;
    e.lifeTicksMax = 60U;
    e.flipbookCols = 2U;
    e.flipbookRows = 2U;
    e.flipbookFps = 10.0f;  // 6 ticks per frame -> at age 3 ticks -> exact frame 0.5!
    e.flipbookBlend = true;
    e.softFadeMeters = 0.75f;
    e.colorOverLifeLut = makeIdentityVfxColorLut();
    p.emitters = {e};

    VfxHost host;
    const auto prog = host.registerProgram(p);
    REQUIRE(prog.has_value());
    const auto inst = host.playOneShot(*prog, {});
    REQUIRE(inst.has_value());
    host.stepExactTicks(4U);  // tick 0, 1, 2, 3 -> ageTicks == 3
    REQUIRE(host.snapshot().particles.size() == 1U);
    const auto& sp = host.snapshot().particles[0];
    CHECK(sp.uvRect[0] == Catch::Approx(0.0f));
    CHECK(sp.uvRect[1] == Catch::Approx(0.0f));
    CHECK(sp.nextUvOffset[0] == Catch::Approx(0.5f));
    CHECK(sp.nextUvOffset[1] == Catch::Approx(0.0f));
    CHECK(sp.flipbookBlendFactor == Catch::Approx(0.5f));
    CHECK(sp.softFadeMeters == Catch::Approx(0.75f));
    CHECK(host.hasSoftVfx());

    // Sampleable depth routes to softBlendEntries; non-sampleable depth degrades cleanly to hard blendEntries.
    const auto softView = host.buildPreparedViewCpu({0.0f, 0.0f, 5.0f}, std::nullopt, true);
    CHECK(softView.softBlendEntries.size() == 1U);
    CHECK(softView.blendEntries.empty());
    CHECK_FALSE(softView.softParticlesDegraded);

    const auto degradedView = host.buildPreparedViewCpu({0.0f, 0.0f, 5.0f}, std::nullopt, false);
    CHECK(degradedView.softBlendEntries.empty());
    CHECK(degradedView.blendEntries.size() == 1U);
    CHECK(degradedView.softParticlesDegraded);
  }

  // 2. CPU Ribbon / Trail: ring-buffer sampling, teleport break, camera-parallel fallback, Drain & Kill.
  {
    VfxHost host;
    const auto prog = host.registerProgram(makeRibbonTrailProgram());
    REQUIRE(prog.has_value());
    const auto inst = host.playLooping(*prog, {.position = {0.0f, 0.0f, 0.0f}});
    REQUIRE(inst.has_value());

    // Move smoothly along +Z for 5 ticks -> builds 1 contiguous strip (also aligned with camera on +Z!).
    for (int i = 0; i < 5; ++i) {
      REQUIRE(host.setTransform(*inst, {.position = {0.0f, 0.0f, static_cast<float>(i) * 0.4f}}));
      host.stepExactTicks(1U);
    }
    REQUIRE(host.snapshot().ribbons.size() == 1U);
    CHECK(host.snapshot().ribbons[0].points.size() == 5U);
    CHECK(host.snapshot().ribbons[0].points.back().arcLengthU == Catch::Approx(1.6f).margin(1e-3f));

    // Camera looking straight down the ribbon axis (camera-parallel edge case) must produce finite non-degenerate vertices!
    const auto parallelView = host.buildPreparedViewCpu({0.0f, 0.0f, 10.0f}, std::nullopt, true);
    CHECK(parallelView.visibleRibbonStrips == 1U);
    CHECK(parallelView.ribbonVertices.size() == 10U);
    CHECK(parallelView.ribbonIndices.size() == 24U);
    for (const auto& v : parallelView.ribbonVertices) {
      CHECK(std::isfinite(v.positionSoftFade[0]));
      CHECK(std::isfinite(v.positionSoftFade[1]));
      CHECK(std::isfinite(v.positionSoftFade[2]));
    }
    const float widthAt0 = std::hypot(
        parallelView.ribbonVertices[1].positionSoftFade[0] - parallelView.ribbonVertices[0].positionSoftFade[0],
        parallelView.ribbonVertices[1].positionSoftFade[1] - parallelView.ribbonVertices[0].positionSoftFade[1]);
    CHECK(widthAt0 > 0.05f);

    // Teleport > ribbonTeleportDist (3.5 m) must split into 2 disconnected strips, never stretching a line!
    REQUIRE(host.setTransform(*inst, {.position = {10.0f, 0.0f, 0.0f}}));
    host.stepExactTicks(1U);
    REQUIRE(host.setTransform(*inst, {.position = {10.5f, 0.0f, 0.0f}}));
    host.stepExactTicks(1U);
    REQUIRE(host.snapshot().ribbons.size() == 2U);
    CHECK(host.snapshot().ribbons[0].segmentId != host.snapshot().ribbons[1].segmentId);
    CHECK(host.snapshot().ribbons[1].points[0].arcLengthU == Catch::Approx(0.0f));

    // Drain lets tail expire and recycles handle cleanly.
    REQUIRE(host.stop(*inst, VfxStopMode::Drain));
    host.stepExactTicks(40U);
    CHECK(host.snapshot().ribbons.empty());
    CHECK(host.snapshot().activeInstances == 0U);
    CHECK_FALSE(host.stop(*inst, VfxStopMode::Kill));
  }
}
