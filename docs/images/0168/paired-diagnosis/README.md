# PR #504 — Matched Off CPU diagnostic and terrace depth replay

## Off CPU

Five alternating pairs on the same RX 7900 XT reference PC compare current
`main` `d12c8d262661eab9efaefa0703743db7312f27d9` with
`708babe1e35ba155db8355ea5346b8ed53a8de9a`. Both builds used Release MSVC 1951,
profiling on, Tracy off and GPU markers on. The stock 1920×1080 Bistro
`baseline` variant resolved the same cooked scene and asset catalog bytes.
Logical processor 7 and high priority were verified in every child. One
60-second preheat preceded 120 warmup and 300 measured frames per process.
The affinity observer timed out on its first launch before collecting frames.
A helper initially expected exactly 120 discarded frames for the duration-based
warmup. After the assertion was corrected, the completed preheat was reused.
All five pairs completed without skipped frames. [Build and input hashes](inputs.json)
· [Probe build hashes](instrumentation-sha256.json) · [Run receipts](attempts.json).

Same timer edits in detached worktrees measure graph building, graph compilation
and command recording separately. The three original extraction intervals are
named separately and summed per frame. Recording is the full RenderGraph
`execute` call, including its guards, barriers and pass callbacks. Submit uses
the existing device-submit interval. Percentiles are computed per process. Each
reported change is the median of five within-pair candidate-minus-main deltas.
The parent Renderer and RenderGraph intervals are excluded from the phase sum.

| CPU interval | Main p50, ms | Candidate p50, ms | Paired p50 delta, ms (range) | Paired p95 delta, ms |
| --- | ---: | ---: | ---: | ---: |
| CPU active | 2.14250 | 2.07090 | **−0.08090** (−0.08300 to −0.03360) | −0.07720 |
| Extraction, per-frame sum | 0.70060 | 0.61750 | **−0.06860** (−0.10900 to −0.03920) | −0.15780 |
| Graph build | 0.00710 | 0.00790 | +0.00080 (+0.00050 to +0.00110) | +0.00060 |
| Graph compile | 0.00920 | 0.01080 | +0.00160 (+0.00090 to +0.00170) | +0.00180 |
| Command record | 1.26780 | 1.28580 | **+0.01990** (+0.01560 to +0.02170) | +0.04790 |
| Submit | 0.01280 | 0.01260 | −0.00010 (−0.00020 to −0.00010) | 0.00000 |

The net Off regression relative to current `main` did not reproduce. CPU active
was lower in all five pairs. There is a repeatable recording increase in this
comparison. The main and sun-shadow pass p50 costs rise by 0.00850 and 0.00420
ms respectively. Both pass scopes sit inside command recording. Their
independent percentiles cannot be added to its inclusive timing. The bloom composite and output-transform medians do not
show a corresponding penalty. Both builds record zero AO passes, with 5,489
draws, 8,253,334 triangles, 13,743 descriptor binds and 1,243 descriptor writes
per frame. The command-record delta has not been attributed to a specific
source instruction. The instrumented comparison also cannot apportion the
formal failure between intervening `main` changes (the committed gate baseline
is `10556ff22496`), machine state and code layout. [All paired CPU results](paired-cpu-summary.json)
· [Per-pass command recording](command-pass-summary.json).

This was diagnostic. The formal gate was not rerun and its blocking verdict
stands. Both untouched formal artifacts still report **FAIL, exit 4**.
[First raw FAIL](../windows-gate.json) · [First exit receipt](../windows-gate-attempt.json)
· [Second raw FAIL](../culling-follow-up/windows-gate.json)
· [Second exit receipt](../culling-follow-up/windows-gate-attempt.json).
Raw frame series, build logs and diagnostic-only patches are retained in
`D:/bistro-ao-design/cpu-diagnostic`. This PR changes evidence only in this round.

## Terrace On depth

The locked 03 GPU pair previously measured **+2.74232 ms** whole-frame p95
against the **+2.00 ms** limit. Depth alone was **2.31628 ms**. Those numbers
come from the preserved live-run pairs. The findings below come from replay
of existing `.rdc` files. [Live timing](../culling-follow-up/paired-summary.json)
· [Capture events and geometry](depth-topology.json).

- The former pass ended at E23066 with 2,411 draws and 3,112,049 input
  triangles. The culled pass ends at **E17482**, with 1,015 draws and
  **1,244,481** input triangles. The 50 largest remaining draws still submit
  779,961 triangles (62.7%). Vulkan replay recorded **1,294,837** VS invocations,
  722,652 rasterized primitives and zero PS invocations. Only three draws
  produce zero rasterized primitives. More whole-draw frustum rejection
  has limited headroom on this frame. Geometry processing remains significant.
- AMD replay reports 5,058,276 passing pre-Z samples for 2,073,600 final covered
  pixels, or 2.44 passing samples per covered pixel. There is depth overdraw, but these
  counts do not establish how many milliseconds an ordering change would save.
  The generic RenderDoc Samples Passed counter wrapped at one event and was
  excluded. AMD activity counters can represent overlapping stages and should
  not be added or treated as elapsed pass times. [AMD counters](amd-counter-summary.json)
- The main material pass D32 at E54113 is bit-identical to dedicated AO D32 at
  1,877,440 of 2,073,600 pixels (90.54%). At the other 196,160 pixels, the main
  depth is nearer. A direct substitution would change AO input. The same frame
  also reads AO before the current main material shading, so consuming the final
  main depth would change pass dependencies. [Depth comparison](depth-comparison.json)

The remaining budget gap is 0.74232 ms. The next smallest discriminating test
is near-to-far ordering only for the existing AO depth draw list, comparing
bit-exact D32 and locked output, depth traffic and paired whole-frame delta.
It leaves the vertex workload in place. Current evidence does not establish
that this change can meet the budget, or that a depth/resource design change
is required. A shared or later-produced depth design would need a follow-up
Spec/Plan/ADR review if that smaller option fails. No design or engine change
was made in this round.
