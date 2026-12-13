# Scene sky background · review evidence

[Spec 0193](../../specs/0193-scene-sky-background.md) · [Plan 0193](../../plans/0193-scene-sky-background.md) · [ADR 0234](../../adr/0234-scene-sky-background.md)

The Windows Release candidate is based on 334654bf. Source through 8306dd13 includes the implementation and tests. Subsequent integration of #555 changed documentation only. The original P4 delivery is unchanged. The separate editable candidate uses the same content and cameras.

## Matched captures

![05 dining and 04 bar, Unity reference, Default and Black](overview.jpg)

Use Unity HDRP DX11 NoDOF 04 and 05 as the reference. Capture the Deferred viewport at 1920 × 1080 using 46° and 47° vertical FOV, respectively. Keep the four fills, directional intensity 0.055, inherited Studio, +2.25 EV, AO, SSGI, TAA and indoor LUT. Leave Bloom, DoF and shadow grading off. Change only the background and compare independent Default, Black and restored Default launches.

| Measurement in RGB8 codes | Default | Black | Threshold |
|---|---:|---:|---|
| 05 background, frame 62 | 145.5780 | 11.4082 | ≥80% decrease, observed 92.16% |
| 05 full frame | 32.5430 | 27.6062 | ≥3.0 decrease |
| 05 covered | 28.1935 | 28.1975 | ≤0.1 absolute change |
| 04 full frame, frame 63 | 23.8672 | 23.8672 | ≤0.1 absolute change |
| 05 background, frame 96 | 145.5996 | 11.3880 | Warmup check |
| 04 full frame, frame 96 | 23.8814 | 23.8814 | Warmup check |

Mean absolute error uses all three RGB8 channels. Of 78,012 Default clear-depth pixels in 05, keep the 75,128 where Unity reverse depth is zero and neither Default nor Unity transparency changed color. Freeze this mask for Black. The row-major byte mask matches the prior P5 study. [Metrics](measurements.json) include hashes, covered-region checks and the one-pixel ring around the background. Difference triples are mean absolute channel error, maximum channel error and number of changed pixels. The three exterior Default outputs matched their base RGB8. The 05 Default to base check differed by one code in three pixels.

![Window frames, dining glasses and bar](crops.jpg)

Depth, opaque payload, prefiltered environment and DFG matched, as did covered RGBA16F values in resolve. All Black clear samples were (0,0,0,1). With AO, GI and TAA off, covered final pixels matched exactly, including the ring. With the P4 filters on, 8,579 ring pixels changed and 477 covered pixels outside that ring changed. The 04 and 05 restored images matched Default final RGB8. Individual intermediate differences remain in the measurements. The 05 foreground glass crop did not change. Glass rims, lamps and wood still differ from Unity.

![05 before motion, during a 6.85 cm slide and after settling](motion.jpg)

The viewport readback fixture recorded 194 frames per setting and shot. Frame 192 cuts to the other view. Both the initial frame and cut reject history. The first, second and seventh frames after each background Apply matched the corresponding cold start. A separate 960 × 540 capture check preserved live history. The 1080p simultaneous independent capture was refused under the existing budget. Human review of motion and glass remains pending.

## Synthetic controls

![Warehouse, Default and Black](synthetic.jpg)

Explicit Warehouse, metallic and dielectric spheres, emissive, Mask holes, Blend over clear and one planar receiver. The 185 × 184 planar HDR target, depth, environment, DFG and opaque payload matched byte-for-byte. Both event lists contained 14 captured events. Covered resolve matched on all 191,789 pixels. Blend changed 188,305 background pixel values in Black. Headless checks also exercise open and fully covered views and absent sky.

## Windows gate

The [applicability check](gate-applies.json) selected the frame path. The [formal gate](windows-gate.json) failed with exit 4 on RX 7900 XT. RenderGraph and Renderer CPU increases were 0.1017 ms and 0.1043 ms against 0.1000 ms tolerance for each. The two zones overlap. Baselines and protocol remain unchanged.

Amazon Lumberyard, *Amazon Lumberyard Bistro*, July 2017, [NVIDIA ORCA](https://developer.nvidia.com/orca/amazon-lumberyard-bistro), [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). The comparison shows BistroInterior_Wine imported into Unity and Atlantis with adjusted lighting, camera and background.
