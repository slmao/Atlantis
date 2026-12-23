# Plan 0296 — VFX V1 Stage F6 Implementation Plan

- **Spec:** [Spec 0296](../specs/0296-vfx-v1-f6-indirect-hotreload-golden-and-release-acceptance.md)
- **ADR:** [ADR 0332](../adr/0332-vfx-indirect-compaction-hot-reload-and-v1-release-acceptance.md)
- **Status:** Draft

## Ordered Task Breakdown

1. **Governance & Documentation:** Create Spec 0296, Plan 0296, ADR 0332, `docs/architecture/vfx_v1_overview.md`, and update `docs/specs/README.md`.
2. **RHI & Vulkan Backend Indirect Draw:**
   - `src/rhi/include/atlantis/rhi/types.h`: add `ResourceState::IndirectArgumentRead` and `BufferPurpose::IndirectStorage`.
   - `src/rhi/include/atlantis/rhi/command_list.h`: add virtual `drawIndexedIndirect(Buffer&, std::size_t)`.
   - `src/vulkan_backend/src/vulkan_device.cpp`: map `BufferPurpose::IndirectStorage` to `STORAGE_BUFFER | INDIRECT_BUFFER | TRANSFER_DST | TRANSFER_SRC`.
   - `src/vulkan_backend/src/resource_state_mapping.cpp`: map `ResourceState::IndirectArgumentRead` in `planBufferTransition()`.
   - `src/vulkan_backend/src/vulkan_command_list.h` & `.cpp`: implement `drawIndexedIndirect()` and accept `IndirectStorage` in `bindComputeStorageBuffer`, `copyBuffer`, `fillBuffer`.
3. **GPU Alive-List Compaction & Indirect Draw:**
   - `shaders/vfx_gpu/vfx_gpu_sim.comp.slang`: bind `RWStructuredBuffer<uint> indirectArgs` at binding 5; atomically increment `indirectArgs[push.emitterIndex * 5u + 1u]` for live slots only and compact output into `renderInstances[push.slotOffset + compactIdx]`.
   - `src/renderer/include/atlantis/renderer/vfx_particles.h` & `src/renderer/src/vfx_particles.cpp`: add `VfxDrawIndexedIndirectCommand` (20 B), `gpuIndirectBuffer`, `gpuIndirectInitBuffer`, `gpuIndirectResetBytes` on `VfxRenderInput`; bind binding 5 in `recordVfxGpuSimPass`; use `drawIndexedIndirect` when indirect buffers are bound.
   - `src/renderer/src/renderer.cpp`: declare `vfx_gpu_indirect` resource and `vfx_gpu_indirect_reset` transfer pass (`TransferDestination` -> `ComputeShaderWrite` -> `IndirectArgumentRead`).
   - `src/runtime/include/atlantis/runtime/vfx_host.h` & `src/runtime/src/vfx_host.cpp`: allocate `gpuIndirectBuffer_` (`IndirectStorage`, DeviceLocal) + `gpuIndirectInitBuffer_` (`Staging`, HostVisible), populate 20 B command templates, pass into `VfxRenderInput`, and release cleanly in `releaseGpuResources`.
4. **Live `.avfx` Hot-Reload:**
   - `src/runtime/include/atlantis/runtime/vfx_host.h` & `src/runtime/src/vfx_host.cpp`: add `reloadProgramAvfx(std::uint32_t handle, std::span<const std::byte> avfxBytes)` (validates/decodes first, swaps in place, resets active instances referencing that program cleanly, leaves prior program untouched on error).
   - `src/runtime/include/atlantis/runtime/runtime_application.h` & `src/runtime/src/runtime_application.cpp`: expose `reloadVfxProgramAvfx`.
   - `src/runtime/main.cpp`: in `--vfx-preview` interactive loop, poll `.avfx` `last_write_time` + file size every 250 ms and hot-reload atomically.
5. **VFX GPU Image Regression Suite:**
   - `tests/image_regression/vfx_regression_gpu_tests.cpp` & `tests/image_regression/CMakeLists.txt`: add deterministic GPU image regression tests verifying two-frame exact pixel repeatability (`maxChannelDiff == 0`) and Forward/Deferred visual invariants across sprites, soft particles, ribbons, 3D meshes, local lights, and indirect GPU Compute particles (`VVL=0`).
6. **C# Authoring, CLI Release Audit & Avalonia Editor Polish:**
   - `src/csharp/Atlantis.Vfx.Authoring/VfxBatchVerifier.cs`: add `VfxCatalogAssetBrowser` (pure managed `asset_catalog.txt` parser) and `VfxReleaseAuditor` (`RunReleaseAudit(vfxDir, catalogPath)` checking compile, catalog GUID resolution, 2-run deterministic hash identity, finite simulation, and Desktop/Mobile budgets).
   - `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringSession.cs`: add atomic undoable `CommitCustomMeshGuidEdit`.
   - `src/csharp/Atlantis.Vfx.Cli/Program.cs`: add `release-audit` command (`--dir`, `--catalog`, `--out`).
   - `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`: add `VfxColorStop`, `BuildColorLutFromStops`, `CommitCustomMeshGuid`, `LoadCatalogMeshes`, `AutoHotReloadEnabled` + `HotReloadOutputDir`.
   - `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorWindow.cs`: add multi-stop RGBA gradient editor (add/remove/select stops, position/R/G/B/A sliders), catalog StaticMesh dropdown picker, and `Auto Hot-Reload` checkbox.
7. **Tests & Full Verification (Debug + Release):**
   - Extend `tests/runtime/vfx_host_tests.cpp`, `tests/vulkan_backend/vfx_particle_gpu_tests.cpp`, `tests/csharp/Atlantis.Vfx.Tests/Program.cs`, and `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`.
   - Verify Debug + Release builds (`/O2 /W4 /WX /w14062`), all C++/GPU/CAPI/image_regression tests (`VVL=0`), 7/7 SHA-256 parity, `release-audit`, 64/64 C# CTests, Editor, MCP, package/C# rules, and Android CMake fallback audit.
