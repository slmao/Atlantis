# ADR 0353: Closed 10-Tool GPU-Free `vfx.*` MCP Tier, Typed String Ops on `VfxEditOp`, and Policy-Gated `vfx.package`

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-27, joint Spec 0319 + Plan 0319 + ADR 0353 sign-off)
- **Related Spec:** [Spec 0319](../specs/0319-vfx-mcp-texture-and-package-tools.md)

Record one decision and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

After Specs 0310, 0316, and 0318, Atlantis VFX authoring supports project `.png`/`.atex` textures, Flipbook atlases, Soft Particles/Ribbons, deterministic project packaging (`atlantis.vfx_package/1`), and live Vulkan preview sidecars. However, AI agents connected over `Atlantis.Mcp` (`--vfx-dir` or `--vfx-session`) still have only the original 8 numeric-only `vfx.*` tools and cannot discover project textures/meshes, propose texture or mesh bindings, validate project texture budgets, or run package validation/build/release-check.

Two architectural constraints shape the solution:
1. `Atlantis.Mcp` (ADR-0138, ADR-0285, ADR-0314, ADR-0327) is a pure-managed stdio host with a single pinned NuGet package (`ModelContextProtocol`), closed tool sets, zero native code, zero child-process spawning, and zero GPU requirements in authoring modes (`ui.*`, `anim.*`, `vfx.*`).
2. All AI mutations in `VfxAuthoringSession` must pass through server-enforced locks (`AiLocked`, `AiEditableFields`, `VfxScope`), optimistic revision checks, idempotent `requestId` receipts, staged Review, and lossless `Undo`/`SelectiveUndo`.

## Decision

1. **Expand the closed `vfx.*` MCP tier from 8 to 10 GPU-free tools** by adding exactly two tools to `VfxToolRegistry` and `atlantis.vfx.authoring/1`:
   - `vfx.list_assets` (`vfx.listAssets`): strictly read-only discovery of project `.png`/`.atex` textures (with decoded dimensions/format/mipCount/validity/catalog GUID) and catalog `type=mesh` entries.
   - `vfx.package` (`vfx.package`): project-level `validate` (read-only), `releaseCheck` (read-only, path-jailed to `projectRoot`), and `build` (gated by `VfxSessionPolicy.AllowAiDiskSave` and strictly path-jailed inside `projectRoot`, never allowing writes outside `projectRoot`).
2. **Extend `VfxEditOp` additively with optional `string? TextValue = null`** rather than introducing separate setter tools for textures/meshes, enabling `vfx.propose` to atomically combine string bindings (`textureAssetPath`, `textureAssetGuid`, `customMeshAssetGuid`) with numeric Flipbook/filter/shape/soft-fade fields under one reviewed, selectively-undoable transaction.
3. **Keep `Atlantis.Mcp` strictly process-spawn-free and GPU-free:** do NOT spawn `atlantis_runtime` from `Atlantis.Mcp`; instead enrich `vfx.validate(checkProjectAssets=true)` and `vfx.preview` with deterministic texture/catalog/budget/sidecar readiness diagnostics while live Vulkan preview continues via Studio and `Atlantis.Vfx.Cli preview-vulkan` (Spec 0318).

## Consequences

### Positive

- Closes the complete AI VFX authoring loop over MCP (discover textures/meshes -> inspect -> propose texture + Flipbook + budget edits -> validate against real project assets -> CPU simulate + budget check -> review/selective-undo -> save -> validate/build/release-check package) in both standalone `--vfx-dir` and live Studio `--vfx-session` modes.
- Preserves 100% backward compatibility for existing `VfxEditOp` callers, `atlantis.vfx.authoring/1` clients, 3D/UI/Anim MCP registries, and GPU-free deterministic CI.
- Enforces strict security boundaries (`AllowAiDiskSave` + `projectRoot` containment) on package builds.

### Negative / Trade-offs

- AI agents over MCP cannot directly capture Vulkan PNG renders without invoking `Atlantis.Vfx.Cli preview-vulkan` or Studio's Vulkan Preview; this is an intentional boundary trade-off to keep `Atlantis.Mcp` sandbox-friendly, fast, and GPU-independent.

## Alternatives Considered

- **Spawn `atlantis_runtime --vfx-preview` from a new `vfx.render_preview` MCP tool:** Rejected because it violates `Atlantis.Mcp`'s no-child-process / GPU-free authoring host model and couples authoring MCP tests to Vulkan hardware availability.
- **Add separate `vfx.bind_texture` / `vfx.bind_mesh` tools instead of extending `VfxEditOp`:** Rejected because it fragments multi-field edits across multiple proposals and bloats the closed MCP tool surface.
