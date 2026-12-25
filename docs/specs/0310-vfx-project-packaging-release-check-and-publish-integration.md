# Spec 0310: VFX Project Packaging, Dependency Isolation, `release-check` & `atlantis_project` Publish Integration

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-25
- **Related Plan(s):** [Plan 0310](../plans/0310-vfx-project-packaging-release-check-and-publish-integration.md)
- **Approval:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Related ADR(s):** [ADR 0344](../adr/0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md) (Accepted; extends ADR 0286, ADR 0327, ADR 0331, ADR 0332, ADR 0337, ADR 0339)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Bring the VFX pipeline to full project-engineering parity with UI ([Spec 0245](0245-ui-animations-scroll-lists-incremental-build-and-publish.md) / [ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md)) and Animation V1.1 Batch 3 ([Spec 0305](0305-animation-v11-verification-tiers-and-publish.md) / [ADR 0339](../adr/0339-four-tier-animation-verification-and-project-publish-integration.md)): add deterministic `.vfx.json` → `.avfx` v5 package building with explicit StaticMesh/texture dependency manifests (`atlantis.vfx_package/1`, `atlantis.vfx_dependencies/1`), add standalone isolated-package `release-check` (`atlantis.vfx_release_check/1`) and directory `validate`/`package` subcommands to `Atlantis.Vfx.Cli`, stage `Atlantis.Vfx.Cli` into isolated `sdk/dotnet/vfx_tool/` (`sdk_manifest.json` optional `tools.vfxTool`), integrate VFX checking, incremental `.atlantis_vfx_stamp` packaging (`cooked/vfx_package`), and Windows/Android publishing (with desktop/mobile tier budgets and zero authoring-binary / `.vfx.json` leak enforcement) into `atlantis_project`, and expose directory-level release audit in `VfxEditorWorkspaceModel`.

## Motivation / Problem Statement

Today, Atlantis's VFX V1 stack has a working `.avfx` v5 binary compiler, deterministic 60 Hz CPU simulator, standalone `Atlantis.Vfx.Cli` (`compile`, `batch-verify`, `release-audit`), and redesigned VFX Studio Editor (`Spec 0304`/`0307`), **but it is not wired into `atlantis_project` or the precompiled Windows SDK**:

1. `sdk_manifest.json` stages `uiTool` and `animTool` in isolated `sdk/dotnet/*_tool/` folders, yet has no `vfxTool` entry for `Atlantis.Vfx.Cli`.
2. `atlantis_project check` validates scenes, components, UI, and animation, but silently ignores `assets/**/*.vfx.json` authoring errors, duplicate effect IDs, or broken `customMeshAssetGuid` references.
3. `atlantis_project build` / `run` / `test` do not incrementally package `cooked/vfx_package/` or record VFX build timing/cache hit telemetry in `atlantis.iteration_report/1`.
4. `atlantis_project publish` (Windows & Android) neither packages `.vfx.json` → `.avfx` v5 with explicit StaticMesh/texture dependency isolation nor runs standalone isolated-package `release-check` (`--tier desktop` on Windows, `--tier mobile` on Android) nor enforces that `Atlantis.Vfx.Authoring*`, `Atlantis.Vfx.Cli*`, and raw `*.vfx.json` authoring files never leak into published game bundles.
5. `VfxEditorWorkspaceModel` currently audits only the 7 built-in showcase templates rather than an arbitrary project VFX directory on disk.

## Goals

- Emit self-contained runtime VFX packages (`cooked/vfx_package/`) containing compiled `<safeId>.avfx` (`v5`), `vfx_package.manifest.json` (`atlantis.vfx_package/1`), and `vfx_dependencies.json` (`atlantis.vfx_dependencies/1`) recording per-effect `.avfx` SHA-256, semantic hash, resolved StaticMesh GUID dependencies, texture-slot usage, and a canonical `dependencyDigest`.
- Provide an explicit standalone `Atlantis.Vfx.Cli release-check --isolated-package <pkgDir>` (plus `--dir <projectDir>` and `validate --dir` / `package --dir --out`) that verifies manifest/digest integrity, `.avfx` v5 magic/version/tickHz/SHA-256 bit-match, cooked StaticMesh dependency presence when a cooked catalog is supplied or adjacent, target-tier (`desktop`/`mobile`) budgets, and zero leaked `*.vfx.json` / `Atlantis.Vfx.Authoring*` / `Atlantis.Vfx.Cli*` files — passing cleanly even after the source project directory is moved or deleted.
- Stage `Atlantis.Vfx.Cli` + `Atlantis.Vfx.Authoring` into isolated `sdk/dotnet/vfx_tool/` (`sdk_manifest.json` optional `tools.vfxTool`) and integrate VFX validation, `.atlantis_vfx_stamp` incremental caching, and Windows/Android `publish` isolation into `atlantis_project`.
- Extend `findForbiddenPublishedAuthoringBinary` to reject `Atlantis.Vfx.Authoring*`, `Atlantis.Vfx.Cli*`, and leaked `*.vfx.json` files in published bundles.
- Expose `RunDirectoryReleaseCheck` on Avalonia-free `VfxEditorWorkspaceModel` so the Studio Audit Cockpit can inspect real project directories without mutating open drafts.

## Non-Goals

- Zero changes to `.avfx` v5 binary format, C++ Vulkan renderer/shaders, RHI, RenderGraph, or C ABI (`v1.21`).
- Zero changes to `Atlantis.Engine` assembly dependencies (`Atlantis.Engine` never references `Atlantis.Vfx.Authoring` or `Atlantis.Vfx.Cli`).
- Zero new NuGet packages (`allowed_packages.txt` untouched).
- Zero changes to the closed 8-tool `Atlantis.Mcp` `vfx.*` tier or `atlantis.remote/1` wire protocol.
- Runtime VFX asset hot-streaming or procedural texture authoring remain out of scope for this milestone.

## Requirements

### Functional

1. **R1 — Deterministic VFX Package Builder & Dependency Manifest (`Atlantis.Vfx.Authoring`):**
   - Add `VfxPackageBuilder` producing:
     - `vfx_package.manifest.json` (`schema = "atlantis.vfx_package/1"`): `avfxVersion = 5`, `targetTier` (`desktop` | `mobile`), canonical `dependencyDigest`, and sorted `effects[]` records (`documentId`, `relativeAvfxPath`, optional `catalogGuid`, `avfxBytes`, `avfxSha256`, `semanticHash`, `emitterCount`, `peakLiveParticles`, `estimatedPeakOverdraw`, `gpuComputeEmitterCount`, `customMeshEmitterCount`, `desktopBudgetPass`, `mobileBudgetPass`, `customMeshGuids[]`, `textureSlots[]`).
     - `vfx_dependencies.json` (`schema = "atlantis.vfx_dependencies/1"`): `targetTier`, matching `dependencyDigest`, `effectCount`, `meshDependencyCount`, `textureSlotDependencyCount`, per-effect dependency records (`usesProceduralOnly`, `customMeshGuids`, `textureSlots`), deduplicated sorted `meshDependencies[]` (`guid`, `catalogPath`, optional `cookedArtifactPath`, `referencedBy[]`), and deduplicated sorted `textureSlotDependencies[]` (`slotIndex`, `referencedBy[]`).
     - Compiled `<safeId>.avfx` (`v5`) files only — never copying `*.vfx.json`, editor session files, or authoring DLLs into the package directory.
   - Discover `*.vfx.json` deterministically (`<dir>/assets/` when present, excluding `cooked/`, `build/`, `bin/`, `obj/`).
   - Reject blocking defects with structured diagnostics:
     - `NoVfxAssetsFound` when packaging an empty directory.
     - `DuplicateDocumentId` when two `.vfx.json` files declare the same `id` (or collide on `<safeId>.avfx`).
     - `UnresolvedCustomMeshGuid` when a non-zero `customMeshAssetGuid` is absent from the catalog's `mesh`/`static_mesh` entries.
     - `MissingCookedMeshDependency` when `--cooked-catalog` is supplied and a required StaticMesh GUID is absent from the cooked catalog or its cooked `.amesh` file is missing on disk.
     - `NonDeterministicSimulation` / `NonFiniteParticle` / `DesktopBudgetExceeded` / `MobileBudgetExceeded` (enforcing `mobileBudgetPass` when `targetTier == "mobile"`).
   - Expose `ValidateDirectory(...)`, `BuildPackage(...)`, and `VerifyIsolatedPackage(...)`.

2. **R2 — Standalone Isolated-Package `release-check` & `Atlantis.Vfx.Cli` Commands:**
   - `VerifyIsolatedPackage(packageDir, targetTier, cookedCatalogPath?)` emits `VfxReleaseCheckReport` (`schema = "atlantis.vfx_release_check/1"`) and works completely without the source project directory:
     - Rejects any `*.vfx.json`, `Atlantis.Vfx.Authoring*`, or `Atlantis.Vfx.Cli*` file anywhere inside `packageDir` (`ForbiddenSourceOrAuthoringLeak`).
     - Verifies `vfx_package.manifest.json` and `vfx_dependencies.json` schemas, effect-set parity, and recomputed `dependencyDigest` (`DependencyDigestMismatch` on tampering).
     - Verifies every effect's `relativeAvfxPath` is a safe relative path, exists, matches declared `avfxBytes`, has valid `AVFX` magic + `version == 5` + `tickHz == 60`, and matches `avfxSha256` bit-for-bit (`AvfxHashMismatch` / `InvalidAvfxBinary`).
     - When `cookedCatalogPath` is provided or sibling `../asset_catalog.txt` exists alongside `packageDir`, verifies every required StaticMesh GUID exists in the cooked catalog and its cooked artifact exists on disk (`MissingCookedMeshDependency`).
     - Enforces `desktopBudgetPass` always and `mobileBudgetPass` + `gpuComputeEmitterCount == 0` when `targetTier == "mobile"`.
   - Extend `src/csharp/Atlantis.Vfx.Cli/Program.cs` while keeping all existing commands backward-compatible:
     - `validate --dir <projectOrVfxDir> [--catalog <path>] [--tier desktop|mobile] [--max-tick <n>]`: project-level directory validation outputting compact JSON with `ok`, `errors[]`, `warnings[]` (single-file / `--session` `validate` continues using existing `vfx.validate` path).
     - `package --dir <projectOrVfxDir> --out <pkgDir> [--catalog <path>] [--cooked-catalog <path>] [--tier desktop|mobile] [--max-tick <n>]`: builds `cooked/vfx_package/` and outputs compact JSON with `ok`, `manifestPath`, `dependenciesManifestPath`, `dependencyDigest`, `effectCount`, `meshDependencyCount`, `errors[]`, `warnings[]`.
     - `release-check (--isolated-package <pkgDir> | --dir <projectOrVfxDir>) [--cooked-catalog <path>] [--catalog <path>] [--tier desktop|mobile] [--max-tick <n>] [--out <report.json>]`: runs isolated package or directory release check and outputs compact JSON (`atlantis.vfx_release_check/1`, exit 0 on pass, 1 on failure).

3. **R3 — `sdk.tools.vfxTool` SDK Staging & `atlantis_project` `check`/`build`/`run`/`test`/`publish` Integration:**
   - Add optional `std::optional<std::string> vfxTool;` to `SdkToolsPaths` (`sdk_manifest.h/.cpp`), parsed via `readOptionalSafePath(*tools, "vfxTool", ...)` and validated on disk in `validateSdkOnDisk`.
   - Stage `Atlantis.Vfx.Cli.dll`, `Atlantis.Vfx.Cli.runtimeconfig.json`, `Atlantis.Vfx.Cli.deps.json`, and `Atlantis.Vfx.Authoring.dll` into isolated `sdk/dotnet/vfx_tool/` in `cmake/AtlantisDistribution.cmake` & `cmake/stage_windows_sdk.cmake`, emitting `"vfxTool": "sdk/dotnet/vfx_tool/Atlantis.Vfx.Cli.dll"` in `sdk_manifest.json`.
   - Extend `IterationTimingReport` (`project_cli.h/.cpp`) additively with `double vfxMs = 0.0; bool vfxCached = false;` serialized in `atlantis.iteration_report/1`.
   - Add `computeVfxCacheStamp(sdkRoot, sdk, projectRoot)` (hashing engine version, `vfxTool`, `atlantis.project.json`, `assets/asset_catalog.txt`, and sorted `*.vfx.json` under `assets/` and `content/`) and `isVfxCacheFresh(vfxOutDir, expectedStamp)` (requiring `vfx_package.manifest.json`, `vfx_dependencies.json`, and sibling `.atlantis_vfx_stamp`).
   - Extend `findForbiddenPublishedAuthoringBinary(rootDir)` to reject `Atlantis.Vfx.Authoring*`, `Atlantis.Vfx.Cli*`, and `*.vfx.json`.
   - Integrate into `atlantis_project`:
     - `check`: when `assets/**/*.vfx.json` exist, run `vfxTool validate --dir <projectRoot>`, emit `vfxHealthy` & `vfxDiagnostics` in `--json`, report `[ERROR] vfx-diagnostics:` in text mode on failure, and fold `vfxHealthy` into `overallHealthy`.
     - `build` / `run` / `test`: when `assets/**/*.vfx.json` exist (and `!skipBuild` for `run`), incrementally build `cooked/vfx_package/` (`--tier desktop`, passing `--cooked-catalog <cookedDir>/asset_catalog.txt` when present), recording `vfxMs` / `vfxCached`.
     - `publish --target windows`: fresh-build `stagingDir/cooked/vfx_package` (`--tier desktop`, `FreshNoStamp`), run `vfxTool release-check --isolated-package <vfxPkgDir> --tier desktop --cooked-catalog <stagingDir/cooked/asset_catalog.txt>`, enforce `findForbiddenPublishedAuthoringBinary(stagingDir)`, and emit `"vfxPackage": "cooked/vfx_package/vfx_package.manifest.json"` in `package_manifest.json`.
     - `publish --target android`: identical flow into `assetsBundle/cooked/vfx_package` with **`--tier mobile`** on both `package` and `release-check --isolated-package`, enforcing mobile budgets, StaticMesh isolation, zero forbidden files, and emitting `"vfxPackage"` in Android `package_manifest.json`.

4. **R4 — Directory Release Check in `VfxEditorWorkspaceModel` (`Atlantis.Editor.Model`):**
   - Add `LastDirectoryAuditReport` and `RunDirectoryReleaseCheck(string directoryPath, string? catalogPath = null, VfxAuditTier? tierOverride = null, uint maxTick = MaxTimelineTick)` to `VfxEditorWorkspaceModel` without mutating open session drafts and keeping `Atlantis.Editor.Model` 100% Avalonia-free.
   - Add optional `string? FilePath = null` on `VfxAuditEntry` so Studio's `VfxAuditPanel` opens the audited on-disk `.vfx.json` when clicking `Edit` on a directory-audited row.

### Non-functional

- **Performance:** Incremental builds skip VFX packaging in O(file stat) when `.atlantis_vfx_stamp` matches (`vfxCached = true`).
- **Portability (Vulkan-only Phase 1):** Managed `Atlantis.Vfx.Authoring` / `Atlantis.Vfx.Cli` run on `.NET 10` with zero platform-specific P/Invokes or NuGet packages; Windows and Android `publish` targets enforce their respective `desktop` and `mobile` VFX budgets.
- **Boundary Isolation:** `Atlantis.Vfx.Authoring.dll` and `Atlantis.Vfx.Cli.dll` stay strictly inside `sdk/dotnet/vfx_tool/` and are never referenced by `Atlantis.Engine` or shipped in published game packages.

## Architectural Impact

**Yes** — introduces the `atlantis.vfx_package/1`, `atlantis.vfx_dependencies/1`, and `atlantis.vfx_release_check/1` schemas, adds optional `tools.vfxTool` to `sdk_manifest.json` (`sdk/dotnet/vfx_tool/`), and integrates VFX validation, incremental packaging, isolated release-check, and authoring/source-leak enforcement into `atlantis_project`. Recorded in [ADR 0344](../adr/0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md). Zero changes to `Atlantis.Engine` dependencies, C ABI, Vulkan renderer/shaders, `.avfx` v5 format, or NuGet packages.

## Alternatives Considered

- **Cooking `.vfx.json` solely via C++ `atlantis_asset_cooker` without a managed `vfxTool`:** Rejected because `atlantis_asset_cooker` only cooks individual catalog-declared `.vfx.json` files and does not run deterministic 60 Hz simulation verification, desktop/mobile overdraw budget audits, duplicate-ID checks, dependency-digest manifests, or isolated package verification. Keeping `vfxTool` parallel to `uiTool` (ADR 0286) and `animTool` (ADR 0339) cleanly layers project-wide authoring validation and release checks above the binary `.avfx` v5 format without bloating C++ cooker dependencies.
- **Bundling `Atlantis.Vfx.Authoring.dll` into `sdk/dotnet/` alongside `Atlantis.Engine.dll`:** Rejected because it would risk accidental references from gameplay projects or accidental inclusion during `dotnet publish`; staging in isolated `sdk/dotnet/vfx_tool/` plus enforcing `findForbiddenPublishedAuthoringBinary` matches ADR 0286 and ADR 0339.

## Testing & Verification Plan

1. **C# Package & Isolated Release-Check Tests (`tests/csharp/Atlantis.Vfx.Tests/Program.cs`):**
   - Package build over multi-asset project (including `custom_mesh_barrage` with StaticMesh catalog GUID + procedural effects) emits `vfx_package.manifest.json`, `vfx_dependencies.json`, and valid `.avfx` v5 files with zero leaked `.vfx.json`.
   - Duplicate `documentId` and missing/uncooked `customMeshAssetGuid` fail `validate`/`package` with exact error codes (`DuplicateDocumentId`, `UnresolvedCustomMeshGuid`, `MissingCookedMeshDependency`).
   - Mobile tier (`--tier mobile`) rejects `gpu_ember_storm` (`GpuCompute`) and over-budget effects while passing mobile-compliant effects.
   - Copying `cooked/vfx_package/` (plus cooked StaticMesh catalog/artifact) to an unrelated temp folder and **deleting the entire source project directory** still passes `Atlantis.Vfx.Cli release-check --isolated-package`.
   - Tampering with `.avfx` bytes (`AvfxHashMismatch`), corrupting `vfx_dependencies.json` (`DependencyDigestMismatch`), or dropping a `.vfx.json` or `Atlantis.Vfx.Authoring.dll` inside the package (`ForbiddenSourceOrAuthoringLeak`) each fails isolated `release-check`.
2. **Editor Model Tests (`src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`):**
   - `VfxEditorWorkspaceModel.RunDirectoryReleaseCheck` audits an on-disk project VFX directory across desktop/mobile tiers without mutating active session drafts or history.
3. **C++ Tool Tests (`tests/tools/project_model/project_model_tests.cpp`, `tests/tools/project_cli/project_cli_tests.cpp`):**
   - `sdk_manifest` parses and validates optional `tools.vfxTool` (both omitted and present).
   - `computeVfxCacheStamp`, `isVfxCacheFresh`, `IterationTimingReport` (`vfxMs`, `vfxCached`), and `findForbiddenPublishedAuthoringBinary` rejecting `Atlantis.Vfx.Authoring.dll`, `Atlantis.Vfx.Cli.dll`, and leaked `*.vfx.json`.
4. **Build & Policy Gates:**
   - Out-of-tree C# Release build (`-warnaserror -nr:false --artifacts-path build/csharp_extra`) for `Atlantis.Vfx.Cli`, `Atlantis.Vfx.Tests`, `Atlantis.Editor.Tests`, and `Atlantis.Editor` (`--vfx-smoke`).
   - C++ Release build & execution of `atlantis_project_model_tests`, `atlantis_project_cli_tests`, and `atlantis_project`.
   - Zero stray `bin`/`obj` directories (`STRAY_BIN_OBJ=0`) and clean `git diff --check`.

## Risks & Open Questions

- Projects that declare `type=vfx` in `assets/asset_catalog.txt` continue to cook catalog-addressed `.avfx` files via `atlantis_asset_cooker` as before, while `cooked/vfx_package/` provides the verified, self-contained package manifest, dependency digest, and isolated release-check gate. No existing catalog workflow is broken.

## Out of Scope / Future Work

- Runtime C# `VfxPackageLoader` helper in `Atlantis.Engine` (can read `cooked/vfx_package/vfx_package.manifest.json` directly in a future gameplay-integration milestone without changing the package schema).
- Dedicated sample project (`RuinsAdventure` / `VfxShowcase`) wiring published `cooked/vfx_package/` into live gameplay triggers.
