# Plan 0194 — Runtime Dynamic Catalog & Scene Loading and Asset-Only Saved Scene Builds

- **Spec:** [Spec 0194](../specs/0194-runtime-dynamic-catalog-and-scene-loading.md)
- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Joint Human Review:** Approved via [PR #555](https://github.com/slmao/Atlantis/pull/555) (`f36fa7ae`, J1–J5; paired with [ADR 0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0194](../specs/0194-runtime-dynamic-catalog-and-scene-loading.md) R1–R5 and [ADR 0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md) D1–D4 end-to-end: add executable-private dynamic catalog/scene CLI flags (`--catalog`, `--scene-guid`, paired `--catalog-source` + `--assets-root`) with read-only-by-default authoring safety in `atlantis_runtime`, forward them through `Atlantis.Editor` and `RuntimeProcess`, and refactor Windows Editor `Saved Scenes` builds, reuse receipts (v3), same-window handoff, and cleanup process-use checks to target `--target atlantis_asset_catalog` and run on the Editor's own `atlantis_runtime.exe`.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0194, ADR 0235, and Plan 0194 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer accepts ADR 0235 and merges the design PR.
2. **M1 — Runtime Dynamic Catalog & Scene CLI and Authoring Guard (R1, R4, ADR-0235 D1/D2).**
   - Extend `CommandLineResult` and `parseCommandLine()` in `src/runtime/cli.h` and `src/runtime/cli.cpp` with `--catalog`, `--scene-guid`, `--catalog-source`, and `--assets-root`, enforcing all pairing, GUID-format, and mutual-exclusion rules and updating `kUsageText`.
   - Add `bool enabled = true` to `AuthoringSources` in `src/runtime/authoring_host.h` / `authoring_host.cpp` so disabled external-catalog hosts never read compile-time paths and return `nullptr`.
   - Update `src/runtime/main.cpp`:
     - Populate `config.assetCatalogPath` and `config.sceneAsset` from `cliResult` when `--catalog` / `--scene-guid` are given.
     - Verify `config.assetCatalogSnapshot->find(config.sceneAsset)` exists and is `CatalogAssetType::Scene` strictly before `createRuntimeApplication(config)`.
     - Disable `AuthoringHost` and skip `server->serveAuthoring(...)` on read-only external `--catalog`; bind `AuthoringSources` and `assets.enableProjectReads(...)` exclusively to explicit `--catalog-source` + `--assets-root` (never mixing compile-time paths or `ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID`) when paired.
   - Add GPU-free CLI unit tests in `tests/runtime/cli_tests.cpp` covering every valid combination and error/mutual-exclusion case.
3. **M2 — Windows Editor CLI Forwarding & `RuntimeProcess` Propagation (R2).**
   - Extend `RuntimeLaunch` and `RuntimeProcess.Start(...)` in `src/editor_app/Atlantis.Editor/RuntimeProcess.cs` with nullable `Scene`, `CatalogPath`, `SceneGuid`, `CatalogSourcePath`, and `AssetsRoot`.
   - Extend `Program.cs` and `EditorOptions` / `MainWindow.cs` to parse, validate, normalize, and forward `--catalog`, `--scene-guid`, `--catalog-source`, and `--assets-root` (matching R1.2/R2.1 mutual-exclusion rules and displaying a clean scene title/label when `SceneGuid` is active).
   - Verify `MainWindow.RenderDoc.cs` on-demand relaunch (`currentRuntime.Launch with { ... EnableRenderDoc = true }`) preserves dynamic catalog flags unchanged.
   - Add GPU-free unit tests in `src/editor_app/tests/Atlantis.Editor.Tests/` covering Editor CLI parsing, mutual-exclusion rejections, and `RuntimeLaunch` argument generation.
4. **M3 — Asset-Only `Saved Scenes` Builds, Receipt v3 & Cleanup Protection (R3, R4, ADR-0235 D3/D4).**
   - Update `SavedSceneBuild` in `src/editor_app/Atlantis.Editor.Model/SavedSceneAttempts.cs` from `(Executable, ExecutableFingerprint)` to `(Catalog, CatalogSource, SceneGuid, CatalogFingerprint)`.
   - Refactor `SavedSceneWorkspace.cs`, `SavedSceneBuildReceipt.cs`, `SavedSceneWorkspaceReuse.cs`, `MainWindow.cs`, and `MainWindow.SceneSwitch.cs`:
     - Build `--target atlantis_asset_catalog` (`--config Debug`) instead of `--target atlantis_runtime`.
     - Replace `ResolveExecutable(attempt)` with `ResolveCatalogOutputs(attempt, input)` validating `<attempt>/asset_catalog.txt`, `<attempt>/assets/{saved|managed}-catalog-source.txt`, and `SceneGuid` presence as a `type=scene` record.
     - Bump `SavedSceneReceiptStore` to `CatalogVersion = 3` (cleanly rejecting legacy v1/v2 receipts), update `SavedSceneBuildEvidence.Configuration()` target marker to `atlantis_asset_catalog`, and update `SavedSceneBuildEvidence.Outputs(...)` to verify/digest cooked catalog outputs without `atlantis_runtime.exe`, `*.dll`, or `shaders/`.
     - Launch `Open` (`ChildStart`) and `Open Here` (`StartHere`) using the Editor's own `_options.RuntimePath` + dynamic catalog/scene/authoring flags (forwarding `RenderPath`, `ProjectAssets`, `AllowPrefabRegistration`, and `EnableRenderDoc`), updating `VerifyStarted` to check `CatalogFingerprint`.
   - Extend `SavedSceneCleanupWindows.VerifyEditorRuntime(...)` to resolve and protect `--catalog` and `--catalog-source` paths alongside `--runtime`.
   - Update and expand `SavedSceneTests.cs`, `SavedSceneBuildCleanupTests.cs`, and `SceneSwitchTests.cs` for v3 receipts, asset-only catalog verification, legacy v1/v2 rejection, and `--catalog` / `--catalog-source` cleanup protection.
5. **M4 — Live GPU & End-to-End Integration Verification (R1–R4).**
   - Add/run GPU integration tests in `tests/runtime/` verifying:
     - Read-only `--catalog` + `--scene-guid`: clean render under Fatal VVL, cooked `assets.list` query succeeds, `authoring.document` returns `NoAuthoring`.
     - Paired `--catalog` + `--scene-guid` + `--catalog-source` + `--assets-root`: live `AuthoringSession` opens, applies an edit, reloads cleanly, and settles.
     - Fail-fast pre-GPU exits for missing catalog, unknown GUID, and non-scene GUID.
   - Verify live external catalog launch on a separate cooked catalog (e.g., `bistro-unity` or an isolated cooked catalog directory) using the newest `atlantis_runtime.exe` (both read-only and paired live authoring, plus RenderDoc capture).
   - Verify Windows Editor `Saved Scenes` Build (`--target atlantis_asset_catalog`, confirming zero `atlantis_runtime.exe` or `.spv` shaders produced in the attempt directory) → `Open Here` → edit/Apply/Save → reopen / reuse receipt verification.
6. **M5 — Full Verification Gates, Documentation & Implementation PR (R5).**
   - Run C++ runtime/CLI/authoring unit & GPU tests, full `ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`, and `--menu-ui` under Fatal VVL.
   - Run `atlantis_runtime --gate --applies` (selects `src/runtime/*`) and run the formal Release Performance Regression Gate (`atlantis_runtime --gate`).
   - Update `AGENTS.md`, `docs/architecture/module_boundaries.md`, and `docs/editor/index.html`; verify `git diff --check` is clean and open the implementation PR.

## Joint Review Decisions

| Item | Recommendation |
|---|---|
| **J1 — Scope (Full decoupling: Runtime CLI + Editor Saved Scenes)** | Deliver both Part A (dynamic `--catalog`, `--scene-guid`, paired `--catalog-source` + `--assets-root` on `atlantis_runtime` and `Atlantis.Editor`) and Part B (refactor Windows Editor `Saved Scenes` to build `--target atlantis_asset_catalog` and run on the Editor's existing `atlantis_runtime.exe`), while preserving legacy `-DATLANTIS_SAVED_SCENE` CMake compatibility. |
| **J2 — Authoring & write safety on external `--catalog`** | Read-only by default (`AuthoringHost` disabled, `NoAuthoring`) when `--catalog` is passed alone; require explicit paired `--catalog-source` + `--assets-root` to enable live authoring, and require that pair plus the existing development-build check for `--allow-scene-save-as`, `--allow-prefab-registration`, and `--project-assets`. |
| **J3 — Receipt migration (`CatalogVersion = 3`) & cleanup protection (ADR 0235)** | Bump `SavedSceneReceiptStore` to v3 recording catalog/source/GUID/digest instead of an attempt-local executable (invalidating legacy v1/v2 receipts cleanly for one fast asset-only rebuild), and extend `SavedSceneCleanupWindows.VerifyEditorRuntime` to check `--catalog` and `--catalog-source` alongside `--runtime`. |
| **J4 — Benchmark/Gate & Engine boundaries** | Keep `--benchmark`, `--gate`, and `--canary` closed to compile-time whitelisted scenes; keep `cli.{h,cpp}` executable-private with zero changes to `Atlantis::RuntimeHost`, `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `Platform`, `World`, or `atlantis.remote/1`. |
| **J5 — Verification & authorization** | Accept ADR 0235, approve the Verification Checklist below (including Release `atlantis_runtime --gate`), and authorize M1–M5 implementation through a review-ready PR after design merge. |

## Files / Modules Touched (expected)

| Files | Scope |
|---|---|
| `src/runtime/cli.h`, `src/runtime/cli.cpp` | Add `--catalog`, `--scene-guid`, `--catalog-source`, `--assets-root` parsing, validation, mutual exclusions, and usage text. |
| `src/runtime/authoring_host.h`, `src/runtime/authoring_host.cpp` | Add explicit `enabled` flag on `AuthoringSources` so read-only external catalogs never touch compile-time source paths. |
| `src/runtime/main.cpp` | Wire dynamic catalog/scene selection, pre-GPU `type=scene` validation, read-only vs paired authoring host setup, and `--project-assets` root binding. |
| `tests/runtime/cli_tests.cpp`, `tests/runtime/dynamic_catalog_gpu_tests.cpp` (or existing GPU test file + `tests/runtime/CMakeLists.txt`) | GPU-free CLI matrix tests and live GPU dynamic-catalog read-only / paired-authoring / fail-fast integration tests. |
| `src/editor_app/Atlantis.Editor/Program.cs`, `RuntimeProcess.cs`, `MainWindow.cs` | Parse/validate/forward `--catalog`, `--scene-guid`, `--catalog-source`, `--assets-root` through `EditorOptions` & `RuntimeLaunch`; update window title / label for GUID-selected scenes; pass `_options.RuntimePath` & `_renderDocEnabled` to Saved Scenes open/switch. |
| `src/editor_app/Atlantis.Editor.Model/SavedSceneAttempts.cs` | Replace `Executable` / `ExecutableFingerprint` on `SavedSceneBuild` with `Catalog`, `CatalogSource`, `SceneGuid`, and `CatalogFingerprint`. |
| `src/editor_app/Atlantis.Editor/SavedSceneWorkspace.cs`, `SavedSceneWorkspaceReuse.cs`, `SavedSceneBuildReceipt.cs`, `SavedSceneCleanupWindows.cs`, `MainWindow.SceneSwitch.cs` | Target `--target atlantis_asset_catalog`, resolve/verify catalog outputs, receipt v3 (`CatalogVersion = 3`), launch `Open` & `Open Here` on parent `_options.RuntimePath` with dynamic flags, and check `--catalog`/`--catalog-source` in cleanup process-use verification. |
| `src/editor_app/tests/Atlantis.Editor.Tests/SavedSceneTests.cs`, `SavedSceneBuildCleanupTests.cs`, `SceneSwitchTests.cs` (plus CLI/launch unit test additions) | Unit and integration tests covering v3 receipts, legacy v1/v2 rejection, asset-only outputs, cleanup protection for `--catalog`/`--catalog-source`, and Editor CLI/launch forwarding. |
| `AGENTS.md`, `docs/architecture/module_boundaries.md`, `docs/editor/index.html` | M5 documentation alignment for dynamic catalog loading and asset-only Saved Scene builds. |
| `docs/specs/0194-runtime-dynamic-catalog-and-scene-loading.md`, `docs/adr/0235-runtime-dynamic-catalog-and-scene-loading.md`, `docs/plans/0194-runtime-dynamic-catalog-and-scene-loading.md`, `docs/specs/README.md` | Design docs under review (plus updating Spec 0192 merged commit record in `docs/specs/README.md`). |

## Sequencing & Dependencies

- M1 (Runtime CLI, pre-GPU catalog/scene check, and read-only vs paired `AuthoringHost`) lands first so `atlantis_runtime` exposes the complete native contract and passes GPU-free CLI tests before Editor changes depend on it.
- M2 (Editor CLI & `RuntimeProcess`) builds directly on M1's flags so both standalone CLI launches and RenderDoc restarts support external catalogs cleanly.
- M3 (Asset-only `SavedSceneWorkspace`, Receipt v3, `Open`/`Open Here`, and cleanup protection) consumes M2's `RuntimeLaunch` / `ChildStart` flags and updates all Saved Scenes unit/cleanup/switch tests.
- M4 verifies live GPU dynamic-catalog loading (read-only, paired authoring, fail-fast, and external catalog launch) plus live Windows Editor Saved Scenes asset-only Build → Open Here → Save flow.
- M5 runs all required test suites and the formal Release `--gate` performance gate, updates docs, and opens the implementation PR.

## Verification Checklist

- [ ] **Runtime CLI unit tests (GPU-free, `tests/runtime/cli_tests.cpp`):**
  - All valid and invalid flag combinations for `--catalog`, `--scene-guid`, `--catalog-source`, `--assets-root`, and write/project flags pass.
- [ ] **Live GPU dynamic-catalog tests (`tests/runtime/`):**
  - Read-only `--catalog` + `--scene-guid` renders cleanly under Fatal VVL, serves cooked `assets.list`, and returns `NoAuthoring` on `authoring.*`.
  - Paired `--catalog` + `--scene-guid` + `--catalog-source` + `--assets-root` opens, edits, applies, and reloads cleanly without touching build-tree default sources.
  - Missing catalog, missing GUID, and non-scene GUID fail fast with `InitializationFailed` before GPU initialization.
- [ ] **Editor App unit & CTest suite (`ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`):**
  - `SavedSceneTests`, `SavedSceneBuildCleanupTests`, `SceneSwitchTests`, CLI/launch forwarding tests, and all `editor_app` CTest cases pass clean under Fatal VVL.
  - Legacy v1/v2 receipt rejection and `--catalog` / `--catalog-source` cleanup process-use protection verified.
- [ ] **Live Windows Editor end-to-end verification:**
  - Saved Scenes `Build` runs `--target atlantis_asset_catalog`, produces `asset_catalog.txt` + effective catalog source with zero `atlantis_runtime.exe` or `.spv` shaders in the attempt directory, and succeeds through `Open Here` → edit/Apply/Save → reuse receipt check.
  - Launching `Atlantis.Editor.exe` with `--catalog` + `--scene-guid` against an external cooked catalog (e.g., `bistro-unity` or isolated cooked build) opens cleanly on the newest `atlantis_runtime.exe` (both read-only and paired live authoring, plus RenderDoc capture).
  - `--menu-ui` passes cleanly.
- [ ] **Image regression tests:** N/A (no shader or rendering output changes).
- [ ] **Vulkan Validation Layers clean:** Fatal VVL clean across all Debug GPU and Editor tests.
- [ ] **Performance gate:** Run `atlantis_runtime --gate --applies` (selects `src/runtime/*`) and pass the formal Release Performance Regression Gate (`atlantis_runtime --gate`).
- [ ] **Documentation & hygiene:** `AGENTS.md`, `docs/architecture/module_boundaries.md`, and `docs/editor/index.html` updated; `git diff --check` clean.

## Rollback Plan

Revert the implementation PR (including the M5 doc updates). No cooked asset format, scene source format, wire protocol, or external dependency is changed; `SavedSceneReceiptStore` returns to v1/v2 (prompting a clean Saved Scene rebuild on downgrade), making rollback completely safe.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond the Verification Checklist above.
