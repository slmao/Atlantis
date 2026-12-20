using System;
using System.Collections.Generic;
using System.Globalization;

namespace Atlantis.Engine;

public readonly record struct AudioClipId(uint Value)
{
    public bool IsValid => Value != 0u;
}

public enum AudioBus : uint
{
    Master = 0,
    Sfx = 1,
    Bgm = 2,
}

public readonly record struct AudioStatus(
    bool HasHardwareDevice,
    bool BgmPlaying,
    uint ActiveSfxVoices,
    float MasterVolume,
    float SfxVolume,
    float BgmVolume);

// Managed SFX/BGM audio interface exposed on IGameContext (Spec 0213 R4).
public interface IAudioView
{
    AudioClipId LoadWav(string path);
    void Unload(AudioClipId clip);
    void PlaySfx(AudioClipId clip, float volume = 1.0f, float pitch = 1.0f);
    void PlaySfx(AudioClipId clip, float volume, float pitch, float pan) => PlaySfx(clip, volume, pitch);
    void PlayBgm(AudioClipId clip, bool loop = true, float volume = 1.0f);
    void StopBgm();
    void SetBusVolume(AudioBus bus, float volume);
    AudioStatus GetStatus();
}

// Pure-managed zero-hardware audio recorder for ReplayRunner and unit tests (Spec 0213 R4).
public sealed class HeadlessAudioView : IAudioView
{
    private readonly Dictionary<uint, string> _clips = new();
    private readonly List<string> _events = new();
    private uint _nextId = 1u;
    private bool _bgmPlaying;
    private uint _bgmClip;
    private uint _sfxCount;
    private float _master = 1.0f;
    private float _sfx = 1.0f;
    private float _bgm = 1.0f;

    public IReadOnlyList<string> Events => _events;

    public AudioClipId LoadWav(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path must be non-empty.", nameof(path));
        uint id = _nextId++;
        _clips[id] = path;
        _events.Add($"load:{path}");
        return new AudioClipId(id);
    }

    public void Unload(AudioClipId clip)
    {
        if (!_clips.Remove(clip.Value)) throw new KeyNotFoundException($"Audio clip {clip.Value} not found.");
        if (_bgmClip == clip.Value)
        {
            _bgmPlaying = false;
            _bgmClip = 0u;
        }
        _events.Add($"unload:{clip.Value}");
    }

    public void PlaySfx(AudioClipId clip, float volume = 1.0f, float pitch = 1.0f)
    {
        PlaySfx(clip, volume, pitch, 0.0f);
    }

    public void PlaySfx(AudioClipId clip, float volume, float pitch, float pan)
    {
        if (!float.IsFinite(volume) || !float.IsFinite(pitch) || !float.IsFinite(pan) || volume < 0.0f || pitch <= 0.0f)
            throw new ArgumentOutOfRangeException(nameof(pan), "SFX volume, pitch, and pan must be finite with volume >= 0 and pitch > 0.");
        if (!_clips.TryGetValue(clip.Value, out string? path))
            throw new KeyNotFoundException($"Audio clip {clip.Value} not found.");
        float clampedPan = Math.Clamp(pan, -1.0f, 1.0f);
        _sfxCount = Math.Min(_sfxCount + 1u, 16u);
        _events.Add(clampedPan == 0.0f
            ? $"sfx:{path}"
            : string.Create(CultureInfo.InvariantCulture, $"sfx:{path}:pan={clampedPan:F2}"));
    }

    public void PlayBgm(AudioClipId clip, bool loop = true, float volume = 1.0f)
    {
        if (!_clips.TryGetValue(clip.Value, out string? path))
            throw new KeyNotFoundException($"Audio clip {clip.Value} not found.");
        _bgmPlaying = true;
        _bgmClip = clip.Value;
        _events.Add($"bgm:{path}:loop={loop}");
    }

    public void StopBgm()
    {
        _bgmPlaying = false;
        _bgmClip = 0u;
        _events.Add("bgm:stop");
    }

    public void SetBusVolume(AudioBus bus, float volume)
    {
        float v = Math.Clamp(volume, 0.0f, 1.0f);
        switch (bus)
        {
            case AudioBus.Master: _master = v; break;
            case AudioBus.Sfx: _sfx = v; break;
            case AudioBus.Bgm: _bgm = v; break;
        }
    }

    public AudioStatus GetStatus() => new(false, _bgmPlaying, _sfxCount, _master, _sfx, _bgm);
}
