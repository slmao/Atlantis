# Spec 0178 — Windows Deferred frame integration

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-09
- **Parent:** [Plan 0175, Slice 2B](../plans/0175-optional-deferred-rendering.md)
- **Related Plan:** [Plan 0178](../plans/0178-windows-deferred-frame-integration.md)
- **Approval:** Maintainer joint review in [PR #520](https://github.com/slmao/Atlantis/pull/520).
- **Related ADRs:** [0223](../adr/0223-windows-deferred-view-admission.md), [0224](../adr/0224-deferred-frame-continuation.md), [0225](../adr/0225-deferred-allocation-budget.md)

## Summary

Promote the Windows opaque experiment to an optional scene frame path. Keep Forward as the startup default. An admitted Deferred view uses the existing Forward transparency and post-processing behavior, and a view that cannot admit Deferred retains the requested scene and renders through Forward.

## Motivation and evidence

[Slice 2A](../images/0177/README.md), merged in [PR #519](https://github.com/slmao/Atlantis/pull/519) at `cde828cc`, demonstrated exact D32 and coverage on 02, 04 and 48 lights. The RGB8 maximum-channel error P99 was 2, 1 and 1 codes. On the RX 7900 XT the paired GPU span P95 deltas were −0.141, −0.344 and −3.184 ms. The stress layout saved 48.08% and all five pairs favored Deferred. Actual additional 1080p image allocation was 48.09 MiB. Those runs ended with a basic output transform and omitted Blend and the optional post chain. Slice 2B must measure their complete cost and test material and resource changes that the fixed-view executable did not exercise. The recorded Forward gate FAIL, exit 4, was accepted for #519.

## Goals

- Expose an explicit Windows Runtime and product Editor launch choice with an observable effective result.
- Ship the established standard opaque material records alongside tagged Forward-shaded opaque draws, followed by ordinary sorted Blend and supported camera looks.
- Admit views and independent captures within a bounded allocation budget. Keep the complete Forward path available on recoverable refusal.

## Requirements

| ID | Requirement |
| --- | --- |
| **R1 · Selection and admission** | Windows accepts `--render-path forward\|deferred` on scene launch and paired benchmark runs. The product Editor forwards the option when it owns the child Runtime. The default is Forward. An effective path and a stable reason are visible for the window, standalone/Editor capture and Windows headless integration through the same Runtime policy. Legacy scene/save/apply and wire payloads are unchanged. A missing capability, an oversized or incompatible view, an unavailable variant, an allocation refusal or an exceeded budget yields complete Forward at the view boundary. Apply, camera/viewport change, resize, recovery and teardown follow [ADR 0223](../adr/0223-windows-deferred-view-admission.md). Default and explicit Forward bypass Deferred preparation and GPU work. |
| **R2 · Opaque ownership and composition** | PbrDirectLit Opaque and Alpha Mask use the 2A records when their realized contract is supported. Built-in materials outside that set use their eligible Forward color variant and own depth in the same opaque draw order. An unavailable compatible variant gives whole-view Forward. Preserve Mask coverage and tie winners. Use unchanged sorted Forward Blend with read-only authoritative D32 and fog and shadow behavior consistent with the same Forward view. Bloom, exposure, shadow grading and 3D look LUT run at their existing stages. A view with active screen-space AO, SSGI, TAA, DoF or an authored active planar receiver uses Forward and keeps those settings. [ADR 0224](../adr/0224-deferred-frame-continuation.md) specifies the stage boundaries and HDR alpha. |
| **R3 · Image acceptance** | Compare same-input Forward and Deferred at 1920×1080 on 02 and 04 and the fixed 48-light stress layout, including opaque HDR before Blend, composed HDR before Bloom/output, and final RGB8. Require bitwise D32 parity and exact coverage and synthetic depth-tie and Mask winners. In each protected sample box require linear Rec.709 Y median relative error ≤1% and P95 ≤3% where reference Y ≥0.02, and absolute error P95 ≤0.002 below it. Full-frame maximum-channel RGB8 error P99 is ≤2 codes. Save the worst pixels and edge maps for human review. Verify unoccluded and occluded Blend with known ordering, and equality of its declared coverage in the synthetic controls. Default, explicit and fallback Forward must be pixel-exact against the matching legacy Forward output at deterministic inputs. Check both delivered daytime shots and same-effect Forward controls, using matched history where an effect needs it. |
| **R4 · Windows cost** | On RX 7900 XT, paired median whole-frame GPU P95 delta is ≤+0.50 ms and paired active CPU P95 delta is ≤+0.20 ms on each of 02 and 04. The fixed 48-light layout must save ≥0.50 ms and ≥8% by paired medians with all five pairs favoring Deferred and the same image acceptance. Include shadow producers, material writes, resolve, the Blend copy/draw when used, common Bloom/output and intervening GPU work. The extra app-managed device allocations at 1920×1080 are capped at 72 MiB for one settled view and 144 MiB with one independent capture or one retiring view. Count actual padded allocations per [ADR 0225](../adr/0225-deferred-allocation-budget.md). The stock Windows performance gate runs against the existing baseline and policy when applicable. |

## Proposed design

Runtime admits a full bundle before frame recording and borrows it into the existing Renderer graph. The graph writes one material-record set and resolves one opaque HDR. It either hands that image to the common chain or copies it once before drawing the Forward Blend list. Capture makes an independent admission decision from the same launch request, authoritative camera and saved settings. It can return a Forward capture while the live view stays Deferred. The Editor reads the decision in its existing Runtime log.

## Architectural impact

[ADR 0223](../adr/0223-windows-deferred-view-admission.md) specifies the launch and prepared-view ownership seams and how to exchange pipelines within existing descriptor limits. [ADR 0224](../adr/0224-deferred-frame-continuation.md) specifies one mixed opaque owner, the read-only-depth Blend handoff and the common output boundary. [ADR 0225](../adr/0225-deferred-allocation-budget.md) specifies the narrow RHI factory budget and accounting extension. These decisions refine [ADR 0218](../adr/0218-deferred-opaque-records-and-forward-continuation.md) and [ADR 0219](../adr/0219-deferred-render-path-admission.md) for this slice. [ADR 0220](../adr/0220-ordered-three-hdr-attachment-contract.md), [ADR 0221](../adr/0221-shared-standard-pbr-surface-evaluation.md) and the private experiment [ADR 0222](../adr/0222-windows-opaque-deferred-probe.md) remain applicable.

## Verification and review questions

[Plan 0178](../plans/0178-windows-deferred-frame-integration.md) defines the fixtures, PC protocol, stop conditions and evidence. Review the bounded extra HDR copy, the settled pipeline exchange when the path changes, and the independent capture budget. Assess the original performance verdict on the implementation candidate separately from the opt-in A/B.

## Out of scope

Android continues on Forward. Android measurements and enablement, screen-effect coexistence under Deferred, hardware-based automatic selection, a persisted scene/Editor setting, live switching by request, a general headless Runtime CLI, new BRDFs and new RenderGraph attachment semantics are future work.
