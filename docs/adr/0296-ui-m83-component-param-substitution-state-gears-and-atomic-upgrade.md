# ADR 0296: UI-M8.3 Component `$param:` Substitution, Extended Controller Gears, and Atomic Upgrade Operations

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-21 (joint Spec 0259 + ADR 0296 + Plan 0259 sign-off)
- **Related Spec:** [Spec 0259](../specs/0259-ui-m83-components-controllers-and-upgrades.md)

## Context

Atlantis UI (`atlantis.ui/1`, `atlantis.ui_component/1`) already supports component expansion, part overrides, named slots, finite-state controllers, and read-only upgrade checks, but cannot serialize component `params`/`controllers`, bind template props to parameters (`$param:`), route instance `controller.<name>` bindings into template controllers, drive border/opacity/interactive-disabled state gears, or execute diff-previewed undoable component upgrades and controller edits across Editor and MCP without bypassing the single-writer transaction log or expanding the closed 9-tool MCP tier.

## Decision

1. **`$param:<name>` template substitution & canonical serialization:** `UiComponentResolver.SerializeComponent` persists `params` and `controllers` in canonical order, and `UiComponentResolver.ExpandNode` substitutes `"$param:<name>"` on any template node prop from instance parameter values or declared defaults without mutating templates. Component-scoped `bindings["controller.<name>"]` routes automatically to `<instanceId>/<name>`.
2. **Rich transient controller gears with interactive disable sync:** Extend `UiRuntimeNode` with `RuntimeBorderColorOverride`/`RuntimeBorderWidthOverride` (read in `UiBatchBuilder` at `0 B/frame`) and extend `UiControllerState.ApplyDefinition` to support `opacity`, `borderColor`, `borderWidth`, and full `setDisabled` interactivity/focus cleanup so one component switches cleanly across `empty`/`selected`/`disabled`/`equipped` states without duplication.
3. **Strict commit separation via undoable authoring operations (`UpgradeComponent`, `SetController`, `RemoveController`):** Instance edits (`SetProperty`/`ClearOverride`), template file saves (`SaveComponentTemplate`), and instance dependency upgrades (`UpgradeComponent`) commit as separate transactions. `UpgradeComponent` runs full `UiComponentUpgrader.CheckUpgrade` (parameters, part overrides, slots, bindings, events, required bindings, digest) and refuses atomically on any breaking conflict while keeping the prior version & digest untouched.
4. **Closed 9-tool MCP surface preserved:** Expose enriched component metadata (`version`, `digest`, `parameters`, `controllers`, `availableUpgrades`) additively in `ui.describe` and accept `upgradeComponent`/`setController`/`removeController` operations inside existing `ui.preview_diff` and `ui.commit`.

## Consequences

### Positive

- Reuses one `ItemSlot` component across Inventory and Equipment bars with zero template duplication and full Editor/MCP diagnostic field parity.
- Every controller edit and component upgrade participates in revision OCC, scope/lock guards, dry-run `ui.preview_diff`, idempotent `requestId`, and forward-revision Undo/Redo.
- Zero C++, shader, C ABI, NuGet, or MCP-tool-count changes; `0 B/frame` steady state preserved.

### Negative / Trade-offs

- Breaking component upgrades intentionally require explicit user/AI resolution of reported conflicts rather than auto-deleting local overrides; this prioritizes designer work protection over silent migration.
