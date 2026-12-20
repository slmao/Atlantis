using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Tests;

internal static class LayoutCjkInputTests
{
    public static void Run()
    {
        TestRuinsSubtitleAndCjkWrapping();
        TestMultiViewportSafeAreaAndHitTest();
        TestDirtyPropagationAndZeroAllocBatching();
        TestInputModalMultiTouchAndPauseDedup();
        TestMultiInstanceIsolationAndDisposeLifecycle();
        Console.WriteLine("PASS ui-layout-cjk-input");
    }

    private static void TestRuinsSubtitleAndCjkWrapping()
    {
        // T02: RuinsAdventure 34-char subtitle wraps cleanly inside 448px box (previously overflowed 480px panel by 80px).
        var cjkChars = "剩余检查点：收集十颗水晶解锁出口。「欢迎」测试！。，".EnumerateRunes().Select(r => r.Value).ToArray();
        var primary = UiFontAsset.CreateSynthetic("ui_main", 16f, cjkChars.Take(12));
        var fallback = UiFontAsset.CreateSynthetic("ui_cjk_fb", 16f, cjkChars.Skip(12));
        var reg = new UiFontRegistry();
        reg.Register(primary, isDefault: true);
        reg.Register(fallback, isFallback: true);

        var res = new UiTextLayoutResult();
        UiTextLayout.Layout("COLLECT 10 CRYSTALS TO UNLOCK EXIT", reg, primary, 32f, 448f, UiWrapMode.Word, UiTextAlign.Left, 1.2f, "subtitle", res);
        TestAssert.True(res.Lines.Count >= 2, "34-char subtitle at 32px must wrap to multiple lines within 448px.");
        foreach (UiTextLine line in res.Lines)
            TestAssert.True(line.Width <= 448f + 0.01f, $"Wrapped line width {line.Width} must not exceed 448px.");

        // CJK line wrap + kinsoku punctuation prohibition (。 must not begin a wrapped line; 「 must not end a line).
        UiTextLayout.Layout("剩余检查点。「欢迎」", reg, primary, 16f, 80f, UiWrapMode.Word, UiTextAlign.Left, 1.2f, "cjk_label", res);
        TestAssert.True(res.Lines.Count >= 2, "CJK line must wrap under 80px width.");
        for (int li = 1; li < res.Lines.Count; ++li)
        {
            UiTextLine ln = res.Lines[li];
            if (ln.GlyphCount > 0)
            {
                int firstCp = res.Glyphs[ln.StartGlyph].Codepoint;
                TestAssert.True(!UiTextLayout.IsProhibitedAtLineStart(firstCp), $"Line {li} must not start with prohibited punctuation U+{firstCp:X4}.");
            }
        }
        for (int li = 0; li < res.Lines.Count - 1; ++li)
        {
            UiTextLine ln = res.Lines[li];
            if (ln.GlyphCount > 0)
            {
                int lastCp = res.Glyphs[ln.StartGlyph + ln.GlyphCount - 1].Codepoint;
                TestAssert.True(!UiTextLayout.IsProhibitedAtLineEnd(lastCp), $"Line {li} must not end with prohibited punctuation U+{lastCp:X4}.");
            }
        }

        // Missing glyph triggers fallback tofu and structured MissingGlyph warning.
        UiTextLayout.Layout("A\u9F99", reg, primary, 16f, 200f, UiWrapMode.Word, UiTextAlign.Left, 1.2f, "missing_txt", res);
        TestAssert.True(res.Diagnostics.Any(d => d.Code == UiErrorCode.MissingGlyph && d.NodeId == "missing_txt"), "Missing glyph must emit MissingGlyph warning.");
    }

    private static void TestMultiViewportSafeAreaAndHitTest()
    {
        // T08: 1280x720, 1920x1080, and 2340x1080 with safe area -> exact screen<->canvas inverse and letterbox rejection.
        var doc = BuildMenuAndHudDoc();
        var fonts = new UiFontRegistry();
        using var ui = new UiInstance(doc, fonts);

        (float w, float h, SafeAreaInsets sa)[] viewports =
        {
            (1280f, 720f, SafeAreaInsets.Zero),
            (1920f, 1080f, SafeAreaInsets.Zero),
            (2340f, 1080f, new SafeAreaInsets(88f, 0f, 88f, 34f)),
        };

        foreach (var (vw, vh, sa) in viewports)
        {
            ui.AttachViewport(vw, vh, sa);
            ui.UpdateLayout();
            UiViewportTransform tr = ui.ViewportTransform;
            TestAssert.True(tr.ContentRect.X >= sa.Left - 0.01f && tr.ContentRect.Right <= vw - sa.Right + 0.01f, $"ContentRect fits inside safe area for {vw}x{vh}.");

            // Exact inverse on button center.
            UiRuntimeNode btn = ui.FindNode("btn_pause")!;
            float sx = btn.ScreenRect.X + btn.ScreenRect.Width * 0.5f;
            float sy = btn.ScreenRect.Y + btn.ScreenRect.Height * 0.5f;
            TestAssert.True(tr.TryScreenToCanvas(sx, sy, out float cx, out float cy), "Button center maps back to canvas.");
            TestAssert.True(MathF.Abs(cx - (btn.CanvasRect.X + btn.CanvasRect.Width * 0.5f)) < 0.05f, "Inverse X parity.");
            TestAssert.True(MathF.Abs(cy - (btn.CanvasRect.Y + btn.CanvasRect.Height * 0.5f)) < 0.05f, "Inverse Y parity.");

            // Click outside safe-area content pillarbox on 2340x1080 must NOT hit UI.
            if (vw > 2000f)
            {
                TestAssert.True(!tr.TryScreenToCanvas(10f, 540f, out _, out _), "Safe-area margin must reject pointer.");
                UiInputResult miss = ui.ProcessInput(new UiInputSnapshot(10f, 540f, true, true), 1);
                TestAssert.True(!miss.ConsumedPointer && miss.HitNodeId is null, "Click outside content rect must not hit.");
            }
        }
    }

    private static void TestDirtyPropagationAndZeroAllocBatching()
    {
        var doc = BuildMenuAndHudDoc();
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1920f, 1080f);
        UiBatchFrame frame = ui.BuildBatches();
        TestAssert.True(frame.BatchCount > 0 && frame.VertexCount > 0, "Initial batch build produces geometry.");
        int layoutsAfterInit = ui.LayoutRebuildCount;
        int batchesAfterInit = ui.BatchRebuildCount;

        // Static clean tree reuses cached batches with zero rebuilds.
        _ = ui.BuildBatches();
        TestAssert.Equal(layoutsAfterInit, ui.LayoutRebuildCount, "Clean tree skips layout.");
        TestAssert.Equal(batchesAfterInit, ui.BatchRebuildCount, "Clean tree reuses cached batches.");

        // Color-only change dirties Visual only (zero layout rebuild).
        ui.SetColor("timer_text", 1f, 0.8f, 0.2f, 1f);
        _ = ui.BuildBatches();
        TestAssert.Equal(layoutsAfterInit, ui.LayoutRebuildCount, "Visual-only change skips layout.");
        TestAssert.Equal(batchesAfterInit + 1, ui.BatchRebuildCount, "Visual-only change rebuilds batches.");

        // Warm up steady-state batch build and measure 0 B/frame allocation.
        ui.SetNumber("gate_bar", 0.5);
        _ = ui.BuildBatches();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; ++i)
        {
            ui.SetNumber("gate_bar", (i % 2) * 0.25 + 0.25);
            _ = ui.BuildBatches();
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - before;
        TestAssert.Equal(0L, allocDelta, $"Steady-state visual batch rebuild must allocate 0 bytes, got {allocDelta}.");
    }

    private static void TestInputModalMultiTouchAndPauseDedup()
    {
        var doc = BuildMenuAndHudDoc();
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1920f, 1080f);
        ui.UpdateLayout();

        UiRuntimeNode pauseBtn = ui.FindNode("btn_pause")!;
        float px = pauseBtn.ScreenRect.X + 10f;
        float py = pauseBtn.ScreenRect.Y + 10f;

        // Click pause button + press Escape in the same frame -> de-duplicated to ONE race.pause action.
        UiInputResult down = ui.ProcessInput(new UiInputSnapshot(px, py, true, true), 1);
        TestAssert.True(down.ConsumedPointer && down.HitNodeId == "btn_pause", "Pointer press consumed by pause button.");
        UiInputResult upWithEsc = ui.ProcessInput(new UiInputSnapshot(px, py, false, true, new UiNavKeys(CancelPressed: true)), 2);
        TestAssert.True(upWithEsc.ConsumedPointer, "Pointer release consumed.");
        TestAssert.Equal(1, ui.Actions.Count, "Pause button + Esc in same frame must emit exactly one race.pause action.");
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "race.pause", "Dequeued race.pause.");

        // Modal dialog traps focus and restores previous focus on PopModal.
        ui.PushModal("modal_panel");
        UiInputResult navModal = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, new UiNavKeys(DownPressed: true)), 3);
        TestAssert.Equal("btn_modal_ok", navModal.FocusedNodeId, "Modal traps focus inside modal_panel.");
        ui.PopModal();
        TestAssert.Equal("btn_pause", ui.FocusedNodeId, "PopModal restores previous focus.");

        // Multi-touch capture & cancel on focus loss.
        var touches = new[] { new UiTouchSample(7, UiTouchPhase.Began, px, py) };
        UiInputResult touchDown = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, default, touches), 4);
        TestAssert.True(touchDown.ConsumedPointer && ui.ActiveTouchCaptureCount == 1, "Touch capture registered.");
        _ = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, WindowFocused: false), 5);
        TestAssert.Equal(0, ui.ActiveTouchCaptureCount, "Focus loss cancels active touch captures.");
    }

    private static void TestMultiInstanceIsolationAndDisposeLifecycle()
    {
        var doc = BuildMenuAndHudDoc();
        using var a = new UiInstance(doc);
        using var b = new UiInstance(doc);
        a.AttachViewport(1280f, 720f);
        b.AttachViewport(1920f, 1080f);
        a.SetText("timer_text", "TIME 01.00S");
        b.SetText("timer_text", "TIME 99.00S");
        a.UpdateLayout();
        b.UpdateLayout();
        TestAssert.Equal("TIME 01.00S", a.FindNode("timer_text")!.GetEffectiveText(), "Instance A state isolated.");
        TestAssert.Equal("TIME 99.00S", b.FindNode("timer_text")!.GetEffectiveText(), "Instance B state isolated.");

        // 100-cycle create/update/dispose check (T03).
        for (int i = 0; i < 100; ++i)
        {
            using var tmp = new UiInstance(doc);
            tmp.AttachViewport(1280f, 720f);
            tmp.SetText("timer_text", $"LAP {i}");
            _ = tmp.BuildBatches();
            tmp.Dispose();
            TestAssert.True(tmp.IsDisposed && tmp.Actions.Count == 0, "Disposed instance cleared cleanly.");
        }
    }

    private static UiDocument BuildMenuAndHudDoc()
    {
        var root = new UiNode
        {
            Id = "root",
            Type = "Panel",
            Events = { ["cancel"] = new UiEventAction("race.pause") },
            Children =
            {
                new UiNode
                {
                    Id = "hud_panel",
                    Type = "Panel",
                    Props =
                    {
                        ["anchor"] = UiPropValue.FromString("topLeft"),
                        ["inset"] = UiPropValue.FromVec2(24, 24),
                        ["size"] = UiPropValue.FromVec2(360, 140),
                        ["clipContent"] = UiPropValue.FromBool(true),
                        ["backgroundColor"] = UiPropValue.FromVec4(0.08, 0.1, 0.14, 0.86),
                        ["borderColor"] = UiPropValue.FromVec4(0.2, 0.82, 0.96, 1),
                        ["borderWidth"] = UiPropValue.FromDouble(2),
                    },
                    Children =
                    {
                        new UiNode
                        {
                            Id = "timer_text",
                            Type = "Text",
                            Props =
                            {
                                ["anchor"] = UiPropValue.FromString("topLeft"),
                                ["inset"] = UiPropValue.FromVec2(12, 12),
                                ["size"] = UiPropValue.FromVec2(320, 32),
                                ["text"] = UiPropValue.FromString("TIME 12.35S"),
                                ["fontSize"] = UiPropValue.FromDouble(24),
                            },
                        },
                        new UiNode
                        {
                            Id = "gate_bar",
                            Type = "ProgressBar",
                            Props =
                            {
                                ["anchor"] = UiPropValue.FromString("topLeft"),
                                ["inset"] = UiPropValue.FromVec2(12, 56),
                                ["size"] = UiPropValue.FromVec2(320, 18),
                                ["value"] = UiPropValue.FromDouble(0.5),
                            },
                        },
                        new UiNode
                        {
                            Id = "btn_pause",
                            Type = "Button",
                            Props =
                            {
                                ["anchor"] = UiPropValue.FromString("bottomRight"),
                                ["inset"] = UiPropValue.FromVec2(12, 12),
                                ["size"] = UiPropValue.FromVec2(120, 36),
                                ["label"] = UiPropValue.FromString("PAUSE"),
                                ["backgroundColor"] = UiPropValue.FromVec4(0.18, 0.22, 0.3, 1),
                            },
                            Events = { ["click"] = new UiEventAction("race.pause") },
                        },
                    },
                },
                new UiNode
                {
                    Id = "modal_panel",
                    Type = "Panel",
                    Props =
                    {
                        ["anchor"] = UiPropValue.FromString("center"),
                        ["size"] = UiPropValue.FromVec2(400, 200),
                        ["visible"] = UiPropValue.FromBool(true),
                    },
                    Children =
                    {
                        new UiNode
                        {
                            Id = "btn_modal_ok",
                            Type = "Button",
                            Props =
                            {
                                ["anchor"] = UiPropValue.FromString("center"),
                                ["size"] = UiPropValue.FromVec2(140, 40),
                                ["label"] = UiPropValue.FromString("OK"),
                            },
                            Events = { ["click"] = new UiEventAction("modal.ok") },
                        },
                    },
                },
            },
        };
        return new UiDocument { Id = "test-hud", Canvas = new UiCanvas(1920, 1080, UiCanvasFit.Contain, true), Root = root };
    }
}
