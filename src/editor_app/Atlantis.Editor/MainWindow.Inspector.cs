using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay.Assets;
using Doc = Atlantis.Gameplay.Authoring;
using SceneAddress = Atlantis.Gameplay.Authoring.SceneAddress;
using SiblingDirection = Atlantis.Gameplay.Authoring.SiblingDirection;
using SiblingPlacement = Atlantis.Gameplay.Authoring.SiblingPlacement;
using PixelRect = Avalonia.PixelRect;  // the window's pixels; the model's PixelRect is the Viewport image's

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private void ClearBatchInspector()
    {
        _batchView = null;
        _batchDraft = null;
        _batchInputs.Clear();
        _batchButtons.Clear();
    }

    private void DiscardBatchDraft(BatchInspectorSnapshot snapshot)
    {
        if (!ReferenceEquals(_batchView, snapshot) || _batchDraft is not { } draft) return;
        _batchDraft = null;
        string path = draft.Field.Field.Path;
        if (!_batchInputs.TryGetValue(path, out TextBox? input)) return;
        _resettingBatchInput = true;
        try
        {
            input.Text = snapshot.Fields.FirstOrDefault(field => field.Field.Path == path)?.Field.Text ?? "";
        }
        finally { _resettingBatchInput = false; }
    }

    private void OnBatchInspectorChanged(BatchInspectorSnapshot snapshot)
    {
        if (_selection.Nodes.Count < 2 || snapshot.SelectionGeneration != _selection.Generation ||
            snapshot.Lifetime != _meshDocumentLifetime) return;
        if (_batchDraft is { } draft && snapshot.Revision is not null)
        {
            var fresh = snapshot.Fields.FirstOrDefault(field => field.Field.Path == draft.Field.Field.Path);
            if (fresh is null || !fresh.Field.Editable || !fresh.Targets.SequenceEqual(draft.Field.Targets))
            {
                _batchDraft = null;
                _editLine.Text = "The property changed elsewhere. Review the new values before editing.";
            }
        }
        _batchView = snapshot;
        BuildBatchInspector(snapshot);
    }

    private void BuildBatchInspector(BatchInspectorSnapshot snapshot)
    {
        var focused = _batchInputs.FirstOrDefault(pair => pair.Value.IsFocused);
        int caret = focused.Value?.CaretIndex ?? 0;
        _batchInputs.Clear();
        _batchButtons.Clear();
        _inspectorStructureButtons.Clear();
        _nameBox = null;
        _inspectorShown = _inspectorDeferred = null;
        _refreshReferenceLabels.Clear();
        _inspectorPanel.Children.Clear();
        _invalidatedInput = null;
        _inspectorPanel.Children.Add(EditorVisuals.Heading($"{snapshot.Count} selected nodes", 17));
        _hiddenBatchStatus.IsVisible = HasHiddenSelection();
        _inspectorPanel.Children.Add(_hiddenBatchStatus);
        if (snapshot.Notice is string note)
        {
            _inspectorPanel.Children.Add(EditorVisuals.Secondary(note));
            if (snapshot.Revision is null)
            {
                var refresh = new Button { Content = "Refresh properties" };
                refresh.Click += (_, _) => _worker?.RefreshInspector();
                _inspectorPanel.Children.Add(refresh);
            }
        }
        foreach (var component in snapshot.Fields.GroupBy(field => field.Field.ComponentName))
        {
            _inspectorPanel.Children.Add(EditorVisuals.Heading(component.Key, 14));
            foreach (CommonInspectorField field in component)
            {
                InspectorField definition = field.Field;
                string display = field.State switch
                {
                    CommonValueState.Mixed => "Mixed values",
                    CommonValueState.Absent => "Absent",
                    CommonValueState.Unavailable => "Unavailable",
                    _ => definition.Text
                };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("104,*,Auto"), Margin = new Thickness(0, 2) };
                row.Children.Add(EditorVisuals.Ellipsis(definition.Label));
                _inspectorPanel.Children.Add(row);
                if (!snapshot.Writable || !definition.Editable)
                {
                    var value = EditorVisuals.Ellipsis(display);
                    Grid.SetColumn(value, 1);
                    row.Children.Add(value);
                    continue;
                }

                var box = new TextBox
                {
                    Text = _batchDraft is { } saved && saved.Field.Field.Path == definition.Path ? saved.Text : definition.Text,
                    PlaceholderText = field.State == CommonValueState.Mixed ? display : ""
                };
                box.Classes.Add("workspace-input");
                if (definition.Control is FieldControl.Float or FieldControl.Float3 or FieldControl.Float4)
                    box.Classes.Add("mono-input");
                _batchInputs[definition.Path] = box;
                AutomationProperties.SetName(box, definition.Path);
                var set = new Button
                {
                    Content = "Set",
                    MinWidth = 26,
                    MinHeight = 26,
                    Width = 26,
                    Height = 26,
                    Padding = new Thickness(2),
                    Margin = new Thickness(4, 0, 0, 0),
                };
                EditorVisuals.WorkspaceGlyph(set, EditorVisuals.Check, "");
                AutomationProperties.SetName(set, "Set " + definition.Path);
                ToolTip.SetTip(set, "Apply " + definition.Label + " (Enter)");
                Grid.SetColumn(box, 1);
                Grid.SetColumn(set, 2);
                row.Children.Add(box);
                row.Children.Add(set);
                bool ReadValue(out PropertyValue value) => InspectorModel.TryParse(definition, box.Text ?? "", out value, out _);
                void UpdateSet() => set.IsEnabled = box.IsEnabled && !box.IsReadOnly && !HasHiddenSelection() && ReadValue(out _);
                _batchButtons.Add(UpdateSet);
                UpdateSet();
                box.LostFocus += (_, _) =>
                {
                    if (_batchDraft is { } pending && pending.Field.Field.Path == definition.Path && set.IsEnabled)
                        Submit();
                };
                box.PropertyChanged += (sender, change) =>
                {
                    if (change.Property == TextBox.IsReadOnlyProperty)
                    {
                        UpdateSet();
                        return;
                    }
                    if (change.Property != TextBox.TextProperty || box.IsReadOnly) return;
                    UpdateSet();
                    if (_resettingBatchInput || !ReferenceEquals(_batchView, snapshot)) return;
                    if (_batchDraft is { } previous && previous.Field.Field.Path != definition.Path)
                        DiscardBatchDraft(snapshot);
                    string text = box.Text ?? "";
                    CancelAlignment("Finish the current draft before aligning.");
                    _batchDraft = (snapshot, field, text);
                    if (text != definition.Text) _assetDrag?.Cancel();
                    ShowDocumentState(_documentState);
                };
                void Submit()
                {
                    if (!set.IsEnabled || box.IsReadOnly || HasHiddenSelection() ||
                        !ReferenceEquals(_batchView, snapshot) || !ReadValue(out PropertyValue value)) return;
                    var basis = _batchDraft is { } current && current.Field.Field.Path == definition.Path
                        ? (current.View, current.Field) : (snapshot, field);
                    if (_worker?.CommitBatch(basis.Item1, basis.Item2, value) == true)
                    {
                        _batchDraft = null;
                        ShowDocumentState(_documentState);
                        set.IsEnabled = false;
                        box.IsEnabled = false;
                    }
                    else _editLine.Text = "Batch editing is busy or the selection changed. Refresh and retry.";
                }
                set.Click += (_, _) => Submit();
                box.KeyDown += (_, e) =>
                {
                    if (box.IsReadOnly) return;
                    if (e.Key == Key.Enter) { Submit(); e.Handled = true; }
                    if (e.Key == Key.Escape)
                    {
                        DiscardBatchDraft(snapshot);
                        e.Handled = true;
                    }
                };
            }
        }
        if (focused.Key is string path && _batchInputs.TryGetValue(path, out TextBox? next))
        {
            next.Focus();
            next.CaretIndex = Math.Min(caret, next.Text?.Length ?? 0);
        }
    }

    private void OnInspectorChanged(InspectorSnapshot snapshot)
    {
        if (_selection.Nodes.Count > 1 || snapshot.Subject != _selection.Node) return;
        if (_referenceBusy) return; // the worker owns the captured target; refresh after settlement/cancel
        if (_axisScrub is { Scrub.IsDragging: true } scrub)
        {
            if (snapshot.Subject == scrub.Subject)
            {
                _inspectorDeferred = snapshot;
                return;
            }
            CancelAxisScrub();
        }
        if (_leaveInProgress && _leaveInput is not null && !_leaveInputStale)
        {
            _inspectorDeferred = snapshot;
            return;
        }
        // An observed external rename cancels a name draft immediately. Other
        // field refreshes retain the existing deferral while a user is typing.
        if (_nameBox?.IsFocused == true && _inspectorShown is InspectorSnapshot shown &&
            (snapshot.Subject != shown.Subject || snapshot.Name != shown.Name))
        {
            BuildInspector(snapshot);
            return;
        }
        var active = _menuFocus?.Origin ?? FocusManager?.GetFocusedElement();
        if ((_selectionBack.IsKeyboardFocusWithin || _selectionForward.IsKeyboardFocusWithin) && _sceneInput?.Box is { } draft)
            active = draft;
        if (_inspectorShown is not null && snapshot.Subject == _inspectorShown.Subject && active is TextBox focused &&
            !ReferenceEquals(focused, _invalidatedInput) && _inspectorPanel.GetVisualDescendants().Contains(focused))
        {
            _inspectorDeferred = snapshot;
            return;
        }
        BuildInspector(snapshot);
    }

    private void BuildInspector(InspectorSnapshot snapshot)
    {
        if (_axisScrub is not null) CancelAxisScrub(restorePreview: false);
        CancelScalarScrub();
        if (_activeInspectorFlyout?.IsOpen == true) _activeInspectorFlyout.Hide();
        _activeInspectorFlyout = null;
        if (!_leaveInProgress) _sceneInput = null;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var focusedAddress = focused is Button { Tag: "asset chooser", DataContext: SceneAddress address }
            ? address : (SceneAddress?)null;
        _inspectorShown = snapshot;
        _inspectorDeferred = null;
        _nameBox = null;
        _refreshReferenceLabels.Clear();
        _inspectorPanel.Children.Clear();
        _inspectorStructureButtons.Clear();
        _invalidatedInput = null;
        if (snapshot.Subject is not EntityGuid subject)
        {
            _inspectorPanel.Children.Add(new TextBlock { Text = "Select a node in the Hierarchy.", Opacity = 0.6 });
            return;
        }
        var (headerIcon, headerTint) = NodeTypeGlyph(subject);
        // Spec 0201 R3: unified Node Identity Card matching HTML mockup (single editable name box,
        // quick action icons, compact parent-path + component-count footer, and tucked Node details disclosure).
        var nameBox = new TextBox
        {
            Text = snapshot.Name,
            PlaceholderText = "Unnamed",
            MinWidth = 60,
            Height = 28,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        nameBox.Classes.Add("workspace-input");
        _nameBox = nameBox;
        TrackSceneInput(nameBox, "Name", null, null, () => snapshot.Name ?? "");
        AutomationProperties.SetName(nameBox, "Node name");
        nameBox.KeyDown += (_, e) =>
        {
            if (nameBox.IsReadOnly) return;
            if (e.Key == Key.Enter)
            {
                string name = nameBox.Text ?? "";
                if (name != snapshot.Name) _worker?.CommitName(subject, snapshot.Name, name);
                _sceneInput = null;
                nameBox.Text = snapshot.Name;
                Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                nameBox.Text = snapshot.Name;
                Focus();
                e.Handled = true;
            }
        };
        nameBox.LostFocus += (_, _) =>
        {
            if (MovingFocusToNavigation()) return;
            DeferInspectorBlur(nameBox, () =>
            {
                if (!nameBox.IsReadOnly) nameBox.Text = snapshot.Name;
                if (_inspectorDeferred is InspectorSnapshot waiting) BuildInspector(waiting);
            });
        };

        Button IdentityIconAction(string icon, string label, Action run, IBrush? tint = null)
        {
            var btn = new Button
            {
                Focusable = false,
                MinWidth = 24, MinHeight = 24, Width = 24, Height = 24,
                Padding = new Thickness(2),
                Content = EditorVisuals.WorkspaceIcon(icon, tint ?? EditorVisuals.Muted, 13),
            };
            btn.Classes.Add("workspace-command");
            AutomationProperties.SetName(btn, label);
            ToolTip.SetTip(btn, label);
            btn.Click += (_, _) => run();
            return btn;
        }
        var idActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                IdentityIconAction(EditorVisuals.FocusSelection, "Focus node (F)", () => NavigateViewport(new[] { subject })),
                IdentityIconAction(EditorVisuals.Duplicate, "Duplicate node (Ctrl+D)", DuplicateSelectedSubtree),
                IdentityIconAction(EditorVisuals.Copy, "Copy node GUID", async () =>
                {
                    if (Clipboard is { } clipboard) await clipboard.SetTextAsync(subject.ToString());
                }),
                IdentityIconAction(EditorVisuals.Trash, "Delete node (Del)", () => { DestroySelectedSubtrees(); }, EditorVisuals.Error),
            },
        };
        var badgeSmall = new Border
        {
            Width = 28,
            Height = 28,
            Background = headerTint == EditorVisuals.TypeCamera ? EditorVisuals.TypeCameraSoft
                : headerTint == EditorVisuals.TypeLight ? EditorVisuals.TypeLightSoft
                : EditorVisuals.TypeMeshSoft,
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = EditorVisuals.WorkspaceIcon(headerIcon, headerTint, 14.5),
        };
        var idTop = EditorVisuals.Columns("Auto,*,Auto", badgeSmall, nameBox, idActions);

        var parentSummary = _inspectorParentSummary = EditorVisuals.Ellipsis("");
        parentSummary.FontSize = 11;
        parentSummary.Foreground = EditorVisuals.Subtle;
        parentSummary.VerticalAlignment = VerticalAlignment.Center;
        _inspectorParentPath = EditorVisuals.Details("");
        _inspectorParentPath.FontSize = 11;
        _inspectorParentPath.Foreground = EditorVisuals.Subtle;
        AutomationProperties.SetName(_inspectorParentPath, "Parent path");
        RefreshInspectorParentPath();
        var compCount = new TextBlock
        {
            Text = snapshot.Components.Count == 1 ? "1 component" : $"{snapshot.Components.Count} components",
            FontFamily = EditorVisuals.MonoFont,
            FontSize = 11,
            Foreground = EditorVisuals.Subtle,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var idMeta = EditorVisuals.Columns("*,Auto", parentSummary, compCount);
        idMeta.Margin = new Thickness(0, 6, 0, 0);

        var nodeCopyPath = ReferenceCopyButton("Copy path", "node", () => _inspectorParentPath?.Text ?? "");
        var nodeCopyGuid = ReferenceCopyButton("Copy GUID", "node", () => subject.ToString());
        var guidDetails = EditorVisuals.Details(subject.ToString());
        guidDetails.FontFamily = EditorVisuals.MonoFont;
        guidDetails.FontSize = 11;
        var nodeDetailsCard = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 5),
            Margin = new Thickness(0, 4, 0, 0),
            Child = EditorVisuals.Stack(4,
                EditorVisuals.Columns("*,Auto", _inspectorParentPath, nodeCopyPath),
                EditorVisuals.Columns("*,Auto", guidDetails, nodeCopyGuid)),
        };
        var nodeDetails = EditorVisuals.Disclosure("Node details", nodeDetailsCard);
        nodeDetails.Classes.Add("inspector-disclosure");
        nodeDetails.Resources["ExpanderMinHeight"] = 20.0;
        nodeDetails.Resources["ExpanderHeaderPadding"] = new Thickness(0, 2, 0, 0);
        nodeDetails.Resources["ExpanderHeaderBackground"] = Brushes.Transparent;
        nodeDetails.Resources["ExpanderHeaderBackgroundPointerOver"] = Brushes.Transparent;
        nodeDetails.Resources["ExpanderHeaderBorderThickness"] = new Thickness(0);
        nodeDetails.Resources["ExpanderContentBackground"] = Brushes.Transparent;
        nodeDetails.Resources["ExpanderContentBorderThickness"] = new Thickness(0);
        nodeDetails.FontSize = 11;
        nodeDetails.Foreground = EditorVisuals.Subtle;
        nodeDetails.Margin = new Thickness(0, 2, 0, 0);

        var identityCard = new Border
        {
            Background = EditorVisuals.Card,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 9, 10, 7),
            Child = EditorVisuals.Stack(0, idTop, idMeta, nodeDetails),
        };
        _inspectorPanel.Children.Add(identityCard);
        if (_locatedMaterial is { } located && located.Hit.Entity == subject &&
            _worker?.MaterialBindingCurrent(located) == true)
            _inspectorPanel.Children.Add(BuildLocatedMaterial(located));
        if (_hierarchyRows.FirstOrDefault(row => row.Node == subject)?.PrefabOrigin is AssetGuid origin)
        {
            var source = EditorVisuals.Secondary("");
            void RefreshSource()
            {
                var status = _referenceSessionFailed ? PrefabSourceStatus.CatalogUnavailable : _assetBrowser.PrefabSource(origin);
                source.Text = $"Source Prefab {origin}" + (status switch
                {
                    PrefabSourceStatus.Pending => " (checking…)",
                    PrefabSourceStatus.Missing => " (missing from this Runtime)",
                    PrefabSourceStatus.CatalogUnavailable => " (catalog unavailable)",
                    _ => "",
                });
            }
            _inspectorPanel.Children.Add(source);
            var sync = new Button { Content = "Synchronize Instance…", IsVisible = _prefabSyncSupported };
            sync.Click += async (_, _) => await SynchronizeSelectedPrefab(subject, origin);
            _inspectorPanel.Children.Add(sync);
            _refreshReferenceLabels.Add(() =>
            {
                RefreshSource();
                sync.IsEnabled = _assetBrowser.PrefabSource(origin) == PrefabSourceStatus.Found &&
                    !_referenceSessionFailed && _selection.Nodes.Count == 1;
            });
            RefreshSource();
            if (_assetBrowser.State is "Not loaded" or "Disconnected") LoadAssets();
        }
        foreach (var (component, name) in snapshot.Components)
        {
            string componentName = name;
            bool collapsed = _collapsedComponents.Contains(componentName);
            var (componentIcon, componentTint) = EditorVisuals.ComponentVisual(componentName);
            var chevronHost = new Border
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0),
                Child = EditorVisuals.WorkspaceIcon(collapsed ? EditorVisuals.ChevronRight : EditorVisuals.Branch, EditorVisuals.Subtle, 11),
            };
            var collapseButton = new Button
            {
                Content = WorkspaceRow(chevronHost, EditorVisuals.WorkspaceIcon(componentIcon, componentTint, 13.5),
                    new TextBlock
                    {
                        Text = componentName,
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold,
                        Margin = new Thickness(6, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    }),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 30,
                Height = 32,
                Padding = new Thickness(8, 0),
            };
            collapseButton.Classes.Add("workspace-command");
            AutomationProperties.SetName(collapseButton, componentName + " component");

            var fields = snapshot.Fields.Where(f => f.Component == component).ToArray();
            var header = new DockPanel { Height = 32, Background = EditorVisuals.Header };
            if (componentName == "Transform")
            {
                var resetAll = new Button { Content = "Reset Transform" };
                var resetPos = new Button { Content = "Reset Position" };
                var resetRot = new Button { Content = "Reset Rotation" };
                var resetScale = new Button { Content = "Reset Scale" };
                var copyBtn = new Button { Content = "Copy Transform" };
                var pasteBtn = new Button { Content = "Paste Transform" };
                foreach (var (actionBtn, actionIcon) in new[]
                {
                    (resetAll, EditorVisuals.Reset), (resetPos, EditorVisuals.Reset),
                    (resetRot, EditorVisuals.Reset), (resetScale, EditorVisuals.Reset),
                    (copyBtn, EditorVisuals.Copy), (pasteBtn, EditorVisuals.Duplicate),
                })
                {
                    StyleMenuItem(actionBtn);
                    string actionLabel = actionBtn.Content?.ToString() ?? "";
                    actionBtn.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                        EditorVisuals.MenuRow(actionIcon, actionLabel));
                    AutomationProperties.SetName(actionBtn, actionLabel);
                }
                var menuPanel = EditorVisuals.Stack(2, resetAll, resetPos, resetRot, resetScale, new Separator(), copyBtn, pasteBtn);
                menuPanel.MinWidth = 164;
                var transformFlyout = new Flyout { Content = menuPanel, Placement = PlacementMode.BottomEdgeAlignedRight };
                void RefreshTransformMenu()
                {
                    LocalTransform? cur = CurrentInspectorTransform(snapshot);
                    bool canEdit = cur is not null && !PlaytestActive && !_leaveInProgress && !_recoveryDecision &&
                        CurrentSceneInput() is null && _axisScrub is null && !HasActiveSingleGizmo && _groupGrab is null &&
                        fields.All(f => f.Editable);
                    resetAll.IsEnabled = canEdit && cur!.Value != LocalTransform.Identity;
                    resetPos.IsEnabled = canEdit && cur!.Value.Position != Vector3.Zero;
                    resetRot.IsEnabled = canEdit && cur!.Value.EulerRadians != Vector3.Zero;
                    resetScale.IsEnabled = canEdit && cur!.Value.Scale != Vector3.One;
                    copyBtn.IsEnabled = cur is not null;
                    pasteBtn.IsEnabled = canEdit && _copiedTransform is LocalTransform copied && copied != cur!.Value;
                }
                transformFlyout.Opening += (_, _) =>
                {
                    _activeInspectorFlyout = transformFlyout;
                    RefreshTransformMenu();
                };
                transformFlyout.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_activeInspectorFlyout, transformFlyout)) _activeInspectorFlyout = null;
                };
                resetAll.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    _worker?.CommitTransform(subject, LocalTransform.Identity, "reset Transform");
                };
                resetPos.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    _worker?.CommitField(TransformAxisScrub.PositionPath, "0 0 0");
                };
                resetRot.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    _worker?.CommitField(TransformAxisScrub.RotationPath, "0 0 0");
                };
                resetScale.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    _worker?.CommitField(TransformAxisScrub.ScalePath, "1 1 1");
                };
                copyBtn.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    if (CurrentInspectorTransform(snapshot) is LocalTransform current)
                    {
                        _copiedTransform = current;
                        _editLine.Text = "Copied Transform.";
                    }
                };
                pasteBtn.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    if (_copiedTransform is LocalTransform copied)
                        _worker?.CommitTransform(subject, copied, "paste Transform");
                };
                var more = new Button
                {
                    Content = "⋯",
                    Flyout = transformFlyout,
                    MinHeight = 24, MinWidth = 24, Width = 26, Height = 26,
                    Padding = new Thickness(2),
                    Margin = new Thickness(0, 0, 4, 0),
                };
                EditorVisuals.WorkspaceGlyph(more, EditorVisuals.More, "");
                AutomationProperties.SetName(more, "Transform component actions");
                ToolTip.SetTip(more, "Transform actions");
                AddDocked(header, more, Dock.Right);
            }
            else
            {
                var remove = new Button { Content = "Remove" };
                remove.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.MenuRow(EditorVisuals.Trash, "Remove", null, EditorVisuals.Error));
                StyleMenuItem(remove);
                AutomationProperties.SetName(remove, "Remove " + componentName + " component");
                TypeId id = component;
                AddInspectorStructureButton(remove);
                var menuPanel = EditorVisuals.Stack(2, remove);
                menuPanel.MinWidth = 140;
                var menuFlyout = new Flyout { Content = menuPanel, Placement = PlacementMode.BottomEdgeAlignedRight };
                remove.Click += (_, _) =>
                {
                    menuFlyout.Hide();
                    if (!_hierarchyFilter.Active && SelectedReparentRow() is { } row && row.Node == subject)
                        _worker?.RemoveComponent(id, row);
                };
                var more = new Button
                {
                    Content = "⋯",
                    Flyout = menuFlyout,
                    MinHeight = 24, MinWidth = 24, Width = 26, Height = 26,
                    Padding = new Thickness(2),
                    Margin = new Thickness(0, 0, 4, 0),
                };
                EditorVisuals.WorkspaceGlyph(more, EditorVisuals.More, "");
                AutomationProperties.SetName(more, componentName + " component actions");
                ToolTip.SetTip(more, componentName + " actions");
                AddDocked(header, more, Dock.Right);
            }
            header.Children.Add(collapseButton);

            var body = new StackPanel { Spacing = 6 };
            ToggleButton? referenceDetails = fields.Any(InspectorModel.CanChooseAsset)
                ? new ToggleButton { Content = "Reference details" }
                : null;
            if (referenceDetails is not null)
            {
                referenceDetails.Classes.Add("inspector-link");
                referenceDetails.Margin = new Thickness(0, 2, 0, 0);
                void SyncRefToggle() => referenceDetails.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.WorkspaceLabel(referenceDetails.IsChecked == true ? EditorVisuals.Branch : EditorVisuals.ChevronRight,
                        "Reference details", EditorVisuals.Subtle, 11, 11.5));
                referenceDetails.IsCheckedChanged += (_, _) => SyncRefToggle();
                SyncRefToggle();
            }
            bool pointLight = fields.Any(f => f.Path == "Light.kind" && f.Text == "Point");
            foreach (InspectorField field in fields)
            {
                if (field.Path == "Light.castLocalShadow" && !pointLight ||
                    pointLight && field.Path is ("Light.shadowDepthOffset" or "Light.shadowWidth" or "Light.shadowPcf" or "Light.shadowCascadeDistance"))
                    continue;
                body.Children.Add(FieldRow(field, referenceDetails));
            }
            if (referenceDetails is not null) body.Children.Add(referenceDetails);

            var bodyWrap = new Border
            {
                Background = EditorVisuals.Card,
                BorderBrush = EditorVisuals.Line,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(10, 8, 10, 10),
                IsVisible = !collapsed,
                Child = body,
            };
            collapseButton.Click += (_, _) =>
            {
                bool nowCollapsed = _collapsedComponents.Add(componentName);
                if (!nowCollapsed) _collapsedComponents.Remove(componentName);
                bodyWrap.IsVisible = !nowCollapsed;
                chevronHost.Child = EditorVisuals.WorkspaceIcon(nowCollapsed ? EditorVisuals.ChevronRight : EditorVisuals.Branch,
                    EditorVisuals.Subtle, 11);
            };
            var card = new Border
            {
                Background = EditorVisuals.Header,
                BorderBrush = EditorVisuals.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = EditorVisuals.Stack(0, header, bodyWrap),
            };
            _inspectorPanel.Children.Add(card);
        }
        if (snapshot.Addable.Count > 0)
        {
            var menuItems = EditorVisuals.Stack(2);
            menuItems.MinWidth = 180;
            var addFlyout = new Flyout { Content = menuItems, Placement = PlacementMode.BottomEdgeAlignedLeft };
            foreach (var addable in snapshot.Addable)
            {
                TypeId addId = addable.Id;
                var (addIcon, addTint) = EditorVisuals.ComponentVisual(addable.Name);
                var item = new Button { Content = addable.Name };
                item.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.MenuRow(addIcon, addable.Name, null, addTint));
                StyleMenuItem(item);
                AutomationProperties.SetName(item, "Add " + addable.Name + " component");
                item.Click += (_, _) =>
                {
                    addFlyout.Hide();
                    if (!_hierarchyFilter.Active && SelectedReparentRow() is { } row && row.Node == subject)
                        _worker?.AddComponent(addId, row);
                };
                menuItems.Children.Add(item);
            }
            var addButton = new Button
            {
                Content = "Add component",
                Flyout = addFlyout,
                ContentTemplate = new FuncDataTemplate<string>((_, _) => WorkspaceRow(
                    EditorVisuals.WorkspaceIcon(EditorVisuals.Plus, null, 13.5),
                    new TextBlock { Text = "Add component", FontSize = 12, Margin = new Thickness(5, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center },
                    EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, EditorVisuals.Subtle, 11))),
            };
            addButton.Classes.Add("inspector-add-component");
            AutomationProperties.SetName(addButton, "Add component");
            AddInspectorStructureButton(addButton);
            _inspectorPanel.Children.Add(addButton);
        }
        AppendGameplayComponentsInspector(subject);
        if (_locateMaterialFocus is SceneAddress locatedField && locatedField.Node == subject)
        {
            _locateMaterialFocus = null;
            FocusReferenceLauncher(locatedField);
        }
        else if (focusedAddress is SceneAddress previous) FocusReferenceLauncher(previous);
    }

    private void FocusReferenceLauncher(SceneAddress address)
    {
        if (_referenceBusy || _referenceSessionFailed || _selection.Node != address.Node ||
            _inspectorShown?.Subject != address.Node) return;
        _inspectorPanel.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Tag as string == "asset chooser" &&
                b.DataContext is SceneAddress current && current == address)?.Focus();
    }

    private void UpdateReferenceButtons()
    {
        foreach (Button b in _inspectorPanel.GetVisualDescendants().OfType<Button>().Where(b => b.Tag as string == "asset chooser"))
            b.IsEnabled = !_referenceBusy && !_referenceSessionFailed;
    }

    private void BeginAssetReference(InspectorField field, Button launchControl, EntityGuid? sourceSubject,
        LocatedMaterialBinding? binding = null, AssetGuid? preferred = null)
    {
        var worker = _worker;
        if (_referenceBusy || _referenceSessionFailed || worker is null || _selection.Node is not EntityGuid node) return;
        if (sourceSubject != node || _inspectorShown?.Subject != node)
        { _editLine.Text = "choose asset refused: the Inspector target changed"; return; }
        _assetDrag?.Cancel();
        _referenceBusy = true; _referenceFocus = launchControl; long launch = ++_referenceLaunch;
        _inspectorDeferred = null;
        UpdateReferenceButtons();
        worker.CaptureAssetReference(node, field.Component, field.Field.Id, (target, error) =>
        {
            if (!ReferenceEquals(worker, _worker) || launch != _referenceLaunch)
            { if (target is not null) worker.CancelAssetReference(target.Request); return; }
            if (target is null) { _editLine.Text = error; FinishAssetReference(); return; }
            var chooser = new AssetReferencePickerWindow(worker, target, (listRequest, guid) =>
            {
                if (binding is not null)
                {
                    worker.CancelAssetReference(target.Request);
                    if (preferred != guid || _selection.Node != binding.Hit.Entity || CurrentSceneInput() is not null)
                    {
                        _editLine.Text = "The material binding or expected copy changed. Locate it again.";
                        FinishAssetReference();
                        return;
                    }
                    worker.ReplaceLocatedMaterial(binding, guid, _selection.Generation, notice =>
                    {
                        if (!ReferenceEquals(worker, _worker) || launch != _referenceLaunch) return;
                        _editLine.Text = notice;
                        FinishAssetReference();
                    });
                }
                else worker.ConfirmAssetReference(target.Request, listRequest, guid, () =>
                { if (ReferenceEquals(worker, _worker) && launch == _referenceLaunch) FinishAssetReference(); });
            }, () =>
            {
                worker.CancelAssetReference(target.Request);
                if (ReferenceEquals(worker, _worker) && launch == _referenceLaunch)
                { FinishAssetReference(); }
            }, preferred);
            _referenceWindow = chooser;
            chooser.PreviewInputsChanged += () => { if (ReferenceEquals(_referenceWindow, chooser)) SyncPreviewSelection(); };
            chooser.PreviewButton.Click += (_, _) => RequestPreview(withMaterial: true);
            chooser.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_referenceWindow, chooser)) return;
                _referenceWindow = null;
                SyncPreviewSelection();
            };
            SyncPreviewSelection();
            _ = chooser.ShowDialog(this);
        });
    }

    private void FinishAssetReference()
    {
        _referenceBusy = false; _inspectorDeferred = null;
        UpdateReferenceButtons();
        var worker = _worker; long launch = _referenceLaunch; var focus = _referenceFocus;
        Dispatcher.UIThread.Post(() =>
        {
            if (worker is null || !ReferenceEquals(worker, _worker) || launch != _referenceLaunch || _referenceSessionFailed) return;
            var manager = TopLevel.GetTopLevel(this)?.FocusManager;
            var focusBeforeRefresh = manager?.GetFocusedElement();
            focus?.Focus(); // return to the launcher, so an obsolete focused TextBox cannot defer the fresh snapshot
            _inspectorDeferred = null;
            worker.RefreshInspector(() =>
            {
                if (!ReferenceEquals(worker, _worker) || launch != _referenceLaunch ||
                    focus?.DataContext is not SceneAddress address) return;
                var current = manager?.GetFocusedElement();
                if (current is null || ReferenceEquals(current, this) || ReferenceEquals(current, focus) ||
                    ReferenceEquals(current, focusBeforeRefresh))
                    FocusReferenceLauncher(address);
            });
        });
    }

    private static bool IsTransformVector(InspectorField field) =>
        field.Control == FieldControl.Float3 && field.Path is
            "Transform.localPosition" or "Transform.localEulerAnglesRadians" or "Transform.localScale";

    private static TextBlock AxisHeading(string axis)
    {
        var text = EditorVisuals.Secondary(axis);
        text.TextAlignment = TextAlignment.Right;
        text.Margin = new Thickness(2, 0, 6, 0);
        return text;
    }

    private Control FieldRow(InspectorField field, ToggleButton? referenceDetails)
    {
        EntityGuid? sourceSubject = _inspectorShown?.Subject;
        bool vector = IsTransformVector(field);
        string name = field.Path switch
        {
            "Transform.localPosition" => "Position",
            "Transform.localEulerAnglesRadians" => "Rotation (rad)",
            "Transform.localScale" => "Scale",
            "Renderable.meshAsset" => "Mesh",
            "Renderable.materialAsset" => "Material",
            "Light.castLocalShadow" => "Cast Local Shadow",
            "Light.shadowDepthOffset" => "Shadow Depth Offset (m)",
            "Light.shadowWidth" => "Shadow Width (m)",
            "Light.shadowPcf" => "Directional Shadow PCF",
            "Light.shadowCascadeDistance" => "Shadow Cascade Distance (m)",
            "Renderable.planarReflection" => "Planar Reflection",
            "Camera.ambientOcclusion" => "Ambient Occlusion",
            "Camera.temporalAntialiasing" => "Temporal Antialiasing",
            "Camera.screenSpaceDiffuseGi" => "Screen-Space Indirect Light",
            "Camera.lookLutAsset" => "3D Look LUT",
            "Camera.lookLutStrength" => "3D Look LUT Strength",
            "Camera.depthOfField.mode" => "Depth of Field",
            "Camera.depthOfField.focusDistance" => "Focus Distance (m)",
            "Camera.depthOfField.farTransition" => "Far Transition (1/m)",
            "Camera.depthOfField.farBlurRadius" => "Far Blur Radius (px at 343h)",
            "Camera.shadowGrade.mode" => "Shadow Grade",
            "Camera.shadowGrade.strength" => "Grade Strength",
            "Camera.shadowGrade.lower" => "Grade Lower Y",
            "Camera.shadowGrade.upper" => "Grade Upper Y",
            _ => field.Label,
        };
        var label = EditorVisuals.Secondary(name);
        label.VerticalAlignment = VerticalAlignment.Center;
        if (field.Path == "Camera.depthOfField.farTransition")
            ToolTip.SetTip(label, "Larger values spread the onset of far blur over a broader range.");
        bool isAssetRef = InspectorModel.CanChooseAsset(field) && referenceDetails is not null;
        var row = isAssetRef
            ? new Grid { ColumnDefinitions = new ColumnDefinitions("104,*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto") }
            : EditorVisuals.Columns(vector ? "90,*" : "104,*,Auto,Auto", label);
        row.Tag = field.Path;
        if (isAssetRef)
        {
            label.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(label, 0);
            Grid.SetColumn(label, 0);
            row.Children.Add(label);
        }
        Control editor;
        if (field.Path is "Light.castLocalShadow" or "Renderable.planarReflection" or "Camera.shadowGrade.mode" or "Camera.ambientOcclusion" or "Camera.temporalAntialiasing" or "Camera.screenSpaceDiffuseGi" or "Camera.depthOfField.mode")
        {
            var check = new CheckBox
            {
                IsChecked = field.Text == "On",
                IsEnabled = field.Editable,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            check.Classes.Add("editor-switch");
            AutomationProperties.SetName(check, name);
            check.Click += (_, _) => _worker?.CommitField(field.Path, check.IsChecked == true ? "On" : "Off");
            editor = check;
        }
        else if (field.Control == FieldControl.Enum && field.Editable)
        {
            var combo = new ComboBox { ItemsSource = field.Choices.Select(c => c.Name).ToList(), SelectedItem = field.Text, HorizontalAlignment = HorizontalAlignment.Stretch };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is string chosen && chosen != field.Text) _worker?.CommitField(field.Path, chosen);
            };
            editor = combo;
        }
        else
        {
            var box = new TextBox { Text = field.Text, IsReadOnly = !field.Editable, MinWidth = 0 };
            box.Classes.Add("workspace-input");
            if (field.Control is FieldControl.Float or FieldControl.Float3 or FieldControl.Float4)
                box.Classes.Add("mono-input");
            if (field.Optional && !field.Present) box.PlaceholderText = "(absent)";
            if (vector)
                AutomationProperties.SetName(box, name + ", X Y Z");
            string original = field.Text;
            if (field.Editable) TrackSceneInput(box, field.Path, field.Component, field.Field.Id, () => original);
            void ReplaceDraft() { box.Text = field.Text; original = field.Text; }
            if (isAssetRef)
            {
                var choose = new Button
                {
                    Content = "Choose…", Tag = "asset chooser",
                    IsEnabled = !_referenceBusy && !_referenceSessionFailed,
                    MinHeight = 24, MinWidth = 24, Width = 24, Height = 24, Padding = new Thickness(2),
                };
                EditorVisuals.WorkspaceGlyph(choose, EditorVisuals.FolderOpen, "");
                AutomationProperties.SetName(choose, "Choose " + name);
                ToolTip.SetTip(choose, "Choose " + name);
                if (sourceSubject is EntityGuid subject)
                    choose.DataContext = new SceneAddress(subject, field.Component, field.Field.Id);
                // The ancestor tunnel runs before Button's class focus handler.
                row.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
                {
                    if (e.Source is Visual source && (ReferenceEquals(source, choose) || source.GetVisualAncestors().Contains(choose)) &&
                        e.GetCurrentPoint(choose).Properties.IsLeftButtonPressed) ReplaceDraft();
                }, RoutingStrategies.Tunnel);
                choose.Click += (_, _) => BeginAssetReference(field, choose, sourceSubject);
                box.KeyDown += (_, e) =>
                { if (e.Key == Key.F4 && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; ReplaceDraft(); BeginAssetReference(field, choose, sourceSubject); } };

                Button? inlineClear = null;
                if (field.Optional && field.Present && field.Editable)
                {
                    inlineClear = new Button
                    {
                        Content = "Clear", Tag = "clear field",
                        MinHeight = 24, MinWidth = 24, Width = 24, Height = 24, Padding = new Thickness(2),
                    };
                    EditorVisuals.WorkspaceGlyph(inlineClear, EditorVisuals.Clear, "");
                    AutomationProperties.SetName(inlineClear, "Clear " + name);
                    ToolTip.SetTip(inlineClear, "Clear " + name);
                    inlineClear.Click += (_, _) => _worker?.ClearField(field.Path);
                }

                var value = EditorVisuals.Ellipsis("");
                value.FontSize = 12;
                value.Margin = new Thickness(6, 0, 4, 0);
                var sourcePath = EditorVisuals.Details("");
                var copyPath = ReferenceCopyButton("Copy path", name, () => sourcePath.Text ?? "");
                var copyGuid = ReferenceCopyButton("Copy GUID", name, () => field.Present ? field.Text : "");
                copyGuid.IsEnabled = field.Present;
                var pathDetails = EditorVisuals.Columns("*,Auto", sourcePath, copyPath);
                pathDetails.Margin = new Thickness(0, 4, 0, 2);

                var (refIcon, refTint) = name == "Mesh" ? (EditorVisuals.Cube, EditorVisuals.TypeMesh) :
                    name == "Material" ? (EditorVisuals.Material, EditorVisuals.TypeMaterial) : (EditorVisuals.File, EditorVisuals.Muted);
                Button? editMat = BuildInlineEditMaterialButton(field, sourceSubject);
                var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
                if (editMat is not null) trailing.Children.Add(editMat);
                trailing.Children.Add(choose);
                if (inlineClear is not null) trailing.Children.Add(inlineClear);
                var wellCols = EditorVisuals.Columns("Auto,*,Auto", EditorVisuals.WorkspaceIcon(refIcon, refTint, 13.5), value, trailing);
                var valueWell = new Border
                {
                    Height = 28,
                    Background = EditorVisuals.Inset,
                    BorderBrush = EditorVisuals.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 0, 3, 0),
                    Child = wellCols,
                };
                Grid.SetRow(valueWell, 0);
                Grid.SetColumn(valueWell, 1);
                Grid.SetColumnSpan(valueWell, 2);
                row.Children.Add(valueWell);

                Grid.SetRow(pathDetails, 1);
                Grid.SetColumn(pathDetails, 0);
                Grid.SetColumnSpan(pathDetails, 3);
                row.Children.Add(pathDetails);

                Grid.SetRow(box, 2);
                Grid.SetColumn(box, 0);
                Grid.SetColumnSpan(box, 2);
                box.Margin = new Thickness(0, 2, 4, 0);
                Grid.SetRow(copyGuid, 2);
                Grid.SetColumn(copyGuid, 2);
                row.Children.Add(copyGuid);

                void ReferenceLabel()
                {
                    AssetSummary? asset = field.Value is PropertyValue v && v.TryGetAsset(out AssetGuid guid)
                        ? _assetBrowser.Items.FirstOrDefault(a => a.Guid == guid)
                        : null;
                    value.Text = asset is not null ? EditorVisuals.AssetName(asset) :
                        field.Present ? "Asset " + field.Text.Split('-')[0] : "(absent)";
                    ToolTip.SetTip(valueWell, asset is not null ? asset.Source + "\n" + field.Text : field.Text);
                    sourcePath.Text = asset?.Source ?? "";
                    pathDetails.IsVisible = referenceDetails!.IsChecked == true && asset is not null;
                    copyPath.IsEnabled = asset is not null;
                }

                _refreshReferenceLabels.Add(ReferenceLabel);
                void DetailsChanged()
                {
                    box.IsVisible = copyGuid.IsVisible = referenceDetails!.IsChecked == true;
                    ReferenceLabel();
                }

                referenceDetails!.IsCheckedChanged += (_, _) => DetailsChanged();
                DetailsChanged();
                AutomationProperties.SetName(box, name + " GUID");
            }
            void Commit()
            {
                if (box.IsReadOnly || !field.Editable || (box.Text ?? "") == original) return;
                original = box.Text ?? "";
                if (ReferenceEquals(_sceneInput?.Box, box)) _sceneInput = null;
                if (_worker is { } worker)
                {
                    ++_pendingSceneFieldEdits;
                    long lifetime = worker.MeshDocumentLifetime;
                    worker.CommitField(field.Path, original, () =>
                    {
                        if (ReferenceEquals(_worker, worker) && lifetime == worker.MeshDocumentLifetime && _pendingSceneFieldEdits > 0)
                            --_pendingSceneFieldEdits;
                    });
                }
                ShowDocumentState(_documentState);
            }
            box.KeyDown += (_, e) =>
            {
                if (box.IsReadOnly) return;
                if (e.Key == Key.Enter) Commit();
                if (e.Key == Key.Escape) box.Text = original;
            };
            box.LostFocus += (_, _) =>
            {
                if (MovingFocusToNavigation()) return;
                DeferInspectorBlur(box, () =>
                {
                    Commit();
                    if (_inspectorDeferred is InspectorSnapshot waiting) BuildInspector(waiting);
                });
            };
            if (vector)
            {
                var axisColors = new[] { EditorVisuals.AxisXTag, EditorVisuals.AxisYTag, EditorVisuals.AxisZTag };
                var axisLetters = new[] { "X", "Y", "Z" };
                var valueLabels = new TextBlock[3];
                var axisCells = new Border[3];
                for (int i = 0; i < 3; ++i)
                {
                    var letter = new TextBlock
                    {
                        Text = axisLetters[i],
                        FontFamily = EditorVisuals.MonoFont,
                        FontSize = 10.5,
                        FontWeight = FontWeight.Bold,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var tag = new Border
                    {
                        Width = 19,
                        Background = axisColors[i],
                        Cursor = field.Editable ? new Cursor(StandardCursorType.SizeWestEast) : new Cursor(StandardCursorType.Arrow),
                        Child = letter,
                    };
                    AutomationProperties.SetName(tag, $"{name} {axisLetters[i]} scrub");
                    ToolTip.SetTip(tag, field.Editable ? $"Drag to scrub {axisLetters[i]} (Shift: fine, Ctrl: snap)" : axisLetters[i]);
                    var valText = new TextBlock
                    {
                        FontFamily = EditorVisuals.MonoFont,
                        FontSize = 11.5,
                        Foreground = EditorVisuals.Ink,
                        TextAlignment = TextAlignment.Right,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Padding = new Thickness(3, 0, 5, 0),
                    };
                    valueLabels[i] = valText;
                    var cell = new Border
                    {
                        Height = 26,
                        Background = EditorVisuals.Inset,
                        BorderBrush = EditorVisuals.Line,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(5),
                        ClipToBounds = true,
                        Cursor = new Cursor(StandardCursorType.Ibeam),
                        Child = EditorVisuals.Columns("Auto,*", tag, valText),
                    };
                    int axisIndex = i;
                    tag.PointerPressed += (_, e) =>
                    {
                        var props = e.GetCurrentPoint(tag).Properties;
                        if (props.IsRightButtonPressed && _axisScrub is { Scrub.IsDragging: true })
                        {
                            CancelAxisScrub();
                            e.Handled = true;
                            return;
                        }
                        if (!props.IsLeftButtonPressed) return;
                        if (!field.Editable || PlaytestActive || _leaveInProgress || _recoveryDecision ||
                            CurrentSceneInput() is not null || HasActiveSingleGizmo || _groupGrab is not null ||
                            sourceSubject is not EntityGuid subject ||
                            CurrentInspectorTransform(_inspectorShown) is not LocalTransform startLocal)
                        {
                            box.Focus();
                            box.SelectAll();
                            e.Handled = true;
                            return;
                        }
                        var scrub = new TransformAxisScrub(field.Path, axisIndex, startLocal, e.GetPosition(this).X);
                        e.Pointer.Capture(tag);
                        void DisplayVec(Vector3 vec)
                        {
                            string formatted = InspectorModel.FormatVec3(vec);
                            var formattedAxes = WorkspacePresentation.FormatVectorAxes(formatted);
                            for (int k = 0; k < 3; ++k)
                            {
                                valueLabels[k].Text = formattedAxes[k].Display;
                                ToolTip.SetTip(axisCells[k], $"{axisLetters[k]}: {formattedAxes[k].Full}");
                            }
                            ToolTip.SetTip(box, formatted);
                        }
                        void CommitScrub()
                        {
                            box.Text = InspectorModel.FormatVec3(scrub.CurrentVector);
                            Commit();
                        }
                        _axisScrub = new ActiveAxisScrub(subject, scrub, tag, e.Pointer, DisplayVec, CommitScrub);
                        e.Handled = true;
                    };
                    tag.PointerMoved += (_, e) =>
                    {
                        if (_axisScrub is not { } active || !ReferenceEquals(active.TagControl, tag)) return;
                        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                        {
                            CancelAxisScrub();
                            e.Handled = true;
                            return;
                        }
                        bool fine = (e.KeyModifiers & KeyModifiers.Shift) != 0;
                        bool snap = (e.KeyModifiers & KeyModifiers.Control) != 0;
                        var update = active.Scrub.Update(e.GetPosition(this).X, fine, snap, _snapSettings);
                        if (active.Scrub.IsDragging)
                        {
                            active.Display(update.Vector);
                            if (update.Activated || update.Changed)
                                _worker?.PreviewLocalTransform(active.Subject, update.Local, _meshDocumentLifetime);
                        }
                        e.Handled = true;
                    };
                    tag.PointerReleased += (_, e) =>
                    {
                        if (_axisScrub is not { } active || !ReferenceEquals(active.TagControl, tag)) return;
                        e.Handled = true;
                        _axisScrub = null;
                        active.Pointer?.Capture(null);
                        if (!active.Scrub.IsDragging)
                        {
                            box.Focus();
                            box.SelectAll();
                            if (_inspectorDeferred is InspectorSnapshot pendingClick) BuildInspector(pendingClick);
                            return;
                        }
                        if (active.Scrub.HasChangedFromStart)
                        {
                            _worker?.CancelLocalTransformPreview(restore: false);
                            active.CommitText();
                        }
                        else
                        {
                            active.Display(active.Scrub.StartVector);
                            _worker?.CancelLocalTransformPreview(restore: true);
                        }
                        if (_inspectorDeferred is InspectorSnapshot deferred) BuildInspector(deferred);
                    };
                    tag.PointerCaptureLost += (_, _) =>
                    {
                        if (_axisScrub is { } active && ReferenceEquals(active.TagControl, tag)) CancelAxisScrub();
                    };
                    cell.PointerPressed += (_, e) =>
                    {
                        if (!e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed) return;
                        box.Focus();
                        box.SelectAll();
                        e.Handled = true;
                    };
                    axisCells[i] = cell;
                }
                var summary = EditorVisuals.Columns("*,*,*", axisCells);
                summary.ColumnSpacing = 5;
                void ShowVector()
                {
                    string text = InspectorModel.TryParse(field, box.Text ?? "", out PropertyValue value, out _)
                        ? InspectorModel.Format(field, value) : field.Text;
                    var axes = WorkspacePresentation.FormatVectorAxes(text);
                    for (int axis = 0; axis < 3; ++axis)
                    {
                        valueLabels[axis].Text = axes[axis].Display;
                        ToolTip.SetTip(axisCells[axis], $"{axisLetters[axis]}: {axes[axis].Full}");
                    }
                    ToolTip.SetTip(box, text);
                    summary.IsVisible = !box.IsFocused;
                    box.Opacity = box.IsFocused ? 1 : 0;
                }

                box.GotFocus += (_, _) => ShowVector();
                box.LostFocus += (_, _) => ShowVector();
                ShowVector();
                var layer = new Grid { Children = { box, summary } };
                editor = layer;
            }
            else if (InspectorColor.IsColorField(field))
            {
                AutomationProperties.SetName(box, name);
                Vector3 ReadColor() => InspectorModel.TryParse(field, box.Text ?? "", out PropertyValue pv, out _) &&
                    pv.TryGetVec3(out Vector3 vec)
                    ? vec
                    : field.Value is PropertyValue fv && fv.TryGetVec3(out Vector3 fallback) ? fallback : Vector3.One;

                var swatch = new Button
                {
                    MinWidth = 24, Width = 24, MinHeight = 24, Height = 24,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    BorderBrush = EditorVisuals.LineStrong,
                    IsEnabled = field.Editable,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(swatch, name + " color swatch");
                void SyncSwatch()
                {
                    Vector3 lin = ReadColor();
                    var (r, g, b) = InspectorColor.ToPreviewSrgb(lin);
                    swatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
                    ToolTip.SetTip(swatch, $"{name}: {InspectorColor.ToHex(lin)} (click to edit)");
                }
                SyncSwatch();
                box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) SyncSwatch(); };

                var previewBar = new Border
                {
                    Height = 28,
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1),
                    BorderBrush = EditorVisuals.LineStrong,
                };
                var hdrNote = EditorVisuals.Secondary("HDR (>1.0) values shown clamped in sliders");
                hdrNote.FontSize = 11;
                hdrNote.IsVisible = false;

                Slider MakeSlider(string channel) => new()
                {
                    Minimum = 0.0, Maximum = 1.0, SmallChange = 0.01, LargeChange = 0.1,
                    VerticalAlignment = VerticalAlignment.Center,
                    [AutomationProperties.NameProperty] = $"{name} {channel} slider",
                };
                var sliderR = MakeSlider("R");
                var sliderG = MakeSlider("G");
                var sliderB = MakeSlider("B");
                var readR = EditorVisuals.Details("1.000");
                var readG = EditorVisuals.Details("1.000");
                var readB = EditorVisuals.Details("1.000");
                readR.Width = readG.Width = readB.Width = 42;
                readR.TextAlignment = readG.TextAlignment = readB.TextAlignment = TextAlignment.Right;

                var hexBox = new TextBox { MaxLength = 7, MinWidth = 90 };
                hexBox.Classes.Add("workspace-input");
                AutomationProperties.SetName(hexBox, name + " hex");
                var hexError = EditorVisuals.Secondary("");
                hexError.Foreground = EditorVisuals.Error;
                hexError.FontSize = 11;
                hexError.IsVisible = false;

                var cancelBtn = new Button { Content = "Cancel" };
                cancelBtn.Classes.Add("workspace-command");
                var applyBtn = new Button { Content = "Apply" };
                applyBtn.Classes.Add("workspace-command");
                applyBtn.Classes.Add("workspace-primary");
                AutomationProperties.SetName(applyBtn, "Apply " + name + " color");

                Grid SliderRow(string ch, IBrush accent, Slider slider, TextBlock readout)
                {
                    var lbl = new TextBlock
                    {
                        Text = ch, FontWeight = FontWeight.SemiBold, Foreground = accent,
                        Width = 14, VerticalAlignment = VerticalAlignment.Center,
                    };
                    var g = EditorVisuals.Columns("Auto,*,Auto", lbl, slider, readout);
                    g.ColumnSpacing = 6;
                    return g;
                }

                var hexRow = EditorVisuals.Columns("36,*", EditorVisuals.Secondary("Hex"), hexBox);
                hexRow.ColumnSpacing = 6;
                var buttons = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 6,
                    Children = { cancelBtn, applyBtn },
                };
                var pickerBody = EditorVisuals.Stack(6,
                    previewBar,
                    hdrNote,
                    SliderRow("R", EditorVisuals.AxisX, sliderR, readR),
                    SliderRow("G", EditorVisuals.AxisY, sliderG, readG),
                    SliderRow("B", EditorVisuals.AxisZ, sliderB, readB),
                    hexRow,
                    hexError,
                    buttons);
                pickerBody.Width = 232;

                var colorFlyout = new Flyout { Content = pickerBody, Placement = PlacementMode.BottomEdgeAlignedRight };
                Vector3 draftColor = Vector3.One;
                bool syncingPicker = false;

                void RefreshPreviewAndHex(bool updateHex)
                {
                    var (r, g, b) = InspectorColor.ToPreviewSrgb(draftColor);
                    previewBar.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
                    readR.Text = draftColor.X.ToString("0.000", CultureInfo.InvariantCulture);
                    readG.Text = draftColor.Y.ToString("0.000", CultureInfo.InvariantCulture);
                    readB.Text = draftColor.Z.ToString("0.000", CultureInfo.InvariantCulture);
                    if (updateHex) hexBox.Text = InspectorColor.ToHex(draftColor);
                    hexError.IsVisible = false;
                    applyBtn.IsEnabled = field.Editable;
                }

                void OnSliderChanged()
                {
                    if (syncingPicker) return;
                    syncingPicker = true;
                    try
                    {
                        draftColor = new Vector3((float)sliderR.Value, (float)sliderG.Value, (float)sliderB.Value);
                        RefreshPreviewAndHex(updateHex: true);
                    }
                    finally { syncingPicker = false; }
                }

                sliderR.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) OnSliderChanged(); };
                sliderG.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) OnSliderChanged(); };
                sliderB.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) OnSliderChanged(); };
                hexBox.PropertyChanged += (_, e) =>
                {
                    if (e.Property != TextBox.TextProperty || syncingPicker) return;
                    syncingPicker = true;
                    try
                    {
                        if (InspectorColor.TryParseHex(hexBox.Text, out Vector3 parsed))
                        {
                            draftColor = parsed;
                            sliderR.Value = Math.Clamp(parsed.X, 0.0, 1.0);
                            sliderG.Value = Math.Clamp(parsed.Y, 0.0, 1.0);
                            sliderB.Value = Math.Clamp(parsed.Z, 0.0, 1.0);
                            RefreshPreviewAndHex(updateHex: false);
                        }
                        else
                        {
                            hexError.Text = "Enter #RRGGBB";
                            hexError.IsVisible = true;
                            applyBtn.IsEnabled = false;
                        }
                    }
                    finally { syncingPicker = false; }
                };

                colorFlyout.Opening += (_, _) =>
                {
                    if (!field.Editable || PlaytestActive || _leaveInProgress || _recoveryDecision ||
                        CurrentSceneInput() is not null || _axisScrub is not null)
                    {
                        Dispatcher.UIThread.Post(colorFlyout.Hide);
                        return;
                    }
                    _activeInspectorFlyout = colorFlyout;
                    syncingPicker = true;
                    try
                    {
                        Vector3 current = ReadColor();
                        hdrNote.IsVisible = InspectorColor.HasHdrComponents(current);
                        draftColor = new Vector3(
                            Math.Clamp(current.X, 0.0f, 1.0f),
                            Math.Clamp(current.Y, 0.0f, 1.0f),
                            Math.Clamp(current.Z, 0.0f, 1.0f));
                        sliderR.Value = draftColor.X;
                        sliderG.Value = draftColor.Y;
                        sliderB.Value = draftColor.Z;
                        RefreshPreviewAndHex(updateHex: true);
                    }
                    finally { syncingPicker = false; }
                };
                colorFlyout.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_activeInspectorFlyout, colorFlyout)) _activeInspectorFlyout = null;
                };
                cancelBtn.Click += (_, _) => colorFlyout.Hide();
                applyBtn.Click += (_, _) =>
                {
                    colorFlyout.Hide();
                    box.Text = InspectorColor.FormatLinearVec3(draftColor);
                    Commit();
                };
                swatch.Flyout = colorFlyout;

                var colorGrid = EditorVisuals.Columns("*,Auto", box, swatch);
                colorGrid.ColumnSpacing = 6;
                editor = colorGrid;
            }
            else
            {
                AttachScalarLabelScrub(label, field, box, Commit);
                editor = box;
            }
        }
        if (!vector && AutomationProperties.GetName(editor) is null)
            AutomationProperties.SetName(editor, name);
        if (isAssetRef)
        {
            Grid.SetColumn(editor, 0);
            row.Children.Add(editor);
        }
        else
        {
            Grid.SetColumn(editor, 1);
            row.Children.Add(editor);
            if (field.Optional && field.Present && field.Editable)
            {
                var clear = new Button { Content = "Clear", Tag = "clear field" };
                AutomationProperties.SetName(clear, "Clear " + name);
                clear.Click += (_, _) => _worker?.ClearField(field.Path);
                Grid.SetColumn(clear, 2);
                row.Children.Add(clear);
            }
        }
        var drop = _inspectorShown?.AssetDropFields.FirstOrDefault(target =>
            target.Field.Address.Component == field.Component && target.Field.Address.Field == field.Field.Id);
        if (drop is not null)
        {
            var outline = new Border { BorderBrush = EditorVisuals.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), IsHitTestVisible = false };
            outline.ZIndex = 1;
            Grid.SetColumnSpan(outline, row.ColumnDefinitions.Count);
            Grid.SetRowSpan(outline, row.RowDefinitions.Count);
            row.Children.Add(outline);
            row.Background = Brushes.Transparent;
            ConfigureAssetDropTarget(row, outline, drop);
        }
        return row;
    }

    private Button ReferenceCopyButton(string label, string field, Func<string> value)
    {
        var button = new Button { Content = label, Margin = new Thickness(4, 0, 0, 0) };
        button.Classes.Add("workspace-command");
        button.Classes.Add("workspace-copy");
        AutomationProperties.SetName(button, label + " for " + field);
        button.AddHandler(PointerPressedEvent, (_, _) =>
        {
            _navigationToolbarPointer = true;
            Dispatcher.UIThread.Post(() => _navigationToolbarPointer = false, DispatcherPriority.Input);
        }, RoutingStrategies.Tunnel);
        button.Click += async (_, _) =>
        {
            string text = value();
            if (text.Length != 0 && Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        };
        return button;
    }

}
