# Spec: Diffuse GI Wave 23 Hardware Qualification, Multi-Area-Light Stress Fixture & KL-1 Accuracy (Wave 23 PR C)

- **Status:** Approved (Joint human review 2027-01-02; Option 1 — committed AMD baseline kept read-only; renumbered `0392 -> 0393` after PR #840 claimed `0392`)
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0393](../plans/0393-gi-wave23-hardware-qualification-and-kl1.md)
- **Related ADR(s):** None (operates strictly inside [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md), [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md), and [ADR 0416](../adr/0416-bitmap-cursor-surfel-rotation-exact-dda-and-frozen-diag-scope.md); zero production shader, renderer, VRAM, or C ABI changes)

## Summary

Completes the final leg of the Wave 23 GI audit remediation plan (**PR C** — `P1-7`, `P2-5`) on top of merged PR A ([Spec 0389](0389-gi-reference-gate-integrity.md)) and PR B ([Spec 0391](0391-diffuse-gi-deterministic-rotation-dda-spawn-and-tests.md), `d8764490`):
1. Corrects [KL-1 documentation](../architecture/gi_reference_known_limitations.md) and [baseline documentation](../../tests/performance/gi_reference_baselines/README.md) to separate absolute quality targets, legacy observations, and relative regression verdicts (`P2-5`).
2. Adds a dedicated GPU stress & correctness fixture (`C23`) exercising `0/1/4/8/16` active rectangular area lights across `64³/96³/128³` (axial near-occluder, open long-diagonal, interleaved occluders, and `16×8×16 m` non-cubic grids) in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` (`P1-7`).
3. Executes and records the full RX 7900 XT hardware qualification campaign (`C11`–`C15` quality/repeatability/multi-resolution/dark-pixel/3-way reference comparison + `C21`–`C24` Bistro official gate, 5-round balanced interleaved 1080p `ProbeSurfel`/`ProbeHybrid` A/B, multi-area-light timings, and honest cross-platform matrix).

## Motivation / Problem Statement

1. **KL-1 documentation drift (`P2-5`):** [gi_reference_known_limitations.md](../architecture/gi_reference_known_limitations.md) cites legacy `S-ROMA +13.1%–+13.5%` without separating it from current AMD `−9.67%`, conflates the `3.08 m` (`h = 0.0642 m`) CPU model with shipped `pbr_material_demo` (`2.8 m`, `h = 0.05833 m`), and needs explicit separation of absolute targets (`±15%` at `80×60`, `+25%` at `320×240`) vs relative regression gating.
2. **Untested multi-area-light scaling (`P1-7`):** Bistro has `0` rectangular area lights, leaving `light_surfaces` and Surfel NEE scaling at `0/1/4/8/16` active rectangular lights across `64³/96³/128³` and non-cubic grids unverified on hardware.
3. **Post-PR-B RX 7900 XT qualification & `ref_digest` disposition (`C11`–`C15`, `C21`–`C24`):** PR B (`Spec 0391`) introduced bitmap-cursor surfel rotation, exact slab-clipped BOM-DDA, sequential `surfelStableKey`, and edge-only CPU bounce pullback (`P2-2`), which shifts `ref_digest` on all 5 `full` cases (`ref_mean_Y` delta `< 8 ppm`). Hardware repeatability, multi-resolution PBR diagnostics, 1080p Bistro A/B cost of `surfel_tile_prefix` stage 1, and a clean 3-way comparison (`old GPU + old Ref`, `new GPU + old Ref`, `new GPU + new Ref`) are required before any baseline disposition.

## Goals

- Correct [gi_reference_known_limitations.md](../architecture/gi_reference_known_limitations.md) and [tests/performance/gi_reference_baselines/README.md](../../tests/performance/gi_reference_baselines/README.md) with exact model vs shipped numbers, legacy vs current AMD `S-ROMA`, coupled mechanism caveats, non-PBR W-only counterexample, and zero metric/exit-code impact (`R1`).
- Add `C23` multi-area-light (`0/1/4/8/16`, `64³/96³/128³`, axial/diagonal/interleaved/`16×8×16 m` non-cubic) GPU correctness & stress test in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` verified under Fatal VVL + Sync Validation and `lavapipe` CI (`R2`).
- Execute and report `C11`–`C15` (3× `full` gated/3-way comparison, 5× PBR `80×60` & `320×240` repeatability, `1920×1080` + `320×180` 16:9 check, dark-pixel audit, independent relative + absolute + `maxSteps=512` check) and `C21`–`C24` (official Bistro `--gate --json`, 5-round interleaved 1080p `ProbeSurfel`/`ProbeHybrid` pre-PR-B `4f500eba` vs post-PR-B `d8764490` A/B, `C23` hardware timings, and honest Linux/Windows/Android platform matrix) (`R3`).

## Non-Goals

- **No silent baseline creation or refresh:** Committed `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json` and `APPROVED_BASELINES` stay **untouched by default** (reporting honest `Exit: 3` from PR B's `P2-2` `ref_digest` change alongside the 3-way cross-measurement) unless explicitly authorized by the maintainer in Human Review.
- No production shader, renderer, runtime, VRAM, descriptor, or C ABI changes.
- No fake hardware sign-off for untested Android devices or bypassed Bistro `--idle-wait`.

## Requirements

### Functional

- **R1 (`P2-5` — KL-1 & Baseline Documentation Correction):**
  - Update [gi_reference_known_limitations.md](../architecture/gi_reference_known_limitations.md): label `S-ROMA +13.1%–+13.5%` explicitly as legacy pre-Spec-0385/0387 observation alongside current AMD `−9.67%`; state CPU model `half_extent = 3.08 m` (`96³` `h = 0.0642 m`) vs shipped `pbr_material_demo` `2.8 m` (`h = 0.05833 m`); describe coupled voxel-shell, probe-grid, surface-cache, angular-sampling, and low-res radius-smoothing effects with unattributed residual; document non-PBR `W-only` counterexample (`cornell/front W-ROMA` `+0.47%` bias, KL-1 inapplicable); confirm HTML/JSON/MD KL-1 scope alignment with zero exit-code/metric change.
  - Update [tests/performance/gi_reference_baselines/README.md](../../tests/performance/gi_reference_baselines/README.md) to separate relative regression verdicts from historical absolute targets and document the 3-way cross-measurement requirement whenever `ref_digest` changes.
- **R2 (`P1-7 / C23` — Multi-Area-Light GPU Correctness & Stress Fixture):**
  - Add a Catch2 `[vulkan_backend][diffuse_gi][surfel][gpu]` test in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` running `0`, `1`, `4`, `8`, and `16` genuinely active rectangular area lights (`kAreaLightFlagAffectGi | kAreaLightFlagTwoSided`) across `64³`, `96³`, `128³` cubic grids and a `16×8×16 m` non-cubic grid, covering:
    - axial near-occluder shadow cut-off,
    - open long-diagonal reach (past `1.5n` via `3n` shadow cap),
    - interleaved occluders verifying shadow visibility agreement with exact `B2` BOM-DDA,
    - zero voxelizer/cache downgrade, zero `surfelMeta[12]` tile overflow, zero non-finite pixels, monotonic lit energy (`0 < 1 < 4 <= 8 <= 16` on unoccluded receiver), and Fatal VVL + `VK_LAYER_VALIDATE_SYNC=1` cleanliness.
  - Keep functional/timing execution separate from any instrumentation counts; report RX 7900 XT hardware GPU timings for `0/1/4/8/16` lights (`light_surfaces` & `surfel_light` / total frame) in PR evidence.
- **R3 (`C11`–`C15` & `C21`–`C24` — RX 7900 XT Hardware Qualification & Performance Evidence):**
  - **C11:** Run 3× fresh `run.py --profile full --baseline ... --require-baseline` on RX 7900 XT (`win-x64` Release, Fatal VVL + Sync) on `d8764490`, plus 3-way cross-measurement (`old GPU + old Ref` = committed `ea2c33ed`, `new GPU + old Ref` = `d8764490` GPU vs `4f500eba` Ref, `new GPU + new Ref` = `d8764490` full). Verify 20 unique rows, 3 controls, 1 T90, `Tool: pass`, `Reference: ok`, and exact failure/compatibility breakdown.
  - **C12:** Run 5× fresh-process `pbr_material_demo/active` `S-ADAPT` at `80×60` and `320×240`; report f25..32 GI SHA-256 byte digests, `max_px_diff`, Bias range, NRMSE, `U`, coverage, active surfels, and dark pixels.
  - **C13:** Run `pbr_material_demo/active` at `1920×1080` paired with `320×180` (`16:9`), reporting mask counts, FOV alignment, dual-seed `U`, Bias, and NRMSE.
  - **C14:** Report dark-pixel count (`ws > 0.5 && GPU Y < 0.002 && Ref Y > 0.01`) and exact-zero count across all 3 room scenes (`0` required) and PBR at `80×60`, `320×240`, `320×180`, `1920×1080`.
  - **C15:** Report relative regression and legacy absolute targets (`80×60` `±15%`, `320×240` `+25%`) side-by-side without hiding breaches, plus `320×240` vs `maxSteps = 512` continuation parity check (`<= 5%` mean diff).
  - **C21:** Run `atlantis_runtime --gate --applies` (on `4f500eba..d8764490`) + `--gate --json` on clean `build-prof` (`ATLANTIS_PROFILING=ON`, `TRACY=OFF`, no VVL) + `run_gi_regression.py --mode full`; preserve exact raw verdict (including `exit 5 incomparable` on driver `2.0.416` vs `2.0.424`).
  - **C22:** Run 5-round balanced interleaved 1080p Bistro Deferred `ProbeSurfel` and `ProbeHybrid` A/B comparing pre-PR-B (`4f500eba`) vs post-PR-B (`d8764490`), reporting p50/p95/p99 and per-round paired deltas for `gpu_busy`, `gpu_span`, CPU, `light_surfaces`, `surfel_spawn`, `surfel_maintain`, `surfel_tile_prefix`, `surfel_light`, and `screen_probe_update`.
  - **C24:** Report honest cross-platform matrix (Linux `lavapipe` functional/sync, Windows RX 7900 XT quality/perf, Android explicit untested/scope status).

### Non-functional

- `+0 B` production VRAM, `+0` production shader changes, `+0` C ABI changes.
- `C23` GPU test must run fast enough to pass inside Linux Debug `lavapipe` CI (`< 30 s` on CPU software Vulkan).

## Architectural Impact

None — documentation updates, GPU test fixture (`C23`), and hardware verification/evidence only. No ADR required.

## Testing & Verification Plan

- Windows Release (RX 7900 XT, Fatal VVL + `VK_LAYER_VALIDATE_SYNC=1`): `atlantis_vulkan_backend_gpu_tests "[diffuse_gi][surfel]"` (including `C23`), `atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"`, `test_compare.py` (`20/20`), `run_gi_regression.py --mode full`, and full `C11`–`C15` + `C21`–`C24` qualification campaign.
- Docs & CI: `git diff --check`, pure CRLF on `docs/specs/README.md`, relative Markdown link check, and 5/5 Linux CI green.

## Risks & Open Questions

- **Baseline Disposition (Resolved — Option 1 Approved 2027-01-02):** Committed `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json` and `APPROVED_BASELINES` remain untouched and read-only; PR C reports the honest `Exit: 3` (`ref_digest` delta from PR B `P2-2`) alongside the 3-way cross-measurement (`old GPU + old Ref`, `new GPU + old Ref`, `new GPU + new Ref`), causal `P2-3` attribution, and `3/3` reproducible `full` runs.
- **Risk (`C23` runtime on Linux `lavapipe`):** Evaluating `16` lights at `128³` on software Vulkan can be slow if run over many frames at large viewport. Mitigation: use compact `64×48` viewport and focused 4-frame capture per configuration so `C23` completes cleanly in `< 15 s` on `lavapipe` while still exercising full `64³/96³/128³` and `16×8×16 m` BOM grids and `0/1/4/8/16` lights.
