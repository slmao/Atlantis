# ADR 0250: Standalone Project glTF Reimport Layout, Offline Reference Diagnostics (`atlantis.project_diagnostics/1`), and Zero-Load PE Gameplay Schema Metadata

- **Status:** Proposed
- **Date:** 2026-12-18
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0209](../specs/0209-m2b-gltf-reimport-diagnostics-and-static-schema.md)

Record one decision and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Milestone M2B ([docs/project-blueprint.md](../project-blueprint.md) §3) must decouple project glTF importing/cooking from engine CMake, preserve asset references across glTF reimports, pinpoint impacted scene nodes when a referenced asset is deleted, and let the out-of-process Editor Inspector read build-time static `atlantis.gameplay_schema/1` metadata without ever loading user `GameLogic.dll` assemblies into the Editor process ([ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2.3).

Two existing contracts shape the design:
- `atlantis_gltf_importer` resolves `gltf_import` catalog entries under `CatalogRoot::Content` as `<slug>/<filename>` relative to `--content-root` and derives every child mesh, material, texture, and scene GUID deterministically from `(rootGuid, subKey)`.
- `Atlantis.Engine.Generators` runs inside `dotnet build` with zero NuGet ([ADR 0249](0249-component-source-generator-and-deterministic-physics-boundary.md)) and Roslyn generators cannot perform arbitrary disk I/O.

## Decision

1. **Standalone Project `content/<slug>/` glTF Convention & CMake-Free Reimport (`atlantis_project import-gltf`):**
   - Standalone projects store imported glTF sources and validated companion files (`.bin`, relative textures) under `<project>/content/<slug>/` and declare one `gltf_import` entry (`root=content path=<slug>/<file.gltf>`) in `assets/asset_catalog.txt`.
   - `atlantis_project build|run|test|publish` cooks `gltf_import` entries directly via staged `atlantis_gltf_importer` + `atlantis_asset_cooker --kind=cook-manifest` with zero CMake.
   - `atlantis_project import-gltf --reimport` replaces files under `<project>/content/<slug>/` while strictly preserving the existing root `AssetGuid` in `assets/asset_catalog.txt`, guaranteeing deterministic child GUID stability across reimports.

2. **Authoritative Offline Reference Graph in `Atlantis::ProjectModel` (`atlantis.project_diagnostics/1`):**
   - Place broken-reference and deletion-impact analysis in `Atlantis::ProjectModel` (`project_diagnostics.h/.cpp`), reusing `Atlantis::AssetSystem`'s canonical `parseAssetCatalogSource`, `parseAssetCatalog`, `parseSceneSource`, and `parseMaterialSource` parsers.
   - Define `atlantis.project_diagnostics/1` as the canonical machine-readable report shared by `atlantis_project check [--impact] --json`, Phase 02 AI agents, and M2B-2 Editor App diagnostics.

3. **Zero-Load PE `AssemblyMetadata("Atlantis.GameplaySchema")` Contract:**
   - Have `Atlantis.Engine.Generators` emit `[assembly: System.Reflection.AssemblyMetadata("Atlantis.GameplaySchema", "<compact atlantis.gameplay_schema/1 JSON>")]` directly into compiled user `GameLogic.dll` assemblies at build time.
   - Read that metadata exclusively through pure-BCL `System.Reflection.PortableExecutable.PEReader` + `System.Reflection.Metadata.MetadataReader` (`GameplaySchemaReader` in `Atlantis.Engine`), ensuring zero `Assembly.Load`, zero user-code execution, zero Windows DLL file-locking, and zero NuGet dependencies.

## Consequences

### Positive

- Reuses `atlantis_gltf_importer` and `atlantis_asset_cooker --kind=cook-manifest` verbatim with zero changes to existing asset tools or binary formats.
- Guarantees zero user-code execution and zero DLL locks when reading gameplay schemas from `GameLogic.dll`, cleanly honoring ADR 0243 D2.3 and unblocking M2B-2 Editor Inspector integration.
- Provides fast, deterministic, offline broken-reference and deletion-impact reporting (`atlantis.project_diagnostics/1`) usable in CLI, CI, AI agents, and the Editor.

### Negative / Trade-offs

- Standalone projects importing glTFs gain a sibling `content/<slug>/` directory alongside `assets/`, matching `atlantis_gltf_importer`'s `CatalogRoot::Content` lookup convention.
- If a reimported glTF structurally removes or renames an existing primitive, derived child GUIDs for removed primitives disappear and must be repaired via `atlantis_project check` (surfaced explicitly as `removedGuids`).

## Alternatives Considered

- **Load `GameLogic.dll` into a collectible `AssemblyLoadContext` to invoke `ExportSchemaJson()`:** Rejected; still executes user assembly loading/JIT, risks locking DLLs during rebuilds, and violates ADR 0243 D2.3's strict static-metadata rule.
- **Duplicate scene/material parsing inside the C# Editor instead of `Atlantis::ProjectModel`:** Rejected; duplicating parser rules risks divergence from `Atlantis::AssetSystem`, whereas `atlantis.project_diagnostics/1` provides one authoritative C++ source-of-truth analyzer over `Atlantis::AssetSystem`.
