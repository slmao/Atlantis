# Bistro Unity P5.17 · Masked backface normals

Windows implementation `8e4f807e` on `52f539cd`, after the [joint design PR](https://github.com/slmao/Atlantis/pull/567).
The applicable documents are [Spec 0200](../../specs/0200-masked-backface-normals.md),
[Plan 0200](../../plans/0200-masked-backface-normals.md) and [ADR 0241](../../adr/0241-masked-backface-normals.md).
The owner reported the merge and authorized implementation in the task conversation.
The documents retain their review-time labels. The unrelated Remote/CLI work uses the same numbers.

## Result on matching surfaces

![Original-resolution foliage crops, Unity, Off and Mirror](foliage.jpg)

The lighter leaves on top of the hedge darken while individual highlights remain.
The right-hand foliage still looks sharper and less blue than the Unity reference.
The selected backfaces clear the 75% angle-reduction target in each shot.
The improvement over the entire frame is much smaller.

| View | Front / back samples | Mean angle Off → Mirror | Reduction | Back RGB8 MAE | Frame RGB8 MAE | Unity vs Atlantis coverage XOR |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 01 Corner | 21,163 / 4,518 | 154.77° → 6.02° | 96.1% | 55.63 → 23.21 | 22.13 → 21.79 | 12,019 |
| 02 Vespa | 56,130 / 25,536 | 141.30° → 11.94° | 91.6% | 48.26 → 28.05 | 25.31 → 24.86 | 6,421 |
| 03 Terrace | 19,241 / 5,085 | 138.78° → 11.18° | 91.9% | 60.55 → 28.53 | 23.20 → 22.80 | 15,338 |

02 hedge alone (Unity E4599, 12,627 shared backfaces) went from 124.90° to
11.46° and 59.90 to 22.96 RGB8 MAE. No mip, position, exposure or grading
correction was applied. Coverage XOR is the prior P5.17 explicit face census
for the selected draws. Atlantis Off vs On depth and coverage XOR is zero.
The material change leaves silhouette sampling differences open.

[Shot measurements, cameras, material hashes, bindings and card oracle](verification.json)
use the Unity HDRP DX11 NoDOF 01–03 frames at 1920 × 1080 and the P5.11
exterior scene inputs. Use independent live processes and the same frame
indices 53, 57, 45, respectively, with scene AO, TAA, SSGI and LUT settings.
The RGB metric averages absolute code differences over pixels and three
channels. Normals are decoded from native GBuffer formats before measuring
per-pixel angles in the shared frame.

Match by corresponding draw, triangle index, depth and facing, excluding
points within 0.02 px of an edge and ambiguous depth matches. Rechecked
12 post-VS and index pairs against the approved design base `b28d185a`.
The original GBuffer comparison excluded four 02 samples and one 03 sample
before enabling mirroring. The masks remained fixed through integration.
The final draws retain texture identities, class 4 at byte 88 and switch
from 0 to 1 at byte 92. A replay-only fragment marker replaced the payload
class with −1 when the actual mirror predicate fired. The marker preserved
the first two GBuffer targets and removing it restored all three. Its mask
equals the entire changed-normal mask (27,510 / 60,704 / 31,598 pixels).
All 96,534 selected front normals and all non-target normals are unchanged
between Off and On. Shadow and main depth, surface, emissive/class and
roughness/metallic channels agree byte for byte.

## Reproduce the isolated material trial

1. Start with a separate copy of the exterior asset tree. Use the existing
   P5.11 D01–D03 camera scene sources and the corresponding Unity renderer
   manifest. Match `_DOUBLESIDED_ON`, Cull 0, Mask cutoff 0.5 and mirror
   constants (1, 1, −1) on the paired draws. The exported glTF alone loses
   the face mode.
2. Copy native `unity_exterior/materials/{1,6,7,82}.material.txt` (leaves,
   hedge, ivy and flowers) after import. Change just the source version
   from 10 to 14 and append `backface_normal: mirror` as the last line.
   Keep the source GUIDs, catalog IDs, map references and other fields.
   Use the original cook-manifest lines with the copy as the import root.
   Each v13 artifact is the old 124 bytes with the version changed and
   little-endian 1 appended. Verify the sidecar, schema pair and dependencies.
3. Replace the four records in the isolated import fragment, cook the chosen
   scene and assemble its catalog and closure. Launch the runtime with that
   catalog, the exterior scene GUID and `--render-path deferred`. Reload
   in a fresh process. To restore, recook from the v10 copies, reassemble
   and check both catalog and scene SHA-256. Recooking after reimport needs
   the same explicit override. No importer, production scene or golden
   was changed.

## Isolation and portability

The two-sided planar fixture used RGB (185, 80, 230) in a constant UNORM
texture, T along X, N along Z, both UV signs, both windings and ordinary
or X-reflected transforms. Its independent oracle normalizes
(115·sx, −95·hand·sx, ±205), with negative Z only for enabled raster
backfaces. The maximum over 16 samples was 0.127° (limit 0.25°).
The Deferred opaque probe reproduced the card targets. Direct and IBL
Forward headless tests exercise front preservation and reflected response.
At 3200 × 1800 the extent fallback produced the same enabled image as explicit
Forward. The normal/roughness diagnostic accepted the opaque positive control
and refused both Mask states with `Unavailable`.

![02 camera translation, Off and Mirror](motion.jpg)

Nine 02 poses move 13.747 cm along camera right with one persistent client.
A first helper disconnected between commands and lost the override. Those
stationary images were discarded. The replacement produced nine distinct
frames in each state. The independent capture budget selects Forward and
logs AO/GI fallback warnings. They are renderer diagnostics. The live
measurement remains Deferred. Independent Off and restored PNGs match the
original PNGs byte for byte on all three views.

### Exact restoration observations

The first live replay comparison of Off vs restored was exact for 02.
01 differed at one normal pixel (70,384), outside the paired masks, with
unchanged HDR and output. 03 differed at (1646,755) in the final image by
one 8-bit code, with identical GBuffer and HDR. Replaying the **same**
01 and 03 files again gave identical Off and restored hashes for every
recorded target. Both original and repeat hashes are retained. Earlier
builds also showed isolated single-pixel replay differences. An extra
03 control pair reproduced the base, while an additional post-override
restart varied again. The observations demonstrate replay variability.
They do not establish deterministic byte identity for every live replay.
Review this limitation against R4. No tolerance was substituted.

### Final verification

- Windows 10 build 19045, RX 7900 XT, driver 26.11.2, MSVC 19.51,
  Vulkan SDK 1.4.357. Release Ninja with profiling and markers enabled,
  Tracy off and the Bistro content directory supplied. Built all default
  targets and the separate opaque probe. The integrated run passed 2,626
  CTests and skipped the local provenance test. After verifying the Vulkan
  device and filling the ignored environment sidecar the skipped test
  passed separately. All 2,627 passed across these runs. No golden updates.
- The initial pre-integration run reproduced eleven existing failures on
  the base. Three parallel cooker failures and one SSGI failure passed
  serially. Integrated #570 fixed the stale assertions and scratch directory
  collisions. Updated the cross-module type census by one for the new
  read-only enum and the revised PBR expression assertion. The two
  formerly unused version numbers in rejection fixtures now have positive
  cases and unknown-version controls. The isolated cooker uses its
  supported manifest entry point after a rejected standalone GUID trial.
- All 192 SPIR-V outputs passed `spirv-val --target-env vulkan1.0`.
  [Shader variant governance](../../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md)
  remains unchanged. The generated manifest has the same 149 entries and
  SHA-256 as the design base. Per-pass draw counts agree in all three views.
  Each reports 132 opaque sets and 135,643,168 bytes of gross Deferred
  live allocations, unchanged. No Vulkan validation errors or warnings
  were reported in the tested windowed or headless paths.
- [Windows performance gate](windows-gate.json) selected the change,
  ran five samples with the standard protocol, and passed with exit 0
  and no regressed metrics. The pre-integration candidate also passed.
  No baseline or policy changes.
- Android arm64-v8a API 29 Debug, NDK r29. The strict native build still
  fails. The design base and integrated candidate report the same eight
  diagnostics in deferred_frame.cpp, view_effects.cpp and
  runtime_application.cpp. Four unused parameters, three omitted
  diffuseGi initializers and one unused variable are errors under
  `-Werror`. A separate local build demoting just these three warning
  classes linked the Android runtime and built CLI, Remote client/server,
  Editor, Gameplay SDK and Authoring targets. This does not satisfy the
  strict build. No adb device was available for validation.

### Maintainer disposition on 2026-12-17

For [PR #575](https://github.com/slmao/Atlantis/pull/575) the maintainer
accepted the [single-pixel replay findings](#exact-restoration-observations)
and approved the one-file scope adjustment in
`tests/world/schema_uniqueness_tests.cpp` (34 to 35 reflected types).
The exact comparison remains in effect. Android acceptance is
[deferred](../../plans/0200-masked-backface-normals.md#android-follow-up-for-pr-575).
The build failure and missing device result remain recorded above.
Human review of the stills and camera move is separate.

Images are comparison crops of Amazon Lumberyard Bistro from
[NVIDIA ORCA](https://developer.nvidia.com/orca/amazon-lumberyard-bistro),
[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
