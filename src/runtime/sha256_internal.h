#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <string_view>

namespace atlantis::runtime::detail {

// Self-contained FIPS 180-4 SHA-256 (Spec 0327 / ADR 0361 D5; zero third-party crypto deps).
class Sha256 {
 public:
  Sha256() noexcept { reset(); }

  void reset() noexcept {
    state_ = {0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
              0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u};
    totalBits_ = 0;
    bufferLen_ = 0;
  }

  void update(const std::uint8_t* data, std::size_t size) noexcept {
    if (size == 0 || data == nullptr) return;
    totalBits_ += static_cast<std::uint64_t>(size) * 8u;
    std::size_t offset = 0;
    if (bufferLen_ > 0) {
      const std::size_t take = (64u - bufferLen_ < size) ? (64u - bufferLen_) : size;
      std::memcpy(buffer_.data() + bufferLen_, data, take);
      bufferLen_ += take;
      offset += take;
      if (bufferLen_ == 64u) {
        compress(buffer_.data());
        bufferLen_ = 0;
      }
    }
    while (offset + 64u <= size) {
      compress(data + offset);
      offset += 64u;
    }
    if (offset < size) {
      bufferLen_ = size - offset;
      std::memcpy(buffer_.data(), data + offset, bufferLen_);
    }
  }

  void update(std::string_view bytes) noexcept {
    update(reinterpret_cast<const std::uint8_t*>(bytes.data()), bytes.size());
  }

  [[nodiscard]] std::array<std::uint8_t, 32> finalize() noexcept {
    buffer_[bufferLen_++] = 0x80u;
    if (bufferLen_ > 56u) {
      while (bufferLen_ < 64u) buffer_[bufferLen_++] = 0u;
      compress(buffer_.data());
      bufferLen_ = 0;
    }
    while (bufferLen_ < 56u) buffer_[bufferLen_++] = 0u;
    for (int i = 7; i >= 0; --i) {
      buffer_[bufferLen_++] = static_cast<std::uint8_t>((totalBits_ >> (i * 8)) & 0xffu);
    }
    compress(buffer_.data());

    std::array<std::uint8_t, 32> out{};
    for (std::size_t i = 0; i < 8u; ++i) {
      out[i * 4u + 0u] = static_cast<std::uint8_t>((state_[i] >> 24u) & 0xffu);
      out[i * 4u + 1u] = static_cast<std::uint8_t>((state_[i] >> 16u) & 0xffu);
      out[i * 4u + 2u] = static_cast<std::uint8_t>((state_[i] >> 8u) & 0xffu);
      out[i * 4u + 3u] = static_cast<std::uint8_t>(state_[i] & 0xffu);
    }
    return out;
  }

 private:
  static constexpr std::uint32_t rotr(std::uint32_t v, unsigned n) noexcept { return (v >> n) | (v << (32u - n)); }

  void compress(const std::uint8_t block[64]) noexcept {
    static constexpr std::array<std::uint32_t, 64> kK = {
        0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
        0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
        0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
        0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
        0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
        0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
        0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
        0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u};

    std::array<std::uint32_t, 64> w{};
    for (std::size_t i = 0; i < 16u; ++i) {
      w[i] = (static_cast<std::uint32_t>(block[i * 4u + 0u]) << 24u) |
             (static_cast<std::uint32_t>(block[i * 4u + 1u]) << 16u) |
             (static_cast<std::uint32_t>(block[i * 4u + 2u]) << 8u) |
             static_cast<std::uint32_t>(block[i * 4u + 3u]);
    }
    for (std::size_t i = 16u; i < 64u; ++i) {
      const std::uint32_t s0 = rotr(w[i - 15u], 7u) ^ rotr(w[i - 15u], 18u) ^ (w[i - 15u] >> 3u);
      const std::uint32_t s1 = rotr(w[i - 2u], 17u) ^ rotr(w[i - 2u], 19u) ^ (w[i - 2u] >> 10u);
      w[i] = w[i - 16u] + s0 + w[i - 7u] + s1;
    }

    std::uint32_t a = state_[0], b = state_[1], c = state_[2], d = state_[3];
    std::uint32_t e = state_[4], f = state_[5], g = state_[6], h = state_[7];
    for (std::size_t i = 0; i < 64u; ++i) {
      const std::uint32_t s1 = rotr(e, 6u) ^ rotr(e, 11u) ^ rotr(e, 25u);
      const std::uint32_t ch = (e & f) ^ ((~e) & g);
      const std::uint32_t t1 = h + s1 + ch + kK[i] + w[i];
      const std::uint32_t s0 = rotr(a, 2u) ^ rotr(a, 13u) ^ rotr(a, 22u);
      const std::uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
      const std::uint32_t t2 = s0 + maj;
      h = g; g = f; f = e; e = d + t1;
      d = c; c = b; b = a; a = t1 + t2;
    }
    state_[0] += a; state_[1] += b; state_[2] += c; state_[3] += d;
    state_[4] += e; state_[5] += f; state_[6] += g; state_[7] += h;
  }

  std::array<std::uint32_t, 8> state_{};
  std::uint64_t totalBits_ = 0;
  std::array<std::uint8_t, 64> buffer_{};
  std::size_t bufferLen_ = 0;
};

[[nodiscard]] inline std::string sha256Hex(std::string_view bytes) {
  Sha256 hasher;
  hasher.update(bytes);
  const auto digest = hasher.finalize();
  std::string hex;
  hex.reserve(64);
  constexpr char kDigits[] = "0123456789abcdef";
  for (const std::uint8_t byte : digest) {
    hex.push_back(kDigits[byte >> 4u]);
    hex.push_back(kDigits[byte & 0x0fu]);
  }
  return hex;
}

}  // namespace atlantis::runtime::detail
