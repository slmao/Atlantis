using System;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Tests;

internal static class CodecAndSchemaTests
{
    public static void Run(string fixturesDir)
    {
        // T01: canonical load -> serialize -> reload -> re-serialize byte identity.
        string fixturePath = Path.Combine(fixturesDir, "race_hud_r42.ui.json");
        string raw = File.ReadAllText(fixturePath, Encoding.UTF8);
        UiParseResult r1 = UiDocumentCodec.Parse(raw);
        TestAssert.True(r1.IsOk && r1.Document is not null, "Fixture race_hud_r42 should parse cleanly.");

        string s1 = UiDocumentCodec.Serialize(r1.Document!);
        UiParseResult r2 = UiDocumentCodec.Parse(s1);
        TestAssert.True(r2.IsOk && r2.Document is not null, "Re-parsed canonical JSON should parse cleanly.");
        string s2 = UiDocumentCodec.Serialize(r2.Document!);
        TestAssert.Equal(s1, s2, "Second canonical save must be byte-identical (T01).");
        TestAssert.True(!s1.Contains('\r'), "Canonical output must use LF line endings.");
        TestAssert.Equal("race", r2.Document!.Root.Id, "Stable root id preserved.");
        TestAssert.Equal("RaceHUD@1.2.0", r2.Document.Root.Component?.Specifier, "Component ref preserved.");
        TestAssert.Equal("topLeft", r2.Document.Root.Overrides["timer"]["anchor"].AsString(), "Override preserved.");
        TestAssert.Equal("race.lapSeconds", r2.Document.Root.Bindings["timer.seconds"], "Binding preserved.");
        TestAssert.Equal("race.pause", r2.Document.Root.Events["pause.click"].Action, "Event preserved.");

        // Validate against component + port catalog.
        var catalog = TestFixtures.CreateRaceCatalog();
        var ports = TestFixtures.CreateRacePorts();
        var diags = catalog.ValidateDocument(r2.Document, ports);
        TestAssert.Equal(0, diags.Count, "Valid race-hud must pass catalog and port validation.");

        // Unknown future schema opens read-only with warning.
        UiParseResult future = UiDocumentCodec.Parse("{\"schema\":\"atlantis.ui/2\",\"id\":\"future-hud\",\"canvas\":{\"reference\":[1920,1080]},\"root\":{\"id\":\"r\",\"type\":\"Panel\"}}");
        TestAssert.True(future.Document is not null && future.Document.IsReadOnlyFutureVersion, "atlantis.ui/2 must open read-only.");
        TestAssert.True(future.Diagnostics.Any(d => d.Code == UiErrorCode.UnsupportedSchemaVersion), "Expected UnsupportedSchemaVersion warning.");

        // Float shortest round-trip and Stack layout-controlled property diagnostic.
        var stackDoc = new UiDocument
        {
            Id = "ruins-menu",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Contain, true),
            Root = new UiNode
            {
                Id = "menu_stack",
                Type = "Stack",
                Children =
                {
                    new UiNode
                    {
                        Id = "btn_start",
                        Type = "Button",
                        Props = { ["anchor"] = UiPropValue.FromString("topRight"), ["opacity"] = UiPropValue.FromDouble(0.875) },
                    },
                },
            },
        };
        string stackJson = UiDocumentCodec.Serialize(stackDoc);
        UiParseResult stackParsed = UiDocumentCodec.Parse(stackJson);
        TestAssert.True(stackParsed.IsOk, "Stack doc must parse.");
        TestAssert.Equal(0.875, stackParsed.Document!.Root.Children[0].Props["opacity"].AsDouble(), "Float round-trip.");
        var stackDiags = UiWidgetCatalog.Default.ValidateDocument(stackParsed.Document);
        TestAssert.True(stackDiags.Any(d => d.Code == UiErrorCode.LayoutControlledProperty && d.NodeId == "btn_start" && d.Property == "anchor"),
            "Child anchor inside Stack must trigger LayoutControlledProperty.");

        Console.WriteLine("PASS ui-codec-schema");
    }
}
