# ADR 0337 — VFX GPU Pool Free-List & RenderGraph State Migration, Isolated Program Hot-Reload, Early CPU Fallback, and Strict 60 Hz / Burst-Only Contract

- **Status:** Proposed
- **Date:** 2026-12-24
- **Spec:** [Spec 0302](../specs/0302-vfx-v1r2-runtime-gpu-lifecycle.md)
- **Plan:** [Plan 0302](../plans/0302-vfx-v1r2-runtime-gpu-lifecycle.md)
- **Extends:** [ADR 0327](0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md), [ADR 0329](0329-vfx-subemitters-scene-lighting-fog-and-live-preview.md), [ADR 0331](0331-vfx-custom-mesh-local-lights-gpu-compute-and-depth-collision.md), [ADR 0332](0332-vfx-indirect-compaction-hot-reload-and-v1-release-acceptance.md)

## Context

Post-merge review of VFX V1 (`695e9796`) identified six runtime/GPU lifecycle and semantic defects:

1. Sub-emitter rules targeting `GpuCompute` emitters pass validation yet spawn invisible CPU particles skipped during GPU offload.
2. `VfxHost`'s monotonic GPU pool bump allocator grows unboundedly whenever any persistent GPU emitter keeps `gpuPoolSlots_` non-empty, triggers full `forceReset` of surviving effects on buffer growth, and clears all programs' GPU slots during single-program `reloadProgram()`.
3. `VfxEvaluator::clearAll()` leaves stale `snapshot_.gpuEmitters` and `hasGpuComputeVfx` active until the next tick.
4. `emitDurationTicks == 0` acts as infinite rate emission contrary to `VfxModuleRegistry` (`"0 = burst only"`), and `tickHz != 60` violates fixed 60 Hz runtime and GPU shader assumptions.
5. `RuntimeApplication::initialize()` does not probe `device_->computeCapabilities().supported` before ticking, and GPU resource initialization errors leave offloaded GPU emitters invisible instead of falling back to CPU.
6. Multi-tick gaps in `--vfx-preview --vfx-capture-dir` produce `dtSec > 0.02 s`, invoking `vfx_gpu_sim.comp.slang`'s random age-jitter branch and making `tick_N.png` depend on the capture tick list.

## Decisions

### D1 — Reject CPU → GPU Sub-Emitters at Validation / Cook Time
- In V1, `VfxSubEmitterRule::targetEmitterIndex` must reference a non-Ribbon, `CpuDeterministic` emitter. Both C++ `validateVfxProgram()` and C# `VfxBinaryCompiler.Validate()` reject `GpuCompute` targets consistently (zero silent stranding, zero cross-tier GPU readback complexity in Phase 1).

### D2 — Bounded Coalescing Free-List GPU Pool, Isolated Hot-Reload & SSA RenderGraph State Migration
- `VfxHost` manages GPU particle slots via a pure-CPU `VfxGpuPoolAllocator` with sorted, coalescing free ranges, trailing high-water trimming, and an explicit ceiling (`kDefaultMaxSlots = 262,144` slots).
- Each pool slot records its owning `programHandle` (populated via `VfxSnapshotGpuEmitter::programHandle`). `reloadProgram(handle, ...)` and `releaseProgram(handle)` release only `handle`'s pool slots, keeping all other live GPU programs running undisturbed.
- When `gpuStateBuffer_` must grow while surviving non-reset GPU emitters exist, `VfxHost` keeps surviving emitters at their exact `slotOffset`, moves the prior `gpuStateBuffer_` into `retiredGpuStateBuffer_` for one frame (released on the next frame or `releaseGpuResources()`), and passes `(gpuPrevStateBuffer, gpuPrevStateIncoming, gpuStateMigrateBytes)` on `VfxRenderInput`.
- `Renderer::drawFrame()` performs the device-local `cmd.copyBuffer` inside the existing `vfx_gpu_indirect_reset` RenderGraph pass using two SSA logical resources (`vfx_gpu_state_migrate_src` → `vfx_gpu_state_migrate_dst`, dependency edge into `vfx_gpu_sim`). Surviving emitters keep `forceReset = false`; only newly allocated slots reset. This requires **zero** `Atlantis::RHI`, `Atlantis::VulkanBackend`, or shader changes.

### D3 — Strict 60 Hz V1 Contract & Burst-Only `emitDurationTicks == 0`
- V1 locks `tickHz == 60` in both C++ and C# validators, aligning asset validation with `VfxEvaluator`'s 60 Hz fixed step, `vfx_gpu_sim.comp.slang`'s `lifeTicks / 60.0`, and `--vfx-preview`'s `1/60 s` capture step.
- `emitDurationTicks == 0` disables continuous rate emission (`ratePerSecond`) across C++ CPU simulation, C++ GPU offload scheduling, and C# `VfxCpuSimulator`, matching `VfxModuleRegistry` (`"0 = burst only"`).

### D4 — Early Capability Probe, Automatic CPU Fallback & Split Telemetry
- `RuntimeApplication::initialize()` calls `vfxHost_.configureDeviceCapabilities(device_->computeCapabilities().supported)` prior to the first tick.
- If compute is unsupported or GPU compute resource initialization fails later (`ShaderLoadFailed`, `PipelineInitFailed`), `VfxHost` records `VfxGpuFallbackReason`, permanently disables GPU offload, invokes `VfxEvaluator::fallbackGpuEmittersToCpu()` to deterministically re-evaluate active GPU emitters on CPU, and renders them immediately on the CPU path.
- `VfxSimulationSnapshot` and `VfxRuntimeStats` expose separate `cpuLiveParticles` and `gpuEstimatedLiveParticles` (plus `cpuVisibleParticles`, `gpuEstimatedVisibleParticles`, `gpuFallbackReason`, and pool high-water/capacity/realloc counters) while preserving `liveParticles` = exact CPU count and freezing C ABI `AtlantisVfxStats` (64 B).

### D5 — Per-Tick GPU Replay in `--vfx-preview --vfx-capture-dir` & `--tier` Release Audit
- `--vfx-preview --vfx-capture-dir` executes `app.runFrame()` after every single `stepExactTicks(1U)` (writing PNGs only at requested `--vfx-ticks`), guaranteeing `dtSec = 1/60 s <= 0.02 s` on every GPU compute dispatch and tick-list-invariant captures.
- `Atlantis.Vfx.Cli release-audit` adds optional `--tier <desktop|mobile>` (default `desktop`) so CI or release engineers can enforce mobile budgets directly without breaking existing desktop audits.

## Consequences

- **Positive:** Eliminates unbounded GPU VRAM growth, surviving-effect resets on growth/hot-reload, invisible fallback failures, stale post-clear GPU work, CPU/GPU sub-emitter stranding, and capture non-determinism — with zero RHI, Vulkan backend, shader, `.avfx` v5, or C ABI v1.19 breaks.
- **Negative / Trade-offs:** Per-tick `app.runFrame()` replay inside `--vfx-preview --vfx-capture-dir` renders intermediate ticks before capturing a sparse high tick (e.g., tick 10 executes 11 frames instead of 1), trading negligible offline capture time (~tens of ms) for exact GPU simulation determinism. On the rare frame where `gpuStateBuffer_` grows, the retired previous state buffer stays resident for one frame until the following `prepareForFrame()` / `releaseGpuResources()`.

## Alternatives Considered

- **Compacting surviving emitters during `gpuStateBuffer_` growth:** Rejected because moving `slotOffset` would require per-slot scatter copies instead of a single contiguous `vkCmdCopyBuffer` of `[0, survivingStateHighWater)` and would complicate live debugging. The coalescing free-list with trailing high-water trim already prevents fragmentation growth for steady-state workloads.
- **Supporting arbitrary `tickHz` (`1..240`) in GPU shaders and fixed-step accumulators:** Rejected for V1 because all official assets, templates, and preview paths already standardize on 60 Hz; locking V1 to `60 Hz` removes silent timing divergence cleanly without precluding a future V2 variable-tick spec if ever needed.
