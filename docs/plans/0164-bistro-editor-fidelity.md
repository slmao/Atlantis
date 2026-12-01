# Plan 0164 — Bistro visual fidelity in the Windows Editor

- **Spec:** [Spec 0164](../specs/0164-bistro-editor-fidelity.md)
- **Status:** Draft
- **Author:** Codex
- **Joint Human Review:** Pending for Spec and Plan 0164
- **Planning baseline:** `4c134e6e` on main

## Work packages and dependencies

| Order | Work and owner | Reviewable output |
| --- | --- | --- |
| 1. Establish the project and baseline | Content + Editor. Fetch/verify the pinned inputs. Launch the product Editor with the built-in Bistro and record its startup appearance. Prepare a hand-authored working copy with the imported meshes/materials and original world coordinates as in 0131. Use the supported Saved Scenes Build/Open flow. Verify dependency resolution and the actual environment in the copy. | A second checkout can reconstruct/open the working scene and repeat one small edit, Apply, Save and reopen. Document the exact setup. A built-in imported document refuses Save As. If preparing or distributing a usable working copy is the blocker, describe the failing step for a focused Editor/content follow-up. |
| 2. Align the cameras and measure the starting point | Content. Start from Street Corner and Storefront Terrace. Match the three landmarks for each reference with navigation and lens, save custom bookmarks where framing differs, and record the camera values. Scout the room and night corner in the same asset. | Four reference/baseline pairs at settled poses, or a named missing asset/view with a recovery task. Initial per-shot scores and the largest deductions. Keep the built-in presets usable. |
| 3. Deliver the daytime street corner | Lighting + content. Establish sun direction from curb and lamp shadows. Compare environment choices on paving and painted trim, then set exposure against the lit street and shaded frontage. Tune fog, emissive and bloom after the light balance. | Reopenable first scene, before/after and score for Exterior 1. Record one change at a time where lighting vs. material is ambiguous. Crossing between no IBL and IBL uses Save and Build/Open. |
| 4. Resolve the terrace in the same daylight | Materials + content. Use the terrace bookmark to review canopy fabric, wood, frame paint and view through the glazing. Check base color vs. lighting, directional shadow contribution, normals/roughness and pane opacity on eligible bindings. Revisit the street after each shared fix. | Both daylight shots scored from the same saved lighting and assets. Tag localized deductions against a named binding or light. |
| 5a. Resolve the night corner | Lighting + materials, after camera setup. Tune the existing moon/lamps, string emitters, distance fog and bloom. At the scooter and road compare normal, roughness and environment response with the ArtStation night close-ups. | Night scene or reproducible saved appearance, plus the ORCA night pair. An editor navigation pass shows whether highlights or thin lights break up in motion. |
| 5b. Resolve the dining room | Content + lighting, after interior coverage is known. Check bar, shelves, tables, bottles and glazing against Interior 1. Establish practical lights and readable dark wood before tuning glass and metal. Identify any genuinely absent source objects before proposing an import change. | Reopenable interior view, ORCA pair and score. Missing source coverage has a named acquisition/conversion decision. |
| 6. Close verified capability gaps | Editor or engine owner, as soon as a shot is blocked. Specify the failing user action or minimal rendering case, expected behavior and affected paths. Fix an in-scope ordinary bug under the applicable design. Route new capability through its own design review and rerun the originating shot. | One independently reviewable change per evidenced gap, with focused verification and the points recovered. Other unblocked views can proceed. |
| 7. Verify the handoff | Content + reviewer, after all four views are available. Open the project from its documented inputs, revisit each camera, capture ordinary shading, apply the rubric and check save/reopen. | Project sources or reproducible assembly, camera/appearance settings, four comparison pairs and reviewed scorecards. Record the remaining visible differences. |

Tasks 3 and 4 are one daylight iteration. Tasks 5a and 5b can proceed independently once their views and inputs exist. Task 6 can interrupt any slice that needs it. The first delivery to review is the daylight street corner, before investing in the three other finishes.

## What could justify a feature task

| Symptom | First check in the existing workflow | Evidence that opens a follow-up |
| --- | --- | --- |
| Saving or handing off a full Bistro workspace is impractical | Replay the 0131 working-copy route, verify generated catalog bindings and fresh Saved Scenes Build/Open. Record bookmark values separately because their store is user- and source-scoped. | A second workspace cannot reconstruct the editable scene from the documented inputs, or an essential authoring operation has no supported path. |
| Black canopy, flat road or windows that look opaque | Hold camera and exposure. Inspect the shadow pair, environment selection, material binding and applicable opacity/normal/roughness views. Transmission is currently approximated by alpha blending. | A specific surface still misses a reference cue after correcting content. Attach the paired captures and separate source-data loss from a shading limitation. |
| Hot lamps, glittering cobbles or disappearing wires | Inspect emissive levels, roughness, texture mips and coverage at the settled pose and on a short camera move. | A repeatable visible instability at the review extent survives material/lighting changes. It can then be evaluated against candidate fixes. |
| Bar or bottle shelf absent | Compare source node, imported item, resolved binding and the object visible from the room bookmark. | Identify the first point of loss. Only a confirmed source omission triggers evaluation of the ORCA interior variant. |

## File and module scope

The proposal adds the two 0164 documents and one [registry row](../specs/README.md). For execution, use the existing [fetch and provenance path](../../tools/content/bistro_source.provenance.txt), the [Bistro assembly](../../assets/bistro/bistro_overlay.scene.txt), hand-authored scene slots under `assets/scenes/saved/`, and the existing Editor. Deliver scene-specific authored inputs and reproduction instructions with the content PR. Preserve the built-in Bistro as the original comparison case. Keep fetched source assets and third-party gallery art outside Git. A change requiring a permanent new packaging route, or changes to Editor, importer, Runtime, Renderer or RenderGraph behavior, is scoped in its own follow-up.

The existing tools cover [reference views](../specs/0131-bistro-reference-views.md), [paired terrace tuning](../specs/0137-bistro-light-exposure-tuning.md), [look presets](../specs/0145-render-look-presets.md), [bookmarks](../specs/0147-scene-view-bookmarks.md), [directional shadow diagnosis](../specs/0149-directional-shadow-diagnostics.md), [scene environments](../specs/0150-scene-environment.md), [normal and roughness](../specs/0151-normal-roughness-diagnostics.md), [glass](../specs/0152-glass-material-diagnostics.md) and [metal response](../specs/0153-metal-environment-diagnostics.md).

## Verification

- [ ] **R1/R2** — Identify all primary stills. Show landmarks, full side-by-side frames, both asset credits, the active saved appearance and the source/build revision. Use ordinary settled Runtime frames with default visibility. Repeat the same pose after navigating away.
- [ ] **R2** — Complete the five weighted ratings and deductions for each of four views. Record the human review and outcome. An incomplete or below-threshold view leaves the milestone open.
- [ ] **R3** — A reviewer can reconstruct the scene from the pinned content and supplied authored inputs, launch it in the product Editor, navigate, make a visible edit, Apply, Save, reopen and recover the intended views.
- [ ] **R4** — Link each required fix to its shot and verify affected views again. Apply the repository's [testing strategy](../process/testing-strategy.md) and [performance contract](../process/performance-contract.md) to the actual candidate. Rendered-output changes take image regression, human golden review where applicable and clean Vulkan validation. Run the selected performance gate on its prescribed protocol. Reference art scores and performance verdicts have separate meanings.

## Rollback and completion

The authored appearances live in milestone project content. Reverting that content restores the previous delivery. Feature PRs own their own rollback and verification. Completion follows the [Definition of Done](../process/definition-of-done.md) and the four reviewed scores in Spec 0164.
