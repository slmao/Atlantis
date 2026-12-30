using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void GiDebugViewChecks()
    {
        Check(GiDebugModel.DebugViews.Count == 11, "GiDebugModel exposes Off + 10 GI debug views");
        Check(GiDebugModel.QualityTiers.Count == 4, "GiDebugModel exposes Off/Low/Medium/High quality tiers");
        for (uint i = 0u; i <= 10u; ++i)
        {
            Check(GiDebugModel.DebugViews[(int)i].Id == i, $"GiDebugModel view index {i} matches enum value");
            Check(!string.IsNullOrWhiteSpace(GiDebugModel.LabelForDebugView(i)), $"GiDebugModel label {i} non-empty");
            Check(!string.IsNullOrWhiteSpace(GiDebugModel.ShortLabelForDebugView(i)), $"GiDebugModel short label {i} non-empty");
        }
        Check(GiDebugModel.ShortLabelForDebugView(99u) == "Off", "out-of-range GI debug view falls back to Off");
        Check(GiDebugModel.FormatVramSummary(null) == "GI telemetry unavailable", "null GiState formats fallback text");
        var high = new GiState(true, 4u, 3u, 1u, 5u, 0x1Fu, 19519232UL, 31327488UL, 128u, 101914u, 40492u,
            128u, 128u, 512u, 32768u, 0u);
        string summary = GiDebugModel.FormatVramSummary(high);
        Check(summary.Contains("Deferred") && summary.Contains("18.61 MiB") && summary.Contains("FF 128x128") &&
              summary.Contains("Surfels 32K"), "GiDebugModel formats Deferred High VRAM/FF/Surfel summary: " + summary);
        var mobile = new GiState(false, 2u, 1u, 0u, 0u, 0x25u, 3029696UL, 0UL, 64u, 4800u, 0u, 64u, 64u, 128u, 0u, 0u);
        string mobSummary = GiDebugModel.FormatVramSummary(mobile);
        Check(mobSummary.Contains("Forward") && mobSummary.Contains("2.89 MiB") && mobSummary.Contains("FF 64x64") &&
              !mobSummary.Contains("Surfels"), "GiDebugModel formats Mobile Forward Low summary: " + mobSummary);
    }
}
