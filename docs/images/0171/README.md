# Bistro SSGI design evidence

[Full camera frames](comparisons.jpg) · [Tracked sample crops](sample-crops.jpg)
· [RGB, luma and warm-up measurements](sample-metrics.json) · [Capture hashes,
bindings, camera and fill settings](capture-receipts.json)

![Unity SSGI Off and On with Atlantis baselines](comparisons.jpg)

## Controlled Unity capture

Unity `6000.3.30f1 (2fdaaa454674)`, HDRP `17.3.0` (`eb479e583536`), D3D11,
1920×1080. An unsaved volume in the original capture staging project overrides
`GlobalIllumination.enable` and explicitly selects Ray Marching. Both states
keep the original TAA, AO and lighting settings. Physical lens, vertical gate
fit, near/far 0.1/100, fixed EV 11.076815 and disabled DoF are shared. Both
exposure textures read exactly `0.0003858027339` at every inspected lighting
event. The four original soft point fills are retained in 04 and absent in 02.
The same camera renders 55 warm-up frames per state, with 32, 40 and 48 sampled,
then captures frame 56. Across the reported sample boxes the largest frame 48→56
change in mean linear display luma was 0.42% in either state. AO settings match,
although the stochastic AO textures differ slightly. AO mean shifts by at most
0.23 of one R8 code value across the boxes.

| View | Unity camera position | Target | Vertical FOV | Atlantis |
| --- | --- | --- | ---: | --- |
| 02 scooter | (10.51, 1.834, 4.55) | (6.8, 1.8, −2.8) | 26° | [Pose and registration](atlantis-02-settings.json) |
| 04 interior bar | (−7.5, 3.45, 1.6) | (−10.1, 2, −5) | 46° | [Pose, registration and four fills](atlantis-04-settings.json) |

### Visible change and scope

Top-left pixel boxes, upper bounds exclusive. Read `R11G11B10_FLOAT` from
the TAA input. Map the replay's bottom-up raw rows to camera PNG coordinates.
The orientation was checked using full-frame luma correlation with final output
(0.831 exterior and 0.893 interior). Compute mean linear Rec.709 Y. Pre-TAA
HDR retains the same pre-exposure in both states. Final PNG Y is linearized from
sRGB and measures the net effect through post-processing. These two stages use
different units.

| Unity sample | Rectangle (x0,y0,x1,y1) | Pre-TAA HDR Y Off → On | HDR Δ | Display Y Δ |
| --- | --- | ---: | ---: | ---: |
| 02 menu face | 600,592,685,745 | 0.11322 → 0.11065 | −2.27% | −3.63% |
| 02 directly sunlit stone | 303,880,370,921 | 1.73662 → 1.72766 | −0.52% | +0.11% |
| 04 dark bar fascia | 923,589,974,736 | 0.10849 → 0.09133 | −15.82% | −23.13% |
| 04 fill-lit red wall | 235,109,328,155 | 0.24089 → 0.22518 | −6.52% | −10.32% |
| 04 rear dark wood | 1305,275,1340,341 | 0.21513 → 0.18688 | −13.13% | −16.22% |

The outdoor menu change is modest. Interior SSGI with fallback changes the
balance across the fascia and filled wall, and the output curve makes the
relative shadow change larger. Signed changes are already present before TAA.
The old −70.8% shader-replacement probe zeroed the bound GI signal while the
rest of the On shader remained active. Keep that result as path attribution.
The tests above use the real volume switch and its normal fallback path.

### RenderDoc event path

| Function | 02 SSGI On | 04 SSGI On | Bound data |
| --- | --- | --- | --- |
| Find hits | E8811 | E40541 | Normal buffer and packed depth pyramid → `SSGI Hit Point` R16G16 |
| Resolve hits and misses | E8860 | E40590 | Previous colour pyramid, previous depth, motion, exposure, probes and hit points → diffuse lighting |
| Temporal and spatial filters | E8887/E8904, E8928, E8955/E8972, E8996 | E40617/E40634, E40658, E40685/E40702, E40726 | Temporal histories and validation then normal/depth-guided diffuse filters |
| Light loop | E9225 | E40955 | Filtered `CameraSSSDiffuseLighting` at read slot 8, AO, GBuffer, light/shadow inputs → HDR camera colour |
| TAA input and composition | E11609 | E46299 | Current HDR, motion, depth and separate TAA history. The filtered GI image is reused as a later output by HDRP; export it at the light loop event |
| Off light loop | E8987 (02 Off) | E40717 (04 Off) | No SSGI trace or filter markers. Slot 8 is black, while the regular light, shadow, sky, AO and material inputs are still bound |

The installed HDRP source confirms that `GetIndirectDiffuseMode` selects Off
and `RenderScreenSpaceIndirectDiffuse` returns its default black resource. The
opaque light loop consumes `_IndirectDiffuseTexture` only in the active mode,
where it replaces the regular diffuse fallback before material/AO processing.
On misses, the configured HDRP hierarchy permits reflection probes and sky.
The GBuffer3 readback from the sampled surfaces includes the HDRP AO-only tag
`(2048, material AO, 1024)`, so its packed RGB cannot be interpreted as a baked
radiance sample. The individual source weights within Off ambient lighting
were not isolated by this experiment. [Unity's SSGI reference](https://github.com/Unity-Technologies/Graphics/blob/master/Packages/com.unity.render-pipelines.high-definition/Documentation~/reference-screen-space-global-illumination.md)

## Atlantis baseline and starting point

Recaptured using the verified `086fae89` runtime. The merge at `7f48e634`
has identical compiled inputs. Unit registration reflects Unity X and uses
the established exterior planter and interior stool landmarks. Some furniture,
foliage and material differences remain visible. The fills in the isolated
interior fixture preserve position, tint and falloff scale. Their Atlantis
intensities are an existing reproduction calibration, in Atlantis units. The
active camera exposure is +2.1 EV outside and +0.2 EV inside. Both use the
original scene authoring with AO and TAA disabled for the cold Atlantis baseline.
The 04 fixture excludes shot-specific contact overlays and contains no ambient
environment. The proposed effect therefore can add visible bounce in this
fixture. It cannot assume an existing environment term to subtract or explain
the warmer floor and overall brightness difference.

The current engine evidence is in `src/renderer/src/renderer.cpp` (forward
draw and AO/TAA graph), `shaders/pbr_ibl/pbr_ibl.slang` (diffuse IBL and AO
term), `src/runtime/src/runtime_application.cpp` (sampled D32 and TAA history),
and `src/vulkan_backend/src/vulkan_device.cpp` (single colour attachment).
Study controls and capture scripts are local to `D:/bistro-ssgi-design/`.
The four fresh `.rdc` files and raw exports are in that directory. The receipt
has the exact paths, source hashes, replay events and projection matrices.
The proposed Atlantis GPU and allocation limits are design budgets. Actual
performance and visual benefit require the approved implementation.
