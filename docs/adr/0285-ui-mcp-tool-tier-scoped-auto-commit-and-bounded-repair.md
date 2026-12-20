# ADR 0285: Mode-Gated `ui.*` MCP Tool Tier, Scoped Auto-Commit & Bounded Auto-Repair

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint M5+M6 human sign-off; renumbered `0284→0285` after PR #652)
- **Related Spec:** [Spec 0244](../specs/0244-ui-ai-authoring-cli-and-mcp.md)
- **Amends:** [ADR 0138](0138-agent-tool-layer-host.md), [ADR 0278](0278-ui-managed-assembly-boundary-and-single-writer-session.md)

Follow [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

`Atlantis.Mcp` ([ADR 0138](0138-agent-tool-layer-host.md)) is a stdio MCP host pinned to one NuGet package (`ModelContextProtocol`) speaking `atlantis.remote/1` to a 3D Runtime. UI-M5 needs AI agents to inspect, preview, auto-repair, and co-edit `.ui.json` screens through the same single-writer `Atlantis.Ui.Authoring` rules ([ADR 0278](0278-ui-managed-assembly-boundary-and-single-writer-session.md)) without requiring a 3D Vulkan Runtime or adding NuGet packages.

## Decision

1. **Zero-NuGet UI References in `Atlantis.Mcp`:** `Atlantis.Mcp` adds `<ProjectReference>` to pure-managed `Atlantis.Ui.Core` and `Atlantis.Ui.Authoring`, leaving `src/mcp/allowed_packages.txt` strictly unchanged (`ModelContextProtocol` only).
2. **Mode-Gated Closed `ui.*` Tool Tier:** Existing `--session` (3D Runtime only) keeps its closed tool list unchanged. Passing `--ui-session <ui-session.json>` (live loopback Editor session) or `--ui-dir <assets/ui>` (headless local session, no 3D Runtime required) registers exactly nine closed `ui.*` tools (`describe`, `read`, `query_layout`, `preview_diff`, `commit`, `undo`, `redo`, `save`, `validate_and_repair`).
3. **Shared Authoring Preview & Bounded Deterministic Repair:** Dry-run semantic diff, multi-viewport `UiInstance` layout probing, and bounded deterministic auto-repair (`UiEditGrant` scope/lock/budget enforcement) live inside `Atlantis.Ui.Authoring`, invoked identically by `Atlantis.Ui.Cli` and `Atlantis.Mcp`. Unrecoverable, locked, or stale mutations abort atomically with zero writes.

## Consequences

- **Positive:** Single MCP binary supports UI-only, 3D-only, and combined 3D+UI workflows; zero new NuGet packages; 100% behavioral parity between CLI, MCP, and Desktop Editor; existing 3D MCP tests stay untouched.
- **Trade-offs:** `Atlantis.Mcp`'s `packages.lock.json` adds two `"type": "Project"` entries; `src/mcp/CMakeLists.txt` adds `atlantis_csharp_ui_core` + `atlantis_csharp_ui_authoring` build dependencies.

## Alternatives Considered

- **Separate `Atlantis.Ui.Mcp` executable:** Rejected — duplicates NuGet allow-list/lockfile governance and splits combined 3D + UI agent workflows.
- **Direct `.ui.json` file writes from MCP:** Rejected — breaks single-writer optimistic revisions, locks, selective undo, and live Editor sync.
