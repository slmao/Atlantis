# ADR 0198 — Shared Glass Opacity Diagnostic

- **Status:** Accepted
- **Acceptance:** [Maintainer joint approval of 9b80a229](https://github.com/slmao/Atlantis/pull/467#issuecomment-7239230496) on 2026-11-28.
- **Date:** 2026-11-28
- **Deciders:** Atlantis maintainer
- **Related Spec:** [Spec 0152](../specs/0152-glass-material-diagnostics.md)
- **Related decisions:** [ADR-0186](0186-shared-material-binding-pick.md), [ADR-0192](0192-render-look-capture-descriptor-ownership.md), [ADR-0193](0193-bounded-render-look-capture-extent.md), [ADR-0194](0194-isolated-base-color-diagnostic-capture.md), [ADR-0197](0197-isolated-normal-roughness-diagnostic-capture.md)

## Context

The existing material pick deliberately refuses transparent front bindings.
The ordinary capture includes straight-alpha blending, depth occlusion and
draw order. Its composited output cannot provide a selected slot's source
weight or prove which pane was in front of a visible object.

## Decision

1. **Add an opt-in shared surface.** Advertise optional true
   `supportsGlassDiagnosticCapture` on `control.status`. Add
   `control.pickGlassMaterialBinding` and `control.captureGlassDiagnostic`
   to RuntimeControl and `atlantis.remote/1`. Expose the same operations in the
   CLI, native and C# SDKs and exact MCP tools. Preserve existing methods
   and their exact wire shapes. A missing or invalid capability disables the
   new operation.
2. **Use a single observation basis.** Both requests carry document token,
   settled Apply ID, projection generation, validated bookmark camera and
   extent, a top-left-origin physical pixel and optional hosted viewport
   stamp. Use the pixel centre and the capture camera's authoritative view
   and projection to derive the bounded near/far geometry ray in Runtime.
   Keep the existing traversal budgets, ambiguity tolerance and presented
   default viewport requirements from ADR-0186. The pick replies with the
   usual binding identity and hit distance and echoes its observation.
   Require a unique front `PbrDirectLit` Blend result. Capture additionally
   requires the exact reviewed node occurrence, mesh, material and slot
   identity and exactly two fresh absolute output paths. Reconfirm the
   settled document/projection and same foreground proof before rendering.
   Refuse stale or incomplete evidence and any isolated result with no
   coverage at the reviewed pixel.
3. **Use one bounded capture interval.** Return a normal full-scene image
   first and isolated Blend Alpha second. Echo the observation and binding,
   resolved texture GUID, mode, factor Alpha, frame and ordered PNG
   descriptions with requested paths, dimensions and matrices. Use the
   existing extent and admission bounds, output refusal handling and
   owned-file no-overwrite publication. Publish a complete result only
   after both outputs pass. Apply the existing cleanup/unknown-receipt
   rules if either path fails or the client loses the response.
4. **Isolate resources and observations.** Keep the ordinary frame on the
   existing RenderGraph path. Record the isolated pass with private color,
   depth, descriptors and readback using the established capture ownership
   and completion rules. Sample the same base-color Alpha as production,
   writing grayscale UNORM with explicit coverage. Use existing straight-alpha sampling inputs without exposing a new
   production material shader or render mode. Keep render state for
   the main viewport, other clients and ordinary captures independent.
   The Editor checks the observation, target, exact image identities,
   frames, matrices, paths and latest Worker state before showing the
   pair. Reject requests whose intended target is no longer current.

## Consequences

The author can verify which blended binding affects a specific sightline and
inspect its blend contribution with no scene edit. The geometric proof is
conservative. A nearer blocker or indistinguishable layers may require
a different sightline. Output covers a single slot and carries no portable
optical interpretation. Capture-only resources consume the existing bounded
gate and are kept until completion is known. Production pipeline and
persisted formats remain unchanged.

## Alternatives considered

- Extend the existing opaque material pick to accept Blend by default.
  Existing clients use that operation to authorize opaque-only workflows.
- Find the nearest Blend only, or use the object most visible through the
  glass. Either approach can choose a rear object without proving the
  reviewed foreground binding.
- Infer Alpha from the final composite or add a depth-peeling picker.
  The composite conflates lighting and geometry, and depth peeling adds
  another rendering feature beyond V1.
