# ADR 0232 — Validate camera LUT references during catalog assembly

- **Status:** Accepted
- **Date:** 2026-12-13
- **Deciders:** Atlantis maintainers
- **Acceptance:** 2026-12-13, [joint review](../plans/0191-camera-lut-catalog-dependency.md)
- **Related Spec:** [Spec 0191](../specs/0191-camera-lut-catalog-dependency.md)
- **Supersedes in part:** [ADR 0098 D2](0098-asset-catalog-and-catalog-based-resolution.md)
  for Scene → Texture admission only

## Context

[ADR 0215](0215-display-linear-look-lut-in-output-transform.md) stores a
camera LUT as a texture. Catalog fragments carry untyped dependency GUIDs.
A scene's version can indicate support for a LUT even if no camera refers
to one. The assembler currently sees only two asset types at the point of
admission. Packaging follows these same edges.

## Decision

Keep the existing catalog format and producer. Add one exception in
Asset System assembly for the direct camera reference defined by
[Spec 0191 R1–R2](../specs/0191-camera-lut-catalog-dependency.md#functional).

1. Resolve listed GUIDs and preserve the ordinary dependency checks.
   For a candidate scene-to-texture pair, screen the two records and the
   target's catalog-source entry using the closed schema and source rules.
   Use the existing schema constants. Source versions here refer to the
   producer's emitted record, independent of the text header originally
   opened by the editor.
2. After location, identity, declaration and sidecar checks, verify the
   remaining candidates in deterministic record and dependency order,
   before producing closures. Use `decodeScene` to obtain camera GUID
   references and `loadTextureAsset` to validate the LUT layout and contents.
   Reuse existing sidecar and schema checks. Report a failed ownership or
   payload check against that edge.
3. Group work by owner, discarding the decoded scene after its edges have
   been checked. Retain only the GUIDs of successfully checked tables
   across owners during this assembly. The catalog and closure algorithms
   continue to consume the producer's original records.

## Consequences

### Positive

A saved camera's exact table can be packaged. Unsupported references,
including an ordinary texture given a misleading record, remain rejectable.
No second payload parser or runtime loading path is needed.

### Negative / Trade-offs

The build reads qualifying artifacts. A malformed candidate can fail earlier
in its lifecycle than runtime startup. Keeping admission closed to known
schema pairs requires an explicit decision when the producer evolves.

## Alternatives Considered

- **Allow every scene texture.** This loses the existing ordinary-texture
  rejection and permits dependencies the scene cannot express.
- **Check the extension and schemas alone.** A genuine but unrelated LUT
  or a mislabeled payload would pass.
- **Suppress the scene dependency.** A full build might still contain the
  texture, while a scene-only package would omit it.
- **Add a role to every dependency record.** This requires a format change
  when the cooked camera already supplies the role and GUID.
