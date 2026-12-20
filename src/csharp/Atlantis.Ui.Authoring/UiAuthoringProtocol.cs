using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Authoring;

public static class UiAuthoringProtocol
{
    public const string ProtocolId = "atlantis.ui_authoring/1";

    public static string SerializeCommitRequestPayload(UiCommitRequest req)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("document", req.DocumentId);
            w.WriteNumber("expectedRevision", req.ExpectedRevision);
            w.WriteString("actor", req.Actor.ToString());
            w.WritePropertyName("operations");
            WriteOperations(w, req.Operations);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static void WriteOperations(Utf8JsonWriter w, IReadOnlyList<UiOperation> ops)
    {
        w.WriteStartArray();
        foreach (UiOperation op in ops)
        {
            w.WriteStartObject();
            w.WriteString("op", op.Op switch
            {
                UiOpKind.Insert => "insert",
                UiOpKind.Move => "move",
                UiOpKind.Reorder => "reorder",
                UiOpKind.Delete => "delete",
                UiOpKind.SetProperty => "setProp",
                UiOpKind.ClearOverride => "clearOverride",
                UiOpKind.BindData => "bind",
                UiOpKind.BindAction => "bindAction",
                UiOpKind.Unbind => "unbind",
                UiOpKind.SetLock => "setLock",
                _ => "unknown",
            });
            if (op.Parent is not null) w.WriteString("parent", op.Parent);
            if (op.Target is not null) w.WriteString("target", op.Target);
            if (op.Slot is not null) w.WriteString("slot", op.Slot);
            if (op.Index.HasValue) w.WriteNumber("index", op.Index.Value);
            if (op.NodeType is not null) w.WriteString("type", op.NodeType);
            if (op.Component is not null) w.WriteString("component", op.Component);
            if (op.Digest is not null) w.WriteString("digest", op.Digest);
            if (op.Ref is not null) w.WriteString("ref", op.Ref);
            if (op.PartId is not null) w.WriteString("partId", op.PartId);
            if (op.Property is not null) w.WriteString("property", op.Property);
            if (op.Value is not null) { w.WritePropertyName("value"); op.Value.WriteJson(w); }
            if (op.Port is not null) w.WriteString("port", op.Port);
            if (op.Source is not null) w.WriteString("source", op.Source);
            if (op.Event is not null) w.WriteString("event", op.Event);
            if (op.Action is not null) w.WriteString("action", op.Action);
            if (op.UnbindKind is not null) w.WriteString("kind", op.UnbindKind);
            if (op.UnbindKey is not null) w.WriteString("key", op.UnbindKey);
            if (op.LockScope.HasValue) w.WriteString("scope", op.LockScope.Value.ToString());
            if (op.Locked.HasValue) w.WriteBoolean("locked", op.Locked.Value);
            if (op.Props is { Count: > 0 })
            {
                w.WritePropertyName("props");
                w.WriteStartObject();
                foreach (var kv in op.Props.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(kv.Key);
                    kv.Value.WriteJson(w);
                }
                w.WriteEndObject();
            }
            if (op.Bindings is { Count: > 0 })
            {
                w.WritePropertyName("bindings");
                w.WriteStartObject();
                foreach (var kv in op.Bindings.OrderBy(p => p.Key, StringComparer.Ordinal))
                    w.WriteString(kv.Key, kv.Value);
                w.WriteEndObject();
            }
            if (op.Events is { Count: > 0 })
            {
                w.WritePropertyName("events");
                w.WriteStartObject();
                foreach (var kv in op.Events.OrderBy(p => p.Key, StringComparer.Ordinal))
                    w.WriteString(kv.Key, kv.Value);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    public static List<UiOperation> ParseOperations(JsonElement array)
    {
        var list = new List<UiOperation>();
        if (array.ValueKind != JsonValueKind.Array) return list;
        foreach (JsonElement el in array.EnumerateArray())
        {
            string opStr = GetString(el, "op") ?? string.Empty;
            UiOpKind kind = opStr switch
            {
                "insert" => UiOpKind.Insert,
                "move" => UiOpKind.Move,
                "reorder" => UiOpKind.Reorder,
                "delete" => UiOpKind.Delete,
                "setProp" => UiOpKind.SetProperty,
                "clearOverride" => UiOpKind.ClearOverride,
                "bind" or "bindData" => UiOpKind.BindData,
                "bindAction" => UiOpKind.BindAction,
                "unbind" => UiOpKind.Unbind,
                "setLock" => UiOpKind.SetLock,
                _ => throw new FormatException($"Unknown UI operation '{opStr}'."),
            };

            string? typeField = GetString(el, "type");
            string? compField = GetString(el, "component");
            if (typeField is not null && typeField.Contains('@') && compField is null)
            {
                compField = typeField;
                typeField = null;
            }

            UiPropValue? val = null;
            if (el.TryGetProperty("value", out JsonElement valEl) && UiPropValue.TryFromJson(valEl, out UiPropValue? parsedVal, out _))
                val = parsedVal;

            Dictionary<string, UiPropValue>? props = null;
            if (el.TryGetProperty("props", out JsonElement propsEl) && propsEl.ValueKind == JsonValueKind.Object)
            {
                props = new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
                foreach (JsonProperty p in propsEl.EnumerateObject())
                    if (UiPropValue.TryFromJson(p.Value, out UiPropValue? pv, out _) && pv is not null)
                        props[p.Name] = pv;
            }

            Dictionary<string, string>? bindings = null;
            if (el.TryGetProperty("bindings", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.Object)
            {
                bindings = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty p in bEl.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) bindings[p.Name] = p.Value.GetString()!;
            }

            Dictionary<string, string>? events = null;
            if (el.TryGetProperty("events", out JsonElement eEl) && eEl.ValueKind == JsonValueKind.Object)
            {
                events = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty p in eEl.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) events[p.Name] = p.Value.GetString()!;
            }

            UiLockScope? lockScope = null;
            string? scopeStr = GetString(el, "scope");
            if (scopeStr is not null && Enum.TryParse<UiLockScope>(scopeStr, ignoreCase: true, out UiLockScope ls))
                lockScope = ls;

            list.Add(new UiOperation
            {
                Op = kind,
                Parent = GetString(el, "parent"),
                Target = GetString(el, "target"),
                Slot = GetString(el, "slot"),
                Index = el.TryGetProperty("index", out JsonElement idxEl) && idxEl.ValueKind == JsonValueKind.Number ? idxEl.GetInt32() : null,
                NodeType = typeField,
                Component = compField,
                Digest = GetString(el, "digest"),
                Ref = GetString(el, "ref"),
                PartId = GetString(el, "partId"),
                Property = GetString(el, "property"),
                Value = val,
                Port = GetString(el, "port"),
                Source = GetString(el, "source"),
                Event = GetString(el, "event"),
                Action = GetString(el, "action"),
                UnbindKind = GetString(el, "kind"),
                UnbindKey = GetString(el, "key"),
                LockScope = lockScope,
                Locked = el.TryGetProperty("locked", out JsonElement lkEl) && lkEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? lkEl.GetBoolean() : null,
                Props = props,
                Bindings = bindings,
                Events = events,
            });
        }
        return list;
    }

    public static void WriteDiagnostics(Utf8JsonWriter w, IReadOnlyList<UiDiagnostic> diagnostics)
    {
        w.WriteStartArray();
        foreach (UiDiagnostic d in diagnostics)
        {
            w.WriteStartObject();
            w.WriteString("code", d.Code.ToString());
            w.WriteString("severity", d.Severity.ToString().ToLowerInvariant());
            w.WriteString("message", d.Message);
            if (d.NodeId is not null) w.WriteString("nodeId", d.NodeId);
            if (d.PartId is not null) w.WriteString("partId", d.PartId);
            if (d.Property is not null) w.WriteString("property", d.Property);
            if (d.Slot is not null) w.WriteString("slot", d.Slot);
            if (d.CurrentRevision.HasValue) w.WriteNumber("currentRevision", d.CurrentRevision.Value);
            if (d.Suggestion is not null) w.WriteString("suggestion", d.Suggestion);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    public static void WriteReceipt(Utf8JsonWriter w, UiCommitReceipt r)
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", r.Ok);
        w.WriteString("document", r.DocumentId);
        w.WriteString("requestId", r.RequestId);
        w.WriteNumber("revision", r.Revision);
        w.WriteBoolean("replayedFromCache", r.ReplayedFromCache);
        w.WritePropertyName("diff");
        w.WriteStartArray();
        foreach (UiDiffEntry d in r.Diff)
        {
            w.WriteStartObject();
            w.WriteString("kind", d.Kind);
            w.WriteString("nodeId", d.NodeId);
            if (d.Detail is not null) w.WriteString("detail", d.Detail);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WritePropertyName("mintedRefs");
        w.WriteStartObject();
        foreach (var kv in r.MintedRefs.OrderBy(p => p.Key, StringComparer.Ordinal))
            w.WriteString(kv.Key, kv.Value);
        w.WriteEndObject();
        w.WritePropertyName("diagnostics");
        WriteDiagnostics(w, r.Diagnostics);
        w.WriteEndObject();
    }

    public static UiCommitReceipt ParseReceipt(JsonElement el)
    {
        bool ok = el.GetProperty("ok").GetBoolean();
        string docId = GetString(el, "document") ?? string.Empty;
        string reqId = GetString(el, "requestId") ?? string.Empty;
        ulong rev = el.TryGetProperty("revision", out JsonElement revEl) ? revEl.GetUInt64() : 0;
        bool replayed = el.TryGetProperty("replayedFromCache", out JsonElement repEl) && repEl.GetBoolean();

        var diff = new List<UiDiffEntry>();
        if (el.TryGetProperty("diff", out JsonElement diffEl) && diffEl.ValueKind == JsonValueKind.Array)
            foreach (JsonElement d in diffEl.EnumerateArray())
                diff.Add(new(GetString(d, "kind") ?? string.Empty, GetString(d, "nodeId") ?? string.Empty, GetString(d, "detail")));

        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (el.TryGetProperty("mintedRefs", out JsonElement refsEl) && refsEl.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty p in refsEl.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) refs[p.Name] = p.Value.GetString()!;

        var diags = ParseDiagnostics(el);
        return new(ok, docId, reqId, rev, replayed, diff, diags, refs);
    }

    public static List<UiDiagnostic> ParseDiagnostics(JsonElement parent)
    {
        var diags = new List<UiDiagnostic>();
        if (!parent.TryGetProperty("diagnostics", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return diags;
        foreach (JsonElement d in arr.EnumerateArray())
        {
            Enum.TryParse<UiErrorCode>(GetString(d, "code"), ignoreCase: true, out UiErrorCode code);
            Enum.TryParse<UiDiagnosticSeverity>(GetString(d, "severity"), ignoreCase: true, out UiDiagnosticSeverity sev);
            diags.Add(new UiDiagnostic(
                code, sev, GetString(d, "message") ?? string.Empty,
                GetString(d, "nodeId"), GetString(d, "partId"), GetString(d, "property"), GetString(d, "slot"),
                d.TryGetProperty("currentRevision", out JsonElement cr) && cr.ValueKind == JsonValueKind.Number ? cr.GetUInt64() : null,
                GetString(d, "suggestion")));
        }
        return diags;
    }

    internal static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
