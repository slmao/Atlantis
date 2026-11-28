using System;
using System.Linq;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private const string RevealUnavailable = "Search result changed. Refresh the results and try again.";
    private const string ResultButtonClass = "hierarchy-result-action";
    private Flyout? _hierarchyResultPopup;
    private long _hierarchyRevealRequest;
    private string? _hierarchyRevealFeedback;
    private (ulong Selection, HierarchyLocation Location)? _revealedHierarchy;
    private TextBlock? _inspectorParentSummary;
    private SelectableTextBlock? _inspectorParentPath;

    private static bool IsHierarchyResultButton(Button button) => button.Classes.Contains(ResultButtonClass);

    private static Button? HierarchyResultButton(object? source)
    {
        var button = source as Button ?? (source as Visual)?.FindAncestorOfType<Button>();
        return button is not null && IsHierarchyResultButton(button) ? button : null;
    }

    private Control BuildSearchResult(HierarchyRow row, Control body)
    {
        if (_hierarchyFilter.Name.Length == 0 || !_hierarchyProjection.Matches(row.Node)) return body;
        var location = HierarchyLocation.Capture(row, _hierarchyPathRows);
        if (location is null) return body;

        var path = EditorVisuals.Details(location.ParentPath);
        path.TextWrapping = TextWrapping.Wrap;
        var guid = EditorVisuals.Details(row.Node.ToString());
        guid.TextWrapping = TextWrapping.Wrap;
        var reveal = new Button { Content = "Reveal in tree" };
        var popup = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            Content = EditorVisuals.Stack(6, path, guid, reveal),
        };
        ((Control)popup.Content!).MaxWidth = 300;
        var action = new Button
        {
            Content = "…", Padding = new Thickness(0), MinWidth = 23, MinHeight = 22,
            HorizontalContentAlignment = HorizontalAlignment.Center, Flyout = popup,
        };
        action.Classes.Add(ResultButtonClass);
        AutomationProperties.SetName(action, "Search result details and Reveal in tree");
        AutomationProperties.SetHelpText(action, location.ParentPath + " · " + row.Node);
        ToolTip.SetTip(action, "Search result details and Reveal in tree");
        popup.Opened += (_, _) =>
        {
            _hierarchyResultPopup = popup;
            Dispatcher.UIThread.Post(() =>
            {
                if (popup.IsOpen && ReferenceEquals(_hierarchyResultPopup, popup))
                    reveal.Focus(NavigationMethod.Directional);
            }, DispatcherPriority.Input);
        };
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_hierarchyResultPopup, popup)) _hierarchyResultPopup = null;
        };
        reveal.Click += (_, _) =>
        {
            popup.Hide();
            RevealHierarchyResult(location);
        };

        var label = EditorVisuals.Columns("*,Auto", body, action);
        if (!_hierarchyProjection.HasDuplicateName(row.Node)) return label;
        string parent = location.NearestParent;
        var context = EditorVisuals.Ellipsis(parent.Length <= 16 ? parent : "…" + parent[^15..]);
        context.Foreground = EditorVisuals.Muted;
        context.FontSize = 11;
        context.Margin = new Thickness(9, 0, 0, 0);
        ToolTip.SetTip(context, location.ParentPath);
        return EditorVisuals.Stack(0, label, context);
    }

    private void ShowHierarchyRevealFeedback(string message)
    {
        _hierarchyRevealFeedback = message;
        UpdateHierarchyFilterStatus();
    }

    private void RevealHierarchyResult(HierarchyLocation result)
    {
        long request = ++_hierarchyRevealRequest;
        if (_worker is not { } worker || _referenceSessionFailed)
        {
            ShowHierarchyRevealFeedback(RevealUnavailable);
            return;
        }
        if (BistroLocatorProtected() || _pickedUp is not null || _assetDropPending)
        {
            ShowHierarchyRevealFeedback("Finish the current draft or action before revealing a result.");
            return;
        }

        var filter = _hierarchyFilter;
        ulong selection = _selection.Generation;
        long lifetime = worker.MeshDocumentLifetime;
        bool Current() => ReferenceEquals(filter, _hierarchyFilter) && selection == _selection.Generation &&
            lifetime == worker.MeshDocumentLifetime && filter.Name.Length != 0 &&
            _hierarchyProjection.Matches(result.Target.Node) && result.Matches(_hierarchyPathRows);

        if (!Current())
        {
            ShowHierarchyRevealFeedback(RevealUnavailable);
            return;
        }
        worker.VerifyHierarchyLocation(result, filter, selection, allowed =>
        {
            if (_shuttingDown || !ReferenceEquals(_worker, worker) || request != _hierarchyRevealRequest) return;
            if (!allowed || !Current() || _referenceSessionFailed || BistroLocatorProtected() ||
                _pickedUp is not null || _assetDropPending)
            {
                ShowHierarchyRevealFeedback(RevealUnavailable);
                return;
            }

            var row = _hierarchyPathRows[result.Target.Node];
            SetSelection(row.Node, scroll: false);
            _revealedHierarchy = (_selection.Generation, result);
            _entities.Focus();
            ClearHierarchyFilters(row);
        });
    }

    private void RefreshInspectorParentPath()
    {
        if (_inspectorParentSummary is null || _inspectorParentPath is null ||
            _inspectorShown?.Subject is not EntityGuid node || node != _selection.Node) return;
        var location = _hierarchyPathRows.TryGetValue(node, out var row)
            ? HierarchyLocation.Capture(row, _hierarchyPathRows) : null;
        string path = location?.ParentPath ?? "Parent path unavailable";
        _inspectorParentSummary.Text = location?.NearestParent ?? path;
        _inspectorParentPath.Text = path;
        ToolTip.SetTip(_inspectorParentSummary, path);
    }
}
