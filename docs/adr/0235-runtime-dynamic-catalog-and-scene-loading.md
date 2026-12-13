# ADR 0235: Runtime Dynamic Catalog & Scene Loading and Asset-Only Saved Scene Builds

- **Status:** Accepted
- **Date:** 2026-12-13
- **Deciders:** slmao
- **Acceptance:** Accepted via joint design review [PR #555](https://github.com/slmao/Atlantis/pull/555) (`f36fa7ae`)
- **Related Spec:** [Spec 0194](../specs/0194-runtime-dynamic-catalog-and-scene-loading.md) (`Approved`)
- **Related ADR(s):**
  - Extends [ADR-0076](0076-runtime-sample-scene-selection-boundary.md) D1 (`atlantis_runtime` CLI boundary; strictly preserves D2–D4)
  - Amends [ADR-0150](0150-local-saved-scene-build-launch.md), [ADR-0172](0172-saved-scene-build-receipts.md), [ADR-0174](0174-saved-scene-build-cleanup-ownership.md), and [ADR-0202](0202-editor-owned-scene-handoff.md) (Saved Scenes build product moves from per-attempt `atlantis_runtime.exe` to per-attempt cooked catalog + Editor's existing Runtime)
  - Preserves [ADR-0098](0098-asset-catalog-and-catalog-based-resolution.md) (immutable cooked catalog & relative-path containment), [ADR-0117](0117-benchmark-host-json-schema-and-baseline-comparison.md)–[ADR-0119](0119-benchmark-gate-protocol-and-verdict.md) (whitelisted benchmark/gate scenes), [ADR-0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md) (uniform client interface), [ADR-0129](0129-authoring-document-ownership.md) (explicit authoring provenance), and [ADR-0233](0233-runtime-renderdoc-capture-control-and-boundary.md) (RenderDoc capture opt-in)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

- `Atlantis::RuntimeHost` (`BootstrapConfig`), `AssetHost`, `AuthoringHost`, and `scene_load.cpp` already accept catalog paths, scene `AssetGuid`s, and authoring source roots at runtime, and validate every asset dependency's GUID, type, and artifact schema version before opening artifacts.
- However, `atlantis_runtime`'s CLI (`src/runtime/cli.{h,cpp}`, `src/runtime/main.cpp`) currently accepts only compile-time whitelisted `--scene <name>` entries ([ADR-0076](0076-runtime-sample-scene-selection-boundary.md) D1) against the build's compiled-in `ATLANTIS_RUNTIME_ASSET_CATALOG_PATH`.
- As a result, both external cooked content workspaces (such as `content/bistro-unity/local/e/asset_catalog.txt`) and the Windows Editor's `Saved Scenes` workflow ([ADR-0150](0150-local-saved-scene-build-launch.md), [ADR-0172](0172-saved-scene-build-receipts.md), [ADR-0202](0202-editor-owned-scene-handoff.md)) must compile an entire per-scene `atlantis_runtime.exe` plus ~410 `.spv` shaders just to run a cooked scene, causing multi-minute rebuilds, duplicated binaries on disk, and stale engine executables lacking newer engine/editor features.
- Widening the CLI to accept external catalogs introduces two risks if left unguarded: silently attaching `AuthoringHost` to the wrong checkout's `assets/` directory, or weakening Saved Scenes build verification and cleanup process-use protection.

## Decision

1. **Widen `atlantis_runtime`'s executable-private CLI with dynamic catalog & scene flags (extends ADR-0076 D1; preserves D2–D4).**
   - Add four executable-private flags in `src/runtime/cli.{h,cpp}`:
     - `--catalog <path>`: overrides `BootstrapConfig::assetCatalogPath` and `AssetHost`'s catalog with an assembled cooked `asset_catalog.txt`. Requires `--scene-guid <guid>`; mutually exclusive with `--scene`, `--asset-build-profile`, `--asset-generation`, `--benchmark`, `--gate`, `--canary`, `--help`, and `--list-scenes`.
     - `--scene-guid <guid>`: selects a canonical RFC 9562 non-nil `AssetGuid` directly (either from `--catalog <path>`, or from the build's default / `--asset-build-profile` catalog when `--catalog` is omitted). Mutually exclusive with `--scene`, `--benchmark`, `--gate`, `--canary`, `--help`, and `--list-scenes`.
     - `--catalog-source <path>` and `--assets-root <dir>`: optional paired authoring source roots valid **only** together and **only** with `--catalog <path>`.
   - `cli.{h,cpp}` remains executable-private outside `Atlantis::RuntimeHost` (ADR-0076 D2); `BootstrapConfig` and `RuntimeApplication` gain zero CLI awareness (ADR-0076 D3); all CLI parsing, catalog loading, and `type=scene` record verification execute strictly before `createRuntimeApplication()` creates any window or Vulkan device (ADR-0076 D4).
   - `--benchmark`, `--gate`, and `--canary` remain strictly closed to compile-time whitelisted scenes ([ADR-0117](0117-benchmark-host-json-schema-and-baseline-comparison.md)–[ADR-0119](0119-benchmark-gate-protocol-and-verdict.md)).

2. **Read-only by default on external `--catalog`, with explicit paired opt-in for authoring and writes (preserves ADR-0129).**
   - When `--catalog <path>` is passed without `--catalog-source` and `--assets-root`, `AuthoringHost` is explicitly disabled (`enabled = false`; `RemoteServer::serveAuthoring` is not registered, so `authoring.*` returns `NoAuthoring`). `atlantis_runtime` never falls back to compile-time `ATLANTIS_RUNTIME_CATALOG_SOURCE_PATH`, `ATLANTIS_RUNTIME_ASSETS_SOURCE_DIR`, or `ATLANTIS_RUNTIME_BISTRO_IMPORT_GUID` for an external catalog.
   - Passing `--allow-scene-save-as`, `--allow-prefab-registration`, or `--project-assets` with `--catalog` without paired `--catalog-source` + `--assets-root` is rejected as a CLI error.
   - When both `--catalog-source <path>` and `--assets-root <dir>` are supplied with `--catalog <path>`, `AuthoringHost` binds solely to those explicit paths (and `--project-assets` reads from `--assets-root`), while write/project capabilities remain gated by `runningFromSceneDevelopmentBuild(ATLANTIS_RUNTIME_DEVELOPMENT_DIR)`.

3. **Decouple Windows Editor `Saved Scenes` builds from engine compilation (amends ADR-0150, ADR-0172, ADR-0202).**
   - `SavedSceneWorkspace.BuildAsync` keeps CMake's authoritative `-DATLANTIS_SAVED_SCENE=<name>` (and optional `-DATLANTIS_MANAGED_IMPORT_ROOT`) configure step, but builds only `--target atlantis_asset_catalog` (`--config Debug`), producing `<attempt>/asset_catalog.txt`, `<attempt>/assets/{saved|managed}-catalog-source.txt`, and cooked asset artifacts — skipping `atlantis_runtime` and all ~410 `.spv` shaders.
   - Bump `SavedSceneReceiptStore` to `CatalogVersion = 3`: `SavedSceneBuild` records `(Catalog, CatalogSource, SceneGuid, CatalogFingerprint)` instead of an attempt-local `Executable` / `ExecutableFingerprint`, and `SavedSceneBuildEvidence.Outputs` digests `asset_catalog.txt`, `assets/`, `managed_*`, and optional `bistro/` (dropping `atlantis_runtime.exe`, `*.dll`, and `shaders/`). Legacy v1/v2 receipts fail version verification cleanly and prompt a single fast asset-only rebuild.
   - Both `Open` (separate Editor window) and `Open Here` (same-window staged Runtime handoff) launch the Editor's own existing `_options.RuntimePath` with `--catalog`, `--scene-guid`, `--catalog-source`, and `--assets-root` (preserving `--render-path`, `--project-assets`, `--allow-prefab-registration`, and `--renderdoc` / `EnableRenderDoc`), while retaining Spec 0160's staged verification, source-digest proof, 2-proof window cache, and directory pin.

4. **Extend cleanup process-use protection to catalog arguments (amends ADR-0174 / preserves ADR-0175).**
   - Because child `Open` Editors now execute the parent's `atlantis_runtime.exe` while consuming cooked files from `<attempt>`, `SavedSceneCleanupWindows.VerifyEditorRuntime` inspects `--catalog` and `--catalog-source` (whenever present on a running `Atlantis.Editor` or `dotnet` command line) in addition to `--runtime`, resolving final NTFS paths and refusing cleanup if any referenced path resides under `attempt`.

## Consequences

### Positive

- A single up-to-date `atlantis_runtime` binary can immediately open any external cooked catalog/scene (such as `bistro-unity` or any Saved Scene) with the latest Renderer, shaders, Remote protocol, and RenderDoc bridge — zero engine recompilation required.
- Saved Scene builds drop compilation of `atlantis_runtime`, Vulkan/RHI/Renderer/ImGui, and ~410 `.spv` shaders, dramatically cutting build times and `%LOCALAPPDATA%\AtlB` disk usage.
- External catalogs are guaranteed read-only unless source roots are explicitly paired, eliminating accidental writes to the wrong checkout.
- Zero changes to `Atlantis::RuntimeHost`, `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `Platform`, `World`, `Connection`, or `atlantis.remote/1`; zero new third-party dependencies or NuGet packages.

### Negative / Trade-offs

- Existing v1/v2 Saved Scene build receipts on developer machines are invalidated once on upgrade and require one fast asset-only rebuild to generate a v3 catalog receipt.
- `atlantis_runtime` and `Atlantis.Editor` gain four CLI flags and corresponding pairing/mutual-exclusion validation logic that must stay synchronized across C++ and C#.
- External catalogs cooked by significantly older commits whose binary artifact schema version is no longer supported will fail fast at scene load and require re-cooking with `atlantis_asset_cooker`.

## Alternatives Considered

- **Auto-discovering `catalog-source.txt` / `assets/` from `--catalog`:** Rejected because path heuristics can accidentally attach write-capable authoring to an unintended source tree.
- **Keeping `--target atlantis_runtime` in `SavedSceneWorkspace`:** Rejected because it leaves multi-minute shader + engine recompilation and stale per-attempt executables in the primary Editor workflow.
- **Hot-swapping catalogs inside a live `atlantis_runtime` process:** Rejected because immutable catalogs ([ADR-0098](0098-asset-catalog-and-catalog-based-resolution.md)) and staged child-process handoff ([ADR-0202](0202-editor-owned-scene-handoff.md)) keep failure isolation and state invariants clean without introducing runtime catalog unloading/reloading across GPU caches.
- **Prebuilt `atlantis_asset_cooker` injection via CMake flag:** Deferred as a potential follow-up; compiling `atlantis_asset_cooker` alone is already lightweight and preserves ADR-0172's self-contained toolchain evidence without altering CMake target graphs.
