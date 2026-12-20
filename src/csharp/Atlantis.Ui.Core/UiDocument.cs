using System;

namespace Atlantis.Ui.Core;

public enum UiCanvasFit
{
    Contain,
    Stretch,
    None,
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
    public UiNode Root { get; set; } = new() { Id = "root", Type = "Panel" };

    public UiDocument DeepClone() => new()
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
}
