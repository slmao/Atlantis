# Spec 0244: AI UI Auto-Editing via CLI & MCP (Scoped Preview, Auto-Repair & Co-Editing) (UI-M5)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0244](../plans/0244-ui-ai-authoring-cli-and-mcp.md)
- **Approval:** slmao, 2026-12-20 (joint M5+M6 human sign-off authorizing implementation; renumbered `0243→0244` / `ADR 0284→0285` after PR #652 claimed `0243`/`0284`)
- **Related ADR(s):** [ADR 0138](../adr/0138-agent-tool-layer-host.md), [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md), [ADR 0282](../adr/0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md), [ADR 0283](../adr/0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md), [ADR 0285](../adr/0285-ui-mcp-tool-tier-scoped-auto-commit-and-bounded-repair.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **UI-M5**: unified AI UI authoring across `Atlantis.Ui.Authoring`, `Atlantis.Ui.Cli`, and `Atlantis.Mcp` — exposing a closed mode-gated `ui.*` MCP tool tier over stdio (zero new NuGet packages), dry-run semantic/layout preview diffs, authorized-scope auto-commit, deterministic bounded overflow/binding auto-repair, and full end-to-end `T05`–`T07` verification alongside live Editor co-editing.

## Problem & Goals

- UI-M1..M4 delivered canonical `.ui.json` documents, single-writer authoring sessions, desktop visual editing (`Atlantis.Editor --ui-listen`), reusable components, and `atlantis.ui_catalog/1`, but AI agents still lack MCP stdio tools, dry-run diff/layout probes, and bounded auto-repair over the single-writer session.
- **Goals:** Route every AI UI read, preview, diff, repair, commit, undo, redo, and save through the exact same `Atlantis.Ui.Authoring` session & rules used by humans; keep `Atlantis.Mcp` zero-new-NuGet and backward-compatible with existing 3D Runtime tools; and prove `T05` (manual vs. AI equivalence + continued manual editability), `T06` (`r42 → r45` stale/conflict/selective-undo preservation), and `T07` (missing field, locked region, idempotent duplicate `requestId`, narrow-screen overflow auto-repair).

## Non-Goals

- No embedded LLM runtime, cloud prompts, model credentials, or player-facing AI assistants.
- No UI animations, virtualized scroll lists, or `atlantis_project` build/publish steps (UI-M6, [Spec 0245](0245-ui-animations-scroll-lists-incremental-build-and-publish.md)).
- No C++, shader, RHI, C ABI, or `src/mcp/allowed_packages.txt` changes.

## Requirements

- **R1 — Dry-Run Preview Diff, Multi-Viewport Layout Probe & Bounded Auto-Repair (`Atlantis.Ui.Authoring`):**
  - `UiPreviewDiffEngine.PreviewTransaction(session, request, catalog?, viewports?)`: executes candidate operations on an isolated document clone without advancing session revision, returning `ok`, `diagnostics`, canonical `UiDocumentDiff` (added/removed nodes, modified props/bindings/events/overrides/slots), and multi-viewport `UiLayoutProbeReport` (`1280×720`, `1920×1080`, `2340×1080` safe area, plus custom widths like `800×600`) flagging text overflow, clipped interactive controls, and unreachable focus.
  - `UiAutoRepairEngine.ValidateAndRepair(session, request, grant, catalog?, viewports?)`: bounded deterministic loop (`maxAttempts <= 4`, explicit `UiEditGrant` restricting target subtree/nodes/allowed properties/max operations). Repairs recoverable diagnostics (e.g., narrow-viewport text wrap `wrap="word"` + container/text height expansion, missing required catalog defaults) strictly inside authorized unlocked scope, re-verifying both narrow and wide viewports before committing **one atomic transaction** with `Actor = Ai`. Never mutates locked properties, out-of-scope nodes, or semantic/stale/slot conflicts (returns `ok: false`, zero writes, full diagnostics).
  - Extend `atlantis.ui_authoring/1` loopback protocol (`UiAuthoringServer` / `UiAuthoringClient`) additively with `ui.previewDiff`, `ui.queryLayout`, `ui.validateAndRepair`, `ui.setLock`, and `ui.redo`.

- **R2 — CLI Parity (`Atlantis.Ui.Cli`):**
  - Add `preview-diff`, `query-layout`, `validate-repair`, `redo`, and `lock` subcommands (both local `--file` + optional `--ui-dir` and remote `--session <ui-session.json>`), accepting explicit `--scope <nodeId>` / `--allow-props <csv>` / `--expected-revision <rev>` / `--request-id <id>` and emitting deterministic JSON receipts, diffs, and diagnostics.

- **R3 — Closed Mode-Gated `ui.*` Tool Tier in `Atlantis.Mcp` (`ADR 0285`):**
  - `Atlantis.Mcp.csproj` adds pure-managed zero-NuGet `<ProjectReference>` to `Atlantis.Ui.Core` & `Atlantis.Ui.Authoring` (`src/mcp/allowed_packages.txt` stays strictly `ModelContextProtocol` only; `packages.lock.json` updated).
  - Launch modes in `src/mcp/Atlantis.Mcp/Program.cs`:
    - `--session <runtime-session>` only: **100% unchanged** existing 3D MCP tool set (`tools/list` byte-identical).
    - `--ui-session <ui-session.json>` (connecting to live `Atlantis.Editor --ui-listen`) or `--ui-dir <assets/ui>` (headless local single-writer session, zero 3D `atlantis_runtime` required), optionally paired with `--session`: registers the closed 9-tool `ui.*` tier:
      1. `ui.describe` (document list, widget/component/theme/port/action catalog, active locks)
      2. `ui.read` (canonical document JSON, revision, locks, selection)
      3. `ui.query_layout` (multi-viewport layout rects, overflow/clip/focus diagnostics)
      4. `ui.preview_diff` (dry-run semantic diff + multi-viewport layout impact, zero revision change)
      5. `ui.commit` (atomic transaction with `expectedRevision`, `requestId`, optional `scope`/`allowedProps`, actor=`ai`)
      6. `ui.undo` (selective actor-aware forward-revision undo preserving manual edits)
      7. `ui.redo` (forward-revision redo)
      8. `ui.save` (explicit atomic save, never implicit on commit)
      9. `ui.validate_and_repair` (bounded scoped dry-run/repair/commit loop)

- **R4 — Live Co-Editing & Full `T05`–`T07` Acceptance Evidence:**
  - Live `Atlantis.Editor.Model` (`UiEditorWorkspaceModel` hosting `ui-session.json`) + `Atlantis.Mcp --ui-session` share one writer lock, revision stream, lock table, and selective undo history without silent overwrite.
  - `T05`: Manual vs. MCP `ui.commit` adding `Counter@1.0.0` into `RaceHUD@1.2.0`'s `stats` slot & binding `race.remainingGates` yields identical runtime rects, hit targets, actions, and remains editable manually afterward.
  - `T06`: `r42 → r45` replay (`expectedRevision` stale refusal, `SlotOccupied`, `LayoutControlledProperty`, and selective `ui.undo` removing AI's `r44` counter while retaining human's `r43` timer move).
  - `T07`: Missing required field/binding, locked target refusal, duplicate `requestId` (same payload replays original receipt; altered payload refused), and narrow-screen subtitle overflow auto-repair across `800×600` & `1280×720` with zero locked-property mutations.

## Architectural Impact

**Yes** — [ADR 0285](../adr/0285-ui-mcp-tool-tier-scoped-auto-commit-and-bounded-repair.md) (Accepted): mode-gated `ui.*` tool tier in `Atlantis.Mcp` (zero new NuGet), single-writer loopback/local UI bridge, and bounded deterministic `UiEditGrant` auto-repair.

## Alternatives Considered

- **Separate `Atlantis.Ui.Mcp.exe` host:** Rejected — duplicates `ModelContextProtocol` NuGet lockfiles, stdio transport, and package-policy CMake checks while preventing combined 3D + UI MCP sessions.
- **Let MCP tools edit `.ui.json` files directly on disk:** Rejected — bypasses optimistic revisions, locks, selective undo, and live Editor co-editing ([ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md)).

## Verification Plan

1. `mcp: package policy` & negative policy test pass 100% (`allowed_packages.txt` stays `ModelContextProtocol` only); `csharp: rules` passes 100%.
2. Existing `mcp: tool mappings, composition, events and captures` passes 100% unchanged.
3. New `mcp: ui authoring tools` (real MCP stdio client ↔ `Atlantis.Mcp --ui-session` ↔ live `UiAuthoringServer` & `--ui-dir`): covers all 9 `ui.*` tools and full `T05`, `T06`, `T07` end-to-end scenarios.
4. `Atlantis.Ui.Tests` (`AiPreviewRepairTests.cs`): unit tests for `UiPreviewDiffEngine`, `UiAutoRepairEngine`, and `Atlantis.Ui.Cli` parity.
5. Performance gate: N/A (zero C++/shader/runtime paths touched).

## Risks & Future Work

- Deterministic auto-repair intentionally handles structural/layout bounds (wrap, height, required defaults) only; creative redesign remains an external LLM client decision over `ui.preview_diff` + `ui.commit`.
