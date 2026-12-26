# Plan 0324: VFX Studio 3D Viewport Sub-Emitter / Collision / Gizmo Overlays & Interactive Keyframe Curve / Gradient Editor

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-27
- **Spec:** [Spec 0324](../specs/0324-vfx-studio-viewport-gizmos-and-keyframe-curves.md)
- **ADR:** [ADR 0358](../adr/0358-vfx-simulation-event-markers-and-lossless-size-curve-keys.md) (Accepted)

## Milestones & Ordered Task Breakdown

### M1 — Bounded 3D Event Markers & Lossless `SizeKeys` (`Atlantis.Vfx.Authoring`)
1. Update `src/csharp/Atlantis.Vfx.Authoring/VfxCpuSimulator.cs`:
   - Add `VfxCollisionEventMarker` and `VfxSubEmitterEventMarker` immutable records.
   - Add backward-compatible trailing default properties `CollisionMarkers = null` and `SubEmitterMarkers = null` to `VfxTickSnapshot`.
   - Record bounded sliding-window (`[t - 4, t]`, `<= 64` per category) collision impact positions and sub-emitter trigger origins inside `Simulate()` and pass snapshots into `BuildSnapshot()`, keeping trajectory hashes and counts bit-identical.
2. Update `src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`:
   - Add `public sealed record VfxCurveKey(float Time, float Value);` and optional `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<VfxCurveKey>? SizeKeys { get; set; }` on `VfxEmitterModel`, deep-copied in `Clone()`.
   - Add `VfxEmitterModel.BuildSizeLutFromKeys(IReadOnlyList<VfxCurveKey>? keys)` and peak-preserving `VfxEmitterModel.ExtractAdaptiveSizeKeys(float[]? lut16, int maxKeys = 8)`.
3. Update `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringSession.cs`:
   - Add trailing optional `OldSizeKeys = null`, `NewSizeKeys = null` to `VfxFieldChange`.
   - Extend `CommitSizeCurveEdit(...)` with trailing optional `IReadOnlyList<VfxCurveKey>? sizeKeys = null` validating `2..8` finite keys, sorting by `Time`, storing both `SizeKeys` and `SizeOverLifeLut`, and wiring full `Undo` / `Redo` / `SelectiveUndo` (`SizeKeysEqual` overlap detection + restoration).

### M2 — Workspace Model Toggles & Keyframe Commit Wiring (`Atlantis.Editor.Model`)
1. Update `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`:
   - Add `ShowGizmos` (default `true`), `SetShowGizmos(bool)`, `ShowSubEmitters` (default `true`), `SetShowSubEmitters(bool)`.
   - Add `CommitSizeKeys(string emitterId, IReadOnlyList<VfxCurveKey> keys)` and `ExtractSizeKeysFromEmitter(VfxEmitterModel? em)` + normalized-age helper `ComputeEmitterNormalizedAge(VfxEmitterModel? em, int currentTick)`.

### M3 — Studio 3D Viewport Gizmos & Interactive Keyframe Curve/Gradient UI (`Atlantis.Editor`)
1. Update `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorTheme.cs` (add compact Lucide-style icons if needed, e.g. `IconGizmo` / `IconLink`).
2. Update `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorWindow.cs`:
   - Add `Gizmos` and `Links` overlay toggles in the Author toolbar alongside `Grid`, `Bounds`, `Overdraw`, `Lighting`, synced on `Refresh()`.
3. Update `src/editor_app/Atlantis.Editor/VfxEditor/VfxViewportPanel.cs`:
   - Render analytic 3D collision planes (`CollisionMode != None` at `CollisionPlaneY`) + fading `CollisionMarkers` impact rings (`Bounce` ring+tick, `Kill` cross).
   - Render selected emitter `Point` / `Sphere` / `Cone` 3D emit-shape wireframes at `LocalOffset`.
   - Render sub-emitter DAG curved dashed arcs (`OnBirth` cyan / `OnDeath` violet / `OnCollision` orange) with arrowheads + trigger rule badges + fading `SubEmitterMarkers` trigger burst diamonds.
   - Add `[COL N]` and `[DAG N]` HUD pills when applicable; suppress overlays cleanly during `ShowOverdraw` mode.
4. Update `src/editor_app/Atlantis.Editor/VfxEditor/VfxInspectorPanel.cs`:
   - Upgrade Size-over-Life 2D Curve editor to dynamic `2..8` `(Time, Value)` keyframes: 2D X/Y handle drag, click empty curve to insert, right-click handle to delete, `+ Key` / `− Key` / `Key Combo` / `Time` & `Scale` sliders, auto-scaled Y axis, live floating `(t, val)` drag/hover badge, vertical normalized-age playhead line, and lossless preset commits.
   - Upgrade Color-over-Life Gradient bar with right-click stop deletion, overlaid Alpha (`0..1`) curve polyline, floating drag readout badge, and synced normalized-age playhead line.

### M4 — Unit, Session, Workspace & Studio Smoke Verification (`tests/`, `docs/`)
1. Add tests in `tests/csharp/Atlantis.Vfx.Tests/Program.cs`:
   - `VfxCpuSimulator` 3D `CollisionMarkers` (`Bounce` & `Kill` exact plane Y, sliding window & cap) and `SubEmitterMarkers` (`OnBirth`/`OnDeath`/`OnCollision` origin & spawn counts) + trajectory-hash bit-identity.
   - `SizeKeys` lossless JSON round-trip, `null`-omission legacy bit-identity, `BuildSizeLutFromKeys`, `ExtractAdaptiveSizeKeys` peak preservation, `CommitSizeCurveEdit` validation (`<2`/`>8`/NaN), `Undo`/`Redo`, and `SelectiveUndo` (`PreserveHumanOverlap` & `AbortOnOverlap`).
2. Add tests in `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`:
   - `ShowGizmos` / `ShowSubEmitters` toggle & event notifications, `CommitSizeKeys` + `Undo`/`Redo` + `ExtractSizeKeysFromEmitter` round-trip, `ComputeEmitterNormalizedAge` (including looping/startTick), and `--vfx-smoke` headless Studio launch with `debris_shatter` (collision) and `firework_burst` (sub-emitters).
3. Run full pure-managed verification (out-of-tree `--artifacts-path build/csharp_extra`, `-c Release -warnaserror -nr:false`):
   - `Atlantis.Vfx.Tests` (all 4 suites)
   - `Atlantis.Editor.Tests --repo <worktree>` + `Atlantis.Editor --vfx-smoke`
   - `cmake/check_editor_app_packages.cmake` + `tests/csharp/check_csharp_rules.cmake` + `STRAY_BIN_OBJ=0`.
4. Update `docs/specs/README.md` with Spec 0324 upon approval.

## File List (Hard Ceiling)

### Docs
- `docs/specs/0324-vfx-studio-viewport-gizmos-and-keyframe-curves.md`
- `docs/plans/0324-vfx-studio-viewport-gizmos-and-keyframe-curves.md`
- `docs/adr/0358-vfx-simulation-event-markers-and-lossless-size-curve-keys.md`
- `docs/specs/README.md`

### Pure-Managed Authoring (`Atlantis.Vfx.Authoring`)
- `src/csharp/Atlantis.Vfx.Authoring/VfxCpuSimulator.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringSession.cs`

### Studio Model & Avalonia UI (`Atlantis.Editor.Model`, `Atlantis.Editor`)
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorTheme.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorWindow.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxViewportPanel.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxInspectorPanel.cs`

### Tests
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`

## Verification Checklist (Mapped to Spec 0324 Requirements)

- [x] **R1 / R2 (`Atlantis.Vfx.Tests`):** Build & run all 4 `Atlantis.Vfx.Tests` suites (`-c Release -warnaserror -nr:false --artifacts-path build/csharp_extra`) verifying collision/sub-emitter markers, trajectory bit-identity, `SizeKeys` lossless round-trip, `ExtractAdaptiveSizeKeys`, `BuildSizeLutFromKeys`, and `SelectiveUndo` — 100% pass.
- [x] **R2 / R3 / R4 (`Atlantis.Editor.Tests` + `--vfx-smoke`):** Build & run `Atlantis.Editor.Tests --repo <worktree>` and `Atlantis.Editor --vfx-smoke` — 100% pass.
- [x] **Package, Boundary & Hygiene Checks:** `cmake/check_editor_app_packages.cmake` PASS, `tests/csharp/check_csharp_rules.cmake` PASS, zero C++/shader/RHI/C ABI/`.avfx` v5/`Atlantis.Engine`/`Atlantis.Mcp`/`allowed_packages.txt` changes, `STRAY_BIN_OBJ=0`, `git diff --check` clean, 0 broken doc links.
