# Bistro Unity P5.19 · Directional shadow filtering

Candidate `56f56b7f` on `5065fc97` after [design PR #579](https://github.com/slmao/Atlantis/pull/579).
The maintainer confirmed joint approval and merge in the task conversation.
The [Spec](../../specs/0204-directional-shadow-pcf.md),
[Plan](../../plans/0204-directional-shadow-pcf.md) and
[ADR](../../adr/0245-directional-shadow-pcf.md) retain their review-time labels.

**R3 and R4 disposition.** On 2026-12-17 the maintainer accepted the
reported R3 and R4 findings for this candidate in the task conversation
and requested no further review of those findings. See
[implementation PR #581](https://github.com/slmao/Atlantis/pull/581).
This includes the four protected output pixels, the default and reopened
comparisons and the limitations of the historical daytime references.
The exact comparisons below retain their original results. This decision
does not establish a general tolerance or certify unmeasured performance.
No golden, published scene, threshold or baseline was changed. Checksums of
all eight files in the P5.18 installation manifest still match.

## Measured output

![Three exterior shadow details and visibility change](edges.png)

The three crops use the P5.19 exploratory coordinates, with nearest enlargement.
The scores use the entire registered support. Inputs were Unity HDRP DX11
NoDOF and real 1920 × 1080 Atlantis Vulkan Deferred launches with independent
histories. Frames 53, 57 and 45 retained AO, SSGI, TAA, +3 EV, the same
33³ LUT, 32 m width and 8 m depth offset. Bloom, DoF and grading of shadows
were off. The pinned masks use the Plan's unwarped depth, normals,
emission and unshadowed direct-light tests. Visibility on Unity is the
direct-light control estimate. Only visibility extraction and diagnostic
controls used shader replacements.

| View | Horizontal visibility MAE | Relative reduction | Edge RGB8 MAE | Frame RGB8 MAE | Post-SSGI HDR MAE × 1,000 |
|---|---:|---:|---:|---:|---:|
| 01 corner | 0.03800 → 0.03224 | 15.17% | 25.59 → 22.53 | 21.786 → 21.419 | 4.325 → 4.161 |
| 02 scooter | 0.03670 → 0.03416 | 6.94% | 32.39 → 30.53 | 24.856 → 24.656 | 5.864 → 5.802 |
| 03 terrace | 0.03910 → 0.03609 | 7.69% | 31.56 → 28.43 | 22.805 → 22.486 | 5.947 → 5.842 |

| View | Horizontal / edge samples | Direct MAE × 1,000 | Missed blocked | Excess blocked | Stable lit loss > 0.01 | Flips |
|---|---:|---:|---:|---:|---:|---:|
| 01 | 666,088 / 156,457 | 2.817 → 2.540 | 7,907 → 7,523 | 7,219 → 6,579 | 3 / 287,851 | 0 |
| 02 | 355,483 / 73,209 | 4.467 → 4.328 | 6,728 → 6,498 | 2,522 → 2,281 | 468 / 204,819 | 0 |
| 03 | 362,401 / 61,201 | 5.754 → 5.639 | 6,386 → 6,196 | 3,862 → 3,468 | 1 / 241,733 | 0 |

The [per-view measurements](metrics.json) include the Plan 0185 road
rectangles intersected with horizontal support. Road RGB8 MAE changed from
13.66 to 13.15, 19.54 to 19.22 and 20.74 to 19.98 respectively.
The largest stable loss fraction was 0.229% in 02. The two 120 × 68 crops
around (1752,774) and (1483,1003) contain 64 and 124 darkened stable pixels.
Maximum channel changes there reached 27 and 29 codes. Those clusters are
distinct from the four protected pixels.

![Scooter loss clusters and exact-control exceptions](loss.png)

### R3 exceptions

The menu and the two road probes matched throughout. Paving matched at
Resolve and after SSGI. In both HDR stages a single paint pixel at (1693,831)
changed by 0.00003052, within the explicit HDR exception. At TAA six paint
and twelve paving pixels differed. Each of the following final pixels
changed by one RGB8 code in at least one channel.

| 02 control | Final differences in top-left coordinates |
|---|---|
| Paint | (1691,831), (1693,831) |
| Sunny paving | (148,862), (169,863) |

An independent repeat of On at frame 57 reproduced all four control changes.
One unrelated final pixel differed between On runs. Forcing only the
captured current-frame receiver back to Off while keeping On history
restored (1691,831) to the Off value. The other three retained their On
values. This distinguishes the current receiver contribution from temporal
propagation. It does not justify a final-output tolerance. See the
[control coordinates, absolute maxima and repeats](controls.json).

### R4 default and restoration

The five fixed frames were 53, 57, 45, 63 and 62. In both complete batches
all G-buffer records, main depth, Resolve and SSGI outputs matched
the P5.18 reference bytes. The first observed changes were in TAA.

| Batch | Final RGB8 versus P5.18 | Maximum absolute channel difference |
|---|---|---:|
| Off, fresh process | 04 changed at (1135,318), (1136,318), (1136,319). Other views exact. | 1 |
| Off, reopened after the On trial | 01 changed at (475,138) and 03 at (1856,681). Other views exact. | 2 |

An earlier partial candidate before the loader correction also varied in
01 and 04. Unmodified `5065fc97` showed one final difference at (39,305)
in 01 and TAA differences in 04. Its additional 03 and 04 runs matched
final output. These observations show variation on the base but do not
establish that every discrepancy predates this change. The earlier
exploratory 01 check and 03 restoration failures remain in the local
P5.19 archive. No repeat replaced a scored frame.

The legacy daytime corner and terrace required rebuilding the archive
from the scene package and available stock assets. Both the normal and
caster-disabled PNG pixels matched the base executable on these same
inputs. The old delivery PNGs differ even on the base (22,382 corner and
207,558 terrace pixels with shadows). Exact historical reproduction remains
unverified. The existing directional depth-offset GPU regression passed.

### Motion

![Start, midpoint, arrival and settled frame for each live camera](motion.png)

All three live On cameras moved 0.25 m right in eight steps without
rotation. The last sample followed 32 additional frames. Each sequence
has ten distinct frames with Deferred, SSGI, TAA and the same shadow map.
The steps on the paving are softer and the thin terrace shadows remain
visible. These stills cannot establish the absence of shimmer or ghosting.
The maintainer waived further static and motion review for this candidate.
A supplemental Off sequence was interrupted during a host
session change. A second attempt timed out writing the eighth 02 capture.
Neither incomplete sequence was scored. The local review page contains
all 30 On frames plus Unity, Off, On and visibility change for each view.

## Authoring and rendering

- Old formats, canonical v23 source and v20 artifacts, both backgrounds,
  camera LUT closure, schema stability, point-light rejection and atomic
  kind changes have automated coverage. Initial count and conformance
  failures led to updated assertions and regenerated vectors. An initial
  enabled load failed with `UnsupportedArtifactSchema`. The loader now checks
  both background cases. The separate minimum-version check in
  `src/asset_system/src/decode_scene.cpp` needs explicit file-list approval.
- The live Editor model used the Inspector, Apply controller and history
  against a disposable 1,823-node scene. On, Undo and Redo applied at
  generations 1, 2 and 3. Save succeeded. The Editor App independently
  opened a CLI-saved On scene and reported On through its shared session.
  CLI save, recook, reload and reset on both paths reproduced both
  diagnostic pairs exactly. Disabling casters removed the toggle effect.
- For all three view pairs only bytes 158–159 changed in the 13,328-byte
  camera record (float at offset 156, light offset 12). The map, camera
  matrices, G-buffer and main depth hashes match. All six captures show
  the same 1,030 shadow events and D32 hash. No additional pass, draw or
  variant was introduced. The observed shadow allocation was 4,390,928
  bytes and Deferred extra allocation 126,402,576 bytes in each state.
- The recorded resolve SPIR-V matches the final build. One original
  nearest lookup remains on Off. On issues four explicit level-zero
  lookups. The [12 comparison probes](numerical.json) substituted receiver
  coordinates on the real map and tested 1,019,385 outputs per case.
  Equality and the next float returned 1 and 0, the half-texel and
  asymmetric tests 0.75 and 0.8125. All four edges, two corners and two
  outside centers agreed with independent clamped CPU calculations.
  The replay restored the original buffers after each probe.
- The normal-map and showcase controls changed 1,531 and 2,693 pixels
  respectively on each path. The original cutout and transparency demos
  had no visible change. Placing an opaque sphere above the Mask and
  Blend receivers in disposable documents changed 649 pixels each on
  both routes at 960 × 540. Reset and caster-disabled comparisons were
  exact. With planar reflection active both paths restored their original
  output. A 1080p isolated capture fell back to Forward for budget while
  the live view stayed Deferred. At 960 × 540 the capture stayed Deferred.
- The first zero-light fixture attempted to put a light on a mesh and was
  refused. A separate zero-intensity sun was accepted. The directional
  diagnostic correctly reported unavailable in that state, so ordinary
  isolated snapshots checked the emissive, multi-point and IBL fixtures.
  Off, On and reset were identical on both routes.
- The existing temporal key hashes every lighting byte. The flag participates
  without an extra key. Live window resize, steady temporal sequences,
  fallback and the existing isolation tests ran. An initial paused capture kept the
  Apply pending. Pairing resume with the capture request then exposed the
  first frame of each new generation in the showcase scene. RenderDoc
  recorded PCF values 0, 0, 1, 1, 0, 0 and TAA history-use bits
  1, 1, 0, 1, 0, 1. Each toggle discarded history and subsequent samples
  reused it.
- [Fixture results, hashes and motion frame numbers](verification.json)
  use pixel count then maximum channel difference for each image pair.
  Full input assets and captures stay local.

## Builds and gates

Windows Release used Ninja, MSVC 19.51, GPU markers, profiling with Tracy
off, Editor App on, RX 7900 XT and Vulkan validation. A local CMake include
supplied the localized MSVC include prefix. The repository toolchain stayed unchanged.
Completed Windows runs reported no Vulkan validation warnings or errors.

- The first parallel CTest run had 2,630 passes, six failures and one skip
  out of 2,637. Two cooker tests passed serially. The managed texture
  test needed 196 s after the initial 180 s timeout. The provenance test
  passed with the local environment sidecar. The Editor camera-convention
  suite initially failed in cleanup, then failed a cleanup identity check,
  then passed with an isolated temporary directory. The base suite passed.
  The two integrations assume a configuration subdirectory absent under
  single-config Ninja. Staging identical binaries under Release yielded
  123/123 default and 116/116 Bistro checks. All cases obtained passing
  results across these runs. The original parallel CTest run remains recorded as failed.
- The [formal Windows gate](windows-gate.json) applied and passed with exit
  code 0, five conformant runs and no regressed metrics. This tests the
  default path. The separate paired PCF protocol stopped after **one
  invalid attempt and zero completed pairs**. The +0.50 ms p95 target
  remains unmeasured. See the [attempt receipt](timing-stop.json).
- Android arm64-v8a API 29 Debug with NDK r29 failed strict compilation
  on the base and candidate at the same eight diagnostics in
  `deferred_frame.cpp`, `view_effects.cpp` and `runtime_application.cpp`.
  Only a diagnostic build relaxing unused parameters, unused variables
  and missing designated field initializers linked the Android runtime.
  No device or adb was available for smoke or validation. Android
  acceptance remains open for this feature.

### Paired timing stop

The benchmark accepts built-in scene names. In the isolated build, the
six reviewed scenes were recooked with the catalog identity of the
built-in Bistro entry. Their scene binaries matched the original cooked
payloads byte for byte. The executable and shaders were unchanged.
Each hosted, non-timed launch admitted 1920 × 1080 Deferred, filtered
AO, TAA and SSGI. The original build catalog was restored and rehashed.

The timing launcher incorrectly forced the standalone window hidden.
The 01 Off process exited with code 2 after 15 seconds without a
presented frame. It produced no measurement JSON. Plan 0204 requires
a stop on the first invalid attempt, including warm-up. No pair or
median was computed. The initial standalone check looked for the
child-window handle in a standalone session. A corrected non-timing
check used the process's own window and verified a visible 1920 × 1080
client, the expected Deferred path and a clean exit. Restarting the
paired protocol needs explicit authorization.

Comparison crops use Amazon Lumberyard Bistro from
[NVIDIA ORCA](https://developer.nvidia.com/orca/amazon-lumberyard-bistro)
under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
