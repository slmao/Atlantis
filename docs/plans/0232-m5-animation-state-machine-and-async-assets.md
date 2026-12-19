# Plan 0232: Animation State Machine, Animation Events & Async Asset Loading (M5-4)

- **Spec:** [Spec 0232](../specs/0232-m5-animation-state-machine-and-async-assets.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement **Spec 0232 (M5-4)** in four ordered milestones: pure-managed reflection-free `AnimationGraph`/`AnimatorHost` + `EventBus` animation events (`R1`), two-stage `AsyncAssetLoader` + ref-counted resource commit/release in `Atlantis::RuntimeHost` and additive `atlantis_runtime_capi` v1.7 (`R2`), managed `IAssetLoader` / `HeadlessAssetLoader` / `LiveAssetLoader` integration (`R2`), and full C++/C#/Vulkan/performance-gate verification (`R3`).

## Milestones

1. **M1 — `AnimationGraph`, `AnimatorHost` & Animation Events (`R1`):**
   - Implement `AnimationGraph`, `AnimationGraphBuilder`, `AnimatorHost`, `AnimatorSystem`, `AnimationEvent`, `AnimationStateChangedEvent`, and `SystemScheduler.AddAnimators(...)` in `src/csharp/Atlantis.Engine/AnimationStateMachine.cs` and `SystemScheduler.cs`.
   - Update `HeadlessAnimationView.Play` in `src/csharp/Atlantis.Engine/AnimationTypes.cs` to reuse `AnimatorEntry` in place (`0 B/tick` steady transitions) with deterministic blend tracking.
2. **M2 — Two-Stage `AsyncAssetLoader` & Additive C ABI v1.7 (`R2`):**
   - Implement lazy CPU-worker `AsyncAssetLoader` in `src/runtime/include/atlantis/runtime/async_asset_loader.h` and `src/runtime/src/async_asset_loader.cpp`, registered in `src/runtime/CMakeLists.txt`.
   - Extend `AnimationHost` (`animation_host.h/.cpp`) with `registerMeshResource` / `unregisterMeshResource` for dynamically loaded animated meshes.
   - Wire `beginAsyncAssetLoad`, `pumpAsyncAssetLoads`, `asyncAssetLoadStatus`, `cancelAsyncAssetLoad`, `releaseAsyncAsset`, `isAssetResident`, scene-switch auto-cancel, preloaded-scene reuse, and pre-`waitIdle` worker join into `RuntimeApplication` (`runtime_application.h/.cpp`).
   - Bump `atlantis_runtime_capi` (`atlantis_runtime_capi.h`, `runtime_capi.cpp`) additively to v1.7 (`1.7.0`) exporting the 6 async asset C11 functions.
3. **M3 — Managed `IAssetLoader`, `HeadlessAssetLoader` & Host Wiring (`R2`):**
   - Implement `AssetLoadKind`, `AssetLoadStatus`, `AssetLoadHandle`, `IAssetLoader`, `EmptyAssetLoader`, and deterministic tick-driven `HeadlessAssetLoader` in `src/csharp/Atlantis.Engine/AssetLoaderTypes.cs`.
   - Wire `NativeMethods` (`ExpectedAbiMinor = 7`) / `NativeRuntimeBridge`, `IGameContext.Assets`, `GameHostOptions.MaxAssetCommitsPerFrame`, `LiveAssetLoader` + frame-boundary pump in `GameHost.cs`, and tick-boundary pump + scene-switch auto-cancel in `InputReplay.cs`.
4. **M4 — C++ / C# / Live Vulkan / Perf Gate Verification & Doc Sync (`R3`):**
   - Add `tests/runtime/async_asset_loader_tests.cpp` (registered in `tests/runtime/CMakeLists.txt`).
   - Add `anim-sm-async-assets` and `live-anim-sm-async-assets` in `tests/csharp/Atlantis.Engine.Tests/Program.cs` (registered in `tests/csharp/CMakeLists.txt`).
   - Run `atlantis_runtime_tests`, full Debug `ctest -L csharp` (56/56, `VVL_HITS=0`, `csharp: rules`), Release `atlantis_windows_sdk_dist` + `gameplay-bench --mode smoke`, and Release `atlantis_runtime --gate --json`; sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/runtime/include/atlantis/runtime/async_asset_loader.h` (new), `src/runtime/src/async_asset_loader.cpp` (new)
- `src/runtime/include/atlantis/runtime/animation_host.h`, `src/runtime/src/animation_host.cpp`
- `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`
- `src/runtime/CMakeLists.txt`
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp`
- `src/csharp/Atlantis.Engine/AnimationStateMachine.cs` (new), `src/csharp/Atlantis.Engine/AssetLoaderTypes.cs` (new)
- `src/csharp/Atlantis.Engine/AnimationTypes.cs`, `src/csharp/Atlantis.Engine/Interfaces.cs`, `src/csharp/Atlantis.Engine/GameTypes.cs`, `src/csharp/Atlantis.Engine/SystemScheduler.cs`, `src/csharp/Atlantis.Engine/GameHost.cs`, `src/csharp/Atlantis.Engine/InputReplay.cs`
- `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`, `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- `tests/runtime/async_asset_loader_tests.cpp` (new), `tests/runtime/CMakeLists.txt`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/asset_system/`, `src/world/`, `src/rhi/`, `src/render_graph/`, `src/renderer/`, `src/vulkan_backend/`, `src/remote/`, `src/editor_app/`, `shaders/`, `tests/performance/baselines/`, or NuGet/lock files.

## Verification Checklist

- [ ] Debug `atlantis_runtime_tests` passes 100% (including `async_asset_loader_tests`).
- [ ] Debug `ctest -L csharp` passes 100% (56/56, including `csharp: rules`, `anim-sm-async-assets`, `live-anim-sm-async-assets`, `VVL_HITS=0`, `0 B/tick` steady-state allocations).
- [ ] Release `atlantis_csharp_engine_tests_native`, `atlantis_runtime_tests`, and `atlantis_windows_sdk_dist` build and stage cleanly; Release `gameplay-bench --mode smoke` passes.
- [ ] `atlantis_runtime --gate --applies` evaluated and `atlantis_runtime --gate --json` executed on Release build; `FORBIDDEN_TOUCHED=0`; `BROKEN_LINKS=0`.

## Rollback & Definition of Done

Revert the implementation PR commit; C ABI v1.7 and all managed/runtime async loader APIs are strictly additive, and zero background threads exist when async loading is unused. See [definition-of-done.md](../process/definition-of-done.md).
