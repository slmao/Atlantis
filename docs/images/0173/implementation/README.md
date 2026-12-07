# Spec 0173 PC verification

[Full-frame comparison](native-full.jpg) · [Sample crops](native-crops.png) ·
[Linear HDR data](native-hdr-metrics.json) · [Per-frame Vulkan events](vulkan-frame-events.json) ·
[Locked pose and capture setup](../settings.json)

## Picture and persistence

The original 691 × 343, 19.2647° close-up uses the locked scene camera, its
+2.25 EV and the original output transform. TAA and grading stay Off for the
controlled pair. At E43561 the DoF shader reads sampled main D32 and opaque
RGBA16F. E43575–47391 gives that HDR back to the late Blend draws with
read-only depth. E47405 is the output transform. In the TAA capture, E43565
writes the HDR read by DoF at E43580, with the resolved history separate
from the blurred target. The Off capture uses the original draw and output
passes. Its main depth hashes match On.

| Sample | Normalized HDR edge delta | Mean linear Y change |
|---|---:|---:|
| Far door and arch | −18.97% | −0.095% |
| Stone wall | −22.83% | +0.018% |
| Broad paint | −0.20% | +0.029% |
| Handlebar/wall border | −15.79% | −0.149% |

All 49 paint-highlight RGB values are unchanged. None of the 1,590
in-focus pixels in the handlebar box changes HDR RGB. The prior
[ungated example](../03-edge.png) shows what nearby color would add on the
background side. Thin glass outlines remain sharp, and the far wall and
paint still inherit the scene's light and material differences.

The real Editor Inspector showed the default controls, applied the checkbox
on the locked camera and saved On. A separate Runtime opened that saved
source, read back On / 6.0 m / 0.15 m⁻¹ / 1.32 px, and captured identical
RGB. The authored On A/B, saved/reopened On, restored Off and radius-zero
witnesses were repeated on the final capture path. Injecting a DoF HDR
allocation refusal restored the same RGB as Off in the 1080p probe.
[Editor reopen](editor-reopen.json)

[Off regression](off-regression.json) compares each of the five 1080p
camera fixtures, the old close-up, and both delivered day views against
the merged-base runtime image for that same fixture. All eight decoded RGB
hashes agree. 01, 03 and 05 use the CSV's positions and FOV with the
established Unity-to-Atlantis geometric registration. 02/04 use the
already locked camera transforms with their corresponding CSV lenses.
The indoor captures retain their authored fills. The 26° scooter is
separate from the 19.2647° close-up.

## Formal gate and enabling cost

RX 7900 XT, Ryzen 7 9700X, Windows Release/profiled with Tracy Off.
The unmodified `atlantis_runtime --gate --json` passed with exit 0, five
conformant children, and CPU active 2.0626 ms vs 2.0407 ms. Baseline revision
and tolerances are unchanged. [Applicability](applies.json) ·
[Original verdict](formal.json) · [Invocation receipt](formal-receipt.json)

The 1080p cost fixture uses the original close-up pose and vertical FOV at
16:9, with Blend draws active in both states. Five alternating pairs recorded
120 warm-up and 300 measured frames per state on logical processor 7. The
median of the five paired whole-frame GPU P95 differences is +0.219 ms.
Individual differences range from +0.128 to +0.313 ms, within the +1.25 ms
budget. The median of the On P95s is 0.119 ms for the DoF pass and 0.227 ms
for the Blend continuation, which includes transparent drawing that already
existed in Off. These pass durations are standalone measurements. The
whole-frame delta uses the recorded total. [Pair table](paired-summary.json) ·
[Raw benchmark archive](performance-raw.zip)

The initial helper flagged the valid 60 s preheat because standalone
benchmark JSON does not contain the affinity string. The original process
exited 0 with explicit pinning, 3,571 discarded frames and no skips.
The runtime refuses startup if pinning fails. Direct Windows affinity
observations verified core 7 on all ten measured processes. The existing
preheat was retained and its receipt preserved. [Correction receipt](preheat-helper-correction.json)

The performance receipts identify `71b15232`. Later changes reuse the
targets and depth of the independent capture route, plus equivalent lifetime
preservation for its preflight. They leave the timed live graph, shader,
mode settings, extents, draw/attachment work, and formal default-Off path
unchanged. Capture and frame regression were repeated after the lifetime fixes.

## Device-local allocation

At 1920 × 1080, actual Vulkan allocations for an RGBA16F target and a D32
target were 16,809,984 B and 9,240,592 B respectively. Switching main depth
to sampled D32 did not change its allocation size. Tracking successful
allocations and frees while running live and requesting an isolated
capture gives these incremental sizes.

| TAA | Steady DoF increment | DoF increment at capture peak |
|---|---:|---:|
| Off | 32.06 MiB | 64.13 MiB |
| On | 16.03 MiB | 23.25 MiB |

TAA On reuses the late Blend target. Its peak delta also reflects removal
of a redundant plain capture depth against the Off comparator. The baseline
and enabled capture each request the same 8,294,400 B host readback payload,
reported separately from device-local images. Allocation instrumentation was
run in a separate probe binary. It also demonstrated a 72.94 MiB peak before
the redundant-depth fix, followed by the measured reduction above. The
probe did not supply the performance samples. [Device receipts](device-allocations.json)

## Additional PC validation

The final native Asset System, World, Authoring and C++ codec runs passed
646, 159, 55 and 10 cases. The managed codec, generated bindings and live
authoring checks passed after correcting the generated camera-leaf
expectation. All six Editor checks passed, including the Windows runtime
smoke and the default and Bistro Editor integrations. The headless Vulkan
image executable passed 159 cases and skipped the separately calibrated
environment fixture because its hardware sidecar is absent. The first
direct invocation from the repository directory could not resolve the
fixture's relative shaders. The successful rerun used the fixture's
declared working directory. No golden was updated.

The live and isolated capture routes ran with Vulkan validation. The
all-enabled Bistro check used DoF, TAA, SSGI, AO, Bloom and shadow grading
through a 150 mm side move and a standalone screenshot. An additional
SSGI-only coexistence check exercised the late Blend routing without TAA.
Focus set beyond the far plane restored the Off pixels. A five-opaque-mesh
depth-edge fixture changed 22 background edge pixels and kept the four
50 × 50 sky corner patches unchanged. The separately saved right-pane
planar reflection scene ran with DoF on the terrace at 957 × 529 after
mounting the two original pane split meshes. The tested Vulkan application
logs contain no validation warnings/errors. [Coexistence receipts](coexist-routes.json) ·
[Opaque and planar receipts](secondary-validation.json)

Verification media and raw captures on the reference machine are under
`D:/bistro-dof-study`. The original reference inputs are in
[the design settings and study](../README.md).

## Human review

Pending. The primary review crops are the far door, far wall and handlebar
boundary. No golden image was accepted automatically.
