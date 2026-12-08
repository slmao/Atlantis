# Spec 0175 — Optional deferred lighting for Atlantis

- **Status:** Draft
- **Author:** Codex
- **Created:** 2026-12-08
- **Related Plan:** [Plan 0175](../plans/0175-optional-deferred-rendering.md)
- **Approval:** Pending joint human review
- **Related ADRs:** [ADR 0218](../adr/0218-deferred-opaque-records-and-forward-continuation.md), [ADR 0219](../adr/0219-deferred-render-path-admission.md)

## Summary

Add an opt-in render path that shades visible opaque metallic-roughness surfaces from material records. Both paths keep the forward transparency, existing input assets, shadow generation and output transform. The first release targets Windows Vulkan and leaves Forward as the default. Unity Bistro captures establish comparable stages and reference samples. Atlantis Forward at identical inputs is the parity and cost reference.

## Motivation / Problem Statement

Atlantis evaluates material textures and direct/indirect lighting in each Forward fragment. It already culls local lights on the CPU and applies exact per-fragment range tests. Deferred could avoid repeated lighting on overwritten fragments and expose authoritative per-pixel shading normals and material data. It also adds large attachments, fullscreen reads, and a transparency continuation. Bistro 02 has 59 zero-intensity point lights, so it cannot establish an active-light scaling advantage. The [design study](../images/0175/README.md) freezes both current Forward baselines and separates material, lighting and display differences before testing this architecture.

## Goals and scope

- Allow Windows users to choose Forward or Deferred at Runtime launch with a visible effective-path result.
- Preserve scene appearance and legacy Forward behavior. Use one scene and material description across paths.
- Deliver the first deferred material family for standard `PbrDirectLit` Opaque and Mask, with or without the existing normal map, metallic/roughness and AO texture channels, IBL, emissive factor and texture. A lit material consumes baked/material AO in the same terms as Forward.
- Carry the existing sky, one directional light and current finite-range point lights, including the current selected local caster. Draw Blend materials through the existing sorted Forward shaders.
- Bound device-memory and frame cost, and define a separately reviewed path to Android admission.

Custom lighting models, new shading features, MRT-based decals, new light-list schemes, MSAA, asset migration and a switch to Deferred by default are outside the first release. This design PR authorizes review of the architecture. Each implementation slice requires its own reviewed scope and verification plan.

## Requirements

- **R1 · Selection.** The same Runtime startup policy serves a normal window, product Editor-hosted Runtime and standalone/headless capture. The default, old scenes and explicit Forward use the established path. A Deferred request reports effective path and reason, including in a validation or performance receipt. Unsupported configurations return a complete Forward view. Preserve camera and scene values across all paths.
- **R2 · Opaque ownership.** Use the original non-Blend order and one depth owner per pixel, with the same clip, cull, depth and alpha rules. Built-in materials outside the deferred whitelist retain their Forward BRDF and output via a passthrough variant. When a compatible variant is unavailable, admit Forward for the whole view. Transparent materials keep their existing depth tests, order, blend state and shadow-caster policy.
- **R3 · Stage parity.** Verify material record and opaque visibility against Forward; require identical coverage/classification and material decode within the chosen precision. At identical inputs, compare scene-linear opaque HDR and post-Blend HDR at named stage boundaries, before grading. In protected sample regions at valid interior pixels, require median relative linear-Y error ≤1% and P95 ≤3% for reference Y ≥0.02, with absolute linear-Y P95 ≤0.002 below that floor. Full-frame display RGB8 largest-channel P99 ≤2 code values. Preserve high-contrast cutout/transparent boundaries and show differences at shadow edges; localized exceptions require human review of the source and region. Check exposure, output transform, tone mapping and grading independently. Explicit/default/fallback Forward at fixed deterministic inputs must reproduce its own old pixels exactly.
- **R4 · Windows budget.** At 1920×1080 on RX 7900 XT, cap incremental device allocations at 72 MiB for one settled view and 144 MiB with a simultaneous independent 1080p capture or one retiring view. Count every Deferred-only attachment, depth-related allocation delta, continuation and padding. Keep paired whole-frame GPU P95 median cost within +0.50 ms and CPU active P95 within +0.20 ms on 02 and 04. To release the opt-in path, demonstrate ≥0.50 ms and ≥8% whole-frame GPU P95 improvement in the same fixed active-light stress scene, in all five pairs in the same direction, with equal image acceptance. Count the G-buffer, transitions, resolve, transparent copy and Blend. Compare the default Forward path with the unmodified repository performance gate and counters.
- **R5 · Android scope.** The first release ships the existing Forward route on Android and validates that the Windows feature adds no Android runtime allocations, package shader requirement or startup dependency. Later Android enablement needs a reviewed compact-storage or tile-local decision and measurements on specified Adreno and Mali hardware. Proposed 1280×720 limits are ≤24 MiB incremental single-view allocation, ≤48 MiB extra with a second view, and ≤+0.50 ms whole-frame GPU P95 against Forward on a representative comparable mobile scene. Require a repeatable net gain in an active-light mobile stress case, a sustained thermal check, equivalent visual samples, and a verified Forward recovery path. These are proposals for that slice's approval, not current measurements.

## Proposed design

Use three private single-sample half-float records and the existing sampleable D32 main depth. The opaque pass produces a tagged record for every visible fragment. The fullscreen resolve evaluates deferred light only for standard PBR records and returns the original HDR for passthrough records. Resolve owns the sky/background selection. With Blend present, copy resolved HDR and run the existing Forward transparency continuation against loaded read-only depth. Bloom and the output transform consume the common composited HDR. The [study](../images/0175/README.md) lists existing and proposed pass stages.

Windows v1 supports the common atmosphere/fog math, Bloom, exposure, shadow grading and look LUT at their existing locations. A request combining Deferred with active screen-space AO, SSGI, TAA, DoF or planar reflection uses Forward with an explicit compatibility reason. Later slices can admit those combinations one at a time with their own stage contracts and evidence.

## Architectural impact

ADR 0218 defines opaque ownership, record layout, minimal ordered-color binding and shared graph boundaries. ADR 0219 defines startup selection, capability checks, lifetimes and atomic fallback. Runtime owns admission and images; Renderer supplies graph work; backend capabilities stay behind the existing RHI boundary. The asset schema, World components and material authored values remain common to both paths.

## Verification and review questions

[Plan 0175](../plans/0175-optional-deferred-rendering.md) maps R1–R5 to slice-specific evidence. Joint review should decide whether to keep the bounded HDR-copy continuation initially, accept the Windows limits and stress gain threshold, and leave Android enablement to a measured follow-up. Review the indicated compatibility envelope before authorizing the first implementation slice.
