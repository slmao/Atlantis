# Spec 0327: Linux Headless Platform & AI Ecosystem Support (Stage 1)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0327](../plans/0327-linux-headless-platform-and-ai-ecosystem.md)
- **Approval:** Approved by human reviewer (2026-12-27), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Amend Atlantis's platform governance to admit **Linux (`linux-x64`, Headless & AI Ecosystem)** as a supported secondary platform, and deliver an end-to-end Linux headless build, offscreen Vulkan Forward + Deferred + Compute runtime, C ABI shared library (`libatlantis_runtime_capi.so`), host tooling (`atlantis`, `atlantis_project`, `atlantis_doctor`, shader/asset/glTF/font/codegen tools), `.NET 10` managed SDK/CLIs, `Atlantis.Mcp`, and `atlantis_linux_sdk_dist` SDK bundle — verifiable locally on **WSL2 Ubuntu 24.04** (including Windows 10 without WSLg via Mesa `lavapipe` + Fatal Vulkan Validation Layers) as well as native Linux GPUs and headless Linux containers.

## Motivation / Problem Statement

1. **AI Ecosystem & Phase 02 Readiness:** Coding agents, automated playtesting harnesses, MCP tool runners, Python/C# evaluation pipelines, and cloud/container sandboxes overwhelmingly run on Linux without a desktop display server. Today, [AGENTS.md](../../AGENTS.md) excludes Linux entirely, blocking Linux builds, headless MCP sessions, and containerized AI playtest loops.
2. **Accidental WSI Coupling in Headless Paths:** Even though `Renderer`, `RenderGraph`, `AssetSystem`, `World`, `Connection`, `Authoring`, `ShaderSystem`, `shaders/CMakeLists.txt`, `Remote` (`socket_posix.cpp`), and `Atlantis.Engine` (`libatlantis_runtime_capi.so` resolution) are already portable or POSIX-ready, `vulkan_backend::createDevice()` unconditionally demands `VK_KHR_surface` + platform surface extension + `VK_KHR_swapchain`, and `RuntimeApplication` unconditionally requires an OS window and `Presentation` swapchain before `runFrame()` or `captureImage()` can execute.
3. **Win32-Only Host Seams:** Several host executables and helpers (`atlantis_runtime`, `atlantis`, `atlantis_project`, `atlantis_doctor`, `atlantis_shader_compiler`, `asset_rebuild_host.cpp`, `scene_recovery_store.cpp`, `project_assets_scan.h`, and `AtlantisDistribution.cmake`) are gated on `if(WIN32)` or invoke Win32 APIs (`CreateProcess`, `BCrypt`, `CoCreateGuid`, `GetFileInformationByHandleEx`, `LoadLibraryW`) with no POSIX peer.

## Goals

- **G1 — Governance Alignment:** Formally admit Linux (`linux-x64`, Headless & AI Ecosystem) in [AGENTS.md](../../AGENTS.md), [docs/project-blueprint.md](../project-blueprint.md), and [docs/process/ci-strategy.md](../process/ci-strategy.md) per [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D1.
- **G2 — Clean Linux Native Build (`-Wall -Wextra -Werror`):** Configure and build all core native modules, shaders (`slangc` + `spirv-val`), asset catalog, `atlantis_runtime`, `libatlantis_runtime_capi.so`, `atlantis`, and all host tools on Ubuntu 24.04 (GCC 13+ / Clang 18+, CMake >= 3.24, Ninja) with zero new third-party dependencies.
- **G3 — WSI-Free Headless Vulkan & Runtime:** Execute offscreen Forward, Deferred, and Compute Vulkan rendering, `atlantis_runtime --headless --listen/--exec/--vfx-preview`, PNG frame capture, and `libatlantis_runtime_capi.so` with zero display server (`DISPLAY`/`WAYLAND_DISPLAY` unset) under mandatory Debug Fatal-VVL (`VVL = 0`) on both hardware Vulkan ICDs and Mesa `lavapipe`.
- **G4 — Complete Linux AI & C# Toolchain Loop:** Build and run `.NET 10` SDK (`Atlantis.Gameplay`, `Atlantis.Engine`, `Atlantis.Engine.Generators`, `Atlantis.Ui/Animation/Vfx/Components` CLIs), `Atlantis.Mcp` live stdio integration, `atlantis_doctor`, `atlantis_project` (`create`/`build`/`run`/`test`/`publish`), and relocated `atlantis_linux_sdk_dist` executing `RuinsAdventure` and `TimedRacing` deterministic replays on `linux-x64`.
- **G5 — Zero Windows / Android Regression:** Keep Windows (`win-x64`) windowed/Deferred/Editor/performance-gate behavior and Android (`arm64-v8a`) builds 100% green and backward compatible.

## Non-Goals

- **No Linux desktop windowing / WSI** (X11/XCB/Wayland window creation, `VK_KHR_xcb_surface`/`VK_KHR_wayland_surface`, keyboard/mouse desktop input, or `--editor`/`--parent-window` on Linux) — deferred to a dedicated Stage 2 Spec/ADR.
- **No Linux Avalonia Editor (`Atlantis.Editor`)** — `ATLANTIS_BUILD_EDITOR_APP` remains Windows-only in Stage 1; deferred to Stage 3.
- **No Linux hardware audio backend** (ALSA/PulseAudio/PipeWire) — `AudioHost` runs in its existing silent-fallback mode on Linux Stage 1.
- **No Linux RenderDoc in-application capture bridge** or Linux `--gate` hardware performance baselines.
- **No GitHub Actions `.github/workflows/*.yml` CI pipeline** or new RHI graphics backend — deferred to their own Specs.
- **No new third-party dependencies** (no OpenSSL, libuuid, GLFW, SDL, X11, or Wayland packages).

## Requirements

### Functional

- **R1 — Governance & Roadmap Updates ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D1):**
  - Update [AGENTS.md](../../AGENTS.md) Phase constraints, Module boundaries, and Vulkan rules to document Linux (`linux-x64`, Headless & AI Ecosystem) as a supported secondary platform while noting that desktop windowing, Editor App, iOS, and Web remain out of scope without their own Specs.
  - Update [docs/project-blueprint.md](../project-blueprint.md) platform table and deferred list, [docs/process/ci-strategy.md](../process/ci-strategy.md) platform note, and [docs/specs/README.md](README.md) registry.
- **R2 — `PlatformKind::Linux` & Headless Linux Platform ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D2):**
  - Add `PlatformKind::Linux` to `src/platform/include/atlantis/platform/platform_kind.h`.
  - Implement `src/platform/src/linux/linux_headless_platform.cpp` compiled on Linux (`UNIX AND NOT ANDROID AND NOT APPLE`) with zero X11/Wayland headers or libraries: `initialize()` succeeds without opening a window or emitting `SurfaceCreated`; `initialize()` with `options.parent.has_value()` returns `Err(PlatformError{WindowCreationFailed, 0})`; `processEvents()`, `shouldQuit()`, `shutdown()`, and `currentPlatform() == PlatformKind::Linux` obey the existing Platform contract.
- **R3 — WSI-Free Vulkan Device Creation ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D3):**
  - Add `bool enablePresentation = true;` to `atlantis::vulkan_backend::DeviceCreateParams` (`src/vulkan_backend/include/atlantis/vulkan_backend/vulkan_backend.h`).
  - When `enablePresentation == false`, omit `VK_KHR_surface`, platform surface extensions, and `VK_KHR_swapchain`, select the first physical device meeting `apiVersion >= 1.0`, combined `VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT` queue family, and Dynamic Rendering (`Core` 1.3 or `VK_KHR_dynamic_rendering`), and preserve Debug/opt-in `VK_LAYER_KHRONOS_validation` + `VK_EXT_debug_utils` identically.
  - Calling `createPresentation()` on a headless device or on Stage 1 Linux returns `Err(PresentationCreateError::SurfaceCreationFailed)`. Calling `createDevice()` with `enablePresentation == true` on Stage 1 Linux returns `Err(DeviceCreateError::InstanceCreationFailed)` with an explicit diagnostic log.
  - Update headless-only consumers (`examples/headless_rendering_demo/`, `tests/image_regression/fixture/`, and headless GPU tests) to pass `enablePresentation = false`.
- **R4 — Headless Offscreen Mode in `RuntimeApplication`, `atlantis_runtime`, and C ABI v1.26 ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D4):**
  - Add `bool headless = false;` and `atlantis::rhi::Format headlessColorFormat = atlantis::rhi::Format::RGBA8Unorm;` to `atlantis::runtime::BootstrapConfig` (`requestedClientWidth`/`Height` default to `1280 × 720` when zero).
  - In headless mode, `RuntimeApplication` creates a Vulkan device with `enablePresentation = false`, owns one reusable `rhi::OffscreenTarget` (`headlessOffscreen_`), executes `runFrame()` through the exact existing RenderGraph / `Renderer::drawFrame()` / World / reload / animation / VFX / HUD / GI path without `Presentation`, and allows `captureImage()` when `headlessOffscreen_` is active.
  - Enable `ATLANTIS_DEFERRED_FRAME` on Linux alongside Windows (`WIN32 OR (UNIX AND NOT ANDROID AND NOT APPLE)`).
  - Add `--headless` to `atlantis_runtime` CLI (`src/runtime/cli.{h,cpp}`, `src/runtime/main.cpp`); default headless ON on Stage 1 Linux; refuse `--editor` and `--parent-window` in headless mode with a clean usage error.
  - Bump `atlantis_runtime_capi` to `1.26.0` (additive trailing fields on `AtlantisRenderOptions`: `flags` with `ATLANTIS_RENDER_OPTION_HEADLESS = 1u << 0`, `headless_width`, `headless_height`, preserving `struct_size` compatibility with v1.24/v1.25 callers; Linux defaults headless ON when `parent_window_handle == 0`). Implement Linux sibling SDK lookup via `dladdr()` (`runtime_capi.cpp`) and `/proc/self/exe` (`main.cpp`).
- **R5 — Portable POSIX Utilities in Runtime & Tools ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D5):**
  - Replace Win32-only `BCrypt` SHA-256 and `CoCreateGuid` calls in `src/runtime/asset_rebuild_host.cpp` and `src/runtime/scene_recovery_store.cpp` with a private standard-C++ FIPS 180-4 SHA-256 helper (unit-tested against NIST vectors) and `atlantis::asset_system::mintAssetGuid()`, removing `ole32`/`bcrypt` coupling on Linux.
  - Add POSIX file-identity pinning (`lstat` + `open(O_RDONLY | O_NOFOLLOW)` + `fstat`) to `src/runtime/project_assets_scan.h`.
  - Add private POSIX subprocess launchers `src/tools/shader_compiler/process_launch_posix.cpp` and `src/tools/project_cli/src/process_posix.cpp` (direct argv exec without shell, env overrides, cwd, stdout/stderr capture, exit status).
  - On Linux, `atlantis_runtime --gate` returns an explicit unsupported diagnostic without crashing, while all GPU-free `gate_*` tests compile and pass.
- **R6 — CMake Build Matrix & Tool Discovery on Linux:**
  - Define `ATLANTIS_HOST_DESKTOP` (`WIN32 OR (UNIX AND NOT ANDROID AND NOT APPLE)`) in top-level [CMakeLists.txt](../../CMakeLists.txt) and use it across `src/runtime/CMakeLists.txt`, `src/cli/CMakeLists.txt`, `src/tools/project_model/CMakeLists.txt`, `src/tools/project_cli/CMakeLists.txt`, and `tests/*/CMakeLists.txt` so desktop host executables, `atlantis_runtime_capi`, shaders, assets, `.NET 10` C# targets, and `Atlantis.Mcp` build cleanly on Linux.
  - Add `$ENV{VULKAN_SDK}/bin` (lowercase `bin`) alongside `$ENV{VULKAN_SDK}/Bin` in `find_program` hints for `slangc` and `spirv-val`, and keep `ATLANTIS_BUILD_EDITOR_APP` Windows-only in Stage 1 with a clear status line on Linux.
  - Ensure `atlantis_core`, `atlantis_asset_system`, `atlantis_world`, `atlantis_connection`, `atlantis_authoring`, `atlantis_remote_*`, `atlantis_cli`, `atlantis_editor`, `atlantis_gameplay_sdk`, `atlantis_platform`, `atlantis_rhi`, `atlantis_vulkan_backend`, `atlantis_render_graph`, `atlantis_renderer`, `atlantis_shader_system`, `atlantis_runtime_host`, `atlantis_runtime`, `atlantis_runtime_capi`, and all `src/tools/*` compile warning-free under GCC/Clang `-Wall -Wextra -Werror` (`CMAKE_CXX_STANDARD 20`).
- **R7 — Linux `atlantis_doctor`, `atlantis_project`, and `atlantis_linux_sdk_dist`:**
  - Port `src/tools/project_model/doctor_main.cpp` to Linux (`/proc/self/exe`, `std::getenv`, `dlopen("libvulkan.so.1")`, `dlopen(".../bin/libatlantis_runtime_capi.so")` verifying ABI >= `1.26.0`, `.NET 10` SDK check, Vulkan validation-layer presence check).
  - Port `src/tools/project_cli/src/project_cli.cpp` host RID (`linux-x64` vs `win-x64`), executable naming (no `.exe` on Linux), `build`, `run`, `test`, and `publish` (`dist/<project>-linux-x64/`).
  - Add `atlantis_linux_sdk_dist` target (`cmake/AtlantisDistribution.cmake` + `cmake/stage_linux_sdk.cmake`) staging `${CMAKE_BINARY_DIR}/dist/atlantis-sdk-linux-x64/` with valid `sdk_manifest.json` (`schemaVersion: 1`, `platform: "linux-x64"`, `tools.editor: null`).
- **R8 — Managed `.NET 10` SDK, `Atlantis.Mcp`, and Gameplay Replay Parity on Linux:**
  - Build and pass all `tests/csharp` conformance/SDK/UI/Animation/VFX/Engine/ComponentsCli tests and `src/mcp` (`Atlantis.Mcp.Tests`, including live `--integration` against Linux `atlantis_runtime --headless --listen`) under `.NET 10.0.1xx` on Linux.
  - Verify `Atlantis.Engine` (`GameHostOptions` / `NativeMethods.cs` / `NativeRuntimeBridge.cs`) exposes headless rendering options (`C ABI v1.26`) and runs `RuinsAdventure` and `TimedRacing` deterministic replays cleanly from the relocated Linux SDK (`atlantis_project test`, `--trace-json`, `--profile-json`, and zero-SDK `publish`).
- **R9 — WSL2 Ubuntu 24.04 Developer Setup Documentation:**
  - Add a concise operator guide `docs/process/linux-wsl-setup.md` covering Windows 10/11 WSL2 Ubuntu 24.04 prerequisites (GCC/Clang, CMake >= 3.24, Ninja, LunarG Vulkan SDK / `slangc` + `spirv-val` + `VK_LAYER_KHRONOS_validation`, Mesa `lavapipe`, `.NET 10` SDK) and exact configure/build/test commands.

### Non-functional

- **Performance:** Zero regression on Windows windowed `runFrame()` or Bistro 1080p performance baselines; headless `runFrame()` adds at most one boolean branch outside the per-draw hot loop.
- **Memory:** Headless `RuntimeApplication` allocates exactly one `OffscreenTarget` at the configured extent (`1280 × 720` default) and zero swapchain images.
- **Portability (within the Vulkan-only constraint):** Pure C++20 (`CMAKE_CXX_EXTENSIONS OFF`), warning-clean on MSVC `/W4 /WX`, GCC `-Wall -Wextra -Werror`, Clang `-Wall -Wextra -Werror`, and Android NDK Clang; zero new third-party libraries; OS headers strictly quarantined to `src/platform/src/<os>/`, `src/vulkan_backend/src/wsi/`, `src/remote/src/os/`, `src/tools/*/process_*.cpp`, and executable-private host files.
- **Boundary Hygiene:** Every existing include-scanning boundary test (`cli`, `authoring`, `remote`, `editor`, `gameplay_sdk`, `asset_system`, `csharp` zero-NuGet, `mcp` package allow-list) must continue passing unchanged on both Windows and Linux.

## Proposed Design

1. **Governance & ADR Foundation:** Accept [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md), amend [AGENTS.md](../../AGENTS.md), [docs/project-blueprint.md](../project-blueprint.md), and [docs/process/ci-strategy.md](../process/ci-strategy.md), and add `docs/process/linux-wsl-setup.md`.
2. **Core Platform & Vulkan Headless Plumbing:** Introduce `PlatformKind::Linux` + `linux_headless_platform.cpp` and `DeviceCreateParams::enablePresentation` (omitting `VK_KHR_surface` / platform WSI / `VK_KHR_swapchain` when `false`), keeping existing Windows/Android presentation behavior unchanged.
3. **Headless `RuntimeApplication` + C ABI v1.26:** Reuse `rhi::OffscreenTarget` directly inside `RuntimeApplication` when `BootstrapConfig::headless == true`, feeding the identical `Renderer::drawFrame()` + RenderGraph + `captureImage()` paths, exposed via `atlantis_runtime --headless` and additive `AtlantisRenderOptions` flags in C ABI v1.26.
4. **POSIX Host Layer & CMake Enablement:** Add private POSIX subprocess/file-pin/SHA-256/loader implementations (`process_launch_posix.cpp`, `process_posix.cpp`, `sha256_internal.h`, POSIX `project_assets_scan.h`, `/proc/self/exe`, `dladdr`, `dlopen`), switch desktop host gates to `ATLANTIS_HOST_DESKTOP`, and add `atlantis_linux_sdk_dist` (`cmake/stage_linux_sdk.cmake`).
5. **Managed `.NET 10` & AI Ecosystem Integration:** Wire C ABI v1.26 headless options in `Atlantis.Engine`, verify `Atlantis.Gameplay`, `Atlantis.Mcp` live stdio integration, `atlantis_project`, and standalone `RuinsAdventure` / `TimedRacing` replays on Linux.

## Architectural Impact

**Yes — governance, platform policy, Vulkan Backend device creation, Runtime headless lifecycle, and C ABI v1.26.** Recorded in [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md):
- Amends `AGENTS.md` / ADR 0243 D1 to admit Linux (`linux-x64`, Headless & AI Ecosystem) as a supported secondary platform.
- Adds `PlatformKind::Linux` and a zero-display headless platform implementation (amending ADR-0005 / ADR-0011).
- Adds `DeviceCreateParams::enablePresentation` for WSI-free Vulkan device creation (extending ADR-0014).
- Adds `BootstrapConfig::headless` + `OffscreenTarget`-backed `RuntimeApplication::runFrame()` and additive C ABI v1.26 `AtlantisRenderOptions` headless fields (extending ADR-0046 / ADR-0246).
- Zero changes to RHI core interfaces, RenderGraph, Renderer public APIs, `atlantis.remote/1` wire protocol, or NuGet allow-lists.

## Alternatives Considered

See [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md#alternatives-considered): deferring until X11/Wayland + Avalonia Editor are ready, using `VK_EXT_headless_surface` instead of omitting WSI extensions, shipping CPU-only Linux without Vulkan rendering, and adding OpenSSL/GLFW third-party dependencies.

## Testing & Verification Plan

1. **Linux Tier 1 — CPU / Boundary / Shader / Managed Tests (Ubuntu 24.04 / WSL2):**
   - Full CMake Release & Debug builds (`-Wall -Wextra -Werror`, zero warnings) with `ATLANTIS_BUILD_TESTS=ON`, `ATLANTIS_BUILD_EXAMPLES=ON`, `ATLANTIS_REQUIRE_CSHARP=ON`, `ATLANTIS_BUILD_MCP=ON`.
   - `ctest --output-on-failure -LE gpu` passes 100% (Core, AssetSystem, World, Connection, Authoring, Remote, CLI, Editor, GameplaySDK, Platform including `PlatformKind::Linux`, RHI, VulkanBackend non-GPU, RenderGraph, Renderer, ShaderSystem manifest audit, all Tools tests including POSIX subprocess & SHA-256 NIST vectors, C# SDK/conformance/UI/Anim/VFX/Engine/ComponentsCli, and MCP GPU-free + policy tests).
2. **Linux Tier 2 — Headless Vulkan & Fatal VVL (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`, `DISPLAY` unset):**
   - `atlantis_vulkan_backend_gpu_tests` (including headless `enablePresentation = false` device creation, Forward + Deferred + Compute + Water/GI tests) pass with `VVL = 0`.
   - `atlantis_runtime_gpu_tests` & `atlantis_runtime_capi` tests pass headless with `VVL = 0`.
   - `atlantis_runtime --headless --listen` + `atlantis` CLI (`world`, `scene`, `asset`, `runtime step --capture`) writes a valid non-empty PNG with `VVL = 0`.
   - `atlantis_runtime --headless --vfx-preview ... --vfx-capture-dir ...` produces deterministic PNGs with `VVL = 0`.
   - `Atlantis.Mcp.Tests --integration` against Linux `atlantis_runtime --headless --listen` passes with `VVL = 0`.
   - `atlantis_image_regression_gpu_tests`: verify `VVL = 0` and deterministic self-replay parity under Mesa `lavapipe` without modifying committed Windows hardware goldens or tolerances ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D6).
3. **Linux Tier 3 — Relocated SDK & C# Playtest Loop:**
   - Build `atlantis_linux_sdk_dist`, relocate it to an isolated path, run `atlantis_doctor --sdk <relocated>` (all checks pass including `runtime_capi` ABI `1.26.0` and Vulkan validation layer).
   - Run `atlantis_project create/build/test/publish` on blank template, `RuinsAdventure`, and `TimedRacing`, confirming deterministic replay pass, `--trace-json` + `--profile-json` output, and zero-SDK published `linux-x64` execution (`VVL = 0`).
4. **Windows & Android Regression Checks:**
   - Windows Release + Debug Fatal-VVL (`ATLANTIS_VVL_FATAL=1`): `ctest`, `atlantis_runtime --headless` smoke + windowed smoke, `atlantis_editor_app` smoke, and `atlantis_windows_sdk_dist` build clean.
   - Android `arm64-v8a`: `atlantis_runtime_host` + `atlantis_runtime_capi` build clean (`0` errors).
   - Windows `runFrame()` diff guard and Bistro performance applicability check (`atlantis_runtime --gate --applies`).

## Risks & Open Questions

- **Mesa `lavapipe` Vulkan feature/limit differences vs. discrete GPUs:** Some high-end Deferred/GI/Compute shaders (e.g., `shaderInt64`, subgroup sizes, descriptor limits, or FP16 storage) may expose driver-specific validation or capability nuances on `lavapipe`. *Mitigation:* Audit during Milestone 3/4 on real Ubuntu 24.04 `lavapipe` under `ATLANTIS_VVL_FATAL=1`; fix genuine Vulkan spec bugs without weakening shaders or Windows quality, and record any driver-limit findings explicitly in the implementing PR.
- **GCC / Clang strictness (`-Wall -Wextra -Werror`) on previously Windows-only TUs:** `src/runtime/main.cpp`, `cli.cpp`, `asset_rebuild_host.cpp`, `project_cli.cpp`, and tests have never been compiled by GCC/Clang. *Mitigation:* Budget Milestone 4 explicitly for clean warning fixes across host targets without silencing warnings globally.
- **WSL2 filesystem I/O performance (`/mnt/d/...` vs Linux ext4):** Building directly on Windows-mounted `/mnt/d/Atlantis` over 9P is slow and can alter file-permission/symlink semantics (`project_assets_scan.h` tests). *Mitigation:* Document building in a native Linux filesystem path (e.g., `~/work/Atlantis` or out-of-tree build directory in `~/build/atlantis`) in `docs/process/linux-wsl-setup.md`.
- **`.NET 10.0.1xx` SDK availability on Ubuntu 24.04:** `global.json` pins `10.0.111` (`rollForward: latestPatch`). *Mitigation:* Document official Microsoft `.NET 10` apt / `dotnet-install.sh` installation matching `global.json` in `docs/process/linux-wsl-setup.md`.

## Out of Scope / Future Work

- **Stage 2 (Linux Desktop Windowing):** X11/XCB or Wayland backend in `src/platform/src/linux/`, private Vulkan WSI surface creation (`VK_KHR_xcb_surface`/`VK_KHR_wayland_surface`), desktop input events, and optional PipeWire/ALSA audio.
- **Stage 3 (Linux Editor App):** Cross-platform Avalonia viewport embedding (X11/Wayland/shared-texture strategy) enabling `ATLANTIS_BUILD_EDITOR_APP=ON` on Linux.
- **Linux CI Pipeline & Container Image:** Dedicated CI Spec defining GitHub Actions / Docker Ubuntu 24.04 headless build & test jobs.
- **Python AI Simulation / Eval SDK:** Thin Python bindings over `atlantis.remote/1` and/or `libatlantis_runtime_capi.so` for RL/world-model pipelines (Phase 02/03).
