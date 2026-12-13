# ADR 0234 — Scene-owned sky background independent of IBL

- **Status** Accepted
- **Date** 2026-12-13
- **Deciders** Atlantis maintainers
- **Acceptance** 2026-12-13, [joint review](../plans/0193-scene-sky-background.md) in [PR #554](https://github.com/slmao/Atlantis/pull/554)
- **Related Spec** [Spec 0193](../specs/0193-scene-sky-background.md)
- **Supersedes in part** [ADR 0071](0071-visible-sky-background-rendering-integration.md)
  and [ADR 0224](0224-deferred-frame-continuation.md) for primary background
  emission, and [ADR 0232](0232-camera-lut-catalog-dependency.md) only for
  the additional schema pair

## Context

[ADR 0196](0196-scene-environment-selection-and-activation.md) supplies a
single coherent lighting set to the scene. The primary sky draw and the
uncovered branch of Deferred resolve reuse that set. An enclosed room
can require the same lighting even when the visible background is black.

## Decision

### D1 — Scene value and persistence

Store a two-value scene property, Default or Black, alongside the optional
environment GUID. Inheritance of the startup environment is independent
of the value. Keep the property in Asset System's scene data, Authoring
and the Runtime projection. World components and camera looks stay unchanged.

- Black alone selects source v22. Use the v21 grammar with one required
  line `sky_background: black` immediately after the active camera and
  optional environment line, before nodes. Enforce canonical placement,
  uniqueness and exact spelling. Reject the field in older versions.
  Default omits the field and retains existing minimal version selection.
- Cook Black as artifact v19. This version implies Black. Reuse the
  v18 header, optional groups and ordering. The extension's low ten bits
  retain their previous meanings. Bit 1024 indicates the existing
  directional shadow coverage width group, including its v18 presence,
  stride, default and offset rules. With the bit clear omit the width
  field and enforce legacy offset bounds. Refuse unknown bits, inconsistent
  groups, noncanonical widths and invalid lengths. Older formats retain
  their exact semantics. Advance the shared scene semantic contract from
  10 to 11 and refresh its reflected version/fingerprint as applicable.
  Do not reinterpret existing bytes as a new format.
- Admit the emitted artifact/source pair 19/22 everywhere scene schema
  admission requires it. Include it in the closed camera LUT owner check
  and derive eligibility from a decoded Black scene. Preserve the existing
  tests of actual GUID references and payload identity, including an
  inactive camera or zero strength. The setting creates no asset edge.
  Older readers reject the new versions. Default restores the old producer.

### D2 — Shared edits and settled readback

Use the existing document token, transaction, tracked Apply and failure
drain. Add the lone guarded command `SetSceneSkyBackground` with
`expectedDocument` and `skyBackground` equal to `"default"` or `"black"`.
The corresponding exact opt-in to `authoring.documentState` is
`{"withSkyBackground":true}`. For an open document include the authored
`skyBackground`. Add an optional settled `sceneSkyBackground` to
`control.status` for the published generation. Presence advertises support.
Leave all existing opt-ins, environment commands and shapes intact.
Absence means unsupported. New clients disable the edit on old hosts.
Old clients must tolerate the additional status value.

Expose this through the existing Connection, Remote, native and managed
SDK, CLI (`scene sky-background [<default|black> <document-id> <revision>]`)
and MCP document/transaction surfaces. Use the existing capability and
exact-input discipline. The Editor reads both settings at matching document
tokens and generation, refreshing on drift. Commit background separately
from asset selection, with one guarded undo entry per real edit.

### D3 — Primary background only

Publish the value with the scene at the existing atomic swap boundary.
An isolated change keeps the selected environment and existing material
pipeline family. Apply the same rollback and lifetime rules as other
scene projection changes. Invalidate affected temporal history at
publication. An unsupported change of environment still follows ADR 0196.

Pass the settled value by value with the primary render inputs. In Black
mode Forward clears the primary HDR target to opaque black and omits the
primary sky draw, while preserving the environment binding for geometry.
Deferred writes opaque black only for class 0 using the existing resolve
pass. Reuse a reserved resolve constant word within the existing range,
initialize it deterministically and validate the reflected layout.
Preserve direct, ambient, passthrough and Blend evaluation. Keep normal
fallback admission. Planar reflection captures retain their existing sky.
Asset previews and diagnostic record displays retain their own contracts.
No replacement material, color key, extra draw or new RHI operation.

## Consequences

The background survives camera changes, preview overrides and standalone
launch. A new scene version and additive cross-client support increase
compatibility testing. Filters can spread real background changes to
adjacent covered pixels. A dark background can still produce nonzero
display codes through grading, fog or bloom.

## Alternatives considered

- A black environment also removes incident diffuse and specular light.
- Scaling the shared environment changes surface radiance and leaves the
  visible result dependent on view direction.
- A camera field would require repeating a room-wide setting across cameras
  and resolving editor override ownership. A client-only override would
  disappear on independent launch.
- A final screen mask would bypass glass transmission and invalidate
  temporal and optical filtering. Extra occluder meshes would alter
  depth, shadows and visibility.
