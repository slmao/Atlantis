# Spec 0174 PC verification

The measured production candidate is `bed958ebca4ad82b8c345f8abda83da0b268375b`
against `1ff5630609d243ec3137ccd86bf97b7c2ca2e4fa`. Later test and evidence
commits leave Runtime, shaders, and build inputs identical. Use the [formal
receipt](formal-receipt.json) and [paired setup](paired-protocol.json) for
executable hashes and the measurement protocol.

## Visual results

On the RX 7900 XT, Vulkan-validated Atlantis captures matched between builds
at both locked 1920×1080 cameras and the final 25 cm rightward pose. Of the
nine fixed increments per camera, one initial bar frame at 21.875 cm differed
in one pixel at (1273, 174), maximum channel delta 123. Five rechecks on each
build at that exact matrix matched the original baseline. The initial outlier
remains in the [RGB8 hash receipt](visual.json). The separately stepped
windowed runtime captures also matched.

The mixed bar fixture retains the four fills and independently selected point
shadow. A new temporary point light goes from intensity 0 to 12 and back to
0 through the ordinary authoring connection. The [relight crop](mixed-relight.jpg)
shows the lit bar and flooring. Both builds give identical images at all three
states. An additional headless GPU test isolates a Blend triangle. A 0.49 m
light range leaves its center outside and 0.80 m lights it, with exact full-frame
agreement against the all-light control at each range.

## Performance and memory

The [formal gate](formal.json) returned **PASS**, exit 0. Five approved pairs
per scene appear in the [paired summary](paired-summary.json). Each measured
300 frames after 120 discarded frames. The median paired whole-frame GPU p95
saving is 0.236 ms for the scooter and 0.005 ms for the bar. The corresponding
opaque savings are 0.253 and 0.000 ms. CPU `ClusterBuild` saves 0.0170 ms for the
scooter and adds 0.0003 ms for the bar. Counter and GPU-region sets agree at each
fixture. Each build writes 13,456 uniform bytes per frame, including the existing
shadow uniforms. The exact-zero check introduces 0 B of GPU allocation.

The [Windows residency sample](residency.json) uses one-second process samples
through three independent 1920×1080 captures. The observed dedicated peak is
1,935,695,872 B on each build, with a total committed peak of 2,035,027,968 B
on each build. These are process-level sampled peaks. The existing allocator
reported the same 4,390,928 B directional map, and the mixed fixture's windowed
and independent local-shadow atlases each allocated 6,488,080 B on both builds.

## Test receipts

Windows Release passed 67 focused Runtime cases, 8 Vulkan PBR cases, 159 image
regression cases and 6 Bistro content cases. The machine-local provenance
sidecar diagnostic was skipped. The image suites used the working directory
selected by CMake. Production captures used the Vulkan validation layer with
zero warnings or errors on the completed routes. The tests and formal run use
main's expected thresholds. Human visual review is pending.

The full captures, application logs, unaggregated per-frame series, and fixture
files live in `D:/bistro-local-light-study/implementation` on the reference PC.