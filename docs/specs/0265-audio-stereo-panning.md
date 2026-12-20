# Spec 0265 — Audio Stereo Panning (`AudioHost`, C ABI v1.12, and `IAudioView`)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0265](../plans/0265-audio-stereo-panning.md)
- **Approval:** slmao, 2026-12-21, joint Spec 0265 + Plan 0265 + ADR 0302 approval authorizing implementation through verification and PR (renumbered from draft 0262/0299 after PR #673-#676)
- **Related ADR(s):** [ADR 0302](../adr/0302-audio-stereo-panning-and-capi-v1-12.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Add **stereo panning (`pan` in `[-1, +1]`)** for one-shot SFX playback across Atlantis's native `AudioHost` (Windows `XAudio2` output matrix + Android `AAudio` / pure-C++ `mixSoftwareVoicesStereo`), additive C ABI v1.12 (`atlantis_rt_audio_play_sfx_panned`), and managed `Atlantis.Engine` (`IAudioView.PlaySfx(clip, volume, pitch, pan)`), while preserving **100% bit-identical** center loudness (`(1.0, 1.0)` at `pan == 0.0f`), ABI freeze of existing `atlantis_rt_audio_play_sfx`, and zero-overhead source/binary compatibility for existing C++ and C# callers.

## Motivation / Problem Statement

Today, `AudioHost::playSfx(clipId, volume, pitch)` ([Spec 0213](0213-m3-hud-menus-and-windows-audio.md) / [ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), extended to Android `AAudio` by [Spec 0235](0235-m5-android-csharp-host-and-apk.md) / [ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md)) plays every sound effect dead-center regardless of where the event occurred on screen or in the world.

In multi-lane and spatial games such as `Tidefront` (three parallel harbor bridges — North, Mid, South — with simultaneous artillery salvos, shield breaks, captures, and tactical charges), players cannot distinguish off-center battlefield events by ear without left/right stereo cues. Exposing a lightweight, cross-platform stereo `pan` parameter (`-1.0` hard left, `0.0` center, `+1.0` hard right) unlocks immediate spatial feedback across both Windows (`XAudio2`) and Android (`AAudio`) with zero new runtime dependencies and without introducing a heavyweight 3D HRTF / listener / attenuation engine ahead of need.

## Goals

- Define one pure, deterministic `computeStereoPanGains(float pan)` helper (`0 dB`-center cosine-taper balance pan law) shared by Windows `XAudio2`, Android `AAudio`, and host unit tests so center (`pan == 0.0f`) yields exact `(1.0, 1.0)` parity with existing unpanned audio, hard left (`pan == -1.0f`) yields `(1.0, 0.0)`, and hard right (`pan == +1.0f`) yields `(0.0, 1.0)`.
- Extend `AudioHost::playSfx()` with trailing default `float pan = 0.0f` and apply the stereo pan gains on both Windows (`IXAudio2Voice::SetOutputMatrix` against the mastering voice channel count for 1-ch and 2-ch clips) and Android (`SoftwareAudioVoice::pan` inside `mixSoftwareVoicesStereo()`).
- Add additive C ABI v1.12 export `atlantis_rt_audio_play_sfx_panned(rt, clip_id, volume, pitch, pan)` while leaving existing `atlantis_rt_audio_play_sfx` frozen.
- Add non-breaking `IAudioView.PlaySfx(AudioClipId clip, float volume, float pitch, float pan)` (with default interface method delegating to 3-arg `PlaySfx`) implemented by `LiveAudioView` (native `atlantis_rt_audio_play_sfx_panned`) and `HeadlessAudioView` (deterministic event recording preserving exact existing `sfx:{path}` strings when `pan == 0`).
- Verify panning math, software stereo mixer channel output, XAudio2/silent fallback safety, C ABI v1.12 validation, `Atlantis.Engine.Tests`, and live `Tidefront` spatial bridge audio with `VVL_HITS=0` and `GC=(0,0,0)`.

## Non-Goals

- Full 3D spatial audio (HRTF, Doppler shift, distance rolloff curves, occlusion/reverb zones, or `AudioListener` world components — deferred to a future spatial-audio spec).
- Dynamic live pan updates on already-playing voices or BGM panning (this slice covers initial stereo pan on one-shot `PlaySfx`).
- Surround panning across rear/LFE channels (`5.1`/`7.1` endpoints route panned SFX cleanly to front-left / front-right channels `0` and `1` while keeping unpanned `pan == 0.0f` on XAudio2's default matrix).
- Changes to `.wav` decoding, `AudioBus` enums, `RuntimeAudioStatus`, or Linux support (Phase 1 excludes Linux).

## Requirements

### Functional

- **R1 — Pure Deterministic Stereo Pan Law (`computeStereoPanGains`):**
  - `atlantis::runtime::StereoPanGains { float left = 1.0f; float right = 1.0f; }` and `StereoPanGains computeStereoPanGains(float pan) noexcept` are declared in `atlantis/runtime/audio_host.h`.
  - Behavior:
    - Non-finite `pan` returns `{1.0f, 1.0f}` (caller validation in `playSfx` / C ABI separately rejects non-finite `pan`).
    - Clamp `p = std::clamp(pan, -1.0f, 1.0f)`.
    - If `p == 0.0f`: `{1.0f, 1.0f}` (exact `0 dB` center parity).
    - If `p < 0.0f`: `{1.0f, std::cos((-p) * (pi / 2))}` (smooth cosine attenuation of right channel; at `-1.0f`, exact `{1.0f, 0.0f}`).
    - If `p > 0.0f`: `{std::cos(p * (pi / 2)), 1.0f}` (smooth cosine attenuation of left channel; at `+1.0f`, exact `{0.0f, 1.0f}`).
  - Properties: `left(p) == right(-p)` (symmetric), monotonically non-increasing `right` / non-decreasing `left` as `p` moves from `-1` to `+1`, bounded in `[0.0f, 1.0f]` (never clips above unity gain).

- **R2 — `AudioHost` & Software Stereo Mixer Panning (Windows + Android):**
  - `SoftwareAudioVoice` gains trailing default `float pan = 0.0f;`.
  - `mixSoftwareVoicesStereo()` multiplies left/right voice samples by `gain * gains.left` and `gain * gains.right` where `gains = computeStereoPanGains(v.pan)`. When `v.pan == 0.0f`, output is bit-identical to existing behavior.
  - `AudioHost::playSfx(std::uint32_t clipId, float volume = 1.0f, float pitch = 1.0f, float pan = 0.0f)`:
    - Rejects non-finite `volume`, `pitch`, or `pan` (`return false`).
    - Clamps `pan` to `[-1.0f, 1.0f]`.
    - **Windows (`XAudio2`):** Queries mastering voice channel count (`masterChannelCount`, via `masterVoice->GetVoiceDetails(&details)` on `initHardware()`). When `clampedPan != 0.0f` and `masterChannelCount >= 2 && masterChannelCount <= 8` (and clip `channels` is `1` or `2`), constructs a zero-initialized stack output matrix `float matrix[16]{}` (`dstChannels * srcChannels`), populates front-left (`dst = 0`) and front-right (`dst = 1`) gains (`srcCh == 1`: `matrix[0] = gains.left`, `matrix[1] = gains.right`; `srcCh == 2`: `matrix[0] = gains.left`, `matrix[3] = gains.right`), and applies `voice->SetOutputMatrix(masterVoice, srcCh, dstCh, matrix)` before `Start(0)`. When `clampedPan == 0.0f`, leaves XAudio2's default matrix untouched.
    - **Android (`AAudio`):** Stores `clampedPan` in `SoftwareAudioVoice::pan`, consumed directly by `mixSoftwareVoicesStereo()` in `onAAudioData`.
    - **Silent fallback (headless / no hardware endpoint):** Continues validating arguments and tracking `softwareSfxCount` cleanly with zero error.

- **R3 — Additive C ABI v1.12 (`atlantis_runtime_capi`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `11u` to `12u` (`1.12.0`).
  - Keep existing `atlantis_rt_audio_play_sfx(rt, clip_id, volume, pitch)` unchanged (delegates to `playSfx(clip_id, volume, pitch, 0.0f)`).
  - Export `ATLANTIS_CAPI_API int32_t atlantis_rt_audio_play_sfx_panned(AtlantisRuntime* rt, uint32_t clip_id, float volume, float pitch, float pan)`:
    - Validates `rt != nullptr`, `clip_id != 0u`, and `std::isfinite(volume) && std::isfinite(pitch) && std::isfinite(pan)` (returns `ATLANTIS_RESULT_INVALID_ARGUMENT` otherwise).
    - Delegates to `rt->audioHost.playSfx(clip_id, volume, pitch, pan)`, returning `ATLANTIS_RESULT_NOT_FOUND` when clip ID is unknown or playback fails.

- **R4 — Managed C# `Atlantis.Engine` `IAudioView` Surface:**
  - `IAudioView` retains existing `void PlaySfx(AudioClipId clip, float volume = 1.0f, float pitch = 1.0f);` and adds a non-breaking default interface method:
    `void PlaySfx(AudioClipId clip, float volume, float pitch, float pan) => PlaySfx(clip, volume, pitch);`
  - `NativeMethods` adds `atlantis_rt_audio_play_sfx_panned(nint runtime, uint clipId, float volume, float pitch, float pan)`.
  - `NativeRuntimeBridge` adds `PlayAudioSfx(AudioClipId clip, float volume, float pitch, float pan)` (zero managed allocations; calls `atlantis_rt_audio_play_sfx_panned`).
  - `LiveAudioView` implements `PlaySfx(AudioClipId clip, float volume, float pitch, float pan)`.
  - `HeadlessAudioView` implements `PlaySfx(AudioClipId clip, float volume, float pitch, float pan)`: validates clip existence and finite `volume`/`pitch`/`pan`, clamps `pan` to `[-1, 1]`, records exact existing `"sfx:{path}"` when `clampedPan == 0.0f` and `"sfx:{path}:pan={clampedPan.ToString(\"F2\", CultureInfo.InvariantCulture)}"` when non-zero, and preserves zero-hardware deterministic replay compatibility.

- **R5 — Verification & Downstream Integration:**
  - Pure-C++ tests verify `computeStereoPanGains` symmetry/bounds/endpoints, `mixSoftwareVoicesStereo` hard-left / center / hard-right / mid-pan stereo isolation for both mono and stereo WAVs, and `AudioHost::playSfx(..., pan)` non-finite rejection + valid playback.
  - C ABI tests verify `ATLANTIS_CAPI_VERSION_MINOR == 12`, `atlantis_rt_audio_play_sfx_panned` null/invalid-arg/non-finite/unknown-clip errors, and valid panned playback.
  - Managed `Atlantis.Engine.Tests` verify `HeadlessAudioView` panned vs center event recording, non-finite pan validation, and `IAudioView` default-method compatibility.

### Non-functional

- **Performance:** Zero per-call heap allocations on both C++ (`float matrix[16]` on stack) and C# (`0 B` managed allocation per `PlaySfx` call; preserves `GC=(0,0,0)` on `Tidefront 10K`).
- **Portability (within the Vulkan-only Phase 1 constraint):** Works identically on Windows (`XAudio2_9.dll` `SetOutputMatrix`, no new DLL/SDK links) and Android (`AAudio` `mixSoftwareVoicesStereo`), plus silent fallback in headless CI; zero Linux additions.
- **Compatibility:** Strictly additive C ABI `1.12.0`; zero breaking changes to existing native or C# signatures, existing `HeadlessAudioView` event strings when `pan == 0`, or existing WAV loudness at `pan == 0`.

## Proposed Design

1. **`AudioHost` (`src/runtime/include/atlantis/runtime/audio_host.h`, `src/runtime/src/audio_host.cpp`):**
   - Add `StereoPanGains` + `computeStereoPanGains(float pan)` using `0 dB`-center cosine-taper balance pan law.
   - Add `float pan = 0.0f` to `SoftwareAudioVoice` and apply `computeStereoPanGains(v.pan)` in `mixSoftwareVoicesStereo()`.
   - Cache `std::uint32_t masterChannelCount = 2u` from `masterVoice->GetVoiceDetails(&details)` in `AudioHost::Impl::initHardware()` on Windows.
   - Extend `AudioHost::playSfx(clipId, volume, pitch, pan = 0.0f)` to validate finite `pan`, clamp to `[-1, 1]`, apply `voice->SetOutputMatrix(...)` on Windows when `pan != 0.0f`, and pass `pan` into `SoftwareAudioVoice` on Android.
2. **C ABI v1.12 (`src/runtime/capi/`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` (`11u → 12u`).
   - Add `atlantis_rt_audio_play_sfx_panned(rt, clip_id, volume, pitch, pan)` in `atlantis_runtime_capi.h` and `runtime_capi.cpp`.
3. **Managed `Atlantis.Engine` (`src/csharp/Atlantis.Engine/`):**
   - Add P/Invoke declaration in `Native/NativeMethods.cs`, bridge method in `Native/NativeRuntimeBridge.cs`, default interface overload on `IAudioView` + `HeadlessAudioView` override in `AudioTypes.cs`, and `LiveAudioView` override in `GameHost.cs`.

## Architectural Impact

Yes — this spec extends the native `AudioHost` playback contract, bumps the public C ABI minor version (`1.11.0 → 1.12.0`) with an additive export, and adds a default interface method on `Atlantis.Engine.IAudioView`.

- **ADR:** [ADR 0302 — Audio Stereo Panning and Additive C ABI v1.12](../adr/0302-audio-stereo-panning-and-capi-v1-12.md) (`Accepted`; extends [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), and [ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md)).

## Alternatives Considered

1. **Equal-power `-3 dB` center pan (`cos((p+1)*pi/4)`, `sin((p+1)*pi/4)`):** Rejected because center (`pan == 0`) drops loudness to `0.7071` (`-3 dB`) compared to existing unpanned `playSfx`, altering loudness of every existing sound effect and breaking exact `mixSoftwareVoicesStereo` parity for existing tests. `0 dB`-center cosine-taper balance preserves exact `(1.0, 1.0)` at center, avoids clipping above `1.0` at hard left/right, and works uniformly on both mono and stereo WAVs.
2. **Mutate existing `atlantis_rt_audio_play_sfx` signature in place:** Rejected because `atlantis_runtime_capi` follows strict additive ABI stability ([ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md)); existing callers linking `1.11` must continue working without ABI breaks.
3. **Full 3D X3DAudio (`X3DAudioCalculate`) spatial audio stack:** Rejected as out-of-scope complexity for Phase 1; requires listener transforms, velocity/Doppler, distance curves, and a parallel Android 3D spatializer, whereas stereo panning covers immediate 2D/2.5D/isometric/HUD gameplay needs cleanly on both Windows and Android.

## Testing & Verification Plan

- **C++ Runtime Audio Unit Tests (`R1, R2`):** Extend `tests/runtime/hud_audio_tests.cpp` covering `computeStereoPanGains` (`-1`, `-0.5`, `0`, `+0.5`, `+1`, out-of-range clamping, NaN/Inf fallback), `mixSoftwareVoicesStereo` channel isolation for mono and stereo WAVs (center bit-identical, hard-left R == 0, hard-right L == 0, symmetry), and `AudioHost::playSfx(..., pan)` valid/invalid inputs.
- **C ABI Tests (`R3`):** Extend `tests/runtime/capi/runtime_capi_tests.cpp` covering `ATLANTIS_CAPI_VERSION_MINOR == 12`, `atlantis_rt_audio_play_sfx_panned` invalid handle/clip/non-finite arguments, and valid panned playback.
- **Managed C# Tests (`R4`):** Extend `tests/csharp/Atlantis.Engine.Tests/Program.cs` covering `HeadlessAudioView` panned/center recording, invariant-culture formatting, non-finite rejection, and `IAudioView` default method fallback.
- **SDK Restage & Downstream `Tidefront` Validation (`R5`):** Restage `atlantis-sdk-win-x64`, wire spatial X-position / bridge panning into `D:\Tidefront\GameModule.cs`, and verify `Tidefront 1K` & `10K` with `GC=(0,0,0)` and `VVL_HITS=0`.

## Risks & Open Questions

- **Surround (`5.1` / `7.1`) endpoint channel ordering:** In XAudio2 on Windows, channel `0` is always Front-Left and channel `1` is always Front-Right across Stereo, Quad, 5.1, and 7.1 speaker layouts (`SPEAKER_FRONT_LEFT`, `SPEAKER_FRONT_RIGHT`), so writing `matrix[0 * srcCh + ...]` and `matrix[1 * srcCh + ...]` is safe across all standard multi-channel endpoints up to 8 channels; mono endpoints (`masterChannelCount < 2`) safely skip `SetOutputMatrix`.
- **Non-blocking audio device absence in headless CI:** When `hasHardwareDevice == false`, `AudioHost::playSfx(..., pan)` still validates `pan` and updates `softwareSfxCount`, keeping headless CTest suites 100% deterministic.

## Out of Scope / Future Work

- Live voice handle returning (`SfxVoiceId`) for real-time dynamic panning/pitching of looping emitters.
- 3D world-space spatial audio (`AudioListener`, distance attenuation, Doppler, HRTF).
