# Spec 0191 — Camera LUT dependencies in cooked catalogs

- **Status:** Approved
- **Author:** Codex, at the maintainer's request
- **Created:** 2026-12-13
- **Related Plan:** [Plan 0191](../plans/0191-camera-lut-catalog-dependency.md)
- **Approval:** 2026-12-13, [joint review](../plans/0191-camera-lut-catalog-dependency.md)
- **Related ADR:** [ADR 0232](../adr/0232-camera-lut-catalog-dependency.md)

## Summary

Allow a cooked scene to retain its camera look-up table (LUT) in the build
catalog and in the scene's packaging closure. Keep the existing rejection
of ordinary texture dependencies on scenes.

## Motivation / Problem Statement

[Spec 0172](0172-camera-3d-look-lut.md) makes the camera the owner of an
optional texture reference. The [cooker](../../src/tools/asset_cooker/cook_command.cpp)
validates its registered `.cube` source and emits the GUID as a direct scene
dependency. The [assembler](../../src/asset_system/src/asset_catalog.cpp)
then rejects the pair with `DependencyTypeMismatch` under the older type
rule in [Spec 0047 R9](0047-stable-identity-asset-catalog.md).

In Bistro Unity P3.3, the same table works through an authoring Apply.
A packaged scene needs to load it at startup without that extra operation.
The camera can keep a reference while its strength is zero or while a
different camera is active.

## Goals

- Let existing, correctly cooked camera LUTs survive assembly and packaging.
- Distinguish an authored LUT reference from an unrelated texture edge.

## Non-Goals

No changes to rendering, LUT authoring, camera settings, asset formats,
dependency emission, CLI syntax or the runtime fallback policy.

## Requirements

### Functional

- **R1 — Ownership.** Admit a listed Scene → Texture dependency only when
  the cooked scene contains the exact target GUID in a camera's
  `lookLutAsset` and the target satisfies R2. Inspect all cameras regardless
  of strength or active selection. A settings group with no asset grants
  no permission. Support the existing emitted scene artifact/source schema
  pairs 16/19 (LUT), 17/20 (depth of field) and 18/21 (shadow coverage).
  The latter two can also describe scenes with no LUT.
- **R2 — Target.** Require the same GUID, root and path as a registered
  standalone `.cube` texture, with no derived sub-key, the existing LUT
  texture artifact schema 4 and no texture source schema. Require the
  existing CPU loaders to accept the scene and texture with their sidecars.
  Check agreement with the scene record's schema and the texture's
  `LookLutRgba16Float` layout. A filename or schema tag alone is insufficient.
- **R3 — Failures.** Refuse an ineligible edge with
  `DependencyTypeMismatch` and the existing owner and target GUIDs. Preserve
  `DanglingDependency` for a listed GUID with no record and the existing
  diagnostics for identity, path, declaration and sidecar validation.
  No partial catalog or closure may be returned on failure.
- **R4 — Compatibility.** Preserve all other dependency rules, including
  scene environment and material texture dependencies. Keep the cooker's
  dependency list intact. Full catalogs and scene closures must preserve
  every referenced LUT exactly once per GUID, including shared tables.
  Preserve existing ordering, relative locations and byte output for
  previously valid inputs.

### Non-functional

- **R5 — Cost and locality.** Keep validation in Asset System assembly.
  Decode each qualifying owner and load each candidate table at most once
  per assembly. Do not introduce artifact reads for unrelated edges or
  persistent state. No GPU work, runtime checks or platform-specific code.

## Proposed Design

Use the existing records, catalog source and cooked assets as described in
[ADR 0232](../adr/0232-camera-lut-catalog-dependency.md). The assembler can
resolve the target before deciding whether the edge qualifies. Keep the
existing closure traversal and serialization.

## Architectural Impact

ADR 0232 narrowly supersedes the closed dependency rule in
[ADR 0098 D2](../adr/0098-asset-catalog-and-catalog-based-resolution.md)
for this camera reference. [ADR 0215](../adr/0215-display-linear-look-lut-in-output-transform.md)
continues to govern storage, sampling and ownership. No public API, module,
threading, memory ownership, build or backend contract changes.

## Alternatives Considered

See [ADR 0232](../adr/0232-camera-lut-catalog-dependency.md#alternatives-considered)
for the costs of broad admission, record-only checks and dropping the edge.

## Testing & Verification Plan

Use portable assembly tests and a real cooker-to-closure test. Confirm
cold startup and disabled recovery on the two Bistro control scenes.
[Plan 0191](../plans/0191-camera-lut-catalog-dependency.md#verification-checklist)
maps each check to its requirement.

## Risks & Open Questions

The additional reads are confined to candidate LUT dependencies. A future
scene schema needs explicit review for this rule. The review should confirm
that checking actual ownership and payloads at assembly justifies that cost.

## Out of Scope / Future Work

No general reconstruction of missing fragment edges, validation of every
asset payload, new dependency kind, or changes to existing Bistro looks.
