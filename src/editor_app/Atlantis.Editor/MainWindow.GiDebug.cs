using System;
using System.Collections.Generic;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace Atlantis.Editor;

// Spec 0358 R4 / ADR 0392 D3: Viewport View-menu GI Debug View & Quality Tier switcher with live VRAM summary.
public sealed partial class MainWindow
{
    private readonly Button _giDebugButton = new() { Content = "GI Debug", Focusable = true, IsEnabled = false };
    private readonly TextBlock _giDebugStatusLine = EditorVisuals.Secondary("Disconnected");
    private readonly List<(uint Id, Button Button)> _giDebugViewButtons = new();
    private readonly List<(uint Id, Button Button)> _giQualityTierButtons = new();
    private Flyout? _giDebugFlyout;
    private GiState? _giState;
    private bool _giDebugSupported;

    private void ConfigureGiDebugMenu()
    {
        var panel = EditorVisuals.Stack(6);
        panel.MinWidth = 280;
        panel.Children.Add(EditorVisuals.SectionTitle("GI Visual Debug View"));
        _giDebugStatusLine.TextWrapping = TextWrapping.Wrap;
        _giDebugStatusLine.MaxWidth = 280;
        panel.Children.Add(_giDebugStatusLine);

        var viewList = EditorVisuals.Stack(2);
        foreach (GiDebugOption opt in GiDebugModel.DebugViews)
        {
            var btn = new Button
            {
                Content = opt.Label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 25,
                Padding = new Thickness(8, 2),
                FontSize = 11.5,
            };
            btn.Classes.Add("seg-button");
            AutomationProperties.SetName(btn, "GI Debug " + opt.ShortLabel);
            uint viewId = opt.Id;
            btn.Click += (_, _) => ApplyGiViewSelection(new SetGiViewRequest(DebugView: viewId));
            _giDebugViewButtons.Add((viewId, btn));
            viewList.Children.Add(btn);
        }
        panel.Children.Add(viewList);
        panel.Children.Add(new Separator());
        panel.Children.Add(EditorVisuals.SectionTitle("GI Quality Tier"));

        var tierRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        foreach (GiDebugOption tier in GiDebugModel.QualityTiers)
        {
            var btn = new Button { Content = tier.ShortLabel, MinWidth = 58, Padding = new Thickness(6, 3), FontSize = 11.5 };
            btn.Classes.Add("seg-button");
            AutomationProperties.SetName(btn, "GI Quality " + tier.ShortLabel);
            ToolTip.SetTip(btn, tier.Label);
            uint tierId = tier.Id;
            btn.Click += (_, _) => ApplyGiViewSelection(new SetGiViewRequest(QualityTier: tierId));
            _giQualityTierButtons.Add((tierId, btn));
            tierRow.Children.Add(btn);
        }
        panel.Children.Add(tierRow);

        _giDebugFlyout = new Flyout
        {
            Content = panel,
            Placement = PlacementMode.RightEdgeAlignedTop,
        };
        _giDebugFlyout.Opening += (_, _) => RefreshGiDebugState();
        _giDebugButton.Flyout = _giDebugFlyout;
        _giDebugButton.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Chart, text ?? "GI Debug"));
        AutomationProperties.SetName(_giDebugButton, "GI Debug");
        ToolTip.SetShowOnDisabled(_giDebugButton, true);
        UpdateGiDebugMenu();
    }

    private void UpdateGiDebugMenu()
    {
        bool enabled = _worker is not null && _giDebugSupported && !_shuttingDown;
        _giDebugButton.IsEnabled = enabled;
        uint activeView = _giState?.DebugView ?? 0u;
        uint activeTier = _giState?.QualityTier ?? 0u;
        _giDebugButton.Content = activeView == 0u
            ? "GI Debug  ›"
            : $"GI Debug: {GiDebugModel.ShortLabelForDebugView(activeView)}  ›";
        ToolTip.SetTip(_giDebugButton, enabled
            ? GiDebugModel.FormatVramSummary(_giState)
            : "GI Debug requires a connected Runtime supporting Spec 0358");
        _giDebugStatusLine.Text = enabled ? GiDebugModel.FormatVramSummary(_giState) : "Runtime GI debug unavailable.";
        foreach (var (id, btn) in _giDebugViewButtons)
            btn.Classes.Set("seg-active", id == activeView);
        foreach (var (id, btn) in _giQualityTierButtons)
        {
            bool deferredOnly = id >= 3u;
            btn.IsEnabled = enabled && (!deferredOnly || (_giState?.DeferredActive ?? true));
            btn.Classes.Set("seg-active", id == activeTier);
        }
    }

    private void RefreshGiDebugState()
    {
        if (_worker is not { } worker || !_giDebugSupported || _shuttingDown) return;
        worker.QueryGiState((result, error) =>
        {
            if (!ReferenceEquals(_worker, worker) || _shuttingDown) return;
            if (result is { IsOk: true, Value: { } state })
            {
                _giState = state;
                UpdateGiDebugMenu();
            }
            else if (error is not null)
            {
                _giDebugStatusLine.Text = "GI query failed: " + error;
            }
        });
    }

    private void ApplyGiViewSelection(SetGiViewRequest request)
    {
        if (_worker is not { } worker || !_giDebugSupported || _shuttingDown) return;
        worker.SetGiView(request, (result, error) =>
        {
            if (!ReferenceEquals(_worker, worker) || _shuttingDown) return;
            if (result is { IsOk: true, Value: { } state })
            {
                _giState = state;
                UpdateGiDebugMenu();
            }
            else
            {
                string reason = error ?? result?.Error?.ToString() ?? "Unknown";
                _giDebugStatusLine.Text = "GI update refused: " + reason;
            }
        });
    }
}
