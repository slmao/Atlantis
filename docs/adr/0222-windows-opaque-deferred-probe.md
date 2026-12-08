# ADR 0222 — Windows opaque Deferred probe boundary

- **Status:** Accepted
- **Date:** 2026-12-09
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer approval in [PR #518](https://github.com/slmao/Atlantis/pull/518).
- **Related Spec:** [Spec 0177](../specs/0177-windows-opaque-deferred-prototype.md)
- **Related decisions:** [ADR 0218](0218-deferred-opaque-records-and-forward-continuation.md), [ADR 0219](0219-deferred-render-path-admission.md), [ADR 0220](0220-ordered-three-hdr-attachment-contract.md), [ADR 0221](0221-shared-standard-pbr-surface-evaluation.md)

## Context

Slice 2A needs comparable windowed GPU costs for two opaque paths. Existing Runtime owns a prepared view, image and pipeline lifetimes, and benchmark frame control. Renderer owns RenderGraph construction and recording. Production Deferred selection and the transparent continuation have different lifecycles and are covered by later review. The current sky and specular environment share the same prefiltered cube, with sky sampling level 0.

## Decision

1. **Isolate the experiment at build and view composition.** Add an explicitly built, non-installed Windows test executable named atlantis_deferred_opaque_probe, available through the existing test build option and excluded from the default build. It offers two fixed comparison modes, Forward opaque and Deferred opaque. Build private variants of the existing Runtime host and Renderer from shared source lists. Apply the experiment definition consistently to their translation units and link one coherent set into the test executable. The existing benchmark loop, reference-core pinning, profiler receipt, asset loader, scene extraction, draw sorting and Windows presentation serve both modes. A single private view choice is supplied at the ordinary scene draw boundary. Runtime's probe session owns pipelines and images and passes a borrowed view to the Renderer. The experiment is compiled out of the production targets. Keep platform types in their existing modules and GPU recording inside RenderGraph.
2. **Produce authoritative records in the geometry draw.** Use the normal opaque order, vertex entry and fixed-function coverage. Standard values use ADR 0221 arithmetic with texture sampling and derivatives in the geometry writer. Bind writer textures contiguously in the existing combined-sampler interface, using the relevant subset of base, normal, packed metallic/roughness, material AO and emission. Both arms pass the same existing caster lists to the shared shadow producers. The Deferred writer emits the ADR 0218 slots in order.

   | Location | Format | Meaning |
   | --- | --- | --- |
   | 0 Surface | RGBA16F | Scene-linear base RGB and material visibility |
   | 1 Shading | RGBA16F | Octahedral world normal in RG mapped to [0,1], perceptual roughness in B and metallic in A |
   | 2 Payload | RGBA16F | Emissive RGB and exact class in A |
   | Main depth | D32_SFLOAT | Winning sampleable scene depth |

   Class 0 is clear/background, 1 is standard direct and 2 is standard environment-lit. The prototype reserves the parent passthrough tag 3 for later work. Clear class and auxiliary fields to zero. The primary color clear can be explicit zero. Require successful preflight of all non-Blend draws and allocations. A refusal yields an unusable probe run with an explicit reason and releases the incomplete set before recording.
3. **Resolve and present one opaque HDR.** Declare the records, D32 and shared shadow atlases as reads in the fullscreen pass. Use integer point loads for the attachments. Reconstruct position from the current inverse view-projection using Vulkan [0,1] depth and the existing positive viewport/Y-flipped projection convention. Pass that position to the existing clustered-index, finite-range, shadow and lighting expressions. Reuse the CameraUniform binding, carrying inverse view-projection and extent in an experiment-local constant block within the existing 128-byte push-constant envelope. Use up to eight sampled bindings: the four records/depth inputs, directional and optional point-shadow atlases, environment cube and DFG. Declare contiguous per-variant slots. The class 0 branch evaluates existing sky sampling or the scene clear without surface lighting, using the same cube binding as IBL. Class 2 applies material AO to the current diffuse plus specular IBL sum. Match the existing fog ordering. The pass writes the existing main HDR role. Both arms then use the same basic exposure/output transform to present their opaque probe window.
4. **Keep ownership and failure boundaries small.** One session acquires one view's texture and pipeline bundle through existing typed factories. Finish submitted work before destroying its owners. The fixed-view probe refuses an unsupported extent or failed preparation and records no sample for that arm. Evidence readback runs separately on the same graph; timed runs omit it. There is no simultaneous capture allocation in the measured fixture. Changes to the released path selection, shader ABI, fallback policy and mixed-material continuation still require their corresponding slice reviews.

## Consequences

- The comparison measures two real GPU paths through the same window and scene inputs. The additional records use 47.46 MiB of unpadded payload at 1080p and roughly 99.53 MB per full-surface write/read pair before compression. Report actual allocation and frame cost.
- The private composition targets require an extra build for the experiment. Their output boundary limits inference about the future Blend continuation, common post chain and concurrent view cost.

## Alternatives considered

- A production launch option would require stable admission, restart and capture fallback behavior before the opaque result is proven.
- A standalone renderer demo would duplicate world extraction, camera, cluster preparation and timing paths. The fixed probe shares those inputs with the real Runtime.
- A packed set or extra geometry pass would change the data or visibility contract. The existing homogeneous triple supports this experiment with a single authoritative raster pass.
