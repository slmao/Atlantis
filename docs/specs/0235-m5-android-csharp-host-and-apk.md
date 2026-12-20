# Spec 0235: Android C# Host, Touch Input, Lifecycle, AAudio & APK Publishing (M5-6)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0235](../plans/0235-m5-android-csharp-host-and-apk.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0077](../adr/0077-android-native-entry-point-and-process-model.md), [ADR 0078](../adr/0078-android-ndk-build-and-packaging-integration.md), [ADR 0079](../adr/0079-android-native-window-reference-management.md), [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M5-6 (Android C# Host & APK)** so the exact same pure-managed `GameLogic` assembly (`BlankProject`, `RuinsAdventure`, or any standalone SDK project) builds and packages into an installable `arm64-v8a` Android APK under **Option A** ([ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)):

1. **Android External-Host Platform Mode & C ABI v1.8 (`R1`):** Enable `libatlantis_runtime_capi.so` (`arm64-v8a`, NDK r29+, API 29+) alongside the untouched `atlantis_runtime_android` (`NativeActivity`) target; add a host-testable Android external event queue + `TouchChanged` `PlatformEvent` + safe `ANativeWindow` surface attach/detach synchronization + additive C ABI v1.8 (`1.8.0`) touch and pause/resume lifecycle hooks.
2. **Android Built-In AAudio PCM Backend & Pause/Resume (`R2`):** Add an NDK API 29 AAudio stereo software-mixed PCM backend (zero third-party dependencies, graceful silent fallback) to `AudioHost`, plus `AudioHost::setPaused(bool)` wired to `ApplicationPause`/`ApplicationResume`.
3. **Cross-Platform Touch Input, Virtual Controls, Pause/Resume & `Atlantis.Android` (`R3`):** Extend `Atlantis.Engine` with `TouchPoint` / `IInputState.Touches` (`0 B/tick` steady state), declarative normalized screen-space virtual touch bindings on `InputActionMap` (`BindTouchAction`, `BindTouchStick2D`), additive `IGameModule`/`IGameSystem` `OnPause`/`OnResume` hooks, `GameHost` background suspension/clock-reset, and a thin zero-NuGet `net10.0-android` host library (`src/csharp/Atlantis.Android/`).
4. **SDK Android Staging, `atlantis_doctor --android` & `atlantis_project publish --target android` (`R4`):** Optionally stage `android/arm64-v8a/libatlantis_runtime_capi.so` + `sdk/android/` in the SDK distribution (`sdk_manifest.json` optional `android` block), add `atlantis_doctor --android` prerequisite checks, and extend `atlantis_project publish --target windows|android` to output atomic `arm64-v8a` APKs.

## Problem & Goals

- Today `atlantis_runtime_capi` builds on Windows only (`if(WIN32)`), `AndroidPlatform` assumes `android_native_app_glue` (`NativeActivity`) exclusively, `PlatformEvent` / C ABI / `Atlantis.Engine` lack multi-touch and pause/resume suspension semantics, `AudioHost` has no Android hardware backend, and `atlantis_project publish` targets Windows only.
- **Goals:** Run unmodified pure-managed `GameLogic.dll` on Android (`arm64-v8a`, API 29+, Vulkan Forward) via `.NET for Android` (`net10.0-android`) + `libatlantis_runtime_capi.so` with multi-touch, virtual controls, clean pause/resume & surface recreation, AAudio playback, and one-command `atlantis_project publish --target android`, while preserving 100% Windows compatibility and zero third-party NuGet dependencies.

## Non-Goals

- No iOS host or Metal/MoltenVK work (reserved for a future phase).
- No Windows Deferred renderer port to Android (Android continues using the existing Vulkan Forward path; zero shader, RHI, RenderGraph, or Renderer rendering changes).
- No `armeabi-v7a` / `x86_64` ABIs, Google Play AAB/keystore release signing, or Android CI job ([ADR 0078](../adr/0078-android-ndk-build-and-packaging-integration.md)).
- No mandatory Android toolchain requirement for Windows-only developers (`atlantis_doctor` without `--android`, Windows builds, and `publish --target windows` stay 100% unchanged).

## Requirements

- **R1 — Platform Touch Events, Android External-Host Queue & C ABI v1.8 (`1.8.0`):**
  - Add `TouchPhase` (`Began`, `Moved`, `Stationary`, `Ended`, `Cancelled`) and `TouchChanged { int32_t touchId; TouchPhase phase; float x; float y; float pressure; }` to `PlatformEvent` (`platform_event.h`).
  - Add NDK-header-free `src/platform/src/android/android_external_host.h/.cpp` providing a thread-safe FIFO `PlatformEvent` queue and `SurfaceDestroyed` acknowledgment barrier, unconditionally compiled for Windows unit testing. Update `android_platform.cpp` so `enableAndroidExternalHost()` drains the external queue while keeping `setAndroidApp(android_app*)` (`atlantis_runtime_android`) unchanged.
  - Enable `src/runtime/capi/` on `WIN32` and `ANDROID` (`__attribute__((visibility("default")))` on non-Windows). Bump C ABI additively to **v1.8 (`1.8.0`)**:
    - Structs: `AtlantisTouchPoint`, `AtlantisTouchSnapshot` (`kMaxTouches = 10`).
    - Enums: `AtlantisTouchPhase`, `AtlantisLifecycleFlags` (`PAUSED = 1<<0`, `SURFACE_READY = 1<<1`), `AtlantisLifecycleEventKind` (`PAUSE`, `RESUME`, `FOCUS_LOST`, `FOCUS_GAINED`, `QUIT`).
    - Functions: `atlantis_rt_poll_touches`, `atlantis_rt_inject_touch`, `atlantis_rt_get_lifecycle_state`, `atlantis_rt_notify_lifecycle`, `atlantis_rt_android_attach_surface` (acquires `ANativeWindow*` via `ANativeWindow_fromSurface`), `atlantis_rt_android_surface_changed`, and `atlantis_rt_android_detach_surface` (pushes `SurfaceDestroyed`, waits for `RuntimeApplication` `waitIdle()` + `presentation_.reset()` ack, then calls `ANativeWindow_release`; all three Android surface functions return `ATLANTIS_RESULT_REFUSED` on Windows).
- **R2 — Android AAudio Backend & Pause/Resume Audio Control:**
  - Add `AudioHost::setPaused(bool paused)` and wire `RuntimeApplication` to pause audio on `ApplicationPause` and resume on `ApplicationResume`.
  - Under `#ifdef __ANDROID__`, link NDK built-in `aaudio` and drive a stereo `AAUDIO_FORMAT_PCM_FLOAT` software-mixed stream (SFX voices + looping BGM + master/sfx/bgm bus gains + pause/resume) with pure-C++ mixer math unit-tested on Windows and graceful silent fallback when hardware audio is unavailable.
- **R3 — `Atlantis.Engine` Touch/Lifecycle APIs & `Atlantis.Android` Thin Host:**
  - Add `TouchPhase`, `TouchPoint`, `IInputState.TouchCount` / `IInputState.Touches` (pre-allocated 10-slot scratch buffer, `0 B/tick` steady state), and `InputActionMap.BindTouchAction` / `BindTouchStick2D` (normalized `[0..1]` screen regions, additive JSON v1 fields) plus backward-compatible touch entries in `InputReplay`.
  - Add default no-op `OnPause(IGameContext)` / `OnResume(IGameContext)` on `IGameModule` and `IGameSystem` (forwarded by `SystemScheduler` / `SystemGameModule`).
  - Update `GameHost` to observe `atlantis_rt_get_lifecycle_state`: on `Paused`, invoke `OnPause` and suspend `OnFixedTick`/`OnUpdate` while pumping `runFrame()` at ~60 Hz yield; on `Resumed`, reset delta clock + fixed-step accumulator (preventing catch-up spikes) and invoke `OnResume`; while `!SurfaceReady`, pump `runFrame()` without stepping past surface teardown.
  - Add `src/csharp/Atlantis.Android/` (`net10.0-android`, zero `<PackageReference>`, zero P/Invoke/`unsafe`, calling quarantined bridge entrypoints in `Atlantis.Engine`) providing `AtlantisGameActivity` (`Activity` + `ISurfaceHolderCallback` + APK asset extraction to `FilesDir` + `SaveDirectory` + dedicated game thread + touch/lifecycle forwarding).
  - Add additive default virtual touch stick/action bindings to `templates/blank_csharp/src/GameLogic/GameModule.cs`.
- **R4 — SDK Staging, `atlantis_doctor --android` & `atlantis_project publish --target android`:**
  - Extend `sdk_manifest.json` (optional additive `"android"` section: `runtimeCapiArm64`, optional `validationLayerArm64`, `hostProject`) and `cmake/stage_windows_sdk.cmake` to stage Android prebuilts when `-DATLANTIS_ANDROID_CAPI_SO=...` is provided.
  - Add optional `--android` flag to `atlantis_doctor` checking Android SDK, NDK `29.0.14206865`, `.NET android` workload, and staged `android/arm64-v8a/libatlantis_runtime_capi.so`.
  - Extend `atlantis_project publish` with `--target windows|android` (default `windows`): cooks assets + validates component sidecars, generates an isolated ephemeral `net10.0-android` app project referencing the project's unmodified `GameLogic.csproj` + `Atlantis.Engine` + `Atlantis.Android`, bundles `cooked/`, `android`-group `shaders/`, `assets/`, `gameplay/scenes/`, `package_manifest.json`, and `jniLibs/arm64-v8a/libatlantis_runtime_capi.so`, invokes `dotnet publish -f net10.0-android -r android-arm64`, and atomically writes `<out>/<Name>-android-arm64.apk`.
  - Document Android APK publishing in `docs/sdk-quickstart.md`.

## Design

```mermaid
flowchart LR
    ACT["AtlantisGameActivity (net10.0-android, UI Thread)"]
    ACT -->|"Surface / Touch / Pause / Resume"| BRIDGE["Atlantis.Engine Native Bridge (C ABI v1.8)"]
    GTHREAD["Game Thread (GameHost.Run + unmodified GameLogic.dll)"]
    GTHREAD -->|"P/Invoke (0 B/tick)"| CAPI["libatlantis_runtime_capi.so (arm64-v8a)"]
    BRIDGE --> CAPI
    CAPI --> QUEUE["Android External Host Event Queue"]
    QUEUE --> PLAT["Atlantis::Platform (Android) -> RuntimeApplication (Vulkan Forward + AAudio)"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md) (amending [ADR 0077](../adr/0077-android-native-entry-point-and-process-model.md) with external-host `Activity` mode alongside `android_native_app_glue`, extending [ADR 0012](../adr/0012-application-lifecycle-and-event-model.md) / [ADR 0109](../adr/0109-platform-input-events.md) with `TouchChanged`, extending [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md) with C ABI v1.8 and Android `libatlantis_runtime_capi.so`, adding NDK AAudio to `AudioHost`, and extending [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md) with `publish --target android`).

## Alternatives Considered

- **Embed Mono/CoreCLR inside existing `NativeActivity` (`atlantis_runtime_android`) via C embedding API (Option B):** Rejected — violates [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2, requires maintaining custom Mono C runtime embedding and APK bundling glue, and loses first-class `.NET for Android` diagnostics/packaging.
- **Map Android touches onto desktop single-pointer mouse events only:** Rejected — prevents multi-touch (simultaneous virtual stick + jump/action button), which is mandatory for action games like `RuinsAdventure`.

## Verification Plan

1. **Windows C++ Unit & C ABI Tests:** `atlantis_platform_tests` (Android external-host FIFO, touch, surface-destroy ack), `atlantis_runtime_hud_audio_tests` (AAudio stereo PCM mixer & `setPaused`), `atlantis_runtime_capi_tests` + `capi_header_c11_test` (C ABI v1.8 layout/touch/lifecycle), `atlantis_project_model_tests`, and `atlantis_project_cli_tests` pass 100%.
2. **Windows C# Full Suite (`ctest -L csharp`):** All **60/60** suites pass 100% (`VVL_HITS=0`, `csharp: rules` PASS), including new `touch-lifecycle-headless` and `live-touch-lifecycle` suites.
3. **Real Android `arm64-v8a` Cross-Compile & APK Build:** With local Android SDK / NDK `29.0.14206865` and `.NET android` workload provisioned before implementation, cross-compile `libatlantis_runtime_capi.so`, stage into Release Windows SDK, verify `atlantis_doctor --android --json`, and run `atlantis_project publish --target android` on both a freshly `create`d `blank_csharp` project and `examples/csharp/RuinsAdventure` — verifying valid signed `arm64-v8a` APKs containing `libatlantis_runtime_capi.so`, `cooked/asset_catalog.txt`, `shaders/shader_manifest.json`, and unmodified `GameLogic.dll` (plus `adb` device/emulator install, launch & VVL check if a device/emulator is attached).
4. **Performance Gate:** Because `src/runtime/` is touched (lifecycle pause -> audio pause & C ABI v1.8; zero rendering/shader changes), run `atlantis_runtime --gate --applies` and `atlantis_runtime --gate --json`, reporting exact gate status (including any pre-existing host driver version mismatch for human disposition).
