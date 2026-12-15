using Avalonia.Controls;

namespace Atlantis.Editor.Panes;

/// <summary>
/// Spec 0199 R2 / ADR 0240 D2: reusable Avalonia UserControl hosting the
/// Assets browser, detail view, preview, and import/rebuild panel.
/// </summary>
internal sealed class AssetsPaneControl : UserControl
{
    public AssetsPaneControl(Control content)
    {
        Content = content;
    }
}
