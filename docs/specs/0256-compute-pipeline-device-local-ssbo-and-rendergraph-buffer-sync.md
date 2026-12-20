# Spec 0256 — Compute Pipeline, Device-Local Storage Buffers, RenderGraph Buffer Sync, and Compute Shader Manifest

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0256](../plans/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md)
- **Approval:** Approved (slmao, 2026-12-20; Q1/Q2 confirmed as recommended)
- **Related ADR(s):** [ADR 0294](../adr/0294-core-vulkan-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Establish Atlantis's minimal, single-queue, core Vulkan 1.0 GPU compute foundation across RHI, Vulkan Backend, RenderGraph, and Shader System (`atlantis_shader_compiler` + `shader_manifest.json`) so upcoming ROMA real-time diffuse GI passes (and future compute features) can run device-local read/write storage-buffer workloads, sample G-Buffer/depth/shadow/environment textures from compute, read compute-produced storage buffers from fragment shaders, and track all buffer/compute dependencies cleanly inside RenderGraph — with **zero** behavioral, memory, shader, or performance impact on existing rendering paths.

## Motivation / Problem Statement

Atlantis's rendering stack is currently graphics-only: `rhi::Pipeline` supports only vertex+fragment pipelines, `rhi::CommandList` lacks compute dispatch and buffer-to-buffer transfer/barrier commands, all `rhi::Buffer` allocations are host-visible and read-only for SSBOs (`set = 0, binding = 9` vertex-stage only, [ADR 0291](../adr/0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md)), `render_graph::ResourceBinding` tracks only five image types and skips same-state memory barriers, and `shader_system` rejects compute entry points and `RWStructuredBuffer`/`ByteAddressBuffer` reflection. Without this narrow, well-tested foundation, ROMA occupancy rotation, probe tracing, and surface relighting cannot be built cleanly inside RenderGraph or verified under Fatal Vulkan Validation Layers.

## Goals

- Add backend-agnostic RHI and Vulkan Backend support for single-queue compute pipelines, transient per-`CommandList` compute descriptor binding, device-local RW storage buffers (`AllocationLimit`-tracked), buffer copy/fill transfers, compute capability queries, and optional sparse fragment-stage read-only storage buffers (`bindings 10..13`).
- Extend RenderGraph execution to track `rhi::Buffer*` bindings, compute/fragment storage states, compute-sampled image reads, same-state write hazards, and buffer `finalState` handoff while keeping its SSA single-producer model intact.
- Extend `shader_system`, `atlantis_shader_compiler`, `shaders/CMakeLists.txt`, and `shader_manifest.json` (`"computeEntries"`) to compile, validate (`spirv-val --target-env vulkan1.0`), reflect, and stage Slang compute shaders without breaking existing graphics manifest consumers or Android builds.
- Prove end-to-end correctness with CPU unit tests and a Fatal-VVL GPU verification suite covering upload → compute write → compute read (including repeated dispatches of one pipeline with distinct buffers) → fragment read → readback, cross-frame ping-pong history, and `AllocationLimit::BudgetExceeded`.

## Non-Goals

- Implementing any ROMA GI pass, occupancy map, probe grid, or Renderer Deferred pass change (deferred to Spec 0258+).
- Adding `StorageImage` (`RWTexture*`), `dispatchIndirect`, async compute queues, Vulkan `synchronization2`, `VK_KHR_push_descriptor`, `UPDATE_AFTER_BIND`, or SPIR-V > 1.0 / subgroup extensions.
- Changing any existing graphics shader, rendered pixel output, image regression golden, Android shader set (`56`), or existing `shader_manifest.json` `"entries"` schema.

## Requirements

### Functional

- **R1 (RHI & Vulkan Compute Pipeline, Capabilities, and Transient Descriptor Binding).**
  - `rhi::Device` exposes `computeCapabilities()` (`ComputeCapabilities` reporting support, workgroup count/size/invocation caps, shared memory, max storage buffer range, per-stage storage buffer/sampler caps, push constant limit), `createComputePipeline(const ComputePipelineCreateParams&)`, and `submitCompute(std::unique_ptr<CommandList>)`.
  - `VulkanDevice` verifies `VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT` on its selected queue family and builds `VulkanComputePipeline` from explicit `set = 0` `ComputeBindingDesc` entries (up to `16` bindings covering `UniformBuffer`, `SampledTexture`, `StorageBuffer`, plus optional push constants and specialization constants).
  - `rhi::CommandList` adds `bindComputePipeline`, `bindComputeUniformBuffer`, `bindComputeStorageBuffer`, `bindComputeTexture` (overloads for `SampledTexture`, `HdrColorTarget`, `ShadowMap`, and `Texture` depth), `pushComputeConstant`, and `dispatch(x, y, z)`.
  - `VulkanCommandList` lazily allocates per-dispatch compute `VkDescriptorSet`s from a command-list-owned transient pool destroyed upon `~VulkanCommandList()`, allowing the same `ComputePipeline` to dispatch multiple times with distinct buffers/images in one `CommandList` with zero VVL errors, and zero allocations when no compute dispatch is recorded.
- **R2 (Device-Local RW Storage Buffers, Transfers, and Fragment RO Storage Buffers).**
  - `BufferCreateParams` adds `BufferMemoryUsage memoryUsage = BufferMemoryUsage::HostVisible` (`HostVisible | DeviceLocal`) and `BufferPurpose::StorageReadWrite` (`STORAGE | TRANSFER_DST | TRANSFER_SRC`). Device-local buffers return `mappedData() == nullptr`, never call `vkMapMemory()`, and honor `AllocationLimit*` against driver `VkMemoryRequirements::size`.
  - `CommandList` adds `copyBuffer(src, dst, sizeBytes, srcOffset, dstOffset)` and `fillBuffer(dst, offsetBytes, sizeBytes, value)` (validating alignment/range preconditions via `ATLANTIS_CHECK_MSG`).
  - `PipelineCreateParams` adds `std::uint32_t fragmentStorageBufferCount = 0` (`0..4`), binding read-only `VK_DESCRIPTOR_TYPE_STORAGE_BUFFER` (`VK_SHADER_STAGE_FRAGMENT_BIT`) at contiguous slots starting at `rhi::kFragmentStorageBufferBaseBinding = 10U`, bound via `CommandList::bindFragmentStorageBuffer(binding, buffer)`. Existing `kVertexStorageBufferBinding = 9U` and `fragmentStorageBufferCount == 0` pipelines remain unchanged (including `isolatedBindingsOnly` captures).
- **R3 (RenderGraph Buffer Tracking & Core Vulkan 1.0 Compute/Buffer Synchronization).**
  - `rhi::ResourceState` adds `ComputeShaderRead`, `ComputeShaderWrite`, `ComputeShaderSampledRead`, and `FragmentStorageRead`; `CommandList` adds `transitionResource(Buffer&, ResourceState before, ResourceState after)`.
  - `vulkan_backend::detail` adds `planBufferTransition(before, after)` and extends image `planTransition(before, after)` using core Vulkan 1.0 `vkCmdPipelineBarrier` covering upload → compute read, compute write → compute read/write, compute write → fragment storage read, fragment/compute read → compute write, compute write → transfer source, attachment write → compute sampled read, and layout-preserving `ComputeShaderSampledRead ↔ ShaderRead` transitions.
  - `render_graph::ResourceBinding` adds `rhi::Buffer* buffer = nullptr` (Guard 0 enforces exactly 1 of 6 resource pointers non-null), dispatches buffer transitions including mandatory same-state write-hazard barriers (WAW/RAW/WAR), validates `ComputeShaderSampledRead` on produced sampleable depth textures, and honors `finalState` on buffer bindings.
- **R4 (Slang Compute Compilation, Reflection, Contract Validation, and Additive Manifest).**
  - `shader_system` adds `ShaderStage::Compute`, `DescriptorType::ReadWriteStorageBuffer`, `ReflectionMetadata::threadGroupSize`, and Slang JSON reflection support for `compute` entry points, `RWStructuredBuffer`, `ByteAddressBuffer`, and `RWByteAddressBuffer`.
  - `atlantis_shader_compiler` adds `--compute-entry`, `--compute-push-bytes`, and `--compute-bindings=<idx:kind,...>` (`ubo`, `sampler`, `ro_ssbo`, `rw_ssbo`), compiling with `slangc -target spirv -profile spirv_1_0 -stage compute` and validating via `spirv-val --target-env vulkan1.0`.
  - `shaders/CMakeLists.txt` adds `atlantis_declare_compute_shader` emitting optional top-level `"computeEntries"` into `shader_manifest.json` (`schemaVersion = 1`), resolved by `ShaderManifest::findCompute` / `resolveComputeSpirv` / `resolveComputeReflection` and staged by `cmake/stage_windows_sdk.cmake`. One minimal self-test compute shader (`shaders/compute_smoke/buffer_add.comp.slang`, group `["windows_compute"]`) exercises the full CMake → compiler → manifest → GPU path.
- **R5 (Zero-Regression Baseline, Android Portability, and Fatal-VVL End-to-End Proof).**
  - Existing graphics frames emit zero compute descriptor-pool allocations, zero extra descriptor writes, and identical pixels across all `tests/image_regression` goldens (`0` diff).
  - Android `arm64-v8a` builds cleanly with Android manifest group pinned at `56`, `uniqueVertexSpirv <= 54`, `uniqueVertexSpirv + uniqueFragmentSpirv <= 207`, and `uniqueComputeSpirv <= 1` in `tests/shader_system/shader_manifest_tests.cpp`.
  - `atlantis_runtime --gate --json` passes with zero regression on the unmodified frame path.

### Non-functional

- **Performance:** Zero CPU/GPU overhead on non-compute frames (`--gate` counter deltas `0%`). Device-local storage buffers keep compute working sets in VRAM.
- **Memory:** Every new `Buffer` (host-visible or device-local) obeys `rhi::AllocationLimit` before `vkAllocateMemory()`.
- **Portability:** Core Vulkan 1.0 only (no optional extensions). Compiles on Windows and Android `arm64-v8a`; no Linux-specific code or dependencies.
- **Thread Safety:** Single Phase 1 frame thread only ([ADR-0004](../adr/0004-phase1-threading-baseline.md)); all new RHI/RenderGraph APIs document non-thread-safe caller-thread-only contracts.

## Proposed Design

Follow [ADR 0294](../adr/0294-core-vulkan-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md): keep RenderGraph's SSA single-producer topology unchanged (representing cross-frame history and multi-pass chains as distinct logical handles), isolate compute descriptor lifetime inside `VulkanCommandList`'s lazy transient descriptor pool, place fragment read-only SSBOs at sparse slots `10..13` above `kVertexStorageBufferBinding = 9`, and publish compute shaders in `shader_manifest.json`'s additive `"computeEntries"` array.

## Architectural Impact

Yes — extends public RHI APIs (`Device`, `CommandList`, `BufferCreateParams`, `PipelineCreateParams`, `ComputePipeline`, `ResourceState`), Vulkan Backend command recording and synchronization, RenderGraph `ResourceBinding`/`execute()`, and Shader System reflection/manifest schemas. Recorded in [ADR 0294](../adr/0294-core-vulkan-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md) (`Proposed`, must reach `Accepted` before implementation). Module dependency edges in `docs/architecture/module_boundaries.md` remain unchanged (`Renderer` still depends only on `Core + RHI + RenderGraph`; Vulkan headers remain private to `vulkan_backend`).

## Alternatives Considered

See [ADR 0294 — Alternatives Considered](../adr/0294-core-vulkan-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md#alternatives-considered).

## Testing & Verification Plan

- **GPU-independent unit tests:**
  - `atlantis_rhi_tests`: new enums/structs (`ComputeCapabilities`, `ComputePipelineCreateParams`, `BufferMemoryUsage`, `kFragmentStorageBufferBaseBinding`).
  - `atlantis_vulkan_backend_tests`: every `(before, after)` pair in `planBufferTransition()` and new image compute transitions in `planTransition()`.
  - `atlantis_render_graph_tests`: Guard 0 for `rhi::Buffer*`, buffer state transitions, same-state WAW/RAW/WAR barrier insertion, buffer `finalState`, and `ComputeShaderSampledRead` depth guards over `FakeCommandList`.
  - `atlantis_shader_system_tests`: `ShaderStage::Compute` + `threadGroupSize` + `RWStructuredBuffer`/`ByteAddressBuffer` reflection transform/load tests, compute descriptor contract validation, and `shader_manifest_tests.cpp` `"computeEntries"` loading + budget audit (`android == 56`, `uniqueComputeSpirv <= 1`).
- **Fatal-VVL GPU integration tests (`tests/vulkan_backend/compute_pipeline_gpu_tests.cpp`):**
  1. Staging upload → `copyBuffer` → CS pass 1 writes DeviceLocal SSBO → CS pass 2 reads & writes output SSBO (dispatching the same `ComputePipeline` twice on distinct buffers inside one `CommandList`) → Fragment pass reads output SSBO (`binding 10`) into an `OffscreenTarget` → Readback asserts exact known values.
  2. Multi-frame (4-frame) ping-pong history buffer swap with RenderGraph `incomingState`/`finalState` tracking, `fillBuffer` reset, and clean teardown/recreation.
  3. Compute sampling of a rendered `HdrColorTarget` and depth `Texture` (`ComputeShaderSampledRead` → `ShaderRead`) verified by readback.
  4. `AllocationLimit::BudgetExceeded` failure path on `BufferMemoryUsage::DeviceLocal` returns `BufferCreateError::BudgetExceeded` with zero leak.
- **Regression & build gates:** Windows Debug + Release Ninja, Android `arm64-v8a` cross-compile, `tests/image_regression` (`0` diff), and `atlantis_runtime --gate --json`.

## Risks & Open Questions

- **Q1 (Compute descriptor binding limit):** Capping `ComputePipelineCreateParams` at `16` explicit `set = 0` bindings (with up to `10` SSBOs and `8` sampled textures per set) comfortably fits every planned ROMA GI compute pass while staying well within Vulkan 1.0's minimum guaranteed `maxPerStageDescriptorStorageBuffers` (`4` floor; desktop GPUs report `>= 16`, checked dynamically via `ComputeCapabilities`). Confirmed acceptable for Phase 1 desktop Windows Deferred?
- **Q2 (Compute shader budget in manifest):** Adding `1` verification compute shader (`compute/smoke_buffer_add`, group `["windows_compute"]`) sets `uniqueComputeSpirv <= 1` in `shader_manifest_tests.cpp` for Spec 0256 (later bumped explicitly by Spec 0258 when ROMA shaders land). Confirmed preferred over compiling an ad-hoc SPIR-V outside `shaders/CMakeLists.txt`?

## Out of Scope / Future Work

- Storage images (`RWTexture*`), `dispatchIndirect`, Vulkan `synchronization2`, async compute queues, and SPIR-V 1.3+ subgroup operations (each requires a dedicated follow-up spec when measured need arises).
- All ROMA GI passes and Cornell/Bistro integration (Specs 0257–0261).
