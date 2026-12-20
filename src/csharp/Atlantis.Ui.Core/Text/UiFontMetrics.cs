using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Atlantis.Ui.Core.Text;

public readonly record struct UiGlyphMetrics(
    int Codepoint,
    int Page,
    float U0,
    float V0,
    float U1,
    float V1,
    float Width,
    float Height,
    float BearingX,
    float BearingY,
    float Advance);

public sealed class UiFontAsset
{
    public const string CurrentSchema = "atlantis.afont/1";

    private readonly Dictionary<int, UiGlyphMetrics> _glyphs;

    public UiFontAsset(
        string name,
        string license,
        float pixelSize,
        float ascent,
        float descent,
        float lineHeight,
        int atlasWidth,
        int atlasHeight,
        IReadOnlyList<string> pages,
        UiGlyphMetrics tofu,
        Dictionary<int, UiGlyphMetrics> glyphs,
        string sha256)
    {
        Name = name;
        License = license;
        PixelSize = pixelSize;
        Ascent = ascent;
        Descent = descent;
        LineHeight = lineHeight;
        AtlasWidth = atlasWidth;
        AtlasHeight = atlasHeight;
        Pages = pages;
        Tofu = tofu;
        _glyphs = glyphs;
        Sha256 = sha256;
    }

    public string Name { get; }
    public string License { get; }
    public float PixelSize { get; }
    public float Ascent { get; }
    public float Descent { get; }
    public float LineHeight { get; }
    public int AtlasWidth { get; }
    public int AtlasHeight { get; }
    public IReadOnlyList<string> Pages { get; }
    public UiGlyphMetrics Tofu { get; }
    public string Sha256 { get; }

    public bool TryGetGlyph(int codepoint, out UiGlyphMetrics glyph) => _glyphs.TryGetValue(codepoint, out glyph);

    public static UiFontAsset LoadFromFile(string path) => Parse(File.ReadAllText(path, Encoding.UTF8));

    public static UiFontAsset Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement r = doc.RootElement;
        string schema = r.GetProperty("schema").GetString() ?? string.Empty;
        if (schema != CurrentSchema)
            throw new FormatException($"Unsupported afont schema '{schema}'.");

        string name = r.GetProperty("name").GetString() ?? string.Empty;
        string license = r.TryGetProperty("license", out JsonElement licEl) ? (licEl.GetString() ?? string.Empty) : string.Empty;
        float px = r.GetProperty("pixelSize").GetSingle();
        float asc = r.GetProperty("ascent").GetSingle();
        float desc = r.GetProperty("descent").GetSingle();
        float lh = r.GetProperty("lineHeight").GetSingle();
        JsonElement atlasEl = r.GetProperty("atlasSize");
        int aw = atlasEl[0].GetInt32();
        int ah = atlasEl[1].GetInt32();
        var pages = new List<string>();
        foreach (JsonElement p in r.GetProperty("pages").EnumerateArray())
            pages.Add(p.GetString() ?? string.Empty);

        UiGlyphMetrics tofu = ParseGlyph(r.GetProperty("tofu"));
        var glyphs = new Dictionary<int, UiGlyphMetrics>();
        foreach (JsonElement g in r.GetProperty("glyphs").EnumerateArray())
        {
            UiGlyphMetrics gm = ParseGlyph(g);
            glyphs[gm.Codepoint] = gm;
        }
        string sha = r.TryGetProperty("sha256", out JsonElement shaEl) ? (shaEl.GetString() ?? string.Empty) : string.Empty;
        return new UiFontAsset(name, license, px, asc, desc, lh, aw, ah, pages, tofu, glyphs, sha);
    }

    // Deterministic built-in ASCII+CJK metrics for zero-asset headless layout tests.
    public static UiFontAsset CreateSynthetic(string name = "default", float pixelSize = 16f, IEnumerable<int>? extraCodepoints = null)
    {
        var glyphs = new Dictionary<int, UiGlyphMetrics>();
        float asciiAdv = pixelSize * 0.5f;
        float cjkAdv = pixelSize;
        for (int cp = 32; cp <= 126; ++cp)
        {
            float w = cp == 32 ? 0f : asciiAdv - 1f;
            glyphs[cp] = new UiGlyphMetrics(cp, 0, 0.01f, 0.01f, 0.05f, 0.05f, w, pixelSize * 0.8f, 0f, pixelSize * 0.8f, asciiAdv);
        }
        if (extraCodepoints is not null)
        {
            foreach (int cp in extraCodepoints)
            {
                float adv = cp >= 0x2E80 ? cjkAdv : asciiAdv;
                glyphs[cp] = new UiGlyphMetrics(cp, 0, 0.06f, 0.01f, 0.12f, 0.07f, adv - 1f, pixelSize * 0.85f, 0f, pixelSize * 0.85f, adv);
            }
        }
        var tofu = new UiGlyphMetrics(0xFFFD, 0, 0.01f, 0.01f, 0.04f, 0.04f, pixelSize * 0.6f, pixelSize * 0.75f, 1f, pixelSize * 0.75f, pixelSize * 0.75f);
        return new UiFontAsset(name, "MIT-Synthetic", pixelSize, pixelSize * 0.8f, -pixelSize * 0.2f, pixelSize * 1.2f, 256, 256,
            new[] { $"{name}_page0.png" }, tofu, glyphs, "synthetic");
    }

    private static UiGlyphMetrics ParseGlyph(JsonElement g)
    {
        JsonElement uv = g.GetProperty("uv");
        JsonElement sz = g.GetProperty("size");
        JsonElement b = g.GetProperty("bearing");
        return new UiGlyphMetrics(
            g.GetProperty("cp").GetInt32(),
            g.GetProperty("page").GetInt32(),
            uv[0].GetSingle(), uv[1].GetSingle(), uv[2].GetSingle(), uv[3].GetSingle(),
            sz[0].GetSingle(), sz[1].GetSingle(),
            b[0].GetSingle(), b[1].GetSingle(),
            g.GetProperty("advance").GetSingle());
    }
}

public sealed class UiFontRegistry
{
    private readonly Dictionary<string, UiFontAsset> _fonts = new(StringComparer.Ordinal);
    private readonly List<UiFontAsset> _fallbacks = new();

    public UiFontAsset DefaultFont { get; private set; } = UiFontAsset.CreateSynthetic("default");

    public void Register(UiFontAsset font, bool isDefault = false, bool isFallback = false)
    {
        _fonts[font.Name] = font;
        if (isDefault) DefaultFont = font;
        if (isFallback && !_fallbacks.Contains(font)) _fallbacks.Add(font);
    }

    public UiFontAsset Resolve(string? name) =>
        !string.IsNullOrEmpty(name) && _fonts.TryGetValue(name, out UiFontAsset? f) ? f : DefaultFont;

    public (UiFontAsset SourceFont, UiGlyphMetrics Glyph, bool IsMissing) ResolveGlyph(UiFontAsset primary, int codepoint)
    {
        if (primary.TryGetGlyph(codepoint, out UiGlyphMetrics g)) return (primary, g, false);
        foreach (UiFontAsset fb in _fallbacks)
        {
            if (fb.TryGetGlyph(codepoint, out g)) return (fb, g, false);
        }
        return (primary, primary.Tofu, true);
    }
}
