using System;
using System.Collections.Generic;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Tests;

internal static class TestAssert
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
    }

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Assertion failed ({message}): expected '{expected}', got '{actual}'.");
    }
}

internal static class TestFixtures
{
    public static UiWidgetCatalog CreateRaceCatalog()
    {
        var catalog = UiWidgetCatalog.Default.CloneWithExtensions();
        catalog.RegisterComponent(new UiComponentSchema(
            Specifier: "RaceHUD@1.2.0",
            Parameters: new Dictionary<string, UiPropSchema>(StringComparer.Ordinal),
            Parts: new Dictionary<string, UiComponentPartSchema>(StringComparer.Ordinal)
            {
                ["timer"] = new("timer", "Text", new HashSet<string>(StringComparer.Ordinal) { "anchor", "inset", "color", "fontSize" }),
                ["gates"] = new("gates", "ProgressBar", new HashSet<string>(StringComparer.Ordinal) { "anchor", "inset" }),
                ["pause"] = new("pause", "Button", new HashSet<string>(StringComparer.Ordinal) { "anchor", "inset", "disabled" }),
            },
            Slots: new Dictionary<string, UiSlotSchema>(StringComparer.Ordinal)
            {
                ["stats"] = new("stats", MaxCount: 1, AllowedTypes: new[] { "Counter@1.0.0", "Text" }),
            },
            RequiredBindings: new HashSet<string>(StringComparer.Ordinal) { "timer.seconds", "gates.passed", "gates.total" },
            Events: new HashSet<string>(StringComparer.Ordinal) { "pause.click" }));

        catalog.RegisterComponent(new UiComponentSchema(
            Specifier: "Counter@1.0.0",
            Parameters: new Dictionary<string, UiPropSchema>(StringComparer.Ordinal)
            {
                ["labelKey"] = new("labelKey", UiPropKind.String, UiPropValue.FromString(string.Empty)),
                ["color"] = new("color", UiPropKind.Vec4, UiPropValue.FromVec4(1, 1, 1, 1)),
            },
            Parts: new Dictionary<string, UiComponentPartSchema>(StringComparer.Ordinal),
            Slots: new Dictionary<string, UiSlotSchema>(StringComparer.Ordinal),
            RequiredBindings: new HashSet<string>(StringComparer.Ordinal) { "value" },
            Events: new HashSet<string>(StringComparer.Ordinal)));
        return catalog;
    }

    public static UiPortCatalog CreateRacePorts() =>
        new UiPortCatalog()
            .AddData("race.lapSeconds", UiPropKind.Double)
            .AddData("race.passedGates", UiPropKind.Int)
            .AddData("race.totalGates", UiPropKind.Int)
            .AddData("race.remainingGates", UiPropKind.Int)
            .AddAction("race.pause");
}
