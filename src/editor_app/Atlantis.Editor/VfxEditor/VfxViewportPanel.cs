using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Editor.UiEditor;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.VfxEditor;

// Interactive 3D-projected VFX Viewport with synchronized A/B Compare, Orbit/Zoom, Ground Grid, Bounds,
// Overdraw Thermal Heatmap, Translucent Floating Studio HUD Pills (Spec 0304 R4),
// and Real .png/.atex Sprite + Flipbook Sampling with Bounded Disposable Bitmap LRU (Spec 0318 R3).
internal sealed class VfxViewportPanel : Border
{
    private const int MaxAtlasCacheEntries = 32;
    private const int MaxCachedSpriteBitmaps = 128;
    private const int MaxSpriteCellDim = 64;

    private sealed class DecodedAtlasEntry
    {
        public required string StampKey { get; init; }
        public required long FileLength { get; init; }
        public required long LastWriteUtcTicks { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required byte[] Rgba { get; init; }
        public required (byte R, byte G, byte B, byte A) MidlineSample { get; init; }
        public Dictionary<(int Cols, int Rows), CellPyramid> CellGrids { get; } = new();
    }

    private sealed record CellPyramid(int CellWidth, int CellHeight, byte[][] Cells);

    private readonly record struct SpriteBitmapKey(
        string AtlasStampKey,
        int Cols,
        int Rows,
        int Frame0,
        int Frame1,
        int BlendBucket,
        int R5,
        int G5,
        int B5,
        VfxProceduralKind Shape,
        bool Additive);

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

    private readonly Dictionary<string, DecodedAtlasEntry> _atlasCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<SpriteBitmapKey> _spriteLru = new();
    private readonly Dictionary<SpriteBitmapKey, (WriteableBitmap Bitmap, LinkedListNode<SpriteBitmapKey> Node)> _spriteBitmaps = new();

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
        DetachedFromVisualTree += (_, _) => ClearSpriteCaches();

        Child = _splitGrid;
    }

    private void ClearSpriteCaches()
    {
        foreach (var entry in _spriteBitmaps.Values)
        {
            entry.Bitmap.Dispose();
        }
        _spriteBitmaps.Clear();
        _spriteLru.Clear();
        _atlasCache.Clear();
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

    private static int CountBoundTextures(VfxEffectDocument doc)
    {
        int count = 0;
        for (int i = 0; i < doc.Emitters.Count; ++i)
        {
            VfxEmitterModel em = doc.Emitters[i];
            if (!string.IsNullOrWhiteSpace(em.TextureAssetPath) || !string.IsNullOrWhiteSpace(em.TextureAssetGuid))
            {
                count++;
            }
        }
        return count;
    }

    private static int CountCollisionEmitters(VfxEffectDocument doc)
    {
        int count = 0;
        for (int i = 0; i < doc.Emitters.Count; ++i)
        {
            if (doc.Emitters[i].Enabled && doc.Emitters[i].CollisionMode != VfxCollisionKind.None) count++;
        }
        return count;
    }

    private static int CountSubEmitterLinks(VfxEffectDocument doc)
    {
        int count = 0;
        for (int i = 0; i < doc.Emitters.Count; ++i)
        {
            if (doc.Emitters[i].Enabled) count += doc.Emitters[i].SubEmitters.Count;
        }
        return count;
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
        int texA = CountBoundTextures(doc);
        int colA = CountCollisionEmitters(doc);
        int dagA = CountSubEmitterLinks(doc);

        _camReadout.Text = $"Yaw {Math.Round(_model.OrbitYaw * 57.3f)}° · Pitch {Math.Round(_model.OrbitPitch * 57.3f)}° · {_model.OrbitZoom:0.00}×";

        _hudTlA.Children.Clear();
        _hudTrA.Children.Clear();
        if (compareMode)
        {
            _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill("A · Draft", UiEditorTheme.AccentBorder, UiEditorTheme.AccentLight));
            _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill($"Live {snapA.TotalLive}"));
            if (texA > 0)
            {
                _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill($"TEX {texA}", UiEditorTheme.CyanBorder, UiEditorTheme.CyanText));
            }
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
            if (texA > 0)
            {
                _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill($"TEX {texA}", UiEditorTheme.CyanBorder, UiEditorTheme.CyanText));
            }
            if (colA > 0)
            {
                _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill($"COL {colA}", VfxEditorTheme.OrangeBorder, VfxEditorTheme.OrangeText));
            }
            if (dagA > 0)
            {
                _hudTlA.Children.Add(VfxEditorTheme.CreateHudPill($"DAG {dagA}", VfxEditorTheme.VioletBorder, VfxEditorTheme.VioletText));
            }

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
                int texB = CountBoundTextures(staged.CandidateDocument);
                _hudTlB.Children.Add(VfxEditorTheme.CreateHudPill($"B · AI (r{staged.BaseRevision})", VfxEditorTheme.VioletBorder, VfxEditorTheme.VioletText));
                _hudTlB.Children.Add(VfxEditorTheme.CreateHudPill($"Live {snapB.TotalLive}"));
                if (texB > 0)
                {
                    _hudTlB.Children.Add(VfxEditorTheme.CreateHudPill($"TEX {texB}", UiEditorTheme.CyanBorder, UiEditorTheme.CyanText));
                }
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

    private DecodedAtlasEntry? GetOrLoadAtlas(VfxEmitterModel em)
    {
        string? fullPath = _model.ResolveEmitterTextureFilePath(em);
        if (string.IsNullOrWhiteSpace(fullPath)) return null;

        try
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > 32 * 1024 * 1024) return null;
            long len = fi.Length;
            long ticks = fi.LastWriteTimeUtc.Ticks;

            if (_atlasCache.TryGetValue(fullPath, out DecodedAtlasEntry? cached) &&
                cached.FileLength == len &&
                cached.LastWriteUtcTicks == ticks)
            {
                return cached;
            }

            byte[] raw = File.ReadAllBytes(fullPath);
            if (!VfxTextureCodec.TryDecodeRgba8(raw, fullPath, out VfxTextureInfo? info, out byte[] rgba, out _, out _) ||
                info is null || info.Width <= 0 || info.Height <= 0)
            {
                return null;
            }

            if (_atlasCache.Count >= MaxAtlasCacheEntries)
            {
                _atlasCache.Clear();
            }

            var entry = new DecodedAtlasEntry
            {
                StampKey = $"{fullPath}|{len}|{ticks}",
                FileLength = len,
                LastWriteUtcTicks = ticks,
                Width = info.Width,
                Height = info.Height,
                Rgba = rgba,
                MidlineSample = ComputeMidlineProfileSample(rgba, info.Width, info.Height),
            };
            _atlasCache[fullPath] = entry;
            return entry;
        }
        catch
        {
            return null;
        }
    }

    private static (byte R, byte G, byte B, byte A) ComputeMidlineProfileSample(byte[] rgba, int width, int height)
    {
        int midY = Math.Clamp(height / 2, 0, height - 1);
        long sumR = 0, sumG = 0, sumB = 0, sumA = 0;
        long weight = 0;
        int rowOff = midY * width * 4;
        for (int x = 0; x < width; ++x)
        {
            int idx = rowOff + x * 4;
            byte a = rgba[idx + 3];
            sumA += a;
            if (a > 0)
            {
                sumR += rgba[idx + 0] * a;
                sumG += rgba[idx + 1] * a;
                sumB += rgba[idx + 2] * a;
                weight += a;
            }
        }
        byte avgA = (byte)Math.Clamp(sumA / Math.Max(1, width), 32, 255);
        if (weight <= 0) return (255, 255, 255, avgA);
        return (
            (byte)Math.Clamp(sumR / weight, 0, 255),
            (byte)Math.Clamp(sumG / weight, 0, 255),
            (byte)Math.Clamp(sumB / weight, 0, 255),
            avgA);
    }

    private static CellPyramid GetOrBuildCells(DecodedAtlasEntry atlas, int cols, int rows)
    {
        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);
        if (atlas.CellGrids.TryGetValue((cols, rows), out CellPyramid? existing))
        {
            return existing;
        }

        int srcCellW = Math.Max(1, atlas.Width / cols);
        int srcCellH = Math.Max(1, atlas.Height / rows);
        int dstW = srcCellW;
        int dstH = srcCellH;
        if (dstW > MaxSpriteCellDim || dstH > MaxSpriteCellDim)
        {
            float scale = MathF.Min(MaxSpriteCellDim / (float)dstW, MaxSpriteCellDim / (float)dstH);
            dstW = Math.Max(1, (int)MathF.Round(dstW * scale));
            dstH = Math.Max(1, (int)MathF.Round(dstH * scale));
        }

        int totalFrames = cols * rows;
        var cells = new byte[totalFrames][];
        for (int f = 0; f < totalFrames; ++f)
        {
            int col = f % cols;
            int row = f / cols;
            float u0 = col / (float)cols;
            float v0 = row / (float)rows;
            float uSpan = 1.0f / cols;
            float vSpan = 1.0f / rows;

            byte[] dst = new byte[dstW * dstH * 4];
            for (int y = 0; y < dstH; ++y)
            {
                float fy = (v0 + ((y + 0.5f) / dstH) * vSpan) * atlas.Height - 0.5f;
                int y0 = Math.Clamp((int)MathF.Floor(fy), 0, atlas.Height - 1);
                int y1 = Math.Clamp(y0 + 1, 0, atlas.Height - 1);
                float wy = Math.Clamp(fy - y0, 0.0f, 1.0f);

                for (int x = 0; x < dstW; ++x)
                {
                    float fx = (u0 + ((x + 0.5f) / dstW) * uSpan) * atlas.Width - 0.5f;
                    int x0 = Math.Clamp((int)MathF.Floor(fx), 0, atlas.Width - 1);
                    int x1 = Math.Clamp(x0 + 1, 0, atlas.Width - 1);
                    float wx = Math.Clamp(fx - x0, 0.0f, 1.0f);

                    int i00 = (y0 * atlas.Width + x0) * 4;
                    int i10 = (y0 * atlas.Width + x1) * 4;
                    int i01 = (y1 * atlas.Width + x0) * 4;
                    int i11 = (y1 * atlas.Width + x1) * 4;

                    int o = (y * dstW + x) * 4;
                    for (int c = 0; c < 4; ++c)
                    {
                        float top = atlas.Rgba[i00 + c] + (atlas.Rgba[i10 + c] - atlas.Rgba[i00 + c]) * wx;
                        float bot = atlas.Rgba[i01 + c] + (atlas.Rgba[i11 + c] - atlas.Rgba[i01 + c]) * wx;
                        dst[o + c] = (byte)Math.Clamp(MathF.Round(top + (bot - top) * wy), 0.0f, 255.0f);
                    }
                }
            }
            cells[f] = dst;
        }

        var pyramid = new CellPyramid(dstW, dstH, cells);
        atlas.CellGrids[(cols, rows)] = pyramid;
        return pyramid;
    }

    private static float EvaluateProceduralMask(VfxProceduralKind shape, float u, float v)
    {
        if (shape == VfxProceduralKind.Texture) return 1.0f;
        float nx = (u - 0.5f) * 2.0f;
        float ny = (v - 0.5f) * 2.0f;
        return shape switch
        {
            VfxProceduralKind.SparkStreak => MathF.Pow(Math.Clamp(1.0f - MathF.Sqrt(nx * nx * 0.56f + ny * ny * 4.84f), 0.0f, 1.0f), 1.35f),
            VfxProceduralKind.SoftSmokePuff => MathF.Pow(Math.Clamp(1.0f - MathF.Sqrt(nx * nx + ny * ny), 0.0f, 1.0f), 1.15f),
            _ => MathF.Pow(Math.Clamp(1.0f - MathF.Sqrt(nx * nx + ny * ny), 0.0f, 1.0f), 1.6f),
        };
    }

    private WriteableBitmap GetOrCreateSpriteBitmap(
        DecodedAtlasEntry atlas,
        VfxEmitterModel em,
        int frame0,
        int frame1,
        float blendFactor,
        byte r,
        byte g,
        byte b,
        bool additive)
    {
        int cols = Math.Max(1, (int)em.FlipbookCols);
        int rows = Math.Max(1, (int)em.FlipbookRows);
        int totalFrames = cols * rows;
        int f0 = Math.Clamp(frame0, 0, totalFrames - 1);
        int f1 = Math.Clamp(frame1, 0, totalFrames - 1);
        int blendBucket = f0 == f1 ? 0 : (int)MathF.Round(Math.Clamp(blendFactor, 0.0f, 1.0f) * 15.0f);
        if (blendBucket == 0) f1 = f0;

        int r5 = r >> 3;
        int g5 = g >> 3;
        int b5 = b >> 3;
        var key = new SpriteBitmapKey(atlas.StampKey, cols, rows, f0, f1, blendBucket, r5, g5, b5, em.ProceduralShape, additive);

        if (_spriteBitmaps.TryGetValue(key, out var hit))
        {
            _spriteLru.Remove(hit.Node);
            _spriteLru.AddFirst(hit.Node);
            return hit.Bitmap;
        }

        if (_spriteBitmaps.Count >= MaxCachedSpriteBitmaps && _spriteLru.Last is not null)
        {
            SpriteBitmapKey evictKey = _spriteLru.Last.Value;
            _spriteLru.RemoveLast();
            if (_spriteBitmaps.Remove(evictKey, out var evicted))
            {
                evicted.Bitmap.Dispose();
            }
        }

        CellPyramid pyramid = GetOrBuildCells(atlas, cols, rows);
        int w = pyramid.CellWidth;
        int h = pyramid.CellHeight;
        byte[] c0 = pyramid.Cells[f0];
        byte[] c1 = pyramid.Cells[f1];
        float blend = blendBucket / 15.0f;
        float invBlend = 1.0f - blend;
        float tr = ((r5 * 255 + 15) / 31) / 255.0f;
        float tg = ((g5 * 255 + 15) / 31) / 255.0f;
        float tb = ((b5 * 255 + 15) / 31) / 255.0f;
        bool useMask = em.ProceduralShape != VfxProceduralKind.Texture;

        byte[] rgbaOut = new byte[w * h * 4];
        for (int py = 0; py < h; ++py)
        {
            float v = (py + 0.5f) / h;
            for (int px = 0; px < w; ++px)
            {
                int idx = (py * w + px) * 4;
                float sr, sg, sb, sa;
                if (blendBucket > 0)
                {
                    sr = c0[idx + 0] * invBlend + c1[idx + 0] * blend;
                    sg = c0[idx + 1] * invBlend + c1[idx + 1] * blend;
                    sb = c0[idx + 2] * invBlend + c1[idx + 2] * blend;
                    sa = c0[idx + 3] * invBlend + c1[idx + 3] * blend;
                }
                else
                {
                    sr = c0[idx + 0];
                    sg = c0[idx + 1];
                    sb = c0[idx + 2];
                    sa = c0[idx + 3];
                }

                float mask = useMask ? EvaluateProceduralMask(em.ProceduralShape, (px + 0.5f) / w, v) : 1.0f;
                float outR = sr * tr;
                float outG = sg * tg;
                float outB = sb * tb;
                if (additive)
                {
                    float lum = (sr + sg + sb) * (1.0f / 765.0f);
                    float boost = 1.0f + lum * 0.35f;
                    outR = MathF.Min(255.0f, outR * boost);
                    outG = MathF.Min(255.0f, outG * boost);
                    outB = MathF.Min(255.0f, outB * boost);
                }

                rgbaOut[idx + 0] = (byte)Math.Clamp(outR, 0.0f, 255.0f);
                rgbaOut[idx + 1] = (byte)Math.Clamp(outG, 0.0f, 255.0f);
                rgbaOut[idx + 2] = (byte)Math.Clamp(outB, 0.0f, 255.0f);
                rgbaOut[idx + 3] = (byte)Math.Clamp(sa * mask, 0.0f, 255.0f);
            }
        }

        var bmp = new WriteableBitmap(
            new PixelSize(w, h),
            new Avalonia.Vector(96, 96),
            PixelFormat.Rgba8888,
            AlphaFormat.Unpremul);
        using (ILockedFramebuffer fb = bmp.Lock())
        {
            int srcStride = w * 4;
            if (fb.RowBytes == srcStride)
            {
                Marshal.Copy(rgbaOut, 0, fb.Address, rgbaOut.Length);
            }
            else
            {
                for (int row = 0; row < h; ++row)
                {
                    Marshal.Copy(rgbaOut, row * srcStride, fb.Address + row * fb.RowBytes, srcStride);
                }
            }
        }

        LinkedListNode<SpriteBitmapKey> node = _spriteLru.AddFirst(key);
        _spriteBitmaps[key] = (bmp, node);
        return bmp;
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

        // Spec 0324 R3: Analytic collision planes & selected emitter emit-shape wireframe gizmo (hidden in Overdraw mode).
        if (_model.ShowGizmos && !_model.ShowOverdraw)
        {
            RenderCollisionPlanes(canvas, doc, filterHidden, Project);
            RenderSelectedEmitShapeGizmo(canvas, doc, filterHidden, Project);
        }

        // Resolve per-emitter decoded texture atlases once per frame.
        var emitterAtlases = new DecodedAtlasEntry?[doc.Emitters.Count];
        if (!_model.ShowOverdraw)
        {
            for (int i = 0; i < doc.Emitters.Count; ++i)
            {
                emitterAtlases[i] = GetOrLoadAtlas(doc.Emitters[i]);
            }
        }

        // Collect visible projected particles & group Ribbon trail points per emitter.
        var projected = new List<(VfxSimulatedParticle P, double X, double Y, double Scale, double Dist)>();
        Dictionary<int, List<(VfxSimulatedParticle P, double X, double Y, double Scale, double Dist)>>? ribbonsByEmitter = null;
        foreach (VfxSimulatedParticle p in snapshot.Particles)
        {
            if (filterHidden && !_model.IsEmitterVisible(p.EmitterId)) continue;
            var pr = Project(p.Position);
            if (!pr.HasValue) continue;
            if (p.RenderMode == VfxRenderKind.Ribbon && !_model.ShowOverdraw)
            {
                ribbonsByEmitter ??= new Dictionary<int, List<(VfxSimulatedParticle, double, double, double, double)>>();
                if (!ribbonsByEmitter.TryGetValue(p.EmitterIndex, out var list))
                {
                    list = [];
                    ribbonsByEmitter[p.EmitterIndex] = list;
                }
                list.Add((p, pr.Value.x, pr.Value.y, pr.Value.s, pr.Value.dist));
            }
            else
            {
                projected.Add((p, pr.Value.x, pr.Value.y, pr.Value.s, pr.Value.dist));
            }
        }

        float lightMul = _model.ShowLighting ? 235.0f : 190.0f;

        // Render connected Ribbon trails first (tinted by bound ribbon texture midline profile when textured).
        if (ribbonsByEmitter is not null)
        {
            foreach (var kv in ribbonsByEmitter)
            {
                int emIdx = kv.Key;
                List<(VfxSimulatedParticle P, double X, double Y, double Scale, double Dist)> pts = kv.Value;
                if (pts.Count < 2) continue;
                pts.Sort(static (a, b) => a.P.BirthSeq.CompareTo(b.P.BirthSeq));
                DecodedAtlasEntry? atlas = emIdx >= 0 && emIdx < emitterAtlases.Length ? emitterAtlases[emIdx] : null;
                (byte tr, byte tg, byte tb, byte ta) = atlas?.MidlineSample ?? ((byte)255, (byte)255, (byte)255, (byte)255);

                for (int i = 1; i < pts.Count; ++i)
                {
                    var prev = pts[i - 1];
                    var curr = pts[i];
                    byte r = (byte)Math.Clamp((curr.P.Rgb.X * lightMul) * (tr / 255.0f), 0, 255);
                    byte g = (byte)Math.Clamp((curr.P.Rgb.Y * lightMul) * (tg / 255.0f), 0, 255);
                    byte b = (byte)Math.Clamp((curr.P.Rgb.Z * lightMul) * (tb / 255.0f), 0, 255);
                    byte a = (byte)Math.Clamp(curr.P.Alpha * 235.0f * (ta / 255.0f), 16, 255);
                    double thickness = Math.Clamp(curr.P.Width * curr.Scale * 0.55, 2.0, 28.0);
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(prev.X, prev.Y),
                        EndPoint = new Point(curr.X, curr.Y),
                        Stroke = new SolidColorBrush(Color.FromArgb(a, r, g, b)),
                        StrokeThickness = thickness,
                        StrokeLineCap = PenLineCap.Round,
                    });
                }
            }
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

            byte r = (byte)Math.Clamp(item.P.Rgb.X * lightMul, 0, 255);
            byte g = (byte)Math.Clamp(item.P.Rgb.Y * lightMul, 0, 255);
            byte b = (byte)Math.Clamp(item.P.Rgb.Z * lightMul, 0, 255);
            byte a = (byte)Math.Clamp(item.P.Alpha * 235.0f, 10, 255);
            var solidBrush = new SolidColorBrush(Color.FromArgb(a, r, g, b));

            VfxEmitterModel? em = item.P.EmitterIndex >= 0 && item.P.EmitterIndex < doc.Emitters.Count
                ? doc.Emitters[item.P.EmitterIndex]
                : null;
            DecodedAtlasEntry? atlas = item.P.EmitterIndex >= 0 && item.P.EmitterIndex < emitterAtlases.Length
                ? emitterAtlases[item.P.EmitterIndex]
                : null;

            if (item.P.RenderMode == VfxRenderKind.StretchedBillboard)
            {
                Vector3 tailPos = item.P.Position - item.P.Velocity * 0.048f;
                var tailProj = Project(tailPos);
                if (tailProj.HasValue)
                {
                    if (em is not null && atlas is not null)
                    {
                        double dx = item.X - tailProj.Value.x;
                        double dy = item.Y - tailProj.Value.y;
                        double len = Math.Clamp(Math.Sqrt(dx * dx + dy * dy), 6.0, 180.0);
                        double thick = Math.Clamp(item.P.Height * item.Scale * 0.72, 4.0, 128.0);
                        double angleDeg = Math.Atan2(dy, dx) * (180.0 / Math.PI);
                        (int f0, int f1, float blend) = VfxCpuSimulator.EvaluateFlipbookFrame(em, item.P.NormalizedAge, item.P.AgeSeconds);
                        WriteableBitmap bmp = GetOrCreateSpriteBitmap(atlas, em, f0, f1, blend, r, g, b, item.P.BlendMode == VfxBlendKind.Additive);
                        var sprite = new Image
                        {
                            Source = bmp,
                            Width = len,
                            Height = thick,
                            Stretch = Stretch.Fill,
                            Opacity = a / 255.0,
                            RenderTransformOrigin = RelativePoint.Center,
                            RenderTransform = new RotateTransform(angleDeg),
                            IsHitTestVisible = false,
                        };
                        RenderOptions.SetBitmapInterpolationMode(
                            sprite,
                            em.TextureNearestFilter ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
                        double midX = (tailProj.Value.x + item.X) * 0.5;
                        double midY = (tailProj.Value.y + item.Y) * 0.5;
                        Canvas.SetLeft(sprite, midX - len * 0.5);
                        Canvas.SetTop(sprite, midY - thick * 0.5);
                        canvas.Children.Add(sprite);
                        continue;
                    }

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
            if (em is not null && atlas is not null)
            {
                (int f0, int f1, float blend) = VfxCpuSimulator.EvaluateFlipbookFrame(em, item.P.NormalizedAge, item.P.AgeSeconds);
                WriteableBitmap bmp = GetOrCreateSpriteBitmap(atlas, em, f0, f1, blend, r, g, b, item.P.BlendMode == VfxBlendKind.Additive);
                var sprite = new Image
                {
                    Source = bmp,
                    Width = dia,
                    Height = dia,
                    Stretch = Stretch.Uniform,
                    Opacity = a / 255.0,
                    IsHitTestVisible = false,
                };
                if (MathF.Abs(item.P.Rotation) > 1e-3f)
                {
                    sprite.RenderTransformOrigin = RelativePoint.Center;
                    sprite.RenderTransform = new RotateTransform(-item.P.Rotation * (180.0 / Math.PI));
                }
                RenderOptions.SetBitmapInterpolationMode(
                    sprite,
                    em.TextureNearestFilter ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
                Canvas.SetLeft(sprite, item.X - dia * 0.5);
                Canvas.SetTop(sprite, item.Y - dia * 0.5);
                canvas.Children.Add(sprite);
                continue;
            }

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

        // Spec 0324 R3: Fading 3D collision impact rings and sub-emitter DAG links + trigger pulses.
        if (!_model.ShowOverdraw)
        {
            if (_model.ShowGizmos)
            {
                RenderCollisionImpactMarkers(canvas, snapshot, filterHidden, Project);
            }
            if (_model.ShowSubEmitters)
            {
                RenderSubEmitterDagAndPulses(canvas, doc, snapshot, filterHidden, Project);
            }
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

    private void RenderCollisionPlanes(
        Canvas canvas,
        VfxEffectDocument doc,
        bool filterHidden,
        Func<Vector3, (double x, double y, double s, double dist)?> project)
    {
        var dash = new Avalonia.Collections.AvaloniaList<double> { 5, 4 };
        var drawnPlanes = new HashSet<(int YMm, VfxCollisionKind Mode, bool Selected)>();
        foreach (VfxEmitterModel em in doc.Emitters)
        {
            if (!em.Enabled || em.CollisionMode == VfxCollisionKind.None) continue;
            if (filterHidden && !_model.IsEmitterVisible(em.Id)) continue;

            bool isSelected = string.Equals(em.Id, _model.SelectedEmitterId, StringComparison.Ordinal);
            int yKey = (int)MathF.Round(em.CollisionPlaneY * 1000.0f);
            if (!drawnPlanes.Add((yKey, em.CollisionMode, isSelected))) continue;

            float y = em.CollisionPlaneY;
            const float half = 2.8f;
            var c0 = project(new Vector3(-half, y, -half));
            var c1 = project(new Vector3(half, y, -half));
            var c2 = project(new Vector3(half, y, half));
            var c3 = project(new Vector3(-half, y, half));
            if (!c0.HasValue || !c1.HasValue || !c2.HasValue || !c3.HasValue) continue;

            bool isKill = em.CollisionMode == VfxCollisionKind.Kill;
            uint rgbHex = isKill ? 0xF05D5Eu : 0xF59E0Bu;
            byte fillAlpha = isSelected ? (byte)0x26 : (byte)0x16;
            byte lineAlpha = isSelected ? (byte)0xB8 : (byte)0x68;
            IBrush fillBrush = UiEditorTheme.Alpha(fillAlpha, rgbHex);
            IBrush edgeBrush = UiEditorTheme.Alpha(lineAlpha, rgbHex);
            IBrush gridBrush = UiEditorTheme.Alpha((byte)(lineAlpha / 2), rgbHex);

            canvas.Children.Add(new Polygon
            {
                Points =
                [
                    new Point(c0.Value.x, c0.Value.y),
                    new Point(c1.Value.x, c1.Value.y),
                    new Point(c2.Value.x, c2.Value.y),
                    new Point(c3.Value.x, c3.Value.y),
                ],
                Fill = fillBrush,
                Stroke = edgeBrush,
                StrokeThickness = isSelected ? 1.4 : 1.0,
                StrokeDashArray = dash,
                IsHitTestVisible = false,
            });

            for (int g = -2; g <= 2; ++g)
            {
                if (g == -2 || g == 2) continue;
                float off = g * (half * 0.5f);
                var p0 = project(new Vector3(off, y, -half));
                var p1 = project(new Vector3(off, y, half));
                if (p0.HasValue && p1.HasValue)
                {
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(p0.Value.x, p0.Value.y),
                        EndPoint = new Point(p1.Value.x, p1.Value.y),
                        Stroke = gridBrush,
                        StrokeThickness = 0.85,
                        StrokeDashArray = dash,
                        IsHitTestVisible = false,
                    });
                }
                var q0 = project(new Vector3(-half, y, off));
                var q1 = project(new Vector3(half, y, off));
                if (q0.HasValue && q1.HasValue)
                {
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(q0.Value.x, q0.Value.y),
                        EndPoint = new Point(q1.Value.x, q1.Value.y),
                        Stroke = gridBrush,
                        StrokeThickness = 0.85,
                        StrokeDashArray = dash,
                        IsHitTestVisible = false,
                    });
                }
            }

            var tag = new Border
            {
                Background = VfxEditorTheme.HudBg,
                BorderBrush = edgeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1.5),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = $"{em.CollisionMode} Y={y:0.00}",
                    FontSize = 9.5,
                    FontFamily = UiEditorTheme.MonoFont,
                    Foreground = isKill ? UiEditorTheme.ErrorText : VfxEditorTheme.OrangeText,
                },
            };
            Canvas.SetLeft(tag, c2.Value.x - 58);
            Canvas.SetTop(tag, c2.Value.y - 10);
            canvas.Children.Add(tag);
        }
    }

    private void RenderSelectedEmitShapeGizmo(
        Canvas canvas,
        VfxEffectDocument doc,
        bool filterHidden,
        Func<Vector3, (double x, double y, double s, double dist)?> project)
    {
        VfxEmitterModel? sel = doc.FindEmitter(_model.SelectedEmitterId);
        if (sel is null || !sel.Enabled) return;
        if (filterHidden && !_model.IsEmitterVisible(sel.Id)) return;

        var origin = new Vector3(sel.LocalOffset[0], sel.LocalOffset[1], sel.LocalOffset[2]);
        IBrush wireBrush = UiEditorTheme.Alpha(0xA8, 0x38BDF8);
        IBrush subtleBrush = UiEditorTheme.Alpha(0x66, 0x38BDF8);

        void DrawRing(Vector3 center, Vector3 axisU, Vector3 axisV, float radius, IBrush stroke, double thickness = 1.2)
        {
            const int segs = 20;
            var pts = new Points();
            for (int i = 0; i <= segs; ++i)
            {
                float ang = (i / (float)segs) * MathF.Tau;
                Vector3 p = center + (axisU * MathF.Cos(ang) + axisV * MathF.Sin(ang)) * radius;
                var pr = project(p);
                if (!pr.HasValue) return;
                pts.Add(new Point(pr.Value.x, pr.Value.y));
            }
            canvas.Children.Add(new Polyline
            {
                Points = pts,
                Stroke = stroke,
                StrokeThickness = thickness,
                IsHitTestVisible = false,
            });
        }

        // Origin triad crosshair.
        const float axisLen = 0.24f;
        var po = project(origin);
        if (po.HasValue)
        {
            void DrawAxis(Vector3 dir, IBrush brush)
            {
                var p1 = project(origin + dir * axisLen);
                if (!p1.HasValue) return;
                canvas.Children.Add(new Line
                {
                    StartPoint = new Point(po.Value.x, po.Value.y),
                    EndPoint = new Point(p1.Value.x, p1.Value.y),
                    Stroke = brush,
                    StrokeThickness = 1.4,
                    IsHitTestVisible = false,
                });
            }
            DrawAxis(Vector3.UnitX, UiEditorTheme.Alpha(0xB0, 0xF05D5E));
            DrawAxis(Vector3.UnitY, UiEditorTheme.Alpha(0xB0, 0x34C77B));
            DrawAxis(Vector3.UnitZ, UiEditorTheme.Alpha(0xB0, 0x38BDF8));
        }

        if (sel.EmitShape == VfxShapeKind.Sphere)
        {
            float r = MathF.Max(0.16f, sel.ShapeRadius);
            DrawRing(origin, Vector3.UnitX, Vector3.UnitZ, r, wireBrush, 1.3);
            DrawRing(origin, Vector3.UnitX, Vector3.UnitY, r, subtleBrush, 1.0);
            DrawRing(origin, Vector3.UnitZ, Vector3.UnitY, r, subtleBrush, 1.0);
        }
        else if (sel.EmitShape == VfxShapeKind.Cone)
        {
            float baseR = MathF.Max(0.08f, sel.ShapeRadius);
            const float coneH = 0.85f;
            float angle = Math.Clamp(sel.ConeAngleRadians, 0.05f, 1.32f);
            float topR = baseR + coneH * MathF.Tan(angle);
            Vector3 topCenter = origin + Vector3.UnitY * coneH;
            DrawRing(origin, Vector3.UnitX, Vector3.UnitZ, baseR, wireBrush, 1.3);
            DrawRing(topCenter, Vector3.UnitX, Vector3.UnitZ, topR, subtleBrush, 1.1);
            Vector3[] cardinals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ];
            foreach (Vector3 d in cardinals)
            {
                var p0 = project(origin + d * baseR);
                var p1 = project(topCenter + d * topR);
                if (p0.HasValue && p1.HasValue)
                {
                    canvas.Children.Add(new Line
                    {
                        StartPoint = new Point(p0.Value.x, p0.Value.y),
                        EndPoint = new Point(p1.Value.x, p1.Value.y),
                        Stroke = subtleBrush,
                        StrokeThickness = 1.0,
                        IsHitTestVisible = false,
                    });
                }
            }
        }
    }

    private void RenderCollisionImpactMarkers(
        Canvas canvas,
        VfxTickSnapshot snapshot,
        bool filterHidden,
        Func<Vector3, (double x, double y, double s, double dist)?> project)
    {
        if (snapshot.CollisionMarkers is null || snapshot.CollisionMarkers.Count == 0) return;
        foreach (VfxCollisionEventMarker m in snapshot.CollisionMarkers)
        {
            if (filterHidden && !_model.IsEmitterVisible(m.EmitterId)) continue;
            var pr = project(m.Position);
            if (!pr.HasValue) continue;

            uint age = snapshot.Tick >= m.Tick ? snapshot.Tick - m.Tick : 0u;
            float fade = Math.Clamp(1.0f - age * 0.18f, 0.18f, 1.0f);
            byte a = (byte)Math.Clamp(fade * 230.0f, 36.0f, 235.0f);
            double rad = Math.Clamp((5.5 + age * 2.4) * (pr.Value.s / 130.0), 4.5, 22.0);
            bool isKill = m.Mode == VfxCollisionKind.Kill;
            var stroke = new SolidColorBrush(isKill ? Color.FromArgb(a, 240, 93, 94) : Color.FromArgb(a, 251, 191, 36));

            var ring = new Ellipse
            {
                Width = rad * 2.2,
                Height = rad * 1.0,
                Stroke = stroke,
                StrokeThickness = 1.5,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(ring, pr.Value.x - rad * 1.1);
            Canvas.SetTop(ring, pr.Value.y - rad * 0.5);
            canvas.Children.Add(ring);

            if (isKill)
            {
                double xr = Math.Clamp(rad * 0.55, 3.0, 9.0);
                canvas.Children.Add(new Line
                {
                    StartPoint = new Point(pr.Value.x - xr, pr.Value.y - xr),
                    EndPoint = new Point(pr.Value.x + xr, pr.Value.y + xr),
                    Stroke = stroke,
                    StrokeThickness = 1.4,
                    IsHitTestVisible = false,
                });
                canvas.Children.Add(new Line
                {
                    StartPoint = new Point(pr.Value.x + xr, pr.Value.y - xr),
                    EndPoint = new Point(pr.Value.x - xr, pr.Value.y + xr),
                    Stroke = stroke,
                    StrokeThickness = 1.4,
                    IsHitTestVisible = false,
                });
            }
            else
            {
                double tickH = Math.Clamp(6.0 + m.ImpactSpeed * 1.2, 6.0, 18.0);
                canvas.Children.Add(new Line
                {
                    StartPoint = new Point(pr.Value.x, pr.Value.y),
                    EndPoint = new Point(pr.Value.x, pr.Value.y - tickH),
                    Stroke = stroke,
                    StrokeThickness = 1.4,
                    IsHitTestVisible = false,
                });
            }
        }
    }

    private void RenderSubEmitterDagAndPulses(
        Canvas canvas,
        VfxEffectDocument doc,
        VfxTickSnapshot snapshot,
        bool filterHidden,
        Func<Vector3, (double x, double y, double s, double dist)?> project)
    {
        static Color TriggerColor(VfxSubEmitterTriggerKind trig) => trig switch
        {
            VfxSubEmitterTriggerKind.OnBirth => Color.FromRgb(56, 189, 248),
            VfxSubEmitterTriggerKind.OnCollision => Color.FromRgb(251, 146, 60),
            _ => Color.FromRgb(192, 132, 252),
        };

        // Compute per-emitter anchor (live centroid when particles exist, otherwise LocalOffset).
        var anchors = new Vector3[doc.Emitters.Count];
        var counts = new int[doc.Emitters.Count];
        for (int i = 0; i < doc.Emitters.Count; ++i)
        {
            VfxEmitterModel em = doc.Emitters[i];
            anchors[i] = new Vector3(em.LocalOffset[0], em.LocalOffset[1], em.LocalOffset[2]);
        }
        foreach (VfxSimulatedParticle p in snapshot.Particles)
        {
            if (p.EmitterIndex >= 0 && p.EmitterIndex < doc.Emitters.Count)
            {
                if (counts[p.EmitterIndex] == 0) anchors[p.EmitterIndex] = p.Position;
                else anchors[p.EmitterIndex] += p.Position;
                counts[p.EmitterIndex]++;
            }
        }
        for (int i = 0; i < doc.Emitters.Count; ++i)
        {
            if (counts[i] > 1) anchors[i] /= counts[i];
        }

        var dash = new Avalonia.Collections.AvaloniaList<double> { 5, 3 };
        for (int srcIdx = 0; srcIdx < doc.Emitters.Count; ++srcIdx)
        {
            VfxEmitterModel src = doc.Emitters[srcIdx];
            if (!src.Enabled || src.SubEmitters.Count == 0) continue;
            if (filterHidden && !_model.IsEmitterVisible(src.Id)) continue;

            for (int rIdx = 0; rIdx < src.SubEmitters.Count; ++rIdx)
            {
                VfxSubEmitterRuleModel rule = src.SubEmitters[rIdx];
                int tgtIdx = VfxBinaryCompiler.ResolveSubEmitterTargetIndex(doc, rule);
                if (tgtIdx < 0 || tgtIdx >= doc.Emitters.Count) continue;
                VfxEmitterModel tgt = doc.Emitters[tgtIdx];
                if (!tgt.Enabled || (filterHidden && !_model.IsEmitterVisible(tgt.Id))) continue;

                Vector3 pStart = anchors[srcIdx];
                Vector3 pEnd = anchors[tgtIdx];
                float dist = Vector3.Distance(pStart, pEnd);
                Vector3 ctrl = dist < 0.25f
                    ? pStart + new Vector3(0.45f * (rIdx % 2 == 0 ? 1.0f : -1.0f), 0.72f + rIdx * 0.22f, 0.2f)
                    : (pStart + pEnd) * 0.5f + new Vector3(0.0f, MathF.Max(0.45f, dist * 0.35f), 0.0f);
                if (dist < 0.25f)
                {
                    pEnd = pStart + new Vector3(0.28f * (rIdx % 2 == 0 ? 1.0f : -1.0f), 0.12f, 0.0f);
                }

                Color baseCol = TriggerColor(rule.Trigger);
                var stroke = new SolidColorBrush(Color.FromArgb(205, baseCol.R, baseCol.G, baseCol.B));
                var pts = new Points();
                Point? midPt = null;
                Point? prevLast = null;
                Point? lastPt = null;
                const int steps = 10;
                for (int s = 0; s <= steps; ++s)
                {
                    float t = s / (float)steps;
                    float omt = 1.0f - t;
                    Vector3 wp = omt * omt * pStart + 2.0f * omt * t * ctrl + t * t * pEnd;
                    var pr = project(wp);
                    if (!pr.HasValue) continue;
                    var pt2 = new Point(pr.Value.x, pr.Value.y);
                    pts.Add(pt2);
                    if (s == steps / 2) midPt = pt2;
                    prevLast = lastPt;
                    lastPt = pt2;
                }
                if (pts.Count < 2) continue;

                canvas.Children.Add(new Polyline
                {
                    Points = pts,
                    Stroke = stroke,
                    StrokeThickness = 1.6,
                    StrokeDashArray = dash,
                    IsHitTestVisible = false,
                });

                // Arrowhead at end of DAG arc.
                if (prevLast.HasValue && lastPt.HasValue)
                {
                    double dx = lastPt.Value.X - prevLast.Value.X;
                    double dy = lastPt.Value.Y - prevLast.Value.Y;
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    if (len > 1e-3)
                    {
                        double ux = dx / len;
                        double uy = dy / len;
                        const double head = 7.5;
                        var a1 = new Point(lastPt.Value.X - ux * head - uy * 4.0, lastPt.Value.Y - uy * head + ux * 4.0);
                        var a2 = new Point(lastPt.Value.X - ux * head + uy * 4.0, lastPt.Value.Y - uy * head - ux * 4.0);
                        canvas.Children.Add(new Polygon
                        {
                            Points = [lastPt.Value, a1, a2],
                            Fill = stroke,
                            IsHitTestVisible = false,
                        });
                    }
                }

                if (midPt.HasValue)
                {
                    var badge = new Border
                    {
                        Background = VfxEditorTheme.HudBg,
                        BorderBrush = stroke,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(999),
                        Padding = new Thickness(5, 1),
                        IsHitTestVisible = false,
                        Child = new TextBlock
                        {
                            Text = $"{rule.Trigger} ×{rule.SpawnCount} → {tgt.Id}",
                            FontSize = 9.0,
                            FontFamily = UiEditorTheme.MonoFont,
                            Foreground = new SolidColorBrush(baseCol),
                        },
                    };
                    Canvas.SetLeft(badge, midPt.Value.X - 42);
                    Canvas.SetTop(badge, midPt.Value.Y - 12);
                    canvas.Children.Add(badge);
                }
            }
        }

        // Render live 3D sub-emitter trigger origin pulses.
        if (snapshot.SubEmitterMarkers is null || snapshot.SubEmitterMarkers.Count == 0) return;
        foreach (VfxSubEmitterEventMarker m in snapshot.SubEmitterMarkers)
        {
            if (filterHidden && (!_model.IsEmitterVisible(m.SourceEmitterId) || !_model.IsEmitterVisible(m.TargetEmitterId))) continue;
            var pr = project(m.OriginPosition);
            if (!pr.HasValue) continue;

            uint age = snapshot.Tick >= m.Tick ? snapshot.Tick - m.Tick : 0u;
            float fade = Math.Clamp(1.0f - age * 0.18f, 0.2f, 1.0f);
            byte a = (byte)Math.Clamp(fade * 240.0f, 40.0f, 240.0f);
            Color baseCol = TriggerColor(m.Trigger);
            var stroke = new SolidColorBrush(Color.FromArgb(a, baseCol.R, baseCol.G, baseCol.B));
            double d = 5.0 + age * 2.2;

            canvas.Children.Add(new Polygon
            {
                Points =
                [
                    new Point(pr.Value.x, pr.Value.y - d),
                    new Point(pr.Value.x + d, pr.Value.y),
                    new Point(pr.Value.x, pr.Value.y + d),
                    new Point(pr.Value.x - d, pr.Value.y),
                ],
                Stroke = stroke,
                StrokeThickness = 1.5,
                Fill = new SolidColorBrush(Color.FromArgb((byte)(a / 4), baseCol.R, baseCol.G, baseCol.B)),
                IsHitTestVisible = false,
            });
        }
    }
}
