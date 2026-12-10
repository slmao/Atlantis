# Windows Deferred with camera TAA verification

The implementation follows [Spec 0180](../../specs/0180-windows-deferred-temporal-antialiasing.md), [Plan 0180](../../plans/0180-windows-deferred-temporal-antialiasing.md) and [ADR 0227](../../adr/0227-deferred-camera-temporal-history.md). The Windows baseline is `fe2b5596` (merged PR #525). The captures use Vulkan Release on the AMD Radeon RX 7900 XT.

## Locked images

Frozen 02 and 03 camera transforms, 26° and 38° respectively, 0.045–200 m clipping distance, 1920×1080 and +2.1 EV. The motion sequence uses 16 warmup frames, 24 held frames, a 0.13747 m move along camera right in 48 frames, and 24 settled frames. Lighting, materials and output settings match within each A/B pair. [Camera matrices](../0170/atlantis-settings.json) · [Motion settings and ROI definitions](../0170/implementation/README.md#images-and-state).

| Deferred AO | Wheel motion residual reduction | Railing | Awning | Cut changed pixels |
| --- | ---: | ---: | ---: | ---: |
| Off | 28.86% | 35.36% | 51.95% | 0 |
| On | 33.03% | 35.77% | 52.37% | 0 |

The two locks stay sharp after holding. The rail shows the most residue on initial settling. In the AO On track, 19.29% of its box differs from the settled reference by more than four luma levels on the first held frame. By the eighth held frame that share falls to 4.18%, within the 5% limit. All four Forward/Deferred × AO states pass the motion, rest, sharpness and settling limits. [02 frames](02-motion.jpg) · [03 frames](03-motion.jpg) · [Motion crops](regions.gif) · [Full metrics](motion-metrics.json). Human visual review remains pending.

## RenderDoc stage evidence

The 03 filtered path has a separate D32 for AO. The main-depth control samples the opaque GBuffer depth in both AO and TAA. The filtered Mask witness at (110, 0) writes main D32 0.99513656, with the farther depth 0.99526674 in the AO texture. In both traces the TAA resolve consumes the exact Deferred lighting texture, main D32 and the prior history. The next history enters a single Blend continuation with the main depth read-only. [Bindings, event IDs and native captures](renderdoc.json).

## Regression and fault coverage

The public still path reproduced ten matching baseline RGB hashes, including both delivered daytime views. At 1080p the Deferred-requested independent screenshots used the matching Forward fallback on both builds because of the capture budget. Four additional 720p comparisons match exactly after both builds admit Deferred. Their RenderDoc replays also match byte for byte for main D32, opaque linear HDR and post-Blend HDR before the output transform. The camera option survives Apply, Save and reopen. The restored Off screenshot and the cold On RGB match the initial capture. [Off comparison](off-regression.json) · [Admitted Deferred stills](off-deferred-admitted.json) · [Off attachment hashes](off-attachments.json) · [Authoring](authoring.json) · [Day corner](day-corner.jpg) · [Day terrace](day-terrace.jpg).

The native test exercises a second-history budget refusal after the first image is allocated. The candidate is discarded, the Forward material route is restored and Deferred reentry starts cold. The Editor-hosted fixture compares the live history stamp and next rendered 960×540 viewport across a successful 640×360 isolated screenshot and a refused allocation against a capture-free control. The no-Blend headless comparison checks RGB at the public image boundary. The raw unblended target can carry the existing temporal alpha, which the PNG encoder and Editor presentation treat as opaque.

## Allocation and Vulkan

The two histories allocate 33,619,968 B (32.06 MiB) at 1080p. A 1920×1080 Deferred + filtered AO + TAA live transition records 140,132,400 B (133.64 MiB) including retained depth. The successful 1280×720 isolated screenshot measures 113,947,856 B (108.67 MiB) including its live view. The 1080p capture under active history pressure returns `CaptureFailed`. It leaves the viewport available, with the 1920×1082 extent fallback and 1280×720 reentry visibly succeeding afterward. These figures are app-accounted Vulkan allocations. The failed 1080p capture supplies a refusal receipt and the retained live peak. [Allocation and validation receipts](windows-validation.json).

Vulkan validation was clean on the corrected capture harness and focused Runtime checks. The latter passed 201 assertions. The GPU image regression suite passed 159 cases with one skip. Its initial run used the wrong working directory and could not find relative shader fixtures. The preserved rerun used the executable directory with the built fixtures.

Raw captures, route and fixture receipts, test logs, and original unsuccessful harness runs are under `C:/atl180-evidence`. The motion harness uses the production viewport graph with temporary readback support. Its first readback left the viewport image in transfer-source layout and was corrected in the disposable recorder. No recorder change is in the implementation.

## Windows performance

The RX 7900 XT completed one 60-second preheat and all 40 valid timed runs. Each measured process discarded 120 frames and measured 300 at 1920×1080 and 60 Hz FIFO. The observed affinity mask was 128 and the process priority class was 128. The benchmark used the candidate frame path with a disposable deterministic camera route, with validation and viewport readback disabled. The timing interval spans the first scene producer through shared output.

| View | AO | Off GPU P95 | On GPU P95 | Paired GPU P95 increment | TAA resolve P95 | On Blend P95 |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 02 | Off | 12.511 ms | 12.697 ms | +0.137 ms | 0.274 ms | 0.275 ms |
| 02 | On | 14.732 ms | 14.927 ms | +0.192 ms | 0.296 ms | 0.276 ms |
| 03 | Off | 12.411 ms | 12.493 ms | +0.159 ms | 0.254 ms | 0.286 ms |
| 03 | On | 14.753 ms | 15.234 ms | +0.204 ms | 0.306 ms | 0.290 ms |

Off, On and pass columns give the median of each state’s five run-level P95s. The increment gives the median of within-pair differences. All four increments meet the 1.25 ms limit. Separate pass times explain the frame and are not added to it.
[Protocol](paired-protocol.json) · [Sample receipts](paired-receipts.json) · [Paired results](paired-summary.json) · [Stop record](paired-stop.json) · [Quiet-window checks](paired-quiet.json).

The independent Windows default-Forward gate on the uninstrumented candidate `e934ffd2` returned **PASS, exit 0**. CPU active was 2.0407 ms at baseline and 2.0517 ms on the candidate (+0.54%). The run used the original baseline and policy. [Raw verdict](windows-gate.json) · [Receipt and input hashes](windows-gate-receipt.json) · [Applicability](windows-gate-applies.json).
