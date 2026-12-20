# Plan 0244: AI UI Auto-Editing via CLI & MCP (Scoped Preview, Auto-Repair & Co-Editing) (UI-M5)

- **Spec:** [Spec 0244](../specs/0244-ui-ai-authoring-cli-and-mcp.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0244 + Plan 0244 + ADR 0285 and Spec 0245 + Plan 0245 + ADR 0286 jointly for continuous M5+M6 implementation; renumbered `+1` after PR #652)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement [Spec 0244](../specs/0244-ui-ai-authoring-cli-and-mcp.md) across four ordered pure-managed milestones: `Atlantis.Ui.Authoring` preview-diff & bounded auto-repair engine, loopback protocol & `Atlantis.Ui.Cli` extensions, mode-gated `ui.*` tools in `Atlantis.Mcp`, and full stdio + Editor co-editing `T05`–`T07` verification.

## Milestones

1. **M1 — Preview Diff, Layout Probe & Bounded Auto-Repair (`R1`):** Add `UiPreviewDiffEngine.cs` and `UiAutoRepairEngine.cs` in `src/csharp/Atlantis.Ui.Authoring/`, extend `UiAuthoringServer`/`UiAuthoringClient`/`UiAuthoringProtocol` with `ui.previewDiff`, `ui.queryLayout`, `ui.validateAndRepair`, `ui.setLock`, and `ui.redo`.
2. **M2 — CLI Parity (`R2`):** Extend `src/csharp/Atlantis.Ui.Cli/Program.cs` with `preview-diff`, `query-layout`, `validate-repair`, `redo`, and `lock` commands over local files and `--session`.
3. **M3 — `Atlantis.Mcp` Closed `ui.*` Tool Tier (`R3`):** Wire `Atlantis.Ui.Core` & `Atlantis.Ui.Authoring` `<ProjectReference>` into `Atlantis.Mcp.csproj` (`packages.lock.json` + `src/mcp/CMakeLists.txt`), add `UiToolRegistry.cs` + `IUiMcpSession` + `--ui-session`/`--ui-dir` bootstrap in `Program.cs` while keeping `--session`-only mode byte-identical.
4. **M4 — Verification & Docs (`R1`–`R4`):** Add `AiPreviewRepairTests.cs` (`Atlantis.Ui.Tests`) and `UiMcpTests.cs` (`Atlantis.Mcp.Tests`, registered in `src/mcp/CMakeLists.txt`), run `ATLANTIS_BUILD_MCP=ON` build, `mcp: package policy`, `mcp: tool mappings...`, `mcp: ui authoring tools`, `ctest -L csharp`, and sync `docs/specs/README.md` + `docs/architecture/module_boundaries.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Ui.Authoring/`: `UiPreviewDiffEngine.cs` (new), `UiAutoRepairEngine.cs` (new), `UiAuthoringProtocol.cs`, `UiAuthoringServer.cs`, `UiAuthoringClient.cs`, `UiAuthoringSession.cs`
- `src/csharp/Atlantis.Ui.Cli/Program.cs`
- `src/mcp/`: `CMakeLists.txt`, `Atlantis.Mcp/Atlantis.Mcp.csproj`, `Atlantis.Mcp/packages.lock.json`, `Atlantis.Mcp/Program.cs`, `Atlantis.Mcp/UiToolRegistry.cs` (new), `tests/Atlantis.Mcp.Tests/Program.cs`, `tests/Atlantis.Mcp.Tests/UiMcpTests.cs` (new), `tests/Atlantis.Mcp.Tests/packages.lock.json`
- `tests/csharp/Atlantis.Ui.Tests/`: `AiPreviewRepairTests.cs` (new), `Program.cs`, `tests/csharp/CMakeLists.txt`
- `docs/specs/README.md`, `docs/architecture/module_boundaries.md`

Zero changes to C++ modules, `shaders/`, `src/runtime/`, `src/mcp/allowed_packages.txt`, `Directory.Packages.props`, `NuGet.config`, or `tests/performance/`.

## Sequencing

M1 → M2 → M3 → M4.

## Verification Checklist

- [x] `mcp: package policy` & negative policy test pass 100% (`ModelContextProtocol` only).
- [x] `csharp: rules` passes 100% (`Atlantis.Ui.Authoring` stays excluded from Engine/Android/examples/templates).
- [x] Existing `mcp: tool mappings, composition, events and captures` passes 100% unchanged.
- [x] `mcp: ui authoring tools` & `csharp: ui-ai-preview-repair` pass 100%: `T05` (manual vs. AI counter parity + post-AI manual edit), `T06` (`r42 → r45` stale/slot/layout conflicts + selective undo keeping human move), `T07` (missing binding, lock refusal, duplicate `requestId`, narrow-screen overflow auto-repair), and live Editor `ui-session.json` co-editing.
- [x] Performance gate: N/A (zero C++/shader/runtime paths touched).

## Rollback & Definition of Done

Revert the PR commit (strictly additive `ui.*` mode in `Atlantis.Mcp` and authoring helpers). See [definition-of-done.md](../process/definition-of-done.md).
