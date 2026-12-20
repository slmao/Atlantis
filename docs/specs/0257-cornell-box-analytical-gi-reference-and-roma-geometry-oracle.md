# Spec 0257 — Cornell Box Analytical GI Reference and ROMA Geometry Oracle

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0257](../plans/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md)
- **Approval:** Approved (slmao, 2026-12-20; Q1 confirmed as recommended)
- **Related ADR(s):** None — see Architectural Impact

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Introduce a self-contained, dependency-free C++20 Cornell Box analytical geometry, direct-lighting, single-bounce path-tracing reference, and CPU ROMA/DDA geometry oracle under `tests/` (with an optional standalone reference exporter tool). This establishes deterministic ground truth — exact BOM bitfields, rotated ROMA-1Z/2Z bit columns, surface-ID confusion statistics, `32×32` analytical rectangular area-light surface radiance maps, and `1,024 spp` linear GI-only reference buffers — before any GPU ROMA GI pass lands in Atlantis Renderer, with **zero** changes to engine runtime modules, shaders, assets, or rendered goldens.

## Motivation / Problem Statement

Atlantis currently has no Cornell Box scene and no rectangular area light in `World` / `CameraUniform` (only 1 directional light and 64 linear-falloff point lights). Validating upcoming GPU ROMA visibility and World/Screen Probe diffuse GI (Spec 0258+) against an unshadowed point light or ad-hoc screenshot would conflate geometric miss/wrong-surface errors, direct-lighting mismatch, and probe interpolation error. A locked analytical CPU reference lets every stage — GPU ROMA bit columns, surface relighting, World-only indirect irradiance, and Hybrid reconstruction — be verified quantitatively in isolation.

## Goals

- Codify one canonical, deterministic Cornell Box geometry, material, rectangular area-light, and dual-camera specification shared by CPU reference tests and future GPU ROMA GI verification.
- Port the standalone C++20 ROMA-1Z / ROMA-2Z / BOM-DDA geometry oracle into GPU-independent Catch2 tests (`ctest -LE gpu`), adding 17-face surface-ID confusion tracking and deterministic export of BOM, axis tables, and expected ROMA columns for bit-exact CPU/GPU parity in Spec 0258.
- Provide deterministic analytical 4×4 stratified rectangular area-light direct illumination (`32×32` per-face linear exitant radiance maps) and a fixed-seed offline single-bounce diffuse GI reference renderer (`1,024 spp` with `2,048 spp` convergence check) exporting linear Direct, GI-only, Depth, World Normal, Surface ID, and JSON provenance metadata.

## Non-Goals

- Modifying any production module (`src/core`, `src/rhi`, `src/vulkan_backend`, `src/render_graph`, `src/renderer`, `src/runtime`, `src/world`, `src/asset_system`, `shaders/`, or `assets/`).
- Adding rectangular area lights to `World`, scene serialization, or Deferred lighting shaders.
- Measuring GPU frame times, writing Vulkan compute shaders, or altering any committed image-regression golden.

## Requirements

### Functional

- **R1 (Canonical Cornell Scene & Dual-Camera Specification).**
  - Define an immutable C++20 Cornell scene fixture: room `[-2.775, +2.775]³ m` (`+Y` up, open `-Z` front), tall box `1.65 × 3.30 × 1.65 m` centered at XZ `(-0.98, 0.86)` yaw `+15°`, short box `1.65 × 1.65 × 1.65 m` centered at XZ `(1.0, -0.98)` yaw `-18°` (17 analytical oriented rectangles with stable surface IDs `0..16`), plus a parameterized thin-partition variant (`0.5h / 1.0h / 2.0h` thickness) for later Screen Probe contact tests.
  - Linear Lambertian albedos: red wall `(0.65, 0.05, 0.05)`, green wall `(0.12, 0.45, 0.10)`, neutral surfaces `(0.73, 0.73, 0.73)`, black environment `(0, 0, 0)`.
  - Overhead downward-facing rectangular area light `1.30 m × 1.05 m` at `(0, 2.765, 0)` with explicit emitter-patch mask so primary direct lighting owns emitter `Le` and secondary indirect hits never double-count it.
  - Two locked fixed cameras (`CamFront`: full room; `CamOffscreenRed`: red wall strictly outside the view frustum, framing the tall white box's red-facing face) with deterministic right-handed Vulkan `[0, 1]` projection matrices.
- **R2 (Deterministic BOM, Axis Table & ROMA/DDA Geometry Oracle).**
  - Implement conservative rectangle-vs-voxel BOM generation over `[-3.0, +3.0]³ m` for `N ∈ {64, 96, 128}` using bit-packed columns (`z` increasing with bit index; 4×`uint32` at `128³`, 3×`uint32` contiguous at `96³`), stratified hemisphere axis generation (fixed seed `20261220u`, 4 phases × 4×4 axes, full-corner orthographic step `(du, dv, dw) = h · ||axis||_1`), and ROMA-1Z / ROMA-2Z / BOM-DDA traversal.
  - Verify bit-scan boundary self-tests across `N ∈ {64, 96, 128}` and assert `128³` ROMA-2Z oracle thresholds over the `1,144` free-space volume probes (`11³` grid @ `0.5 m` minus `0.2 m` box guard band) and `571` wall origins (`+1.5h` inward offset): volume FN < `0.1%`, FP < `3%`, late-hit > `2h` < `1%`, plus deterministic 17×17 surface-ID confusion counts.
  - Expose reusable in-memory getters for packed BOM words, axis table metadata, and CPU-generated ROMA-1Z/2Z bit columns so Spec 0258's GPU tests upload the exact same inputs and assert bit-exact GPU column parity.
- **R3 (Analytical Direct Lighting & `32×32` Surface Exitant Radiance Maps).**
  - Evaluate rectangular area-light direct irradiance via deterministic 4×4 stratified sampling (area PDF, sender/receiver cosines, inverse-square falloff, exact analytical ray visibility against all 17 rectangles) and compute `LdirectOut(y) = (ρd(y) / π) · Edir(y)`.
  - Precompute deterministic `32×32` linear RGB (and FP16-quantized `RGBA16F`-equivalent) direct exitant radiance maps per rectangle (~`0.133 MiB` packed across 17 faces) with unit-intensity scaling support for light-step tests and zero NaN/Inf/negative values.
- **R4 (Offline Single-Bounce Linear Reference Renderer & Invariant Tests).**
  - Implement a deterministic CPU single-bounce diffuse path tracer (`β = 0`, black environment, cosine-weighted hemisphere sampling over the exact R3 direct lighting model) producing linear FP32 Direct, GI-only, Depth, World Normal, and Surface ID buffers for `CamFront` and `CamOffscreenRed`.
  - Verify constant-radiance $L_0$ and black-field invariants ($E \approx \pi L_0$, white Lambert output within `< 0.1%` FP32 and `< 1%` FP16; black field literal `0`, `0` NaN/Inf) and verify `1,024 spp` vs. `2,048 spp` convergence (`< 1%` relative delta on tall-box red/green faces, back wall, floor, and ceiling region means).
  - Provide an opt-in standalone CLI target (`atlantis_cornell_gi_reference`, `EXCLUDE_FROM_ALL`) that writes the linear reference buffers, diagnostic previews, and provenance JSON (commit, seed, camera matrices, light power, material table, region stats) to a caller-specified output directory outside committed goldens.
- **R5 (Zero Engine / Build / Golden Impact).**
  - No production library, shader, asset catalog, or `tests/image_regression` golden is modified; no new third-party dependency is introduced. Default `ctest -LE gpu` stays fast (the full `1,024 spp` image render runs in the opt-in exporter and a fast low-res / small-ROI convergence check runs in CTest).

### Non-functional

- **Performance:** CTest oracle + invariant tests complete in `< 5 s` in Release (lazily building only queried columns in the geometry oracle, and running fast region-sampled convergence in CTest while keeping full-frame `1,024 spp` export in the standalone CLI).
- **Memory:** Standard library containers only; `< 64 MiB` peak host RAM during `128³` oracle checks.
- **Portability:** Pure standard C++20; compiles cleanly on Windows MSVC/Clang without GPU or platform headers.

## Proposed Design

Organize the oracle as a test-private static library `atlantis_cornell_gi_oracle` under `tests/renderer/diffuse_gi_oracle/` (headers + `.cpp` split cleanly by concern: `cornell_scene.{h,cpp}`, `roma_geometry_oracle.{h,cpp}`, `cornell_lighting_reference.{h,cpp}`), consumed by:
1. GPU-independent Catch2 test target `atlantis_cornell_gi_oracle_tests` (registered under `ctest`, no `gpu` label);
2. Opt-in standalone exporter `atlantis_cornell_gi_reference` (`EXCLUDE_FROM_ALL`) writing reference images and JSON metadata into a user-specified scratch directory;
3. Future Spec 0258 GPU tests linking `atlantis_cornell_gi_oracle` directly to upload the exact same BOM, axis table, and `32×32` surface radiance maps and assert CPU/GPU parity.

## Architectural Impact

None — adds test-only and `EXCLUDE_FROM_ALL` offline reference code under `tests/renderer/diffuse_gi_oracle/`. Introduces no public engine API, module boundary change, dependency, threading change, build-default change, shader change, or rendered-output change. No ADR is required.

## Alternatives Considered

- **Author Cornell Box as a cooked `.scene.txt` asset using Atlantis's existing point lights:** Rejected — Atlantis has no rectangular area light and its point lights use linear falloff (`clamp(1 - d/range, 0, 1)`), which cannot match analytical area-light single-bounce GI ground truth (`Atlantis_RealTime_Diffuse_GI.md` §4.2).
- **Run full 1080p `1,024 spp` CPU path tracing inside default CTest:** Rejected — would slow down every local/CI `ctest -LE gpu` run by minutes; splitting fast unit/ROI invariants in CTest from the opt-in full-frame `atlantis_cornell_gi_reference` CLI keeps CTest under 5 seconds while preserving reproducible full-frame references.

## Testing & Verification Plan

- Build Windows Debug and Release Ninja targets (`atlantis_cornell_gi_oracle_tests` and `atlantis_cornell_gi_reference`).
- Run `ctest --test-dir <build> -C Release -R cornell_gi_oracle --output-on-failure`: verifies bit-scan edge cases (`64/96/128`), `128³` 2Z FN/FP/late-hit thresholds matching `Cornell_ROMA_Results.csv`, 17×17 surface-ID confusion table sanity, `32×32` direct radiance finiteness/emitter-masking, constant-field/black-field invariants, and `1,024 vs 2,048 spp` ROI convergence (`< 1%`).
- Run `atlantis_cornell_gi_reference --out <scratch_dir>` and inspect generated JSON provenance + Direct / GI-only / Depth / Normal / Surface-ID outputs for both `CamFront` and `CamOffscreenRed`.
- Confirm zero diff on `tests/renderer/module_boundary_tests.cpp` and existing `ctest -LE gpu` targets.

## Risks & Open Questions

- **Q1 (Direct-lighting resolution default):** `32×32` per face (`~0.133 MiB` across 17 faces in `RGBA16F`) fits comfortably inside Spec 0258's `0.500 MiB` scratch budget while capturing the smooth shadow penumbra of the `1.30 × 1.05 m` ceiling light. Should `cornell_lighting_reference` also support a parameterized `64×64` diagnostic mode (disabled by default in GPU budget runs) to quantify surface-map discretization error against analytical evaluation? (Recommended: yes.)

## Out of Scope / Future Work

- GPU upload and GPU ROMA/World Probe execution against this oracle (Spec 0258).
- Bistro static mesh voxelization and surface cache (Spec 0261).
