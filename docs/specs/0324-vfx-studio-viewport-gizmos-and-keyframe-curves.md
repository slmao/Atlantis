# Spec 0324: VFX Studio 3D Viewport Sub-Emitter / Collision / Gizmo Overlays & Interactive Keyframe Curve / Gradient Editor

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-27
- **Related Plan(s):** [Plan 0324](../plans/0324-vfx-studio-viewport-gizmos-and-keyframe-curves.md)
- **Related Spec(s):** [Spec 0298](0298-vfx-v1r1-asset-safety-and-coauthoring.md), [Spec 0304](0304-vfx-editor-studio-visual-redesign.md), [Spec 0307](0307-vfx-studio-authoring-loop.md), [Spec 0318](0318-vfx-texture-preview-and-incremental-stamp.md)
- **Related ADR(s):** [ADR 0358](../adr/0358-vfx-simulation-event-markers-and-lossless-size-curve-keys.md) (Accepted; extends ADR 0327, ADR 0329, ADR 0330, ADR 0333, ADR 0341)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem Statement

VFX Studio (`VfxViewportPanel` + `VfxInspectorPanel` + `VfxCpuSimulator`) already renders textured Flipbook/Ribbon particles, Ground Grid, Bounds, Overdraw heatmap, and Lighting, and edits Size/Color curves. However, two high-frequency artist workflows remain blind or rigid during interactive authoring:

1. **No 3D viewport visualization of analytic collision surfaces, sub-emitter trigger links, or emit-shape volumes:**
   - `VfxCpuSimulator` tracks aggregate `TotalCollisions` and `SubEmitterSpawns` counts only, discarding the 3D world positions of plane bounces/kills and sub-emitter trigger origins (`OnBirth` / `OnDeath` / `OnCollision`).
   - `VfxViewportPanel` renders neither analytic collision planes (`CollisionMode != None` at `CollisionPlaneY`) nor collision impact markers, nor sub-emitter DAG links / live trigger bursts, nor the selected emitter's `Point`/`Sphere`/`Cone` emit-shape wireframe at `LocalOffset` — forcing artists to infer spatial relationships by trial and error.
2. **Rigid Size-over-Life 5-handle Y-only curve & missing direct manipulation feedback on curves/gradients:**
   - `VfxInspectorPanel` hardcodes 5 fixed-X handles (`t = 0, 0.25, 0.5, 0.75, 1.0`) with vertical-only dragging and no way to insert, delete, or horizontally reposition arbitrary `(t, value)` keyframes, no lossless keyframe persistence (`VfxEmitterModel` only stores `SizeOverLifeLut`), no exact numeric `(t, scale)` readout while dragging, and no live timeline playhead indicator showing where the active playback tick sits along the curve/gradient.
   - The Color-over-Life gradient bar supports left-click insert and drag, but lacks right-click stop deletion, an alpha-curve overlay showing opacity falloff at a glance, a live drag readout badge, and a synced normalized-age playhead indicator.

## Goals

1. **G1 — Deterministic Bounded 3D Collision & Sub-Emitter Event Markers (`Atlantis.Vfx.Authoring`):** Record bounded recent collision impact markers (`VfxCollisionEventMarker`) and sub-emitter trigger markers (`VfxSubEmitterEventMarker`) inside `VfxCpuSimulator` and expose them via backward-compatible trailing optional properties on `VfxTickSnapshot`, preserving `EmitterTrajectoryHashes`, `SemanticHash`, `PeakLiveParticles`, `TotalCollisions`, and `TotalSubEmitterSpawns` bit-for-bit.
2. **G2 — Lossless 2–8 Keyframe Size-Over-Life Curve Persistence & Selective Undo (`Atlantis.Vfx.Authoring` + `Atlantis.Editor.Model`):** Add optional `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]` `SizeKeys` (`List<VfxCurveKey>?`) on `VfxEmitterModel` mirroring `ColorStops` (ADR 0333 D5), with peak-preserving `ExtractAdaptiveSizeKeys()` for legacy LUT-only emitters, deterministic `BuildSizeLutFromKeys()` 16-sample LUT rasterization, and full transactional `CommitSizeCurveEdit` / `Undo` / `Redo` / `SelectiveUndo` support (`VfxFieldChange` `OldSizeKeys`/`NewSizeKeys`).
3. **G3 — Studio 3D Viewport Collision Plane, Sub-Emitter DAG & Emit-Shape Gizmo Overlays (`Atlantis.Editor.Model` + `Atlantis.Editor`):** Add `ShowGizmos` and `ShowSubEmitters` workspace toggles (with toolbar toggle pills in `VfxEditorWindow`) and render 3D analytic collision planes + fading collision impact rings, selected-emitter `Point`/`Sphere`/`Cone` emit-shape wireframes, color-coded sub-emitter DAG links (`OnBirth` cyan / `OnDeath` violet / `OnCollision` orange) + trigger rule pills + live 3D trigger burst rings, and compact `[COL N]` / `[DAG N]` viewport HUD pills.
4. **G4 — Interactive 2–8 Keyframe Size Curve & Enhanced Gradient Controls (`Atlantis.Editor`):** Upgrade `VfxInspectorPanel`'s Size-over-Life curve canvas to full 2D `(t, scale)` manipulation (drag X & Y, click empty curve to insert up to 8 keys, right-click handle to delete down to 2 keys, `+ Key` / `− Key` + exact `Time (t)` / `Scale` sliders, auto-scaling Y axis, floating drag/hover `(t, val)` badge, and live normalized-age playhead line), and upgrade the Color-over-Life gradient bar with right-click stop deletion, an overlaid Alpha (`0..1`) polyline, live drag readout badge, and synced playhead line.

## Non-Goals

- **Zero C++, Slang shader, RHI, Vulkan Backend, RenderGraph, C ABI (`atlantis_runtime_capi`), `.avfx` v5 binary format, `Atlantis.Engine`, `Atlantis.Mcp`, `Atlantis.Vfx.Cli`, or NuGet package changes.**
- **No GPU compute depth-collision plane reconstruction inside Avalonia CPU viewport:** Studio 3D viewport visualizes analytic `CollisionPlaneY` surfaces (`CollisionMode != None`) and sub-emitter / shape gizmos deterministically on CPU; GPU scene-depth collision remains verified via live Vulkan preview (`atlantis_runtime --vfx-preview`).
- **No Bezier/Hermite spline tangent handles in `.avfx` v5:** Runtime LUT evaluation remains piecewise-linear 16-sample `SizeOverLifeLut`; `SizeKeys` rasterizes deterministically into those 16 samples so Studio, CPU runtime, and GPU compute stay 100% visually aligned.
- **No changes to existing `.vfx.json` files on disk:** `SizeKeys` is omitted whenever `null`, keeping all existing serialized JSON and semantic hashes bit-identical.

## Requirements

### R1 — Bounded 3D Event Markers on `VfxTickSnapshot` (`Atlantis.Vfx.Authoring`)
1. Add immutable records in `VfxCpuSimulator.cs`:
   - `public sealed record VfxCollisionEventMarker(string EmitterId, Vector3 Position, VfxCollisionKind Mode, float ImpactSpeed, uint Tick = 0u);`
   - `public sealed record VfxSubEmitterEventMarker(string SourceEmitterId, string TargetEmitterId, VfxSubEmitterTriggerKind Trigger, Vector3 OriginPosition, uint SpawnCount, uint Tick = 0u);`
2. Extend `VfxTickSnapshot` with two backward-compatible trailing default properties:
   - `IReadOnlyList<VfxCollisionEventMarker>? CollisionMarkers = null`
   - `IReadOnlyList<VfxSubEmitterEventMarker>? SubEmitterMarkers = null`
3. In `VfxCpuSimulator.Simulate`:
   - Capture collision events (at exact floor contact position `(pt.X, floorY, pt.Z)`, mode `Bounce`/`Kill`, `impactVy`, tick `t`) and sub-emitter trigger dispatches (source emitter ID, target emitter ID, trigger kind, `OriginPosition`, `SpawnCount`, tick `t`) into a bounded sliding window of the last 5 ticks (`[t - 4, t]`, capped at `<= 64` markers per category) and snapshot immutable copies into `BuildSnapshot` for every requested keyframe tick.
   - Preserve all existing simulation counts, particle positions, and `EmitterTrajectoryHashes` bit-for-bit.

### R2 — Lossless Optional `SizeKeys` & Transactional Undo/SelectiveUndo (`Atlantis.Vfx.Authoring`, `Atlantis.Editor.Model`)
1. Add `public sealed record VfxCurveKey(float Time, float Value);` and optional property on `VfxEmitterModel`:
   - `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<VfxCurveKey>? SizeKeys { get; set; }`
   - Deep-copy `SizeKeys` in `VfxEmitterModel.Clone()`.
   - When `SizeKeys == null`, JSON output and `ComputeSemanticHash()` remain bit-identical to pre-0324 output.
2. Add pure static helpers on `VfxEmitterModel`:
   - `BuildSizeLutFromKeys(IReadOnlyList<VfxCurveKey>? keys)`: validates/sorts by `Time in [0, 1]`, clamps `Value in [0.02f, 16.0f]`, linearly interpolates into a 16-sample `float[]`.
   - `ExtractAdaptiveSizeKeys(float[]? lut16, int maxKeys = 8)`: greedy peak-preserving extraction (2..8 keys, always retaining endpoints `t = 0` and `t = 1`, error threshold `0.02f`).
3. Extend `VfxFieldChange` with backward-compatible trailing optional fields `IReadOnlyList<VfxCurveKey>? OldSizeKeys = null` and `IReadOnlyList<VfxCurveKey>? NewSizeKeys = null`.
4. Extend `VfxAuthoringSession.CommitSizeCurveEdit(...)` with trailing optional parameter `IReadOnlyList<VfxCurveKey>? sizeKeys = null`:
   - When `sizeKeys` is supplied, require `2 <= count <= 8`, finite `Time in [0, 1]`, finite `Value in [0, 16]`, sort by `Time`, store `emitter.SizeKeys` and `emitter.SizeOverLifeLut`, record `OldSizeKeys`/`NewSizeKeys` in `VfxFieldChange`, and honor both `SizeOverLifeLut` and `SizeKeys` during `Undo`, `Redo`, and `SelectiveUndo` (`PreserveHumanOverlap`, `AbortOnOverlap`, `ForceRevertAll`).
   - When `sizeKeys` is omitted (`null`), preserve legacy LUT-only behavior and clear `emitter.SizeKeys = null`.
5. Add `VfxEditorWorkspaceModel.CommitSizeKeys(string emitterId, IReadOnlyList<VfxCurveKey> keys)` (calling `VfxEmitterModel.BuildSizeLutFromKeys(keys)` and `_session.CommitSizeCurveEdit(..., sizeKeys: normalizedKeys)`), plus static helper `ExtractSizeKeysFromEmitter(VfxEmitterModel em)`.

### R3 — Studio 3D Viewport Gizmos, Collision Planes & Sub-Emitter DAG Visualization (`Atlantis.Editor.Model`, `Atlantis.Editor`)
1. Add workspace toggles on `VfxEditorWorkspaceModel`:
   - `ShowGizmos` (default `true`) + `SetShowGizmos(bool)`
   - `ShowSubEmitters` (default `true`) + `SetShowSubEmitters(bool)`
   - Wire `Gizmos` and `Links` toolbar toggle buttons in `VfxEditorWindow` (alongside `Grid`, `Bounds`, `Overdraw`, `Lighting`) and sync them in `Refresh()`.
2. Update `VfxViewportPanel.RenderSnapshot(...)` (suppressed when `_model.ShowOverdraw == true` so thermal heatmaps remain uncluttered):
   - **Analytic Collision Plane (`ShowGizmos`):** For each visible enabled emitter with `CollisionMode != None`, render a translucent 3D perspective plane quad + dashed grid lines at `y = em.CollisionPlaneY` (amber/green for `Bounce`, coral-red for `Kill`, higher contrast for selected emitter) and a corner label (`Bounce Y=0.00` / `Kill Y=0.00`). Render `snapshot.CollisionMarkers` as fading 3D projected impact rings (with upward bounce tick for `Bounce`, X-cross for `Kill`, opacity scaled by `1 - (snapshot.Tick - m.Tick) * 0.18`).
   - **Selected Emitter Emit-Shape Gizmo (`ShowGizmos`):** For the active visible `SelectedEmitterId`, project a crisp cyan/accent 3D wireframe at `LocalOffset`: `Point` 3-axis crosshair, `Sphere` 3 orthogonal latitude/longitude rings at `max(0.14, ShapeRadius)`, or `Cone` base disc + flared top ring (`ShapeRadius + height * tan(ConeAngleRadians)`) + 4 radial ribs.
   - **Sub-Emitter DAG & Trigger Pulses (`ShowSubEmitters`):** For each visible emitter's `SubEmitters` rules, draw a curved dashed arc from parent emitter origin (or live particle centroid) to child emitter origin (with graceful self/colocated offset loop when origins coincide), color-coded by trigger (`OnBirth` = cyan, `OnDeath` = violet, `OnCollision` = orange) with arrowhead and midpoint badge (`OnDeath ×8`). Render `snapshot.SubEmitterMarkers` at exact 3D `OriginPosition` as fading trigger burst rings/diamonds.
   - Display concise `[COL N]` and `[DAG N]` HUD pills in the viewport header when active document emitters have collisions or sub-emitter rules.

### R4 — Interactive 2–8 Keyframe Size Curve & Enhanced Gradient Editor (`Atlantis.Editor`)
1. Upgrade `VfxInspectorPanel` Size-over-Life 2D Curve Card:
   - Sync dynamic `List<VfxCurveKey>` (`2..8` keys) from `VfxEditorWorkspaceModel.ExtractSizeKeysFromEmitter(sel)` rather than fixed 5-handle `float[5]`.
   - Support full 2D pointer editing on `_curveCanvas`:
     - Left-drag handle: moves both `Time` (clamped cleanly within `[0, 1]`, endpoints or interior order-safe) and `Value` (clamped to `[0.02, yMax]`, with `yMax = max(2.0, maxVal * 1.15)`), updating the live curve preview and committing 1 atomic undoable transaction via `_model.CommitSizeKeys(...)` on pointer release.
     - Left-click empty canvas area (when `< 8` keys): inserts a new key at clicked `(t, val)` and immediately engages drag.
     - Right-click handle (when `> 2` keys): deletes that key and immediately commits 1 undoable transaction.
   - Add compact key controls (`Key Combo`, `+ Key`, `− Key`, `Time (t)` & `Scale` sliders + numeric readouts) and update all 5 curve presets (`Bell`, `FadeOut`, `Pop`, `Grow`, `Reset 1.0`) to commit clean lossless `VfxCurveKey[]` curves.
   - Draw a floating `(t=0.42, 1.18×)` badge near the dragged/hovered key and a vertical dashed cyan **normalized-age playhead line** driven by `_model.CurrentTick` relative to the selected emitter's `StartTick` / `LifeTicksMax` / `LoopPeriodTicks`.
2. Upgrade `VfxInspectorPanel` Color-over-Life Gradient Card:
   - Right-click a stop marker (when `> 2` stops) to delete it immediately (1 Undo).
   - Overlay a translucent white/cyan **Alpha (`0..1`) curve polyline** across the gradient bar.
   - Render a floating drag readout badge (`t=0.45 · A=0.85`) while dragging a stop and draw the synced vertical normalized-age playhead line across the gradient bar.

## Architectural Impact

**Yes (narrow additive authoring schema & simulator snapshot extension)** — adds optional lossless `sizeKeys` (`List<VfxCurveKey>?`, omitted when `null`) to `atlantis.vfx/1` (`VfxEmitterModel`) mirroring `colorStops` (ADR 0333 D5), and adds bounded trailing optional `CollisionMarkers` / `SubEmitterMarkers` to `VfxTickSnapshot`. Recorded in [ADR 0358](../adr/0358-vfx-simulation-event-markers-and-lossless-size-curve-keys.md). Zero C++, shader, RHI, Vulkan Backend, RenderGraph, C ABI, `.avfx` v5, `Atlantis.Engine`, `Atlantis.Mcp`, `Atlantis.Vfx.Cli`, or NuGet changes.

## Risks & Mitigations

- **Legacy `.vfx.json` semantic hash or round-trip drift:** *Mitigation:* `SizeKeys` is marked `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]` and defaults to `null`; existing presets and documents remain bit-identical until edited with multi-keyframe curves.
- **Avalonia canvas clutter when many particles + gizmos + DAG links render together:** *Mitigation:* Independent `Gizmos` and `Links` toolbar toggles, automatic suppression during `ShowOverdraw` mode, bounded `<= 64` markers per category over a 5-tick fade window, and subtle translucent strokes behind/alongside particles.
- **Unintentional endpoint deletion or X-order inversion while dragging curve handles:** *Mitigation:* Enforce `2 <= keys.Count <= 8`, normalize/sort by `Time` on commit while tracking the dragged key cleanly across drag moves, and keep `Time in [0, 1]` and `Value in [0.02, 16.0]`.
