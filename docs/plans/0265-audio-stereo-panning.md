# Plan 0265 — Audio Stereo Panning (`AudioHost`, C ABI v1.12, and `IAudioView`)

- **Spec:** [Spec 0265](../specs/0265-audio-stereo-panning.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** slmao, 2026-12-21, joint approval of Spec 0265, Plan 0265, and ADR 0302 authorizing implementation through verification and PR (renumbered from draft 0262/0299 after PR #673-#676)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0265](../specs/0265-audio-stereo-panning.md) and [ADR 0302](../adr/0302-audio-stereo-panning-and-capi-v1-12.md) end-to-end: add deterministic `0 dB`-center cosine-taper stereo panning in `AudioHost` (Windows `XAudio2` + Android `AAudio` software stereo mixer), expose additive C ABI v1.12 `atlantis_rt_audio_play_sfx_panned`, and wire non-breaking `IAudioView.PlaySfx(clip, volume, pitch, pan)` in `Atlantis.Engine`.

## Milestones / Task Breakdown

1. **M1 — `AudioHost` & Software Stereo Mixer Panning (`Spec 0265 R1–R2`, `ADR 0302 D1–D2`):**
   - Declare `StereoPanGains`, `computeStereoPanGains(float pan)`, `SoftwareAudioVoice::pan = 0.0f`, and trailing `float pan = 0.0f` on `AudioHost::playSfx()` in `src/runtime/include/atlantis/runtime/audio_host.h`.
   - Implement `computeStereoPanGains()` and stereo pan scaling in `mixSoftwareVoicesStereo()` (`src/runtime/src/audio_host.cpp`).
   - Query `masterVoice->GetVoiceDetails(&details)` for `masterChannelCount` on Windows `initHardware()`, and apply stack-allocated `voice->SetOutputMatrix(...)` when `pan != 0.0f` on `playSfx()` (and pass `pan` into `SoftwareAudioVoice` on Android `AAudio`).
   - Add unit tests in `tests/runtime/hud_audio_tests.cpp`.

2. **M2 — Additive C ABI v1.12 (`Spec 0265 R3`, `ADR 0302 D3`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` (`11u → 12u`) and declare `atlantis_rt_audio_play_sfx_panned` in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`.
   - Implement `atlantis_rt_audio_play_sfx_panned` in `src/runtime/capi/src/runtime_capi.cpp` (validating handle, `clip_id`, and finite `volume`/`pitch`/`pan`), keeping `atlantis_rt_audio_play_sfx` frozen.
   - Add C ABI unit tests in `tests/runtime/capi/runtime_capi_tests.cpp`.

3. **M3 — Managed `Atlantis.Engine` `IAudioView` Panning (`Spec 0265 R4`, `ADR 0302 D4`):**
   - Add `atlantis_rt_audio_play_sfx_panned` P/Invoke in `src/csharp/Atlantis.Engine/Native/NativeMethods.cs` and `PlayAudioSfx(clip, volume, pitch, pan)` in `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`.
   - Add default interface overload `void PlaySfx(AudioClipId clip, float volume, float pitch, float pan)` on `IAudioView` and deterministic `HeadlessAudioView` implementation in `src/csharp/Atlantis.Engine/AudioTypes.cs`.
   - Implement `LiveAudioView.PlaySfx(clip, volume, pitch, pan)` in `src/csharp/Atlantis.Engine/GameHost.cs`.
   - Extend managed unit tests in `tests/csharp/Atlantis.Engine.Tests/Program.cs`.

4. **M4 — Verification, SDK Restage & `Tidefront` Spatial Bridge Panning (`Spec 0265 R5`):**
   - Build and run `atlantis_runtime_tests` (`hud_audio_tests`), `atlantis_runtime_capi_tests`, and `Atlantis.Engine.Tests`.
   - Restage `atlantis_windows_sdk_dist` (`build/dist/atlantis-sdk-win-x64`) and wire spatial stereo panning into `D:\Tidefront\GameModule.cs`, verifying `Tidefront 1K/10K` with `GC=(0,0,0)` and `VVL_HITS=0`.

## Files / Modules Touched (expected)

- **Atlantis Runtime (Audio Host & C ABI):**
  - `src/runtime/include/atlantis/runtime/audio_host.h`
  - `src/runtime/src/audio_host.cpp`
  - `src/runtime/include/atlantis/runtime/runtime_application.h`
  - `src/runtime/src/runtime_application.cpp`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `src/runtime/capi/src/runtime_capi.cpp`
- **Atlantis C# Engine (`Atlantis.Engine`):**
  - `src/csharp/Atlantis.Engine/AudioTypes.cs`
  - `src/csharp/Atlantis.Engine/GameHost.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- **Tests:**
  - `tests/runtime/hud_audio_tests.cpp`
  - `tests/runtime/capi/runtime_capi_tests.cpp`
  - `tests/tools/project_model/project_model_tests.cpp`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- **Docs (upon approval / PR):**
  - `docs/specs/0265-audio-stereo-panning.md`
  - `docs/plans/0265-audio-stereo-panning.md`
  - `docs/adr/0302-audio-stereo-panning-and-capi-v1-12.md`
  - `docs/specs/README.md`

## Sequencing & Dependencies

`M1` (`AudioHost` + mixer panning) unlocks `M2` (C ABI v1.12 export), which unlocks `M3` (`Atlantis.Engine` P/Invoke & `IAudioView`), followed by `M4` (C++/C# tests, SDK restage, and `Tidefront` integration).

## Verification Checklist

- [x] C++ unit tests (`Spec 0265 R1–R2`): `atlantis_runtime_tests.exe "[audio]"` passed (**3/3 test cases, 895 assertions** covering `computeStereoPanGains` symmetry/bounds/clamping/NaN, `mixSoftwareVoicesStereo` mono/stereo channel isolation & center bit-parity, and `AudioHost::playSfx` valid/NaN/Inf handling; verified on `1898750d`).
- [x] C ABI tests (`Spec 0265 R3`): CTest `#2660` (`runtime_capi: C11 header conformance and ABI validation errors`), `#2663` (`runtime_capi: live Vulkan runtime C ABI v1.3 HUD overlay and WAV audio playback`), and `#1971` (`project_model: atlantis_doctor ... runtime_capi ABI probe` at `1.12.0`) all passed under `ATLANTIS_VULKAN_VALIDATION_FATAL=1`.
- [x] Managed C# tests (`Spec 0265 R4`): CTest `#2030` (`csharp: engine hud-audio-headless`) and `#2046` (`csharp: engine live-hud-audio` after staging `atlantis_csharp_engine_tests_native`) passed under `ATLANTIS_VULKAN_VALIDATION_FATAL=1` (`HeadlessAudioView` panned/center events, `IAudioView` default-method compatibility, non-finite validation, and live panned SFX playback).
- [x] Vulkan Validation Layers & performance check (`Spec 0265 R5`): `atlantis_runtime --gate --applies` selected `src/runtime/**` (`applies: true`); conformant `build-prof` (`ATLANTIS_PROFILING=ON`, `ATLANTIS_PROFILING_TRACY=OFF`) `atlantis_runtime --gate --json` on `1898750d` returned `verdict: "incomparable"` (`exit_code: 5`, `protocol.conformant: true`: no committed baseline matches AMD Radeon RX 7900 XT driver `2.0.424 (0x008001a8)` / Vulkan API `1.4.367`). Restaged `atlantis_windows_sdk_dist` and verified `Tidefront 1K/10K` (`verify_v03_m1_polish.py` + `verify_v03_m2_tactics.py`) with spatial stereo SFX (`V01 = 77eb185d22d5ba6c`, `10K mainDraws = 20` peak `21`, `shadowDraws = 4`, `GC=(0,0,0)`, `VVL_HITS=0`).

## Rollback Plan

Revert the PR commit(s) as a single unit. Because `atlantis_rt_audio_play_sfx` and 3-arg `IAudioView.PlaySfx` are unchanged, existing callers require zero rollback migration; any downstream code calling 4-arg `PlaySfx(..., pan)` reverts to 3-arg `PlaySfx(...)`.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Deltas specific to this plan: Headless image regression and GPU golden regeneration are N/A (audio-only change with zero shader, RHI, or renderer modifications).
