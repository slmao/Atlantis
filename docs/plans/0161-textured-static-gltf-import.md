# Plan 0161 — Import and Place a Textured Static glTF

- **Spec:** [Spec 0161](../specs/0161-textured-static-gltf-import.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer approved Spec/Plan 0161 and J1–J4 at `56577d88` on 2026-11-30 in [PR #485](https://github.com/slmao/Atlantis/pull/485#issuecomment-7283829573). S2–S4 authorized after maintainer merge `9c9db7a5`.
- **ADR:** [ADR-0203](../adr/0203-managed-textured-gltf-producers.md) (Accepted)
- **Design baseline:** `4bc32672`

## Objective

Cook one textured opaque storefront through the existing managed import and
publication path. Place it through Add Group to Scene, then verify the saved
instance against a compatible source update and an independent build.

## Milestones

1. **S1 — Joint review.** Decide J1–J4 and ADR-0203 on the design revision.
   Start implementation on latest `main` after maintainer merge.
2. **S2 — Import and frozen producer.** Implement canonical closure
   admission, role-aware material recipes and checked cooking. Thread the
   sealed unit through managed configure, Register/Resume, catalog delta,
   v11 publication/activation and Saved Scenes build verification. Establish
   the old-reader compatibility tests before exposing the workflow.
3. **S3 — Reimport and Editor workflow.** Extend 0139's review and replace
   path to the exact multi-file closure. Reuse the existing shared calls,
   group placement and Tasks. Recognize the bundle entry and explain the
   layout, logical slots and job errors in the existing Assets controls.
4. **S4 — Verify and submit.** Run the checklist on the final candidate.
   Capture Windows evidence and retain applicable gate results in a
   review-ready implementation PR.

## Files and modules touched

| Area | Intended change |
| --- | --- |
| `src/tools/gltf_importer/import_command.{h,cpp}`, `main.cpp`, `material_import.{h,cpp}`, `configure_check/main.cpp` and focused importer tests | Admit the bounded folder mode, validate stable IDs and bindings, emit existing recipes, and enumerate typed output identity for cold configure. Reuse the existing scene importer and tangent generation. |
| `src/asset_system/include/atlantis/asset_system/asset_catalog.h`, `src/asset_system/src/asset_catalog.cpp`, `src/tools/asset_cooker/cook_command.{h,cpp}` and focused catalog/cooker tests | Recognize the typed packed-map role and pass checked preceding texture records through cook-manifest mode. Reuse the managed PNG subset and material serializer. |
| `cmake/AtlantisManagedImports.cmake`, `src/asset_system/CMakeLists.txt` and existing managed configure fixtures | Check the versioned unit, freeze exact companions, record producer dependencies and use the same Saved Scenes identity probe. |
| `src/runtime/asset_rebuild_host.{h,cpp}`, `static_group_projection.h`, `asset_host.cpp` and focused Runtime tests | Stage, verify, publish and activate full bundles. Reuse group projection, review, Confirm, job status and registered-unit recovery. Keep the shared wire shape. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, `MainWindow.ProjectAssets.cs`, `StaticGroupReimportWindow.cs` and affected Editor tests | Explain folder input and slot failures, use the existing import controls and keep Project entry/outputs linked only on checked evidence. Verify Add, restart and Saved Scenes behavior. |
| Existing CLI, native and C# SDK and MCP asset tests, `docs/architecture/remote_protocol.md`, `docs/architecture/module_boundaries.md`, 0161 evidence folder | Demonstrate unchanged client payloads and authoritative producer behavior. Retain a disposable multi-material storefront fixture and capture evidence. |

## Dependencies

Reuse [0086](../specs/0086-new-asset-import.md) admission and publication,
[0130](../specs/0130-static-gltf-group-instantiation.md) group instantiation,
[0139](../specs/0139-static-gltf-reimport.md) identity and review,
[0116](../specs/0116-registered-texture-reimport.md) guarded replacement,
[0098](../specs/0098-metallic-roughness-texture.md) packed-map validation
and [0090](../specs/0090-saved-scene-build-open.md) cold Build/Open.
Use [0131](../specs/0131-bistro-reference-views.md) or an existing
[0147](../specs/0147-scene-view-bookmarks.md) bookmark
to fix camera pose, lens and output size for comparisons.

## Joint review decisions

| Decision | Recommendation |
| --- | --- |
| **J1 — First input** | Approve one trusted folder glTF with existing 0139 stable IDs, one supported geometry buffer, bounded PNGs and opaque PBR. Keep the legacy inbox entry. |
| **J2 — Role and compatibility** | Approve typed per-producer textures, one registration and generation v11. Keep wire and cooked schemas. Material role authority comes from the validated source and cook output. |
| **J3 — Reimport and recovery** | Approve compatible geometry, reorder and additive updates, preserving existing recipes, PNG bytes and placed overrides. Use full closure rechecks, existing Resume and verified rollback or hold. |
| **J4 — Acceptance and authorization** | Approve the Windows checklist and applicable gates. After approval and maintainer merge, authorize S2–S4 once for implementation, in-scope fixes, verification and a review-ready PR. |

## Verification checklist

- [ ] **R1–R2 — Input and recipes.** Use several explicit materials, a
  multi-primitive mesh, an unassigned slot, an untextured factor-only
  material and a PNG shared in the same role. Verify geometry/TRS,
  artifact identities, exact slot dependencies, sampler mapping, sample
  bytes and sRGB/linear flags. Include non-equal G/B and nonunit factors,
  plus a known +Y normal. Use supported sources with an external buffer
  and with an embedded buffer. Exercise absent versus missing slots,
  bad PNGs, mixed roles, unsupported sampler/UV/extension, traversal,
  alias, reparse and budget refusals. A slot failure must reach the client
  with material, slot and reason and leave zero registrations or publications.
- [ ] **R3–R4 — Frozen write and compatibility.** Compare complete input and
  output evidence for Register, Resume and compatible reimport. Mutate a
  companion with the same timestamp between review and Confirm and before
  commit. Check changed existing PNG bytes, removed slots and duplicate
  stable IDs as blocking cases. Cover wrong role/GUID, missing output,
  unrelated delta, definite build/publication failure, corrupt final
  directory and uncertain publication with retained repair hold.
  Exercise verified rollback and
  activation failure without replacing the previous usable generation.
  Read v1–v10 with the current reader and show older-reader refusal of v11
  and the v2 unit. Check that an ordinary glTF and standalone texture
  import retain their existing behavior. Check a Saved Scenes build receipt
  against changed companion inputs using its existing input scan. Use
  unchanged request/receipt shapes from Editor, CLI, native and C# SDKs
  and MCP.
- [ ] **Windows 100% — Multi-material storefront.** Use a disposable
  opaque storefront with a wall, nested window frame and awning and
  different per-primitive materials. Include a material with all three
  maps populated and independently identifiable texels.
  1. Remove one declared PNG. Register in Assets, capture the specific
     material/slot/URI error, restore the PNG and explicitly retry.
     Activate the published generation. Verify the group and its derived
     materials/textures in Assets, then Add Group once. Compare local
     transforms, parents and GUID bindings with the export. Move the root,
     verify one-step Undo/Redo of group insertion and make a distinct
     scene-side material override. Use the existing Save and reopen path.
  2. Record node, mesh, material and texture GUIDs, the three slots and
     factors, the scene pose and the original 960 × 540 PNG from a fixed
     bookmark. Update a visible geometry part and reorder mesh, primitive,
     material, texture and image arrays while retaining stable keys and
     recipes. Cancel a review once, then review and Confirm. Check that the
     running Editor still uses the prior generation before activation.
  3. Explicitly activate the new generation and reopen the same saved
     scene. Verify the geometry update, placement, unchanged bindings and
     the override, including a material that still uses the imported maps.
     Record a same-camera 960 × 540 PNG with matching matrices, lighting,
     exposure and output dimensions. Confirm with both binding evidence and
     a visible geometry change. Run independent Saved Scenes Build/Open
     on the same source and managed inputs and compare the identities and
     view. Preserve native Editor screenshots, capture PNGs and reports.
- [ ] **Applicable gates.** Run affected importer, asset cooker, configure,
  Runtime, Editor and client checks. Run the Windows GPU tests with Vulkan
  Validation Layers, and applicable image/headless checks using the
  existing golden inputs. Verify the affected Android build/package path.
  Evaluate `--gate --applies` against the final diff and run the selected
  formal protocol on the reference machine. Preserve its verdict,
  baselines and original evidence.

## Rollback and completion

Use the ADR's verified job rollback. For code rollback, retain a compatible
reader and toolchain for committed v2 units and v11 generations, or use an
earlier compatible generation. A code revert does not migrate a registered
bundle. Follow the [definition of done](../process/definition-of-done.md).
