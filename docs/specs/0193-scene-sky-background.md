# Spec 0193 — Scene sky background

- **Status** In Review until [PR #554](https://github.com/slmao/Atlantis/pull/554) merges, then Approved
- **Author** Codex
- **Created** 2026-12-13
- **Baseline** `702b226f`
- **Related Plan** [Plan 0193](../plans/0193-scene-sky-background.md)
- **Related ADR** [ADR 0234](../adr/0234-scene-sky-background.md)
- **Approval** Maintainer sign-off on 2026-12-13, see [joint review](../plans/0193-scene-sky-background.md)

## Summary and motivation

Let an artist use a black background while retaining the scene's existing
image-based lighting (IBL). In Bistro Unity 05, the reference leaves the
view through the windows black in linear HDR. Atlantis samples Studio
there. Replacing Studio with a black environment also removes lighting
from the table, glass and wood in views 04 and 05. The author needs
independent control of the visible background.

## Goals and non-goals

Support one reversible choice for all primary views of a saved scene.
Keep the environment selection and existing light transport intact.
Exclude custom colors, per-camera overrides, new cubemaps, reflection
controls, exposure changes, new passes and changes to the Bistro assets.

## Requirements

### R1 — Authored setting

Expose **Sky background** with **Default** and **Black** in the Windows
Editor App's Scene Environment workflow for editable hand-authored scenes.
Explain that Black keeps environment lighting and reflections. Show the
authored and settled values separately. Use the same guarded shared edit
through CLI, SDKs and MCP. Preserve the choice through Undo, Redo, Apply,
Save, Save As, recovery, independent open and packaged startup. An environment
edit preserves the background and vice versa. A stale, invalid, mixed or
unsupported edit changes nothing. A no-op creates no revision or history.
A failed Apply leaves the previous complete rendering state active.

### R2 — Rendering

- Default preserves the prior result, including the no-environment clear.
  Black supplies linear HDR RGB zero and opaque alpha for the primary
  background, with or without a resolved environment. Apply it before
  temporal processing, transparency and output transforms. Mask holes
  reveal that background. A transparent surface still shades and blends.
- Preserve geometry, material inputs, depth, shadows, diffuse irradiance,
  prefiltered reflections, DFG and secondary planar views. With identical
  inputs, opaque lighting on covered samples must match before screen-space
  continuation. Retain the existing treatment of invalid depth in AO and
  SSGI. Downstream filtering, blending and grading can affect neighbors
  and displayed black.
- Cover Windows Vulkan Forward, Deferred and its effective Forward fallback,
  Android Vulkan Forward, the ordinary viewport, headless and independent
  captures. Respect the settled scene when a client overrides the camera.
  On a successful change start fresh temporal history before any new
  sample uses it. Keep independent captures isolated from live history.

### R3 — Compatibility and cost

Older scenes imply Default. Reverting the sole change restores the prior
minimal encoding and dependencies. Keep existing environment validation,
camera LUT ownership, rejection codes and catalog closure rules. Older
clients must preserve the setting on unrelated edits. Use no additional
GPU pass, attachment, sampled image, per-draw allocation or history image.
Keep work inside RenderGraph. Existing performance and validation policies
apply without changes.

### R4 — Image acceptance

Use the frozen P4 cameras and [Plan 0193 measurements](../plans/0193-scene-sky-background.md#verification-checklist).
Require 05 background RGB8 MAE against Unity to fall by at least 80% and
whole-frame MAE to improve by at least 3.0 codes. Keep 04 full-frame MAE
and 05 covered-region MAE within 0.1 code of their matched Default
controls. Check RGB agreement away from affected edges with temporal
effects disabled. Inspect moving silhouettes, glasses and the settled
state with temporal effects enabled. Require no persistent old background,
new edge halo or loss of glass highlights. Retain human image review.

## Proposed design and architectural impact

[ADR 0234](../adr/0234-scene-sky-background.md) defines scene ownership,
versioned persistence, additive shared control and primary-view composition.
It extends the scene data and public client contracts and changes the
Renderer's frame inputs. Module dependencies, World components, threading,
resource ownership and backend abstractions stay unchanged.

## Alternatives, verification and risks

See [ADR alternatives](../adr/0234-scene-sky-background.md#alternatives-considered)
and the [verification checklist](../plans/0193-scene-sky-background.md#verification-checklist).
The reference's final dark teal includes post processing. Black is defined
before that stage. A single-frame shader replacement retains old TAA history
and cannot establish steady-state quality. The new schema must be admitted
where a camera LUT and optional lighting settings coexist.

Joint review should decide the scene-wide scope, format and client changes,
numeric acceptance and device coverage before implementation.
