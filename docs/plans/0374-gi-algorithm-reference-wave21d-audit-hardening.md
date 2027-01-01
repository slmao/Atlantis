# Plan 0374: GI Algorithm Reference Wave 21D — Audit Hardening, Geometry Correctness & Strict Gate Integrity

- **Spec:** [Spec 0374](../specs/0374-gi-algorithm-reference-wave21d-audit-hardening.md)
- **ADR:** [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Maintainer joint Spec 0374 + ADR 0404 + Plan 0374 sign-off & implementation authorization (2027-01-01)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 21D ([Spec 0374](../specs/0374-gi-algorithm-reference-wave21d-audit-hardening.md), [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md)): add read-only `rhi::DeviceInfo` provenance and resolve all **4 P0**, **10 P1**, and selected **P2** findings from the independent `aae09844` audit, backed by regression tests for every geometric and adversarial counterexample.

## Milestones / Task Breakdown

1. **M1 — Read-Only `rhi::DeviceInfo` (`P0-4`, R1, ADR 0404 D1):**
   - Add `DeviceInfo` to `src/rhi/include/atlantis/rhi/types.h` and virtual `Device::deviceInfo()` to `src/rhi/include/atlantis/rhi/device.h`.
   - Remove `#if defined(ATLANTIS_PROFILING)` around `detail::driverVersionText()`, store `DeviceInfo` in `VulkanDevice` unconditionally during `createDevice()` (`src/vulkan_backend/src/vulkan_device.{h,cpp}`), and reuse it in the profiling block.
2. **M2 — CPU BVH, Ray-Tracing Core & Lossless/Atomic I/O (`P1-1`, `P1-2`, `P1-4`, `P1-9`, `P2-2`, `P2-7`, R2–R3):**
   - Update `triangle_bvh.{h,cpp}`: ULP-scaled `offsetRayOrigin()`, conservative outward slab bounds in `intersectAabb()`, strict total-order `(t, primitiveId)` `isBetterHit()`, non-finite/subnormal ray guard, and atomic commit in `appendTransformedTriangles()`.
   - Update `triangle_reference.cpp`: compute light geometry/attenuation/cosines from un-offset shading point `p`, tighten shadow `tMax` (`shadowDist * (1 - 1e-7) - 1e-9`), unify secondary bounce `tMin = 1e-6`, and exclude single-sided backfaces from `pureMetalPixels`.
   - Update `gi_reference_io.{h,cpp}`: lossless shortest-round-trip float/double JSON (`std::to_chars`), `direct_mode` and `diagnostics_replay` manifest fields, and reusable atomic staging-directory publish/cleanup helper.
3. **M3 — Runtime Scene Adapter, Reference & Capture CLIs (`P0-1`, `P0-3`, `P0-4`, `P1-3`, `P1-8`, `P1-9`, `P2-2`, `P2-3`, `P2-6`, R1–R3):**
   - Update `catalog_scene.cpp` & `capture_scene.cpp`: filter active area lights first, raise GPU upload cap to `kMaxAreaLights = 16U`, refuse `> 16` active area lights on both CPU and GPU, guard `surface_id <= 2048` in alignment pass, populate `gpuName`/`driverInfo` from `gpu.deviceInfo()`, read back `surfelMetaBuffer` on every captured frame, tag `diagnostics_replay = "independent_replay"`, and publish bundles via atomic staging.
   - Update `reference_scene.cpp`, `reference_main.cpp`, `capture_main.cpp`: unify analytic secondary `tMin = 1e-6`, write `direct_mode`, print valid-`M` luminance mean, reject negative/NaN/Inf `--constant-field`/`--light-scale`/`--partition-thickness` and `width * height` overflow, and publish atomically.
4. **M4 — Python Comparator, Runner & Offline Report Hardening (`P0-2`, `P0-3`, `P0-4`, `P1-3`–`P1-7`, `P1-10`, `P2-1`, `P2-4`, `P2-5`, `P2-8`, R4):**
   - Update `tools/perf/gi_reference/compare.py`: strict JSON/type/duplicate-key parsing (`exit 2`), `--repro` support, lossless `input_id` recomputation & cross-manifest `input` check, full file-ledger verification, built-in `smoke`/`full` expected matrices + `run_manifest.json` enforcement, distinct dual-seed + `direct_mode` + non-black lit reference checks, per-frame `kind`/`variant`/`effective_config` (`screen_probe_enabled==False`, `roma_resolution==96`, strict `bool` vs `int`), required `ww` & mixed-pixel double-weighted `ws` detection, strict `zero_light`/`2×`/`constant_field`/`offscreen_red` controls, full 8-frame `last8` & paired `T90` steady-state checks, strict hardware-matched & metric-complete `--baseline` checks without `+1e-12` slack.
   - Update `tools/perf/gi_reference/run.py`: refuse non-empty `--out` & unknown `--cases`, emit `run_manifest.json`, auto-capture paired `1×` anchor for `--cases controls`, remove 1-px exclusion mask on BVH smoke crosscheck (report full-`M` & interior), preserve subprocess exit codes (`2 → 1 → 3 → 0`), and keep full repro command/stderr logs.
   - Update `tools/perf/gi_reference/report.py`: clean stale PNGs when inputs are absent and support inspecting all captured frames.
5. **M5 — Regression Tests, Verification & PR:**
   - Extend `gi_reference_tests.cpp`, `reference_scene_tests.cpp`, and `test_compare.py` with every audited geometry/CLI/adversarial counterexample.
   - Run C++ tests, Python `unittest`, Windows Release `smoke` & `full`, Debug `ATLANTIS_VVL_FATAL=1` `smoke`, `atlantis_runtime --gate --json`, `run_gi_regression.py --mode headless`, and GitHub Actions Linux CI.

## Files / Modules Touched (expected)

- **New:**
  - `docs/adr/0404-rhi-device-info-and-gi-reference-hardening.md`
  - `docs/specs/0374-gi-algorithm-reference-wave21d-audit-hardening.md`
  - `docs/plans/0374-gi-algorithm-reference-wave21d-audit-hardening.md`
- **Modified (Production — strictly read-only `rhi::DeviceInfo` per ADR 0404 D1):**
  - `src/rhi/include/atlantis/rhi/types.h`
  - `src/rhi/include/atlantis/rhi/device.h`
  - `src/vulkan_backend/src/vulkan_device.h`
  - `src/vulkan_backend/src/vulkan_device.cpp`
- **Modified (Test / Tooling / Docs):**
  - `tests/renderer/diffuse_gi_oracle/triangle_bvh.h`
  - `tests/renderer/diffuse_gi_oracle/triangle_bvh.cpp`
  - `tests/renderer/diffuse_gi_oracle/triangle_reference.cpp`
  - `tests/renderer/diffuse_gi_oracle/gi_reference_io.h`
  - `tests/renderer/diffuse_gi_oracle/gi_reference_io.cpp`
  - `tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp`
  - `tests/runtime/gi_reference/catalog_scene.cpp`
  - `tests/runtime/gi_reference/reference_scene.cpp`
  - `tests/runtime/gi_reference/capture_scene.cpp`
  - `tests/runtime/gi_reference/reference_main.cpp`
  - `tests/runtime/gi_reference/capture_main.cpp`
  - `tests/runtime/gi_reference/reference_scene_tests.cpp`
  - `tools/perf/gi_reference/compare.py`
  - `tools/perf/gi_reference/run.py`
  - `tools/perf/gi_reference/report.py`
  - `tools/perf/gi_reference/test_compare.py`
  - `docs/specs/README.md`
  - `docs/adr/README.md`
- **Explicitly untouched:** All `shaders/`, `src/renderer/`, `src/render_graph/`, `src/runtime/`, `src/world/`, root `CMakeLists.txt`, `.github/workflows/`, Android build scripts, `tests/performance/gi_regression_baseline.json`, and `tests/image_regression/goldens/`.

## Sequencing & Dependencies

`M1` (`rhi::DeviceInfo`) → `M2` (BVH/reference/IO core) → `M3` (runtime CLIs) → `M4` (Python comparator/runner/report) → `M5` (tests, Windows Release/Debug Fatal-VVL, perf gate, Linux CI).

## Verification Checklist

- [ ] **D-01 (`P0-1` Area Lights):** 7th and 16th active area lights render identically on CPU & GPU; 17th active area light fails loudly on both paths.
- [ ] **D-02 (`P0-4` Real Hardware Provenance):** `Device::deviceInfo()` returns real GPU name, driver info, and API version on Windows & Linux `lavapipe`; `compare.py` rejects `"vulkan_device"` / empty GPU or missing/incompatible baseline metrics/hardware.
- [ ] **D-03 (`P1-1`/`P1-2`/`P1-3` Geometry & Ray Core):** `slab` case 22 (`BVH=1, brute=1`), tie-chain (`n=9..64`) permutation invariance, `z=0.99995` near-light occluder blocked, `x=100000` translation wall blocked, atomic `appendTransformedTriangles`, and analytic vs BVH corner `(33, 28)` full-`M` parity (`mismatch = 0`).
- [ ] **D-04 (`P0-2`/`P0-3`/`P1-4`–`P1-10` Adversarial Anti-False-Pass):** All `adversarial` and `real_compare` scenarios fail with expected exit codes (`2` vs `1` vs `3`), including `--cases typo`, subset-as-full, non-empty `--out`, copied seed, camera tamper, unchecked auxiliary binary, deleted alignment/diag/frame, stale manifest after failed rerun, per-frame `active_surfels` (`f1 < f32`), `zero_both_bright`, `unpaired_2x`, `constant_field` single-channel error, `offscreen_red` channel check, `ws=ww=0.5`, incomplete `last8`/`T90`, malformed JSON, and strict threshold boundary.
- [ ] **D-05 (End-to-End & Gates):** Windows Release `smoke` & `full` pass; Debug `ATLANTIS_VVL_FATAL=1` `smoke` passes (`0` VVL errors); `atlantis_runtime --gate --json` passes; `run_gi_regression.py --mode headless` passes; GitHub Actions Linux CI (all 5 checks) passes.

## Rollback Plan

Revert the Wave 21D PR commit(s). Because `Device::deviceInfo()` has a non-breaking default implementation and zero callers outside `atlantis_gi_capture`, reverting restores Wave 21C cleanly with zero impact on any other subsystem.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas:
- Image regression golden diff review: N/A (zero shader/rendering changes).
- Performance gate (`atlantis_runtime --gate --json`): **Required** (`src/rhi/**` and `src/vulkan_backend/**` match `tests/performance/applicability.txt`) — executed on Windows Release and reported in PR.
- Linux CI green verified via GitHub Actions PR workflow (`Docs & Script Hygiene`, `Linux Debug Tier 1 + Tier 2 Fatal VVL`, `Linux Release SDK Tier 3`, `Linux CI Gate`).
