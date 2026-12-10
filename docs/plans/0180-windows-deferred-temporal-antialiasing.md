# Plan 0180 — Windows Deferred with camera temporal antialiasing

- **Spec:** [Spec 0180](../specs/0180-windows-deferred-temporal-antialiasing.md)
- **ADR:** [ADR 0227](../adr/0227-deferred-camera-temporal-history.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Atlantis maintainer, 2026-12-11, explicitly approved Spec 0180 and Plan 0180, accepted ADR 0227 and authorized implementation and verification from the merged [design PR #525](https://github.com/slmao/Atlantis/pull/525). The same authorization confirms the Windows sampling budget and stop conditions below. The implementation PR records this approval.

## Objective

Admit the existing camera TAA stage on eligible Windows Deferred views, prove
temporal behavior on the two locked exterior tracks, and retain the 0178/0179
fallback and budget contracts under [ADR 0227](../adr/0227-deferred-camera-temporal-history.md).

## Milestones / Task Breakdown

1. Freeze the merged #524 inputs and record the baseline from the two paths
   with TAA Off and each AO state. Keep the existing Forward TAA sequences as
   controls and confirm the current Deferred refusal. Use the existing
   sequence generator, authoring entries and image registration.
2. Wire atomic Deferred TAA admission and the shared view history. Cover
   partial preparation, reset inputs and accounted lifetime before enabling
   jitter. Carry the common jittered view through opaque raster, resolve, TAA
   and AO, and use conservative AO classification for the jitter range.
3. Connect the opaque HDR producer to the existing temporal stage. Route
   its RGB through a single existing Deferred continuation when Blend is
   present. Verify attachment ordering, shadow dependencies and history
   layout. Apply the cold screenshot rule to the isolated supported paths.
4. Run the focused Windows tests, RenderDoc and image matrix. Fix regressions
   within the approved requirements. Use the settled candidate for the
   bounded timings, memory verification and separate applicable formal gate.
   Publish the implementation PR with evidence for manual image review.

## Files / Modules Touched (expected)

| Owner | Files and scope |
| --- | --- |
| Runtime | `src/runtime/src/deferred_frame.cpp`, `runtime_application.cpp`, `frame_capture.cpp` and `src/runtime/include/atlantis/runtime/runtime_application.h` for admission, allocation, history and capture. Use the existing reprojection helper and typed RHI receipts. |
| Renderer | `src/renderer/src/renderer.cpp` and the existing Renderer frame-input declarations as needed for graph connections and Blend binding. Reuse the shipped temporal and material shader binaries and the existing RenderGraph/RHI contracts. |
| Verification | Focused existing Runtime, RenderGraph/Renderer, Vulkan and image regression fixtures under `tests/runtime`, `tests/render_graph`, `tests/renderer`, `tests/vulkan_backend`, and `tests/image_regression` as applicable. Reuse the 0170 motion and 0178 fault paths where possible. Include reproducible fixture settings, raw receipts and as-built documentation in the implementation review. |

## Sequencing & Dependencies

Start implementation after joint approval and merge of this proposal. The
base includes the Windows Deferred integration and fallback work in
[Spec 0178](../specs/0178-windows-deferred-frame-integration.md), AO coexistence
from [PR #524](https://github.com/slmao/Atlantis/pull/524) and the existing
[camera TAA contract](../specs/0170-camera-temporal-antialiasing.md).

## Frozen fixtures

- Use 02 scooter at 26° and 03 terrace/arcade at 38° vertical FOV. Both
  use 1920×1080, 0.045/200 m near/far and +2.1 EV in the same daytime
  environment. Use the exact saved world matrices and source registration.
  Preserve ordinary Blend draws and hold lighting, exposure, materials,
  output settings and AO value fixed within each TAA pair. Keep incompatible
  effects inactive for admitted runs. Log digests, path and effect receipts.
  [Camera settings and sampled boxes](../images/0170/README.md) · [World matrices](../images/0170/atlantis-settings.json).
- Use the recorded 0170 sequence after 16 untimed warmup frames. Hold 24
  frames, slide 0.13747 m along camera right in 48 frames with orientation
  fixed, then hold 24. Track the same 02 wheel hub/rim and 03 railing and
  awning tip boxes using the existing registration and last-eight settled
  reference. Extend with one 03→02 cut after history has accumulated. Use a
  fixed-pose 03 AO contact and protected paving check, plus the reduced 03
  0179 fixture for main-depth AO reuse. [Sequence and controls](../images/0170/implementation/README.md#images-and-state)
  · [AO image and Mask evidence](../images/0179/README.md#locked-images-and-depth).

## Verification Checklist

- [ ] **R1 · Entry and persistence.** Confirm actual paths in ordinary Runtime,
  the Editor viewport, Windows headless and the isolated capture. Exercise
  02 and 03 with Forward/Deferred × AO Off/On × TAA Off/On. Toggle and Apply
  the existing camera field, save, reopen and check the effective route and
  cold state. Verify one joint AO/TAA fixture remains Deferred with both
  effects active before beginning any timing. Verify existing refusals for
  active SSGI, DoF and planar reflection.
- [ ] **R2 · GPU bindings and AO.** Inspect a cold and a running RenderDoc
  frame from 03, with case-specific checks on both AO depth modes. Record
  event IDs, resolved opaque linear HDR, both sampled depth identities when
  filtered, jitter/projection, previous and next history, and pre-Bloom RGB.
  Compare a Mask edge's coverage and depth on the actual raster grid. Use
  a thin Mask or passthrough witness near a viewport edge to exercise
  conservative AO coverage. Verify that 03 planter contact and protected
  sunlit paving satisfy the referenced AO criteria using the same unjittered
  cold projection. Verify synthetic direct/specular/emission controls at
  the pre-TAA HDR boundary. Check current-frame Blend behind and in front of
  opaque depth, one continuation with shadow bindings, and the no-Blend graph.
- [ ] **R3 · Resets, fallback and isolation.** Unit-test affected projections,
  history validity and graph dependencies. Check 03→02, lens/source change,
  resize, Off/On, Apply and a moved draw. Check histories and candidate target
  release with an injected second-history allocation failure, an AO setup
  refusal, insufficient budget and an ineligible extent. Confirm fallback
  matches the same explicit Forward cold state, then accumulates when possible.
  Force the existing neutral result when Forward effect setup also fails.
  Verify cold reentry into Deferred and no history advance on a failed frame.
  Compare a 640×360 independent Deferred capture with its own cold seed
  while a 960×540 Deferred view accumulates history.
  Exercise full-size capture pressure and an injected capture-only failure
  while a live view accumulates. Record scratch release and compare the next
  submitted live frame, route and history index with a capture-free control.
- [ ] **R4 · Motion and manual review.** Compare the registered continuous
  tracks and same-path A/B at each fixed AO state. Record adjacent residual,
  settled gradient RMS, held-frame residue and first post-cut hashes. Attach
  crops and short sequences for wheel, railing, awning and a Blend edge.
  Report objective results and actual maintainer feedback separately.
- [ ] **R5 · Off regression.** Hash decoded RGB8, main D32 and pre-output HDR
  against the matching main build at both locked poses. Check absent,
  explicit and restored Off, and reproduce the two delivered daytime stills
  in default Forward at their original dimensions. Check no temporal work or
  targets in the Off graph and compare existing Forward TAA as a control.
- [ ] **R6/R7 · Windows validation, timing and allocation.** Pass focused
  Windows Runtime, graph and image tests plus Vulkan Validation Layers on
  ready, fallback, isolated capture, resize/odd extent, teardown and reentry
  paths. Measure actual Vulkan allocations and frees for the matched Off/On
  owners, and peak including capture or retirement. Separate images, buffers
  and common allocations. Report the peak even when admission refuses.

## Windows sampling budget and stop conditions

Use the approved budget for the implementation candidate on the RX 7900 XT
reference desktop on mains, a fixed driver/display, Release Vulkan with GPU
timestamps, 1920×1080, FIFO 60 Hz and logical processor 7 (mask 128). Use
the repository quiet-window checks. Disable validation, Tracy, RenderDoc,
readback and overlays for timing. Complete the route, technical image and
Vulkan preflight before beginning the fixed sample. Record binary, shader,
scene and fixture hashes and the measured hardware state.

Discard one 60-second preheat on 03 Deferred with AO and TAA Off. For each
of 02 and 03, measure **five adjacent alternating TAA Off/On pairs per fixed
AO state**, AO Off first and AO On next. Alternate pair order beginning with
Off/On in each block. Use 120 warmup and 300 measured frames per run with
the identical deterministic 0170 motion sequence repeated in each run.
The ceiling is **40 timed runs** plus the preheat. Stop at that ceiling or
on the first invalid, mismatched or refused run. Keep all raw series, exit
codes, timing overruns and incomplete pairs. Correctness or readiness failure
before timing is a blocker. Replacement or additional samples require a
separate approved budget.

Judge the median of the five per-pair differences of `gpu_span_ms` P95 in
each block. Use the same first-scene-producer through shared-output interval
as Plan 0179, outside WSI wait and readback. Include AO, TAA, transparent
continuation and post in that interval. Report `gpu_busy_ms` for historical
context and separate OpaqueRecords, AO, DeferredResolve, `taa_resolve`,
continuation and output timings. Do not add nested pass markers to their
parents. Forward is an image control for this slice. The prior [0170 timing
and memory results](../images/0170/implementation/README.md#pc-timing) and
[0179 AO data](../images/0179/r3-precision.md#performance-and-review-disposition)
inform the budget and do not substitute for candidate samples.

On the final candidate run `atlantis_runtime --gate --applies`. When selected,
run one separate `atlantis_runtime --gate --json` using the committed
Windows default-Forward baseline, policy and fixed-core stop protocol.
Archive the original JSON, exit code and verdict. No budget transfers from
earlier candidates. [Formal process](../process/performance-contract.md).

## Rollback Plan

Revert this slice and restore the 0178 `effect-taa` refusal. Saved cameras
can continue using 0170 TAA through the existing Forward fallback.

## Definition of Done

Follow the [Definition of Done](../process/definition-of-done.md). The
implementation PR links the final candidate, captures, timing and allocation
receipts, and human image review once received.
