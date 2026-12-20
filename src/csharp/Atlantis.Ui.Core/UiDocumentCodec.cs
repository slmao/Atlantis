using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Controllers;

namespace Atlantis.Ui.Core;

public readonly record struct UiParseResult(UiDocument? Document, IReadOnlyList<UiDiagnostic> Diagnostics)
{
    public bool IsOk => Document is not null && !HasErrors;
    public bool HasErrors => Diagnostics.Any(d => d.Severity == UiDiagnosticSeverity.Error);
}

public static class UiDocumentCodec
{
    private const string SchemaPrefix = "atlantis.ui/";

    public static UiParseResult Parse(string json)
    {
        var diagnostics = new List<UiDiagnostic>();
        if (string.IsNullOrWhiteSpace(json))
        {
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MalformedJson, "UI document is empty."));
            return new(null, diagnostics);
        }

        JsonDocument jdoc;
        try { jdoc = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MalformedJson, $"Invalid JSON: {ex.Message}"));
            return new(null, diagnostics);
        }

        using (jdoc)
        {
            JsonElement rootEl = jdoc.RootElement;
            if (rootEl.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Document root must be a JSON object."));
                return new(null, diagnostics);
            }

            if (!rootEl.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Missing required string field 'schema'."));
                return new(null, diagnostics);
            }
            string schema = schemaEl.GetString() ?? string.Empty;
            if (!schema.StartsWith(SchemaPrefix, StringComparison.Ordinal) ||
                !int.TryParse(schema.Substring(SchemaPrefix.Length), out int version) || version <= 0)
            {
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnsupportedSchemaVersion, $"Unrecognized schema '{schema}'."));
                return new(null, diagnostics);
            }
            if (version > UiDocument.CurrentSchemaVersion)
            {
                string futureId = rootEl.TryGetProperty("id", out JsonElement fid) && fid.ValueKind == JsonValueKind.String ? (fid.GetString() ?? string.Empty) : string.Empty;
                diagnostics.Add(UiDiagnostic.Warning(
                    UiErrorCode.UnsupportedSchemaVersion,
                    $"Schema '{schema}' is newer than supported '{UiDocument.CurrentSchema}'; opened read-only.",
                    suggestion: "Upgrade Atlantis tools before editing this document."));
                return new(new UiDocument
                {
                    Schema = schema,
                    SchemaVersion = version,
                    IsReadOnlyFutureVersion = true,
                    RawFutureJson = json,
                    Id = futureId,
                }, diagnostics);
            }

            if (!rootEl.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String || !IsValidDocId(idEl.GetString() ?? string.Empty))
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Missing or invalid document 'id'."));
            string docId = idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? string.Empty) : string.Empty;

            UiCanvas canvas = ParseCanvas(rootEl, diagnostics);
            UiThemeRef? theme = ParseTheme(rootEl, diagnostics);

            UiNode? rootNode = null;
            if (!rootEl.TryGetProperty("root", out JsonElement nodeEl) || nodeEl.ValueKind != JsonValueKind.Object)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Missing required object field 'root'."));
            else
            {
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                rootNode = ParseNode(nodeEl, seenIds, diagnostics);
            }

            if (diagnostics.Any(d => d.Severity == UiDiagnosticSeverity.Error) || rootNode is null)
                return new(null, diagnostics);

            var doc = new UiDocument
            {
                Schema = schema,
                SchemaVersion = version,
                Id = docId,
                Canvas = canvas,
                Theme = theme,
                Root = rootNode,
            };
            ParseBreakpoints(rootEl, doc.Breakpoints, diagnostics);
            ParseControllers(rootEl, doc.Controllers, diagnostics);
            ParseAnimations(rootEl, doc.Animations, diagnostics);
            if (diagnostics.Any(d => d.Severity == UiDiagnosticSeverity.Error))
                return new(null, diagnostics);
            return new(doc, diagnostics);
        }
    }

    public static string Serialize(UiDocument doc)
    {
        if (doc.IsReadOnlyFutureVersion)
            throw new InvalidOperationException("Cannot serialize a read-only future-version UI document.");

        using var ms = new MemoryStream();
        var options = new JsonWriterOptions { Indented = true, NewLine = "\n" };
        using (var writer = new Utf8JsonWriter(ms, options))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", doc.Schema);
            writer.WriteString("id", doc.Id);
            WriteCanvas(writer, doc.Canvas);
            if (doc.Theme is not null)
            {
                writer.WriteString("theme", doc.Theme.Specifier);
                if (!string.IsNullOrEmpty(doc.Theme.Digest))
                    writer.WriteString("themeDigest", doc.Theme.Digest);
            }
            if (doc.Breakpoints.Count > 0) WriteBreakpoints(writer, doc.Breakpoints);
            if (doc.Controllers.Count > 0) WriteControllers(writer, doc.Controllers);
            if (doc.Animations.Count > 0) WriteAnimations(writer, doc.Animations);
            writer.WritePropertyName("root");
            WriteNode(writer, doc.Root);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
    }

    public static bool IsValidDocId(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        char c0 = id[0];
        if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= '0' && c0 <= '9'))) return false;
        for (int i = 1; i < id.Length; ++i)
        {
            char c = id[i];
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.'))
                return false;
        }
        return true;
    }

    public static bool IsValidNodeId(string id)
    {
        if (string.IsNullOrEmpty(id) || id[0] == '$') return false;
        foreach (char c in id)
        {
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.'))
                return false;
        }
        return true;
    }

    private static UiCanvas ParseCanvas(JsonElement rootEl, List<UiDiagnostic> diagnostics)
    {
        if (!rootEl.TryGetProperty("canvas", out JsonElement c) || c.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Missing required object field 'canvas'."));
            return new(1920, 1080);
        }
        double refW = 1920, refH = 1080;
        if (!c.TryGetProperty("reference", out JsonElement refEl) || refEl.ValueKind != JsonValueKind.Array || refEl.GetArrayLength() != 2 ||
            refEl[0].ValueKind != JsonValueKind.Number || refEl[1].ValueKind != JsonValueKind.Number)
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "canvas.reference must be [width, height]."));
        else
        {
            refW = refEl[0].GetDouble();
            refH = refEl[1].GetDouble();
            if (!double.IsFinite(refW) || !double.IsFinite(refH) || refW <= 0 || refH <= 0)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, "canvas.reference dimensions must be positive finite numbers."));
        }

        UiCanvasFit fit = UiCanvasFit.Contain;
        if (c.TryGetProperty("fit", out JsonElement fitEl))
        {
            string? fitStr = fitEl.ValueKind == JsonValueKind.String ? fitEl.GetString() : null;
            fit = fitStr switch
            {
                "contain" => UiCanvasFit.Contain,
                "stretch" => UiCanvasFit.Stretch,
                "none" => UiCanvasFit.None,
                "responsive" => UiCanvasFit.Responsive,
                _ => InvalidFit(fitStr, diagnostics),
            };
        }

        bool safeArea = true;
        if (c.TryGetProperty("respectSafeArea", out JsonElement saEl))
        {
            if (saEl.ValueKind is JsonValueKind.True or JsonValueKind.False) safeArea = saEl.GetBoolean();
            else diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "canvas.respectSafeArea must be boolean."));
        }
        return new(refW, refH, fit, safeArea);
    }

    private static UiCanvasFit InvalidFit(string? raw, List<UiDiagnostic> diagnostics)
    {
        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, $"Invalid canvas.fit '{raw}'."));
        return UiCanvasFit.Contain;
    }

    private static UiThemeRef? ParseTheme(JsonElement rootEl, List<UiDiagnostic> diagnostics)
    {
        if (!rootEl.TryGetProperty("theme", out JsonElement tEl)) return null;
        if (tEl.ValueKind != JsonValueKind.String)
        {
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "theme must be a 'Name@SemVer' string."));
            return null;
        }
        string? digest = rootEl.TryGetProperty("themeDigest", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
        if (!UiThemeRef.TryParse(tEl.GetString() ?? string.Empty, digest, out UiThemeRef? theme))
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Invalid theme reference '{tEl.GetString()}'."));
        return theme;
    }

    internal static UiNode ParseNode(JsonElement el, HashSet<string> seenIds, List<UiDiagnostic> diagnostics)
    {
        var node = new UiNode();
        if (!el.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String || !IsValidNodeId(idEl.GetString() ?? string.Empty))
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidNodeId, "Node has missing or invalid 'id'."));
        else
        {
            node.Id = idEl.GetString()!;
            if (!seenIds.Add(node.Id))
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.DuplicateNodeId, $"Duplicate node id '{node.Id}'.", nodeId: node.Id));
        }

        if (el.TryGetProperty("itemKey", out JsonElement ikEl) && ikEl.ValueKind == JsonValueKind.String)
            node.ItemKey = ikEl.GetString();
        if (el.TryGetProperty("slotTarget", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String)
            node.SlotTarget = stEl.GetString();

        bool hasType = el.TryGetProperty("type", out JsonElement typeEl);
        bool hasComp = el.TryGetProperty("component", out JsonElement compEl);
        if (hasType == hasComp)
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Node must declare exactly one of 'type' or 'component'.", nodeId: node.Id));
        else if (hasType)
        {
            if (typeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(typeEl.GetString()))
                node.Type = typeEl.GetString();
            else
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "Node 'type' must be a non-empty string.", nodeId: node.Id));
        }
        else
        {
            string? digest = el.TryGetProperty("digest", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
            if (compEl.ValueKind != JsonValueKind.String || !UiComponentRef.TryParse(compEl.GetString() ?? string.Empty, digest, out UiComponentRef? comp))
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Invalid component reference on '{node.Id}'.", nodeId: node.Id));
            else
                node.Component = comp;
        }

        if (el.TryGetProperty("props", out JsonElement propsEl))
            ParsePropMap(propsEl, node.Props, node.Id, null, diagnostics);

        if (el.TryGetProperty("overrides", out JsonElement ovEl))
        {
            if (ovEl.ValueKind != JsonValueKind.Object)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "overrides must be an object.", nodeId: node.Id));
            else
            {
                foreach (JsonProperty partProp in ovEl.EnumerateObject())
                {
                    var partMap = new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
                    ParsePropMap(partProp.Value, partMap, node.Id, partProp.Name, diagnostics);
                    node.Overrides[partProp.Name] = partMap;
                }
            }
        }

        if (el.TryGetProperty("slots", out JsonElement slotsEl))
        {
            if (slotsEl.ValueKind != JsonValueKind.Object)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "slots must be an object.", nodeId: node.Id));
            else
            {
                foreach (JsonProperty slotProp in slotsEl.EnumerateObject())
                {
                    var list = new List<UiNode>();
                    if (slotProp.Value.ValueKind != JsonValueKind.Array)
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, $"Slot '{slotProp.Name}' must be an array.", nodeId: node.Id, slot: slotProp.Name));
                    else
                        foreach (JsonElement childEl in slotProp.Value.EnumerateArray())
                        {
                            if (childEl.ValueKind != JsonValueKind.Object)
                                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Slot child must be an object.", nodeId: node.Id, slot: slotProp.Name));
                            else
                                list.Add(ParseNode(childEl, seenIds, diagnostics));
                        }
                    node.Slots[slotProp.Name] = list;
                }
            }
        }

        if (el.TryGetProperty("children", out JsonElement childrenEl))
        {
            if (node.IsComponentInstance)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidHierarchy, "Component instances use 'slots', not 'children'.", nodeId: node.Id));
            else if (childrenEl.ValueKind != JsonValueKind.Array)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "children must be an array.", nodeId: node.Id));
            else
                foreach (JsonElement childEl in childrenEl.EnumerateArray())
                {
                    if (childEl.ValueKind != JsonValueKind.Object)
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Child node must be an object.", nodeId: node.Id));
                    else
                        node.Children.Add(ParseNode(childEl, seenIds, diagnostics));
                }
        }

        if (el.TryGetProperty("bindings", out JsonElement bindEl))
        {
            if (bindEl.ValueKind != JsonValueKind.Object)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "bindings must be an object.", nodeId: node.Id));
            else
                foreach (JsonProperty bp in bindEl.EnumerateObject())
                {
                    if (bp.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(bp.Value.GetString()))
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MissingBinding, $"Binding '{bp.Name}' must map to a non-empty port.", nodeId: node.Id, property: bp.Name));
                    else
                        node.Bindings[bp.Name] = bp.Value.GetString()!;
                }
        }

        if (el.TryGetProperty("events", out JsonElement evEl))
        {
            if (evEl.ValueKind != JsonValueKind.Object)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "events must be an object.", nodeId: node.Id));
            else
                foreach (JsonProperty ep in evEl.EnumerateObject())
                {
                    if (ep.Value.ValueKind != JsonValueKind.Object || !ep.Value.TryGetProperty("action", out JsonElement actEl) ||
                        actEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(actEl.GetString()))
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Event '{ep.Name}' requires string 'action'.", nodeId: node.Id, property: ep.Name));
                    else
                        node.Events[ep.Name] = new UiEventAction(actEl.GetString()!);
                }
        }

        return node;
    }

    private static void ParsePropMap(JsonElement obj, Dictionary<string, UiPropValue> target, string nodeId, string? partId, List<UiDiagnostic> diagnostics)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, "Property map must be an object.", nodeId: nodeId, partId: partId));
            return;
        }
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (!UiPropValue.TryFromJson(prop.Value, out UiPropValue? val, out string? err) || val is null)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, $"Property '{prop.Name}': {err}", nodeId: nodeId, partId: partId, property: prop.Name));
            else
                target[prop.Name] = val;
        }
    }

    private static void WriteCanvas(Utf8JsonWriter writer, UiCanvas canvas)
    {
        writer.WritePropertyName("canvas");
        writer.WriteStartObject();
        writer.WritePropertyName("reference");
        writer.WriteStartArray();
        UiPropValue.WriteCanonicalNumber(writer, canvas.ReferenceWidth);
        UiPropValue.WriteCanonicalNumber(writer, canvas.ReferenceHeight);
        writer.WriteEndArray();
        writer.WriteString("fit", canvas.Fit switch
        {
            UiCanvasFit.Contain => "contain",
            UiCanvasFit.Stretch => "stretch",
            UiCanvasFit.None => "none",
            UiCanvasFit.Responsive => "responsive",
            _ => "contain",
        });
        writer.WriteBoolean("respectSafeArea", canvas.RespectSafeArea);
        writer.WriteEndObject();
    }

    internal static void WriteNode(Utf8JsonWriter writer, UiNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("id", node.Id);
        if (!string.IsNullOrEmpty(node.ItemKey)) writer.WriteString("itemKey", node.ItemKey);
        if (!string.IsNullOrEmpty(node.SlotTarget)) writer.WriteString("slotTarget", node.SlotTarget);
        if (node.Type is not null)
            writer.WriteString("type", node.Type);
        else if (node.Component is not null)
        {
            writer.WriteString("component", node.Component.Specifier);
            if (!string.IsNullOrEmpty(node.Component.Digest))
                writer.WriteString("digest", node.Component.Digest);
        }

        if (node.Props.Count > 0)
        {
            writer.WritePropertyName("props");
            WriteSortedPropMap(writer, node.Props);
        }

        if (node.Overrides.Count > 0)
        {
            var nonEmpty = node.Overrides.Where(kv => kv.Value.Count > 0).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            if (nonEmpty.Count > 0)
            {
                writer.WritePropertyName("overrides");
                writer.WriteStartObject();
                foreach (var part in nonEmpty)
                {
                    writer.WritePropertyName(part.Key);
                    WriteSortedPropMap(writer, part.Value);
                }
                writer.WriteEndObject();
            }
        }

        if (node.Slots.Count > 0)
        {
            writer.WritePropertyName("slots");
            writer.WriteStartObject();
            foreach (var slot in node.Slots.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(slot.Key);
                writer.WriteStartArray();
                foreach (UiNode child in slot.Value) WriteNode(writer, child);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }

        if (node.Children.Count > 0)
        {
            writer.WritePropertyName("children");
            writer.WriteStartArray();
            foreach (UiNode child in node.Children) WriteNode(writer, child);
            writer.WriteEndArray();
        }

        if (node.Bindings.Count > 0)
        {
            writer.WritePropertyName("bindings");
            writer.WriteStartObject();
            foreach (var b in node.Bindings.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                writer.WriteString(b.Key, b.Value);
            writer.WriteEndObject();
        }

        if (node.Events.Count > 0)
        {
            writer.WritePropertyName("events");
            writer.WriteStartObject();
            foreach (var ev in node.Events.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(ev.Key);
                writer.WriteStartObject();
                writer.WriteString("action", ev.Value.Action);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteSortedPropMap(Utf8JsonWriter writer, Dictionary<string, UiPropValue> map)
    {
        writer.WriteStartObject();
        foreach (var kv in map.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(kv.Key);
            kv.Value.WriteJson(writer);
        }
        writer.WriteEndObject();
    }

    private static void ParseBreakpoints(JsonElement rootEl, List<UiBreakpointRule> target, List<UiDiagnostic> diagnostics)
    {
        if (!rootEl.TryGetProperty("breakpoints", out JsonElement bpEl) || bpEl.ValueKind != JsonValueKind.Array) return;
        foreach (JsonElement item in bpEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var rule = new UiBreakpointRule
            {
                Id = item.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : "",
                MinWidth = item.TryGetProperty("minWidth", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number ? minEl.GetDouble() : null,
                MaxWidth = item.TryGetProperty("maxWidth", out JsonElement maxEl) && maxEl.ValueKind == JsonValueKind.Number ? maxEl.GetDouble() : null,
            };
            if (item.TryGetProperty("overrides", out JsonElement ovEl) && ovEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty nodeOv in ovEl.EnumerateObject())
                {
                    var map = new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
                    ParsePropMap(nodeOv.Value, map, nodeOv.Name, null, diagnostics);
                    rule.Overrides[nodeOv.Name] = map;
                }
            }
            target.Add(rule);
        }
    }

    private static void WriteBreakpoints(Utf8JsonWriter writer, List<UiBreakpointRule> rules)
    {
        writer.WritePropertyName("breakpoints");
        writer.WriteStartArray();
        foreach (UiBreakpointRule r in rules)
        {
            writer.WriteStartObject();
            writer.WriteString("id", r.Id);
            if (r.MinWidth.HasValue) { writer.WritePropertyName("minWidth"); UiPropValue.WriteCanonicalNumber(writer, r.MinWidth.Value); }
            if (r.MaxWidth.HasValue) { writer.WritePropertyName("maxWidth"); UiPropValue.WriteCanonicalNumber(writer, r.MaxWidth.Value); }
            if (r.Overrides.Count > 0)
            {
                writer.WritePropertyName("overrides");
                writer.WriteStartObject();
                foreach (var kv in r.Overrides.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(kv.Key);
                    WriteSortedPropMap(writer, kv.Value);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void ParseControllers(JsonElement rootEl, List<UiControllerDefinition> target, List<UiDiagnostic> diagnostics)
    {
        if (!rootEl.TryGetProperty("controllers", out JsonElement ctrlEl) || ctrlEl.ValueKind != JsonValueKind.Array) return;
        foreach (JsonElement item in ctrlEl.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object)
                target.Add(UiControllerDefinition.ParseJson(item, diagnostics));
    }

    private static void WriteControllers(Utf8JsonWriter writer, List<UiControllerDefinition> controllers)
    {
        writer.WritePropertyName("controllers");
        writer.WriteStartArray();
        foreach (UiControllerDefinition c in controllers) c.WriteJson(writer);
        writer.WriteEndArray();
    }

    private static void ParseAnimations(JsonElement rootEl, Dictionary<string, UiAnimationDefinition> target, List<UiDiagnostic> diagnostics)
    {
        if (!rootEl.TryGetProperty("animations", out JsonElement animsEl) || animsEl.ValueKind != JsonValueKind.Object) return;
        foreach (JsonProperty p in animsEl.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Object) continue;
            var def = new UiAnimationDefinition
            {
                Name = p.Name,
                DurationSeconds = p.Value.TryGetProperty("duration", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetSingle() : 0.25f,
                Loop = p.Value.TryGetProperty("loop", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.True,
            };
            if (p.Value.TryGetProperty("tracks", out JsonElement tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in tracksEl.EnumerateArray())
                {
                    if (t.ValueKind != JsonValueKind.Object) continue;
                    string tgt = t.TryGetProperty("target", out JsonElement te) && te.ValueKind == JsonValueKind.String ? (te.GetString() ?? "") : "";
                    string propStr = t.TryGetProperty("property", out JsonElement pe) && pe.ValueKind == JsonValueKind.String ? (pe.GetString() ?? "opacity") : "opacity";
                    Enum.TryParse<UiAnimProperty>(propStr, ignoreCase: true, out UiAnimProperty prop);
                    string easeStr = t.TryGetProperty("easing", out JsonElement ee) && ee.ValueKind == JsonValueKind.String ? (ee.GetString() ?? "easeOutCubic") : "easeOutCubic";
                    Enum.TryParse<UiEasingKind>(easeStr, ignoreCase: true, out UiEasingKind ease);
                    UiPropValue from = t.TryGetProperty("from", out JsonElement fe) && UiPropValue.TryFromJson(fe, out UiPropValue? fv, out _) && fv is not null ? fv : UiPropValue.FromDouble(0);
                    UiPropValue to = t.TryGetProperty("to", out JsonElement toe) && UiPropValue.TryFromJson(toe, out UiPropValue? tv, out _) && tv is not null ? tv : UiPropValue.FromDouble(1);
                    float delay = t.TryGetProperty("delay", out JsonElement dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetSingle() : 0f;
                    float dur = t.TryGetProperty("duration", out JsonElement td) && td.ValueKind == JsonValueKind.Number ? td.GetSingle() : def.DurationSeconds;
                    def.Tracks.Add(new UiTweenTrack { Target = tgt, Property = prop, From = from, To = to, Easing = ease, DelaySeconds = delay, DurationSeconds = dur });
                }
            }
            target[p.Name] = def;
        }
    }

    private static void WriteAnimations(Utf8JsonWriter writer, Dictionary<string, UiAnimationDefinition> animations)
    {
        writer.WritePropertyName("animations");
        writer.WriteStartObject();
        foreach (var kv in animations.OrderBy(static k => k.Key, StringComparer.Ordinal))
        {
            UiAnimationDefinition a = kv.Value;
            writer.WritePropertyName(kv.Key);
            writer.WriteStartObject();
            writer.WritePropertyName("duration"); UiPropValue.WriteCanonicalNumber(writer, a.DurationSeconds);
            if (a.Loop) writer.WriteBoolean("loop", true);
            writer.WritePropertyName("tracks");
            writer.WriteStartArray();
            foreach (UiTweenTrack tr in a.Tracks)
            {
                writer.WriteStartObject();
                writer.WriteString("target", tr.Target);
                writer.WriteString("property", char.ToLowerInvariant(tr.Property.ToString()[0]) + tr.Property.ToString().Substring(1));
                writer.WritePropertyName("from"); tr.From.WriteJson(writer);
                writer.WritePropertyName("to"); tr.To.WriteJson(writer);
                writer.WriteString("easing", char.ToLowerInvariant(tr.Easing.ToString()[0]) + tr.Easing.ToString().Substring(1));
                if (tr.DelaySeconds > 0f) { writer.WritePropertyName("delay"); UiPropValue.WriteCanonicalNumber(writer, tr.DelaySeconds); }
                if (MathF.Abs(tr.DurationSeconds - a.DurationSeconds) > 1e-4f) { writer.WritePropertyName("duration"); UiPropValue.WriteCanonicalNumber(writer, tr.DurationSeconds); }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
}
