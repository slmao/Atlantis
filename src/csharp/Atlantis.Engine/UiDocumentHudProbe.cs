using System;
using System.IO;
using System.Text;
using Atlantis.Ui.Core;

namespace Atlantis.Engine;

// Minimal M1 tracer-bullet drawing a saved atlantis.ui/1 timer HUD onto legacy IHudView (Spec 0237 R4).
public sealed class UiDocumentHudProbe
{
    public UiDocument Document { get; }

    public UiDocumentHudProbe(UiDocument document)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
    }

    public static UiDocumentHudProbe LoadFromFile(string path)
    {
        string json = File.ReadAllText(path, Encoding.UTF8);
        UiParseResult parsed = UiDocumentCodec.Parse(json);
        if (!parsed.IsOk || parsed.Document is null)
            throw new FormatException($"Invalid UI document '{path}': {parsed.Diagnostics[0].Message}");
        return new UiDocumentHudProbe(parsed.Document);
    }

    public void Draw(IHudView hud, Func<string, string?>? resolveBinding = null)
    {
        DrawNode(Document.Root, hud, resolveBinding, 0f, 0f);
    }

    private static void DrawNode(UiNode node, IHudView hud, Func<string, string?>? resolveBinding, float ox, float oy)
    {
        if (node.Props.TryGetValue("visible", out UiPropValue? vis) && vis.Kind == UiPropKind.Bool && !vis.AsBool())
            return;

        float x = ox;
        float y = oy;
        float w = 0f;
        float h = 0f;
        if (node.Props.TryGetValue("size", out UiPropValue? sz) && sz.Kind == UiPropKind.Vec2)
        {
            var v = sz.AsVec2();
            w = (float)v[0];
            h = (float)v[1];
        }
        if (node.Props.TryGetValue("inset", out UiPropValue? ins) && ins.Kind == UiPropKind.Vec2)
        {
            var iv = ins.AsVec2();
            string anchor = node.Props.TryGetValue("anchor", out UiPropValue? an) && an.Kind == UiPropKind.String ? an.AsString() : "topLeft";
            float vw = hud.ViewportWidth > 0 ? hud.ViewportWidth : 1280f;
            float vh = hud.ViewportHeight > 0 ? hud.ViewportHeight : 720f;
            x += anchor.Contains("Right", StringComparison.Ordinal) ? vw - w - (float)iv[0] : (float)iv[0];
            y += anchor.Contains("Bottom", StringComparison.Ordinal) ? vh - h - (float)iv[1] : (float)iv[1];
        }

        if (node.Props.TryGetValue("backgroundColor", out UiPropValue? bg) && bg.Kind == UiPropKind.Vec4 && w > 0f && h > 0f)
        {
            var c = bg.AsVec4();
            if (c[3] > 0.0) hud.DrawRect(x, y, w, h, new HudColor((float)c[0], (float)c[1], (float)c[2], (float)c[3]));
        }

        if (string.Equals(node.Type, "Text", StringComparison.Ordinal))
        {
            string text = node.Props.TryGetValue("text", out UiPropValue? tp) && tp.Kind == UiPropKind.String ? tp.AsString() : string.Empty;
            if (resolveBinding is not null && node.Bindings.TryGetValue("text", out string? port))
                text = resolveBinding(port) ?? text;
            HudColor color = HudColor.White;
            if (node.Props.TryGetValue("color", out UiPropValue? col) && col.Kind == UiPropKind.Vec4)
            {
                var c = col.AsVec4();
                color = new HudColor((float)c[0], (float)c[1], (float)c[2], (float)c[3]);
            }
            float scale = node.Props.TryGetValue("fontSize", out UiPropValue? fs) ? MathF.Max(1f, (float)(fs.AsDouble() / 8.0)) : 2.0f;
            if (text.Length > 0) hud.DrawText(x, y, text, color, scale);
        }

        foreach (UiNode child in node.Children)
            DrawNode(child, hud, resolveBinding, x, y);
        foreach (var slot in node.Slots.Values)
            foreach (UiNode child in slot)
                DrawNode(child, hud, resolveBinding, x, y);
    }
}
