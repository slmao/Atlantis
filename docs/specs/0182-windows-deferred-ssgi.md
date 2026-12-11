# Spec 0182 — Windows Deferred with screen-space diffuse indirect lighting

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-11
- **Related Plan:** [Plan 0182](../plans/0182-windows-deferred-ssgi.md)
- **Approval:** Maintainer joint approval and design merge confirmed on 2026-12-11 in [PR #529](https://github.com/slmao/Atlantis/pull/529).
- **Related ADR:** [ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md)

## Summary

Admit the existing camera SSGI setting on eligible Windows Vulkan Deferred
views as a separate [Plan 0175](../plans/0175-optional-deferred-rendering.md)
Slice 3 delivery. Reuse the three material records and authoritative D32.
Trace the current opaque scene and compose the diffuse correction before the
existing TAA and transparent continuation.

## Motivation / Problem Statement

The Windows path integrated through [PR #528](https://github.com/slmao/Atlantis/pull/528)
falls back to Forward with `effect-ssgi` whenever the camera requests SSGI.
Spec 0171 has measured local bounce at the 02 menu and 04 bar fascia, with a
bounded response on bright controls. The existing Deferred resolve has the
material, depth, and diffuse lighting inputs needed to support this effect.
The Forward SSGI auxiliary records are produced by Forward material draws.
A Deferred view needs its own source for those quantities and a budget that
also covers AO and TAA. [Forward evidence](../images/0171/implementation/README.md)
· [Current refusal](../../src/runtime/src/deferred_frame.cpp).

## Goals

- Run explicit Deferred with SSGI and the existing optional AO and TAA.
- Preserve Spec 0171's signed diffuse replacement, donor and receiver rules,
  screen-exit fallback and temporal behavior.
- Keep the existing camera field, authoring, default Forward selection and
  default SSGI Off output. Bound and report live and screenshot allocations.

## Non-Goals

New authoring controls, GBuffer attachments or formats, GI history, motion
vectors, new ray techniques, multiple bounces, indirect specular, transparent
GI, Deferred interoperability with planar reflection or with the SSGI + DoF
combination, and Android validation are outside this Windows slice.

## Requirements

### Functional

| ID | Requirement |
| --- | --- |
| **R1 · Admission and authoring** | The existing `Camera.screenSpaceDiffuseGi` setting controls an eligible Windows Deferred view. It survives Apply, Save, reopen and active-camera switching, and follows the scene camera under a viewport pose override. Explicit and default Forward keep their established behavior. Planar and simultaneous SSGI + DoF retain the existing compatible Forward route. Report requested and effective route, effects, extent and downgrade reason. |
| **R2 · Inputs and composition** | Use the winning main D32 and material class for opaque and Mask coverage, with depth-derived geometric normals for trace and rejection. Use the recorded shading normal and realized material/lighting inputs to evaluate the diffuse response and the diffuse fallback used by Deferred. Apply material and screen AO once according to the existing eligible diffuse term. Preserve protected lighting and apply the Spec 0171 signed bounded correction to opaque HDR, before optional TAA, a single Blend continuation and shared post-processing. Invalid, excluded and zero-confidence pixels return their incoming HDR exactly. TAA uses the same current projection and existing history. History or displayed colour cannot feed the trace as a donor. |
| **R3 · Picture** | At 1920 × 1080 use the locked 02 menu and 04 bar fascia and their bright controls. For each receiver keep the 0171 floor of at least 10% of pixels in the frozen receiver box with an absolute HDR Y correction exceeding 1% of that sample box's median Off Y and above Off repeat noise. Keep the corresponding bright control mean Y change within 3%. Retain menu legibility and wood grain on review. Use controlled donor motion, blocker, negative IBL replacement, material/AO combination, Mask cutoff and excluded surfaces to prove the correction's meaning. Require exact HDR RGB on isolated zero-confidence, clear sky, nonreceiving passthrough, pure mirror and black-base emission controls. Verify sharp, correctly depth-tested Blend with its existing shading. |
| **R4 · Motion and history** | Run the existing 02 and 04 side slide, held pose, donor-exit and cut controls. With TAA Off, a fully uncovered no-hit sample matches same-pose fallback within one linear half-float ULP and the correction cannot cross a rejected edge. With TAA On, hold frame 8 must meet the 0171 four-luma-level / 5% criterion against the last-eight-frame median. A cut or effective route, AO or SSGI change resets to the unjittered current frame. Check both AO depth modes without sharing the filtered depth with SSGI or TAA. |
| **R5 · Failure and screenshot isolation** | Stage and admit resources before publishing the route and graph. When only GI fails, release its partial allocations and use the otherwise eligible Deferred frame with SSGI effectively Off and the authored request intact. Keep already admitted AO/TAA. Common Deferred admission failures retain the full Forward fallback. Recover on a meaningful retry boundary. An independent cold screenshot may admit its own SSGI, downgrade, or fail within the budget. Screenshot success or failure leaves the next live history, route, descriptors and pixels unchanged. |
| **R6 · Off compatibility** | Match pre-change main decoded RGB exactly on 02, 04 and the delivered daytime corner and terrace, using the same effective path and temporal phase. Compare representative opaque HDR and D32 as well. Absent, explicit, restored and reopened Off select the existing path. Off adds no SSGI draw classification, image or graph work. |

### Non-functional

- **R7 · GPU.** At 1080p on the RX 7900 XT, propose median paired whole-frame
  GPU p95 increment of at most **+2.50 ms** in each group defined by Plan 0182.
  Report the trace and composition stages separately. Run the independent
  applicable Windows default-Forward gate under the original profile and policy.
- **R8 · Memory and Vulkan.** Propose **22 MiB** of actual incremental live GI
  image allocations and a **152 MiB** combined peak for the Deferred SSGI
  lifetime. Ordinary Deferred ownership keeps the existing **144 MiB** peak.
  Retained, staging, resize and private capture resources use the typed ledger
  in ADR 0229. Record actual padded allocations, partial releases and the peak.
  Vulkan Validation Layers must run clean on the relevant live, headless,
  resize, odd extent, fallback and capture routes.

## Proposed Design

Reuse the inputs from Deferred opaque lighting and the existing SSGI trace and
bilateral filter. Evaluate the diffuse quantities from the same records and
camera constants used by the resolve. Let only the resulting opaque HDR feed
optional TAA and continue Blend through its existing target. Reuse the
transaction and screenshot isolation model with the proposed allocation bound.
[ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md).

## Architectural Impact

[ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md) records the Deferred
SSGI producer/consumer contract and Runtime lifetime. No public configuration,
scene schema, RHI interface, attachment contract or dependency changes are
proposed. Vulkan remains the only backend in this slice.

## Alternatives Considered

Additional resolve outputs, history colour as the donor, and a material redraw
are compared in [ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md#alternatives-considered).

## Testing & Verification Plan

[Plan 0182](../plans/0182-windows-deferred-ssgi.md) maps the requirements to the
locked shots, Vulkan checks, image regression and approved sampling protocol.

## Risks & Open Questions

The 02 menu was close to the 0171 coverage floor. Half-float material records
and screen-edge coverage can change the correction. The unchanged 04 capture
fixture has four fills and no environment. Its bounce can brighten physically
while the Unity result darkens against a different fallback. The supplemental
04 IBL fixture is a separate coexistence witness. The proposed 152 MiB cap
trades a bounded allocation increase for admitting the 1080p combination.

## Out of Scope / Future Work

Admission of Deferred SSGI with DoF or planar reflection and any further GI
algorithm or resource-lifetime changes require their own review.
