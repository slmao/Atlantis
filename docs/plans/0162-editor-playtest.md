# Plan 0162: Game View and In-Editor Playtest V1

- **Spec:** [Spec 0162](../specs/0162-editor-playtest.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer approved Spec/Plan 0162 and J1–J4 at `efd2e9b7` on 2026-12-01 in [PR #487](https://github.com/slmao/Atlantis/pull/487#issuecomment-7312389750). S2–S4 authorized after maintainer merge `8cc13338`.
- **Related ADR:** [ADR-0204](../adr/0204-hosted-playtest-view-ownership.md)
- **Design baseline:** `c0fd33f68c20` (merged PR #486)

## Objective

Add a reversible first-person observation mode to the Windows Editor over
one confirmed Apply projection of the currently open hand-authored scene.

## Milestones / Task Breakdown

1. **S1 — Joint review.** Resolve J1–J4, approve Spec and Plan together,
   accept the ADR and have the maintainer merge the design PR.
2. **S2 — Hosted proof.** Introduce the shared lease and drive its minimum
   Editor input path in the real hosted viewport. Demonstrate the native
   capture, look/movement route, release and recovery requirements below.
   Record input and presentation evidence for the candidate. If the real
   interaction cannot be made to pass inside the approved boundary, retain
   that evidence and stop dependent work. Synthetic input alone cannot pass.
3. **S3 — Finish the Editor workflow and shared clients.** Wire Play Start,
   toolbar and Scene menu, editing inhibition and draft/caret handling to
   the same Worker intent. Finish client operations, refusal and unknown
   result handling, and add focused regressions. Complete both Windows
   plays on the textured storefront and the ordinary-client cross-check.
4. **S4 — Final gates and PR.** Reconcile the actual file list with the
   approved Plan, complete applicable checks, preserve original results and
   open the implementation PR with the verification record. Maintainer
   review and merge remain explicit.

## Files / Modules Touched (expected)

| Boundary | Expected files |
| --- | --- |
| Shared control and wire | `src/connection/include/atlantis/connection/runtime_control.h`, `src/remote/src/{codec.h,codec.cpp,remote_client.cpp,remote_server.cpp}`, `src/remote/include/atlantis/remote/{remote_client,remote_server}.h`, `docs/architecture/{remote_protocol,module_boundaries}.md`. |
| Runtime | `src/runtime/include/atlantis/runtime/{runtime_application,runtime_control_host}.h`, `src/runtime/src/{runtime_application,runtime_control_host,frame_capture}.cpp`, `src/runtime/{main.cpp,authoring_host.h,authoring_host.cpp}` limited to composition and the Apply witness. |
| Shared clients | `src/cli/src/{invocation,command_layer}.cpp`, `src/cli/include/atlantis/cli/{invocation,command_layer}.h`, `src/csharp/Atlantis.Gameplay/{Control.cs,ViewportPlaytest.cs}`, `Remote/{Codec.cs,RemoteSession.cs,ViewportPlaytestCodec.cs}`, `src/mcp/Atlantis.Mcp/{IAtlantisSession,ToolSchemas,ToolRegistry,ToolRegistry.Playtest}.cs`. |
| Editor | `src/editor_app/Atlantis.Editor/{MainWindow.cs,MainWindow.Menus.cs,MainWindow.Playtest.cs,MainWindow.SceneSwitch.cs,EditorSession.cs,EditorWorker.Playtest.cs,ViewportWindow.cs}`, `src/editor_app/Atlantis.Editor.Model/PlaytestNavigation.cs` for testable motion and transient input. |
| Tests and evidence | Existing Runtime `runtime_control_tests.cpp`, `child_window_gpu_tests.cpp` and `runtime_smoke_gpu_tests.cpp`. Existing Remote codec and CLI test suites, C# transport conformance and MCP session and tool inventory tests. Editor `Program.cs` and focused `PlaytestTests.cs` in its test project and `docs/images/0162/` for curated Windows evidence. No new test framework. |

## Sequencing & Dependencies

Implement after the reviewed design merges. Reuse existing allocation and
presentation, [same-window Runtime lifecycle](0160-project-workspace-scene-switch.md),
0112 draft protection and the [0161 textured storefront fixture](0161-textured-static-gltf-import.md).
Do not require a new export or hand-patched scene. S2 is a gate for S3–S4. Keep
applicable final-candidate checks even when S2 evidence can be reused.

## Verification Checklist

- [ ] **S2, Windows 100%, real hosted input (R1–R4).** Show the live Game frame
  in the same Editor and Runtime process, including from a paused settled
  projection. Use a physical click, mouse look and W/A/S/D. Esc releases
  without stopping, clears held keys and lets the user explicitly reacquire.
  Verify focus/capture loss with an Alt+Tab while a key is held, then Stop.
  Check capture and held keys on close/disconnect and normal edit picking and
  Gizmo after healthy Stop. Record the first failure if the native gate fails.
- [ ] **Model, transport and Runtime (R1–R4).** Cover input deduplication,
  stable movement and spawn, invalid or replaced explicit camera, pause
  preservation, an unproved/stale Apply, one owner, request/response
  invalidation, unresolved Present, disconnect, and a projection change.
  Cover late Begin/Pose/End or status, idempotent exact End, transport loss
  reconciliation and old host/client behavior across CLI, SDK and MCP.
- [ ] **Windows 100%, storefront workflow (R1–R3).** Use a hand-authored scene
  with the already imported 0161 storefront. Choose a start Camera, set a
  distinct edit camera, select a placed object, and seed undo history with a
  committed/apply-settled edit that is unsaved. Also leave text in an Inspector
  field unsubmitted. Play, walk a route through the storefront and Stop.
  Verify edit camera, selection GUID and highlights, caret/text, revision,
  unsaved state, history and source hash. Adjust the placed object, wait for
  its Apply to settle and Play again. Confirm the same initial camera and the
  new placement with pose and frame evidence. Stop and verify normal editing
  and the original undo semantics still work. Neither play changes the scene
  revision, source bytes or undo/redo depth during the run.
- [ ] **Second client and output isolation (R4).** With deterministic scene
  inputs and a fixed ordinary view, compare ordinary capture matrices and
  observable output before, during and after Play. Check ordinary queries and
  edit overlay/capture behavior, deny a second owner's mutation, and verify
  Game can see objects hidden only in the local edit view. Verify edit
  visibility is restored after Stop. Confirm externally changing the document
  invalidates play and cannot restore a stale draft to the changed context.
- [ ] **Timing and evidence.** For both plays record Play acceptance to first
  successfully presented Game frame and Stop acceptance to edit presentation
  plus restored input, using monotonic Editor timing against the respective
  presentation acknowledgement. State the observation/ack timing boundary
  and record the actual milliseconds, configuration and projection identity.
  Keep a native clip or screenshots for both runs and edit restoration.
  Timings are observations. This plan adds no latency threshold.
- [ ] **Applicable repository gates.** Run affected Runtime, client and
  Editor build/tests, Vulkan Validation Layers and affected image/headless
  checks with the existing inputs. Assess Windows/Android build and packaging
  applicability based on the final shared sources. Run `--gate --applies`
  on the final diff and complete the selected formal protocol, preserving
  raw verdicts and existing baselines.

## Joint Review Decisions

- **J1:** Approve session-only Camera start selection, latest proven Apply as
  admission, and the stated motion model and draft handling.
- **J2:** Accept same-World, hosted presentation-only ownership in ADR-0204
  and the additive shared contract, including ordinary client isolation.
- **J3:** Approve native host capture after click release, Esc to release,
  explicit Stop and recovery on stale or invalidated contexts.
- **J4:** Approve the hardware-first gate and subsequent Windows, client and
  repository verification. One joint approval and maintainer merge authorize
  S2–S4, including routine in-scope fixes and a review-ready implementation PR.
  Failed S2 or an unproved native ownership boundary stops dependent work for
  a recorded human decision.

## Rollback Plan

Revert the implementation and remove its optional command and Editor mode.
There is no scene migration or new persisted file. Retain the existing
Resume/Pause/Step controls, Runtime handoff and editing path.

## Definition of Done

See the [definition of done](../process/definition-of-done.md). A required gate
without evidence remains open. The PR links accepted decisions, candidate
results and reused evidence with provenance.
