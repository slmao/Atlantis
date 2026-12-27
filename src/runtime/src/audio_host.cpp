#include <atlantis/runtime/audio_host.h>

#include <atlantis/log.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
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
#elif defined(__ANDROID__)
#include <aaudio/AAudio.h>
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

namespace {

[[nodiscard]] float readWavSample(const WavPcmData& wav, std::size_t frameIdx, std::uint16_t channel) noexcept {
  const std::uint16_t ch = (channel < wav.channels) ? channel : 0u;
  const std::size_t bps = wav.bitsPerSample / 8u;
  const std::size_t off = (frameIdx * wav.channels + ch) * bps;
  if (off + bps > wav.pcmBytes.size()) return 0.0f;
  const std::uint8_t* p = wav.pcmBytes.data() + off;
  if (wav.formatTag == 3u && wav.bitsPerSample == 32u) {
    float v = 0.0f;
    std::memcpy(&v, p, sizeof(float));
    return std::isfinite(v) ? v : 0.0f;
  }
  if (wav.bitsPerSample == 8u) return (static_cast<float>(p[0]) - 128.0f) / 128.0f;
  if (wav.bitsPerSample == 16u) {
    const std::int16_t s = static_cast<std::int16_t>(static_cast<std::uint16_t>(p[0]) | (static_cast<std::uint16_t>(p[1]) << 8u));
    return static_cast<float>(s) / 32768.0f;
  }
  if (wav.bitsPerSample == 24u) {
    std::int32_t s = static_cast<std::int32_t>(p[0]) | (static_cast<std::int32_t>(p[1]) << 8) | (static_cast<std::int32_t>(p[2]) << 16);
    if ((s & 0x800000) != 0) s |= ~0xFFFFFF;
    return static_cast<float>(s) / 8388608.0f;
  }
  return 0.0f;
}

}  // namespace

StereoPanGains computeStereoPanGains(float pan) noexcept {
  if (!std::isfinite(pan)) return {1.0f, 1.0f};
  const float p = std::clamp(pan, -1.0f, 1.0f);
  if (p == 0.0f) return {1.0f, 1.0f};
  if (p <= -1.0f) return {1.0f, 0.0f};
  if (p >= 1.0f) return {0.0f, 1.0f};
  constexpr float kHalfPi = 1.57079632679489661923f;
  if (p < 0.0f) {
    return {1.0f, std::clamp(std::cos((-p) * kHalfPi), 0.0f, 1.0f)};
  }
  return {std::clamp(std::cos(p * kHalfPi), 0.0f, 1.0f), 1.0f};
}

void mixSoftwareVoicesStereo(std::span<SoftwareAudioVoice> voices, float masterGain,
                             float* outStereoInterleaved, std::uint32_t frameCount) noexcept {
  if (outStereoInterleaved == nullptr || frameCount == 0u) return;
  std::memset(outStereoInterleaved, 0, static_cast<std::size_t>(frameCount) * 2u * sizeof(float));
  const float master = std::clamp(masterGain, 0.0f, 1.0f);
  if (master <= 0.0f) return;

  for (SoftwareAudioVoice& v : voices) {
    if (v.finished || v.wav == nullptr || v.wav->channels == 0u || v.wav->bitsPerSample == 0u) continue;
    const std::size_t frameBytes = static_cast<std::size_t>(v.wav->channels) * (v.wav->bitsPerSample / 8u);
    if (frameBytes == 0u) {
      v.finished = true;
      continue;
    }
    const std::size_t totalFrames = v.wav->pcmBytes.size() / frameBytes;
    if (totalFrames == 0u) {
      v.finished = true;
      continue;
    }
    const float gain = std::clamp(v.gain, 0.0f, 2.0f) * master;
    const StereoPanGains panGains = computeStereoPanGains(v.pan);
    const float leftGain = gain * panGains.left;
    const float rightGain = gain * panGains.right;
    const double step = (std::isfinite(v.frameStep) && v.frameStep > 0.0) ? v.frameStep : 1.0;

    for (std::uint32_t i = 0; i < frameCount; ++i) {
      if (v.frameCursor >= static_cast<double>(totalFrames)) {
        if (v.loop) {
          v.frameCursor = std::fmod(v.frameCursor, static_cast<double>(totalFrames));
        } else {
          v.finished = true;
          break;
        }
      }
      const std::size_t idx0 = static_cast<std::size_t>(v.frameCursor);
      const std::size_t idx1 = (idx0 + 1u < totalFrames) ? (idx0 + 1u) : (v.loop ? 0u : idx0);
      const float frac = static_cast<float>(v.frameCursor - static_cast<double>(idx0));
      const float l0 = readWavSample(*v.wav, idx0, 0u);
      const float l1 = readWavSample(*v.wav, idx1, 0u);
      const float r0 = readWavSample(*v.wav, idx0, (v.wav->channels > 1u) ? 1u : 0u);
      const float r1 = readWavSample(*v.wav, idx1, (v.wav->channels > 1u) ? 1u : 0u);
      outStereoInterleaved[i * 2u + 0u] += (l0 + (l1 - l0) * frac) * leftGain;
      outStereoInterleaved[i * 2u + 1u] += (r0 + (r1 - r0) * frac) * rightGain;
      v.frameCursor += step;
    }
  }

  const std::size_t sampleCount = static_cast<std::size_t>(frameCount) * 2u;
  for (std::size_t i = 0; i < sampleCount; ++i) {
    outStereoInterleaved[i] = std::clamp(outStereoInterleaved[i], -1.0f, 1.0f);
  }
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
  std::uint32_t masterChannelCount = 2u;
  IXAudio2SourceVoice* bgmVoice = nullptr;
  std::vector<SfxVoice> sfxVoices;
#elif defined(__ANDROID__)
  struct AndroidVoice {
    std::uint32_t clipId = 0;
    bool isBgm = false;
    float baseVolume = 1.0f;
    SoftwareAudioVoice mix;
  };
  AAudioStream* aaudioStream = nullptr;
  std::uint32_t outputSampleRate = 48000u;
  std::mutex mixerMutex;
  std::vector<AndroidVoice> androidVoices;

  static aaudio_data_callback_result_t onAAudioData(AAudioStream* /*stream*/, void* userData,
                                                    void* audioData, int32_t numFrames) {
    auto* self = static_cast<Impl*>(userData);
    auto* out = static_cast<float*>(audioData);
    if (self == nullptr || out == nullptr || numFrames <= 0) return AAUDIO_CALLBACK_RESULT_CONTINUE;
    if (self->paused.load(std::memory_order_acquire) || !self->mixerMutex.try_lock()) {
      std::memset(out, 0, static_cast<std::size_t>(numFrames) * 2u * sizeof(float));
      return AAUDIO_CALLBACK_RESULT_CONTINUE;
    }
    std::lock_guard<std::mutex> lock(self->mixerMutex, std::adopt_lock);
    std::vector<SoftwareAudioVoice> batch;
    batch.reserve(self->androidVoices.size());
    for (auto& av : self->androidVoices) {
      av.mix.gain = av.baseVolume * (av.isBgm ? self->bgmVolume : self->sfxVolume);
      batch.push_back(av.mix);
    }
    mixSoftwareVoicesStereo(batch, self->masterVolume, out, static_cast<std::uint32_t>(numFrames));
    for (std::size_t i = 0; i < batch.size(); ++i) self->androidVoices[i].mix = batch[i];
    self->androidVoices.erase(
        std::remove_if(self->androidVoices.begin(), self->androidVoices.end(),
                       [](const AndroidVoice& av) { return av.mix.finished; }),
        self->androidVoices.end());
    return AAUDIO_CALLBACK_RESULT_CONTINUE;
  }
#endif

  bool initialized = false;
  bool hasHardwareDevice = false;
  std::atomic<bool> paused{false};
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
    XAUDIO2_VOICE_DETAILS masterDetails{};
    masterVoice->GetVoiceDetails(&masterDetails);
    masterChannelCount = masterDetails.InputChannels;
    hasHardwareDevice = true;
    (void)masterVoice->SetVolume(masterVolume);
#elif defined(__ANDROID__)
    AAudioStreamBuilder* builder = nullptr;
    if (AAudio_createStreamBuilder(&builder) != AAUDIO_OK || builder == nullptr) {
      ATLANTIS_LOG_INFO("AudioHost: AAudio builder unavailable; using silent audio backend");
      return;
    }
    AAudioStreamBuilder_setDirection(builder, AAUDIO_DIRECTION_OUTPUT);
    AAudioStreamBuilder_setFormat(builder, AAUDIO_FORMAT_PCM_FLOAT);
    AAudioStreamBuilder_setChannelCount(builder, 2);
    AAudioStreamBuilder_setSharingMode(builder, AAUDIO_SHARING_MODE_SHARED);
    AAudioStreamBuilder_setPerformanceMode(builder, AAUDIO_PERFORMANCE_MODE_LOW_LATENCY);
    AAudioStreamBuilder_setDataCallback(builder, &Impl::onAAudioData, this);
    const aaudio_result_t openRes = AAudioStreamBuilder_openStream(builder, &aaudioStream);
    AAudioStreamBuilder_delete(builder);
    if (openRes != AAUDIO_OK || aaudioStream == nullptr) {
      ATLANTIS_LOG_INFO("AudioHost: AAudio openStream failed ({}); using silent audio backend", static_cast<int>(openRes));
      aaudioStream = nullptr;
      return;
    }
    const int32_t rate = AAudioStream_getSampleRate(aaudioStream);
    outputSampleRate = (rate >= 8000) ? static_cast<std::uint32_t>(rate) : 48000u;
    if (AAudioStream_requestStart(aaudioStream) != AAUDIO_OK) {
      ATLANTIS_LOG_INFO("AudioHost: AAudio requestStart failed; using silent audio backend");
      AAudioStream_close(aaudioStream);
      aaudioStream = nullptr;
      return;
    }
    hasHardwareDevice = true;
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
    masterChannelCount = 2u;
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
#elif defined(__ANDROID__)
    if (aaudioStream != nullptr) {
      (void)AAudioStream_requestStop(aaudioStream);
      (void)AAudioStream_close(aaudioStream);
      aaudioStream = nullptr;
    }
    {
      std::lock_guard<std::mutex> lock(mixerMutex);
      androidVoices.clear();
    }
#endif
    paused.store(false, std::memory_order_release);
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
#elif defined(__ANDROID__)
  {
    std::lock_guard<std::mutex> lock(impl_->mixerMutex);
    impl_->androidVoices.erase(
        std::remove_if(impl_->androidVoices.begin(), impl_->androidVoices.end(),
                       [clipId](const Impl::AndroidVoice& av) { return av.clipId == clipId; }),
        impl_->androidVoices.end());
  }
#endif
  if (impl_->bgmClipId == clipId) {
    impl_->bgmPlaying = false;
    impl_->bgmClipId = 0u;
  }
  impl_->clips.erase(it);
  return true;
}

bool AudioHost::playSfx(std::uint32_t clipId, float volume, float pitch, float pan) {
  if (!impl_ || !std::isfinite(volume) || !std::isfinite(pitch) || !std::isfinite(pan)) return false;
  impl_->initHardware();
  const auto it = impl_->clips.find(clipId);
  if (it == impl_->clips.end()) return false;

  [[maybe_unused]] const float clampedVol = std::clamp(volume, 0.0f, 2.0f);
  [[maybe_unused]] const float clampedPitch = std::clamp(pitch, 0.25f, 4.0f);
  [[maybe_unused]] const float clampedPan = std::clamp(pan, -1.0f, 1.0f);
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
    if (clampedPan != 0.0f && impl_->masterVoice != nullptr && impl_->masterChannelCount >= 2u &&
        impl_->masterChannelCount <= 8u && (it->second.wav.channels == 1u || it->second.wav.channels == 2u)) {
      const StereoPanGains gains = computeStereoPanGains(clampedPan);
      const UINT32 srcCh = it->second.wav.channels;
      const UINT32 dstCh = impl_->masterChannelCount;
      float matrix[16]{};  // max srcCh(2) * dstCh(8) = 16
      if (srcCh == 1u) {
        matrix[0u] = gains.left;   // Front-Left <- mono
        matrix[1u] = gains.right;  // Front-Right <- mono
      } else {
        matrix[0u] = gains.left;   // Front-Left <- source Left
        matrix[3u] = gains.right;  // Front-Right <- source Right
      }
      (void)voice->SetOutputMatrix(impl_->masterVoice, srcCh, dstCh, matrix);
    }
    if (FAILED(voice->SubmitSourceBuffer(&buf)) || FAILED(voice->Start(0))) {
      voice->DestroyVoice();
      return false;
    }
    impl_->sfxVoices.push_back(Impl::SfxVoice{clipId, clampedVol, voice});
    return true;
  }
#elif defined(__ANDROID__)
  if (impl_->hasHardwareDevice && impl_->aaudioStream != nullptr) {
    std::lock_guard<std::mutex> lock(impl_->mixerMutex);
    std::size_t sfxCount = 0;
    for (const auto& av : impl_->androidVoices) {
      if (!av.isBgm) ++sfxCount;
    }
    if (sfxCount >= kMaxSfxVoices) {
      for (auto avIt = impl_->androidVoices.begin(); avIt != impl_->androidVoices.end(); ++avIt) {
        if (!avIt->isBgm) {
          impl_->androidVoices.erase(avIt);
          break;
        }
      }
    }
    const double step = (static_cast<double>(it->second.wav.sampleRate) / static_cast<double>(impl_->outputSampleRate)) *
                        static_cast<double>(clampedPitch);
    impl_->androidVoices.push_back(Impl::AndroidVoice{
        clipId, false, clampedVol, SoftwareAudioVoice{&it->second.wav, 0.0, step, clampedVol, false, false, clampedPan}});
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
#elif defined(__ANDROID__)
  if (impl_->hasHardwareDevice && impl_->aaudioStream != nullptr) {
    std::lock_guard<std::mutex> lock(impl_->mixerMutex);
    const double step = static_cast<double>(it->second.wav.sampleRate) / static_cast<double>(impl_->outputSampleRate);
    impl_->androidVoices.push_back(Impl::AndroidVoice{
        clipId, true, clampedVol, SoftwareAudioVoice{&it->second.wav, 0.0, step, clampedVol, loop, false}});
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
#elif defined(__ANDROID__)
  {
    std::lock_guard<std::mutex> lock(impl_->mixerMutex);
    impl_->androidVoices.erase(
        std::remove_if(impl_->androidVoices.begin(), impl_->androidVoices.end(),
                       [](const Impl::AndroidVoice& av) { return av.isBgm; }),
        impl_->androidVoices.end());
  }
#endif
  impl_->bgmPlaying = false;
  impl_->bgmClipId = 0u;
}

void AudioHost::setPaused(bool paused) {
  if (!impl_) return;
  const bool prev = impl_->paused.exchange(paused, std::memory_order_acq_rel);
  if (prev == paused) return;
#ifdef _WIN32
  if (impl_->hasHardwareDevice) {
    for (Impl::SfxVoice& sv : impl_->sfxVoices) {
      if (sv.voice != nullptr) (void)(paused ? sv.voice->Stop(0) : sv.voice->Start(0));
    }
    if (impl_->bgmVoice != nullptr) {
      (void)(paused ? impl_->bgmVoice->Stop(0) : impl_->bgmVoice->Start(0));
    }
  }
#elif defined(__ANDROID__)
  if (impl_->hasHardwareDevice && impl_->aaudioStream != nullptr) {
    (void)(paused ? AAudioStream_requestPause(impl_->aaudioStream) : AAudioStream_requestStart(impl_->aaudioStream));
  }
#endif
}

bool AudioHost::isPaused() const noexcept {
  return impl_ ? impl_->paused.load(std::memory_order_acquire) : false;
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
#elif defined(__ANDROID__)
  if (impl_->hasHardwareDevice) {
    std::lock_guard<std::mutex> lock(impl_->mixerMutex);
    activeSfx = 0u;
    bgmActive = false;
    for (const Impl::AndroidVoice& av : impl_->androidVoices) {
      if (av.mix.finished) continue;
      if (av.isBgm) bgmActive = true;
      else activeSfx++;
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
