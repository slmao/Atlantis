# Directional shadow depth offset · Windows PC verification

The Windows Release Vulkan evidence covers [Spec 0167](../../specs/0167-directional-shadow-depth-offset.md) and [Plan 0167](../../plans/0167-directional-shadow-depth-offset.md). The formal gate ran from the clean candidate `0c4fcc69fd4061e87610e0dea9bc2e0d6d5da233`, based on `8d89967c1b65632851e11fbd89b6cfa21ae75b4b`. The visual and Inspector captures used the initial Release compile of the same product sources and shaders. The only follow-up product source after measurement is in the managed Editor preset model. The verified Runtime executable hash is unchanged.

## Scooter and Editor

[Locked frames and selected crops](scooter-evidence.jpg) · [HDR samples, RenderDoc events, output hashes](frame-measurements.json)

The disposable input is the delivered scooter framing at 691×343, vertical FOV 19.2647°, lens clip 0.1–100 m, eye (−2.7487952, 1.2021494, 8.4332755) m, EV +2.25, grade Off. The sun travels along (0.19536557, −0.92050482, 0.33838317), with intensity 8.5 and color (1, 0.985, 0.97). The scene, camera, delivery assets, output transform and exposure are fixed throughout.

| Existing sample | Directional shadow pixels at zero → 1.50 m | Pre-output HDR mean Y at zero → 1.50 m |
| --- | ---: | ---: |
| Wide curb, 37×38 | 1,029 → 1,348 | 0.118133 → 0.029261 |
| Near bright paving, 7×7 | 1 → 1 | 0.395846 → 0.395846 |
| Road center, 7×7 | 49 → 49 | 0.014264 → 0.014264 |

Both traced pixels, (123,287) and (129,287), recover the rooftop shadow. The 49 HDR pixels at the bright paving and center are byte-identical in both frames. The reconstructed mask shows 2,799 added and zero lost shadow classifications over the full frame. The visual diff changes 2,786 SDR pixels. The corresponding D32 samples within 0.1 mm have a 48.3 µm P99 translation residual.

RenderDoc records E13169 shadow depth, E43541 opaque depth and HDR, E47359 final pre-output HDR, and E47374 output. Caster and receiver projections match within each frame. The only changed camera-UBO float is the directional projection's depth translation. Both captures retain 2,574 draws in the directional pass and a single 1024² D32 map. No new Vulkan validation errors or warnings were logged on the default, enabled, capture and reopen runs. The two raw captures are on the workstation at `D:/a167build/offset-evidence/candidate-off_frame61.rdc` and `D:/a167build/offset-evidence/candidate-1p5_frame70.rdc`.

In the Editor App, selecting the directional light and editing **Shadow Depth Offset (m)** from 0 to 1.50 applied through the existing Inspector transaction. Undo returned to 0, Redo returned to 1.50, and explicit Apply and Save matched persisted revision 4. An independent Runtime reopen reproduced the enabled shot byte for byte, and applying and saving 0 restored the original shot byte for byte. Ordinary window-sized screenshots also restored exactly at zero. The directional diagnostic's no-caster half stayed byte-identical across zero, enabled, reopen and restored. The headless shadow fixture recovers its off-camera caster at 1.50 m and restores the same image at zero. The maintainer confirmed that the image comparison passed human review on 2026-12-05.

## Default daytime regression

[New default-zero street and terrace frames](day-regression.jpg)

The two 1920×1061 captures are byte-identical to the delivery. Street SHA-256 is `e47d10507f755f1ffe8cd41cd1d36699c729ea4ea59d24dbb65a3cfa82c0b64d`. Terrace SHA-256 is `df72ee56be1467e005c7f90d5e1d6a385935cd82aaf0b17e247649629c1995a2`.

PC checks completed for Asset System (641 cases), Authoring (55), Runtime (451), World (159), native C# conformance (10), and the lighting, shadow and image-golden Vulkan filters (38). The semantic schema pins and vectors were regenerated and rerun. An initial broad Asset System run overlapped the disposable catalog fixture, and was repeated against the normal catalog after it was restored.

The managed Editor smoke and live C# authoring checks passed. Both direction and point light presets record zero as the offset without adding a property write. The original broad managed runs reported two baseline failures. The C# codec test's expected set omits the pre-existing `InvalidLocalShadowSelection` error. The Editor camera convention suite fails in `SceneObjectCreationChecks` when the camera preset cannot supply the prior camera-grading fields, after the light-preset assertions passed. The same failures reproduce with #499's unchanged managed codec expectations and scene schema. Their logs are preserved locally in `D:/a167build/offset-evidence` as `base-managed-tests.log`, `base-editor-camera.log` and `current-managed-tests.log`.

[PR #501](https://github.com/slmao/Atlantis/pull/501) repairs both baseline issues independently. In a clean integration preview with this PR at `71035d28`, the C# codec passed 1,013 checks and the Editor model suite passed 1,007 checks. The follow-up changes managed preset verification and codec fixtures while preserving the measured Runtime inputs and locked visual evidence.

## Formal Windows performance gate

[Applicability](gate-applies.json) · [Raw verdict](windows-gate.json) · [Attempt, exit code and binary/baseline hashes](windows-gate-attempt.json)

`atlantis_runtime --gate --json` passed on the RX 7900 XT with exit 0, using the committed baseline and policy, a 60-second preheat and five fixed-core runs. The protocol was conformant. No metric regressed. CPU active time was 2.0407 ms baseline and 2.0603 ms candidate, inside the 0.1020 ms tolerance. Draw calls were 5,489 on both. The report-only GPU busy time was 12.9135 ms baseline and 12.7329 ms candidate. The gate uses the default scene and zero offset.
