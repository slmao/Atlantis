# Spec 0164 — Optional Shadows for One Point Light

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-03
- **Design baseline:** `4c134e6e` on `main`
- **Related Plan:** [Plan 0164](../plans/0164-single-point-light-shadows.md)
- **Approval:** Design merged in [PR #492](https://github.com/slmao/Atlantis/pull/492) at `f1c6d64b`. Maintainer authorized implementation on 2026-12-03 in the implementation conversation.
- **Related ADRs:** [ADR-0206](../adr/0206-scene-owned-point-shadow-selection.md) and [ADR-0207](../adr/0207-single-point-shadow-depth-atlas.md), both Accepted

## Summary

Recommend a bounded first slice for one explicitly selected point light per scene. Bistro has two shipped shots where point illumination reaches surfaces without being occluded by nearby geometry. One optional shadow can improve that depth cue and reduce localized light leakage. The design keeps existing scenes on their current render path and makes the cost of the enabled feature independently measurable.

## Motivation and existing evidence

The Bistro captures used Runtime `657f3502`, with the same engine and shader tree as the design baseline. Evidence paths below are relative to the workstation's `D:/Atlantis/build/`. The images contain exposure and post-processing, so their code values describe the output appearance.

| Shot and evidence | Observation and limit |
| --- | --- |
| Interior. `bistro-interior-shot/Bistro-Interior-Report.txt`, `local-light-comparison.png`, `local-light-on*.png`, `local-light-off*.png` | The locked 1920×1061 capture pair preceded static contact patches and changed only **Near dining ceiling** from 9.3 to 0. Nine-by-nine pixel median RGB changed from 130/113/98 to 107/91/79 at the tabletop, and from 138/140/142 to 117/119/123 at tile beside the near chair. Tile in front of the left barstool and adjacent tile changed by similar amounts. The existing directional-only bypass changes the sampled stool and chair tiles by at most one code value per channel with the point light on. The sampled table-leg pixel at (835, 940) was unchanged in both comparisons. The old evidence establishes light reach and a weak directional contribution in those regions. The delivered scene adds static contact patches, so its final screenshot cannot establish a dynamic contact shadow. |
| Night street corner. `bistro-night-shot/Bistro-Night-Report.txt`, `lighting-samples.txt`, `bulb-illumination-off.tx.txt`, `renderdoc-inspection.log` | The under-awning frame region (264, 248), right terrace paving (631, 339), and left sidewalk (131, 327) respond to fixture lighting. The 5×5 RGB medians at the frame and right paving changed from 143/110/54 to 60/43/24 and from 153/89/52 to 13/7/5 respectively. The left lamp panel remained at 241/239/237 with emissive retained. This was a group of point lights and fills at 960×540. It establishes zonal reach, with no attribution to a single bulb or proof of its contribution at the curb. Qualify one fixture and its reach in Plan 0164 before measuring a shadow effect. |
| Engine and GPU capture | Both Bistro replays recorded one directional `shadow` pass. `Renderer::drawFrame` reads that resource, and representative PBR code applies its visibility in the directional branch. The point loop uses its currently assigned light, range falloff and BRDF. It has no scene visibility term. See [renderer.cpp](../../src/renderer/src/renderer.cpp), [pbr_ibl_normal_map.slang](../../shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang) and [Spec 0149](0149-directional-shadow-diagnostics.md). |

## Goals

- Give an author one local occlusion control in the existing Editor light workflow.
- Recompute the selected light's shadows from live transforms in the viewport and in normal captures.
- Demonstrate independent contributions from local shadows, directional shadows and authored contact patches. Verify the unchanged shots through the existing quality gates.

## Non-goals

Multiple shadowing point lights, automatic light selection, new light types, directional-shadow changes, soft area-light simulation, alpha-aware or colored transmission shadows, baked lighting, temporal caching and a new Editor diagnostic panel are outside this slice. Existing static contact patches remain ordinary editable scene content.

## Requirements

### R1 — Authoring and persistence

In the Windows Editor, select a Point light with the existing Hierarchy filter and edit the authored **Cast Local Shadow** boolean in the Inspector. The field defaults to false. The author can clear it and select another light, or change both in one existing authoring transaction. A final transaction state with a directional selection or two enabled lights receives an actionable atomic refusal. Prefab propagation, duplication and bulk edits follow the same rule. Deleting the selected node clears the selection by removal. A change to Directional must explicitly clear the flag in the same transaction or be refused. Undo, redo, Apply, Save, reopen and reflective clients use the existing scene workflow.

Legacy scene sources and cooked scenes load with no selection. Disable restores ordinary shading and preserves ordinary point illumination and emissive surfaces. The field is scene authoring data, applied through the existing projection and never changed by selecting a row or by camera movement. [ADR-0206](../adr/0206-scene-owned-point-shadow-selection.md) defines the selection, compatibility and runtime identity contract.

### R2 — Rendering and scope of visibility

For a valid, effective target, apply local visibility only to that point light's direct diffuse and specular terms. Preserve other lights, light intensity and falloff, directional visibility, IBL, emissive, camera settings and post-processing. An opaque blocker in range casts a shadow whether or not it is within the viewing camera's frustum. Masked and blended geometry, including the Bistro contact patches, does not cast a local shadow in this slice. Point-lit receivers keep their existing shading and blending outside the selected light term. A disabled, unavailable or ineffective selection uses the existing path and never substitutes a different light.

The viewport, normal still captures, guarded render looks, and the normal and directional-bypass sides of Spec 0149 must agree about local lighting for the same settled inputs. The directional comparison keeps local visibility fixed across its pair. Unlit material-only diagnostics retain their current output contract. Light and caster motion must update local shadows on the next rendered frame that observes the committed transform. [ADR-0207](../adr/0207-single-point-shadow-depth-atlas.md) defines the proposed depth and RenderGraph path.

### R3 — Image acceptance

Use fixed camera matrices, physical extent and appearance. Hold light settings fixed within each shadow toggle pair. Use an opaque controlled fixture to prove lit, occluded and out-of-range cases, a face seam, an off-camera caster, movement of the light and of the caster, and exact off-state restoration. On Bistro interior and night, identify shadowed and unoccluded samples on the same receiver where practical and retain an unaffected control area. Compare contact patches and directional visibility independently of local shadows. A light-intensity comparison can qualify reach separately. On the two daytime shots, preserve the existing look and compare the default-off candidate against the same-build or matched-base capture.

### R4 — Resource and cost limits proposed for review

The default atlas stores six 512×512 tiles in one D32 image, a **6 MiB** raw depth payload. Budget **8 MiB** incremental steady-state GPU allocation for one normal view and **16 MiB** with one isolated capture scratch atlas live, excluding driver pipeline caches. Measure actual allocation and report descriptor and pipeline costs separately. A scene with no selection must create no local atlas or local passes, draw no local casters, and use the original receiver pipelines with unchanged deterministic draw and descriptor counters.

The enabled path clears one atlas per rendered frame, renders at most six face views with conservative bounds culling, and takes up to four nearest depth taps for affected fragments that reach the selected light. Illustratively, four taps across a full 1920×1080 image are about 8.3 million depth reads before overdraw. The main risks are caster geometry, CPU recording and mobile bandwidth. Proposed enabled-case limits are an incremental p95 frame GPU cost of **2.0 ms** at 1920×1080 on the repository's Windows RX 7900 XT reference class and **3.0 ms** at 1280×720 on one agreed physical Android device. Measure both Bistro cases during implementation and report CPU recording cost, drawn faces, caster draws and main-pass impact. Feature-specific measurement supplements the stock Windows gate.

### R5 — Windows and Android

Use the same Vulkan renderer and backend mechanisms on both platforms. Windows owns Editor authoring and saved-scene review. Android consumes the same cooked selection and renders it on verified devices with sampled D32 depth attachment support and sufficient image/framebuffer limits. A device or recoverable allocation failure that cannot realize the optional atlas retains the authored choice and renders the light normally. Report the effective fallback once per affected scene generation through existing Runtime diagnostics. Fatal device loss follows existing Runtime behavior. No Vulkan feature opt-in, dependency or vendor extension is proposed. Verify Android packaging, shaders, viewport output and validation on the supported path, with performance on physical hardware before claiming Android readiness.

## Proposed design

Reuse the existing depth image, sampler, graph transitions and single-threaded recording. A dedicated RenderGraph producer covers the six directions of the selected point light in one fixed 2D atlas. The main pass uses a shadow-aware shader variant while an effective selection is present. Fit and cull local casters from the light, independent of camera visibility. Use the Inspector and scene property edit pipeline instead of a new selection or capture action.

## Architectural Impact

The feature introduces scene persistence and a Runtime projection rule. [ADR-0206](../adr/0206-scene-owned-point-shadow-selection.md) records that decision. It adds one bounded viewport command to RHI and an optional graph input, atlas ownership and a shader binding contract. [ADR-0207](../adr/0207-single-point-shadow-depth-atlas.md) records those decisions. Existing platform, threading and module boundaries remain in force.

## Alternatives considered

Static contact patches are cheap and useful for locked shots, but cannot follow a moving light, prevent larger light leaks or distinguish light contributions. A single directional-style projection would cover one cone and produce inconsistent shadows under an omnidirectional point light. A cubemap, array image or six loose maps are viable future storage options. Their trade-offs against this atlas are recorded in ADR-0207.

## Testing and verification

[Plan 0164](../plans/0164-single-point-light-shadows.md) maps authoring, geometry and shader tests, controlled Bistro captures, image goldens, Vulkan validation and both platform cost checks to these requirements. The design proposal itself changes documentation.

## Decisions for joint review

Confirm one opt-in point light and the opaque-caster boundary. Confirm the atlas and initial budgets, including the physical Android device, acceptance resolution and whether Windows delivery can proceed under a separately reviewed Android follow-up. Confirm the nominated night fixture after its single-light reach check and agree on the expected window and paving regions before implementation measurement.
