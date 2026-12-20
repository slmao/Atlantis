# Plan 0235: Android C# Host, Touch Input, Lifecycle, AAudio & APK Publishing (M5-6)

- **Spec:** [Spec 0235](../specs/0235-m5-android-csharp-host-and-apk.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement **Spec 0235 (M5-6)** across four ordered milestones so unmodified pure-managed `GameLogic` projects run on Android (`arm64-v8a`, API 29+, Vulkan Forward + AAudio) and publish to installable APKs via `atlantis_project publish --target android`, while preserving 100% Windows compatibility and zero third-party NuGet dependencies.

## Prerequisites (Provisioned Before M4 APK Verification)

- Android SDK (`platforms;android-36`, `build-tools;36.0.0`, `platform-tools`), NDK `29.0.14206865` (`ANDROID_HOME` / `ANDROID_NDK_HOME`), and `.NET 10` Android workload (`dotnet workload install android`).

## Milestones

1. **M1 — Platform Touch Event & Android External-Host Event Queue (`R1`):**
   - Add `TouchPhase` and `TouchChanged` to `src/platform/include/atlantis/platform/platform_event.h`.
   - Implement NDK-header-free thread-safe FIFO external host queue & surface-destroy acknowledgment barrier in `src/platform/src/android/android_external_host.h/.cpp` (wired in `src/platform/CMakeLists.txt` and `src/platform/src/android/android_platform.cpp`; `android_native_app_glue` path untouched).
   - Add unit tests in `tests/platform/android_app_command_mapping_tests.cpp`.
2. **M2 — Runtime AAudio Backend, Pause/Resume & Cross-Platform C ABI v1.8 (`R1`/`R2`):**
   - Add `AudioHost::setPaused(bool)` and pure-C++ software stereo PCM mixer feeding NDK built-in AAudio (`#ifdef __ANDROID__`, graceful silent fallback) in `src/runtime/include/atlantis/runtime/audio_host.h` and `src/runtime/src/audio_host.cpp`; wire `ApplicationPause`/`ApplicationResume` in `src/runtime/src/runtime_application.cpp`.
   - Enable `src/runtime/capi/` on `WIN32` and `ANDROID` (`src/runtime/CMakeLists.txt`, `src/runtime/capi/CMakeLists.txt`), export symbols on non-Windows, wire `AndroidLogSink` + `enableAndroidExternalHost()` on Android, and implement additive C ABI v1.8 (`1.8.0`) touch/lifecycle/Android surface APIs in `atlantis_runtime_capi.h` and `runtime_capi.cpp`.
   - Extend `tests/runtime/hud_audio_tests.cpp`, `tests/runtime/capi/capi_header_c11_test.c`, and `tests/runtime/capi/runtime_capi_tests.cpp`.
3. **M3 — `Atlantis.Engine` Touch/Lifecycle APIs & `Atlantis.Android` Thin Host (`R3`):**
   - Add `src/csharp/Atlantis.Engine/TouchTypes.cs` and wire `IInputState.Touches`, `InputActionMap.BindTouchAction`/`BindTouchStick2D`, optional `InputReplay` touch events, `IGameModule`/`IGameSystem` `OnPause`/`OnResume`, C ABI v1.8 native bindings (`Native/`), and `GameHost` pause/resume + surface-wait loop.
   - Add `src/csharp/Atlantis.Android/Atlantis.Android.csproj` & `AtlantisGameActivity.cs` (`net10.0-android`, zero `<PackageReference>`, zero P/Invoke/`unsafe`) and additive default touch bindings in `templates/blank_csharp/src/GameLogic/GameModule.cs`.
   - Add `touch-lifecycle-headless` and `live-touch-lifecycle` C# CTests in `tests/csharp/Atlantis.Engine.Tests/Program.cs` & `tests/csharp/CMakeLists.txt`.
4. **M4 — SDK Android Staging, `atlantis_doctor --android`, `publish --target android` & End-to-End APK Verification (`R4`):**
   - Add optional `"android"` block in `sdk_manifest.json` (`cmake/stage_windows_sdk.cmake`, `cmake/AtlantisDistribution.cmake`, `sdk_manifest.h/.cpp`) and `atlantis_doctor --android` (`doctor_main.cpp`).
   - Add `--target windows|android` to `atlantis_project publish` (`project_cli.h/.cpp`) and tests in `tests/tools/project_model/project_model_tests.cpp` and `tests/tools/project_cli/project_cli_tests.cpp`.
   - Provision Android SDK / NDK `29.0.14206865` + `dotnet workload install android`, cross-compile `arm64-v8a` `libatlantis_runtime_capi.so`, stage Release SDK, verify `atlantis_doctor --android --json`, build real APKs for both freshly `create`d `blank_csharp` and `examples/csharp/RuinsAdventure` via `atlantis_project publish --target android`, run `atlantis_runtime --gate --json`, update `docs/sdk-quickstart.md`, and sync living docs.

## Files Touched (expected)

- `src/platform/include/atlantis/platform/platform_event.h`, `src/platform/CMakeLists.txt`, `src/platform/src/android/android_external_host.h` (new), `src/platform/src/android/android_external_host.cpp` (new), `src/platform/src/android/android_platform.cpp`
- `src/runtime/CMakeLists.txt`, `src/runtime/include/atlantis/runtime/audio_host.h`, `src/runtime/src/audio_host.cpp`, `src/runtime/src/runtime_application.cpp`, `src/runtime/capi/CMakeLists.txt`, `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp`
- `src/csharp/Atlantis.Engine/TouchTypes.cs` (new), `Interfaces.cs`, `SystemScheduler.cs`, `InputActionMap.cs`, `InputReplay.cs`, `GameHost.cs`, `Native/NativeTypes.cs`, `Native/NativeMethods.cs`, `Native/NativeRuntimeBridge.cs`
- `src/csharp/Atlantis.Android/Atlantis.Android.csproj` (new), `src/csharp/Atlantis.Android/AtlantisGameActivity.cs` (new)
- `cmake/stage_windows_sdk.cmake`, `cmake/AtlantisDistribution.cmake`
- `src/tools/project_model/include/atlantis/tools/project_model/sdk_manifest.h`, `src/tools/project_model/src/sdk_manifest.cpp`, `src/tools/project_model/doctor_main.cpp`
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h`, `src/tools/project_cli/src/project_cli.cpp`
- `templates/blank_csharp/src/GameLogic/GameModule.cs`
- `tests/platform/android_app_command_mapping_tests.cpp`, `tests/runtime/hud_audio_tests.cpp`, `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/tools/project_model/project_model_tests.cpp`, `tests/tools/project_cli/project_cli_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`
- `docs/sdk-quickstart.md`, `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md`

Zero changes to `src/world/`, `src/rhi/`, `src/render_graph/`, `src/renderer/`, `src/vulkan_backend/`, `src/remote/`, `src/editor_app/`, `shaders/`, `tests/performance/baselines/`, or `NuGet.config`.

## Verification Checklist

- [ ] Debug C++ tests pass 100%: `atlantis_platform_tests`, `atlantis_runtime_hud_audio_tests`, `atlantis_runtime_capi_tests`, `capi_header_c11_test`, `atlantis_project_model_tests`, `atlantis_project_cli_tests`.
- [ ] Debug `ctest -L csharp` passes 100% (60/60, including `csharp: rules`, `touch-lifecycle-headless`, `live-touch-lifecycle`, `VVL_HITS=0`, `0 B/tick` steady-state touch overhead).
- [ ] Real `arm64-v8a` `libatlantis_runtime_capi.so` cross-compiles cleanly with NDK `29.0.14206865`; staged Release SDK passes `atlantis_doctor --android --json`.
- [ ] `atlantis_project publish --target android` produces valid installable `arm64-v8a` APKs for both freshly `create`d `blank_csharp` and unmodified `examples/csharp/RuinsAdventure` (plus `adb` run & VVL check if device/emulator is available).
- [ ] Release `gameplay-bench --mode smoke` passes; `atlantis_runtime --gate --json` executed and outcome disclosed; `FORBIDDEN_TOUCHED=0`; `BROKEN_LINKS=0`.

## Rollback & Definition of Done

Revert the implementation PR commit; all platform, C ABI, Engine, and CLI additions are strictly additive and leave Windows hosting and `atlantis_runtime_android` unaffected. See [definition-of-done.md](../process/definition-of-done.md).
