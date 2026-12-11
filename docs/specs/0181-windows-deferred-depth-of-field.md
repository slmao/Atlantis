# Spec 0181 — Windows Deferred with camera depth of field

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-11
- **Related Plan:** [Plan 0181](../plans/0181-windows-deferred-depth-of-field.md)
- **Approval:** Atlantis maintainer, 2026-12-11, after design [PR #527](https://github.com/slmao/Atlantis/pull/527) merged. See Plan 0181 for the joint authorization.
- **Related ADR:** [ADR 0228](../adr/0228-deferred-depth-of-field-composition-and-budget.md)

## Summary

Admit the existing far depth of field on eligible Windows Deferred views,
including when AO and TAA are active. This is a separate effect coexistence
slice of [Plan 0175](../plans/0175-optional-deferred-rendering.md#milestones-and-decision-points).
The effect uses [Spec 0173](0173-camera-depth-of-field.md)'s camera settings,
shader and image criteria. Forward and camera DoF Off remain the defaults.

## Motivation / Problem Statement

On main `640308e6`, an active DoF request selects Forward through `effect-dof`.
Deferred already supplies sampled main D32 and scene-linear opaque HDR. Its
transparent continuation is declared ahead of the existing DoF node, so
removing the refusal alone would feed composed color to DoF. The live path
also needs room for a separate gather output alongside AO and the pre-DoF
history. The 0173 close-up demonstrates a useful background change while
preserving the focused paint highlight. [Forward image evidence](../images/0173/implementation/README.md#picture-and-persistence)
· [Deferred TAA allocation receipts](../images/0180/windows-validation.json).

## Goals

- Use the established far-focus effect in Deferred with one transparent
  continuation and pre-DoF temporal history.
- Preserve the authored setting, safe resource fallback, deterministic
  capture and pixel-exact Off behavior.

## Non-Goals

Near defocus, aperture changes, altered tap or depth rejection weights,
blurred transparent surfaces, new lens/schema fields, additional Deferred
effect combinations, and Android implementation or validation are outside
this Windows slice.

## Requirements

### Functional

| ID | Requirement |
| --- | --- |
| **R1 · Admission and authoring** | Eligible explicit Deferred views with active 0173 DoF use Deferred, including with AO and TAA. Use the existing camera Inspector, Apply, Save, reopen, and Runtime selector. Retain existing compatibility refusals for active SSGI and planar reflection. Record actual route, requested and effective effects, and stable refusal reason for each tested view and capture. |
| **R2 · Composition** | Read sampled main D32 and opaque linear HDR after Deferred lighting and optional TAA. Use the existing far gather, then one sorted Forward Blend continuation as needed, then Bloom and the shared output stages. TAA history contains opaque HDR before DoF. AO retains its 0179 eligibility and either depth mode. DoF uses the authoritative depth, including Mask winners, and the existing current-texel reconstruction for every supported jitter phase. |
| **R3 · Image acceptance** | Within each actual path, the 691×343 close-up DoF Off/On pair meets [Spec 0173 R3](0173-camera-depth-of-field.md#requirements). Both far boxes lose 15–30% normalized linear-HDR Sobel strength and stay within 1% mean-Y change. The focused 7×7 paint box and valid focus-side handlebar samples keep exact HDR RGB with TAA Off. Taps at least 18% closer give zero background contribution in the controlled depth edge. Review residual fringe, transparent edges and silhouettes in the all-on motion comparison. |
| **R4 · Lifetime, fallback and capture** | Use the 0178 whole-view transaction and the 0180 history reset rules. Settle old owners before reclaiming their bytes. On a Deferred DoF setup refusal, try the compatible Forward path with the authored requests intact. A DoF-only shortage preserves other prepared effects and permits ordinary Forward's neutral DoF fallback when needed. Reenter on a meaningful compatibility or resource change. Independent one-shot captures are cold, own private scratch and preserve the next live history and viewport result on success or failure. |
| **R5 · Off and persistence** | Preserve existing lens values and zero-radius behavior. Compare decoded RGB against matching baseline inputs and temporal phase on the original close-up and the five 1080p NoDOF fixtures. Include the previously delivered day corner and terrace in default Forward. Test absent, explicit Off and Off restored after an On save/reopen. Off adds no DoF image, graph work or depth requirement. |

### Non-functional

- **R6 · GPU.** Proposed 1080p RX 7900 XT bound of **+1.25 ms** for the
  median of paired whole-frame GPU P95 DoF On–Off differences in each of
  the two Deferred conditions in [Plan 0181](../plans/0181-windows-deferred-depth-of-field.md#windows-sampling-budget-and-stop-conditions).
  Include Blend and common post in the interval. Report the gather and
  continuation separately. Run the independent applicable Windows formal
  gate under the original baseline and policy.
- **R7 · Allocation and Vulkan.** Proposed incremental live DoF cap of
  **17 MiB** at 1080p for one actual RGBA16F allocation. Extend the previous
  settled allowance by up to this amount within the existing **144 MiB**
  combined peak. Count partial, replacement, retired and independent capture
  allocations under the existing rules. Validate all-on live admission on
  the RX 7900 XT with the stated pressure fixture and clean Vulkan Validation
  Layers. Report peak with a successful capture and with budget refusal.

## Proposed Design

Place the existing gather after the optional temporal resolve and ahead of
the Deferred transparent continuation. In Runtime, stage the DoF image after
the settled displaced depth has been released. For independent screenshots,
borrow the capture's own main depth and keep the effect order on its cold
current color. [ADR 0228](../adr/0228-deferred-depth-of-field-composition-and-budget.md).

## Architectural Impact

[ADR 0228](../adr/0228-deferred-depth-of-field-composition-and-budget.md) records
the graph dependency, staged depth ownership, and the DoF extension to the
existing live/scratch allocation ledger. Renderer keeps its current RHI,
RenderGraph and shader contracts. Runtime owns and accounts for the resources.

## Alternatives Considered

Composing Blend first would blur color against unrelated opaque depth. A
second continuation or separate sampled depth would repeat resources that
Deferred already owns. The ADR compares staging the gather allocation with
raising the peak limit or refusing the 1080p combination.

## Testing & Verification Plan

Use the controlled captures, fallback and persistence tests, Vulkan validation
and approved timing sequence in [Plan 0181](../plans/0181-windows-deferred-depth-of-field.md)
and the [testing strategy](../process/testing-strategy.md).

## Risks & Open Questions

- Based on published allocations, staging leaves about 3.14 MiB under the
  144 MiB cap for the representative 1080p all-on live transition. Actual
  padding and additional retained ownership determine admission.
- At the same extent, a live admitted view can still leave too little room
  for an independent screenshot. Review the expected isolated fallback
  and failure cases and the proposed timing budget.

## Out of Scope / Future Work

Remaining Deferred effect combinations use their own slices under
[Plan 0175](../plans/0175-optional-deferred-rendering.md).
