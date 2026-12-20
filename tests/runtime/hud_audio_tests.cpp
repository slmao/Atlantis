#include <atlantis/runtime/audio_host.h>
#include <atlantis/runtime/hud_host.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <vector>

namespace {

using namespace atlantis::runtime;

[[nodiscard]] std::vector<std::byte> buildTestWav(std::uint16_t formatTag, std::uint16_t channels,
                                                  std::uint32_t sampleRate, std::uint16_t bitsPerSample,
                                                  std::uint32_t frameCount, bool includeListChunk = false) {
  const std::uint16_t blockAlign = static_cast<std::uint16_t>(channels * (bitsPerSample / 8u));
  const std::uint32_t dataBytes = frameCount * blockAlign;
  const std::uint32_t byteRate = sampleRate * blockAlign;
  std::vector<std::byte> out;
  auto pushU16 = [&](std::uint16_t v) {
    out.push_back(static_cast<std::byte>(v & 0xFFu));
    out.push_back(static_cast<std::byte>((v >> 8u) & 0xFFu));
  };
  auto pushU32 = [&](std::uint32_t v) {
    out.push_back(static_cast<std::byte>(v & 0xFFu));
    out.push_back(static_cast<std::byte>((v >> 8u) & 0xFFu));
    out.push_back(static_cast<std::byte>((v >> 16u) & 0xFFu));
    out.push_back(static_cast<std::byte>((v >> 24u) & 0xFFu));
  };
  auto pushTag = [&](const char tag[4]) {
    for (int i = 0; i < 4; ++i) out.push_back(static_cast<std::byte>(tag[i]));
  };

  pushTag("RIFF");
  pushU32(0u);  // patched below
  pushTag("WAVE");

  pushTag("fmt ");
  pushU32(16u);
  pushU16(formatTag);
  pushU16(channels);
  pushU32(sampleRate);
  pushU32(byteRate);
  pushU16(blockAlign);
  pushU16(bitsPerSample);

  if (includeListChunk) {
    pushTag("LIST");
    pushU32(4u);
    pushTag("INFO");
  }

  pushTag("data");
  pushU32(dataBytes);
  const std::size_t dataStart = out.size();
  out.resize(dataStart + dataBytes, std::byte{0});
  if (formatTag == 1u && bitsPerSample == 16u) {
    for (std::uint32_t i = 0; i < frameCount; ++i) {
      const auto sample = static_cast<std::int16_t>(std::sin(static_cast<double>(i) * 0.1) * 4000.0);
      for (std::uint16_t c = 0; c < channels; ++c) {
        const std::size_t off = dataStart + (static_cast<std::size_t>(i) * channels + c) * 2u;
        out[off + 0] = static_cast<std::byte>(sample & 0xFF);
        out[off + 1] = static_cast<std::byte>((sample >> 8) & 0xFF);
      }
    }
  }

  const auto riffSize = static_cast<std::uint32_t>(out.size() - 8u);
  out[4] = static_cast<std::byte>(riffSize & 0xFFu);
  out[5] = static_cast<std::byte>((riffSize >> 8u) & 0xFFu);
  out[6] = static_cast<std::byte>((riffSize >> 16u) & 0xFFu);
  out[7] = static_cast<std::byte>((riffSize >> 24u) & 0xFFu);
  return out;
}

}  // namespace

TEST_CASE("HudHost font atlas and pure-CPU command tessellation", "[runtime][hud]") {
  const std::vector<std::uint8_t> atlas = HudHost::buildFontAtlasRgba8();
  REQUIRE(atlas.size() == static_cast<std::size_t>(HudHost::kAtlasWidth) * HudHost::kAtlasHeight * 4u);

  // Solid white texel block at (4, 60) must be (255,255,255,255).
  const std::size_t whiteIdx = (60u * HudHost::kAtlasWidth + 4u) * 4u;
  CHECK(atlas[whiteIdx + 0] == 255u);
  CHECK(atlas[whiteIdx + 1] == 255u);
  CHECK(atlas[whiteIdx + 2] == 255u);
  CHECK(atlas[whiteIdx + 3] == 255u);

  // Glyph 'A' (index 33 -> gx=1*8=8, gy=2*8=16) must have lit pixels; space ' ' (0,0) must be blank.
  bool litA = false;
  for (std::uint32_t y = 16; y < 24; ++y) {
    for (std::uint32_t x = 8; x < 16; ++x) {
      if (atlas[(y * HudHost::kAtlasWidth + x) * 4u + 3u] == 255u) litA = true;
    }
  }
  CHECK(litA);
  CHECK(atlas[3] == 0u);

  HudHost host;
  CHECK_FALSE(host.hasCommands());
  host.setCommands({
      HudCommand{HudCommandKind::FilledRect, 10.0f, 20.0f, 100.0f, 40.0f, 1.0f, {1, 0, 0, 1}, ""},
      HudCommand{HudCommandKind::OutlineRect, 10.0f, 20.0f, 100.0f, 40.0f, 2.0f, {1, 1, 1, 1}, ""},
      HudCommand{HudCommandKind::Text, 16.0f, 28.0f, 0.0f, 0.0f, 2.0f, {1, 1, 0, 1}, "HI\nA"},
  });
  CHECK(host.hasCommands());
  CHECK(host.commandCount() == 3u);

  atlantis::renderer::UiDrawList list;
  host.buildDrawList({1280u, 720u}, list);
  // 1 quad (rect) + 4 quads (outline) + 3 quads ('H','I','A') = 8 quads = 32 verts, 48 indices.
  CHECK(list.vertices.size() == 32u);
  CHECK(list.indices.size() == 48u);
  REQUIRE(list.commands.size() == 1u);
  CHECK(list.commands[0].indexCount == 48u);
  CHECK(list.commands[0].clip.extent.width == 1280u);
  CHECK(list.commands[0].clip.extent.height == 720u);

  host.clearCommands();
  host.buildDrawList({1280u, 720u}, list);
  CHECK(list.vertices.empty());
  CHECK(list.commands.empty());
}

TEST_CASE("AudioHost WAV PCM decoder and SFX/BGM/bus lifecycle", "[runtime][audio]") {
  const auto wav16 = buildTestWav(1u, 1u, 22050u, 16u, 512u, /*includeListChunk=*/true);
  const auto dec16 = decodeWavPcm(wav16);
  REQUIRE(dec16.isOk());
  CHECK(dec16.value().formatTag == 1u);
  CHECK(dec16.value().channels == 1u);
  CHECK(dec16.value().sampleRate == 22050u);
  CHECK(dec16.value().bitsPerSample == 16u);
  CHECK(dec16.value().pcmBytes.size() == 1024u);

  const auto wavFloat = buildTestWav(3u, 2u, 48000u, 32u, 64u);
  const auto decFloat = decodeWavPcm(wavFloat);
  REQUIRE(decFloat.isOk());
  CHECK(decFloat.value().formatTag == 3u);
  CHECK(decFloat.value().channels == 2u);

  // Malformed rejections.
  CHECK(decodeWavPcm(std::span<const std::byte>(wav16.data(), 12u)).error() == WavDecodeError::TooSmall);
  auto badMagic = wav16;
  badMagic[0] = std::byte{'X'};
  CHECK(decodeWavPcm(badMagic).error() == WavDecodeError::BadRiffHeader);
  const auto badFmt = buildTestWav(2u, 1u, 22050u, 16u, 32u);  // ADPCM unsupported
  CHECK(decodeWavPcm(badFmt).error() == WavDecodeError::UnsupportedFormat);

  AudioHost audio;
  const auto clip = audio.loadWavBytes(wav16);
  REQUIRE(clip.has_value());
  CHECK(audio.setBusVolume(AudioBus::Master, 0.2f));
  CHECK(audio.setBusVolume(AudioBus::Sfx, 0.5f));
  CHECK(audio.setBusVolume(AudioBus::Bgm, 0.4f));
  CHECK(audio.playSfx(*clip, 0.8f, 1.0f));
  CHECK(audio.playBgm(*clip, true, 0.5f));
  const RuntimeAudioStatus st = audio.status();
  CHECK(st.bgmPlaying);
  CHECK(st.masterVolume == Catch::Approx(0.2f));
  CHECK(st.sfxVolume == Catch::Approx(0.5f));
  CHECK(st.bgmVolume == Catch::Approx(0.4f));

  audio.stopBgm();
  CHECK_FALSE(audio.status().bgmPlaying);
  CHECK(audio.unloadClip(*clip));
  CHECK_FALSE(audio.playSfx(*clip, 1.0f, 1.0f));
  audio.shutdown();
  audio.shutdown();  // idempotent
}

TEST_CASE("AudioHost pause/resume state and Android AAudio stereo PCM mixer (Spec 0235 R2)", "[runtime][audio]") {
  const auto wav16 = buildTestWav(1u, 1u, 24000u, 16u, 64u);
  const auto dec = decodeWavPcm(wav16);
  REQUIRE(dec.isOk());

  // 1. AudioHost pause/resume toggles cleanly.
  AudioHost audio;
  CHECK_FALSE(audio.isPaused());
  audio.setPaused(true);
  CHECK(audio.isPaused());
  audio.setPaused(false);
  CHECK_FALSE(audio.isPaused());
  audio.shutdown();

  // 2. Pure-C++ stereo mixer mixes looping BGM and one-shot SFX with gain scaling and clipping protection.
  SoftwareAudioVoice voices[2] = {
      SoftwareAudioVoice{&dec.value(), 0.0, 1.0, 0.5f, false, false},
      SoftwareAudioVoice{&dec.value(), 0.0, 1.0, 0.5f, true, false},
  };
  std::vector<float> out(128u * 2u, 0.0f);
  mixSoftwareVoicesStereo(voices, 0.8f, out.data(), 128u);
  CHECK(voices[0].finished);
  CHECK_FALSE(voices[1].finished);
  float peak = 0.0f;
  for (float s : out) {
    CHECK(s >= -1.0f);
    CHECK(s <= 1.0f);
    peak = std::max(peak, std::fabs(s));
  }
  CHECK(peak > 0.01f);

  // Master gain 0 must output pure silence.
  std::vector<float> silent(32u * 2u, 1.0f);
  mixSoftwareVoicesStereo(voices, 0.0f, silent.data(), 32u);
  for (float s : silent) CHECK(s == 0.0f);
}

TEST_CASE("AudioHost stereo pan gains and software stereo mixer panning (Spec 0265 R1-R2)", "[runtime][audio]") {
  // 1. Pure computeStereoPanGains() endpoints, symmetry, clamping, and non-finite fallback.
  const auto center = computeStereoPanGains(0.0f);
  CHECK(center.left == 1.0f);
  CHECK(center.right == 1.0f);

  const auto hardLeft = computeStereoPanGains(-1.0f);
  CHECK(hardLeft.left == 1.0f);
  CHECK(hardLeft.right == 0.0f);

  const auto hardRight = computeStereoPanGains(1.0f);
  CHECK(hardRight.left == 0.0f);
  CHECK(hardRight.right == 1.0f);

  const auto midLeft = computeStereoPanGains(-0.5f);
  const auto midRight = computeStereoPanGains(0.5f);
  CHECK(midLeft.left == 1.0f);
  CHECK(midLeft.right == Catch::Approx(0.70710678f).margin(1e-4f));
  CHECK(midRight.left == Catch::Approx(midLeft.right).margin(1e-6f));
  CHECK(midRight.right == 1.0f);

  CHECK(computeStereoPanGains(-3.0f).right == 0.0f);
  CHECK(computeStereoPanGains(3.0f).left == 0.0f);
  const auto nanGains = computeStereoPanGains(std::numeric_limits<float>::quiet_NaN());
  CHECK(nanGains.left == 1.0f);
  CHECK(nanGains.right == 1.0f);

  // 2. Software stereo mixer isolates left/right channels accurately for both mono and stereo WAVs.
  for (const std::uint16_t channels : {std::uint16_t{1u}, std::uint16_t{2u}}) {
    const auto wav = buildTestWav(1u, channels, 24000u, 16u, 64u);
    const auto dec = decodeWavPcm(wav);
    REQUIRE(dec.isOk());

    std::vector<float> outLeft(64u * 2u, 0.0f);
    SoftwareAudioVoice vLeft{&dec.value(), 0.0, 1.0, 1.0f, false, false, -1.0f};
    mixSoftwareVoicesStereo(std::span<SoftwareAudioVoice>(&vLeft, 1u), 1.0f, outLeft.data(), 64u);

    std::vector<float> outRight(64u * 2u, 0.0f);
    SoftwareAudioVoice vRight{&dec.value(), 0.0, 1.0, 1.0f, false, false, 1.0f};
    mixSoftwareVoicesStereo(std::span<SoftwareAudioVoice>(&vRight, 1u), 1.0f, outRight.data(), 64u);

    std::vector<float> outCenter(64u * 2u, 0.0f);
    SoftwareAudioVoice vCenter{&dec.value(), 0.0, 1.0, 1.0f, false, false, 0.0f};
    mixSoftwareVoicesStereo(std::span<SoftwareAudioVoice>(&vCenter, 1u), 1.0f, outCenter.data(), 64u);

    float peakLeftOnHardLeft = 0.0f, peakRightOnHardLeft = 0.0f;
    float peakLeftOnHardRight = 0.0f, peakRightOnHardRight = 0.0f;
    for (std::size_t i = 0; i < 64u; ++i) {
      peakLeftOnHardLeft = std::max(peakLeftOnHardLeft, std::fabs(outLeft[i * 2u + 0u]));
      peakRightOnHardLeft = std::max(peakRightOnHardLeft, std::fabs(outLeft[i * 2u + 1u]));
      peakLeftOnHardRight = std::max(peakLeftOnHardRight, std::fabs(outRight[i * 2u + 0u]));
      peakRightOnHardRight = std::max(peakRightOnHardRight, std::fabs(outRight[i * 2u + 1u]));
      CHECK(outLeft[i * 2u + 0u] == Catch::Approx(outCenter[i * 2u + 0u]).margin(1e-6f));
      CHECK(outRight[i * 2u + 1u] == Catch::Approx(outCenter[i * 2u + 1u]).margin(1e-6f));
    }
    CHECK(peakLeftOnHardLeft > 0.05f);
    CHECK(peakRightOnHardLeft == 0.0f);
    CHECK(peakLeftOnHardRight == 0.0f);
    CHECK(peakRightOnHardRight > 0.05f);
  }

  // 3. AudioHost::playSfx validates non-finite pan and accepts clamped [-1, +1] panned playback cleanly.
  const auto monoWav = buildTestWav(1u, 1u, 24000u, 16u, 32u);
  AudioHost audio;
  const auto clip = audio.loadWavBytes(monoWav);
  REQUIRE(clip.has_value());
  CHECK(audio.setBusVolume(AudioBus::Master, 0.05f));
  CHECK(audio.playSfx(*clip, 0.5f, 1.0f, -0.75f));
  CHECK(audio.playSfx(*clip, 0.5f, 1.0f, 0.75f));
  CHECK(audio.playSfx(*clip, 0.5f, 1.0f, 0.0f));
  CHECK_FALSE(audio.playSfx(*clip, 0.5f, 1.0f, std::numeric_limits<float>::quiet_NaN()));
  CHECK_FALSE(audio.playSfx(*clip, 0.5f, 1.0f, std::numeric_limits<float>::infinity()));
  audio.shutdown();
}
