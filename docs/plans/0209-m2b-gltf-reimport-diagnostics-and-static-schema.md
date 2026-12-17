# Plan 0209: CMake-Free glTF Import/Reimport, Broken-Reference Diagnostics, and Zero-Load Static Gameplay Schema PE Metadata (M2B-1)

- **Spec:** [Spec 0209](../specs/0209-m2b-gltf-reimport-diagnostics-and-static-schema.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0209 R1–R3 (M2B-1): CMake-free `gltf_import` cooking and stable-GUID `atlantis_project import-gltf [--reimport]`, offline asset reference graph & deletion-impact diagnostics in `Atlantis::ProjectModel` + `atlantis_project check`, and compile-time PE `AssemblyMetadata("Atlantis.GameplaySchema")` emission + zero-load BCL `GameplaySchemaReader`.

## Milestones / Task Breakdown

1. **M1 — Zero-Load PE Gameplay Schema Metadata & Reader (R3):**
   - Update `src/csharp/Atlantis.Engine.Generators/AtlantisComponentGenerator.cs` to emit `[assembly: global::System.Reflection.AssemblyMetadata("Atlantis.GameplaySchema", "...")]` with compact canonical `atlantis.gameplay_schema/1` JSON.
   - Add `src/csharp/Atlantis.Engine/GameplaySchemaReader.cs` using BCL `PEReader` + `MetadataReader` (`TryReadRawSchemaFromAssemblyPe`, `ReadFromAssemblyPe`, `Parse`, `GameplaySchemaDocument`).
2. **M2 — Offline Asset Reference Graph & Broken-Reference Diagnostics (`Atlantis::ProjectModel`, R2):**
   - Add `src/tools/project_model/include/atlantis/tools/project_model/project_diagnostics.h` and `src/tools/project_model/src/project_diagnostics.cpp` (registering the `.cpp` in `src/tools/project_model/CMakeLists.txt`).
   - Implement `analyzeProjectReferences`, `queryDeletionImpact`, and `serializeDiagnosticsJson` (`atlantis.project_diagnostics/1`) reusing `parseAssetCatalogSource`, `parseAssetCatalog`, `parseSceneSource`, and `parseMaterialSource`.
3. **M3 — CMake-Free glTF Cooking, `import-gltf [--reimport]`, and `check` CLI (`Atlantis::ProjectCli`, R1, R2):**
   - Update `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` and `src/tools/project_cli/src/project_cli.cpp`:
     - Add `CommandKind::ImportGltf` and `CommandKind::Check` with argument parsing (`--name`, `--reimport`, `--impact`, `--json`).
     - Update `buildCookPlan()` and `cookProjectAssets()` to support `gltf_import` under `content/` via `<sdk>/bin/atlantis_gltf_importer.exe` + `atlantis_asset_cooker.exe --kind=cook-manifest`.
     - Implement `import-gltf` (minting stable GUID on initial import, copying safe companion `.bin`/image files, preserving exact root GUID on `--reimport`, reporting kept/added/removed child GUIDs).
     - Implement `check` calling `analyzeProjectReferences()` / `queryDeletionImpact()` with JSON and human-readable node-pinpointing diagnostics.
4. **M4 — Tests, Relocated glTF Reimport & Broken-Reference E2E, Gate Check, and Docs:**
   - Extend `tests/tools/project_model/project_model_tests.cpp` (missing source, broken scene/material refs, glTF transitive deletion impact, JSON output, boundary scan).
   - Extend `tests/tools/project_cli/project_cli_tests.cpp` (`import-gltf` / `check` arg parsing, `buildCookPlan` with `gltf_import`, boundary scan).
   - Extend `tests/csharp/Atlantis.Engine.Tests/Program.cs` (zero-load PE `GameplaySchemaReader` test asserting the target DLL is never loaded into `AppDomain.CurrentDomain.GetAssemblies()`).
   - Run relocated SDK E2E proof: `create` -> `import-gltf` v1 -> reference imported mesh in scene -> `test --json` (VVL clean) -> `import-gltf --reimport` v2 (identical root & child GUIDs) -> `test --json` (VVL clean) -> delete referenced asset -> `check --json` exits `1` pinpointing exact scene node ID & GUID.
   - Check `atlantis_runtime --gate --applies` (run clean Release `--gate --json` if matched) and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files / Modules Touched (expected)

- `src/csharp/Atlantis.Engine.Generators/AtlantisComponentGenerator.cs` (modified — emit `[assembly: AssemblyMetadata("Atlantis.GameplaySchema", ...)]`)
- `src/csharp/Atlantis.Engine/GameplaySchemaReader.cs` (new — zero-load BCL PE metadata reader & parser)
- `src/tools/project_model/CMakeLists.txt` (modified — add `src/project_diagnostics.cpp`)
- `src/tools/project_model/include/atlantis/tools/project_model/project_diagnostics.h` & `src/tools/project_model/src/project_diagnostics.cpp` (new — reference graph, deletion-impact, and `atlantis.project_diagnostics/1` JSON)
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` & `src/tools/project_cli/src/project_cli.cpp` (modified — CMake-free `gltf_import` cooking, `import-gltf [--reimport]`, and `check [--impact]`)
- `tests/tools/project_model/project_model_tests.cpp` (modified — broken-ref & deletion-impact tests)
- `tests/tools/project_cli/project_cli_tests.cpp` (modified — `import-gltf` / `check` & `gltf_import` cook plan tests)
- `tests/csharp/Atlantis.Engine.Tests/Program.cs` (modified — zero-load PE schema extraction test)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/runtime/`, `src/renderer/`, `src/render_graph/`, `src/rhi/`, `src/vulkan_backend/`, `src/world/`, `src/connection/`, `src/remote/`, `src/cli/`, `src/authoring/`, `src/tools/gltf_importer/`, `src/tools/asset_cooker/`, `src/csharp/Atlantis.Gameplay/`, or `src/editor_app/`.

## Sequencing & Dependencies

1. M1 (`AssemblyMetadata` + `GameplaySchemaReader`) is independent and lands cleanly with C# unit verification.
2. M2 (`project_diagnostics.*` in `Atlantis::ProjectModel`) lands before M3 so `atlantis_project check` directly consumes it.
3. M3 (`import-gltf`, `gltf_import` cooking, `check`) lands before M4's relocated SDK E2E proof.

## Verification Checklist

- [ ] `Atlantis::ProjectModel` diagnostics & boundary tests (R2): `ctest -R project_model` passes 100%, covering deleted sources, broken scene/material references, glTF transitive deletion impact, and include-scan boundaries.
- [ ] `Atlantis::ProjectCli` glTF & check tests (R1, R2): `ctest -R project_cli` passes 100%, covering `import-gltf`, `check`, `buildCookPlan` `gltf_import` support, and include-scan boundaries.
- [ ] Zero-load PE schema & C# governance tests (R3): `ctest -L csharp` passes 100%, including `csharp: rules` and zero-`Assembly.Load` `GameplaySchemaReader` verification.
- [ ] Relocated SDK E2E proof (R1, R2): Relocated `atlantis_project create` -> `import-gltf` v1 -> scene reference -> `test --json` -> `import-gltf --reimport` v2 (stable GUIDs preserved) -> `test --json` (Vulkan Validation Layers clean) -> delete referenced asset -> `check --json` exits `1` pinpointing exact impacted node ID & GUID.
- [ ] Performance gate: Run `atlantis_runtime --gate --applies` (run clean Release `--gate --json` if matched; `verdict: pass`).

## Rollback Plan

Revert the implementation PR commit; `project_diagnostics`, `import-gltf`, `check`, and `GameplaySchemaReader` are purely additive, and zero runtime/renderer/editor binaries are touched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; all listed checks must pass before opening the implementation PR.
