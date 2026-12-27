using System;
using System.Globalization;
using Atlantis.Editor.Model;
using Avalonia.Controls;
using Avalonia.Input;

namespace Atlantis.Editor;

// Horizontal drag-scrub support for non-Transform scalar float fields in Inspector (Spec 0337 R4).
public sealed partial class MainWindow
{
    private (ScalarFieldScrub Scrub, Control Label, IPointer? Pointer, TextBox Box, Action Commit)? _scalarScrub;

    private void AttachScalarLabelScrub(TextBlock label, InspectorField field, TextBox box, Action commit)
    {
        if (field.Control != FieldControl.Float || !field.Editable) return;
        label.Cursor = new Cursor(StandardCursorType.SizeWestEast);
        string existingTip = ToolTip.GetTip(label)?.ToString() ?? "";
        ToolTip.SetTip(label, string.IsNullOrEmpty(existingTip)
            ? "Drag horizontally to scrub value (Shift: fine, Ctrl: snap)"
            : existingTip + "\nDrag horizontally to scrub (Shift: fine, Ctrl: snap)");

        label.PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(label).Properties;
            if (!props.IsLeftButtonPressed || box.IsReadOnly || PlaytestActive || _leaveInProgress || _recoveryDecision)
                return;
            if (!float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float start) || !float.IsFinite(start))
                return;
            var scrub = new ScalarFieldScrub(field.Path, start, e.GetPosition(this).X);
            e.Pointer.Capture(label);
            _scalarScrub = (scrub, label, e.Pointer, box, commit);
            e.Handled = true;
        };

        label.PointerMoved += (_, e) =>
        {
            if (_scalarScrub is not { } active || !ReferenceEquals(active.Label, label)) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                CancelScalarScrub();
                return;
            }
            bool fine = (e.KeyModifiers & KeyModifiers.Shift) != 0;
            bool snap = (e.KeyModifiers & KeyModifiers.Control) != 0;
            var (_, changed, val) = active.Scrub.Update(e.GetPosition(this).X, fine, snap);
            if (active.Scrub.IsDragging && changed)
                active.Box.Text = val.ToString("0.###", CultureInfo.InvariantCulture);
            e.Handled = true;
        };

        label.PointerReleased += (_, e) =>
        {
            if (_scalarScrub is not { } active || !ReferenceEquals(active.Label, label)) return;
            _scalarScrub = null;
            active.Pointer?.Capture(null);
            if (active.Scrub.IsDragging && active.Scrub.HasChanged)
            {
                active.Box.Text = active.Scrub.CurrentValue.ToString("0.###", CultureInfo.InvariantCulture);
                active.Commit();
            }
            e.Handled = true;
        };

        label.PointerCaptureLost += (_, _) =>
        {
            if (_scalarScrub is { } active && ReferenceEquals(active.Label, label)) CancelScalarScrub();
        };
    }

    private bool CancelScalarScrub()
    {
        if (_scalarScrub is not { } active) return false;
        _scalarScrub = null;
        active.Pointer?.Capture(null);
        active.Box.Text = active.Scrub.StartValue.ToString("0.###", CultureInfo.InvariantCulture);
        return true;
    }
}
