# Spec 0225: Gameplay Scale Stress Benchmarks, GC & Native-Boundary Attribution (M4-6)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0225](../plans/0225-m4-gameplay-scale-stress-benchmarks-and-attribution.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md), [ADR 0257](../adr/0257-ruins-adventure-sample-local-replay-gate-and-additive-game-timing.md), [ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md), [ADR 0266](../adr/0266-reproducible-gameplay-stress-benchmark-harness-and-report-schema.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M4-6** (reproducible high-load gameplay scale benchmarks, GC/memory stability attribution, and report-only Release baselines to guide M5 optimization order with evidence instead of speculation) strictly inside `src/csharp/Atlantis.Engine/` and `tests/csharp/` with **zero changes to C++ engine/runtime/rendering/C ABI/shaders/Editor/NuGet lock files**:
1. **Additive GC Attribution in `atlantis.game_timing/1` (`R1`):** Add zero-allocation `gcGen0Collections`, `gcGen1Collections`, and `gcGen2Collections` optional `init` fields to `FrameTimingSummary` (`GameHost` + `ReplayRunner`) so both normal game replays and high-load benchmarks report GC alongside managed tick, P/Invoke boundary, native frame, and allocation attribution.
2. **Deterministic Gameplay Stress Benchmark Suite (`R2`):** Add a seeded `gameplay-bench` harness in `Atlantis.Engine.Tests` covering the full M4-6 workload matrix:
   - Entity access & multi-component query scaling at **1K / 10K / 100K** (headless) and **1K / 10K** (live C ABI / Vulkan boundary): single `GetTransform`/`SetTransform` vs batched `GetTransforms`/`SetTransforms` vs `ComponentStore` 2/3-component join.
   - High-load gameplay workloads: **10K projectiles** (`projectiles_10k`), **1K & 10K triggers/decisions** (`triggers_1k`, `triggers_10k`), **1K spawn+component+destroy/frame** (`spawn_destroy_1k`), **10K events/frame** (`events_10k`), and **1K & 10K scene-component sidecar parse/bind/swap** (`scene_components_1k`, `scene_components_10k`).
   - Configurable **memory stability soak** (`soak`: default fast deterministic window + 100 scene transitions; optional `--soak-seconds <N>` up to 1,800 s / 30 min) sampling periodic Gen0/1/2 GC, managed heap, and working set drift.
3. **Versioned `atlantis.gameplay_benchmark/1` Report & Strict Attribution Separation (`R3`):** Record full machine/OS/GPU/driver/refresh/sync-mode/`.NET`/config/seed/warmup/frame metadata, keeping headless managed logic, live C ABI/Vulkan boundary (excluding `Present` wait conflation), and cold/scene-transition loads cleanly separated, emitting compact JSON + Markdown comparison summary.
4. **CTest Smoke Guard & Report-Only Release Baseline (`R4`):** Register fast deterministic `csharp: engine gameplay-bench-smoke` (`< 3 s`, zero GPU) in `tests/csharp/CMakeLists.txt` and commit a report-only Release baseline under `tests/csharp/baselines/<machine>/gameplay_benchmark.json` (zero edits to `tests/performance/baselines/`).

## Problem & Goals

- Today's `RuinsAdventure` timing baseline (`ruins_adventure.timing.json`) covers a small ~22-entity vertical slice (`managedTickMs` ~0.027 ms/frame, `boundaryMs` ~0.106 ms/frame) and cannot predict scaling behavior at 1K–100K entities, 10K projectiles/triggers/events, 1K spawn/destroy churn, or 10K serialized component instances.
- Furthermore, `atlantis.game_timing/1` does not record Gen0/Gen1/Gen2 GC counts, making allocation spikes vs GC pauses harder to isolate.
- **Goals:** Measure and publish reproducible, separated Headless vs Live C ABI vs Load/Transition numbers first so M5 optimization choices (e.g., multi-component query, spatial broadphase, batched C ABI transaction fast path, or Jobs) are driven strictly by measured hotspots.

## Non-Goals

- **No speculative engine optimizations in this Spec** (no multi-component Query API, no Jobs/parallel scheduler, no spatial hash/BVH rewrite in `PhysicsWorld`, no C ABI v1.6 batch rewrite — those belong to targeted M5 Specs chosen *after* reading M4-6 numbers).
- Zero changes to C++ engine/runtime/renderer/RHI/Vulkan/World/Tools/Editor source, `shaders/`, `templates/`, `examples/`, `.github/`, `tests/performance/baselines/`, or any NuGet/lock file.

## Requirements

- **R1 — Additive GC Attribution (`src/csharp/Atlantis.Engine/`):**
  - Add `GcGen0`, `GcGen1`, `GcGen2` (`int`, `init`, default `0`) to `FrameTimingSummary` serialized as `gcGen0Collections`, `gcGen1Collections`, `gcGen2Collections` in `atlantis.game_timing/1` JSON (additive; all existing field names/types unchanged).
  - Sample `GC.CollectionCount(0/1/2)` deltas across the measured loop (post-startup, pre-shutdown) in both `GameHost.Run` and `ReplayRunner.Run` with zero per-frame allocations.

- **R2 — Reproducible Gameplay Stress Matrix (`tests/csharp/Atlantis.Engine.Tests/`):**
  - Expose `Atlantis.Engine.Tests gameplay-bench [--mode smoke|full|live|soak] [--out <json>] [--summary <md>] [--warmup <N>] [--frames <N>] [--soak-seconds <N>] [--seed <uint>]` (plus standard `--catalog`/`--scene-guid`/`--shader-manifest`/`--env`/`--env-meta` for `live` mode).
  - **Entity Access & Query Scaling:** Measure `single_transform` (`GetTransform`/`SetTransform`), `batch_transform` (`GetTransforms`/`SetTransforms`), and `multicomp_query` (`ComponentStore` 2/3-component join) at `1,000`, `10,000`, and `100,000` entities headless, plus `1,000` and `10,000` logic-only entities across the live C ABI (`atlantis_runtime_capi` + Vulkan).
  - **High-Load Gameplay Workloads:**
    - `projectiles_10k`: 10,000 unmanaged projectile structs updated per tick + batched transform sync (headless 10K + live C ABI 1K/10K).
    - `triggers_1k` & `triggers_10k`: `PhysicsWorld` decision + trigger overlap sweeps (1K and 10K triggers with active moving actors, reporting sweep ms and steady-state bytes/frame).
    - `spawn_destroy_1k`: 1,000 deferred `IEntityCommands` `Spawn` + `SetComponent` + `Destroy` per frame (headless + live C ABI, verifying exact `ComponentStore` cleanup).
    - `events_10k`: 10,000 fixed-size value events enqueued and dispatched per frame (verifying throughput and `0` steady-state allocations).
  - **Scene Component Load & Swap (`scene_components_1k`, `scene_components_10k`):** Generate deterministic `atlantis.scene_components/1` JSON with 1,000 and 10,000 component instances, measuring JSON bytes, `SceneComponents.ParseAndValidate` ms, typed bind ms, dual-store swap peak managed bytes, and first-tick ms.
  - **Memory Stability Soak (`soak`):** Execute deterministic repeated fixed ticks + 100 scene-component store swaps (in `full`/`smoke`, fixed tick/swap count; in `soak` mode, wall-clock `--soak-seconds <N>`, supporting up to `1800` s) recording periodic samples (`elapsedSec`, `ticks`, `gcGen0/1/2`, `managedHeapBytes`, `workingSetBytes`) and net heap delta after forced full GC.

- **R3 — `atlantis.gameplay_benchmark/1` Schema & Separated Attribution:**
  - JSON root contains `schema: "atlantis.gameplay_benchmark/1"`, `mode`, `seed`, `warmupFrames`, `measuredFrames`, `environment` (`cpu`, `cores`, `ramBytes`, `os`, `gpu`, `driver`, `dotnetVersion`, `configuration`, `displayRefreshHz`, `syncMode`, `gitCommit`), `cases[]`, and optional `soakSamples[]`.
  - Each case records `name`, `category` (`headless_logic` | `live_boundary` | `scene_load` | `soak`), `scale`, `frames`, `tickP50Ms`, `tickP95Ms`, `tickP99Ms`, `tickMaxMs`, `managedTickMs`, `boundaryMs`, `boundaryCrossings`, `nativeFrameMs`, `allocatedBytesPerFrame`, `gcGen0`, `gcGen1`, `gcGen2`, `peakWorkingSetBytes`, plus optional load fields (`jsonBytes`, `parseMs`, `bindMs`, `swapPeakManagedBytes`, `firstFrameMs`).
  - Optional `--summary <md>` outputs a concise Markdown comparison table separating headless logic, live C ABI boundary, scene load, and soak drift.

- **R4 — CTest Smoke Guard & Report-Only Release Baseline:**
  - Add `csharp: engine gameplay-bench-smoke` to `tests/csharp/CMakeLists.txt` (runs `--mode smoke` at reduced `256`-entity scale, asserting zero errors, schema validity, non-negative timings, exact entity/component cleanup, and `events_10k` zero steady-state allocations).
  - Run full Release **Headless (1K/10K/100K) + Live Vulkan (1K/10K, `VVL_HITS=0`) + Soak** on the reference workstation and commit the report-only JSON baseline under `tests/csharp/baselines/<machine>/gameplay_benchmark.json`.

## Design

```mermaid
flowchart LR
    CLI["Atlantis.Engine.Tests gameplay-bench"] --> H["Headless Logic Matrix (1K / 10K / 100K)"]
    CLI --> L["Live C ABI + Vulkan Matrix (1K / 10K, VVL)"]
    CLI --> S["Scene Component Load & Swap (1K / 10K)"]
    CLI --> K["Memory Stability Soak (GC + Heap + WS)"]
    H & L & S & K --> R["atlantis.gameplay_benchmark/1 JSON + Markdown Summary"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0266](../adr/0266-reproducible-gameplay-stress-benchmark-harness-and-report-schema.md) (additive GC counts in `atlantis.game_timing/1`, zero-C++-change benchmark harness inside `Atlantis.Engine.Tests`, versioned `atlantis.gameplay_benchmark/1` report schema, and report-only baselines strictly separated from `tests/performance/baselines/`).

## Alternatives Considered

- **Optimize `PhysicsWorld` / `ComponentStore` / C ABI batching first without a harness:** Rejected — roadmap §9.1 explicitly requires data-driven prioritization from reproducible baselines before committing to M5 optimizations.
- **Integrate gameplay stress into `atlantis_runtime --gate` (`tests/performance/baselines/`):** Rejected — rendering frame-time baselines gate GPU/C++ changes; gameplay scale benchmarks are report-only until target-device thresholds are chosen after M4-7.
- **Add BenchmarkDotNet NuGet dependency:** Rejected — violates Atlantis C# SDK's zero-NuGet policy (`check_csharp_rules.cmake`); pure-BCL `Stopwatch`, `GC.GetAllocatedBytesForCurrentThread`, `GC.CollectionCount`, and `FrameTimeHistogram` already provide exact deterministic attribution with zero dependencies.

## Verification Plan

1. **C# Build, Rules & CTest (`ctest -L csharp`):** Verify `csharp: rules` (zero NuGet, LF, no forbidden interop), all existing `Atlantis.Engine.Tests` suites (including updated `FrameTimingSummary` GC fields), and new `csharp: engine gameplay-bench-smoke` pass 100%.
2. **Release Full + Live Vulkan + Soak Benchmark Execution:** Run Release `gameplay-bench --mode full` (1K/10K/100K headless + 1K/10K scene components + soak) and `--mode live` (1K/10K live C ABI + Vulkan, `VVL_HITS=0`), committing the report-only baseline under `tests/csharp/baselines/<machine>/gameplay_benchmark.json` and recording the full Markdown bottleneck summary in the PR.
3. **Gate & Scope Fence:** Confirm `atlantis_runtime --gate --applies` reports `applies:false` (zero C++ runtime/rendering/shader modifications) and `tests/performance/baselines/` is untouched.
