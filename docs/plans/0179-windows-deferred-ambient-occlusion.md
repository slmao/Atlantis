# Plan 0179 — Windows Deferred ambient occlusion

- **Spec:** [Spec 0179](../specs/0179-windows-deferred-ambient-occlusion.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** On 2026-12-10 the maintainer confirmed joint approval of Spec 0179 and Plan 0179, accepted [ADR 0226](../adr/0226-deferred-ambient-occlusion-depth-and-composition.md), and authorized Windows implementation following the merge of [PR #523](https://github.com/slmao/Atlantis/pull/523).

## Objective

Admit camera AO on the Windows Deferred path while preserving Forward AO coverage and lighting semantics. Exercise live and isolated workloads before measuring the approved cost.

## Milestones

1. Freeze the fixtures and source/asset digests. Record the two explicit paths with AO Off and the explicit Forward AO On controls from the pre-change baseline. Freeze the depth and lighting witnesses before tuning.
2. Share the existing AO receiver predicate, depth pass contract and evaluate/filter scheduling. Keep the AO Off route outside the new preparation. Add the stock raster-equivalence guard and the filtered-depth case.
3. Bind the visibility image to the AO resolve variant and carry the receiver class in the existing payload. Test the eligible and excluded lighting terms with a controlled HDR fixture before integrating captures.
4. Integrate live, headless and isolated preparation through the same admission criteria. Cover rollback, fallback reasons and steady/peak limits with the existing typed allocation and failure-injection entry points.
5. Run R1–R4 on the final candidate. After applicable prerequisite checks, execute the finite R5 protocol and the independent formal gate. Open the implementation PR with the image comparisons, event receipts and raw results.

## Expected files and module scope

| Area | Expected scope |
| --- | --- |
| Runtime | `src/runtime/src/deferred_frame.cpp`, `runtime_application.cpp`, `frame_capture.cpp` and `src/runtime/include/atlantis/runtime/runtime_application.h`. AO preparation and admission, realized material eligibility, allocation accounting, route diagnostics and isolated capture. |
| Renderer | `src/renderer/src/renderer.cpp`, `deferred_opaque_probe.*` and `src/renderer/include/atlantis/renderer/renderer.h`. Share AO graph setup and consume its chosen depth and visibility in the existing opaque graph. No change to RenderGraph scheduling rules or RHI/backend public interfaces. |
| Shader variants | `shaders/deferred_opaque_probe/{write,resolve,records}.slang` and `src/runtime/deferred_frame_shaders.cmake`. Keep the existing AO kernel and filter. |
| Tests and evidence | Existing Windows Runtime/headless, Renderer/RenderGraph, Vulkan and image regression fixtures. Use the 0178 disposable native fault fixture where applicable. Put current platform summary and verification evidence in the implementation PR and its linked artifacts. |

## Frozen fixtures and sampling positions

From `D:/BistroUnity/Logs/RenderDoc/Bistro-DX11-NoDOF/Camera-Positions.csv` use the existing 0168 Atlantis alignment for 03 and 04. Keep 1920×1080, original materials including Mask and Blend, the same camera/world transform and clipping planes, and held light and post settings across all four arms. Keep SSGI, TAA, DoF and active planar reflection disabled in the main matrix. Switch only the existing route request and camera AO. The following primary rectangles are `[x0,y0,x1,y1)` with a top-left origin at 1920×1080. Retain both secondary samples as diagnostics. [Forward fixture settings and captures](../images/0168/implementation-verification.md).

| View | Camera, light and exposure | Primary contact | Protection region |
| --- | --- | --- | --- |
| 03 Terrace and arcade | 38° vertical, 0.045–200 m, +2.1 EV, existing daytime environment and lights | Planter bottom `[278,973,337,995)` | Sunlit paving `[1620,976,1700,1020)` |
| 04 Interior bar | 46° vertical, 0.05–100 m, +0.2 EV, original four capture fills, fixed warehouse IBL, static contact patches absent | Center stool foot `[1097,911,1125,940)` | Open floor `[204,723,253,765)` |

Use the matching 04 direct-only fixture with IBL absent as a separate no-receiver control. Use the already delivered daytime street corner and terrace at 1920×1061 for Off regression. For resource admission arm comparisons, use the same output entry point, dimensions and settings as the matching explicit Forward or Deferred control. Start from the 0178 1280×720 mixed capture case to leave headroom for an admitted isolated Deferred+AO screenshot. [0178 isolation fixture](../images/0178/windows-fallback.md).

## Verification checklist

- [ ] **R1 · Actual path and capture isolation.** Record requested/effective path, AO requested/effective, depth source, dimensions and stable reason. Cover the ordinary window, Editor-hosted view, Windows headless and a successful independent Deferred+AO screenshot. With live Deferred+AO active, inject AO allocation, combined cap and AO variant failures at deterministic points, including partial allocation. Check the matching explicit Forward+AO image when available and the neutral Forward image when ordinary AO preparation is also refused. Verify independent screenshot fallback and `CaptureFailed`, live path, subsequent recovery, and release of all displaced allocations and bindings. Retry after a meaningful change such as fault removal plus resize. Preserve ordinary format/count reasons and the SSGI, TAA, DoF and planar refusals when AO is also requested.
- [ ] **R2 · Depth and lighting controls.** Put an alpha-cutoff texture across an opaque witness, including below, equal to and above cutoff, and keep Blend behind and in front of it. Compare authoritative depth and all coverage winners with AO disabled. Compare selected AO depth against Forward opaque-only depth in mixed views and against the original depth-only pass in reuse views. Check clip and overlap boundaries, a short camera side shift, and that the masked winner remains excluded while the opaque object behind still participates in the AO signal. Verify class-2/class-4 payload and neutral material AO, then exercise authored material AO below and above screen visibility. Isolate direct irradiance, native specular IBL, emission and passthrough. Check selected point shadow and AO coexist on separate eligible surfaces, with local shadow preserved on the pre-existing sampler-limit exclusion. Compare Blend-only source contribution, and in a mixed test compare composed HDR to the known alpha blend over the changed opaque input. Verify depth writes remain disabled in Blend.
- [ ] **R3 · Four-arm images.** For each 03 and 04 arm record the actual route and a clean 1920×1080 frame. In RenderDoc export main D32, chosen AO depth, half/full visibility, Deferred payload where available, opaque RGBA16F HDR before Blend, composed HDR before Bloom, output-transform input and final RGB with formats and event IDs. For Forward with combined draws, export the opaque result before the first Blend draw. Record meaningful intermediate deltas per fixed rectangle and R3 verdicts, with matched full frames, contact and protection crops. Include a report of any Mask fringe or path-specific visual difference. Hold Bloom, exposure, grade and LUT settings fixed within each pair and verify a controlled view with common post enabled. Record human visual review only after receiving it.
- [ ] **R4 · Exact Off and saved settings.** Compare decoded pixels to the matched pre-change path baseline. Record exact diffs for default Forward and both released day views, and verify no AO work or AO image allocation when Off. Repeat the legacy Forward AO On controls. Use the existing Editor workflow to edit and Apply, save and reopen both AO states. Verify the default value on the unmodified camera and verify AO setting and actual path after reopen.
- [ ] **R1–R5 · Automated and device verification.** Build the affected Windows Runtime/shaders. Run existing focused Renderer/RenderGraph, Runtime headless, authoring and image regression suites with the added witnesses where applicable. Require clean Vulkan Validation Layers on windowed and headless, successful/failed captures and post-fault teardown. Check sampler count and reconcile typed receipts to image and buffer lifetimes for one settled view, retirement, and live-plus-capture. Report raw application-managed Vulkan bytes and their common baselines, with driver-private allocation unmeasured. Run the opt-in timing and applicable formal gate separately.

## Windows sampling budget and stop conditions

This is a new allocation of samples for this slice, subject to joint approval. Use the RX 7900 XT reference Windows desktop, mains power, the same driver/display throughout, Release with profiling and GPU markers, 1920×1080 FIFO 60 Hz, and logical processor 7 (mask 128). Use Validation Layers for validation and disable them and Tracy for timing. Freeze executable, shaders, source scene/catalog, frame counters and fixture digests. Follow the existing reference quiet-window and hardware checks. Require clean VVL, accepted technical image checks, expected effective paths and matched inputs before starting the fixed sample. Time the normal rendering window without RenderDoc, readbacks, tool overlays or capture work.

Preheat the machine once on 03 Forward Off for 60 seconds and discard that run. For each of 03 and 04 take five four-run blocks. Let `F0/F1` represent Forward Off/On and `D0/D1` Deferred Off/On. Use `F0 F1 D1 D0`, `D0 D1 F1 F0`, `F1 F0 D0 D1`, `D1 D0 F0 F1`, then repeat block 1. Each timed run discards 120 frames and measures 300. If neither matrix fixture qualifies for main-depth reuse in the untimed preflight, freeze one separate 03 control from the same set of opaque stock draws, with Mask and any other unproven caster removed in both arms. Run five alternating adjacent D0/D1 pairs in that fixed fixture and keep it outside the image acceptance matrix. If either matrix fixture qualifies for reuse, its runs provide that measurement and the extra fixture is unused.

Stop at 40 timed runs for the matrix, at 50 total if the predeclared reuse control is needed, or earlier on the first invalid, refused or mismatched run. A valid timing overrun remains evidence. Preserve raw series, process exits, route/clock/environment receipts, an incomplete block and the first invalid run. A missed prerequisite records a blocker. Further timing or replacement samples require a separate approved budget.

Use `gpu_span_ms` from first scene GPU producer to last common output marker as the deciding whole-frame P95, covering gaps and excluding WSI wait and readback as in Plan 0178. Report the median of per-block On−Off P95 for each path, paired Deferred−Forward P95 in each AO state, and all individual runs. List `gpu_busy_ms` and CPU active as context. Report OpaqueRecords, optional `ao_camera_depth`, `ao_evaluate`, `ao_resolve`, Deferred resolve, Forward draw, Blend continuation and shared output separately. Keep nested scopes separate. Measure actual 1080p device allocation deltas and standalone capture peak separately from timing, with an admitted smaller capture and the high-resolution refusal when applicable.

On the final Windows implementation, run `atlantis_runtime --gate --applies`. If selected, run one independent `atlantis_runtime --gate --json` using the committed default-Forward baseline, tolerance, fixed cores and stop protocol. Archive verdict, exit code and original JSON. The historical 0178 default-Forward FAIL and exit 4, accepted for #522, remain part of that slice's record. [Original gate receipt](../images/0178/windows-gate-receipt.json) · [Maintainer disposition](../images/0178/windows-fallback.md#maintainer-decisions-and-deferred--ao).

## Rollback and completion

Explicit Forward or the existing default remains available with the authored AO setting. Reverting this slice restores the prior AO refusal under a Deferred request without changing scene data. Complete the [Definition of Done](../process/definition-of-done.md) for the implementation, including actual human image review, gate evidence and maintainer merge.
