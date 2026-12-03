# Spec 0164 Windows verification

Rendering candidate `c2920d78f90d`, profiled Windows Release, Tracy off. The verification scenes were disposable copies of the delivered Bistro sources with the delivered camera transforms and appearance settings. The report records captures before and after index-span culling. The same locked interior and night on images are byte-identical across the two revisions.

## Bistro image checks

- **Interior, 1920×1061.** Near dining ceiling `b2bb5af8-c6fb-52b1-8677-3c99eba795d1`, position (−1.467, 3.025, 1.555) m, intensity 9.3, range 6.2 m. The comparison removes the contact mesh `4f9d9172-0b67-56b4-aabc-d093cb156493`. Other controls independently vary direction shadow coverage and restore the authored contact patches. The former chair-tile sample at (612, 979) changes by 22/22/21 displayed RGB values with local shadow enabled. Move the lamp to (−1.467, 3.025, 0.805) m, or move stool `96393350-4eae-8dd4-ba6f-3ea4389a67b5` from local position (−0.02104248, 0.021090697, 0) to (−0.02404248, 0.024090697, 0). Compare local off and on at each pose to isolate movement of the shadow. [Stool motion](interior-stool-motion.jpg).
- **Night window, 1920×1080.** Under-awning point `0cef5b7c-db1b-4c73-b3a5-4b8e17a6935d`, position (2.45, 2.49, −5.65) m, intensity 16.8, range 3.7 m. The single-light zero-intensity pair qualifies the storefront and terrace reach. Near the window trim at (634, 455), local off/on RGB medians are 196/151/80 and 150/110/66. The in-range frame control at (528, 496) stays 144/110/54 with local shadow toggled, and reads 134/99/52 with the light at zero. Each capture also includes a direction-shadow bypass with directional radiance retained. [Window comparison](night-window-trim.jpg).
- **Night curb, separate copies.** Street fixture `1ffe1204-bcd8-421d-832b-06984d22917a`, position (−0.6, 3.97, −5.18) m, intensity 15.6, range 6.8 m, reaches the left road curb. At (342, 863) the zero-intensity, local-off and local-on medians are 72/39/25, 133/81/59 and 72/39/25. A separate copy marks the free-standing fill `0feb60d7-824a-464b-b706-805023a5cc7f` at (−5.7, 3.25, 0) m, intensity 4.8, range 8.2 m. At (1140, 973), its zero-intensity, local-off and local-on medians are 16/7/5, 60/33/23 and 45/23/16. The in-range curb control at (1000, 956) stays 70/38/27 with local shadow toggled and reads 9/5/3 with the fill at zero. [Curb comparison](night-curb.jpg).
- **Save and reopen.** The interior and night comparison copies were edited through the shared authoring command path, saved with the mark cleared, reopened and applied again. The restored images match their corresponding local-off images byte-for-byte. The night restored hash also matches the delivered night PNG.
- **Daytime street and terrace, 1920×1061.** The default-off captures match the delivered PNGs byte-for-byte. Street SHA-256 `e47d10507f755f1ffe8cd41cd1d36699c729ea4ea59d24dbb65a3cfa82c0b64d`. Terrace SHA-256 `df72ee56be1467e005c7f90d5e1d6a385935cd82aaf0b17e247649629c1995a2`.

Use `locked-view.json` from each delivered interior and night package and `views.json` from the daytime package. Capture both directional states with `runtime capture-directional-shadow-diagnostic` and the settled Apply receipt. Restore the point intensity before toggling its shadow flag. Coordinates are full-resolution output pixels. RGB figures are 9×9 channel medians at those coordinates.

## GPU and memory

AMD Radeon RX 7900 XT and Ryzen 7 9700X. Each shot used five pairs at 1920×1080 with Vulkan timestamps, pinned benchmark processes, a discarded 60-second preheat and 120 warmup and 300 measured frames per member. Pair order alternated Off/On and On/Off. Delta columns are medians of paired differences. Both shots met the 2 ms p95 increment in every final pair.

| Shot | GPU p50 delta | GPU p95 delta | Final p95 delta range | Atlas pass p95 | Additional triangles/frame |
| --- | ---: | ---: | ---: | ---: | ---: |
| Interior | +0.842 ms | +0.867 ms | +0.852 to +1.002 ms | 0.902 ms | 794,966 |
| Night | +1.425 ms | +1.438 ms | +1.085 to +1.484 ms | 1.513 ms | 651,197 |

The initial night p95 delta was +4.824 ms. Conservative index-span culling reduced its extra submitted triangles from 1,920,420 to 651,197 per frame. [Paired metrics and provenance](pc-performance-summary.json) retain both measurements, including CPU recording, main-pass timings, draws and descriptor writes.

Vulkan allocated 6,488,080 bytes (6.19 MiB) for each D32 atlas. One viewport and one isolated capture together allocate 12,976,160 bytes (12.38 MiB) of explicit atlas memory. Driver pipeline and descriptor memory is outside these allocation figures.

The stock gate selected this diff. Both `--gate --json` attempts exited 3 after 120 seconds because system CPU use remained above the 10% idle-admission threshold. The formal Windows gate still needs an idle reference-machine run. The paired Bistro measurements above use the separate opt-in protocol and keep the stock gate's outcome open.

## Test scope

The Windows Release build, focused scene schema and authoring tests, renderer tests, scene-extraction tests and Editor smoke passed. The focused headless Vulkan suite passed 22 tests, including the local-shadow off image restoration and independent light and caster motion. The six Bistro content tests passed, including the delivered golden and the 32-bit-index mesh, when launched from the executable directory configured by CTest. The initial launch from the checkout root failed to find the large-mesh fixture shaders. The initial Vulkan validation error from shared material descriptor updates was resolved by using a distinct set per affected material. The final Bistro capture processes and headless local-shadow test ran with Vulkan Validation Layers enabled.

The maintainer limited device validation to PC. Human review of the new visual comparisons and formal performance admission remain open.
