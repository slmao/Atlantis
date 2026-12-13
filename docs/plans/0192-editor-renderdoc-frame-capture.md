# Plan 0192 — Windows Editor One-Click RenderDoc Frame Capture & Auto-Open

- **Spec:** [Spec 0192](../specs/0192-editor-renderdoc-frame-capture.md)
- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Joint Human Review:** Approved via [PR #551](https://github.com/slmao/Atlantis/pull/551) (`12556aa7`, J1–J5; paired with [ADR 0233](../adr/0233-runtime-renderdoc-capture-control-and-boundary.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Spec 0192 R1–R5 and ADR 0233 D1–D4 end-to-end: add a zero-link Windows RenderDoc capture bridge in `atlantis_runtime`, expose `renderDocAttached` and frame-parked `control.captureRenderDoc` uniformly across Connection, Remote, C# SDK, Conformance tests, and CLI, and add the Unity/Unreal-style Viewport RenderDoc button (plus `View → Capture RenderDoc Frame`, `--renderdoc`, on-demand Runtime restart + camera restore, and automatic `qrenderdoc.exe` launch) in the Windows Editor.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0192, ADR 0233, and Plan 0192 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer accepts ADR 0233 and merges the design PR.
2. **M1 — Connection, Remote Protocol, C# SDK, Conformance & CLI (R2, ADR-0233 D1).**
   - Add `renderDocAttached`, `RenderDocCaptureRequest`, `RenderDocCaptureReport`, `RenderDocCaptureError`, and `RuntimeControl::captureRenderDoc` to `src/connection/include/atlantis/connection/runtime_control.h`.
   - Implement wire encode/decode and frame-parked server/client handling for `control.captureRenderDoc` in `src/remote/` (`codec.h`, `codec.cpp`, `remote_server.cpp`, `remote_client.cpp`), plus unit tests in `tests/remote/remote_control_tests.cpp`.
   - Implement matching types, codec, and `ControlSession.CaptureRenderDoc` in `src/csharp/Atlantis.Gameplay/` and extend `tests/csharp/conformance/` (`conformance_tests.cpp`, `codec_vectors.jsonl`) and C# SDK tests so C++/C# codecs remain byte-identical.
   - Add `atlantis runtime capture-renderdoc [--output <prefix>] [--title <text>] [--with-overlay]` in `src/cli/src/command_layer.cpp` and CLI unit tests.
3. **M2 — Runtime-Private Windows RenderDoc Bridge & Single-Frame Capture (R1, R2, ADR-0233 D2/D4).**
   - Add `src/runtime/renderdoc_capture.h` and `src/runtime/renderdoc_capture.cpp` (wired in `src/runtime/CMakeLists.txt` for `atlantis_runtime` only; no-op stub off Windows): `GetModuleHandleW(L"renderdoc.dll")` + `RENDERDOC_GetAPI(1_1_2)`, `MaskOverlayBits(0, 0)`, `beginFrameCapture` / `endFrameCapture`, and verified `.rdc` path readback.
   - Wire `PendingRenderDoc` single-frame bracketing and temporary overlay suppression (`withOverlay == false`) into `RuntimeApplication`, `RuntimeControlHost`, and `src/runtime/main.cpp`.
   - Add GPU integration tests (`tests/runtime/renderdoc_capture_gpu_tests.cpp` or `runtime_smoke_gpu_tests.cpp`) testing `NotAttached` without env var and live `.rdc` capture (running & paused, verified non-empty `RDOC` file) when RenderDoc is installed on the host, under Fatal VVL.
4. **M3 — Windows Editor Model, Worker & Relaunch Support (R3, ADR-0233 D3/D4).**
   - Add UI-free `RenderDocLocator` (`src/editor_app/Atlantis.Editor.Model/RenderDocLocator.cs`) for deterministic Windows RenderDoc (`renderdoc.json` / `qrenderdoc.exe`) discovery (`ATLANTIS_RENDERDOC_UI` / `RENDERDOC_UI` → Registry `ImplicitLayers` → default install → `PATH`), capture path prefix sanitization, and capture title formatting, with GPU-free unit tests.
   - Add `EnableRenderDoc` to `RuntimeLaunch` (`RuntimeProcess.cs`, sets `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` when `true`) and `--renderdoc` flag to `EditorOptions` (`Program.cs` / `MainWindow.cs`).
   - Add `RenderDocAttached` observation and `CaptureRenderDoc(prefix, title, withOverlay, completed)` to `EditorSession.cs`.
5. **M4 — Viewport RenderDoc Button, `View` Menu, On-Demand Relaunch & Live UI Harness (R3, R4).**
   - Add `src/editor_app/Atlantis.Editor/MainWindow.RenderDoc.cs` and wire into `MainWindow.cs` (`BuildViewportCommandBar`, right cluster beside `Scene camera` / `View`, overflowing into `More` at compact width) and `MainWindow.Menus.cs` (`View → Capture RenderDoc Frame`).
   - Implement both immediate 1-click capture (when attached) and on-demand confirmation → unsaved-edit leave guard → staged Runtime relaunch with `EnableRenderDoc = true` → camera pose restore → auto-capture → detached `qrenderdoc.exe "<path>"` launch.
   - Add native Windows Editor UI harness `--renderdoc-0192-ui` exercising both `--renderdoc` immediate capture and unattached on-demand relaunch + camera preservation + auto-open invocation (via `ATLANTIS_RENDERDOC_UI` test stub).
6. **M5 — Full Verification, Performance Gate, Docs & Implementation PR (R5).**
   - Run C++ unit/conformance/remote/CLI tests, C# SDK tests, GPU RenderDoc capture tests, full 6-test `editor_app` CTest suite, `--renderdoc-0192-ui`, and `--menu-ui` under Fatal VVL.
   - Run `atlantis_runtime --gate --applies` and the formal Release Performance Regression Gate (`atlantis_runtime --gate`) since `src/runtime/*` is touched.
   - Update `docs/architecture/remote_protocol.md`, `docs/editor/index.html`, and `AGENTS.md` / `docs/architecture/module_boundaries.md` summary lines; confirm `git diff --check` is clean and open the implementation PR.

## Joint Review Decisions

| Item | Recommendation |
|---|---|
| **J1 — Attachment mode (On-demand vs Always-on)** | On-demand attachment (Unity-style): zero overhead by default (`EnableRenderDoc = false`), `--renderdoc` flag to attach from frame 1, and one-click in-editor confirmation to restart the child Runtime with `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` (preserving camera pose and guarding unsaved edits) so subsequent clicks capture instantaneously. |
| **J2 — Button placement & auto-open** | Viewport top-right command bar (right next to `Scene camera` and `View`, collapsing into `More` at compact width) plus `View → Capture RenderDoc Frame`, automatically launching `qrenderdoc.exe "<path>"` detached after each capture. |
| **J3 — Uniform `RuntimeControl` & zero-link boundary (ADR 0233)** | Extend `RuntimeControl` / `atlantis.remote/1` / C# SDK / CLI with `renderDocAttached` and frame-parked `control.captureRenderDoc`; resolve `renderdoc.dll` via `GetModuleHandleW` + `RENDERDOC_GetAPI(1_1_2)` inside executable-private `src/runtime/renderdoc_capture.*` with zero RHI/Vulkan Backend changes and zero third-party dependency. |
| **J4 — Capture hygiene** | Suppress RenderDoc's HUD overlay (`MaskOverlayBits(0, 0)`) when attached and default `withOverlay = false` so `.rdc` captures show the clean scene rendering pipeline without Editor gizmo/outline passes. |
| **J5 — Verification & authorization** | Accept ADR 0233, approve the Verification Checklist below (including Release `--gate` performance gate), and authorize M1–M5 implementation through a review-ready PR after design merge. |

## Files / Modules Touched (expected)

| Files | Scope |
|---|---|
| `src/connection/include/atlantis/connection/runtime_control.h` | Add `renderDocAttached`, `RenderDocCaptureRequest/Report/Error`, and `RuntimeControl::captureRenderDoc`. |
| `src/remote/src/codec.h`, `codec.cpp`, `remote_server.cpp`, `remote_client.cpp` | Wire encoding/decoding and frame-parked `control.captureRenderDoc` transport. |
| `src/csharp/Atlantis.Gameplay/` (`Remote/Codec.cs`, `Remote/RemoteSession.cs`, `ControlTypes.cs` / `RuntimeControl.cs`) | C# SDK types, codec, and `CaptureRenderDoc` call. |
| `src/cli/src/command_layer.cpp` | Add `runtime capture-renderdoc` CLI subcommand. |
| `src/runtime/renderdoc_capture.h`, `renderdoc_capture.cpp`, `CMakeLists.txt`, `main.cpp`, `include/atlantis/runtime/runtime_application.h`, `include/atlantis/runtime/runtime_control_host.h`, `src/runtime_application.cpp`, `src/runtime_control_host.cpp` | Zero-link Windows RenderDoc bridge, HUD suppression, 1-frame capture bracket, and temporary overlay suppression. |
| `src/editor_app/Atlantis.Editor.Model/RenderDocLocator.cs` | UI-free Windows RenderDoc discovery, capture path prefix sanitization, and capture title helper. |
| `src/editor_app/Atlantis.Editor/` (`RuntimeProcess.cs`, `Program.cs`, `EditorSession.cs`, `MainWindow.cs`, `MainWindow.Menus.cs`, `MainWindow.RenderDoc.cs`, `EditorVisuals.cs`) | `--renderdoc` flag, `EnableRenderDoc` env injection, `CaptureRenderDoc` worker call, Viewport button, `View` menu item, on-demand relaunch + camera restore, and detached `qrenderdoc.exe` launch. |
| `tests/remote/remote_control_tests.cpp`, `tests/csharp/conformance/` (`conformance_tests.cpp`, `codec_vectors.jsonl`), `tests/csharp/Atlantis.Gameplay.Tests/`, `tests/cli/`, `tests/runtime/`, `src/editor_app/tests/Atlantis.Editor.Tests/` | Unit, codec conformance, CLI, GPU RenderDoc capture, and `--renderdoc-0192-ui` tests. |
| `docs/architecture/remote_protocol.md`, `docs/editor/index.html`, `AGENTS.md`, `docs/architecture/module_boundaries.md` | M5 protocol reference, Editor manual, and boundary summaries. |
| `docs/specs/0192-editor-renderdoc-frame-capture.md`, `docs/adr/0233-runtime-renderdoc-capture-control-and-boundary.md`, `docs/plans/0192-editor-renderdoc-frame-capture.md`, `docs/specs/README.md` | Design docs under review (plus recording merged PR #549 on Spec 0190 in `docs/specs/README.md`). |

## Sequencing & Dependencies

- M1 (Connection/Remote/C# SDK/Conformance/CLI) lands first so the wire contract and byte-identical C++/C# codec vectors are locked before Runtime and Editor wiring.
- M2 (Runtime-private RenderDoc bridge + GPU capture test) follows M1 so live `.rdc` capture is proven standalone (running & paused, Forward & Deferred, clean VVL) before Editor UI integration.
- M3 (Editor model + `RuntimeProcess` + `EditorSession`) precedes M4 (Viewport button, `View` menu, on-demand relaunch, and `--renderdoc-0192-ui`).
- M5 runs full verification (including Release `--gate`), updates docs, and opens the implementation PR.

## Verification Checklist

- [ ] **Unit, remote, CLI & conformance tests (GPU-free):**
  - `remote_control_tests`, `conformance_tests`, `Atlantis.Gameplay.Tests`, CLI tests, and `ctest -L editor_app -LE gpu` (including `RenderDocLocator`, `package policy`, `camera convention`) all pass.
- [ ] **Live GPU RenderDoc capture integration tests (`tests/runtime/`):**
  - Without `ENABLE_VULKAN_RENDERDOC_CAPTURE=1`: `renderDocAttached == false`, `control.captureRenderDoc` returns `NotAttached`.
  - With `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` (host with RenderDoc installed): `renderDocAttached == true`, captures 1 frame both running and paused on Forward and Deferred paths, writes valid non-empty `.rdc` (`RDOC` header), overlay cleanly suppressed when `withOverlay == false`.
- [ ] **Editor App CTest suite (`ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`):**
  - All 6 tests pass clean under Fatal Vulkan Validation Layers.
- [ ] **Native Windows Editor UI verification (`--renderdoc-0192-ui` and `--menu-ui`):**
  - Viewport RenderDoc button (standard & compact `More` overflow) and `View → Capture RenderDoc Frame` verified.
  - `--renderdoc` immediate 1-click capture produces valid `.rdc` and invokes configured RenderDoc UI launcher with that exact path.
  - Unattached session shows confirmation, restarts child Runtime with RenderDoc enabled, preserves camera pose, captures valid `.rdc`, invokes launcher, and captures immediately on subsequent click without restart.
  - `--menu-ui` passes for standard (`1400×860`, 78 DIP top rows) and compact (`1060×700`).
- [ ] **Image regression tests:** N/A (no shader/rendering output changes).
- [ ] **Vulkan Validation Layers clean:** Fatal VVL clean across all Debug GPU tests and live RenderDoc capture tests.
- [ ] **Performance gate:** Run `atlantis_runtime --gate --applies` (selects `src/runtime/*`) and run the Release Performance Regression Gate (`atlantis_runtime --gate`) confirming pass with RenderDoc unattached.
- [ ] **Documentation & hygiene:** `docs/architecture/remote_protocol.md`, `docs/editor/index.html`, and boundary docs updated accurately; `git diff --check` clean.

## Rollback Plan

Revert the implementation PR (including the M5 doc updates). No asset format, scene source format, saved workspace schema, or external dependency is introduced; older clients ignore optional `renderDocAttached`, and rollback is completely clean.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond the Verification Checklist above.
