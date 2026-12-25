# ADR 0348: Built-In `VfxEmitter` Scene Component & `ViewportOverlay`-Based Scene-to-VFX Studio Live Co-Editing

- **Status:** Accepted
- **Date:** 2026-12-26
- **Author:** AI Agent (directed by slmao)
- **Related Spec:** [Spec 0314](../specs/0314-vfx-scene-editor-coediting-and-vfx-emitter-component.md)
- **Related Plan:** [Plan 0314](../plans/0314-vfx-scene-editor-coediting-and-vfx-emitter-component.md)
- **Extends:** [ADR 0262](0262-built-in-scene-physics-components-and-lifecycle-sync.md), [ADR 0333](0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md), [ADR 0344](0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md), [ADR 0346](0346-vfx-zero-authoring-runtime-package-loader-and-sample-integration.md)

## Context

Main Scene Editor (`Atlantis.Editor`) edits scene hierarchies, transforms, and per-scene gameplay component sidecars (`gameplay/scenes/<sceneGuid>.components.json`, ADR 0262), while VFX Studio (`VfxEditorWindow`) edits `.vfx.json` effects in memory via `VfxEditorWorkspaceModel`. Linking an entity in the Scene Editor to a VFX asset, previewing it in place in the Main Scene Viewport, and hot-reloading Studio edits back to the scene requires three clear architectural choices:

1. **Where scene-entity VFX attachments are persisted.**
2. **How a C11-blittable built-in component addresses standalone `.vfx.json` assets that are not registered in `asset_catalog.txt`.**
3. **How Main Scene Viewport previews attached VFX and reflects live Studio edits without modifying `atlantis.remote/1` or C++ runtime subsystems.**

## Decisions

### D1 — Persist Scene-Entity VFX Attachments via Built-In C11 Component `Atlantis.Engine.VfxEmitter`
- Add `Atlantis.Engine.VfxEmitter` (`40 B`, align `4`, fields `EffectAsset`, `LocalOffset`, `Scale`, `Seed`, `AutoPlay`, `Loop`, `FollowRotation`, `Enabled`) as the third built-in component alongside `BoxCollider` and `TriggerBox` in `BuiltInComponents` (`Atlantis.Engine`) and mirrored by contract in `GameplaySchemaInspectorModel` (`Atlantis.Editor.Model`).
- Reuses 100% of existing `atlantis.scene_components/1` persistence, `GameplayComponentsSession`, `CombinedUndoRouter`, orphan cleanup, `Atlantis.ComponentsCli`, and `atlantis_project` build/publish SHA-256 verification without creating a second per-scene sidecar file or bumping any schema version.

### D2 — Canonical Deterministic Effect GUID (`DeriveEffectGuid`) Across Zero-Coupled Runtime & Authoring
- Standalone project VFX assets (`assets/vfx/*.vfx.json`) packaged by `VfxPackageBuilder` are always keyed by `documentId`, while catalog `type=vfx` assets also carry an optional `CatalogGuid`.
- Define a deterministic RFC-4122 v5-formatted SHA-256 mapping over `"atlantis.vfx.effect.guid/1:" + documentId.Trim()` implemented identically in `VfxPackageLoader.DeriveEffectGuid` (`Atlantis.Engine`) and `VfxDocumentCodec.DeriveEffectGuidString` (`Atlantis.Vfx.Authoring`) and enforced by a cross-assembly parity test.
- `VfxPackageCatalog` and `LoadedVfxPackage` index both explicit `CatalogGuid` and `DeriveEffectGuid(DocumentId)`, preserving `Atlantis.Engine`'s zero-Authoring boundary (ADR 0346) while enabling `VfxEmitter.EffectAsset` to reference any project `.vfx.json` cleanly with zero runtime string allocation.

### D3 — Live Scene Viewport VFX Preview & Real-Time Studio Hot-Reload via Existing `control.setViewportOverlay`
- Render live Scene Viewport VFX previews through `SceneVfxPreviewOverlay` (pure headless model in `Atlantis.Editor.Model`) composed additively into `EditorWorker`'s existing `control.setViewportOverlay` (`ViewportOverlay`, Spec 0066 / ADR-0132), using depth-tested world-space `OverlayPoint`s, velocity/ribbon `OverlaySegment`s, and an emitter anchor gizmo capped at `<= 2,048` points and `<= 1,024` segments.
- Preview document resolution checks open in-memory drafts in the shared `VfxEditorWorkspaceModel` **before** disk `.vfx.json` files, so every Studio edit, undo/redo, or AI proposal immediately hot-reloads into the Main Scene Viewport without adding any new `atlantis.remote/1` RPC, C++ RuntimeControl verb, or renderer code path. Full shader/GPU/CustomMesh Vulkan preview remains one click away via the existing `VfxRuntimePreviewLauncher`.

## Consequences

- **Positive:**
  - Zero C++, Vulkan, shader, RHI, C ABI, `atlantis.remote/1`, `.avfx` v5, or NuGet changes.
  - Zero duplication of scene-sidecar dirty/save/undo/orphan/publish-manifest infrastructure.
  - Instant in-context Studio-to-Scene co-editing hot-reload (including unsaved drafts) plus declarative runtime execution via `SceneVfxEmitterHost`.
- **Trade-offs / Mitigations:**
  - Raw `gameplay/scenes/<sceneGuid>.components.json` stores a deterministic UUID in `EffectAsset` rather than a raw string `documentId`; the Editor Inspector always resolves and renders the friendly `documentId` + relative `.vfx.json` path (and warns explicitly on unresolved GUIDs).
  - `ViewportOverlay` preview renders CPU-simulated points/segments rather than custom GPU/shader meshes; artists needing full shader fidelity can click `Vulkan Preview` in the same Inspector card.

## Alternatives Considered

1. **Dedicated `gameplay/scenes/<sceneGuid>.vfx_bindings.json` sidecar:** Rejected — duplicates `GameplayComponentsSession`, `CombinedUndoRouter`, orphan entity handling, and C++ `atlantis_project` manifest/SHA-256 verification.
2. **New `atlantis.remote/1` RPC (`control.previewVfx`):** Rejected — requires C++ Connection/Remote/Runtime/C# SDK wire-protocol changes (superseding ADR-0106) and conformance-vector churn for an editor preview need that `control.setViewportOverlay` + `VfxRuntimePreviewLauncher` already satisfy cleanly.
3. **Add `String` field kind to `atlantis.scene_components/1`:** Rejected — violates C11 unmanaged blittable layout guarantees of `[AtlantisComponent]` / `BuiltInComponents` (ADR 0262).
