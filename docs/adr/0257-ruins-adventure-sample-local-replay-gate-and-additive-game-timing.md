# ADR 0257: `Ruins Adventure` Sample, Local CTest Replay Gate, and Additive Game Timing Metrics

- **Status:** Proposed
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0216](../specs/0216-m3-ruins-adventure-sample-replay-and-baselines.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

[Spec 0216](../specs/0216-m3-ruins-adventure-sample-replay-and-baselines.md) closes M3 with the full `Ruins Adventure` vertical-slice sample, replay regression checks, and startup/tail/memory baselines. The repository has no GitHub Actions CI pipeline ([ci-strategy.md](../process/ci-strategy.md)), `RuinsPrototype` is locked as the M2A exit-gate fixture, and `FrameTimingSummary` already emits `atlantis.game_timing/1` JSON with a zero-loop-allocation contract.

## Decision

1. **Standalone Public-API Sample with Self-Authored Assets:** Place `Ruins Adventure` in `examples/csharp/RuinsAdventure/` built solely on public `Atlantis.Engine` APIs, text-authored block geometry, and three tiny self-synthesized CC0 PCM WAV files (≤ 64 KB total), leaving `examples/csharp/RuinsPrototype/` untouched and deferring glTF/skeletal assets out of the sample.
2. **Local CTest Replay Gate Instead of CI Workflow:** Commit deterministic `.atlantis-replay.jsonl` scripts (`full_clear`, `save_quit`, `continue`) and verify them through local CTest suites (`ruins-adventure-headless` and GPU-labeled `ruins-adventure-live`) rather than adding un-specced `.github/workflows/` YAML.
3. **Additive Allocation-Free `atlantis.game_timing/1` Fields & Report-Only Baseline:** Extend `FrameTimingSummary` with init-only `startupMs`, histogram-backed `frameP50Ms`/`frameP95Ms`/`frameP99Ms`, `frameMaxMs`, and post-loop `peakWorkingSetBytes` under the existing schema id `"atlantis.game_timing/1"`. Commit the median-of-3 Release published-package output as a report-only baseline beside the sample without modifying `atlantis_runtime --gate` or `tests/performance/baselines/`.

## Consequences

- **Positive:** Proves the complete Phase 01 game loop offline without touching native engine code or adding dependencies; preserves existing M2A tests and `atlantis.game_timing/1` positional callers; provides reproducible startup, tail-latency, and peak-memory baselines for future releases.
- **Trade-offs:** No automated GitHub Actions enforcement until a dedicated CI spec lands; block geometry and C# tween animation are visually simpler than glTF skeletal assets; baselines are informational rather than gate-enforced.

## Alternatives Considered

- **Upgrade `RuinsPrototype` in place:** Rejected — alters the existing M2A exit-gate sample and replay fixture.
- **Add GitHub Actions replay workflow now:** Rejected — violates `docs/process/ci-strategy.md` governance without a CI spec.
- **Create a separate `atlantis.game_perf/1` schema/tool:** Rejected — additive fields on `atlantis.game_timing/1` meet the need with minimal surface.
