using Avalonia.Controls;
using Avalonia.Layout;

namespace Atlantis.Editor.Panes;

/// <summary>
/// Spec 0199 R2 / ADR 0240 D2: reusable Avalonia UserControl shell for the
/// top workspace command bar and bottom workspace status strip.
/// </summary>
internal sealed class WorkspaceChromeControl : UserControl
{
    public WorkspaceChromeControl(Control content)
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Content = content;
    }
}
