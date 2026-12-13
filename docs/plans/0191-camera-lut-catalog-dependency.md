# Plan 0191 — Camera LUT dependencies in cooked catalogs

- **Spec:** [Spec 0191](../specs/0191-camera-lut-catalog-dependency.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** On 2026-12-13 the maintainer confirmed joint approval
  of Spec 0191 and Plan 0191, acceptance of [ADR 0232](../adr/0232-camera-lut-catalog-dependency.md)
  and authorization to implement, verify and submit the implementation PR
  after [design PR #550](https://github.com/slmao/Atlantis/pull/550) merged.

## Objective

Repair catalog assembly for camera-bound LUTs and prove that an independently
packaged scene can start with the authored look.

## Milestones / Task Breakdown

1. Reproduce the refusal using a minimal cooked camera and a registered
   33³ table. Keep the existing ordinary scene texture rejection test.
   Add positive and negative assembly cases with genuine cooked inputs.
2. Apply the record filter and ownership checks in ADR 0232. Preserve
   existing validation and error subjects. Review the extra reads and
   lifetime of temporary data.
3. Exercise the cooker's regular scene, texture, assembly and closure
   commands in a temporary directory. Inspect the resulting catalogs
   through the existing reader. No Bistro content is needed for this test.
4. Verify the two local Bistro controls against the corrected build.
   Update the as-built description and record results in the implementation PR.

## Files / Modules Touched (expected)

| Scope | Files |
|---|---|
| Assembly and its contract comment | `src/asset_system/src/asset_catalog.cpp`, `src/asset_system/include/atlantis/asset_system/asset_catalog.h` |
| Portable checks | `tests/asset_system/asset_catalog_tests.cpp` |
| Real producer and packaging coverage | `tests/tools/asset_cooker/assemble_catalog_command_tests.cpp`, existing fixture helper `tests/tools/asset_cooker/test_cooked_build.h` if needed |
| As-built rule and status | `docs/architecture/module_boundaries.md`, `docs/specs/README.md` |

No changes to the producer, runtime, renderer, file formats, build graph
or committed content are planned.

## Sequencing & Dependencies

Start implementation after joint sign-off, ADR acceptance and the design
PR merge. Use the existing Asset System decoders and the normal build's
asset cooker. Keep real Bistro fixtures and captured frames local.

## Verification Checklist

- [ ] **R1, R2.** Run the focused Asset System and asset cooker tests.
  Cover all three emitted schema pairs, a non-active camera, a zero-strength
  reference, shared and distinct LUTs, and an absent reference. Verify
  mixed-feature scenes with depth of field and shadow coverage.
- [ ] **R2, R3.** Retain ordinary texture rejection. Exercise a genuine
  LUT with the wrong camera GUID, an unsupported schema pair, a mislabeled
  ordinary texture and corrupt payloads. Check the refusal and both GUIDs.
  Verify existing dangling dependency, sidecar, identity and path errors.
- [ ] **R4, R5.** Run the complete Asset System and asset cooker suites.
  Verify deterministic full and closure catalogs, deduplication, lookup
  and exclusion of unrelated textures. Compare output for an unchanged
  scene with the base build. Review the single-load bounds and verify the
  ordinary metadata-only fixtures still work without reading artifacts.
- [ ] **R1, R4.** On Windows, cook and assemble the P3.3 exterior and
  interior controls directly. Cold-start each from its packaged catalog
  without an authoring Apply. Check the selected LUT and compare fixed,
  TAA-off output with the corresponding Apply path on the same build.
  Save and reopen, then verify strength zero restores the no-LUT output.
  Record the build, inputs and any differences.
- [ ] **Regression checks.** Build affected targets and run applicable
  headless/image checks and clean Vulkan Validation Layers for the runtime
  exercises. No golden changes are intended. Check performance applicability
  against the final diff and follow the
  [performance contract](../process/performance-contract.md) if selected.
  Check documentation links and whitespace.

## Rollback Plan

Revert the implementation and its tests together. Reassemble affected
catalogs from the previous no-reference startup scenes and use authoring
Apply for the look. No asset migration is needed.

## Definition of Done

Follow the [Definition of Done](../process/definition-of-done.md). Include
the cold-start and closure evidence in the implementation PR.
