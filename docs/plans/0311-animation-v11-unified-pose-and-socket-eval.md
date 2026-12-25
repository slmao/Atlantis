# Plan 0311: Animation V1.1 Batch 5 — Unified Final Pose Cache, Zero-Alloc Socket Sync & Driven-Part Ownership

- **Spec:** [Spec 0311](../specs/0311-animation-v11-unified-pose-and-socket-eval.md)
- **ADR:** [ADR 0345](../adr/0345-unified-driver-pose-cache-topology-socket-sync-and-part-ownership.md)
- **Status:** Approved
- **Approved:** 2026-12-25 (joint Human Review sign-off by slmao; renumbered `0309/0343 -> 0311/0345` on rebase onto `b6d10811` / PRs #722 & #724)
- **Author:** AI Agent (directed by slmao)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Eliminate duplicate pose evaluation and per-frame socket-sync allocations in `AnimationHost`, enforce single-owner driven-part playback rules, and expose compact runtime animation telemetry through C ABI `v1.23`, `Atlantis.Engine`, and Studio Debug UI.

## Tasks & Sequencing

1. **M1 — Unified Driver Pose Cache, Topology Socket Schedule & Part Ownership (`Atlantis Runtime`):**
   - Replace per-consumer `entityCachedGlobals_` with driver-keyed `driverPoseCache_` (`driverEntity`, `meshAsset`, `skeletonLayoutVersion`, `driverPoseVersion`, `globalPoseGeneration`, `previewKey`), add `ensureDriverGlobals()` + `invalidatePoseCache(entity)`, and make `evaluateSocketWorldPose()`, `sampleClipPreview()`, and `prepareGpuPalette()` share cached pre-IBM globals cleanly (applying per-mesh/part IBMs directly to `SkinMatrix3x4`).
   - Replace per-frame `scratchSocketSyncState_` DFS with topology-maintained flat `socketSyncOrder_` (`socketSyncOrderDirty_`), guaranteeing `0` steady-state heap allocations in `syncSocketAttachments()`.
   - Reject direct playback/pose/stop/preview calls on rig-owned child parts (`partToRigRoot_` with `root != entity`).
   - Add `AnimationHostStats` + `beginFrameStats()` / `stats()` in `AnimationHost` and invoke `beginFrameStats()` once per frame in `RuntimeApplication`.
2. **M2 — Additive C ABI `v1.23` & `Atlantis.Engine` Telemetry (`Runtime C API` & `Atlantis.Engine`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `23u`, add `AtlantisAnimationStats` and `atlantis_rt_animation_get_stats` in `atlantis_runtime_capi.h` / `runtime_capi.cpp` (plus `RuntimeApplication::animationStats()`).
   - Add `AnimationRuntimeStats` + default `IAnimationView.GetStats()` in `Atlantis.Engine/AnimationTypes.cs`, wire P/Invoke in `NativeTypes.cs` / `NativeMethods.cs` / `NativeRuntimeBridge.cs` (`_abiMinor >= 23u`) and `LiveAnimationView` / `HeadlessAnimationView` in `GameHost.cs`.
3. **M3 — Studio Debug Telemetry Surface (`Atlantis.Editor.Model` & `Atlantis.Editor`):**
   - Add `AnimRuntimePerfSnapshot` + `RuntimeTelemetry` / `UpdateRuntimeTelemetry(...)` in `AnimationControllerWorkspaceModel.cs`.
   - Render a compact `ANIMATION TELEMETRY` card (Active Roots, Pose Evals, Sockets, Cache Hits, Rebuilds/Allocs) in `AnimDebugPanel.cs`.
4. **M4 — Native, C ABI, Engine & Editor Tests + Full Verification:**
   - Extend `tests/runtime/animation_host_tests.cpp` with Batch 5 tests: 64 roots × 13 parts + 64 props (`<= 64` evals, `0` allocs in both `syncSocketAttachments` and `prepareGpuPalette`), world-move-only (`0` evals, `0` allocs), 2 props on 1 root, multi-hop socket chain, preview override + gameplay restore, `invalidatePoseCache`, driven-part refusal, and 1K crowd + 1 hero regression.
   - Extend `tests/runtime/capi/runtime_capi_tests.cpp` and `tests/runtime/capi/capi_header_c11_test.c` for `atlantis_rt_animation_get_stats` (`v1.23`), and update `tests/tools/project_model/project_model_tests.cpp` (`atlantis_runtime_capi 1.23.`).
   - Extend `tests/csharp/Atlantis.Engine.Tests/Program.cs` (`AtlantisAnimationStats` layout + `0 B` `GetStats()`) and `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs` (`AnimRuntimePerfSnapshot`).
   - Build native Release (`atlantis_runtime_tests`, `atlantis_runtime_capi_tests`, `atlantis_project_model_tests`, `atlantis_runtime_capi`, `atlantis_runtime`) + C# Release out-of-tree (`-warnaserror`), run all native & managed suites + C#/package policy checks + `git diff --check`.

## Files Touched

- `src/runtime/include/atlantis/runtime/animation_host.h`
- `src/runtime/src/animation_host.cpp`
- `src/runtime/include/atlantis/runtime/runtime_application.h`
- `src/runtime/src/runtime_application.cpp`
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
- `src/runtime/capi/src/runtime_capi.cpp`
- `src/csharp/Atlantis.Engine/AnimationTypes.cs`
- `src/csharp/Atlantis.Engine/Native/NativeTypes.cs` (routine internal P/Invoke struct for `AtlantisAnimationStats`)
- `src/csharp/Atlantis.Engine/Native/NativeMethods.cs` (routine internal P/Invoke entry point `atlantis_rt_animation_get_stats`)
- `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- `src/csharp/Atlantis.Engine/GameHost.cs`
- `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimDebugPanel.cs`
- `tests/runtime/animation_host_tests.cpp`
- `tests/runtime/capi/capi_header_c11_test.c` (C11 `v1.23` version/layout/linkage conformance)
- `tests/runtime/capi/runtime_capi_tests.cpp`
- `tests/tools/project_model/project_model_tests.cpp` (doctor live C ABI version string `1.23.`)
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`
- `docs/specs/0311-animation-v11-unified-pose-and-socket-eval.md`, `docs/adr/0345-unified-driver-pose-cache-topology-socket-sync-and-part-ownership.md`, `docs/plans/0311-animation-v11-unified-pose-and-socket-eval.md`, `docs/specs/README.md`

## Verification Checklist

- [x] Native Release build + `atlantis_runtime_tests` (`[animation]`) passes (`10,679` assertions / `13` test cases: 64×13+64 props `== 64` evals & `0` allocs, world-move-only `0` evals, multi-prop, multi-hop chain, preview restore, driven-part refusal, 1K crowd regression).
- [x] `atlantis_runtime_capi_tests` (`runtime_capi:`, `9/9`, C11 header conformance + `v1.23` `atlantis_rt_animation_get_stats`) passes cleanly with VVL = 0; `atlantis_project_model_tests` passes cleanly.
- [x] C# Release out-of-tree builds (`Atlantis.Engine`, `Atlantis.Animation.Cli`, `Atlantis.Engine.Tests`, `Atlantis.Animation.Tests`, `Atlantis.Editor`, `Atlantis.Editor.Tests`) succeed with 0 warnings, 0 errors (`-warnaserror`), 0 stray `bin`/`obj`.
- [x] `Atlantis.Engine.Tests` (`lights-and-wind`, `animation-headless`, `anim-sm-async-assets`), `Atlantis.Animation.Tests all`, and `Atlantis.Editor.Tests --repo` (`1,934/1,934` checks) pass cleanly.
- [x] `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `check_policy_negative.cmake`, and `git diff --check` pass cleanly.

## Rollback & Definition of Done

Revert the PR commit(s); `.askin`/`.aanim` v1 formats, Vulkan shaders, RHI, RenderGraph, `atlantis.remote/1`, and NuGet packages are untouched. See [definition-of-done.md](../process/definition-of-done.md).
