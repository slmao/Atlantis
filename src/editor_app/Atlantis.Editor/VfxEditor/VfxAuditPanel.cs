using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Editor.UiEditor;

namespace Atlantis.Editor.VfxEditor;

// Release Audit Cockpit (Desktop / Mobile budget matrix & one-click jump/fix) mirroring Animation Editor Debug (Spec 0304 R5).
internal sealed class VfxAuditPanel : ScrollViewer
{
    private readonly VfxEditorWorkspaceModel _model;
    private readonly StackPanel _root = new() { Spacing = 12, Margin = new Thickness(16, 14) };

    internal VfxAuditPanel(VfxEditorWorkspaceModel model)
    {
        _model = model;
        Background = UiEditorTheme.StageBg;
        Content = _root;
    }

    internal void Refresh()
    {
        _root.Children.Clear();
        var entries = _model.AuditEntries;
        if (entries.Count == 0)
        {
            _root.Children.Add(UiEditorTheme.CreateCard("RELEASE AUDIT", "Idle", UiEditorTheme.Subtle,
                new TextBlock { Text = "Click 'Run Local Audit' in the toolbar to evaluate all 7 official VFX assets.", Foreground = UiEditorTheme.Muted, FontSize = 12 }));
            return;
        }

        bool isMobile = _model.AuditTier == VfxAuditTier.Mobile;
        double odLimit = isMobile ? 4.0 : 24.0;
        int passCount = entries.Count(e => isMobile ? e.MobileBudgetPass : e.DesktopBudgetPass);
        int compilePass = entries.Count(static e => e.CompilePassed);
        double maxOd = entries.Max(static e => e.EstimatedPeakOverdraw);
        int maxPeak = entries.Max(static e => e.PeakLiveParticles);

        // Top 4 KPI summary cards.
        var kpiGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 10 };
        AddKpi(kpiGrid, 0, isMobile ? "MOBILE BUDGET PASS" : "DESKTOP BUDGET PASS",
            $"{passCount} / {entries.Count}",
            passCount == entries.Count ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText,
            $"Overdraw limit <= {odLimit:0.0}×");
        AddKpi(kpiGrid, 1, ".AVFX V5 COMPILE & HASH",
            $"{compilePass} / {entries.Count}",
            compilePass == entries.Count ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText,
            "Deterministic 60 Hz simulation");
        AddKpi(kpiGrid, 2, "GPU / CUSTOM MESH",
            $"{entries.Sum(static e => e.GpuComputeEmitterCount)} GPU · {entries.Sum(static e => e.CustomMeshEmitterCount)} Mesh",
            UiEditorTheme.CyanText,
            "Catalog StaticMesh GUID verified");
        AddKpi(kpiGrid, 3, "MAX PEAK / OVERDRAW",
            $"{maxPeak} · {maxOd:0.00}×",
            UiEditorTheme.Ink,
            "Evaluated across 0..72 ticks");
        _root.Children.Add(kpiGrid);

        // Matrix rows.
        var tableStack = new StackPanel { Spacing = 0 };
        tableStack.Children.Add(BuildHeaderRow(isMobile));
        foreach (VfxAuditEntry entry in entries)
        {
            bool pass = isMobile ? entry.MobileBudgetPass : entry.DesktopBudgetPass;
            bool selected = entry.DocumentId == _model.ActiveDocument.Id;
            tableStack.Children.Add(BuildAssetRow(entry, isMobile, odLimit, pass, selected));
        }

        _root.Children.Add(UiEditorTheme.CreateCard(
            $"OFFICIAL CATALOG RELEASE AUDIT MATRIX (--tier {(_model.AuditTier == VfxAuditTier.Mobile ? "mobile" : "desktop")})",
            $"{entries.Count} Assets",
            UiEditorTheme.CyanText,
            tableStack));
    }

    private static void AddKpi(Grid grid, int col, string label, string value, IBrush valBrush, string sub)
    {
        var card = new Border
        {
            Background = UiEditorTheme.CardBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(12, 10),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeight.Bold, LetterSpacing = 0.4, Foreground = UiEditorTheme.Subtle },
                    new TextBlock { Text = value, FontSize = 18, FontWeight = FontWeight.Bold, FontFamily = UiEditorTheme.MonoFont, Foreground = valBrush },
                    new TextBlock { Text = sub, FontSize = 10.5, Foreground = UiEditorTheme.Muted },
                },
            },
        };
        Grid.SetColumn(card, col);
        grid.Children.Add(card);
    }

    private static Border BuildHeaderRow(bool isMobile)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,90,90,140,100,110,130") };
        string[] cols = ["ASSET", "EMITTERS", "PEAK", "OVERDRAW", "AVFX HASH", isMobile ? "MOBILE" : "DESKTOP", "ACTION"];
        for (int i = 0; i < cols.Length; ++i)
        {
            var tb = new TextBlock { Text = cols[i], FontSize = 10, FontWeight = FontWeight.Bold, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(tb, i);
            g.Children.Add(tb);
        }
        return new Border
        {
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 6),
            Child = g,
        };
    }

    private Border BuildAssetRow(VfxAuditEntry entry, bool isMobile, double odLimit, bool pass, bool selected)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,90,90,140,100,110,130") };

        var nameCol = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                UiEditorTheme.CreateDot(VfxEditorTheme.TemplateAccent(entry.TemplateName), 8, 4),
                new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = $"{entry.TemplateName}.vfx.json", FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.Ink },
                        new TextBlock { Text = $"{entry.DocumentId} · {entry.AvfxBytes} B", FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim },
                    },
                },
            },
        };
        Grid.SetColumn(nameCol, 0);
        g.Children.Add(nameCol);

        var emCol = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = entry.EmitterCount.ToString(), FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center },
                UiEditorTheme.CreatePill(
                    entry.GpuComputeEmitterCount > 0 ? "GPU" : "CPU",
                    entry.GpuComputeEmitterCount > 0 ? VfxEditorTheme.OrangeSoft : UiEditorTheme.CyanSoft,
                    entry.GpuComputeEmitterCount > 0 ? VfxEditorTheme.OrangeBorder : UiEditorTheme.CyanBorder,
                    entry.GpuComputeEmitterCount > 0 ? VfxEditorTheme.OrangeText : UiEditorTheme.CyanText,
                    fontSize: 9.5),
            },
        };
        Grid.SetColumn(emCol, 1);
        g.Children.Add(emCol);

        var peakTb = new TextBlock { Text = entry.PeakLiveParticles.ToString(), FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(peakTb, 2);
        g.Children.Add(peakTb);

        double frac = Math.Clamp(entry.EstimatedPeakOverdraw / odLimit, 0.04, 1.0);
        var odCol = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
            Children =
            {
                new TextBlock
                {
                    Text = $"{entry.EstimatedPeakOverdraw:0.00}× / {odLimit:0.0}×",
                    FontSize = 10.5,
                    FontFamily = UiEditorTheme.MonoFont,
                    Foreground = pass ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText,
                },
                new Border
                {
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = UiEditorTheme.InsetBg,
                    BorderBrush = UiEditorTheme.Line,
                    BorderThickness = new Thickness(1),
                    Child = new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Width = frac * 116,
                        CornerRadius = new CornerRadius(3),
                        Background = pass ? UiEditorTheme.Success : UiEditorTheme.Warning,
                    },
                },
            },
        };
        Grid.SetColumn(odCol, 3);
        g.Children.Add(odCol);

        var hashTb = new TextBlock { Text = entry.SemanticHash, FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(hashTb, 4);
        g.Children.Add(hashTb);

        var verdict = UiEditorTheme.CreatePill(
            pass ? "PASS" : (isMobile && entry.GpuComputeEmitterCount > 0 ? "GPU TIER" : "WARN"),
            pass ? UiEditorTheme.SuccessSoft : UiEditorTheme.WarningSoft,
            pass ? UiEditorTheme.SuccessBorder : UiEditorTheme.WarningBorder,
            pass ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText,
            fontSize: 10);
        verdict.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(verdict, 5);
        g.Children.Add(verdict);

        string tpl = entry.TemplateName;
        string? diskPath = entry.FilePath;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(VfxEditorTheme.MakeMiniChip("Edit", () =>
        {
            if (!string.IsNullOrWhiteSpace(diskPath) && System.IO.File.Exists(diskPath))
            {
                _model.OpenFile(diskPath);
            }
            else
            {
                _model.LoadTemplate(tpl, stageDefaultMobileProposal: tpl == "impact_metal");
            }
            _model.SetWorkspaceMode(VfxWorkspaceMode.Author);
        }));
        if (!pass && tpl == "impact_metal")
        {
            actions.Children.Add(VfxEditorTheme.MakeMiniChip("AI Fix", () =>
            {
                _model.LoadTemplate(tpl, stageDefaultMobileProposal: false);
                _model.GenerateMobileProposal();
                _model.SetInspectorSubTab(VfxInspectorSubTab.AiReview);
                _model.SetWorkspaceMode(VfxWorkspaceMode.CompareAB);
            }, violet: true));
        }
        Grid.SetColumn(actions, 6);
        g.Children.Add(actions);

        return new Border
        {
            Background = selected ? UiEditorTheme.Alpha(0x1E, 0x2867EB) : Brushes.Transparent,
            BorderBrush = UiEditorTheme.LineSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 7),
            Child = g,
        };
    }
}
