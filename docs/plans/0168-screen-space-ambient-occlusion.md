# Plan 0168 — Optional screen-space ambient occlusion

- **Spec:** [Spec 0168](../specs/0168-screen-space-ambient-occlusion.md)
- **Status:** Draft
- **Author:** Codex
- **Joint Human Review:** Pending
- **ADR:** [ADR-0211](../adr/0211-camera-owned-forward-screen-space-ao.md)

## Objective

Implement the camera setting and optional forward AO graph. Verify the
contact improvements and Off equivalence in the frozen PC fixtures.

## Milestones / Task Breakdown

1. Freeze two Atlantis fixtures and their sample coordinates prior to
   shader tuning. Use Camera-Positions.csv and the matched 03 terrace and
   04 bar setups in the reviewing PR. Record view/projection, source data
   revisions, renderer switches, lights, exposure and material provenance.
   Retain all four 04 capture fills and keep its contact decals absent in
   both states. Capture old-main fixtures and both delivered daytime shots
   on the verification build environment. Record pass/descriptor baselines
   and define an isolated direct-only validation scene.
2. Add the Camera setting to the scene semantic values, schema reflection,
   text/cooked serialization and legacy defaulting. Wire runtime extraction
   across windowed, Editor, headless and independent captures. Use the
   existing Editor reflected enum and standard authoring commands. Regenerate
   protocol conformance artifacts from their authoritative generator if
   affected. Verify normal camera creation and reopen behavior.
3. Implement the optional graph branch and target lifetime in order:
   camera depth, half-size AO, bilateral resolve. Use current RHI/RenderGraph
   bindings, inverse camera projection and resize/failure handling. Add the
   enabled opaque PBR variants with the ADR's lighting split and carry forward
   existing planar reflection and point shadow variants. Keep the legacy
   shader code path for Off. Inspect one frame to verify ordering and bindings.
4. Run the tests below for the final candidate. The implementation PR links
   the design approval, paired evidence and commands, records applicable
   tests and gate receipts, and requests human review of both contact crops
   and the whole frames.

## Files / Modules Touched (expected)

- `src/asset_system/` camera scene semantic values, text writer/parser,
  cooked codec and version handling, and the authoring schema.
- `src/world/` camera component, instantiation and scene camera extraction.
  `src/runtime/` camera routing and applicable independent-capture/HDR
  existing capture plumbing.
- `src/renderer/` render view/options, target ownership, graph construction,
  raster/draw selection and pipeline bindings. `shaders/` camera depth,
  AO evaluation/resolve and PBR variants. Scoped shader registration or
  renderer compile-list entries if the existing builds enumerate these.
- `src/editor_app/` only where the existing camera authoring path needs
  field/default plumbing. SDK/CLI/protocol remain on existing generic
  reflection. Update existing generated fixtures as required from their
  generator and add an approved camera field description to the existing
  architecture reference if it enumerates fields.
- Focused existing asset/authoring/world, runtime/renderer, C# Editor model,
  headless and image regression test suites. Existing local fixture/capture
  procedures and image artifacts are linked from the implementation PR.

## Sequencing & Dependencies

Begin after joint authorization, ADR acceptance and merge of the design PR.
Freeze the baselines before enabled tuning. Run the cost sample and the
formal gate on the unchanged final candidate, with their own budgets.

## Verification Checklist

- [ ] **R1 — Camera.** Build the affected Windows Release targets and run
  the focused native and managed suites. Test omitted/explicit Off, On round-trip, invalid
  value rejection and legacy source/cooked input. Exercise normal Editor
  camera creation, Inspector edit, Apply, Save and close/reopen, separate
  cameras with opposite settings, viewport override, screenshot and headless
  output. Assert the saved state and capture setting.
- [ ] **R2/R6 — Graph and lighting.** Inspect actual depth, half AO and
  full visibility at their RenderGraph events at 1080p. Validate the
  fixtures, isolated direct-only case, odd extent, resize, local point shadow
  and planar reflection coexistence, and simulated target failure/fallback.
  Require clean Vulkan Validation Layers and trace that Off adds no AO
  resource bindings, commands or work.
- [ ] **R3 — Image A/B.** Publish full images and 1:1 crops for both fixtures.
  Sample pre-exposed or scene-linear HDR at the same stage and settings for
  both states, report mean linear Rec.709 luminance and AO visibility for the
  fixed boxes, and record R3 numerical criteria. Request human visual review
  against the Unity contact references. Record actual review feedback.
- [ ] **R4 — Exact fallback.** Compare decoded pixel bytes for old main
  versus default and explicit Off, and enabled-then-disabled save/reopen.
  Check both frozen rigs and both delivered daytime images. Run existing image
  regressions and follow the normal golden review procedure if applicable.
- [ ] **R5 — Formal Windows gate.** Run `atlantis_runtime --gate --applies`
  on the final diff and the applicable `atlantis_runtime --gate --json` on
  the reference PC. Use the committed baseline, unchanged tolerance and the
  original Windows protocol and budget. Preserve raw verdict and exit code.
- [ ] **R5 — Enabled cost.** Proposed additional authorized budget upon joint
  approval: RX 7900 XT, Release Vulkan, fixed 1920×1080, one 60-second warmup,
  then exactly five pairs per view. Alternate which state comes first across
  pairs. Each state gets 120 warmup frames and 300 sampled frames. Stop when
  the count is reached, or on an invalid sample, environment refusal or
  measurement failure. Preserve raw results and seek an explicitly renewed
  budget for any replacement runs. Report all per-pair whole-frame GPU p95
  values and deltas, the median delta, and AO depth/evaluation/resolve
  timestamps. Time the frame independently from nested pass timers.
  Record actual device-local allocation deltas against Off at equal extent
  for steady windowed and headless contexts and while one
  independent capture coexists, with image allocations and peak receipts
  identified. Record resize/retirement peaks separately at the tested extents.
  Use allocation-level instrumentation or the existing backend
  counters if they expose those bytes rather than inferring them from pixels.

## Rollback Plan

Authoring can disable AO per camera immediately. A code revert removes the
optional graph and restores the preceding runtime/authoring generation.
Before reverting the codec, open/save documents with their AO field disabled
using the new editor so the default-omitting source stays readable and can
be recooked by the preceding version.

## Definition of Done

See [Definition of Done](../process/definition-of-done.md). The final
implementation PR includes the stage-appropriate evidence above. The PC
verification matrix is the scope of this Plan.
