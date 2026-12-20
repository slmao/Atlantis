# ADR 0282: Component Override Precedence, Visual State Controllers & Zero-Load `atlantis.ui_catalog/1`

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint M3+M4 human sign-off; renumbered `0281→0282` after PR #648)
- **Related Spec:** [Spec 0241](../specs/0241-ui-components-themes-controllers-bindings-and-samples.md)
- **Amends:** [ADR 0251](0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md), [ADR 0278](0278-ui-managed-assembly-boundary-and-single-writer-session.md), [ADR 0279](0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md)

Follow [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

Reusable UI components (`RaceHUD@1.2.0`, `Counter@1.0.0`, `MenuButton@1.0.0`), semantic themes, interactive/gameplay state transitions, and live HUD data bindings must work identically across `Atlantis.Ui.Core`, `Atlantis.Editor` (which must never load user `GameLogic.dll`, [ADR 0251](0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md)), and `Atlantis.Engine` (which requires `0 B/frame` steady-state updates and no per-screen C# codegen).

## Decision

1. **Deterministic Component Resolution & Precedence Chain:** Components (`atlantis.ui_component/1`, addressed by `id@SemVer` + SHA-256 `digest`) expand into deterministic `<instanceId>/<partId>` runtime nodes without mutating template definitions. Property resolution follows `Default → Theme → ComponentDefault → InstanceOverride → BreakpointOverride → ControllerVisual`; template upgrades run an explicit compatibility check (`CheckComponentUpgrade`) and never silently discard conflicting overrides.
2. **Visual-Channel State Controllers:** Named finite-state controllers (`UiControllerDefinition`) override visual/visibility properties on a transient channel (never writing back to `.ui.json`), with `UiInputRouter` auto-syncing hover/press/disabled and `UiInstance` reflowing `Stack` layout + recovering focus when a focused node becomes hidden/disabled.
3. **Zero-Load `atlantis.ui_catalog/1` & Handle-Keyed `UiDataContext`:** Projects declare typed data ports, actions, component/theme registries, and localization tables in static JSON (`assets/ui/ui_catalog.json`) read by Editor/CLI/MCP without loading `GameLogic.dll`. Runtime updates write typed values via pre-registered `UiPortId` handles (`0 B/frame` steady state), leaving gameplay calculation strictly inside `GameLogic`.
4. **Single Active Renderer Per Page During Migration:** Migrated `RuinsAdventure` and `TimedRacing` screens render exclusively through `IGameContext.Ui` (`context.Hud.Clear()`), leaving legacy `IHudView`/`MenuScreen`/`HudHost` intact for unmigrated demos and debug overlays.

## Consequences

- **Positive:** Zero-load Editor/AI binding discovery; zero-alloc HUD updates; safe template upgrades preserving designer overrides; zero per-screen codegen; 100% backward compatibility for existing games and replays.
- **Trade-offs:** Game projects maintain `assets/ui/ui_catalog.json` alongside gameplay data adapters (validated by tests and future UI-M6 `atlantis_project check`).

## Alternatives Considered

- **Reflect `GameLogic.dll` in Editor for UI ports:** Rejected — violates [ADR 0251](0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md) zero-load safety.
- **Per-screen C# code generation:** Rejected — adds rebuild latency for pure layout/text edits and contradicts Blueprint §07.
