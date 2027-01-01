# Spec 0374: GI Algorithm Reference Wave 21D — Audit Hardening, Geometry Correctness & Strict Gate Integrity

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0374](../plans/0374-gi-algorithm-reference-wave21d-audit-hardening.md)
- **Approval:** Maintainer joint Spec 0374 + ADR 0404 + Plan 0374 sign-off (2027-01-01)
- **Related ADR(s):** [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md) (extends [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Hardens the Wave 21A–21C GI Algorithm Reference harness ([Specs 0369–0371](0371-gi-algorithm-reference-wave21c-automation-report-ci.md)) by fixing all **4 P0**, **10 P1**, and selected **P2** findings from the independent `aae09844` audit so the suite can safely serve as an automated regression gate before freezing any hardware baseline. Adds minimal read-only `rhi::DeviceInfo` provenance ([ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md)) and converts every audited geometric and adversarial counterexample into permanent C++/Python regression tests.

## Motivation / Problem Statement

Independent verification at `aae09844` confirmed the linear radiometry contract and reproduced the real production `pbr_material_demo` `S-ADAPT +30%` over-brightening behavior, but uncovered concrete false-pass and precision bugs across GPU light upload (`6` vs `16` area lights), ray-origin/shadow-segment/BVH-slab math, secondary-ray `tMin` parity, manifest integrity, missing-item/duplicate-seed/baseline validation, per-frame Surfel readback, and CLI exit-code handling. Fixing these defects is a prerequisite to approving any hardware GI baseline.

## Goals

- Close all **4 P0** blockers (`P0-1` area-light cap `16U` & overflow refusal, `P0-2` expected-item completeness & `--out` isolation, `P0-3` distinct dual-seed / `direct_mode` / non-black lit reference, `P0-4` real `rhi::DeviceInfo` GPU/driver metadata & strict baseline completeness/schema validation).
- Close all **10 P1** correctness and anti-false-pass gaps (`P1-1` ULP origin offset / shading-point geometry / tight shadow `tMax`, `P1-2` conservative BVH slab bounds & total-order `(t, primitiveId)` tie-break, `P1-3` unified secondary `tMin` removing the 1-px crosscheck mask, `P1-4` lossless float JSON + `input_id` recomputation + full file-ledger verification, `P1-5` per-frame config & required `ww`/mixed `ws` double-weight checks, `P1-6` strict `zero_light`/`2×`/`constant_field`/`offscreen_red` controls, `P1-7` full 8-frame `last8` & strict `T90` steady-state pairing, `P1-8` per-frame `active_surfels`/`surfel_overflow` readback & replay labeling, `P1-9` atomic staging publish, `P1-10` accurate `2 → 1 → 3 → 0` exit codes & `--repro` hygiene).
- Close low-cost **P2** edge cases (`P2-1` strict threshold comparison without `+1e-12` slack, `P2-2` backface exclusion from `pureMetalPixels` & valid-`M` CLI luminance reporting, `P2-3` `RGBA16F` `surface_id <= 2048` guard, `P2-4` stale PNG cleanup & multi-frame `report.py` support, `P2-5` non-truncated `repro.json` tails & `smoke` BVH `128 spp` spec alignment, `P2-6` negative/NaN `--constant-field` & `width*height` overflow rejection, `P2-7` atomic `appendTransformedTriangles`, `P2-8` `screen_probe_enabled`/`roma_resolution==96`/strict `bool` vs `int` config checks).

## Non-Goals

- Modifying production rendering shaders, `ProbeSurfel` adaptive supplementation math (`pbr_material_demo` `+30%` investigation is a separate follow-up task), VRAM budgets, C ABI, or goldens/baselines.
- Freezing or committing an approved hardware GI quality baseline JSON in this PR.
- Adding third-party C++ or Python dependencies.

## Requirements

### Functional

- **R1 — Read-Only `rhi::DeviceInfo` (`P0-4`, [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md) D1):**
  - `atlantis::rhi::Device::deviceInfo()` returns `DeviceInfo{gpuName, driverInfo, apiVersion, vendorId, deviceId}` populated unconditionally in `VulkanDevice` from core `VkPhysicalDeviceProperties`.
  - `atlantis_gi_capture` writes `gpu.deviceInfo().gpuName` and `gpu.deviceInfo().driverInfo` into `generation.gpu_name` and `generation.driver_info` (never `"vulkan_device"` or empty strings on real GPU runs).
- **R2 — Area-Light Cap & Geometry / Ray-Tracing Correctness (`P0-1`, `P1-1`, `P1-2`, `P1-3`, `P2-2`, `P2-3`, `P2-6`, `P2-7`):**
  - **Area Lights (`P0-1`):** Filter active (`radiance > 0`) area lights before counting; raise GPU upload limit in `capture_scene.cpp` from `6U` to `atlantis::renderer::kMaxAreaLights` (`16U`); fail explicitly on both CPU and GPU loaders if active area lights exceed `kMaxAreaLights`.
  - **Ray Origin & Shadow Segment (`P1-1`):** Replace linear `1e-5 * |coord|` offset in `offsetRayOrigin()` with FP64 ULP-scaled self-intersection offset (`1e-6 + 64 * eps * max(1, |coord|)`); evaluate all area/point/directional geometric terms (`dist`, `distSq`, `wi`, `cosRecv`, `cosEmit`, `atten`, `wRange`) at the un-offset shading point `p`; tighten shadow `tMax` to `shadowDist * (1.0 - 1e-7) - 1e-9` from offset `origin` to light sample point.
  - **BVH Slab & Tie-Break (`P1-2`, `P2-7`):** Apply conservative outward endpoint tolerance in `intersectAabb()` (`farT < tMin * (1 - 1e-12) - 1e-15 || nearT > tMax * (1 + 1e-12) + 1e-15`); replace non-transitive `isBetterHit()` tolerance with strict total-order `(t, primitiveId)` so BVH and brute-force are order- and permutation-invariant; reject non-finite/subnormal degenerate ray directions cleanly; make `appendTransformedTriangles()` commit atomically on success only.
  - **Secondary `tMin` Parity (`P1-3`):** Unify secondary bounce ray `tMin = 1e-6` between analytic Cornell and BVH integrators; `run.py` BVH smoke cross-check evaluates full mask `M` (no 1-px exclusion workaround) while also reporting interior metrics.
  - **CLI & Precision Guards (`P2-2`, `P2-3`, `P2-6`):** Reject negative/NaN/Inf `--constant-field`, `--light-scale`, `--partition-thickness`, and `width * height` overflow; guard alignment `surface_id <= 2048` (`RGBA16F` exact integer ceiling); exclude single-sided backfaces from `pureMetalPixels` and report valid-`M` mean luminance in CLI output.
- **R3 — Lossless Manifest, Per-Frame Observability & Atomic Staging (`P0-3`, `P1-4`, `P1-8`, `P1-9`):**
  - Format all manifest floats/doubles with exact shortest IEEE-754 decimal round-trip (`std::to_chars`); record `generation.direct_mode` (`"analytic"` | `"cornell-grid4"` | `"area-mc"`) and `generation.diagnostics_replay` (`"independent_replay"`).
  - Read back `surfelMetaBuffer` (`active_surfels`, `surfel_overflow`) on EVERY captured frame in `capture_scene.cpp` (never copying `stopFrame` counts onto earlier frames).
  - Stage each leaf capture/reference/alignment directory in a sibling `.tmp_*` directory and publish atomically; on error, clean staging and remove any stale `manifest.json` at the target leaf.
- **R4 — Expected-Item Completeness, Anti-False-Pass & Strict Baseline / Exit Codes (`P0-2`, `P0-3`, `P0-4`, `P1-4`–`P1-7`, `P1-10`, `P2-1`, `P2-4`, `P2-5`, `P2-8`):**
  - **Run Isolation & Expected Manifest (`P0-2`, `P2-5`):** `run.py` refuses non-empty `--out` and unknown `--cases` tokens (exit `2`), writes `run_manifest.json` with every expected target, preserves full stderr/stdout diagnostics in `repro.json`, and aligns `smoke` BVH cross-check at `40×30`, `128 spp` (explicitly matching implementation). `compare.py` enforces built-in `smoke`/`full` completeness matrices + `run_manifest.json`, rejecting missing cases, frames, alignment, diagnostics, controls, `T90`, or subsets evaluated as `full`.
  - **Integrity & Dual-Seed Guards (`P0-3`, `P1-4`):** `compare.py` recomputes `input_id` bit-for-bit from `manifest["input"]`, cross-checks canonical `input` fields across ref/gpu/alignment, verifies byte length/finiteness/FNV-1a of EVERY file in `manifest["files"]`, enforces two distinct `generation.seed` values matching folder names (and distinct `gi.f32.bin` digests on lit scenes), enforces identical `direct_mode` across paired seeds, and fails lit scenes (`light_scale > 0` with active lights) when CPU reference is all-black (`ref_mean_Y <= 1e-8`).
  - **Per-Frame Config, Diagnostics & Controls (`P1-5`, `P1-6`, `P1-7`, `P2-8`):** Validate `kind`, `variant`, `frame`, and `effective_config` (including `screen_probe_enabled == False`, `roma_resolution == 96`, strict `bool` vs `int`) on EVERY captured frame; require `ww.f32.bin` when diagnostics are expected; detect mixed-pixel (`ws = ww = 0.5`) double-weighted `ws` anomalies without bright-world false positives. Enforce strict controls: `zero_light` requires both `ref` and `gpu` `<= 1e-5` and no fallback; `2×` requires paired `1×` anchor at matching frame/variant (`run.py --cases controls` auto-captures the paired `1×` anchor); `constant_field` checks per-channel RGB within `max(0.01, 0.02 * exp)`; `offscreen_red` asserts `mean_R > mean_G && mean_R > mean_B`. Require full 8-frame trailing window (`f0025..f0032` on 32-frame runs) for `last8`, paired steady-state `Y1` (no self-final fallback), per-frame `T90` config validation, and complete post-step frames `17..32`.
  - **Baseline, Exit Codes & Report (`P0-4`, `P1-10`, `P2-1`, `P2-4`):** Strictly validate JSON schemas/types and duplicate keys across manifests/`repro.json`/`--baseline` (zero unhandled tracebacks — clean exit `2`); reject empty/`"vulkan_device"` GPU names; under `--baseline`/`--require-baseline`, require every applicable metric (`rgb_nrmse`, `luminance_bias`, `contact_mae_over_W`, `dark_excess_mean`, `static_jitter_over_W`, `T90`) and hardware metadata (`gpu_name`, `driver_info`) to be present and compatible; remove `+1e-12` threshold slack (`P2-1`); preserve exact `2 → 1 → 3 → 0` exit codes in `run.py` and support `--repro` in `compare.py`; clear stale PNGs on missing files and allow frame inspection across all captured frames in `report.py`.

### Non-functional

- **Performance:** Zero rendering overhead (`DeviceInfo` populated once at `createDevice()`). `atlantis_runtime --gate --json` verified clean per `tests/performance/applicability.txt`.
- **Portability:** Pure C++20 stdlib + pure Python 3.10+ stdlib; Linux Stage 1 headless & Fatal VVL (`DISPLAY` unset) compatible.

## Proposed Design

1. **RHI + Vulkan Backend (`src/rhi/include/atlantis/rhi/{types.h,device.h}`, `src/vulkan_backend/src/vulkan_device.{h,cpp}`):** Add `DeviceInfo`, `Device::deviceInfo()`, and unconditional population in `createDevice()`.
2. **CPU Ray-Tracing Core & I/O (`tests/renderer/diffuse_gi_oracle/{triangle_bvh.{h,cpp},triangle_reference.cpp,gi_reference_io.{h,cpp}}`):** Fix ULP origin offset, shading-point light evaluation, tight shadow `tMax`, conservative AABB slab bounds, strict `(t, primitiveId)` total-order tie-break, atomic triangle append, lossless `std::to_chars` JSON, `direct_mode`/`diagnostics_replay` fields, and atomic staging directory publish.
3. **Runtime Scene/Capture/Reference CLIs (`tests/runtime/gi_reference/{catalog_scene.cpp,reference_scene.cpp,capture_scene.cpp,reference_main.cpp,capture_main.cpp}`):** Align area light limit to `kMaxAreaLights = 16U` with overflow refusal, unify analytic/BVH secondary `tMin = 1e-6`, read `gpu.deviceInfo()` and per-frame `surfelMetaBuffer`, guard `surface_id <= 2048` and CLI input bounds, and use atomic staging publish.
4. **Python Tooling (`tools/perf/gi_reference/{compare.py,run.py,report.py}`):** Enforce expected-item manifests, lossless `input_id` recomputation, full file ledger checks, dual-seed distinctness, strict controls/`last8`/`T90`/baseline validation, exact exit codes, and multi-frame/clean PNG `report.py`.
5. **Regression Tests (`tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp`, `tests/runtime/gi_reference/reference_scene_tests.cpp`, `tools/perf/gi_reference/test_compare.py`):** Port every audited counterexample (`slab`, `geometry` tie-chain/occluder/translation, `corner` crease parity, 7/16/17 area lights, `DeviceInfo` non-empty, per-frame surfel meta, and all `adversarial`/`real_compare` false-pass tests).

## Architectural Impact

Adds one non-breaking read-only metadata struct (`atlantis::rhi::DeviceInfo`) and virtual getter (`atlantis::rhi::Device::deviceInfo()`) implemented in `VulkanDevice` — documented and governed by **[ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md)**. All remaining changes stay strictly within the existing test/tooling boundary ([ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md)). Zero changes to shaders, RenderGraph, Renderer, Runtime, Android build scripts, workflows, or baselines.

## Alternatives Considered

See [ADR 0404](../adr/0404-rhi-device-info-and-gi-reference-hardening.md#alternatives-considered).

## Testing & Verification Plan

- **C++ Core & Geometry Counterexamples:** `atlantis_gi_reference_tests` covering `slab` endpoint case 22, tie-chain permutations (`n = 9..64`), `z = 0.99995` near-light occluder, `x = 100000` translation wall occlusion, atomic `appendTransformedTriangles`, lossless JSON round-trip, and staging cleanup on failure.
- **C++ Runtime Scene & Device Provenance:** `atlantis_gi_reference_scene_tests` covering `7`/`16` active area lights and `17` overflow refusal, `corner` analytic vs BVH crease parity (`mismatch == 0`), `Device::deviceInfo()` non-empty GPU/driver fields, per-frame `active_surfels` (`f1 < f32`), and CLI negative/NaN/overflow rejections.
- **Python Adversarial & Negative Suite:** `python3 -m unittest discover -s tools/perf/gi_reference -p 'test_*.py' -v` covering every counterexample from `adversarial.log` and `real_compare.log` (subset-as-full, `--cases typo`, copied seed, camera tamper, unchecked auxiliary binary, deleted alignment/diag/frame, missing baseline metrics, duplicate/malformed JSON, `zero_both_bright`, `unpaired_2x`, mixed `ws=ww=0.5`, strict threshold boundaries, exit-code separation).
- **End-to-End Windows Release + Debug Fatal-VVL + Performance Gate + Linux CI:**
  - Release `run.py --profile smoke` and `run.py --profile full` (verifying real `gpu_name`/`driver_info`, `f1` vs `f32` surfel progression, full-`M` BVH crosscheck, and `controls` paired `1×`).
  - Debug `ATLANTIS_VVL_FATAL=1` `run.py --config Debug --profile smoke` (`0` VVL errors/warnings).
  - `atlantis_runtime --gate --json` (required because `src/rhi/**` and `src/vulkan_backend/**` match `tests/performance/applicability.txt`).
  - `run_gi_regression.py --mode headless` and full GitHub Actions Linux CI (5/5 checks green).

## Risks & Open Questions

- **Strict `smoke` BVH full-`M` parity on Mesa `lavapipe` vs Windows:** Unifying secondary `tMin = 1e-6` eliminated the exact `(33, 28)` crease divergence in `corner.log` (`mismatch = 0`, `gi_red` delta `< 1e-7`); full-`M` cross-check will be verified on both Windows MSVC and Linux GCC CI.
- **Baseline driver-string strictness:** Requiring `driver_info` compatibility prevents silent cross-driver comparisons; developers updating drivers will intentionally re-approve a new baseline (matching `tests/image_regression/` provenance discipline).

## Out of Scope / Future Work

- Production `ProbeSurfel` `surfelCosineSupplement` (`pbr_material_demo` `S-ADAPT +30%`) root-cause investigation and shader/algorithm fix (separate Spec/Plan).
- Approving and committing an official hardware GI baseline after Wave 21D merges.
- Wave 22+ Vulkan `VK_KHR_ray_query` GPU reference backend.
