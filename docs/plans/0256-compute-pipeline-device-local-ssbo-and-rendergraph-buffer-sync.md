# Plan 0256 — Compute Pipeline, Device-Local Storage Buffers, RenderGraph Buffer Sync, and Compute Shader Manifest

- **Spec:** [Spec 0256](../specs/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md)
- **ADR:** [ADR 0294](../adr/0294-core-vulkan-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Joint Human Review:** Approved (slmao, 2026-12-20; joint approval of Spec 0256 + Plan 0256 + ADR 0294 authorizing implementation)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement the minimal single-queue core Vulkan 1.0 compute pipeline, device-local read-write storage buffers, RenderGraph buffer/compute synchronization, and Slang compute compilation/manifest pipeline specified in [Spec 0256](../specs/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md) and [ADR 0294](../adr/0294-core-vulkan-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md), verified end-to-end under Fatal VVL with zero regression on existing rendering paths.

## Milestones / Task Breakdown

1. **M1 — RHI Public Types & Interfaces (R1, R2, R3):**
   - Add `ComputeCapabilities`, `ComputeDescriptorType`, `ComputeBindingDesc`, `ComputePipelineCreateParams`, `ComputePipeline`, `BufferMemoryUsage`, `BufferPurpose::StorageReadWrite`, `kFragmentStorageBufferBaseBinding = 10U`, `PipelineCreateParams::fragmentStorageBufferCount`, and new `ResourceState` values (`ComputeShaderRead`, `ComputeShaderWrite`, `ComputeShaderSampledRead`, `FragmentStorageRead`).
   - Add compute/transfer/fragment-SSBO virtuals with safe defaults on `rhi::Device` and `rhi::CommandList` so existing test fakes keep compiling cleanly; add RHI unit tests.
2. **M2 — Shader System, Compiler Tool & Additive Manifest (R4):**
   - Extend `ShaderStage`, `DescriptorType` (`ReadWriteStorageBuffer`), `ReflectionMetadata::threadGroupSize`, `command_line.cpp`, `slang_json_transform.cpp`, `reflection_loader.cpp`, and `descriptor_contract.cpp`.
   - Extend `atlantis_shader_compiler` (`--compute-entry`, `--compute-push-bytes`, `--compute-bindings`) and `src/shader_system/CMakeLists.txt` (`atlantis_add_slang_compute_shader`).
   - Extend `shaders/CMakeLists.txt` (`atlantis_declare_compute_shader`), `shader_manifest.h/.cpp` (`"computeEntries"`), `cmake/stage_windows_sdk.cmake`, and add the self-test shader `shaders/compute_smoke/buffer_add.comp.slang` + unit/manifest audit tests.
3. **M3 — Vulkan Backend Compute, Device-Local Buffers & Sync1 Barriers (R1, R2, R3):**
   - Enforce `VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT` in queue family selection and populate `ComputeCapabilities` from `VkPhysicalDeviceLimits`.
   - Implement `DeviceLocal` + `StorageReadWrite` in `VulkanDevice::createBuffer()` (preserving `AllocationLimit` checks), `VulkanComputePipeline`, sparse fragment RO SSBO slots (`10..13`) on graphics pipelines (including `IsolatedSet`), and `Device::submitCompute()`.
   - Implement `planBufferTransition()` and new compute image transitions in `resource_state_mapping.cpp` with full CPU unit test coverage.
   - Implement `VulkanCommandList` lazy transient compute descriptor pools, `copyBuffer`, `fillBuffer`, `bindCompute*`, `pushComputeConstant`, `dispatch`, `bindFragmentStorageBuffer`, and `transitionResource(Buffer&, ...)`.
4. **M4 — RenderGraph Buffer Resource Tracking & Same-State Write Hazards (R3):**
   - Extend `render_graph::ResourceBinding` with `rhi::Buffer* buffer`, widen Guard 0 to 6 kinds, enforce `ComputeShaderSampledRead` depth checks, emit buffer barriers (including same-state WAW/RAW/WAR write hazards), and honor `finalState` on buffer bindings.
   - Extend `FakeCommandList` and add CPU RenderGraph execution tests covering multi-pass compute chains, same-state hazards, and cross-frame history handoff.
5. **M5 — Fatal-VVL GPU Verification & Full Gate Closure (R1–R5):**
   - Add `tests/vulkan_backend/compute_pipeline_gpu_tests.cpp` verifying upload → CS1 → CS2 (same pipeline dispatched twice on distinct buffers) → FS read (`binding 10`) → readback, 4-frame ping-pong history + `fillBuffer`, compute sampling of `HdrColorTarget` + depth `Texture`, and `AllocationLimit::BudgetExceeded`.
   - Run full Windows Debug/Release CPU + Fatal-VVL GPU suites, Android `arm64-v8a` build, `tests/image_regression`, and `atlantis_runtime --gate --json`.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/rhi/include/atlantis/rhi/{types.h,compute_pipeline.h,device.h,command_list.h}`, `src/rhi/src/types.cpp` | Compute pipeline/capabilities types, `BufferMemoryUsage`, `StorageReadWrite`, `fragmentStorageBufferCount`, `ResourceState` compute/storage states, buffer copy/fill/transition & dispatch methods | R1, R2, R3 |
| `src/shader_system/include/atlantis/shader_system/{reflection_metadata.h,command_line.h,descriptor_contract.h,shader_manifest.h}`, `src/shader_system/src/{reflection_metadata.cpp,command_line.cpp,slang_json_transform.cpp,reflection_loader.cpp,descriptor_contract.cpp,shader_manifest.cpp}`, `src/shader_system/CMakeLists.txt` | `ShaderStage::Compute`, `ReadWriteStorageBuffer`, `threadGroupSize`, `byteAddressBuffer`, compute `slangc` argv, `"computeEntries"` manifest parsing/resolution, `atlantis_add_slang_compute_shader` | R4 |
| `src/tools/shader_compiler/{compile_and_validate.h,compile_and_validate.cpp,main.cpp}` | `--compute-entry`, `--compute-push-bytes`, `--compute-bindings` contract verification and `.comp.spv`/`.comp.refl.json` atomic publishing | R4 |
| `shaders/CMakeLists.txt`, `shaders/compute_smoke/buffer_add.comp.slang`, `cmake/stage_windows_sdk.cmake` | `atlantis_declare_compute_shader`, `"computeEntries"` manifest generation, Windows SDK staging of compute entries, minimal smoke compute shader | R4 |
| `src/vulkan_backend/src/{vulkan_device.h,vulkan_device.cpp,vulkan_compute_pipeline.h,vulkan_compute_pipeline.cpp,vulkan_pipeline.h,vulkan_pipeline.cpp,vulkan_buffer.h,vulkan_buffer.cpp,vulkan_command_list.h,vulkan_command_list.cpp,resource_state_mapping.h,resource_state_mapping.cpp}`, `src/vulkan_backend/CMakeLists.txt` | Compute queue check & limits, `DeviceLocal` RW buffers, `VulkanComputePipeline`, lazy per-`CommandList` transient compute descriptor pools, fragment RO SSBO slots `10..13`, `submitCompute`, Sync1 buffer/compute barriers | R1, R2, R3 |
| `src/render_graph/include/atlantis/render_graph/execution.h`, `src/render_graph/src/execution.cpp` | `ResourceBinding::buffer`, Guard 0 (6 kinds), buffer barrier dispatch + same-state hazard emission, `ComputeShaderSampledRead` depth check, buffer `finalState` | R3 |
| `tests/rhi/types_tests.cpp`, `tests/shader_system/{command_line_tests.cpp,slang_json_transform_tests.cpp,descriptor_contract_tests.cpp,shader_manifest_tests.cpp}`, `tests/vulkan_backend/{resource_state_mapping_tests.cpp,compute_pipeline_gpu_tests.cpp,CMakeLists.txt}`, `tests/render_graph/{fake_command_list.h,buffer_compute_execution_tests.cpp,CMakeLists.txt}` | Unit tests, shader manifest budget audit, and Fatal-VVL GPU integration tests | R1–R5 |

## Sequencing & Dependencies

`M1 (RHI)` → `M2 (Shader System, parallelizable with M3 core)` → `M3 (Vulkan Backend)` → `M4 (RenderGraph)` → `M5 (Fatal-VVL GPU tests & full gates)`. M1 establishes shared enums/interfaces consumed by M3 and M4; M2 produces the compiled `compute/smoke_buffer_add` SPIR-V consumed by M5.

## Verification Checklist

- [ ] `R1`: `atlantis_rhi_tests` passes; `compute_pipeline_gpu_tests` confirms `computeCapabilities().supported == true`, dispatches one `ComputePipeline` twice with distinct SSBOs inside one `CommandList`, and runs `submitCompute()` cleanly under Fatal VVL.
- [ ] `R2`: `compute_pipeline_gpu_tests` confirms `DeviceLocal` `StorageReadWrite` buffer returns `mappedData() == nullptr`, transfers via `copyBuffer`/`fillBuffer`, binds read-only at fragment `binding 10`, and cleanly returns `BufferCreateError::BudgetExceeded` when exceeding `AllocationLimit`.
- [ ] `R3`: `resource_state_mapping_tests` covers all new buffer and compute image transition pairs; `atlantis_render_graph_tests` (`buffer_compute_execution_tests`) verifies Guard 0, same-state WAW/RAW/WAR barriers, and buffer `finalState`; `compute_pipeline_gpu_tests` proves upload → CS1 → CS2 → FS → readback, 4-frame ping-pong history, and `HdrColorTarget`/depth compute sampling under Fatal VVL.
- [ ] `R4`: `atlantis_shader_system_tests` passes including `ShaderStage::Compute` reflection (`RWStructuredBuffer`, `ByteAddressBuffer`, `threadGroupSize`), `spirv-val --target-env vulkan1.0`, and `shader_manifest_tests` (`uniqueVertex <= 54`, `uniqueVertex+Fragment <= 207`, `android == 56`, `uniqueCompute <= 1`).
- [ ] `R5`: Windows Debug & Release Ninja and Android `arm64-v8a` build cleanly; `tests/renderer` (`module_boundary_tests` included), `tests/runtime -LE gpu`, `tests/runtime -L gpu` (Fatal VVL), and `tests/image_regression` (`0` pixel diffs) pass; `atlantis_runtime --gate --json` reports zero regression.

## Rollback Plan

Revert the PR commit(s): all additions are strictly additive across RHI, Vulkan Backend, RenderGraph, and Shader System (`"computeEntries"` is optional in `shader_manifest.json`), leaving no asset, schema, or golden migration to unwind.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none — all applicable unit, Fatal-VVL GPU, Android cross-compile, image regression, and `--gate` checks apply.
