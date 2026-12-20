# Plan 0237: UI Core Document Format, Widget Schema & Single-Writer Authoring Foundation (UI-M1)

- **Spec:** [Spec 0237](../specs/0237-ui-document-schema-and-authoring-foundation.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0237 + Plan 0237 + ADR 0278 and Spec 0238 + Plan 0238 + ADR 0279 jointly for continuous M1+M2 implementation)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement [Spec 0237](../specs/0237-ui-document-schema-and-authoring-foundation.md) across four pure-managed, zero-GPU milestones (`Atlantis.Ui.Core`, `Atlantis.Ui.Authoring`, `Atlantis.Ui.Cli`, and `UiDocumentHudProbe`) with zero C++, shader, RHI, or NuGet changes.

## Milestones

1. **M1 — `Atlantis.Ui.Core` (`R1`/`R2`):** Project scaffold, `atlantis.ui/1` model (`UiDocument`, `UiNode`, `UiPropValue`), canonical UTF-8 JSON codec (`UiDocumentCodec`), `UiWidgetCatalog.Default`, and structured `UiDiagnostic`.
2. **M2 — `Atlantis.Ui.Authoring` Session & Undo (`R1`/`R3`):** Closed `UiOperation` set, `$ref` minting, apply-on-copy validator, `UiLockSet`/`UiEditScope`, `UiAuthoringSession` (monotonic revisions, idempotent `requestId` receipts, selective forward-revision undo/redo with conflict check, SHA-256-guarded atomic save).
3. **M3 — Loopback Transport & `Atlantis.Ui.Cli` (`R1`/`R4`):** `atlantis.ui_authoring/1` JSON-lines codec, `UiAuthoringServer` (`127.0.0.1:0` + token + `ui-session.json`), `UiAuthoringClient`, `Atlantis.Ui.Cli`, and `src/csharp/CMakeLists.txt` targets.
4. **M4 — HUD Probe, Tests & Rules (`R1`/`R4`):** `Atlantis.Engine` reference to `Atlantis.Ui.Core` only + `UiDocumentHudProbe.cs`; `tests/csharp/Atlantis.Ui.Tests/` (`T01`/`T06`/`T07` core + loopback CLI); `check_csharp_rules.cmake` non-authoring guard; doc index sync.

## Files Touched (expected)

- `src/csharp/Atlantis.Ui.Core/` (new): `Atlantis.Ui.Core.csproj`, `UiDocument.cs`, `UiNode.cs`, `UiPropValue.cs`, `UiDocumentCodec.cs`, `UiWidgetCatalog.cs`, `UiDiagnostics.cs`
- `src/csharp/Atlantis.Ui.Authoring/` (new): `Atlantis.Ui.Authoring.csproj`, `UiOperations.cs`, `UiLocksAndScope.cs`, `UiAuthoringSession.cs`, `UiUndoHistory.cs`, `UiAuthoringProtocol.cs`, `UiAuthoringServer.cs`, `UiAuthoringClient.cs`
- `src/csharp/Atlantis.Ui.Cli/` (new): `Atlantis.Ui.Cli.csproj`, `Program.cs`
- `src/csharp/Atlantis.Engine/Atlantis.Engine.csproj`, `src/csharp/Atlantis.Engine/UiDocumentHudProbe.cs` (new), `src/csharp/CMakeLists.txt`
- `tests/csharp/Atlantis.Ui.Tests/` (new): `Atlantis.Ui.Tests.csproj`, `Program.cs`, `CodecAndSchemaTests.cs`, `SessionConcurrencyTests.cs`, `LoopbackAndCliTests.cs`, `Fixtures/race_hud_r42.ui.json`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`, `tests/csharp/check_csharp_rules.cmake`
- `docs/specs/README.md`, `docs/architecture/module_boundaries.md`

Zero changes to C++ modules, `shaders/`, `src/editor_app/`, `src/mcp/`, `NuGet.config`, or `tests/performance/`.

## Sequencing

M1 (`Core`) → M2 (`Authoring`) → M3 (`Loopback` + `Cli`) → M4 (`Engine` probe + CTest/rules).

## Verification Checklist

- [x] `csharp: rules` passes (zero NuGet, zero `unsafe`/P/Invoke in UI projects, `Atlantis.Engine` never references `Atlantis.Ui.Authoring`).
- [x] `csharp: ui-codec-schema` (`T01`): byte-identical round-trip & `atlantis.ui/2` read-only refusal.
- [x] `csharp: ui-session-concurrency` (`T06`): `r42 → r45` conflict/selective undo, `SlotOccupied`, `LayoutControlledProperty`, `UndoDependencyConflict`.
- [x] `csharp: ui-session-atomicity` (`T07` core): atomic rollback, locks, scopes, `requestId` idempotency/`RequestIdConflict`, `ExternalFileModified`.
- [x] `csharp: ui-loopback-cli` & `csharp: engine ui-hud-probe`: loopback multi-client concurrency, CLI → probe rendering, full `ctest -L csharp` (`68/68`) green.
- [x] Performance gate: N/A for M1 alone (zero paths matched by `tests/performance/applicability.txt`; joint M1+M2 gate executed in Plan 0238).

## Rollback & Definition of Done

Revert the PR commit (strictly additive). See [definition-of-done.md](../process/definition-of-done.md); GPU/VVL/image/perf gates are N/A (pure managed, zero native/shader edits).
