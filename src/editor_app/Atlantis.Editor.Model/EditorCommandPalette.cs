using System;
using System.Collections.Generic;
using System.Linq;

namespace Atlantis.Editor.Model;

public sealed record CommandPaletteItem(
    string Id,
    string Title,
    string Category,
    string? Shortcut,
    bool Enabled,
    Action Execute,
    string Keywords = "");

// Pure-managed searchable ranking engine for Scene Editor Ctrl+K Command Palette (Spec 0337 R4).
public static class EditorCommandPalette
{
    public static IReadOnlyList<CommandPaletteItem> Filter(
        IEnumerable<CommandPaletteItem> items, string? query)
    {
        string q = (query ?? "").Trim();
        if (q.Length == 0)
            return items.OrderByDescending(i => i.Enabled)
                .ThenBy(i => i.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .ToArray();

        string[] tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var scored = new List<(int Score, CommandPaletteItem Item)>();
        foreach (var item in items)
        {
            int score = Score(item, q, tokens);
            if (score > 0) scored.Add((score, item));
        }
        return scored.OrderByDescending(s => s.Score)
            .ThenByDescending(s => s.Item.Enabled)
            .ThenBy(s => s.Item.Title, StringComparer.OrdinalIgnoreCase)
            .Select(s => s.Item)
            .ToArray();
    }

    private static int Score(CommandPaletteItem item, string fullQuery, string[] tokens)
    {
        string haystack = $"{item.Title} {item.Category} {item.Keywords} {item.Shortcut}";
        foreach (string tok in tokens)
            if (!haystack.Contains(tok, StringComparison.OrdinalIgnoreCase)) return 0;

        int score = item.Enabled ? 50 : 10;
        if (item.Title.Equals(fullQuery, StringComparison.OrdinalIgnoreCase)) score += 200;
        else if (item.Title.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase)) score += 120;
        else if (item.Title.Contains(fullQuery, StringComparison.OrdinalIgnoreCase)) score += 70;
        if (item.Category.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase)) score += 40;
        return score;
    }
}
