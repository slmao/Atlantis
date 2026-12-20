# ADR 0289: Unified UI Expanded Validation, Real Atlas Parity & Preview-By-Default Authorization

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint UI-M7 human sign-off)
- **Related Spec:** [Spec 0248](../specs/0248-ui-production-stability-and-e2e-acceptance.md)
- **Amends:** [ADR 0278](0278-ui-managed-assembly-boundary-and-single-writer-session.md), [ADR 0282](0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md), [ADR 0283](0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md), [ADR 0285](0285-ui-mcp-tool-tier-scoped-auto-commit-and-bounded-repair.md)

Follow [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

Review of UI-M1..M6 at `4a5b6652` found four cross-cutting contract gaps:
1. Authoring commit, preview-diff, auto-repair, and CLI packaging ran partially divergent validators, allowing missing components, unknown part bindings, type mismatches, and `Stack`-controlled overrides to slip through.
2. Live game samples used synthetic fonts with null texture resolvers while `UiCanvasControl` filled textured quads as solid colors and drew separate Avalonia text, breaking visual parity.
3. `UiAuthoringServer` dispatched `DocumentChanged` inside the client request error boundary, and `UiEditGrant` defaulted to `AutoCommit = true` without a session-enforced policy ceiling or descendant-lock / redo-conflict guards.
4. Persistent session idempotency checked `expectedRevision` before cached receipts on `redo`/`validateAndRepair`, while one-shot CLI `--file` writes lacked file-digest CAS.

## Decision

1. **Single Expanded-Tree Validator (`Atlantis.Ui.Core.UiDocumentValidator`):** Authoring commit, preview-diff, auto-repair, and `UiProjectPackager` share one post-expansion validator checking component resolution, part/slot targets (no silent fallback to root), binding type/action compatibility, and expanded-parent layout constraints. Any `Error` diagnostic blocks commit/package with zero writes.
2. **Real Redistributable `.afont` Atlases & Shared Atlas Rendering:** Official samples ship SIL OFL 1.1 baked `.afont.json` + RGBA8 PNG pages loaded via pure-managed `UiAssetTextureResolver` (zero NuGet, version-keyed GPU handle reuse, deterministic disposal). `UiCanvasControl` draws the exact same PNG atlas quads/UVs/tints/clips from `UiBatchFrame` without duplicate text rendering.
3. **Preview-By-Default Authorization Ceiling & Decoupled Notifications:** `UiEditGrant.AutoCommit` defaults to `false`; `UiAuthoringSession` enforces a session policy ceiling separating draft-write and disk-save grants that MCP/CLI callers may only narrow. Descendant locks and undo/redo path conflicts block unsafe mutations. `UiAuthoringServer` fires subscriber notifications outside the request error boundary; Avalonia shells marshal updates to `Dispatcher.UIThread` monotonically by revision.
4. **Request-Hash-First Idempotency & CLI File-Digest CAS:** Persistent sessions check `(docId, requestId, canonicalRequestHash)` before `expectedRevision` for all mutating methods (`commit`, `undo`, `redo`, `validateAndRepair`). One-shot CLI `--file` writes require `--file-digest <sha256>` compare-and-swap under a critical section; history/lock commands require `--session`.

## Consequences

- **Positive:** Identical validation and rendering semantics across Editor, CLI, MCP, and Vulkan Runtime; zero silent overwrites or false-negative commit receipts; zero new NuGet packages or C++/C ABI changes.
- **Trade-offs:** Callers using `UiAutoRepairEngine` must explicitly pass an authorized `UiEditGrant(AutoCommit: true)` to mutate drafts; CLI one-shot file mutations require passing `--file-digest`.

## Alternatives Considered

- **Keep separate validators in `Authoring` and `UiProjectPackager`:** Rejected — caused `P0-03` and `P1-08` drift.
- **Add SkiaSharp / ImageSharp NuGet to `Atlantis.Engine` for PNG decoding:** Rejected — violates `Atlantis.Engine` zero-NuGet rule (`csharp: rules`); a tiny pure-managed PNG RGBA8 decoder (~120 LOC using BCL `ZLibStream`) suffices cleanly.
- **Embed a file-sidecar receipt ledger for CLI `--file` mode:** Rejected — leaks transient tooling state into git-tracked `assets/ui/`; explicit `--file-digest` CAS is stateless, atomic, and clean.
