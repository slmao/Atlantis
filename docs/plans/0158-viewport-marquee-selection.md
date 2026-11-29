# Plan 0158 — Viewport Marquee Selection V1

- **Spec:** [Spec 0158](../specs/0158-viewport-marquee-selection.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** [recorded joint approval of 83add59e](https://github.com/slmao/Atlantis/pull/479#issuecomment-7258049513) accepts J1–J4 and ADR-0200. Maintainer merge `cca710f8` authorizes S2–S4.

## Objective

Make a Windows rectangle gesture replace the current selection with the agreed set of live mesh nodes. Verify the gesture, the shared reads, and one subsequent group move/Undo in Bistro.

## Milestones and dependencies

1. **S1 — Joint review.** Decide J1–J4 and merge the approved design.
2. **S2 — Native input and preview checkpoint.** Wire the local one-shot input state and private preview on the existing forwarded input path. Verify on Windows 100% that the embedded Runtime still receives native drag and release, the Editor shows the clipped rectangle, ordinary release is distinguished from earlier capture loss, and cancellation leaves ordinary picking/navigation/Gizmo usable. Keep the checkpoint result. If this needs a new Runtime input route, child ownership or a dependency, return that decision to review before dependent work.
3. **S3 — Shared query and selection.** Implement the bounded Runtime/Remote read and shared clients. Validate the Editor intent through reply consumption, then publish the existing ordered selection and overlay. Exercise geometry, stamps, identity, compatibility and gesture conflicts.
4. **S4 — Verify and deliver.** Execute both native Bistro profiles and applicable gates on the final candidate. Capture and report evidence and open a reviewable implementation PR for maintainer merge.

## Files and modules expected

| Area | Scope |
| --- | --- |
| `src/connection/include/atlantis/connection/runtime_control.h` and adjacent Connection value/codec sources, `src/remote/{include,src}`, `src/cli/src/invocation.cpp`, `src/cli/src/command_layer.cpp`, `src/csharp/Atlantis.Gameplay`, `src/mcp/Atlantis.Mcp` and their existing contract tests | New typed read, admission and status capability. Expose the same shape in CLI and MCP. Record actual wire behavior in `docs/architecture/remote_protocol.md`. |
| `src/runtime/{src,include/atlantis/runtime}` control host, application and scene-picking files, `tests/runtime` | Read current camera, physical extent and policy at the shared control boundary. Calculate bounded CPU center matches for live baked instances and test the scope, capacity and clipping. |
| `src/editor_app/Atlantis.Editor/{MainWindow.cs,MainWindow.Menus.cs,MainWindow.Marquee.cs,EditorVisuals.cs,ViewportWindow.cs,ViewportMarqueePreview.cs,EditorSession.cs}`, `src/editor_app/Atlantis.Editor.Model/ViewportMarquee.cs` | Private viewport command, preview and gesture settlement. Reuse existing Worker ownership, visibility, selection and scroll/overlay paths. |
| `src/editor_app/tests/Atlantis.Editor.Tests` | Register focused model and native checks, including GUI and shared Worker races. Use disposable scene/asset inputs, with no tracked Bistro input edits. |
| Spec/Plan 0158, ADR-0200, Spec registry and `docs/images/0158-viewport-marquee-selection/` | Approval, navigation and native verification evidence. |

## Joint decisions

| Decision | Recommendation |
| --- | --- |
| J1 — Geometry | Use projected mesh centers, inclusive physical rectangle edges and through-selection. Respect hidden, isolation and pick-lock membership. Keep the 64-node selection limit and the bounded host scan. |
| J2 — Gesture and preview | Use one-shot Box Select with explicit precedence over left-button picking and Gizmo hits while armed. Show a private input-transparent preview over the child. Approve the S2 native checkpoint. |
| J3 — Shared read and settlement | Accept ADR-0200. Use existing hosted visibility ownership and stamps, verified camera/extent and known document instances. Valid empty clears selection. Refused or expired work retains selection and drafts and requires a new gesture. |
| J4 — Verification and authorization | Approve both Windows 100% profiles and applicable build, compatibility, Vulkan, image and performance gates. One approval and maintainer merge authorize S2–S4, scope fixes, verification and a reviewable PR. |

## Verification checklist

- [x] **Geometry and shared clients (R1, R3).** Deterministic CPU fixtures cover center inside with mesh partly outside, visible edge with center outside, fully occluded candidate, boundary/near/far/behind-camera, invalid or missing geometry, and deterministic order. Verify hidden/subtree, isolation and pick locks, original live handle, empty reply, limits and whole-request refusal. Exercise all shared clients, old client/new host and new client/old host, owner/non-owner, unpresented policy and changed stamp, camera or extent. Retain ordinary unfiltered point queries and captures.
- [x] **Input and expiry (R2, R3).** Use a real Windows embedded surface for physical up/down/move and visible preview. Verify short gestures, Esc, out-of-bounds release, capture lost, reflow, destruction, wheel/right-button conflict and normal release followed by capture-loss. Before/after compare the selection, draft and camera and check no hidden query or edit. Verify expired Worker replies after selection, document, projection, visibility or camera changes, and guard same-GUID replacement before publishing.
- [x] **Bistro at Windows 100% (R1–R3).** On a disposable editable terrace fixture, use the same 0131 Terrace pose, lens and aspect in **1400 × 860** and **1060 × 700** logical client sizes. Pre-record the table and individually addressable chair GUIDs and projected center positions. Use a corresponding physical rectangle per size. Include selected centers, at least one clipped mesh whose center qualifies, and an excluded neighbor with an edge in the box. Arrange at least one hidden and one locked mesh center inside the box and independently verify the reduced set. Cover isolation and an occluded match in deterministic fixtures. Keep native PNGs of the preview and settled selection at both sizes, with the selection count, expected GUIDs, Hierarchy, common Inspector and existing outline. Test cancellation against a known preselection.
- [x] **Group movement and gates (R3).** Drag the selected furniture once with the existing group Gizmo. Compare before, after and Undo transform values for every selected node, and verify one history entry and one Undo restore the whole set. Check excluded nodes and camera state as controls. Build affected Windows targets and shared clients, run focused suites plus applicable native/Vulkan/headless/image gates, and evaluate the final diff with the formal performance applicability and run protocol. Reuse evidence only with unchanged relevant inputs. Preserve residual proof gaps and raw verdicts in the PR.

## Execution evidence

- **S2 passed.** Windows 100% native drag, visible input-transparent preview,
  ordinary release, Escape cancellation and resumed point pick, Gizmo
  and orbit. [Original evidence](../images/0158-viewport-marquee-selection/).
- Windows 100% standard and compact saved Bistro traces show one table and two
  chairs selected, hidden and locked centers excluded, Esc preservation, and an
  exact restore of all three local positions by one Undo after one native group
  drag. [Both sets of native PNGs and readbacks](../images/0158-viewport-marquee-selection/).
- Runtime CPU and Vulkan, image, native Remote, SDK, MCP, Editor and Android
  build/package checks passed. The image suite skipped its provenance
  diagnostic. The live hosted query refused the 65th match and stale camera,
  extent and policy observations. The native gesture suite covered Escape,
  short and out-of-bounds releases, wheel and right-button conflicts, actual
  capture loss and reflow. A queued Worker result expired after a newer
  selection intent.
- The final-link CLI suites passed. The focused Runtime fixture passed with
  exactly 32,768 baked entries and refused 32,769 before scanning. It also
  checked isolation, unpresented policy, and ignored a retired baked handle
  after its ECS slot was replaced. The live Worker rejected a queued result
  after observing a same-GUID replacement.
- The formal Bistro gate passed on production commit `6594441b`.
  `cpu_active_ms` was 2.1155 ms against 2.0407 ms (+3.67%).
  [Original verdict](../images/0158-viewport-marquee-selection/bistro-gate-verdict.json).
  The later commits add tests and evidence only.
- The maintainer [approved adding `src/cli/src/command_layer.cpp`](https://github.com/slmao/Atlantis/pull/480#issuecomment-7258691127)
  for dispatch and return of the approved shared rectangle read. The
  original joint approval remains recorded above.

## Rollback and completion

Revert the managed tool, private preview and additive shared read together. There is no persisted state migration. Include the native comparisons, verification outcomes and gate verdicts with the implementation PR. Follow the [Definition of Done](../process/definition-of-done.md) for maintainer review and merge.
