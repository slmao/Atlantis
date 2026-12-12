// Spec 0184 (R2, R3, R5): UI-free presentation helpers for Hierarchy rows,
// transform vector cell formatting and conditional Apply emphasis.
// DocumentTree.Label is intentionally unchanged.
using System;
using System.Collections.Generic;
using System.Globalization;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public sealed record HierarchyRowDisplay(
    string VisibleText,
    bool IsUnnamed,
    string FullPath,
    string ComponentKinds,
    string Tooltip,
    string HelpText);

public static class WorkspacePresentation
{
    public const string UnnamedNodeLabel = "Unnamed node";

    public static bool ShouldEmphasizeApply(ApplyStatus status, bool canApply) =>
        canApply && status is ApplyStatus.NeedsApply or ApplyStatus.Failed;

    public static string ComponentKindsOf(HierarchyRow row)
    {
        if (!string.IsNullOrEmpty(row.ComponentKinds)) return row.ComponentKinds;
        int separator = row.Label.LastIndexOf(" · ", StringComparison.Ordinal);
        return separator >= 0 ? row.Label[(separator + 3)..].Trim() : "";
    }

    public static string FullPathOf(HierarchyRow row, IReadOnlyDictionary<EntityGuid, HierarchyRow> index)
    {
        var segments = new List<string>();
        var seen = new HashSet<EntityGuid>();
        for (HierarchyRow? current = row; current is not null && seen.Add(current.Node);
            current = current.Parent is EntityGuid parent ? index.GetValueOrDefault(parent) : null)
        {
            segments.Add(string.IsNullOrEmpty(current.Name) ? UnnamedNodeLabel : current.Name);
        }
        segments.Reverse();
        return string.Join(" / ", segments);
    }

    public static HierarchyRowDisplay FormatHierarchyRow(
        HierarchyRow row,
        IReadOnlyDictionary<EntityGuid, HierarchyRow> index,
        bool pathOnly = false,
        bool hidden = false,
        bool pickLocked = false)
    {
        bool unnamed = string.IsNullOrEmpty(row.Name);
        string text = unnamed ? UnnamedNodeLabel : row.Name;
        if (pathOnly) text = "Path · " + text;
        if (hidden) text = "Hidden · " + text;
        if (pickLocked) text = "Pick locked · " + text;

        string fullPath = FullPathOf(row, index);
        string kinds = ComponentKindsOf(row);
        string guid = row.Node.ToString();
        string tooltip = kinds.Length > 0 ? $"{fullPath}\n{guid}\n{kinds}" : $"{fullPath}\n{guid}";
        string help = kinds.Length > 0 ? $"{fullPath} · {guid} · {kinds}" : $"{fullPath} · {guid}";
        return new HierarchyRowDisplay(text, unnamed, fullPath, kinds, tooltip, help);
    }

    /// <summary>
    /// Formats one scalar axis value for resting Inspector vector cells:
    /// at most four decimal places, preserving sign and -0.
    /// </summary>
    public static string FormatVectorAxis(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            !double.IsFinite(value))
            return trimmed;

        bool negative = double.IsNegative(value);
        double magnitude = Math.Abs(value);
        if (magnitude >= 1e12)
            return value.ToString("0.####E+0", CultureInfo.InvariantCulture);

        double rounded = Math.Round(magnitude, 4, MidpointRounding.AwayFromZero);
        string formatted = rounded.ToString("0.####", CultureInfo.InvariantCulture);
        return negative ? "-" + formatted : formatted;
    }

    public static (string Display, string Full)[] FormatVectorAxes(string rawVector)
    {
        string[] parts = string.IsNullOrWhiteSpace(rawVector)
            ? Array.Empty<string>()
            : rawVector.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new (string Display, string Full)[3];
        for (int i = 0; i < 3; ++i)
        {
            string full = i < parts.Length ? parts[i] : "";
            result[i] = (FormatVectorAxis(full), full);
        }
        return result;
    }
}
