# ADR 0219 — Deferred path selection, admission and fallback

- **Status:** Proposed
- **Date:** 2026-12-08
- **Deciders:** Atlantis maintainers
- **Acceptance:** Pending
- **Related Spec:** [Spec 0175](../specs/0175-optional-deferred-rendering.md)
- **Related ADR:** [ADR 0218](0218-deferred-opaque-records-and-forward-continuation.md)

## Context

A saved Bistro scene is shared by the Editor, Runtime and capture. Backend capability, view extent, resident memory and enabled effects determine whether a Deferred frame is possible. Storing a hardware-dependent path in the scene would create ambiguous reload and fallback semantics. On Android, the existing Vulkan renderer admits dynamic rendering through core or extension support and favors narrow resource footprints. Desktop wins alone do not establish a mobile benefit.

## Decision

1. **Launch request.** Runtime's composition root passes `Forward` or `Deferred` from a process-level `--render-path forward|deferred` into `BootstrapConfig`. Forward is the absence/default. A product Editor launch option forwards the same explicit process argument when it starts the child Runtime; applying it restarts that child. Standalone capture and headless use the same bootstrap policy. No persistent camera field, scene format migration, wire protocol or live per-frame path API is required in v1.
2. **Effective view.** Runtime owns admission, allocation and retirement, and records requested/effective path and a stable reason at startup and on changes. Check Windows v1 scope, sampleable D32, three color outputs, actual sampled/color format support for RGBA16F, sampler/attachment limits, first-release pixel area up to 2,073,600, pipeline/variant availability, enabled effect restrictions and memory budget before recording the chosen branch. Core Vulkan guarantees include four color attachments and sixteen per-stage samplers; check physical format support and engine-side layout admission independently. Report failures such as platform, extent, effect, variant, format or allocation. The explicit Forward path bypasses Deferred probing, pipelines, allocations, and graph nodes.
3. **Atomic fallback.** Build and acquire a complete per-view record set. At an existing frame boundary, publish the set or select the intact Forward path for the whole view before graph recording. Use existing in-flight retirement; a screenshot gets isolated resources, and if its combined allocation would exceed policy it records its own Forward receipt without changing the live view. Retire a prior Deferred context after its owning submission settles. Reevaluate on view resize, scene apply/reload or changed compatibility; rate-limit diagnostics by state change. Include effective path in the existing temporal compatibility key once coexistence is admitted, so histories cannot cross changes in lighting or fallback mode.
4. **Platform rollout.** Windows ships the first optional route. Android stays Forward, with shared code still compiling and no Deferred runtime/package requirements. Any mobile enablement is approved separately after capability receipts and measured memory/thermal behavior on shipped hardware. The compact or tile-local option may use a later reviewed binding contract; the Windows path assumes no tile-local retention, transient laziness or subpass merge. Keep Headless and Windowed on the same Renderer and Vulkan backend.

[Vulkan required limits](https://docs.vulkan.org/refpages/latest/refpages/source/Required_Limits.html) · [Khronos tile-based rendering guidance](https://github.khronos.org/Vulkan-Site/guide/latest/tile_based_rendering_best_practices.html)

## Consequences

- Switching the requested path leaves authoring and assets intact. Operators can identify compatibility fallback instead of treating a Forward result as a Deferred sample.
- Some existing effects make a whole view Forward in the first release, and high-resolution Windows views outside the explicit area limit do the same. Deferred and capture resources have separate lifetimes; allocation and GPU cost are visible to review.

## Alternatives considered

- A camera field would allow different paths within one scene, but it would widen serialization and editor contracts before capture/lifetime behavior is proven.
- Automatic selection by GPU or light count would obscure controlled comparisons and could switch a history-active view unpredictably. Keep opt-in deterministic until performance across representative workloads supports a separate decision.
- Shipping the desktop layout on Android would make the copied Blend path alone carry 28.13 MiB at 720p before alignment. Hold mobile enablement until a separately validated path fits the accepted memory and thermal budgets.
