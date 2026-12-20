# ADR 0294: Core Vulkan 1.0 Compute Pipeline, Device-Local RW Storage Buffers, RenderGraph Buffer Sync, and Additive Compute Shader Manifest

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** Accepted (slmao, 2026-12-20, joint Wave 1 approval)
- **Related Spec:** [Spec 0256](../specs/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md)
- **Extends:** [ADR-0020](0020-rhi-minimal-resource-command-recording-and-submission-interface.md), [ADR-0021](0021-render-graph-rhi-execution-integration-and-barrier-responsibility.md), [ADR-0023](0023-rhi-minimal-gpu-resource-types-and-allocation.md), [ADR-0030](0030-shader-system-reflection-strategy-and-rhi-boundary.md), [ADR-0133](0133-attachment-load-after-the-scene.md), [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md), [ADR 0291](0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

Upcoming real-time diffuse GI work (ROMA occupancy rotation, world/screen probe tracing, and surface relighting in Windows Vulkan Deferred) requires single-queue GPU compute dispatches, writable device-local storage buffers (`RWStructuredBuffer` / `RWByteAddressBuffer`), compute sampling of Deferred G-Buffer/depth/shadow/environment images, fragment-stage read-only storage buffer access for final diffuse resolution, and RenderGraph-tracked buffer synchronization.

Auditing the current codebase (`84962cd5`) reveals five concrete structural gaps in the graphics-only baseline:

1. **Single mutable `VkDescriptorSet` per `VulkanPipeline`:** Graphics pipelines own one `VkDescriptorSet` mutated in place via `vkUpdateDescriptorSets()`. Dispatching the same compute pipeline multiple times with different buffers/images inside one `CommandList` violates Vulkan 1.0 recording rules (`VUID-vkCmdBindDescriptorSets-commandBuffer-recording`) under Fatal VVL.
2. **Host-visible-only `rhi::Buffer` without buffer-to-buffer transfer:** Every `rhi::Buffer` is currently `HOST_VISIBLE | HOST_COHERENT` persistently mapped, and `BufferPurpose::Storage` is vertex-stage read-only at `set = 0, binding = 9` ([ADR 0291](0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md)). Running dense bitmask rotation and ray traversal from host memory over PCIe/BAR distorts GPU performance and lacks `copyBuffer`/`fillBuffer`.
3. **Unchecked compute queue bit and hidden device limits:** `findCombinedGraphicsPresentQueueFamily()` checks `VK_QUEUE_GRAPHICS_BIT` without verifying `VK_QUEUE_COMPUTE_BIT`, and `rhi::Device` exposes no compute limits for caller capability gating.
4. **Image-only RenderGraph bindings and skipped same-state barriers:** `render_graph::ResourceBinding` supports five image kinds only; `ResourceState::ShaderRead` targets `VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT` only; and `render_graph::execute()` omits barriers when `previous == *usage.state` (except `AttachmentLoad::Load`), which drops mandatory buffer/compute WAW, RAW, and WAR memory dependencies.
5. **Four-field graphics-only `shader_manifest.json`:** Six manifest consumers (`shader_manifest.cpp`, `stage_windows_sdk.cmake`, `android/app/build.gradle`, `asset_extraction.cpp`, `project_cli.cpp`, `sdk_manifest.cpp`) iterate `"entries"` assuming `{vertexSpirv, vertexReflection, fragmentSpirv, fragmentReflection}`.

## Decision

1. **Single-Queue Core Vulkan 1.0 Compute Pipeline with Per-`CommandList` Transient Descriptor Pools (Extends ADR-0020):**
   - Require `VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT` on the existing graphics/present queue family (no async compute queue or new Vulkan extensions in Phase 1) and expose read-only `rhi::ComputeCapabilities` on `rhi::Device`.
   - Introduce opaque `rhi::ComputePipeline` created via `Device::createComputePipeline(ComputePipelineCreateParams)` using an explicit, reflection-validated `set = 0` binding layout (`ComputeBindingDesc { binding, ComputeDescriptorType }` covering `UniformBuffer`, `SampledTexture`, `StorageBuffer`, capped at 16 bindings).
   - Never reuse a single mutable `VkDescriptorSet` across compute dispatches. `VulkanCommandList` lazily creates growable transient compute `VkDescriptorPool` chunks on first compute dispatch, allocates and writes a fresh `VkDescriptorSet` per `dispatch(x, y, z)`, and destroys all transient pools in `~VulkanCommandList()` after submission settlement. Non-compute frames allocate zero pools and record zero extra Vulkan calls.
   - Add `Device::submitCompute(std::unique_ptr<CommandList>)` alongside `submit(cmd, target)` so GPU-only compute tests execute without fabricating a dummy `RenderTarget`.

2. **Device-Local Read-Write Storage Buffers, Buffer Transfers, and Sparse Fragment RO SSBO Slots (Extends ADR-0023 & ADR 0291):**
   - Add `BufferMemoryUsage { HostVisible, DeviceLocal }` (defaulting to `HostVisible`) and `BufferPurpose::StorageReadWrite` (`VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT`), while keeping all existing `BufferPurpose` values and default `HostVisible` behavior byte-for-byte intact. Device-local buffers skip `vkMapMemory()` (`mappedData() == nullptr`) and participate in `AllocationLimit` via `VkMemoryRequirements::size`.
   - Add `CommandList::copyBuffer(...)` and `CommandList::fillBuffer(...)` for staging uploads, GPU-to-GPU copies, zero-clearing counters, and test readback.
   - Preserve `set = 0, binding = 9` (`kVertexStorageBufferBinding`) untouched, and reserve contiguous sparse slots starting at `kFragmentStorageBufferBaseBinding = 10U` (`fragmentStorageBufferCount ∈ [0, 4]`, `VK_SHADER_STAGE_FRAGMENT_BIT`, `VK_DESCRIPTOR_TYPE_STORAGE_BUFFER`) on `PipelineCreateParams` plus `CommandList::bindFragmentStorageBuffer(binding, buffer)`. When `fragmentStorageBufferCount == 0`, graphics pipeline layouts and descriptor pool sizing remain unchanged.

3. **RenderGraph Buffer Tracking, Stage-Explicit Compute States, and Hazard-Aware Same-State Barriers (Extends ADR-0021 & ADR-0133):**
   - Preserve RenderGraph's SSA single-producer model ([ADR-0017](0017-render-graph-construction-compile-layering.md)); cross-frame history and multi-stage buffer chains use distinct logical handles (`prev` vs `next`, `staged` vs `ready`).
   - Add `rhi::Buffer* buffer = nullptr` to `render_graph::ResourceBinding` (widening Guard 0 from 5 to 6 mutually exclusive kinds) and honor `finalState` on buffer bindings.
   - Extend `rhi::ResourceState` with `ComputeShaderRead`, `ComputeShaderWrite`, `ComputeShaderSampledRead`, and `FragmentStorageRead`. Implement `planBufferTransition()` and new image transitions strictly on core Vulkan 1.0 `vkCmdPipelineBarrier` (`VkBufferMemoryBarrier` / `VkImageMemoryBarrier`, no `synchronization2` requirement).
   - In `render_graph::execute()`, emit a buffer memory barrier whenever a buffer transitions between states **or** encounters a same-state write hazard (`ComputeShaderWrite → ComputeShaderWrite`, `TransferDestination → TransferDestination`, or any read/write alternation on the same bound buffer). Keep `ResourceState::ShaderRead` scoped to `VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT` and use `ComputeShaderSampledRead` for compute-sampled images (with layout-preserving `SHADER_READ_ONLY_OPTIMAL` stage barriers between `ComputeShaderSampledRead` and `ShaderRead`).

4. **Additive Slang Compute Reflection and `"computeEntries"` Manifest Section (Extends ADR-0030 & ADR 0238):**
   - Extend `shader_system::ShaderStage` with `Compute`, `DescriptorType` with `ReadWriteStorageBuffer` (mapping Slang `structuredBuffer`/`byteAddressBuffer` with `access == "readWrite"` while keeping read-only `structuredBuffer`/`byteAddressBuffer` as `StorageBuffer`), and `ReflectionMetadata` with `std::array<std::uint32_t, 3> threadGroupSize{0, 0, 0}`.
   - Extend `atlantis_shader_compiler` with `--compute-entry`, `--compute-push-bytes`, and `--compute-bindings=<idx:kind,...>` (`spirv_1_0` / `spirv-val --target-env vulkan1.0`) and `shaders/CMakeLists.txt` with `atlantis_declare_compute_shader`.
   - Keep `shader_manifest.json` `schemaVersion = 1` and `"entries"` unchanged for graphics pairs; add an optional top-level `"computeEntries"` array (`{id, computeSpirv, computeReflection, groups}`). Update `ShaderManifest` and `cmake/stage_windows_sdk.cmake` to read/stage `"computeEntries"`, leaving Android/CLI/project-model graphics manifest readers undisturbed and Android shader count pinned at `56`.

## Consequences

### Positive

- Unblocks ROMA GI and future Phase 1/2 GPU compute workloads on core Vulkan 1.0 without new extensions, async queues, or breaking changes to graphics pipelines, Android builds, or existing manifest consumers.
- Eliminates compute descriptor-set mutation hazards structurally under Fatal VVL while incurring zero runtime/memory overhead on frames that do not dispatch compute.
- Preserves strict module boundaries (`Renderer` stays `Core + RHI + RenderGraph` only; `ShaderSystem` stays build-time/tool-only; `Vulkan` types stay inside `vulkan_backend`).

### Negative / Trade-offs

- Allocating one transient `VkDescriptorSet` per compute dispatch adds minor CPU descriptor-write work (negligible for 5–20 GI dispatches/frame; push descriptors or persistent bindless sets remain a clean future optimization if compute dispatch counts grow by orders of magnitude).
- Maintaining `ComputeShaderSampledRead` distinct from fragment `ShaderRead` widens `resource_state_mapping.cpp`'s explicit transition table, requiring dedicated unit tests for every new `(before, after)` pair.
- Does not include `StorageImage` (`RWTexture*`), `dispatchIndirect`, `synchronization2`, or dedicated async compute queues; those remain out of scope until a concrete spec requires them.

## Alternatives Considered

- **Enable `VK_KHR_push_descriptor` or `VK_EXT_descriptor_indexing` (`UPDATE_AFTER_BIND`) for compute bindings:** Rejected — raises device extension requirements across Windows/Android hardware when a lazy per-`CommandList` transient descriptor pool works on every Vulkan 1.0 device with zero extensions.
- **Keep host-visible buffers for compute SSBOs and skip `DeviceLocal` + `copyBuffer`:** Rejected — PCIe/BAR traffic on 67M bit queries and 100k rays/frame would invalidate every ROMA vs. DDA performance measurement.
- **Mix compute entries into `shader_manifest.json`'s `"entries"` array (making vertex/fragment fields optional and bumping `schemaVersion` to 2):** Rejected — forces simultaneous edits across 6 downstream stagers/packaging scripts (`android/app/build.gradle`, `asset_extraction.cpp`, `project_cli.cpp`, `sdk_manifest.cpp`, etc.) for a Windows-Deferred-only feature, whereas an additive top-level `"computeEntries"` key is zero-breakage and immediately backward-compatible.
- **Adopt Vulkan 1.3 `synchronization2` (`vkCmdPipelineBarrier2`) for buffer/compute barriers:** Rejected — duplicates barrier plumbing when Vulkan 1.0 `vkCmdPipelineBarrier` with `VkBufferMemoryBarrier` and `VkImageMemoryBarrier` already covers every Phase 1 transition cleanly under Fatal VVL.
