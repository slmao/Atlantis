# ADR 0216 — Camera-owned far depth of field in the forward graph

- **Status:** Accepted
- **Date:** 2026-12-07
- **Deciders:** Atlantis maintainers
- **Acceptance:** slmao, 2026-12-08, [PR #511](https://github.com/slmao/Atlantis/pull/511)
- **Related Spec:** [Spec 0173](../specs/0173-camera-depth-of-field.md)

## Context

Bistro's old Unity close-up shows independent far-door and wall softening
between the HDR events before and after DoF. The locked Atlantis view has
enough depth separation to reproduce a useful fraction of that effect
without changing light, material, exposure or output curve. The same
camera D32 attachment has byte-identical values before and after Blend,
while main HDR RGB changes in 10,140 pixels. Applying DoF to that composed
color could assign opaque depth to a Blend contribution. The current
forward graph already provides sampleable main depth for TAA/SSGI and an
existing late Blend route with read-only depth. [Evidence](../images/0173/README.md)

## Decision

Use a camera-owned optional spatial far gather. The camera owns lens values
through the same source, artifact, World and shared authoring surfaces as
its other effects. Runtime resolves the active camera and admits a DoF view
only if its pipelines and images are available. The Renderer receives
borrowed view input, declares work in RenderGraph, and reads the existing
main depth attachment via a sampled view. DoF alone can request the
existing sampleable attachment configuration. On failure it falls back to
the existing path without suppressing unrelated features.

The opaque HDR sequence is forward shading, optional SSGI composition,
optional TAA resolve, then DoF. Produce a distinct RGBA16F target. Use the
existing fullscreen copy + depth-tested late Blend continuation when
blended draw items are present. With SSGI alone, defer its late Blend work
to this continuation when DoF is enabled. With TAA, insert before the
existing Blend continuation and reuse its target. The continuation reads
DoF HDR and main depth, keeps Blend order, depth tests, materials and
reflection bindings and never writes main depth. In the absence of Blend,
use DoF's output directly. Bloom and the output transform see the resulting
beauty HDR. Exposure, existing grading and transfer retain their order.
Depth or UI operations downstream retain existing attachment semantics.
TAA history stores the opaque pre-DoF signal. At present TAA jitter stays
below half a pixel, so sample the matching current depth texel and verify
thin-edge stability across real jitter phases.

Recover positive camera-axis z from the same raster projection and D32
value. For finite valid depth, compute

```
rRef = maxRadius343 * clamp((1 / focusMetres - 1 / z) / transitionInvMetres, 0, 1)
step = max(1, round(viewportHeight / 343))
```

Use the center (weight 1), four cardinal offsets (weight .70), four
diagonal offsets (weight .65), and four second-ring cardinal offsets
(weight .45), in units of step. For each offset, multiply by
`smoothstep(dRef − .60, dRef + .60, rRef)`, where dRef is offset length
in reference pixels. Tap depth and HDR color must address the same point
texel. Reject invalid/out-of-bounds taps, and multiply valid taps by
`smoothstep(.35,.75,tapRadius/centerRadius)` and
`1 − smoothstep(.06,.18,max(0,(centerZ − tapZ)/centerZ))`. Normalize the
weighted RGB and blend it over center with `smoothstep(.55,1.8,rRef)`.
Return source RGB for clear or invalid depth or zero mix. Preserve
source alpha. The edge gate avoids false foreground contributions before
they get into the background filter. [Offline comparator](../images/0173/README.md)

View-owned targets hold at most one new full-resolution HDR image and
one additional full-resolution continuation image if Blend is present
and TAA does not provide one. In the worst case two RGBA16F payloads cost
31.64 MiB at 1080p. The R5 limit allows alignment and any incremental
depth allocation size. Keep independent capture color and depth isolated
from the live frame. Retire allocations after in-flight work completes and
retrieve the old graph shape and depth requirement when Off.

## Consequences

### Positive

- The effect needs two sampleable inputs, one spatial gather and the
  existing late transparent drawing contract.
- Camera ownership gives Editor, captured and headless views identical
  setting semantics. The pass adds no history, per-material query or
  prepass.

### Negative / Trade-offs

- Main-depth single-layer visibility cannot blur Blend, sky or occluded
  background. Their contours can remain sharp when adjacent surfaces blur.
- Fixed bounded gathers can show a spatial sampling pattern at high
  contrast and maximum radius. TAA and transparent-continuation cases
  need image verification. One extra HDR copy plus continuation can be
  required with blended geometry.
- A true focus rack toward the background cannot blur the near foreground
  with this feature. The farther pixels alone become eligible as the
  start distance moves.

## Alternatives Considered

- Ungated color kernel. In the captured wall/handlebar boundary, allowing
  nearby texels contributes up to 24.3% wrong-depth weight and visibly
  spreads dark or blue edge color. Reject by depth before sampling color.
- Blur after transparent or after the display transform. The first
  assigns opaque depth to already-composited Blend RGB. The second
  filters tonemapped values and changes highlight behavior.
- Reproduce the full HDRP DoF chain. A lens-model importer, near-layer
  spreading, aperture-shape bokeh and temporal accumulation all add
  semantics and work outside the observed far-field requirement.
