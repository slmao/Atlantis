using System;
using System.Collections.Generic;
using System.Numerics;

namespace Atlantis.Engine;

public readonly record struct HudColor(float R, float G, float B, float A = 1.0f)
{
    public static readonly HudColor White = new(1.0f, 1.0f, 1.0f, 1.0f);
    public static readonly HudColor Black = new(0.0f, 0.0f, 0.0f, 1.0f);
    public static readonly HudColor PanelDark = new(0.08f, 0.10f, 0.14f, 0.86f);
    public static readonly HudColor AccentCyan = new(0.20f, 0.82f, 0.96f, 1.0f);
    public static readonly HudColor AccentGold = new(0.98f, 0.78f, 0.22f, 1.0f);
    public static readonly HudColor MutedGray = new(0.65f, 0.70f, 0.78f, 1.0f);
}

public enum HudCommandKind : uint
{
    FilledRect = 0,
    OutlineRect = 1,
    Text = 2,
}

public readonly record struct HudCommand(
    HudCommandKind Kind,
    float X,
    float Y,
    float Width,
    float Height,
    float ThicknessOrScale,
    HudColor Color,
    string? Text = null);

// Immediate-mode per-frame 2D HUD command builder exposed on IGameContext (Spec 0213 R4).
public interface IHudView
{
    uint ViewportWidth { get; }
    uint ViewportHeight { get; }
    void Clear();
    void DrawRect(float x, float y, float width, float height, HudColor color);
    void DrawOutline(float x, float y, float width, float height, float thickness, HudColor color);
    void DrawText(float x, float y, string text, HudColor color, float scale = 2.0f);
}

public static class HudViewExtensions
{
    public static void DrawProgressBar(this IHudView hud, float x, float y, float width, float height, float fraction,
        HudColor background, HudColor fill, HudColor border)
    {
        float clamped = Math.Clamp(fraction, 0.0f, 1.0f);
        hud.DrawRect(x, y, width, height, background);
        if (clamped > 0.0f)
            hud.DrawRect(x + 2.0f, y + 2.0f, Math.Max(0.0f, (width - 4.0f) * clamped), Math.Max(0.0f, height - 4.0f), fill);
        hud.DrawOutline(x, y, width, height, 2.0f, border);
    }
}

// Pure-managed zero-GPU HUD recorder for ReplayRunner and unit tests (Spec 0213 R4).
public sealed class HeadlessHudView : IHudView
{
    private readonly List<HudCommand> _commands = new();

    public HeadlessHudView(uint viewportWidth = 1280u, uint viewportHeight = 720u)
    {
        ViewportWidth = viewportWidth;
        ViewportHeight = viewportHeight;
    }

    public uint ViewportWidth { get; set; }
    public uint ViewportHeight { get; set; }
    public IReadOnlyList<HudCommand> Commands => _commands;

    public void Clear() => _commands.Clear();

    public void DrawRect(float x, float y, float width, float height, HudColor color) =>
        _commands.Add(new HudCommand(HudCommandKind.FilledRect, x, y, width, height, 1.0f, color));

    public void DrawOutline(float x, float y, float width, float height, float thickness, HudColor color) =>
        _commands.Add(new HudCommand(HudCommandKind.OutlineRect, x, y, width, height, thickness, color));

    public void DrawText(float x, float y, string text, HudColor color, float scale = 2.0f) =>
        _commands.Add(new HudCommand(HudCommandKind.Text, x, y, 0.0f, 0.0f, scale, color, text ?? string.Empty));
}

public readonly record struct MenuButton(string Id, string Label);

// Pure-managed keyboard + mouse vertical menu controller for Title/Pause/Result screens (Spec 0213 R4).
public sealed class MenuScreen
{
    private readonly MenuButton[] _buttons;
    private bool _prevLeftDown;

    public MenuScreen(string title, string subtitle, params MenuButton[] buttons)
    {
        Title = title ?? string.Empty;
        Subtitle = subtitle ?? string.Empty;
        _buttons = buttons ?? Array.Empty<MenuButton>();
    }

    public string Title { get; set; }
    public string Subtitle { get; set; }
    public int SelectedIndex { get; set; }

    // Updates selection from keyboard/mouse and returns the activated button Id (or null).
    public string? UpdateAndDraw(IHudView hud, IInputState input)
    {
        float vw = hud.ViewportWidth > 0 ? hud.ViewportWidth : 1280.0f;
        float vh = hud.ViewportHeight > 0 ? hud.ViewportHeight : 720.0f;
        float panelW = MathF.Min(480.0f, vw - 40.0f);
        float btnW = panelW - 64.0f;
        float btnH = 44.0f;
        float btnGap = 12.0f;
        float panelH = 148.0f + _buttons.Length * (btnH + btnGap);
        float px = MathF.Floor((vw - panelW) * 0.5f);
        float py = MathF.Floor((vh - panelH) * 0.5f);

        // Keyboard navigation.
        if (_buttons.Length > 0)
        {
            if (input.WasKeyPressed(KeyCode.UpArrow) || input.WasKeyPressed(KeyCode.W))
                SelectedIndex = (SelectedIndex - 1 + _buttons.Length) % _buttons.Length;
            if (input.WasKeyPressed(KeyCode.DownArrow) || input.WasKeyPressed(KeyCode.S))
                SelectedIndex = (SelectedIndex + 1) % _buttons.Length;
        }

        bool leftDown = input.IsPointerDown(PointerButton.Left);
        bool leftClicked = leftDown && !_prevLeftDown;
        _prevLeftDown = leftDown;

        string? activated = null;
        if (_buttons.Length > 0 && (input.WasKeyPressed(KeyCode.Enter) || input.WasKeyPressed(KeyCode.Space)))
            activated = _buttons[SelectedIndex].Id;

        // Draw translucent backdrop and centered menu card.
        hud.DrawRect(0.0f, 0.0f, vw, vh, new HudColor(0.02f, 0.03f, 0.05f, 0.58f));
        hud.DrawRect(px, py, panelW, panelH, HudColor.PanelDark);
        hud.DrawOutline(px, py, panelW, panelH, 2.0f, HudColor.AccentCyan);

        float titleScale = 3.0f;
        float titleW = Title.Length * 8.0f * titleScale;
        hud.DrawText(px + MathF.Max(16.0f, (panelW - titleW) * 0.5f), py + 24.0f, Title, HudColor.White, titleScale);

        if (!string.IsNullOrEmpty(Subtitle))
        {
            float subW = Subtitle.Length * 16.0f;
            hud.DrawText(px + MathF.Max(16.0f, (panelW - subW) * 0.5f), py + 62.0f, Subtitle, HudColor.MutedGray, 2.0f);
        }

        Vector2 ptr = input.PointerPosition;
        float bx = px + 32.0f;
        float by = py + 110.0f;
        for (int i = 0; i < _buttons.Length; ++i)
        {
            float y = by + i * (btnH + btnGap);
            bool hovered = ptr.X >= bx && ptr.X <= bx + btnW && ptr.Y >= y && ptr.Y <= y + btnH;
            if (hovered) SelectedIndex = i;
            if (hovered && leftClicked) activated = _buttons[i].Id;

            bool selected = (i == SelectedIndex);
            hud.DrawRect(bx, y, btnW, btnH, selected ? new HudColor(0.16f, 0.34f, 0.44f, 0.95f) : new HudColor(0.12f, 0.15f, 0.20f, 0.90f));
            hud.DrawOutline(bx, y, btnW, btnH, 2.0f, selected ? HudColor.AccentGold : new HudColor(0.30f, 0.36f, 0.46f, 0.90f));

            string label = _buttons[i].Label;
            float lw = label.Length * 16.0f;
            hud.DrawText(bx + MathF.Max(12.0f, (btnW - lw) * 0.5f), y + (btnH - 16.0f) * 0.5f, label,
                selected ? HudColor.White : HudColor.MutedGray, 2.0f);
        }

        return activated;
    }
}
