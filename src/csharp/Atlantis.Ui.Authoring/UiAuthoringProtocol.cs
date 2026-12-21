using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Layout;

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
            if (req.Scope is not null)
            {
                w.WritePropertyName("scope");
                WriteScope(w, req.Scope);
            }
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
                UiOpKind.UpgradeComponent => "upgradeComponent",
                UiOpKind.SetController => "setController",
                UiOpKind.RemoveController => "removeController",
                UiOpKind.SetAnimation => "setAnimation",
                UiOpKind.RemoveAnimation => "removeAnimation",
                UiOpKind.SetTransition => "setTransition",
                UiOpKind.RemoveTransition => "removeTransition",
                UiOpKind.SetTheme => "setTheme",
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
            if (op.ControllerName is not null) w.WriteString("controllerName", op.ControllerName);
            if (op.Controller is not null) { w.WritePropertyName("controller"); op.Controller.WriteJson(w); }
            if (op.AnimationName is not null) w.WriteString("animationName", op.AnimationName);
            if (op.Animation is not null) { w.WritePropertyName("animation"); op.Animation.WriteJson(w, includeName: true); }
            if (op.TransitionName is not null) w.WriteString("transitionName", op.TransitionName);
            if (op.Transition is not null) { w.WritePropertyName("transition"); op.Transition.WriteJson(w); }
            if (op.Theme is not null) w.WriteString("theme", op.Theme);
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
                "upgradeComponent" => UiOpKind.UpgradeComponent,
                "setController" => UiOpKind.SetController,
                "removeController" => UiOpKind.RemoveController,
                "setAnimation" => UiOpKind.SetAnimation,
                "removeAnimation" => UiOpKind.RemoveAnimation,
                "setTransition" => UiOpKind.SetTransition,
                "removeTransition" => UiOpKind.RemoveTransition,
                "setTheme" => UiOpKind.SetTheme,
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

            UiControllerDefinition? ctrlDef = null;
            if (el.TryGetProperty("controller", out JsonElement ctrlEl) && ctrlEl.ValueKind == JsonValueKind.Object)
                ctrlDef = UiControllerDefinition.ParseJson(ctrlEl, new List<UiDiagnostic>());

            string? animName = GetString(el, "animationName");
            UiAnimationDefinition? animDef = null;
            if (el.TryGetProperty("animation", out JsonElement animEl) && animEl.ValueKind == JsonValueKind.Object)
                animDef = UiAnimationDefinition.ParseJson(animName ?? string.Empty, animEl, new List<UiDiagnostic>());

            string? transName = GetString(el, "transitionName");
            UiTransitionDefinition? transDef = null;
            if (el.TryGetProperty("transition", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.Object)
                transDef = UiTransitionDefinition.ParseJson(trEl, new List<UiDiagnostic>());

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
                ControllerName = GetString(el, "controllerName"),
                Controller = ctrlDef,
                AnimationName = animName,
                Animation = animDef,
                TransitionName = transName,
                Transition = transDef,
                Theme = GetString(el, "theme"),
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

    public static UiEditScope? ParseScope(JsonElement parent)
    {
        if (!parent.TryGetProperty("scope", out JsonElement s) || s.ValueKind != JsonValueKind.Object) return null;
        HashSet<string>? nodes = null;
        if (s.TryGetProperty("allowedNodeIds", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.Array)
        {
            nodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement item in nEl.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id) nodes.Add(id);
        }
        HashSet<string>? props = null;
        if (s.TryGetProperty("allowedProperties", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Array)
        {
            props = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement item in pEl.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } prop) props.Add(prop);
        }
        bool allowBindings = !s.TryGetProperty("allowBindings", out JsonElement ab) || ab.ValueKind != JsonValueKind.False;
        bool allowStructure = !s.TryGetProperty("allowStructure", out JsonElement aSt) || aSt.ValueKind != JsonValueKind.False;
        return new UiEditScope(nodes, props, allowBindings, allowStructure);
    }

    public static void WriteScope(Utf8JsonWriter w, UiEditScope scope)
    {
        w.WriteStartObject();
        if (scope.AllowedNodeIds is not null)
        {
            w.WritePropertyName("allowedNodeIds");
            w.WriteStartArray();
            foreach (string id in scope.AllowedNodeIds.OrderBy(static k => k, StringComparer.Ordinal)) w.WriteStringValue(id);
            w.WriteEndArray();
        }
        if (scope.AllowedProperties is not null)
        {
            w.WritePropertyName("allowedProperties");
            w.WriteStartArray();
            foreach (string prop in scope.AllowedProperties.OrderBy(static k => k, StringComparer.Ordinal)) w.WriteStringValue(prop);
            w.WriteEndArray();
        }
        w.WriteBoolean("allowBindings", scope.AllowBindings);
        w.WriteBoolean("allowStructure", scope.AllowStructure);
        w.WriteEndObject();
    }

    public static List<UiViewportSpec>? ParseViewports(JsonElement parent)
    {
        if (!parent.TryGetProperty("viewports", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var list = new List<UiViewportSpec>();
        foreach (JsonElement v in arr.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Object) continue;
            float width = v.TryGetProperty("width", out JsonElement wEl) ? wEl.GetSingle() : 1280f;
            float height = v.TryGetProperty("height", out JsonElement hEl) ? hEl.GetSingle() : 720f;
            string name = GetString(v, "name") ?? $"{width:F0}x{height:F0}";
            SafeAreaInsets safe = SafeAreaInsets.Zero;
            if (v.TryGetProperty("safeArea", out JsonElement sa) && sa.ValueKind == JsonValueKind.Array && sa.GetArrayLength() == 4)
                safe = new SafeAreaInsets(sa[0].GetSingle(), sa[1].GetSingle(), sa[2].GetSingle(), sa[3].GetSingle());
            list.Add(new UiViewportSpec(name, width, height, safe));
        }
        return list.Count > 0 ? list : null;
    }

    public static void WriteLocks(Utf8JsonWriter w, UiLockSet locks)
    {
        w.WriteStartObject();
        foreach (var kv in locks.All.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            w.WritePropertyName(kv.Key);
            w.WriteStartArray();
            foreach (UiLockScope sc in kv.Value.OrderBy(static s => s)) w.WriteStringValue(sc.ToString().ToLowerInvariant());
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    public static void WriteViewportProbes(Utf8JsonWriter w, IReadOnlyList<UiViewportProbeResult> probes)
    {
        w.WriteStartArray();
        foreach (UiViewportProbeResult vp in probes)
        {
            w.WriteStartObject();
            w.WriteString("viewport", vp.Viewport);
            w.WriteNumber("width", vp.Width);
            w.WriteNumber("height", vp.Height);
            w.WriteBoolean("hasOverflow", vp.HasOverflow);
            w.WriteBoolean("hasClippedInteractive", vp.HasClippedInteractive);
            w.WriteBoolean("hasLayoutConflict", vp.HasLayoutConflict);
            w.WriteNumber("focusableCount", vp.FocusableCount);
            if (vp.ActiveBreakpoints is { Count: > 0 })
            {
                w.WritePropertyName("activeBreakpoints");
                w.WriteStartArray();
                foreach (string bp in vp.ActiveBreakpoints) w.WriteStringValue(bp);
                w.WriteEndArray();
            }
            if (vp.ActiveOverlayStack is { Count: > 0 })
            {
                w.WritePropertyName("activeOverlayStack");
                w.WriteStartArray();
                foreach (string ov in vp.ActiveOverlayStack) w.WriteStringValue(ov);
                w.WriteEndArray();
            }
            if (!string.IsNullOrEmpty(vp.ActiveFocusScope))
                w.WriteString("activeFocusScope", vp.ActiveFocusScope);
            w.WritePropertyName("nodes");
            w.WriteStartArray();
            foreach (UiLayoutNodeReport n in vp.Nodes)
            {
                w.WriteStartObject();
                w.WriteString("id", n.Id);
                w.WriteString("type", n.Type);
                w.WritePropertyName("screenRect");
                w.WriteStartArray(); w.WriteNumberValue(n.ScreenRect.X); w.WriteNumberValue(n.ScreenRect.Y); w.WriteNumberValue(n.ScreenRect.Width); w.WriteNumberValue(n.ScreenRect.Height); w.WriteEndArray();
                w.WritePropertyName("canvasRect");
                w.WriteStartArray(); w.WriteNumberValue(n.CanvasRect.X); w.WriteNumberValue(n.CanvasRect.Y); w.WriteNumberValue(n.CanvasRect.Width); w.WriteNumberValue(n.CanvasRect.Height); w.WriteEndArray();
                w.WriteBoolean("visible", n.Visible);
                w.WriteBoolean("focusable", n.Focusable);
                w.WriteBoolean("clipped", n.Clipped);
                w.WriteBoolean("textOverflow", n.TextOverflow);
                // M8.2 effective size sources & resolved layout constraints for AI queries (Spec 0258 R4).
                w.WriteString("widthSource", n.WidthSource.ToString());
                w.WriteString("heightSource", n.HeightSource.ToString());
                if (n.WidthClampedMin || n.WidthClampedMax || n.HeightClampedMin || n.HeightClampedMax)
                {
                    w.WritePropertyName("clamped");
                    w.WriteStartArray();
                    if (n.WidthClampedMin) w.WriteStringValue("minWidth");
                    if (n.WidthClampedMax) w.WriteStringValue("maxWidth");
                    if (n.HeightClampedMin) w.WriteStringValue("minHeight");
                    if (n.HeightClampedMax) w.WriteStringValue("maxHeight");
                    w.WriteEndArray();
                }
                if (n.EffectiveMinWidth > 0f || n.EffectiveMinHeight > 0f)
                {
                    w.WritePropertyName("effectiveMinSize");
                    w.WriteStartArray(); w.WriteNumberValue(n.EffectiveMinWidth); w.WriteNumberValue(n.EffectiveMinHeight); w.WriteEndArray();
                }
                if (n.EffectiveMaxWidth > 0f || n.EffectiveMaxHeight > 0f)
                {
                    w.WritePropertyName("effectiveMaxSize");
                    w.WriteStartArray(); w.WriteNumberValue(n.EffectiveMaxWidth); w.WriteNumberValue(n.EffectiveMaxHeight); w.WriteEndArray();
                }
                if (n.EffectiveColumns > 0) w.WriteNumber("effectiveColumns", n.EffectiveColumns);
                if (n.ConstraintOwner is not null) w.WriteString("constraintOwner", n.ConstraintOwner);
                if (n.HasConflict) w.WriteBoolean("hasConflict", true);
                if (n.Layer is not null) w.WriteString("layer", n.Layer);
                if (n.IsOpen.HasValue) w.WriteBoolean("isOpen", n.IsOpen.Value);
                if (n.BlocksBehind) w.WriteBoolean("blocksBehind", true);
                if (n.ClickThrough) w.WriteBoolean("clickThrough", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WritePropertyName("diagnostics");
            WriteDiagnostics(w, vp.Diagnostics);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    public static void WritePreviewDiff(Utf8JsonWriter w, UiPreviewDiffResult r)
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", r.Ok);
        w.WriteNumber("baseRevision", r.BaseRevision);
        w.WriteNumber("projectedRevision", r.ProjectedRevision);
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
        foreach (var kv in r.MintedRefs.OrderBy(static p => p.Key, StringComparer.Ordinal)) w.WriteString(kv.Key, kv.Value);
        w.WriteEndObject();
        w.WritePropertyName("viewports");
        WriteViewportProbes(w, r.Viewports);
        w.WritePropertyName("diagnostics");
        WriteDiagnostics(w, r.Diagnostics);
        w.WriteEndObject();
    }

    public static void WriteAutoRepairResult(Utf8JsonWriter w, UiAutoRepairResult r)
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", r.Ok);
        w.WriteBoolean("committed", r.Committed);
        w.WriteNumber("attemptsUsed", r.AttemptsUsed);
        w.WriteNumber("remainingAttempts", r.RemainingAttempts);
        w.WriteBoolean("replayedFromCache", r.ReplayedFromCache);
        w.WriteNumber("revision", r.Revision);
        w.WritePropertyName("appliedRepairs");
        w.WriteStartArray();
        foreach (string s in r.AppliedRepairs) w.WriteStringValue(s);
        w.WriteEndArray();
        if (r.Receipt is not null) { w.WritePropertyName("receipt"); WriteReceipt(w, r.Receipt); }
        w.WritePropertyName("preview");
        WritePreviewDiff(w, r.Preview);
        w.WritePropertyName("diagnostics");
        WriteDiagnostics(w, r.Diagnostics);
        if (r.FailureHandoff is { } fh)
        {
            w.WritePropertyName("failureHandoff");
            w.WriteStartObject();
            w.WriteString("failureStage", fh.FailureStage);
            w.WritePropertyName("localizedNodeIds");
            w.WriteStartArray();
            foreach (string nid in fh.LocalizedNodeIds) w.WriteStringValue(nid);
            w.WriteEndArray();
            w.WriteString("explanation", fh.Explanation);
            w.WriteString("suggestedNextAction", fh.SuggestedNextAction);
            w.WriteBoolean("draftPreserved", fh.DraftPreserved);
            w.WriteNumber("remainingBudget", fh.RemainingBudget);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    public static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
