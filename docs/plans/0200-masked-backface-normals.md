# Plan 0200 — Masked backface normals

- **Spec:** [Spec 0200](../specs/0200-masked-backface-normals.md)
- **ADR:** [ADR 0241](../adr/0241-masked-backface-normals.md)
- **Status:** Draft
- **Author:** Codex
- **Joint Human Review:** Pending for Spec 0200 and Plan 0200. ADR 0241 proposed.

## Objective

Verify explicit mirroring on the same foliage triangles with both rendering
paths. Keep alpha sampling and the existing Bistro catalogs untouched.

## Milestones / Task Breakdown

1. **Freeze controls.** Identify the approved base, device, shaders,
   camera matrices, jitter, exposure and history sequence. Reproduce the
   Windows 1920 × 1080 exterior shots with the existing Unity DX11 NoDOF
   references. Re-establish the correspondence masks on this build before
   enabling the change. Capture default fixtures and the unchanged catalog.
2. **Asset round trip.** Implement the ADR formats, reflected field and
   catalog pairing. Check decode, cook, load and rejection cases before GPU
   integration. Keep legacy serializers and dependency lists stable.
3. **Transport and shading.** Pass the bit through realization, copies and
   standard PBR draws. Verify layout and facing on a two-sided card with
   an asymmetric normal texture. Exercise direct and IBL Forward, Deferred
   and forced fallback. Preserve existing draw sorting and bind elision.
4. **Scene trial.** In a separate local catalog, apply the new source form
   after import to copies of the four verified normal-mapped Mask materials
   (Bux hedges, leaves, ivy leaf A, Paris flowers). Validate the export
   manifest, texture bindings and observed face mode for each. Keep GUIDs
   and all other fields. Rebuild the isolated catalog, reload, capture both
   states, then restore the untouched catalog. Record reproducible override
   steps and hashes outside generated import output.
5. **Candidate verification.** Run the remaining checks below on the final
   revision and give reviewers frame crops, errors, regressions, limitations
   and the performance verdict. An unmet criterion blocks acceptance.

## Files / Modules Touched (expected)

- Asset System public headers and sources for `material_types`,
  `material_source`, `material_artifact`, `material_metadata`,
  `cook_material`, `load_material` and `asset_system_schema`.
  Update the MaterialAssetData descriptor per
  [Spec 0048](../specs/0048-schema-reflection-foundation.md).
- `src/tools/asset_cooker/cook_command.cpp`, Runtime
  `src/scene_load.cpp`, `src/material_realization.cpp` and material copies
  in `src/frame_capture.cpp` under `src/runtime/`.
- Renderer `include/atlantis/renderer/material.h`, `src/material.cpp`,
  `src/pbr_push_constants.h`, `src/renderer.cpp`, `src/deferred_frame.cpp`
  under `src/renderer/`. Shaders in `pbr_direct_lit_normal_map`,
  `pbr_ibl_normal_map` and `deferred_opaque_probe/write.slang`.
- Extend existing material/schema, cooker, material realization, push layout,
  shader and image tests under `tests/{asset_system,tools,runtime,renderer,shader_system,image_regression}`.
  Use existing test targets and fixtures. Record compact verification under
  `docs/images/0200/` and in the implementation PR. Keep capture files,
  scene copies and local override helpers outside version control.

## Sequencing & Dependencies

Start after ADR acceptance, explicit joint implementation authorization and
merge of the design. Keep the approved base and candidate paired. Recheck
inputs and affected tests if integration changes. Use existing tools and
pipelines only. No glTF importer, build-system or policy change.

## Verification Checklist

- [ ] **R1** Round-trip eligible v14 text, v13 metadata and exact v13 bytes.
  Reject wrong kind, mode, absent normal, unsupported maps, duplicates,
  invalid tokens, malformed lengths, invalid flags and crossed source,
  sidecar, artifact or catalog versions. Compare old positive and negative
  fixtures, emitted GUIDs, catalog dependencies and schema snapshots.
- [ ] **R2** Exercise cook-to-scene loading, the renderer accessor, draw
  constants and independent capture. Check reloaded enabled and disabled
  states with matched history. Check the actual route in RenderDoc,
  including fallback and the Deferred probe. Check existing diagnostic
  refusal for Mask.
- [ ] **R3–R4** Verify byte offsets and size, zero default and class
  retention. Render planar front/back controls under ordinary and reflected
  transforms and both tangent signs. Compare decoded normals to an
  independent TBN oracle within 0.25° for well-conditioned fixture samples.
  Check unchanged channels and front normals exactly. Check depth and
  shadow maps, cutout boundaries, old material images and disabled restoration
  pixel for pixel. Include non-target Mask, Opaque and Blend controls.
- [ ] **R5** Match draw pairs by object, indices, positions, UVs and captured
  projected triangles. Use fixed samples with unique depth support and
  confirmed facing on both sides. Exclude ambiguous edges and layer swaps
  before measuring. Report counts and excluded populations, mean angles
  before and after, final mean absolute channel errors on the masks and
  full frames, and coverage XOR. Include the 02 hedge and 01/03 controls.
  Evaluate each shot separately. Review stills and a short camera move.
  Do not use the offline UV or mip correction to reach the target.
- [ ] **R6** Run focused builds and tests during development, then Windows
  build, applicable CTest, shader compilation, SPIR-V validation, variant
  and boundary checks, headless image regression and windowed Vulkan
  validation. Exercise the Android build and applicable device checks.
  Compare pass, draw, variant and allocation counts. Run the existing
  [performance protocol](../process/performance-contract.md) and report
  applicability and verdict without changing baselines or policy. Report
  unavailable checks explicitly. Obtain required human image review.

## Rollback Plan

Select the original material copies and recook with the original catalog
before reverting code. New artifacts are incompatible with old readers.
If necessary revert the implementation as a unit and verify the original
fixtures, catalogs and disabled output. Preserve failed trials for review.

## Definition of Done

All applicable checks above and the
[Definition of Done](../process/definition-of-done.md) are met. The
implementation PR cites the joint authorization, any deviations, evidence
and human review. Human merge only.

## Android follow-up for PR 575

The maintainer deferred Android acceptance on 2026-12-17. Review the
[R6 revision](../specs/0200-masked-backface-normals.md#r6-revision-for-pr-575)
with [PR #575](https://github.com/slmao/Atlantis/pull/575). For this PR
only, the following checks move past merge. They remain open until verified.

- [ ] Once the shared build warnings are resolved, rerun the strict Android
  arm64-v8a API 29 Debug build with NDK r29 and the repository warning policy.
  Compare with the [original diagnostics](../images/0200/README.md#final-verification).
- [ ] Run the applicable device checks on the supported Android rendering
  path, including front and back shading, disabled restoration and Vulkan
  validation. Record the revision, device, build configuration and outcomes
  in the follow-up review linked to #575.

The remaining verification checklist and human image review still apply
to #575. This revision changes no rendering or architectural decision.
