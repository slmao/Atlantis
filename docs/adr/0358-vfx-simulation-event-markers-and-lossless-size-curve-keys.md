# ADR 0358: Bounded 3D Simulation Event Markers & Optional Lossless `sizeKeys` Curve Persistence

- **Status:** Accepted
- **Date:** 2026-12-27
- **Author:** AI Agent (directed by slmao)
- **Related Spec:** [Spec 0324](../specs/0324-vfx-studio-viewport-gizmos-and-keyframe-curves.md)
- **Related Plan:** [Plan 0324](../plans/0324-vfx-studio-viewport-gizmos-and-keyframe-curves.md)
- **Extends:** [ADR 0327](0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md), [ADR 0329](0329-vfx-subemitters-scene-lighting-fog-and-live-preview.md), [ADR 0330](0330-vfx-forces-collision-instanced-mesh-particles-and-entity-attachment.md), [ADR 0333](0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md), [ADR 0341](0341-vfx-structural-emitter-transactions-and-studio-persistence.md)

## Context

Upgrading VFX Studio's 3D viewport with collision-impact / sub-emitter-trigger visualization and upgrading its Size-over-Life curve editor from 5 fixed-X handles to arbitrary 2–8 `(Time, Value)` keyframes raises two authoring-model decisions:

1. **How `VfxCpuSimulator` surfaces 3D collision & sub-emitter event locations to `VfxViewportPanel` without breaking existing snapshot callers, inflating memory on large particle counts, or perturbing trajectory hashes.**
2. **How `atlantis.vfx/1` (`VfxEmitterModel`) stores arbitrary `(Time, Value)` keyframes losslessly across save/reload and Undo/SelectiveUndo without changing `.avfx` v5 or breaking legacy `.vfx.json` semantic hashes.**

## Decisions

### D1 — Bounded 5-Tick Sliding-Window Event Markers via Trailing Optional Properties on `VfxTickSnapshot`
- Add immutable `VfxCollisionEventMarker` and `VfxSubEmitterEventMarker` records (each carrying exact 3D world position, mode/trigger kind, and emission `Tick`) and attach them as trailing default-`null` properties (`CollisionMarkers`, `SubEmitterMarkers`) on `VfxTickSnapshot`.
- Cap each marker buffer to `<= 64` entries across a 5-tick sliding window `[t - 4, t]` inside `VfxCpuSimulator.Simulate()`. This keeps memory/UI overhead strictly bounded on high-particle simulations, allows exact-tick unit assertions (`m.Tick == snap.Tick`) alongside smooth multi-tick fading visual rings in `VfxViewportPanel`, and keeps all simulation state and `EmitterTrajectoryHashes` bit-identical.

### D2 — Optional Lossless `sizeKeys` (`List<VfxCurveKey>?`) Mirroring `colorStops` (ADR 0333 D5)
- Add `public sealed record VfxCurveKey(float Time, float Value);` and optional `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<VfxCurveKey>? SizeKeys { get; set; }` on `VfxEmitterModel`.
- Omitting `sizeKeys` when `null` guarantees bit-identical JSON serialization and `ComputeSemanticHash()` for all existing `.vfx.json` assets and zero changes to `.avfx` v5 binary compilation (which continues reading the rasterized 16-sample `SizeOverLifeLut` produced by `VfxEmitterModel.BuildSizeLutFromKeys()`).
- Extend `VfxFieldChange` (`OldSizeKeys`, `NewSizeKeys`) and `VfxAuthoringSession.CommitSizeCurveEdit(..., sizeKeys)` identically to `ColorStops` so `Undo`, `Redo`, and `SelectiveUndo` (`PreserveHumanOverlap` / `AbortOnOverlap` / `ForceRevertAll`) preserve exact keyframe positions and detect overlaps accurately.
- Legacy LUT-only emitters (`SizeKeys == null`) hydrate into the Studio curve editor via peak-preserving greedy `VfxEmitterModel.ExtractAdaptiveSizeKeys(lut16)` (`2..8` keys) without mutating the document until the artist edits the curve.

## Consequences

- **Positive:**
  - 100% pure-managed change; zero C++, Slang shader, RHI, Vulkan Backend, RenderGraph, C ABI, `.avfx` v5, `Atlantis.Engine`, `Atlantis.Mcp`, or NuGet changes.
  - Lossless save/reload and SelectiveUndo fidelity for arbitrary 2–8 keyframe Size-over-Life curves matching `ColorStops`.
  - Crisp, toggleable 3D spatial debugging for collision planes, impact locations, emit-shape volumes, and sub-emitter DAG chains directly inside VFX Studio.
- **Trade-offs / Mitigations:**
  - Runtime particle evaluation still samples the 16-point `SizeOverLifeLut`; very sharp spikes narrower than `1/15` lifetime are represented at 16-sample resolution (the Studio curve preview renders the exact rasterized 16-sample curve alongside the keyframe handles so WYSIWYG parity with Runtime is exact).

## Alternatives Considered

1. **Bump `.avfx` to v6 to evaluate arbitrary keyframe arrays in native C++ / Slang:** Rejected — unnecessary cross-language ABI/shader churn when 16-sample LUTs already provide smooth real-time sampling and Studio can rasterize `SizeKeys -> SizeOverLifeLut` deterministically just like `ColorStops -> ColorOverLifeLut`.
2. **Store curve keyframes only inside Avalonia `VfxInspectorPanel` view state:** Rejected — loses arbitrary keyframe X positions upon switching emitters, reloading the document, or running Undo/Redo.
3. **Run a second simulation pass inside `VfxViewportPanel` to compute collision/sub-emitter coordinates:** Rejected — duplicates simulation math and risks visual drift vs `VfxCpuSimulator`.
