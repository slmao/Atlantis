# Plan 0285 — Animation V1 A6: Release Acceptance, Playtest Diagnostics, Batch Automation & Benchmarks

- **Spec:** [Spec 0285](../specs/0285-animation-v1-a6-release-acceptance.md)
- **ADR:** [ADR 0322](../adr/0322-playtest-ring-diagnostics-and-headless-verification-report.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-23
- **Joint Human Review:** Approved (user directive, 2026-12-23, Animation V1 Plan A6)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Complete Animation V1 Milestone A6 by shipping opt-in 300-tick playtest diagnostic reporting and condition explanations, windowless clean-room batch verification with report-to-Editor jump navigation, strict read-only Editor Playtest observation and preview recovery, and the full V1 GPU/capture, crowd benchmark, Human+AI equivalence, and showcase release acceptance suite.

## Milestones / Task Breakdown

1. **M1 — Playtest Ring-Buffer Diagnostics & Condition Explanations (`R1`):**
   - Extend `AnimatorTrace.cs` & `AnimationStateMachine.cs` with overlay state capture, `AnimationPlaytestDiagnosticReport` (`atlantis.anim_playtest_diag/1` JSON export/import), `ExplainTransitionAtTick`, and concise `EmitPlaytestTraceSummary` correlation with `IPlaytestTrace` (`0 B/tick` when recording is off).
2. **M2 — Windowless Batch Verification, CLI & MCP Condition Inspection (`R2`):**
   - Add `AnimationVerificationReport.cs` (`AnimReportJumpTarget`, `AnimVerificationReport`, `AnimationBatchVerifier`) in `Atlantis.Animation.Authoring`.
   - Add `batch-verify` command in `Atlantis.Animation.Cli/Program.cs` and extend `AnimationAuthoringServer.cs` & `Atlantis.Mcp/AnimToolRegistry.cs` (`anim.inspect` / `anim.simulate`) with missed-edge condition explanations and jump targets (closed 11-tool `anim.*` tier unchanged).
3. **M3 — Editor Playtest Observation Mode, Condition Explanation & Session Recovery (`R3`):**
   - Extend `AnimationControllerWorkspaceModel.cs` with `AnimationEditorMode` (`Edit`, `Simulate`, `PlaytestObserve`), read-only playtest tick/entity scrubbing with selection/camera snapshot restore, `ExplainTransitionAtCurrentTick`, `JumpToReportTarget`, `JumpToDiagnostic`, and `RecoverPreviewSession`.
   - Surface playtest scrubber, condition explanation, and jump controls in `AnimationEditorWindow.cs`.
4. **M4 — GPU/Capture Matrix, Crowd Benchmarks & Full V1 Acceptance Suite (`R4`):**
   - Add GPU masked-overlay + bone-socket prop capture (Forward & Deferred, `VVL = 0`) and `16 -> 17 -> 1 -> 17` crowd + dynamic hero coexistence tests in `tests/runtime/animation_capture_correctness_gpu_tests.cpp`.
   - Add native CPU crowd/coexistence benchmark test (1 hero, 16/17 threshold, 64 mixed, 1K crowd + 1 dynamic hero) in `tests/runtime/animation_host_tests.cpp`.
   - Add `csharp: anim-a6-release-acceptance` in `tests/csharp/Atlantis.Animation.Tests/Program.cs` & `tests/csharp/CMakeLists.txt`, plus A6 Editor and MCP tests.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/csharp/Atlantis.Engine/{AnimatorTrace.cs,AnimationStateMachine.cs}` | Overlay trace fields, `atlantis.anim_playtest_diag/1` export, condition explanation & `PlaytestTrace` summary | R1 |
| `src/csharp/Atlantis.Animation.Authoring/{AnimationVerificationReport.cs,AnimationAuthoringServer.cs}` | `AnimReportJumpTarget`, `AnimVerificationReport`, `AnimationBatchVerifier` & missed-edge inspection RPC | R2 |
| `src/csharp/Atlantis.Animation.Cli/Program.cs`, `src/mcp/{Atlantis.Mcp/AnimToolRegistry.cs,tests/Atlantis.Mcp.Tests/AnimMcpTests.cs}` | CLI `batch-verify`, MCP missed-edge `anim.inspect` & closed 11-tool verification | R2 |
| `src/editor_app/{Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs,Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs,tests/Atlantis.Editor.Tests/AnimationEditorTests.cs}` | Read-only `PlaytestObserve` mode, condition explanation, report jump & preview recovery | R3 |
| `tests/{runtime/animation_capture_correctness_gpu_tests.cpp,runtime/animation_host_tests.cpp,csharp/Atlantis.Animation.Tests/Program.cs,csharp/CMakeLists.txt}` | GPU Forward/Deferred overlay+socket capture, crowd benchmarks & A6 release acceptance suite | R4 |
| `docs/{specs,plans,adr}/0285*`, `0322*`, `docs/specs/README.md` | Concise SDD records | Governance |

## Verification Checklist

- [x] `R1`: 300-tick ring buffer wrap (`Count == 300`, ticks `60..359`), `atlantis.anim_playtest_diag/1` JSON round-trip, missed-edge condition explanation (`Speed=0.05` vs `> 0.1`), `PlaytestTrace` summary link, and steady-state `0 B/tick` managed allocation across 64 mixed animators when debug is off pass (`csharp: anim-a6-release-acceptance`).
- [x] `R2`: Windowless `AnimationBatchVerifier` & CLI `batch-verify` build standalone packages (verified source-free execution via `AnimationGraphLoader`), produce `AnimVerificationReport` with exact jump targets, and match MCP `anim.inspect` missed-edge condition diagnostics (`mcp` non-GPU 5/5 incl. `mcp: anim authoring tools`, `mcp: package policy`).
- [x] `R3`: Editor `PlaytestObserve` mode blocks draft edits (`ScopeDenied`), scrubs ticks, explains missed edges, jumps to report targets/diagnostics, recovers preview session without losing unsaved edits, and restores pre-playtest selection/camera (`editor_app` non-GPU 3/3 incl. `editor_app: camera convention`, `editor_app: package policy`).
- [x] `R4`: GPU Forward & Deferred masked-overlay + zero-lag socket-prop capture (`111/1` each, `Fatal VVL = 0`), `16 -> 17 -> 1 -> 17` & 1,000 crowd + 1 dynamic layered hero coexistence (`AnimationHost A*` `13,434/7`, `lastEvaluatedPoseCount == 1`), CPU benchmark (`125/8`), Human vs. Agent equivalence + full concurrency/undo matrix, canonical V1 speed-ramp/wave/hit determinism (`<= 1e-4`), and `RuinsAdventure` visual character + single-writer rigid gate check all pass.
- [x] Regression: Verified on `f4396cf5` (and rebased cleanly onto `e901b2b8` with zero overlap on any animation/C#/Editor/MCP files): `atlantis_asset_system_tests "[animation]"` (`155/11`), `atlantis_runtime_tests "[animation]"` (`125/8`), `runtime_capi` (`6/6`, `VVL = 0`), C# non-GPU (`65/65` incl. `csharp: rules`, `anim-a0..a6`, `ruins-adventure-headless`), C# live Vulkan animation (`2/2`, `VVL = 0`), MCP (`5/5`), and Editor App (`3/3`) all pass. Performance gate (`atlantis_runtime --gate --applies`): `{"applies":false,"matched":[]}` (N/A — zero production C++ runtime/renderer changes).

## Rollback Plan

Revert the PR commit(s): all A6 additions are purely additive diagnostic, batch-verification, Editor-observation, and test layers; C ABI v1.17, asset formats, and A0–A5 behavior remain untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
