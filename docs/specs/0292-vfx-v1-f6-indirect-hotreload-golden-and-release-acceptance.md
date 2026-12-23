# Spec 0292 — VFX V1 Stage F6: GPU Indirect Compaction Draw, Runtime Live Hot-Reload, VFX Regression Suite, Multi-Stop Gradient / Catalog Picker, and V1 Release Acceptance

- **Status:** Draft
- **Author:** Antigravity (AI agent)
- **Date:** 2026-12-24
- **Related:** Spec 0278 (F0/F1), Spec 0285 (F2), Spec 0289 (F3), Spec 0290 (F4), Spec 0291 (F5), ADR 0315, ADR 0322, ADR 0326, ADR 0327, ADR 0328, ADR 0329

## 1. Problem

Stages F0–F5 delivered Atlantis's end-to-end VFX V1 foundation: `.avfx` v5 binary format with C++/C# SHA-256 parity, CPU deterministic simulation, soft particles, ribbons, sub-emitters, 64 local point lights, 3D curl/vortex/plane collision, custom catalog StaticMesh particles, RenderGraph GPU Compute particle simulation with screen-space depth collision, and visual curve/gradient authoring.

Five production-readiness gaps remain before VFX V1 release acceptance:
1. **GPU Compute Empty-Slot Vertex Overhead:** `vfx_gpu_particles` currently invokes `drawIndexedInstanced(6, slotCapacity)` and clip-culls dead slots in the vertex shader. High-capacity GPU pools (up to 65,536 slots) with low instantaneous live counts still launch vertex threads for every dead slot.
2. **Manual Restart on Preview Iteration:** `VfxRuntimePreviewLauncher.WriteHotReloadAvfx` atomically writes updated `.avfx` bytes, but `atlantis_runtime --vfx-preview` loads `.avfx` once at startup and cannot hot-reload in place when artists drag curves or tweak fields in `VfxEditorWindow`.
3. **Dedicated Image Regression Coverage for VFX:** `tests/image_regression` has 162 scene/UI golden tests, but no dedicated VFX GPU regression suite guarding deterministic repeatability and Forward/Deferred visual invariants across sprites, soft particles, ribbons, 3D meshes, local point lights, and GPU indirect compute particles.
4. **Multi-Stop RGBA Gradients & AssetCatalog Mesh Selection in Editor:** `VfxEditorWindow` currently offers preset gradients and displays `CustomMeshAssetGuid` as read-only text rather than allowing arbitrary multi-stop RGBA editing, catalog StaticMesh picking, and automatic hot-reload export.
5. **Unified V1 Release Audit & Architecture Reference:** No single CLI release gate cross-checks all catalog `.vfx.json` assets against `asset_catalog.txt` (verifying custom mesh GUID existence, 2-run deterministic hash reproducibility, overdraw/tier budgets, and `.avfx` v5 validity) or consolidates the F0–F6 architecture into a permanent reference doc.

## 2. Goals & Non-Goals

### Goals
- **R1 (Runtime Live `.avfx` Hot-Reload):** Add `VfxHost::reloadProgramAvfx(programHandle, avfxBytes)` with atomic rollback on malformed input (last good program preserved), and wire periodic file-watch polling in `atlantis_runtime --vfx-preview` interactive mode.
- **R2 (GPU Compute Alive-List Compaction & Indirect Draw):** Add minimal backend-agnostic RHI/Vulkan indirect draw primitives (`BufferPurpose::IndirectStorage`, `ResourceState::IndirectArgumentRead`, `CommandList::drawIndexedIndirect`), compact live GPU particle instances via atomic `InterlockedAdd` inside `vfx_gpu_sim.comp.slang`, reset indirect draw counts via RenderGraph `copyBuffer`, and draw only live GPU particles via `vkCmdDrawIndexedIndirect` with `VVL=0` and zero CPU readback.
- **R3 (Dedicated VFX GPU Regression Suite):** Add `tests/image_regression/vfx_regression_gpu_tests.cpp` verifying deterministic frame-to-frame pixel invariance (`maxChannelDiff == 0`) and Forward/Deferred visual correctness across sprites, soft particles, ribbons, 3D meshes, local lights, and indirect GPU Compute particles without touching any of the 162 existing golden tests.
- **R4 (Editor Multi-Stop Gradient, Catalog Mesh Picker & Auto Hot-Reload):** Add `VfxCatalogAssetBrowser` (pure managed parser of `assets/asset_catalog.txt`), undoable `CommitCustomMeshGuidEdit`, arbitrary multi-stop RGBA gradient authoring (`VfxColorStop`), catalog StaticMesh dropdown picker, and an `Auto Hot-Reload .avfx` toggle in `VfxEditorWindow`. Zero new NuGet packages.
- **R5 (VFX V1 Release Acceptance Audit & Architecture Overview):** Add `Atlantis.Vfx.Cli release-audit --dir <vfxDir> --catalog <asset_catalog.txt>`, audit Android / non-compute fallback guards, and publish `docs/architecture/vfx_v1_overview.md`.

### Non-Goals
- No changes to `.avfx` binary schema version (remains v5), C ABI v1.19 struct layouts, `atlantis.remote/1`, or the closed 8-tool `Atlantis.Mcp` `vfx.*` set.
- No multi-draw indirect (`vkCmdDrawIndexedIndirectCount`), no GPU sorting, no Vulkan ray queries, and no Linux support.

## 3. Architectural Impact

- **ADR Required:** [ADR 0329](../adr/0329-vfx-indirect-compaction-hot-reload-and-v1-release-acceptance.md).
- **RHI & Vulkan Backend:** Adds `BufferPurpose::IndirectStorage`, `ResourceState::IndirectArgumentRead`, and non-pure `CommandList::drawIndexedIndirect(Buffer&, std::size_t)` following the exact sparse extension precedent of Spec 0251/0256/0291.
- **RenderGraph & Renderer:** Adds a RenderGraph-tracked `vfx_gpu_indirect` buffer resource (`TransferDestination` -> `ComputeShaderWrite` -> `IndirectArgumentRead`) with an explicit `vfx_gpu_indirect_reset` transfer pass before `vfx_gpu_sim`. Remains 0 B / 0 passes when no GPU Compute emitter is active.
- **Module Boundaries:** `Atlantis::AssetSystem` remains Core-only; `atlantis_runtime_host` remains CLI-free (file-watch lives solely in executable-private `src/runtime/main.cpp`).

## 4. Verification Criteria

1. `vfx_gpu_sim.comp.slang` compiles cleanly with `slangc` + `spirv-val`, compacts live instances via `InterlockedAdd`, and `vfx_gpu_particles` draws via `drawIndexedIndirect` on both Forward & Deferred with `VVL=0` and exact live count readback verification.
2. `VfxHost::reloadProgramAvfx` updates live simulation behavior on valid `.avfx` bytes and preserves the previous valid program untouched on corrupted bytes.
3. `atlantis_image_regression_gpu_tests` passes 100% including the new `[vfx_regression]` suite and all 162 existing golden tests (`VVL=0`).
4. `Atlantis.Vfx.Cli release-audit --dir assets/vfx --catalog assets/asset_catalog.txt` passes 7/7 assets with 100% GUID resolution and 2-run hash reproducibility.
5. Full Debug & Release (`/O2 /W4 /WX /w14062`) C++, Vulkan GPU, C API, 64/64 C# CTests, `Atlantis.Editor` + `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`, and package/C# rule checks pass cleanly.
