# Spec 0192 — Windows Editor One-Click RenderDoc Frame Capture & Auto-Open

- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Created:** 2026-12-13
- **Related Plan(s):** [Plan 0192](../plans/0192-editor-renderdoc-frame-capture.md)
- **Approval:** Approved via joint design review [PR #551](https://github.com/slmao/Atlantis/pull/551) (`12556aa7`)
- **Related ADR(s):** [ADR 0233](../adr/0233-runtime-renderdoc-capture-control-and-boundary.md) (`Accepted`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Add a Unity/Unreal-style **RenderDoc Frame Capture** button in the Windows Editor's viewport toolbar (and **`View → Capture RenderDoc Frame`** menu) backed by a uniform `RuntimeControl` / `atlantis.remote/1` capture command (`control.captureRenderDoc`) and a zero-link Windows RenderDoc In-Application API bridge in `atlantis_runtime`. Normal Editor sessions pay zero RenderDoc overhead; users may either launch with `--renderdoc` for instant one-click capture from frame 1, or click the RenderDoc button in an ordinary session to enable RenderDoc on demand (restarting the child viewport Runtime cleanly with `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` while preserving camera pose and guarding unsaved edits), capture one exact clean scene frame to `.rdc`, and automatically launch `qrenderdoc.exe` to open the capture.

## Motivation / Problem Statement

Atlantis already instruments every RenderGraph pass and Vulkan resource with `VK_EXT_debug_utils` labels and debug names ([Spec 0059](0059-profiling-instrumentation.md), [ADR-0115](../adr/0115-rhi-instrumentation-boundary.md)), making RenderDoc captures immediately legible for inspecting Forward and Windows Deferred passes. Today, however, capturing a frame from an interactive Editor session is awkward:

1. **Manual external capture workflow.** Users must manually launch `atlantis_runtime` under `qrenderdoc` or `renderdoccmd`, reconstruct their camera angle and scene edits, press `F12`/`PrintScreen` (which fights Editor focus and leaves RenderDoc's HUD overlay on the viewport), and hunt for the saved `.rdc` file.
2. **No in-editor RenderDoc trigger or auto-open.** Unlike Unity's Scene/Game View RenderDoc button ("Load RenderDoc" + capture icon) and Unreal Engine's viewport RenderDoc capture button, Atlantis Editor has no button to trigger a clean single-frame RenderDoc capture and open the resulting `.rdc` automatically.

## Goals

- Provide a clean, zero-link Windows RenderDoc In-Application API bridge inside `atlantis_runtime` that activates only when `renderdoc.dll` is already loaded in the process, hides RenderDoc's in-viewport HUD overlay, and captures one exact rendered frame (running or paused, Forward or Deferred) with clean scene output (`withOverlay = false` by default).
- Expose RenderDoc attachment status (`renderDocAttached`) and frame-parked capture (`control.captureRenderDoc`) uniformly across `RuntimeControl`, `atlantis.remote/1`, C# SDK (`Atlantis.Gameplay`), C++/C# conformance tests, and `atlantis` CLI (`runtime capture-renderdoc`).
- Keep normal Editor, CTest, benchmark, and `--gate` runs at **zero** RenderDoc overhead by default; support `--renderdoc` on `Atlantis.Editor.exe` and one-click on-demand RenderDoc activation (relaunching the child `RuntimeProcess` with `ENABLE_VULKAN_RENDERDOC_CAPTURE=1`, preserving the camera pose, guarding unsaved edits, capturing, and staying RenderDoc-ready for instant subsequent clicks).
- Place the **RenderDoc** capture button in the **Viewport top-right command bar** (right next to `Scene camera` and `View`, collapsing into `More` at compact width) and **`View → Capture RenderDoc Frame`**, automatically opening the captured `.rdc` in `qrenderdoc.exe`.

## Non-Goals

- Always enabling `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` unconditionally on every Runtime or Editor startup.
- Vendoring `renderdoc.dll`, redistributing RenderDoc binaries, or adding a compile-time/link-time RenderDoc SDK dependency.
- Capturing RenderDoc frames on Android or non-Windows platforms in this Spec.
- Embedding a RenderDoc replay viewer inside the Editor window (captures open in external `qrenderdoc.exe`).
- Adding MCP tools for RenderDoc capture in this Spec (deferred to follow-up if needed).
- Modifying `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, or `Platform` public APIs or render pass behavior.

## Requirements

### Functional

#### R1 — Runtime-Private Windows RenderDoc In-Application API Bridge (`src/runtime/`)

1. **Zero-link dynamic discovery (`renderdoc_capture.h` / `renderdoc_capture.cpp`).**
   - Executable-private to `atlantis_runtime` (never linked into `atlantis_runtime_host` or exposed in any public engine header).
   - On Windows (`_WIN32`), probe `GetModuleHandleW(L"renderdoc.dll")` (never `LoadLibraryW`) and resolve `RENDERDOC_GetAPI` requesting `RENDERDOC_API_1_1_2` (and optional `SetCaptureTitle` when available at `>= 1.6.0`) via a minimal self-contained C-ABI function-pointer table — zero build-time `renderdoc_app.h` or library dependency.
   - On non-Windows / Android builds, compile as a no-op stub reporting `available() == false`.
2. **Viewport HUD hygiene.**
   - When `available() == true` at Runtime startup, call `MaskOverlayBits(0, 0)` so RenderDoc's green FPS/capture HUD overlay never obscures the embedded Editor viewport.
3. **Exact single-frame capture bracket.**
   - Provide `beginFrameCapture(outputPathPrefix, title)` (sets capture file path template via `SetCaptureFilePathTemplate`, records `GetNumCaptures()`, calls `StartFrameCapture(nullptr, nullptr)`, and optionally `SetCaptureTitle(title)`) and `endFrameCapture()` (calls `EndFrameCapture(nullptr, nullptr)`, verifies `ok == 1` and `GetNumCaptures() > beforeCount`, reads the exact UTF-8 absolute `.rdc` path via `GetCapture(afterCount - 1, ...)`, and verifies the file exists on disk).

#### R2 — Uniform `RuntimeControl`, `atlantis.remote/1`, C# SDK & CLI Surface ([ADR-0233](../adr/0233-runtime-renderdoc-capture-control-and-boundary.md))

1. **Attachment capability on `RuntimeStatus`.**
   - Add `bool renderDocAttached = false` to `atlantis::connection::RuntimeStatus` (wire field `"renderDocAttached"`, omitted when `false` for backward compatibility).
2. **Frame-parked `captureRenderDoc` control call.**
   - Add `RenderDocCaptureRequest` (`std::optional<std::string> outputPathPrefix`, `std::optional<std::string> title`, `bool withOverlay = false`), `RenderDocCaptureReport` (`std::string path`, `std::uint64_t frame`, `std::uint64_t sceneGeneration`), and `RenderDocCaptureError` (`Unsupported`, `NotAttached`, `Busy`, `InvalidRequest`, `NotRendering`, `CaptureFailed`, `Stopped`).
   - Add `RuntimeControl::captureRenderDoc(RenderDocCaptureRequest, callback)` with default returning `Unsupported`.
   - `RuntimeControlHost` validates `outputPathPrefix` (if present: non-empty, no control characters / NUL), rejects `NotAttached` when RenderDoc is absent and `Busy` when another RenderDoc capture is already queued/active, and parks the request for **exactly one `app.runFrame()`** on the frame thread (ADR-0004; works identically whether Runtime frames are running or paused).
   - When `withOverlay == false` (default), `RuntimeApplication` suppresses the Viewport overlay for that one captured frame and restores it immediately in `afterFrame()`, ensuring clean scene-only `.rdc` captures; when `withOverlay == true`, the existing viewport overlay renders normally.
   - If the Runtime stops before the frame completes, resolve waiting callers with `Stopped`. If the frame cannot render (e.g., minimized/non-drawable window), discard any active capture cleanly and return `NotRendering`.
3. **Wire protocol, C# SDK, Conformance & CLI.**
   - Encode/decode `renderDocAttached` and `control.captureRenderDoc` identically in `src/remote/` (`codec.cpp`, `remote_server.cpp`, `remote_client.cpp`) and `src/csharp/Atlantis.Gameplay/` (`Codec.cs`, `RemoteSession.cs`), keeping `tests/csharp/conformance/codec_vectors.jsonl` byte-identical.
   - Document the additive fields/method in [`docs/architecture/remote_protocol.md`](../architecture/remote_protocol.md).
   - Expose `atlantis runtime capture-renderdoc [--output <prefix>] [--title <text>] [--with-overlay]` in `src/cli/src/command_layer.cpp`.

#### R3 — On-Demand RenderDoc Launch, Runtime Relaunch & Auto-Open (`src/editor_app/`)

1. **Opt-in launch flag (`--renderdoc`).**
   - Add `--renderdoc` to `Atlantis.Editor` (`EditorOptions.EnableRenderDoc`, default `false`).
   - Add `bool EnableRenderDoc` to `RuntimeLaunch`; when `true`, `RuntimeProcess.Start` sets `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` on the child `atlantis_runtime.exe` environment (and preserves it across Saved Scenes switches within that Editor session).
2. **UI-free RenderDoc locator (`RenderDocLocator`).**
   - Discover the installed RenderDoc UI (`qrenderdoc.exe`) and Vulkan capture layer (`renderdoc.json`) on Windows in deterministic priority order:
     1. `ATLANTIS_RENDERDOC_UI` / `RENDERDOC_UI` environment override (enables deterministic testing without hard-coding paths).
     2. Windows Registry `HKLM\SOFTWARE\Khronos\Vulkan\ImplicitLayers` entry whose key ends with `\renderdoc.json` (checks sibling `qrenderdoc.exe`).
     3. Standard install path `C:\Program Files\RenderDoc\qrenderdoc.exe` and `PATH` lookup for `qrenderdoc.exe`.
   - Provide clean capture path prefix builder (`%TEMP%\atlantis_editor\renderdoc\<sanitized_scene>_<yyyyMMdd-HHmmss>`) and capture title helper (`"Atlantis · <scene> (<renderPath>)"`).
3. **One-click capture when attached (`RenderDocAttached == true`).**
   - Clicking the RenderDoc button (or `View → Capture RenderDoc Frame`) disables the action while in flight, displays `"Capturing RenderDoc frame…"`, calls `EditorWorker.CaptureRenderDoc(...)`, verifies the returned `.rdc` path exists on disk, logs & displays `"RenderDoc capture saved: <filename>"`, and launches `qrenderdoc.exe "<path>"` detached (non-blocking).
   - If `qrenderdoc.exe` is not found or fails to launch, preserve the `.rdc` file and show its full path with an actionable notice.
4. **On-demand enable & capture when not yet attached (`RenderDocAttached == false`).**
   - If RenderDoc is not installed on the host (no `renderdoc.json` / `qrenderdoc.exe` found): show a clear notice (`RenderDoc is not installed. Install RenderDoc from https://renderdoc.org/ to capture frames.`) without restarting Runtime.
   - If the Editor is connected via external `--attach` (`_runtime is null`): show a notice explaining the externally launched Runtime must be started with `ENABLE_VULKAN_RENDERDOC_CAPTURE=1`.
   - If the Editor owns the child Runtime (`_runtime is not null`): open a confirmation prompt (**"Enable RenderDoc & Capture"** / **"Cancel"**) explaining that Vulkan requires RenderDoc's layer at Runtime startup and that restarting the viewport Runtime enables instant one-click captures for the rest of this session.
   - On confirmation:
     - Guard against Playtest, active drag/gizmo/alignment/scrub gestures, and pending drafts; if the hand-authored document has unsaved edits, route through the existing leave/save confirmation (`AskToLeave`) so unsaved work is never silently discarded.
     - Capture the current viewport camera pose (`_camera.CameraPose` or `_sceneProjection`), stage a new `ViewportWindow` (`_viewport.Stage()`), start the same scene's `RuntimeProcess` with `EnableRenderDoc = true`, verify `status.RenderDocAttached == true`, promote seamlessly into the same Editor window (`_viewport.Promote()` + retire old Runtime), restore the saved camera pose (`_worker.SetCamera(...)`), wait for the restored view to settle, and automatically execute the capture + `qrenderdoc.exe` launch.

#### R4 — Viewport Toolbar Button & `View` Menu Discoverability (`src/editor_app/`)

1. **Viewport top-right command bar button (`_renderDocCapture`).**
   - Add an icon button (`AutomationProperties.Name = "Capture RenderDoc Frame"`) in `BuildViewportCommandBar()` right beside `Scene camera` and `View` (same placement as Unity and Unreal Engine).
   - At compact viewport width (`< 660 px`), move `_renderDocCapture` into the existing `More` overflow menu cleanly (preserving compact layout and `--menu-ui`'s exact 78 DIP top rows).
   - Reflect live state via visual styling and tooltip:
     - Attached & idle: accented ready indicator, tooltip `"Capture RenderDoc Frame (RenderDoc ready — click to capture and open in RenderDoc)"`.
     - Not yet attached: neutral state, tooltip `"Capture RenderDoc Frame (click to enable RenderDoc on Runtime and capture)"`.
     - Capturing / relaunching: disabled with progress tooltip (`"Capturing RenderDoc frame…"` / `"Restarting Runtime with RenderDoc…"`).
     - Disabled while disconnected, during Playtest, recovery, or leave-in-progress.
2. **`View` main menu entry.**
   - Add **`View → Capture RenderDoc Frame`** in `MainWindow.Menus.cs` wired to the exact same guarded command.

#### R5 — Documentation Alignment

Update [`docs/architecture/remote_protocol.md`](../architecture/remote_protocol.md), [`docs/editor/index.html`](../editor/index.html) (`#tour`, `#look`, and footer baseline), and [`AGENTS.md`](../../AGENTS.md) / [`docs/architecture/module_boundaries.md`](../architecture/module_boundaries.md) where `RuntimeControl` calls are summarized.

### Non-functional

- **Performance:** Zero overhead when RenderDoc is not attached (`renderdoc.dll` never loaded; one branch on `pendingRenderDoc_` per frame in `RuntimeControlHost`). Because `src/runtime/*` is modified, `atlantis_runtime --gate --applies` selects this change, and the formal Release Performance Regression Gate (`atlantis_runtime --gate`) must pass with RenderDoc unattached.
- **Memory:** Zero extra GPU allocations when unattached; capture `.rdc` files are written directly by RenderDoc to `%TEMP%\atlantis_editor\renderdoc\` (or caller-specified prefix).
- **Portability:** Windows primary implementation; Android builds cleanly with the no-op stub and zero Win32 headers outside `#if defined(_WIN32)`. Linux remains a non-target.
- **Compatibility:** Additive wire protocol fields only; older Runtimes without `renderDocAttached` / `control.captureRenderDoc` cleanly report `Unsupported` / `renderDocAttached == false`. Preserves `VisualRedesignTests`, `--menu-ui` (78 DIP top rows), and zero new NuGet packages.

## Proposed Design

1. **Native Runtime (`src/runtime/renderdoc_capture.h`, `src/runtime/renderdoc_capture.cpp`, `runtime_control_host.*`, `runtime_application.*`, `main.cpp`):**
   - `RenderDocBridge` resolves `GetModuleHandleW(L"renderdoc.dll")` + `RENDERDOC_GetAPI(1_1_2)` once at startup, disables the HUD overlay via `MaskOverlayBits(0, 0)`, and exposes `available()`, `beginFrameCapture()`, and `endFrameCapture()`.
   - `RuntimeControlHost` holds at most one `PendingRenderDoc` slot, bracketing the next `app.runFrame()` in `beforeFrame()` / `afterFrame()` (with temporary overlay suppression when `withOverlay == false`), and delivering the `.rdc` path + frame number + scene generation through its callback.
2. **Protocol, C# SDK & CLI (`src/connection/`, `src/remote/`, `src/csharp/`, `src/cli/`, `tests/csharp/conformance/`):**
   - Add `renderDocAttached` to `RuntimeStatus`, `RenderDocCaptureRequest` / `RenderDocCaptureReport` / `RenderDocCaptureError` to `runtime_control.h`, `control.captureRenderDoc` to `RemoteServer` (using the existing `Parked` table like `control.step`), `RemoteClient`, `Atlantis.Gameplay`, conformance vectors, and `atlantis runtime capture-renderdoc`.
3. **Windows Editor (`src/editor_app/`):**
   - Add UI-free `RenderDocLocator` (discovery + capture path/title formatting) in `Atlantis.Editor.Model`, `EnableRenderDoc` in `RuntimeLaunch` / `RuntimeProcess.cs` / `EditorOptions`, `CaptureRenderDoc` + `RenderDocAttached` status reporting in `EditorSession.cs`, and `MainWindow.RenderDoc.cs` (viewport toolbar button, `View` menu item, on-demand Runtime restart + camera pose preservation + auto-capture + detached `qrenderdoc.exe` launch).

## Architectural Impact

**Yes.** This Spec extends `atlantis::connection::RuntimeControl` and the `atlantis.remote/1` wire protocol with `RuntimeStatus::renderDocAttached` and `control.captureRenderDoc`, and introduces an executable-private Windows RenderDoc In-Application API bridge inside `atlantis_runtime`. These architectural decisions and module boundaries are recorded in **[ADR 0233](../adr/0233-runtime-renderdoc-capture-control-and-boundary.md)** (`Proposed`; must reach `Accepted` before implementation begins). No `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `Platform`, or `World` public boundary is altered, and no external library or NuGet package is added.

## Alternatives Considered

- **Unconditionally enable `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` on every Editor startup:** Rejected. Injecting RenderDoc's Vulkan layer on every session adds substantial CPU/GPU and memory overhead (especially on Bistro) even when the user never captures a frame. On-demand attachment (with optional `--renderdoc` launch flag) keeps everyday editing at full speed while still providing a smooth one-click workflow.
- **Launch `renderdoccmd.exe capture` on a separate temporary `atlantis_runtime` process:** Rejected. Spawning a second Runtime loses in-memory scene state, duplicates GPU VRAM on large scenes like Bistro, and pays full scene-load latency on every single capture instead of only once per session.
- **Call `RENDERDOC_API::LaunchReplayUI` directly from `atlantis_runtime`:** Rejected. Spawning a GUI process from the Runtime breaks headless/CLI/automated testing and violates separation between Runtime (headless/remote service) and interactive clients (Editor). Returning the `.rdc` path lets the Editor open `qrenderdoc.exe` cleanly and lets CLI/tests inspect the `.rdc` directly.
- **Expose RenderDoc handles or capture hooks through `atlantis::rhi::Device`:** Rejected. `StartFrameCapture(nullptr, nullptr)` / `EndFrameCapture(nullptr, nullptr)` captures the single Vulkan device/window cleanly from `atlantis_runtime` without polluting backend-agnostic `RHI` or `VulkanBackend`.

## Testing & Verification Plan

1. **Unit & Codec Conformance Tests (GPU-free):**
   - C++ `remote` unit tests (`tests/remote/remote_control_tests.cpp`): `renderDocAttached` round-trip, `control.captureRenderDoc` request/report/error codec & parked server settlement (`NotAttached`, `Busy`, `Stopped`, `Ok`).
   - C++ / C# conformance tests (`tests/csharp/conformance/`, `Atlantis.Gameplay.Tests`): byte-identical `codec_vectors.jsonl` for `RuntimeStatus.renderDocAttached` and `control.captureRenderDoc`.
   - C++ CLI unit tests (`tests/cli/`): `runtime capture-renderdoc` argument parsing and JSON envelope.
   - C# Editor model unit tests (`Atlantis.Editor.Tests`, `-L editor_app -LE gpu`): `RenderDocLocator` discovery precedence, path prefix sanitization, capture title formatting, and `package policy` / `camera convention`.
2. **Live GPU RenderDoc Capture Integration Test (Windows, Fatal VVL):**
   - Launch `atlantis_runtime` **without** `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` → verify `status.renderDocAttached == false` and `control.captureRenderDoc` returns `NotAttached` cleanly.
   - Launch `atlantis_runtime` **with** `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` (when RenderDoc is installed on the host) → verify `status.renderDocAttached == true`, `control.captureRenderDoc` captures 1 frame both while running and while paused, returns an existing non-empty `.rdc` file, and verify via `renderdoccmd` / file header (`RDOC` magic) that the `.rdc` is a valid RenderDoc capture — all under Fatal Vulkan Validation Layers.
3. **Native Windows Editor UI Verification (`--renderdoc-0192-ui`, plus `--menu-ui` & full 6-test `ctest -L editor_app`):**
   - Verify RenderDoc button sits in the Viewport top-right command bar (collapsing into `More` at compact width) and `View → Capture RenderDoc Frame` is wired.
   - Verify both flows using an isolated test launcher stub via `ATLANTIS_RENDERDOC_UI` (so tests verify auto-open invocation with the exact `.rdc` argument without leaving orphan `qrenderdoc.exe` windows open):
     1. Launched with `--renderdoc`: 1-click capture succeeds immediately, produces a valid `.rdc`, invokes the configured RenderDoc UI executable with that exact `.rdc` path, and keeps the viewport interactive.
     2. Launched without `--renderdoc`: clicking the RenderDoc button shows the enable confirmation; confirming restarts the child Runtime with RenderDoc enabled, preserves the camera pose, captures a valid `.rdc`, invokes the UI launcher, and subsequent click captures immediately without restart.
   - Verify `--menu-ui` passes (exact 78 DIP top rows at `1400×860` and `1060×700`) and all 6 `editor_app` CTest tests pass clean under Fatal VVL.
4. **Performance Regression Gate:**
   - Run `atlantis_runtime --gate --applies` (expected `applies: true` due to `src/runtime/*`) and execute the Release Performance Regression Gate (`atlantis_runtime --gate`) confirming zero regression with RenderDoc unattached.
5. **Documentation & Hygiene:**
   - Update `docs/architecture/remote_protocol.md`, `docs/editor/index.html`, and verify `git diff --check` is clean.

## Risks & Open Questions

- **Debug Vulkan Validation Layers + RenderDoc layer interaction:** Empirically verified on this workstation (`RenderDoc v1.47` + `VulkanSDK 1.4.357.0`) that `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` loads `renderdoc.dll` cleanly alongside `VkLayer_khronos_validation.dll` with zero warnings/errors on Debug `atlantis_runtime`. Still verify during M2/M4 that `StartFrameCapture` / `EndFrameCapture` triggers zero VVL warnings on both Forward and Deferred paths.
- **Unsaved edits during on-demand Runtime restart:** Restarting the child Runtime to attach RenderDoc discards the previous Runtime's in-memory authoring session; routing dirty hand-authored documents through `AskToLeave` guarantees users explicitly save or discard before restart (or they can launch with `--renderdoc` upfront to avoid restarting mid-edit).
- **Host without RenderDoc installed (e.g., clean CI runner):** All build, unit, conformance, and non-RenderDoc GPU tests must pass with RenderDoc absent; the live `.rdc` capture integration test detects whether `renderdoc.json` is registered on the host and verifies the `NotAttached` path unconditionally while running the attached `.rdc` capture verification when RenderDoc is installed.

## Out of Scope / Future Work

- Multi-frame RenderDoc captures (`TriggerMultiFrameCapture`).
- Capture history drawer / thumbnail browser inside the Editor.
- MCP tool exposure for automated AI-agent RenderDoc capture.
- Android RenderDoc integration (`org.renderdoc.renderdoccmd`).
