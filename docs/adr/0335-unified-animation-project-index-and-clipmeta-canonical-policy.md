# ADR 0335 — Unified Animation Project Index & Canonical `.clipmeta.json` Conflict Policy

- **Status:** Accepted
- **Date:** 2026-12-24
- **Accepted:** slmao, 2026-12-24 (joint review with Spec 0300 & Plan 0300)
- **Spec:** [Spec 0300](../specs/0300-animation-v11-unified-project-index-and-clip-persistence.md)
- **Plan:** [Plan 0300](../plans/0300-animation-v11-unified-project-index-and-clip-persistence.md)
- **Extends:** [ADR 0313](0313-isolated-clip-preview-sampling-and-versioned-clip-metadata.md), [ADR 0314](0314-compiled-animation-controller-package-and-shared-coauthoring-session.md)

## Context

Following Animation V1 (`A0–A6` + Spec 0289/0297), four distinct directory scanners diverged across `AnimationEditorWorkspaceModel`, `AnimationControllerWorkspaceModel`, `Atlantis.Animation.Cli`, `AnimationBatchVerifier`, and `Atlantis.Mcp`:
- Editor scanned `*.clipmeta.json` and skipped `.atlantis` entirely (missing `atlantis.project.json`'s declared `cookedDir: ".atlantis/cooked"`).
- CLI and `AnimationBatchVerifier` scanned `*.animclip.json` only, silently dropping events authored and saved in Studio.
- Opening a project only loaded the first `.clipmeta.json` file; selecting another library clip created a blank draft instead of restoring its saved file on disk.

## Decisions

### D1 — Single Pure-Managed `AnimationProjectIndex` Resolver
- `Atlantis.Animation.Authoring` owns one canonical project scanner (`AnimationProjectIndex.Load`) consumed by Studio, `Atlantis.Animation.Cli`, `AnimationBatchVerifier`, and `Atlantis.Mcp` (`--anim-dir`).
- When `atlantis.project.json` is present, discovery explicitly includes the project's authored root and declared `cookedDir` (for imported `.animlib.json` & `.aanim`) while skipping `bin`, `obj`, `build`, `.git`, `.vs`, `node_modules`, undeclared `.atlantis` subdirectories, and emitted runtime package directories (`anim_package.json`).
- `Atlantis.Engine` remains completely decoupled from `Atlantis.Animation.Authoring` and `AnimationProjectIndex`.

### D2 — `.clipmeta.json` Canonical Write Suffix + Conflict-Blocking Legacy `.animclip.json` Read
- `.clipmeta.json` is the canonical suffix for all newly written clip metadata documents (aligned with Spec 0276/0289/0297).
- `AnimationProjectIndex` reads both `*.clipmeta.json` and legacy `*.animclip.json`, keyed by `(SourceGuid, ClipId)` (or `ClipId` when `SourceGuid` is empty).
- Opening a project never auto-renames or deletes legacy files. A lone legacy `.animclip.json` or an identical sibling pair loads once with a non-blocking migration warning; a semantically divergent sibling pair produces a blocking error naming both paths and refuses packaging/verification.

### D3 — Explicit Clip `Apply` vs Atomic `Save` / `Save As` & Cross-Document Dirty Protection
- Clip `Apply` updates in-memory `LastGoodDocument` and synchronizes the active in-session Controller preview without touching disk.
- Clip persistence requires explicit `Save` / `Save As` with atomic write and `DiskModifiedExternally` verification.
- Studio dirty guards inspect all open Clip tabs together with the Controller draft before closing, switching projects, or replacing templates.

## Consequences

- **Positive:** Studio, CLI, Verifier, and MCP always read the exact same libraries and clip events; artist edits survive save/reopen across any clip in the library; conflicting legacy files fail loudly instead of causing silent event loss.
- **Negative / Trade-offs:** Projects carrying stale conflicting `.animclip.json` and `.clipmeta.json` pairs must explicitly reconcile them before publishing.

## Alternatives Considered

- **Auto-migrating `.animclip.json` to `.clipmeta.json` on load:** Rejected because opening a project or running a read-only CLI check must never silently mutate source files on disk.
- **Scanning `.atlantis` unconditionally:** Rejected because `.atlantis/` also holds transient session files (`anim-session.json`), caches, and temporary outputs that must not pollute authoring discovery.
