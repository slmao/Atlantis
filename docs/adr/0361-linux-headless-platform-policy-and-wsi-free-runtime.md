# ADR 0361: Linux Headless Platform Policy, WSI-Free Vulkan Device Creation & Headless Runtime Mode

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** Approved by human reviewer (2026-12-27) alongside Spec 0327 and Plan 0327
- **Related Spec:** [Spec 0327](../specs/0327-linux-headless-platform-and-ai-ecosystem.md)
- **Related Plan:** [Plan 0327](../plans/0327-linux-headless-platform-and-ai-ecosystem.md)
- **Amends / Partially Supersedes:** [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) (D1 Linux exclusion), [ADR-0005](0005-platform-module-multi-os-windowing.md) / [ADR-0011](0011-native-window-handle-representation.md) (adds `PlatformKind::Linux`), [ADR-0014](0014-rhi-device-presentation-construction-boundary.md) (headless `enablePresentation = false`), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md) (C ABI v1.26 headless options)

Record one directional architecture decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Atlantis has completed its Phase 01 engine foundation (`Ruins Adventure`, `TimedRacing`, Forward + Deferred PBR/IBL/Shadows/GI/VFX/UI/Animation, `atlantis_runtime_capi` v1.25, standalone `atlantis` CLI, `atlantis_project` CLI, and `Atlantis.Mcp`) and is moving directly into **Phase 02 (AI-Assisted Development & Automated Playtesting)** and broader open-source AI ecosystem integration (coding agents, headless batch playtest, MCP workflows, containerized CI/evaluation harnesses, and local WSL2 Ubuntu development).

Two structural blockers prevent Linux adoption today:

1. **Governance exclusion:** [AGENTS.md](../../AGENTS.md), [docs/project-blueprint.md](../project-blueprint.md), [docs/process/ci-strategy.md](../process/ci-strategy.md), and [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D1 explicitly prohibit Linux source, build configuration, and CI jobs pending a Phase 02 governance review.
2. **Implicit WSI & Win32 coupling in desktop host paths:** While Atlantis's core modules (`Core`, `AssetSystem`, `World`, `Connection`, `Authoring`, `RenderGraph`, `Renderer`, `ShaderSystem`, `Remote`'s `socket_posix.cpp`, `shaders/CMakeLists.txt`, and `Atlantis.Engine`'s `libatlantis_runtime_capi.so` resolver) are already OS-agnostic or POSIX-ready, four narrow desktop seams still assume Windows or an OS window:
   - `vulkan_backend::createDevice()` (`src/vulkan_backend/src/vulkan_instance.cpp` and `vulkan_device.cpp`) unconditionally requires `VK_KHR_surface`, a platform surface extension, `VK_KHR_swapchain`, and a presentation-capable queue family — even for headless offscreen callers.
   - `RuntimeApplication` (`src/runtime/src/runtime_application.cpp`) unconditionally opens an OS window via `createPlatformSession()` and requires a live `Presentation` (`VkSwapchainKHR`) for `runFrame()` and `captureImage()`.
   - `src/platform/` has no `PlatformKind::Linux` or headless Linux implementation.
   - Host executables (`atlantis_runtime`, `atlantis`, `atlantis_doctor`, `atlantis_project`, `atlantis_shader_compiler`) and two `src/runtime/` utilities (`asset_rebuild_host.cpp`, `scene_recovery_store.cpp`, `project_assets_scan.h`) gate on `if(WIN32)` or call Win32 `CreateProcess` / `BCrypt` / `CoCreateGuid` / `GetFileInformationByHandleEx`.

At the same time, Stage 1 AI workflows (MCP, CLI, `atlantis_project`, deterministic replays, offscreen Vulkan frame capture, and local WSL2 Ubuntu verification on Windows 10/11 where WSLg may be absent) need **zero X11/Wayland display-server or Linux desktop Editor dependencies**.

## Decisions

### D1 — Governance Amendment: Linux (`linux-x64`, Headless & AI Ecosystem) Enters Supported Platform Scope

- Amend [AGENTS.md](../../AGENTS.md), [docs/project-blueprint.md](../project-blueprint.md), and [docs/process/ci-strategy.md](../process/ci-strategy.md) (partially superseding [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D1's Linux exclusion):
  - **Primary platforms:** Windows (`win-x64`, full desktop + Editor) and Android (`arm64-v8a`, mobile).
  - **Supported secondary platform (Stage 1):** **Linux (`linux-x64`, Headless & AI Ecosystem)** — native C++20 engine libraries, full Forward + Deferred + Compute Vulkan offscreen rendering (`ATLANTIS_DEFERRED_FRAME` enabled on Linux alongside Windows), `atlantis_runtime`, `libatlantis_runtime_capi.so`, `atlantis` CLI, host tools (`shader_compiler`, `asset_cooker`, `gltf_importer`, `sdk_codegen`, `project_model`, `atlantis_doctor`, `atlantis_project`, `font_baker`), `.NET 10` managed SDK/CLIs (`Atlantis.Gameplay`, `Atlantis.Engine`, `Atlantis.Engine.Generators`, `Atlantis.Ui/Animation/Vfx/Components` CLIs), `Atlantis.Mcp`, and the `atlantis_linux_sdk_dist` SDK bundle.
  - **Explicitly deferred to follow-up Specs/ADRs:** Linux desktop windowing (X11/Wayland WSI), Linux hardware audio backends (ALSA/PulseAudio/PipeWire), Linux Avalonia Editor (`Atlantis.Editor`), and GitHub Actions YAML CI pipelines.
  - **Unchanged invariants:** Vulkan remains the sole RHI graphics backend; RenderGraph remains mandatory; Vulkan Validation Layers (`VK_LAYER_KHRONOS_validation`) remain mandatory in Debug builds and fatal (`VVL = 0`) on GPU-touching test runs across both hardware Vulkan ICDs and Mesa `lavapipe`.

### D2 — `PlatformKind::Linux` and Zero-Display Headless Linux Platform (`src/platform/`)

- Add `PlatformKind::Linux` to `atlantis::platform::PlatformKind` (`src/platform/include/atlantis/platform/platform_kind.h`).
- Add `src/platform/src/linux/linux_headless_platform.cpp`, compiled on Linux (`UNIX AND NOT ANDROID AND NOT APPLE`).
- Stage 1 Linux Platform takes **zero X11, Wayland, or display-server dependencies**:
  - `initialize(options)` succeeds with no native window and emits no `SurfaceCreated` event; passing `options.parent.has_value()` returns `Err(PlatformError{WindowCreationFailed, 0})` (child-window embedding is Win32-only).
  - `processEvents()`, `shouldQuit()`, `shutdown()`, and `currentPlatform() == PlatformKind::Linux` preserve the existing `Platform` lifecycle and drain-on-call contracts.

### D3 — WSI-Free Vulkan Device Creation (`DeviceCreateParams::enablePresentation`)

- Add `bool enablePresentation = true;` to `atlantis::vulkan_backend::DeviceCreateParams` (`src/vulkan_backend/include/atlantis/vulkan_backend/vulkan_backend.h`). Default `true` preserves 100% source and behavioral compatibility for existing Windows and Android callers.
- When `enablePresentation == false`:
  - `vulkan_instance.cpp` does **not** require or enable `VK_KHR_surface` or any platform surface extension (`VK_KHR_win32_surface` / `VK_KHR_android_surface`), while preserving `VK_KHR_get_physical_device_properties2`, `VK_LAYER_KHRONOS_validation`, and `VK_EXT_debug_utils` identically.
  - `vulkan_device.cpp` does **not** require or enable `VK_KHR_swapchain`, and selects the first physical device meeting `apiVersion >= 1.0`, a combined `VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT` queue family, and a usable Dynamic Rendering path (`Core` 1.3 or `VK_KHR_dynamic_rendering`), supporting both hardware GPUs and software Vulkan ICDs (Mesa `lavapipe`).
  - Calling `createPresentation()` on a non-presentation device (or on Stage 1 Linux) returns `Err(PresentationCreateError::SurfaceCreationFailed)`.
- On Stage 1 Linux (no WSI backend linked): `createDevice()` with `enablePresentation == true` fails explicitly with `DeviceCreateError::InstanceCreationFailed` and a diagnostic log message stating that Stage 1 Linux builds support headless mode (`enablePresentation = false`) only.
- Existing headless-only fixtures (`examples/headless_rendering_demo/`, `tests/image_regression/fixture/`, headless GPU tests) opt into `enablePresentation = false`, removing their accidental WSI dependency on both Windows and Linux.

### D4 — Headless Offscreen Frame Loop in `RuntimeApplication`, `atlantis_runtime`, and C ABI v1.26

- **Zero Renderer/RenderGraph/RHI fork:** Per `AGENTS.md`'s architecture principle ("Windowed and headless rendering share the same Renderer/RHI stack; headless is a second way to produce a `RenderTarget`"), add an additive headless mode to `RuntimeApplication` rather than duplicating frame logic:
  - Add `bool headless = false;` and `atlantis::rhi::Format headlessColorFormat = atlantis::rhi::Format::RGBA8Unorm;` to `atlantis::runtime::BootstrapConfig` (`requestedClientWidth`/`Height` specify headless resolution, defaulting to `1280 × 720` when zero).
  - When `config.headless == true`, `RuntimeApplication` creates its Vulkan device with `enablePresentation = false`, allocates a single reusable `rhi::OffscreenTarget` (`headlessOffscreen_`), and skips `Presentation`/`VkSwapchainKHR` creation.
  - `runFrame()` acquires its `RenderTarget` from `headlessOffscreen_->acquireTarget()` instead of `presentation_->acquireNextTarget()`, executes the **identical** World/reload/RenderGraph/`Renderer::drawFrame()`/overlay/HUD/VFX/GI pipeline, submits via `device_->submit(...)` (using `Device::submit`'s existing single-frame-in-flight fence wait), and skips `presentation_->present()`.
  - `captureImage()` accepts either `presentation_` or `headlessOffscreen_`, enabling `control.step --capture`, `--exec`, `--vfx-preview --vfx-capture-dir`, and `Atlantis.Mcp` image captures with no display server.
  - On Windows when `config.headless == false`, the windowed frame path is unchanged; the minimal `runFrame()` headless branch lines are enumerated explicitly in the implementing PR per `AGENTS.md`'s `runFrame()` diff guard.
- **`atlantis_runtime` CLI:** Add `--headless` (optional on Windows; active by default on Stage 1 Linux). Refuse `--editor` and `--parent-window` when headless mode is active.
- **`atlantis_runtime_capi` v1.26.0 (additive, backward-compatible):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `26` (`1.26.0`).
  - Extend `AtlantisRenderOptions` additively with trailing `uint32_t flags` (`ATLANTIS_RENDER_OPTION_HEADLESS = 1u << 0`), `uint32_t headless_width`, and `uint32_t headless_height` (older callers passing `sizeof(v1.24)` remain valid; on Stage 1 Linux headless defaults ON when `parent_window_handle == 0`).
  - Resolve shared-library/executable sibling SDK roots on Linux via `dladdr()` (`<dlfcn.h>`) in `runtime_capi.cpp` and `/proc/self/exe` in `src/runtime/main.cpp` and `doctor_main.cpp`.
- **Stage 1 Linux Audio & RenderDoc:** `AudioHost` runs in its existing silent-fallback mode (`hasHardwareDevice() == false`, preserving deterministic WAV decode and logical BGM/SFX state with zero OS audio library dependencies); `renderdoc_capture.cpp` retains its non-Win32 no-op stub (`renderDocAttached == false`).

### D5 — Zero-Dependency POSIX Host Implementations & Linux SDK Packaging

- **Zero new third-party dependencies:** Do not introduce OpenSSL, libuuid, X11, Wayland, GLFW/SDL, or Boost.
  - Replace Win32-only SHA-256 (`BCrypt`) in `src/runtime/asset_rebuild_host.cpp` and `src/runtime/scene_recovery_store.cpp` with a small self-contained standard-C++ FIPS 180-4 SHA-256 helper private to `src/runtime/` (verified against NIST vectors in `atlantis_runtime_tests`), and mint recovery/rebuild GUIDs via `atlantis::asset_system::mintAssetGuid()` (reusing `guid_mint.h`, ADR-0097 D1).
  - Add a POSIX branch to `src/runtime/project_assets_scan.h` using `lstat` + `open(O_RDONLY | O_NOFOLLOW)` + `fstat` (`st_dev`, `st_ino`, `st_nlink`, `st_mtim`, `st_size`) for symlink/hardlink refusal and file-identity pinning.
  - Add private POSIX subprocess translation units matching `src/remote/src/os/socket_posix.cpp` (`src/tools/shader_compiler/process_launch_posix.cpp` and `src/tools/project_cli/src/process_posix.cpp` using `fork`/`execvp`/`pipe` or `posix_spawn` with direct argv forwarding and zero shell invocation).
  - Keep `--gate` (Windows hardware performance baselines) returning a clear unsupported error on Linux in Stage 1 while compiling all GPU-free `gate_*` logic and unit tests cleanly.
- **CMake & Packaging:**
  - Define a single top-level boolean `ATLANTIS_HOST_DESKTOP` (`WIN32 OR (UNIX AND NOT ANDROID AND NOT APPLE)`) to gate desktop host targets cleanly without duplicating `if(WIN32 OR UNIX AND NOT ANDROID)` everywhere.
  - Extend `find_program` hints for `slangc` and `spirv-val` with `$ENV{VULKAN_SDK}/bin` (lowercase `bin`) alongside `$ENV{VULKAN_SDK}/Bin` and standard `PATH`.
  - Keep `ATLANTIS_BUILD_EDITOR_APP` Windows-only in Stage 1 (clear status message on Linux); enable `ATLANTIS_BUILD_MCP=ON` and all `src/csharp/` targets natively on Linux `.NET 10.0.1xx`.
  - Add `atlantis_linux_sdk_dist` (`cmake/stage_linux_sdk.cmake`) staging `${CMAKE_BINARY_DIR}/dist/atlantis-sdk-linux-x64/` with `sdk_manifest.json` (`schemaVersion: 1`, `platform: "linux-x64"`, `tools.editor: null`), native Linux binaries + `libatlantis_runtime_capi.so`, compiled shaders, default assets, managed SDK/CLI assemblies, and `templates/blank_csharp`.
  - Generalize `atlantis_project` (`build`/`run`/`test`/`publish`) and `atlantis_doctor` (`dlopen("libvulkan.so.1")` + `dlopen(libatlantis_runtime_capi.so)`) to support both `win-x64` and `linux-x64`.

### D6 — Cross-Driver Software Vulkan (`lavapipe`) Golden Verification Discipline

- Stage 1 Linux verification explicitly supports both hardware Vulkan ICDs and **Mesa `lavapipe`** (for WSL2 Ubuntu on Windows 10/11 and headless Linux containers) under mandatory Debug Fatal-VVL (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`).
- Per [ADR-0042](0042-image-regression-testing-comparison-methodology-and-test-ownership-boundary.md), committed reference goldens under `tests/image_regression/golden/` remain hardware-profile artifacts (never overwritten with `lavapipe` output, and Windows hardware tolerances are never relaxed). Linux headless `lavapipe` verification proves `VVL = 0`, deterministic self-replay consistency, and structural/functional rendering assertions across Forward, Deferred, Compute VFX, GI, UI, and MCP capture paths; hardware Linux golden baselines remain a separate future decision once a reference Linux GPU profile exists.

## Consequences

### Positive

- Unblocks Phase 02 AI authoring, headless MCP server sessions, deterministic C# replay testing (`RuinsAdventure`, `TimedRacing`), and containerized Linux evaluation harnesses without requiring Windows or a display server.
- Works out of the box in **WSL2 Ubuntu 24.04** (including Windows 10 without WSLg) via Mesa `lavapipe` + LunarG Vulkan SDK + `.NET 10`.
- Eliminates accidental WSI coupling in headless Vulkan tests on **Windows** too (`enablePresentation = false` + `atlantis_runtime --headless`), shrinking startup overhead for headless automation on every desktop OS.
- Preserves strict module boundaries, zero new third-party dependencies, zero RHI/Renderer/RenderGraph duplication, and full backward compatibility on Windows and Android.

### Negative / Trade-offs

- Stage 1 Linux cannot open interactive desktop windows (`--editor`, `--parent-window`, windowed preview) or run `Atlantis.Editor` — users needing visual interactive editing stay on Windows until a dedicated Stage 2 (X11/Wayland WSI) / Stage 3 (Linux Editor) Spec lands.
- Software Vulkan (`lavapipe`) executes complex Deferred + GI + Compute shaders orders of magnitude slower than discrete GPUs; full GPU suites on WSL2 require reasonable per-test timeouts and focused suites for rapid iteration.
- Maintaining two desktop host OSes (`win-x64` and `linux-x64`) requires keeping POSIX/Win32 subprocess, dynamic-loader, and packaging paths in sync whenever new host tools are added.

## Alternatives Considered

1. **Wait until X11/Wayland desktop windowing and Linux Avalonia Editor are designed together:** Rejected. Avalonia viewport embedding on Linux requires resolving X11/Wayland child-surface or shared-DMA-BUF texture architecture, which is orthogonal to AI agent workflows (MCP, CLI, `atlantis_project`, headless Vulkan capture, deterministic replay) and would delay Linux AI ecosystem readiness unnecessarily.
2. **Require `VK_KHR_surface` + `VK_EXT_headless_surface` instead of omitting surface extensions when `enablePresentation == false`:** Rejected. `VK_EXT_headless_surface` is not universally exposed across all Vulkan loaders/ICDs, whereas omitting `VK_KHR_surface`/`VK_KHR_swapchain` entirely when `enablePresentation == false` is standard Vulkan 1.0 core behavior and works universally on `lavapipe`, RADV, ANV, NVIDIA, and Windows ICDs.
3. **Skip Vulkan rendering on Linux Stage 1 (CPU-only pure-logic build):** Rejected. AI playtest and MCP authoring loops depend on offscreen frame captures (`control.step --capture`, `--vfx-preview --vfx-capture-dir`) and Fatal-VVL verification of the real RenderGraph + Forward/Deferred + Compute pipeline.
4. **Add OpenSSL or GLFW/SDL as third-party dependencies for Linux hashing/windowing:** Rejected. A ~80-line FIPS 180-4 SHA-256 helper + existing `guid_mint.h` avoids adding a heavyweight crypto dependency, and headless Stage 1 needs no windowing library at all.
