# ADR 0261: Camera Lens Vignette and Chromatic Aberration in `output_transform`

- **Status:** Accepted
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** Accepted via joint human review (Design [PR #612](https://github.com/slmao/Atlantis/pull/612) merged as `95ed4511`)
- **Related Spec:** [Spec 0220](../specs/0220-camera-lens-vignette-and-chromatic-aberration.md)

## Context

Unity 6.3 HDRP enables procedural `Vignette` (`0.25`) and `ChromaticAberration` (`0.07`) in Bistro's global `Lens` volume. Offline verification shows these two effects account for most of the remaining post-process gap after Spec 0217 (Unity `UberPost` reproduction drops from `7.07 → 1.02` on `04` and `6.38 → 1.07` on `05`; Atlantis 5-view simulation drops from `15.92 → ≈13.90`). Atlantis already owns a single fullscreen `output_transform` pass (exposure, Reinhard, shadow grade, look LUT, sRGB encode) governed by specialization constants under [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md).

## Decision

1. Add two optional, default-off camera groups (`vignette`, `chromatic_aberration`) to the scene grammar, scene artifact **v21** (`kSceneLensArtifactSchemaVersion`), and `atlantis::world::Camera` (with generated C++/C# bindings; no C ABI bump).
2. Evaluate **CA → Vignette** in linear HDR (before exposure, tone mapping, and LUT) directly inside `shaders/output_transform/output_transform.slang`, gated by core Vulkan 1.0 / SPIR-V 1.0 specialization constant `[[vk::constant_id(2)]] kApplyLens` with 7 appended push-constant floats (`≤48 B` total fragment range; `FRAGMENT_PUSH_BYTES` updated in `shaders/CMakeLists.txt`). Zero new `.spv` files and zero new RenderGraph passes or GPU allocations.
3. Keep `kApplyLens = false` bit-identical for all existing scenes and goldens.

## Consequences

### Positive

- Matches HDRP's procedural formulas in linear HDR before tone mapping with zero extra pass or bandwidth overhead.
- Keeps the shader manifest count unchanged and preserves all 161 existing goldens.
- Same shader path runs on Windows and Android.

### Negative / Trade-offs

- Atlantis composites bloom before `output_transform`, so CA also applies to bloom when bloom is active (Bistro uses `bloom=0`).
- `output_transform` push-constant block grows by 28 bytes across its 4 shader declarations (still well under Vulkan 1.0's 128-byte minimum).
- Stochastic `FilmGrain` (`≈1 RGB8` floor) is intentionally excluded.

## Alternatives Considered

- **Separate fullscreen post-process pass:** Rejected — adds a render pass, intermediate HDR resource, and bandwidth cost for trivial ALU work.
- **Baking vignette into the 3D look LUT:** Impossible — both effects are spatially varying.
- **Content-only exposure shift:** Rejected — cannot reproduce radial darkening or edge color fringing (`15.92 → ≥15.92` / worsens at `+0.10 EV`).
