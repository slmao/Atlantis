# Plan 0319: VFX MCP Asset Discovery, Transactional Texture/Mesh Binding & Project Packaging Tools

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-27
- **Spec:** [Spec 0319](../specs/0319-vfx-mcp-texture-and-package-tools.md)
- **ADR:** [ADR 0353](../adr/0353-vfx-mcp-asset-discovery-typed-string-ops-and-package-tools.md) (Accepted)

## Milestones & Ordered Task Breakdown

### M1 — Typed String Ops, Registry Descriptors & Session Validation (`Atlantis.Vfx.Authoring`)
1. Update `src/csharp/Atlantis.Vfx.Authoring/VfxModuleRegistry.cs`:
   - Add string field descriptors (`ValueType = "string"`) for `textureAssetPath`, `textureAssetGuid`, and `customMeshAssetGuid` so AI agents discover them via `vfx.describe` (`modules`) and `VfxModuleRegistry.TryGetField` recognizes them cleanly.
2. Update `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringSession.cs`:
   - Add backward-compatible trailing `string? TextValue = null` to `VfxEditOp`.
   - Extend `Propose` / `TryApplyFieldSet` to apply `textureAssetPath`, `textureAssetGuid`, and `customMeshAssetGuid` with full validation (`InvalidTextureAssetPath`, `InvalidTextureAssetGuid`, `InvalidMeshAssetGuid`, `AmbiguousTextureBinding`), mutual exclusivity cleanup between `textureAssetPath` and `textureAssetGuid`, `AiLocked` / `AiEditableFields` / `VfxScope` checks, `ComputePayloadDigest` coverage of `TextValue`, and `VfxFieldChange(..., OldText, NewText)` recording for lossless `Review`, `Undo`/`Redo`, and `SelectiveUndo`.
   - Add helper `ValidateDocumentWithProjectAssets(documentId, projectRoot, catalogPath, targetTier)` validating schema/compiler rules plus real `.png`/`.atex` texture decoding, catalog `type=texture`/`type=mesh` resolution, Flipbook atlas divisibility, Desktop/Mobile texture budgets, and preview sidecar readiness.

### M2 — `atlantis.vfx.authoring/1` Server Protocol & Studio Loopback Plumbing (`Atlantis.Vfx.Authoring`, `Atlantis.Editor.Model`)
1. Update `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringServer.cs`:
   - Extend `VfxSessionDiscovery` with optional `string? CatalogPath = null` and `VfxAuthoringServer` constructor with optional `string? catalogPath = null`.
   - Add `ResolveEffectiveProjectRoot(string? docPath)` and `ResolveEffectiveCatalogPath(string? overrideCatalog, string? projectRoot)` plus strict `TryResolveContainedPath(string projectRoot, string rawPath, bool allowRoot, out string fullPath)` path-jail helper.
   - Extend `ParseOps` to parse JSON string / `null` `value` (and `textValue`) into `VfxEditOp.TextValue` for string fields.
   - Enrich `vfx.describe` emitter projections (texture, Flipbook, soft fade, simulation tier, custom mesh GUID, ribbon width, lighting/fog) and top-level `projectRoot`, `catalogPath`, `availableTemplates`.
   - Enrich `vfx.validate` with optional `checkProjectAssets` and `targetTier`.
   - Enrich `vfx.preview` with `draftBudget` / `candidateBudget` and `textureBindings`.
   - Implement wire methods `vfx.listAssets` (read-only project `.png`/`.atex` textures + catalog meshes) and `vfx.package` (`validate`, `releaseCheck`, and `AllowAiDiskSave`-gated + path-jailed `build`).
2. Update `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`:
   - Forward `_loadedCatalogPath` to `new VfxAuthoringServer(_session, projectRoot, discoveryPath, _loadedCatalogPath)` in `StartLoopbackServer`.

### M3 — Closed 10-Tool `VfxToolRegistry` & CLI Wiring (`Atlantis.Mcp`)
1. Update `src/mcp/Atlantis.Mcp/VfxToolRegistry.cs`:
   - Upgrade `Specs` from 8 to 10 closed `vfx.*` tools: add `vfx.list_assets` (`vfx.listAssets`) and `vfx.package` (`vfx.package`); update `vfx.create`, `vfx.validate`, `vfx.propose` schemas/descriptions additively.
   - Update `LocalDirectoryVfxMcpBackend` constructor to accept optional `string? catalogPath = null` and resolve `projectRoot` by walking up from `vfxDir` for `atlantis.project.json` or an `assets/` parent (falling back to `vfxDir`).
2. Update `src/mcp/Atlantis.Mcp/Program.cs`:
   - Add optional `--vfx-catalog <path>` CLI argument forwarded to `LocalDirectoryVfxMcpBackend`.

### M4 — Unit Tests, Stdio MCP Tests & Index Update
1. Update `tests/csharp/Atlantis.Vfx.Tests/Program.cs`:
   - Add tests for `VfxEditOp.TextValue` (`Propose` -> `Review` -> `Undo`/`Redo`/`SelectiveUndo`, mutual exclusivity, `AmbiguousTextureBinding`, lock/scope enforcement, idempotency conflict), `vfx.describe` enriched fields, `vfx.validate(checkProjectAssets=true)` (missing, BC7, Mobile budget), `vfx.listAssets`, and `vfx.package` (`validate`, `build` auth & path-jail checks, `releaseCheck`).
2. Update `src/mcp/tests/Atlantis.Mcp.Tests/VfxMcpTests.cs`:
   - Update `ExpectedVfxTools` to the exact closed 10-tool list.
   - Add end-to-end stdio MCP tests over both `--vfx-dir` (with project textures, catalog, and subdirectory `--vfx-dir <proj>/assets/vfx`) and `--vfx-session` loopback: `vfx.list_assets`, `vfx.propose` texture + Flipbook edit -> `vfx.validate(checkProjectAssets=true)` -> `vfx.preview` -> `vfx.review` -> `vfx.history(selectiveUndo)` -> `vfx.save` -> `vfx.package(validate / build / releaseCheck)` including `SaveNotAuthorized` and `InvalidPath` escape rejections.
3. Update `docs/specs/README.md` with Spec 0319 row upon approval.

## File List (Hard Ceiling)

### Docs
- `docs/specs/0319-vfx-mcp-texture-and-package-tools.md`
- `docs/plans/0319-vfx-mcp-texture-and-package-tools.md`
- `docs/adr/0353-vfx-mcp-asset-discovery-typed-string-ops-and-package-tools.md`
- `docs/specs/README.md`

### Authoring & Editor Model
- `src/csharp/Atlantis.Vfx.Authoring/VfxModuleRegistry.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringSession.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringServer.cs`
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`

### MCP Host
- `src/mcp/Atlantis.Mcp/VfxToolRegistry.cs`
- `src/mcp/Atlantis.Mcp/Program.cs`

### Tests
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `src/mcp/tests/Atlantis.Mcp.Tests/VfxMcpTests.cs`

## Verification Checklist (Mapped to Spec 0319 Requirements)

- [x] **R1 / R2 / R3 (`Atlantis.Vfx.Tests`):** Build (`-c Release -warnaserror -nr:false --artifacts-path build/csharp_extra`) & run all 4 `Atlantis.Vfx.Tests` suites (`vfx-codec-sim`, `vfx-session-guards`, `vfx-selective-undo`, `vfx-loopback-cli`) — 100% pass.
- [x] **R1–R4 (`Atlantis.Mcp` + `Atlantis.Mcp.Tests`):** Build (`-c Release -warnaserror -nr:false --artifacts-path build/csharp_extra`) & run `Atlantis.Mcp.Tests --vfx-mcp --host <Atlantis.Mcp.dll>` and `Atlantis.Mcp.Tests --repo <worktree>` (ensuring 3D/UI/Anim/VFX MCP isolation and exact 10-tool list) — 100% pass.
- [x] **R1 (`Atlantis.Editor.Tests`):** Build & run `Atlantis.Editor.Tests --repo <worktree>` — 100% pass.
- [x] **Policy & Hygiene Checks:** `cmake -DATLANTIS_SOURCE_DIR=<wt> -DAREA_DIR=<wt>/src/mcp -P cmake/check_editor_app_packages.cmake` PASS, `cmake -DATLANTIS_SOURCE_DIR=<wt> -P tests/csharp/check_csharp_rules.cmake` PASS, `STRAY_BIN_OBJ=0`, `git diff --check` clean, zero C++/shader/C ABI/NuGet changes.
