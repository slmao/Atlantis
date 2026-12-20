# ADR 0276: Android Managed C# Host, Multi-Touch, Lifecycle Pause/Resume, AAudio, and APK Packaging

- **Status:** Proposed
- **Date:** 2026-12-20
- **Spec / Plan:** [Spec 0235](../specs/0235-m5-android-csharp-host-and-apk.md), [Plan 0235](../plans/0235-m5-android-csharp-host-and-apk.md)
- **Supersedes / Amends:** Amends [ADR 0077](0077-android-native-entry-point-and-process-model.md) (adds external-host `Activity` driver mode alongside `android_native_app_glue`), extends [ADR 0012](0012-application-lifecycle-and-event-model.md) & [ADR 0109](0109-platform-input-events.md) (`TouchChanged` `PlatformEvent`), extends [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md) (Android `libatlantis_runtime_capi.so` and C ABI v1.8), and extends [ADR 0247](0247-project-workflow-cli-boundary-and-package-layout.md) (`atlantis_project publish --target android` and optional SDK `android` block)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

[ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) selected **Option A** (managed `.NET` host P/Invoking a thin native C ABI library `atlantis_runtime_capi`) so games keep pure-managed `GameLogic.dll` portable across Windows, Android, and future iOS. Existing Android support ([ADR 0077](0077-android-native-entry-point-and-process-model.md)–[ADR 0080](0080-android-asset-delivery-and-composition-root-boundary.md)) uses `android.app.NativeActivity` (`atlantis_runtime_android`) with no C# runtime, no multi-touch events, no `GameHost` pause/resume suspension, no Android audio playback, and no `atlantis_project` APK publishing.

## Decision

1. **Dual-Mode Android Platform (`android_native_app_glue` + External-Host Queue):** Keep `atlantis_runtime_android` (`setAndroidApp(android_app*)`) untouched. Add a thread-safe, NDK-header-free external host event queue (`android_external_host.h/.cpp`) consumed by `android_platform.cpp` when `enableAndroidExternalHost()` is active. Under `.NET for Android`, `libatlantis_runtime_capi.so` acquires `ANativeWindow*` via `ANativeWindow_fromSurface`, pushes `SurfaceCreated`/`WindowResize`/`SurfaceDestroyed`/`ApplicationPause`/`ApplicationResume`/`TouchChanged`/`Quit`, and synchronizes `atlantis_rt_android_detach_surface()` against `RuntimeApplication`'s `waitIdle()` + `presentation_.reset()` before calling `ANativeWindow_release` (preserving [ADR 0079](0079-android-native-window-reference-management.md) zero use-after-free discipline).
2. **Additive Multi-Touch, Lifecycle C ABI v1.8 (`1.8.0`), and `Atlantis.Engine` Semantics:** Extend `PlatformEvent` with `TouchChanged` (`TouchPhase` + `touchId` + `(x, y)` + `pressure`) and C ABI additively to v1.8 (`atlantis_rt_poll_touches`, `atlantis_rt_inject_touch`, `atlantis_rt_get_lifecycle_state`, `atlantis_rt_notify_lifecycle`, plus Android surface hooks). Expose `IInputState.Touches` (`0 B/tick` 10-slot scratch), normalized screen-space virtual controls on `InputActionMap` (`BindTouchAction`, `BindTouchStick2D`), and default `OnPause`/`OnResume` hooks on `IGameModule`/`IGameSystem`. `GameHost` suspends fixed/update ticks and audio while paused and resets its frame clock + accumulator upon resume.
3. **NDK Built-In AAudio Backend (`AudioHost`):** Under `#ifdef __ANDROID__`, drive an `AAudio` stereo `PCM_FLOAT` software mixer (SFX + looping BGM + bus gains + `setPaused(bool)`) directly against Android API 29 `libaaudio.so` with zero third-party libraries and graceful silent fallback.
4. **Zero-NuGet `Atlantis.Android` Host & `atlantis_project publish --target android`:** Ship a thin `net10.0-android` host library (`src/csharp/Atlantis.Android/`, zero `<PackageReference>`, zero P/Invoke/`unsafe` — all P/Invokes stay quarantined in `Atlantis.Engine/Native/`) providing `AtlantisGameActivity` (APK asset extraction, `FilesDir/saves`, dedicated game thread). Extend `sdk_manifest.json` with an optional `"android"` section, add `atlantis_doctor --android`, and extend `atlantis_project publish --target android` to build and atomically output signed `arm64-v8a` APKs referencing unmodified `GameLogic.csproj`.

## Consequences

- **Positive:** Identical pure-managed `GameLogic` codebases (`BlankProject`, `RuinsAdventure`, user projects) ship to both Windows and Android `arm64-v8a` APKs via one CLI (`atlantis_project publish --target windows|android`), while Windows-only builds and `atlantis_runtime_android` require zero Android SDK tooling.
- **Trade-offs:** Publishing Android APKs requires the `.NET 10` `android` workload and Android SDK/NDK r29 on the packaging machine; Android CI remains out of scope per [ADR 0078](0078-android-ndk-build-and-packaging-integration.md).

## Alternatives Considered

- **Custom Mono/CoreCLR C embedding inside `NativeActivity`:** Rejected — violates [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) Option A and duplicates `.NET for Android` lifecycle/packaging infrastructure.
- **OpenSL ES or third-party audio libraries (Oboe/miniaudio):** Rejected — OpenSL ES is deprecated in NDK r29; NDK built-in AAudio (API 26+) meets Atlantis's API 29 floor with zero external dependencies.
