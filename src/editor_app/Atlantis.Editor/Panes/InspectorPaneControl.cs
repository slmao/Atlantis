using Avalonia.Controls;

namespace Atlantis.Editor.Panes;

/// <summary>
/// Spec 0199 R2 / ADR 0240 D2: reusable Avalonia UserControl hosting the
/// Inspector / Post-Processing mode container.
/// </summary>
internal sealed class InspectorPaneControl : UserControl
{
    public InspectorPaneControl(Control content)
    {
        Content = content;
    }
}
