using System;
using System.Collections.Generic;
using System.Text;

namespace Atlantis.Ui.Core.Text;

public enum UiWrapMode
{
    None,
    Word,
    Char,
}

public enum UiTextAlign
{
    Left,
    Center,
    Right,
}

public readonly record struct UiTextGlyphPlacement(
    int Codepoint,
    UiFontAsset Font,
    UiGlyphMetrics Glyph,
    float X,
    float Y,
    float Scale);

public readonly record struct UiTextLine(int StartGlyph, int GlyphCount, float Width, float BaselineY);

public sealed class UiTextLayoutResult
{
    public List<UiTextGlyphPlacement> Glyphs { get; } = new();
    public List<UiTextLine> Lines { get; } = new();
    public List<UiDiagnostic> Diagnostics { get; } = new();
    public float Width { get; set; }
    public float Height { get; set; }

    public void Clear()
    {
        Glyphs.Clear();
        Lines.Clear();
        Diagnostics.Clear();
        Width = 0f;
        Height = 0f;
    }
}

// Pure-managed InvariantGlobalization-safe ASCII/CJK text layout with Chinese kinsoku punctuation rules.
public static class UiTextLayout
{
    private const string ProhibitedLineStart = "、。，．！？；：）」』】》〉…—.,!?;:)]}";
    private const string ProhibitedLineEnd = "（「『【《〈([";

    // Reusable per-thread scratch buffers cleared on every exit for 0 B scroll/layout allocations (Spec 0272 R6).
    [ThreadStatic]
    private static List<(int Cp, UiFontAsset Font, UiGlyphMetrics Glyph, float Adv)>? s_runesScratch;
    [ThreadStatic]
    private static List<(int Start, int End, float Width)>? s_lineRangesScratch;
    [ThreadStatic]
    private static HashSet<int>? s_missingScratch;

    public static bool IsCjk(int cp) =>
        (cp >= 0x2E80 && cp <= 0x9FFF) ||
        (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0xFF00 && cp <= 0xFFEF) ||
        (cp >= 0x3000 && cp <= 0x303F);

    public static bool IsProhibitedAtLineStart(int cp) =>
        cp <= 0xFFFF && ProhibitedLineStart.IndexOf((char)cp) >= 0;

    public static bool IsProhibitedAtLineEnd(int cp) =>
        cp <= 0xFFFF && ProhibitedLineEnd.IndexOf((char)cp) >= 0;

    public static void Layout(
        string text,
        UiFontRegistry registry,
        UiFontAsset primaryFont,
        float fontSize,
        float maxWidth,
        UiWrapMode wrapMode,
        UiTextAlign align,
        float lineHeightMultiplier,
        string? nodeId,
        UiTextLayoutResult output)
    {
        output.Clear();
        if (string.IsNullOrEmpty(text))
        {
            output.Height = fontSize * lineHeightMultiplier;
            return;
        }

        float scale = fontSize / MathF.Max(1f, primaryFont.PixelSize);
        float lineHeight = MathF.Max(fontSize, primaryFont.LineHeight * scale) * (lineHeightMultiplier / 1.2f);
        float ascent = primaryFont.Ascent * scale;
        bool wrap = wrapMode != UiWrapMode.None && maxWidth > 0f && float.IsFinite(maxWidth);

        var runes = s_runesScratch ??= new List<(int Cp, UiFontAsset Font, UiGlyphMetrics Glyph, float Adv)>(128);
        var lineRanges = s_lineRangesScratch ??= new List<(int Start, int End, float Width)>(16);
        HashSet<int>? reportedMissing = null;
        runes.Clear();
        lineRanges.Clear();

        try
        {
            // Decode UTF-8/UTF-16 string into scalar Rune entries with resolved glyph metrics.
            foreach (Rune r in text.EnumerateRunes())
            {
                int cp = r.Value;
                if (cp == '\r') continue;
                if (cp == '\n')
                {
                    runes.Add(('\n', primaryFont, default, 0f));
                    continue;
                }
                var (srcFont, gm, missing) = registry.ResolveGlyph(primaryFont, cp);
                if (missing)
                {
                    if (reportedMissing is null)
                    {
                        reportedMissing = s_missingScratch ??= new HashSet<int>();
                        reportedMissing.Clear();
                    }
                    if (reportedMissing.Add(cp))
                    {
                        output.Diagnostics.Add(UiDiagnostic.Warning(
                            UiErrorCode.MissingGlyph,
                            $"Missing glyph U+{cp:X4} in font '{primaryFont.Name}'.",
                            nodeId: nodeId));
                    }
                }
                float fontScale = fontSize / MathF.Max(1f, srcFont.PixelSize);
                runes.Add((cp, srcFont, gm, gm.Advance * fontScale));
            }

            int idx = 0;
            while (idx < runes.Count)
            {
                if (runes[idx].Cp == '\n')
                {
                    lineRanges.Add((idx, idx, 0f));
                    idx++;
                    continue;
                }

                int lineStart = idx;
                float lineW = 0f;
                int lastBreakIdx = -1;
                float lastBreakW = 0f;

                while (idx < runes.Count && runes[idx].Cp != '\n')
                {
                    var cur = runes[idx];
                    if (wrap && lineW > 0f && lineW + cur.Adv > maxWidth)
                    {
                        int splitAt;
                        float splitW;
                        if (wrapMode == UiWrapMode.Word && lastBreakIdx > lineStart)
                        {
                            splitAt = lastBreakIdx;
                            splitW = lastBreakW;
                        }
                        else
                        {
                            splitAt = idx;
                            splitW = lineW;
                        }

                        // Apply Chinese kinsoku punctuation line-break rules.
                        if (splitAt < runes.Count && IsProhibitedAtLineStart(runes[splitAt].Cp) && splitAt > lineStart + 1)
                        {
                            splitAt--;
                            splitW = MeasureRange(runes, lineStart, splitAt);
                        }
                        while (splitAt > lineStart + 1 && IsProhibitedAtLineEnd(runes[splitAt - 1].Cp))
                        {
                            splitAt--;
                            splitW = MeasureRange(runes, lineStart, splitAt);
                        }

                        int visibleEnd = splitAt;
                        while (visibleEnd > lineStart && runes[visibleEnd - 1].Cp == ' ')
                            visibleEnd--;
                        lineRanges.Add((lineStart, visibleEnd, MeasureRange(runes, lineStart, visibleEnd)));

                        idx = splitAt;
                        while (idx < runes.Count && runes[idx].Cp == ' ') idx++;
                        goto NextLine;
                    }

                    lineW += cur.Adv;
                    idx++;

                    if (wrap)
                    {
                        if (cur.Cp == ' ')
                        {
                            lastBreakIdx = idx;
                            lastBreakW = lineW;
                        }
                        else if (IsCjk(cur.Cp) || (idx < runes.Count && IsCjk(runes[idx].Cp)))
                        {
                            lastBreakIdx = idx;
                            lastBreakW = lineW;
                        }
                    }
                }

                lineRanges.Add((lineStart, idx, lineW));
                if (idx < runes.Count && runes[idx].Cp == '\n') idx++;

            NextLine: ;
            }

            float maxLineW = 0f;
            for (int li = 0; li < lineRanges.Count; ++li)
            {
                var (_, _, w) = lineRanges[li];
                if (w > maxLineW) maxLineW = w;
            }
            float layoutBoxW = wrap ? maxWidth : maxLineW;

            for (int li = 0; li < lineRanges.Count; ++li)
            {
                var (start, end, w) = lineRanges[li];
                float offsetX = align switch
                {
                    UiTextAlign.Center => MathF.Max(0f, (layoutBoxW - w) * 0.5f),
                    UiTextAlign.Right => MathF.Max(0f, layoutBoxW - w),
                    _ => 0f,
                };
                float baselineY = li * lineHeight + ascent;
                int glyphStart = output.Glyphs.Count;
                float cursorX = offsetX;
                for (int ri = start; ri < end; ++ri)
                {
                    var r = runes[ri];
                    if (r.Cp == '\n') continue;
                    float fontScale = fontSize / MathF.Max(1f, r.Font.PixelSize);
                    if (r.Glyph.Width > 0f && r.Glyph.Height > 0f)
                    {
                        output.Glyphs.Add(new UiTextGlyphPlacement(
                            r.Cp, r.Font, r.Glyph,
                            cursorX + r.Glyph.BearingX * fontScale,
                            baselineY - r.Glyph.BearingY * fontScale,
                            fontScale));
                    }
                    cursorX += r.Adv;
                }
                output.Lines.Add(new UiTextLine(glyphStart, output.Glyphs.Count - glyphStart, w, baselineY));
            }

            output.Width = maxLineW;
            output.Height = MathF.Max(lineHeight, lineRanges.Count * lineHeight);
        }
        finally
        {
            runes.Clear();
            lineRanges.Clear();
            reportedMissing?.Clear();
            if (runes.Capacity > 8192) runes.Capacity = 256;
            if (lineRanges.Capacity > 1024) lineRanges.Capacity = 32;
        }
    }

    private static float MeasureRange(List<(int Cp, UiFontAsset Font, UiGlyphMetrics Glyph, float Adv)> runes, int start, int end)
    {
        float sum = 0f;
        for (int i = start; i < end; ++i) sum += runes[i].Adv;
        return sum;
    }
}
