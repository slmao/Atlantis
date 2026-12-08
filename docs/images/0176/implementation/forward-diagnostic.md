# Fixed-core Forward diagnosis for PR #517

The paired runs did not reproduce the Draw, RenderGraph or Renderer regressions recorded by the Windows gate. The measured attachment classification and compile changes do not support a rendering code change. The original [formal FAIL and exit 4](formal.json) remain the gate record. The cause of that historical result remains unresolved.

## Protocol

The comparison ran `3be3c54bbb0a` and `64b3faaa92a6` on the same RX 7900 XT / Ryzen 7 9700X Windows reference PC. Both used the stock Bistro benchmark in Forward, the same cooked scene hash, 1920 × 1080 FIFO at 60 Hz, mains power, high priority and verified affinity mask 128 (logical processor 7). Release profiling had GPU timings on and Tracy and validation layers off. One discarded 60-second preheat was followed by five pairs, alternating base/candidate order. Each measured run discarded 120 frames and sampled 300 with zero skipped frames.

The diagnostic builds add the same profiler scopes to both revisions. The classification sums pass-shape and preflight time across the frame, before barriers and Draw recording. The compile timer wraps only `builder.compile()`. The existing `RecordPass:draw` scope measures Draw command recording. The separate transition timer includes attachment binding and barriers between classification and command recording. RenderGraph and Renderer are inclusive outer scopes and are shown for context. Each row is compared independently.

## Results

Per-run p95 in milliseconds. The two absolute columns give the median of five runs each. The delta column gives the median of candidate minus base calculated within each pair.

| CPU scope | Base p95 | Candidate p95 | Paired delta | Pair delta range |
| --- | ---: | ---: | ---: | ---: |
| Attachment classification | 0.0009 | 0.0009 | 0.0000 | 0.0000 to 0.0000 |
| Attachment binding and transitions | 0.0273 | 0.0277 | +0.0004 | 0.0000 to +0.0028 |
| RenderGraph compile | 0.0174 | 0.0179 | +0.0002 | 0.0000 to +0.0015 |
| Draw command recording | 1.1125 | 1.0964 | −0.0161 | −0.0348 to −0.0082 |
| RenderGraph inclusive | 1.5363 | 1.5251 | −0.0108 | −0.0463 to −0.0020 |
| Renderer inclusive | 1.5844 | 1.5731 | −0.0124 | −0.0477 to +0.0094 |
| CPU active | 2.3706 | 2.3633 | −0.0073 | −0.0707 to +0.0231 |

Workload counters match, including 5,489 draws, 1,243 descriptor writes, 13,743 descriptor binds and 13,456 uniform bytes per frame. All five Draw deltas favor the candidate. The attachment classification p95 is equal at recorder precision in every pair. The largest measured compile increase is 1.5 µs. The original gate found +112.3 µs in Draw recording, so the small preparation differences in this diagnostic offer no evidence for a fix to that metric.

The PR retains the production implementation and the original formal verdict. This comparison used instrumented binaries in a separate session. The later [authorized formal rerun](README.md#authorized-formal-rerun) used the original uninstrumented candidate and returned FAIL, exit 4. Both worktrees and production executables were restored. The [paired statistics and run receipts](forward-diagnostic.json) include the commands, instrumentation, binary and per-run data hashes, and the original gate receipt. The raw frame series and logs are under `D:/bistro-slice1-diagnostics/runs` on the reference machine.
