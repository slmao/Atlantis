# Spec 0209: CMake-Free glTF Import/Reimport, Broken-Reference Diagnostics, and Zero-Load Static Gameplay Schema PE Metadata (M2B-1)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-18
- **Related Plan(s):** [Plan 0209](../plans/0209-m2b-gltf-reimport-diagnostics-and-static-schema.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) (Accepted), [ADR 0244](../adr/0244-standalone-project-manifest-and-sdk-distribution-contract.md) (Accepted), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md) (Accepted), [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md) (Accepted), [ADR 0250](../adr/0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver the first **M2B (Project Content Tools)** slice (**M2B-1**) on top of completed Milestone M2A (Specs 0207 / 0208): (1) CMake-free offline `gltf_import` cooking plus `atlantis_project import-gltf [--reimport]` preserving stable root and derived child asset GUIDs across reimports; (2) an offline asset reference graph & broken-reference / deletion-impact diagnostic library in `Atlantis::ProjectModel` exposed via `atlantis_project check [--impact <guid|path>] [--json]` (`atlantis.project_diagnostics/1`); and (3) compile-time `[assembly: AssemblyMetadata("Atlantis.GameplaySchema", ...)]` emission from `Atlantis.Engine.Generators` paired with a zero-load BCL PE metadata reader (`GameplaySchemaReader`) in `Atlantis.Engine` so M2B-2's Editor Inspector can read `atlantis.gameplay_schema/1` without ever loading user DLLs.

## Motivation / Problem Statement

1. **M1 Project Cook Refuses `gltf_import`:** `atlantis_project build|run|test|publish` currently rejects `gltf_import` catalog entries (*"planned for M2B"*), forcing standalone game projects to rely on hand-authored `.mesh.txt` files or engine CMake. Meeting M2B's exit gate (*"Reimporting a ruin glTF keeps references valid"*) requires standalone, CMake-free glTF import, cooking, and stable-GUID reimport directly inside `atlantis_project`.
2. **No Offline Broken-Reference or Deletion-Impact Diagnostics:** Deleting or renaming a referenced mesh, material, texture, or glTF source file currently fails only late at cook or runtime load without enumerating every impacted scene node. Meeting M2B's exit gate (*"deleting a referenced asset pinpoints impacted nodes"*) requires a fast, deterministic, offline reference analyzer shared by CLI, AI agents, and the Editor.
3. **Static Gameplay Schema Not Yet Readable Without Loading User Code:** Spec 0208 emits `AtlantisGeneratedComponents.ExportSchemaJson()` inside `GameLogic.dll`, but calling it requires loading and executing `GameLogic.dll`. Embedding compact `atlantis.gameplay_schema/1` JSON in PE `AssemblyMetadata` at compile time and reading it via BCL `PEReader`/`MetadataReader` guarantees **zero user-code execution** and **zero user-DLL loading** in Edit mode (ADR 0243 D2.3).

## Goals

- Enable CMake-free `gltf_import` cooking across `atlantis_project build`, `run`, `test`, and `publish`, and add `atlantis_project import-gltf <file.gltf> --project <dir> [--name <slug>] [--reimport] [--json]` preserving stable root and derived child GUIDs across reimports.
- Add `Atlantis::ProjectModel` offline reference graph & broken-reference/deletion-impact analysis (`atlantis.project_diagnostics/1`) and expose `atlantis_project check [--project <dir>] [--impact <guid|path>] [--json]`.
- Emit `[assembly: AssemblyMetadata("Atlantis.GameplaySchema", ...)]` in `Atlantis.Engine.Generators` and add pure-BCL zero-load `GameplaySchemaReader` (`PEReader` + `MetadataReader`, zero NuGet, zero `Assembly.Load`) in `Atlantis.Engine`.
- Keep all native runtime, rendering, world, connection, remote, and Editor App binaries untouched in this slice (Editor App UI integration follows in Spec 0210 / M2B-2).

## Non-Goals

- Does **not** modify `Atlantis::RuntimeHost`, `atlantis_runtime.exe`, `atlantis_runtime_capi`, `RHI`, `VulkanBackend`, `Renderer`, `RenderGraph`, `World`, `Connection`, `Remote`, `Cli`, `Authoring`, `Atlantis.Gameplay`, `atlantis_gltf_importer`, `atlantis_asset_cooker`, or `Atlantis.Editor` (Editor App `--project` workflow, Inspector Gameplay Schema UI, broken-reference panel, and isolated Playtest restoration are Spec 0210 / M2B-2).
- Does **not** add skeletal skinning glTF import (M3 scope) or change glTF material/mesh binary artifact schemas.
- Does **not** add any NuGet dependency (`PackageReference` stays forbidden everywhere).

## Requirements

### Functional

- **R1 — CMake-Free `gltf_import` Cooking & `atlantis_project import-gltf [--reimport]` (`src/tools/project_cli/`):**
  - Remove the M1 `gltf_import` refusal in `buildCookPlan()`; support `CatalogRoot::Content` entries resolved under `<project>/content/<entry.path>` alongside `CatalogRoot::Assets` entries under `<project>/<assetsRoot>/<entry.path>`.
  - In `cookProjectAssets()` (`build`, `run`, `test`, `publish`), for every `gltf_import` entry:
    1. Run `<sdk>/bin/atlantis_gltf_importer.exe --input=<source> --output-dir=<cooked>/imports/<slug> --name=<slug> --content-root=<source_dir> --catalog-source=<catalogSource>`.
    2. Run `<sdk>/bin/atlantis_asset_cooker.exe --kind=cook-manifest --import-dir=<cooked>/imports/<slug> --cooked-dir=<cooked> --content-parent=<project>/content`.
    3. Include `gltf_import\tcontent\t<entry.path>` in `declarations.txt` and all emitted `.catalog.txt` fragments in `assemble-catalog`.
  - Add `atlantis_project import-gltf <source.gltf> [--project <dir>] [--name <slug>] [--reimport] [--sdk <dir>] [--json]`:
    - Validates safe `<slug>` (`isValidTemplateName`; defaults to sanitized `<source.gltf>` stem) and copies `<source.gltf>` plus companion relative files (`.bin` and image files referenced in the same source directory, rejecting path traversal) into `<project>/content/<slug>/`.
    - Initial import (without `--reimport`): rejects if `<slug>` is already declared in `assets/asset_catalog.txt`, mints one canonical RFC 9562 `AssetGuid` via `atlantis::asset_system::mintGuid()`, appends `asset: guid=<guid> type=gltf_import root=content path=<slug>/<filename>` to `assets/asset_catalog.txt` (updating `entry_count` atomically), cooks the project catalog, and reports `rootGuid` plus every derived child asset record (`guid`, `type`, `source`).
    - Reimport (`--reimport`): requires an existing `gltf_import` entry matching `<slug>/` in `assets/asset_catalog.txt`, replaces `<project>/content/<slug>/` files **without altering the root `AssetGuid`**, re-cooks the project catalog, and reports `rootGuid`, `keptGuids`, `addedGuids`, and `removedGuids` so all scene references to stable child mesh/material/scene GUIDs remain valid.
- **R2 — Offline Asset Reference Graph & Broken-Reference / Deletion-Impact Diagnostics (`src/tools/project_model/`, `src/tools/project_cli/`):**
  - Add `project_diagnostics.h` & `project_diagnostics.cpp` to `Atlantis::ProjectModel` (linking Core, AssetSystem, ShaderSystem only):
    - `analyzeProjectReferences(projectRoot, manifest, cookedCatalogPath?)` reads `assets/asset_catalog.txt`, optional cooked `asset_catalog.txt` (mapping glTF-derived child GUIDs back to their owning `gltf_import` root), every declared `.scene.txt` (`parseSceneSource` — scanning node `mesh`, `material`, camera LUT, and scene `environment` GUIDs), and every declared `.material.txt` (`parseMaterialSource` — scanning texture GUIDs).
    - Reports `missingSources` (catalog entries whose source file is missing on disk), `brokenReferences` (exact `ownerPath`, `ownerKind`, `nodeId`, `nodeGuid`, `field`, `targetGuid`, `reason` = `MissingFromCatalog` | `SourceDeleted` | `EntrySceneInvalid`), and `assetUsages` (reverse reference index).
    - `queryDeletionImpact(report, guidOrPath)` resolves a canonical `AssetGuid` or relative logical path (including a `gltf_import` root transitively through all its derived child assets) and returns every impacted scene node / material reference.
    - `serializeDiagnosticsJson(report, impactFilter?)` emits deterministic `atlantis.project_diagnostics/1` JSON.
  - Add `atlantis_project check [--project <dir>] [--impact <guid-or-path>] [--json]`:
    - Runs 100% offline with zero GPU and zero CMake; exits `0` when zero missing sources and zero broken references exist, exits `1` otherwise (pinpointing exact scene file, node ID, node GUID, field, and deleted/missing target GUID).
- **R3 — Compile-Time PE `Atlantis.GameplaySchema` Metadata & Zero-Load Reader (`Atlantis.Engine.Generators`, `Atlantis.Engine`):**
  - Update `Atlantis.Engine.Generators` (`AtlantisComponentGenerator.cs`) to emit `[assembly: global::System.Reflection.AssemblyMetadata("Atlantis.GameplaySchema", "<compact atlantis.gameplay_schema/1 JSON>")]` alongside `AtlantisGeneratedComponents.g.cs` whenever an assembly declares `[AtlantisComponent]` structs.
  - Add pure-BCL `GameplaySchemaReader` (`src/csharp/Atlantis.Engine/GameplaySchemaReader.cs`) using `System.Reflection.PortableExecutable.PEReader` and `System.Reflection.Metadata.MetadataReader` (zero NuGet, zero `Assembly.Load`, zero `unsafe`):
    - `TryReadRawSchemaFromAssemblyPe(string assemblyPath, out string? schemaJson)`
    - `ReadFromAssemblyPe(string assemblyPath)` / `Parse(string schemaJson)` -> `GameplaySchemaDocument` (`Schema`, `IReadOnlyList<ComponentLayoutDescriptor> Components`).
    - Rejects missing/malformed PE metadata or unsupported schema versions with clear `FormatException` / `InvalidDataException` without loading the target assembly into any `AssemblyLoadContext`.

### Non-functional

- **Zero user-assembly loading during schema inspection:** Verified by a C# test asserting `AppDomain.CurrentDomain.GetAssemblies()` does NOT gain the inspected target DLL after calling `GameplaySchemaReader.ReadFromAssemblyPe(dllPath)`.
- **Module boundary preservation:** `project_model` and `project_cli` include-scanning boundary tests remain 100% green; `csharp: rules` (zero NuGet, interop quarantined to `Atlantis.Engine/Native/`) remains 100% green.
- **Zero native runtime/renderer edits:** `src/runtime/`, `src/renderer/`, `src/render_graph/`, `src/rhi/`, `src/vulkan_backend/`, `src/world/`, `src/connection/`, `src/remote/`, `src/cli/`, and `src/authoring/` remain untouched.

## Proposed Design

```mermaid
flowchart TD
    GLTF["Authoring ruin.gltf + .bin"] -->|"atlantis_project import-gltf [--reimport]"| CAT["content/<slug>/ + assets/asset_catalog.txt (Stable Root GUID)"]
    CAT -->|"atlantis_project build / test (Zero CMake)"| IMP["atlantis_gltf_importer -> atlantis_asset_cooker --kind=cook-manifest"]
    IMP --> COOKED[".atlantis/cooked/asset_catalog.txt (Stable Child GUIDs)"]
    CAT --> DIAG["Atlantis::ProjectModel::analyzeProjectReferences()"]
    COOKED --> DIAG
    DIAG -->|"atlantis_project check [--impact] --json"| JSON1["atlantis.project_diagnostics/1 (Impacted Nodes)"]
    SG["Atlantis.Engine.Generators"] -->|"[assembly: AssemblyMetadata]"| DLL["GameLogic.dll (PE Metadata)"]
    DLL -->|"BCL PEReader (Zero Assembly.Load)"| JSON2["GameplaySchemaReader -> atlantis.gameplay_schema/1"]
```

## Architectural Impact

**Yes — establishes the standalone project `content/` glTF import/reimport contract, the canonical `atlantis.project_diagnostics/1` schema in `Atlantis::ProjectModel`, and the zero-load PE `AssemblyMetadata("Atlantis.GameplaySchema")` extraction contract.** Recorded in [ADR 0250](../adr/0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md).

## Alternatives Considered

- **Run CMake from `atlantis_project` to import glTFs:** Rejected; violates M1/M2B's core rule that standalone projects never depend on CMake or engine C++ source trees.
- **Load `GameLogic.dll` in an isolated `AssemblyLoadContext` to call `ExportSchemaJson()`:** Rejected per [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2.3; executing user assemblies in Edit mode risks locking DLLs on Windows, executing static constructors, and crashing the Editor, whereas BCL `PEReader`/`MetadataReader` reads static `AssemblyMetadata` bytes with zero execution and zero file lock after `Dispose()`.
- **Parse `.scene.txt` with ad hoc regex inside `project_diagnostics.cpp`:** Rejected; `Atlantis::ProjectModel` already links `Atlantis::AssetSystem`, so calling `parseSceneSource()` and `parseMaterialSource()` directly reuses the single authoritative parser.

## Testing & Verification Plan

1. **Project Model Diagnostics Tests (`tests/tools/project_model/project_model_tests.cpp`):**
   - Healthy project passes with 0 missing sources / 0 broken references.
   - Deleting a referenced mesh file on disk reports both `missingSources` and `brokenReferences` with exact scene path, `nodeId`, `nodeGuid`, `field="mesh"`, and deleted `AssetGuid`.
   - Removing a catalog entry or corrupting a material's texture GUID reports exact `brokenReferences`.
   - `queryDeletionImpact()` resolves both direct mesh GUIDs and `gltf_import` root GUIDs transitively to every referencing scene node; `serializeDiagnosticsJson()` emits valid `atlantis.project_diagnostics/1`.
   - `project_model` module boundary include scan passes 100%.
2. **Project CLI glTF & Check Tests (`tests/tools/project_cli/project_cli_tests.cpp`):**
   - Argument parsing tests for `import-gltf` (`--name`, `--reimport`, `--json`, invalid slug/missing source) and `check` (`--impact`, `--json`).
   - `buildCookPlan()` accepts `gltf_import` under `content/` and rejects missing glTF files.
   - `project_cli` module boundary include scan passes 100%.
3. **Managed Zero-Load PE Schema Tests (`ctest -L csharp`):**
   - `csharp: engine components-physics` verifies `GameplaySchemaReader.ReadFromAssemblyPe(...)` reads `[assembly: AssemblyMetadata("Atlantis.GameplaySchema", ...)]` from a built test assembly (and from a separate compiled probe DLL that is **never loaded** into `AppDomain.CurrentDomain.GetAssemblies()`!), matching `ExportSchemaJson()` component-for-component.
   - `csharp: rules` passes 100%.
4. **Relocated SDK End-to-End Proof (glTF Import -> Reimport -> Scene Reference -> Delete & Pinpoint):**
   - Copy staged `atlantis-sdk-win-x64` to temp dir -> `atlantis_project create RuinsGltfDemo` -> `atlantis_project import-gltf <ruin_v1.gltf> --name ruin_pillar --json` -> add scene node referencing imported mesh GUID -> `atlantis_project test --json` (exits `0`, `"ok":true`, Vulkan Validation Layers clean) -> modify `<ruin_v2.gltf>` -> `atlantis_project import-gltf <ruin_v2.gltf> --name ruin_pillar --reimport --json` (assert identical `rootGuid` and `keptGuids` containing the mesh GUID!) -> `atlantis_project test --json` (exits `0`, `"ok":true`, Vulkan Validation Layers clean) -> delete `content/ruin_pillar/ruin_v1.gltf` (or `meshes/room_cube.mesh.txt`) -> `atlantis_project check --json` exits `1` and pinpoints the exact impacted scene node ID & GUID!
5. **Performance Gate:** Run `git diff --name-only origin/main...HEAD | atlantis_runtime --gate --applies` (run clean Release `--gate --json` if matched).

## Risks & Open Questions

- **glTF Reimport Mesh Structural Changes:** `atlantis_gltf_importer` derives child mesh/material GUIDs deterministically from `(rootGuid, subKey)` (stable across geometry/vertex/color updates when node/mesh names or indices match). If a reimported glTF removes a mesh primitive, `import-gltf --reimport` surfaces `removedGuids` and `atlantis_project check` immediately pinpoints any scene node still referencing that removed child GUID.
- **Companion Asset Files on glTF Import:** External `.bin` buffers and relative textures alongside a `.gltf` are validated with safe relative-path checks (rejecting `..` or absolute URIs) before copying into `<project>/content/<slug>/`.

## Out of Scope / Future Work

- **Spec 0210 (M2B-2):** Editor App `--project <dir>` manifest workflow (decoupled from CMake), Inspector **Gameplay Schema** UI over `GameplaySchemaReader`, Editor broken-reference issues panel with click-to-select impacted nodes, and isolated standalone Playtest launch/stop with verified edit-state restoration.
- **M3 (`Ruins Adventure`):** glTF skeletal skinning animations, audio, HUD/menus, save/load, and full vertical-slice game.
