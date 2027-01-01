# Plan 0369: GI Algorithm Reference Wave 21A — Cornell Real Surface-Cache & Surfel Ablation Harness

- **Spec:** [Spec 0369](../specs/0369-gi-algorithm-reference-wave21a-cornell-surfel-ablation.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Maintainer joint Spec 0369 + ADR 0401 + Plan 0369 sign-off & implementation authorization (2027-01-01)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 21A ([Spec 0369](../specs/0369-gi-algorithm-reference-wave21a-cornell-surfel-ablation.md) / [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md)): add the test-only `atlantis.gi_capture/1` linear HDR I/O core, CPU analytic Cornell reference CLI (`atlantis_gi_reference`), headless GPU real-Surface-Cache/Surfel capture CLI (`atlantis_gi_capture`), and stdlib Python validator/comparator (`tools/perf/gi_reference/compare.py`) with zero production code, shader, or VRAM changes.

## Milestones / Task Breakdown

1. **M1 — `atlantis_gi_reference_core` & Capture I/O Unit Tests (R1, A-01):**
   - Add `gi_reference_io.{h,cpp}` under `tests/renderer/diffuse_gi_oracle/` implementing FNV-1a 64 canonical `input_id`, tightly-packed little-endian `.f32.bin`/`.i32.bin`/`.u8.bin` I/O, `mask.u8.bin` bitflags, 1 px boundary-aware surface-ID alignment diff helper, and write-last atomic `manifest.json` (`atlantis.gi_capture/1`) serialization/validation.
   - Expose `atlantis_gi_reference_core` static library and `atlantis_gi_reference_tests` Catch2 target in `tests/renderer/CMakeLists.txt` (leaving `atlantis_cornell_gi_oracle`, `atlantis_cornell_gi_oracle_tests`, and `atlantis_cornell_gi_reference` unchanged).
2. **M2 — CPU Analytic Cornell Reference CLI (`atlantis_gi_reference`) (R2, A-01, A-02):**
   - Add `tests/runtime/gi_reference/reference_scene.{h,cpp}` and `reference_main.cpp` supporting `--scene cornell|cornell_partition`, `--camera front|offscreen_red`, `--backend analytic`, `--width`, `--height`, `--spp`, `--seed`, `--light-scale`, `--partition-thickness`, `--out`, `--help`.
   - Use `atlas = nullptr`, exact per-camera seed, deterministic scanline multi-threading (`std::thread`, identical byte output vs single-thread), zero Vulkan linkage/init, and `atlantis.gi_capture/1` output under `<case>/<camera>/ref/<seed>/`.
3. **M3 — Headless GPU Real Surface-Cache & Surfel Capture CLI (`atlantis_gi_capture`) (R3, R4, A-02..A-06):**
   - Add `tests/runtime/gi_reference/capture_scene.{h,cpp}` and `capture_main.cpp` wired in `tests/runtime/CMakeLists.txt` under `if(ATLANTIS_HOST_DESKTOP)`, privately linking `Atlantis::RuntimeHost`, renderer/vulkan/shader-system test deps, and `atlantis_gi_reference_core`, depending on `atlantis_runtime_shaders` and `hdr_linear_readback_shaders`.
   - Triangulate `makeCanonicalCornellScene()` once with winding verification to feed both GPU `DrawItem`s (`PbrDirectLit`, white texture, `metallic=0`) and `runtime::detail::voxelizeStaticScene(..., allowDowngrade=false)` (`96^3`, `11^3` probes, `useSurfaceCache=true`).
   - Run `SceneRenderPipeline` Deferred Near-only across `W-DDA`, `W-ROMA`, `S-ROMA`, `S-ADAPT` (plus optional `S-DDA`), overriding `staggeredStride=1`, `multiBounceBeta=0`, `traceMode`, and `surfelCosineSupplement` post-`prepareLiveView()` via `writeParams()`/`writeSurfelParams()`, verifying effective parameters and Surfel meta header (`activeSurfels > 0`, `overflow == 0`), and reading back linear HDR via `hdr_linear_readback.comp.slang`.
   - Implement `--diagnostics` (same-frame fresh deterministic replay for `ws`, `ww`, `surfel_gi`), `--alignment` (independent unlit surface-ID pass via `emissiveOverride`), `--constant-field <L0>`, and `--sequence light-step`.
4. **M4 — Python Stdlib Validator & Linear Comparator (`tools/perf/gi_reference/compare.py`) (R5, A-02..A-06):**
   - Implement schema/digest/finiteness/semantic-tag validation, `input_id` pairing, alignment interior match verification (`>= 99.5%`), dual-seed mean $R=(A+B)/2$ and uncertainty $U$, FP64 linear metrics (`NRMSE`, signed `Bias`, `MAE`, `Contact MAE`, `Dark Excess`, canonical Cornell region RGBs, Surfel coverage), and adjacent-variant deltas (`W-DDA → W-ROMA → S-ROMA → S-ADAPT`).
5. **M5 — Wave 21A Full Verification & Evidence Capture (R6, A-01..A-07):**
   - Run Release + Debug `ATLANTIS_VVL_FATAL=1` verification across `80×60` (standard `front`, `offscreen_red`, `cornell_partition`) and `160×128` (`front`, `offscreen_red`), dual-seed `1024 spp` (`20261220`, `249083`), black/constant-field/light-scale (`0/1/2`) invariants, existing GI GPU tests, and Android `arm64-v8a` build; record the full ablation table in the PR description.

## Files / Modules Touched (expected)

- **New:**
  - `tests/renderer/diffuse_gi_oracle/gi_reference_io.h`
  - `tests/renderer/diffuse_gi_oracle/gi_reference_io.cpp`
  - `tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp`
  - `tests/runtime/gi_reference/reference_scene.h`
  - `tests/runtime/gi_reference/reference_scene.cpp`
  - `tests/runtime/gi_reference/reference_main.cpp`
  - `tests/runtime/gi_reference/capture_scene.h`
  - `tests/runtime/gi_reference/capture_scene.cpp`
  - `tests/runtime/gi_reference/capture_main.cpp`
  - `tools/perf/gi_reference/compare.py`
- **Modified:**
  - `tests/renderer/CMakeLists.txt` (add `atlantis_gi_reference_core` and `atlantis_gi_reference_tests`)
  - `tests/runtime/CMakeLists.txt` (add `atlantis_gi_reference` and `atlantis_gi_capture` under `if(ATLANTIS_HOST_DESKTOP)`)
  - `docs/specs/README.md` (status update on approval/implementation)
- **Explicitly untouched:** All `src/`, `shaders/`, root `CMakeLists.txt`, Android build scripts, `tests/performance/gi_regression_baseline.json`, and `tests/image_regression/goldens/`.

## Sequencing & Dependencies

`M1` (`atlantis_gi_reference_core`) → `M2` (`atlantis_gi_reference`) & `M3` (`atlantis_gi_capture`, parallelizable once M1 compiles; note `tests/vulkan_backend` and `tests/renderer` precede `tests/runtime` in root `CMakeLists.txt`, so `hdr_linear_readback_shaders` and `atlantis_gi_reference_core` are already defined) → `M4` (`compare.py`) → `M5` (end-to-end Release + Debug Fatal-VVL + Android build verification).

## Verification Checklist

- [ ] **A-01 (Unit & Legacy Oracle):** `atlantis_gi_reference_tests` and `atlantis_cornell_gi_oracle_tests "[diffuse_gi_oracle]"` pass; legacy `atlantis_cornell_gi_reference` Atlas default unchanged; repeated `atlantis_gi_reference` runs with identical seed produce byte-identical binary arrays.
- [ ] **A-02 (Framing & Alignment):** `front` and `offscreen_red` satisfy pixel-count invariants (`80×60` and `160×128`); independent `alignment/` GPU-vs-CPU `surface_id` interior match `>= 99.5%` (full-frame mismatch count logged).
- [ ] **A-03 (Production GPU Path Proof):** All 4 variants (`W-DDA`, `W-ROMA`, `S-ROMA`, `S-ADAPT`) execute Deferred + real `96^3` `voxelizeStaticScene()` Surface Cache (`allowDowngrade=false`); `S-*` confirm `surfelEnabled=true`, `screenProbeEnabled=false`, `activeSurfels > 0`, `overflow == 0`, `ws > 0.05` pixels present, no `Legacy` fallback.
- [ ] **A-04 (Black & Constant-Field Energy):** `--light-scale 0` max abs `<= 1e-4` on CPU & GPU; `--constant-field 1.75` (`albedo = 0.75`) region RGB relative error `< 2%`.
- [ ] **A-05 (Light Scaling & Offscreen Bleed):** CPU `2×/1×` mean within `<= 0.1%`; GPU `S-ADAPT` `1× > 0` and `2×/1× > 1.0` reported; `offscreen_red` tall-box red-facing mean shows `R > G` and `R > B` (or preserves exact failure evidence).
- [ ] **A-06 (Mask, Weights & Dual-Seed Uncertainty):** All buffers finite, `RGB >= -1e-5`, `ws, ww in [-0.002, 1.002]`, `ws + ww <= 1.002`, no double weight multiplication; dual-seed `20261220`/`249083` uncertainty $U$ reported.
- [ ] **A-07 (Vulkan Validation Layers, Regression & Portability):** Debug `ATLANTIS_VVL_FATAL=1` passes with `0` VVL errors/warnings on `atlantis_gi_capture` and `atlantis_vulkan_backend_gpu_tests "[diffuse_gi],[surfel],[gi_baseline]"`; `tools/perf/run_gi_regression.py --mode headless` passes; Android `arm64-v8a` builds cleanly; `atlantis_runtime --gate --applies` verified N/A (test-only paths).

## Rollback Plan

Revert the PR commit(s) deleting the new `tests/renderer/diffuse_gi_oracle/gi_reference_*`, `tests/runtime/gi_reference/`, and `tools/perf/gi_reference/compare.py` files and CMake additions. Zero production binaries, schemas, shaders, or baselines are affected.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas:
- Image regression golden diff review: N/A (zero rendered output changes to production paths).
- Performance gate (`atlantis_runtime --gate`): N/A once confirmed unselected by `atlantis_runtime --gate --applies` (test/tool files only).
- Linux CI green verified via GitHub Actions PR workflow (`Linux Debug Tier 1 + Tier 2 Fatal VVL`, `Linux Release SDK Tier 3`, `Docs & Script Hygiene`).
