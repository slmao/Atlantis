#include <atlantis/runtime/hud_host.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/scene_render_pipeline.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>

namespace atlantis::runtime {

namespace {

// Compact clean-room 8x8 monochrome bitmap glyphs for printable ASCII 0x20..0x7F (MSB = leftmost pixel).
constexpr std::uint8_t kFont8x8[96][8] = {
    {0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00},  // 0x20 ' '
    {0x18, 0x18, 0x18, 0x18, 0x18, 0x00, 0x18, 0x00},  // 0x21 '!'
    {0x66, 0x66, 0x24, 0x00, 0x00, 0x00, 0x00, 0x00},  // 0x22 '"'
    {0x36, 0x36, 0x7F, 0x36, 0x7F, 0x36, 0x36, 0x00},  // 0x23 '#'
    {0x18, 0x3E, 0x60, 0x3C, 0x06, 0x7C, 0x18, 0x00},  // 0x24 '$'
    {0x62, 0x64, 0x08, 0x10, 0x26, 0x46, 0x00, 0x00},  // 0x25 '%'
    {0x38, 0x44, 0x38, 0x76, 0x4C, 0x44, 0x3A, 0x00},  // 0x26 '&'
    {0x18, 0x18, 0x30, 0x00, 0x00, 0x00, 0x00, 0x00},  // 0x27 '''
    {0x0C, 0x18, 0x30, 0x30, 0x30, 0x18, 0x0C, 0x00},  // 0x28 '('
    {0x30, 0x18, 0x0C, 0x0C, 0x0C, 0x18, 0x30, 0x00},  // 0x29 ')'
    {0x00, 0x66, 0x3C, 0xFF, 0x3C, 0x66, 0x00, 0x00},  // 0x2A '*'
    {0x00, 0x18, 0x18, 0x7E, 0x18, 0x18, 0x00, 0x00},  // 0x2B '+'
    {0x00, 0x00, 0x00, 0x00, 0x00, 0x18, 0x18, 0x30},  // 0x2C ','
    {0x00, 0x00, 0x00, 0x7E, 0x00, 0x00, 0x00, 0x00},  // 0x2D '-'
    {0x00, 0x00, 0x00, 0x00, 0x00, 0x18, 0x18, 0x00},  // 0x2E '.'
    {0x02, 0x06, 0x0C, 0x18, 0x30, 0x60, 0x40, 0x00},  // 0x2F '/'
    {0x3C, 0x66, 0x6E, 0x76, 0x66, 0x66, 0x3C, 0x00},  // 0x30 '0'
    {0x18, 0x38, 0x18, 0x18, 0x18, 0x18, 0x7E, 0x00},  // 0x31 '1'
    {0x3C, 0x66, 0x06, 0x1C, 0x30, 0x60, 0x7E, 0x00},  // 0x32 '2'
    {0x3C, 0x66, 0x06, 0x1C, 0x06, 0x66, 0x3C, 0x00},  // 0x33 '3'
    {0x0C, 0x1C, 0x3C, 0x6C, 0x7E, 0x0C, 0x0C, 0x00},  // 0x34 '4'
    {0x7E, 0x60, 0x7C, 0x06, 0x06, 0x66, 0x3C, 0x00},  // 0x35 '5'
    {0x3C, 0x60, 0x7C, 0x66, 0x66, 0x66, 0x3C, 0x00},  // 0x36 '6'
    {0x7E, 0x06, 0x0C, 0x18, 0x30, 0x30, 0x30, 0x00},  // 0x37 '7'
    {0x3C, 0x66, 0x66, 0x3C, 0x66, 0x66, 0x3C, 0x00},  // 0x38 '8'
    {0x3C, 0x66, 0x66, 0x3E, 0x06, 0x0C, 0x38, 0x00},  // 0x39 '9'
    {0x00, 0x18, 0x18, 0x00, 0x18, 0x18, 0x00, 0x00},  // 0x3A ':'
    {0x00, 0x18, 0x18, 0x00, 0x18, 0x18, 0x30, 0x00},  // 0x3B ';'
    {0x0C, 0x18, 0x30, 0x60, 0x30, 0x18, 0x0C, 0x00},  // 0x3C '<'
    {0x00, 0x00, 0x7E, 0x00, 0x7E, 0x00, 0x00, 0x00},  // 0x3D '='
    {0x30, 0x18, 0x0C, 0x06, 0x0C, 0x18, 0x30, 0x00},  // 0x3E '>'
    {0x3C, 0x66, 0x0C, 0x18, 0x18, 0x00, 0x18, 0x00},  // 0x3F '?'
    {0x3C, 0x66, 0x6E, 0x6E, 0x60, 0x62, 0x3C, 0x00},  // 0x40 '@'
    {0x18, 0x3C, 0x66, 0x7E, 0x66, 0x66, 0x66, 0x00},  // 0x41 'A'
    {0x7C, 0x66, 0x66, 0x7C, 0x66, 0x66, 0x7C, 0x00},  // 0x42 'B'
    {0x3C, 0x66, 0x60, 0x60, 0x60, 0x66, 0x3C, 0x00},  // 0x43 'C'
    {0x78, 0x6C, 0x66, 0x66, 0x66, 0x6C, 0x78, 0x00},  // 0x44 'D'
    {0x7E, 0x60, 0x60, 0x7C, 0x60, 0x60, 0x7E, 0x00},  // 0x45 'E'
    {0x7E, 0x60, 0x60, 0x7C, 0x60, 0x60, 0x60, 0x00},  // 0x46 'F'
    {0x3C, 0x66, 0x60, 0x6E, 0x66, 0x66, 0x3E, 0x00},  // 0x47 'G'
    {0x66, 0x66, 0x66, 0x7E, 0x66, 0x66, 0x66, 0x00},  // 0x48 'H'
    {0x3C, 0x18, 0x18, 0x18, 0x18, 0x18, 0x3C, 0x00},  // 0x49 'I'
    {0x1E, 0x0C, 0x0C, 0x0C, 0x6C, 0x6C, 0x38, 0x00},  // 0x4A 'J'
    {0x66, 0x6C, 0x78, 0x70, 0x78, 0x6C, 0x66, 0x00},  // 0x4B 'K'
    {0x60, 0x60, 0x60, 0x60, 0x60, 0x60, 0x7E, 0x00},  // 0x4C 'L'
    {0x63, 0x77, 0x7F, 0x6B, 0x63, 0x63, 0x63, 0x00},  // 0x4D 'M'
    {0x66, 0x76, 0x7E, 0x7E, 0x6E, 0x66, 0x66, 0x00},  // 0x4E 'N'
    {0x3C, 0x66, 0x66, 0x66, 0x66, 0x66, 0x3C, 0x00},  // 0x4F 'O'
    {0x7C, 0x66, 0x66, 0x7C, 0x60, 0x60, 0x60, 0x00},  // 0x50 'P'
    {0x3C, 0x66, 0x66, 0x66, 0x6A, 0x6C, 0x36, 0x00},  // 0x51 'Q'
    {0x7C, 0x66, 0x66, 0x7C, 0x6C, 0x66, 0x66, 0x00},  // 0x52 'R'
    {0x3C, 0x66, 0x60, 0x3C, 0x06, 0x66, 0x3C, 0x00},  // 0x53 'S'
    {0x7E, 0x18, 0x18, 0x18, 0x18, 0x18, 0x18, 0x00},  // 0x54 'T'
    {0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x3C, 0x00},  // 0x55 'U'
    {0x66, 0x66, 0x66, 0x66, 0x66, 0x3C, 0x18, 0x00},  // 0x56 'V'
    {0x63, 0x63, 0x63, 0x6B, 0x7F, 0x77, 0x63, 0x00},  // 0x57 'W'
    {0x66, 0x66, 0x3C, 0x18, 0x3C, 0x66, 0x66, 0x00},  // 0x58 'X'
    {0x66, 0x66, 0x66, 0x3C, 0x18, 0x18, 0x18, 0x00},  // 0x59 'Y'
    {0x7E, 0x06, 0x0C, 0x18, 0x30, 0x60, 0x7E, 0x00},  // 0x5A 'Z'
    {0x3C, 0x30, 0x30, 0x30, 0x30, 0x30, 0x3C, 0x00},  // 0x5B '['
    {0x40, 0x60, 0x30, 0x18, 0x0C, 0x06, 0x02, 0x00},  // 0x5C '\'
    {0x3C, 0x0C, 0x0C, 0x0C, 0x0C, 0x0C, 0x3C, 0x00},  // 0x5D ']'
    {0x18, 0x3C, 0x66, 0x00, 0x00, 0x00, 0x00, 0x00},  // 0x5E '^'
    {0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x7E, 0x00},  // 0x5F '_'
    {0x30, 0x18, 0x0C, 0x00, 0x00, 0x00, 0x00, 0x00},  // 0x60 '`'
    {0x00, 0x00, 0x3C, 0x06, 0x3E, 0x66, 0x3E, 0x00},  // 0x61 'a'
    {0x60, 0x60, 0x7C, 0x66, 0x66, 0x66, 0x7C, 0x00},  // 0x62 'b'
    {0x00, 0x00, 0x3C, 0x60, 0x60, 0x66, 0x3C, 0x00},  // 0x63 'c'
    {0x06, 0x06, 0x3E, 0x66, 0x66, 0x66, 0x3E, 0x00},  // 0x64 'd'
    {0x00, 0x00, 0x3C, 0x66, 0x7E, 0x60, 0x3C, 0x00},  // 0x65 'e'
    {0x1C, 0x30, 0x7C, 0x30, 0x30, 0x30, 0x30, 0x00},  // 0x66 'f'
    {0x00, 0x00, 0x3E, 0x66, 0x66, 0x3E, 0x06, 0x3C},  // 0x67 'g'
    {0x60, 0x60, 0x7C, 0x66, 0x66, 0x66, 0x66, 0x00},  // 0x68 'h'
    {0x18, 0x00, 0x38, 0x18, 0x18, 0x18, 0x3C, 0x00},  // 0x69 'i'
    {0x0C, 0x00, 0x1C, 0x0C, 0x0C, 0x0C, 0x6C, 0x38},  // 0x6A 'j'
    {0x60, 0x60, 0x66, 0x6C, 0x78, 0x6C, 0x66, 0x00},  // 0x6B 'k'
    {0x38, 0x18, 0x18, 0x18, 0x18, 0x18, 0x3C, 0x00},  // 0x6C 'l'
    {0x00, 0x00, 0x76, 0x7F, 0x6B, 0x63, 0x63, 0x00},  // 0x6D 'm'
    {0x00, 0x00, 0x7C, 0x66, 0x66, 0x66, 0x66, 0x00},  // 0x6E 'n'
    {0x00, 0x00, 0x3C, 0x66, 0x66, 0x66, 0x3C, 0x00},  // 0x6F 'o'
    {0x00, 0x00, 0x7C, 0x66, 0x66, 0x7C, 0x60, 0x60},  // 0x70 'p'
    {0x00, 0x00, 0x3E, 0x66, 0x66, 0x3E, 0x06, 0x06},  // 0x71 'q'
    {0x00, 0x00, 0x7C, 0x66, 0x60, 0x60, 0x60, 0x00},  // 0x72 'r'
    {0x00, 0x00, 0x3E, 0x60, 0x3C, 0x06, 0x7C, 0x00},  // 0x73 's'
    {0x30, 0x30, 0x7C, 0x30, 0x30, 0x34, 0x18, 0x00},  // 0x74 't'
    {0x00, 0x00, 0x66, 0x66, 0x66, 0x66, 0x3E, 0x00},  // 0x75 'u'
    {0x00, 0x00, 0x66, 0x66, 0x66, 0x3C, 0x18, 0x00},  // 0x76 'v'
    {0x00, 0x00, 0x63, 0x6B, 0x7F, 0x77, 0x63, 0x00},  // 0x77 'w'
    {0x00, 0x00, 0x66, 0x3C, 0x18, 0x3C, 0x66, 0x00},  // 0x78 'x'
    {0x00, 0x00, 0x66, 0x66, 0x66, 0x3E, 0x06, 0x3C},  // 0x79 'y'
    {0x00, 0x00, 0x7E, 0x0C, 0x18, 0x30, 0x7E, 0x00},  // 0x7A 'z'
    {0x0E, 0x18, 0x18, 0x70, 0x18, 0x18, 0x0E, 0x00},  // 0x7B '{'
    {0x18, 0x18, 0x18, 0x00, 0x18, 0x18, 0x18, 0x00},  // 0x7C '|'
    {0x70, 0x18, 0x18, 0x0E, 0x18, 0x18, 0x70, 0x00},  // 0x7D '}'
    {0x36, 0x6C, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00},  // 0x7E '~'
    {0x7E, 0x7E, 0x7E, 0x7E, 0x7E, 0x7E, 0x7E, 0x00},  // 0x7F block
};

constexpr float kWhiteU = 4.0f / static_cast<float>(HudHost::kAtlasWidth);
constexpr float kWhiteV = 60.0f / static_cast<float>(HudHost::kAtlasHeight);

[[nodiscard]] std::vector<std::uint32_t> loadSpirvWords(const std::string& path) {
  if (path.empty()) return {};
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in.is_open()) return {};
  const std::streamoff size = in.tellg();
  if (size <= 0 || (size % 4) != 0) return {};
  in.seekg(0, std::ios::beg);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size / 4));
  if (!in.read(reinterpret_cast<char*>(words.data()), size)) return {};
  return words;
}

void appendQuad(atlantis::renderer::UiDrawList& list, float x0, float y0, float x1, float y1,
                float u0, float v0, float u1, float v1, const std::array<float, 4>& rgba) {
  const auto base = static_cast<std::uint32_t>(list.vertices.size());
  list.vertices.push_back({x0, y0, u0, v0, rgba[0], rgba[1], rgba[2], rgba[3]});
  list.vertices.push_back({x1, y0, u1, v0, rgba[0], rgba[1], rgba[2], rgba[3]});
  list.vertices.push_back({x1, y1, u1, v1, rgba[0], rgba[1], rgba[2], rgba[3]});
  list.vertices.push_back({x0, y1, u0, v1, rgba[0], rgba[1], rgba[2], rgba[3]});
  list.indices.push_back(base + 0);
  list.indices.push_back(base + 1);
  list.indices.push_back(base + 2);
  list.indices.push_back(base + 0);
  list.indices.push_back(base + 2);
  list.indices.push_back(base + 3);
}

}  // namespace

void HudHost::setShaderPaths(std::string vertexSpirvPath, std::string fragmentSpirvPath) {
  vertexSpirvPath_ = std::move(vertexSpirvPath);
  fragmentSpirvPath_ = std::move(fragmentSpirvPath);
}

void HudHost::setCommands(std::vector<HudCommand> commands) {
  if (commands.size() > kMaxCommands) commands.resize(kMaxCommands);
  commands_ = std::move(commands);
}

std::vector<std::uint8_t> HudHost::buildFontAtlasRgba8() {
  std::vector<std::uint8_t> rgba(static_cast<std::size_t>(kAtlasWidth) * kAtlasHeight * 4u, 0u);
  for (std::uint32_t g = 0; g < 96u; ++g) {
    const std::uint32_t gx = (g % 16u) * 8u;
    const std::uint32_t gy = (g / 16u) * 8u;
    for (std::uint32_t row = 0; row < 8u; ++row) {
      const std::uint8_t bits = kFont8x8[g][row];
      for (std::uint32_t col = 0; col < 8u; ++col) {
        if ((bits & (0x80u >> col)) == 0u) continue;
        const std::size_t idx = (static_cast<std::size_t>(gy + row) * kAtlasWidth + (gx + col)) * 4u;
        rgba[idx + 0] = 255u;
        rgba[idx + 1] = 255u;
        rgba[idx + 2] = 255u;
        rgba[idx + 3] = 255u;
      }
    }
  }
  // Row 7, col 0 (x=0..7, y=56..63): solid white block for rectangles/bars/outlines.
  for (std::uint32_t y = 56u; y < 64u; ++y) {
    for (std::uint32_t x = 0u; x < 8u; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * kAtlasWidth + x) * 4u;
      rgba[idx + 0] = 255u;
      rgba[idx + 1] = 255u;
      rgba[idx + 2] = 255u;
      rgba[idx + 3] = 255u;
    }
  }
  return rgba;
}

void HudHost::buildDrawList(atlantis::rhi::Extent2D extent, atlantis::renderer::UiDrawList& outList) const {
  outList.vertices.clear();
  outList.indices.clear();
  outList.commands.clear();
  outList.display = extent;
  if (commands_.empty() || extent.width == 0 || extent.height == 0) return;

  constexpr float invW = 1.0f / static_cast<float>(kAtlasWidth);
  constexpr float invH = 1.0f / static_cast<float>(kAtlasHeight);

  for (const HudCommand& cmd : commands_) {
    if (cmd.color[3] <= 0.0f) continue;
    switch (cmd.kind) {
      case HudCommandKind::FilledRect: {
        if (cmd.w <= 0.0f || cmd.h <= 0.0f) break;
        appendQuad(outList, cmd.x, cmd.y, cmd.x + cmd.w, cmd.y + cmd.h, kWhiteU, kWhiteV, kWhiteU, kWhiteV, cmd.color);
        break;
      }
      case HudCommandKind::OutlineRect: {
        if (cmd.w <= 0.0f || cmd.h <= 0.0f) break;
        const float t = std::clamp(cmd.thicknessOrScale, 1.0f, std::min(cmd.w, cmd.h) * 0.5f);
        appendQuad(outList, cmd.x, cmd.y, cmd.x + cmd.w, cmd.y + t, kWhiteU, kWhiteV, kWhiteU, kWhiteV, cmd.color);
        appendQuad(outList, cmd.x, cmd.y + cmd.h - t, cmd.x + cmd.w, cmd.y + cmd.h, kWhiteU, kWhiteV, kWhiteU, kWhiteV, cmd.color);
        appendQuad(outList, cmd.x, cmd.y + t, cmd.x + t, cmd.y + cmd.h - t, kWhiteU, kWhiteV, kWhiteU, kWhiteV, cmd.color);
        appendQuad(outList, cmd.x + cmd.w - t, cmd.y + t, cmd.x + cmd.w, cmd.y + cmd.h - t, kWhiteU, kWhiteV, kWhiteU, kWhiteV, cmd.color);
        break;
      }
      case HudCommandKind::Text: {
        const float scale = std::clamp(cmd.thicknessOrScale, 1.0f, 16.0f);
        const float cell = 8.0f * scale;
        float penX = cmd.x;
        float penY = cmd.y;
        for (const unsigned char ch : cmd.text) {
          if (ch == '\n') {
            penX = cmd.x;
            penY += cell + scale;
            continue;
          }
          if (ch < 0x20u || ch > 0x7Fu) continue;
          if (ch != ' ') {
            const std::uint32_t g = static_cast<std::uint32_t>(ch - 0x20u);
            const float u0 = static_cast<float>((g % 16u) * 8u) * invW;
            const float v0 = static_cast<float>((g / 16u) * 8u) * invH;
            const float u1 = u0 + 8.0f * invW;
            const float v1 = v0 + 8.0f * invH;
            appendQuad(outList, penX, penY, penX + cell, penY + cell, u0, v0, u1, v1, cmd.color);
          }
          penX += cell;
        }
        break;
      }
    }
  }

  if (!outList.indices.empty()) {
    outList.commands.push_back(atlantis::renderer::UiDrawCommand{
        .firstIndex = 0u,
        .indexCount = static_cast<std::uint32_t>(outList.indices.size()),
        .vertexOffset = 0,
        .clip = {.x = 0, .y = 0, .extent = extent},
        .texture = atlantis::renderer::UiTexture::FontAtlas,
    });
  }
}

bool HudHost::prepareForFormat(atlantis::rhi::Device& device, atlantis::rhi::Format targetFormat) {
  if (commands_.empty() || initFailed_) return false;

  if (!fontAtlas_) {
    vertexSpirv_ = loadSpirvWords(vertexSpirvPath_);
    fragmentSpirv_ = loadSpirvWords(fragmentSpirvPath_);
    if (vertexSpirv_.empty() || fragmentSpirv_.empty()) {
      ATLANTIS_LOG_WARN("HudHost: editor_ui SPIR-V missing; HUD disabled");
      initFailed_ = true;
      return false;
    }

    const std::vector<std::uint8_t> pixels = buildFontAtlasRgba8();
    auto tex = device.createSampledTexture(
        {.extent = {kAtlasWidth, kAtlasHeight},
         .format = atlantis::rhi::SampledTextureFormat::Rgba8Unorm,
         .debugName = ATL_DEBUG_NAME("hud_font_atlas")});
    auto staging = device.createBuffer(
        {.purpose = atlantis::rhi::BufferPurpose::Staging,
         .sizeBytes = pixels.size(),
         .debugName = ATL_DEBUG_NAME("hud_font_staging")});
    auto submitTarget = device.createOffscreenTarget(
        {.extent = {1u, 1u}, .debugName = ATL_DEBUG_NAME("hud_submit_target")});
    auto cmdList = device.createCommandList();
    auto sampler = device.createSampler(
        {.filter = atlantis::rhi::Filter::Nearest,
         .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
         .debugName = ATL_DEBUG_NAME("hud_font_sampler")});
    if (tex.isErr() || staging.isErr() || submitTarget.isErr() || cmdList.isErr() || sampler.isErr()) {
      ATLANTIS_LOG_WARN("HudHost: failed allocating font atlas GPU resources");
      initFailed_ = true;
      return false;
    }
    std::memcpy(staging.value()->mappedData(), pixels.data(), pixels.size());
    auto borrowedTarget = submitTarget.value()->acquireTarget();
    if (borrowedTarget.isErr()) {
      initFailed_ = true;
      return false;
    }

    atlantis::render_graph::RenderGraphBuilder builder;
    const auto res = builder.declareResource("hud-font-upload");
    const auto pass = builder.declarePass("hud-font-upload");
    builder.writes(pass, res, atlantis::rhi::ResourceState::TransferDestination);
    atlantis::rhi::Buffer& stagingRef = *staging.value();
    atlantis::rhi::SampledTexture& destRef = *tex.value();
    builder.setExecute(pass, [&stagingRef, &destRef](atlantis::rhi::CommandList& cmd) {
      cmd.copyBufferToTexture(stagingRef, destRef);
    });
    auto compiled = builder.compile();
    if (compiled.isErr()) {
      initFailed_ = true;
      return false;
    }
    atlantis::render_graph::execute(compiled.value(),
                                    {{.resource = compiled.value().resourceAt(0),
                                      .sampledTexture = &destRef,
                                      .finalState = atlantis::rhi::ResourceState::ShaderRead}},
                                    *cmdList.value());
    if (device.submit(std::move(cmdList.value()), *borrowedTarget.value()).isErr() || device.waitIdle().isErr()) {
      initFailed_ = true;
      return false;
    }
    fontAtlas_ = std::move(tex.value());
    fontSampler_ = std::move(sampler.value());
  }

  if (!pipelines_.contains(targetFormat)) {
    auto pipeline = device.createPipeline(
        {.vertexShader = {.spirvWords = vertexSpirv_.data(), .wordCount = vertexSpirv_.size()},
         .fragmentShader = {.spirvWords = fragmentSpirv_.data(), .wordCount = fragmentSpirv_.size()},
         .vertexInputLayout = atlantis::renderer::uiVertexInputLayout(),
         .colorFormat = targetFormat,
         .pushConstantSizeBytes = atlantis::renderer::kUiOverlayPushConstantSizeBytes,
         .sampledTextureBindingCount = atlantis::renderer::kUiOverlaySampledTextureBindingCount,
         .hasCameraUniformBinding = false,
         .hasDepthAttachment = false,
         .colorBlendMode = atlantis::rhi::ColorBlendMode::AlphaBlend,
         .debugName = ATL_DEBUG_NAME("pipeline:hud_overlay")});
    if (pipeline.isErr()) {
      ATLANTIS_LOG_WARN("HudHost: failed creating HUD overlay pipeline");
      initFailed_ = true;
      return false;
    }
    pipelines_.emplace(targetFormat, std::move(pipeline.value()));
  }
  return true;
}

void HudHost::drawInto(atlantis::renderer::Renderer& renderer, atlantis::rhi::Device& device,
                       atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
                       atlantis::rhi::ResourceState incomingState, atlantis::rhi::ResourceState finalState) {
  const auto pipeIt = pipelines_.find(target.format());
  if (pipeIt == pipelines_.end() || !fontAtlas_ || !fontSampler_) return;

  buildDrawList(target.extent(), scratchList_);
  const auto ensureBuffer = [&](std::unique_ptr<atlantis::rhi::Buffer>& buf, atlantis::rhi::BufferPurpose purpose,
                                atlantis::rhi::IndexType indexType, std::size_t needed, const char* name) -> bool {
    (void)name;
    const std::size_t required = std::max<std::size_t>(needed, 4096u);
    if (buf && buf->sizeBytes() >= required) return true;
    std::size_t cap = buf ? buf->sizeBytes() : std::size_t{64 * 1024};
    while (cap < required) cap *= 2;
    auto created = device.createBuffer({.purpose = purpose, .sizeBytes = cap, .indexType = indexType,
                                        .debugName = ATL_DEBUG_NAME(name)});
    if (created.isErr()) return false;
    buf = std::move(created.value());
    return true;
  };
  if (!ensureBuffer(vertexBuffer_, atlantis::rhi::BufferPurpose::Vertex, atlantis::rhi::IndexType::Uint16,
                    atlantis::renderer::uiVertexBytes(scratchList_), "hud_vertices") ||
      !ensureBuffer(indexBuffer_, atlantis::rhi::BufferPurpose::Index, atlantis::rhi::IndexType::Uint32,
                    atlantis::renderer::uiIndexBytes(scratchList_), "hud_indices")) {
    return;
  }

  const atlantis::renderer::HudOverlayResources resources{
      .pipeline = *pipeIt->second,
      .vertexBuffer = *vertexBuffer_,
      .indexBuffer = *indexBuffer_,
      .fontAtlas = *fontAtlas_,
      .fontSampler = *fontSampler_,
      .linearizeVertexColors = atlantis::renderer::SceneRenderPipeline::isSrgbFormat(target.format()),
  };
  renderer.drawHudOverlay(commandList, target, incomingState, finalState, scratchList_, resources);
}

void HudHost::releaseGpuResources() noexcept {
  indexBuffer_.reset();
  vertexBuffer_.reset();
  pipelines_.clear();
  fontSampler_.reset();
  fontAtlas_.reset();
  vertexSpirv_.clear();
  fragmentSpirv_.clear();
  initFailed_ = false;
}

}  // namespace atlantis::runtime
