# ADR 0215 — Display-linear camera LUT in the existing output pass

- **Status:** Accepted
- **Date:** 2026-12-06
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer decision recorded in [PR #509](https://github.com/slmao/Atlantis/pull/509), 2026-12-06
- **Related Spec:** [Spec 0172](../specs/0172-camera-3d-look-lut.md)

## Context

Unity HDRP combines contrast, saturation, white balance and other adjustments
with ACES in a LogC-indexed table in the recorded SDR pipeline. The Bistro
control keeps ACES fixed and shows changes at the same HDR inputs. Atlantis
already owns Reinhard, exposure, sRGB transfer and a camera's optional shadow
grade in one pass under [ADR 0068](0068-hdr-color-pipeline-output-transfer-architecture-and-tone-mapping-contract.md),
[ADR 0075](0075-manual-camera-exposure-data-and-output-transform-contract.md)
and [ADR 0209](0209-camera-owned-shadow-grading-in-output-transform.md).
The study supports a second color transform while keeping those operators.

## Decision

**D1 — Display look.** Define the lookup domain and output as SDR display-linear
Rec.709/D65 in `[0,1]`. Apply it to the shadow-graded (if enabled), tone-mapped
color and interpolate with the original display-linear RGB by camera strength.
Write the same alpha and use the existing target's sRGB transfer once. An
ACES or LogC stock LUT must be converted to this contract offline before
import. The `.cube` reader provides no implicit space conversion.

**D2 — Texture representation.** Cook the constrained `.cube` into the
existing Texture asset with a versioned single-mip linear `RGBA16F` layout.
Keep the asset type, catalog and RHI API. Width 1089, height 33, with integer
texel `(b*33+r,g)` storing output RGB from the red-fastest file and A=1. For
`p=32*clamp(rgb,0,1)`, sample existing 2D clamp-to-edge bilinear support at
texel centers `(floor(p.b)*33+p.r+0.5,p.g+0.5)` and
`(min(floor(p.b)+1,32)*33+p.r+0.5,p.g+0.5)`, normalized by the atlas extent.
Interpolate the two reads by `fract(p.b)`. LOD stays at zero. The maximum R
and G coordinates address the center of the final texel of that slice.

**D3 — Ownership.** The authoring Camera owns the optional texture GUID and
strength. World carries the resolved ID and scalar. Runtime validates and
realizes selected assets through the ordinary texture upload RenderGraph
path and shares immutable sampled images across capture and live draws.
Borrowing and fences use existing lifetimes. Renderer chooses a target-specific
enabled output variant and borrows the resolved binding. Absence, zero weight,
or failed realization selects the original variant for the corresponding
shadow-grade state. A default scene creates no LUT GPU work or persistent images.

## Consequences

### Positive

- The existing output pass uses one sampled texture and needs no
  full-resolution intermediate. Filtered 2D half-float textures supply the
  math of a 3D color table.
- The payload per `RGBA16F` atlas is 287,496 bytes (about 0.274 MiB). A shared
  LUT needs no extra copy for an independent capture. Vulkan alignment and
  staging are measured in implementation.

### Negative / Trade-offs

- The cooked texture representation and authoring schema versions grow. The
  tool must reject incompatible authored tables. Two filtered fetches and
  the slice interpolation add enabled bandwidth and GPU time.
- Interpolation and half-float quantization change enabled pixel values
  slightly. Identity and ramps need tests, while Off must be bit exact.

## Alternatives Considered

- A native `Texture3D` would use one filtered access but expands RHI image
  dimensions, upload layouts and validation. A 2D strip uses current support.
- An RGBA8 strip would require less storage, with the smallest code steps
  most visible near black after sRGB. The measured table uses half-float.
- A Unity table before tone mapping brings along an ACES transform and a LogC
  contract or calls for a separately configurable tone mapper. The qualified
  look lives on top of the existing output curve.
- A second fullscreen pass requires extra frame resources for the same local
  per-pixel operation. The existing output shader already has the exact color
  at the proposed application point.
