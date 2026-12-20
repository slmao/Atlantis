# ADR 0278: Managed UI Assembly Split (`Atlantis.Ui.Core` / `Atlantis.Ui.Authoring`) and Loopback Single-Writer Session

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint M1+M2 human sign-off)
- **Related Spec:** [Spec 0237](../specs/0237-ui-document-schema-and-authoring-foundation.md)
- **Amends:** [ADR 0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR 0138](0138-agent-tool-layer-host.md), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0251](0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md)

Follow [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

Atlantis UI must share one deterministic core across `Atlantis.Engine` (Windows/Android), `Atlantis.Editor.Model` (Avalonia Editor), and `Atlantis.Ui.Cli`/`Atlantis.Mcp` while upholding: (1) zero NuGet and `Native/`-only interop in `src/csharp/` ([ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md)); (2) no `Atlantis.Engine` or user `GameLogic.dll` references in Editor/MCP ([ADR 0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR 0251](0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md)); (3) zero authoring/AI code shipped in standalone games; and (4) one live single-writer session shared between desktop Editor and CLI/MCP without requiring C++ `atlantis_runtime`.

## Decision

1. **Two Zero-NuGet Managed UI Assemblies (`src/csharp/`):**
   - `Atlantis.Ui.Core`: pure `.NET 10` BCL (zero NuGet, zero `unsafe`/P/Invoke, zero Avalonia, AOT-safe). Owns `atlantis.ui/1` model/codec, schemas, and (in [Spec 0238](../specs/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)) layout/text/hit/batch runtime. Referenced by `Atlantis.Engine`, `Atlantis.Ui.Authoring`, and `Atlantis.Editor.Model`.
   - `Atlantis.Ui.Authoring`: pure `.NET 10` BCL depending **only** on `Atlantis.Ui.Core`. Owns `UiAuthoringSession`, atomic transactions, optimistic revisions, `requestId` receipts, locks/scopes, selective undo, atomic save, and loopback transport. Referenced by `Atlantis.Ui.Cli`, `Atlantis.Editor.Model`, and `Atlantis.Mcp` — **forbidden** in `Atlantis.Engine` / published games (`tests/csharp/check_csharp_rules.cmake`).
2. **Canonical `atlantis.ui/1` & Two-Layer Addressing:** UTF-8 canonical JSON storing persistent authoring state only (no rects/locks/history), separating session-minted persistent node IDs from component semantic `partId` keys.
3. **Loopback Single-Writer Protocol (`atlantis.ui_authoring/1`):** `127.0.0.1:0` JSON-lines RPC with per-session bearer token in `ui-session.json` (port, token, PID, projectRoot). Hosted by Editor when open (UI-M3) so CLI/MCP share live drafts and undo; otherwise CLI/MCP run standalone locally with SHA-256 external-edit protection. `atlantis.remote/1` stays unchanged.

## Consequences

- **Positive:** Compile-time isolation guarantees games never ship authoring code and Editor/MCP never import native interop; Editor, headless tests, and Runtime execute identical `Atlantis.Ui.Core` logic; live human+AI co-editing works without a 3D Vulkan process.
- **Trade-offs:** Adds two managed assemblies to `src/csharp/CMakeLists.txt` (and `Atlantis.Ui.Core.dll` to SDK staging in Spec 0238); Editor (UI-M3) must manage `ui-session.json` lifecycle and `CombinedUndoRouter` interleaving.

## Alternatives Considered

- **Shared `<Compile Include>` source files:** Rejected — duplicates CLR type identities across assemblies and weakens isolation.
- **Host UI authoring in C++ `atlantis_runtime` (`atlantis.remote/1`):** Rejected — duplicates C# UI validation in C++ and couples 2D UI editing to a live Vulkan process.
- **File polling without live session server:** Rejected — cannot share unsaved drafts, locks, or selective undo.
