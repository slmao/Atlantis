# Spec 0276 — Animation V1 A2: Clip Preview, Absolute-Time Sampling & Multi-Track Event Authoring

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Plan:** [Plan 0276](../plans/0276-animation-v1-a2-clip-preview-and-event-tracks.md)
- **ADR:** [ADR 0313](../adr/0313-isolated-clip-preview-sampling-and-versioned-clip-metadata.md)
- **Joint Human Review:** Approved (user directive, 2026-12-22, Animation V1 Plan A2 following merged A1 PR #687 `68907f01`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem

Animation V1 A0/A1 established deterministic clocks, persistent `ClipId` libraries, and multi-part runtime sharing, but animators and AI Agents still lack:
1. Isolated absolute-time clip preview sampling in C++ (bind pose, skeleton joint positions, root trajectory, and loop-seam checks) that never perturbs gameplay clocks or emits gameplay events.
2. A versioned, reorder- and reimport-safe clip metadata format (`atlantis.anim_clip_meta/1`) storing non-destructive clip slices, multi-track animation events, and human track locks shared by Human GUI and AI Agent batch tools.
3. A headless Editor workspace model and Avalonia Clip Preview & Event Timeline shell with 1-drag = 1-undo history, stale-response rejection, last-good version protection, and atomic save/reopen parity.

## Goals

- **R1 — Absolute-Time Preview Sampling & Isolation (`Atlantis::AssetSystem` + `Atlantis::RuntimeHost`):**
  - Add pure CPU `sampleClipRootTrajectory` and `measureClipLoopSeam` in `Atlantis::AssetSystem`.
  - Add `AnimationHost::sampleClipPreview` / `clearClipPreview` / `clearAllClipPreviews` storing temporary preview poses strictly outside gameplay `animators_`. Stepping gameplay never advances preview overrides; scrubbing never emits gameplay events or mutates gameplay clocks; clearing preview restores the entity cleanly.
  - Enforce `(sessionId, documentRevision, requestSeq)` monotonic request filtering so stale out-of-order preview requests are discarded cleanly.
- **R2 — Versioned Clip Metadata, Slices, Events & Reimport Preservation (`Atlantis.Animation.Authoring`):**
  - Define `AnimationClipMetadataDocument` (`atlantis.anim_clip_meta/1`) keyed by persistent `ClipId`, holding non-destructive slices, multi-track events, track locks, `PreviewFps`, and layout/revision-invariant semantic hash.
  - Validate bounds, duplicate same-track same-time events, and loop-seam diagnostics; provide `ReconcileClipMetadataWithLibrary` to preserve slices, event markers, and human locks across clip-order swaps and reimports (flagging out-of-bounds or missing clips without silently deleting user data).
- **R3 — Single-Writer Co-Authoring Session & Parity (`Atlantis.Animation.Authoring`):**
  - Add `AnimationClipMetadataSession` supporting `Open/OpenFile/Read/Validate/PreviewDiff/Commit/Undo/Redo/Save` with optimistic revision checks, idempotent `RequestId`, external-disk-edit detection, last-good version protection (invalid drafts never overwrite the last valid snapshot), human-locked track refusal for AI actors, and pure read-only `EvaluatePreviewFrame` shared by GUI and Agent.
- **R4 — Headless Editor Workspace Model (`Atlantis.Editor.Model`):**
  - Add Avalonia-free `AnimationEditorWorkspaceModel` managing multi-document clip metadata tabs, preview transport (`Play/Pause/StepFrame/ScrubToSeconds/ScrubToNormalized/Speed/Loop/BindPose/Skeleton/RootTrajectory`), 1-drag = 1-undo event dragging, stale preview response discarding, and apply/publish validation preserving `LastGoodDocument`.
- **R5 — Avalonia Clip Preview Window (`Atlantis.Editor`):**
  - Add `AnimationEditorWindow` (accessible from `Window -> Animation Editor`) presenting Clip library, Slices, Skeleton/Root-trajectory preview canvas, scrubbable multi-track Event Timeline with lock badges, time readout (`seconds | normalized | frame @ fps`), and diagnostics.

## Non-Goals

- Binary `.askin` v1 / `.aanim` v1 format changes, C ABI v1.13 changes, RHI/Renderer/Vulkan shader changes, or new NuGet packages.
- Full Controller Graph Editor & Playtest Debug panel (`A3`, `A6`), 1D Blend Trees (`A4`), UpperBody masks/sockets (`A5`).

## Architectural Impact

- **ADR:** [ADR 0313](../adr/0313-isolated-clip-preview-sampling-and-versioned-clip-metadata.md) (Accepted).
- **Module Boundaries:** `Atlantis::AssetSystem` stays Core-only (ADR-0043); `Atlantis.Animation.Authoring` stays pure-managed, zero-NuGet, and forbidden in runtime/game projects (ADR 0308); `Atlantis.Editor.Model` references `Atlantis.Animation.Authoring` (project reference only, zero NuGet, zero Avalonia per ADR-0137 / `EditorArchitectureGuardTests`).
- **Backward Compatibility:** All existing `.askin`/`.aanim`, C ABI v1.13, single-entity playback, A0/A1 APIs, and Editor architecture guards remain untouched.
