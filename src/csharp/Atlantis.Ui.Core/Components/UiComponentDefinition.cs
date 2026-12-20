using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Core.Controllers;

namespace Atlantis.Ui.Core.Components;

// Versioned reusable UI component template (atlantis.ui_component/1) with stable parts, typed params, and named slots.
public sealed class UiComponentDefinition
{
    public const string CurrentSchema = "atlantis.ui_component/1";

    public string Id { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public string Specifier => $"{Id}@{Version}";
    public string Digest { get; set; } = string.Empty;
    public Dictionary<string, UiPropSchema> Parameters { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, UiComponentPartSchema> Parts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, UiSlotSchema> Slots { get; } = new(StringComparer.Ordinal);
    public HashSet<string> RequiredBindings { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Events { get; } = new(StringComparer.Ordinal);
    public List<UiControllerDefinition> Controllers { get; } = new();
    public UiNode Root { get; set; } = new() { Id = "root", Type = "Panel" };

    public UiComponentSchema ToCatalogSchema() => new(Specifier, Parameters, Parts, Slots, RequiredBindings, Events);

    public string ComputeCanonicalDigest()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteString("id", Id);
            w.WriteString("version", Version);
            if (Parameters.Count > 0)
            {
                w.WritePropertyName("params");
                w.WriteStartObject();
                foreach (var kv in Parameters.OrderBy(static k => k.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(kv.Key);
                    w.WriteStartObject();
                    w.WriteString("kind", kv.Value.Kind.ToString());
                    if (kv.Value.DefaultValue is not null) { w.WritePropertyName("default"); kv.Value.DefaultValue.WriteJson(w); }
                    if (kv.Value.Min.HasValue) w.WriteNumber("min", kv.Value.Min.Value);
                    if (kv.Value.Max.HasValue) w.WriteNumber("max", kv.Value.Max.Value);
                    if (kv.Value.AllowedEnums is { Count: > 0 })
                    {
                        w.WritePropertyName("allowedEnums");
                        w.WriteStartArray();
                        foreach (string ae in kv.Value.AllowedEnums) w.WriteStringValue(ae);
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            if (Controllers.Count > 0)
            {
                w.WritePropertyName("controllers");
                w.WriteStartArray();
                foreach (UiControllerDefinition c in Controllers) c.WriteJson(w);
                w.WriteEndArray();
            }
            w.WritePropertyName("root");
            UiDocumentCodec.WriteNode(w, Root);
            w.WriteEndObject();
        }
        return "sha256:" + Convert.ToHexString(SHA256.HashData(ms.ToArray())).ToLowerInvariant();
    }

    public static (UiComponentDefinition? Component, IReadOnlyList<UiDiagnostic> Diagnostics) Parse(string json)
    {
        var diags = new List<UiDiagnostic>();
        JsonDocument jdoc;
        try { jdoc = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.MalformedJson, $"Invalid component JSON: {ex.Message}"));
            return (null, diags);
        }

        using (jdoc)
        {
            JsonElement r = jdoc.RootElement;
            string schema = r.TryGetProperty("schema", out JsonElement s) && s.ValueKind == JsonValueKind.String ? (s.GetString() ?? "") : "";
            if (!string.Equals(schema, CurrentSchema, StringComparison.Ordinal))
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.UnsupportedSchemaVersion, $"Unsupported component schema '{schema}'."));
                return (null, diags);
            }

            var def = new UiComponentDefinition
            {
                Id = r.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : "",
                Version = r.TryGetProperty("version", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.String ? (vEl.GetString() ?? "1.0.0") : "1.0.0",
            };

            if (r.TryGetProperty("params", out JsonElement paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty p in paramsEl.EnumerateObject())
                {
                    UiPropKind kind = Enum.TryParse<UiPropKind>(
                        p.Value.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString() : "String", true, out UiPropKind pk) ? pk : UiPropKind.String;
                    UiPropValue? dflt = null;
                    if (p.Value.TryGetProperty("default", out JsonElement dEl) && UiPropValue.TryFromJson(dEl, out UiPropValue? parsedDflt, out _))
                        dflt = parsedDflt;
                    double? min = p.Value.TryGetProperty("min", out JsonElement mnEl) && mnEl.ValueKind == JsonValueKind.Number ? mnEl.GetDouble() : null;
                    double? max = p.Value.TryGetProperty("max", out JsonElement mxEl) && mxEl.ValueKind == JsonValueKind.Number ? mxEl.GetDouble() : null;
                    List<string>? enums = null;
                    if (p.Value.TryGetProperty("allowedEnums", out JsonElement aeEl) && aeEl.ValueKind == JsonValueKind.Array)
                    {
                        enums = new List<string>();
                        foreach (JsonElement item in aeEl.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } sVal) enums.Add(sVal);
                    }
                    def.Parameters[p.Name] = new UiPropSchema(p.Name, kind, dflt, min, max, enums);
                }
            }

            if (r.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty p in partsEl.EnumerateObject())
                {
                    string wType = p.Value.TryGetProperty("widgetType", out JsonElement wt) && wt.ValueKind == JsonValueKind.String ? (wt.GetString() ?? "Panel") : "Panel";
                    var exposed = new HashSet<string>(StringComparer.Ordinal);
                    if (p.Value.TryGetProperty("exposedProps", out JsonElement exEl) && exEl.ValueKind == JsonValueKind.Array)
                        foreach (JsonElement ep in exEl.EnumerateArray())
                            if (ep.ValueKind == JsonValueKind.String) exposed.Add(ep.GetString() ?? "");
                    def.Parts[p.Name] = new UiComponentPartSchema(p.Name, wType, exposed);
                }
            }

            if (r.TryGetProperty("slots", out JsonElement slotsEl) && slotsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty p in slotsEl.EnumerateObject())
                {
                    int maxCount = p.Value.TryGetProperty("maxCount", out JsonElement mc) && mc.ValueKind == JsonValueKind.Number ? mc.GetInt32() : int.MaxValue;
                    List<string>? allowed = null;
                    if (p.Value.TryGetProperty("allowedTypes", out JsonElement at) && at.ValueKind == JsonValueKind.Array)
                    {
                        allowed = new List<string>();
                        foreach (JsonElement t in at.EnumerateArray())
                            if (t.ValueKind == JsonValueKind.String) allowed.Add(t.GetString() ?? "");
                    }
                    def.Slots[p.Name] = new UiSlotSchema(p.Name, maxCount, allowed);
                }
            }

            if (r.TryGetProperty("requiredBindings", out JsonElement rbEl) && rbEl.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in rbEl.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String) def.RequiredBindings.Add(item.GetString() ?? "");

            if (r.TryGetProperty("events", out JsonElement evEl) && evEl.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in evEl.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String) def.Events.Add(item.GetString() ?? "");

            if (r.TryGetProperty("controllers", out JsonElement ctrlEl) && ctrlEl.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in ctrlEl.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object) def.Controllers.Add(UiControllerDefinition.ParseJson(item, diags));

            if (r.TryGetProperty("root", out JsonElement rootEl) && rootEl.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                def.Root = UiDocumentCodec.ParseNode(rootEl, seen, diags);
            }
            else
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Component '{def.Specifier}' missing 'root'."));
            }

            def.Digest = def.ComputeCanonicalDigest();
            return (diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error) ? null : def, diags);
        }
    }
}

public sealed class UiComponentRegistry
{
    private readonly Dictionary<string, UiComponentDefinition> _components = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, UiComponentDefinition> Components => _components;

    public void Register(UiComponentDefinition component) => _components[component.Specifier] = component;

    public bool TryGet(string specifier, out UiComponentDefinition? component) => _components.TryGetValue(specifier, out component);

    public IReadOnlyList<UiComponentDefinition> FindByName(string componentId) =>
        _components.Values
            .Where(c => string.Equals(c.Id, componentId, StringComparison.Ordinal))
            .OrderBy(static c => c.Version, StringComparer.Ordinal)
            .ToList();

    public void RegisterAllInto(UiWidgetCatalog catalog)
    {
        foreach (UiComponentDefinition c in _components.Values) catalog.RegisterComponent(c.ToCatalogSchema());
    }
}
