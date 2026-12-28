# Plan 0347: P1-A — Three.js WebExporter, Protection-Mapped Browser Review & Fast CI Regression Profile

- **Spec:** [Spec 0347](../specs/0347-p1a-threejs-web-exporter-and-fast-ci.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-28) alongside Spec 0347 and ADR 0381, authorizing implementation through verification and review-ready PR

## Objective

Implement P1-A per [Spec 0347](../specs/0347-p1a-threejs-web-exporter-and-fast-ci.md) and [ADR 0381](../adr/0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md): pure-managed `Atlantis.WebExport.Authoring` (deterministic glTF 2.0 + `object_map.json` + `diff_overlay.json` + static Three.js review shell + closed-loop `atlantis.web_intent/1` import), additive CLI/MCP verbs, Tier 1 CTest suite (`WE-01`–`WE-08`), and a fast 6-round CI smoke profile (`--fast-ci`) for P0-C regression runs.

## Milestones / Task Breakdown

1. **M1 — `Atlantis.WebExport.Authoring` Core Exporter & Isolation Rules (`R1–R3, R7`):**
   - Create `src/csharp/Atlantis.WebExport.Authoring/` (`net10.0`, zero NuGet, zero `unsafe`/P/Invoke, referencing only `Atlantis.Gameplay` and `Atlantis.Experiment.Authoring`).
   - Implement `AssetCatalogMeshCodec` (`asset_catalog.txt` + `*.mesh.txt` v3), `GltfTransformMath` (exact YXZ Euler → canonical unit quaternion & 16-float column-major world matrix), `GltfBundleWriter` (deterministic `scene.gltf` + `scene.bin`), `ObjectMapBuilder` (`atlantis.web_object_map/1` + `atlantis.web_diff_overlay/1`), and `WebViewerEmitter` (static `viewer/index.html` + `viewer/viewer.js`).
   - Register CMake build target in `src/csharp/CMakeLists.txt`; add `Atlantis.WebExport.Authoring` exclusion to `tests/csharp/check_csharp_rules.cmake` and `ExperimentWorkspace.ForbiddenPublishedBinaries`.

2. **M2 — Closed-Loop `atlantis.web_intent/1` Importer (`R4`):**
   - Implement `WebIntentModels` + `WebIntentImporter` in `Atlantis.WebExport.Authoring`: strict JSON codec, provenance/staleness check (`baseVersion`, `baseDigest`, `sceneSha256`, `protectionSha256` → `EX_STALE_BASE_VERSION`), delegation to `ExperimentWorkspace.ProposeScenePatch` (and owner-only `ApplyHumanEdit`).

3. **M3 — Additive CLI & Opt-In MCP Surface (`R5`):**
   - Add `export-web` and `import-web-intent` commands to `src/csharp/Atlantis.Experiment.Cli/Program.cs` (referencing `Atlantis.WebExport.Authoring`).
   - Add `experiment.export_web` (with protected workspace-internal path guard) and `experiment.import_web_intent` (propose-only) to `src/mcp/Atlantis.Mcp/ExperimentToolRegistry.cs` (7 → 9 tools).

4. **M4 — Tier 1 `WE-01`–`WE-08` Suite & Fast 6-Round CI Smoke Profile (`R6`):**
   - Create `tests/csharp/Atlantis.WebExport.Tests/` implementing `WE-01`–`WE-08` and wire `csharp: webexport` (`LABELS csharp`) in `tests/csharp/CMakeLists.txt` (auto-run by Linux CI Tier 1).
   - Add `benchmarks/p0c_tidefront/tasks/ci_smoke_6_rounds.json` and `--fast-ci` / `--full-30` switch in `benchmarks/p0c_tidefront/harness/self_test.py` (leaving `official_30_rounds.json` + `.sha256` untouched).
   - Add optional Node/Three.js `GLTFLoader` parity verification helper `benchmarks/p0c_tidefront/threejs_baseline/tests/verify_gltf_export.ts` (invoked outside CMake/CI when Node is available).

5. **M5 — Verification, Docs Sync & Review-Ready PR (`R1–R7`):**
   - Run full verification checklist below, update `docs/specs/README.md` / `docs/architecture/module_boundaries.md` if needed, confirm zero unintended repo/C++ diffs, and open PR linking Spec 0347, Plan 0347, and ADR 0381.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0347-p1a-threejs-web-exporter-and-fast-ci.md`
  - `docs/plans/0347-p1a-threejs-web-exporter-and-fast-ci.md`
  - `docs/adr/0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md`
  - `src/csharp/Atlantis.WebExport.Authoring/Atlantis.WebExport.Authoring.csproj`
  - `src/csharp/Atlantis.WebExport.Authoring/WebExportModels.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/AssetCatalogMeshCodec.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/GltfTransformMath.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/GltfBundleWriter.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebExporter.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebViewerEmitter.cs`
  - `src/csharp/Atlantis.WebExport.Authoring/WebIntentImporter.cs`
  - `tests/csharp/Atlantis.WebExport.Tests/Atlantis.WebExport.Tests.csproj`
  - `tests/csharp/Atlantis.WebExport.Tests/Program.cs`
  - `benchmarks/p0c_tidefront/tasks/ci_smoke_6_rounds.json`
  - `benchmarks/p0c_tidefront/threejs_baseline/tests/verify_gltf_export.ts`
- **Modified:**
  - `docs/specs/README.md`
  - `src/csharp/CMakeLists.txt`
  - `src/csharp/Atlantis.Experiment.Authoring/ExperimentWorkspace.cs` (add `Atlantis.WebExport.Authoring.dll` to `ForbiddenPublishedBinaries` and expose read-only snapshot metadata helper if needed)
  - `src/csharp/Atlantis.Experiment.Cli/Atlantis.Experiment.Cli.csproj`
  - `src/csharp/Atlantis.Experiment.Cli/Program.cs`
  - `src/mcp/Atlantis.Mcp/Atlantis.Mcp.csproj`
  - `src/mcp/Atlantis.Mcp/ExperimentToolRegistry.cs`
  - `tests/csharp/CMakeLists.txt`
  - `tests/csharp/check_csharp_rules.cmake`
  - `tests/mcp/Atlantis.Mcp.Tests/` (update experiment tool count 7 → 9 and add `export_web` / `import_web_intent` tests)
  - `benchmarks/p0c_tidefront/harness/self_test.py`

## Sequencing & Dependencies

`M1` (core exporter + isolation) → `M2` (intent importer) → `M3` (CLI + MCP surface) → `M4` (Tier 1 tests + fast CI smoke deck) → `M5` (full verification & PR). No C++ engine or Vulkan changes precede or block any milestone.

## Verification Checklist

- [ ] Governance rules (`R1, R7`): `ctest -R "csharp: rules"` passes with `Atlantis.WebExport.Authoring` blocked from runtime/game projects and zero NuGet/`unsafe`/P/Invoke.
- [ ] Unit & integration (`R2–R5`): `ctest -R "csharp: webexport"` passes `WE-01`–`WE-08` in `< 5s` (determinism, `<= 1e-5` 16-float world-matrix parity, candidate `diff_overlay.json`, valid intent round-trip, stale `EX_STALE_BASE_VERSION`, hostile locked/ancestor/field rejections, CLI/MCP path guard & propose-only enforcement).
- [ ] Existing regressions (`R5, R7`): `ctest -R "csharp: (experiment-workspace|tidefront-oracle-headless)|mcp"` passes 100%.
- [ ] Optional Three.js parity (`R2, R3`): `node --experimental-strip-types verify_gltf_export.ts` parses exported `scene.gltf` + `scene.bin` via pinned `three@0.174.0` `GLTFLoader` with `<= 1e-5` world-matrix parity across all 16 `Tidefront` nodes.
- [ ] Fast CI benchmark profile (`R6`): `python benchmarks/p0c_tidefront/harness/self_test.py --fast-ci` passes `P0C-01`–`P0C-04` in `< 15s`; `official_30_rounds.json` SHA-256 unchanged.
- [ ] Publish closure & VVL (`R1, R7`): `WE-08` / Windows `publish-active` proves `Atlantis.WebExport.Authoring.dll` is excluded and `VVL = 0`; `atlantis_runtime --gate --applies` reports `N/A`.
- [ ] Docs hygiene: `tools/ci/linux/check_docs_hygiene.sh` passes clean.

## Rollback Plan

Revert the PR cleanly; all new functionality is additive in `Atlantis.WebExport.Authoring`, opt-in CLI/MCP verbs, and additive `ci_smoke_6_rounds.json` with zero persistent data format migration or runtime engine coupling.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: no GPU/shader/render-graph changes, so image-regression goldens are unaffected; Windows `publish-active` `VVL = 0` check confirms zero runtime/packaging regression.
