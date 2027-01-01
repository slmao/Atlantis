# ADR 0406: HarborRush Multi-Workload Telemetry & Generic Pooled Actor Rendering

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao alongside Spec 0376 and Plan 0376
- **Related Spec:** [Spec 0376](../specs/0376-harbor-rush-thousand-unit-showcase.md)
- **Extends:** [ADR 0403](0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md), [ADR 0405](0405-threejs-prototype-sdk-template-and-behavior-ir-v2.md)

## Context

Proving Three.js-to-Atlantis migration beyond toy scenes requires a real 1,000-unit playable showcase (`HarborRush`: `HR-Play`, `HR-1K`, `HR-3K`) that renders live moving actors on both Three.js and Atlantis `GameHost`, replays human KBM/touch inputs, and proves on-screen visibility without per-game engine code or C++/C ABI changes.

## Decision

- **D1 — Additive Manifest `workloads` & `inputStreams`:** Extend `atlantis.threejs_prototype/1` with optional relative-path maps `workloads` (alternate schedule JSONs) and `inputStreams` (canonical `{tick, sequence, actionId, value}` JSON arrays), staged uniformly via `runtimeData` and `Launcher.csproj` without changing existing v1/v2 manifests.
- **D2 — Generic Pooled Actor Instance Rendering:** Generated v2 `IGameModule` resolves prototype `(meshGuid, materialGuid)` pairs from `.scene.txt` via `presentation.actorMeshes`, spawns/pools/batch-updates real 3D actor entities using existing `IEntityCommands.Spawn`/`SetActive` and `IWorldView.SetTransforms`, and binds generic `Pause`/`Restart` and win/loss HUD with zero game-name branches.
- **D3 — Verifiable `atlantis.workload_telemetry/1` Schema:** Emit per-sampled-tick `logicalActive`, `sceneBound`, `frustumVisible`, `submittedInstances` (live `RenderFrameStats.SubmittedDrawItems` when hosted), projected pixel coverage (`min/maxProjectedAreaPx`), occlusion samples, `tickMs`, and `gcAllocatedBytes` so invisible or stacked actors cannot be miscounted as on-screen load.

## Consequences

- **Positive:** One generic bridge/runtime drives playable games and 1,000–3,000-unit stress benchmarks across browser, Node, C# offline, and Vulkan `GameHost` with zero C++/C ABI/NuGet churn; establishes the concrete `N0` baseline needed for M4 (`O1–O5`) and M5 (`W1/A1`).
- **Trade-offs:** Pooled `IEntityCommands.Spawn` + `SetTransforms` per-entity path establishes an honest unoptimized `N0` baseline whose batch/sim overhead M4 (`O1–O2`) will later measure and optimize.

## Alternatives Considered

- *Hardcoding `HarborRush` entity spawning inside a custom C# `GameLogic` file:* rejected (violates Path B zero-edit migration and zero game-name branching).
- *Counting cumulative spawned actors instead of concurrent in-frustum visible instances:* rejected (fails anti-cheating on-screen load proof required for `HR-1K`/`HR-3K`).
