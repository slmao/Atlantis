# ADR 0254: RenderGraph 2D HUD Overlay Reuse and Dynamic `XAudio2_9.dll` Audio Host

- **Status:** Proposed
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0213](../specs/0213-m3-hud-menus-and-windows-audio.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

[Spec 0213](../specs/0213-m3-hud-menus-and-windows-audio.md) delivers 2D HUD/menu rendering and Windows SFX/BGM audio for M3 (`Ruins Adventure`). Atlantis already compiles and stages `shaders/editor_ui/editor_ui.slang` with `Renderer::drawOverlay` and supports `AttachmentLoad::Load` post-scene RenderGraph passes (ADR-0133), while `AGENTS.md` forbids ad hoc GPU paths outside RenderGraph and unnecessary third-party dependencies.

## Decision

1. **Reuse `editor_ui.slang` via `Renderer::drawHudOverlay` (`AttachmentLoad::Load`) + Embedded 8×8 Bitmap Atlas:** Add one additive RenderGraph pass in `Atlantis::Renderer` loading the rendered 3D target and alpha-blending `UiDrawList` quads/text directly on top (live frames and offscreen captures). `RuntimeHost::HudHost` tessellates flat HUD commands against an embedded 96-glyph 8×8 ASCII bitmap atlas (`(0,0)` solid white) allocated lazily on the first non-empty HUD frame — zero new shaders, zero third-party UI/font libraries, zero cost when unused.
2. **Dynamic `XAudio2_9.dll` Audio Host with Pure C++20 `.wav` PCM Loader & Silent Fallback:** Implement `RuntimeHost::AudioHost` with a bounded little-endian PCM `.wav` decoder and runtime-loaded `XAudio2_9.dll` (`LoadLibraryW`/`GetProcAddress`) providing 16 polyphonic SFX voices, 1 looping BGM voice, and 3 volume buses (`Master`/`Sfx`/`Bgm`). Automatically fall back to a deterministic silent software backend when no audio output device exists (e.g., headless CI) or on non-Windows.
3. **Additive Pure-C11 `atlantis_runtime_capi` v1.3 & Batched Managed `IHudView`/`IAudioView`:** Expose viewport extent, single-batch per-frame HUD command submission, and audio controls via `struct_size`-guarded C11 APIs (minor version `3`), wrapped in `Atlantis.Engine` `IGameContext.Hud`, `IGameContext.Audio`, pure-managed `MenuScreen`, and headless `ReplayRunner` implementations.

## Consequences

- **Positive:** Zero new shaders or external C++/NuGet dependencies; HUD renders identically in windowed frames and offscreen PNG captures through RenderGraph; audio works natively on Windows 10/11 and never crashes headless CI or soundcard-less hosts; zero Bistro static-scene overhead.
- **Trade-offs:** Built-in 8×8 bitmap font covers ASCII HUD/menu text only (TrueType/Unicode localization remains future scope); compressed audio (`.ogg`/`.mp3`) and Android/iOS audio backends remain future Specs behind the same `IAudioView` contract.

## Alternatives Considered

- **Embed Dear ImGui or FreeType in `RuntimeHost`:** Rejected — breaches ADR-0108 UI-library separation and adds avoidable dependency weight for Phase 01 menus/HUDs.
- **Add third-party audio library (`miniaudio`/`OpenAL`):** Rejected — Windows 10/11 already ships `XAudio2_9.dll` natively and Phase 01 needs PCM `.wav` SFX/BGM only.
- **Render 2D HUD via OS GDI/Direct2D:** Rejected — bypasses RenderGraph (`AGENTS.md` architecture principle) and breaks offscreen image captures.
