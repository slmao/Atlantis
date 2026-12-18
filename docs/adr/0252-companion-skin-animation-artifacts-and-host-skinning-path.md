# ADR 0252: Companion `.askin`/`.aanim` Artifacts and Host-Coherent 60-Byte Per-Instance Skinning

- **Status:** Proposed
- **Date:** 2026-12-18
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0211](../specs/0211-m3-gltf-skeletal-skinning-and-animation.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

[Spec 0211](../specs/0211-m3-gltf-skeletal-skinning-and-animation.md) adds glTF 2.0 skeletal skinning and scene-node animations for M3 (`Ruins Adventure`). Atlantis currently has 40+ Forward, Deferred, Shadow, Planar Reflection, and Selection Slang shaders reading one shared 60-byte vertex format from host-coherent `rhi::Buffer` (`BufferPurpose::Vertex`), while `RHI` has no compute pipeline or SSBO abstraction yet and `asset_catalog.txt` is locked across C++, C# SDK, Editor, and MCP.

## Decision

1. **Companion `.askin` / `.aanim` Binary Artifacts Beside `.amesh`:** Store skin joints, inverse bind matrices, and per-vertex 4-joint influences in `<base>.askin` (v1, `"ASKN"`) and animation clips in `<base>.aanim` (v1, `"AANM"`), authored by `Atlantis::AssetSystem` (Core-only) and emitted alongside `.amesh` by `atlantis_gltf_importer`. `.amesh` v4/v5 and `asset_catalog.txt` schemas remain byte-identical; `atlantis_project build/publish` ships companion files automatically.
2. **Per-Instance Host-Coherent 60-Byte Skinning in `RuntimeHost`:** Evaluate linear-blend skinning deterministically on CPU into lazy per-instance `renderer::Mesh` vertex buffers (`mappedData()`), reusing existing `renderer::createMesh()` and all 40+ existing shaders unmodified. Static meshes incur zero extra memory or frame cost. Future GPU compute skinning remains a drop-in internal upgrade behind the same `.askin`/`.aanim` and C ABI contracts.
3. **Additive Pure-C11 `atlantis_runtime_capi` v1.2:** Expose clip discovery, play/stop/cross-fade, deterministic `step_animations(dt)`, and state queries through `struct_size`-guarded C11 APIs (minor version `2`), wrapped in `Atlantis.Engine` `IGameContext.Animations` (`IAnimationView` + zero-GPU `HeadlessAnimationView`).

## Consequences

- **Positive:** Zero shader permutation explosion; skinned characters automatically cast directional/local shadows and render cleanly through Deferred PBR, IBL, Normal Maps, SSAO/SSGI/TAA, Planar Reflections, and Selection Outlines; zero risk to Bistro static-mesh performance; 100% deterministic CPU evaluation across replays.
- **Trade-offs:** Per-instance CPU skinning scales to Phase 01 character counts (tens of characters / ~50k skinned vertices `< 1 ms`); dense skinned crowds (hundreds of characters in future phases) will warrant a dedicated RHI compute-skinning Spec/ADR later.

## Alternatives Considered

- **Vertex-shader skinning across all existing Slang shaders:** Rejected — doubles SPIR-V variants across Forward/Deferred/Shadow/Reflection passes and widens vertex/descriptor layouts everywhere.
- **New `CatalogAssetType` entries in `asset_catalog.txt`:** Rejected — forces cross-module schema churn in C# SDK, Editor, MCP, Cooker, and conformance vectors for Phase 01.
- **Introduce RHI compute pipelines & SSBOs prematurely:** Rejected per `AGENTS.md` (no speculative abstraction ahead of profiled demand).
