# Plan 0279 — Animation V1 A4: Continuous Locomotion (1D Blend Motion, Shared Gait Phase, Batched Pose Submission & A/B Compare)

- **Spec:** [Spec 0279](../specs/0279-animation-v1-a4-continuous-locomotion.md)
- **ADR:** [ADR 0316](../adr/0316-batched-pose-submission-capi-v1-14-and-1d-blend-motion.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user directive, 2026-12-22, Animation V1 Plan A4)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Deliver Animation V1 Milestone A4 end-to-end across C++ (`AssetSystem`, `Runtime`, `C ABI v1.14`), C# Runtime (`Atlantis.Engine`), Authoring/CLI/MCP (`Atlantis.Animation.Authoring`, `Atlantis.Animation.Cli`, `Atlantis.Mcp`), and Editor (`Atlantis.Editor.Model`, `Atlantis.Editor`) for smooth 1D continuous locomotion, shared gait phase, deduplicated footsteps, batched multi-clip pose submission, dynamic/crowd path coexistence, and A/B speed-curve comparison.

## Milestones / Task Breakdown

1. **M1 — Native Multi-Clip Pose Blend, `AnimationHost` Pose Submission & C ABI v1.14 (`R1`):**
   - Add `blendSkinPosesMulti` in `src/asset_system/{include/atlantis/asset_system/animation_eval.h,src/animation_eval.cpp}`.
   - Add `AnimationPoseSample` / `AnimationPoseCommand` and `submitAnimationPoses` to `AnimationHost` (`animation_host.h/.cpp`) with explicit `poseDriven` time ownership, conflicting direct-play guard, and `forceDynamic` / multi-sample dynamic palette routing alongside crowd caching.
   - Forward `submitAnimationPoses` through `RuntimeApplication` (`runtime_application.h/.cpp`) and export additive C ABI v1.14 `atlantis_rt_submit_animation_poses` (`atlantis_runtime_capi.h`, `runtime_capi.cpp`).
2. **M2 — C# `Blend1D` Motion, Shared Gait Phase & `IAnimationPoseView` (`R2`):**
   - Add `AnimationPoseSample` / `AnimationPoseCommand` / `IAnimationPoseView` in `AnimationTypes.cs`, wire into `HeadlessAnimationView`, `NativeTypes.cs`, `NativeMethods.cs`, `NativeRuntimeBridge.cs`, and `GameHost.cs` (`LiveAnimationView`).
   - Extend `AnimationStateMachine.cs` (`AnimationMotionKind`, `AnimationBlend1DChild`, `AnimationBlend1DDef`, `AddBlend1DState`, shared gait phase advancement, `SharedPhaseTrack`/`DominantChildOnly` events, batched pose submission, and C ABI >= 1.14 guard) and `AnimationGraphLoader.cs`.
3. **M3 — Authoring, Simulator, A/B Compare, CLI & MCP (`R3`):**
   - Extend `AnimationDocument.cs`, `AnimationOperations.cs`, `AnimationAuthoringSession.cs`, `AnimationControllerAssets.cs`, and `AnimationControllerCompiler.cs` with `Blend1D` fields, validation, undoable child ops, and `CreateContinuousLocomotionTemplate`.
   - Extend `AnimationControllerSimulator.cs` with `Blend1D` evaluation, `BlendWeights`/`SharedPhase` trace fields, and `Compare(docA, docB, script)` A/B diff report.
   - Expose `anim.compare` in `AnimationAuthoringServer.cs`, `compare` command in `Atlantis.Animation.Cli/Program.cs`, and `anim.compare` in `Atlantis.Mcp/AnimToolRegistry.cs`.
4. **M4 — Editor Move Threshold Axis, Live Weight Preview & Verification (`R4`):**
   - Extend `AnimationControllerWorkspaceModel.cs` and `AnimationEditorWindow.cs` with 1D threshold editing, non-mutating live weight/phase preview slider, and Continuous Move template generation.
   - Add native C++ tests (`asset_system` & `runtime_capi`), C# `anim-a4-continuous-locomotion` tests, MCP `anim.compare` tests, and Editor Model tests; run all applicable C++, C#, MCP, and Editor App verification suites.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/asset_system/{include/atlantis/asset_system/animation_eval.h,src/animation_eval.cpp}` | Normalized multi-clip TRS pose blend (`blendSkinPosesMulti`) | R1 |
| `src/runtime/{include/atlantis/runtime/animation_host.h,src/animation_host.cpp,include/atlantis/runtime/runtime_application.h,src/runtime_application.cpp}` | `submitAnimationPoses`, `poseDriven` time ownership, dynamic-vs-crowd routing | R1 |
| `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}` | Additive C ABI v1.14 `atlantis_rt_submit_animation_poses` | R1 |
| `src/csharp/Atlantis.Engine/{AnimationTypes.cs,AnimationStateMachine.cs,AnimationGraphLoader.cs,GameHost.cs,Native/NativeTypes.cs,Native/NativeMethods.cs,Native/NativeRuntimeBridge.cs}` | `IAnimationPoseView`, `Blend1D` motion, shared gait phase, deduplicated footsteps, batched pose submission | R2 |
| `src/csharp/Atlantis.Animation.Authoring/{AnimationDocument.cs,AnimationOperations.cs,AnimationAuthoringSession.cs,AnimationControllerAssets.cs,AnimationControllerCompiler.cs,AnimationControllerSimulator.cs,AnimationAuthoringServer.cs}` | Blend1D document/ops/compiler/template, simulator parity, A/B compare, server `anim.compare` | R3 |
| `src/csharp/Atlantis.Animation.Cli/Program.cs`, `src/mcp/{Atlantis.Mcp/AnimToolRegistry.cs,tests/Atlantis.Mcp.Tests/AnimMcpTests.cs}` | CLI `compare` command, MCP `anim.compare` tool & tests | R3 |
| `src/editor_app/{Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs,Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs,tests/Atlantis.Editor.Tests/AnimationEditorTests.cs}` | Move 1D threshold axis, non-mutating weight/phase preview, Editor tests | R4 |
| `tests/{asset_system/animation_artifact_tests.cpp,runtime/animation_host_tests.cpp,runtime/capi/runtime_capi_tests.cpp,csharp/Atlantis.Animation.Tests/Program.cs,csharp/CMakeLists.txt}` | Native pose blend / `AnimationHost` / C ABI v1.14 / C# A4 locomotion & A/B compare tests | R1–R4 |
| `docs/{specs,plans,adr}/0279*`, `0316*`, `docs/specs/README.md` | Concise SDD records | Governance |

## Verification Checklist

- [x] `R1`: `blendSkinPosesMulti` (`atlantis_asset_system_tests "[animation]"`: 133 assertions / 10 cases), `AnimationHost::submitAnimationPoses` (`atlantis_runtime_tests "[animation]"`: 84 assertions / 6 cases), and C ABI v1.14 live Vulkan batched pose submission + 24-unit crowd coexistence (`ctest -R "runtime_capi"`: 6/6, Fatal VVL = 0) pass.
- [x] `R2`: `Move` `Blend1D` (`Walk@1.5`, `Run@4.5`, `Speed=3.0` -> 0.5/0.5), shared gait phase sync, low-speed hysteresis (`0.10 / 0.05`), single footstep per stride across threshold sweep, `HeadlessAnimationView` pose command verification, C ABI `< 1.14` guard, and simulator-vs-`AnimatorHost` parity pass (`csharp: anim-a4-continuous-locomotion`).
- [x] `R3`: `AnimationControllerSimulator.Compare`, `Atlantis.Animation.Cli compare`, and `Atlantis.Mcp` `anim.compare` (11 closed `anim.*` tools) report exact tick diffs without mutating documents (`ctest -L mcp -LE gpu`: 5/5, incl. `mcp: anim authoring tools` & `mcp: package policy`).
- [x] `R4`: Editor `AnimationControllerWorkspaceModel` threshold editing, non-mutating preview weight/phase readout, and A/B compare pass (`ctest -L editor_app -LE gpu`: 3/3, incl. `editor_app: camera convention` & `editor_app: package policy`).
- [x] Regression: All C# non-GPU (`ctest -L csharp -LE gpu`: 63/63, incl. `csharp: rules` & A0–A4), C# live Vulkan (`live-animation` & `live-anim-sm-async-assets`: 2/2, Fatal VVL = 0), and Runtime GPU animation/capture suites (`AnimationHost A*` + `RuntimeApplication A1+A2` Forward/Deferred: 8/8, 9,497 assertions, Fatal VVL = 0) pass. Performance gate (`atlantis_runtime --gate --applies`) matched `src/runtime/*`; not run in this worktree (`ATLANTIS_PROFILING=OFF`, untracked `content/bistro` absent; zero overhead on non-animated / single-clip scenes).

## Rollback Plan

Revert the PR commit(s): all C ABI v1.14, `Blend1D`, and `anim.compare` additions are strictly additive; existing single-clip playback, `PlayBatch`, crowd caching, and A0–A3 tests remain untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
