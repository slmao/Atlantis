# ADR 0200 — Hosted Viewport Marquee Query

- **Status:** Accepted
- **Date:** 2026-11-29
- **Deciders:** Atlantis maintainer
- **Acceptance:** [recorded joint approval of 83add59e](https://github.com/slmao/Atlantis/pull/479#issuecomment-7258049513)
- **Related Spec:** [Spec 0158](../specs/0158-viewport-marquee-selection.md)
- **Related decisions:** [ADR-0126](0126-viewport-embedding-and-input-routing.md), [ADR-0128](0128-remote-viewport-camera-and-raycast.md), [ADR-0165](0165-shared-viewport-navigation-query.md), [ADR-0185](0185-hosted-viewport-presentation-policy.md)

## Context

The existing nearest-ray and named-target bounds queries cannot enumerate the
mesh centers behind an arbitrary screen rectangle while applying one coherent
hosted visibility policy and projection. Windows forwards captured input
from the Runtime child to its Editor host. Existing Runtime overlays describe
world geometry or anchored screen-constant primitives.

## Decision

1. **Add one shared read.** Add `control.pickViewportRectangle` to
   `atlantis.remote/1`, advertised by optional true
   `supportsViewportRectanglePick` on control status for the hosted
   viewport with retained pick geometry. Use the same Connection value
   types, Remote route, native and C# clients, CLI and exact MCP tool.
   Input consists of a required `viewport` stamp (scene generation and
   visibility revision), expected `camera` (existing viewport pose/lens
   shape), actual drawable `extent`, and a `rectangle` with ordered
   inclusive integer pixel edges. Reject unusable cameras, invalid or zero
   extents, out-of-bounds or zero-area rectangles, and missing, unknown
   or ill-typed request members. Legal edge coordinates range from zero
   through the matching drawable dimension minus one. Success echoes the basis and gives a
   list of distinct non-nil node GUIDs in canonical GUID order, possibly
   empty. Strict clients validate the echoed values, ordering, uniqueness
   and limit. Use existing hosted policy refusals and add closed refusals
   for a mismatched view, too many matches and the scan budget. Refusals
   have no partial selection. Older hosts and unhosted mode remain
   unsupported for this operation. Existing visibility and raycast methods,
   their callers and their ordering retain their contracts.

2. **Use a bounded, coherent CPU snapshot.** Run at the existing frame-thread
   control boundary. Reuse the ownership, viewport stamp and successful
   presented-policy checks from ADR-0185. Resolve the current effective
   hosted camera through the established camera source and lens precedence,
   and verify the caller's expected finite pose and lens componentwise
   after float decoding, with signed zeros equivalent. Verify the drawable
   extent used for the current view. These are sampled values. They do
   not arbitrate other clients' camera ownership or track a separate
   presented-camera generation. A mismatch is refused. Require a stable
   confirmed camera for the gesture. Use the same projection convention
   as rendering and point picking. Clip in homogeneous coordinates before
   division, require positive W and an in-frustum center, and map to the
   top-left physical child-client rectangle without early pixel rounding.
   Use widened arithmetic for the local midpoint and guard non-finite
   mesh bounds, transforms and projected coordinates before comparison.
   Reuse ordinary CPU pick geometry and drawable instance eligibility.
   Scan at most 32,768 baked GUID entries, refusing an oversized scene
   before scanning. Match only live original baked handles with a usable
   Renderable and retained bounds, independent of marker overlays. Filter
   them through the current hidden, isolation and pick-lock policy with
   no depth/alpha query. Stop on the 65th accepted result and return
   `TooManyMatches`. Keep bounded result storage. There is no per-frame
   discovery, triangle traversal, GPU work, presentation change or new
   render path.

3. **Keep rectangle presentation in the Editor.** Use one private preview
   surface owned by the ordinary Editor's Windows top-level window and
   positioned over the physical Runtime drawable. It is input-transparent
   to the hosted child, non-activating, without a taskbar entry, and clipped
   to that drawable. Reuse the Runtime child's existing captured input
   forwarding under ADR-0126. The preview never owns mouse capture or
   changes the child HWND's ownership. Dispose or hide it on every
   completion, cancellation and teardown path, including preview creation
   failure. Verify native input and dismiss behavior before relying on
   the preview. Keep the ordinary selection mesh overlay on its existing
   shared route, without adding screen-space overlay messages. The
   rectangle never participates in Runtime capture or a peer's outputs.

## Consequences

The result and cost are independent of GPU visibility, alpha and draw
ordering. Fully covered mesh centers can match. People who need an
unambiguous set can combine the box with existing locks and isolation.
The operation is unavailable without retained pick geometry and can
refuse an unconfirmed view or an over-budget selection. Unusable mesh
bounds exclude that individual mesh. Updating shared Runtime control dispatch requires the
applicable Vulkan, image and performance checks even when no rectangle is
requested.

## Alternatives considered

Editor-side point-ray sampling is incomplete, and per-batch bounds calls do
not prove one scene/policy across the scan. GPU object IDs introduce a new
render and readback path for visible-pixel coverage. A separate Runtime
preview channel would add traffic during dragging and affect shared output
ownership. The chosen boundary has one Runtime read per valid release and
local preview movement.
