# Plan 0302 — VFX V1-R2 (Batch B): GPU Pool Free-List & State Migration, Isolated Hot-Reload, Early CPU Fallback, 60 Hz / Burst-Only Semantics & Deterministic GPU Capture

- **Status:** Draft
- **Spec:** [Spec 0302](../specs/0302-vfx-v1r2-runtime-gpu-lifecycle.md)
- **ADR:** [ADR 0337](../adr/0337-vfx-gpu-pool-freelist-migration-early-fallback-and-60hz-contract.md)
- **Date:** 2026-12-24

## 1. File List (Hard Scope Ceiling)

### Governance & Architecture Docs
- `docs/specs/0302-vfx-v1r2-runtime-gpu-lifecycle.md` (new)
- `docs/plans/0302-vfx-v1r2-runtime-gpu-lifecycle.md` (new)
- `docs/adr/0337-vfx-gpu-pool-freelist-migration-early-fallback-and-60hz-contract.md` (new)
- `docs/specs/README.md` (mark Spec 0298 merged; register Spec 0302)

### Native C++ Implementation (Zero RHI / Zero Vulkan Backend / Zero Shader / Zero C ABI Changes)
- `src/asset_system/src/vfx_artifact.cpp` (R1: reject sub-emitter targeting `GpuCompute`; R4: lock `tickHz == 60`)
- `src/renderer/include/atlantis/renderer/vfx_particles.h` (R2: additive optional `gpuPrevStateBuffer`, `gpuPrevStateIncoming`, `gpuStateMigrateBytes` on `VfxRenderInput`)
- `src/renderer/src/renderer.cpp` (R2: SSA RenderGraph `copyBuffer` inside `vfx_gpu_indirect_reset` when migrating GPU particle state)
- `src/runtime/include/atlantis/runtime/vfx_evaluator.h` (R2/R3/R5/R7: `programHandle` on `VfxSnapshotGpuEmitter`, split `cpuLiveParticles`/`gpuEstimatedLiveParticles`, `fallbackGpuEmittersToCpu()`)
- `src/runtime/src/vfx_evaluator.cpp` (R3: clear GPU fields in `clearAll()`; R4: burst-only `emitDurationTicks == 0`; R5: `fallbackGpuEmittersToCpu()`; R7: clean CPU/GPU stats without dead overwrite)
- `src/runtime/include/atlantis/runtime/vfx_host.h` (R2/R5/R7: `VfxGpuFallbackReason`, `VfxGpuPoolAllocator`, `configureDeviceCapabilities`, split stats + pool telemetry, `retiredGpuStateBuffer_`)
- `src/runtime/src/vfx_host.cpp` (R2: free-list allocator, cap enforcement, isolated `reloadProgram`/`releaseProgram` slot release, non-destructive `gpuStateBuffer_` migration; R5: early capability gate + automatic CPU fallback on init error; R7: split telemetry)
- `src/runtime/src/runtime_application.cpp` (R5: wire `vfxHost_.configureDeviceCapabilities(device_->computeCapabilities().supported)` during `initialize()`)
- `src/runtime/main.cpp` (R6: per-tick `app.runFrame()` replay during `--vfx-preview --vfx-capture-dir` + `"stepMode": "per_tick_replay"` & split CPU/GPU counts in `vfx_preview_report.json`)

### Managed C# Implementation (Zero New NuGet / Zero MCP Tool Expansion)
- `src/csharp/Atlantis.Vfx.Authoring/VfxBinaryCompiler.cs` (R1: Error `"InvalidSubEmitterTarget"` for `GpuCompute` targets; R4: lock `TickHz == 60`)
- `src/csharp/Atlantis.Vfx.Authoring/VfxCpuSimulator.cs` (R4: burst-only `EmitDurationTicks == 0`)
- `src/csharp/Atlantis.Vfx.Authoring/VfxBatchVerifier.cs` (R7: optional `targetTier` `"desktop"|"mobile"` on `VfxReleaseAuditor.RunReleaseAudit` & `VfxReleaseAuditReport`)
- `src/csharp/Atlantis.Vfx.Cli/Program.cs` (R7: `--tier <desktop|mobile>` option on `release-audit`)

### Tests
- `tests/asset_system/vfx_artifact_tests.cpp` (R1, R4 unit tests)
- `tests/runtime/vfx_host_tests.cpp` (3 `[vfx_review]` regression tests + R2/R5/R7 unit tests)
- `tests/vulkan_backend/vfx_particle_gpu_tests.cpp` (R2 RenderGraph state migration live GPU test with `VVL = 0`)
- `tests/image_regression/vfx_regression_gpu_tests.cpp` (R2/R5 end-to-end `VfxHost` pool growth migration, isolated hot-reload, 40× cycling & `ShaderLoadFailed` CPU fallback live GPU test with `VVL = 0`)
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs` (`zero duration` 10th review test + R1/R4/R7 managed & CLI `--tier` tests)

## 2. Ordered Task Breakdown

1. **T1 — Governance Docs & Regression Tests:** Author Spec 0302, Plan 0302, ADR 0337, update `docs/specs/README.md`, and add the 3 C++ `[vfx_review]` tests and 10th C# `zero duration` test.
2. **T2 — Validation, Simulation Semantics, Split Stats & CLI `--tier`:** Implement R1, R3, R4, and R7 across `vfx_artifact.cpp`, `vfx_evaluator.{h,cpp}`, `VfxBinaryCompiler.cs`, `VfxCpuSimulator.cs`, `VfxBatchVerifier.cs`, and `Atlantis.Vfx.Cli/Program.cs`.
3. **T3 — GPU Pool Free-List, RenderGraph Migration, Isolated Hot-Reload, Early Fallback & Per-Tick Capture:** Implement R2, R5, and R6 across `vfx_particles.h`, `renderer.cpp`, `vfx_host.{h,cpp}`, `runtime_application.cpp`, and `src/runtime/main.cpp`.
4. **T4 — Comprehensive Unit & Live Vulkan GPU Tests:** Add unit tests in `vfx_artifact_tests.cpp`, `vfx_host_tests.cpp`, `Atlantis.Vfx.Tests/Program.cs`, and live Vulkan GPU migration/hot-reload verification in `vfx_particle_gpu_tests.cpp`.
5. **T5 — Full Verification (Debug + Release + Live GPU `VVL = 0` + Managed/Policy/Gate):** Build Debug and Release (`/O2 /W4 /WX`), execute all affected CPU/GPU/C#/Editor/MCP/policy suites sequentially, verify live `--vfx-preview` capture tick-list invariance (`10` vs `0,10` vs `0,5,10`), and check `atlantis_runtime --gate --applies`.

## 3. Verification Checklist (Mapped to Spec 0302)

| Requirement | Verification Check |
|---|---|
| R1 (`CPU -> GPU` sub-emitter rejected) | `atlantis_asset_system_tests "[vfx]"`, `atlantis_runtime_tests "[vfx_review]"`, `Atlantis.Vfx.Tests` (`vfx-review`) |
| R2 (Free-list pool, cap, isolated hot-reload, RenderGraph migration) | `atlantis_runtime_tests "[vfx]"`, `atlantis_vulkan_backend_gpu_tests "[vfx_particle]"` (Debug & Release, `VVL = 0`) |
| R3 (`clearAll` / `setSceneGeneration` clears GPU snapshot) | `atlantis_runtime_tests "[vfx_review]"` |
| R4 (`emitDurationTicks == 0` burst-only & `tickHz == 60`) | `atlantis_asset_system_tests "[vfx]"`, `atlantis_runtime_tests "[vfx_review]"`, `Atlantis.Vfx.Tests` (`vfx-review`), 7/7 `.avfx` v5 SHA-256 parity |
| R5 (Early compute probe & automatic CPU fallback) | `atlantis_runtime_tests "[vfx]"` (`configureDeviceCapabilities(false)` + bad shader path fallback) |
| R6 (Per-tick GPU preview capture determinism) | Live `atlantis_runtime --vfx-preview gpu_ember_storm.avfx --vfx-capture-dir ...` comparing `tick_0010.png` across `--vfx-ticks 10`, `0,10`, `0,5,10` (`VVL = 0`) |
| R7 (Split CPU/GPU stats & `release-audit --tier`) | `atlantis_runtime_tests "[vfx]"`, `Atlantis.Vfx.Tests`, CLI `release-audit --tier desktop` (7/7 pass) & `--tier mobile` (5/7 pass, 2 budget fail) |
| Non-regression & Governance | `atlantis_image_regression_gpu_tests "[vfx_regression]"` (Debug & Release) + full Debug, `atlantis_runtime_capi_tests "[entity_lifecycle]"` (Debug & Release), `ctest -R "^csharp:" -E "live|window"`, `Atlantis.Editor`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests` (default + `--vfx-mcp`), `check_editor_app_packages`, `check_csharp_rules`, markdown link check, `git diff --check` |
