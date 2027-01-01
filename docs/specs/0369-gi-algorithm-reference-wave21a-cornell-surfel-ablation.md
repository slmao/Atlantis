# Spec 0369: GI Algorithm Reference Wave 21A — Cornell Real Surface-Cache & Surfel Ablation Harness

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0369](../plans/0369-gi-algorithm-reference-wave21a-cornell-surfel-ablation.md)
- **Approval:** Maintainer joint Spec 0369 + ADR 0401 + Plan 0369 sign-off (2027-01-01)
- **Related ADR(s):** [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Delivers **Wave 21A** of Atlantis's GI Algorithm Reference program: implements the `atlantis.gi_capture/1` linear HDR capture library (`atlantis_gi_reference_core`), CPU analytic Cornell reference CLI (`atlantis_gi_reference`), headless GPU capture CLI (`atlantis_gi_capture`) exercising the real production `voxelizeStaticScene()` Surface Cache + `ProbeWorld`/`ProbeSurfel` Deferred pipeline, and a stdlib Python validator/comparator (`tools/perf/gi_reference/compare.py`) for controlled 4-variant ablation (`W-DDA → W-ROMA → S-ROMA → S-ADAPT`).

## Motivation / Problem Statement

[Spec 0257](0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md)'s Cornell oracle validates the legacy analytic-rect atlas path, not the production `voxelizeStaticScene()` Surface Cache + 32K persistent Surfel stack shipped through Waves 10–20 ([Spec 0290](0290-persistent-surfel-gi.md)–[Spec 0366](0366-specular-gi-midrough-dda-and-seam-smoothing.md)). Engineers currently lack a linear HDR, geometrically verified, noise-quantified benchmark separating voxelization/relighting error (`W-DDA`), ROMA tracing error (`W-ROMA`), Surfel blending (`S-ROMA`), and adaptive cosine sampling (`S-ADAPT`) on identical Cornell inputs.

## Goals

- Implement the test-only `atlantis.gi_capture/1` I/O, deterministic FNV-1a 64 `input_id`, and mask/alignment contract defined in [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md).
- Provide `atlantis_gi_reference` (CPU-only, no Vulkan init) for canonical Cornell (`front`, `offscreen_red`) and thin-partition (`cornell_partition`) linear single-bounce diffuse indirect references (`atlas=nullptr`).
- Provide `atlantis_gi_capture` (headless Vulkan) running real `voxelizeStaticScene()` (`96^3`, `allowDowngrade=false`) + `SceneRenderPipeline` Deferred Near-only across `W-DDA`, `W-ROMA`, `S-ROMA`, `S-ADAPT` (plus optional local `S-DDA`), with linear HDR readback (`hdr_linear_readback.comp.slang`), same-frame diagnostic replay (`ws`, `ww`, `surfel_gi`), and independent `surface_id` alignment replay.
- Provide `tools/perf/gi_reference/compare.py` (Python 3 stdlib) verifying capture integrity/pairing, dual-seed uncertainty $U$, and FP64 linear accuracy metrics (`NRMSE`, `Bias`, `MAE`, `Contact MAE`, `Dark Excess`, region RGB, Surfel coverage, and adjacent-variant deltas).
- Preserve `+0` production source/shader/ABI/VRAM/Android changes and zero regressions across existing GI and VVL tests.

## Non-Goals

- CPU triangle BVH, arbitrary catalog scenes (`pbr_material_demo`, `mesh_room`) — deferred to **Wave 21B** (Spec 0370).
- Automated batch runner (`run.py`), offline HTML report, `atlantis.gi_compare/1` CI smoke integration in `run_tier2.sh`, and negative-test suite — deferred to **Wave 21C** (Spec 0371).
- Multi-bounce GI ($\beta > 0$), sky/IBL, arbitrary emissive meshes, Pure GI Card NEE, textured PBR, Specular GI, dynamic geometry, Bistro/Tidefront camera suites, or Vulkan `VK_KHR_ray_query` — deferred to Wave 22+.
- Tuning production lighting, exposure, or GI filter parameters to improve scores (any discovered real-time GI defect is recorded as evidence for a separate fix PR).

## Requirements

### Functional

- **R1 — `atlantis_gi_reference_core` & `atlantis.gi_capture/1` I/O ([ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md) D1–D2):**
  - Build static test library `atlantis_gi_reference_core` in `tests/renderer/` depending only on C++20 stdlib and `atlantis_cornell_gi_oracle`.
  - Implement deterministic FNV-1a 64 `input_id` over canonicalized scene/camera/light/material/integrator fields, tightly-packed little-endian array writers/readers, `mask.u8.bin` encoding (`bit0=hit`, `bit1=emitter`, `bit2=validReceiver`), and write-last atomic `manifest.json` emission.
- **R2 — CPU Analytic Cornell Reference CLI (`atlantis_gi_reference`):**
  - Preserve existing `atlantis_cornell_gi_oracle_tests` and `atlantis_cornell_gi_reference` (`EXCLUDE_FROM_ALL`, default 32×32 Atlas) verbatim.
  - CLI options: `--scene cornell|cornell_partition`, `--camera front|offscreen_red`, `--backend analytic`, `--width <W>` (default `80`), `--height <H>` (default `60`), `--spp <N>`, `--seed <S>` (exact per-camera seed), `--light-scale <0|1|2>` (default `1`), `--partition-thickness <m>` (default `6/96 m` for `cornell_partition`), `--out <dir>`, `--help`. Supports `160×128` (16-aligned local full resolution matching `surfel_gi_gpu_tests.cpp`) and arbitrary positive `W×H`.
  - Integrates direct light per bounce hit (`atlas = nullptr`, 4×4 stratified area light), flags ceiling emitter pixels with `mask` bit 1 (excluded from primary scoring mask $M$), writes `ref/<seed>/` arrays + manifest without initializing Vulkan, and exits non-zero on unknown flags, invalid dimensions, or non-positive `spp`.
- **R3 — Production Surface-Cache & Surfel Headless Capture CLI (`atlantis_gi_capture`):**
  - Generates GPU triangles and `VoxelMeshInstance` inputs from the exact same `makeCanonicalCornellScene()` rectangles (2 triangles/rect, winding verified against `dot(cross(p1-p0, p2-p0), n)`, retaining `surfaceId`).
  - Voxelizes strictly through `runtime::detail::voxelizeStaticScene(..., allowDowngrade=false, ...)` using Cornell Near config (`center=0`, `halfExtent=3.0 m`, `11^3` probes, `spacing=0.5 m`, `origin=(-2.5,-2.5,-2.5)`, `romaResolution=96`, `useSurfaceCache=true`, `surfaceCount=0`, `surfaceAtlasRes=0`, `maxSurfaceRects=0`, sufficient `maxSurfaceRecords`); fails loudly on overflow rather than downgrading to `64^3`.
  - Shades with white texture + `PbrDirectLit` (`metallic=0`, `hasEnvironment=false`, `blackSkyBackground=true`, AO/SSGI/Specular/Fog/Wetness/PostProcess off), single-sided ceiling area light (`center=(0,2.765,0)`, `halfU=0.65`, `halfV=0.525`, `u=+X`, `v=+Z`, `n=-Y`, `radiance=(18,18,18)*lightScale`, `AffectDirect | AffectGi`, `range=1024 m`) via `diffuseGiAreaLights` (zero extra emissive cards).
  - Drives `SceneRenderPipeline` Deferred Near-only with fresh empty history per `(camera, variant, light-scale)`, fixed `dt = 1/60 s`, zero jitter. After `prepareLiveView()`, sets `staggeredStride = 1`, `multiBounceBeta = 0.0f`, `traceMode`, and `surfelCosineSupplement`, writes `writeParams()` / `writeSurfelParams()`, verifies recorded config was not overwritten, reads linear FP32 RGB from `view.hdrColorTarget` via `hdr_linear_readback.comp.slang` (`WorldProbeDebugMode::GiOnly`, tagged `diffuse_indirect_outgoing`), and writes `gpu/<variant>/fNNNN/` + manifest.
  - CLI options: `--scene cornell|cornell_partition`, `--camera front|offscreen_red`, `--variant W-DDA|W-ROMA|S-ROMA|S-ADAPT|S-DDA`, `--width`, `--height`, `--frames`, `--capture-frames <csv/ranges>`, `--light-scale <0|1|2>`, `--partition-thickness <m>`, `--diagnostics` (fresh deterministic replay on final captured frame emitting `ws.f32.bin`, `ww.f32.bin`, and for `S-*` `surfel_gi.f32.bin` tagged `surfel_weighted_contribution`), `--alignment` (independent unlit surface-ID pass writing `alignment/`), `--sequence light-step` (for T90 step captures), `--constant-field <L0>` (control experiment), `--out <dir>`, `--help`.
- **R4 — Controlled 4-Variant Ablation Matrix & Path Verification:**
  - Variants share identical geometry, surface cache, lighting, framing, and history initialization:
    - `W-DDA`: `ProbeWorld`, `traceMode = 1`, cosine off.
    - `W-ROMA`: `ProbeWorld`, `traceMode = 0`, cosine off.
    - `S-ROMA`: `ProbeSurfel`, `traceMode = 0`, cosine off.
    - `S-ADAPT`: `ProbeSurfel`, `traceMode = 0`, cosine on.
    - Optional local diagnostic `S-DDA`: `ProbeSurfel`, `traceMode = 1`, cosine off.
  - Every run asserts `deferredActive`, real non-empty `96^3` surface cache, and for `S-*` variants `surfelEnabled=true`, `screenProbeEnabled=false`, `activeSurfels > 0`, `overflow == 0`, and non-zero `ws > 0.05` pixels (never silently degrading to `Legacy`).
- **R5 — Linear Validator & Basic Comparator (`tools/perf/gi_reference/compare.py`):**
  - Pure Python 3 stdlib (`array`, `struct`, `json`, `hashlib`, `math`).
  - Validates `atlantis.gi_capture/1` schema, `input_id` match, file byte lengths/digests, finiteness, RGB `>= -1e-5`, semantic tag (`diffuse_indirect_outgoing` required for primary GI; rejects `surfel_weighted_contribution` substitution), and `alignment/` ID match (`>= 99.5%` excluding 1 px ID boundary, reporting full-frame diffs).
  - Supports single-seed or dual-seed reference averaging $R = (A + B)/2$ with uncertainty $U = \|A - B\|_2 / (2 \|R\|_2)$ and per-region luminance delta. Computes FP64 metrics on primary mask $M$ and 2 px contact band $C$: valid pixel count, mean luminance, RGB `NRMSE`, signed `Luminance Bias`, `RGB MAE` & `MAE/W`, `Contact MAE` & `Contact MAE/W`, `Dark Excess` ($Y_R \le 0.05 W$, $W = \text{p95}(Y_R)$), canonical Cornell region RGB means (`tallBoxRedFace`, `shortBoxGreenFace`, `backWall`, `floor`, `ceiling`), Surfel coverage (`ws > 0.05` share, mean `ws`/`ww`), and adjacent-variant deltas (`W-DDA → W-ROMA → S-ROMA → S-ADAPT`). Marks manual runs `partial` and missing approved baselines `unbaselined`.
- **R6 — Wave 21A Acceptance Invariants (`A-01`–`A-07`):**
  - `A-01`: Legacy Spec 0257 tests & Atlas default pass; same binary + seed produces byte-identical CPU outputs.
  - `A-02`: `80×60` (and optional `160×128`) `front` has red wall & `>= 8 px` on tall-red/short-green faces; `offscreen_red` has `0` red-wall px & `>= 100 px` on tall-red face; GPU-vs-CPU `surface_id` interior match `>= 99.5%`.
  - `A-03`: Verified Deferred + `96^3` Surface Cache + active Surfel invariants (no `Legacy` fallback, zero overflow).
  - `A-04`: Zero-light black field (`light-scale 0`) max abs `<= 1e-4` on CPU & GPU; constant-field control (`L0 = 1.75`, `albedo = 0.75`) region RGB relative error `< 2%`.
  - `A-05`: CPU `2×` vs `1×` light mean within `<= 0.1%`; GPU `S-ADAPT` `1× > 0`, `2×/1× > 1.0` reported; `offscreen_red` tall-box red-facing mean exhibits `R > G` and `R > B` (preserve failure evidence if violated).
  - `A-06`: All buffers finite, `RGB >= -1e-5`, `ws, ww in [-0.002, 1.002]`, `ws + ww <= 1.002`, no double weighting, dual-seed uncertainty $U$ reported.
  - `A-07`: Existing `[diffuse_gi_oracle]`, `[diffuse_gi]`, `[surfel]`, `[gi_baseline]` pass under `ATLANTIS_VVL_FATAL=1` with `0` VVL errors/warnings; Android `arm64-v8a` builds cleanly.

### Non-functional

- **Performance:** Zero runtime impact on production frame path (`+0` `src/`/`shaders/` changes). `atlantis_gi_reference` may parallelize pixels deterministically with fixed per-pixel PRNG seed and `std::thread` so `160×128 @ 1024 spp` finishes in seconds locally.
- **Memory:** `+0 B` production VRAM; `atlantis_gi_capture` respects `kDeferredGiBudget = 26 MiB`.
- **Portability:** Pure C++20 + Python 3 stdlib; Windows (`win-x64`) and Linux headless (`linux-x64` / Mesa `lavapipe`); desktop-only test targets gated by `ATLANTIS_HOST_DESKTOP` (Android `arm64-v8a` unaffected).

## Proposed Design

1. **`tests/renderer/diffuse_gi_oracle/gi_reference_io.{h,cpp}` (`atlantis_gi_reference_core`):** FNV-1a 64 canonical `input_id`, binary array I/O, mask builder, alignment ID diff helper, and atomic `manifest.json` writer/validator, unit-tested in `gi_reference_tests.cpp`.
2. **`tests/runtime/gi_reference/reference_scene.{h,cpp}` & `reference_main.cpp` (`atlantis_gi_reference`):** Wraps `makeCanonicalCornellScene()` + `renderCornellSingleBounceReference(..., atlas=nullptr)` with exact per-camera seed, light scale, partition thickness, optional deterministic multi-threaded scanline execution, and `atlantis.gi_capture/1` export.
3. **`tests/runtime/gi_reference/capture_scene.{h,cpp}` & `capture_main.cpp` (`atlantis_gi_capture`):** Builds triangles/materials/voxel instances from `makeCanonicalCornellScene()`, voxelizes via `voxelizeStaticScene(..., allowDowngrade=false)`, runs `SceneRenderPipeline` Deferred Near-only, applies post-`prepareLiveView()` ablation overrides (`W-DDA`/`W-ROMA`/`S-ROMA`/`S-ADAPT`/`S-DDA`), reads back linear HDR via `hdr_linear_readback.comp.slang`, and supports `--diagnostics`, `--alignment` (unlit emissive ID encoding in HDR channel), `--constant-field`, and `--sequence light-step`.
4. **`tools/perf/gi_reference/compare.py`:** Validates paired `ref/<seed>/`, `gpu/<variant>/fNNNN/`, and `alignment/` artifacts, computes dual-seed $U$ and all FP64 linear metrics + adjacent deltas, and prints/writes a structured JSON + Markdown/table summary.

## Architectural Impact

**Yes — introduces test-layer capture schema `atlantis.gi_capture/1`, new desktop test targets, and test-only dependency boundaries:** Recorded in [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md). Zero changes to production module boundaries, RHI, Vulkan Backend, RenderGraph, Shaders, C ABI, or Android.

## Alternatives Considered

- **Use existing `surfel_gi_gpu_tests.cpp` manual `RoomBox` slabs for Cornell ablation:** Rejected — bypasses `voxelizeStaticScene()`, hiding real voxelization and normal-quantization artifacts.
- **Evaluate accuracy directly on `80×60` only without `160×128` support:** Rejected — `16×16` Surfel tiles yield only `20` tiles at `80×60` (`60` non-multiple of `16`); supporting both `80×60` (fast smoke parity) and `160×128` (16-aligned local full check) keeps speed without hiding tile-scale effects.

## Testing & Verification Plan

- **CPU Unit Tests (`atlantis_gi_reference_tests` + `atlantis_cornell_gi_oracle_tests`):** Verify `input_id` determinism, binary round-trip, `mask.u8.bin` logic, alignment diff boundary exclusion, manifest rejection of corrupted/mismatched fields, and Spec 0257 backward compatibility (`A-01`).
- **End-to-End Cornell Ablation (Windows Release + Debug `ATLANTIS_VVL_FATAL=1`):** Run `atlantis_gi_reference` (2 seeds: `20261220`, `249083` at `1024 spp` on `80×60` and `160×128`, `front` / `offscreen_red` / `cornell_partition`) and `atlantis_gi_capture` (`W-DDA`, `W-ROMA`, `S-ROMA`, `S-ADAPT`, `--diagnostics`, `--alignment`, `--light-scale 0/1/2`, `--constant-field 1.75`), verify via `compare.py` (`A-02`–`A-06`).
- **Regression & Cross-Platform (`A-07`):** Run `atlantis_vulkan_backend_gpu_tests "[diffuse_gi],[surfel],[gi_baseline]"` under `ATLANTIS_VVL_FATAL=1`, `tools/perf/run_gi_regression.py --mode headless`, and Android `arm64-v8a` build; verify `git diff --name-only origin/main... | atlantis_runtime --gate --applies` (expected N/A: test/tool paths only).

## Risks & Open Questions

- **Surface-cache record overflow on `cornell_partition` at `96^3`:** Mitigated by configuring adequate `maxSurfaceRecords` (`65536U` matching `bistroLocal96()`) and enforcing `allowDowngrade=false` so any overflow reports required capacity explicitly.
- **Unlit surface-ID alignment pass shader reuse:** Mitigated by using existing `PbrDirectLit` with `blackSky`, zero lights, zero GI, and per-face encoded `emissiveOverride` (linear RGB = `(id+1)/255` or bit-exact integer-encoded float in `Rgba16Float` HDR readback) with zero new shaders.

## Out of Scope / Future Work

- **Wave 21B (Spec 0370):** Pure C++20 CPU triangle BVH, `mesh_room`, and cooked catalog scene loading (`pbr_material_demo`).
- **Wave 21C (Spec 0371):** `run.py` batch orchestrator, `atlantis.gi_compare/1` schema, offline HTML error/bias viewer, exit-code matrix, negative self-tests, and Linux Tier 2 CI `smoke` hook.
- **Wave 22+:** Vulkan Hardware Ray-Query (`VK_KHR_ray_query`) GPU reference backend plugging into `atlantis.gi_capture/1` for multi-bounce, Specular GI, Sky/IBL, and full-resolution Bistro ground truth.
