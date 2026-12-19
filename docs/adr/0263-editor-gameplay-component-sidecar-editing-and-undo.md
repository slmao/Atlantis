# ADR 0263: Editor Inspector Gameplay Component Sidecar Editing, Interleaved Undo & Atomic Save

- **Status:** Proposed
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0222](../specs/0222-m4-editor-inspector-component-authoring.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

After M4-1 ([Spec 0218](../specs/0218-m4-gameplay-component-scene-serialization.md)) and M4-3 ([Spec 0221](../specs/0221-m4-scene-driven-colliders-and-triggers.md)), gameplay components (`CheckpointConfig`, `BoxCollider`, `TriggerBox`) live in per-scene `<project>/gameplay/scenes/<scene-guid>.components.json` files (`atlantis.scene_components/1`), while `Atlantis Editor App` (`Spec 0210`) only displays a read-only zero-load PE schema summary. M4-4 needs visual Inspector authoring (`Add`/`Remove`/typed field editing/Entity picker/Undo/Save) while preserving [ADR-0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR-0127](0127-editor-application-managed-dependency-policy.md), and [ADR 0251](0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md) (no `Atlantis.Engine` reference, no user `Assembly.Load`, no `atlantis.remote/1` or C++ churn).

## Decision

1. **Contract-Only Pure-BCL Sidecar Model in `Atlantis.Editor.Model`:** Keep `Atlantis.Editor.Model` dependent solely on `Atlantis.Gameplay` (zero `Atlantis.Engine`, zero Avalonia, zero NuGet). Implement strict `atlantis.scene_components/1` reading, canonical UTF-8 formatting, `GSC001`–`GSC005` validation, built-in `BoxCollider`/`TriggerBox` schema definitions, read-only preservation for malformed/future files, and atomic `.tmp` + `Flush(true)` + replace saving directly in `Atlantis.Editor.Model`, held byte-identical to `Atlantis.Engine.SceneComponents` and `BuiltInComponents` by cross-assembly conformance tests and post-save `atlantis_project check` (`Atlantis.ComponentsCli`).
2. **Chronological Interleaved Undo (`CombinedUndoRouter`) Over Separate Lanes:** Native scene edits remain owned by `EditorWorker`'s remote `EditHistory` (`atlantis.remote/1`), while sidecar edits are tracked in a bounded local `GameplayComponentsSession` undo/redo stack (`MaxDepth = 128`). A lightweight `CombinedUndoRouter` records chronological lane tags (`Scene` vs `GameplayComponents`) so `Ctrl+Z` / `Ctrl+Y` and toolbar Undo/Redo seamlessly undo/redo the most recent user action across both lanes without modifying `atlantis.remote/1` or C++ `AuthoringSession`.
3. **Unified Save / Dirty / Leave Lifecycle & Non-Auto-Save Playtest:** Treat `dirty = nativeDirty || gameplayComponentsDirty` across title/status indicators, `Ctrl+S` Save, and `AskToLeave` close/reopen/switch confirmation; block sidecar writes on validation errors with inline field diagnostics while never overwriting unreadable/future sidecar files; preserve ADR 0251 D3 during isolated Playtest (never auto-save unsaved sidecar edits and keep in-memory edits + undo history intact across Play/Stop).

## Consequences

- **Positive:** Zero C++, C ABI, `atlantis.remote/1`, `Atlantis.Engine`, or NuGet/lock-file changes; level authors can visually author built-in physics and custom `[AtlantisComponent]` data with undo/redo, entity picking, and instant `Ctrl+S` -> Playtest iteration without recompiling `GameLogic.dll`.
- **Trade-offs:** `Atlantis.Editor.Model` mirrors the frozen `atlantis.scene_components/1` canonical format and the two built-in physics layout descriptors (guarded automatically by cross-assembly conformance tests and `atlantis_project check`); multi-entity batch editing and Viewport collider wireframes remain separate scoped follow-ups.

## Alternatives Considered

- **Reference `Atlantis.Engine` from `Atlantis.Editor.Model`:** Rejected — violates ADR 0251 D2 by pulling `unsafe`/P/Invoke runtime hosting into the out-of-process remote Editor model library.
- **Extend `atlantis.remote/1` and C++ `AuthoringSession` to own `.components.json`:** Rejected — couples native C++ authoring to managed C# `[AtlantisComponent]` schemas (ADR 0259 D1).
- **Separate Undo/Redo buttons solely for gameplay components:** Rejected — fragments editing flow whenever Transform and `BoxCollider`/`CheckpointConfig` edits are interleaved.
