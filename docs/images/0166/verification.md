# Camera shadow grading PC verification

Release Windows Vulkan, candidate b45f8b9c against approved base 3c760d95. The disposable scooter scene uses 691 × 343, the delivered camera and EV +2.25. Grade is On, strength 0.82, lower 0.030 and upper 0.110. [Full comparison](scooter-gpu-comparison.jpg) · [Sample crops](scooter-gpu-detail.jpg) · [Numeric results and PNG hashes](scooter-gpu-metrics.json)

| Existing sample | D65 ΔE76 to Unity, Off → On | Mean display-linear Y, Off → On | Per-pixel ΔE76 P90, Off to On |
|---|---:|---:|---:|
| Road center | 18.52 → 7.94 | 0.062910 → 0.062924 | 12.62 |
| Road wide | 13.41 → 3.17 | approximately 0.2148 in both | 12.56 |
| Menu face | 15.12 → 14.00 | approximately 0.0801 in both | 12.40 |
| Menu base | 9.84 → 10.53 | approximately 0.0385 in both | 12.82 |
| Under the awning | 12.09 → 12.28 | approximately 0.0727 in both | 12.56 |
| Bright paint / paving | 5.56 → 5.56 / 2.90 → 2.90 | unchanged to four decimal places | 0 / 0 |

GPU On matches offline C4 within one RGB8 code over the frame. At the center and wider road sample the reductions are 57.1% and 76.3%. The three dark representative colors meet the +2 ΔE76 limit. Bright controls retain their protected pixels. Individual mid-shadow pixels still cool noticeably. Human review of the wood, furniture and dark paint is pending.

## Editing, capture and regression

- The live Editor App opened the separate test document. Editing via its running shared authoring session, Apply, Save, restarting the Editor, and applying the reopened document reproduced the same shaded scooter capture. The Inspector's direct mouse workflow has not been verified. The tested ordinary screenshot command on a disposable no-environment control switched from Off to On and restored Off byte for byte. [Ordinary screenshot hashes](ordinary-proof.json)
- The saved scooter Off, return from On, zero strength, and second ungraded camera all equal the delivered PNG. Both original daytime views (1920 × 1061) were recaptured and match delivery byte for byte. The scooter hashes are in the metrics JSON. Street is e47d10507f755f1ffe8cd41cd1d36699c729ea4ea59d24dbb65a3cfa82c0b64d. Terrace is df72ee56be1467e005c7f90d5e1d6a385935cd82aaf0b17e247649629c1995a2.
- Windows Vulkan validation-enabled viewport and capture logs contained no validation messages. Headless comparison exercised both SDR target classes, preserved Alpha and returned exact Off in both. The existing lighting goldens were unchanged and the lighting golden test passed.
- Separate viewport RenderDoc captures use the same 1904 × 990 extent. Event E47374 changes from the original transform pipeline to the graded output pipeline. Both bind one RGBA16F HDR texture, draw once, and have the same pass draw counts and 270 image descriptions. This checks frame topology and image allocations visible in the captures. Raw captures on the verification workstation are D:/a166build/grade-evidence/grade_frame38.rdc and D:/a166build/grade-evidence/grade-on_frame189.rdc. [RenderDoc replay inventory](renderdoc-topology.json)

## Formal Windows performance gate

The stock gate passed, exit 0, on the RX 7900 XT with the committed baseline and policy. Five core runs after the 60-second preheat, 33 passing metrics and no regressions. CPU active time was 2.041 ms baseline and 2.071 ms candidate. Draws, triangles and descriptor writes were identical. The stock gate tests default Off. The maintainer directed formal-gate-only performance sampling. [Raw gate verdict](windows-gate.json) · [Attempt and executable/baseline hashes](windows-gate-attempt.json)

## Lighting follow-ups

### Road center remains too dark

The central 7 × 7 patch at (120,278) is at Y 0.062924 after grading versus Unity's 0.082638. Hold the camera, exposure and directional shadow fixed while testing environment fill and diffuse indirect light independently. Compare the pre-output HDR sample.

### Curb shadow boundary is displaced

The wider (102,258)–(139,296) crop straddles a differently placed curb shadow edge. Separate the world-space directional shadow coverage and projection from occluder placement and sun direction. The prior footprint correction restored shading at the center sample but leaves this edge mismatch open.
