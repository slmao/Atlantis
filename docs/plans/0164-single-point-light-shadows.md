# Plan 0164 — Optional Shadows for One Point Light

- **Spec:** [Spec 0164](../specs/0164-single-point-light-shadows.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** The maintainer authorized implementation of Spec 0164 and Plan 0164 on 2026-12-03 after [PR #492](https://github.com/slmao/Atlantis/pull/492) merged as `f1c6d64b`.
- **Related ADRs:** [ADR-0206](../adr/0206-scene-owned-point-shadow-selection.md) and [ADR-0207](../adr/0207-single-point-shadow-depth-atlas.md)

## Objective

Implement and verify one author-selected point light's dynamic local shadow through the existing editor, runtime and Vulkan rendering paths. Establish the gain and cost with repeatable Bistro comparisons while preserving the current default-off result.

The maintainer clarified on 2026-12-03 that the existing `Off`/`On` reflection enum carries the Inspector switch and that this implementation review requires PC verification only. The shared Android shader and packaging path remains in scope.

## Milestones and dependencies

1. **Freeze fixtures and acceptance inputs.** After the joint review, preserve the four Bistro scene and camera inputs from the handed-off snapshots. Use disposable copies for the controlled edits. Record source/build revision, scene and light GUIDs, material and patch state, ready Apply receipts, draw visibility, camera matrices, physical extent, environment, EV, fog, bloom and light values for every pair. Export no-overlay PNGs. Keep the delivered files byte-stable. Review the relevant window, curb and furniture regions before collecting enabled-feature results. R3.
2. **Author and project the mark.** Add and validate the field, source and cooked compatibility, Editor Inspector and existing transaction/history integration. Resolve the mark with each new scene generation and find the target's emitted slot by entity identity. Prove Apply, Save, independent reopen, undo/redo, transfer and atomic refusals before connecting rendering. R1, R5.
3. **Produce and consume depth.** Extend RHI with the scoped viewport rectangle. Add the depth-only face shader, tile math and bounds reuse. Implement the atlas producer and conditional receiver variants with unchanged off path. Share the snapshot and lifetime rules between viewport, ordinary capture and the guarded comparison paths. Allocate capture scratch independently of viewport resources. Verify point visibility on all existing point-lit receiver families, including the existing material diagnostic variants that retain that term, with current reflection checks. R2, R4, R5.
4. **Verify and measure.** Run the fixture and Bistro comparisons below, Windows and Android build and Vulkan checks, and the formal Windows performance gate plus enabled-case timings. Submit the implementation and evidence for review after the accepted design is merged. A failed or inconclusive check follows [AGENTS.md](../../AGENTS.md#execution-and-feature-convergence). R1–R5.

## Files and modules touched

| Boundary | Expected implementation scope |
| --- | --- |
| Scene and authoring | `src/asset_system/` scene source/artifact, scene schema and semantic validation, authoring mapping; `src/authoring/` transaction validation, duplication and prefab applicability tests; `src/editor_app/` Inspector presentation and model tests. Regenerate or update conformance fixtures as required by the schema change. |
| Runtime and renderer | `src/runtime/src/scene_load.cpp`, `runtime_application.cpp`, `scene_extraction.cpp`, `frame_capture.cpp`, `material_realization.cpp`, corresponding headers and current shader bootstrapping/descriptor contracts; `src/renderer/` mesh bounds, face math, optional renderer input and graph wiring. Keep existing graph scheduling and World execution contracts. |
| RHI and shaders | `src/rhi/include/atlantis/rhi/command_list.h`, `src/vulkan_backend/src/vulkan_command_list.*`, shadow-format capability and binding checks as needed; `shaders/` local depth shader, point-lit variants and their diagnostics, guarded common include and corresponding shader package wiring for Windows and Android. Keep native Vulkan types in the backend. |
| Verification and docs | Focused `tests/{asset_system,authoring,runtime,renderer,vulkan_backend,image_regression,shader_system}/` and Editor/CLI/SDK conformance where touched; existing graph/RHI command-list doubles, shader fixture registration and as-built architecture docs. Reuse the stock perf gate and GPU timing tools; baseline and policy changes are separate review scope. |

## Verification checklist

### V1 — Persistence and compatibility (R1, R5)

- [ ] Round-trip the selected and unselected state through source, cooked and semantic schema, including an environment reference and a scene without one. Open prior source and cooked versions. Verify the ordinary writer path for scenes with the feature off.
- [ ] In the Editor select a Point, enable the field, apply, undo/redo, save and independently reopen. Transfer the mark in one transaction. Check that a directional mark or second active mark is refused atomically, including duplicate or prefab operations. Verify delete, kind change, zero radiance and replacement of the target generation.
- [ ] Build Windows Release and Android for the target ABI. Open the cooked scene on Android and check a visibly rendered frame with the mark effective. Exercise unavailable capability or recoverable atlas allocation with a forced test path. Ordinary point lighting and the authored mark persist. Verify descriptor layouts and pipeline contracts in the current shader reflection and boundary tests.

### V2 — Controlled rendering and Vulkan (R2–R3, R5)

- [ ] GPU-independent tests cover face orientation, tie-breaks, depth encoding and bias units, tile guards, conservative transformed bounds (including non-uniform/negative scale), in-range and invalid-light handling, and stable mapping to the point-light slot. Test graph dependency, attachment state and viewport/scissor reset with existing doubles where applicable.
- [ ] Use a small renderable opaque-blocker fixture on the headless path. Preserve color and intensity across the same pose's off/on pair. With bloom and fog off, preselect 9×9 receiver and control regions. Require at least a 10% drop in median linear luminance decoded from the output PNG behind the blocker. Keep the unobstructed, second-light or emissive, and out-of-range controls within one displayed code value per channel. Require a continuous seam crossing without another tile leaking. Include a blocker outside the camera view whose shadow is visible. Cover the supported index widths and the opaque/Mask/Blend eligibility contract. Repeated captures in the same executable, hardware and projection must restore the original off pixels exactly after toggling.
- [ ] Move the light and move an opaque blocker in separate tests. For each moved pose form a new off/on pair against that same pose so falloff and lighting geometry changes cancel as experimental confounds. Require the darkened region to leave the old footprint and follow the predicted new one. Confirm unchanged controls, picking/overlays and successful return to the saved state. Repeat key cases in Windows Editor and ordinary headless capture.
- [ ] Vulkan Validation Layers must be clean on ordinary Windows and Android runs, with atlas off/on, capture/reopen, movement, resize and resource retirement. Replay the enabled path in RenderDoc if pass/barrier ordering, actual binding or tile viewport is in doubt. Report instrumented diagnostics separately. They do not replace clean validation evidence.

### V3 — Bistro attribution and image regression (R3)

The existing isolated directional-shadow capture provides **directional shadows on/bypassed** while preserving directional light radiance. Keep other lighting and camera settings fixed within each set. Toggling the selected shadow flag holds its intensity fixed. Use the initial local-off capture with matching directional and patch states to verify exact restoration.

Use the delivered files under `D:/Atlantis/build/`. Unpack each scene into an editable copy and apply the stored camera settings without reframing.

- Interior inputs are `bistro-interior-shot/Bistro-Interior-Scene.zip`, `bistro-interior-shot/locked-view.json` and historical `bistro-interior-shot/local-light-comparison.png`.
- Night inputs are `bistro-night-shot/Bistro-Night-Scene.zip`, `bistro-night-shot/locked-view.json` and historical `bistro-night-shot/bulb-illumination-off.tx.txt`.
- Day inputs are `bistro-terrace-shot/Bistro-Daytime-Views.zip` and `bistro-terrace-shot/views.json`.

| Test | Named input and comparisons |
| --- | --- |
| Interior barstools, chair and table feet | Reuse the settled 1920×1061 `Bistro Interior Bar` view. Select **Near dining ceiling**, GUID `b2bb5af8-c6fb-52b1-8677-3c99eba795d1`, position (−1.467, 3.025, 1.555) m, power 9.3, range 6.2 m. Baseline ROI anchors in the old capture include the barstool-side tiles (360, 774) and (340, 784), chair-adjacent tile (612, 979), and table foot (835, 940). Use lit and expected occluded samples on the floor around the table foot as well as the foot pixel. Capture four directional/local shadow combinations with contact patches absent. Then repeat the two local states with patches present and directional shadows retained. Include the patches-only delta relative to the patch-free local-off image. Check that the selected light adds a directional footprint when patches are absent and that the authored patch contribution is distinct when present. Record any regions where the target light has too little reach to score a new shadow. |
| Night storefront awning, window frame and curb | Start with `Bistro Night Street Corner`, 1920×1080. Test the existing left under-awning point light `0cef5b7c-db1b-4c73-b3a5-4b8e17a6935d` first (2.45, 2.49, −5.65) m, 16.8 intensity, 3.7 m range. Use a fresh single-light intensity pair to verify a contribution on the reference window/terrace and nominate in-range curb samples or a different existing fixture before the shadow test. For a curb outside that fixture's reach record it as an unaffected control and run the curb test with a separately qualified existing lamp in a second saved copy. Only one light is marked per copy. Repeat the four directional/local shadow combinations. Keep other fixtures and emissive values fixed. The original group-light result is historical context. An in-range lit sample must retain its illumination while a neighboring blocked sample darkens. |
| Daytime street corner and terrace | Reuse both stored `views.json` views and the delivered daylight environment/settings. Compare legacy/default-off execution on matched inputs and require same-machine image equality with the approved baseline or a reproduced base capture. Independently verify that viewport shadow and material behavior are unchanged with the mark absent. |

- [ ] Use an unoccluded sample and unaffected controls along with each occluded ROI. Inspect direction, edge attachment, acne, light leakage and seam discontinuity. Repeat diagnostic comparisons with bloom disabled identically on both sides if a screen-space halo makes attribution ambiguous. Record displayed RGB deltas as output values, plus raw/linear measurements where supported. Use actual masks only when a test fixture supplies them.
- [ ] Add the focused headless golden comparison with a reviewed reason for its new expected image. Run the affected existing direction, PBR, transparency and Bistro goldens on the reference environment. Keep the four shot contact sheets with the implementation PR. Humans review any golden or visual changes.

### V4 — Performance and memory (R4–R5)

- [ ] Evaluate `--gate --applies` for the implementation diff. Run stock `--gate --json` on a conforming Windows profiled Release build, Tracy off, matching the committed hardware profile and the published protocol. Preserve the verdict and its provenance. Confirm old/default-off draws, passes and descriptor counters. Handle `incomparable` and `inconclusive` under the repository policy.
- [ ] For the opt-in cost use paired settled off/on Bistro Windows runs and a physical Android run with the agreed device, clocks, extent and Vulkan timestamps. Keep content, camera and light fixed, warm up equally and alternate Off/On and On/Off to reduce order effects. Agree run lengths and stop conditions at review, then report p50/p95 delta, pass GPU time, main-pass delta, CPU recording time, draws per face, submitted triangles, descriptor writes, and steady/peak allocation including a concurrent capture. The stock gate's report-only GPU tier remains the existing policy. Apply the separate limits in Spec 0164 to the enabled workload. Record any unsupported timer/device limitations and do not infer performance from emulator captures.
- [ ] Exercise an unselected scene through the old shading path and inspect absence of local atlas, passes and sampler writes. Measure memory for a marked viewport with and without one isolated capture. A temporary ineffective target must record no local draw. Disclose allocation padding and driver-dependent results.

## Rollback

On affected content, clear the mark and save for immediate restoration of the previous visual and format path. A code rollback uses the repository revert process and needs the unmarked copy of any newly saved marked scenes. Keep independent footage and scene source backups through review.

## Definition of Done

[Repository Definition of Done](../process/definition-of-done.md) applies. The reviewing PR owns the explicit joint approval, ADR acceptance and any prerequisite merge. The later implementation PR owns the test evidence. This proposal authorizes no implementation, benchmark recording, baseline refresh or golden acceptance by itself.
