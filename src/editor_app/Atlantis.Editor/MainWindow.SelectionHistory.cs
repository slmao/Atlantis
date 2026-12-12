using System;
using System.Linq;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private readonly SelectionHistory _selectionHistory = new();
    private readonly Button _selectionBack = new() { Content = "← Back", IsEnabled = false };
    private readonly Button _selectionForward = new() { Content = "Forward →", IsEnabled = false };
    private readonly TextBlock _selectionHistoryStatus = EditorVisuals.Secondary("");
    private bool _selectionHistoryPending;
    private long _selectionHistoryRequest;

    private Control BuildSelectionHistoryButtons()
    {
        foreach (var (button, icon, label, forward) in new[]
        {
            (_selectionBack, EditorVisuals.Back, "Previous selection", false),
            (_selectionForward, EditorVisuals.Forward, "Next selection", true),
        })
        {
            EditorVisuals.WorkspaceGlyph(button, icon, "");
            button.MinHeight = 22;
            button.MinWidth = 22;
            button.Width = 22;
            button.Height = 22;
            button.Padding = new Thickness(2);
            AutomationProperties.SetName(button, label);
            ToolTip.SetShowOnDisabled(button, true);
            button.Click += (_, _) => NavigateSelectionHistory(forward);
        }
        _selectionHistoryStatus.TextWrapping = TextWrapping.Wrap;
        _selectionHistoryStatus.IsVisible = false;
        _selectionHistoryStatus.Margin = new Thickness(8, 0, 8, 4);
        return WorkspaceRow(_selectionBack, _selectionForward);
    }

    private SelectionVisit? ActiveSelectionVisit() =>
        _worker is { } worker && _selection.Node is EntityGuid node && _hierarchyPathRows.TryGetValue(node, out var row)
            ? new(worker.MeshDocumentLifetime, node, row.Incarnation) : null;

    private void RecordExplicitSelection()
    {
        if (!_referenceSessionFailed && _meshDocumentLifetime == _worker?.MeshDocumentLifetime &&
            ActiveSelectionVisit() is { } visit)
        {
            _selectionHistory.Record(visit);
            ShowSelectionHistoryStatus(null);
        }
    }

    private void ResetSelectionHistory()
    {
        _selectionHistory.Reset();
        ++_selectionHistoryRequest;
        _selectionHistoryPending = false;
        ShowSelectionHistoryStatus(null);
        UpdateSelectionHistoryControls();
    }

    private void ShowSelectionHistoryStatus(string? message)
    {
        _selectionHistoryStatus.Text = message;
        _selectionHistoryStatus.IsVisible = message is not null;
    }

    private void UpdateSelectionHistoryControls()
    {
        var active = ActiveSelectionVisit();
        string? refusal = _selection.Nodes.Count > 1 ? "Select one node to use selection history." :
            _worker is null || _referenceSessionFailed ? "Selection history requires a connected scene." : null;
        SetButton(_selectionBack, "previous", forward: false);
        SetButton(_selectionForward, "next", forward: true);

        void SetButton(Button button, string direction, bool forward)
        {
            button.IsEnabled = refusal is null &&
                _selectionHistory.Candidates(forward, active).Any(candidate => LiveHistoryRow(candidate.Visit) is not null);
            ToolTip.SetTip(button, refusal ?? (button.IsEnabled ? $"Go to the {direction} selection." :
                $"No {direction} live selection."));
        }
    }

    private HierarchyRow? LiveHistoryRow(SelectionVisit visit) =>
        _worker?.MeshDocumentLifetime == visit.Lifetime &&
        _hierarchyPathRows.TryGetValue(visit.Node, out var row) &&
        visit.Matches(visit.Lifetime, row.Node, row.Incarnation) ? row : null;

    private bool HierarchyNavigationProtected() =>
        BistroLocatorProtected() || _pickedUp is not null || _assetDropPending;

    private void NavigateSelectionHistory(bool forward)
    {
        const string changed = "Selection history could not be verified. Review the current scene and try again.";
        var button = forward ? _selectionForward : _selectionBack;
        var other = forward ? _selectionBack : _selectionForward;
        if (!button.IsEnabled || _selectionHistoryPending || _worker is not { } worker || _referenceSessionFailed) return;
        if (HierarchyNavigationProtected())
        {
            ShowSelectionHistoryStatus("Finish or cancel the current draft or action before using selection history.");
            return;
        }

        var candidates = _selectionHistory.Candidates(forward, ActiveSelectionVisit()).ToArray();
        long revision = _selectionHistory.Revision;
        long lifetime = worker.MeshDocumentLifetime;
        ulong selection = _selection.Generation;
        ulong pickIntent = ++_pickRequest;
        long request = ++_selectionHistoryRequest;
        _selectionHistoryPending = true;
        ShowSelectionHistoryStatus(null);

        worker.ResolveSelectionHistory(candidates, lifetime, selection, (candidate, skipped, observation) =>
        {
            if (_shuttingDown || !ReferenceEquals(_worker, worker) || request != _selectionHistoryRequest) return;
            _selectionHistoryPending = false;
            if (pickIntent != _pickRequest || selection != _selection.Generation ||
                revision != _selectionHistory.Revision || _referenceSessionFailed || lifetime != worker.MeshDocumentLifetime)
                return;
            if (HierarchyNavigationProtected())
            {
                ShowSelectionHistoryStatus("Finish or cancel the current draft or action before using selection history.");
                return;
            }
            if (observation is not long observed || !worker.IsHierarchyObservationCurrent(lifetime, observed))
            {
                ShowSelectionHistoryStatus(changed);
                return;
            }
            if (candidate is not { } destination)
            {
                ShowSelectionHistoryStatus("No further live selection in this direction.");
                return;
            }
            if (LiveHistoryRow(destination.Visit) is not { } row || !_selectionHistory.Move(destination, revision))
            {
                ShowSelectionHistoryStatus(changed);
                return;
            }

            bool keepKeyboardPosition = button.IsKeyboardFocusWithin;
            SetSelection(row.Node, scroll: false);
            if (!_hierarchyProjection.Visible(row.Node)) ClearHierarchyFilters();
            ShowSelectionHistoryStatus(skipped == 0 ? null : "Skipped unavailable selections.");
            bool focusRow = keepKeyboardPosition && !button.IsEnabled && (!other.IsEnabled || !other.Focus());
            ulong revealedSelection = _selection.Generation;
            ulong revealedIntent = _pickRequest;
            ScheduleHierarchyScroll(row, ++_hierarchyScrollIntent, focus: false, stillCurrent: () =>
                ReferenceEquals(_worker, worker) && worker.IsHierarchyObservationCurrent(lifetime, observed) &&
                revealedSelection == _selection.Generation && revealedIntent == _pickRequest,
                onRealized: item =>
                {
                    if (focusRow && (FocusManager?.GetFocusedElement() is null ||
                        ReferenceEquals(FocusManager.GetFocusedElement(), button))) item.Focus();
                });
        });
    }
}
