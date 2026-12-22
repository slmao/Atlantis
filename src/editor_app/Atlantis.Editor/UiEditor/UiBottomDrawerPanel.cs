using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Animations;

namespace Atlantis.Editor.UiEditor;

// Collapsible studio bottom drawer with count badges, inline editable mock data pills, Human/Ai history, and clickable diagnostics (Spec 0250 R6).
public sealed class UiBottomDrawerPanel : Border
{
    private enum DrawerTab { Mock, Timeline, History, Review, Diagnostics }

    private const double ExpandedHeight = 164.0;
    private const double CollapsedHeight = 32.0;

    private readonly UiEditorWorkspaceModel _workspace;
    private readonly Button _tabMock = MakeTabButton();
    private readonly Button _tabTimeline = MakeTabButton();
    private readonly Button _tabHistory = MakeTabButton();
    private readonly Button _tabReview = MakeTabButton();
    private readonly Button _tabDiag = MakeTabButton();
    private readonly TextBlock _actCount = MakeBadgeText(UiEditorTheme.SuccessText);
    private readonly TextBlock _animCount = MakeBadgeText(UiEditorTheme.CyanText);
    private readonly TextBlock _histCount = MakeBadgeText(UiEditorTheme.ComponentText);
    private readonly TextBlock _revCount = MakeBadgeText(UiEditorTheme.AccentLight);
    private readonly TextBlock _diagCount = MakeBadgeText(UiEditorTheme.SuccessText);
    private readonly Border _diagBadge = new() { CornerRadius = new CornerRadius(999), Padding = new Thickness(5, 0.5), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _collapseBtn = new()
    {
        Content = "▾",
        Width = 22,
        Height = 22,
        MinHeight = 22,
        Padding = new Thickness(0),
        Background = Brushes.Transparent,
        BorderBrush = Brushes.Transparent,
        Foreground = UiEditorTheme.Subtle,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
    };
    private readonly ScrollViewer _bodyScroll = new() { Padding = new Thickness(12, 8) };
    private readonly StackPanel _bodyContent = new() { Spacing = 6 };

    private DrawerTab _activeTab = DrawerTab.Mock;
    private bool _collapsed;

    public UiBottomDrawerPanel(UiEditorWorkspaceModel workspace)
    {
        _workspace = workspace;
        Height = ExpandedHeight;
        Background = UiEditorTheme.DrawerBg;
        BorderBrush = UiEditorTheme.Line;
        BorderThickness = new Thickness(0, 1, 0, 0);

        _diagBadge.Background = UiEditorTheme.SuccessSoft;
        _diagBadge.Child = _diagCount;

        _tabMock.Content = BuildTabLabel("Mock Data & Actions", WrapBadge(_actCount, UiEditorTheme.SuccessSoft));
        _tabTimeline.Content = BuildTabLabel("Timeline", WrapBadge(_animCount, UiEditorTheme.CyanSoft));
        _tabHistory.Content = BuildTabLabel("Session & History", WrapBadge(_histCount, UiEditorTheme.ComponentSoft));
        _tabReview.Content = BuildTabLabel("Review", WrapBadge(_revCount, UiEditorTheme.AccentSoft));
        _tabDiag.Content = BuildTabLabel("Diagnostics", _diagBadge);

        _tabMock.Click += (_, _) => SelectTab(DrawerTab.Mock);
        _tabTimeline.Click += (_, _) => SelectTab(DrawerTab.Timeline);
        _tabHistory.Click += (_, _) => SelectTab(DrawerTab.History);
        _tabReview.Click += (_, _) => SelectTab(DrawerTab.Review);
        _tabDiag.Click += (_, _) => SelectTab(DrawerTab.Diagnostics);
        _collapseBtn.Click += (_, _) => ToggleCollapse();

        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        tabRow.Children.Add(_tabMock);
        tabRow.Children.Add(_tabTimeline);
        tabRow.Children.Add(_tabHistory);
        tabRow.Children.Add(_tabReview);
        tabRow.Children.Add(_tabDiag);

        var headerDock = new DockPanel();
        DockPanel.SetDock(_collapseBtn, Dock.Right);
        headerDock.Children.Add(_collapseBtn);
        headerDock.Children.Add(tabRow);

        var headerBar = new Border
        {
            Height = CollapsedHeight,
            Padding = new Thickness(10, 0),
            Background = UiEditorTheme.PaneHeaderBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerDock,
        };

        _bodyScroll.Content = _bodyContent;

        var dock = new DockPanel();
        DockPanel.SetDock(headerBar, Dock.Top);
        dock.Children.Add(headerBar);
        dock.Children.Add(_bodyScroll);
        Child = dock;

        _workspace.StateChanged += OnWorkspaceStateChanged;
        Refresh();
    }

    private void OnWorkspaceStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    private void SelectTab(DrawerTab tab)
    {
        _activeTab = tab;
        if (_collapsed) ToggleCollapse();
        else Refresh();
    }

    private void ToggleCollapse()
    {
        _collapsed = !_collapsed;
        Height = _collapsed ? CollapsedHeight : ExpandedHeight;
        _bodyScroll.IsVisible = !_collapsed;
        _collapseBtn.Content = _collapsed ? "▴" : "▾";
        if (!_collapsed) Refresh();
    }

    public void Refresh()
    {
        IReadOnlyList<UiDiagnostic> diags = _workspace.Diagnostics;
        IReadOnlyList<UiTransactionRecord> hist = _workspace.GetHistory();
        int errCount = diags.Count(static d => d.Severity == UiDiagnosticSeverity.Error);

        _actCount.Text = _workspace.PreviewActions.Count.ToString();
        _animCount.Text = ((_workspace.Document?.Animations.Count ?? 0) + (_workspace.Document?.Transitions.Count ?? 0)).ToString();
        _histCount.Text = hist.Count.ToString();
        _revCount.Text = _workspace.ReviewQueue.Proposals.Count.ToString();
        _diagCount.Text = diags.Count.ToString();
        _diagBadge.Background = errCount > 0 ? UiEditorTheme.ErrorSoft : UiEditorTheme.SuccessSoft;
        _diagCount.Foreground = errCount > 0 ? UiEditorTheme.ErrorText : UiEditorTheme.SuccessText;

        StyleTab(_tabMock, _activeTab == DrawerTab.Mock);
        StyleTab(_tabTimeline, _activeTab == DrawerTab.Timeline);
        StyleTab(_tabHistory, _activeTab == DrawerTab.History);
        StyleTab(_tabReview, _activeTab == DrawerTab.Review);
        StyleTab(_tabDiag, _activeTab == DrawerTab.Diagnostics);

        if (_collapsed) return;
        _bodyContent.Children.Clear();

        switch (_activeTab)
        {
            case DrawerTab.Mock:
                RenderMockTab();
                break;
            case DrawerTab.Timeline:
                RenderTimelineTab();
                break;
            case DrawerTab.History:
                RenderHistoryTab(hist);
                break;
            case DrawerTab.Review:
                RenderReviewTab(_workspace.ReviewQueue.Proposals);
                break;
            case DrawerTab.Diagnostics:
                RenderDiagnosticsTab(diags);
                break;
        }
    }

    // Visual M8.5 animation timeline scrubber (0%/50%/100% + Play/Stop) and transitions list (Spec 0262 R4).
    private void RenderTimelineTab()
    {
        UiDocument? doc = _workspace.Document;
        if (doc is null || (doc.Animations.Count == 0 && doc.Transitions.Count == 0))
        {
            _bodyContent.Children.Add(new TextBlock
            {
                Text = "No animations or transitions defined in this document yet.",
                FontSize = 11.5,
                Foreground = UiEditorTheme.Dim,
            });
            return;
        }

        foreach (var kv in doc.Animations.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            UiAnimationDefinition anim = kv.Value;
            string name = kv.Key;
            float dur = anim.EffectiveDurationSeconds;
            bool isActive = string.Equals(_workspace.ActivePreviewAnimation, name, StringComparison.Ordinal);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(UiEditorTheme.CreatePill("ANIM", UiEditorTheme.CyanSoft, UiEditorTheme.CyanBorder, UiEditorTheme.CyanText, 9.5));
            row.Children.Add(new TextBlock { Text = name, FontSize = 11.5, FontFamily = UiEditorTheme.MonoFont, FontWeight = FontWeight.SemiBold, Foreground = isActive ? UiEditorTheme.AccentLight : UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = $"{dur:0.##}s · {anim.Tracks.Count} trk · {anim.InterruptPolicy}", FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center });

            row.Children.Add(MakeScrubBtn("0%", () => _workspace.ScrubAnimation(name, 0f)));
            row.Children.Add(MakeScrubBtn("50%", () => _workspace.ScrubAnimation(name, dur * 0.5f)));
            row.Children.Add(MakeScrubBtn("100%", () => _workspace.ScrubAnimation(name, dur)));
            row.Children.Add(MakeScrubBtn("▶", () => _workspace.PlayPreviewAnimation(name)));
            row.Children.Add(MakeScrubBtn("■", () => _workspace.StopPreviewAnimation()));
            if (isActive)
                row.Children.Add(new TextBlock { Text = $"t={_workspace.PreviewAnimationTime:0.##}s", FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.SuccessText, VerticalAlignment = VerticalAlignment.Center });

            _bodyContent.Children.Add(row);
        }

        foreach (UiTransitionDefinition tr in doc.Transitions.OrderBy(static t => t.Name, StringComparer.Ordinal))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(UiEditorTheme.CreatePill("TRANS", UiEditorTheme.ComponentSoft, UiEditorTheme.ComponentBorder, UiEditorTheme.ComponentText, 9.5));
            row.Children.Add(new TextBlock { Text = $"{tr.Name}: {tr.Trigger}:{tr.Source} ({tr.FromState ?? "*"} → {tr.ToState}) ⇒ {tr.Animation}", FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });
            _bodyContent.Children.Add(row);
        }
    }

    private static Button MakeScrubBtn(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Height = 20,
            MinHeight = 20,
            Padding = new Thickness(6, 0),
            FontSize = 10,
            FontFamily = UiEditorTheme.MonoFont,
            Background = UiEditorTheme.RaisedBg,
            BorderBrush = UiEditorTheme.LineStrong,
            CornerRadius = new CornerRadius(4),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void RenderMockTab()
    {
        var mockWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var kv in _workspace.MockData.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            string portKey = kv.Key;
            var valBox = new TextBox
            {
                Text = kv.Value,
                Width = 86,
                MinHeight = 22,
                Height = 22,
                FontSize = 11,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.SuccessText,
                Background = UiEditorTheme.InsetBg,
                BorderBrush = UiEditorTheme.LineStrong,
                Padding = new Thickness(5, 1),
                CornerRadius = new CornerRadius(4),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            valBox.LostFocus += (_, _) => _workspace.SetMockData(portKey, valBox.Text ?? "");
            valBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { _workspace.SetMockData(portKey, valBox.Text ?? ""); e.Handled = true; }
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock { Text = portKey, FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.AccentLight, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(valBox);

            mockWrap.Children.Add(new Border
            {
                Background = UiEditorTheme.CardHeaderBg,
                BorderBrush = UiEditorTheme.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 3),
                Margin = new Thickness(0, 0, 7, 6),
                Child = row,
            });
        }

        // Compact inline form to add any custom mock data port.
        var addKey = new TextBox { PlaceholderText = "+ data port", Width = 110, MinHeight = 22, Height = 22, FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line, Padding = new Thickness(5, 1) };
        var addVal = new TextBox { PlaceholderText = "value", Width = 80, MinHeight = 22, Height = 22, FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line, Padding = new Thickness(5, 1) };
        var addBtn = new Button { Content = "Set", Height = 22, MinHeight = 22, Padding = new Thickness(7, 0), FontSize = 10.5, Background = UiEditorTheme.RaisedBg, BorderBrush = UiEditorTheme.LineStrong, CornerRadius = new CornerRadius(4) };
        addBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(addKey.Text)) _workspace.SetMockData(addKey.Text.Trim(), addVal.Text ?? "");
        };
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        addRow.Children.Add(addKey);
        addRow.Children.Add(addVal);
        addRow.Children.Add(addBtn);
        mockWrap.Children.Add(addRow);
        _bodyContent.Children.Add(mockWrap);

        if (_workspace.PreviewActions.Count == 0)
        {
            _bodyContent.Children.Add(new TextBlock
            {
                Text = "Switch to Preview mode and click interactive widgets to inspect emitted actions here.",
                FontSize = 11.5,
                Foreground = UiEditorTheme.Dim,
            });
            return;
        }

        for (int i = _workspace.PreviewActions.Count - 1; i >= 0; --i)
        {
            UiPreviewActionEntry act = _workspace.PreviewActions[i];
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(UiEditorTheme.CreatePill("ACTION", UiEditorTheme.AccentSoft, UiEditorTheme.AccentBorder, UiEditorTheme.AccentLight, 9.5));
            line.Children.Add(new TextBlock { Text = $"frame {act.Frame}", FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(new TextBlock { Text = act.Action, FontSize = 11.5, FontFamily = UiEditorTheme.MonoFont, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.SuccessText, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(new TextBlock { Text = $"← {act.NodeId}", FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim, VerticalAlignment = VerticalAlignment.Center });
            _bodyContent.Children.Add(line);
        }
    }

    private void RenderHistoryTab(IReadOnlyList<UiTransactionRecord> hist)
    {
        string listen = _workspace.LoopbackServer is { } srv ? $"127.0.0.1:{srv.Port}" : "offline";
        _bodyContent.Children.Add(new TextBlock
        {
            Text = $"Doc={_workspace.DocumentId ?? "(none)"} · Rev=r{_workspace.Revision} · LastGood=r{_workspace.LastGoodRevision} · Loopback={listen}",
            FontSize = 11,
            FontFamily = UiEditorTheme.MonoFont,
            Foreground = UiEditorTheme.Subtle,
            Margin = new Thickness(0, 0, 0, 2),
        });

        for (int i = hist.Count - 1; i >= 0; --i)
        {
            UiTransactionRecord h = hist[i];
            bool isAi = h.Actor == UiActorKind.Ai;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = $"r{h.Revision}", Width = 34, FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.AccentLight, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(UiEditorTheme.CreatePill(
                isAi ? "AI" : "HUMAN",
                isAi ? UiEditorTheme.ComponentSoft : UiEditorTheme.AccentSoft,
                isAi ? UiEditorTheme.ComponentBorder : UiEditorTheme.AccentBorder,
                isAi ? UiEditorTheme.ComponentText : UiEditorTheme.AccentLight,
                9.5));
            row.Children.Add(new TextBlock
            {
                Text = h.Summary + (h.IsUndone ? " (undone)" : ""),
                FontSize = 11.5,
                Foreground = h.IsUndone ? UiEditorTheme.Dim : UiEditorTheme.Ink,
                VerticalAlignment = VerticalAlignment.Center,
            });
            _bodyContent.Children.Add(row);
        }
    }

    private void RenderDiagnosticsTab(IReadOnlyList<UiDiagnostic> diags)
    {
        if (diags.Count == 0)
        {
            var okRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            okRow.Children.Add(new TextBlock { Text = "✓ 0 Errors · 0 Warnings", FontSize = 11.5, FontFamily = UiEditorTheme.MonoFont, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.SuccessText });
            okRow.Children.Add(new TextBlock { Text = "UiDocumentValidator expanded validation clean.", FontSize = 11.5, Foreground = UiEditorTheme.Subtle });
            _bodyContent.Children.Add(okRow);
            return;
        }

        foreach (UiDiagnostic d in diags)
        {
            bool isErr = d.Severity == UiDiagnosticSeverity.Error;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(UiEditorTheme.CreatePill(
                d.Code.ToString(),
                isErr ? UiEditorTheme.ErrorSoft : UiEditorTheme.WarningSoft,
                isErr ? UiEditorTheme.ErrorBorder : UiEditorTheme.WarningBorder,
                isErr ? UiEditorTheme.ErrorText : UiEditorTheme.WarningText,
                10));
            if (!string.IsNullOrEmpty(d.NodeId))
                row.Children.Add(new TextBlock { Text = d.NodeId, FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.AccentLight, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = d.Message, FontSize = 11.5, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });

            string? targetNode = d.NodeId;
            var btn = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 24,
                Padding = new Thickness(6, 2),
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                CornerRadius = new CornerRadius(5),
            };
            btn.Click += (_, _) => _workspace.JumpToDiagnostic(d);
            _bodyContent.Children.Add(btn);
        }
    }

    private void RenderReviewTab(IReadOnlyList<UiReviewProposal> proposals)
    {
        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 0, 0, 4) };
        var sharedCheck = new CheckBox
        {
            Content = "Allow Shared Template Writes",
            IsChecked = _workspace.SharedTemplateWritesAuthorized,
            FontSize = 11,
            Foreground = _workspace.SharedTemplateWritesAuthorized ? UiEditorTheme.WarningText : UiEditorTheme.Subtle,
        };
        sharedCheck.Click += (_, _) => _workspace.SetSharedTemplateWriteAuthorization(sharedCheck.IsChecked == true);
        headerRow.Children.Add(sharedCheck);
        _bodyContent.Children.Add(headerRow);

        if (proposals.Count == 0)
        {
            _bodyContent.Children.Add(new TextBlock { Text = "No staged review proposals. Call ui.preview_diff(stageForReview: true) to stage.", FontSize = 11.5, Foreground = UiEditorTheme.Subtle });
            return;
        }
        foreach (UiReviewProposal p in proposals)
        {
            IBrush pillBg = p.Status == UiReviewStatus.Conflict ? UiEditorTheme.ErrorSoft : (p.Status == UiReviewStatus.Accepted ? UiEditorTheme.SuccessSoft : UiEditorTheme.AccentSoft);
            IBrush pillBorder = p.Status == UiReviewStatus.Conflict ? UiEditorTheme.ErrorBorder : (p.Status == UiReviewStatus.Accepted ? UiEditorTheme.SuccessBorder : UiEditorTheme.AccentBorder);
            IBrush pillFg = p.Status == UiReviewStatus.Conflict ? UiEditorTheme.ErrorText : (p.Status == UiReviewStatus.Accepted ? UiEditorTheme.SuccessText : UiEditorTheme.AccentLight);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(UiEditorTheme.CreatePill(p.Status.ToString().ToUpperInvariant(), pillBg, pillBorder, pillFg, 9.5));
            string tplTag = p.TouchesSharedTemplate ? " [TEMPLATE]" : "";
            string diagNote = p.Status == UiReviewStatus.Conflict && p.Diagnostics.FirstOrDefault(static d => d.Severity == UiDiagnosticSeverity.Error) is { } err
                ? $" · {err.Code}: {err.Message}"
                : "";
            row.Children.Add(new TextBlock
            {
                Text = $"[{p.DocumentId}@r{p.BaseRevision}] {p.GroupId}: {p.Summary}{tplTag} ({p.Diff.Count} diff, {p.ViewportDeltas.Count} vp){diagNote}",
                FontSize = 11.5,
                Foreground = p.Status == UiReviewStatus.Conflict ? UiEditorTheme.ErrorText : UiEditorTheme.Ink,
                VerticalAlignment = VerticalAlignment.Center,
            });
            string pid = p.ProposalId;
            if (p.Status == UiReviewStatus.Pending)
            {
                var acc = new Button { Content = "Accept", Height = 22, MinHeight = 22, Padding = new Thickness(8, 0), FontSize = 10.5 };
                acc.Click += (_, _) => _workspace.AcceptReviewProposal(pid);
                var rej = new Button { Content = "Reject", Height = 22, MinHeight = 22, Padding = new Thickness(8, 0), FontSize = 10.5 };
                rej.Click += (_, _) => _workspace.RejectReviewProposal(pid);
                row.Children.Add(acc);
                row.Children.Add(rej);
            }
            else if (p.Status == UiReviewStatus.Conflict)
            {
                var reb = new Button { Content = "Rebase", Height = 22, MinHeight = 22, Padding = new Thickness(8, 0), FontSize = 10.5 };
                reb.Click += (_, _) => _workspace.RebaseReviewProposal(pid);
                var retry = new Button { Content = "Retry Accept", Height = 22, MinHeight = 22, Padding = new Thickness(8, 0), FontSize = 10.5 };
                retry.Click += (_, _) => _workspace.AcceptReviewProposal(pid);
                var rej = new Button { Content = "Reject", Height = 22, MinHeight = 22, Padding = new Thickness(8, 0), FontSize = 10.5 };
                rej.Click += (_, _) => _workspace.RejectReviewProposal(pid);
                row.Children.Add(reb);
                row.Children.Add(retry);
                row.Children.Add(rej);
            }
            else if (p.Status == UiReviewStatus.Accepted)
            {
                var undo = new Button { Content = "Undo", Height = 22, MinHeight = 22, Padding = new Thickness(8, 0), FontSize = 10.5 };
                undo.Click += (_, _) => _workspace.UndoReviewProposal(pid);
                row.Children.Add(undo);
            }
            else if (p.Status == UiReviewStatus.Undone)
            {
                var redo = new Button { Content = "Redo", Height = 22, MinHeight = 22, Padding = new Thickness(8, 0), FontSize = 10.5 };
                redo.Click += (_, _) => _workspace.RedoReviewProposal(pid);
                row.Children.Add(redo);
            }
            _bodyContent.Children.Add(row);
        }
    }

    private static Button MakeTabButton() => new()
    {
        Height = 24,
        MinHeight = 24,
        Padding = new Thickness(10, 0),
        CornerRadius = new CornerRadius(5),
        BorderThickness = new Thickness(1),
    };

    private static void StyleTab(Button btn, bool active)
    {
        btn.Background = active ? UiEditorTheme.RaisedBg : Brushes.Transparent;
        btn.BorderBrush = active ? UiEditorTheme.LineStrong : Brushes.Transparent;
        btn.Foreground = active ? UiEditorTheme.Ink : UiEditorTheme.Subtle;
    }

    private static StackPanel BuildTabLabel(string title, Border badge)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(badge);
        return sp;
    }

    private static Border WrapBadge(TextBlock text, IBrush bg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(5, 0.5),
        VerticalAlignment = VerticalAlignment.Center,
        Child = text,
    };

    private static TextBlock MakeBadgeText(IBrush fg) => new()
    {
        Text = "0",
        FontSize = 10,
        FontFamily = UiEditorTheme.MonoFont,
        FontWeight = FontWeight.SemiBold,
        Foreground = fg,
        VerticalAlignment = VerticalAlignment.Center,
    };
}
