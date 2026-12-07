# Plan 0173 — Optional camera depth of field

- **Spec:** [Spec 0173](../specs/0173-camera-depth-of-field.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** slmao, 2026-12-08, [PR #511](https://github.com/slmao/Atlantis/pull/511). The maintainer confirmed the joint approval of Spec and Plan 0173, the ADR and the design merge, and authorized the PC implementation and validation.

## Objective

Deliver far-depth softening on the active camera through the existing shared
Renderer path. Verify the original small close-up, newly recorded Off views,
Editor persistence and the PC cost.

## Milestones / Task Breakdown

1. Freeze clean implementation base and fixtures. Preserve the original
   close-up projection and the [study receipts](../images/0173/README.md).
   Recreate the five separate 1080p Atlantis poses from the supplied CSV with
   their matched scene/lighting setups and save Off baselines before changing
   the frame path. Freeze the proposed sampling budget in joint review.
2. Add the optional camera group and cover compatibility and input validation.
   Carry the values through scene instantiation, World reflection and existing
   Runtime camera resolution. Use the shared Editor App edit/apply/save path.
3. Add optional sampled depth admission and the spatial HDR pass. Keep the
   first opaque resolve and the existing late Blend semantics for each
   combination. Reuse the fullscreen copy and depth-tested Blend continuation
   where present and admit a continuation only when otherwise required.
   Keep DoF targets view-local with established frame lifetimes and isolated
   capture surfaces. Register the shader and profiling markers by the
   existing build path.
4. Verify R1–R5 on PC after meaningful changes and on the final candidate.
   Submit the implementation PR with visual reviews, gate verdict and
   measured allocation/timing receipts.

## Files / Modules Touched (expected)

- `src/asset_system/src/scene_source.cpp`, `scene_artifact.cpp`, camera semantic
  descriptor and validated scene data headers. Use existing camera extension
  conventions to keep old artifact layouts readable.
- `src/world` Camera, instantiation and schema with the applicable generated
  C++/C# bindings and conformance vectors. Shared camera Inspector and default
  New Camera preset under `src/editor_app`.
- `src/runtime/src/runtime_application.cpp`, `frame_capture.cpp`, scene
  validation and private Runtime resource/input helpers and headers. Update
  sampled scene-depth lifecycle in windowed, independent and headless paths.
  Enumerate any protected `runFrame()` lines in the implementation PR.
- `src/renderer/src/renderer.cpp`, renderer input headers, the fullscreen
  shader folder and shader registrations. Reuse existing RHI and
  RenderGraph contracts. Document the as-built frame path.
- Focused tests in asset system, authoring, world/managed conformance,
  Editor App, Runtime, renderer/image regression.

## Sequencing & Dependencies

Start implementation after joint approval, accepted ADR and design merge.
Build and test old and On camera round-trips before GPU work. Confirm pure
DoF ordering and optional depth before testing TAA/SSGI combinations and
the late transparent continuation. The design PR uses existing captures
and offline analysis only.

## Verification Checklist

- [ ] **R1.** Cover old source and cooked artifacts, default omission,
  lossless Off with lens values, boundaries, malformed input and schema
  parity. Through the real Editor App create a camera, edit the settings,
  Apply, Save, exit and reopen. Check the rendered camera with Editor pose
  override, camera switch, standalone screenshot, and headless export.
- [ ] **R2.** Exercise Off, On, radius zero, invalid/clear depth, positive
  depth reconstruction, focus distance changes, odd extents and render
  borders. Inspect the actual Vulkan depth, color, Blend and Bloom bindings
  and the output order. Cover TAA Off/On, SSGI Off/On, with and without
  authored Blend, and control one DoF resource-admission failure. Check AO,
  planar reflection, Bloom and a graded output in representative combinations.
  Confirm TAA history excludes DoF and capture neither reads nor changes live
  view history. Vulkan Validation Layers must produce no warnings/errors on
  enabled, fallback, switch, resize and isolated capture paths.
- [ ] **R3.** Compare locked 691 × 343 frames at 19.2647° with only DoF changed.
  Export pre/post HDR and original depth via RenderDoc. Use the saved sample
  rectangles, accepted thresholds and controlled depth edge. Include the final
  views and foreground/background crops. Run locked TAA phase and a small
  controlled side move with TAA On for edge stability. Record human review
  only after actual feedback.
- [ ] **R4.** Compare baseline/candidate `Off` paired per fixture. The separate
  1080p fixtures are 01 corner overlook, 02 scooter at 26°, 03 terrace/arcade,
  04 bar, 05 dining. Also repeat the original close-up and two delivered
  daylight views. Check Off/R1 restoration routes, no added graph work, and
  existing image regression tests.
- [ ] **R5.** Run `atlantis_runtime --gate --applies`, then the original
  `atlantis_runtime --gate --json` where selected. Preserve baseline, policy,
  candidate SHA, log and exit code. Proposed enabled protocol for joint
  approval is one 60 s preheat on the RX 7900 XT, five alternating Off/On
  pairs at 1920×1080 using the fixed reference core, with 120 warm-up and
  300 measured frames per state. Use a full 1920×1080 timing fixture with
  the close-up pose and vertical FOV, and the same 16:9 aspect in both states.
  This is a cost fixture separate from the old aspect-ratio visual target.
  Keep other settings fixed and transparent draws
  active. Report each pair and whole-frame p95 delta, DoF and continuation
  timings without double-counting. Stop after the budget or first
  invalid/refused sample and retain original results. Separately record
  device-local image allocation deltas and lifetime peak during an independent
  capture, with sampleable depth and continuation counted, for TAA Off and On
  at equal sizes. Compare against R5.

## Rollback Plan

Set the camera to Off, Apply and Save to restore the previous render. Reset
all DoF fields to their defaults before resaving for a build that predates
the optional schema group.

## Definition of Done

Use the [repository checklist](../process/definition-of-done.md).
Implementation PR reports R1–R5 and the status of human visual review.
