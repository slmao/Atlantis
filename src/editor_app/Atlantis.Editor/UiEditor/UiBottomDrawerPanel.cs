using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;

namespace Atlantis.Editor.UiEditor;

// Bottom tabbed drawer showing clickable diagnostics, mock preview data/actions, and session history.
public sealed class UiBottomDrawerPanel : TabControl
{
    private readonly UiEditorWorkspaceModel _workspace;
    private readonly ListBox _diagnosticsList = new() { FontSize = 11 };
    private readonly ListBox _actionsList = new() { FontSize = 11 };
    private readonly ListBox _historyList = new() { FontSize = 11 };
    private readonly TextBlock _sessionSummary = new() { FontSize = 11, Margin = new Thickness(4) };
    private IReadOnlyList<UiDiagnostic> _diags = Array.Empty<UiDiagnostic>();

    public UiBottomDrawerPanel(UiEditorWorkspaceModel workspace)
    {
        _workspace = workspace;
        Height = 160;

        _diagnosticsList.SelectionChanged += (_, _) =>
        {
            int idx = _diagnosticsList.SelectedIndex;
            if (idx >= 0 && idx < _diags.Count && !string.IsNullOrEmpty(_diags[idx].NodeId))
                _workspace.SelectNode(_diags[idx].NodeId);
        };

        var mockDock = new DockPanel();
        var mockRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(4) };
        var kBox = new TextBox { PlaceholderText = "data port", Width = 140, FontSize = 11 };
        var vBox = new TextBox { PlaceholderText = "mock value", Width = 180, FontSize = 11 };
        var setBtn = new Button { Content = "Set Mock", Padding = new Thickness(8, 2), FontSize = 11 };
        setBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(kBox.Text)) _workspace.SetMockData(kBox.Text.Trim(), vBox.Text ?? "");
        };
        mockRow.Children.Add(kBox);
        mockRow.Children.Add(vBox);
        mockRow.Children.Add(setBtn);
        DockPanel.SetDock(mockRow, Dock.Top);
        mockDock.Children.Add(mockRow);
        mockDock.Children.Add(_actionsList);

        var sessionDock = new DockPanel();
        DockPanel.SetDock(_sessionSummary, Dock.Top);
        sessionDock.Children.Add(_sessionSummary);
        sessionDock.Children.Add(_historyList);

        Items.Add(new TabItem { Header = "Diagnostics", Content = _diagnosticsList });
        Items.Add(new TabItem { Header = "Mock Data & Actions", Content = mockDock });
        Items.Add(new TabItem { Header = "Session & History", Content = sessionDock });

        _workspace.StateChanged += OnWorkspaceStateChanged;
        Refresh();
    }

    private void OnWorkspaceStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    public void Refresh()
    {
        _diags = _workspace.Diagnostics;
        var diagRows = new List<string>(_diags.Count);
        foreach (UiDiagnostic d in _diags)
            diagRows.Add($"[{d.Severity}] {d.Code} {(d.NodeId ?? "")}: {d.Message}");
        _diagnosticsList.ItemsSource = diagRows;

        var actRows = new List<string>(_workspace.PreviewActions.Count);
        foreach (UiPreviewActionEntry a in _workspace.PreviewActions)
            actRows.Add($"frame {a.Frame}: {a.Action} (from {a.NodeId})");
        _actionsList.ItemsSource = actRows;

        string listen = _workspace.LoopbackServer is { } srv ? $"127.0.0.1:{srv.Port}" : "offline";
        _sessionSummary.Text = $"Doc={_workspace.DocumentId ?? "(none)"} | Rev=r{_workspace.Revision} | LastGood=r{_workspace.LastGoodRevision} | Loopback={listen}";

        IReadOnlyList<UiTransactionRecord> hist = _workspace.GetHistory();
        var histRows = new List<string>(hist.Count);
        for (int i = hist.Count - 1; i >= 0; --i)
        {
            UiTransactionRecord h = hist[i];
            histRows.Add($"r{h.Revision} [{h.Actor}] {h.Summary}{(h.IsUndone ? " (undone)" : "")}");
        }
        _historyList.ItemsSource = histRows;
    }
}
