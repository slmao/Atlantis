# PC AO follow-up for PR #504

Render candidate `708babe1e35ba155db8355ea5346b8ed53a8de9a`, Windows Release
Vulkan, RX 7900 XT. One authorized formal retest and one authorized paired
cost retest completed. The terrace missed the 2.00 ms enabled budget and
the default-Off formal gate still failed. The draft remains blocked.

## Conservative camera-depth culling

The AO camera-depth pass rejects an opaque draw only when its transformed
bounds lie entirely outside one Vulkan clip plane. Missing bounds and
intersections stay in the draw list. Main-view material selection, directional
and point shadow caster lists, and the actual planar reflection draw are kept
on their original paths. Applying culling to AO material-pipeline selection
in the first probe made the independent capture exceed its descriptor budget.
The tested fix scopes culling to the AO depth draw list.

| Locked 1920×1080 view | AO depth draws, previous → current | Depth pass p95, previous → current | Current Off / On whole-frame p95 medians | Paired whole-frame p95 delta, previous → current | Budget |
| --- | ---: | ---: | ---: | ---: | --- |
| 03 terrace | 2,411 → 1,015 | 5.066 → 2.316 ms | 12.682 / 15.369 ms | +5.236 → **+2.742 ms** | Fail by 0.742 ms |
| 04 bar | 1,723 → 1,079 | 0.784 → 0.512 ms | 4.030 / 5.217 ms | +1.394 → **+1.228 ms** | Pass |

The current evaluate / bilateral resolve pass p95 medians are 0.272 / 0.204
ms for 03 and 0.144 / 0.361 ms for 04. Each view has five alternating Off/On
pairs after one shared 60-second preheat. Every state used 120 warmup and 300
measured frames. All 21 process attempts completed successfully. Whole-frame
p95 deltas are paired before taking the median. Pass medians are reported
separately. [All pairs](paired-summary.json) · [Attempt receipts](paired-attempts.json)
· [Original pairs](../paired-summary.json). Full frame series and command logs
remain in `D:/bistro-ao-design/follow-up/measurements/pairs`.

## Default-Off CPU gate

The previous Release binary materialized and forwarded unused AO arguments
inside each ordinary draw. The corrected Off and reflected draw calls omit
those argument slots. Ordinary sampled textures also use object identity again
when checking the descriptor memo. Off bypasses AO selection, culling, graph
resources and pass registration. [Release assembly excerpts](off-draw-abi.md).

| CPU interval (ms) | Committed baseline | Original candidate | Follow-up |
| --- | ---: | ---: | ---: |
| `cpu_active_ms` | 2.0407 | 2.1453 | **2.1695** |
| main `draw` recording | 0.9313 | 0.9722 | 0.9677 |
| `RenderGraph` | 1.2344 | 1.2723 | 1.2832 |
| `Renderer` | 1.2730 | 1.3059 | 1.3235 |
| `RenderExtraction` | 0.7322 | 0.7067 | 0.7763 |

`draw` is inside `RenderGraph`, which is inside `Renderer`. These metrics were
compared separately. Draw count (5,489), triangles (8,253,334), descriptor binds
(13,743) and descriptor writes (1,243) are exact across all three columns.
The previous confirmed per-draw waste was removed, and the isolated draw metric
fell by 0.0045 ms across runs. The full corrected run was 0.1288 ms (+6.31%)
above the committed baseline against its unchanged 5% tolerance. The results
leave the remaining root cause open. If further sampling is approved, the
smallest discriminating check is a same-window, same-core Off capture of current
`main` and `708babe1` with separate CPU intervals for extraction, graph compile,
command recording and submit. That check would distinguish an extraction-side
change from command-recording work and machine or run-to-run variation.

`atlantis_runtime --gate --json` explicitly returned **FAIL, exit 4** after 60
seconds of preheat and five fixed-core runs. Both attempts were conformant and
comparable. The committed baseline `10556ff22496`, policy and tolerances were
unchanged. [New raw JSON](windows-gate.json) · [New candidate and process receipt](windows-gate-attempt.json)
· [Original raw FAIL](../windows-gate.json) · [Original exit 4 receipt](../windows-gate-attempt.json).

## Image, persistence and Vulkan checks

Both locked Off/On images, both delivered day images and both reset/reopen Off
images match their references byte for byte. The enabled capture also reopens
exactly. The authored direct-only bar still matches Off/On byte for byte.
[Direct-only control hashes](direct-only-bar.json). RenderDoc confirms identical
D32 camera depth, half AO, full visibility,
HDR draw output and final color for both locked On captures. Last AO depth draws
are E17482 and E12292. The 03 planter and the 04 fixed-IBL stool retain their
−25.18% and −4.24% HDR Y changes. The sunlit paving and open floor remain
identical. [Full frames](../locked-views.jpg) · [Contact crops](../contact-regions.jpg)
· [Day regression](../off-day-regression.jpg) · [Hashes, RenderDoc and fixture evidence](visual-verification.json).

The runtime tests for ordinary and reflected camera bounds passed (2 cases),
Renderer passed (50), RenderGraph passed (133) and headless Vulkan image tests
passed (158, one skipped). The image harness initially refused a duplicate
validation-layer environment setting. A rerun used the fixture's built-in
validation-layer configuration and passed. Captures and coexistence tests had
no Vulkan validation messages. The culling and Off fixes leave the AO Vulkan
target requests and lifetimes untouched. The existing allocation trace remains
applicable at 19.83 MiB per 1080p context and 39.66 MiB peak with an independent
capture. [Allocation trace](../device-local-allocations.json).

The reduced terrace fixture renders AO alongside directional shadows, an
active point shadow and the actual right-window planar reflection. The full
fixture retains the planar reflection and active point shadow, logs AO fallback
before AO depth is created and produces identical Off/On frames. The full
fallback also existed on the previous candidate. Its exact trigger remains open.
The approved nine-sampler combination still keeps point shadow and omits AO.
[Coexistence images](coexistence.jpg) · [Full fixture fallback log](full-coexistence.stderr.txt).

Maintainer visual review is pending. Please check planter and stool contact,
sunlit paving and open-floor protection, and both delivered day Off frames.
