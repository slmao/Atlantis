# ADR 0293: UI-M8.1 Core Widget Contracts, Typed Collection Ports, and Additive IME Input

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint Spec 0255 + ADR 0293 + Plan 0255 sign-off)
- **Related Spec:** [Spec 0255](../specs/0255-ui-m81-inventory-and-settings-widgets.md)

## Context

Atlantis UI (`atlantis.ui/1`) currently exposes 7 core widgets (`Panel`, `Stack`, `ScrollView`, `Text`, `Image`, `Button`, `ProgressBar`), scalar `UiDataContext` ports (`Int`, `Double`, `Bool`, `String`), and pointer/touch/nav-only `UiInputSnapshot`. Blueprint Chapter 21 (M8.1) requires 6 inventory & settings widgets (`Grid`, `List`, `Toggle`, `Slider`, `Dropdown`, `InputField`) shared across Core, Authoring, Editor, and MCP without bumping the document schema version, expanding the 9-tool MCP surface, adding NuGet packages, or changing the native C++/Vulkan C ABI.

## Decision

1. **First-class core schemas (`atlantis.ui/1` additive):** Register `Toggle`, `Slider`, `Dropdown`, `InputField`, `List`, and `Grid` directly in `UiWidgetCatalog.Default` and `UiBindableProperties`. Editor palette/inspector and MCP `ui.describe` project directly from this single catalog; the closed 9-tool `ui.*` MCP surface remains unchanged.
2. **Typed collection ports + unified business-key virtualization:** Extend `UiDataContext` with versioned `IReadOnlyList<UiCollectionItem>` slots (`Key`, `Label`, `Subtitle`, `Icon`, `Disabled`, `Badge`). `List` and `Grid` nodes with `dataSource` auto-bind to `O(visible)` pooled virtual controllers (`UiVirtualList` / `UiVirtualGrid`) sharing M7.2 business-key (`ItemKey`) focus/selection tracking and stale-capture cancellation across 1,000+ filtered items.
3. **Additive value & IME input contracts:** Extend `UiInputSnapshot` additively with `TextInput`, `BackspacePressed`, `ImePreedit`, and `ImeCommit`, and extend `UiActionEvent` additively with `Value` (default `null`). `InputField` treats `ImePreedit` as transient visual composition (0 mutations, 0 `change`/`submit` events, suppresses `Submit`) and commits `ImeCommit` atomically in a single `change` event.
4. **Late-pass `Dropdown` popup rendering & hit-testing:** Open `Dropdown` option menus render in a late overlay pass inside `UiBatchBuilder` (clipped to screen bounds rather than ancestor `ScrollView` clips) and take top-most hit-test priority in `UiInputRouter` while open, without introducing a full `Popup`/`Modal` manager (deferred to M8.4).

## Consequences

### Positive

- Single source of truth across runtime, validator, Editor palette/inspector, and AI MCP (`ui.describe`).
- 100% source- and document-compatible with all existing M1–M7.2 screens (`RuinsAdventure`, `TimedRacing`), zero C++/shader/C ABI/NuGet changes.
- Deterministic, testable Chinese IME composition and 1,000-item filtered business-key selection with `0 B/frame` steady-state rendering.

### Negative / Trade-offs

- Native Win32/Android OS IME message pumps (`WM_IME_COMPOSITION` / Android `InputConnection`) are not wired in M8.1; hosts feed `ImePreedit`/`ImeCommit` into `UiInputSnapshot` through the stabilized contract.
- `Dropdown` overlay handles a single open dropdown cleanly in M8.1 and will integrate into the unified z-layer/focus-trap stack in M8.4.

## Alternatives Considered

- **Building all 6 controls as `.ui_component.json` templates only:** Rejected — cannot express slider drag physics, IME preedit state, dropdown overlay hit-testing, or virtualized multi-column grid culling cleanly.
- **Bumping schema to `atlantis.ui/2`:** Rejected — all 6 widgets serialize cleanly inside `atlantis.ui/1` using existing `UiPropKind` types (including `StringList`).
