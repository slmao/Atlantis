# Plan 0271 — Animation V1 A0: Clock, Event & Blend Hardening + Co-Authoring Core

- **Spec:** [Spec 0271](../specs/0271-animation-v1-a0-clock-events-and-authoring-core.md)
- **ADR:** [ADR 0308](../adr/0308-animation-v1-a0-clock-determinism-and-authoring-foundation.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user directive, 2026-12-22, Animation V1 Plan A0)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Execute Animation V1 Milestone A0: harden native `AnimationHost` and managed `AnimatorHost`/`IAnimationView` clocks, events, deactivation sync, duplicate-step protection, blending, and opt-in decision tracing, and deliver the pure-managed `Atlantis.Animation.Authoring` foundation.

## Milestones / Task Breakdown

1. **M1 — Native `AnimationHost` & `RuntimeApplication` Hardening (`R1`, `R4`, `R5`):**
   - Reject ambiguous duplicate clip names in `AnimationHost::playAnimation`.
   - Add zero-alloc `EntityActivePredicate` parameter to `AnimationHost::stepAnimations` and wire `!isEntityInactive(id)` in `RuntimeApplication::stepAnimations`.
   - Store `prevSpeed` and single reusable interrupt snapshot (`frozenFromPose` / `frozenFromNode`) on `EntityAnimator` for independent source speed and zero-pop `A → B → C` cross-fade interruption.
2. **M2 — Managed Clock, Events, Single-Step Guard, Active Sync & Decision Trace (`R1`–`R4`, `R6`):**
   - Add binding diagnostics & late clip re-resolution, multi-loop event emission, total-normalized exit-time evaluation (`CompletedLoops + Phase`), stable same-time event sorting, and opt-in `AnimatorTraceRecorder` in `AnimationStateMachine.cs` and `AnimatorTrace.cs`.
   - Add fixed-tick single-step guard + `AnimationStepDiagnostic` across `AnimationTypes.cs`, `SystemScheduler.cs` (unique multi-host names + deduplicated step pass), `GameHost.cs`, and `InputReplay.cs` (plus zero-probe `HeadlessWorldView` active sync for `HeadlessAnimationView`).
3. **M3 — `Atlantis.Animation.Authoring` Pure-Managed Co-Authoring Core (`R7`):**
   - Create `src/csharp/Atlantis.Animation.Authoring/` (`AnimationDocument.cs`, `AnimationOperations.cs`, `AnimationUndoHistory.cs`, `AnimationAuthoringSession.cs`, `AnimationInputScript.cs`, `.csproj`).
   - Register target in `src/csharp/CMakeLists.txt` and enforce zero-runtime-reference rule in `tests/csharp/check_csharp_rules.cmake`.
4. **M4 — Verification & Regression Gates (`R1`–`R7`):**
   - Add C++ unit/GPU tests (`tests/runtime/animation_host_tests.cpp`, extend `tests/runtime/animation_capture_correctness_gpu_tests.cpp`).
   - Add C# tests (`tests/csharp/Atlantis.Animation.Tests/`, extend `tests/csharp/Atlantis.Engine.Tests/Program.cs`, wire in `tests/csharp/CMakeLists.txt`).
   - Build & run C++ tests, C# tests, `check_csharp_rules.cmake`, live Vulkan animation tests (`VVL=0`), and Release performance gate.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/runtime/include/atlantis/runtime/animation_host.h`, `src/runtime/src/{animation_host.cpp,runtime_application.cpp}` | Ambiguous clip check, active predicate, `prevSpeed`, single-snapshot interrupt blend | R1, R4, R5 |
| `src/csharp/Atlantis.Engine/{AnimationStateMachine.cs,AnimationTypes.cs,AnimatorTrace.cs,SystemScheduler.cs,GameHost.cs,InputReplay.cs,EntityLifecycle.cs}` | Binding diagnostics, multi-loop events, exit-time boundary, stable event order, single-step guard, headless active sync, opt-in trace | R1–R4, R6 |
| `src/csharp/Atlantis.Animation.Authoring/*`, `src/csharp/CMakeLists.txt`, `tests/csharp/check_csharp_rules.cmake` | Pure-managed co-authoring document, ops, diagnostics, scope/locks, preview/commit/retry/selective undo/save, input script, boundary guard | R7 |
| `tests/runtime/{CMakeLists.txt,animation_host_tests.cpp,animation_capture_correctness_gpu_tests.cpp}`, `tests/csharp/{CMakeLists.txt,Atlantis.Animation.Tests/*,Atlantis.Engine.Tests/Program.cs}` | Full A0 CPU, GPU (`VVL=0`), headless, live, and authoring regression matrix | R1–R7 |
| `docs/{specs,plans,adr}/0271*`, `0308*`, `docs/specs/README.md` | Concise SDD records | Governance |

## Sequencing & Dependencies

`M1 (C++ Runtime)` → `M2 (C# Engine)` → `M3 (Atlantis.Animation.Authoring)` → `M4 (Tests & Gates)`. Unblocks `A1` (Skeleton & Animation Library) and `A2` (Clip Preview & Event Tracks) in parallel.

## Verification Checklist

- [x] `R1`: Ambiguous/missing clip diagnostics & late async binding pass in C++ (`atlantis_runtime_tests "[animation]"`) and C# (`csharp: anim-a0-clock-events`, `0 B/tick` when valid).
- [x] `R2`: 5-event multi-loop advance, `ExitTime == 1` & near-`1` wrap exits, and stable same-time event order pass (`csharp: anim-a0-clock-events`).
- [x] `R3`: 2 `AnimatorHost`s + direct `Play` step once/tick; mixed manual+auto `Step` suppresses double advance and emits diagnostic (`csharp: anim-a0-clock-events`).
- [x] `R4`: 60-tick deactivation pause/resume sync passes across native `AnimationHost`, `RuntimeApplication` (Forward & Deferred GPU capture, `VVL=0`), `HeadlessAnimationView`, and `AnimatorHost`.
- [x] `R5`: Independent `prevSpeed` and zero-pop `A → B → C` interrupt snapshot + short non-loop clip end cleanup pass in C++ CPU (`33/33` assertions) and GPU (`38/38` assertions, `VVL=0`) tests.
- [x] `R6`: Opt-in `AnimatorTraceRecorder` captures exact per-tick decisions/events/times; `0 B/tick` steady state preserved when off (`csharp: anim-a0-clock-events`, `csharp: engine anim-sm-async-assets`).
- [x] `R7`: `Atlantis.Animation.Authoring` passes transition preview/commit/idempotent-retry/conflict/lock/scope/selective-undo/save/input-script tests (`csharp: anim-a0-authoring`) & `csharp: rules`.
- [x] Regression: `78/78` C# CTests (`59/59` non-GPU + `19/19` live Vulkan GPU incl. `live-animation`, `live-anim-sm-async-assets`, `ruins-adventure-live`, `timed-racing-live`), `atlantis_asset_system_tests "[animation]"` (`54/54`), `atlantis_vulkan_backend_gpu_tests "[skinning]"` (`525/525`, `VVL=0`), `atlantis_runtime_gpu_tests` A0–A5 (`8/8`, `VVL=0`). Performance gate `--applies` = `true` (`src/runtime/**`); `--gate --json` reported environment refusal (clean worktree lacks untracked `bistro` content; `integrated_showcase_demo` idle-wait refused with host CPU >10% for 120s).

## Rollback Plan

Revert the PR commit(s): zero C ABI, shader, binary asset format, or NuGet changes; all runtime fixes are internal or strictly additive.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
