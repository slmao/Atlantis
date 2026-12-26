# Spec 0319: VFX MCP Asset Discovery, Transactional Texture/Mesh Binding & Project Packaging Tools (`vfx.list_assets`, `vfx.package` & Enriched `atlantis.vfx.authoring/1`)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0319](../plans/0319-vfx-mcp-texture-and-package-tools.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-27, joint Spec 0319 + Plan 0319 + ADR 0353 sign-off)
- **Related ADR(s):** [ADR 0353](../adr/0353-vfx-mcp-asset-discovery-typed-string-ops-and-package-tools.md) (Accepted; extends [ADR 0138](../adr/0138-agent-tool-layer-host.md), [ADR 0327](../adr/0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md), [ADR 0344](../adr/0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md), [ADR 0350](../adr/0350-vfx-runtime-texture-slot-rebinding-and-package-staging.md), [ADR 0352](../adr/0352-vfx-preview-texture-sidecar-and-incremental-cache-stamp.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Extends the mode-gated `vfx.*` MCP tier (`Atlantis.Mcp` + `atlantis.vfx.authoring/1`) from 8 to 10 closed tools so AI agents co-authoring VFX (in both standalone `--vfx-dir` and live Studio `--vfx-session` loopback modes) can discover project `.png`/`.atex` textures and catalog StaticMeshes (`vfx.list_assets`), inspect and transactionally propose texture/mesh/Flipbook/soft-fade bindings (`vfx.describe` + typed string ops in `vfx.propose` with full lock/scope/selective-undo guarantees), validate real project texture/catalog/budget constraints (`vfx.validate` + enriched `vfx.preview`), and run project-level VFX validation, isolated release-checks, and policy-gated packaging (`vfx.package`) — without adding native code, GPU dependencies, child-process spawning, or NuGet packages.

## Motivation / Problem Statement

After Specs 0310, 0316, and 0318, VFX Studio and `Atlantis.Vfx.Cli` support `.png`/`.atex` texture atlases, Flipbook animation, Soft Particles/Ribbons, project packaging (`atlantis.vfx_package/1`), and isolated release checks. However, AI agents operating through `Atlantis.Mcp` (`vfx.*`) still hit four gaps:

1. **No project texture or mesh discovery over MCP:** Agents cannot query which `.png` / `.atex` textures (dimensions, format, mip count, catalog GUID) or `type=mesh` catalog GUIDs exist in the project before authoring or auditing effects.
2. **Incomplete emitter inspection and numeric-only `vfx.propose`:** `vfx.describe` omits texture/Flipbook/soft-fade/mesh/ribbon fields (`textureAssetPath`, `textureAssetGuid`, `proceduralShape`, `flipbookCols/Rows/Fps/Blend`, `textureNearestFilter`, `softFadeMeters`, `customMeshAssetGuid`, `simulationTier`, `ribbonWidth`, `lightingInfluence`, `fogInfluence`), and `VfxEditOp` only accepts numeric `double Value`, preventing agents from proposing texture or custom-mesh bindings through the reviewed proposal queue.
3. **No project-asset validation or budget telemetry in `vfx.validate` / `vfx.preview`:** `vfx.validate` only runs schema/compiler checks (missing broken `.png`/`.atex` files, BC7 `.atex` rejections, non-divisible Flipbook atlases, and Mobile texture budgets), and `vfx.preview` omits Desktop/Mobile overdraw budgets and bound texture metadata.
4. **No MCP packaging or isolated release-check entry point:** Agents cannot invoke `VfxPackageBuilder` (`ValidateDirectory`, `BuildPackage`, `VerifyIsolatedPackage`) via MCP, nor infer `projectRoot` cleanly when `--vfx-dir` targets a subdirectory such as `<project>/assets/vfx`.

## Goals

- **G1 — Typed String Ops & Full Emitter Visibility (`atlantis.vfx.authoring/1`):** Extend `VfxEditOp` with optional `TextValue` so `vfx.propose` can transactionally bind/unbind `textureAssetPath`, `textureAssetGuid`, and `customMeshAssetGuid` with full `AiLocked` / `AiEditableFields` / `VfxScope` / `requestId` idempotency / `Review` / `Undo` / `SelectiveUndo` support; enrich `vfx.describe`, `vfx.validate`, and `vfx.preview` additively.
- **G2 — Read-Only Project Asset Discovery (`vfx.list_assets`):** Expose a closed read-only MCP tool returning project `.png`/`.atex` textures (including decoded inspection metadata and catalog `type=texture` GUIDs) and catalog `type=mesh` entries.
- **G3 — Policy-Gated Project Packaging & Release-Check (`vfx.package`):** Expose a closed MCP tool supporting read-only `validate` and `releaseCheck` actions plus `AllowAiDiskSave`-gated, `projectRoot`-jailed `build`.
- **G4 — Seamless Project Root & Catalog Resolution (`Atlantis.Mcp` + `VfxEditorWorkspaceModel`):** Infer `projectRoot` and default `assets/asset_catalog.txt` cleanly in `--vfx-dir` mode, add optional `--vfx-catalog <path>`, and forward Studio's `_loadedCatalogPath` to `VfxAuthoringServer` for `--vfx-session` loopback parity.

## Non-Goals

- **Zero native C++, RHI, Vulkan Backend, RenderGraph, Slang Shader, C ABI (`atlantis_runtime_capi`), `atlantis_runtime_host`, `.avfx` v5 binary format, `atlantis.remote/1`, `Atlantis.Engine`, or NuGet (`src/mcp/allowed_packages.txt`) changes.**
- **Zero external process spawning or GPU requirement in `Atlantis.Mcp`:** `Atlantis.Mcp` does NOT spawn `atlantis_runtime` or invoke Vulkan rendering (matching `UiToolRegistry` and `AnimToolRegistry` and preserving GPU-free deterministic MCP CI).
- **Zero changes to 3D (`ToolRegistry`), UI (`UiToolRegistry`), or Animation (`AnimToolRegistry`) MCP tool sets.**
- **No direct filesystem writes outside `projectRoot` and no bypassing of `VfxSessionPolicy` (`AllowAiDraftWrites`, `AllowAiDiskSave`, `AllowSharedTemplateWrites`, `AiLocked`).**

## Requirements

### R1 — Typed String Asset Ops, Full Emitter Metadata & Enriched Validation/Preview (`Atlantis.Vfx.Authoring`, `Atlantis.Editor.Model`)

1. **Backward-compatible `VfxEditOp` text support:**
   - Extend `VfxEditOp(string Op, string EmitterId, string Field, double Value, string? TextValue = null)` with an optional trailing `TextValue` parameter.
   - Register string field descriptors (`ValueType = "string"`) in `VfxModuleRegistry`: `textureAssetPath`, `textureAssetGuid`, and `customMeshAssetGuid`.
   - Extend `VfxAuthoringServer.ParseOps` so `"set"` ops targeting string fields accept JSON string `value`, JSON `null` (clear), or explicit `textValue`, and reject invalid non-string/non-null types cleanly (`InvalidValue`).
   - Extend `VfxAuthoringSession.Propose` / `TryApplyFieldSet` (and `ComputePayloadDigest`) to handle `textureAssetPath`, `textureAssetGuid`, and `customMeshAssetGuid`:
     - Enforce `AiLocked`, `AiEditableFields`, `VfxScope` (`allowedEmitters`, `allowedFields`), `expectedRevision`, and `requestId` idempotency (digest includes `TextValue`).
     - Validate `textureAssetPath` via `VfxPackageBuilder.IsSafeRelativePath` + `VfxTextureCodec.IsSupportedTextureFileName` (`InvalidTextureAssetPath`); validate `textureAssetGuid` and `customMeshAssetGuid` as canonical non-zero UUIDs (`InvalidTextureAssetGuid` / `InvalidMeshAssetGuid`).
     - Maintain mutual exclusivity between `textureAssetPath` and `textureAssetGuid`: setting a non-empty `textureAssetPath` clears any existing `textureAssetGuid` (recording both `VfxFieldChange` entries for lossless Undo/SelectiveUndo), and vice versa; proposing non-empty values for both on the same emitter in one proposal is rejected with `AmbiguousTextureBinding`.
     - Recorded `VfxFieldChange` entries reuse existing `OldText` / `NewText` fields so `Review`, linear `Undo`/`Redo`, and forward-revision `SelectiveUndo` work identically to Studio edits.
2. **Project root & catalog plumbing on `VfxAuthoringServer`:**
   - Extend `VfxSessionDiscovery` with optional trailing `string? CatalogPath = null` and `VfxAuthoringServer` constructor with optional trailing `string? catalogPath = null`.
   - Forward `_loadedCatalogPath` from `VfxEditorWorkspaceModel.StartLoopbackServer` when starting Studio's loopback server.
   - Add a helper resolving effective `projectRoot` (walking up from a `vfxDir` or open document path for `atlantis.project.json` or an `assets/` parent, falling back to configured `projectRoot`) and effective `catalogPath` (explicit override -> server catalog -> `<projectRoot>/assets/asset_catalog.txt`).
3. **Additive `vfx.describe` enrichment:**
   - Include on each emitter: `proceduralShape`, `textureAssetPath`, `textureAssetGuid`, `textureSlotIndex`, `textureNearestFilter`, `flipbookCols`, `flipbookRows`, `flipbookFps`, `flipbookBlend`, `softFadeMeters`, `simulationTier`, `customMeshAssetGuid`, `ribbonWidth`, `lightingInfluence`, `fogInfluence`.
   - Include at top level: `projectRoot`, `catalogPath`, and `availableTemplates` (all 11 registered templates).
4. **Additive `vfx.validate` enrichment:**
   - Accept optional `checkProjectAssets` (`bool`, default `false`) and `targetTier` (`"desktop" | "mobile"`, default `"desktop"`).
   - When `checkProjectAssets == true`, resolve every emitter's bound `textureAssetPath` / `textureAssetGuid` and `customMeshAssetGuid` against the session's `projectRoot` and `catalogPath`, running `VfxTextureCodec.TryDecodeRgba8` + Flipbook divisibility + Mobile/Desktop texture size budgets + `VfxRuntimePreviewLauncher` sidecar readiness checks, appending structured `VfxDiagnostic` errors/warnings (e.g., `UnresolvedTextureAsset`, `UnsupportedAtexDataLayout`, `FlipbookAtlasNotDivisible`, `MobileTextureBudgetExceeded`, `UnresolvedCustomMeshGuid`).
5. **Additive `vfx.preview` enrichment:**
   - Include `draftBudget` and (when candidate present) `candidateBudget` computed via `VfxBatchVerifier.EvaluateBudget`, plus `textureBindings` summarizing each emitter's bound texture path/GUID, Flipbook grid/fps/blend, and filter mode.

### R2 — Read-Only Project Asset Discovery Tool `vfx.list_assets` (`Atlantis.Vfx.Authoring`, `Atlantis.Mcp`)

1. Wire method `vfx.listAssets`, MCP tool name `vfx.list_assets` with closed schema:
   - Optional `kind`: `"all" | "texture" | "mesh"` (default `"all"`).
   - Optional `catalogPath`: path override (must resolve inside `projectRoot` when relative or match an existing catalog file without escaping when restricted; rejects invalid/missing explicit path with `InvalidPath`).
2. Returns structured JSON (`ok`, `projectRoot`, `catalogPath`, `textures[]`, `meshes[]`):
   - `textures[]`: discovered via `VfxCatalogAssetBrowser.DiscoverProjectTextures(projectRoot, resolvedCatalog)` — sorted deterministically, reporting `relativePath`, `catalogGuid`, `format`, `width`, `height`, `mipCount`, `bytes`, `valid`, `errorCode`.
   - `meshes[]`: discovered via `VfxCatalogAssetBrowser.LoadMeshes(resolvedCatalog)` — sorted deterministically, reporting `guid`, `path`.
3. Strictly read-only: succeeds regardless of `AllowAiDraftWrites` / `AllowAiDiskSave` and never mutates session state or disk.

### R3 — Project Packaging & Isolated Release-Check Tool `vfx.package` (`Atlantis.Vfx.Authoring`, `Atlantis.Mcp`)

1. Wire method `vfx.package`, MCP tool name `vfx.package` with closed schema:
   - Required `action`: `"validate" | "build" | "releaseCheck"`.
   - Optional `targetTier`: `"desktop" | "mobile"` (default `"desktop"`; rejects unknown tier with `InvalidValue`).
   - Optional `outputDir`: target directory for `action = "build"` (defaults to `.atlantis/vfx_package_mcp` relative to `projectRoot`).
   - Optional `packageDir`: cooked package directory for `action = "releaseCheck"`.
   - Optional `catalogPath` and `cookedCatalogPath`.
2. Action semantics & security boundaries:
   - **`validate` (read-only):** Calls `VfxPackageBuilder.ValidateDirectory(projectRoot, resolvedCatalog, targetTier)` and returns `ok`, `action`, `targetTier`, `projectRoot`, `totalAssets`, `passedAssets`, `failedAssets`, `errors`, `warnings`.
   - **`releaseCheck` (read-only):** If `packageDir` is supplied, jails it strictly inside `projectRoot` (rejecting path escape with `InvalidPath`) and runs `VfxPackageBuilder.VerifyIsolatedPackage(resolvedPackageDir, targetTier)`. If `packageDir` is omitted, runs directory-mode audit (`VfxPackageBuilder.ValidateDirectory`) and reports `mode: "directory"`.
   - **`build` (disk-write policy-gated):**
     - Requires `Policy.AllowAiDiskSave == true`; otherwise returns `ok: false, errorCode: "SaveNotAuthorized"` with zero filesystem changes.
     - Resolves `outputDir` relative to `projectRoot` (or accepts an absolute path strictly contained inside `projectRoot`) and rejects any path escaping `projectRoot` or targeting `projectRoot` itself with `errorCode: "InvalidPath"`.
     - Calls `VfxPackageBuilder.BuildPackage(projectRoot, resolvedOutputDir, resolvedCatalog, resolvedCookedCatalog, targetTier)` and returns `ok`, `outputDirectory`, `manifestPath`, `dependenciesManifestPath`, `dependencyDigest`, `manifest`, `dependencies`, `errors`, `warnings`.

### R4 — Closed 10-Tool `VfxToolRegistry` & `--vfx-catalog` CLI Flag (`Atlantis.Mcp`)

1. Upgrade `VfxToolRegistry` (`src/mcp/Atlantis.Mcp/VfxToolRegistry.cs`) to expose the exact closed **10-tool** `vfx.*` registry:
   - `vfx.create`, `vfx.describe`, `vfx.history`, `vfx.list_assets`, `vfx.package`, `vfx.preview`, `vfx.propose`, `vfx.review`, `vfx.save`, `vfx.validate`.
2. Update `vfx.create` tool description to list all 11 registered templates (`impact_metal`, `gpu_ember_storm`, `firework_burst`, `arcane_vortex`, `custom_mesh_barrage`, `ribbon_trail`, `debris_shatter`, `muzzle_flash`, `smoke_column`, `fire_loop`, `blank`).
3. Add optional `--vfx-catalog <path>` argument in `src/mcp/Atlantis.Mcp/Program.cs` forwarded to `LocalDirectoryVfxMcpBackend`.
4. Update `LocalDirectoryVfxMcpBackend` to resolve `projectRoot` by walking up from `vfxDir` for `atlantis.project.json` or an `assets/` parent (falling back to `vfxDir`) while still loading all `*.vfx.json` under `vfxDir`.

### Non-functional

- **Determinism & Performance:** All MCP calls remain synchronous, single-writer serialized, pure-managed, and GPU-free; zero background threads beyond the existing loopback listener.
- **Security:** `vfx.package` `build` enforces both `AllowAiDiskSave` and strict `projectRoot` containment; `vfx.propose` preserves server-side `AiLocked` / `AiEditableFields` / `VfxScope` enforcement for string fields.
- **Dependencies:** Zero new NuGet packages; `cmake/check_editor_app_packages.cmake` over `src/mcp` and `tests/csharp/check_csharp_rules.cmake` must continue passing with zero modifications to `allowed_packages.txt` or `packages.lock.json`.

## Architectural Impact

**Yes** — expands the closed `vfx.*` MCP tool registry from 8 to 10 tools (`vfx.list_assets`, `vfx.package`) and extends `atlantis.vfx.authoring/1` additively with typed string ops (`VfxEditOp.TextValue`) and catalog discovery metadata. Recorded in [ADR 0353](../adr/0353-vfx-mcp-asset-discovery-typed-string-ops-and-package-tools.md). Preserves all module boundaries (`Atlantis.Mcp` remains a pure-managed stdio host referencing `Atlantis.Vfx.Authoring`, with zero native code, zero GPU/process dependencies, and zero changes to `atlantis.remote/1` or 3D/UI/Anim MCP registries).

## Alternatives Considered

1. **Add a `vfx.render_preview` tool inside `Atlantis.Mcp` that spawns `atlantis_runtime.exe`:** Rejected because `Atlantis.Mcp` is intentionally process-spawn-free and GPU-free across UI/Anim/VFX authoring modes (and live Vulkan rendering is already served cleanly by Studio / `Atlantis.Vfx.Cli preview-vulkan` via Spec 0318).
2. **Add separate dedicated MCP tools for every texture/mesh setter (`vfx.bind_texture`, `vfx.bind_mesh`, `vfx.set_flipbook`):** Rejected because extending `VfxEditOp` with `TextValue` lets agents combine texture binding, `proceduralShape`, Flipbook parameters, and soft-fade in one atomic, reviewable, selectively-undoable `vfx.propose` transaction without inflating tool count.

## Testing & Verification Plan

1. **`Atlantis.Vfx.Tests` (`vfx-codec-sim`, `vfx-session-guards`, `vfx-selective-undo`, `vfx-loopback-cli`):** Test `VfxEditOp.TextValue` proposals (path binding, GUID binding, mutual exclusivity, lock/scope enforcement, idempotent replay conflict detection, Review, Undo/Redo, SelectiveUndo), `vfx.describe` enriched fields, `vfx.validate` with `checkProjectAssets=true` (missing file, BC7 `.atex`, `MobileTextureBudgetExceeded`), `vfx.listAssets`, and `vfx.package` (`validate`, `build` policy/jail enforcement, `releaseCheck`).
2. **`Atlantis.Mcp.Tests --vfx-mcp` (real stdio MCP client over `--vfx-dir` and `--vfx-session`):** Verify exact closed 10-tool `tools/list`, end-to-end `vfx.list_assets` on a project with `.png`/`.atex`/catalog meshes (including `RuinsAdventure`), `vfx.propose` binding a project texture + Flipbook settings -> `vfx.validate(checkProjectAssets=true)` -> `vfx.preview` budget/binding check -> `vfx.review` -> `vfx.history(selectiveUndo)` -> `vfx.save` -> `vfx.package(validate)` -> `vfx.package(build)` (blocked when `--vfx-allow-save` absent, jail-blocked on `..` escape, succeeds inside project root) -> `vfx.package(releaseCheck)`.
3. **`Atlantis.Mcp.Tests --repo` + `Atlantis.Editor.Tests --repo`:** Ensure zero regression on 3D/UI/Anim MCP tools and VFX Studio loopback server startup.
4. **Policy & Hygiene:** `check_editor_app_packages.cmake` over `src/mcp` and `src/editor_app`, `tests/csharp/check_csharp_rules.cmake`, `STRAY_BIN_OBJ=0`, `git diff --check`.

## Risks & Open Questions

- **Path containment edge cases on Windows (case-insensitive prefix matching, trailing separator, `..` traversal):** Mitigated by normalizing both `projectRoot` and target paths via `Path.GetFullPath`, appending `Path.DirectorySeparatorChar` to root prefix before `StartsWith(..., OrdinalIgnoreCase)` comparison, and rejecting exact-root targets for `vfx.package(build)`.
- **Open Question (none blocking):** Confirm whether the closed 10-tool GPU-free design (`vfx.list_assets` + `vfx.package` + enriched existing tools) matches your Milestone 2 expectations.
