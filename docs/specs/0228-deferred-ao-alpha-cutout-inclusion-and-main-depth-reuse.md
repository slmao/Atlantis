# Spec 0228 — Deferred AO Alpha-Cutout (`Mask`) Inclusion and Main-Depth Reuse

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0228](../plans/0228-deferred-ao-alpha-cutout-inclusion-and-main-depth-reuse.md)
- **Approval:** Approved in PR #628 (`b84409f4`)
- **Related ADR(s):** [ADR 0269](../adr/0269-deferred-ao-alpha-cutout-inclusion-and-main-depth-reuse.md) (Accepted)

## Summary

Include `MaterialAlphaMode::Mask` (`PbrDirectLit` + `Ibl`) surfaces in Deferred screen-space ambient occlusion receiving (`materialClass = 2.0`) and stop forcing the redundant `DeferredAoDepth::Filtered` (`ao_camera_depth`) prepass when visible `Mask` items are present, reusing `deferred_depth` (`DeferredAoDepth::Main`) which `OpaqueRecords` already populates with pixel-accurate alpha-tested depth. Zero schema/asset/shader/SDK changes, zero golden image churn, **eliminates the extra `ao_camera_depth` draw pass and saves 10 MB VRAM per 1080p Deferred frame**.

## Motivation / Problem Statement

Post-Spec-0224 (`fa28db3b`, Bistro P5.27: 5-view MAE `11.4544`, Interior `7.49`, Exterior `14.10`) exterior pass-by-pass audit against Unity 6.3 HDRP (`01`–`03`) identified why Interior AO converged (`corr = 0.938 / 0.906`) while Exterior AO lagged (`corr = 0.789 / 0.704 / 0.756`):

- `deferred_frame.cpp` copied Forward's `Opaque`-only AO policy (`receivesAmbientOcclusion()` excludes `MaterialAlphaMode::Mask`, writing `materialClass = 4.0` so `DeferredResolve` and `ssgi_compose` skip AO on **7.8%–9.2%** of exterior pixels — accounting for **14.8%–20.0%** of exterior MAE; on View 02, `payA == 4` pixels average `MAE = 33.19, sgn = +20.92`).
- `classifyDeferredAo()` triggers `DeferredAoDepth::Filtered` whenever any `Mask` draw is in frustum, allocating a redundant **10 MB** `ao_camera_depth` buffer (`22 MB` vs `12 MB` AO budget) and re-rendering **590 opaque draws** *after* `OpaqueRecords` solely to omit `Mask` geometry. Consequently, foliage/bushes/hedges/ivy cast zero AO onto adjacent walls (`V02` wall behind right bush: Atlantis `A_ao = 0.816` vs Unity `U_ao = 0.385`).
- Unlike Forward (whose prepass is position-only without alpha-test), Deferred `OpaqueRecords` already runs before `ao_evaluate` and writes alpha-tested `Mask` fragments (`if (base.a < alphaCutoff) discard;`) into `deferred_depth`.
- Full-resolution offline simulation of the unchanged `ambient_occlusion.slang` shader over `deferred_depth` with `Mask` AO enabled (and exact CA/vignette/LUT):
  - Raises Exterior AO correlation `0.789 / 0.704 / 0.756 → 0.860 / 0.827 / 0.847` (AO MAE `−21%` to `−25%`).
  - Reduces Bistro Exterior RGB8 MAE `01: 11.47 → 10.87 (−0.60)`, `02: 15.30 → 13.27 (−2.03)`, `03: 15.56 → 15.73 (+0.17)` (`ExtAvg 14.11 → 13.29`, `5V MAE 11.46 → ~10.97`), with `0.00` change on Interior `04`/`05`.
  - Exact full-res `ao_resolve` bilateral filter check confirms only `1.43%–2.12%` zero-weight fallback on `Mask` pixels (`0.00%` degenerate normals) — **no shader change required**.

## Goals

- Enable Deferred screen-space AO receiving (`materialClass = 2.0`) for `MaterialAlphaMode::Mask` materials meeting existing `PbrDirectLit` + `Ibl` eligibility.
- Reuse `deferred_depth` (`DeferredAoDepth::Main`) when visible `PbrDirectLit` `Mask` items are present, eliminating the redundant `ao_camera_depth` prepass and saving 10 MB VRAM at 1080p.
- Preserve Forward AO (`Opaque`-only position prepass), `Blend` exclusion, `DeferredAoDepth::Filtered` safety for non-`PbrDirectLit` passthrough materials, and `161/161` existing goldens bit-identically.

## Non-Goals

- Changing Forward AO (`view_effects.cpp`) to draw alpha-tested geometry in `ao_camera_depth` (Forward's prepass is position-only; adding alpha-tested Forward depth prepass is out of scope).
- Changing `ambient_occlusion.slang` kernels, G-buffer normal bindings, or `ao_resolve` bilateral weights.
- Changing directional shadow casting for `Mask` materials or cascaded shadow maps (tracked separately for Spec 0229 / P5.29).
- Changing scene grammar, cooked artifact schema, World types, C# SDK, or `shader_manifest.json`.

## Requirements

### Functional

- **R1 (Deferred `Mask` AO receiving).** In `src/renderer/src/deferred_frame.cpp`, Deferred `receivesAmbientOcclusion()` treats both `MaterialAlphaMode::Opaque` and `MaterialAlphaMode::Mask` as eligible (`alphaMode != MaterialAlphaMode::Blend`), preserving all existing `Ibl`, `PbrDirectLit`, packed-MR/material-AO, and local-shadow checks. `recordOpaqueMaterial()` therefore writes `materialClass = 2.0f` for eligible `Mask` draws so both `DeferredResolve` and `ssgi_diffuse_composition` apply multi-bounce diffuse AO and Lagarde specular occlusion.
- **R2 (Deferred `Main` depth reuse for `Mask`).** In `SceneRenderPipeline::classifyDeferredAo()`, visible `PbrDirectLit` items with `MaterialAlphaMode::Mask` do not set `filteredDepth = true`. Scenes whose visible non-`Blend` items are `PbrDirectLit` (`Opaque` and/or `Mask`) select `DeferredAoDepth::Main`, sampling `deferred_depth` directly with zero `ao_camera_depth` allocation or draw pass (`ao.depth == nullptr`, `12 MB` AO budget). Visible non-`PbrDirectLit` passthrough items retain existing `DeferredAoDepth::Filtered` behavior (`Opaque` `depthCasters` only, since `ao_camera_depth` is position-only).
- **R3 (Forward, `Blend`, and studio invariance).** Forward `view_effects.cpp` stays unchanged (`Opaque`-only). `MaterialAlphaMode::Blend` never receives or casts AO. When `ambientOcclusion == Off`, zero AO work runs. All `161/161` existing image-regression goldens remain bit-identical.

### Non-functional

- **Performance & Memory:** Removes `ao_camera_depth` (590 draws on Bistro Exterior) and saves `≈10 MB` VRAM (`22 MB → 12 MB` AO budget) on 1080p Deferred scenes with `Mask` materials.
- **Manifest & Compatibility:** Zero new shaders/descriptors (`shader_manifest.json` unchanged at `149`); zero scene/artifact/World/SDK format changes.
- **Portability:** Identical Renderer behavior on Windows and Android.

## Architectural Impact

- **Module touched:** `Atlantis Renderer` (`src/renderer/src/deferred_frame.cpp`, plus optional `static` qualifier on `SceneRenderPipeline::classifyDeferredAo` in `scene_render_pipeline.h` for direct unit testing — strictly source-compatible).
- **ADR:** Recorded in [ADR 0269](../adr/0269-deferred-ao-alpha-cutout-inclusion-and-main-depth-reuse.md).
- **Unchanged:** RHI, RenderGraph, Shaders, Asset System, World, Connection, Authoring, Runtime, C# SDK, and all module boundaries.

## Alternatives Considered

- **Add alpha-tested `ao_camera_depth_mask` prepass:** Rejected — duplicates work `OpaqueRecords` already performed, retains the 10 MB extra depth target, and adds a new shader variant for zero benefit in Deferred.
- **Bind G-buffer normals into `ambient_occlusion.slang`:** Rejected — offline simulation showed depth normals on `deferred_depth` already match or beat G-buffer normals (`ExtAvg 13.29 vs 13.55`, AO corr `0.845 vs 0.846`) with zero shader or descriptor changes.
- **Keep `Mask` excluded and only increase AO intensity:** Rejected — cannot recover missing AO halos behind bushes/hedges/ivy and over-darkens interior/opaque geometry.

## Testing & Verification Plan

- **Unit tests (R1, R2):** Add unit test in `tests/renderer/scene_render_pipeline_tests.cpp` verifying `classifyDeferredAo()` marks `Opaque` and `Mask` `PbrDirectLit` + `Ibl` draws as receivers, selects `DeferredAoDepth::Main` (empty `depthCasters`) for `Opaque` + `Mask` scenes, excludes `Blend`, and retains `DeferredAoDepth::Filtered` for visible non-`PbrDirectLit` passthrough items.
- **GPU tests (R1, R2, R3):** Add `[spec0228]` Deferred GPU test in `tests/runtime/runtime_smoke_gpu_tests.cpp` verifying under Fatal VVL that a `Mask` `PbrDirectLit` + `Ibl` surface uses `DeferredAoDepth::Main` (`!ao.depthImage`), receives AO darkening when occluded (and occludes an adjacent opaque wall behind opaque texels while transparent discarded texels do not), and leaves `ambientOcclusion == Off` invariant.
- **Regression:** Full non-GPU + GPU CTest suites and `161/161` image regressions pass unchanged (**zero golden refresh**); `shader_manifest.json` stays `149`.
- **Bistro P5.28 live verification:** Recapture all 5 views with unchanged P5.27 scenes (`ambient_occlusion_params=1.63 4 80`); verify `ao_camera_depth` pass is eliminated on Exterior `01`–`03`, Exterior AO correlation rises (`~0.83–0.86`), `V02` drops `≈ 1.5–2.0 RGB8`, 5-view MAE `< 11.1`, Interior `04`/`05` unchanged, `0` bad HDR.
- **Gates:** `--gate --applies` + formal perf gate (report verdict/exit honestly) + Android build note.
