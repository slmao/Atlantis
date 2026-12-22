# Plan 0282 — Animation V1 A5: Layered Actions, UpperBody Bone Masks, One-Shot Slots & Bone Sockets

- **Spec:** [Spec 0282](../specs/0282-animation-v1-a5-layers-slots-sockets.md)
- **ADR:** [ADR 0319](../adr/0319-masked-overlay-slot-sockets-and-capi-v1-16.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user directive, 2026-12-22, Animation V1 Plan A5)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Deliver Animation V1 Milestone A5 end-to-end across C++ (`AssetSystem`, `Runtime`, `C ABI v1.16`), C# Runtime (`Atlantis.Engine`), Authoring/CLI/MCP (`Atlantis.Animation.Authoring`, `Atlantis.Animation.Cli`, `Atlantis.Mcp`), and Editor (`Atlantis.Editor.Model`, `Atlantis.Editor`) for single-slot masked upper-body actions, interruption semantics, bone sockets, and automated mask/socket/interruption auditing.

## Milestones / Task Breakdown

1. **M1 — Native Masked Overlay, Bone Sockets & C ABI v1.16 (`R1`):**
   - Add `buildSubtreeBoneMask`, `applyMaskedSkinPoseOverlay`, `evaluateSocketWorldMatrix`, and `computeUnmaskedJointMaxDelta` in `src/asset_system/{include/atlantis/asset_system/animation_eval.h,src/animation_eval.cpp}`.
   - Add host-managed bone masks, `submitAnimationLayeredPoses`, joint info queries, bone sockets (computed strictly from pre-IBM `scratchGlobals_`), entity-to-socket attachment sync (zero-lag pre-extraction on live & capture paths), and dynamic-path enforcement in `AnimationHost` (`animation_host.h/.cpp`), `RuntimeApplication` (`runtime_application.h/.cpp`), and `frame_capture.cpp`.
   - Export additive C ABI v1.16 (`atlantis_runtime_capi.h`, `runtime_capi.cpp`).
2. **M2 — C# `IAnimationLayerView`, Overlay Slot & Bone Sockets (`R2`):**
   - Add `AnimationJointInfo`, `AnimationLayeredPoseCommand`, `AnimationSocketDesc`, `AnimationSocketPose`, and optional `IAnimationLayerView` in `AnimationTypes.cs`, wired into `HeadlessAnimationView`, `NativeTypes.cs`, `NativeMethods.cs`, `NativeRuntimeBridge.cs`, and `GameHost.cs` (`LiveAnimationView`).
   - Extend `AnimationStateMachine.cs` & `AnimationGraphLoader.cs` with masks, sockets, `CancelsOverlay`, prioritized `UpperBody` overlay slot (`TryPlayOverlaySlot`, `CancelOverlaySlot`, `CanPlayOverlaySlot`, `PlaySerial`, `AnimationSlotCompletionReason`), and C ABI `>= 1.16` guard.
3. **M3 — Authoring, Simulator, Audit, CLI & MCP (`R3`):**
   - Extend `AnimationDocument.cs`, `AnimationOperations.cs`, `AnimationAuthoringSession.cs`, `AnimationControllerAssets.cs`, `AnimationControllerCompiler.cs`, and `AnimationInputScript.cs` with masks, sockets, overlay slot, `CancelsOverlay`, undoable ops, and `CreateFullV1LocomotionTemplate`.
   - Extend `AnimationControllerSimulator.cs` with overlay slot simulation, `AuditLayerAndSockets` (out-of-mask bone delta, socket trajectory, interruption log), and dual-version compare extensions.
   - Surface mask/socket inspection, overlay simulation, and layer audits via `AnimationAuthoringServer.cs`, `Atlantis.Animation.Cli/Program.cs`, and `Atlantis.Mcp/AnimToolRegistry.cs` (closed 11-tool `anim.*` tier unchanged).
4. **M4 — Editor Skeleton Tree, Mask Painting, Socket Preview & Verification (`R4`):**
   - Extend `AnimationControllerWorkspaceModel.cs` and `AnimationEditorWindow.cs` with bone-tree mask painting, subtree mask builder, socket preview, and live slot play/cancel testing.
   - Add native C++ (`asset_system`, `runtime`, `runtime_capi` live Vulkan), C# (`anim-a5-layers-slots-sockets`), MCP, and Editor Model tests; run all applicable verification suites.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/asset_system/{include/atlantis/asset_system/animation_eval.h,src/animation_eval.cpp}` | Subtree bone mask, masked overlay blend, pre-IBM socket matrix, unmasked delta | R1 |
| `src/runtime/{include/atlantis/runtime/animation_host.h,src/animation_host.cpp,include/atlantis/runtime/runtime_application.h,src/runtime_application.cpp,src/frame_capture.cpp}` | Bone mask table, `submitAnimationLayeredPoses`, joint info, sockets & zero-lag live/capture prop sync | R1 |
| `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}` | Additive C ABI v1.16 layered pose, bone mask, joint info & socket exports | R1 |
| `src/csharp/Atlantis.Engine/{AnimationTypes.cs,AnimationStateMachine.cs,AnimationGraphLoader.cs,GameHost.cs,Native/NativeTypes.cs,Native/NativeMethods.cs,Native/NativeRuntimeBridge.cs}` | Optional `IAnimationLayerView`, masks, sockets, prioritized overlay slot & completion reasons | R2 |
| `src/csharp/Atlantis.Animation.Authoring/{AnimationDocument.cs,AnimationOperations.cs,AnimationAuthoringSession.cs,AnimationControllerAssets.cs,AnimationControllerCompiler.cs,AnimationInputScript.cs,AnimationControllerSimulator.cs,AnimationAuthoringServer.cs}` | Mask/socket/slot docs, undoable ops, compiler, simulator, audit & server RPC | R3 |
| `src/csharp/Atlantis.Animation.Cli/Program.cs`, `src/mcp/{Atlantis.Mcp/AnimToolRegistry.cs,tests/Atlantis.Mcp.Tests/AnimMcpTests.cs}` | CLI/MCP mask/socket inspection, overlay simulation & audit tests | R3 |
| `src/editor_app/{Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs,Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs,tests/Atlantis.Editor.Tests/AnimationEditorTests.cs}` | Skeleton tree mask painting, socket preview, live slot test & Editor tests | R4 |
| `tests/{asset_system/animation_artifact_tests.cpp,runtime/animation_host_tests.cpp,runtime/capi/capi_header_c11_test.c,runtime/capi/runtime_capi_tests.cpp,csharp/Atlantis.Animation.Tests/Program.cs,csharp/CMakeLists.txt}` | Native masked overlay / socket / C11 & C ABI v1.16 GPU & C# A5 tests | R1–R4 |
| `docs/{specs,plans,adr}/0282*`, `0319*`, `docs/specs/README.md` | Concise SDD records | Governance |

## Verification Checklist

- [x] `R1`: `buildSubtreeBoneMask`, `applyMaskedSkinPoseOverlay` (exact `0.0` delta outside mask), `evaluateSocketWorldMatrix` (pre-IBM global matrix × local offset), `AnimationHost` layered poses & sockets (dynamic path + crowd coexistence), and live Vulkan C ABI v1.16 (`Fatal VVL = 0`) pass (`atlantis_asset_system_tests "[animation]"` 155/11; `atlantis_runtime_tests "[animation]"` 111/7; `runtime_capi` 6/6, `[runtime_capi][animation]` 161/1).
- [x] `R2`: Run + `UpperBody` wave overlay preserves lower-body base gait phase/pose, priority preemption & `Hit` (`CancelsOverlay`) cancellation emit exact termination reasons without mis-firing `Completed`, `CanPlayOverlaySlot` & sockets work in `HeadlessAnimationView`, and C ABI `< 1.16` guard fires cleanly (`csharp: anim-a5-layers-slots-sockets`).
- [x] `R3`: Undoable mask/socket/slot authoring ops with lock/scope checks, compiler bone diagnostics, simulator parity, `AuditLayerAndSockets` (`0.0` out-of-mask delta, socket trajectory, interruption reasons), CLI & MCP `anim.*` tests pass (`mcp` non-GPU 5/5 incl. `mcp: anim authoring tools`, `mcp: package policy`).
- [x] `R4`: Editor `AnimationControllerWorkspaceModel` subtree mask painting, bone weight toggles, socket world preview, and live slot play/cancel pass (`editor_app` non-GPU 3/3 incl. `editor_app: camera convention`, `editor_app: package policy`).
- [x] Regression: Post-rebase on `origin/main` (`1ef0c04b`): GPU `AnimationHost A*` (9,311/6), Forward A1+A2 (93/1, `VVL = 0`), Deferred A1+A2 (93/1, `VVL = 0`), C# non-GPU (64/64 incl. `csharp: rules`), and C# live Vulkan animation (2/2, `VVL = 0`) all pass. Performance gate (`atlantis_runtime --gate --applies`): `applies: true` (7 matched `src/runtime/` files); not executed in this worktree (`ATLANTIS_PROFILING=OFF`, untracked `content/bistro` absent).

## Rollback Plan

Revert the PR commit(s): all C ABI v1.16, mask, overlay slot, and socket additions are strictly additive; existing v1.0–v1.15 APIs, crowd caching, and A0–A4 tests remain untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
