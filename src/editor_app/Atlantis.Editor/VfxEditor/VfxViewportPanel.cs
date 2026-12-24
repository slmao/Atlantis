using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Editor.UiEditor;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.VfxEditor;

// Interactive 3D-projected VFX Viewport with synchronized A/B Compare, Orbit/Zoom, Ground Grid, Bounds,
// Overdraw Thermal Heatmap, and Translucent Floating Studio HUD Pills (Spec 0304 R4).
internal sealed class VfxViewportPanel : Border
{
    private readonly VfxEditorWorkspaceModel _model;
    private readonly Grid _splitGrid;
    private readonly Border _paneAHost;
    private readonly Border _paneBHost;
    private readonly Canvas _canvasA = new() { Background = Brushes.Transparent, ClipToBounds = true };
    private readonly Canvas _canvasB = new() { Background = Brushes.Transparent, ClipToBounds = true };
    private readonly StackPanel _hudTlA = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _hudTrA = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _hudTlB = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _hudTrB = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly Border _compareLabelA;
    private readonly Border _compareLabelB;
    private readonly Border _orbitHintPill;
    private readonly TextBlock _camReadout = new() { FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted };
    private readonly TextBlock _deltaReadout = new() { FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = VfxEditorTheme.VioletText };

    private Point? _dragStart;
    private float _dragYawStart;
    private float _dragPitchStart;

    internal VfxViewportPanel(VfxEditorWorkspaceModel model)
    {
        _model = model;
        Background = UiEditorTheme.StageBg;
        ClipToBounds = true;

        _compareLabelA = new Border
        {
            Background = UiEditorTheme.AccentSoft,
            BorderBrush = UiEditorTheme.AccentBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 2.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 10, 0, 0),
            IsHitTestVisible = false,
            Child = new TextBlock { Text = "A · Draft", FontSize = 10.5, FontWeight = FontWeight.Bold, Foreground = UiEditorTheme.AccentLight },
        };

        _compareLabelB = new Border
        {
            Background = VfxEditorTheme.VioletSoft,
            BorderBrush = VfxEditorTheme.VioletBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 2.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 10, 0, 0),
            IsHitTestVisible = false,
            Child = new TextBlock { Text = "B · AI Proposal", FontSize = 10.5, FontWeight = FontWeight.Bold, Foreground = VfxEditorTheme.VioletText },
        };

        _orbitHintPill = VfxEditorTheme.CreateHudPill("Drag Orbit · Wheel Zoom · Space Play");
        _orbitHintPill.HorizontalAlignment = HorizontalAlignment.Left;
        _orbitHintPill.VerticalAlignment = VerticalAlignment.Bottom;
        _orbitHintPill.Margin = new Thickness(10, 0, 0, 10);

        _paneAHost = BuildPane(_canvasA, _hudTlA, _hudTrA, _compareLabelA, BuildCameraPill(), isB: false);
        _paneBHost = BuildPane(_canvasB, _hudTlB, _hudTrB, _compareLabelB, BuildDeltaPill(), isB: true);
        _paneBHost.BorderBrush = UiEditorTheme.Line;
        _paneBHost.BorderThickness = new Thickness(1, 0, 0, 0);

        _splitGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,0"),
            Background = UiEditorTheme.StageBg,
            ClipToBounds = true,
        };
        _splitGrid.Children.Add(_paneAHost);
        Grid.SetColumn(_paneBHost, 1);
        _splitGrid.Children.Add(_paneBHost);

        _splitGrid.PointerPressed += OnPointerPressed;
        _splitGrid.PointerMoved += OnPointerMoved;
        _splitGrid.PointerReleased += OnPointerReleased;
        _splitGrid.PointerWheelChanged += OnPointerWheel;
        _canvasA.SizeChanged += (_, _) => Render();
        _canvasB.SizeChanged += (_, _) => Render();

        Child = _splitGrid;
    }

    private Border BuildPane(Canvas canvas, StackPanel hudTl, StackPanel hudTr, Border centerLabel, Control bottomRight, bool isB)
    {
        var grid = new Grid { ClipToBounds = true, Background = UiEditorTheme.StageBg };
        grid.Children.Add(canvas);

        hudTl.HorizontalAlignment = HorizontalAlignment.Left;
        hudTl.VerticalAlignment = VerticalAlignment.Top;
        hudTl.Margin = new Thickness(10, 10, 0, 0);
        hudTl.IsHitTestVisible = false;
        grid.Children.Add(hudTl);

        hudTr.HorizontalAlignment = HorizontalAlignment.Right;
        hudTr.VerticalAlignment = VerticalAlignment.Top;
        hudTr.Margin = new Thickness(0, 10, 10, 0);
        hudTr.IsHitTestVisible = false;
        grid.Children.Add(hudTr);

        grid.Children.Add(centerLabel);

        if (!isB)
        {
            grid.Children.Add(_orbitHintPill);
        }

        bottomRight.HorizontalAlignment = HorizontalAlignment.Right;
        bottomRight.VerticalAlignment = VerticalAlignment.Bottom;
        bottomRight.Margin = new Thickness(0, 0, 10, 10);
        grid.Children.Add(bottomRight);

        return new Border { Child = grid, ClipToBounds = true };
    }

    private Button BuildCameraPill()
    {
        var btn = new Button
        {
            Content = _camReadout,
            Background = VfxEditorTheme.HudBg,
            BorderBrush = VfxEditorTheme.HudBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 3),
        };
        ToolTip.SetTip(btn, "Click to Reset Orbit Camera");
        btn.Click += (_, _) => _model.ResetCamera();
        return btn;
    }

    private Border BuildDeltaPill() => new()
    {
        Background = VfxEditorTheme.HudBg,
        BorderBrush = VfxEditorTheme.VioletBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(9, 3),
        IsHitTestVisible = false,
        Child = _deltaReadout,
    };

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Control c && c is Button) return;
        _dragStart = e.GetPosition(_splitGrid);
        _dragYawStart = _model.OrbitYaw;
        _dragPitchStart = _model.OrbitPitch;
        e.Pointer.Capture(_splitGrid);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStart is null) return;
        Point cur = e.GetPosition(_splitGrid);
        _model.OrbitYaw = _dragYawStart + (float)(cur.X - _dragStart.Value.X) * 0.0085f;
        _model.OrbitPitch = Math.Clamp(_dragPitchStart + (float)(cur.Y - _dragStart.Value.Y) * 0.0065f, -0.35f, 1.25f);
        Render();
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragStart is not null)
        {
            _dragStart = null;
            e.Pointer.Capture(null);
        }
    }

    private void OnPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        float factor = e.Delta.Y > 0 ? 1.08f : 0.92f;
        _model.SetOrbitZoom(_model.OrbitZoom * factor);
    }

    internal void Render()
    {
        VfxEffectDocument doc = _model.ActiveDocument;
        VfxProposalRecord? staged = _model.StagedProposal;
        bool compareMode = _model.WorkspaceMode == VfxWorkspaceMode.CompareAB;
        bool showA = true;
        bool showB = compareMode;

        _paneAHost.IsVisible = showA;
        _paneBHost.IsVisible = showB;
        _compareLabelA.IsVisible = false;
        _compareLabelB.IsVisible = false;
        _orbitHintPill.IsVisible = !compareMode;

        _splitGrid.ColumnDefinitions = compareMode
            ? new ColumnDefinitions("*,*")
            : new ColumnDefinitions("*,0");

        (VfxTickSnapshot snapA, VfxTickSnapshot? snapB) = _model.EvaluateCurrentTick();
        (VfxSimulationSummary sumA, VfxSimulationSummary? sumB) = _model.SimulateSummaries();
        (double odA, int gpuA, _, bool deskA, bool mobA) = VfxBatchVerifier.EvaluateBudget(doc, sumA);

        _camReadout.Text = $"Yaw {Math.Round(_model.OrbitYaw * 57.3f)}° · Pitch {Math.Round(_model.OrbitPitch * 57.3f)}° · {_model.OrbitZoom:0.00}×";

        _hudTlA.Children.Clear();
        _hudTrA.Children.Clear();
        if (compareMode)
        {
            _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill("A · Draft", UiEditorTheme.AccentBorder, UiEditorTheme.AccentLight));
            _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill($"Live {snapA.TotalLive}"));
            _hudTrA.Children.Add(VfxEditorTheme.CreateHudPill(
                $"Mobile {(mobA ? "PASS" : "WARN")} · {odA:0.00}×",
                mobA ? UiEditorTheme.SuccessBorder : UiEditorTheme.WarningBorder,
                mobA ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText));
        }
        else
        {
            _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill($"60 Hz Fixed · Seed {doc.Seed}", UiEditorTheme.AccentBorder, UiEditorTheme.AccentLight));
            _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill(gpuA > 0 ? $"CPU + GPU ({gpuA})" : "CPU Deterministic"));
            _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill($"Live {snapA.TotalLive} · Peak {sumA.PeakLiveParticles}"));

            _hudTrA.Children.Add(VfxEditorTheme.CreateHudPill(
                deskA ? "Desktop PASS" : "Desktop WARN",
                deskA ? UiEditorTheme.SuccessBorder : UiEditorTheme.ErrorBorder,
                deskA ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText));
            _hudTrA.Children.Add(VfxEditorTheme.CreateHudPill(
                $"Mobile {(mobA ? "PASS" : "WARN")} · {odA:0.00}×",
                mobA ? UiEditorTheme.SuccessBorder : UiEditorTheme.WarningBorder,
                mobA ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText));
        }

        if (showA)
        {
            RenderSnapshot(_canvasA, doc, snapA, filterHidden: true);
        }

        if (showB)
        {
            _hudTlB.Children.Clear();
            _hudTrB.Children.Clear();
            if (staged is not null && snapB is not null && sumB is not null)
            {
                (double odB, _, _, _, bool mobB) = VfxBatchVerifier.EvaluateBudget(staged.CandidateDocument, sumB);
                _hudTlB.Children.Add(VfxEditorTheme.CreateHudPill($"B · AI (r{staged.BaseRevision})", VfxEditorTheme.VioletBorder, VfxEditorTheme.VioletText));
                _hudTlB.Children.Add(VfxEditorTheme.CreateHudPill($"Live {snapB.TotalLive}"));
                _hudTrB.Children.Add(VfxEditorTheme.CreateHudPill(
                    $"Mobile {(mobB ? "PASS" : "WARN")} · {odB:0.00}×",
                    mobB ? UiEditorTheme.SuccessBorder : UiEditorTheme.WarningBorder,
                    mobB ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText));

                long smokeA = sumA.CumulativeParticleTicksByEmitter.GetValueOrDefault("smoke");
                long smokeB = sumB.CumulativeParticleTicksByEmitter.GetValueOrDefault("smoke");
                _deltaReadout.Text = smokeA > 0
                    ? $"Smoke Ticks {smokeA} → {smokeB} (-{(1.0 - (double)smokeB / smokeA) * 100.0:0.0}%) · Locked Δ=0"
                    : $"Peak {sumA.PeakLiveParticles} → {sumB.PeakLiveParticles} · Locked Δ=0";
                RenderSnapshot(_canvasB, staged.CandidateDocument, snapB, filterHidden: true);
            }
            else
            {
                _hudTlB.Children.Add(VfxEditorTheme.CreateHudPill("B · No Staged Proposal", UiEditorTheme.WarningBorder, UiEditorTheme.WarningText));
                _deltaReadout.Text = "Synced 3D Camera · Click AI Propose to compare";
                RenderSnapshot(_canvasB, doc, snapA, filterHidden: true);
            }
        }
    }

    private void RenderSnapshot(Canvas canvas, VfxEffectDocument doc, VfxTickSnapshot snapshot, bool filterHidden)
    {
        canvas.Children.Clear();
        double w = canvas.Bounds.Width;
        double h = canvas.Bounds.Height;
        if (w < 12 || h < 12) return;

        // Subtle radial stage backdrop.
        canvas.Children.Add(new Rectangle
        {
            Width = w,
            Height = h,
            Fill = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.75, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.75, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(_model.ShowOverdraw ? Color.Parse("#0A0D16") : (_model.ShowLighting ? Color.Parse("#161A26") : Color.Parse("#11131A")), 0),
                    new GradientStop(Color.Parse("#0B0C10"), 1),
                },
            },
        });

        double sx = w * 0.5;
        double sy = h * 0.64;
        double f = 1.38 * Math.Min(h, w * 0.82);
        double cy = Math.Cos(_model.OrbitYaw);
        double syaw = Math.Sin(_model.OrbitYaw);
        double cp = Math.Cos(_model.OrbitPitch);
        double sp = Math.Sin(_model.OrbitPitch);
        double camDist = 6.2 / _model.OrbitZoom;

        (double x, double y, double s, double dist)? Project(Vector3 p)
        {
            double a = cy * p.X - syaw * p.Z;
            double b = syaw * p.X + cy * p.Z;
            double dist = camDist + b * cp - p.Y * sp;
            if (dist < 0.25) return null;
            double s = f / dist;
            return (sx + a * s, sy - (p.Y * cp + b * sp) * s, s, dist);
        }

        // Ground perspective grid.
        if (_model.ShowGrid)
        {
            IBrush minorGrid = UiEditorTheme.Alpha(0x16, 0xFFFFFF);
            IBrush axisZ = UiEditorTheme.Alpha(0x55, 0x38BDF8);
            IBrush axisX = UiEditorTheme.Alpha(0x50, 0xF05D5E);
            for (int g = -5; g <= 5; ++g)
            {
                var a0 = Project(new Vector3(g * 0.8f, 0, -4.0f));
                var a1 = Project(new Vector3(g * 0.8f, 0, 4.0f));
                if (a0.HasValue && a1.HasValue)
                {
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(a0.Value.x, a0.Value.y),
                        EndPoint = new Point(a1.Value.x, a1.Value.y),
                        Stroke = g == 0 ? axisZ : minorGrid,
                        StrokeThickness = g == 0 ? 1.2 : 0.8,
                    });
                }
                var b0 = Project(new Vector3(-4.0f, 0, g * 0.8f));
                var b1 = Project(new Vector3(4.0f, 0, g * 0.8f));
                if (b0.HasValue && b1.HasValue)
                {
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(b0.Value.x, b0.Value.y),
                        EndPoint = new Point(b1.Value.x, b1.Value.y),
                        Stroke = g == 0 ? axisX : minorGrid,
                        StrokeThickness = g == 0 ? 1.2 : 0.8,
                    });
                }
            }
        }

        // Optional bounding volume wireframe.
        if (_model.ShowBounds)
        {
            const float b = 1.9f;
            const float bh = 3.1f;
            Vector3[] corners =
            [
                new(-b, 0, -b), new(b, 0, -b), new(b, 0, b), new(-b, 0, b),
                new(-b, bh, -b), new(b, bh, -b), new(b, bh, b), new(-b, bh, b),
            ];
            (int A, int B)[] edges = [(0, 1), (1, 2), (2, 3), (3, 0), (4, 5), (5, 6), (6, 7), (7, 4), (0, 4), (1, 5), (2, 6), (3, 7)];
            IBrush boundBrush = UiEditorTheme.Alpha(0x70, 0x38BDF8);
            var dash = new Avalonia.Collections.AvaloniaList<double> { 4, 4 };
            foreach ((int aIdx, int bIdx) in edges)
            {
                var p0 = Project(corners[aIdx]);
                var p1 = Project(corners[bIdx]);
                if (p0.HasValue && p1.HasValue)
                {
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(p0.Value.x, p0.Value.y),
                        EndPoint = new Point(p1.Value.x, p1.Value.y),
                        Stroke = boundBrush,
                        StrokeThickness = 1.0,
                        StrokeDashArray = dash,
                    });
                }
            }
        }

        // Collect visible projected particles.
        var projected = new List<(VfxSimulatedParticle P, double X, double Y, double Scale, double Dist)>();
        foreach (VfxSimulatedParticle p in snapshot.Particles)
        {
            if (filterHidden && !_model.IsEmitterVisible(p.EmitterId)) continue;
            var pr = Project(p.Position);
            if (pr.HasValue) projected.Add((p, pr.Value.x, pr.Value.y, pr.Value.s, pr.Value.dist));
        }

        foreach (var item in projected
                     .OrderBy(i => i.P.BlendMode == VfxBlendKind.Additive ? 1 : 0)
                     .ThenByDescending(i => i.Dist))
        {
            if (_model.ShowOverdraw)
            {
                double odDia = Math.Clamp(item.P.Width * item.Scale * 0.72, 6.0, 148.0);
                var heat = new RadialGradientBrush
                {
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(95, 255, 86, 48), 0.0),
                        new GradientStop(Color.FromArgb(62, 52, 199, 123), 0.52),
                        new GradientStop(Color.FromArgb(0, 30, 80, 220), 1.0),
                    },
                };
                var blob = new Ellipse { Width = odDia, Height = odDia, Fill = heat };
                Canvas.SetLeft(blob, item.X - odDia * 0.5);
                Canvas.SetTop(blob, item.Y - odDia * 0.5);
                canvas.Children.Add(blob);
                continue;
            }

            float lightMul = _model.ShowLighting ? 235.0f : 190.0f;
            byte r = (byte)Math.Clamp(item.P.Rgb.X * lightMul, 0, 255);
            byte g = (byte)Math.Clamp(item.P.Rgb.Y * lightMul, 0, 255);
            byte b = (byte)Math.Clamp(item.P.Rgb.Z * lightMul, 0, 255);
            byte a = (byte)Math.Clamp(item.P.Alpha * 235.0f, 10, 255);
            var solidBrush = new SolidColorBrush(Color.FromArgb(a, r, g, b));

            if (item.P.RenderMode == VfxRenderKind.StretchedBillboard)
            {
                Vector3 tailPos = item.P.Position - item.P.Velocity * 0.048f;
                var tailProj = Project(tailPos);
                if (tailProj.HasValue)
                {
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(tailProj.Value.x, tailProj.Value.y),
                        EndPoint = new Point(item.X, item.Y),
                        Stroke = solidBrush,
                        StrokeThickness = Math.Clamp(item.P.Height * item.Scale * 0.62, 1.6, 5.8),
                        StrokeLineCap = PenLineCap.Round,
                    });
                    continue;
                }
            }

            if (item.P.RenderMode == VfxRenderKind.Mesh)
            {
                double rad = Math.Clamp(item.P.Width * item.Scale * 0.46, 4.0, 74.0);
                if (item.P.MeshShape == VfxMeshShapeKind.Ring)
                {
                    var ring = new Ellipse
                    {
                        Width = rad * 2.4,
                        Height = rad * 0.95,
                        Stroke = solidBrush,
                        StrokeThickness = Math.Clamp(rad * 0.22, 1.5, 5.0),
                    };
                    Canvas.SetLeft(ring, item.X - rad * 1.2);
                    Canvas.SetTop(ring, item.Y - rad * 0.475);
                    canvas.Children.Add(ring);
                }
                else
                {
                    double ca = Math.Cos(item.P.Rotation);
                    double sa = Math.Sin(item.P.Rotation);
                    double rx = rad * 0.85;
                    double ry = rad * 1.25;
                    var poly = new Polygon
                    {
                        Fill = solidBrush,
                        Stroke = new SolidColorBrush(Color.FromArgb(a, 240, 248, 255)),
                        StrokeThickness = 0.9,
                        Points =
                        [
                            new Point(item.X - sa * ry, item.Y - ca * ry),
                            new Point(item.X + ca * rx, item.Y - sa * rx),
                            new Point(item.X + sa * ry, item.Y + ca * ry),
                            new Point(item.X - ca * rx, item.Y + sa * rx),
                        ],
                    };
                    canvas.Children.Add(poly);
                }
                continue;
            }

            double dia = Math.Clamp(item.P.Width * item.Scale * 0.72, 4.0, 152.0);
            IBrush puffBrush = item.P.BlendMode == VfxBlendKind.Additive
                ? new RadialGradientBrush
                {
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(a, 255, 255, 255), 0.0),
                        new GradientStop(Color.FromArgb((byte)(a * 0.82), r, g, b), 0.35),
                        new GradientStop(Color.FromArgb(0, r, g, b), 1.0),
                    },
                }
                : new RadialGradientBrush
                {
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb((byte)(a * 0.82), r, g, b), 0.0),
                        new GradientStop(Color.FromArgb((byte)(a * 0.42), r, g, b), 0.58),
                        new GradientStop(Color.FromArgb(0, r, g, b), 1.0),
                    },
                };
            var dot = new Ellipse { Width = dia, Height = dia, Fill = puffBrush };
            Canvas.SetLeft(dot, item.X - dia * 0.5);
            Canvas.SetTop(dot, item.Y - dia * 0.5);
            canvas.Children.Add(dot);
        }

        // Thermal legend pill when Overdraw mode is active.
        if (_model.ShowOverdraw)
        {
            var bar = new Border
            {
                Width = 104,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.Parse("#1D4ED8"), 0.0),
                        new GradientStop(Color.Parse("#34C77B"), 0.45),
                        new GradientStop(Color.Parse("#F0B03B"), 0.78),
                        new GradientStop(Color.Parse("#F05D5E"), 1.0),
                    },
                },
            };
            var legRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    bar,
                    new TextBlock { Text = "1×..4×", FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = VfxEditorTheme.OrangeText },
                },
            };
            var leg = new Border
            {
                Background = VfxEditorTheme.HudBg,
                BorderBrush = VfxEditorTheme.OrangeBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 4),
                Child = legRow,
            };
            Canvas.SetLeft(leg, Math.Max(10, w - 172));
            Canvas.SetTop(leg, Math.Max(10, h - 68));
            canvas.Children.Add(leg);
        }
    }
}
