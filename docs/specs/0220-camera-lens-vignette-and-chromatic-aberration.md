# Spec 0220 — Camera Lens Vignette and Chromatic Aberration

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0220](../plans/0220-camera-lens-vignette-and-chromatic-aberration.md)
- **Approval:** Approved via joint human review (Design [PR #612](https://github.com/slmao/Atlantis/pull/612) merged as `95ed4511`)
- **Related ADR(s):** [ADR 0261](../adr/0261-camera-lens-post-effects-in-output-transform.md), Accepted

## Summary

Add two optional, default-off camera post-process groups matching Unity 6.3 HDRP's procedural **Vignette** and **Chromatic Aberration** inside the existing `output_transform` fragment shader (linear HDR, before exposure, tone mapping, and look LUT). Scene artifacts bump to schema **v21** with two optional group bits; zero new RenderGraph passes, GPU allocations, or `.spv` files are added, and all existing outputs remain bit-identical when both effects are off.

## Motivation / Problem Statement

After Spec 0217 (PR #610), Bistro's remaining gap vs Unity 6.3 HDRP (DX11 NoDOF) shows clear radial corner darkening and glass-edge color fringing. Unity's `Assets/Main.unity` global `Lens` volume (`Assets/Volumes/Lens.asset`, weight `1`) enables procedural `Vignette` (`intensity=0.25`, `smoothness=0.2`, `roundness=1`, `rounded=0`, black, center `(0.5, 0.5)`) and `ChromaticAberration` (`intensity=0.07`, `maxSamples=6`, default RGB spectral LUT). Reproducing Unity's `UberPost` shader from `U0x_uber_in.raw` + `U0x_loglut3d.raw` drops MAE vs Unity final PNGs from **`7.07 → 1.02`** (`04`) and **`6.38 → 1.07`** (`05`), leaving only stochastic `FilmGrain` (`0.65`). Offline simulation on Atlantis `spec0217` captures predicts 5-view MAE dropping from **`15.92 → ≈13.90`** with recalibrated per-zone exposure (`+0.20 EV`, since Unity's `uber_in` is `+0.17`/`+0.21 EV` brighter than Atlantis's P5.24 pre-vignette HDR).

## Goals

- Persist optional procedural `vignette` and `chromatic_aberration` camera groups losslessly (scene source, artifact v21, World schema, generated bindings).
- Execute CA → vignette in linear HDR inside `output_transform.slang` using a Vulkan 1.0 / SPIR-V 1.0 specialization constant `kApplyLens` (`constant_id(2)`).
- Keep frames byte-identical when both effects are off (161/161 existing goldens unchanged).

## Non-Goals

- `FilmGrain` (stochastic; irreducible `≈1 RGB8` residual vs Unity).
- Masked vignette, custom vignette color/center, custom spectral LUT texture.
- Lens distortion, Panini projection, or Android-specific shader tuning (Android shares this path).

## Requirements

### Functional

- **R1 (Scene grammar & lossless serialization).** Add two optional camera node groups (default-off, omitted by `serializeSceneSource()` when equal to no-group defaults per Spec 0065):
  - `vignette=<intensity> <smoothness> <roundness> <rounded:0|1>` — domains: `intensity ∈ [0, 1]`, `smoothness ∈ (0, 1]`, `roundness ∈ [0, 1]`; color fixed black, center fixed `(0.5, 0.5)`.
  - `chromatic_aberration=<intensity>` — domain: `intensity ∈ [0, 1]`; `maxSamples` fixed at `6`, built-in 3-texel RGB spectral LUT.
- **R2 (Artifact schema v21 & World Camera).** Introduce `kSceneLensArtifactSchemaVersion = 21` with two optional camera group bits (no change to older versions). Add trailing `CameraLens` struct to `atlantis::world::Camera` with `vignetteActive()` / `chromaticAberrationActive()` helpers; expose World schema properties and regenerate gameplay C++/C# bindings and codec vectors (no C ABI version bump).
- **R3 (`output_transform` math & ordering).** When either effect is active (`kApplyLens = true`), apply in linear HDR **before** exposure, Reinhard tone mapping, shadow grade, and look LUT:
  1. **Chromatic Aberration** (HDRP `UberPost.compute:137–156`): `amount = intensity * 0.05`, `coords = 2 * uv - 1`, `end = uv - coords * dot(coords, coords) * amount`, `samples = clamp(int(length(screenSize * (end - uv) / 2.0)), 3, 6)`. Accumulate `s * filter` at `t = (i + 0.5) / samples`, `pos = uv + (end - uv) * i / samples` using bilinear 3-texel RGB spectral weights; divide by `sum(filter)`. Skip loop when `amount == 0`.
  2. **Vignette** (HDRP `UberPost.compute:200–206`): `k = intensity * 3.0`, `d = abs(uv - 0.5) * k`, `d.x *= lerp(1.0, aspect, rounded)`, `d = pow(saturate(d), (1.0 - roundness) * 6.0 + roundness)`, `vf = pow(saturate(1.0 - dot(d, d)), smoothness * 5.0)`, multiply HDR RGB by `vf`.
- **R4 (Off-path invariance).** When both effects are off, bind the `kApplyLens = false` pipeline with zero behavioral change; all existing goldens remain bit-identical.

### Non-functional

- **Performance:** Zero extra render passes or fullscreen copies; when active, 3–6 bilinear taps + 2 `pow` ops inside `output_transform`.
- **Memory:** Zero new textures, buffers, or descriptor bindings; push constants stay well under Vulkan 1.0's 128-byte minimum (`≤48 B` for the combined LUT + shadow-grade + lens variant).
- **Portability:** Core Vulkan 1.0 / SPIR-V 1.0 only; same shader runs on Windows and Android.

## Proposed Design

Follow the Spec 0173 (`depth_of_field`) and Black Sky (`09fd8916`) precedents for camera-group plumbing and the Spec 0197 / ADR 0238 specialization-constant pattern on `shaders/output_transform/output_transform.slang`:

- Add `[[vk::constant_id(2)]] const bool kApplyLens = false;` and append 7 lens floats (`vignetteK`, `vignetteSmoothnessExp`, `vignetteRoundnessExp`, `vignetteRounded`, `caAmount`, `screenWidth`, `screenHeight`) to `ExposurePushConstants` (total fragment push bytes: `32` base, `44` shadow-grade, `48` look-lut; vertex stage stays `4` bytes). Update `FRAGMENT_PUSH_BYTES` in `shaders/CMakeLists.txt` (needed because `compile_and_validate` checks exact declared size); **zero new `.spv` files**.
- Key pipeline caches in `SceneRenderPipeline` by `(format, shadowGradeActive, lensActive)` (and base/shadow-grade variants) so `lensActive == false` uses `kApplyLens = false` and skips lens math entirely.
- **Documented HDRP difference:** Atlantis composites bloom before `output_transform`, so CA also affects bloom when bloom is enabled. Bistro has `bloom=0`.

## Architectural Impact

- **Data format & World schema:** Bumps scene artifact version to **v21** (`kSceneLensArtifactSchemaVersion`) and adds optional `CameraLens` properties to `world::Camera` and generated gameplay/C# bindings.
- **ADR:** Recorded in [ADR 0261](../adr/0261-camera-lens-post-effects-in-output-transform.md).
- **Unchanged:** RHI, RenderGraph, Renderer module boundaries, C ABI version, and dependencies.

## Alternatives Considered

- **Separate post-process pass:** Rejected — adds a full-screen pass, intermediate HDR target, and memory copy for ~15 ALU ops.
- **Bake vignette into 3D look LUT:** Impossible — vignette and CA are spatially varying.
- **Content-only exposure shift:** Rejected — offline simulation shows exposure alone cannot lower 5-view MAE below `≈15.92` (`+0.10 EV` worsens to `16.05`).

## Testing & Verification Plan

- **Unit tests (R1, R2):** Parse/serialize round-trip, default omission, domain refusals, v21 cook/decode conformance, World schema & property access, generated binding/codec-vector checks.
- **GPU test (R3, R4):** `[spec0220]` test on a flat HDR frame verifying analytic vignette falloff (corner factor `0.7192` at `intensity=0.25, smoothness=0.2`, tolerance `±1 RGB8`), CA R-vs-B edge shift, and byte-identical output when off; Fatal VVL clean.
- **Regression:** Full non-GPU/GPU CTest suites and `161/161` image-regression goldens unchanged (zero golden refresh).
- **Bistro 5-view live verification (content):** Add `vignette=0.25 0.2 1 0 chromatic_aberration=0.07` and recalibrate per-zone EV (`+0.20 EV`: ext `cam_ev=7.085`, int `cam_ev=1.635`; single scalar per zone, disclosed as content). Target 5-view MAE `≈13.9` (accept `≤14.4`, no view regressing `>0.3` vs P5.25).
- **Gates:** `--gate --applies` + formal perf gate (report `incomparable` honestly if driver has no baseline); Android build note.

## Risks & Open Questions

- `compile_and_validate` validates exact `FRAGMENT_PUSH_BYTES`; implementation will confirm whether `output_transform` off-path pipelines pass `32/44/48` bytes cleanly under Fatal VVL while keeping `kApplyLens = false` bit-identical.
- Bistro `01`–`03` lack dumped `uber_in`, so the `+0.20 EV` content recalibration is anchored on `04`/`05` linear HDR ratios (`+0.17`/`+0.21 EV`) and confirmed by the 5-view offline sweep.

## Out of Scope / Future Work

- Residual `FilmGrain` (`≈1 RGB8` floor) and exterior foliage/shadow/blue-tilt deltas remain outside this spec.
