using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Themes;

namespace Atlantis.Ui.Tests;

// Verifies Spec 0240 (UI-M4): components, overrides, upgrade conflicts, themes, breakpoints, controllers, 0 B/frame bindings, and T05 equivalence.
internal static class ComponentsThemesBindingsTests
{
    public static void Run()
    {
        TestComponentsOverridesAndUpgrade();
        TestThemesBreakpointsAndControllers();
        TestZeroAllocBindingsAndT05ManualVsProgrammatic();
        Console.WriteLine("PASS ui-components-themes-bindings");
    }

    private static void TestComponentsOverridesAndUpgrade()
    {
        const string counterJson = """
        {
          "schema": "atlantis.ui_component/1",
          "id": "Counter",
          "version": "1.0.0",
          "parts": { "value": { "widgetType": "Text", "exposedProps": ["text", "labelKey", "color", "fontSize", "size"] } },
          "requiredBindings": ["value"],
          "root": {
            "id": "root",
            "type": "Panel",
            "props": { "size": [200, 24] },
            "children": [
              { "id": "value", "type": "Text", "props": { "size": [200, 24], "text": "0", "color": "$token:Accent.Gold" } }
            ]
          }
        }
        """;

        const string hudV1Json = """
        {
          "schema": "atlantis.ui_component/1",
          "id": "RaceHUD",
          "version": "1.2.0",
          "parts": {
            "timer": { "widgetType": "Text", "exposedProps": ["anchor", "inset", "fontSize", "size"] },
            "pause": { "widgetType": "Button", "exposedProps": ["anchor", "inset", "label", "size"] }
          },
          "slots": {
            "stats": { "maxCount": 1, "allowedTypes": ["Counter@1.0.0", "Text"] }
          },
          "events": ["pause.click"],
          "root": {
            "id": "hudRoot",
            "type": "Panel",
            "props": { "anchor": "stretch" },
            "children": [
              { "id": "timer", "type": "Text", "props": { "anchor": "topLeft", "inset": [20, 20], "size": [220, 32], "text": "0.00S" } },
              { "id": "statsBox", "slotTarget": "stats", "type": "Stack", "props": { "anchor": "topLeft", "inset": [20, 60], "size": [240, 40], "direction": "vertical" } },
              { "id": "pause", "type": "Button", "props": { "anchor": "topRight", "inset": [20, 20], "size": [96, 36], "label": "PAUSE" } }
            ]
          }
        }
        """;

        var (counter, cDiags) = UiComponentDefinition.Parse(counterJson);
        TestAssert.True(counter is not null && cDiags.Count == 0, "Counter@1.0.0 parses cleanly");
        var (hudV1, hDiags) = UiComponentDefinition.Parse(hudV1Json);
        TestAssert.True(hudV1 is not null && hDiags.Count == 0, "RaceHUD@1.2.0 parses cleanly");

        var reg = new UiComponentRegistry();
        reg.Register(counter!);
        reg.Register(hudV1!);

        const string docJson = """
        {
          "schema": "atlantis.ui/1",
          "id": "race-hud",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "theme": "Circuit@2.0.0",
          "root": {
            "id": "race",
            "component": "RaceHUD@1.2.0",
            "overrides": {
              "timer": { "anchor": "topRight", "inset": [24, 24] }
            },
            "slots": {
              "stats": [
                {
                  "id": "rem",
                  "component": "Counter@1.0.0",
                  "bindings": { "value": "race.remainingGates" }
                }
              ]
            },
            "events": { "pause.click": { "action": "race.pause" } }
          }
        }
        """;
        UiDocument doc = UiDocumentCodec.Parse(docJson).Document!;
        var themes = new UiThemeRegistry();
        var (theme, _) = UiThemeDefinition.Parse("""
        {
          "schema": "atlantis.ui_theme/1",
          "id": "Circuit",
          "version": "2.0.0",
          "colors": { "Accent.Gold": [1, 0.85, 0.2, 1] }
        }
        """);
        themes.Register(theme!);

        UiResolvedDocument resolved = UiComponentResolver.Resolve(doc, reg, themes, 1280f);
        TestAssert.True(!resolved.Diagnostics.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "Resolved cleanly");
        UiNode? timer = resolved.Resolved.Root.FindNode("race/timer");
        TestAssert.True(timer is not null && timer.Props["anchor"].AsString() == "topRight", "Instance override applied to timer");
        TestAssert.Equal(UiPropProvenance.InstanceOverride, resolved.Provenance["race/timer.anchor"], "Override provenance tracked");
        UiNode? remVal = resolved.Resolved.Root.FindNode("rem/value");
        TestAssert.True(remVal is not null && remVal.Bindings["text"] == "race.remainingGates", "Nested component binding routed");
        TestAssert.Equal(UiPropProvenance.Theme, resolved.Provenance["rem/value.color"], "Theme token resolved with Theme provenance");

        // Digest mismatch check.
        UiDocument badDigestDoc = doc.DeepClone();
        badDigestDoc.Root.Component = new UiComponentRef("RaceHUD", "1.2.0", "sha256:deadbeef");
        UiResolvedDocument badDigestRes = UiComponentResolver.Resolve(badDigestDoc, reg, themes, 1280f);
        TestAssert.True(badDigestRes.Diagnostics.Any(static d => d.Code == UiErrorCode.ComponentDigestMismatch), "Digest mismatch diagnosed");

        // Cyclic component reference check.
        const string cycA = """{ "schema":"atlantis.ui_component/1", "id":"CycA", "version":"1.0.0", "root":{ "id":"r", "component":"CycA@1.0.0" } }""";
        var (cycDef, _) = UiComponentDefinition.Parse(cycA);
        reg.Register(cycDef!);
        var cycDoc = new UiDocument { Id = "cyc", Root = new UiNode { Id = "c", Component = new UiComponentRef("CycA", "1.0.0") } };
        UiResolvedDocument cycRes = UiComponentResolver.Resolve(cycDoc, reg, themes, 1280f);
        TestAssert.True(cycRes.Diagnostics.Any(static d => d.Code == UiErrorCode.CyclicComponentReference), "Cyclic component diagnosed");

        // Upgrade safety: removing 'stats' slot and 'timer' part must be reported without mutating doc.
        const string hudV2Breaking = """
        {
          "schema": "atlantis.ui_component/1",
          "id": "RaceHUD",
          "version": "2.0.0",
          "parts": { "pause": { "widgetType": "Button", "exposedProps": ["label"] } },
          "slots": {},
          "root": { "id": "hudRoot", "type": "Panel", "props": { "anchor": "stretch" } }
        }
        """;
        var (v2Break, _) = UiComponentDefinition.Parse(hudV2Breaking);
        UiUpgradeReport breakReport = UiComponentUpgrader.CheckUpgrade(doc, "race", v2Break!);
        TestAssert.True(!breakReport.CanUpgrade, "Breaking upgrade refused");
        TestAssert.True(breakReport.Conflicts.Any(static d => d.Code == UiErrorCode.UpgradePartRemoved), "Removed part conflict reported");
        TestAssert.True(breakReport.Conflicts.Any(static d => d.Code == UiErrorCode.UpgradeSlotRemoved), "Removed slot conflict reported");
        TestAssert.Equal("RaceHUD@1.2.0", doc.Root.Component!.Specifier, "Original document untouched on failed upgrade check");

        // Compatible upgrade preserves overrides.
        const string hudV13Compat = """
        {
          "schema": "atlantis.ui_component/1",
          "id": "RaceHUD",
          "version": "1.3.0",
          "parts": {
            "timer": { "widgetType": "Text", "exposedProps": ["anchor", "inset", "fontSize", "size"] },
            "pause": { "widgetType": "Button", "exposedProps": ["anchor", "inset", "label", "size"] }
          },
          "slots": { "stats": { "maxCount": 2, "allowedTypes": ["Counter@1.0.0", "Text"] } },
          "root": { "id": "hudRoot", "type": "Panel", "props": { "anchor": "stretch" } }
        }
        """;
        var (v13, _) = UiComponentDefinition.Parse(hudV13Compat);
        UiUpgradeReport okReport = UiComponentUpgrader.CheckUpgrade(doc, "race", v13!);
        TestAssert.True(okReport.CanUpgrade && okReport.PreservedOverrides.Contains("timer.anchor"), "Compatible upgrade preserves overrides");
    }

    private static void TestThemesBreakpointsAndControllers()
    {
        const string docJson = """
        {
          "schema": "atlantis.ui/1",
          "id": "menu-ctrl",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "theme": "Dark@1.0.0",
          "breakpoints": [
            {
              "id": "compact",
              "maxWidth": 900,
              "overrides": {
                "title": { "fontSize": 18 }
              }
            }
          ],
          "controllers": [
            {
              "name": "saveState",
              "pages": ["hasSave", "noSave"],
              "defaultPage": "hasSave",
              "gears": [
                {
                  "target": "continueBtn",
                  "property": "visible",
                  "values": { "hasSave": true, "noSave": false }
                }
              ]
            }
          ],
          "root": {
            "id": "root",
            "type": "Stack",
            "props": { "anchor": "topLeft", "size": [480, 300], "direction": "vertical", "gap": 10 },
            "children": [
              { "id": "title", "type": "Text", "props": { "size": [400, 32], "fontSize": 28, "text": "TITLE", "color": "$token:Missing.Color" } },
              { "id": "startBtn", "itemKey": "start", "type": "Button", "props": { "size": [300, 44], "label": "START" } },
              { "id": "continueBtn", "itemKey": "continue", "type": "Button", "props": { "size": [300, 44], "label": "CONTINUE" } },
              { "id": "quitBtn", "itemKey": "quit", "type": "Button", "props": { "size": [300, 44], "label": "QUIT" } }
            ]
          }
        }
        """;

        UiDocument doc = UiDocumentCodec.Parse(docJson).Document!;
        // Round-trip canonical codec preserves breakpoints, controllers, and itemKey.
        string serialized = UiDocumentCodec.Serialize(doc);
        UiDocument reparsed = UiDocumentCodec.Parse(serialized).Document!;
        TestAssert.Equal(serialized, UiDocumentCodec.Serialize(reparsed), "M4 document round-trip byte-identical");

        var cat = new UiProjectCatalog();
        var (darkTheme, _) = UiThemeDefinition.Parse("""{ "schema":"atlantis.ui_theme/1", "id":"Dark", "version":"1.0.0", "colors":{} }""");
        cat.Themes.Register(darkTheme!);

        using var inst = new UiInstance(reparsed, catalog: cat);
        inst.AttachViewport(1280, 720);
        inst.UpdateLayout();
        TestAssert.True(inst.Diagnostics.Any(static d => d.Code == UiErrorCode.MissingThemeToken), "MissingThemeToken warning emitted");
        TestAssert.Equal(28.0, inst.FindNode("title")!.Source.Props["fontSize"].AsDouble(), "Wide viewport keeps default fontSize=28");

        // Breakpoint switches cleanly when crossing <=900px width.
        inst.AttachViewport(800, 600);
        inst.UpdateLayout();
        TestAssert.Equal(18.0, inst.FindNode("title")!.Source.Props["fontSize"].AsDouble(), "Compact breakpoint overrides fontSize=18");

        // Controller page switch hides focused 'continueBtn', reflows Stack, and recovers focus cleanly.
        float quitYWithContinue = inst.FindNode("quitBtn")!.CanvasRect.Y;
        TestAssert.True(inst.SetFocus("continueBtn"), "Focus set on continueBtn");
        TestAssert.Equal("continueBtn", inst.FocusedNodeId!, "Focused node is continueBtn");
        TestAssert.True(inst.SetControllerPage("saveState", "noSave"), "Controller switches to noSave");
        TestAssert.True(!inst.FindNode("continueBtn")!.IsVisible, "continueBtn hidden in noSave");
        TestAssert.True(inst.FindNode("quitBtn")!.CanvasRect.Y < quitYWithContinue, "Stack reflowed quitBtn upward");
        TestAssert.True(inst.FocusedNodeId is not null && inst.FocusedNodeId != "continueBtn", "Focus repaired to next valid control");
    }

    private static void TestZeroAllocBindingsAndT05ManualVsProgrammatic()
    {
        const string catJson = """
        {
          "schema": "atlantis.ui_catalog/1",
          "dataPorts": [
            { "name": "race.progress", "type": "Double", "sampleValue": "0.5" },
            { "name": "race.remainingGates", "type": "Int", "format": "REMAINING {0}", "sampleValue": "4" }
          ],
          "actions": [{ "name": "race.pause" }],
          "localization": {
            "en": { "race.remaining": "REMAINING {0}" },
            "zh-CN": { "race.remaining": "剩余 {0}" }
          }
        }
        """;
        var (cat, _) = UiProjectCatalog.Parse(catJson);
        TestAssert.True(cat is not null, "ui_catalog parses cleanly");

        const string baseDocJson = """
        {
          "schema": "atlantis.ui/1",
          "id": "t05-hud",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "root": {
            "id": "root",
            "type": "Stack",
            "props": { "anchor": "topLeft", "inset": [20, 20], "size": [300, 120], "direction": "vertical", "gap": 8 },
            "children": [
              { "id": "bar", "type": "ProgressBar", "props": { "size": [260, 16], "value": 0 }, "bindings": { "value": "race.progress" } }
            ]
          }
        }
        """;

        // Path A (manual authoring) vs Path B (programmatic batch): must produce identical layout rects, hit targets, and actions (T05).
        var sessionA = new UiAuthoringSession(ports: cat!.BuildPortCatalog());
        sessionA.OpenJson(baseDocJson);
        UiCommitReceipt recA1 = sessionA.Commit(new UiCommitRequest("t05-hud", 1, "m-1", new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Text", Ref = "$c", Props = new Dictionary<string, UiPropValue> { ["size"] = UiPropValue.FromVec2(260, 24), ["textKey"] = UiPropValue.FromString("race.remaining") } },
        }, UiActorKind.Human));
        TestAssert.True(recA1.Ok, "Manual insert succeeds");
        string manualId = recA1.MintedRefs["$c"];
        sessionA.Commit(new UiCommitRequest("t05-hud", 2, "m-2", new[]
        {
            new UiOperation { Op = UiOpKind.BindData, Target = manualId, Port = "text", Source = "race.remainingGates" },
        }, UiActorKind.Human));
        sessionA.TryRead("t05-hud", out UiDocument? docManual, out _, out _);

        var sessionB = new UiAuthoringSession(ports: cat.BuildPortCatalog(), policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        sessionB.OpenJson(baseDocJson);
        UiCommitReceipt recB = sessionB.Commit(new UiCommitRequest("t05-hud", 1, "ai-1", new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Text", Ref = "$c", Props = new Dictionary<string, UiPropValue> { ["size"] = UiPropValue.FromVec2(260, 24), ["textKey"] = UiPropValue.FromString("race.remaining") } },
            new UiOperation { Op = UiOpKind.BindData, Target = "$c", Port = "text", Source = "race.remainingGates" },
        }, UiActorKind.Ai));
        TestAssert.True(recB.Ok, "Programmatic insert+bind succeeds");
        string progId = recB.MintedRefs["$c"];
        sessionB.TryRead("t05-hud", out UiDocument? docProg, out _, out _);

        var dataA = new UiDataContext();
        var dataB = new UiDataContext();
        UiPortId progPortA = dataA.RegisterPort("race.progress", UiPropKind.Double);
        UiPortId remPortA = dataA.RegisterPort("race.remainingGates", UiPropKind.Int);
        dataA.SetFloat(progPortA, 0.5);
        dataA.SetInt(remPortA, 2);
        dataB.SetFloat("race.progress", 0.5);
        dataB.SetInt("race.remainingGates", 2);

        using var instA = new UiInstance(docManual!, catalog: cat, data: dataA, locale: "zh-CN");
        using var instB = new UiInstance(docProg!, catalog: cat, data: dataB, locale: "zh-CN");
        instA.AttachViewport(1280, 720);
        instB.AttachViewport(1280, 720);
        instA.UpdateLayout();
        instB.UpdateLayout();

        TestAssert.Equal(instA.FindNode(manualId)!.ScreenRect, instB.FindNode(progId)!.ScreenRect, "T05 manual vs programmatic rect parity");
        TestAssert.Equal("剩余 2", instA.FindNode(manualId)!.GetEffectiveText(), "Localized binding formatted in zh-CN");
        TestAssert.Equal("剩余 2", instB.FindNode(progId)!.GetEffectiveText(), "Programmatic binding formatted identically");

        // 0 B/frame steady-state allocation verification on numeric progress updates.
        _ = instA.BuildBatches();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; ++i)
        {
            dataA.SetFloat(progPortA, (i % 100) * 0.01);
            _ = instA.BuildBatches();
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        TestAssert.Equal(0L, after - before, $"Expected 0 B steady-state binding/batch allocation, got {after - before} B");
    }
}
