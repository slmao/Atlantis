# Spec 0180 — Windows Deferred with camera temporal antialiasing

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-11
- **Related Plan:** [Plan 0180](../plans/0180-windows-deferred-temporal-antialiasing.md)
- **Approval:** Atlantis maintainer, 2026-12-11, after design [PR #525](https://github.com/slmao/Atlantis/pull/525) merged. See Plan 0180 for the joint authorization.
- **Related ADR:** [ADR 0227](../adr/0227-deferred-camera-temporal-history.md)

## Summary

Admit the existing camera TAA setting on the Windows Deferred path from
[Plan 0175 Slice 3](../plans/0175-optional-deferred-rendering.md#milestones-and-decision-points),
including views that use the AO path from [Spec 0179](0179-windows-deferred-ambient-occlusion.md).
Reuse camera-depth reprojection on Deferred's opaque linear HDR before the
existing transparent continuation. Forward remains the default path and
TAA remains Off by default.

## Motivation / Problem Statement

At the merge of [PR #524](https://github.com/slmao/Atlantis/pull/524), Runtime
refuses Deferred when the camera requests TAA. The admitted Deferred view
already writes sampleable main D32 with the Opaque and Mask depth winners and
already resolves scene-linear opaque HDR. Forward TAA consumes textures with
these same roles and uses camera matrices for static-world reprojection. The
integration needs to move the Deferred Blend continuation behind the temporal
resolve and keep history valid only across compatible frames. The existing
Forward captures document visible stabilization and early settling residue at
the wheel, railing and awning. [RenderDoc and motion evidence](../images/0170/implementation/README.md)
· [Deferred depth and AO evidence](../images/0179/README.md).

## Goals

- Preserve the existing camera TAA response to rigid camera motion on a
  Windows view that actually renders Deferred, with or without AO.
- Maintain compatible depth, Blend, output and capture behavior and preserve
  both current paths exactly when TAA is Off.

## Non-Goals

Per-object velocity, accumulation of sky or Blend, algorithm retuning,
temporal upscaling, new camera fields, additional Deferred effect combinations,
and Android implementation or validation are outside this slice.

## Requirements

### Functional

| ID | Requirement |
| --- | --- |
| **R1 · Admission and authoring** | On Windows, an otherwise eligible explicit Deferred request with TAA On renders Deferred with active TAA in a continuous view, including when AO is active. Use the existing camera option through Inspector, Apply, Save and reopen, and the existing Runtime path selector. Preserve all other compatibility refusals, including active SSGI, DoF and planar reflection. Record requested and effective route, TAA and AO state, plus a stable refusal reason where applicable. |
| **R2 · Depth and composition** | Reuse the winning sampleable main D32 and opaque linear HDR with the exact current jittered projection. Preserve Mask cutoff and covered depth. TAA consumes opaque color before sorted Forward Blend, which draws once using main D32 read-only. Preserve existing sky, Blend ordering and output behavior through Bloom, exposure, grading, tone mapping and display encoding. AO retains both depth modes, receiver rules and indirect-diffuse-only composition under 0179. Its raster and reconstruction use the same jittered camera, with conservative coverage for every supported jitter phase. |
| **R3 · History and failure** | Preserve the 0170 validity and reset rules. A change of effective rendering path or effective AO that changes the history producer also seeds a fresh unjittered frame. Advance history only on successful submission. On recoverable Deferred preparation refusal, release the partial candidate, restore the whole matching Forward route with the saved effect requests, and use the existing neutral fallbacks when those effects cannot be prepared there. Recover Deferred on a meaningful admission change. An independent single-frame capture uses current color, zero jitter and private scratch. Admission, failure and release of that scratch leave live state and its next history sample intact. |
| **R4 · Motion and image acceptance** | On the frozen 02 scooter and 03 terrace tracks, apply the [Spec 0170 R4 limits](0170-camera-temporal-antialiasing.md#requirements) to both effective paths and both AO states. Use at least 10% motion residual reduction at the wheel and 15% at the railing and awning, at most one added 8-bit luma level of stationary residual, at least 85% settled edge-gradient RMS, and at most 5% of the eighth held frame's tracked pixels exceeding four luma levels from the settled median. Review disocclusions and Blend boundaries for persistent trails. The cut frame and the first frame after reentry match a fresh independent seed in the same effective path. At a matched fixed projection, preserve the 03 contact, protected lighting terms and paving checks of [Spec 0179](0179-windows-deferred-ambient-occlusion.md#requirements). |
| **R5 · Off and regression** | Compare decoded output pixel for pixel with the equivalent pre-change path on both locks with AO Off and On, and with default Forward on the two delivered daytime views. Cover absent, explicit Off and Off after On and reopen. Compare main D32 and pre-output HDR at equivalent Off boundaries on the two locks. A TAA Off frame adds no history allocation, jitter, history scan or temporal graph work. |

### Non-functional

- **R6 · GPU.** At 1920×1080 on the RX 7900 XT reference Windows PC, the
  median paired GPU frame P95 increment for Deferred TAA On versus Off is at
  most **1.25 ms**, the existing Forward TAA allowance, per view and fixed AO
  state. Previous Forward increments were +0.129 ms and +0.269 ms on their
  recorded GPU-busy metric. Report the temporal resolve,
  the single transparent continuation and the whole-frame delta separately.
  Use the fixed sampling in [Plan 0180](../plans/0180-windows-deferred-temporal-antialiasing.md#windows-sampling-budget-and-stop-conditions).
  Run the separate applicable Windows default-Forward formal gate under its
  existing baseline and policy. [Forward TAA performance evidence](../images/0170/implementation/README.md#pc-timing).
- **R7 · Allocation and Vulkan validation.** The actual incremental live
  allocation for Deferred TAA is at most **34 MiB** at 1920×1080, including
  both HDR histories. Allow **106 MiB** settled for Deferred plus TAA, or
  **118/128 MiB** with AO main/filtered depth. Keep the existing **144 MiB**
  combined peak and the existing settled limits for TAA Off. Verify actual
  allocation and release across steady views, resize, fallback and independent
  capture. Require clean Vulkan Validation Layers on the affected paths.

## Proposed Design

Make history readiness part of Deferred admission before committing material
and target changes. Render Opaque/Mask, AO if requested, and Deferred lighting
through their existing dependencies. Use the existing TAA resolve on that HDR
and main D32. Use the Deferred view's existing continuation target for sorted
Blend. A capture with one cold frame uses the existing unjittered current-color
chain. [ADR 0227](../adr/0227-deferred-camera-temporal-history.md) defines the
ownership, graph and budget rules.

## Architectural Impact

[ADR 0227](../adr/0227-deferred-camera-temporal-history.md) records Deferred
history admission, the location of the temporal stage relative to Blend, and
its extension to the Windows allocation ledger. Use current RHI factories and
RenderGraph states. Scene data, public selection, module boundaries and
dependencies stay as they are.

## Alternatives Considered

Resolving final color after Blend would associate foreground color with the
opaque surface behind it. A separate motion target would widen the frame
contract for camera motion that existing matrices and main D32 describe. The
ADR records the alternatives for sharing output and capture resources.

## Testing & Verification Plan

Use the ordered checks and fixture definitions in [Plan 0180](../plans/0180-windows-deferred-temporal-antialiasing.md)
and the [testing strategy](../process/testing-strategy.md). Capture real
RenderDoc bindings and actual path receipts. Validate graph scheduling,
history resets, partial failure, images and allocation before timed runs.

## Risks & Open Questions

- AO casters near viewport bounds need conservative culling for the jitter
  range. A mismatched depth source can cause unstable visibility or accept
  history from behind a Mask edge.
- An admitted live view near the combined cap can leave insufficient room for
  an independent full-size capture. Review the proposed cold-capture path and
  acceptance of the existing Forward fallback or capture-failure contract.
- Prior Forward timings and AO measurements informed the approved 1.25 ms
  and allocation limits. Deferred TAA still needs measurement on the
  implementation candidate.

## Out of Scope / Future Work

The remaining post-effect combinations follow separate decisions under
[Plan 0175](../plans/0175-optional-deferred-rendering.md).
