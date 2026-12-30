using System;
using System.Collections.Generic;
using System.Globalization;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public readonly record struct GiDebugOption(uint Id, string Label, string ShortLabel);

// Pure Avalonia-free formatting and option metadata for Spec 0358 GI visual debug views & telemetry.
public static class GiDebugModel
{
    public static readonly IReadOnlyList<GiDebugOption> DebugViews =
    [
        new((uint)RemoteGiDebugView.Off, "Off (Final Shaded)", "Off"),
        new((uint)RemoteGiDebugView.DiffuseGiOnly, "Diffuse GI Only", "Diffuse GI"),
        new((uint)RemoteGiDebugView.WorldWeight, "World Probe Weight", "World Weight"),
        new((uint)RemoteGiDebugView.SurfelWeight, "Surfel / Screen Weight", "Surfel Weight"),
        new((uint)RemoteGiDebugView.SurfelGiOnly, "Surfel / Screen GI Only", "Surfel GI"),
        new((uint)RemoteGiDebugView.CascadeCoverage, "Cascade Coverage (Near / Far / Far-Field)", "Cascades"),
        new((uint)RemoteGiDebugView.FarFieldSkyVis, "Far-Field Sky Visibility (Spec 0352)", "Far-Field Vis"),
        new((uint)RemoteGiDebugView.SurfelBentAo, "Surfel Bent-Normal AO", "Surfel AO"),
        new((uint)RemoteGiDebugView.SpecularGiOnly, "Specular GI Only", "Specular GI"),
        new((uint)RemoteGiDebugView.SpecularWeight, "Specular GI Confidence Weight", "Specular Weight"),
        new((uint)RemoteGiDebugView.SpecularHitSource, "Specular Hit Source (SSR / Near / Far / Sky)", "Spec Hit Src"),
    ];

    public static readonly IReadOnlyList<GiDebugOption> QualityTiers =
    [
        new(1u, "Off", "Off"),
        new(2u, "Low (ProbeWorld / Mobile)", "Low"),
        new(3u, "Medium (16K Surfel + 1/4 Spec)", "Medium"),
        new(4u, "High (32K Surfel + 1/2 Spec)", "High"),
    ];

    public static string LabelForDebugView(uint id)
    {
        for (int i = 0; i < DebugViews.Count; ++i)
            if (DebugViews[i].Id == id) return DebugViews[i].Label;
        return "Off (Final Shaded)";
    }

    public static string ShortLabelForDebugView(uint id)
    {
        for (int i = 0; i < DebugViews.Count; ++i)
            if (DebugViews[i].Id == id) return DebugViews[i].ShortLabel;
        return "Off";
    }

    public static string FormatVramSummary(GiState? state)
    {
        if (state is null) return "GI telemetry unavailable";
        string path = state.DeferredActive ? "Deferred" : "Forward";
        double diffMib = state.DiffuseGiVramBytes / (1024.0 * 1024.0);
        double specMib = state.SpecularGiVramBytes / (1024.0 * 1024.0);
        string ff = state.FarFieldDimX > 0u ? $" · FF {state.FarFieldDimX}x{state.FarFieldDimZ}" : "";
        string surfel = state.SurfelCapacity > 0u ? $" · Surfels {state.SurfelCapacity / 1024u}K" : "";
        return string.Create(CultureInfo.InvariantCulture,
            $"{path} · Diff {diffMib:F2} MiB · Spec {specMib:F2} MiB{ff}{surfel}");
    }
}
