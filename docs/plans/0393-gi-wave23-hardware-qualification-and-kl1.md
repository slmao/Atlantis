# Plan: Diffuse GI Wave 23 Hardware Qualification, Multi-Area-Light Stress Fixture & KL-1 Accuracy (Wave 23 PR C)

- **Spec:** [Spec 0393](../specs/0393-gi-wave23-hardware-qualification-and-kl1.md)
- **ADR:** None (operates within ADR 0401, ADR 0404, ADR 0416)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Approved (2027-01-02; Option 1 — committed AMD baseline kept read-only; renumbered `0392 -> 0393` after PR #840 claimed `0392`)

## Objective

Deliver Wave 23 PR C (`P1-7`, `P2-5`, `C11`–`C15`, `C21`–`C24`) on merged `main` (`d8764490`): KL-1 & baseline docs correction, `0/1/4/8/16` multi-area-light GPU stress fixture (`C23`), and complete RX 7900 XT quality/repeatability/multi-resolution/3-way reference & 1080p Bistro interleaved A/B qualification evidence.

## Milestones / Task Breakdown

1. **C0 — KL-1 & Baseline Documentation (`R1`, `P2-5`):**
   - Update `docs/architecture/gi_reference_known_limitations.md` (separate legacy `S-ROMA +13.1%–+13.5%` vs current AMD `−9.67%`, model `3.08 m / 0.0642 m` vs shipped PBR `2.8 m / 0.05833 m`, coupled mechanism attribution, non-PBR W-only counterexample, HTML/JSON scope parity).
   - Update `tests/performance/gi_reference_baselines/README.md` (separate relative regression vs legacy absolute targets, 3-way cross-measurement protocol on `ref_digest` change).
2. **C1 — Multi-Area-Light GPU Correctness & Stress Fixture (`R2`, `P1-7`, `C23`):**
   - Add `Spec 0393 C23` test case in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` covering `0/1/4/8/16` active rectangular area lights across `64³/96³/128³` cubic and `16×8×16 m` non-cubic grids (axial near-occluder, open long-diagonal `3n`, interleaved occluders, zero downgrade/overflow/non-finite output, monotonic unoccluded energy, Fatal VVL + Sync clean, `lavapipe`-fast).
   - Record RX 7900 XT GPU timings (`0/1/4/8/16` lights) separately from functional validation.
3. **C2 — RX 7900 XT Quality, Repeatability, Multi-Resolution & 3-Way Qualification (`R3`, `C11`–`C15`):**
   - Build Release (`d8764490`) + temporary `4f500eba` reference binary for exact 3-way comparison (`old GPU + old Ref`, `new GPU + old Ref`, `new GPU + new Ref`).
   - Run `C11` (3× `full --baseline ... --require-baseline`), `C12` (5× PBR `S-ADAPT` at `80×60` & `320×240` with f25..32 byte digests), `C13` (`1920×1080` + `320×180` 16:9), `C14` (dark-pixel audit across 3 rooms + all PBR resolutions), and `C15` (relative + legacy absolute + `320×240` vs `maxSteps = 512` check).
   - Apply maintainer's chosen baseline disposition (default Option 1: keep committed AMD baseline untouched).
4. **C3 — Windows Profiling & Interleaved Bistro 1080p A/B (`R3`, `C21`, `C22`, `C24`):**
   - Build clean profiling binaries (`ATLANTIS_PROFILING=ON`, `TRACY=OFF`, no VVL) for pre-PR-B (`4f500eba`) and post-PR-B (`d8764490`).
   - Run `C21` (`--gate --applies`, `--gate --json`, `run_gi_regression.py --mode full`), `C22` (5-round balanced interleaved 1080p Bistro Deferred `ProbeSurfel` & `ProbeHybrid` with per-pass p50/p95/p99 and paired deltas), and compile `C24` cross-platform matrix.
5. **C4 — Verification, Docs Index & PR C:**
   - Run all unit/GPU tests (Fatal VVL + Sync), `test_compare.py` (`20/20`), `git diff --check`, CRLF & Markdown link checks.
   - Flip Spec/Plan 0393 to `Approved`, update `docs/specs/README.md`, push, open PR C with complete `C11`–`C24` evidence table (using the Wave 23 handoff template), and verify 5/5 Linux CI green.

## Files / Modules Touched (expected)

- `docs/architecture/gi_reference_known_limitations.md`
- `tests/performance/gi_reference_baselines/README.md`
- `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`
- `docs/specs/0393-gi-wave23-hardware-qualification-and-kl1.md`
- `docs/plans/0393-gi-wave23-hardware-qualification-and-kl1.md`
- `docs/specs/README.md`
- *(Only if maintainer explicitly authorizes Option 2 baseline refresh: `tests/performance/gi_reference_baselines/amd-radeon-rx-7900-xt-win-x64-release.json` and `APPROVED_BASELINES` in `tools/perf/gi_reference/compare.py`)*

## Sequencing & Dependencies

Depends on merged PR A ([Spec 0389](../specs/0389-gi-reference-gate-integrity.md), `4f500eba`) and merged PR B ([Spec 0391](../specs/0391-diffuse-gi-deterministic-rotation-dda-spawn-and-tests.md), `d8764490`).

## Verification Checklist

- [x] `R1` (`P2-5`): KL-1 & baseline README updated accurately; HTML/JSON KL-1 scope unchanged; `test_compare.py` `20/20` pass.
- [x] `R2` (`C23`): `0/1/4/8/16` multi-area-light GPU fixture passes on RX 7900 XT (Fatal VVL + Sync) and Linux `lavapipe` CI; hardware timings recorded.
- [x] `C11`–`C15`: 3× `full` + 3-way cross-comparison, 5× PBR `80×60` & `320×240` repeatability, `1920×1080` + `320×180`, dark-pixel audit, and relative/absolute/`maxSteps=512` check recorded honestly.
- [x] `C21`–`C24`: Official Bistro `--gate`, `run_gi_regression.py --mode full`, 5-round balanced interleaved 1080p `ProbeSurfel`/`ProbeHybrid` A/B (`4f500eba` vs `d8764490`), and cross-platform matrix recorded honestly.
- [x] Hygiene & CI: `git diff --check` clean, `docs/specs/README.md` pure CRLF, all links valid, 5/5 Linux CI green.

## Rollback Plan

Revert the PR commit; zero production shader/renderer/runtime/ABI changes.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md).
