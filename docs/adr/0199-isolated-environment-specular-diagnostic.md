# ADR 0199 — Isolated Environment Specular Diagnostic

- **Status:** Accepted
- **Acceptance:** [Maintainer joint approval of a38a3a26](https://github.com/slmao/Atlantis/pull/469#issuecomment-7240001806) on 2026-11-28.
- **Date:** 2026-11-28
- **Deciders:** Atlantis maintainer
- **Related Spec:** [Spec 0153](../specs/0153-metal-environment-diagnostics.md)
- **Related decisions:** [ADR-0192](0192-render-look-capture-descriptor-ownership.md), [ADR-0193](0193-bounded-render-look-capture-extent.md), [ADR-0195](0195-isolated-directional-shadow-diagnostic.md), [ADR-0196](0196-scene-environment-selection-and-activation.md), [ADR-0197](0197-isolated-normal-roughness-diagnostic-capture.md), [ADR-0198](0198-shared-glass-opacity-diagnostic.md)

## Context

The base PBR IBL fragment shaders accumulate direct lighting first. The
diffuse environment term and the prefiltered environment/DFG specular
term are separate before their shared occlusion multiply. Turning off the
environment changes both terms, the visible sky and material realization.
The existing offscreen capture already renders one settled scene through
the ordinary passes with private resources.

## Decision

1. **Add a distinct shared capture.** Optional true
   `supportsMetallicEnvironmentDiagnosticCapture` on `control.status`
   enables `control.captureMetallicEnvironmentDiagnostic` on
   `atlantis.remote/1`. Editor, native and C# SDKs, CLI and an exact MCP tool
   share the closed operation. Reuse the settled `document`, `applyId`,
   `generation`, `camera`, `extent`, exact `target` and optional hosted
   `viewport` members from 0151, with three fresh absolute output paths.
   Return the echoed identity, factor, optional packed texture GUID,
   effective environment observation (`Ibl` or `NoEnvironment`, optional
   resolved asset GUID), and three ordered captures
   (`normal`, `withoutTargetEnvironmentSpecular`, `metallic`). Each has its
   path, dimensions and frame matrices. Clients validate identities,
   ordering, paths, dimensions and matrices against the requested view.
   Missing or malformed capability gives unsupported. Keep existing
   payloads and calls intact. Use the existing capture refusals and retain
   the connection error and check-before-retry guidance if a sent receipt
   is lost or malformed.
2. **Substitute one offscreen draw on one frozen basis.** Match the
   authoring token, settled Apply, current projection, explicit binding
   and realized material plus effective environment before GPU work.
   Keep the entity occurrence alongside capture-local extraction in the
   existing node order. Record the target index as accepted draws are
   appended, after any ordinary draw rejection. Require exactly one target
   draw. Keep the ordinary DrawItem and per-frame extraction shapes intact.
   Freeze draw order, caster span, camera, lights, environment and
   realized sample inputs across all three outputs. The ordinary shaded
   capture uses existing production pipelines. For the second, substitute
   only the target draw's material with a capture-owned material and
   isolated pipeline, reusing the exact realized state, textures and
   samplers. Compile the matching IBL fragment variant from the existing
   source with one capture-only condition omitting `specularIbl` before
   the existing AO multiply. Reuse the production vertex path and matching
   normal, packed and AO combinations with the same push constants and
   descriptor layout. If compiler elimination omits reflected specular-only
   samplers, validate that specific diagnostic subset against existing
   binding numbers and types. Preserve production shader contract checks.
   The substitution adds no per-draw lookup or debug branch to ordinary
   rendering and writes no live pipeline, material or descriptor cache.
3. **Keep the numeric view explicit.** Reuse the isolated target data draw
   from 0151/0152 and the production B-channel expression for metallic.
   Resource absence follows the realized recipe, with the scalar-only
   path for an unbound map. The complete DirectLit no-environment case
   reuses the normal image bytes for the control image and labels that
   state explicitly. Unready or inconsistent IBL resources are refused,
   even when the advertised scene choice is present.
4. **Use the existing isolated ownership and budgets.** Validate both color
   variants and the numeric pass's binding demand before rendering. Reuse
   the 320-set and eight-sampler limits of ADR-0192, extent and area caps
   from ADR-0193, one in-flight recording at a time and an eight-byte-per-
   pixel encoded cap for each PNG. Maximum retained encoded bytes are
   49,766,400. GPU ownership includes the substituted material, pipeline
   and borrowed inputs until completion or established terminal teardown.
   Retain resources on a failed wait under ADR-0192. Publish complete
   sets via the existing exclusive handle-owned output path. Keep the new
   diagnostic shader artifacts Windows-only and outside ordinary output.

## Consequences and alternatives

This isolates the currently implemented base PBR environment specular for
one draw. It retains the rest of the renderer's ordinary contribution and
does not expose a linear reflection buffer. Two shaded recordings and one
target draw use the existing bounded capture admission.

A scene environment swap changes the sky, diffuse IBL and other materials.
A globally black cubemap would also remove the displayed sky. A live
feature switch would extend the shared shader or material interface and
create an observable state change. The capture-owned variant reuses the
ordinary data and isolates the single accumulation term.
