# Spec 0176 — Shared PBR surface evaluation and ordered three-color rendering

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-08
- **Parent:** [Plan 0175, slice 1](../plans/0175-optional-deferred-rendering.md), jointly approved and merged in [PR #515](https://github.com/slmao/Atlantis/pull/515)
- **Related Plan:** [Plan 0176](../plans/0176-shared-surface-three-color-contract.md)
- **Approval:** Maintainer joint approval, 2026-12-08, [PR #516](https://github.com/slmao/Atlantis/pull/516) merged; implementation separately authorized.
- **Related ADRs:** [ADR 0220](../adr/0220-ordered-three-hdr-attachment-contract.md) and [ADR 0221](../adr/0221-shared-standard-pbr-surface-evaluation.md)

## Summary

Prepare two independently testable foundations for the approved optional Deferred architecture. Share the existing standard PBR surface and direct-light math at the shader-source level. Give RenderGraph and RHI a semantic-neutral ordered three-color HDR contract using the dynamic-rendering implementation already exercised by SSGI. Forward remains the production renderer for this slice.

## Motivation / Problem Statement

The four standard Forward PBR entry families repeat surface decoding and direct-light expressions. Importing them wholesale into a later deferred shader would couple surface data to mesh interpolants, descriptor layouts and effect-specific output contracts. Separately, the existing triple attachment path has a working order and clear convention, but its RHI call and pipeline flag are named for diffuse GI. The [parent architecture](../adr/0218-deferred-opaque-records-and-forward-continuation.md) calls for reusing that path with known semantics. This slice establishes the two contracts before creating a new renderer route.

## Goals and scope

- Make the evaluated standard PBR surface and common direct response available to later shader consumers, with exact Forward output on existing paths.
- Make an ordered triple of RGBA16F outputs and writable D32 available to a synthetic caller and keep the existing SSGI call and field compatible.
- Keep existing Forward and SSGI buffer formats, pass ordering, resources and authorship. Preserve the existing single-color, read-only-depth continuation and depth-only RHI paths.

Deferred path selection, production G-buffer/resolve shaders, new formats, packed records, additional attachment counts, scheduling or aliasing changes, new material models and an Android feature rollout are outside this slice.

## Requirements

| ID | Requirement |
| --- | --- |
| **R1 · Surface and lighting** | The four standard metallic-roughness sources use a shared shader-private evaluated surface derived from the existing base color/alpha, metal/roughness, world shading normal, material visibility and emissive values. Common direct BRDF expressions are available to both directional and finite-range point branches. Preserve call-site sampling, cutoff, normal handedness, existing scalar operations, precision, branch selection and accumulation order. Keep all public material, camera, light and shader contracts. [ADR 0221](../adr/0221-shared-standard-pbr-surface-evaluation.md) specifies the boundary. |
| **R2 · Ordered attachment contract** | Admit exactly three distinct single-sample, equal-extent RGBA16F HDR targets and one writable D32 texture. Output locations 0–2 follow color-write declaration order. Clear output 0 with its supplied clear value, outputs 1–2 to `(0,0,0,0)`, and depth with its supplied clear. Store all four. Reject malformed types, count, extent, aliasing, load/access and incompatible multi-output pipelines through the existing diagnostics. Preserve independent later reads, one logical producer and the existing submission/recording rules. [ADR 0220](../adr/0220-ordered-three-hdr-attachment-contract.md) specifies shape, legacy entry and failure behavior. |
| **R3 · Exact Forward regression** | At locked inputs, compare every decoded RGB8 pixel of both current 1080p Bistro views (02 and 04) against the frozen Forward base. Verify normal windowed output, independent capture and existing headless/image fixtures. Check both direct and IBL, with ordinary, normal map, packed factors, mask and Blend cases represented. Exercise two existing delivered daytime regression shots. Keep geometry coverage and default/disabled feature paths. Keep existing golden tolerances and images. Pixel equality on the controlled views is required independently of the suite tolerances. |
| **R4 · SSGI compatibility** | For SSGI On, verify current slot 0 scene HDR, slot 1 diffuse response, slot 2 fallback with signed view depth, and main D32. Compare valid texel channels against base before trace; include uncovered pixels and an unsupported nearer winner. Verify trace reads, composition, sorted transparency with read-only main depth and the existing TAA continuation. Run 02/04 On and Off, an AO/TAA coexistence case at matched history state, a representative independent capture and an existing failure or compatibility fallback. Match final RGB8 and deterministic opaque, trace/composition and depth data at equal stages. Preserve material AO weighting, zero-confidence fallback, donor classification and view-local history rules. |
| **R5 · Resources and cost** | Production Forward and SSGI admit the same resource sets and shader bindings as base. Incremental device allocations are 0 B at equal supported extents. Forward adds no triple-path graph traversal or per-draw work. Use repository applicability and the formal Windows baseline gate on the final implementation. Retain raw counters and outcome. The design does not add a sampling protocol for an enabled Deferred path. |

## Architectural impact

[ADR 0220](../adr/0220-ordered-three-hdr-attachment-contract.md) defines the narrow RenderGraph/RHI public contract and Vulkan compatibility mapping. [ADR 0221](../adr/0221-shared-standard-pbr-surface-evaluation.md) defines shader ownership and limits sharing to rules already present in the standard shaders. Runtime keeps resource and view ownership. No scene or wire format changes are proposed.

## Verification and review

[Plan 0176](../plans/0176-shared-surface-three-color-contract.md) maps tests and capture receipts to R1–R5, including baseline provenance and where attachment validation happens. Joint review should settle the fixed clearing rule, treatment of legacy RHI callers and the exact pixel/SSGI acceptance before any implementation work.
