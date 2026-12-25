using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Atlantis.Animation.Authoring;
using Atlantis.Editor.Model.AnimationEditor;
using Atlantis.Editor.UiEditor;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Atlantis.Editor.AnimationEditor;

// Read-only PlaytestObserve Debug Cockpit: purple banner, report/jump cards, annotated graph, colored tick strip & edge evaluations (Spec 0297 R5).
internal sealed class AnimDebugPanel : DockPanel
{
    private readonly AnimationControllerWorkspaceModel _ctrl;
    private readonly Action _onJumpToController;
    private readonly Border _bannerModePill;
    private readonly TextBlock _bannerModeText;
    private readonly Border _bannerRevPill;
    private readonly TextBlock _bannerRevText;
    private readonly Border _bannerStalePill;
    private readonly TextBlock _bannerStaleText;

    private readonly StackPanel _leftCards = new() { Spacing = 10 };
    private readonly AnimControllerGraphCanvas _graphCanvas;
    private readonly TickStripSurface _tickStrip;
    private readonly Slider _tickSlider = new() { Minimum = 0, Maximum = 0, Value = 0 };
    private readonly TextBlock _tickSummary = new() { FontFamily = UiEditorTheme.MonoFont, FontSize = 11, Foreground = UiEditorTheme.Ink, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _rightCards = new() { Spacing = 10 };
    private bool _syncing;

    public AnimDebugPanel(AnimationControllerWorkspaceModel ctrl, Action onJumpToController)
    {
        _ctrl = ctrl;
        _onJumpToController = onJumpToController;
        Background = UiEditorTheme.AppBg;

        // Top purple read-only observation banner.
        _bannerModePill = UiEditorTheme.CreatePill("PlaytestObserve · Read-Only", UiEditorTheme.ComponentSoft, UiEditorTheme.ComponentBorder, UiEditorTheme.ComponentText, fontSize: 10.5);
        _bannerModeText = (TextBlock)_bannerModePill.Child!;
        _bannerRevPill = UiEditorTheme.CreatePill("No Report", UiEditorTheme.ChipDarkBg, UiEditorTheme.LineStrong, UiEditorTheme.Muted, fontSize: 10.5);
        _bannerRevText = (TextBlock)_bannerRevPill.Child!;
        _bannerStalePill = UiEditorTheme.CreatePill("STALE vs live draft", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, fontSize: 10.5);
        _bannerStaleText = (TextBlock)_bannerStalePill.Child!;
        _bannerStalePill.IsVisible = false;

        var bannerLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        bannerLeft.Children.Add(UiEditorTheme.CreateIcon(AnimEditorTheme.IconDebug, UiEditorTheme.ComponentText, 14));
        bannerLeft.Children.Add(_bannerModePill);
        bannerLeft.Children.Add(_bannerRevPill);
        bannerLeft.Children.Add(_bannerStalePill);

        var jumpCtrlBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconGraph, "Open in Controller", _onJumpToController, height: 24);
        var exitBtn = AnimEditorTheme.MakeToolButton(AnimEditorTheme.IconUnlock, "Exit Observe", () => _ctrl.ExitPlaytestObservation(), height: 24);
        var bannerRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { jumpCtrlBtn, exitBtn } };

        var bannerDock = new DockPanel();
        DockPanel.SetDock(bannerRight, Dock.Right);
        bannerDock.Children.Add(bannerRight);
        bannerDock.Children.Add(bannerLeft);

        var banner = new Border
        {
            Height = 36,
            Padding = new Thickness(12, 0),
            Background = AnimEditorTheme.PurpleBannerBg,
            BorderBrush = UiEditorTheme.ComponentBorder,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = bannerDock,
        };
        DockPanel.SetDock(banner, Dock.Top);
        Children.Add(banner);

        // 3-pane cockpit with GridSplitters.
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("272,4,*,4,344") };

        // Left dock: Verification Report, Verified Characters, Failure Jump Targets.
        var leftDock = new DockPanel { Background = UiEditorTheme.DockBg };
        var leftHead = UiEditorTheme.CreatePaneHeader("VERIFICATION REPORT");
        DockPanel.SetDock(leftHead, Dock.Top);
        leftDock.Children.Add(leftHead);
        leftDock.Children.Add(new ScrollViewer { Padding = new Thickness(10), Content = _leftCards });
        var leftBorder = new Border { BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(0, 0, 1, 0), Child = leftDock };
        Grid.SetColumn(leftBorder, 0);
        body.Children.Add(leftBorder);

        var splitL = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitL, 1);
        body.Children.Add(splitL);

        // Center: Read-only annotated graph + colored recorded tick scrubber.
        _graphCanvas = new AnimControllerGraphCanvas(_ctrl, readOnly: true, showLivePip: false);
        _tickStrip = new TickStripSurface(_ctrl);
        _tickSlider.PropertyChanged += (_, e) =>
        {
            if (!_syncing && e.Property == RangeBase.ValueProperty)
                _ctrl.ScrubPlaytestTick((int)Math.Round(_tickSlider.Value));
        };

        var prevTickBtn = AnimEditorTheme.MakeIconButton(AnimEditorTheme.IconStepBack, "Previous Tick", () => _ctrl.ScrubPlaytestTick(_ctrl.PlaytestCursorIndex - 1));
        var nextTickBtn = AnimEditorTheme.MakeIconButton(AnimEditorTheme.IconStepFwd, "Next Tick", () => _ctrl.ScrubPlaytestTick(_ctrl.PlaytestCursorIndex + 1));
        var tickTopDock = new DockPanel { Margin = new Thickness(10, 6, 10, 4) };
        var tickNav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { prevTickBtn, nextTickBtn } };
        DockPanel.SetDock(tickNav, Dock.Right);
        tickTopDock.Children.Add(tickNav);
        tickTopDock.Children.Add(_tickSummary);

        var tickPane = new Border
        {
            Background = UiEditorTheme.DockBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    tickTopDock,
                    new Border { Margin = new Thickness(10, 0), Height = 30, CornerRadius = new CornerRadius(5), ClipToBounds = true, BorderBrush = UiEditorTheme.LineStrong, BorderThickness = new Thickness(1), Child = _tickStrip },
                    new Border { Margin = new Thickness(10, 0, 10, 6), Child = _tickSlider },
                },
            },
        };

        var centerGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Grid.SetRow(_graphCanvas, 0);
        Grid.SetRow(tickPane, 1);
        centerGrid.Children.Add(_graphCanvas);
        centerGrid.Children.Add(tickPane);
        Grid.SetColumn(centerGrid, 2);
        body.Children.Add(centerGrid);

        var splitR = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitR, 3);
        body.Children.Add(splitR);

        // Right dock: Evaluated Candidate Edges & Observation Audit.
        var rightDock = new DockPanel { Background = UiEditorTheme.DockBg };
        var rightHead = UiEditorTheme.CreatePaneHeader("CANDIDATE EDGES & AUDIT");
        DockPanel.SetDock(rightHead, Dock.Top);
        rightDock.Children.Add(rightHead);
        rightDock.Children.Add(new ScrollViewer { Padding = new Thickness(10), Content = _rightCards });
        var rightBorder = new Border { BorderBrush = UiEditorTheme.Line, BorderThickness = new Thickness(1, 0, 0, 0), Child = rightDock };
        Grid.SetColumn(rightBorder, 4);
        body.Children.Add(rightBorder);

        Children.Add(body);
    }

    public void Refresh()
    {
        _syncing = true;
        try
        {
            _leftCards.Children.Clear();
            _rightCards.Children.Clear();
            _graphCanvas.Refresh();
            _tickStrip.InvalidateVisual();

            AnimVerificationReport? rep = _ctrl.ActiveReport;
            if (rep is null)
            {
                _bannerModeText.Text = $"Mode: {_ctrl.Mode}";
                _bannerRevText.Text = "No report loaded";
                _bannerStalePill.IsVisible = false;
                _tickSlider.Maximum = 0;
                _tickSlider.Value = 0;
                _tickSummary.Text = "Import a CLI verification report JSON or click 'Run Local Verify' to inspect tick-by-tick decisions.";
                _leftCards.Children.Add(UiEditorTheme.CreateCard("GET STARTED", "READY", UiEditorTheme.CyanText, new TextBlock
                {
                    Text = "Click 'Run Local Verify' in the toolbar to run AnimationBatchVerifier on the active controller, or 'Import Report…' to open a CLI batch-verify report.",
                    FontSize = 11.5,
                    Foreground = UiEditorTheme.Muted,
                    TextWrapping = TextWrapping.Wrap,
                }));
                AddRuntimeTelemetryCard();
                _rightCards.Children.Add(UiEditorTheme.CreateCard("OBSERVATION CONTEXT", $"r{_ctrl.Revision}", UiEditorTheme.Muted, new TextBlock
                {
                    Text = $"Controller: {_ctrl.DocumentId ?? "none"}\nDraft Revision: r{_ctrl.Revision}\nMode: {_ctrl.Mode}",
                    FontFamily = UiEditorTheme.MonoFont,
                    FontSize = 11,
                    Foreground = UiEditorTheme.Muted,
                }));
                return;
            }

            _bannerModeText.Text = "PlaytestObserve · Read-Only";
            _bannerRevText.Text = $"Observed r{_ctrl.ObservedRevision ?? 0} · {(rep.Ok ? "PASS" : "FAIL")}";
            _bannerStalePill.IsVisible = _ctrl.ObservedSnapshotStale;
            if (_ctrl.ObservedSnapshotStale)
                _bannerStaleText.Text = $"STALE (Observed r{_ctrl.ObservedRevision ?? 0} vs Live r{_ctrl.Revision})";

            // Left Card 1: Report Summary.
            int okChars = rep.Characters.Count(static c => c.Ok);
            var sumStack = new StackPanel { Spacing = 4 };
            sumStack.Children.Add(new TextBlock
            {
                Text = $"Characters: {okChars}/{rep.Characters.Count} OK  ·  Jump Targets: {rep.JumpTargets.Count}",
                FontSize = 11.5,
                Foreground = UiEditorTheme.Ink,
            });
            sumStack.Children.Add(new TextBlock
            {
                Text = $"Recorded Ticks: {_ctrl.PlaytestTicks.Count}  ·  Entity: {_ctrl.SelectedPlaytestEntity ?? "all"}",
                FontSize = 10.5,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.Subtle,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            _leftCards.Children.Add(UiEditorTheme.CreateCard("REPORT SUMMARY", rep.Ok ? "PASS" : "FAIL", rep.Ok ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText, sumStack));

            // Left Card 2: Verified Characters.
            var charsStack = new StackPanel { Spacing = 5 };
            foreach (AnimBatchCharacterVerification ch in _ctrl.ReportCharacters)
            {
                string eGuid = ch.EntityGuid;
                bool sel = string.Equals(_ctrl.SelectedPlaytestEntity, eGuid, StringComparison.Ordinal);
                var statusPill = UiEditorTheme.CreatePill(ch.Ok ? "OK" : "FAIL",
                    ch.Ok ? UiEditorTheme.SuccessSoft : UiEditorTheme.ErrorSoft,
                    ch.Ok ? UiEditorTheme.SuccessBorder : UiEditorTheme.ErrorBorder,
                    ch.Ok ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText, fontSize: 9.5);
                var rowDock = new DockPanel();
                DockPanel.SetDock(statusPill, Dock.Right);
                rowDock.Children.Add(statusPill);
                rowDock.Children.Add(new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock { Text = ch.CharacterId, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.Ink },
                        new TextBlock { Text = $"Final: {ch.FinalStateName} · Audit: {ch.PoseAuditStatus}", FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle },
                    },
                });
                var btn = new Button
                {
                    Content = rowDock,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(8, 6),
                    Background = sel ? UiEditorTheme.AccentSoft : UiEditorTheme.InsetBg,
                    BorderBrush = sel ? UiEditorTheme.AccentBorder : UiEditorTheme.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                };
                btn.Click += (_, _) => _ctrl.SelectPlaytestEntity(eGuid);
                charsStack.Children.Add(btn);
            }
            if (charsStack.Children.Count == 0)
                charsStack.Children.Add(new TextBlock { Text = "No character entries.", FontSize = 11, Foreground = UiEditorTheme.Dim });
            _leftCards.Children.Add(UiEditorTheme.CreateCard("VERIFIED CHARACTERS", $"{_ctrl.ReportCharacters.Count}", UiEditorTheme.CyanText, charsStack));

            // Left Card 3: Failure Jump Targets.
            var jumpsStack = new StackPanel { Spacing = 5 };
            foreach (AnimReportJumpTarget jt in _ctrl.ReportJumpTargets)
            {
                AnimReportJumpTarget captured = jt;
                bool active = ReferenceEquals(_ctrl.LastJumpTarget, jt);
                var row = new StackPanel { Spacing = 2 };
                var topLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                topLine.Children.Add(UiEditorTheme.CreatePill($"Tick {jt.Tick?.ToString(CultureInfo.InvariantCulture) ?? "-"}", UiEditorTheme.ErrorSoft, UiEditorTheme.ErrorBorder, UiEditorTheme.ErrorText, fontSize: 9.5));
                topLine.Children.Add(new TextBlock { Text = jt.TransitionId ?? jt.ObjectId, FontSize = 11, FontFamily = UiEditorTheme.MonoFont, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(topLine);
                row.Children.Add(new TextBlock { Text = jt.Reason, FontSize = 10.5, Foreground = UiEditorTheme.Muted, TextWrapping = TextWrapping.Wrap });
                var btn = new Button
                {
                    Content = row,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(8, 6),
                    Background = active ? UiEditorTheme.ErrorSoft : UiEditorTheme.InsetBg,
                    BorderBrush = active ? UiEditorTheme.ErrorBorder : UiEditorTheme.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                };
                btn.Click += (_, _) => _ctrl.JumpToReportTarget(captured);
                jumpsStack.Children.Add(btn);
            }
            if (jumpsStack.Children.Count == 0)
                jumpsStack.Children.Add(new TextBlock { Text = "Zero failure jump targets — all assertions passed.", FontSize = 11, Foreground = UiEditorTheme.SuccessText });
            _leftCards.Children.Add(UiEditorTheme.CreateCard("FAILURE JUMP TARGETS", $"{_ctrl.ReportJumpTargets.Count}",
                _ctrl.ReportJumpTargets.Count > 0 ? UiEditorTheme.ErrorText : UiEditorTheme.SuccessText, jumpsStack));
            AddRuntimeTelemetryCard();

            // Center tick timeline controls.
            _tickSlider.Maximum = Math.Max(0, _ctrl.PlaytestTicks.Count - 1);
            _tickSlider.Value = Math.Max(0, _ctrl.PlaytestCursorIndex);
            if (_ctrl.CurrentPlaytestTick is { } tick)
            {
                _tickSummary.Text = string.Create(CultureInfo.InvariantCulture,
                    $"Tick {tick.Tick} ({_ctrl.PlaytestCursorIndex + 1}/{_ctrl.PlaytestTicks.Count})  ·  State: {tick.ActiveStateName} ({tick.NormalizedTime:P0})  ·  Taken: {tick.TransitionTakenId ?? "none"}");

                // Right Card 1: Evaluated Candidate Edges.
                var edgesStack = new StackPanel { Spacing = 6 };
                foreach (AnimSimEdgeEval edge in tick.EvaluatedEdges)
                {
                    string tid = edge.TransitionId;
                    bool sel = string.Equals(_ctrl.SelectedTransitionId, tid, StringComparison.Ordinal);
                    bool isExitFail = !edge.Won && !edge.ExitTimeMet;
                    IBrush pillBg = edge.Won ? UiEditorTheme.SuccessSoft : (isExitFail ? UiEditorTheme.WarningSoft : UiEditorTheme.ErrorSoft);
                    IBrush pillBorder = edge.Won ? UiEditorTheme.SuccessBorder : (isExitFail ? UiEditorTheme.WarningBorder : UiEditorTheme.ErrorBorder);
                    IBrush pillFg = edge.Won ? UiEditorTheme.SuccessText : (isExitFail ? UiEditorTheme.WarningText : UiEditorTheme.ErrorText);

                    var headDock = new DockPanel();
                    var badge = UiEditorTheme.CreatePill(edge.Won ? "WON" : edge.Reason, pillBg, pillBorder, pillFg, fontSize: 9.5);
                    DockPanel.SetDock(badge, Dock.Right);
                    headDock.Children.Add(badge);
                    headDock.Children.Add(new TextBlock
                    {
                        Text = tid,
                        FontSize = 11.5,
                        FontFamily = UiEditorTheme.MonoFont,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = UiEditorTheme.Ink,
                        VerticalAlignment = VerticalAlignment.Center,
                    });

                    var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                    chips.Children.Add(UiEditorTheme.CreatePill($"Exit: {(edge.ExitTimeMet ? "OK" : "WAIT")}",
                        edge.ExitTimeMet ? UiEditorTheme.SuccessSoft : UiEditorTheme.WarningSoft,
                        edge.ExitTimeMet ? UiEditorTheme.SuccessBorder : UiEditorTheme.WarningBorder,
                        edge.ExitTimeMet ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText, fontSize: 9.5));
                    chips.Children.Add(UiEditorTheme.CreatePill($"Cond: {(edge.ConditionsMet ? "TRUE" : "FALSE")}",
                        edge.ConditionsMet ? UiEditorTheme.SuccessSoft : UiEditorTheme.ErrorSoft,
                        edge.ConditionsMet ? UiEditorTheme.SuccessBorder : UiEditorTheme.ErrorBorder,
                        edge.ConditionsMet ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText, fontSize: 9.5));

                    var cardContent = new StackPanel { Spacing = 5, Children = { headDock, chips } };
                    if (!string.IsNullOrWhiteSpace(edge.ActualValues))
                    {
                        cardContent.Children.Add(new TextBlock
                        {
                            Text = edge.ActualValues,
                            FontSize = 10.5,
                            FontFamily = UiEditorTheme.MonoFont,
                            Foreground = UiEditorTheme.Subtle,
                            TextWrapping = TextWrapping.Wrap,
                        });
                    }

                    var edgeBtn = new Button
                    {
                        Content = cardContent,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(9, 7),
                        Background = sel ? UiEditorTheme.AccentSoft : UiEditorTheme.InsetBg,
                        BorderBrush = sel ? UiEditorTheme.AccentBorder : UiEditorTheme.Line,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                    };
                    edgeBtn.Click += (_, _) => _ctrl.SelectTransition(tid);
                    edgesStack.Children.Add(edgeBtn);
                }
                if (edgesStack.Children.Count == 0)
                    edgesStack.Children.Add(new TextBlock { Text = "No candidate transitions evaluated on this tick.", FontSize = 11, Foreground = UiEditorTheme.Dim });

                _rightCards.Children.Add(UiEditorTheme.CreateCard("EVALUATED CANDIDATE EDGES", $"{tick.EvaluatedEdges.Count}", UiEditorTheme.CyanText, edgesStack));
            }
            else
            {
                _tickSummary.Text = "No recorded ticks available for the selected character.";
            }

            // Right Card 2: Observation & Pose Audit Details.
            AnimBatchCharacterVerification? activeChar =
                _ctrl.ReportCharacters.FirstOrDefault(c => string.Equals(c.EntityGuid, _ctrl.SelectedPlaytestEntity, StringComparison.Ordinal))
                ?? _ctrl.ReportCharacters.FirstOrDefault();
            string poseAuditStr = activeChar is not null ? activeChar.PoseAuditStatus.ToString() : "n/a";
            var auditStack = new StackPanel { Spacing = 5 };
            auditStack.Children.Add(new TextBlock
            {
                Text = string.Create(CultureInfo.InvariantCulture,
                    $"Observed Rev : r{_ctrl.ObservedRevision ?? 0}  (Live r{_ctrl.Revision})\nCharacter    : {activeChar?.CharacterId ?? _ctrl.SelectedPlaytestEntity ?? "none"}\nActive State : {_ctrl.SelectedStateId ?? "none"}\nTransition   : {_ctrl.SelectedTransitionId ?? "none"}\nPose Audit   : {poseAuditStr}\nJump Reason  : {_ctrl.LastJumpTarget?.Reason ?? "none"}"),
                FontFamily = UiEditorTheme.MonoFont,
                FontSize = 10.5,
                Foreground = UiEditorTheme.Muted,
                TextWrapping = TextWrapping.Wrap,
            });
            _rightCards.Children.Add(UiEditorTheme.CreateCard("POSE & OBSERVATION AUDIT", activeChar is not null ? poseAuditStr : "INFO", UiEditorTheme.ComponentText, auditStack));
        }
        finally
        {
            _syncing = false;
        }
    }

    private void AddRuntimeTelemetryCard()
    {
        AnimRuntimePerfSnapshot t = _ctrl.RuntimeTelemetry;
        var body = new StackPanel { Spacing = 3 };
        body.Children.Add(new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"Active Roots: {t.ActiveRoots}  ·  Pose Evals: {t.FramePoseEvaluations}"),
            FontFamily = UiEditorTheme.MonoFont,
            FontSize = 10.5,
            Foreground = UiEditorTheme.Ink,
        });
        body.Children.Add(new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"Sockets: {t.RegisteredSockets} (Attached: {t.ActiveSocketAttachments})  ·  Cache Hits: {t.FramePoseCacheHits}"),
            FontFamily = UiEditorTheme.MonoFont,
            FontSize = 10.5,
            Foreground = UiEditorTheme.Subtle,
        });
        body.Children.Add(new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"Shared Parts: {t.SharedPaletteParts}  ·  Rebuilds: {t.SocketOrderRebuilds}  ·  Allocs: {t.SteadyAllocBytes} B"),
            FontFamily = UiEditorTheme.MonoFont,
            FontSize = 10.5,
            Foreground = t.SteadyAllocBytes == 0L ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText,
        });
        _leftCards.Children.Add(UiEditorTheme.CreateCard("ANIMATION TELEMETRY", t.IsLiveRuntime ? "LIVE" : "LOCAL",
            t.IsLiveRuntime ? UiEditorTheme.SuccessText : UiEditorTheme.CyanText, body));
    }

    private sealed class TickStripSurface : Control
    {
        private static readonly Pen CursorPen = new(Brushes.White, 2.0);
        private static readonly Pen FailMarkPen = new(UiEditorTheme.Error, 2.0);
        private readonly AnimationControllerWorkspaceModel _ctrl;
        private bool _scrubbing;

        public TickStripSurface(AnimationControllerWorkspaceModel ctrl)
        {
            _ctrl = ctrl;
            ClipToBounds = true;
        }

        private void ScrubAt(double x)
        {
            int count = _ctrl.PlaytestTicks.Count;
            if (count <= 0 || Bounds.Width <= 4) return;
            int idx = Math.Clamp((int)(x / Bounds.Width * count), 0, count - 1);
            _ctrl.ScrubPlaytestTick(idx);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _scrubbing = true;
            ScrubAt(e.GetPosition(this).X);
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (!_scrubbing) return;
            ScrubAt(e.GetPosition(this).X);
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (!_scrubbing) return;
            _scrubbing = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        public override void Render(DrawingContext ctx)
        {
            double w = Bounds.Width, h = Bounds.Height;
            if (w <= 4 || h <= 4) return;

            ctx.FillRectangle(UiEditorTheme.InsetBg, new Rect(0, 0, w, h));
            IReadOnlyList<AnimVerificationPlaytestTick> ticks = _ctrl.PlaytestTicks;
            if (ticks.Count == 0) return;

            HashSet<ulong> jumpTicks = _ctrl.ReportJumpTargets.Where(static j => j.Tick.HasValue).Select(static j => j.Tick!.Value).ToHashSet();
            double cellW = w / ticks.Count;
            for (int i = 0; i < ticks.Count; ++i)
            {
                AnimVerificationPlaytestTick t = ticks[i];
                double x = i * cellW;
                IBrush segBrush = AnimEditorTheme.StateAccent(t.ActiveStateName, isBlend1D: false);
                ctx.FillRectangle(segBrush, new Rect(x, 6, Math.Max(1.0, cellW - 0.5), h - 12));

                bool hasFail = jumpTicks.Contains(t.Tick) || t.EvaluatedEdges.Any(static e => !e.Won && !e.ConditionsMet);
                if (hasFail)
                    ctx.FillRectangle(UiEditorTheme.Error, new Rect(x, 0, Math.Max(2.0, cellW), 4));
                if (!string.IsNullOrEmpty(t.TransitionTakenId))
                    ctx.FillRectangle(UiEditorTheme.Success, new Rect(x, h - 4, Math.Max(2.0, cellW), 4));
            }

            if (_ctrl.PlaytestCursorIndex >= 0 && _ctrl.PlaytestCursorIndex < ticks.Count)
            {
                double cx = (_ctrl.PlaytestCursorIndex + 0.5) * cellW;
                ctx.DrawLine(CursorPen, new Point(cx, 0), new Point(cx, h));
            }
        }
    }
}
