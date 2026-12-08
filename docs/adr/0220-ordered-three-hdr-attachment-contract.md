# ADR 0220 — Ordered three-HDR attachment contract

- **Status:** Accepted
- **Date:** 2026-12-08
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer joint approval, 2026-12-08, [PR #516](https://github.com/slmao/Atlantis/pull/516) merged and implementation explicitly authorized.
- **Related Spec:** [Spec 0176](../specs/0176-shared-surface-three-color-contract.md)
- **Related ADRs:** [ADR 0214](0214-forward-diffuse-indirect-composition.md) D4, [ADR 0218](0218-deferred-opaque-records-and-forward-continuation.md) D4

## Context

RenderGraph already gathers HDR color writes in declaration order and calls `beginDiffuseGiRendering` for three outputs. The Vulkan scope uses the supplied primary clear and literal zero for its two auxiliary attachments. `ResourceBinding::colorClear` defaults to alpha 1, so treating both auxiliary bindings' clear fields as real inputs would change established behavior. The pipeline flag `hasDiffuseGiAttachments` already controls creation and bind-time matching. The neutral contract should expose this bounded shape while preserving those semantics and the rule that each logical resource has one producer.

## Decision

1. **One additional shape.** Define a semantic-neutral ordered-three-HDR rendering entry on `rhi::CommandList`. Its parameters are three `HdrColorTarget` references in location order, one writable D32 `Texture`, primary clear and depth clear. All images are distinct and equal in extent, single-layer and single-sample. Use color-attachment clear/store for all colors and writable depth clear/store. Locations 1 and 2 clear to literal zero, including alpha. Their legacy graph clear fields remain unused for this shape. The fixed shape permits the existing sky pipeline to disable depth writes while the scope owns writable depth. Ordinary one-color, depth-only and read-only-depth begin calls retain their contracts.
2. **Compatibility.** Retain the existing SSGI begin method as a forwarding entry and keep `PipelineCreateParams::hasDiffuseGiAttachments` as a source-compatible spelling of the same canonical layout. A neutral explicit pipeline layout option denotes ordered three HDR attachments; the default still uses the existing zero/one-color rules. If both legacy and neutral options request three HDR attachments, they normalize to the same layout once at pipeline creation. No independent SSGI implementation or dual validation state. Existing Runtime SSGI calls can keep their current declarations and pipeline flag.
3. **Graph order and validation.** Select the triple from existing `ColorAttachmentOutput` write usages, in insertion order within that pass, irrespective of resource declaration order, binding order or dependency traversal. The triple path validates all participating bindings before issuing its transitions or invoking the pass callback. Check count, HDR/depth type, clear/write access, attachment extent and conflicts involving an attachment image, including feedback hidden behind two logical handles. The current typed factories already constrain dimension, layers and sample count. Stop that graph recording on structural failure using the current invariant mechanism. Existing single-output paths require no extra attachment scan. Later consumers declare ordinary ShaderRead or depth reads and use current transitions. Depth sampleability remains a requirement of a later ShaderRead, independent of the triple scope. Keep the existing logical producer/cycle rules and do not introduce image alias lifetimes, in-place continuation, feedback or a new pass category.
4. **Vulkan mapping.** One canonical layout drives pipeline attachment formats/count and dynamic-rendering views. Three-HDR pipeline admission requires color and D32 attachments with blending disabled. The active scope and pipeline layout must match before a native pipeline bind; use the existing invalid recording path on mismatch. Vulkan uses the device's current core or extension dynamic-rendering entry points, without a new feature request. Keep the sampled formats, transitioning, pipeline and resource ownership rules established for SSGI. Declare shader locations 0, 1 and 2 using the existing Slang reflection validation path where applicable.

[Vulkan pipeline rendering format contract](https://docs.vulkan.org/refpages/latest/refpages/source/VkPipelineRenderingCreateInfo.html) · [Vulkan drawing compatibility rules](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdDraw.html)

## Consequences

- Later Deferred stages can declare their own triple outputs through existing graph write declarations. SSGI still maps HDR, response and fallback to 0, 1 and 2.
- The fixed positional clear and fixed formats constrain later callers. Supporting mixed formats, another count, a loaded attachment or simultaneous depth sampling needs a reviewed change. Runtime creates no new production images in this slice.

## Alternatives considered

- Call the diffuse-GI method directly from Deferred. It works for the current Vulkan shape, but gives two unrelated features a shared semantic name and obscures which contract owns ordering and compatibility.
- General attachment descriptors, explicit graph slot declarations or a variable-length MRT API. The two planned users need the same three ordered outputs, so a broader graph and RHI API would add mechanisms before there is measured demand.
