# Spec 0179 — Windows Deferred ambient occlusion

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-10
- **Parent:** [Plan 0175, Slice 3](../plans/0175-optional-deferred-rendering.md)
- **Related Plan:** [Plan 0179](../plans/0179-windows-deferred-ambient-occlusion.md)
- **Approval:** Maintainer approval confirmed 2026-12-10 for merged [PR #523](https://github.com/slmao/Atlantis/pull/523).
- **Related ADR:** [ADR 0226](../adr/0226-deferred-ambient-occlusion-depth-and-composition.md)

## Summary

Allow a supported Windows view that requests Deferred and has camera AO enabled to use Deferred with the existing AO effect. The default startup path stays Forward, and the existing camera field continues to default to Off.

## Motivation and evidence

The Windows implementation on `e25e49f8` admits Deferred with Bloom and look transforms. The AO camera flag currently makes both the live view and independent capture choose Forward with `effect-ao`. Spec 0168 evaluates camera-depth visibility and applies it only to selected opaque PBR materials' indirect diffuse light. The existing Deferred resolve already has the two environment terms and the authored material visibility needed to reproduce that rule. [Spec 0168](0168-screen-space-ambient-occlusion.md) · [Spec 0178](0178-windows-deferred-frame-integration.md) · [Existing route receipts](../images/0178/effect-fallbacks.json).

The approved Forward fixtures give mean linear-HDR contact reductions of 25.18% at the 03 planter and 4.24% at the 04 center stool. The sunlit paving and open floor are unchanged. The delivered 04 environment has no indirect light and is a neutral control. The stool comparison with visible AO uses the same four capture fills and a fixed existing warehouse IBL. This prior evidence guides the fixtures and budgets. Deferred with AO active remains to be measured. [Forward captures and settings](../images/0168/implementation-verification.md) · [HDR samples](../images/0168/locked-regions-hdr.json) · [Forward timing](../images/0168/culling-follow-up/README.md).

## Goals and scope

- Admit Windows Runtime, Editor-hosted views, Windows headless rendering and independent capture under the existing Deferred selection and compatibility checks.
- Preserve Spec 0168 receiver eligibility, AO algorithm, strength, material AO, and treatment of direct lighting, including selected point shadow, specular IBL, emission, sky, Mask and Blend.
- Keep the existing Forward fallback and scene authoring surface. SSGI, TAA, DoF and active planar reflection continue to select Forward under Spec 0178. Android remains on its existing Forward path and is outside this slice's verification scope.

## Requirements

| ID | Requirement |
| --- | --- |
| **R1 · Admission and isolation** | Admitted AO-only views with eligible receiving surfaces actually render Deferred, with a route receipt for each live, headless or capture test. A view with no receiver may stay Deferred with AO inactive and allocates no AO images. Keep existing compatibility refusals. On AO setup failure or budget refusal release the partial set after settlement, then select the matching Forward path with the requested camera AO preserved. The existing neutral Forward AO fallback applies if Forward AO setup cannot complete. An independent capture can refuse, fall back or fail without altering live resources, material bindings, route or history. Require a stable cause and effective AO state in the relevant receipt, and reentry after a meaningful compatibility change. |
| **R2 · Coverage and composition** | Existing Opaque/Mask ordering, exact Mask cutoff, GBuffer depth winners and transparent depth are preserved. The AO sample uses Spec 0168 opaque-only depth coverage and geometric normals reconstructed from that depth. Only eligible pixels in the standard Opaque IBL class receive AO, using `min(materialVisibility, lerp(1, screenVisibility, strength))` on diffuse IBL. Preserve existing material visibility for specular IBL and preserve all non-AO terms. Mask, tag-3 passthrough, sky, direct-only materials, Blend shading, and the existing selected point-shadow sampler-limit exclusion retain their current AO eligibility. |
| **R3 · Image acceptance** | In each path, AO must lower the fixed primary contact's mean linear Rec.709 HDR Y by at least 4% in 03 and 04. Let `g = 100 × (YOff − YOn) / YOff`. The Forward and Deferred `g` values must agree within the larger of 1.5 percentage points and 15% of the Forward `g`. Each path's absolute change at both protection regions must be at most 1%. For synthetic nonreceivers, direct-only, purely specular and emissive-only controls, pre-output HDR is identical within each path when AO is switched. On/Off gives identical authoritative D32 and RGB8 output for the no-receiver fixture. In eligible scenes Deferred On and Off have identical authoritative D32. Check each ordinary Bloom, exposure, shadow grade and LUT stage at its current boundary. |
| **R4 · Off and regression** | Present candidate AO Off for both explicit paths pixel-exact against their matching baseline under the frozen settings. Default Forward AO Off reproduces both already delivered daytime shots pixel-exact and does no new AO preparation, draw work or graph setup. Existing Forward AO On remains pixel-exact for the locked inputs. The saved camera field survives Apply and reopen through the existing authoring path. |
| **R5 · Windows budgets** | On the RX 7900 XT at 1920×1080, the median of paired whole-frame GPU P95 `(Deferred On − Deferred Off)` is at most 0.90 ms with main-depth reuse, 3.10 ms for filtered depth on 03 and 1.75 ms for filtered depth on 04. The per-view actual AO device-allocation increment is at most 12 MiB for main-depth reuse and 22 MiB for filtered depth. The settled combined cap is 84 or 94 MiB respectively, including the existing Deferred allowance. The Windows combined peak stays 144 MiB for deferred-requested work, including live and extra capture or retirement ownership. Maintain the original 72 MiB settled allowance with AO Off. Run the separate, applicable default-Forward formal gate under its existing policy. [Sampling protocol](../plans/0179-windows-deferred-ambient-occlusion.md#windows-sampling-budget-and-stop-conditions) · [ADR 0225](../adr/0225-deferred-allocation-budget.md). |

## Proposed design

Declare AO between opaque material record generation and HDR lighting resolve. Reuse the existing half-resolution AO evaluation and full-resolution bilateral resolve. Use sampleable main D32 when its participating raster path is equivalent to the existing camera-depth prepass. Keep the existing opaque-only camera-depth prepass for views with potential Mask coverage or another unproven caster-depth difference. The main D32 always governs Deferred position reconstruction and the later sorted Forward Blend. Preserve paired RGB and depth evidence at both boundaries.

Use the existing material class channel to discriminate receiving from excluded standard IBL surfaces with AO active. Keep record formats, draw order, legacy Off resolve and Blend continuation. The AO-only resolve reads one additional sampled visibility image and modulates the indirect diffuse term. [ADR 0226](../adr/0226-deferred-ambient-occlusion-depth-and-composition.md).

## Architectural impact

ADR 0226 defines the renderer-private record meaning, RenderGraph depth dependency, diffuse-only scheduling and combined admission budget. It supplements ADRs 0223 and 0224 for AO-only views and extends ADR 0225's settled allowance only for AO On. Existing typed Vulkan factories, RenderGraph resource states, Runtime selection, scene schema and renderer threading model suffice.

## Alternatives considered

See [ADR 0226](../adr/0226-deferred-ambient-occlusion-depth-and-composition.md#alternatives-considered) for the coverage, complexity and resource trade-offs.

## Testing and verification

Use the 03 terrace/arcade and 04 bar four-arm path/AO matrix under the frozen Plan inputs. Inspect RenderDoc resource bindings and event IDs for AO depth, main D32, visibility, opaque HDR and composed HDR prior to output. Use fixed synthetic witnesses for Mask holes, visible masked depth, lighting terms, and Blend. Verify exact regression, typed failures, independent capture, resource retirement and Vulkan warning/error counts. Submit raw performance receipts and human image review in the implementation PR. [Verification checklist](../plans/0179-windows-deferred-ambient-occlusion.md#verification-checklist).

## Risks and out of scope

Masked geometry may keep the expensive terrace depth pass active. A 1080p live view can fit while a simultaneous 1080p Deferred capture falls back under the retained peak limit. New AO content, masking policy, effects coexistence, transparent AO and Android Deferred remain separate decisions.
