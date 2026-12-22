# Plan 0277 — Animation V1 A3: Controller Assets, Override Maps, Packaging, Graph Editor & CLI/MCP Co-Authoring

- **Spec:** [Spec 0277](../specs/0277-animation-v1-a3-controller-graph-and-coauthoring.md)
- **ADR:** [ADR 0314](../adr/0314-compiled-animation-controller-package-and-shared-coauthoring-session.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user directive, 2026-12-22, Animation V1 Plan A3)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Deliver Animation V1 Milestone A3 across `Atlantis.Animation.Authoring`, `Atlantis.Animation.Cli`, `Atlantis.Engine`, `Atlantis.Mcp`, `Atlantis.Editor.Model`, and `Atlantis.Editor`: compiled controller assets & standalone packages, override maps & character bindings, zero-authoring Engine loader, shared loopback session + CLI + mode-gated MCP `anim.*` tools, deterministic simulation, and Controller Graph Editor UI with Human/Agent live handoff.

## Milestones / Task Breakdown

1. **M1 — Controller Assets, Compiler, Override Maps, Bindings, Packaging & Engine Loader (`R1`, `R2`):**
   - Add `AnimationControllerAssets.cs` and `AnimationControllerCompiler.cs` in `src/csharp/Atlantis.Animation.Authoring/`.
   - Add `AnimationGraphLoader.cs` in `src/csharp/Atlantis.Engine/` (pure runtime deserialization of `atlantis.anim_compiled/1` & `atlantis.anim_package/1` into `AnimationGraphBuilder`, zero Authoring reference).
2. **M2 — Deterministic Simulator, Loopback Server, CLI & MCP (`R3`):**
   - Add `AnimationControllerSimulator.cs` and `AnimationAuthoringServer.cs` (loopback JSON-lines server + client) in `src/csharp/Atlantis.Animation.Authoring/`.
   - Create zero-NuGet `src/csharp/Atlantis.Animation.Cli/` (`Atlantis.Animation.Cli.csproj`, `Program.cs`) and wire into `src/csharp/CMakeLists.txt`.
   - Add `AnimToolRegistry.cs` in `src/mcp/Atlantis.Mcp/` (mode-gated `--anim-session`/`--anim-dir`, zero NuGet additions; update `Atlantis.Mcp.csproj`, lock files, `Program.cs`, and `src/mcp/CMakeLists.txt`).
3. **M3 — Controller Graph Editor Workspace & Avalonia Controller Tab (`R4`):**
   - Add Avalonia-free `AnimationControllerWorkspaceModel.cs` in `src/editor_app/Atlantis.Editor.Model/AnimationEditor/`.
   - Activate the `Controller` tab in `src/editor_app/Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs`.
4. **M4 — Verification & Gates (`R1`–`R4`):**
   - Add `anim-a3-controller-pipeline` tests in `tests/csharp/Atlantis.Animation.Tests/` (wired in `tests/csharp/CMakeLists.txt`).
   - Add `AnimMcpTests.cs` (`--anim-mcp`, wired in `src/mcp/CMakeLists.txt`) verifying stdio MCP `anim.*` tools + Editor loopback handoff.
   - Extend `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs` verifying Controller graph editing, node drag semantic invariance, live simulation, and Agent-to-Human / Human-to-Agent handoff.
   - Run full C#, MCP, Editor App, package policy, and rule checks.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/csharp/Atlantis.Animation.Authoring/{AnimationControllerAssets.cs,AnimationControllerCompiler.cs,AnimationControllerSimulator.cs,AnimationAuthoringServer.cs,AnimationAuthoringSession.cs,AnimationOperations.cs}` | Override/binding/compiled/package docs, compiler, template generator, simulator, loopback JSON-lines server/client, session listing & AI disk-save policy | R1, R3 |
| `src/csharp/Atlantis.Animation.Cli/{Atlantis.Animation.Cli.csproj,Program.cs}`, `src/csharp/CMakeLists.txt` | Zero-NuGet CLI (`describe/validate/compile/package/simulate/commit`) | R3 |
| `src/csharp/Atlantis.Engine/AnimationGraphLoader.cs` | Runtime loader from `atlantis.anim_compiled/1` & package into `AnimationGraph` | R2 |
| `src/mcp/{CMakeLists.txt,Atlantis.Mcp/{Atlantis.Mcp.csproj,packages.lock.json,Program.cs,AnimToolRegistry.cs},tests/Atlantis.Mcp.Tests/{packages.lock.json,Program.cs,AnimMcpTests.cs}}` | Mode-gated `anim.*` MCP tools + stdio/loopback tests | R3 |
| `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs`, `src/editor_app/Atlantis.Editor/{AnimationEditor/AnimationEditorWindow.cs,MainWindow.ProjectWorkflow.cs}` | Controller Graph model, loopback host, live simulation, and Avalonia Controller tab wiring | R4 |
| `tests/csharp/{CMakeLists.txt,Atlantis.Animation.Tests/Program.cs}`, `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs` | End-to-end A3 pipeline, multi-instance, override, CLI, and Editor/Agent handoff tests | R1–R4 |
| `docs/{specs,plans,adr}/0277*`, `0314*`, `docs/specs/README.md` | Concise SDD records | Governance |

## Verification Checklist

- [x] `R1`: Override maps (same-skeleton enforcement, normalized exit time with shorter override clip), character binding dependency validation, compiler warnings (unreachable/shadowed), and standalone package build passed (`csharp: anim-a3-controller-pipeline`, 0.66s).
- [x] `R2`: `AnimationGraphLoader` loads packaged `Idle -> Walk -> Run` controller into `AnimationGraph`, drives 2 independent entity instances cleanly with zero Authoring dependency (`csharp: rules` passed), simulator matches `AnimatorHost` tick-for-tick, and existing `AnimationGraphBuilder` tests stay green.
- [x] `R3`: `Atlantis.Animation.Cli` headless commands + loopback attach and `Atlantis.Mcp` `--anim-dir` / `--anim-session` 10-tool `anim.*` tier passed (`mcp`: 5/5 passed including `mcp: anim authoring tools`, `mcp: tool mappings...`, `mcp: ui authoring tools`, `mcp: package policy`, and negative policy).
- [x] `R4`: Controller Graph model + Avalonia Controller tab passed node drag (1-drag = 1-undo, semantic hash invariant), exact transition ordering, live simulation, Agent-generated graph dragged in Editor, and Editor-authored graph locally edited by Agent with selective undo (`editor_app`: 3/3 passed including `editor_app: camera convention` and package policies).
- [x] Regression: All C# non-GPU (`ctest -C Release -L csharp -LE gpu`: 62/62 passed), MCP (`-L mcp -LE gpu`: 5/5 passed), and Editor App (`-L editor_app -LE gpu`: 3/3 passed) checks passed with 0 warnings / 0 errors.

## Rollback Plan

Revert the PR commit(s): zero C++, C ABI, shader, `.askin`/`.aanim`, 3D MCP, or `ui.*` MCP behavior is modified.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
