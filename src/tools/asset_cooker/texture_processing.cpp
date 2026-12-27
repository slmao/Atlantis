#include "texture_processing.h"

#include <atlantis/asset_system/texture_artifact.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <thread>
#include <vector>

#if defined(_MSC_VER)
#pragma warning(push, 0)
#endif
#include <astcenc.h>
#include <bc7enc.h>
#if defined(_MSC_VER)
#pragma warning(pop)
#endif

namespace atlantis::tools::asset_cooker {

namespace {

using atlantis::asset_system::TextureColorSpace;
using atlantis::asset_system::TextureDataLayout;
using atlantis::asset_system::TextureMipLevel;

[[nodiscard]] float srgbByteToLinear(std::uint8_t byte) noexcept {
  static const std::array<float, 256> kTable = [] {
    std::array<float, 256> t{};
    for (std::size_t i = 0; i < 256; ++i) {
      const double s = static_cast<double>(i) / 255.0;
      const double lin = (s <= 0.04045) ? (s / 12.92) : std::pow((s + 0.055) / 1.055, 2.4);
      t[i] = static_cast<float>(lin);
    }
    return t;
  }();
  return kTable[byte];
}

[[nodiscard]] std::uint8_t linearToSrgbByte(float lin) noexcept {
  const float c = std::clamp(lin, 0.0f, 1.0f);
  const float s = (c <= 0.0031308f) ? (c * 12.92f) : (1.055f * std::pow(c, 1.0f / 2.4f) - 0.055f);
  return static_cast<std::uint8_t>(std::clamp(std::lround(s * 255.0f), 0L, 255L));
}

[[nodiscard]] std::uint8_t floatToUnormByte(float v) noexcept {
  const float c = std::clamp(v, 0.0f, 1.0f);
  return static_cast<std::uint8_t>(std::clamp(std::lround(c * 255.0f), 0L, 255L));
}

[[nodiscard]] std::uint32_t resolveWorkerCount(std::uint32_t requested, std::size_t workItems) noexcept {
  if (workItems <= 1) return 1U;
  std::uint32_t count = requested;
  if (count == 0U) {
    const unsigned hw = std::thread::hardware_concurrency();
    count = hw == 0U ? 1U : static_cast<std::uint32_t>(hw);
  }
  return static_cast<std::uint32_t>(std::min<std::size_t>(std::max(1U, count), workItems));
}

// Polyphase 2-tap (even) or 3-tap (odd) 1D box weights preserving total energy for NPOT halving.
struct Tap1D {
  std::uint32_t idx[3]{0, 0, 0};
  float weight[3]{1.0f, 0.0f, 0.0f};
  int count = 1;
};

[[nodiscard]] Tap1D buildBoxTap(std::uint32_t dstCoord, std::uint32_t srcLen, std::uint32_t dstLen) noexcept {
  Tap1D tap;
  if (srcLen <= 1U) {
    tap.idx[0] = 0U;
    tap.weight[0] = 1.0f;
    tap.count = 1;
    return tap;
  }
  if ((srcLen & 1U) == 0U) {
    tap.idx[0] = dstCoord * 2U;
    tap.idx[1] = std::min(dstCoord * 2U + 1U, srcLen - 1U);
    tap.weight[0] = 0.5f;
    tap.weight[1] = 0.5f;
    tap.count = 2;
    return tap;
  }
  // Odd srcLen = 2 * dstLen + 1: exact area-weighted 3-tap polyphase box filter.
  const float invSrc = 1.0f / static_cast<float>(srcLen);
  tap.idx[0] = dstCoord * 2U;
  tap.idx[1] = std::min(dstCoord * 2U + 1U, srcLen - 1U);
  tap.idx[2] = std::min(dstCoord * 2U + 2U, srcLen - 1U);
  tap.weight[0] = static_cast<float>(dstLen - dstCoord) * invSrc;
  tap.weight[1] = static_cast<float>(dstLen) * invSrc;
  tap.weight[2] = static_cast<float>(dstCoord + 1U) * invSrc;
  tap.count = 3;
  return tap;
}

void downsampleLevel(const std::uint8_t* src, std::uint32_t srcW, std::uint32_t srcH, std::uint8_t* dst,
                     std::uint32_t dstW, std::uint32_t dstH, TextureColorSpace colorSpace, TextureUsage usage) {
  const bool isSrgb = (colorSpace == TextureColorSpace::Srgb);
  const bool isNormal = (!isSrgb && usage == TextureUsage::Normal);

  for (std::uint32_t y = 0; y < dstH; ++y) {
    const Tap1D ty = buildBoxTap(y, srcH, dstH);
    for (std::uint32_t x = 0; x < dstW; ++x) {
      const Tap1D tx = buildBoxTap(x, srcW, dstW);
      float r = 0.0f;
      float g = 0.0f;
      float b = 0.0f;
      float a = 0.0f;
      float wSum = 0.0f;
      for (int iy = 0; iy < ty.count; ++iy) {
        const std::size_t rowOff = static_cast<std::size_t>(ty.idx[iy]) * srcW;
        for (int ix = 0; ix < tx.count; ++ix) {
          const float w = ty.weight[iy] * tx.weight[ix];
          const std::uint8_t* px = src + (rowOff + tx.idx[ix]) * 4U;
          if (isSrgb) {
            r += w * srgbByteToLinear(px[0]);
            g += w * srgbByteToLinear(px[1]);
            b += w * srgbByteToLinear(px[2]);
            a += w * (static_cast<float>(px[3]) / 255.0f);
          } else if (isNormal) {
            r += w * (static_cast<float>(px[0]) / 255.0f * 2.0f - 1.0f);
            g += w * (static_cast<float>(px[1]) / 255.0f * 2.0f - 1.0f);
            b += w * (static_cast<float>(px[2]) / 255.0f * 2.0f - 1.0f);
            a += w * (static_cast<float>(px[3]) / 255.0f);
          } else {
            r += w * (static_cast<float>(px[0]) / 255.0f);
            g += w * (static_cast<float>(px[1]) / 255.0f);
            b += w * (static_cast<float>(px[2]) / 255.0f);
            a += w * (static_cast<float>(px[3]) / 255.0f);
          }
          wSum += w;
        }
      }
      const float invW = wSum > 0.0f ? (1.0f / wSum) : 1.0f;
      r *= invW;
      g *= invW;
      b *= invW;
      a *= invW;

      std::uint8_t* out = dst + (static_cast<std::size_t>(y) * dstW + x) * 4U;
      if (isSrgb) {
        out[0] = linearToSrgbByte(r);
        out[1] = linearToSrgbByte(g);
        out[2] = linearToSrgbByte(b);
        out[3] = floatToUnormByte(a);
      } else if (isNormal) {
        const float len = std::sqrt(r * r + g * g + b * b);
        if (len > 1e-6f) {
          r /= len;
          g /= len;
          b /= len;
        } else {
          r = 0.0f;
          g = 0.0f;
          b = 1.0f;
        }
        out[0] = floatToUnormByte(r * 0.5f + 0.5f);
        out[1] = floatToUnormByte(g * 0.5f + 0.5f);
        out[2] = floatToUnormByte(b * 0.5f + 0.5f);
        out[3] = floatToUnormByte(a);
      } else {
        out[0] = floatToUnormByte(r);
        out[1] = floatToUnormByte(g);
        out[2] = floatToUnormByte(b);
        out[3] = floatToUnormByte(a);
      }
    }
  }
}

}  // namespace

atlantis::Result<TextureTargetFormat, std::string> resolveTextureTargetFormat(std::string_view textureFormat,
                                                                              std::string_view targetPlatform) {
  using R = atlantis::Result<TextureTargetFormat, std::string>;
  if (textureFormat.empty() || textureFormat == "rgba8" || textureFormat == "none") {
    return R::Ok(TextureTargetFormat::Rgba8);
  }
  if (textureFormat == "bc7") return R::Ok(TextureTargetFormat::Bc7);
  if (textureFormat == "astc4x4") return R::Ok(TextureTargetFormat::Astc4x4);
  if (textureFormat == "auto") {
    if (targetPlatform.empty() || targetPlatform == "windows" || targetPlatform == "linux") {
      return R::Ok(TextureTargetFormat::Bc7);
    }
    if (targetPlatform == "android" || targetPlatform == "macos" || targetPlatform == "ios") {
      return R::Ok(TextureTargetFormat::Astc4x4);
    }
    return R::Err("unrecognized --target-platform value: " + std::string(targetPlatform));
  }
  return R::Err("unrecognized --texture-format value: " + std::string(textureFormat));
}

MipChainRgba8 generateMipChainRgba8(const std::uint8_t* baseRgba8, std::uint32_t width, std::uint32_t height,
                                    TextureColorSpace colorSpace, TextureUsage usage, bool generateMips) {
  MipChainRgba8 out;
  out.width = width;
  out.height = height;
  if (width == 0U || height == 0U || baseRgba8 == nullptr) {
    out.mipCount = 0U;
    return out;
  }
  out.mipCount = generateMips ? atlantis::asset_system::fullMipChainLength(width, height) : 1U;
  const std::vector<TextureMipLevel> levels =
      atlantis::asset_system::textureMipLevels(width, height, TextureDataLayout::Rgba8, out.mipCount);
  const std::uint64_t totalBytes =
      atlantis::asset_system::textureMipChainByteCount(width, height, TextureDataLayout::Rgba8, out.mipCount);
  out.bytes.resize(static_cast<std::size_t>(totalBytes));
  std::memcpy(out.bytes.data(), baseRgba8, static_cast<std::size_t>(levels[0].sizeBytes));

  for (std::uint32_t m = 1; m < out.mipCount; ++m) {
    const auto& prev = levels[m - 1];
    const auto& curr = levels[m];
    downsampleLevel(out.bytes.data() + prev.offsetBytes, prev.width, prev.height, out.bytes.data() + curr.offsetBytes,
                    curr.width, curr.height, colorSpace, usage);
  }
  return out;
}

std::vector<std::uint8_t> encodeBc7MipChain(const MipChainRgba8& chain, TextureColorSpace colorSpace,
                                            TextureUsage usage, std::uint32_t threadCount) {
  static std::once_flag initOnce;
  std::call_once(initOnce, [] { bc7enc_compress_block_init(); });

  bc7enc_compress_block_params params{};
  bc7enc_compress_block_params_init(&params);
  params.m_uber_level = 1;
  if (colorSpace == TextureColorSpace::Srgb && usage == TextureUsage::Color) {
    bc7enc_compress_block_params_init_perceptual_weights(&params);
  } else {
    bc7enc_compress_block_params_init_linear_weights(&params);
  }

  const auto rgbaLevels =
      atlantis::asset_system::textureMipLevels(chain.width, chain.height, TextureDataLayout::Rgba8, chain.mipCount);
  const auto bc7Levels =
      atlantis::asset_system::textureMipLevels(chain.width, chain.height, TextureDataLayout::Bc7, chain.mipCount);
  const std::uint64_t totalOut =
      atlantis::asset_system::textureMipChainByteCount(chain.width, chain.height, TextureDataLayout::Bc7, chain.mipCount);
  std::vector<std::uint8_t> encoded(static_cast<std::size_t>(totalOut));

  for (std::uint32_t m = 0; m < chain.mipCount; ++m) {
    const std::uint32_t mw = rgbaLevels[m].width;
    const std::uint32_t mh = rgbaLevels[m].height;
    const std::uint32_t blocksX = (mw + 3U) / 4U;
    const std::uint32_t blocksY = (mh + 3U) / 4U;
    const std::size_t totalBlocks = static_cast<std::size_t>(blocksX) * blocksY;
    const std::uint8_t* srcLevel = chain.bytes.data() + rgbaLevels[m].offsetBytes;
    std::uint8_t* dstLevel = encoded.data() + bc7Levels[m].offsetBytes;

    const auto encodeRange = [&](std::size_t beginBlock, std::size_t endBlock) {
      std::array<std::uint8_t, 64> blockPixels{};
      for (std::size_t blk = beginBlock; blk < endBlock; ++blk) {
        const std::uint32_t bx = static_cast<std::uint32_t>(blk % blocksX);
        const std::uint32_t by = static_cast<std::uint32_t>(blk / blocksX);
        for (std::uint32_t py = 0; py < 4U; ++py) {
          const std::uint32_t sy = std::min(by * 4U + py, mh - 1U);
          for (std::uint32_t px = 0; px < 4U; ++px) {
            const std::uint32_t sx = std::min(bx * 4U + px, mw - 1U);
            const std::uint8_t* s = srcLevel + (static_cast<std::size_t>(sy) * mw + sx) * 4U;
            std::uint8_t* d = blockPixels.data() + (py * 4U + px) * 4U;
            d[0] = s[0];
            d[1] = s[1];
            d[2] = s[2];
            d[3] = s[3];
          }
        }
        bc7enc_compress_block(dstLevel + blk * 16U, blockPixels.data(), &params);
      }
    };

    const std::uint32_t workers = resolveWorkerCount(threadCount, totalBlocks);
    if (workers <= 1U || totalBlocks < 64U) {
      encodeRange(0U, totalBlocks);
    } else {
      std::vector<std::thread> threads;
      threads.reserve(workers - 1U);
      const std::size_t chunk = (totalBlocks + workers - 1U) / workers;
      for (std::uint32_t t = 1U; t < workers; ++t) {
        const std::size_t b = static_cast<std::size_t>(t) * chunk;
        const std::size_t e = std::min(totalBlocks, b + chunk);
        if (b < e) threads.emplace_back(encodeRange, b, e);
      }
      encodeRange(0U, std::min(totalBlocks, chunk));
      for (auto& th : threads) th.join();
    }
  }
  return encoded;
}

atlantis::Result<std::vector<std::uint8_t>, std::string> encodeAstc4x4MipChain(const MipChainRgba8& chain,
                                                                               TextureColorSpace colorSpace,
                                                                               TextureUsage /*usage*/,
                                                                               std::uint32_t threadCount) {
  using R = atlantis::Result<std::vector<std::uint8_t>, std::string>;

  const auto rgbaLevels =
      atlantis::asset_system::textureMipLevels(chain.width, chain.height, TextureDataLayout::Rgba8, chain.mipCount);
  const auto astcLevels =
      atlantis::asset_system::textureMipLevels(chain.width, chain.height, TextureDataLayout::Astc4x4, chain.mipCount);
  const std::uint64_t totalOut = atlantis::asset_system::textureMipChainByteCount(
      chain.width, chain.height, TextureDataLayout::Astc4x4, chain.mipCount);
  std::vector<std::uint8_t> encoded(static_cast<std::size_t>(totalOut));

  const astcenc_profile profile =
      (colorSpace == TextureColorSpace::Srgb) ? ASTCENC_PRF_LDR_SRGB : ASTCENC_PRF_LDR;
  astcenc_config config{};
  const astcenc_error cfgErr = astcenc_config_init(profile, 4U, 4U, 1U, ASTCENC_PRE_MEDIUM, 0U, &config);
  if (cfgErr != ASTCENC_SUCCESS) {
    return R::Err(std::string("astcenc_config_init failed: ") + astcenc_get_error_string(cfgErr));
  }

  const std::size_t baseBlocks = static_cast<std::size_t>((chain.width + 3U) / 4U) * ((chain.height + 3U) / 4U);
  const std::uint32_t workers = resolveWorkerCount(threadCount, baseBlocks);

  astcenc_context* context = nullptr;
  const astcenc_error ctxErr = astcenc_context_alloc(&config, workers, &context, nullptr);
  if (ctxErr != ASTCENC_SUCCESS || context == nullptr) {
    return R::Err(std::string("astcenc_context_alloc failed: ") + astcenc_get_error_string(ctxErr));
  }
  struct ContextGuard {
    astcenc_context* ptr = nullptr;
    ~ContextGuard() {
      if (ptr != nullptr) astcenc_context_free(ptr);
    }
  } guard{context};

  const astcenc_swizzle swizzle{ASTCENC_SWZ_R, ASTCENC_SWZ_G, ASTCENC_SWZ_B, ASTCENC_SWZ_A};
  for (std::uint32_t m = 0; m < chain.mipCount; ++m) {
    void* slicePtr = const_cast<std::uint8_t*>(chain.bytes.data() + rgbaLevels[m].offsetBytes);
    astcenc_image image{};
    image.dim_x = rgbaLevels[m].width;
    image.dim_y = rgbaLevels[m].height;
    image.dim_z = 1U;
    image.data_type = ASTCENC_TYPE_U8;
    image.data = &slicePtr;

    std::uint8_t* dstPtr = encoded.data() + astcLevels[m].offsetBytes;
    const std::size_t dstBytes = static_cast<std::size_t>(astcLevels[m].sizeBytes);

    std::atomic<astcenc_error> firstErr{ASTCENC_SUCCESS};
    const auto workerFn = [&](std::uint32_t tid) {
      const astcenc_error err = astcenc_compress_image(context, &image, &swizzle, dstPtr, dstBytes, tid);
      if (err != ASTCENC_SUCCESS) {
        astcenc_error expected = ASTCENC_SUCCESS;
        firstErr.compare_exchange_strong(expected, err);
      }
    };

    if (workers <= 1U) {
      workerFn(0U);
    } else {
      std::vector<std::thread> threads;
      threads.reserve(workers - 1U);
      for (std::uint32_t t = 1U; t < workers; ++t) threads.emplace_back(workerFn, t);
      workerFn(0U);
      for (auto& th : threads) th.join();
    }

    const astcenc_error levelErr = firstErr.load();
    if (levelErr != ASTCENC_SUCCESS) {
      return R::Err(std::string("astcenc_compress_image failed: ") + astcenc_get_error_string(levelErr));
    }
    const astcenc_error resetErr = astcenc_compress_reset(context);
    if (resetErr != ASTCENC_SUCCESS) {
      return R::Err(std::string("astcenc_compress_reset failed: ") + astcenc_get_error_string(resetErr));
    }
  }

  return R::Ok(std::move(encoded));
}

}  // namespace atlantis::tools::asset_cooker
