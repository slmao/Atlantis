# Spec 0302 — VFX V1-R2 (Batch B): GPU Pool Free-List & State Migration, Isolated Hot-Reload, Early CPU Fallback, 60 Hz / Burst-Only Semantics & Deterministic GPU Capture

- **Status:** Draft
- **Author:** Antigravity (AI agent)
- **Date:** 2026-12-24
- **Related Specs:** [Spec 0291](0291-vfx-v1-f0-f1-foundation.md), [Spec 0293](0293-vfx-v1-f3-subemitters-lighting-fog-and-live-preview.md), [Spec 0295](0295-vfx-v1-f5-custom-mesh-local-lights-gpu-compute-and-curve-editor.md), [Spec 0296](0296-vfx-v1-f6-indirect-hotreload-golden-and-release-acceptance.md), [Spec 0298](0298-vfx-v1r1-asset-safety-and-coauthoring.md)
- **Plan:** [Plan 0302](../plans/0302-vfx-v1r2-runtime-gpu-lifecycle.md)
- **ADR:** [ADR 0337](../adr/0337-vfx-gpu-pool-freelist-migration-early-fallback-and-60hz-contract.md)

## 1. Problem

Mid-term code review of the merged VFX V1 baseline (`695e9796`, PR #708) identified six concrete runtime/GPU lifecycle and contract defects (items `07–12`) plus two P2 observability/CLI gaps remaining after Batch A ([Spec 0298](0298-vfx-v1r1-asset-safety-and-coauthoring.md), PR #710):

1. **P0-07 — CPU-to-GPU Sub-Emitter Events Strand Invisible Particles:** Both C++ `validateVfxProgram` and C# `VfxBinaryCompiler.Validate` accept sub-emitter rules whose target emitter runs with `simulationTier == GpuCompute`. When GPU offload is enabled, `VfxEvaluator` spawns child particles into CPU `rt.particles`, which `rebuildSnapshot()` skips whenever `offloadGpuComputeToDevice_ && simulationTier == GpuCompute`, stranding invisible particles until lifetime expiry.
2. **P0-08 — GPU Particle Pool Bump Allocator Leaks Slots, Resets Surviving Effects on Growth, and Wipes Unrelated Programs on Hot-Reload:** `VfxHost::prepareForFrame()` allocates GPU emitter slot offsets monotonically via `gpuPoolNextOffset_ += cap` and only resets `gpuPoolNextOffset_ = 0` when `gpuPoolSlots_.empty()`. A long-lived GPU effect A combined with repeated short-lived GPU effects B causes unbounded buffer growth, repeated `device.waitIdle()` stalls, and full resets of surviving effect A whenever `gpuStateBuffer_` grows. Furthermore, `VfxHost::reloadProgram(handle, ...)` clears the entire `gpuPoolSlots_` map instead of releasing only `handle`'s slots, needlessly resetting every other live GPU effect.
3. **P1-09 — `VfxEvaluator::clearAll()` Leaves Stale GPU Dispatch Descriptors:** `clearAll()` (also invoked by `setSceneGeneration()` and `VfxHost::clearInstances()`) clears CPU particles/ribbons but does not clear `snapshot_.gpuEmitters` or `snapshot_.hasGpuComputeVfx`. Callers inspecting `hasGpuComputeVfx()` / `needsSampleableDepth()` / `snapshot().gpuEmitters` before another tick observe stale GPU work from cleared or prior-scene instances.
4. **P1-10 — `emitDurationTicks == 0` Contradicts Burst-Only Documentation & `tickHz != 60` Breaks Fixed-Step Parity:** `VfxModuleRegistry` documents `emitDurationTicks == 0` as `"burst only"`, yet both C++ `VfxEvaluator` and C# `VfxCpuSimulator` treat `emitDurationTicks == 0` as infinite continuous emission when `ratePerSecond > 0`. In addition, validators accept `tickHz` in `1..240` while `VfxEvaluator` steps at `60 Hz`, `vfx_gpu_sim.comp.slang` divides lifetimes by `60.0`, and `--vfx-preview` advances ribbon orbits by `1/60 s`.
5. **P1-11 — Missing Early GPU Compute Capability Probe & Silent Disappearance on Fallback:** `RuntimeApplication::initialize()` never queries `device_->computeCapabilities().supported` before enabling GPU offload, so on non-compute devices or when GPU shader/pipeline initialization fails at runtime, `VfxEvaluator` discards CPU particles while `VfxHost::prepareForFrame()` skips GPU submission, leaving pure-GPU effects silently invisible.
6. **P1-12 — Multi-Tick `--vfx-preview` Capture Jumps Trigger Non-Deterministic GPU Age Jitter:** `atlantis_runtime --vfx-preview --vfx-capture-dir` steps multiple ticks in a tight CPU loop before calling `app.runFrame()` once per target tick. For `GpuCompute` emitters, `dtSec = pendingTicks / 60` exceeds `0.02 s` whenever the gap between capture ticks is `>= 2`, activating `vfx_gpu_sim.comp.slang`'s random age-jitter branch so `--vfx-ticks 10`, `--vfx-ticks 0,10`, and `--vfx-ticks 0,5,10` produce different `tick_0010.png` images.
7. **P2 — Split CPU vs. GPU Live Particle Telemetry & `--tier mobile` Release Audit:** `VfxEvaluator::rebuildSnapshot()` adds `rt.gpuEstimatedLive` to `snapshot_.liveParticles` and then overwrites it with `snapshot_.particles.size()`, making CPU vs. GPU counts opaque. Meanwhile, `Atlantis.Vfx.Cli release-audit` only gates on desktop budgets (`desktopPass`) with no CLI option to enforce mobile budgets (`--tier mobile`).

## 2. Goals & Non-Goals

### Goals
- **R1 (Reject CPU → GPU Sub-Emitters Consistently):** Reject sub-emitter rules whose target emitter has `simulationTier == GpuCompute` in both C++ `validateVfxProgram` (`VfxArtifactError::InvalidEmitter`) and C# `VfxBinaryCompiler.Validate` (`Error` diagnostic `"InvalidSubEmitterTarget"` naming parent and target emitter IDs).
- **R2 (Bounded Free-List GPU Pool, Isolated Hot-Reload & Non-Destructive State Migration):**
  - Replace monotonic `gpuPoolNextOffset_` allocation with a bounded, coalescing first-fit free-list allocator (`VfxGpuPoolAllocator`, default cap `262,144` slots) that trims trailing free ranges back into `highWater_`.
  - Track `programHandle` per pool slot so `VfxHost::reloadProgram(handle, ...)` and `releaseProgram(handle)` release **only** `handle`'s GPU pool slots, leaving unrelated live GPU programs intact.
  - On `gpuStateBuffer_` growth with surviving non-reset GPU emitters, migrate `[0, survivingStateHighWater)` from the retired previous `gpuStateBuffer_` to the new `gpuStateBuffer_` inside RenderGraph `vfx_gpu_indirect_reset` (`cmd.copyBuffer`) prior to `vfx_gpu_sim`, preserving surviving emitters (`forceReset = false`) with zero RHI/Vulkan backend changes and `VVL = 0`.
- **R3 (Immediate GPU Snapshot Invalidation on Clear & Scene Change):** Clear `snapshot_.gpuEmitters`, `snapshot_.hasGpuComputeVfx`, `snapshot_.cpuLiveParticles`, `snapshot_.gpuEstimatedLiveParticles`, and world bounds inside `VfxEvaluator::clearAll()` so `clearInstances()` and `setSceneGeneration()` leave zero stale GPU descriptors before the next tick.
- **R4 (Exact Burst-Only `emitDurationTicks == 0` & Strict V1 `tickHz == 60` Contract):**
  - Enforce `tickHz == 60` in both C++ `validateVfxProgram` (`InvalidValue`) and C# `VfxBinaryCompiler.Validate` (`Error` `"InvalidTickHz"`).
  - Treat `emitDurationTicks == 0` as strictly burst-only across C++ CPU simulation, C++ GPU offload scheduling, and C# `VfxCpuSimulator` (`emitDurationTicks > 0 && cycleTick < emitDurationTicks`).
- **R5 (Early Device Compute Probe & Automatic CPU Fallback):**
  - Expose `VfxHost::configureDeviceCapabilities(bool computeSupported)` and `VfxGpuFallbackReason`, wired in `RuntimeApplication::initialize()` prior to the first tick.
  - If GPU shader loading or compute pipeline creation fails at runtime (or device compute is unsupported), permanently disable GPU offload, record `VfxGpuFallbackReason`, replay/fallback active `GpuCompute` emitters onto CPU deterministically, and render visibly without disappearing.
- **R6 (Deterministic Per-Tick GPU Replay in `--vfx-preview` Capture):**
  - Advance `app.runFrame()` after each `stepExactTicks(1U)` during `--vfx-preview --vfx-capture-dir` capture (recording PNGs only on requested `--vfx-ticks`) so GPU compute `dtSec` is always `1/60 s` (`<= 0.02 s`), making `tick_N.png` independent of the capture tick list. Record `"stepMode": "per_tick_replay"` and split CPU/GPU counts in `vfx_preview_report.json`.
- **R7 (Explicit CPU vs. GPU Telemetry & `release-audit --tier`):**
  - Expose explicit `cpuLiveParticles`, `gpuEstimatedLiveParticles`, `cpuVisibleParticles`, `gpuEstimatedVisibleParticles`, `gpuFallbackReason`, `gpuPoolHighWater`, `gpuPoolCapacity`, and `gpuPoolReallocCount` on `VfxSimulationSnapshot` / `VfxRuntimeStats` (keeping `liveParticles` = exact CPU live count and keeping C ABI `AtlantisVfxStats` 64-byte layout completely frozen).
  - Add optional `--tier <desktop|mobile>` (default `desktop`) to `VfxReleaseAuditor.RunReleaseAudit` and `Atlantis.Vfx.Cli release-audit`, recording `targetTier` in the JSON report and failing on mobile budget violations when `--tier mobile` is selected.

### Non-Goals
- No changes to `Atlantis::RHI`, `Atlantis::VulkanBackend`, shaders (`*.slang` / `*.spv`), `.avfx` v5 binary layout, C ABI `AtlantisVfxStats` (64 B) / `atlantis_runtime_capi.h`, `atlantis.remote/1`, `Atlantis.Mcp` tool count (8 tools), or NuGet dependencies.
- No Linux code, build rules, or CI jobs.

## 3. Architectural Impact

- **ADR Required:** [ADR 0337](../adr/0337-vfx-gpu-pool-freelist-migration-early-fallback-and-60hz-contract.md).
- **Module Boundaries Preserved:**
  - `Atlantis::AssetSystem` remains Core-only.
  - `Atlantis::RHI` and `Atlantis::VulkanBackend` require **zero** modifications (`BufferPurpose::StorageReadWrite` already carries `TRANSFER_SRC | TRANSFER_DST`, `CommandList::copyBuffer` already supports buffer-to-buffer copies, and `planBufferTransition()` already supports `ComputeShaderRead -> TransferSource` and `TransferDestination -> ComputeShaderWrite`).
  - `Atlantis::Renderer` receives additive optional fields on `VfxRenderInput` (`gpuPrevStateBuffer`, `gpuPrevStateIncoming`, `gpuStateMigrateBytes`) used strictly inside the existing `vfx_gpu_indirect_reset` RenderGraph pass when migrating state (`0` extra passes, `0 B` when unused).
  - `Atlantis::RuntimeHost` owns `VfxGpuPoolAllocator`, retired migration buffer lifetime, and automatic CPU fallback.

## 4. Verification Criteria

1. All 3 C++ `[vfx_review]` regression tests (`tests/runtime/vfx_host_tests.cpp`) and the 10th C# `zero duration` regression test (`tests/csharp/Atlantis.Vfx.Tests/Program.cs`, `vfx-review` suite) pass cleanly.
2. Pure-CPU unit tests verify: `tickHz != 60` rejection (C++ & C#), CPU → GPU sub-emitter rejection (C++ & C#), `VfxGpuPoolAllocator` `A + 1000×B` steady-state high-water & cap enforcement, isolated `reloadProgram(B)` leaving `A`'s GPU pool slot intact, early fallback (`configureDeviceCapabilities(false)` and bad GPU shader path fallback), split CPU/GPU stats, and `release-audit --tier desktop|mobile`.
3. Live Vulkan GPU tests (`VVL = 0`, Debug & Release) verify: persistent GPU effect A + cycling B + hot-reload B + real RenderGraph `gpuStateBuffer_` growth migration preserving A with zero reset, `--vfx-preview --vfx-capture-dir` pixel-identical `tick_0010.png` across `--vfx-ticks 10` / `0,10` / `0,5,10`, plus existing `[vfx_particle]`, `[vfx_regression]`, and C ABI `[entity_lifecycle]` suites.
4. Managed & policy checks remain green: `Atlantis.Vfx.Tests` (all suites), 7/7 `.avfx` v5 C#/C++ SHA-256 parity, `Atlantis.Editor`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests` (default + `--vfx-mcp`), `check_editor_app_packages.cmake`, and `check_csharp_rules.cmake`.
