# ADR 0332 — VFX GPU Indirect Alive-List Compaction, Runtime Live Hot-Reload, and V1 Release Acceptance

- **Status:** Proposed
- **Date:** 2026-12-24
- **Spec:** [Spec 0296](../specs/0296-vfx-v1-f6-indirect-hotreload-golden-and-release-acceptance.md)

## Context

Stages F0–F5 established Atlantis's VFX V1 architecture. Before declaring VFX V1 release-ready, three architectural decisions must be recorded cleanly:
1. How GPU Compute particle pools eliminate dead-slot vertex shader invocations without introducing CPU readback or violating RenderGraph synchronization rules.
2. How live `.avfx` hot-reload in `--vfx-preview` safely updates running GPU/CPU programs without crashing on partial writes or leaking CLI concerns into `atlantis_runtime_host`.
3. How the managed Editor and CLI browse catalog StaticMeshes and validate VFX release integrity without adding native bindings or NuGet dependencies.

## Decision

### D1 — RenderGraph-Tracked Indirect Draw Compaction via Minimal RHI Extension
- Add `BufferPurpose::IndirectStorage` (`STORAGE_BUFFER | INDIRECT_BUFFER | TRANSFER_DST | TRANSFER_SRC`), `ResourceState::IndirectArgumentRead` (`VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT` / `VK_ACCESS_INDIRECT_COMMAND_READ_BIT`), and non-pure `CommandList::drawIndexedIndirect(Buffer&, std::size_t)` to RHI and Vulkan Backend.
- Before `vfx_gpu_sim`, RenderGraph runs a lightweight `vfx_gpu_indirect_reset` transfer pass calling `copyBuffer(gpuIndirectInitBuffer, gpuIndirectBuffer)` to reset each batch's 20-byte `VkDrawIndexedIndirectCommand` (`indexCount=6, instanceCount=0`).
- `vfx_gpu_sim.comp.slang` compacts surviving particles sequentially into `[slotOffset + compactIdx]` via `InterlockedAdd(indirectArgs[emitterIndex * 5u + 1u], 1u, compactIdx)`.
- `vfx_gpu_particles` declares `reads(gpuDrawPass, gpuIndirectRes, IndirectArgumentRead)` and invokes `drawIndexedIndirect`, drawing **exact live particle counts** with zero dead-slot vertex shader work and zero CPU readback.

### D2 — Atomic In-Place `VfxHost::reloadProgramAvfx` & Executable-Private File Watch
- `VfxHost::reloadProgramAvfx(handle, avfxBytes)` decodes and validates `avfxBytes` into a temporary `VfxProgram` before touching slot state. On decode/validation failure, it returns `false` and preserves the prior valid program completely. On success, it replaces the slot program and resets any active instances referencing that program handle so GPU/CPU pools re-initialize deterministically.
- File-system timestamp/size polling resides strictly inside executable-private `src/runtime/main.cpp` (`--vfx-preview` interactive loop), preserving the boundary that `atlantis_runtime_host` performs no ad-hoc CLI file-watch I/O.

### D3 — Pure-Managed Catalog Resolution & Deterministic Release Audit
- `VfxCatalogAssetBrowser` parses `assets/asset_catalog.txt` directly in managed C# (zero NuGet dependencies, zero native runtime required) so `VfxEditorWindow` can present verified catalog `mesh` GUIDs and `Atlantis.Vfx.Cli release-audit` can enforce cross-asset referential integrity, 2-run deterministic hash repeatability, and Desktop/Mobile budgets in CI.

## Consequences

- **Positive:** Dead GPU particle slots incur zero vertex invocations; artists get instant hot-reload feedback from `VfxEditorWindow` into live Vulkan `--vfx-preview`; VFX has dedicated GPU regression coverage and a one-command CI release gate.
- **Constraints:** `BufferPurpose::IndirectStorage` requires `VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT` (core Vulkan 1.0, universally supported on Windows and Android); non-compute or headless hosts continue falling back transparently to deterministic CPU evaluation.
