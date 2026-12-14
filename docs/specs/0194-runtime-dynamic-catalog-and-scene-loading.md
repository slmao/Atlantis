# Spec 0194 — Runtime Dynamic Catalog & Scene Loading and Asset-Only Saved Scene Builds

- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Created:** 2026-12-13
- **Related Plan(s):** [Plan 0194](../plans/0194-runtime-dynamic-catalog-and-scene-loading.md)
- **Approval:** Approved via joint design review [PR #555](https://github.com/slmao/Atlantis/pull/555) (`f36fa7ae`)
- **Related ADR(s):** [ADR 0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md) (`Accepted`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Decouple cooked scene content from engine recompilation across both `atlantis_runtime` and the Windows Editor's `Saved Scenes` workflow:

1. **Dynamic catalog & scene CLI flags (`atlantis_runtime` and `Atlantis.Editor`):** Add `--catalog <path>`, `--scene-guid <guid>`, and optional paired `--catalog-source <path>` + `--assets-root <dir>` so a single up-to-date `atlantis_runtime` binary can directly load any cooked external catalog and scene (such as `bistro-unity` or a Saved Scene catalog) without recompiling the engine or shaders. External `--catalog` runs are **read-only by default** (`AuthoringHost` disabled) and require explicit paired `--catalog-source` + `--assets-root` to enable live authoring (`Apply`, `Save`, `Recovery`) and write-gated capabilities.
2. **Asset-only `Saved Scenes` builds in Windows Editor:** Refactor `SavedSceneWorkspace`, `SavedSceneWorkspaceReuse`, `SavedSceneBuildReceipt`, and `SavedSceneBuildCleanup` so building a Saved Scene only cooks assets and assembles the catalog (`--target atlantis_asset_catalog`, skipping compiling `atlantis_runtime` and all ~410 `.spv` shaders), records a v3 catalog build receipt, and opens/switches scenes using the Editor's own existing `atlantis_runtime.exe` via the dynamic CLI flags. Legacy `-DATLANTIS_SAVED_SCENE=<name>` CMake builds remain supported.

## Motivation / Problem Statement

`Atlantis::RuntimeHost` (`BootstrapConfig`), `AssetHost`, `AuthoringHost`, and `scene_load.cpp` already accept catalog paths, scene GUIDs, and source roots at runtime, and already validate every asset dependency's GUID, type, and artifact schema version before decoding. However, the executable-private CLI (`src/runtime/cli.{h,cpp}`, `src/runtime/main.cpp`) and the Windows Editor's `Saved Scenes` workflow (`SavedSceneWorkspace.cs`) still couple scene selection to compile-time macros and per-scene engine binaries:

1. **Full engine + shader recompilation per Saved Scene.** Every Saved Scene `Build` in Windows Editor invokes `--target atlantis_runtime` inside a fresh build directory (`%LOCALAPPDATA%\AtlB\a\<hex>`), recompiling `Platform`, `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `World`, `Remote`, `Authoring`, `ImGui`, `atlantis_runtime`, and ~410 Slang `.spv` shaders just to cook one scene and assemble `asset_catalog.txt`.
2. **Stale engine binaries for external cooked content.** External cooked content workspaces (e.g., `content/bistro-unity/local/e/asset_catalog.txt`) carry their own aged `atlantis_runtime.exe`; every time the engine gains a new feature (such as Windows Deferred passes, Spec 0190 Rendering Panel, or Spec 0192 RenderDoc capture), users must rebuild C++ runtime targets into that content build directory before the newest Editor/Runtime features can run on that scene.
3. **Unnecessary disk footprint and build latency.** Each retained Saved Scene attempt duplicates `atlantis_runtime.exe`, PDB/DLL sidecars, and compiled shaders even though the running Editor already owns an up-to-date `atlantis_runtime.exe` and matching shaders.

## Goals

- Allow `atlantis_runtime` (and `Atlantis.Editor`) to load any assembled cooked `asset_catalog.txt` and `type=scene` `AssetGuid` directly from the command line (`--catalog <path>` + `--scene-guid <guid>`), or any `type=scene` `AssetGuid` from the build's default catalog (`--scene-guid <guid>` alone).
- Enforce **read-only safety by default** when loading an external `--catalog`: `AuthoringHost` is explicitly disabled (`NoAuthoring`) unless both `--catalog-source <path>` and `--assets-root <dir>` are supplied as an explicit pair; write/project flags (`--allow-scene-save-as`, `--allow-prefab-registration`, `--project-assets`) on external catalogs require that explicit pair in addition to the existing development-build trust check.
- Keep all CLI parsing, mutual-exclusion checks, catalog loading, and scene-record type verification strictly fail-fast **before** `createRuntimeApplication()` initializes any window or Vulkan device.
- Refactor Windows Editor `Saved Scenes` (`Build`, `Open`, `Open Here`, reuse receipts, and cleanup process-use checks) to build only `--target atlantis_asset_catalog` and launch/switch using the Editor's own `_options.RuntimePath` with `--catalog`, `--scene-guid`, `--catalog-source`, and `--assets-root`, preserving Spec 0160's same-window staged handoff, Spec 0125/0126's cleanup safety, and Spec 0192's `--renderdoc` / on-demand RenderDoc restart behavior.
- Preserve 100% compatibility with existing `--scene <name>` whitelisted launches, `--list-scenes`, `--benchmark` / `--gate` / `--canary` closed baselines, and legacy `-DATLANTIS_SAVED_SCENE=<name>` CMake builds.

## Non-Goals

- Runtime-mutable asset catalogs, hot-reloading external catalogs inside a live Runtime process, or introducing a derived-data cache (DDC) — catalogs remain immutable build-time snapshots ([ADR-0098](../adr/0098-asset-catalog-and-catalog-based-resolution.md)).
- Changing `atlantis.remote/1` wire protocol, `RuntimeConnection`, `RuntimeControl`, `AuthoringConnection`, `AssetConnection`, C# SDK, or MCP tool contracts.
- Modifying `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `Platform`, `World`, or `Atlantis::RuntimeHost` (`BootstrapConfig` / `RuntimeApplication`) public APIs.
- Auto-discovering `catalog-source.txt` or `assets/` by heuristic directory walking when `--catalog` is passed without `--catalog-source` + `--assets-root`.
- Allowing `--benchmark`, `--gate`, or `--canary` to run against external `--catalog` or `--scene-guid` inputs (performance baselines remain bound to whitelisted scenes per [ADR-0117](../adr/0117-benchmark-host-json-schema-and-baseline-comparison.md)–[ADR-0119](../adr/0119-benchmark-gate-protocol-and-verdict.md)).
- Injecting a prebuilt `atlantis_asset_cooker` binary into CMake Saved Scene attempts in this Spec (deferred to a follow-up if needed; building `atlantis_asset_cooker` + `atlantis_asset_catalog` already eliminates `atlantis_runtime` and all ~410 shaders while keeping CMake toolchain provenance self-contained).
- Adding a new Editor file-picker UI for arbitrary external catalogs in this Spec (external catalogs open via CLI flags; `Saved Scenes` uses the existing trusted workspace UI).

## Requirements

### Functional

#### R1 — `atlantis_runtime` Dynamic Catalog & Scene CLI (`src/runtime/`) ([ADR-0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md) D1, D2)

1. **New executable-private CLI options (`src/runtime/cli.h`, `src/runtime/cli.cpp`).**
   - `--catalog <path>`: path to an assembled cooked `asset_catalog.txt`. Must appear at most once with a non-empty value. Requires `--scene-guid <guid>`.
   - `--scene-guid <guid>`: canonical RFC 9562 non-nil `AssetGuid` (validated via `atlantis::asset_system::parseAssetGuid` inside `parseCommandLine()`). Must appear at most once. Valid either with `--catalog <path>` (resolving in that external catalog) or without `--catalog` (resolving in the build's default catalog or `--asset-build-profile` catalog).
   - `--catalog-source <path>` and `--assets-root <dir>`: optional **paired** authoring source overrides. Each must appear at most once with a non-empty value. Valid **only** when both are supplied together **and** `--catalog <path>` is also supplied.
2. **Strict mutual-exclusion rules (checked in `parseCommandLine()` before any I/O or GPU init).**
   - `--scene-guid` is mutually exclusive with `--scene`, `--benchmark`, `--gate`, `--canary`, `--help`, and `--list-scenes`.
   - `--catalog` is mutually exclusive with `--scene`, `--asset-build-profile`, `--asset-generation`, `--benchmark`, `--gate`, `--canary`, `--help`, and `--list-scenes`.
   - `--catalog` without `--scene-guid` is a CLI usage error (`PrintErrorAndExit`).
   - Either `--catalog-source` or `--assets-root` supplied alone, or supplied without `--catalog`, is a CLI usage error (`PrintErrorAndExit`).
   - Any of `--allow-scene-save-as`, `--allow-prefab-registration`, or `--project-assets` combined with `--catalog` **without** paired `--catalog-source` + `--assets-root` is a CLI usage error (`PrintErrorAndExit`).
   - Update `kUsageText` to document `--catalog`, `--scene-guid`, `--catalog-source`, and `--assets-root`.
3. **Fail-fast pre-GPU catalog & scene validation (`src/runtime/main.cpp`).**
   - When `--catalog <path>` is specified, populate `config.assetCatalogPath = *cliResult.catalogPath` (ignoring `ATLANTIS_RUNTIME_ASSET_CATALOG_PATH`).
   - When `--scene-guid <guid>` is specified, populate `config.sceneAsset = *cliResult.sceneGuid` (with `disableEnvironmentLight = false`; scenes declaring an `environment` in their scene asset use that environment from the active catalog as implemented in `RuntimeApplication`).
   - Immediately after `AssetHost` loads `config.assetCatalogSnapshot` — and strictly **before** `createRuntimeApplication(config)` creates any window or Vulkan device — verify `config.assetCatalogSnapshot->find(config.sceneAsset)` exists and has `type == CatalogAssetType::Scene`. If the catalog fails to load, violates relative-path rules ([ADR-0098](../adr/0098-asset-catalog-and-catalog-based-resolution.md) D2), lacks the requested GUID, or maps the GUID to a non-scene asset, log an explicit error and exit with `RuntimeExitReason::InitializationFailed`.
   - Existing `scene_load.cpp` dependency resolution and `isSupportedArtifactSchema` checks remain authoritative and reject unsupported artifact schemas cleanly before rendering.
4. **Authoring read-only default & paired opt-in (`src/runtime/authoring_host.{h,cpp}`, `src/runtime/main.cpp`).**
   - Add an explicit `bool enabled = true` switch to `AuthoringSources` (when `false`, `AuthoringHost::connect()` returns `nullptr` without reading any compile-time paths).
   - When `--catalog <path>` is supplied **without** `--catalog-source` + `--assets-root`:
     - Construct `AuthoringHost` with `enabled = false` (do **not** fall back to `ATLANTIS_RUNTIME_CATALOG_SOURCE_PATH`, `ATLANTIS_RUNTIME_ASSETS_SOURCE_DIR`, or `ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID`), and do **not** register `server->serveAuthoring(...)` so remote `authoring.*` requests cleanly return `NoAuthoring`.
     - World queries/commands, `AssetHost` cooked catalog queries & previews, `RuntimeControl` (camera, raycast, overlay, pause/step/capture, RenderDoc capture), and `--exec` non-authoring commands work normally.
   - When `--catalog <path>` is supplied **with** paired `--catalog-source <path>` + `--assets-root <dir>`:
     - Construct `AuthoringSources` with `enabled = true`, `cookedCatalog = *cliResult.catalogPath`, `catalogSource = *cliResult.catalogSourcePath`, `roots.assetsRoot = *cliResult.assetsRootPath`, and empty `roots.imports` (never mixing compile-time build paths or `ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID` into an external catalog session).
     - When `--project-assets` is also supplied and `runningFromSceneDevelopmentBuild(ATLANTIS_RUNTIME_DEVELOPMENT_DIR)` holds, `assets.enableProjectReads(...)` reads from `*cliResult.assetsRootPath` rather than `ATLANTIS_RUNTIME_ASSETS_SOURCE_DIR`.
     - `--allow-scene-save-as` and `--allow-prefab-registration` continue to require `runningFromSceneDevelopmentBuild(ATLANTIS_RUNTIME_DEVELOPMENT_DIR)` in addition to the paired source flags.

#### R2 — Windows Editor Dynamic CLI Forwarding & Session Propagation (`src/editor_app/`)

1. **`Atlantis.Editor` CLI & `EditorOptions` (`Program.cs`, `MainWindow.cs`).**
   - Add `--catalog <path>`, `--scene-guid <guid>`, `--catalog-source <path>`, and `--assets-root <dir>` to `Program.cs` and corresponding nullable properties (`CatalogPath`, `SceneGuid`, `CatalogSourcePath`, `AssetsRoot`) to `EditorOptions` (making `Scene` nullable when `SceneGuid` is supplied).
   - Enforce the exact same validation and mutual-exclusion rules as R1.2 (`--catalog` requires `--scene-guid`; `--scene` is mutually exclusive with `--scene-guid` and `--catalog`; `--catalog-source` and `--assets-root` must be paired and require `--catalog`; `--catalog` is mutually exclusive with `--asset-build-profile`, `--asset-generation`, `--saved-scene-checkout`, `--saved-scene-cmake`, `--attach`, `--measure-frames`, `--smoke`, `--measure-edit`, `--measure-drag`, and `--measure-overlay`; write/project flags on `--catalog` require paired `--catalog-source` + `--assets-root`).
   - Normalize supplied paths with `Path.GetFullPath(...)` before passing to `EditorOptions`.
2. **`RuntimeLaunch` & `RuntimeProcess` (`RuntimeProcess.cs`).**
   - Add nullable `CatalogPath`, `SceneGuid`, `CatalogSourcePath`, and `AssetsRoot` to `RuntimeLaunch` (making `Scene` nullable when `SceneGuid` is set).
   - When `SceneGuid` is set, emit `--scene-guid <guid>` (and `--catalog <path>`, `--catalog-source <path>`, `--assets-root <dir>` when present) instead of `--scene <name>`; otherwise emit `--scene <Scene>` as today.
   - Because `MainWindow.RenderDoc.cs` relaunches via `currentRuntime.Launch with { ParentWindow = ..., WorkDirectory = ..., EnableRenderDoc = true }`, on-demand RenderDoc restart automatically preserves external catalog / scene GUID / authoring source flags.
3. **Title & workspace label hygiene (`MainWindow.cs`).**
   - When launched with `--scene-guid` (without a named `--scene`), display a clean scene identifier (short GUID prefix initially, updated when document metadata or Saved Scene promotion supplies a logical scene name) rather than falling back to `"integrated_showcase_demo"` or an empty string.

#### R3 — Asset-Only `Saved Scenes` Build, Reuse Receipts & Cleanup Protection ([ADR-0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md) D3, D4)

1. **Asset-only build target (`SavedSceneWorkspace.cs`).**
   - Keep the existing CMake configure command (`-S <checkout> -B <attempt> -G <Generator> -A x64 -DATLANTIS_SAVED_SCENE=<name>` plus optional `-DATLANTIS_MANAGED_IMPORT_ROOT=<managed>`), preserving CMake's authoritative catalog validation, managed imports, and `SavedSceneBuildEvidence.Configured()` coverage.
   - Change the CMake build target from `--target atlantis_runtime` to `--target atlantis_asset_catalog` (`--config Debug`), reporting `"Cooking saved scene catalog (Debug)"` during the `Building` phase.
   - Replace `ResolveExecutable(attempt)` with deterministic catalog output resolution (`ResolveCatalogOutputs(attempt, input)`): verify `<attempt>/asset_catalog.txt` and `<attempt>/assets/<saved-catalog-source.txt | managed-catalog-source.txt>` are ordinary files under `attempt`, and verify the saved unit's `SceneGuid` (from `ReadSceneIdentity`) is present as a `type=scene` entry in `<attempt>/asset_catalog.txt`.
2. **Catalog-based `SavedSceneBuild` & Receipt v3 (`SavedSceneAttempts.cs`, `SavedSceneBuildReceipt.cs`).**
   - Update `SavedSceneBuild` to record `(Input, Directory, Catalog, CatalogSource, SceneGuid, Files, CatalogFingerprint, Recorded)` instead of an attempt-local `Executable` / `ExecutableFingerprint`.
   - Bump `SavedSceneReceiptStore` to `CatalogVersion = 3` (rejecting legacy v1/v2 runtime-executable receipts cleanly so users are prompted for one fast asset-only rebuild).
   - Update `SavedSceneBuildEvidence.Configuration()` target token from `"x64;Debug;atlantis_runtime"` to `"x64;Debug;atlantis_asset_catalog"` while keeping conservative checkout/toolchain evidence coverage ([ADR-0172](../adr/0172-saved-scene-build-receipts.md) D2).
   - Update `SavedSceneBuildEvidence.Outputs(attempt, catalog, catalogSource)` to verify and digest `asset_catalog.txt`, `assets/` (including the effective catalog source file), `managed_*`, and optional `bistro/` — removing all checks for `atlantis_runtime.exe`, `*.dll`, and `shaders/`.
3. **Launch `Open` and `Open Here` with the Editor's own Runtime (`SavedSceneWorkspace.cs`, `SavedSceneWorkspaceReuse.cs`, `MainWindow.cs`, `MainWindow.SceneSwitch.cs`).**
   - `SavedSceneWorkspace.Open(...)` (`ChildStart`) launches the separate `Atlantis.Editor.exe` with the parent Editor's `_options.RuntimePath` plus `--catalog <build.Catalog> --scene-guid <build.SceneGuid> --catalog-source <build.CatalogSource> --assets-root <checkout/assets>` (forwarding `--render-path`, `--project-assets`, `--allow-prefab-registration`, and `--renderdoc` when enabled).
   - `SavedSceneWorkspaceReuse.StartHere(...)` launches the staged `RuntimeProcess` with `_options.RuntimePath` plus `CatalogPath = expected.Catalog`, `SceneGuid = expected.SceneGuid`, `CatalogSourcePath = expected.CatalogSource`, `AssetsRoot = Path.Combine(checkout, "assets")`, `RenderPath`, `ProjectAssets`, `AllowPrefabRegistration`, and `EnableRenderDoc = _renderDocEnabled`, preserving Spec 0160's staged handoff, `ReviewStagedScene` source-digest proof, `VerifyStarted` check (against `CatalogFingerprint`), and window-local 2-proof retention + directory pin.
4. **Cleanup process-use protection for catalog-based child Editors (`SavedSceneCleanupWindows.cs`).**
   - Extend `VerifyEditorRuntime(...)` to inspect `--catalog` and `--catalog-source` (whenever present on a running `Atlantis.Editor` / `dotnet` process command line) in addition to `--runtime`, resolving final NTFS paths via `VerifyTargetPath(...)` and refusing cleanup if any referenced path lies under `attempt`.

#### R4 — Backward Compatibility & Migration

- Existing `atlantis_runtime` invocations (`--scene <name>`, default `integrated_showcase_demo`, `--list-scenes`, `--help`, `--asset-build-profile`, `--benchmark`, `--gate`, `--canary`, `--exec`, `--listen`, `--editor`, `--parent-window`) remain unchanged in behavior.
- Existing `-DATLANTIS_SAVED_SCENE=<name>` CMake builds continue to expose the `saved_scene` whitelist entry on `atlantis_runtime` for manual/CLI/test workflows.
- Existing v1/v2 `last-build.json` receipts on developer machines are cleanly rejected as unsupported receipt versions, prompting one fast asset-only rebuild into v3 with zero data loss or crash.

#### R5 — Documentation Alignment

Update [`AGENTS.md`](../../AGENTS.md), [`docs/architecture/module_boundaries.md`](../architecture/module_boundaries.md), and [`docs/editor/index.html`](../editor/index.html) to document dynamic `--catalog` / `--scene-guid` / `--catalog-source` / `--assets-root` launching and asset-only Saved Scene builds.

### Non-functional

- **Performance:** Zero steady-state frame-time impact; CLI parsing and catalog-entry lookup run once at startup before Vulkan initialization. Because `src/runtime/*` is modified, `atlantis_runtime --gate --applies` selects the implementation PR, and the formal Release Performance Regression Gate (`atlantis_runtime --gate`) must pass.
- **Build speed & disk savings:** Saved Scene builds skip compiling `atlantis_runtime`, all engine libraries beyond `Core`/`AssetSystem`/`asset_cooker`, and all ~410 `.spv` shaders, dramatically reducing local rebuild latency and `%LOCALAPPDATA%\AtlB` attempt directory size.
- **Portability:** Runtime CLI changes (`src/runtime/cli.{h,cpp}`, `main.cpp`, `authoring_host.{h,cpp}`) are standard C++20 and compile cleanly on Windows and Android; Saved Scenes Editor changes remain Windows-scoped (`[SupportedOSPlatform("windows")]`). Linux remains a non-target.
- **Security & write safety:** Read-only by default on external `--catalog`; catalog path traversal remains blocked by `AssetCatalog` ([ADR-0098](../adr/0098-asset-catalog-and-catalog-based-resolution.md) D2); write/project flags stay gated behind explicit paired source roots + `runningFromSceneDevelopmentBuild`; Saved Scenes cleanup retains full NTFS pin, reparse refusal, and process-use checks.

## Proposed Design

1. **Runtime CLI & Bootstrap (`src/runtime/cli.h`, `cli.cpp`, `main.cpp`, `authoring_host.{h,cpp}`):**
   - Extend `CommandLineResult` with `std::optional<std::string> catalogPath`, `std::optional<AssetGuid> sceneGuid`, `std::optional<std::string> catalogSourcePath`, and `std::optional<std::string> assetsRootPath`.
   - `parseCommandLine()` validates all pairing and mutual-exclusion constraints purely in memory without touching CMake macros or filesystem state (preserving ADR-0076 D2 and GPU-free unit testing in `tests/runtime/cli_tests.cpp`).
   - `main.cpp` sets `config.assetCatalogPath` / `config.sceneAsset` from `cliResult`, verifies the scene record in `config.assetCatalogSnapshot` before `createRuntimeApplication()`, and configures `AuthoringSources` (disabled on read-only external `--catalog`, or explicitly bound to `--catalog-source` + `--assets-root` when paired).
2. **Editor CLI & `RuntimeProcess` (`src/editor_app/Atlantis.Editor/{Program.cs,RuntimeProcess.cs,MainWindow.cs}`):**
   - Thread `CatalogPath`, `SceneGuid`, `CatalogSourcePath`, and `AssetsRoot` through `Program.cs` → `EditorOptions` → `RuntimeLaunch` → `RuntimeProcess.Start(...)`.
   - Update window title / workspace scene label handling when `SceneGuid` is active.
3. **Asset-Only `SavedSceneWorkspace` (`src/editor_app/Atlantis.Editor.Model/SavedSceneAttempts.cs`, `src/editor_app/Atlantis.Editor/{SavedSceneWorkspace.cs,SavedSceneWorkspaceReuse.cs,SavedSceneBuildReceipt.cs,SavedSceneCleanupWindows.cs,MainWindow.cs,MainWindow.SceneSwitch.cs}`):**
   - Build `--target atlantis_asset_catalog` instead of `--target atlantis_runtime`.
   - Verify catalog + effective catalog source outputs (`asset_catalog.txt` + `assets/{saved|managed}-catalog-source.txt`) and write v3 receipts.
   - Pass parent `_options.RuntimePath` + dynamic catalog/scene/authoring flags in both `Open` (`ChildStart`) and `Open Here` (`StartHere`), forwarding `_renderDocEnabled`, and protect `--catalog` / `--catalog-source` paths in `SavedSceneCleanupWindows.VerifyEditorRuntime`.

## Architectural Impact

**Yes.** This Spec widens `atlantis_runtime`'s executable-private CLI configuration boundary beyond the closed `--scene <name>` whitelist ([ADR-0076](../adr/0076-runtime-sample-scene-selection-boundary.md) D1) to accept an external cooked catalog, scene GUID, and optional paired authoring source roots, and changes the Windows Editor's `Saved Scenes` build product and launch contract ([ADR-0150](../adr/0150-local-saved-scene-build-launch.md), [ADR-0172](../adr/0172-saved-scene-build-receipts.md), [ADR-0174](../adr/0174-saved-scene-build-cleanup-ownership.md), [ADR-0202](../adr/0202-editor-owned-scene-handoff.md)) from per-attempt `atlantis_runtime.exe` builds to asset-only `atlantis_asset_catalog` builds launched with the Editor's own `atlantis_runtime.exe`. These decisions are recorded in **[ADR 0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md)** (`Proposed`; must reach `Accepted` before implementation begins). No `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `Platform`, `World`, `Atlantis::RuntimeHost`, `Connection`, or `atlantis.remote/1` boundary is altered, and no third-party dependency or NuGet package is added.

## Alternatives Considered

- **Auto-discover `catalog-source.txt` and `assets/` relative to `--catalog`:** Rejected. Guessing source roots from sibling directories risks silently editing files in an unintended checkout or copy when inspecting a packaged/external catalog. Read-only by default with explicit paired `--catalog-source` + `--assets-root` guarantees zero accidental writes.
- **Inject a prebuilt `atlantis_asset_cooker.exe` into Saved Scene CMake attempts immediately:** Deferred. Compiling `atlantis_asset_cooker` (`Core` + `AssetSystem` + `stb`/`cgltf`) already skips `atlantis_runtime`, Vulkan/RHI/Renderer/ImGui, and all ~410 `.spv` shaders while keeping `SavedSceneBuildEvidence` toolchain provenance 100% self-contained without introducing a new CMake prebuilt-tool injection option. It can be evaluated later if cooker compile time becomes a bottleneck.
- **Hot-swap the cooked catalog inside a single running `atlantis_runtime` process:** Rejected. Violates [ADR-0098](../adr/0098-asset-catalog-and-catalog-based-resolution.md) (immutable catalog snapshot) and [ADR-0202](../adr/0202-editor-owned-scene-handoff.md) (staged child Runtime handoff preserves live state if the candidate fails to load).
- **Keep compiling `atlantis_runtime` per Saved Scene and only add `--catalog` for manual external use:** Rejected. Leaving Saved Scenes compiling `atlantis_runtime` + 410 shaders leaves the largest everyday developer pain point unaddressed and duplicates binaries on disk.

## Testing & Verification Plan

1. **Runtime CLI & Authoring Unit Tests (GPU-free, `tests/runtime/cli_tests.cpp`, `tests/runtime/`):**
   - Valid combinations: `--scene-guid <guid>` alone, `--catalog <path> --scene-guid <guid>` (read-only), and `--catalog <path> --scene-guid <guid> --catalog-source <path> --assets-root <dir>` (live authoring), including combinations with `--listen`, `--parent-window`, `--render-path`, `--exec`, `--editor`, and write flags when paired.
   - Rejected combinations: `--catalog` without `--scene-guid`, malformed/nil `--scene-guid`, `--catalog` with `--scene` / `--asset-build-profile` / `--asset-generation` / `--benchmark` / `--gate` / `--canary` / `--help` / `--list-scenes`, unpaired `--catalog-source` or `--assets-root`, source flags without `--catalog`, and `--allow-scene-save-as` / `--allow-prefab-registration` / `--project-assets` on read-only `--catalog`.
   - `AuthoringHost` unit/integration check confirming `enabled == false` returns `nullptr` / `NoAuthoring` without touching compile-time paths.
2. **Live GPU Dynamic Catalog Integration Tests (Windows, Fatal VVL):**
   - Launch `atlantis_runtime` with `--catalog <external_catalog> --scene-guid <valid_scene_guid>` (read-only) → verify clean render + `assets.list` works + `authoring.document` returns `NoAuthoring` + RenderDoc/viewport camera/raycast work cleanly.
   - Launch `atlantis_runtime` with `--catalog <external_catalog> --scene-guid <valid_scene_guid> --catalog-source <source> --assets-root <assets>` → verify `AuthoringSession` opens the external scene, applies an edit, reloads cleanly, and settles without touching the build tree's default catalog.
   - Fail-fast tests: missing catalog path, non-existent scene GUID, and non-scene GUID (e.g., mesh GUID passed to `--scene-guid`) exit cleanly with `InitializationFailed` before GPU init.
3. **Editor Model, Saved Scenes, Receipt v3 & Cleanup Unit Tests (`src/editor_app/tests/Atlantis.Editor.Tests/`):**
   - `SavedSceneTests.cs` & `SavedSceneBuildCleanupTests.cs`: v3 catalog receipt write/read, rejection of legacy v1/v2 receipts, `ResolveCatalogOutputs`, `SavedSceneBuildEvidence.Outputs` over cooked catalog artifacts without `atlantis_runtime.exe`/`shaders/`, `ChildStart` arguments using parent runtime + dynamic catalog flags, and `VerifyEditorRuntime` refusing cleanup when a running Editor references an attempt via `--catalog` or `--catalog-source` (including symlink/alias resolution).
   - `SceneSwitchTests.cs`: `StartHere` using parent `_options.RuntimePath` + dynamic catalog flags, `VerifyStarted` checking `CatalogFingerprint`, and preserving `EnableRenderDoc`.
   - `Program` / `RuntimeProcess` CLI parsing & argument-generation unit tests covering all R2 flag rules.
4. **Live Windows Editor Integration & Full Verification Gates:**
   - Full `ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure` (all tests clean under Fatal VVL).
   - Native Windows Saved Scenes end-to-end verification: Build (`--target atlantis_asset_catalog` — verifying zero `atlantis_runtime.exe` or `.spv` shaders inside the attempt directory) → `Open Here` → edit/Apply/Save → reopen / external catalog launch (including verifying live external catalog launch on a separate cooked catalog such as `bistro-unity` with the newest `atlantis_runtime.exe` + `--renderdoc`).
   - Run `atlantis_runtime --gate --applies` (selects `src/runtime/*`) and execute the formal Release Performance Regression Gate (`atlantis_runtime --gate`).

## Risks & Open Questions

- **Artifact schema drift across old external catalogs:** An external cooked catalog built by an older engine commit may contain binary artifacts whose schema version is older than what the newer `atlantis_runtime` supports. `scene_load.cpp` (`isSupportedArtifactSchema`) already catches version mismatches cleanly and refuses to load with an actionable error; re-cooking `--target atlantis_asset_catalog` refreshes the artifacts in seconds.
- **External catalog with relative paths outside its directory:** Already guarded by `AssetCatalog` path validation ([ADR-0098](../adr/0098-asset-catalog-and-catalog-based-resolution.md) D2), which rejects parent-directory traversal and absolute paths inside catalog records.
- **Shader mismatches:** Eliminated by design — `atlantis_runtime` always loads shaders from its own build (`ATLANTIS_RUNTIME_*_SHADER_DIR`), never from the external catalog directory.
