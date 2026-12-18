#include <atlantis/runtime/audio_host.h>

#include <atlantis/log.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <unordered_map>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <objbase.h>
#include <xaudio2.h>
#endif

namespace atlantis::runtime {

namespace {

[[nodiscard]] std::uint16_t readU16Le(std::span<const std::byte> b, std::size_t off) noexcept {
  return static_cast<std::uint16_t>(static_cast<std::uint16_t>(std::to_integer<std::uint8_t>(b[off])) |
                                    (static_cast<std::uint16_t>(std::to_integer<std::uint8_t>(b[off + 1])) << 8u));
}

[[nodiscard]] std::uint32_t readU32Le(std::span<const std::byte> b, std::size_t off) noexcept {
  return static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(b[off])) |
         (static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(b[off + 1])) << 8u) |
         (static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(b[off + 2])) << 16u) |
         (static_cast<std::uint32_t>(std::to_integer<std::uint8_t>(b[off + 3])) << 24u);
}

[[nodiscard]] bool matchFourCc(std::span<const std::byte> b, std::size_t off, const char cc[4]) noexcept {
  return std::to_integer<char>(b[off]) == cc[0] && std::to_integer<char>(b[off + 1]) == cc[1] &&
         std::to_integer<char>(b[off + 2]) == cc[2] && std::to_integer<char>(b[off + 3]) == cc[3];
}

[[nodiscard]] std::filesystem::path utf8Path(const std::string& text) {
  return std::filesystem::path(std::u8string(text.begin(), text.end()));
}

}  // namespace

atlantis::Result<WavPcmData, WavDecodeError> decodeWavPcm(std::span<const std::byte> bytes) {
  using R = atlantis::Result<WavPcmData, WavDecodeError>;
  if (bytes.size() < 44u || bytes.size() > AudioHost::kMaxWavFileBytes) return R::Err(WavDecodeError::TooSmall);
  if (!matchFourCc(bytes, 0u, "RIFF") || !matchFourCc(bytes, 8u, "WAVE")) {
    return R::Err(WavDecodeError::BadRiffHeader);
  }

  bool hasFmt = false;
  bool hasData = false;
  WavPcmData out{};
  std::size_t pos = 12u;
  while (pos + 8u <= bytes.size()) {
    const std::uint32_t chunkSize = readU32Le(bytes, pos + 4u);
    const std::size_t chunkData = pos + 8u;
    if (chunkData + chunkSize > bytes.size()) return R::Err(WavDecodeError::MalformedData);

    if (matchFourCc(bytes, pos, "fmt ")) {
      if (chunkSize < 16u) return R::Err(WavDecodeError::MalformedData);
      out.formatTag = readU16Le(bytes, chunkData + 0u);
      out.channels = readU16Le(bytes, chunkData + 2u);
      out.sampleRate = readU32Le(bytes, chunkData + 4u);
      out.bitsPerSample = readU16Le(bytes, chunkData + 14u);
      const bool validPcm = (out.formatTag == 1u && (out.bitsPerSample == 8u || out.bitsPerSample == 16u || out.bitsPerSample == 24u));
      const bool validFloat = (out.formatTag == 3u && out.bitsPerSample == 32u);
      if ((!validPcm && !validFloat) || out.channels == 0u || out.channels > 2u ||
          out.sampleRate < 8000u || out.sampleRate > 192000u) {
        return R::Err(WavDecodeError::UnsupportedFormat);
      }
      hasFmt = true;
    } else if (matchFourCc(bytes, pos, "data")) {
      if (chunkSize == 0u) return R::Err(WavDecodeError::MalformedData);
      out.pcmBytes.resize(chunkSize);
      std::memcpy(out.pcmBytes.data(), bytes.data() + chunkData, chunkSize);
      hasData = true;
    }

    const std::size_t padded = static_cast<std::size_t>(chunkSize) + (chunkSize & 1u);
    pos = chunkData + padded;
    if (hasFmt && hasData) break;
  }

  if (!hasFmt) return R::Err(WavDecodeError::MalformedData);
  if (!hasData) return R::Err(WavDecodeError::MissingDataChunk);
  const std::size_t frameBytes = static_cast<std::size_t>(out.channels) * (out.bitsPerSample / 8u);
  if (frameBytes == 0u || (out.pcmBytes.size() % frameBytes) != 0u) return R::Err(WavDecodeError::MalformedData);
  return R::Ok(std::move(out));
}

struct AudioHost::Impl {
  struct Clip {
    std::uint32_t id = 0;
    WavPcmData wav;
  };

#ifdef _WIN32
  struct SfxVoice {
    std::uint32_t clipId = 0;
    float baseVolume = 1.0f;
    IXAudio2SourceVoice* voice = nullptr;
  };

  HMODULE xaudioDll = nullptr;
  bool comOwned = false;
  IXAudio2* xaudio = nullptr;
  IXAudio2MasteringVoice* masterVoice = nullptr;
  IXAudio2SourceVoice* bgmVoice = nullptr;
  std::vector<SfxVoice> sfxVoices;
#endif

  bool initialized = false;
  bool hasHardwareDevice = false;
  std::uint32_t nextClipId = 1u;
  std::unordered_map<std::uint32_t, Clip> clips;

  bool bgmPlaying = false;
  std::uint32_t bgmClipId = 0u;
  float bgmBaseVolume = 1.0f;
  std::uint32_t softwareSfxCount = 0u;

  float masterVolume = 1.0f;
  float sfxVolume = 1.0f;
  float bgmVolume = 1.0f;

  void initHardware() {
    if (initialized) return;
    initialized = true;
#ifdef _WIN32
    const HRESULT comHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (comHr == S_OK || comHr == S_FALSE) comOwned = true;
    xaudioDll = LoadLibraryW(L"XAudio2_9.dll");
    if (xaudioDll == nullptr) {
      ATLANTIS_LOG_INFO("AudioHost: XAudio2_9.dll unavailable; using silent audio backend");
      return;
    }
    using CreateFn = HRESULT(WINAPI*)(IXAudio2**, UINT32, XAUDIO2_PROCESSOR);
    const auto createFn = reinterpret_cast<CreateFn>(GetProcAddress(xaudioDll, "XAudio2Create"));
    if (createFn == nullptr || FAILED(createFn(&xaudio, 0, XAUDIO2_DEFAULT_PROCESSOR)) || xaudio == nullptr) {
      ATLANTIS_LOG_INFO("AudioHost: XAudio2Create failed; using silent audio backend");
      shutdownHardware();
      return;
    }
    if (FAILED(xaudio->CreateMasteringVoice(&masterVoice)) || masterVoice == nullptr) {
      ATLANTIS_LOG_INFO("AudioHost: no audio output endpoint; using silent audio backend");
      shutdownHardware();
      return;
    }
    hasHardwareDevice = true;
    (void)masterVoice->SetVolume(masterVolume);
#endif
  }

  void shutdownHardware() noexcept {
#ifdef _WIN32
    for (SfxVoice& sv : sfxVoices) {
      if (sv.voice != nullptr) {
        (void)sv.voice->Stop(0);
        (void)sv.voice->FlushSourceBuffers();
        sv.voice->DestroyVoice();
      }
    }
    sfxVoices.clear();
    if (bgmVoice != nullptr) {
      (void)bgmVoice->Stop(0);
      (void)bgmVoice->FlushSourceBuffers();
      bgmVoice->DestroyVoice();
      bgmVoice = nullptr;
    }
    if (masterVoice != nullptr) {
      masterVoice->DestroyVoice();
      masterVoice = nullptr;
    }
    if (xaudio != nullptr) {
      xaudio->Release();
      xaudio = nullptr;
    }
    if (xaudioDll != nullptr) {
      FreeLibrary(xaudioDll);
      xaudioDll = nullptr;
    }
    if (comOwned) {
      CoUninitialize();
      comOwned = false;
    }
#endif
    hasHardwareDevice = false;
    bgmPlaying = false;
    bgmClipId = 0u;
    softwareSfxCount = 0u;
  }

#ifdef _WIN32
  [[nodiscard]] static WAVEFORMATEX makeWaveFormat(const WavPcmData& wav) noexcept {
    WAVEFORMATEX wf{};
    wf.wFormatTag = wav.formatTag;
    wf.nChannels = wav.channels;
    wf.nSamplesPerSec = wav.sampleRate;
    wf.wBitsPerSample = wav.bitsPerSample;
    wf.nBlockAlign = static_cast<WORD>(wav.channels * (wav.bitsPerSample / 8u));
    wf.nAvgBytesPerSec = wav.sampleRate * wf.nBlockAlign;
    return wf;
  }

  void reapFinishedSfx() {
    auto it = sfxVoices.begin();
    while (it != sfxVoices.end()) {
      XAUDIO2_VOICE_STATE st{};
      it->voice->GetState(&st);
      if (st.BuffersQueued == 0u) {
        it->voice->DestroyVoice();
        it = sfxVoices.erase(it);
      } else {
        ++it;
      }
    }
  }

  void stopVoicesForClip(std::uint32_t clipId) {
    auto it = sfxVoices.begin();
    while (it != sfxVoices.end()) {
      if (it->clipId == clipId) {
        (void)it->voice->Stop(0);
        (void)it->voice->FlushSourceBuffers();
        it->voice->DestroyVoice();
        it = sfxVoices.erase(it);
      } else {
        ++it;
      }
    }
    if (bgmVoice != nullptr && bgmClipId == clipId) {
      (void)bgmVoice->Stop(0);
      (void)bgmVoice->FlushSourceBuffers();
      bgmVoice->DestroyVoice();
      bgmVoice = nullptr;
      bgmPlaying = false;
      bgmClipId = 0u;
    }
  }
#endif
};

AudioHost::AudioHost() : impl_(std::make_unique<Impl>()) {}
AudioHost::~AudioHost() { shutdown(); }
AudioHost::AudioHost(AudioHost&&) noexcept = default;
AudioHost& AudioHost::operator=(AudioHost&&) noexcept = default;

void AudioHost::initialize() {
  if (impl_) impl_->initHardware();
}

void AudioHost::shutdown() noexcept {
  if (!impl_) return;
  impl_->shutdownHardware();
  impl_->clips.clear();
  impl_->initialized = false;
}

std::optional<std::uint32_t> AudioHost::loadWavFile(const std::string& path) {
  if (path.empty()) return std::nullopt;
  std::ifstream in(utf8Path(path), std::ios::binary | std::ios::ate);
  if (!in.is_open()) return std::nullopt;
  const std::streamoff size = in.tellg();
  if (size <= 0 || static_cast<std::size_t>(size) > kMaxWavFileBytes) return std::nullopt;
  in.seekg(0, std::ios::beg);
  std::vector<std::byte> bytes(static_cast<std::size_t>(size));
  if (!in.read(reinterpret_cast<char*>(bytes.data()), size)) return std::nullopt;
  return loadWavBytes(bytes);
}

std::optional<std::uint32_t> AudioHost::loadWavBytes(std::span<const std::byte> bytes) {
  if (!impl_) return std::nullopt;
  impl_->initHardware();
  auto decoded = decodeWavPcm(bytes);
  if (decoded.isErr()) return std::nullopt;
  const std::uint32_t id = impl_->nextClipId++;
  impl_->clips.emplace(id, Impl::Clip{id, std::move(decoded.value())});
  return id;
}

bool AudioHost::unloadClip(std::uint32_t clipId) {
  if (!impl_) return false;
  const auto it = impl_->clips.find(clipId);
  if (it == impl_->clips.end()) return false;
#ifdef _WIN32
  impl_->stopVoicesForClip(clipId);
#endif
  if (impl_->bgmClipId == clipId) {
    impl_->bgmPlaying = false;
    impl_->bgmClipId = 0u;
  }
  impl_->clips.erase(it);
  return true;
}

bool AudioHost::playSfx(std::uint32_t clipId, float volume, float pitch) {
  if (!impl_ || !std::isfinite(volume) || !std::isfinite(pitch)) return false;
  impl_->initHardware();
  const auto it = impl_->clips.find(clipId);
  if (it == impl_->clips.end()) return false;

  const float clampedVol = std::clamp(volume, 0.0f, 2.0f);
  const float clampedPitch = std::clamp(pitch, 0.25f, 4.0f);
#ifdef _WIN32
  if (impl_->hasHardwareDevice && impl_->xaudio != nullptr) {
    impl_->reapFinishedSfx();
    if (impl_->sfxVoices.size() >= kMaxSfxVoices) {
      auto& oldest = impl_->sfxVoices.front();
      (void)oldest.voice->Stop(0);
      (void)oldest.voice->FlushSourceBuffers();
      oldest.voice->DestroyVoice();
      impl_->sfxVoices.erase(impl_->sfxVoices.begin());
    }
    WAVEFORMATEX wf = Impl::makeWaveFormat(it->second.wav);
    IXAudio2SourceVoice* voice = nullptr;
    if (FAILED(impl_->xaudio->CreateSourceVoice(&voice, &wf, 0, 4.0f)) || voice == nullptr) return false;
    XAUDIO2_BUFFER buf{};
    buf.AudioBytes = static_cast<UINT32>(it->second.wav.pcmBytes.size());
    buf.pAudioData = it->second.wav.pcmBytes.data();
    buf.Flags = XAUDIO2_END_OF_STREAM;
    (void)voice->SetVolume(clampedVol * impl_->sfxVolume);
    (void)voice->SetFrequencyRatio(clampedPitch);
    if (FAILED(voice->SubmitSourceBuffer(&buf)) || FAILED(voice->Start(0))) {
      voice->DestroyVoice();
      return false;
    }
    impl_->sfxVoices.push_back(Impl::SfxVoice{clipId, clampedVol, voice});
    return true;
  }
#endif
  impl_->softwareSfxCount = std::min(impl_->softwareSfxCount + 1u, kMaxSfxVoices);
  return true;
}

bool AudioHost::playBgm(std::uint32_t clipId, bool loop, float volume) {
  if (!impl_ || !std::isfinite(volume)) return false;
  impl_->initHardware();
  const auto it = impl_->clips.find(clipId);
  if (it == impl_->clips.end()) return false;

  stopBgm();
  const float clampedVol = std::clamp(volume, 0.0f, 2.0f);
  impl_->bgmClipId = clipId;
  impl_->bgmBaseVolume = clampedVol;
#ifdef _WIN32
  if (impl_->hasHardwareDevice && impl_->xaudio != nullptr) {
    WAVEFORMATEX wf = Impl::makeWaveFormat(it->second.wav);
    IXAudio2SourceVoice* voice = nullptr;
    if (FAILED(impl_->xaudio->CreateSourceVoice(&voice, &wf)) || voice == nullptr) return false;
    XAUDIO2_BUFFER buf{};
    buf.AudioBytes = static_cast<UINT32>(it->second.wav.pcmBytes.size());
    buf.pAudioData = it->second.wav.pcmBytes.data();
    buf.Flags = XAUDIO2_END_OF_STREAM;
    if (loop) buf.LoopCount = XAUDIO2_LOOP_INFINITE;
    (void)voice->SetVolume(clampedVol * impl_->bgmVolume);
    if (FAILED(voice->SubmitSourceBuffer(&buf)) || FAILED(voice->Start(0))) {
      voice->DestroyVoice();
      return false;
    }
    impl_->bgmVoice = voice;
    impl_->bgmPlaying = true;
    return true;
  }
#endif
  (void)loop;
  impl_->bgmPlaying = true;
  return true;
}

void AudioHost::stopBgm() {
  if (!impl_) return;
#ifdef _WIN32
  if (impl_->bgmVoice != nullptr) {
    (void)impl_->bgmVoice->Stop(0);
    (void)impl_->bgmVoice->FlushSourceBuffers();
    impl_->bgmVoice->DestroyVoice();
    impl_->bgmVoice = nullptr;
  }
#endif
  impl_->bgmPlaying = false;
  impl_->bgmClipId = 0u;
}

bool AudioHost::setBusVolume(AudioBus bus, float volume) {
  if (!impl_ || !std::isfinite(volume)) return false;
  const float clamped = std::clamp(volume, 0.0f, 1.0f);
  switch (bus) {
    case AudioBus::Master:
      impl_->masterVolume = clamped;
#ifdef _WIN32
      if (impl_->masterVoice != nullptr) (void)impl_->masterVoice->SetVolume(clamped);
#endif
      break;
    case AudioBus::Sfx:
      impl_->sfxVolume = clamped;
#ifdef _WIN32
      for (Impl::SfxVoice& sv : impl_->sfxVoices) {
        if (sv.voice != nullptr) (void)sv.voice->SetVolume(sv.baseVolume * clamped);
      }
#endif
      break;
    case AudioBus::Bgm:
      impl_->bgmVolume = clamped;
#ifdef _WIN32
      if (impl_->bgmVoice != nullptr) (void)impl_->bgmVoice->SetVolume(impl_->bgmBaseVolume * clamped);
#endif
      break;
  }
  return true;
}

RuntimeAudioStatus AudioHost::status() const noexcept {
  if (!impl_) return {};
  std::uint32_t activeSfx = impl_->softwareSfxCount;
  bool bgmActive = impl_->bgmPlaying;
#ifdef _WIN32
  if (impl_->hasHardwareDevice) {
    activeSfx = 0u;
    for (const Impl::SfxVoice& sv : impl_->sfxVoices) {
      if (sv.voice == nullptr) continue;
      XAUDIO2_VOICE_STATE st{};
      sv.voice->GetState(&st);
      if (st.BuffersQueued > 0u) activeSfx++;
    }
    if (impl_->bgmVoice != nullptr) {
      XAUDIO2_VOICE_STATE st{};
      impl_->bgmVoice->GetState(&st);
      bgmActive = st.BuffersQueued > 0u;
    } else {
      bgmActive = false;
    }
  }
#endif
  return RuntimeAudioStatus{
      .hasHardwareDevice = impl_->hasHardwareDevice,
      .bgmPlaying = bgmActive,
      .activeSfxVoices = activeSfx,
      .masterVolume = impl_->masterVolume,
      .sfxVolume = impl_->sfxVolume,
      .bgmVolume = impl_->bgmVolume,
  };
}

}  // namespace atlantis::runtime
