# Plan 0165 PC verification

[Spec](../../specs/0165-single-pane-planar-reflection.md) · [Plan](../../plans/0165-single-pane-planar-reflection.md) · [ADR](../../adr/0208-single-pane-planar-reflection.md) · [Approved design PR](https://github.com/slmao/Atlantis/pull/494)

## Bistro acceptance

[Full frames](planar-bistro-full-frames.jpg) · [Rightmost pane crops](planar-bistro-window-detail.jpg) · [Diagnostic ray hits and reproduction settings](README.md)

Both rows compare the same delivered daylight, exposure, glass and camera orientation. Row two moves the camera 0.25 m along its right axis. Both captures use 1920 × 1061. The rightmost opening receives the offscreen masonry and the window grille; their position changes with the viewer. The high rays near (1855, 340) locked and (1734, 339) shifted intersect the terrace awning first. The low rays match the reflected facade. For example, the 9 × 9 RGB median at the locked facade ray (1870, 395) changes from (35, 33, 40) to (46, 47, 50). At the shifted facade ray (1748, 394) it changes from (48, 41, 42) to (55, 51, 53). The curtains and interior furnishings remain visible. The original planar quad spans the nearest bay behind its mullion, with the rightmost opening as the review target.

The Bistro editable fixture splits the last two triangles from the original glass batch and reuses its material. The delivered awning occludes the curved upper arch. ORCA Exterior 2 shows more of the arch and masonry. Awning silhouette and placement are a separate scene difference for content review. Manual assessment of recognizability and curtain legibility is pending.

Save, reopen and Apply reproduce the locked and shifted On images byte-for-byte. Save and reopen with Off restore the two delivered daytime images byte-for-byte.

| Image | SHA-256 |
| --- | --- |
| Terrace Off / reopened Off / delivery | `df72ee56be1467e005c7f90d5e1d6a385935cd82aaf0b17e247649629c1995a2` |
| Street Off / reopened Off / delivery | `e47d10507f755f1ffe8cd41cd1d36699c729ea4ea59d24dbb65a3cfa82c0b64d` |
| Shifted Off / reopened Off | `06d2171f50bc825d2a4e0ce691a9f106b02fdb18a7806732f914819e31bdb6a7` |
| Terrace On / reopened On | `32c1d742ecc41cd8781cc2b02ef49a6ba4ef7602d12ec4b1d6dba0764ba5381a` |
| Shifted On / reopened On | `64583120e3b2a7673500e40167504ac54e62ed93f2ebe276e3585feb028aa192` |

Amazon Lumberyard Bistro, Open Research Content Archive, Amazon Lumberyard, July 2017, [CC BY 4.0](https://developer.nvidia.com/orca/amazon-lumberyard-bistro). The comparisons resize the official [ORCA Exterior 2](https://d29g4g2dyqv443.cloudfront.net/sites/default/files/akamai/Bistro_Exterior_2.png) image and label the crops.

## RX 7900 XT paired cost

Windows Release, profiling enabled and Tracy disabled. Measured binary `28c02c5b1545`, clean. The later schema test adjustment does not change the measured executable. One discarded 60-second preheat, then five alternating Off/On pairs per pose at 1920 × 1080. Each member discarded 120 frames and measured 300. Each row reports medians of the five within-pair deltas, and the full range for GPU p95. Pass times are On-only.

| Pose | Whole-frame GPU Δ p50 / p95 | GPU Δ p95 range | Reflection GPU p50 / p95 | CPU extraction Δ p95 | Reflection CPU record p95 | Added draws / triangles |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Locked | +1.419 / +1.457 ms | +1.315 to +1.716 ms | 1.342 / 1.358 ms | +0.237 ms | 0.113 ms | 98 / 564,911 |
| +0.25 m | +1.551 / +1.512 ms | +1.470 to +1.587 ms | 1.483 / 1.545 ms | +0.225 ms | 0.108 ms | 107 / 642,304 |

All ten paired whole-frame GPU p95 deltas are within the +2.0 ms review target. [Per-pair results and input hashes](paired-windows-summary.json)

| Reflection attachment allocation | HDR bytes | Depth bytes | Total |
| --- | ---: | ---: | ---: |
| Locked, paired viewport and isolated capture | 1,802,240 | 1,245,200 | 3,047,440 B (2.906 MiB) |
| Shifted, paired viewport and isolated capture | 2,392,064 | 1,507,344 | 3,899,408 B (3.719 MiB) |
| Live viewport during independent capture | 1,589,248 | 983,056 | 2,572,304 B (2.453 MiB) |
| Peak reflection attachments, viewport plus one independent shifted capture | | | 6,471,712 B (6.172 MiB) |

Off allocates zero reflection attachments. Counts are Vulkan image allocation sizes and exclude camera uniform buffers, descriptors, driver overhead and ordinary capture resources. The independent capture and live viewport have distinct attachment ownership.

## Formal Windows gate

`atlantis_runtime --gate --json` selected the stock Bistro benchmark and the committed RX 7900 XT baseline `10556ff22496`. The first invocation exited 2 because its preheat child exited 2. It produced no JSON and no benchmark verdict. The second invocation used the stock 60-second preheat, idle admission, five pinned runs and mains power. It was comparable and conformant and returned **fail**, exit 4.

| Metric | Baseline | Candidate | Increase | Tolerance |
| --- | ---: | ---: | ---: | ---: |
| CPU `zones.RenderGraph` | 1.2344 ms | 1.3434 ms | +0.1090 ms | 0.1000 ms |
| CPU `zones.Renderer` | 1.2730 ms | 1.3910 ms | +0.1180 ms | 0.1000 ms |

CPU active time passed. Draw calls, triangles, descriptor writes and uniform writes matched exactly. The stock scene has reflection Off. The preceding point-light candidate passed with those CPU zones only 0.0182 ms and 0.0061 ms inside their tolerances. That earlier run provides context and does not establish the cause of the current increase. The first scope to investigate is the shared per-draw command-recording path introduced by the reflection producer. A focused correction can move ordinary/planar specialization out of the ordinary per-item draw path while retaining the existing binding sequence and a shared recording implementation. A corrected executable needs fresh performance evidence. [Previous candidate evidence](https://github.com/slmao/Atlantis/pull/493#issuecomment-7381869491)

[Applicability](windows-gate-applies.json) · [First attempt](windows-gate-first-attempt.json) · [First attempt stderr](windows-gate-first-attempt.stderr.txt) · [Completed attempt](windows-gate-attempt.json) · [Raw formal result](windows-gate.json)

## Windows validation

Release engine and Editor App built. Focused tests passed:

- Asset System scene/schema: 203 cases and 111,820 assertions.
- Authoring validity and planar reflection: 7 cases and 292 assertions.
- Runtime planar geometry and extraction: 56 cases and 478 assertions.
- Headless Vulkan planar reflection, shadow and transparency: 18 cases and 403 assertions.
- Managed Editor package policy, camera convention and Runtime smoke: four CTest checks.

The headless planar fixture asserts projected source position, movement with camera and source, front-side clipping, foreground and reflected occlusion, preserved transmission, an unrelated Blend instance and exact Off restoration. The Runtime tests cover the back-side refusal. The Bistro windowed run used Vulkan Validation Layers and completed Apply, Save/Open, viewport resizing and independent captures with empty stderr. Viewport reflection attachments recreated at 347 × 495, 197 × 330 and 260 × 401 on resize, then returned to 347 × 495. Captured hashes matched the earlier paired images. [Capture hashes](windows-capture-hashes.txt) · [Vulkan allocation log](windows-capture-allocations.txt)

A disposable Windows Vulkan build substituted `VK_ERROR_OUT_OF_DEVICE_MEMORY` at the allocator calls for the two tagged reflection images. The refusal was exercised in the viewport and in both independent captures with the mark still On. The locked and shifted capture hashes exactly matched Off and the validation stderr was empty. The injection is absent from the candidate. [Fallback capture hashes](windows-allocation-fallback.txt)

The verification scope is PC per maintainer direction. This candidate awaits the maintainer visual review and a passing formal Windows gate.
