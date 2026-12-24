# Spec 0300: Animation V1.1 Batch 1 — Unified Project Index, `.clipmeta.json` Canonical Policy & Clip Persistence

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-24
- **Approval:** slmao, 2026-12-24 (joint sign-off authorizing Spec 0300 + ADR 0335 + Plan 0300 implementation, verification, and PR)
- **Related Plan(s):** [Plan 0300](../plans/0300-animation-v11-unified-project-index-and-clip-persistence.md)
- **Related ADR(s):** [ADR 0335](../adr/0335-unified-animation-project-index-and-clipmeta-canonical-policy.md) (Accepted; extends ADR 0313 & ADR 0314)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Eliminate the asset-discovery and persistence split between `AnimationEditorWindow`, `Atlantis.Animation.Cli`, `AnimationBatchVerifier`, and `Atlantis.Mcp` (`--anim-dir`) by introducing a single shared `AnimationProjectIndex` in `Atlantis.Animation.Authoring`, unifying `.clipmeta.json` (canonical) with `.animclip.json` (legacy read-compatible + conflict-blocking), and completing Clip `Apply` / `Save` / `Save As`, disk-reopen lookup, and cross-document dirty guards in Studio.

## Goals & Non-Goals

- **Goals:**
  - Ensure events authored in Studio (`*.clipmeta.json`) and legacy `*.animclip.json` files produce identical results across Studio local verification, CLI `package` / `batch-verify`, and runtime `AnimationGraphLoader` playback (`event-clipmeta` & `event-animclip`).
  - Automatically discover imported `.animlib.json` and `.aanim` assets inside a project's declared `atlantis.project.json` `cookedDir` (e.g. `.atlantis/cooked`) without blindly scanning unrelated `.atlantis` caches, `bin`/`obj`/`build`, or exported runtime packages (`discover-cooked`).
  - Detect duplicate clip metadata files targeting the same `(SourceGuid, ClipId)`: deduplicate identical files with a non-blocking migration warning, and block publishing with a clear two-path error when contents diverge; never silently rewrite or delete files on open.
  - Separate Clip `Apply` (in-session Controller preview sync + `LastGoodDocument`) from explicit atomic `Save` / `Save As` (with external disk-modification protection), resolve existing disk `.clipmeta.json` when selecting any clip from the library (`reopen-second`), and guard window close / project switch / template rebuild across **all** unsaved Clip & Controller drafts.
- **Non-Goals:**
  - No C++, Vulkan, shader, C ABI, `Atlantis.Engine`, or NuGet changes (`allowed_packages.txt` untouched).
  - Multi-character same-name `ClipId` runtime binding & `AnimationAssetPoseEvaluator` disambiguation (V1.1 Batch 2), strict release verification tiers & `atlantis_project publish` integration (V1.1 Batch 3), and Studio graph authoring expansions (V1.1 Batch 4) are deferred to their own Specs.

## Requirements

1. **R1 (Shared `AnimationProjectIndex` in `Atlantis.Animation.Authoring`):**
   - Provide `AnimationProjectIndex.Load(string rootPath, AnimationProjectIndexOptions? options = null)` returning a deterministic `AnimationProjectSnapshot` containing discovered controllers, libraries, overrides, bindings, resolved clip metadata entries (with source file paths), `.aanim` file paths, and structured `Errors` / `Warnings`.
   - When `atlantis.project.json` is present, parse `assetsRoot` and `cookedDir` (rejecting paths escaping `rootPath`) and include `cookedDir` for imported `.animlib.json` and `.aanim` discovery while continuing to skip `bin`, `obj`, `build`, `.git`, `.vs`, `node_modules`, undeclared `.atlantis` subtrees, and exported runtime package directories (`anim_package.json`).
   - Support optional in-memory unsaved Clip/Controller overlays so Studio sessions evaluate applied edits without writing to disk.
2. **R2 (Canonical `.clipmeta.json`, Legacy `.animclip.json` & Conflict Policy):**
   - All newly saved clip metadata files use `.clipmeta.json`.
   - `AnimationProjectIndex` reads both `*.clipmeta.json` and `*.animclip.json`, keyed by `(SourceGuid, ClipId)` (falling back to `ClipId` when `SourceGuid` is empty).
   - Single legacy `.animclip.json`: load cleanly and emit a non-blocking migration warning (zero automatic disk mutation).
   - Duplicate files for the same clip key: if semantic content matches, load once (preferring `.clipmeta.json`) with a migration warning; if semantic content differs, emit a blocking `Error` listing both file paths (`HasBlockingErrors == true`).
3. **R3 (Single Parser Across Studio, CLI, Verifier & MCP):**
   - Wire `AnimationBatchVerifier.RunDirectory`, `Atlantis.Animation.Cli` (`DiscoverDirectory`), `LocalDirectoryAnimMcpBackend` (`--anim-dir`), `AnimationEditorWorkspaceModel.LoadProjectAssets`, and `AnimationControllerWorkspaceModel.LoadProjectDirectory` onto `AnimationProjectIndex.Load`.
   - `AnimationBatchVerifier.RunDirectory` and CLI `package` / `batch-verify` must fail (non-zero exit code `2`) when `snapshot.HasBlockingErrors` is true, surfacing both conflicting paths.
4. **R4 (Clip Disk Reopen, `Apply` vs `Save` / `Save As` & Cross-Document Dirty Guards):**
   - `AnimationEditorWorkspaceModel.LoadProjectAssets` indexes all discovered clip metadata paths by `(SourceGuid, ClipId)` / `ClipId`; `OpenFromLibraryClip` reuses an already-open tab or opens the existing disk file via `OpenClipMetadataFile` before creating a new empty draft (`reopen-second`).
   - Add `SaveOrSaveAs`, `LastSaveResult`, `HasAnyUnsavedChanges`, `GetDirtyTabs()`, and `ClipApplied` notification on `AnimationEditorWorkspaceModel` (preserving `DiskModifiedExternally` protection).
   - In `AnimationEditorWindow`, Clip toolbar separates **`Apply`** (pushes valid draft to in-session Controller preview/sim/local verify), **`Save`** (`Ctrl+S`, atomic save or Save-As picker, surfacing external disk conflict diagnostics), and **`Save As…`**; window close, template replacement, and project switches protect **all** dirty Clip and Controller documents in one unified `Save All / Discard / Cancel` prompt.

## Architectural Impact

**Yes** — introduces a shared public `AnimationProjectIndex` contract in `Atlantis.Animation.Authoring` and codifies the canonical `.clipmeta.json` / legacy `.animclip.json` conflict policy across Editor, CLI, Verifier, and MCP; recorded in [ADR 0335](../adr/0335-unified-animation-project-index-and-clipmeta-canonical-policy.md). Zero impact on `Atlantis.Engine` (keeps zero Authoring dependency), C++, C ABI, shaders, or NuGet packages.

## Verification Plan

1. Unit & integration tests in `Atlantis.Animation.Tests`, `Atlantis.Editor.Tests`, and `Atlantis.Mcp.Tests`:
   - `event-clipmeta` & `event-animclip`: Clip event `42` at `0.25 s` saved via `AnimationEditorWorkspaceModel`, verified identically by Studio local verification, CLI `batch-verify`, and `AnimationGraphLoader` headless playback (`tick 4 / event 42 / count 1`).
   - `discover-cooked`: `atlantis.project.json` with `cookedDir: ".atlantis/cooked"` discovers `.animlib.json` under `.atlantis/cooked/imports/...` while ignoring unrelated `.atlantis/cache` and exported `anim_package.json` dirs.
   - `reopen-second`: saving `Idle` + `Walk` `.clipmeta.json`, reopening workspace, and selecting `Walk` via `OpenFromLibraryClip` restores saved events.
   - Same-clip duplicate `.clipmeta.json` + `.animclip.json`: identical content loads once with warning (no disk rewrite); conflicting content fails CLI `batch-verify` / `package` with exit code `2` listing both paths.
   - Clip `Apply` (updates Controller preview without writing disk), `SaveOrSaveAs` (cancel leaves dirty, external disk modification returns `DiskModifiedExternally`), and cross-document dirty detection across multiple open Clip tabs + Controller.
2. `Atlantis.Animation.Tests`, `Atlantis.Editor.Tests --repo`, `Atlantis.Mcp.Tests`, `Atlantis.Editor.exe --anim-smoke`, `editor_app: package policy`, and `csharp: rules`.
