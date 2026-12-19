# Plan 0231: Lightweight `EntityBehaviour` & Per-System `GameplayProfiler` (M5-3)

- **Spec:** [Spec 0231](../specs/0231-m5-entity-behaviour-and-gameplay-profiler.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement **Spec 0231 (M5-3)** purely inside `Atlantis.Engine` (zero C++, C ABI, protocol, shader, or NuGet changes): add reflection-free `EntityBehaviour` + batched `BehaviourHost` integrated with `SystemScheduler`, and add opt-in zero-allocation per-system `GameplayProfiler` emitting `atlantis.gameplay_profile/1`.

## Milestones

1. **M1 — `EntityBehaviour` & Batched `BehaviourHost` (`R1`):**
   - Implement `EntityBehaviour`, `BehaviourHost` (single batched `IWorldView.GetEntityStates` sync per tick, deferred attach/detach safety, deterministic `(ExecutionOrder, AttachSequence)` order, `ResetForSceneTransition`, `Shutdown`, `0 B/tick` steady state), and `SystemScheduler.AddBehaviours(...)` in `src/csharp/Atlantis.Engine/EntityBehaviour.cs`.
2. **M2 — Per-System `GameplayProfiler` & `SystemScheduler` Hook (`R2`):**
   - Implement `GameplaySlowFrame`, `GameplaySystemProfile`, `GameplayProfileReport` (`atlantis.gameplay_profile/1` JSON, atomic `Save`, `FormatSummary`), and `GameplayProfiler` (preallocated `FrameTimeHistogram` + slow-frame ring buffer, `0 B/tick` steady state) in `src/csharp/Atlantis.Engine/GameplayProfiler.cs`.
   - Wire optional `SystemScheduler.Profiler` and `SystemGameModule.Profiler` hooks in `src/csharp/Atlantis.Engine/SystemScheduler.cs` (single null-check fast path when disabled).
3. **M3 — Headless/Live Tests, SDK Staging & Doc Sync (`R3`):**
   - Add `behaviour-profiler` and `live-behaviour-profiler` suites in `tests/csharp/Atlantis.Engine.Tests/Program.cs` and register both in `tests/csharp/CMakeLists.txt`.
   - Verify Debug `ctest -L csharp` 100% pass (54/54, `VVL_HITS=0`, `csharp: rules`), Release `atlantis_windows_sdk_dist` clean staging, `--gate --applies` == `false`, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Engine/EntityBehaviour.cs` (new)
- `src/csharp/Atlantis.Engine/GameplayProfiler.cs` (new)
- `src/csharp/Atlantis.Engine/SystemScheduler.cs`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `tests/csharp/CMakeLists.txt`
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/world/`, `src/runtime/`, `src/rhi/`, `src/renderer/`, `src/remote/`, `src/editor_app/`, `shaders/`, `tests/performance/baselines/`, or NuGet/lock files. Zero new dependencies.

## Verification Checklist

- [ ] Debug `ctest -L csharp` passes 100% (54/54, including `csharp: rules`, `behaviour-profiler`, `live-behaviour-profiler`, `VVL_HITS=0`, `0 B/tick` steady-state allocations).
- [ ] Release `atlantis_csharp_engine_tests_native` & `atlantis_windows_sdk_dist` build and stage cleanly.
- [ ] `atlantis_runtime --gate --applies` confirms `applies: false`; zero forbidden files modified; `BROKEN_LINKS=0`.

## Rollback & Definition of Done

Revert the implementation PR commit; all additions are strictly additive pure-managed APIs in `Atlantis.Engine`. See [definition-of-done.md](../process/definition-of-done.md).
