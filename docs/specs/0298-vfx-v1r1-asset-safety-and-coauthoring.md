# Spec 0298 鈥?VFX V1-R1 (Batch A): Asset Safety, Typed Selective Undo, Synchronized Co-Authoring & Lossless Multi-Stop Gradients

- **Status:** Draft
- **Author:** Antigravity (AI agent)
- **Date:** 2026-12-24
- **Related Specs:** [Spec 0291](0291-vfx-v1-f0-f1-foundation.md), [Spec 0295](0295-vfx-v1-f5-custom-mesh-local-lights-gpu-compute-and-curve-editor.md), [Spec 0296](0296-vfx-v1-f6-indirect-hotreload-golden-and-release-acceptance.md)
- **Plan:** [Plan 0298](../plans/0298-vfx-v1r1-asset-safety-and-coauthoring.md)
- **ADR:** [ADR 0333](../adr/0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md)

## 1. Problem

Mid-term code review of the merged VFX V1 baseline (`695e9796`, PR #708) identified six concrete data-safety and co-authoring correctness defects plus one authoring fidelity gap that must be resolved before artists and AI agents jointly edit shared project `.vfx.json` assets:

1. **P0-01 鈥?Template Switching / Duplicate Creation Drops Unsaved Drafts:** `VfxAuthoringSession.OpenDocument` unconditionally replaces `_documents[clone.Id]`, so switching templates in `VfxEditorWorkspaceModel` (`A -> B -> A`), opening two files with identical IDs in directory mode, or invoking `vfx.create` with an existing ID silently wipes unsaved edits, revision history, pending proposals, and disk bindings.
2. **P0-02 鈥?First Save Overwrites Existing Target File:** `VfxAuthoringSession.Save` only checks external modification when `slot.DiskSha256` is already populated; saving an unsaved template or Save-As to an existing path with `forceOverwrite=false` silently overwrites the file on disk. External deletion of a bound file is also not distinguished.
3. **P0-03 鈥?Selective Undo Clobbers Later Manual Edits & Drops Non-Scalar Fidelity:** `VfxFieldChange` stores only one scalar `double`. `lifeTicks` reads `LifeTicksMax` while mutating both `LifeTicksMin` and `LifeTicksMax`, `count` expands `Capacity` unrecorded, and `sizeOverLifeLut` / `colorOverLifeLut` / `customMeshAssetGuid` store lossy scalar summaries 鈥?causing `SelectiveUndo` to miss overlaps (e.g., manual `lifeTicksMin` after AI `lifeTicks`), fail to restore ranges (`30..54 -> 36..36 -> undo`), and silently fail to restore full curves, gradients, or mesh GUIDs.
4. **P1-04 鈥?History Mutations Bypass AI Write Policy & Session Synchronization Is Split:** `VfxAuthoringServer` routes `vfx.history` (`undo`/`redo`/`selectiveUndo`) and `vfx.create` without enforcing `Policy.AllowAiDraftWrites`, hardcodes `SelectiveUndo` actor as `Human`, and synchronizes only RPC calls on a server-private lock while `VfxEditorWorkspaceModel` mutates `_session` unlocked on the UI thread.
5. **P1-05 鈥?Redo Does Not Restore Transaction Active State & Undo Can Revert AI Locks:** `Redo` pops document snapshots without restoring `VfxHistoryTransaction.Undone = false`, breaking subsequent `SelectiveUndoLastAiTransaction`. `SetEmitterAiLock` mutates the document outside undo frames, allowing ordinary `Undo` to silently revert a freshly applied AI lock.
6. **P1-06 鈥?Short `vfx.preview` Crashes & `includeCandidate=false` Is Ignored:** `VfxAuthoringServer` forces candidate simulation via `|| staged is not null`, indexes hardcoded keyframes `[10]` and `[35]` (throwing when `maxTick < 35`), casts negative `maxTick` directly to `uint`, and reports `null == null` as `true` for missing emitters.
7. **P2 鈥?Multi-Stop Gradient Editing Is Lossy Across Refreshes:** `VfxEditorWindow` allows up to 8 gradient stops, but `SyncAll` rebuilds stops by sampling 4 fixed LUT indices `[0, 5, 10, 15]`, losing user stops and intermediate peaks.

## 2. Goals & Non-Goals

### Goals
- **R1 (Non-Destructive Document Identity & Multi-Doc Safety):** Separate activating an existing open document, creating a uniquely-identified template variant, and explicit reload/reset with dirty-state protection; refuse duplicate explicit `documentId` creation without clobbering existing drafts; disambiguate same-ID files at distinct canonical paths in directory/file open paths.
- **R2 (Collision-Safe Atomic Save):** Refuse overwriting an existing target when no matching disk baseline exists and `forceOverwrite=false` (`FileAlreadyExists`, zero disk/memory mutation), report external deletion of a bound file (`FileDeletedExternally`), bind optional `expectedTargetSha256` to confirmed overwrites, and track document dirty state cleanly.
- **R3 (Typed Atomic Field Changes & Transactional Selective Undo):** Expand compound/clamping operations (`lifeTicks`, `count`, min/max pairs) into real atomic field changes and store full typed before/after payloads for `sizeOverLifeLut` (`float[16]`), `colorOverLifeLut` (`float[64]` + optional `VfxGradientStop[]`), and `customMeshAssetGuid` (`string?`). Execute `SelectiveUndo` on a cloned candidate with full validation and atomic rollback on any error or conflict.
- **R4 (Unified Policy & Session Single-Writer Synchronization):** Enforce `VfxActorKind` and `Policy.AllowAiDraftWrites` consistently across `CreateFromTemplate`, `Review(accept:true)`, `Commit*`, `UndoLast`, `Redo`, `SelectiveUndo`, and `SetEmitterAiLock`. Serialize all `VfxAuthoringSession` reads/writes under one session-owned single-writer lock while firing UI/server mutation notifications outside the lock.
- **R5 (Stack-Synchronized Undo/Redo Transaction State & Lock Preservation):** Snapshot transaction `Undone` states alongside document snapshots on both Undo and Redo stacks so `Undo -> Redo -> SelectiveUndo` and `A -> B -> Undo -> Redo -> Undo` stay exact, while preserving per-emitter AI lock settings across Undo/Redo.
- **R6 (Safe `vfx.preview` Range & Candidate Semantics):** Validate signed `maxTick` bounds (`[0, 36000]`), honor explicit `includeCandidate` (`true`/`false`, defaulting to `staged != null` only when omitted), compare only generated keyframes within `maxTick`, and return `null` when an emitter or required keyframe is absent.
- **R7 (Lossless Multi-Stop Gradient Source Persistence):** Persist optional `colorStops` (`VfxGradientStop[]`, omitted when `null` for 100% bit-identical existing `.vfx.json` and `.avfx` v5 output) on `VfxEmitterModel`, preserve source stops through edits/undo/save/reload, and use peak-preserving adaptive stop extraction for legacy LUT-only assets without mutating untouched assets on refresh.

### Non-Goals
- No C++ native code, shader, RHI, Vulkan Backend, Renderer, Runtime, C ABI v1.19, `.avfx` v5 binary format, or `atlantis.remote/1` changes (runtime & GPU lifecycle hardening items 07鈥?2 are scoped to Batch B / Spec 0299).
- No new NuGet packages and no expansion of `Atlantis.Mcp`'s closed 8-tool `vfx.*` surface.

## 3. Architectural Impact

- **ADR Required:** [ADR 0333](../adr/0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md).
- **Module Boundaries Preserved:** Changes are confined strictly to pure-managed `Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`, `Atlantis.Mcp`, `Atlantis.Editor.Model`, `Atlantis.Editor`, and their managed test projects. `Atlantis.Engine` never references authoring assemblies (`csharp: rules`), and zero NuGet packages are added (`check_editor_app_packages.cmake`).

## 4. Verification Criteria

1. All 9 Batch A scenarios from `Atlantis_VFX_Regression_695e979.patch` (`vfx-review` suite in `Atlantis.Vfx.Tests`) reproduce FAIL before fixes and PASS after fixes.
2. Additional Batch A tests cover: `A -> B -> A` draft preservation, same-ID distinct-path directory loading, `FileAlreadyExists` & `FileDeletedExternally` save safety, `PreserveHumanOverlap` on `lifeTicksMin`, `A -> B -> Undo -> Redo -> Undo`, AI lock preserved across Undo/Redo, concurrent writer revision-conflict race (`expectedRevision`), `vfx.preview` over `0/6/10/34/35/72` & missing emitters, and lossless 8-stop / peak-at-index-7 gradient round-trip.
3. Existing suites remain 100% green: `Atlantis.Vfx.Tests` (all suites), `Atlantis.Editor.Tests` (Debug & Release), `Atlantis.Mcp.Tests` (Debug & Release), `Atlantis.Editor` standalone build (0 warnings), `Atlantis.Vfx.Cli release-audit` (7/7), `check_editor_app_packages.cmake` (Editor + MCP), and `check_csharp_rules.cmake`.
