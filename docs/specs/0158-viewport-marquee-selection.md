# Spec 0158 — Viewport Marquee Selection V1

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-11-29
- **Approval:** J1–J4 approved in [recorded joint approval of 83add59e](https://github.com/slmao/Atlantis/pull/479#issuecomment-7258049513).
- **Related Plan:** [Plan 0158](../plans/0158-viewport-marquee-selection.md)
- **Related ADR:** [ADR-0200](../adr/0200-hosted-viewport-marquee-query.md) (Accepted)
- **Baseline:** `dff665fa`, the maintainer merge of [PR #478](https://github.com/slmao/Atlantis/pull/478).

## Summary and motivation

Build one existing Editor selection by dragging a rectangle over the embedded Windows viewport. The current viewport selects the nearest mesh hit or a camera/light marker. Dragging instead orbits or manipulates a Gizmo. [Spec 0106](0106-scene-multiselect-batch-edit.md) already owns the ordered selection and common-property Inspector. [Spec 0107](0107-multi-object-gizmo.md) already moves a selected set in one authoring transaction with grouped Undo/Redo. Marquee needs an explicit gesture and a bounded set query. It can publish through those existing paths.

## Requirements and proposed design

### R1 — Match projected mesh centers

For each live baked Renderable eligible under the hosted viewport's [visibility and picking policy](0136-viewport-visibility-picking.md), take the midpoint of its retained mesh-local axis-aligned bounds, transform it by its live Runtime world matrix and project it using the verified viewport camera and drawable extent. Select it if that center is inside the near/far and screen clip bounds and the normalized rectangle. Treat rectangle edges as inclusive in physical child-client pixels. Camera and light markers and nodes without retained usable mesh geometry are outside the candidate set. Nodes are considered individually, including multiple mesh nodes under one parent.

A partially in-frame object counts when its center is inside the rectangle, even if some of its mesh is outside. A visible edge without an included center does not count. Occlusion does not reject a matching center, including when an object is fully covered. The affordance and tooltip describe **Mesh centers · includes occluded objects**. Hidden nodes or descendants hidden through the existing policy, pick-locked nodes and nodes outside the active isolation keep set are excluded independently of occlusion. No alpha, depth-buffer or raster coverage tests run. A large mesh such as the floor can be selected if its center qualifies. The existing pick lock is the way to exclude it while keeping it visible.

### R2 — Own one forwarded gesture

Add a discoverable **Box Select** tool beside the viewport's tools, with an accessible compact entry reachable through **More** if space requires it. Arming is one-shot and does not change selection. The next unmodified left press inside the settled drawable begins a rectangle after the existing drag threshold. In the armed mode the left drag takes precedence over Gizmo handles and point picking. In ordinary mode, pointer gestures keep their existing priority, including single/group Gizmo, orbit, wheel, point picking and Assets placement. Do not arm while a draft, edit gesture or conflicting modal/tool is active. Activating the affordance must respect existing draft focus protection.

Show the rectangle immediately during movement, clipped to the drawable in physical pixels. Use an Editor-owned, non-activating, input-transparent native preview over the existing child rather than drawing the rectangle into Runtime output. Keep Runtime capture and event forwarding. An in-bounds release after the threshold submits one query, clears the rectangle and disarms. A short click or release outside the drawable cancels. Esc, actual capture loss before release, focus loss, resize or DPI change, teardown, a conflicting tool or a competing mouse button or wheel cancel. Consume the canceled gesture's tail so it cannot pick, orbit or commit a Gizmo drag. An ordinary capture-loss notification after a forwarded valid release does not cancel its query. The next separate gesture follows its own rules. The preview owns no focus or capture.

### R3 — Publish one verified replacement

At arm/press and release, require the current document and an available, settled hosted view. Admit a proven matching startup projection or a confirmed Apply projection. If the document has edits absent from the displayed projection, ask the user to settle Apply before retrying. Tie the gesture and reply to the Editor session, document identity and revision represented by the projection, scene generation, presented visibility revision, camera/extent, selection intent and gesture. [ADR-0200](../adr/0200-hosted-viewport-marquee-query.md) defines the shared read and its coherent Runtime observation. Recheck the latest Worker and UI context at consumption. On a newer selection or competing gesture, projection swap, policy change, unverified document/projection, or malformed, failed or late reply, keep the selection and show a retry reason when the action is still current. No automatic retry. Use a stable camera as in [0109](0109-viewport-navigation.md), with other clients free to change the view after the last verified sample.

Publish one ordered replacement using current document tree order and verified node incarnations. A valid empty rectangle clears selection. A 65th match refuses the whole operation and asks for a smaller box. Refusal or cancellation preserves the original selection, active draft and edit history. Keep Hierarchy filters and the existing rules for selected items hidden by search. One selection update drives the Hierarchy, Inspector and viewport outline. Marquee adds no authoring transaction, Apply, Undo record or [0157](0157-selection-history.md) single-node visit, even if its result contains one node. An explicit group move afterwards follows 0107, including one Undo for the whole move.

## Architectural Impact

Adopt [ADR-0200](../adr/0200-hosted-viewport-marquee-query.md) for an additive shared hosted-view query, bounded CPU execution and a private Windows rectangle preview. Editor, native Remote client, CLI, C# SDK and MCP consume the same shared operation. Existing raycasts, viewport camera, OLE drop, visibility ownership and normal render/capture behavior keep their contracts. No Renderer/RenderGraph, shader, scene format or dependency change.

## Alternatives considered

Repeated point rays can miss small geometry and return only the nearest sampled surface. Projected rectangle overlap admits large scenery from a single edge and can make furniture selection hard to control. Exact visible-pixel selection requires a separate depth-aware ID path and introduces alpha and readback policies. V1's center rule and through-selection are explicit and can be checked independently.

## Testing and verification

[Plan 0158](../plans/0158-viewport-marquee-selection.md) covers projection and policy fixtures, native preview and input routing, and shared clients and release gates. The Windows 100% comparison uses the same Bistro Terrace pose in standard and compact windows and records selected GUIDs, applied group movement and Undo.

## Out of scope

Visible-pixel, outline-overlap and lasso selection, add/subtract gestures, automatic framing, new movement behavior, and persisted selection regions.
