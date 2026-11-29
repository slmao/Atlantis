using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private Window? _namedSelectionsWindow;
    private readonly ToggleButton _hierarchyActions = new() { Content = "Actions" };
    private readonly Button _namedSelectionsAction = new() { Content = "Named Selections..." };

    private Control BuildNamedSelectionAction()
    {
        var command = _namedSelectionsAction;
        AutomationProperties.SetName(command, "Named Selections");
        command.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(command).Properties.IsLeftButtonPressed || !NamedSelectionsProtected()) return;
            ShowNavigationMessage("Finish or cancel the current draft or action before using Named Selections.");
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        command.Click += (_, _) => ShowNamedSelections();
        return command;
    }

    private bool NamedSelectionsProtected() =>
        HierarchyNavigationProtected() || _marqueeIntent is not null || _marqueePending is not null;

    private void ShowNamedSelections()
    {
        if (!OperatingSystem.IsWindows() || _worker is not { } worker || _referenceSessionFailed)
        {
            ShowNavigationMessage("Named Selections require a connected hand-authored scene.");
            return;
        }
        if (NamedSelectionsProtected())
        {
            ShowNavigationMessage("Finish or cancel the current draft or action before using Named Selections.");
            return;
        }
        if (_namedSelectionsWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var entries = new ListBox { MinHeight = 104, MaxHeight = 140 };
        AutomationProperties.SetName(entries, "Saved named selections");
        var name = new TextBox { PlaceholderText = "Selection name" };
        AutomationProperties.SetName(name, "Selection name");
        var save = new Button { Content = "Save Current Selection" };
        var restore = new Button { Content = "Restore" };
        var rename = new Button { Content = "Rename" };
        var delete = new Button { Content = "Delete" };
        var confirm = new Button { Content = "Confirm delete", IsVisible = false };
        var cancel = new Button { Content = "Cancel", IsVisible = false };
        var refresh = new Button { Content = "Refresh" };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var window = new Window
        {
            Title = "Named Selections", Width = 430, Height = 380, MinWidth = 390, MinHeight = 336,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = EditorVisuals.Scroll(new Border
            {
                Padding = new Thickness(12),
                Child = EditorVisuals.Stack(7, entries, name,
                    EditorVisuals.Actions(save, refresh), EditorVisuals.Actions(restore, rename, delete),
                    EditorVisuals.Actions(confirm, cancel), status),
            }),
        };
        _namedSelectionsWindow = window;
        _hierarchyActions.IsChecked = false;
        NamedSelectionLibrary? library = null;
        string? scope = null;
        (Guid Id, string Revision)? deleting = null;
        bool waiting = false;
        NamedSelection? Selected() => library is { } list && entries.SelectedIndex >= 0 &&
            entries.SelectedIndex < list.Entries.Count ? list.Entries[entries.SelectedIndex] : null;
        bool Open() => ReferenceEquals(_namedSelectionsWindow, window) && ReferenceEquals(_worker, worker) &&
            !_referenceSessionFailed && !_shuttingDown;

        void UpdateButtons()
        {
            bool ready = library is not null && !waiting;
            save.IsEnabled = ready && deleting is null;
            restore.IsEnabled = rename.IsEnabled = delete.IsEnabled = ready && Selected() is not null && deleting is null;
            confirm.IsVisible = cancel.IsVisible = deleting is not null;
            confirm.IsEnabled = ready && deleting is not null;
            refresh.IsEnabled = !waiting;
        }

        void UpdateLibrary(NamedSelectionLibrary value, Guid? selected)
        {
            library = value;
            entries.ItemsSource = value.Entries.Select(set => $"{set.Name}  ({set.Nodes.Count} nodes)").ToArray();
            if (selected is Guid id)
                entries.SelectedIndex = value.Entries.ToList().FindIndex(set => set.Id == id);
            UpdateButtons();
        }

        async Task Work(Func<EditorWorker.NamedSelectionIntent, Func<bool>, Task> action)
        {
            if (waiting || !Open()) return;
            if (NamedSelectionsProtected())
            {
                status.Text = "Finish or cancel the current draft or action first.";
                return;
            }
            var intent = worker.CaptureNamedSelectionIntent(_selection.Generation);
            ulong pick = _pickRequest;
            bool Current() => Open() && !NamedSelectionsProtected() && pick == _pickRequest &&
                worker.NamedSelectionCurrent(intent);
            waiting = true;
            status.Text = "Checking...";
            UpdateButtons();
            try { await action(intent, Current); }
            catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e)) { if (Open()) status.Text = e.Message; }
            finally { waiting = false; if (Open()) UpdateButtons(); }
        }

        bool Allowed(Func<bool> current, string? error = null)
        {
            if (!Open()) return false;
            if (current() && error is null) return true;
            status.Text = error ?? "The scene or selection changed. Refresh Named Selections and try again.";
            return false;
        }

        Task Refresh() => Work(async (intent, current) =>
        {
            var selected = Selected()?.Id;
            deleting = null;
            library = null;
            scope = null;
            entries.ItemsSource = null;
            var result = await worker.ReadNamedSelectionScope(intent);
            if (!Allowed(current, result.Error) || result.Scope is not { } source) return;
            var value = new NamedSelectionStore(source).Read();
            scope = source;
            UpdateLibrary(value, selected);
            status.Text = value.Entries.Count == 0 ? "No named selections in this scene." : "";
        });

        entries.SelectionChanged += (_, _) =>
        {
            deleting = null;
            if (Selected() is { } selected) name.Text = selected.Name;
            UpdateButtons();
        };
        refresh.Click += async (_, _) => await Refresh();
        save.Click += async (_, _) => await Work(async (intent, current) =>
        {
            if (scope is not { } source || library is not { } listed) return;
            var text = NamedSelectionStore.ValidateName(name.Text ?? "");
            var selected = _selection.Nodes.Where(_hierarchyPathRows.ContainsKey).Select(node => _hierarchyPathRows[node]).ToArray();
            if (selected.Length != _selection.Nodes.Count || selected.Length is < NamedSelection.MinMembers or > NamedSelection.MaxMembers)
            {
                status.Text = "Select 2 to 64 current nodes.";
                return;
            }
            var id = Guid.NewGuid();
            bool saved = false;
            try
            {
                var result = await worker.ResolveNamedSelection(intent, source, id, null, selected);
                if (!Allowed(current, result.Error) || result.Fingerprint is not { } digest || result.Rows is not { } rows) return;
                if (!worker.BindNamedSelection(intent, source, id, digest, rows))
                {
                    status.Text = "The scene changed. Review the selection and try again.";
                    return;
                }
                var nodes = rows.Select(row => row.Node).OrderBy(node => node.ToString(), StringComparer.Ordinal).ToArray();
                UpdateLibrary(new NamedSelectionStore(source).Write(listed.Revision, null, new(id, text, digest, nodes)), id);
                saved = true;
                status.Text = $"Saved {text}.";
            }
            finally { if (!saved) worker.ForgetNamedSelection(source, id); }
        });
        restore.Click += async (_, _) => await Work(async (intent, current) =>
        {
            if (scope is not { } source || library is not { } listed || Selected() is not { } set) return;
            var result = await worker.ResolveNamedSelection(intent, source, set.Id, set, []);
            if (!Allowed(current, result.Error) || result.Rows is not { } rows) return;
            if (Selected()?.Id != set.Id || new NamedSelectionStore(source).Read().Revision != listed.Revision ||
                rows.Any(row => !_hierarchyPathRows.TryGetValue(row.Node, out var live) ||
                    !ReferenceEquals(live.Incarnation, row.Identity) || !_hierarchyProjection.Visible(row.Node)) ||
                !worker.BindNamedSelection(intent, source, set.Id, set.Fingerprint, rows))
            {
                status.Text = "The list or its members changed. Refresh before restoring.";
                return;
            }
            ++_pickRequest;
            _selection.Set(rows.Select(row => row.Node));
            PublishSelection(scroll: false);
            ScheduleHierarchyScroll(_hierarchyPathRows[rows[0].Node], ++_hierarchyScrollIntent, focus: false,
                stillCurrent: () => ReferenceEquals(_worker, worker) && worker.MeshDocumentLifetime == intent.Lifetime);
            status.Text = $"Restored {rows.Count} nodes from {set.Name}.";
            ShowNavigationMessage(status.Text);
            window.Close();
        });
        rename.Click += async (_, _) => await Work(async (intent, current) =>
        {
            if (scope is not { } source || library is not { } listed || Selected() is not { } set) return;
            var text = NamedSelectionStore.ValidateName(name.Text ?? "");
            var result = await worker.ReadNamedSelectionScope(intent);
            if (!Allowed(current, result.Error)) return;
            if (result.Scope != source || Selected()?.Id != set.Id)
            {
                status.Text = "The scene or entry changed. Refresh before renaming.";
                return;
            }
            UpdateLibrary(new NamedSelectionStore(source).Write(listed.Revision, set.Id, set with { Name = text }), set.Id);
            status.Text = $"Renamed to {text}.";
        });
        delete.Click += (_, _) =>
        {
            if (NamedSelectionsProtected() || library is not { } listed || Selected() is not { } set) return;
            deleting = (set.Id, listed.Revision);
            status.Text = $"Delete {set.Name} from this local list?";
            UpdateButtons();
        };
        cancel.Click += (_, _) => { deleting = null; status.Text = ""; UpdateButtons(); };
        confirm.Click += async (_, _) => await Work(async (intent, current) =>
        {
            if (scope is not { } source || deleting is not { } target) return;
            var result = await worker.ReadNamedSelectionScope(intent);
            if (!Allowed(current, result.Error)) return;
            if (result.Scope != source || deleting != target)
            {
                status.Text = "The scene or entry changed. Refresh before deleting.";
                return;
            }
            UpdateLibrary(new NamedSelectionStore(source).Write(target.Revision, target.Id, null), null);
            worker.ForgetNamedSelection(source, target.Id);
            deleting = null;
            name.Text = "";
            status.Text = "Named selection deleted.";
        });
        window.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            window.Close();
            e.Handled = true;
        };
        window.Closed += (_, _) => _namedSelectionsWindow = null;
        UpdateButtons();
        window.Show(this);
        _ = Refresh();
    }
}
