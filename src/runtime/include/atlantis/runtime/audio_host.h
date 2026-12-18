#pragma once

#include <atlantis/result.h>

#include <cstddef>
#include <cstdint>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <vector>

namespace atlantis::runtime {

// PCM .wav decoder and dynamic Windows XAudio2_9 SFX/BGM audio host with silent fallback (Spec 0213 R2).
enum class AudioBus : std::uint32_t {
  Master = 0,
  Sfx = 1,
  Bgm = 2,
};

enum class WavDecodeError {
  TooSmall,
  BadRiffHeader,
  UnsupportedFormat,
  MissingDataChunk,
  MalformedData,
};

struct WavPcmData {
  std::uint16_t formatTag = 1;  // 1 = integer PCM, 3 = IEEE float32
  std::uint16_t channels = 1;
  std::uint32_t sampleRate = 44100;
  std::uint16_t bitsPerSample = 16;
  std::vector<std::uint8_t> pcmBytes;
};

struct RuntimeAudioStatus {
  bool hasHardwareDevice = false;
  bool bgmPlaying = false;
  std::uint32_t activeSfxVoices = 0;
  float masterVolume = 1.0f;
  float sfxVolume = 1.0f;
  float bgmVolume = 1.0f;
};

[[nodiscard]] atlantis::Result<WavPcmData, WavDecodeError> decodeWavPcm(std::span<const std::byte> bytes);

class AudioHost {
 public:
  static constexpr std::uint32_t kMaxSfxVoices = 16;
  static constexpr std::size_t kMaxWavFileBytes = 64u * 1024u * 1024u;

  AudioHost();
  ~AudioHost();
  AudioHost(const AudioHost&) = delete;
  AudioHost& operator=(const AudioHost&) = delete;
  AudioHost(AudioHost&&) noexcept;
  AudioHost& operator=(AudioHost&&) noexcept;

  void initialize();
  void shutdown() noexcept;

  [[nodiscard]] std::optional<std::uint32_t> loadWavFile(const std::string& utf8Path);
  [[nodiscard]] std::optional<std::uint32_t> loadWavBytes(std::span<const std::byte> bytes);
  [[nodiscard]] bool unloadClip(std::uint32_t clipId);

  [[nodiscard]] bool playSfx(std::uint32_t clipId, float volume = 1.0f, float pitch = 1.0f);
  [[nodiscard]] bool playBgm(std::uint32_t clipId, bool loop = true, float volume = 1.0f);
  void stopBgm();
  [[nodiscard]] bool setBusVolume(AudioBus bus, float volume);
  [[nodiscard]] RuntimeAudioStatus status() const noexcept;

 private:
  struct Impl;
  std::unique_ptr<Impl> impl_;
};

}  // namespace atlantis::runtime
