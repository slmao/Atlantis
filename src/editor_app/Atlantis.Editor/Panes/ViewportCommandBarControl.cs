using Avalonia.Controls;
using Avalonia.Layout;

namespace Atlantis.Editor.Panes;

/// <summary>
/// Spec 0199 R2 / ADR 0240 D2: reusable Avalonia UserControl hosting the
/// viewport command bar, context strip, and surface-alignment bar.
/// </summary>
internal sealed class ViewportCommandBarControl : UserControl
{
    public ViewportCommandBarControl(Control commandBar, Control contextStrip, Control alignmentBar)
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        var host = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 0,
        };
        host.Children.Add(commandBar);
        host.Children.Add(contextStrip);
        host.Children.Add(alignmentBar);
        Content = host;
    }
}
