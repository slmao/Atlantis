# Plan 0152 — Glass Material Diagnostics V1

- **Spec:** [Spec 0152](../specs/0152-glass-material-diagnostics.md)
- **Related ADR:** [ADR-0198](../adr/0198-shared-glass-opacity-diagnostic.md) (Accepted)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** [Maintainer joint approval of 9b80a229](https://github.com/slmao/Atlantis/pull/467#issuecomment-7239230496) on 2026-11-28 approves J1–J4, ADR-0198 and authorizes S2–S4 after maintainer merge `c366ac5a`.

## Objective

Verify the foreground glass binding, measure its realized Blend Alpha,
and compare it against ordinary shading at one saved view.

## Milestones

1. **S1 — Joint review.** Resolve J1–J4 and ADR-0198. Start implementation
   after joint approval and maintainer merge of the design.
2. **S2 — Shared guarded pick and capture.** Add one optional capability and
   two exact operations. Reuse the 0138 traversal and 0147 capture basis.
   Tie the pair to a fresh foreground proof. Implement the capture-only
   Alpha draw and verify it with analytic fixtures.
3. **S3 — Editor.** Add Locate Glass and its comparison beside existing
   diagnostic actions. Reuse bookmark, viewport stamp and stale reply
   guards, image layout, and focus/draft handling. Present the slot and
   scalar provenance and refusal reasons.
4. **S4 — Verification and PR.** Collect Windows 100% and shared-client
   evidence, run applicable gates and submit a reviewable implementation
   PR. Retain raw PNGs and frame/report evidence. Final merge is human.

## Expected files and module scope

| Files and modules | Work |
| --- | --- |
| `src/connection/include/atlantis/connection/runtime_control.h`, `src/remote/`, `src/cli/`, `src/csharp/`, `src/mcp/`, `docs/architecture/remote_protocol.md` | Additive value types, capability, strict codec and client bindings. |
| `src/runtime/main.cpp`, `src/runtime/src/{scene_picking,runtime_application,runtime_control_host,frame_capture}.cpp` and matching headers | Reuse the geometric proof and capture frame basis, resolve/render the pair, enforce admission and retire owned resources. |
| `src/renderer/{include,src}/`, capture-only Slang and shader/build registration | RenderGraph pass with private targets. Reuse production base-color sampling and raster state. Shared shader edits are limited to equivalent input expression reuse. |
| `src/editor_app/Atlantis.Editor/{MainWindow,EditorSession,MaterialDiagnosticWindow,ViewBookmarkWindow}.cs`, existing Editor Model and tests | Explicit glass location, physical-pixel mapping, comparison, refusal and stale reply handling. |
| Existing Runtime, Renderer, shader/image, Remote, CLI, SDK and MCP test suites and test registration | Analytic and privacy fixtures, bad request and lifecycle cases. |

S2 depends on merged 0138, 0147 and 0148 capture and binding services.
S3 uses the settled S2 surface. Build the analytic scene fixture and
client conformance cases alongside S2, before Windows verification.

## Joint review decisions

| Item | Recommendation |
| --- | --- |
| **J1 — Target** | One unique front geometric Blend slot of the `PbrDirectLit` family at a settled bookmark. Keep blockers and ties conservative. Preserve opaque Locate Material and reject unresolved targets. |
| **J2 — Display** | Full ordinary image beside target-only linear Blend Alpha with distinct coverage. Show actual binding, texture and factor. Restrict visual attribution to the blend weight. |
| **J3 — Contract** | Accept ADR-0198's additive shared calls, pick and capture correlation, and RenderGraph isolation. Preserve all existing diagnostic endpoints and output shapes. |
| **J4 — Acceptance and authorization** | Approve the Windows 100% fixture and Bistro checks, existing client and GPU isolation evidence and applicable gates below. One joint decision may authorize S2–S4, in-scope fixes, verification and a reviewable PR after maintainer merge. |

## Verification checklist

- [ ] **R1/R2 — Numeric fixture on Windows 100% and affected image tests.**
  Use a fixed 960 × 540 bookmark with a front-facing Blend pane and a
  distinct opaque backdrop that remains visible through it. Use known
  constant texel patches at the actual sampled mip, with at least 32
  interior covered pixels per patch. For A bytes 0, 64, 128 and 255 at
  factor 0.5, expect 0, 32, 64 and 128 within one UNORM byte and PNG A=255
  on covered pixels. At constant A=128 vary only the factor from 0.5 to
  1.0 and expect 64 then 128. Verify the no-texture importer fallback
  samples A=1 and omitted factor gives 255. Prove that covered zero and
  uncovered pixels differ in PNG Alpha. At fixed pane and viewpoint
  change only the backdrop and confirm normal pixels behind the pane can
  change while the diagnostic is pixel-identical. Check DirectLit/IBL
  variants with focused tests.
- [ ] **R1 — Refusals.** In the same fixture prove the uniquely nearer
  pane is selected ahead of the rear object. Test a nearer opaque occluder,
  a cutout front blocker, two nearly coincident Renderables sharing a GUID
  for the material, a click outside the framing, and a target failing
  isolated coverage at the chosen pixel. Check late pick and capture
  responses after the Worker observes a new document, target, generation,
  bookmark or viewport stamp. A refusal preserves current selection and
  draft, never falls through to a different slot and produces no accepted
  pair. Cover topology budget and unavailable cooked data.
- [ ] **R1/R2 — Bistro storefront on Windows 100%.** Use a disposable
  editable Bistro copy. Start with the exterior pane candidate
  `Paris_Building_01_Bottom / Merged / subset_7` from the pinned source
  (mesh 160, material 54, `LMBR_000006e_Glass_Exterior`). The existing
  import artifact maps it to Blend with white base-color fallback and
  factor about 0.10. Confirm an exterior sightline to a pane with an actual
  unique pick, and read the current realized GUIDs and factor. If this
  candidate is occluded or ambiguous, record that refusal and use a
  verified pane without changing the fixture's materials or hiding blockers.
  Keep a 960 × 540 bookmark, native comparison screenshot, both PNGs and
  frame/slot evidence including the physical click and sample patch.
  Predict the bytes from the proved binding (about 26 for the candidate)
  before inspection. Navigate away and return to verify exact output
  dimensions, matrices within 0.0001 per element and identical diagnostic
  pixels for the same settled projection. Describe what the blend weight
  explains at the pane and what would require reflection or sorting
  evidence. Coverage of refraction is limited to identifying that this
  renderer's glass mapping has no refraction term.
- [ ] **R3 — Compatibility, isolation and failure.** Exercise both new
  calls via CLI, native and C# SDKs and the exact MCP tools. Check strict
  shapes, miscorrelated camera/pixel/path/roles, old hosts and unchanged old
  operations. Compare a second client's ordinary captures at stable inputs
  before and after the pair. Verify source, revision, camera, viewport,
  history and Apply remain unchanged. Test output conflict, failed
  recording/wait, capture contention and retirement after GPU completion
  as covered by ADR-0192. Report an unknown outcome and check-before-retry
  guidance if a sent receipt is lost.
- [ ] **R3 — Gates.** Run affected native and managed build/tests, Vulkan
  validation, existing headless image and applicable PBR/Bistro goldens.
  Run Android build/packaging when shared native or shader inputs affect it.
  Determine performance applicability from the committed candidate and run
  the existing protocol when selected, preserving the original result.
  Cite relevant input equivalence for any reused evidence.

## Definition of done

Human joint approval and maintainer merge precede S2. The implementation
PR links the final candidate, complete applicable results, actual Windows
artifacts and any equivalent reused evidence. Required failures and
unresolved acceptance gaps remain visible for maintainer review.

## Rollback

Revert the additive capability, diagnostic commands and Editor actions as
one feature. Older clients retain existing operations. No material or
scene migration is required.
