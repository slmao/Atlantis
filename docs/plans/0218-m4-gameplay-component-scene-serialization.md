# Plan 0218: Gameplay Component Scene Serialization & Deterministic Runtime Binding (M4-1)

- **Spec:** [Spec 0218](../specs/0218-m4-gameplay-component-scene-serialization.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0218 R1–R6 (M4-1): strict `atlantis.scene_components/1` sidecar format & validator, AOT-safe source-generated component binders, shared prepare-then-commit runtime binding in `GameHost` and `ReplayRunner`, unified CLI build/check/publish integration via a zero-NuGet managed validator, and `RuinsAdventure` Checkpoint A/B migration with no-recompile offset verification — keeping `atlantis_runtime_capi` at v1.4 with zero native engine changes.

## Milestones

1. **M1 — Format, Canonicalizer, Validator & Diagnostics (`R1`, `R2`):**
   - Add `src/csharp/Atlantis.Engine/SceneComponents.cs`: strict `atlantis.scene_components/1` parser (rejecting comments, trailing commas, duplicate keys, unknown keys, missing/extra fields, overflow, non-finite floats, invalid vectors, invalid/cross-scene GUIDs), deterministic canonical writer, `atlantis.scene_components_manifest/1` model with SHA-256 schema/content digests, structured diagnostics (`GSC001`–`GSC007`), and binder registry/preparation contracts (`SceneComponentBinderRegistry`, `ValidatedComponentFields`, `PreparedSceneComponents`).
   - Add `internal void SwapFrom(ComponentStore prepared)` (O(1), zero-allocation pool swap preserving `ComponentStore` identity) to `src/csharp/Atlantis.Engine/Components.cs`.
2. **M2 — Source Generator Binder Registry (`R3`):**
   - Extend `src/csharp/Atlantis.Engine.Generators/AtlantisComponentGenerator.cs` to emit deterministic `AtlantisGeneratedComponents.CreateBinderRegistry()` (sorted `Ordinal` by full type name, strong field decoders for all v1 persisted `ComponentFieldKind`s writing via `ComponentStore.Set<T>`, canonical schema signature digest, zero reflection).
3. **M3 — Managed Validator Tool, SDK Staging & `atlantis_project` Integration (`R2`, `R5`):**
   - Add `src/csharp/Atlantis.ComponentsCli/{Atlantis.ComponentsCli.csproj,Program.cs}` (zero-NuGet managed CLI referencing `Atlantis.Engine`: validates sidecars against PE `Atlantis.GameplaySchema` via `GameplaySchemaReader` + JSON scene-entity index passed by `atlantis_project`, supports deletion-impact queries, emits JSON diagnostics and normalized sidecars + `scene_components_manifest.json`).
   - Wire `Atlantis.ComponentsCli` into `src/csharp/CMakeLists.txt`, `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, and optional `tools.componentsTool` in `src/tools/project_model/{include/atlantis/tools/project_model/sdk_manifest.h,src/sdk_manifest.cpp}` (`schemaVersion` stays `1`).
   - Extend `src/tools/project_model/src/project_diagnostics.cpp` & `src/tools/project_cli/src/project_cli.cpp`: export per-scene entity GUID + initial transform index from parsed scenes; invoke `Atlantis.ComponentsCli` in `check` (including `--impact`), `build` (reusing up-to-date `GameLogic.dll` when only sidecar JSON changed), `run`/`test` (refreshing staged component outputs if dirty), and `publish` (atomic temp-directory stage → verify → replace, staging `cooked/scene_components_manifest.json` + normalized sidecars, cleaning removed sidecars, additive `"componentsManifest"` in `package_manifest.json`).
4. **M4 — Runtime Prepare-Then-Commit Host & Headless Parity (`R3`, `R4`):**
   - Extend `src/csharp/Atlantis.Engine/GameTypes.cs` (`GameHostOptions.ComponentBinders`, `ComponentsManifestPath`) and `src/csharp/Atlantis.Engine/GameHost.cs` to prepare initial & transitioned scene components BEFORE calling `bridge.LoadScene(target)`, committing via `ComponentStore.SwapFrom` only after native swap succeeds, and preserving prior scene/components/generation on any `Prepare` or native failure (`GSC007`, pending request consumed).
   - Extend `src/csharp/Atlantis.Engine/InputReplay.cs` (`ReplayRunner`) to reuse the exact same prepare-then-commit path and seed headless entity transforms from the scene manifest so Headless and Live share one coordinate source.
   - Update `templates/blank_csharp/src/Launcher/Program.cs` additively to discover `cooked/scene_components_manifest.json` and pass `AtlantisGeneratedComponents.CreateBinderRegistry()` when present.
5. **M5 — `RuinsAdventure` Migration, Tests (`T01`–`T15`), E2E & Docs (`R6`):**
   - Add `CheckpointConfig` in `examples/csharp/RuinsAdventure/src/GameLogic/RuinsAdventureComponents.cs`, commit `examples/csharp/RuinsAdventure/gameplay/scenes/21600000-0000-4000-8000-000000000002.components.json`, update `RuinsAdventureLevel.cs`, `RuinsAdventureModule.cs`, and `src/Launcher/Program.cs` so respawn derives strictly from `GetTransform(checkpoint).Position + config.RespawnOffset`.
   - Commit `examples/csharp/RuinsAdventure/replays/checkpoint_b_fall.atlantis-replay.jsonl` for the no-recompile `+0.25` Y-offset experiment.
   - Add automated tests covering `T01`–`T15`, generator snapshot determinism, and 1K/10K component load/bind timing report in `tests/csharp/` and `tests/tools/`.
   - Sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Engine/SceneComponents.cs` (new)
- `src/csharp/Atlantis.Engine/{Components.cs,GameTypes.cs,GameHost.cs,InputReplay.cs}` (modified)
- `src/csharp/Atlantis.Engine.Generators/AtlantisComponentGenerator.cs` (modified)
- `src/csharp/Atlantis.ComponentsCli/{Atlantis.ComponentsCli.csproj,Program.cs}` (new)
- `src/csharp/CMakeLists.txt`, `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake` (modified)
- `src/tools/project_model/{include/atlantis/tools/project_model/sdk_manifest.h,src/sdk_manifest.cpp,include/atlantis/tools/project_model/project_diagnostics.h,src/project_diagnostics.cpp}` (modified)
- `src/tools/project_cli/src/project_cli.cpp` (modified)
- `templates/blank_csharp/src/Launcher/Program.cs` (modified)
- `examples/csharp/RuinsAdventure/gameplay/scenes/21600000-0000-4000-8000-000000000002.components.json` (new)
- `examples/csharp/RuinsAdventure/replays/checkpoint_b_fall.atlantis-replay.jsonl` (new)
- `examples/csharp/RuinsAdventure/src/GameLogic/{RuinsAdventureComponents.cs,RuinsAdventureLevel.cs,RuinsAdventureModule.cs}` (modified)
- `examples/csharp/RuinsAdventure/src/Launcher/Program.cs` (modified)
- `tests/csharp/Atlantis.Engine.Tests/{Atlantis.Engine.Tests.csproj,Program.cs}`, `tests/csharp/CMakeLists.txt` (modified)
- `tests/tools/project_cli/project_cli_tests.cpp`, `tests/tools/project_model/project_model_tests.cpp` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor_app/`, `src/runtime/` (including `capi/`), `shaders/`, `examples/csharp/RuinsPrototype/`, `.github/`, or `tests/performance/baselines/`. Zero new external/NuGet dependencies.

## Verification Checklist

- [ ] `ctest -L csharp` passes 100%, covering `T01`–`T14`, generator determinism snapshot, 1K/10K component load/bind report, `live-batch-record` (`0` loop allocations), and `ruins-adventure-live` (`VVL_HITS=0`).
- [ ] `ctest -R project_cli` / `tests/tools` passes 100%, covering `T01`, `T05`, `T06`, `T13`, `T15` (including `--impact`, incremental no-recompile refresh, removed-sidecar cleanup, and atomic publish failure preservation).
- [ ] Relocated-SDK & zero-SDK E2E (`T11`–`T13`): `RuinsAdventure` `full_clear`, `save_quit` → `continue`, and B-offset `+0.25` experiment (verifying unchanged `GameLogic.dll` SHA-256) pass identically across Headless, Live Vulkan, and standalone published package (`VVL_HITS=0`), and tampered/mismatched packages fail before `OnStart` (`GSC006`).
- [ ] `atlantis_runtime --gate --applies` checked and recorded verbatim.

## Rollback & Definition of Done

Revert the implementation PR commit; sidecar files are optional for legacy projects, `sdk_manifest.json` / `package_manifest.json` additions are additive, and `atlantis_runtime_capi` v1.4 and all native engine libraries are untouched. See [definition-of-done.md](../process/definition-of-done.md).
