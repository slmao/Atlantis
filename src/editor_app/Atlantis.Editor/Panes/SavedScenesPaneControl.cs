using Avalonia.Controls;

namespace Atlantis.Editor.Panes;

/// <summary>
/// Spec 0199 R2 / ADR 0240 D2: reusable Avalonia UserControl hosting the
/// Saved Scenes list, Open Here, Build, Recent, and Cleanup controls.
/// </summary>
internal sealed class SavedScenesPaneControl : UserControl
{
    public SavedScenesPaneControl(Control content)
    {
        Content = content;
    }
}
