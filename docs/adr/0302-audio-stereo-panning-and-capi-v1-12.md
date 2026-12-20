# ADR 0302: Audio Stereo Panning and Additive C ABI v1.12

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao (2026-12-21) under joint Spec 0265 + Plan 0265 + ADR 0302 review (renumbered from draft 0262/0299 after PR #673-#676)
- **Related Spec:** [Spec 0265](../specs/0265-audio-stereo-panning.md)
- **Extends:** [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0254](0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), [ADR 0276](0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

`AudioHost` ([ADR 0254](0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), extended to Android `AAudio` by [ADR 0276](0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md)) exposes `playSfx(clipId, volume, pitch)` via C ABI `atlantis_rt_audio_play_sfx` and `Atlantis.Engine.IAudioView.PlaySfx`. Every SFX plays centered, preventing multi-lane / 2.5D / top-down games (such as `Tidefront`'s three harbor bridges) from conveying left/right spatial cues by ear.

Meanwhile, `atlantis_runtime_capi` enforces strict additive ABI stability ([ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md)), existing unpanned playback (`pan == 0.0f`) must retain identical center loudness and test output, and both Windows (`XAudio2_9.dll`) and Android (`AAudio` stereo float software mixer) must behave consistently with zero new dependencies and zero per-call heap allocations.

## Decision

1. **D1 — `0 dB`-center cosine-taper stereo balance pan law (`computeStereoPanGains`):**
   - Standardize one pure helper `StereoPanGains computeStereoPanGains(float pan) noexcept` in `atlantis/runtime/audio_host.h` for clamped `pan` in `[-1.0f, +1.0f]`:
     - `pan == 0.0f` → `(1.0f, 1.0f)` (exact `0 dB` center parity with existing playback)
     - `pan < 0.0f` → `(1.0f, cos((-pan) * pi / 2))` (reaches `(1.0f, 0.0f)` at `-1.0f`)
     - `pan > 0.0f` → `(cos(pan * pi / 2), 1.0f)` (reaches `(0.0f, 1.0f)` at `+1.0f`)
   - Avoids `-3 dB` center attenuation of existing assets, avoids clipping above unity gain at extremes, and applies cleanly to both mono and stereo WAV clips.

2. **D2 — Unified cross-platform realization on Windows `XAudio2` and Android `AAudio`:**
   - Extend `AudioHost::playSfx()` with trailing default `float pan = 0.0f` (rejecting non-finite `pan`).
   - On Windows (`XAudio2`), cache `masterChannelCount` from `masterVoice->GetVoiceDetails()` at init; when `clampedPan != 0.0f` and `2 <= masterChannelCount <= 8`, write a stack-allocated output matrix (`float matrix[16]{}`) mapping mono (`1 -> dst`) or stereo (`2 -> dst`) source channels onto front-left (`0`) and front-right (`1`) via `voice->SetOutputMatrix()` before `Start(0)`. Leave default matrix untouched when `pan == 0.0f`.
   - On Android (`AAudio`) and host tests, extend `SoftwareAudioVoice` with trailing `float pan = 0.0f` and scale L/R samples in `mixSoftwareVoicesStereo()` by `computeStereoPanGains(v.pan)`.

3. **D3 — Additive C ABI v1.12 export (`atlantis_rt_audio_play_sfx_panned`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` (`11u → 12u`).
   - Keep `atlantis_rt_audio_play_sfx(rt, clip_id, volume, pitch)` ABI-frozen and export `atlantis_rt_audio_play_sfx_panned(rt, clip_id, volume, pitch, pan)` with strict finite-argument validation.

4. **D4 — Non-breaking `IAudioView` default interface method in `Atlantis.Engine`:**
   - Keep 3-arg `IAudioView.PlaySfx(clip, volume = 1.0f, pitch = 1.0f)` unchanged and add `void PlaySfx(AudioClipId clip, float volume, float pitch, float pan) => PlaySfx(clip, volume, pitch);`, overridden in `LiveAudioView` (calling `atlantis_rt_audio_play_sfx_panned` with `0 B` allocation) and `HeadlessAudioView` (recording `"sfx:{path}"` at `pan == 0` and `"sfx:{path}:pan={clampedPan:F2}"` when non-zero).

## Consequences

### Positive

- Delivers deterministic, zero-allocation stereo panning on both Windows (`XAudio2`) and Android (`AAudio`) with zero new runtime dependencies or shader/rendering changes.
- 100% source- and ABI-compatible with all existing C++, C ABI `1.11`, and C# callers and test doubles, with exact center-loudness and `HeadlessAudioView` event parity when `pan == 0.0f`.

### Negative / Trade-offs

- Pan is fixed per one-shot voice at `PlaySfx()` submission time; moving sound emitters requiring continuous real-time pan/attenuation updates will require a future voice-handle / 3D audio spec.
- Surround (`5.1`/`7.1`) endpoints pan onto front-left / front-right channels only rather than full 360-degree surround azimuth.

## Alternatives Considered

- **Equal-power `-3 dB` center pan (`cos/sin` over `[0, pi/2]`):** Rejected because it lowers unpanned (`pan == 0`) loudness by `3 dB` across all existing clips and breaks bit-exact parity of `mixSoftwareVoicesStereo` unit tests.
- **Modifying `atlantis_rt_audio_play_sfx` in place:** Rejected as a breaking C ABI change violating [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md).
- **Full `X3DAudio` 3D spatialization:** Rejected as disproportionate complexity for Phase 1 stereo cues and lacking a matching zero-dependency Android backend.
