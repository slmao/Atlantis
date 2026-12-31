# Plan 0363: Pure GI Emissive Card Explicit NEE & Voxel Flag Decoupling (Wave 18)

- **Spec:** [Spec 0363](../specs/0363-pure-gi-emissive-card-nee.md)
- **ADR:** [ADR 0396](../adr/0396-pure-gi-emissive-card-nee-and-voxel-flag-decoupling.md)
- **Status:** Approved
- **Author:** AI Agent (Wave 18 proposal)
- **Joint Human Review:** Maintainer joint sign-off on Spec 0363 + ADR 0396 + Plan 0363 (2026-12-31), authorizing implementation through verification and PR

## Objective

Implement Spec 0363 / ADR 0396 (R1–R3): pack Pure GI Emissive Cards into existing `WorldProbeParams[2..7]`, tag their voxels with `kSurfaceVoxelFlagPureGiCard = 4u` in full and incremental voxelizers, add bounded workgroup-parallel Stokes + BOM-DDA NEE with double-counting suppression in `surfel_light.comp.slang`, and verify quality, zero regression, and Fatal-VVL cleanliness.

## Milestones / Task Breakdown

1. **M1 — Runtime Card Packing & Voxel Bit-2 Tagging (R1–R2):**
   - Add `bool isPureGiCard = false;` to `StaticVoxelInstance` (`src/runtime/include/atlantis/runtime/scene_load.h`) and `VoxelMeshInstance` (`src/runtime/src/diffuse_gi_voxelizer.h`).
   - Tag synthetic Pure GI Emissive Card instances in `src/runtime/src/runtime_application.cpp`, and update `populateAreaLightGpuScratch()` to include both Direct and Pure-GI area lights (`(flags & (AffectDirect | AffectGi)) != 0 && intensity > 0`).
   - Propagate `acc.flags |= 4U` (`kSurfaceVoxelFlagPureGiCard`) identically in `voxelizeStaticScene()`, `recenterVoxelScene()`, and `updateIncrementalNearVoxelScene()` (`src/runtime/src/diffuse_gi_voxelizer.cpp`).

2. **M2 — Slang Surface-Cache Strip & Workgroup-Parallel Surfel NEE (R2–R3):**
   - Document `kSurfaceVoxelFlagPureGiCard = 4u` in `shaders/diffuse_gi/roma_common.slang`.
   - Add `stripPureGiCardEmissive` lookup path and `voxelHasPureGiCardFlag()` helper in `shaders/diffuse_gi/roma_trace.slang`.
   - Include `../common/local_light_area.slang` in `shaders/diffuse_gi/surfel_light.comp.slang`; strip bit-2 card emission on hemisphere hits when Pure GI Cards are active; evaluate Stokes `E_unocc` + lockstep stratified BOM-DDA shadow visibility (`<= 4` traces/thread) with horizon clipping and self-shell guard; combine `currIrr = hemisphereIrr + gNeeIrr` and include `lum(gNeeIrr)` in pre-knee instability totals.

3. **M3 — CPU & Fatal-VVL GPU Verification Tests:**
   - Extend `tests/runtime/diffuse_gi_voxelizer_tests.cpp`: full vs incremental dirty-column bit-2 flag parity and non-card isolation.
   - Extend `tests/renderer/diffuse_gi_tests.cpp`: NEE ray-budget schedule (`1..16` cards `<= 4` traces/thread) and Pure GI Card snapshot digest tests.
   - Extend `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` (Section 12): Pure GI Card analytical indirect bounce smoothness, zero direct-light leak, zero double-counting, opaque-baffle BOM-DDA shadow contrast, and intact Specular GI card visibility under Fatal VVL.

4. **M4 — Build, Regression Gate, Hardware Benchmark & Visual Check:**
   - Build Release targets (`build` & `build-prof`) and verify SPIR-V compilation clean.
   - Run `atlantis_runtime_tests` (voxelizer), `atlantis_renderer_tests`, `atlantis_shader_system_tests` (`67/279/21` Desktop, `89/3` Android), and `atlantis_vulkan_backend_gpu_tests "[surfel],[gi_baseline],[diffuse_gi],[specular_gi]"`.
   - Run `tools/perf/run_gi_regression.py --mode full` (`6/6 PASS`), Bistro 1080p High/Medium `surfel_light` P95 parity check, and `atlantis_runtime --gate --applies`.
   - Capture Cornell C3 (`Pure GI Card`), C2 (`Area Direct+GI`), and Bistro Interior via headless C ABI to verify C3 `HP95` reduction (`>= 50%`), intact brightness, soft occluder shadows, and intact metallic sphere reflections.

## Files / Modules Touched (expected)

- `src/runtime/include/atlantis/runtime/scene_load.h`
- `src/runtime/src/diffuse_gi_voxelizer.h`
- `src/runtime/src/diffuse_gi_voxelizer.cpp`
- `src/runtime/src/runtime_application.cpp`
- `shaders/diffuse_gi/roma_common.slang`
- `shaders/diffuse_gi/roma_trace.slang`
- `shaders/diffuse_gi/surfel_light.comp.slang`
- `tests/runtime/diffuse_gi_voxelizer_tests.cpp`
- `tests/renderer/diffuse_gi_tests.cpp`
- `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`
- `docs/specs/0363-pure-gi-emissive-card-nee.md` *(status update upon approval)*
- `docs/adr/0396-pure-gi-emissive-card-nee-and-voxel-flag-decoupling.md` *(status update upon approval)*
- `docs/plans/0363-pure-gi-emissive-card-nee.md` *(status update upon approval)*
- `docs/specs/README.md` & `docs/adr/README.md` *(index updates upon approval)*

## Sequencing & Dependencies

- Prerequisite: Wave 17B ([Spec 0362](../specs/0362-surfel-variance-reliability-and-adaptive-probing.md) / [PR #804](https://github.com/slmao/Atlantis/pull/804), merged at `41e5e01f`) — already on `main`.
- Order: Maintainer joint sign-off on Spec 0363 + ADR 0396 + Plan 0363 → M1 → M2 → M3 → M4 → PR → Human merge.

## Verification Checklist

- [x] Unit tests: `atlantis_runtime_tests "[voxelizer],[light_host]"` (15,754 assertions incl. bit-2 full/incremental parity), `atlantis_renderer_tests` (6,010 assertions), and `atlantis_shader_system_tests` (2,932 assertions; `67/279/21` Desktop, `89/3` Android) pass.
- [x] Headless GPU tests: `atlantis_vulkan_backend_gpu_tests "[surfel],[gi_baseline],[diffuse_gi],[specular_gi]"` pass (484,277 assertions in 11 test cases, Fatal VVL clean `0` errors).
- [x] Hardware regression & timing: `tools/perf/run_gi_regression.py --mode full` passes (`6/6`, `gpu_span_ms p50 = 8.680 ms <= 9.234 ms`); Bistro 1080p High `surfel_light p95 = 0.1066 ms` (`+0.4%` vs W17B `0.1062 ms`) & Medium `p95 = 0.1014 ms` (`+0.4%` vs `0.1010 ms`); VRAM `+0 B`.
- [x] Visual check: Cornell C3 green-wall `HP95` dropped `-50.3%` (`0.0157 -> 0.0078`), `T95 = 0.0108` (`-27%`), mean brightness `0.669 -> 0.662` (`-1.0%`), crisp soft box shadows & intact sphere card reflections; C2 (`HP95 = 0.0000`) & Bistro Interior zero regression.
- [x] Performance gate: `atlantis_runtime --gate --applies` (`applies: true`) checked and recorded honestly in PR.
- [ ] CI: Linux Headless CI green on PR.

## Rollback Plan

Revert the single Wave 18 commit/PR cleanly (`git revert <sha>`); Wave 17B remains completely intact with zero schema, ABI, asset, or layout migration to unwind.

## Definition of Done

Standard [docs/process/definition-of-done.md](../process/definition-of-done.md); no deltas.
