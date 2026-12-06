# Bistro camera TAA design evidence

## Capture inputs and camera alignment

Atlantis base `ffbf19ccc3810c07bf7c863c7d925681dada2648` is the merge of #504.
Rebuilt Windows Vulkan Release from that commit and used a disposable copy of
the delivered daytime scene. TAA is absent on main. The published Atlantis
frames are the current Off baselines. The active fixture exposure is +2.1 EV
and AO is Off. RenderDoc references are Unity 6000.3.30f1 HDRP 17.3.0 DX11:
`D:/BistroUnity/Logs/RenderDoc/Bistro-DX11-NoDOF/02-vespa.rdc` and
`03-terrace-arcade.rdc`. [Source camera CSV](Camera-Positions.csv) ·
[Atlantis camera matrices and checkpoints](atlantis-settings.json) ·
[Locked compositions](alignment-preview.jpg).

The 02 eye `(10.51, 1.834, 4.55)` aims at `(6.8, 1.8, -2.8)` with 26° vertical
FOV. The 03 eye `(3.7, 2, 15.3)` aims at `(-13, 3.5, 10)` with 38° vertical
FOV. Both views are 1920×1080. Use the established exterior registration
`Atlantis = 0.62484869 * (-Unity.x, Unity.y, Unity.z) + (3.72313428, 0.01667932,
-0.92731733)`. On Atlantis use the same orientations with near 0.045 and far
200. Check the 02 center of the front wheel, menu stand and green doorway,
and the 03 railing, awning tip and arch. Scene details and appearance differ
between engines. Judge temporal A/B differences within each engine.

## Original Unity RenderDoc pipeline

| Event group | 02 | 03 | Observed input and output |
| --- | ---: | ---: | --- |
| `CameraMotionVectors` | E4781 | E3809 | Reads the R32 camera-depth mip-chain atlas, samples camera depth, writes 1920×1080 RG16F motion. Full camera depth/stencil is also bound. |
| `TemporalAntialiasing` | E11611 | E10655 | Reads motion, R32 depth atlas, current R11G11B10 HDR, previous R11G11B10 history. Writes resolved HDR and next history as an UAV. |
| `Excluded From TAA` draw inside TAA group | E11621 | E10665 | Reads current camera color and writes to the same resolved target without a history UAV. The HDRP source labels this a stencil-conditioned exception. |

The recycled resolved attachment is named `CameraSSSDiffuseLighting` in both
captures. The bindings at these events identify its use as resolved color.
The two existing exposure textures at each shot have multiplier `0.000385803`
and EV `11.07681465`. [02 trace](02-vespa-events.json) · [03 trace](03-terrace-arcade-events.json)
· [02 exposure](02-vespa-exposure.json) · [03 exposure](03-terrace-arcade-exposure.json).

Atlantis currently has windowed and offscreen main D32 and scene-linear HDR.
Ordinary D32 is attachment-only. AO's distinct sampleable depth is pre-shading
opaque-only and exists only when AO prepares successfully. Shadow and planar
images describe different projections. Acquired image reuse does not expose
valid color history for the previous view. Current camera view/projection,
viewport and scene generation are available. There is no camera motion target,
retained previous view or per-object velocity. This is why the ADR proposes
sampling current main D32 and retaining view-local state. Previous-view HDR
cannot come from an independent screenshot or the prior shadow map.

## Sequence findings

The reference experiment uses HDRP StandardRenderRequest on its own camera
history channel in the disposable `StageProject`. Fixed exposure is 11.076815
EV from the captures. AO, SSGI, motion blur, DoF and dynamic resolution are Off
in both takes. Unity's HDRP TAA quality and blend use the staged camera values
when On. Cameras warm for 16 frames, record 24 stationary, 48 moving, then 24
stationary frames. Movement is a 0.22 m camera-right smoothstep with fixed
orientation. Frame numbers are on a 60 fps timeline. The registered Atlantis
travel is 0.13747 m. Both renderers held the authored scene, camera lens and
lighting fixed within their own takes. [Frame trajectory](trajectory.csv) ·
[Animated Off/On tracked crops](tracked-regions.gif) · [Native comparison labels](tracked-regions.jpg).

The ROI tracker registers horizontal movement from Off and applies the same
subpixel offsets to On. Measure mean absolute adjacent-frame Rec.709 luma
in 8-bit display levels in the moving interval. Compare the first final-pose
frame (71) to the median of held frames 88–95 to show settling. The last
measure is RMS finite-difference gradient on the settled median. These
metrics measure temporal residue and sharpness together with the playback.
They do not isolate a physical ghosting contribution from antialiasing.

| ROI | Moving mean delta Off → On | Moving reduction | First hold vs settled mean Δ Off → On | Settled edge-gradient RMS Off → On |
| --- | ---: | ---: | ---: | ---: |
| 02 wheel hub and rim | 2.186 → 1.871 | 14.4% | 1.132 → 1.730 | 9.758 → 9.478 |
| 03 railing | 3.364 → 2.253 | 33.0% | 1.122 → 2.065 | 11.841 → 10.364 |
| 03 awning tip | 3.432 → 2.547 | 25.8% | 1.450 → 2.378 | 16.454 → 14.310 |

The railing has the largest reduction in crawl during the slide. The first
held frame retains more temporal residue with TAA in all three regions. The
awning and railing show the largest contrast loss after settling. Stationary
frame differences rose slightly with jitter. See [all sample metrics](sequence-metrics.json).

A one-time 03-to-02 camera identity cut and an independently fresh 02 camera
both report `reset=True` and jitter index zero on their first rendered frame;
sampled frames in the running takes report no reset and advance the index.
The two Unity cold frames have mean RGB difference 1.93 levels and p99 7/255.
This verifies the history reset flag, with residual first-frame differences
left unattributed. The proposed Atlantis deterministic matched cut/fresh check
is stricter. [Unity history trace](unity-history.txt).

Full 96-frame PNG sequences and manifests for each state, cut frames, native
RenderDoc extraction, temporary Unity runner, and the six Atlantis baseline
checkpoints are under `D:/bistro-taa-design`. Neither product renderer nor the
original Unity project or delivered Atlantis scenes were changed. The proposed
Atlantis GPU and memory limits are design budgets. The only Atlantis frames
in this phase are the merged-main baseline and alignment checkpoints.
