# Bistro close-up far-depth-of-field study

The design fixture is the **old 691 × 343 scooter close-up**, with a
19.2647° vertical FOV and no camera change in either pair. The newer
1080p no-DoF shots are separate regression fixtures. Their 02 scooter
uses 26° and has a different pose.

[Full frame](01-full.jpg) · [Four sample boxes](02-crops.png) ·
[Depth-edge control](03-edge.png) · [Raw measurements](metrics.json) ·
[RenderDoc export receipts](replay.json)

## Captures

| Source | Stage | EID, resource and format |
|---|---|---|
| Unity Game Camera DX11 | First TAA output / DoF input | E36441, #23571, R11G11B10_FLOAT |
| Unity | Circle of confusion | E36464, #23698, R16_FLOAT view |
| Unity | DoF combine, before second TAA | E36621, #23588, R11G11B10_FLOAT |
| Unity | Camera-only final blit | E36737, #15336, sRGB RGBA8 view |
| Atlantis Vulkan, 6ab49683aef1 | Opaque HDR and main depth | E43541, #8698 RGBA16F, #8694 D32 |
| Atlantis | Final Blend output and main depth | E47359, #8698 RGBA16F, #8694 D32 |
| Atlantis | Output transform | E47374, #8674, BGRA8 UNORM |

On the reference workstation the inputs are
`D:/BistroUnity/Logs/RenderDoc/Bistro-GameView-DX11.rdc` and
`D:/bistro-unity-match/rdc-shadow-shift/atlantis-closeup_frame136.rdc`.
The latter's `rdc.scene.txt` and `view-rdc.json` in the same folder are
the original locked fixture. [Exact settings](settings.json)

RenderDoc reopened both files and exported the resources in the table.
DX11 middle stages were flipped vertically to register to the Game
Camera image. Unity compares two pre-exposed stages with no exposure
change (0.000385803; captured EV100 11.076815). E36621 precedes the
second TAA and color grading. The original Unity physical camera
settings are 55 mm, Vertical Gate Fit, f/1.2, focus 12 m, ISO 200 and
1/3000 s. The test uses the actual frame projection. See the
[HDRP 17.3 DoF reference](https://docs.unity3d.com/Packages/com.unity.render-pipelines.high-definition@17.3/manual/Post-Processing-Depth-of-Field.html).

The Atlantis controlled pair derives from one immutable linear input.
Its original +2.25 EV, channel Reinhard, sRGB and 8-bit rounding reproduce
the saved swapchain image within 1 code value maximum and 0.0312 code
values average per channel. TAA, tone/look grading and Bloom remain Off in
both images. The offline gather consumes only opaque HDR with its own
depth. Pixels changed by Blend are kept from the captured pre-output HDR
in both offline states. This is a protection proxy for the offline test.
The proposed runtime continuation draws actual blended surfaces after
DoF, so it needs its own visual and Vulkan verification. For example, the
wall box includes 934 pixels changed by Blend in this capture, while the
door and paint boxes contain none.

## Results

Coordinates are left/top inclusive and right/bottom exclusive. Edge
strength is mean linear-Y Sobel magnitude divided by the sample box's
mean Y, excluding its one-pixel boundary for the gradient. The values
are within-engine deltas. Different baseline renderers still produce
different radiance and edge contrast.

| Sample | Box | Unity HDR edge / mean Y delta | Atlantis offline edge / mean Y delta |
|---|---|---:|---:|
| Far door and arch | 356,150 → 410,216 | −23.29% / −0.45% | −18.97% / −0.06% |
| Far wall | 367,87 → 427,134 | −19.53% / −0.60% | −22.69% / +0.04% |
| Paint including edge | 467,126 → 495,154 | −9.10% / +0.42% | −0.20% / +0.03% |
| Handlebar/wall boundary | 416,100 → 472,169 | −9.99% / +0.43% | −15.13% / −0.24% |

The far samples show ~1.66 px median Unity CoC. Atlantis median view
depths are 52.12 m at the door, 51.66 m at the wall and 2.48 m for the
paint box. The offline candidate uses 6.0 m focus, 0.15 inverse-metre
transition and a 1.32 px radius cap at the 343px height. It leaves all
49 pixels of the more narrowly defined paint highlight [471,140 →
478,147] HDR RGB identical and keeps mean Y at 0.303515. In the
handlebar crop, the 1,590 in-focus, unchanged-by-Blend pixels show zero
RGB8 delta. Disabling just the depth/CoC gate gives 49 background
pixels nonzero weight from taps at least 18% closer, with up to 24.3%
contribution to a pixel. Comparing the two rendered previews at these
49 pixels gives a 15.8 RGB8 p95 and 26 maximum largest-channel delta.
The enabled gate gives these nearer taps no contribution. A narrow
sharp fringe remains next to the softened wall and transparent outlines
stay sharp. Unity's stronger whole-pipeline softening, lighting, textures
and independent grading remain visible differences.

## Reproduce

Run `qrenderdoc --python export.py` with the two captures present at the
paths above. The export writes to `D:/bistro-dof-study` by default. Set
`ATLANTIS_BISTRO_DOF_STUDY` to use another existing directory. Copy
`offline.py` there, then run `python offline.py` with NumPy and Pillow. The scripts are [RenderDoc export](export.py) and
[offline comparison](offline.py). The checked-in renders and JSON
contain the measurements only. The complete raw export and diagnostic
log are preserved on the workstation in `D:/bistro-dof-study`.

The 1080p Off camera source is
`D:/BistroUnity/Logs/RenderDoc/Bistro-DX11-NoDOF/Camera-Positions.csv`.
Those views and the already delivered daylight pair are implementation
regressions, separate from the original close-up. The study used only
captured inputs. The proposed PC timing and memory limits are in the
[Spec](../../specs/0173-camera-depth-of-field.md). GPU and allocation
measurements require the approved implementation.
