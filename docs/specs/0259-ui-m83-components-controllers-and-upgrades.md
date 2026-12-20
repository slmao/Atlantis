# Spec 0259: UI-M8.3 Component Parameters, Slots, Instance Overrides, State Controllers & Safe Upgrade

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0259](../plans/0259-ui-m83-components-controllers-and-upgrades.md)
- **Approval:** slmao, 2026-12-21 (joint Spec 0259 + ADR 0296 + Plan 0259 sign-off)
- **Related ADR(s):** [ADR 0296](../adr/0296-ui-m83-component-param-substitution-state-gears-and-atomic-upgrade.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Extends Atlantis UI (`atlantis.ui/1`, `atlantis.ui_component/1`, zero C++/shader/C ABI/NuGet changes, closed 9-tool `ui.*` MCP tier unchanged) with **M8.3 Component & State Authoring**: full component parameter serialization & `$param:` substitution, component-scoped state controller bindings & rich visual/interactivity gears (`empty`/`selected`/`disabled`/`equipped`), undoable authoring operations for controllers and diff-previewed component upgrades (`SetController`, `RemoveController`, `UpgradeComponent`), full Editor Inspector cards for parameters/slots/overrides/controllers/upgrades, and shared MCP schema/upgrade context.

## Motivation / Problem Statement

After M8.2 (`PR #668`), Atlantis has 13 widgets and responsive layout, but reusable game UI components (such as an `ItemSlot` shared across RPG Inventory and Equipment bars) lack key authoring workflows: `SerializeComponent()` omits `params` and `controllers`; component templates cannot reference `$param:<name>` on child parts; instance `controller.<name>` bindings fail template-controller prefixing; `UiControllerState` omits `opacity`/`borderColor`/`borderWidth` and interactive disable sync; `UiComponentUpgrader` checks only parts/slots (not parameters/bindings) and has no atomic undoable upgrade operation; and the Editor Inspector projects no parameter schemas, slots, override lists, controller page switches, or upgrade diff previews on component instances. Per Blueprint Chapter 21 (M8.3), these must land before M9 RPG Inventory.

## Goals

- Share a single `ItemSlot@1.0.0` component template across Inventory and Equipment instances; editing one instance never mutates the template or sibling instances.
- Switch instances seamlessly across `empty`, `selected`, `disabled`, and `equipped` states via template/document `Controllers` and data bindings without duplicating components.
- Support diff-based component upgrade preview and separate atomic upgrade commits (`UpgradeComponent`): safe upgrades preserve valid parameters, overrides, slots, and bindings; breaking upgrades report every conflict on the exact target field and preserve the previous version & digest intact.
- Provide full visual Inspector cards (parameters, slots, instance overrides, controller page switching/editing, and upgrade diff preview) in Editor and identical schema/upgrade/controller authoring over the closed 9-tool MCP surface.

## Non-Goals

- Standalone `Window`/`Popup`/`Modal`/`Tooltip` z-layer manager (`M8.4`), keyframe transition timelines (`M8.5`), drag-and-drop/multi-select/gamepad (`M8.6`), or automatic destructive migration scripts that silently drop conflicting overrides.

## Requirements

### Functional

- **R1 (Component Parameters, `$param:` Substitution & Canonical Serialization):**
  - Serialize and parse `params` (including optional `min`, `max`, `allowedEnums`) and `controllers` cleanly in `UiComponentDefinition.Parse` / `UiComponentResolver.SerializeComponent`.
  - Resolve `"$param:<ParamName>"` values on any template node property during `UiComponentResolver.ExpandNode` using instance overrides or declared parameter defaults, recording exact `UiPropProvenance` (`InstanceOverride` vs `ComponentDefault`) without mutating the template.
  - Route `bindings["controller.<ctrlName>"]` on a component instance to `<instanceId>/<ctrlName>` when the template declares `<ctrlName>` (or document-level `<ctrlName>` otherwise) in both `UiComponentResolver` and `UiDocumentValidator`.
- **R2 (Complete State Controller Gears & Undoable Authoring Ops):**
  - Extend `UiRuntimeNode` (`RuntimeBorderColorOverride`, `RuntimeBorderWidthOverride`) and `UiBatchBuilder` (`0 B/frame` steady state), and extend `UiControllerState.ApplyDefinition` to drive `visible`, `disabled` (synchronizing interactivity/focus via `setDisabled`), `opacity`, `color`/`textColor`, `backgroundColor`, `borderColor`, `borderWidth`, and `text`/`label`.
  - Add undoable `UiOpKind.SetController` and `UiOpKind.RemoveController` in `UiOperations` / `UiAuthoringSession` / `UiAuthoringProtocol` (with full Undo/Redo, scope/lock checks, and MCP `ui.commit`/`ui.preview_diff` support) and validate controller gear targets/pages in `UiDocumentValidator`.
- **R3 (Diff-Based Safe Component Upgrade & Commit Separation):**
  - Extend `UiComponentUpgrader.CheckUpgrade` and `UiUpgradeReport` to check instance parameters, part overrides, slots, part-qualified bindings/events, required bindings, and digest integrity, returning `FromDigest`, `ToDigest`, `PreservedParameters`, `PreservedOverrides`, `PreservedSlots`, `AddedParameters`, `AddedParts`, `AddedSlots`, and exact `Conflicts`.
  - Add undoable `UiOpKind.UpgradeComponent` (`Target`, `Component`, optional `Digest`) in `UiAuthoringSession` / `UiAuthoringProtocol`: enforces commit separation between instance edits, shared template edits, and dependency upgrades; refuses breaking upgrades atomically while preserving the old version & digest; preserves all valid overrides/slots/bindings on safe upgrades.
- **R4 (Editor Visual Cards & Shared MCP Projection):**
  - **Editor Model & UI:** Extend `UiInspectorProjection` / `UiInspectorSnapshot` for component instances with `Parameters`, `Slots`, `PartOverrides`, `Controllers`, `ComponentSpecifier`/`Digest`, and `UpgradePreviews`; expose `PreviewComponentUpgrade`, `UpgradeComponentInstance`, `SaveComponentTemplate`, and undoable `SetControllerOperation`/`RemoveControllerOperation` on `UiEditorWorkspaceModel`; render Parameters, Slots, Instance Overrides (with `↺` reset), State Controllers (live page toggles), and Upgrade Diff Preview cards in `UiInspectorPanel` and multi-gear editing in `UiEditorWindow`.
  - **MCP (closed 9-tool tier unchanged):** Enrich `ui.describe` `componentDetails` additively with `version`, `digest`, `parameters` (kind/default/enums), `controllers` (name/pages/defaultPage), and `availableUpgrades`; support `upgradeComponent`, `setController`, and `removeController` inside existing `ui.preview_diff` (diff preview without writing) and `ui.commit`.
- **R5 (3-Way Parity Sample & Verification):**
  - Add saveable M8.3 sample fixture set (`ItemSlot@1.0.0`, safe `ItemSlot@2.0.0`, breaking `ItemSlot@3.0.0`, `inventory_equipment_m83.ui.json`) reusing `ItemSlot@1.0.0` in both Inventory and Equipment bars across `empty`/`selected`/`disabled`/`equipped` states, verified across manual Editor authoring, independent AI MCP authoring, human handoff, safe v1→v2 upgrade, breaking v2→v3 refusal, `T01` round-trip, Release `0 B/frame`, and live Vulkan (`VVL=0`).

### Non-functional

- **Performance:** Steady-state `UiInstance.BuildBatches()` with expanded component instances and active state controllers stays `0 B/frame` in Release.
- **Compatibility:** Existing M1–M8.2 screens (`RuinsAdventure`, `TimedRacing`, `settings_inventory.ui.json`, `responsive_inventory.ui.json`) remain byte-identical and unchanged.
- **Portability:** Pure managed C#/.NET 10, zero NuGet additions, zero C++/shader/C ABI changes; Windows & Android compatible.

## Proposed Design

1. **Core Components, Controllers & Upgrader (`Atlantis.Ui.Core`):** Complete `params`/`controllers` serialization & `$param:` expansion in `UiComponentDefinition.cs` + `UiComponentResolver.cs`; add `RuntimeBorderColorOverride`/`RuntimeBorderWidthOverride` in `UiLayoutEngine.cs` + `UiBatchBuilder.cs`; expand `UiControllerState` gears + `setDisabled` sync in `UiControllerDefinition.cs` + `UiBindingEvaluator.cs` + `UiInstance.cs`; extend `UiComponentUpgrader.cs` and `UiDocumentValidator.cs`.
2. **Authoring & MCP Ops (`Atlantis.Ui.Authoring`):** Add `UpgradeComponent`, `SetController`, `RemoveController` to `UiOperations.cs`, `UiAuthoringSession.cs`, `UiAuthoringProtocol.cs`, and enrich `UiAuthoringServer.HandleDescribe`.
3. **Editor Model & Visual Panels (`Atlantis.Editor.Model`, `Atlantis.Editor`):** Upgrade `UiInspectorProjection.cs`, `UiEditorWorkspaceModel.cs`, `UiInspectorPanel.cs`, and `UiEditorWindow.cs` to surface visual parameter/slot/override/controller/upgrade editing without raw JSON.

## Architectural Impact

Yes — adds `$param:` template substitution, extended controller gear channels (`opacity`/`borderColor`/`borderWidth`), expanded `UiUpgradeReport` diff contract, and 3 undoable authoring operation kinds (`UpgradeComponent`, `SetController`, `RemoveController`). Recorded in [ADR 0296](../adr/0296-ui-m83-component-param-substitution-state-gears-and-atomic-upgrade.md). Zero C++/shader/C ABI/NuGet/MCP-tool-count changes.

## Alternatives Considered

- **Auto-upgrade instances on catalog reload:** Rejected — violates Blueprint Chapter 21 commit separation ("应用实例差异、修改公共模板和升级依赖分开提交") and risks silent breakage of existing screens; explicit diff-previewed `UpgradeComponent` transactions keep version & digest pinning deterministic and undoable.
- **Add new `ui.upgrade_component` / `ui.edit_controller` MCP tools:** Rejected — violates ADR 0285 closed 9-tool tier; carrying `upgradeComponent`/`setController`/`removeController` as operations in `ui.preview_diff` + `ui.commit` preserves the exact 9-tool contract and reuses locks, scope, revision OCC, and undo automatically.

## Testing & Verification Plan

- **Unit tests (`Atlantis.Ui.Tests`):** New `UiM83ComponentsAndStatesTests.cs` covering `ItemSlot@1.0.0` reuse in Inventory & Equipment, `$param:` substitution, instance override isolation (template untouched), all 4 states (`empty`/`selected`/`disabled`/`equipped`) including disabled click blocking & visual gear overrides, safe v1→v2 upgrade preserving overrides/slots/bindings + Undo/Redo, breaking v2→v3 refusal listing every conflict while preserving v2, and `T01` byte-identical round-trip.
- **Editor & MCP tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`):** Inspector parameter/slot/override/controller/upgrade projection, visual upgrade preview & commit, separate template save, MCP `ui.describe` component details, AI `ui.preview_diff` + `ui.commit` for `setController` & `upgradeComponent`, conflict field parity between Editor & MCP, and human handoff.
- **Runtime / Vulkan / Zero-Alloc (`Atlantis.Engine.Tests`):** Release `0 B/frame` steady-state verification on `inventory_equipment_m83.ui.json`, live Vulkan GPU render of multi-state `ItemSlot` instances (`live-ui-batches`, `VVL=0`), Avalonia `--ui-smoke` (`exit=0`), and full regression suite (`csharp: rules`, `ui-*`, `editor_app:*`, `mcp:*`, `--gate --applies`).

## Risks & Open Questions

- **Component digest stability:** Keep `UiComponentDefinition.ComputeCanonicalDigest()` deterministic across parse/serialize round-trips (including `params` and `controllers` only if present or preserving existing `id`/`version`/`root` compatibility — wait: let's keep existing `ComputeCanonicalDigest()` format compatible when `params`/`controllers` are empty so existing digests stay stable, and include canonical `params`/`controllers` when non-empty so parameter/controller template changes produce distinct digests!).

## Out of Scope / Future Work

M8.4 Window/Popup/Modal/Tooltip manager, M8.5 timeline transitions, M8.6 drag-and-drop/multi-select/gamepad, and M9 full RPG Inventory playable sample.
