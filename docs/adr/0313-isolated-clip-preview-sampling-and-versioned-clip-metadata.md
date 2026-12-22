# ADR 0313 — Isolated Absolute-Time Clip Preview Sampling & Versioned Clip Metadata

- **Status:** Accepted
- **Date:** 2026-12-22
- **Spec:** [Spec 0276](../specs/0276-animation-v1-a2-clip-preview-and-event-tracks.md)
- **Plan:** [Plan 0276](../plans/0276-animation-v1-a2-clip-preview-and-event-tracks.md)

## Context

Clip scrubbing, non-destructive slicing, and multi-track event authoring require immediate visual feedback without polluting gameplay state or duplicating skeletal math in C#. Meanwhile, human animators (Editor GUI) and AI Agents (CLI/MCP) must author clip slices, event markers, and locked tracks over the same versioned metadata without silent data loss on reimport or broken drafts overwriting valid published versions.

## Decision

1. **Isolated Runtime Preview Override Channel:** `AnimationHost` stores active clip preview poses in a dedicated `previewOverrides_` map separate from gameplay `animators_`. `stepAnimations()` never advances `previewOverrides_` and preview scrubbing never emits gameplay events or alters gameplay clocks. Requests carry `(sessionId, documentRevision, requestSeq)` so out-of-order stale preview messages are discarded cleanly. `clearClipPreview()` restores prior gameplay or rigid transforms verbatim.
2. **Versioned Clip Metadata Sidecar (`atlantis.anim_clip_meta/1`):** Authored non-destructive slices, multi-track event markers, preview FPS, and human track locks live in a pure-managed JSON sidecar keyed by persistent `ClipId` (leaving `.askin` v1 and `.aanim` v1 unchanged). Reimport reconciles strictly by `ClipId`, preserving all user markers and locks while surfacing out-of-bounds/missing clips as explicit repairable diagnostics.
3. **Shared Single-Writer Session + Last-Good Snapshot:** `AnimationClipMetadataSession` in `Atlantis.Animation.Authoring` owns revision-checked transactions, idempotent `RequestId`, human-vs-AI track lock enforcement, deterministic read-only `EvaluatePreviewFrame`, and an independent `LastGoodDocument` snapshot so invalid drafts never corrupt the last valid published version.
4. **Headless Editor Model Boundary:** `Atlantis.Editor.Model` takes a pure project reference to `Atlantis.Animation.Authoring` (zero NuGet, zero Avalonia) and owns `AnimationEditorWorkspaceModel` (transport, 1-drag = 1-undo, stale-response filtering), keeping `AnimationEditorWindow` a thin Avalonia shell.

## Consequences

- **Positive:** Zero side effects during clip scrubbing; byte-identical save/reopen; Human and Agent observe identical preview frames and event sequences; human-locked tracks are protected from AI batch edits; existing binary artifacts, C ABI v1.13, and shaders remain untouched.
- **Trade-off:** Live out-of-process viewport transport for 3D clip preview currently executes in-process/headless through `AnimationHost::sampleClipPreview` and workspace request envelopes; wiring remote RPC transport (`atlantis.remote/1`) for live embedded viewport scrubbing can layer cleanly onto the exact same `(sessionId, documentRevision, requestSeq)` envelope in A3/A6 without changing data formats.
