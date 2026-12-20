using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Controllers;

namespace Atlantis.Ui.Core;

public sealed class UiBreakpointRule
{
    public string Id { get; set; } = string.Empty;
    public double? MinWidth { get; set; }
    public double? MaxWidth { get; set; }
    public Dictionary<string, Dictionary<string, UiPropValue>> Overrides { get; } = new(StringComparer.Ordinal);

    public bool Matches(float viewportWidth) =>
        (!MinWidth.HasValue || viewportWidth >= MinWidth.Value) &&
        (!MaxWidth.HasValue || viewportWidth <= MaxWidth.Value);

    public UiBreakpointRule DeepClone()
    {
        var copy = new UiBreakpointRule { Id = Id, MinWidth = MinWidth, MaxWidth = MaxWidth };
        foreach (var nodeKv in Overrides)
        {
            var props = new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
            foreach (var p in nodeKv.Value) props[p.Key] = p.Value.DeepClone();
            copy.Overrides[nodeKv.Key] = props;
        }
        return copy;
    }
}

public enum UiCanvasFit
{
    Contain,
    Stretch,
    None,
    Responsive,
}

public sealed record UiCanvas(double ReferenceWidth, double ReferenceHeight, UiCanvasFit Fit = UiCanvasFit.Contain, bool RespectSafeArea = true);

public sealed record UiThemeRef(string Name, string Version, string? Digest = null)
{
    public string Specifier => $"{Name}@{Version}";

    public static bool TryParse(string specifier, string? digest, out UiThemeRef? result)
    {
        result = null;
        if (!UiComponentRef.TryParse(specifier, digest, out UiComponentRef? comp) || comp is null) return false;
        result = new UiThemeRef(comp.Name, comp.Version, comp.Digest);
        return true;
    }
}

public sealed class UiDocument
{
    public const string CurrentSchema = "atlantis.ui/1";
    public const int CurrentSchemaVersion = 1;

    public string Schema { get; set; } = CurrentSchema;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public bool IsReadOnlyFutureVersion { get; set; }
    public string? RawFutureJson { get; set; }
    public string Id { get; set; } = string.Empty;
    public UiCanvas Canvas { get; set; } = new(1920, 1080, UiCanvasFit.Contain, true);
    public UiThemeRef? Theme { get; set; }
    public List<UiBreakpointRule> Breakpoints { get; } = new();
    public List<UiControllerDefinition> Controllers { get; } = new();
    public Dictionary<string, UiAnimationDefinition> Animations { get; } = new(StringComparer.Ordinal);
    public List<UiTransitionDefinition> Transitions { get; } = new();
    public UiNode Root { get; set; } = new() { Id = "root", Type = "Panel" };

    public UiDocument DeepClone()
    {
        var copy = new UiDocument
        {
            Schema = Schema,
            SchemaVersion = SchemaVersion,
            IsReadOnlyFutureVersion = IsReadOnlyFutureVersion,
            RawFutureJson = RawFutureJson,
            Id = Id,
            Canvas = Canvas,
            Theme = Theme,
            Root = Root.DeepClone(),
        };
        foreach (UiBreakpointRule bp in Breakpoints) copy.Breakpoints.Add(bp.DeepClone());
        foreach (UiControllerDefinition ctrl in Controllers) copy.Controllers.Add(ctrl.DeepClone());
        foreach (var kv in Animations) copy.Animations[kv.Key] = kv.Value.DeepClone();
        foreach (UiTransitionDefinition tr in Transitions) copy.Transitions.Add(tr.DeepClone());
        return copy;
    }
}
