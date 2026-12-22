using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Atlantis.Ui.Core.Layout;

namespace Atlantis.Ui.Core.Controllers;

// Single per-node visual/visibility property gear driven by a named controller's active page.
public sealed class UiControllerGear
{
    public string Target { get; set; } = string.Empty;
    public string Property { get; set; } = string.Empty;
    public Dictionary<string, UiPropValue> PageValues { get; } = new(StringComparer.Ordinal);

    public UiControllerGear DeepClone()
    {
        var copy = new UiControllerGear { Target = Target, Property = Property };
        foreach (var kv in PageValues) copy.PageValues[kv.Key] = kv.Value.DeepClone();
        return copy;
    }
}

// Finite-state visual controller (e.g. normal/hover/pressed/disabled or noSave/hasSave) applied on a transient channel.
public sealed class UiControllerDefinition
{
    public string Name { get; set; } = string.Empty;
    public List<string> Pages { get; } = new();
    public string DefaultPage { get; set; } = string.Empty;
    public List<UiControllerGear> Gears { get; } = new();

    public UiControllerDefinition DeepClone()
    {
        var copy = new UiControllerDefinition { Name = Name, DefaultPage = DefaultPage };
        copy.Pages.AddRange(Pages);
        foreach (UiControllerGear g in Gears) copy.Gears.Add(g.DeepClone());
        return copy;
    }

    public static UiControllerDefinition ParseJson(JsonElement el, List<UiDiagnostic> diagnostics)
    {
        var def = new UiControllerDefinition
        {
            Name = el.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "") : "",
            DefaultPage = el.TryGetProperty("defaultPage", out JsonElement dp) && dp.ValueKind == JsonValueKind.String ? (dp.GetString() ?? "") : "",
        };
        if (el.TryGetProperty("pages", out JsonElement pagesEl) && pagesEl.ValueKind == JsonValueKind.Array)
            foreach (JsonElement p in pagesEl.EnumerateArray())
                if (p.ValueKind == JsonValueKind.String) def.Pages.Add(p.GetString() ?? "");
        if (string.IsNullOrEmpty(def.DefaultPage) && def.Pages.Count > 0) def.DefaultPage = def.Pages[0];

        if (el.TryGetProperty("gears", out JsonElement gearsEl) && gearsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement gEl in gearsEl.EnumerateArray())
            {
                if (gEl.ValueKind != JsonValueKind.Object) continue;
                var gear = new UiControllerGear
                {
                    Target = gEl.TryGetProperty("target", out JsonElement t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "") : "",
                    Property = gEl.TryGetProperty("property", out JsonElement pr) && pr.ValueKind == JsonValueKind.String ? (pr.GetString() ?? "") : "",
                };
                if (gEl.TryGetProperty("values", out JsonElement valsEl) && valsEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty pv in valsEl.EnumerateObject())
                    {
                        if (UiPropValue.TryFromJson(pv.Value, out UiPropValue? v, out string? err) && v is not null)
                            gear.PageValues[pv.Name] = v;
                        else
                            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, $"Controller '{def.Name}' gear value error: {err}", property: gear.Property));
                    }
                }
                def.Gears.Add(gear);
            }
        }
        return def;
    }

    public void WriteJson(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("name", Name);
        w.WritePropertyName("pages");
        w.WriteStartArray();
        foreach (string p in Pages) w.WriteStringValue(p);
        w.WriteEndArray();
        if (!string.IsNullOrEmpty(DefaultPage)) w.WriteString("defaultPage", DefaultPage);
        if (Gears.Count > 0)
        {
            w.WritePropertyName("gears");
            w.WriteStartArray();
            foreach (UiControllerGear g in Gears)
            {
                w.WriteStartObject();
                w.WriteString("target", g.Target);
                w.WriteString("property", g.Property);
                w.WritePropertyName("values");
                w.WriteStartObject();
                foreach (var kv in g.PageValues.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(kv.Key);
                    kv.Value.WriteJson(w);
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }
}

// Transient runtime state table for controllers, applying gears without mutating authored UiDocument JSON.
public sealed class UiControllerState
{
    private readonly Dictionary<string, UiControllerDefinition> _defs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activePages = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> ActivePages => _activePages;

    public void Clear()
    {
        _defs.Clear();
        _activePages.Clear();
    }

    public Dictionary<string, string> SnapshotActivePages() =>
        new(_activePages, StringComparer.Ordinal);

    public void RestoreActivePages(IReadOnlyDictionary<string, string>? snapshot)
    {
        if (snapshot is null || snapshot.Count == 0) return;
        foreach (var kv in snapshot)
        {
            if (_defs.TryGetValue(kv.Key, out UiControllerDefinition? def) &&
                def.Pages.Contains(kv.Value, StringComparer.Ordinal))
            {
                _activePages[kv.Key] = kv.Value;
            }
        }
    }

    public void Register(UiControllerDefinition def, string? idPrefix = null)
    {
        string key = string.IsNullOrEmpty(idPrefix) ? def.Name : $"{idPrefix}/{def.Name}";
        UiControllerDefinition clone = def.DeepClone();
        if (!string.IsNullOrEmpty(idPrefix))
        {
            foreach (UiControllerGear g in clone.Gears)
                if (!string.IsNullOrEmpty(g.Target) && !g.Target.Contains('/'))
                    g.Target = $"{idPrefix}/{g.Target}";
        }
        _defs[key] = clone;
        _activePages[key] = clone.DefaultPage;
    }

    public string? GetPage(string controllerName) =>
        _activePages.TryGetValue(controllerName, out string? page) ? page : null;

    public bool TrySetPage(
        string controllerName,
        string pageName,
        Func<string, UiRuntimeNode?> findNode,
        out bool layoutChanged,
        out bool visualChanged,
        Action<string, bool>? setDisabled = null)
    {
        layoutChanged = false;
        visualChanged = false;
        if (!_defs.TryGetValue(controllerName, out UiControllerDefinition? def)) return false;
        if (!def.Pages.Contains(pageName, StringComparer.Ordinal)) return false;
        if (_activePages.TryGetValue(controllerName, out string? current) && string.Equals(current, pageName, StringComparison.Ordinal))
            return true;

        _activePages[controllerName] = pageName;
        ApplyDefinition(def, pageName, findNode, ref layoutChanged, ref visualChanged, setDisabled);
        return true;
    }

    public void ApplyAll(Func<string, UiRuntimeNode?> findNode, out bool layoutChanged, out bool visualChanged, Action<string, bool>? setDisabled = null)
    {
        layoutChanged = false;
        visualChanged = false;
        foreach (var kv in _defs)
        {
            if (_activePages.TryGetValue(kv.Key, out string? page))
                ApplyDefinition(kv.Value, page, findNode, ref layoutChanged, ref visualChanged, setDisabled);
        }
    }

    private static void ApplyDefinition(
        UiControllerDefinition def,
        string pageName,
        Func<string, UiRuntimeNode?> findNode,
        ref bool layoutChanged,
        ref bool visualChanged,
        Action<string, bool>? setDisabled)
    {
        foreach (UiControllerGear g in def.Gears)
        {
            if (!g.PageValues.TryGetValue(pageName, out UiPropValue? val)) continue;
            UiRuntimeNode? node = findNode(g.Target);
            if (node is null) continue;
            switch (g.Property)
            {
                case "visible" when val.Kind == UiPropKind.Bool:
                    bool vis = val.AsBool();
                    if (node.RuntimeVisibleOverride != vis) { node.RuntimeVisibleOverride = vis; layoutChanged = true; }
                    break;
                case "open" when val.Kind == UiPropKind.Bool:
                    bool open = val.AsBool();
                    if (node.RuntimeOpenOverride != open) { node.RuntimeOpenOverride = open; layoutChanged = true; }
                    break;
                case "disabled" when val.Kind == UiPropKind.Bool:
                    bool dis = val.AsBool();
                    if (setDisabled is not null)
                    {
                        if (node.RuntimeDisabledOverride != dis) { setDisabled(node.Id, dis); visualChanged = true; }
                    }
                    else if (node.RuntimeDisabledOverride != dis)
                    {
                        node.RuntimeDisabledOverride = dis;
                        node.IsDisabled = dis;
                        visualChanged = true;
                    }
                    break;
                case "opacity" when val.Kind is UiPropKind.Double or UiPropKind.Int:
                    float op = Math.Clamp((float)val.AsDouble(), 0f, 1f);
                    if (!node.RuntimeOpacityOverride.HasValue || MathF.Abs(node.RuntimeOpacityOverride.Value - op) > 1e-4f)
                    {
                        node.RuntimeOpacityOverride = op;
                        visualChanged = true;
                    }
                    break;
                case "color" or "textColor" when val.Kind == UiPropKind.Vec4:
                    if (!val.Equals(node.RuntimeColorOverride)) { node.RuntimeColorOverride = val; visualChanged = true; }
                    break;
                case "backgroundColor" when val.Kind == UiPropKind.Vec4:
                    if (!val.Equals(node.RuntimeBackgroundColorOverride)) { node.RuntimeBackgroundColorOverride = val; visualChanged = true; }
                    break;
                case "borderColor" when val.Kind == UiPropKind.Vec4:
                    if (!val.Equals(node.RuntimeBorderColorOverride)) { node.RuntimeBorderColorOverride = val; visualChanged = true; }
                    break;
                case "borderWidth" when val.Kind is UiPropKind.Double or UiPropKind.Int:
                    float bw = MathF.Max(0f, (float)val.AsDouble());
                    if (!node.RuntimeBorderWidthOverride.HasValue || MathF.Abs(node.RuntimeBorderWidthOverride.Value - bw) > 1e-4f)
                    {
                        node.RuntimeBorderWidthOverride = bw;
                        visualChanged = true;
                    }
                    break;
                case "text" or "label" when val.Kind == UiPropKind.String:
                    string txt = val.AsString();
                    if (!string.Equals(node.RuntimeTextOverride, txt, StringComparison.Ordinal)) { node.RuntimeTextOverride = txt; layoutChanged = true; }
                    break;
            }
        }
    }
}
