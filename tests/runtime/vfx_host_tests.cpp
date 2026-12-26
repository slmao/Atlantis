#include "../../src/runtime/vfx_preview_textures.h"

#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/runtime/vfx_evaluator.h>
#include <atlantis/runtime/vfx_host.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <fstream>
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

TEST_CASE("Spec 0289 R3: Deterministic sub-emitters (OnDeath/OnBirth, triggeredOnly, caps, Drain/Kill) and lighting/fog batch splitting",
          "[runtime][vfx]") {
  // 1. Firework_Burst: rising shell dies at tick 18 -> spawns 24 sub_sparks + 8 smoke_puff = 32 live particles.
  {
    const VfxProgram firework = makeFireworkBurstProgram();
    const auto snap0 = VfxEvaluator::evaluateProgramAtTick(firework, 0U);
    CHECK(snap0.liveParticles == 1U);
    CHECK(countEmitterParticles(snap0, 0U) == 1U);
    CHECK(countEmitterParticles(snap0, 1U) == 0U);
    CHECK(countEmitterParticles(snap0, 2U) == 0U);
    CHECK(snap0.subEmitterSpawns == 0U);

    const auto snap17 = VfxEvaluator::evaluateProgramAtTick(firework, 17U);
    CHECK(snap17.liveParticles == 1U);
    CHECK(snap17.particles[0].center[1] > 1.0f);  // shell ascended upward!

    const auto snap18 = VfxEvaluator::evaluateProgramAtTick(firework, 18U);
    CHECK(snap18.liveParticles == 32U);
    CHECK(countEmitterParticles(snap18, 0U) == 0U);
    CHECK(countEmitterParticles(snap18, 1U) == 24U);
    CHECK(countEmitterParticles(snap18, 2U) == 8U);
    CHECK(snap18.subEmitterSpawns == 32U);
    CHECK(snap18.activeInstances == 1U);

    // Every spawned child starts near the ascended shell death position (y > 1.0 m).
    for (const auto& p : snap18.particles) {
      CHECK(p.center[1] > 1.0f);
      if (p.emitterIndex == 2U) {
        CHECK(p.lightingInfluence == Catch::Approx(0.85f));
        CHECK(p.fogInfluence == Catch::Approx(0.90f));
      } else if (p.emitterIndex == 1U) {
        CHECK(p.lightingInfluence == Catch::Approx(0.0f));
        CHECK(p.fogInfluence == Catch::Approx(0.50f));
      }
    }

    // Step-by-step evaluation matches stateless scrub bit-for-bit on all emitters.
    VfxHost host;
    const auto prog = host.registerProgram(firework);
    REQUIRE(prog.has_value());
    const auto inst = host.playOneShot(*prog, {});
    REQUIRE(inst.has_value());
    host.stepExactTicks(19U);  // ticks 0..18
    CHECK(host.stats().liveParticles == 32U);
    CHECK(host.stats().subEmitterSpawns == 32U);
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(host.snapshot(), 1U) ==
          VfxEvaluator::computeEmitterTrajectoryHash(snap18, 1U));
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(host.snapshot(), 2U) ==
          VfxEvaluator::computeEmitterTrajectoryHash(snap18, 2U));

    // After max child lifetime (18 + 44 = 62 ticks), all sub-particles expire and slot recycles.
    host.stepExactTicks(50U);
    CHECK(host.snapshot().liveParticles == 0U);
    CHECK(host.snapshot().activeInstances == 0U);
  }

  // 2. Depth-2 OnBirth cascade (A -> B -> C) terminates cleanly at depth 2 and respects world particle cap.
  {
    VfxProgram chain{};
    chain.id = "fx.chain_birth";
    chain.tickHz = 60U;
    VfxEmitterProgram a{};
    a.id = "a";
    a.stableHash = computeVfxStableHash(a.id);
    a.burstCount = 1U;
    a.capacity = 8U;
    a.lifeTicksMin = 10U;
    a.lifeTicksMax = 10U;
    a.colorOverLifeLut = makeIdentityVfxColorLut();
    a.subEmitters = {{.trigger = VfxSubEmitterTrigger::OnBirth, .targetEmitterIndex = 1U, .spawnCount = 2U, .probability = 1.0f}};

    VfxEmitterProgram b = a;
    b.id = "b";
    b.stableHash = computeVfxStableHash(b.id);
    b.triggeredOnly = true;
    b.burstCount = 0U;
    b.subEmitters = {{.trigger = VfxSubEmitterTrigger::OnBirth, .targetEmitterIndex = 2U, .spawnCount = 2U, .probability = 1.0f}};

    VfxEmitterProgram c = b;
    c.id = "c";
    c.stableHash = computeVfxStableHash(c.id);
    c.subEmitters.clear();
    chain.emitters = {a, b, c};
    REQUIRE(validateVfxProgram(chain).isOk());

    const auto snap0 = VfxEvaluator::evaluateProgramAtTick(chain, 0U);
    CHECK(snap0.liveParticles == 7U);       // 1(A) + 2(B) + 4(C)
    CHECK(snap0.subEmitterSpawns == 6U);    // 2 + 4

    // Tight global world cap (4 particles) rejects excess sub-emitter births cleanly.
    VfxEvaluator capped(4U);
    REQUIRE(capped.spawnInstance(&chain, 1U, {}, false).has_value());
    capped.stepExactTicks(1U);
    CHECK(capped.snapshot().liveParticles == 4U);
    CHECK(capped.snapshot().spawnRejected > 0U);
  }

  // 3. Kill immediately cancels in-flight shell with zero sub-emitter spawns; Drain lets in-flight shell finish.
  {
    VfxHost host;
    const auto prog = host.registerProgram(makeFireworkBurstProgram());
    REQUIRE(prog.has_value());
    const auto hKill = host.playOneShot(*prog, {});
    REQUIRE(hKill.has_value());
    host.stepExactTicks(6U);
    REQUIRE(host.stop(*hKill, VfxStopMode::Kill));
    host.stepExactTicks(20U);
    CHECK(host.stats().subEmitterSpawns == 0U);
    CHECK(host.stats().liveParticles == 0U);

    const auto hDrain = host.playLooping(*prog, {});
    REQUIRE(hDrain.has_value());
    host.stepExactTicks(6U);
    REQUIRE(host.stop(*hDrain, VfxStopMode::Drain));
    host.stepExactTicks(13U);  // reaches tick 18 -> shell bursts once, then no second shell loops
    CHECK(host.stats().subEmitterSpawns == 32U);
    CHECK(host.stats().liveParticles == 32U);
    host.stepExactTicks(60U);
    CHECK(host.stats().liveParticles == 0U);
    CHECK(host.stats().activeInstances == 0U);
  }

  // 4. VfxHost::buildPreparedViewCpu propagates lightingInfluence & fogInfluence and splits additive batches when distinct.
  {
    VfxProgram splitProg{};
    splitProg.id = "fx.fog_split";
    splitProg.tickHz = 60U;
    VfxEmitterProgram e0{};
    e0.id = "unfogged";
    e0.stableHash = computeVfxStableHash(e0.id);
    e0.blendMode = VfxBlendMode::Additive;
    e0.burstCount = 2U;
    e0.capacity = 8U;
    e0.lifeTicksMin = 30U;
    e0.lifeTicksMax = 30U;
    e0.fogInfluence = 0.0f;
    e0.colorOverLifeLut = makeIdentityVfxColorLut();

    VfxEmitterProgram e1 = e0;
    e1.id = "fogged";
    e1.stableHash = computeVfxStableHash(e1.id);
    e1.fogInfluence = 0.75f;
    e1.lightingInfluence = 0.40f;
    splitProg.emitters = {e0, e1};

    VfxHost host;
    const auto prog = host.registerProgram(splitProg);
    REQUIRE(prog.has_value());
    REQUIRE(host.playOneShot(*prog, {}).has_value());
    host.stepExactTicks(1U);

    const PreparedVfxViewCpu view = host.buildPreparedViewCpu({0.0f, 0.0f, 5.0f});
    REQUIRE(view.additiveBatches.size() == 2U);
    CHECK(view.additiveBatches[0].fogInfluence == Catch::Approx(0.0f));
    CHECK(view.additiveBatches[1].fogInfluence == Catch::Approx(0.75f));
    CHECK(view.additiveBatches[1].lightingInfluence == Catch::Approx(0.40f));
  }
}

TEST_CASE("Spec 0290 R3: Divergence-free 3D curl noise, vortex field, plane Bounce/Kill + OnCollision sub-emitters, and 3D Mesh batching",
          "[runtime][vfx]") {
  // 1. vfxCurlNoise3D is deterministic, non-trivial, and divergence-free (|div(curl)| ~ 0).
  {
    const std::array<float, 3> p{1.3f, 2.7f, -0.8f};
    const auto c1 = vfxCurlNoise3D(p, 1.0f, 0.5f);
    const auto c2 = vfxCurlNoise3D(p, 1.0f, 0.5f);
    CHECK(c1 == c2);
    CHECK((std::fabs(c1[0]) + std::fabs(c1[1]) + std::fabs(c1[2])) > 0.05f);

    constexpr float h = 0.02f;
    const auto cxp = vfxCurlNoise3D({p[0] + h, p[1], p[2]}, 1.0f, 0.5f);
    const auto cxm = vfxCurlNoise3D({p[0] - h, p[1], p[2]}, 1.0f, 0.5f);
    const auto cyp = vfxCurlNoise3D({p[0], p[1] + h, p[2]}, 1.0f, 0.5f);
    const auto cym = vfxCurlNoise3D({p[0], p[1] - h, p[2]}, 1.0f, 0.5f);
    const auto czp = vfxCurlNoise3D({p[0], p[1], p[2] + h}, 1.0f, 0.5f);
    const auto czm = vfxCurlNoise3D({p[0], p[1], p[2] - h}, 1.0f, 0.5f);
    const float div = ((cxp[0] - cxm[0]) + (cyp[1] - cym[1]) + (czp[2] - czm[2])) / (2.0f * h);
    CHECK(std::fabs(div) < 0.05f);
  }

  // 2. Vortex swirl deflects particles tangentially around +Y vs zero-vortex baseline, and Arcane_Vortex extracts 3D mesh batches.
  {
    const VfxProgram vortex = makeArcaneVortexProgram();
    VfxProgram noForce = vortex;
    for (auto& e : noForce.emitters) {
      e.turbulenceStrength = 0.0f;
      e.vortexStrength = 0.0f;
      e.vortexPull = 0.0f;
    }
    const auto snapVortex = VfxEvaluator::evaluateProgramAtTick(vortex, 30U);
    const auto snapBaseline = VfxEvaluator::evaluateProgramAtTick(noForce, 30U);
    CHECK(snapVortex.liveParticles > 20U);
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(snapVortex, 0U) !=
          VfxEvaluator::computeEmitterTrajectoryHash(snapBaseline, 0U));
    CHECK(VfxEvaluator::computeEmitterTrajectoryHash(snapVortex, 1U) !=
          VfxEvaluator::computeEmitterTrajectoryHash(snapBaseline, 1U));

    VfxHost host;
    const auto prog = host.registerProgram(vortex);
    REQUIRE(prog.has_value());
    REQUIRE(host.playLooping(*prog, {}).has_value());
    host.stepExactTicks(24U);
    const PreparedVfxViewCpu view = host.buildPreparedViewCpu({0.0f, 2.0f, 8.0f});
    CHECK(view.visibleMeshParticles > 0U);
    CHECK(!view.blendMeshBatches.empty());
    CHECK(!view.additiveMeshBatches.empty());
    CHECK(view.blendMeshBatches[0].meshShape == VfxMeshShape::Octahedron);
    CHECK(view.additiveMeshBatches[0].meshShape == VfxMeshShape::Ring);
    for (const auto& mi : view.meshInstances) {
      const float qLen = std::sqrt(mi.quatRot[0] * mi.quatRot[0] + mi.quatRot[1] * mi.quatRot[1] +
                                   mi.quatRot[2] * mi.quatRot[2] + mi.quatRot[3] * mi.quatRot[3]);
      CHECK(qLen == Catch::Approx(1.0f).margin(1e-3f));
    }
  }

  // 3. Debris_Shatter: plane Bounce keeps shards >= floorY, triggers OnCollision sparks & dust, and matches scrub bit-for-bit.
  {
    const VfxProgram debris = makeDebrisShatterProgram();
    const auto snap0 = VfxEvaluator::evaluateProgramAtTick(debris, 0U);
    CHECK(snap0.liveParticles == 20U);
    CHECK(snap0.collisionEvents == 0U);
    CHECK(snap0.subEmitterSpawns == 0U);

    const auto snap55 = VfxEvaluator::evaluateProgramAtTick(debris, 55U);
    CHECK(snap55.collisionEvents > 0U);
    CHECK(snap55.subEmitterSpawns > 0U);
    CHECK(countEmitterParticles(snap55, 0U) == 20U);
    CHECK((countEmitterParticles(snap55, 1U) + countEmitterParticles(snap55, 2U)) > 0U);
    for (const auto& p : snap55.particles) {
      if (p.emitterIndex == 0U) {
        CHECK(p.center[1] >= 0.14f - 1e-4f);  // never penetrates collisionPlaneY + collisionRadius!
      }
    }

    // Step-by-step playback matches stateless scrub bit-for-bit across all 3 emitters.
    VfxHost host;
    const auto prog = host.registerProgram(debris);
    REQUIRE(prog.has_value());
    REQUIRE(host.playOneShot(*prog, {}).has_value());
    host.stepExactTicks(56U);  // ticks 0..55
    CHECK(host.stats().collisionEvents == snap55.collisionEvents);
    CHECK(host.stats().subEmitterSpawns == snap55.subEmitterSpawns);
    for (std::uint32_t e = 0U; e < 3U; ++e) {
      CHECK(VfxEvaluator::computeEmitterTrajectoryHash(host.snapshot(), e) ==
            VfxEvaluator::computeEmitterTrajectoryHash(snap55, e));
    }
  }

  // 4. Plane Kill collision removes falling particles immediately on impact.
  {
    VfxProgram drop{};
    drop.id = "fx.drop_kill";
    drop.tickHz = 60U;
    VfxEmitterProgram e{};
    e.id = "rain";
    e.stableHash = computeVfxStableHash(e.id);
    e.burstCount = 8U;
    e.capacity = 16U;
    e.localOffset = {0.0f, 0.5f, 0.0f};
    e.lifeTicksMin = 120U;
    e.lifeTicksMax = 120U;
    e.gravity = {0.0f, -20.0f, 0.0f};
    e.collisionMode = VfxCollisionMode::Kill;
    e.collisionPlaneY = 0.0f;
    e.collisionRadius = 0.05f;
    e.colorOverLifeLut = makeIdentityVfxColorLut();
    drop.emitters = {e};

    const auto snap0 = VfxEvaluator::evaluateProgramAtTick(drop, 0U);
    CHECK(snap0.liveParticles == 8U);
    const auto snap30 = VfxEvaluator::evaluateProgramAtTick(drop, 30U);
    CHECK(snap30.liveParticles == 0U);
    CHECK(snap30.collisionEvents == 8U);
  }
}

TEST_CASE("Spec 0291 R3-R4: Custom StaticMesh GUID batching, GPU Compute O(1) offload dispatch deltas, and CPU fallback",
          "[runtime][vfx]") {
  const auto sphereGuid = atlantis::asset_system::parseAssetGuid("2a7871dd-c3f2-4561-8d94-2a5d4982bc06").value();

  VfxProgram prog{};
  prog.id = "fx.f5_hybrid";
  prog.tickHz = 60U;
  prog.defaultSeed = 509U;

  VfxEmitterProgram gpuEm{};
  gpuEm.id = "gpu_embers";
  gpuEm.stableHash = computeVfxStableHash(gpuEm.id);
  gpuEm.renderMode = VfxRenderMode::StretchedBillboard;
  gpuEm.blendMode = VfxBlendMode::Additive;
  gpuEm.simulationTier = VfxSimulationTier::GpuCompute;
  gpuEm.depthCollisionMode = VfxDepthCollisionMode::Bounce;
  gpuEm.depthCollisionThickness = 0.45f;
  gpuEm.burstCount = 200U;
  gpuEm.ratePerSecond = 300.0f;
  gpuEm.emitDurationTicks = 60U;
  gpuEm.capacity = 1024U;
  gpuEm.lifeTicksMin = 40U;
  gpuEm.lifeTicksMax = 60U;
  gpuEm.colorOverLifeLut = makeIdentityVfxColorLut();

  VfxEmitterProgram meshEm{};
  meshEm.id = "custom_orbs";
  meshEm.stableHash = computeVfxStableHash(meshEm.id);
  meshEm.renderMode = VfxRenderMode::Mesh;
  meshEm.blendMode = VfxBlendMode::PremultipliedAlpha;
  meshEm.meshShape = VfxMeshShape::Octahedron;
  meshEm.customMeshAssetGuid = sphereGuid;
  meshEm.burstCount = 6U;
  meshEm.capacity = 16U;
  meshEm.lifeTicksMin = 45U;
  meshEm.lifeTicksMax = 45U;
  meshEm.lightingInfluence = 1.0f;
  meshEm.colorOverLifeLut = makeIdentityVfxColorLut();

  prog.emitters = {gpuEm, meshEm};
  REQUIRE(validateVfxProgram(prog).isOk());

  // 1. CPU fallback mode (offloadGpuCompute == false): GpuCompute emitter simulates cleanly on CPU.
  {
    VfxHost cpuHost;
    const auto handle = cpuHost.registerProgram(prog);
    REQUIRE(handle.has_value());
    REQUIRE(cpuHost.playOneShot(*handle, {}).has_value());
    cpuHost.stepExactTicks(1U);
    CHECK(cpuHost.snapshot().liveParticles >= 206U);  // 200 gpu_embers + 6 custom_orbs
    CHECK(cpuHost.snapshot().gpuEmitters.empty());
    const PreparedVfxViewCpu view = cpuHost.buildPreparedViewCpu({0.0f, 1.0f, 6.0f});
    REQUIRE(view.blendMeshBatches.size() == 1U);
    CHECK(view.blendMeshBatches[0].customMeshAssetGuid == sphereGuid);
    CHECK(view.blendMeshBatches[0].instanceCount == 6U);
  }

  // 2. GPU Compute offload mode (offloadGpuCompute == true): O(1) GPU dispatch deltas + zero CPU particles for gpu_embers.
  {
    VfxEvaluator eval;
    eval.setOffloadGpuComputeToDevice(true);
    const auto inst = eval.spawnInstance(&prog, 1U, {}, false);
    REQUIRE(inst.has_value());
    eval.stepExactTicks(1U);
    CHECK(eval.snapshot().liveParticles == 6U);  // only CPU custom_orbs simulated on CPU
    REQUIRE(eval.snapshot().gpuEmitters.size() == 1U);
    REQUIRE(eval.snapshot().gpuEmitters[0].emitter != nullptr);
    CHECK(eval.snapshot().gpuEmitters[0].emitter->capacity == 1024U);
    CHECK(eval.snapshot().gpuEmitters[0].emitter->depthCollisionMode == VfxDepthCollisionMode::Bounce);
    CHECK(eval.snapshot().gpuEmitters[0].emitter->depthCollisionThickness == Catch::Approx(0.45f));
    CHECK(eval.snapshot().gpuEmitters[0].pendingSpawnCount >= 200U);
    CHECK(eval.snapshot().gpuEmitters[0].needsReset);

    eval.consumeGpuDispatchDeltas();
    eval.stepExactTicks(1U);
    REQUIRE(eval.snapshot().gpuEmitters.size() == 1U);
    CHECK(!eval.snapshot().gpuEmitters[0].needsReset);
    CHECK(eval.snapshot().gpuEmitters[0].pendingSpawnCount == 5U);  // 300/s / 60 Hz = 5 per tick

    // Kill immediately removes GPU emitter state.
    REQUIRE(eval.stop(*inst, VfxStopMode::Kill));
    eval.stepExactTicks(1U);
    CHECK(eval.snapshot().gpuEmitters.empty());
    CHECK(eval.snapshot().activeInstances == 0U);
  }
}

TEST_CASE("VFX clear and scene changes invalidate pending GPU work before another tick",
          "[runtime][vfx][vfx_review]") {
  VfxProgram prog = makeSmokeColumnProgram();
  REQUIRE(prog.emitters.size() == 1U);
  auto& em = prog.emitters.front();
  em.simulationTier = VfxSimulationTier::GpuCompute;
  em.burstCount = 8U;
  em.ratePerSecond = 0.0f;
  REQUIRE(validateVfxProgram(prog).isOk());
  VfxHost host;
  host.evaluator().setOffloadGpuComputeToDevice(true);
  const auto handle = host.registerProgram(prog);
  REQUIRE(handle.has_value());
  REQUIRE(host.playOneShot(*handle, {}).has_value());
  host.stepExactTicks(1U);
  REQUIRE(host.snapshot().gpuEmitters.size() == 1U);
  REQUIRE(host.snapshot().gpuEmitters.front().pendingSpawnCount == 8U);

  SECTION("clear before first draw") { host.clearInstances(); }
  SECTION("change scene before first draw") { host.setSceneGeneration(97U); }
  SECTION("clear after dispatch") {
    host.evaluator().consumeGpuDispatchDeltas();
    host.clearInstances();
  }

  // No intervening step. Rebuilding the snapshot would mask stale GPU descriptors.
  CHECK(host.snapshot().activeInstances == 0U);
  CHECK(host.snapshot().gpuEmitters.empty());
  CHECK_FALSE(host.hasGpuComputeVfx());
  CHECK_FALSE(host.hasVisibleParticles());
  CHECK_FALSE(host.needsSampleableDepth());
}

TEST_CASE("Zero emission duration uses the burst-only contract in the module registry",
          "[runtime][vfx][vfx_review]") {
  VfxProgram prog = makeSmokeColumnProgram();
  REQUIRE(prog.emitters.size() == 1U);
  auto& em = prog.emitters.front();
  em.loopCount = 1U;
  em.emitDurationTicks = 0U;
  em.ratePerSecond = 60.0f;
  em.burstCount = 2U;
  em.lifeTicksMin = em.lifeTicksMax = 10U;
  REQUIRE(validateVfxProgram(prog).isOk());
  VfxEvaluator eval;
  REQUIRE(eval.spawnInstance(&prog, 1U, {}, false).has_value());
  eval.stepExactTicks(2U);
  CHECK(eval.snapshot().particles.size() == 2U);
  eval.stepExactTicks(10U);
  CHECK(eval.snapshot().activeInstances == 0U);
}

TEST_CASE("A CPU OnDeath event cannot strand particles in a GPU-only target",
          "[runtime][vfx][vfx_review]") {
  auto prog = makeFireworkBurstProgram();
  REQUIRE(prog.emitters.size() >= 3U);
  auto& sparks = prog.emitters.at(1);
  sparks.triggeredOnly = false;
  sparks.simulationTier = VfxSimulationTier::GpuCompute;
  // Either reject this combination at cook time or keep the child visible and drain it.
  if (validateVfxProgram(prog).isErr()) return;
  VfxEvaluator eval;
  eval.setOffloadGpuComputeToDevice(true);
  REQUIRE(eval.spawnInstance(&prog, 1U, {}, false).has_value());
  eval.stepExactTicks(19U);
  const auto& snap = eval.snapshot();
  std::size_t visible = snap.particles.size();
  for (const auto& g : snap.gpuEmitters) visible += g.pendingSpawnCount;
  CHECK(visible == 32U);
  eval.stepExactTicks(281U);
  CHECK(eval.snapshot().activeInstances == 0U);
}

TEST_CASE("Spec 0292 R1: VfxHost atomic live .avfx hot-reload preserves handles, resets active instances, and rejects malformed bytes cleanly",
          "[runtime][vfx]") {
  VfxHost host;
  const auto draftBytes = encodeVfxArtifact(makeImpactMetalProgram(24U, 54U));
  REQUIRE(draftBytes.isOk());
  const auto progHandle = host.registerProgramAvfx(draftBytes.value());
  REQUIRE(progHandle.has_value());

  const auto instHandle = host.playLooping(*progHandle, {.position = {1.0f, 2.0f, 3.0f}}, 42U, true);
  REQUIRE(instHandle.has_value());
  host.stepExactTicks(10U);
  CHECK(host.snapshot().liveParticles == 72U);

  // Malformed/truncated .avfx must fail atomically and leave existing program & live particles untouched.
  const std::array<std::byte, 12> garbage{std::byte{0x41}, std::byte{0x56}, std::byte{0x46}, std::byte{0x58},
                                          std::byte{0xFF}, std::byte{0x00}};
  CHECK_FALSE(host.reloadProgramAvfx(*progHandle, garbage));
  CHECK(host.evaluator().isHandleAlive(*instHandle));
  CHECK(host.snapshot().liveParticles == 72U);

  // Unknown handle is rejected.
  CHECK_FALSE(host.reloadProgramAvfx(0x123456U, draftBytes.value()));

  // Valid updated .avfx swaps program atomically, keeps instance handle alive, and resets cleanly to tick 0.
  const auto updatedBytes = encodeVfxArtifact(makeImpactMetalProgram(12U, 36U));
  REQUIRE(updatedBytes.isOk());
  REQUIRE(host.reloadProgramAvfx(*progHandle, updatedBytes.value()));
  CHECK(host.evaluator().isHandleAlive(*instHandle));
  CHECK(host.snapshot().liveParticles == 0U);  // reset to pre-tick-0 clean state

  host.stepExactTicks(1U);
  CHECK(host.snapshot().liveParticles == 61U);  // 1 flash + 48 sparks + 12 smoke from reloaded program!
}

TEST_CASE("Spec 0302 R2: VfxGpuPoolAllocator free-list reuse, coalescing, high-water stability (A + 1000xB), cap, and isolated program release",
          "[runtime][vfx]") {
  VfxGpuPoolAllocator pool(4096U);

  // Persistent effect A (program 1, cap 1024) + persistent anchor C (program 3, cap 512) sandwiching hole B.
  auto* slotA = pool.acquireOrFind(0x1000ULL, 1U, 1024U);
  auto* slotB0 = pool.acquireOrFind(0x2000ULL, 2U, 256U);
  auto* slotC = pool.acquireOrFind(0x3000ULL, 3U, 512U);
  REQUIRE(slotA != nullptr);
  REQUIRE(slotB0 != nullptr);
  REQUIRE(slotC != nullptr);
  CHECK(slotA->slotOffset == 0U);
  CHECK(slotB0->slotOffset == 1024U);
  CHECK(slotC->slotOffset == 1280U);
  CHECK(pool.highWater() == 1792U);
  slotA->forceReset = false;
  slotC->forceReset = false;
  CHECK(pool.survivingStateHighWater() == 1792U);

  // Cycle short-lived B 1,000 times while A and C remain alive: hole [1024, 1280) is reused cleanly every cycle!
  for (std::uint64_t iter = 1ULL; iter <= 1000ULL; ++iter) {
    std::unordered_map<std::uint64_t, bool> alive{{0x1000ULL, true}, {0x3000ULL, true}};
    pool.pruneDeadKeys(alive);
    CHECK(pool.freeRangeCount() == 1U);
    CHECK(pool.highWater() == 1792U);

    // Split the 256-slot hole into two 128-slot allocations and coalesce them back on the next prune.
    const std::uint64_t k1 = 0x10000ULL + iter * 2ULL;
    const std::uint64_t k2 = 0x10000ULL + iter * 2ULL + 1ULL;
    auto* b1 = pool.acquireOrFind(k1, 2U, 128U);
    auto* b2 = pool.acquireOrFind(k2, 2U, 128U);
    REQUIRE(b1 != nullptr);
    REQUIRE(b2 != nullptr);
    CHECK(b1->slotOffset == 1024U);
    CHECK(b2->slotOffset == 1152U);
    CHECK(pool.highWater() == 1792U);
  }

  // Isolated program release of program 2 leaves A (prog 1) and C (prog 3) completely untouched!
  pool.releaseProgramSlots(2U);
  REQUIRE(pool.find(0x1000ULL) != nullptr);
  REQUIRE(pool.find(0x3000ULL) != nullptr);
  CHECK_FALSE(pool.find(0x1000ULL)->forceReset);
  CHECK_FALSE(pool.find(0x3000ULL)->forceReset);
  CHECK(pool.activeSlotCount() == 2U);

  // Releasing trailing anchor C trims highWater back down to 1024!
  pool.releaseProgramSlots(3U);
  CHECK(pool.highWater() == 1024U);
  CHECK(pool.freeRangeCount() == 0U);

  // Capacity ceiling rejects over-cap allocations cleanly without overflow.
  CHECK(pool.acquireOrFind(0x9999ULL, 9U, 3073U) == nullptr);  // 1024 + 3073 = 4097 > 4096
  auto* fits = pool.acquireOrFind(0x9998ULL, 9U, 3072U);       // 1024 + 3072 == 4096
  REQUIRE(fits != nullptr);
  CHECK(pool.highWater() == 4096U);
}

TEST_CASE("Spec 0302 R5 & R7: Early device compute capability fallback, split CPU/GPU stats, and isolated hot-reload",
          "[runtime][vfx]") {
  VfxProgram gpuProg = makeSmokeColumnProgram();
  gpuProg.id = "gpu_fallback_unit";
  gpuProg.emitters[0].simulationTier = VfxSimulationTier::GpuCompute;
  gpuProg.emitters[0].burstCount = 16U;
  gpuProg.emitters[0].ratePerSecond = 0.0f;
  gpuProg.emitters[0].emitDurationTicks = 0U;
  gpuProg.emitters[0].lifeTicksMin = 30U;
  gpuProg.emitters[0].lifeTicksMax = 30U;
  REQUIRE(validateVfxProgram(gpuProg).isOk());

  // 1. Early capability probe before tick 0 routes GpuCompute emitters directly onto CPU with clear reason.
  {
    VfxHost host;
    host.setF2ShaderPaths("a", "b", "c", "d", "e", "f", "copy_v", "copy_f");
    host.setGpuShaderPaths("sim_c", "gpu_v", "gpu_f");
    CHECK(host.evaluator().offloadGpuComputeToDevice());
    host.configureDeviceCapabilities(false);
    CHECK_FALSE(host.evaluator().offloadGpuComputeToDevice());
    CHECK(host.gpuFallbackReason() == VfxGpuFallbackReason::DeviceComputeUnsupported);

    const auto h = host.registerProgram(gpuProg);
    REQUIRE(h.has_value());
    REQUIRE(host.playOneShot(*h, {}).has_value());
    host.stepExactTicks(1U);
    const auto st = host.stats();
    CHECK(st.liveParticles == 16U);
    CHECK(st.cpuLiveParticles == 16U);
    CHECK(st.gpuEstimatedLiveParticles == 0U);
    CHECK(st.gpuFallbackReason == VfxGpuFallbackReason::DeviceComputeUnsupported);
    CHECK(host.snapshot().gpuEmitters.empty());
  }

  // 2. Mid-flight fallbackGpuEmittersToCpu() preserves active GpuCompute particles on CPU immediately.
  {
    VfxHost host;
    host.setF2ShaderPaths("a", "b", "c", "d", "e", "f", "copy_v", "copy_f");
    host.setGpuShaderPaths("sim_c", "gpu_v", "gpu_f");
    const auto h = host.registerProgram(gpuProg);
    REQUIRE(h.has_value());
    REQUIRE(host.playOneShot(*h, {}).has_value());
    host.stepExactTicks(5U);
    const auto beforeStats = host.stats();
    CHECK(beforeStats.cpuLiveParticles == 0U);
    CHECK(beforeStats.liveParticles == 0U);
    CHECK(beforeStats.gpuEstimatedLiveParticles == 16U);
    CHECK(host.snapshot().gpuEmitters.size() == 1U);
    CHECK(host.snapshot().gpuEmitters[0].programHandle == *h);

    host.configureDeviceCapabilities(false);
    const auto afterStats = host.stats();
    CHECK(afterStats.cpuLiveParticles == 16U);
    CHECK(afterStats.liveParticles == 16U);
    CHECK(afterStats.gpuEstimatedLiveParticles == 0U);
    CHECK(host.snapshot().gpuEmitters.empty());
    CHECK(afterStats.gpuFallbackReason == VfxGpuFallbackReason::DeviceComputeUnsupported);
  }
}

namespace {

void appendU32Le(std::vector<std::byte>& out, std::uint32_t v) {
  out.push_back(static_cast<std::byte>(v & 0xFFU));
  out.push_back(static_cast<std::byte>((v >> 8U) & 0xFFU));
  out.push_back(static_cast<std::byte>((v >> 16U) & 0xFFU));
  out.push_back(static_cast<std::byte>((v >> 24U) & 0xFFU));
}

std::vector<std::byte> buildPreviewSidecar(
    const std::vector<VfxPreviewTextureEntry>& entries, std::uint32_t version = kVfxPreviewTextureSidecarVersion) {
  std::vector<std::byte> buf;
  constexpr std::array<char, 8> kMagic = {'A', 'T', 'L', 'V', 'F', 'X', 'T', '\0'};
  for (char c : kMagic) {
    buf.push_back(static_cast<std::byte>(static_cast<unsigned char>(c)));
  }
  appendU32Le(buf, version);
  appendU32Le(buf, static_cast<std::uint32_t>(entries.size()));
  for (const auto& e : entries) {
    appendU32Le(buf, e.logicalSlot);
    appendU32Le(buf, e.width);
    appendU32Le(buf, e.height);
    appendU32Le(buf, e.nearestFilter ? kVfxPreviewTextureFlagNearest : 0U);
    for (std::uint8_t px : e.rgbaPixels) {
      buf.push_back(static_cast<std::byte>(px));
    }
  }
  return buf;
}

}  // namespace

TEST_CASE("Spec 0318 R2: Preview texture sidecar parser validates format, slots, dimensions, flags, and bounds",
          "[runtime][vfx]") {
  // 1. Valid two-entry sidecar (linear + nearest).
  VfxPreviewTextureEntry e1{.logicalSlot = 1U, .width = 2U, .height = 2U, .nearestFilter = false, .rgbaPixels = std::vector<std::uint8_t>(16U, 0xAAU)};
  VfxPreviewTextureEntry e2{.logicalSlot = 4U, .width = 1U, .height = 2U, .nearestFilter = true, .rgbaPixels = std::vector<std::uint8_t>(8U, 0x55U)};
  const std::vector<std::byte> validBytes = buildPreviewSidecar({e1, e2});
  const auto parsed = parseVfxPreviewTextureSidecar(validBytes);
  REQUIRE(parsed.isOk());
  REQUIRE(parsed.value().size() == 2U);
  CHECK(parsed.value()[0].logicalSlot == 1U);
  CHECK_FALSE(parsed.value()[0].nearestFilter);
  CHECK(parsed.value()[0].rgbaPixels.size() == 16U);
  CHECK(parsed.value()[1].logicalSlot == 4U);
  CHECK(parsed.value()[1].nearestFilter);
  CHECK(parsed.value()[1].rgbaPixels.size() == 8U);

  // 2. TooSmall & BadMagic & UnsupportedVersion.
  CHECK(parseVfxPreviewTextureSidecar(std::span<const std::byte>(validBytes.data(), 12U)).error() ==
        VfxPreviewTextureError::TooSmall);
  std::vector<std::byte> badMagic = validBytes;
  badMagic[0] = std::byte{'X'};
  CHECK(parseVfxPreviewTextureSidecar(badMagic).error() == VfxPreviewTextureError::BadMagic);
  CHECK(parseVfxPreviewTextureSidecar(buildPreviewSidecar({e1}, 2U)).error() ==
        VfxPreviewTextureError::UnsupportedVersion);

  // 3. TooManyEntries (>63).
  std::vector<std::byte> tooMany = buildPreviewSidecar({});
  tooMany[12] = std::byte{64};
  CHECK(parseVfxPreviewTextureSidecar(tooMany).error() == VfxPreviewTextureError::TooManyEntries);

  // 4. InvalidSlot (0 and 64) & DuplicateSlot.
  VfxPreviewTextureEntry slotZero = e1;
  slotZero.logicalSlot = 0U;
  CHECK(parseVfxPreviewTextureSidecar(buildPreviewSidecar({slotZero})).error() == VfxPreviewTextureError::InvalidSlot);
  VfxPreviewTextureEntry slot64 = e1;
  slot64.logicalSlot = 64U;
  CHECK(parseVfxPreviewTextureSidecar(buildPreviewSidecar({slot64})).error() == VfxPreviewTextureError::InvalidSlot);
  CHECK(parseVfxPreviewTextureSidecar(buildPreviewSidecar({e1, e1})).error() == VfxPreviewTextureError::DuplicateSlot);

  // 5. InvalidDimensions (0 or >2048).
  VfxPreviewTextureEntry badDim = e1;
  badDim.width = 0U;
  badDim.rgbaPixels.clear();
  CHECK(parseVfxPreviewTextureSidecar(buildPreviewSidecar({badDim})).error() ==
        VfxPreviewTextureError::InvalidDimensions);
  badDim.width = VfxHost::kMaxTextureDim + 1U;
  CHECK(parseVfxPreviewTextureSidecar(buildPreviewSidecar({badDim})).error() ==
        VfxPreviewTextureError::InvalidDimensions);

  // 6. InvalidFlags (reserved upper bit set).
  std::vector<std::byte> badFlags = buildPreviewSidecar({e1});
  badFlags[16U + 12U] = std::byte{0x02};
  CHECK(parseVfxPreviewTextureSidecar(badFlags).error() == VfxPreviewTextureError::InvalidFlags);

  // 7. TruncatedData & TrailingData.
  CHECK(parseVfxPreviewTextureSidecar(std::span<const std::byte>(validBytes.data(), validBytes.size() - 1U)).error() ==
        VfxPreviewTextureError::TruncatedData);
  std::vector<std::byte> withTrail = validBytes;
  withTrail.push_back(std::byte{0});
  CHECK(parseVfxPreviewTextureSidecar(withTrail).error() == VfxPreviewTextureError::TrailingData);
}

TEST_CASE("Spec 0318 R2: Preview texture upload, emitter slot rebinding, hot-reload swap, and rollback",
          "[runtime][vfx]") {
  const auto uniqueSuffix = std::to_string(
      std::chrono::steady_clock::now().time_since_epoch().count());
  const std::filesystem::path tmpDir =
      std::filesystem::temp_directory_path() / ("atlantis_vfx_0318_rt_" + uniqueSuffix);
  std::filesystem::create_directories(tmpDir);
  struct Cleanup {
    std::filesystem::path dir;
    ~Cleanup() {
      std::error_code ec;
      std::filesystem::remove_all(dir, ec);
    }
  } cleanup{tmpDir};

  const std::filesystem::path avfxPath = tmpDir / "preview_fx.avfx";
  const std::filesystem::path sidecarPath = vfxPreviewTextureSidecarPath(avfxPath);

  VfxHost host;
  VfxProgram prog = makeSmokeColumnProgram();
  prog.emitters[0].proceduralShape = VfxProceduralShape::Texture;
  prog.emitters[0].textureSlotIndex = 1U;

  // 1. Missing sidecar succeeds with 0 uploaded textures and preserves emitter slot index.
  std::vector<std::uint32_t> handles;
  {
    VfxProgram copy = prog;
    const auto res = uploadAndRebindPreviewTextures(host, avfxPath, copy, handles);
    REQUIRE(res.isOk());
    CHECK(res.value() == 0U);
    CHECK(handles.empty());
    CHECK(copy.emitters[0].textureSlotIndex == 1U);
  }

  // 2. Valid sidecar uploads RGBA8 into VfxHost, rebinds logical slot 1 -> live generational handle,
  // and passes the live handle through buildPreparedViewCpu().
  const VfxPreviewTextureEntry texA{
      .logicalSlot = 1U,
      .width = 4U,
      .height = 4U,
      .nearestFilter = false,
      .rgbaPixels = std::vector<std::uint8_t>(4U * 4U * 4U, 255U),
  };
  {
    const std::vector<std::byte> sidecarBytes = buildPreviewSidecar({texA});
    std::ofstream out(sidecarPath, std::ios::binary | std::ios::trunc);
    REQUIRE(out.good());
    out.write(reinterpret_cast<const char*>(sidecarBytes.data()), static_cast<std::streamsize>(sidecarBytes.size()));
  }

  VfxProgram boundProg = prog;
  const auto up1 = uploadAndRebindPreviewTextures(host, avfxPath, boundProg, handles);
  REQUIRE(up1.isOk());
  REQUIRE(up1.value() == 1U);
  REQUIRE(handles.size() == 1U);
  const std::uint32_t genHandle1 = handles[0];
  CHECK(host.isValidTextureHandle(genHandle1));
  CHECK(boundProg.emitters[0].textureSlotIndex == genHandle1);

  const auto progHandle = host.registerProgram(std::move(boundProg));
  REQUIRE(progHandle.has_value());
  REQUIRE(host.playOneShot(*progHandle, {}).has_value());
  host.stepExactTicks(5U);
  const PreparedVfxViewCpu view1 = host.buildPreparedViewCpu({0.0f, 1.5f, 4.0f});
  REQUIRE_FALSE(view1.blendEntries.empty());
  CHECK(view1.blendEntries[0].textureHandle == genHandle1);

  // 3. Hot-reload swap: replace sidecar with a new nearest-filtered texture, reloadProgram, release old handles.
  const VfxPreviewTextureEntry texB{
      .logicalSlot = 1U,
      .width = 2U,
      .height = 2U,
      .nearestFilter = true,
      .rgbaPixels = std::vector<std::uint8_t>(2U * 2U * 4U, 180U),
  };
  {
    const std::vector<std::byte> sidecarBytes = buildPreviewSidecar({texB});
    std::ofstream out(sidecarPath, std::ios::binary | std::ios::trunc);
    REQUIRE(out.good());
    out.write(reinterpret_cast<const char*>(sidecarBytes.data()), static_cast<std::streamsize>(sidecarBytes.size()));
  }
  VfxProgram reloadProg = prog;
  std::vector<std::uint32_t> nextHandles;
  const auto up2 = uploadAndRebindPreviewTextures(host, avfxPath, reloadProg, nextHandles);
  REQUIRE(up2.isOk());
  REQUIRE(nextHandles.size() == 1U);
  const std::uint32_t genHandle2 = nextHandles[0];
  CHECK(genHandle2 != genHandle1);
  CHECK(reloadProg.emitters[0].textureSlotIndex == genHandle2);
  REQUIRE(host.reloadProgram(*progHandle, std::move(reloadProg)));
  releasePreviewTextures(host, handles);
  handles = std::move(nextHandles);
  CHECK_FALSE(host.isValidTextureHandle(genHandle1));
  CHECK(host.isValidTextureHandle(genHandle2));

  // 4. Upload capacity exhaustion rolls back partial uploads cleanly (no leaked VfxHost slots).
  std::vector<std::uint32_t> fillerHandles;
  const std::vector<std::uint8_t> px1(4U, 255U);
  // Leave exactly 1 free slot out of kMaxTextures (128), while sidecar requests 2 textures.
  while (fillerHandles.size() + handles.size() + 1U < VfxHost::kMaxTextures) {
    const auto fh = host.registerTextureRgba8(1U, 1U, px1, false);
    REQUIRE(fh.has_value());
    fillerHandles.push_back(*fh);
  }
  {
    VfxPreviewTextureEntry t1 = texB;
    t1.logicalSlot = 1U;
    VfxPreviewTextureEntry t2 = texB;
    t2.logicalSlot = 2U;
    const std::vector<std::byte> twoBytes = buildPreviewSidecar({t1, t2});
    std::ofstream out(sidecarPath, std::ios::binary | std::ios::trunc);
    out.write(reinterpret_cast<const char*>(twoBytes.data()), static_cast<std::streamsize>(twoBytes.size()));
  }
  VfxProgram failProg = prog;
  std::vector<std::uint32_t> failedHandles;
  const auto upFail = uploadAndRebindPreviewTextures(host, avfxPath, failProg, failedHandles);
  REQUIRE(upFail.isErr());
  CHECK(upFail.error() == VfxPreviewTextureError::UploadFailed);
  CHECK(failedHandles.empty());
  // That 1 remaining free slot must still be available (proving rollback freed the first entry!).
  const auto probe = host.registerTextureRgba8(1U, 1U, px1, false);
  REQUIRE(probe.has_value());
  CHECK(host.releaseTexture(*probe));

  // Clean shutdown teardown: release program first, then textures.
  CHECK(host.releaseProgram(*progHandle));
  releasePreviewTextures(host, handles);
  releasePreviewTextures(host, fillerHandles);
  CHECK_FALSE(host.isValidTextureHandle(genHandle2));
}

TEST_CASE("Spec 0323 R1: packVfxGpuEmitterParams packs flipbookBlend flag bit 4 and depth/flipbook fields in frozen 560 B struct",
          "[runtime][vfx]") {
  static_assert(sizeof(atlantis::renderer::VfxGpuEmitterParams) == 560U);

  VfxEmitterProgram em{};
  em.id = "gpu_flipbook_col";
  em.simulationTier = VfxSimulationTier::GpuCompute;
  em.space = VfxSimulationSpace::World;
  em.renderMode = VfxRenderMode::StretchedBillboard;
  em.emitShape = VfxEmitShape::Cone;
  em.collisionMode = VfxCollisionMode::Bounce;
  em.depthCollisionMode = VfxDepthCollisionMode::Kill;
  em.collisionRadius = 0.09f;
  em.depthCollisionThickness = 0.28f;
  em.flipbookCols = 4U;
  em.flipbookRows = 2U;
  em.flipbookFps = 12.5f;
  em.flipbookBlend = true;
  em.softFadeMeters = 0.4f;
  em.lifeTicksMin = 36U;
  em.lifeTicksMax = 72U;

  VfxSnapshotGpuEmitter dispatch{};
  dispatch.emitter = &em;
  dispatch.seed = 9876U;
  dispatch.tickHz = 60U;
  dispatch.instanceTick = 30U;
  dispatch.spawnBegin = 12U;
  dispatch.pendingSpawnCount = 64U;
  dispatch.pendingTicks = 2U;
  dispatch.transform = {.position = {1.0f, 2.0f, 3.0f}, .normal = {0.0f, 1.0f, 0.0f}, .scale = 1.5f};
  dispatch.tintedBaseColorRgba = {0.9f, 0.5f, 0.2f, 0.8f};
  dispatch.effectiveHdrIntensity = 3.25f;

  const auto epBlendOn = packVfxGpuEmitterParams(dispatch, 512U, true, {1280U, 720U}, true);
  CHECK(epBlendOn.meta0 == std::array<std::uint32_t, 4>{512U, 12U, 64U, 9876U});
  CHECK(epBlendOn.meta1[0] == 30U);
  const std::uint32_t expectedAllFlags = kVfxGpuFlagWorldSpace | kVfxGpuFlagReset | kVfxGpuFlagStretched |
                                         kVfxGpuFlagDepthValid | kVfxGpuFlagFlipbookBlend;
  CHECK(epBlendOn.meta1[1] == expectedAllFlags);
  CHECK((epBlendOn.meta1[2] & 0xFU) == static_cast<std::uint32_t>(VfxEmitShape::Cone));
  CHECK(((epBlendOn.meta1[2] >> 4U) & 0xFU) == static_cast<std::uint32_t>(VfxCollisionMode::Bounce));
  CHECK(((epBlendOn.meta1[2] >> 8U) & 0xFU) == static_cast<std::uint32_t>(VfxDepthCollisionMode::Kill));
  CHECK(epBlendOn.meta1[3] == (36U | (72U << 16U)));
  CHECK(epBlendOn.collisionAndFlip[0] == Catch::Approx(0.09f));
  CHECK(epBlendOn.collisionAndFlip[1] == Catch::Approx(0.28f));
  CHECK(epBlendOn.collisionAndFlip[2] == Catch::Approx(4.0f));
  CHECK(epBlendOn.collisionAndFlip[3] == Catch::Approx(2.0f));
  CHECK(epBlendOn.depthExtentAndFlipFps[0] == Catch::Approx(1280.0f));
  CHECK(epBlendOn.depthExtentAndFlipFps[1] == Catch::Approx(720.0f));
  CHECK(epBlendOn.depthExtentAndFlipFps[2] == Catch::Approx(12.5f));
  CHECK(epBlendOn.depthExtentAndFlipFps[3] == Catch::Approx(0.4f));

  // flipbookBlend == false, Local space, Billboard, no reset, non-sampleable depth clears all 5 flag bits.
  em.space = VfxSimulationSpace::Local;
  em.renderMode = VfxRenderMode::Billboard;
  em.flipbookBlend = false;
  em.flipbookFps = 0.0f;
  const auto epBlendOff = packVfxGpuEmitterParams(dispatch, 256U, false, {1280U, 720U}, false);
  CHECK(epBlendOff.meta1[1] == 0U);
  CHECK(epBlendOff.depthExtentAndFlipFps[2] == Catch::Approx(0.0f));

  // Null emitter returns zeroed struct safely.
  VfxSnapshotGpuEmitter emptyDispatch{};
  const auto epNull = packVfxGpuEmitterParams(emptyDispatch, 64U, true, {640U, 480U}, true);
  CHECK(epNull.meta0[0] == 0U);
  CHECK(epNull.meta1[1] == 0U);
}
