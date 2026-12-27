# Plan 0327: Linux Headless Platform & AI Ecosystem Support (Stage 1)

- **Spec:** [Spec 0327](../specs/0327-linux-headless-platform-and-ai-ecosystem.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (2026-12-27), approving Spec 0327 and Plan 0327, accepting [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md), and authorizing implementation through verification and review-ready PR

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Stage 1 Linux (`linux-x64`) headless platform and AI ecosystem support per [Spec 0327](../specs/0327-linux-headless-platform-and-ai-ecosystem.md) and [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md): amend repository governance, add headless Linux Platform and WSI-free Vulkan device creation, add headless `OffscreenTarget` mode to `RuntimeApplication` / `atlantis_runtime` / `atlantis_runtime_capi` v1.26, port host tools and runtime utilities to POSIX with zero new dependencies, enable `.NET 10` SDK / `Atlantis.Mcp` / `atlantis_linux_sdk_dist`, and verify end-to-end on WSL2 Ubuntu 24.04 + Windows + Android.

## Milestones / Task Breakdown

1. **M1 — Governance Amendment & WSL2 Setup Guide (Spec R1, R9; ADR 0361 D1):**
   - Update [AGENTS.md](../../AGENTS.md), [docs/project-blueprint.md](../project-blueprint.md), [docs/process/ci-strategy.md](../process/ci-strategy.md), and [docs/specs/README.md](../specs/README.md) to admit Linux (`linux-x64`, Headless & AI Ecosystem) while keeping X11/Wayland desktop windowing, Linux Editor, iOS, and Web explicitly deferred.
   - Author `docs/process/linux-wsl-setup.md` with Windows 10/11 WSL2 Ubuntu 24.04 setup steps (toolchains, LunarG Vulkan SDK / `slangc` / `spirv-val` / VVL, Mesa `lavapipe`, `.NET 10.0.1xx`, ext4 workspace guidance).

2. **M2 — `PlatformKind::Linux` & Headless Linux Platform (Spec R2; ADR 0361 D2):**
   - Add `PlatformKind::Linux` to `src/platform/include/atlantis/platform/platform_kind.h` and update any exhaustive `PlatformKind` switches/tests.
   - Add `src/platform/src/linux/linux_headless_platform.cpp` (zero X11/Wayland dependencies) and wire it in `src/platform/CMakeLists.txt` for Linux (`UNIX AND NOT ANDROID AND NOT APPLE`).
   - Add headless Linux lifecycle and parent-window refusal tests in `tests/platform/`.

3. **M3 — WSI-Free Vulkan Device Creation (Spec R3; ADR 0361 D3):**
   - Add `bool enablePresentation = true;` to `DeviceCreateParams` in `src/vulkan_backend/include/atlantis/vulkan_backend/vulkan_backend.h`.
   - Update `src/vulkan_backend/src/vulkan_instance.cpp`, `vulkan_device.cpp`, `vulkan_presentation.cpp`, and `src/vulkan_backend/CMakeLists.txt` so `enablePresentation == false` omits `VK_KHR_surface`, platform surface extensions, and `VK_KHR_swapchain`, selects a graphics+compute + Dynamic Rendering physical device (hardware GPU or Mesa `lavapipe`), and fails cleanly on `createPresentation()` or Linux `enablePresentation == true`.
   - Update headless-only fixtures (`examples/headless_rendering_demo/`, `tests/image_regression/fixture/`, and headless GPU tests in `tests/vulkan_backend/`) to pass `enablePresentation = false`.
   - Add Catch2 GPU-free and GPU tests in `tests/vulkan_backend/` covering `enablePresentation = false` and `createPresentation()` refusal.

4. **M4 — Headless `RuntimeApplication`, `atlantis_runtime`, C ABI v1.26 & POSIX Utilities (Spec R4, R5; ADR 0361 D4, D5):**
   - Add `headless` and `headlessColorFormat` to `BootstrapConfig` (`bootstrap_config.h`); wire headless `OffscreenTarget` ownership, `runFrame()` headless branch, and `captureImage()` offscreen acceptance in `runtime_application.{h,cpp}` and `frame_capture.cpp` (keeping Windows windowed path unchanged; enumerate `runFrame()` lines in PR).
   - Add `--headless` flag (and default-on Linux behavior, refusing `--editor`/`--parent-window`) in `src/runtime/cli.{h,cpp}` and `src/runtime/main.cpp`; add Linux `/proc/self/exe` sibling SDK detection.
   - Bump `atlantis_runtime_capi` to `1.26.0` (`atlantis_runtime_capi.h`, `runtime_capi.cpp`): additive `AtlantisRenderOptions` trailing headless fields (`flags`, `headless_width`, `headless_height`), Linux headless default, and `dladdr()` sibling SDK lookup.
   - Add private standard-C++ FIPS 180-4 SHA-256 helper (`src/runtime/sha256_internal.h`), replace Win32 `BCrypt`/`CoCreateGuid` in `asset_rebuild_host.cpp` and `scene_recovery_store.cpp` (using `guid_mint.h`), add POSIX `lstat`/`open(O_NOFOLLOW)`/`fstat` pinning in `project_assets_scan.h`, and guard Linux `--gate` with an explicit unsupported message.
   - Add NIST SHA-256 vector tests, CLI `--headless` tests, and headless C ABI tests in `tests/runtime/`.

5. **M5 — POSIX Tools, CMake Desktop Matrix & Linux SDK Distribution (Spec R5, R6, R7; ADR 0361 D5):**
   - Add `ATLANTIS_HOST_DESKTOP` (`WIN32 OR (UNIX AND NOT ANDROID AND NOT APPLE)`) and lowercase `$ENV{VULKAN_SDK}/bin` hints in top-level `CMakeLists.txt`; enable `ATLANTIS_DEFERRED_FRAME` on Linux in `src/runtime/CMakeLists.txt`; gate `ATLANTIS_BUILD_EDITOR_APP` to Windows only with a Linux status message.
   - Add `src/tools/shader_compiler/process_launch_posix.cpp` and `src/tools/project_cli/src/process_posix.cpp` and wire platform selection in their `CMakeLists.txt` files.
   - Port `src/tools/project_model/doctor_main.cpp` (`/proc/self/exe`, `std::getenv`, `dlopen("libvulkan.so.1")` and `libatlantis_runtime_capi.so` ABI `>= 1.26.0`) and `src/tools/project_cli/src/project_cli.cpp` (`linux-x64` RID, executable suffix, `build`/`run`/`test`/`publish`).
   - Add `atlantis_linux_sdk_dist` target in `cmake/AtlantisDistribution.cmake` + `cmake/stage_linux_sdk.cmake` producing `dist/atlantis-sdk-linux-x64/` with `sdk_manifest.json` (`platform: "linux-x64"`).
   - Enable Linux desktop targets/tests across `src/cli/CMakeLists.txt`, `src/runtime/CMakeLists.txt`, `src/runtime/capi/CMakeLists.txt`, `src/tools/*/CMakeLists.txt`, and `tests/*/CMakeLists.txt`, fixing any GCC/Clang `-Wall -Wextra -Werror` findings cleanly.

6. **M6 — Managed `.NET 10` SDK, `Atlantis.Mcp`, and Replay Parity (Spec R8; ADR 0361 D4, D5):**
   - Update `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`, `NativeMethods.cs`, `NativeRuntimeBridge.cs`, and `GameHostOptions` to marshal additive C ABI v1.26 headless `AtlantisRenderOptions` fields cleanly on Windows and Linux.
   - Update `tests/csharp/CMakeLists.txt` and `src/mcp/CMakeLists.txt` so `Atlantis.Mcp.Tests --integration` runs against Linux `atlantis_runtime --headless --listen` and all C# SDK/conformance/UI/Anim/VFX/Engine/ComponentsCli tests pass on Linux `.NET 10`.
   - Update `cmake/AtlantisDotnet.cmake` if any Linux path/env handling adjustment is needed (keeping `global.json` `10.0.1xx` and zero-NuGet / allow-list rules unchanged).

7. **M7 — Full Linux (WSL2 Ubuntu 24.04), Windows, and Android Verification (Spec Testing & Verification Plan; ADR 0361 D6):**
   - Execute Linux Tiers 1–3 on WSL2 Ubuntu 24.04 (Debug Fatal-VVL + Release, `DISPLAY` unset, Mesa `lavapipe`), relocated `atlantis_linux_sdk_dist` + `atlantis_doctor` + `RuinsAdventure` / `TimedRacing` replay & zero-SDK `publish`.
   - Execute full Windows Debug Fatal-VVL + Release + Editor smoke + `atlantis_windows_sdk_dist` + Bistro applicability check and Android `arm64-v8a` build verification.

## Files / Modules Touched (expected)

- **Governance & Docs:**
  - `AGENTS.md`
  - `docs/project-blueprint.md`
  - `docs/process/ci-strategy.md`
  - `docs/process/linux-wsl-setup.md` *(new)*
  - `docs/specs/README.md`, `docs/specs/0327-linux-headless-platform-and-ai-ecosystem.md`, `docs/plans/0327-linux-headless-platform-and-ai-ecosystem.md`, `docs/adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md`
- **Build & Packaging:**
  - `CMakeLists.txt`
  - `cmake/AtlantisDistribution.cmake`, `cmake/stage_linux_sdk.cmake` *(new)*, `cmake/AtlantisDotnet.cmake` (only if Linux path/env fix needed)
- **Platform:**
  - `src/platform/CMakeLists.txt`
  - `src/platform/include/atlantis/platform/platform_kind.h`
  - `src/platform/src/linux/linux_headless_platform.cpp` *(new)*
- **Vulkan Backend:**
  - `src/vulkan_backend/CMakeLists.txt`
  - `src/vulkan_backend/include/atlantis/vulkan_backend/vulkan_backend.h`
  - `src/vulkan_backend/src/vulkan_instance.cpp`
  - `src/vulkan_backend/src/vulkan_device.cpp`
  - `src/vulkan_backend/src/vulkan_presentation.cpp`
- **Runtime & C ABI:**
  - `src/runtime/CMakeLists.txt`, `src/runtime/capi/CMakeLists.txt`
  - `src/runtime/include/atlantis/runtime/bootstrap_config.h`, `src/runtime/include/atlantis/runtime/runtime_application.h`
  - `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp`, `src/runtime/src/bootstrap_config.cpp`
  - `src/runtime/cli.h`, `src/runtime/cli.cpp`, `src/runtime/main.cpp`
  - `src/runtime/sha256_internal.h` *(new)*, `src/runtime/asset_rebuild_host.cpp`, `src/runtime/scene_recovery_store.cpp`, `src/runtime/project_assets_scan.h`, `src/runtime/gate_run.cpp`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp`
- **CLI & Tools:**
  - `src/cli/CMakeLists.txt`
  - `src/tools/shader_compiler/CMakeLists.txt`, `src/tools/shader_compiler/process_launch.cpp`, `src/tools/shader_compiler/process_launch_posix.cpp` *(new)*
  - `src/tools/project_model/CMakeLists.txt`, `src/tools/project_model/doctor_main.cpp`
  - `src/tools/project_cli/CMakeLists.txt`, `src/tools/project_cli/src/project_cli.cpp`, `src/tools/project_cli/src/process_posix.cpp` *(new)*
- **Managed C# & MCP:**
  - `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`, `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`, `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`, `src/csharp/Atlantis.Engine/GameTypes.cs`
  - `src/mcp/CMakeLists.txt`
- **Examples & Tests:**
  - `examples/headless_rendering_demo/main.cpp`
  - `tests/platform/CMakeLists.txt`, `tests/platform/platform_tests.cpp`
  - `tests/vulkan_backend/CMakeLists.txt`, `tests/vulkan_backend/*gpu_tests.cpp` (setting `enablePresentation = false` on headless tests + new headless device tests)
  - `tests/image_regression/CMakeLists.txt`, `tests/image_regression/fixture/*` (setting `enablePresentation = false`)
  - `tests/runtime/CMakeLists.txt`, `tests/runtime/cli_tests.cpp`, `tests/runtime/bootstrap_config_tests.cpp`, `tests/runtime/asset_rebuild_host_tests.cpp`, `tests/runtime/capi/*`
  - `tests/tools/shader_compiler/CMakeLists.txt`, `tests/tools/project_model/CMakeLists.txt`, `tests/tools/project_cli/CMakeLists.txt`, `tests/csharp/CMakeLists.txt`, `tests/cli/CMakeLists.txt`

*(Any GCC/Clang `-Wall -Wextra -Werror` fix outside the files above will be explicitly reported as a small adjustment in the implementing PR per `AGENTS.md`.)*

## Sequencing & Dependencies

1. **M1 (Governance & Docs)** lands first (or in the joint reviewing PR) so Linux work proceeds under explicit amended governance.
2. **M2 (Platform)** and **M3 (Vulkan Headless)** must precede **M4 (Runtime Headless & C ABI v1.26)** because `RuntimeApplication` depends on `PlatformKind::Linux` and `DeviceCreateParams::enablePresentation = false`.
3. **M4** and **M5 (POSIX Tools & CMake)** must precede **M6 (C# & MCP)** because `Atlantis.Engine` consumes C ABI v1.26 and `Atlantis.Mcp` live tests launch the Linux `atlantis_runtime` binary.
4. **M7 (Cross-Platform Verification)** runs last after all targets build cleanly on Ubuntu 24.04 (WSL2), Windows, and Android.

## Verification Checklist

- [x] **R1 / R9 Governance & Docs:** Relative Markdown links resolve cleanly across `AGENTS.md`, `docs/project-blueprint.md`, `docs/process/ci-strategy.md`, `docs/process/linux-wsl-setup.md`, Spec/Plan 0327, ADR 0361, and `docs/specs/README.md` (0 broken Spec 0327 links; 1 pre-existing unrelated ADR 0303 link in `docs/specs/README.md`); `git diff --check` clean.
- [x] **R2 / R3 / R4 / R5 / R6 Linux Tier 1 (Unit, Boundary, Shader, Managed):** Ubuntu 24.04 (WSL2, GCC 13.3.0, Vulkan SDK 1.4.357.0, `.NET 10.0.113`) Debug (`1202/1202`) & Release builds completed with `0` warnings (`-Wall -Wextra -Werror`). `ctest --output-on-failure -LE gpu` passed 2,542/2,547 (99.8%); only 5 non-passing cases are 3 pre-existing `1b2c4363` baseline failures (`#43`, `#809`, `#2281`) and 2 Windows-Editor-only 1-ULP `libm` golden vectors (`#2264`, `#2270`, Windows goldens untouched).
- [x] **R3 / R4 / R8 Linux Tier 2 (Headless Vulkan + Fatal VVL, `DISPLAY` unset):** `ATLANTIS_VVL_FATAL=1` ran clean (`VVL = 0`) on Mesa `lavapipe 25.2.8` across `atlantis_vulkan_backend_gpu_tests` (25/25 WSI-free/headless/compute/deferred), `atlantis_runtime_gpu_tests` (`[headless]` + Deferred/Terrain/Anim/Light/Wind), `atlantis_runtime_capi` (12/12 v1.1–v1.26), `atlantis_runtime --headless --listen` + `atlantis` CLI PNG capture (`1280x720`, deterministic self-replay), `--vfx-preview --vfx-capture-dir`, C# Engine live tests (8/8 clean), `Atlantis.Mcp.Tests --integration` (45 checks + graceful `SIGTERM` exit 0 + `VVL = 0`; only pre-existing `107 vs 114` catalog count mismatch), and `atlantis_image_regression_gpu_tests` `*byte-identical*` (16/16 self-replay parity; Windows hardware goldens untouched).
- [x] **R7 / R8 Linux Tier 3 (Relocated SDK & Gameplay Replays):** `atlantis_linux_sdk_dist` staged `dist/atlantis-sdk-linux-x64/`, relocated to `/tmp/relocated-sdk`, passed `atlantis_doctor --json` (`ok: true`, `1.26.0`), passed `atlantis_project create/build/test/publish` on `LinuxBlank` (`--trace-json` + `--profile-json`), `RuinsAdventure` (`full_clear` 457 frames), and `TimedRacing` (`complete_lap` 473 frames), and passed zero-SDK `linux-x64` published execution (`LinuxBlank` & `RuinsAdventure`, `VVL = 0`) after deleting `/tmp/relocated-sdk`.
- [x] **Windows Regression & Diff Guard:** Windows Release + Debug Fatal-VVL (`ATLANTIS_VVL_FATAL=1`, MSVC 19.51, Vulkan 1.4.363 / AMD RX 7900 XT) built 0 warnings and passed `platform_tests`, `vulkan_backend` CPU/GPU, `asset_system` (683/683), `authoring` (57/57), `world` (159/160, pre-existing `43==42`), `connection`, `remote`, `render_graph`, `runtime` CPU/headless GPU, `runtime_capi` (10/10 live v1.2–v1.26), `image_regression` (`minimal_cube` hardware goldens + byte-identical 3/3), tools, C# conformance & live (4/4), `editor_app` policy/camera/smoke (4/4), Windows `--headless` CLI PNG capture (`1280x720`), and Release `atlantis_windows_sdk_dist` + `atlantis_doctor` (`ok: true`, `1.26.0`); `runFrame()` diff lines enumerated; `--gate --applies` checked (`applies: true`; conformant host gate verdict `"incomparable"` on current AMD driver, no baseline edited).
- [x] **Android Regression:** Android `arm64-v8a` (NDK `29.0.14206865`, Clang 21.0.0, `android-29`) built `libatlantis_runtime_host.a` + `libatlantis_runtime_capi.so` (`196/196`, `0` errors, `0` warnings).

## Rollback Plan

Revert the implementation PR commit(s). Because `DeviceCreateParams::enablePresentation` defaults to `true`, `BootstrapConfig::headless` defaults to `false`, `AtlantisRenderOptions` headless fields are strictly additive trailing fields, and all Linux platform/POSIX files are isolated behind Linux CMake branches, reverting cleanly restores the exact pre-Spec-0327 Windows + Android baseline.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Plan-specific deltas:
- Enumerate exact `RuntimeApplication::runFrame()` lines touched in the implementing PR (`AGENTS.md` `runFrame()` diff guard).
- Report exact Ubuntu 24.04 / WSL2 compiler, Vulkan SDK, Mesa `lavapipe` / GPU ICD, and `.NET 10` SDK versions alongside Windows and Android verification results in the implementing PR.
