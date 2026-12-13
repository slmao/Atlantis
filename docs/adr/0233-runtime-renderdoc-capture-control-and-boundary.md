# ADR 0233: Runtime RenderDoc Frame Capture Control & Zero-Link Boundary

- **Status:** Accepted
- **Date:** 2026-12-13
- **Deciders:** slmao
- **Acceptance:** Accepted via joint design review [PR #551](https://github.com/slmao/Atlantis/pull/551) (`12556aa7`)
- **Related Spec:** [Spec 0192](../specs/0192-editor-renderdoc-frame-capture.md) (`Approved`)
- **Related ADR(s):**
  - Extends [ADR-0106](0106-attachable-runtime-transport-and-control.md) D3 (`RuntimeControl` surface)
  - Preserves [ADR-0001](0001-rhi-backend-independence.md) (backend-agnostic RHI),
    [ADR-0004](0004-phase1-threading-baseline.md) (single frame thread),
    [ADR-0115](0115-rhi-instrumentation-boundary.md) (GPU debug markers), and
    [ADR-0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md) (no editor-only backdoor)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

- Users want a Unity/Unreal-style one-click RenderDoc frame capture button inside Atlantis Windows Editor that captures the live scene frame and automatically opens the `.rdc` file in RenderDoc (`qrenderdoc.exe`).
- On Vulkan, RenderDoc operates as an implicit loader layer (`VK_LAYER_RENDERDOC_Capture`, activated via `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` before `vkCreateInstance`). It cannot be injected after a Vulkan instance and device have already been created.
- Enabling `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` unconditionally on every Runtime startup imposes substantial CPU/GPU and VRAM overhead (especially on Bistro) and perturbs benchmark and performance-gate measurements.
- Atlantis enforces strict module boundaries: `RHI` and `Renderer` never see Vulkan or tool SDKs; `Atlantis Editor App` talks to `atlantis_runtime` exclusively through `atlantis.remote/1` without editor-only backdoors; `atlantis_runtime` runs single-threaded on the frame thread; and builds must succeed cleanly on machines without RenderDoc installed.

## Decision

1. **Uniform `RuntimeControl` & `atlantis.remote/1` surface (extends ADR-0106 D3).**
   - Add `RuntimeStatus::renderDocAttached` (boolean, omitted on wire when `false`) and frame-parked `RuntimeControl::captureRenderDoc(RenderDocCaptureRequest, callback)` (`control.captureRenderDoc`) carrying an optional `outputPathPrefix`, optional `title`, and `bool withOverlay = false`, returning `RenderDocCaptureReport{path, frame, sceneGeneration}` or typed `RenderDocCaptureError`.
   - Carry the call over `atlantis.remote/1`, implement it identically in C++ Remote and the C# SDK (`Atlantis.Gameplay`, locked by `tests/csharp/conformance/codec_vectors.jsonl`), and expose `atlantis runtime capture-renderdoc` in the CLI.
   - Like `control.step`, the server parks `control.captureRenderDoc` on the frame thread for exactly one `app.runFrame()` iteration (ADR-0004), working identically whether Runtime frames are running or paused, and suppressing the Viewport overlay for that frame when `withOverlay == false`.
2. **Zero-link, Runtime-private Windows In-Application API bridge.**
   - Place the RenderDoc In-Application API bridge strictly inside executable-private `src/runtime/renderdoc_capture.{h,cpp}` (never in `atlantis_runtime_host`, `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `Platform`, or `Connection`).
   - On Windows (`_WIN32`), resolve an already-loaded `renderdoc.dll` strictly via `GetModuleHandleW(L"renderdoc.dll")` + `GetProcAddress(..., "RENDERDOC_GetAPI")` against the stable `RENDERDOC_API_1_1_2` C-ABI table (with optional `SetCaptureTitle` if `>= 1.6.0`). Never call `LoadLibraryW`, never vendor or link RenderDoc binaries/headers at build time, and use wildcard `StartFrameCapture(nullptr, nullptr)` / `EndFrameCapture(nullptr, nullptr)` so no `VkInstance` or `HWND` handle crosses any module boundary.
   - When attached, hide RenderDoc's in-viewport HUD overlay via `MaskOverlayBits(0, 0)`.
   - On non-Windows / Android builds, compile as a no-op stub (`available() == false`).
3. **Opt-in Vulkan Implicit Layer activation (zero default overhead).**
   - `RuntimeProcess` keeps `EnableRenderDoc = false` by default so normal Editor runs, CTest suites, benchmarks, and `--gate` pay zero RenderDoc overhead.
   - `Atlantis.Editor` supports `--renderdoc` (setting `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` on the child Runtime environment at startup) and an explicit on-demand **Enable RenderDoc & Capture** flow that relaunches the Editor-owned child `RuntimeProcess` with `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` (reusing staged viewport promotion and unsaved-edit leave guards), restores the camera pose, captures one frame, and remains RenderDoc-ready for instant subsequent one-click captures.
4. **Client-owned Replay UI launch.**
   - `atlantis_runtime` strictly writes and returns the verified `.rdc` file path; it never spawns `qrenderdoc.exe` or calls `LaunchReplayUI`.
   - Interactive clients (Windows Editor) discover `qrenderdoc.exe` locally (with `ATLANTIS_RENDERDOC_UI` override for automated testing) and launch it detached against the returned `.rdc` path.

## Consequences

### Positive

- Preserves zero overhead for everyday editing, CTest, benchmarks, and `--gate` while giving users a smooth Unity/Unreal-like one-click capture + auto-open experience.
- Zero new third-party dependencies, build-time SDK requirements, or NuGet packages; builds identically on hosts with or without RenderDoc installed.
- Keeps `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `Platform`, and `World` completely untouched.
- Keeps `atlantis_runtime` safe for headless automation, CLI workflows (`atlantis runtime capture-renderdoc`), and deterministic UI testing.

### Negative / Trade-offs

- Adds one additive `RuntimeStatus` field and one frame-parked `RuntimeControl` method across `connection`, `remote`, `csharp`, `cli`, and conformance vectors.
- Enabling RenderDoc mid-session in an Editor not started with `--renderdoc` requires a one-time child Runtime restart (prompting to save/discard first if a hand-authored scene has unsaved edits).
- Relies on RenderDoc's backward-compatible C-ABI `RENDERDOC_API_1_1_2` layout (stable since RenderDoc 1.1.2, verified against v1.47).

## Alternatives Considered

- **Unconditional `ENABLE_VULKAN_RENDERDOC_CAPTURE=1` on Editor launch:** Rejected due to unacceptable baseline FPS/VRAM overhead on large scenes like Bistro and interference with everyday sessions.
- **Calling `RENDERDOC_API::LaunchReplayUI` inside `atlantis_runtime`:** Rejected because spawning GUI windows from the Runtime breaks CLI/headless workflows and automated verification.
- **Adding RenderDoc capture hooks to `atlantis::rhi::Device` / `VulkanDevice`:** Rejected because it leaks a debugging tool concept into the backend-agnostic RHI when wildcard `StartFrameCapture(nullptr, nullptr)` from `atlantis_runtime` achieves exact single-frame capture with zero RHI surface.
- **Editor-only sidecar `renderdoccmd capture` launch:** Rejected because it cannot capture in-memory edits, doubles VRAM, and pays full scene startup latency on every capture.
