# ADR 0333 鈥?VFX Document Identity, Typed Atomic Selective Undo, Session-Level Synchronization & Lossless Color Stops

- **Status:** Proposed
- **Date:** 2026-12-24
- **Spec:** [Spec 0298](../specs/0298-vfx-v1r1-asset-safety-and-coauthoring.md)
- **Plan:** [Plan 0298](../plans/0298-vfx-v1r1-asset-safety-and-coauthoring.md)
- **Extends:** [ADR 0327](0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md), [ADR 0331](0331-vfx-custom-mesh-local-lights-gpu-compute-and-depth-collision.md), [ADR 0332](0332-vfx-indirect-compaction-hot-reload-and-v1-release-acceptance.md)

## Context

Post-merge review of VFX V1 (`695e9796`) revealed that several early authoring shortcuts 鈥?overwriting `DocumentSlot` on duplicate IDs, checking external disk changes only after an initial save, recording only scalar `double` summaries in `VfxFieldChange`, placing RPC synchronization only on `VfxAuthoringServer`, leaving `Undone` flags unsynchronized on `Redo`, and resampling multi-stop gradients to 4 fixed LUT indices on UI refresh 鈥?create real risks of losing artist edits during Human + AI co-editing.

## Decisions

### D1 鈥?Distinct Activate / Create-Variant / Reload Identity Semantics
- `VfxAuthoringSession` separates **activating** an already-open document (preserving edits, revision, staged proposals, history, and path binding), **creating a variant** (allocating a unique document ID when unnamed, or refusing duplicate explicit IDs without mutating the existing slot), and **explicitly reloading/resetting** (requiring explicit confirmation when dirty).
- Files opened from distinct canonical paths that share the same declared JSON `id` receive unique disambiguated session IDs instead of shadowing each other.

### D2 鈥?Exclusive First-Save Creation & Bound-File Deletion Detection
- When saving to a path without a matching `DiskSha256` baseline and `forceOverwrite=false`, `VfxAuthoringSession.Save` refuses if the file already exists (`FileAlreadyExists`) and creates new files exclusively (`FileMode.CreateNew`) so existing project assets cannot be silently overwritten.
- When saving a bound file whose `CanonicalPath` disappeared on disk, `Save` reports `FileDeletedExternally` rather than silently recreating it unless `forceOverwrite=true`.

### D3 鈥?Atomic Field Expansion & Typed Before/After `VfxFieldChange`
- Compound or side-effecting scalar edits (`lifeTicks` -> `lifeTicksMin` + `lifeTicksMax`, `count` + auto-expanded `capacity`, clamped min/max siblings) record every modified atomic field so conflict detection and rollback never miss partial overlaps or drop ranges.
- Non-scalar edits (`sizeOverLifeLut`, `colorOverLifeLut`, `customMeshAssetGuid`) record full typed before/after payloads (`float[]`, `string?`, `VfxGradientStop[]`) on `VfxFieldChange`. `SelectiveUndo` executes on a cloned candidate, validates via `VfxBinaryCompiler.Validate`, and commits atomically or leaves state completely unchanged.

### D4 鈥?Session-Owned Single-Writer Lock, Unified Policy & Stack-Synchronized Undo/Redo
- `VfxAuthoringSession` owns a single synchronization lock guarding every public read and write so Editor UI threads and loopback RPC threads serialize through the same transaction boundary while emitting notifications outside the lock.
- Every mutating entry point (`CreateFromTemplate`, `Review(accept:true)`, `Commit*`, `UndoLast`, `Redo`, `SelectiveUndo`, `SetEmitterAiLock`) enforces `VfxActorKind` and `Policy.AllowAiDraftWrites`.
- Undo/Redo stacks store `UndoFrame(DocumentSnapshot, HistoryUndoneSnapshot)` so transaction active flags stay exact across arbitrary `Undo`/`Redo`/`SelectiveUndo` sequences, while per-emitter AI locks are preserved across Undo/Redo.

### D5 鈥?Optional Lossless `colorStops` in `atlantis.vfx/1` (`.avfx` v5 Unchanged)
- `VfxEmitterModel` adds optional `colorStops` (`VfxGradientStop[]`, omitted from JSON when `null`). Existing `.vfx.json` files and `.avfx` v5 binary compilation outputs remain bit-identical, C++ `parseVfxSource` ignores optional authoring metadata cleanly, and the Editor preserves authored stops (2鈥?) without destructive 4-point resampling.

## Consequences

- **Positive:** Eliminates all P0/P1 authoring data-loss and authorization-bypass paths while preserving 100% backward compatibility with existing `.vfx.json` assets, `.avfx` v5 SHA-256 parity, and the closed 8-tool MCP `vfx.*` surface.
- **Negative / Trade-offs:** Adds minor memory overhead per undo frame (a small `bool[]` alongside the cloned document) and optional `colorStops` JSON array when an artist uses the multi-stop gradient editor.

## Alternatives Considered

- **Storing full document diffs instead of typed field changes:** Rejected because forward-revision `SelectiveUndo` requires exact per-field overlap detection (`AbortOnOverlap` / `PreserveHumanOverlap`) across independent subsequent edits.
- **Bumping `.avfx` to v6 to embed color stops:** Rejected because runtime shaders consume the baked 16-sample RGBA LUT only; storing stops as optional authoring metadata in `.vfx.json` keeps `.avfx` v5 frozen and zero-overhead at runtime.
