# Spec 0177 — Windows opaque Deferred prototype

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-09
- **Parent:** [Plan 0175, Slice 2A](../plans/0175-optional-deferred-rendering.md), approved and merged in [PR #515](https://github.com/slmao/Atlantis/pull/515)
- **Related Plan:** [Plan 0177](../plans/0177-windows-opaque-deferred-prototype.md)
- **Approval:** Maintainer joint approval and design merge in [PR #518](https://github.com/slmao/Atlantis/pull/518).
- **Related ADR:** [ADR 0222](../adr/0222-windows-opaque-deferred-probe.md)

## Summary

Measure a Windows Vulkan Deferred prototype for standard opaque and Alpha Mask metallic-roughness PBR. Compare it against a matched opaque Forward control on two locked Bistro views and one fixed local-light stress fixture. Use scene-linear HDR, exact visibility and measured frame cost to decide whether to propose Slice 2B.

## Motivation / Problem Statement

Slice 1 delivered shared PBR arithmetic and an ordered three-HDR RenderGraph/RHI scope. [Spec 0176](0176-shared-surface-three-color-contract.md) and its [implementation](https://github.com/slmao/Atlantis/pull/517) provide those contracts. The [Bistro stage audit](../images/0175/README.md) supplies the image and material starting points. Billboard cutouts, normal decoding, shadow edges and depth reconstruction can change the opaque result. On performance, the 02 scene's 59 point slots have zero intensity and the 04 scene has four positive fills. Neither establishes the trade-off when many finite-range lights actually reach the same surface.

## Goals and scope

- Use a private Windows test executable to compare one opaque Deferred frame with the same workload rendered by Forward. Both use the normal Runtime scene extraction, CPU point-light lists and Windows presentation.
- Use standard PBR Opaque and Mask, including the existing normal, packed metallic/roughness, material occlusion and emissive inputs. Reuse directional and selected-point shadows, environment lighting and sky/clear behavior.
- Export three material images, D32 and opaque scene-linear HDR. Use matched Atlantis inputs for acceptance and the Unity DX11 captures for stage-level attribution.
- Keep ordinary Runtime, Editor and published/headless capture on Forward. Production selection, opaque passthrough for other material families, Blend continuation, post-processing coexistence, resize/capture retirement policy and Android admission belong to later slices.

## Requirements

| ID | Requirement |
| --- | --- |
| **R1 · Isolation and admission** | The prototype is explicitly built and run on Windows in the test configuration. Its fixed fixtures and modes use the private boundary in ADR 0222. Require sampleable D32, the ordered RGBA16F scope and compatible pipelines before recording. Record a refused attempt for missing capabilities, resources or a non-whitelisted opaque material. Both comparison arms omit Blend color draws. Keep production binaries, scene data, path selection and Forward defaults free of the probe. |
| **R2 · Opaque records and lighting** | Reuse the existing vertex transforms, opaque order, depth compare and Mask cutoff. The three records and D32 share one winning fragment. Resolve at pixel centers from D32, sample records without interpolation and match current clustered masks, ascending light order, finite range, directional/point shadow behavior, analytic fog and environment response. Preserve baked material AO placement. Use the same scene lighting, exposure, camera and mesh inputs on both arms. |
| **R3 · Atlantis parity** | Require bitwise-equal full-frame D32 and zero mismatched covered pixels, including Mask edges. Verify class and equal-depth winner in the synthetic case. Exact tags and zero auxiliary clear values follow ADR 0218. On controlled samples require every scalar to match the reference binary16 packing to within one half-float ULP and decoded world normals to be within 0.35° of the source normal. In each registered interior sample box, for reference linear Y ≥0.02 require median relative Y error ≤1% and P95 ≤3%. For Y <0.02 require absolute Y error P95 ≤0.002. For a matched basic presentation, require full-frame P99 of the largest absolute RGB8 channel difference ≤2 codes. Preserve first differences, edge maps and outliers for review. Use exact RGB8 equality for ordinary Forward regressions. |
| **R4 · Attribution** | Compare registered Atlantis material, depth and opaque HDR stages first. Then decode the corresponding Unity material records and use the last verified opaque lighting output before transparent color or post-processing, accounting for its format and pre-exposure. Include scooter paint and paving plus bar wood and the white plate. Distinguish measured record quantization, position/lighting discrepancies and discrepancies already present in the material inputs. Record the evidence and uncertainty for other lighting contributors. Unity is a visual and attribution reference. Atlantis Forward defines the thresholds. |
| **R5 · Cost and continuation decision** | On the RX 7900 XT compare 02, 04 and the Plan's fixed 48-active-point fixture under the approved budget. Report G-buffer write, resolve, full submitted-frame GPU P95, CPU active P95 and actual incremental device allocations. One settled 1080p view must use ≤72 MiB extra. The paired median GPU P95 delta must be ≤+0.50 ms and CPU active P95 delta ≤+0.20 ms on each Bistro view. A recommendation to start Slice 2B requires R1–R4, those budgets, and a stress GPU P95 saving of ≥0.50 ms and ≥8% by paired medians with all five pairs favoring Deferred. Treat this as evidence to review 2B. Its release budget includes Blend and post stages that this experiment does not price. Follow the repository applicability gate for the default Forward implementation candidate. |

For R3, use linear Rec.709 Y and compare registered patches at identical pixel coordinates. Record both HDR alpha planes. The opaque prototype uses occupied resolve alpha 1, and coverage is established by D32 and the class tag. Its RGB thresholds cover the rendered color. Alpha semantics for later Blend composition remain a 2B decision.

## Proposed design

Write Surface, Shading and Payload in the ordered RGBA16F scope from Spec 0176, with writable D32. Consume them in one fullscreen lighting pass. A fixed presentation transform makes the paired window measurable while keeping the authoritative image boundary before transparent color and post-processing. ADR 0222 specifies the test ownership and bindings.

## Architectural impact

[ADR 0222](../adr/0222-windows-opaque-deferred-probe.md) defines the build-private Runtime/Renderer seam, record and resolve ownership and experimental failure behavior. It applies [ADR 0218](../adr/0218-deferred-opaque-records-and-forward-continuation.md), [ADR 0219](../adr/0219-deferred-render-path-admission.md), [ADR 0220](../adr/0220-ordered-three-hdr-attachment-contract.md) and [ADR 0221](../adr/0221-shared-standard-pbr-surface-evaluation.md). The prototype uses existing RHI, graph and profiler capabilities.

## Verification and risks

[Plan 0177](../plans/0177-windows-opaque-deferred-prototype.md) maps the paired evidence, synthetic controls, Vulkan validation and stop conditions to the requirements. D32 reconstruction can move shadow taps near comparison boundaries. FP16 can move sharp highlights and IBL lookup directions. The fixed stress fixture measures this light layout and material mix. A future release needs its own representative full-pipeline measurements.
