# Plan 0165 — Planar Reflection for One Glass Pane

- **Spec:** [Spec 0165](../specs/0165-single-pane-planar-reflection.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer approved Spec 0165 and Plan 0165 together and authorized implementation on 2026-12-03 after merging [PR #494](https://github.com/slmao/Atlantis/pull/494) as `95296d74`.

## Objective

Add an optional scene reflection to one planar Blend PBR receiver. Prove the Bistro feature using the saved terrace camera and its measured 0.25 m lateral translation.

## Milestones and dependencies

1. **Freeze controls.** Preserve the two delivered daytime cameras, environment, directional light, exposure, and image extent. Prepare a disposable editable fixture that isolates the rightmost pane as its own planar Renderable. Compare it with the delivered scene with Off before modifying production rendering. Confirm the opposite window and awning ray landmarks. R1–R2.
2. **Persist and extract the mark.** Expose the existing Off/On Inspector control pattern on eligible scene nodes. Validate authoring operations, cook/load older scene data, and derive a world plane from verified planar geometry with its parent transform. Test invalid transforms, noncoplanar meshes, deletion/replacement and atomic transfer of the single mark. R1.
3. **Schedule a reflected view and composite.** Add one bounded reflected-view RenderGraph producer and its receiver sampling. Establish the retained side of the plane, winding, aperture, depth and resource lifetime before connecting the final viewport/capture. Preserve ordinary Blend and the fallback path. Retain scope to one nonrecursive opaque/Mask reflection. R2–R3.
4. **Verify and measure.** Build and test only after the joint human review and accepted ADR land. Record windows and Vulkan evidence, image controls and paired enabled measurements. Obtain human visual review and report the applicable stock gate. R1–R3.

## Expected files and modules

- Asset System / Authoring / World: scene source, cooked scene, schema, authoring transactions and Runtime scene instance/extraction fields for one mark. Reflect the existing authoring property through the shared client surface and add the Editor App checkbox using existing Inspector patterns.
- Runtime: mark resolution, handedness/plane data, per-view lighting inputs and capture path under the existing scene selection and frame orchestration.
- Renderer / RenderGraph / Shader System: renderer production path, reflected view and HDR/depth resources, eligible receiver variants, and shader reflection fixtures. Keep the RHI and Vulkan interfaces unless an implementation gap needs an approved revision.
- Tests / docs: focused Asset System, Authoring, Runtime, Renderer, shader/headless image checks, and as-built architecture. Keep stock benchmark policy and committed baselines unchanged.

## Verification checklist

- [ ] **R1, persistence and default.** Save and reopen an eligible scene and transfer the mark atomically. Exercise legacy scenes, Off, missing target, behind-plane camera, resize/recreation and forced allocation failure. No-reflection fixtures use the same RG passes, descriptor writes and rendered pixels.
- [ ] **R2, controlled fixture.** Use a planar glass receiver, foreground matte, a rear interior marker and an offscreen colored blocker/source. Pair Off/On for both viewpoints with lighting fixed. Assert the source lands at the analytically projected position within an agreed pixel tolerance, changes position when the camera or source moves, clips rear-side geometry, respects reflected and foreground occlusion, stays inside the pane and retains the interior marker and isolated Blend Alpha. Include an exact Off restoration check and an unrelated Blend instance using the same material.
- [ ] **R2, Bistro.** Compare the saved camera and its 0.25 m side shift against the paired reflected ray landmarks and ORCA Exterior 2. Show offscreen masonry and the barred arch wherever the actual awning leaves them visible. Verify recognizability, alignment and curtain legibility with a maintainer. Reopen and recapture the terrace and street corner. Verify both daytime Off frames byte-for-byte against delivery.
- [ ] **R2–R3, Vulkan.** Run focused tests and Vulkan Validation Layers on Windows, including enabled viewport, independent capture, resize and retirement. Build Android and confirm enabled rendering and fallback on a compatible Vulkan device. Use RenderDoc for an unresolved clip, binding or attachment transition question.
- [ ] **R3, performance.** Run the formal Windows gate if selected by applicability. Separately record paired enabled Off/On CPU extraction and recording, draws and triangles, GPU pass/frame time, actual allocation and concurrent capture peak. Agree device, run budget and stop conditions in review. Compare to the approved target or return with the failure metric and a scoped correction.

## Rollback

Clear the scene mark to recover the ordinary glass path. Keep feature assets and scene changes isolated until final review so any proposed content correction can be reverted independently.

## Definition of Done

Apply the repository [Definition of Done](../process/definition-of-done.md), the checklist above and human review of the Bistro images.
