using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Assets;
using Atlantis.Gameplay.Authoring;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private const string PostProcessingClosedTip = "Rendering & Post Processing (SSAO, SSGI, TAA, DoF, Fog, Bloom, LUT)";

    private readonly Button _postProcessingMode = new() { Content = "Post Processing", Focusable = false };
    private readonly TextBlock _postProcessingTarget = EditorVisuals.Heading("Active scene camera", 15);
    private readonly TextBlock _postProcessingGuid = EditorVisuals.Details("");
    private readonly TextBlock _postProcessingNotice = EditorVisuals.Secondary("");
    private readonly StackPanel _postProcessingRows = new() { Spacing = 9, Margin = new Thickness(12, 4, 12, 12) };
    private Control? _selectionInspector, _postProcessingInspector;
    private bool _postProcessingVisible;
    private PostProcessingView? _postProcessingView;
    private PostProcessingDraft? _postProcessingDraft, _postProcessingStale, _postProcessingPending;
    private TextBox? _postProcessingDraftBox;
    private Action? _refreshPlanarReflectionActions;
    private Action? _refreshPostProcessingAssetLabel;

    private Control BuildInspectorModes()
    {
        _selectionInspector = EditorVisuals.Scroll(_inspectorPanel);
        var copyGuid = new Button { Content = "Copy GUID", Focusable = false };
        copyGuid.Click += async (_, _) =>
        {
            if (_postProcessingView is { } view && Clipboard is { } clipboard)
                await clipboard.SetTextAsync(view.Camera.ToString());
        };
        var refresh = new Button { Content = "Refresh", Focusable = false };
        refresh.Click += (_, _) =>
        {
            if (_postProcessingDraft is not null || _postProcessingPending is not null || _planarReflectionPending)
            {
                _postProcessingNotice.Text = "Finish or cancel the field edit before refreshing.";
                return;
            }
            _worker?.ShowPostProcessing(true);
        };
        _postProcessingTarget.TextWrapping = _postProcessingGuid.TextWrapping = _postProcessingNotice.TextWrapping = TextWrapping.Wrap;
        var header = EditorVisuals.Stack(4, EditorVisuals.Secondary("Rendering & Post Processing · Active scene camera"),
            _postProcessingTarget, _postProcessingGuid, EditorVisuals.Actions(refresh, copyGuid), _postProcessingNotice);
        header.Margin = new Thickness(12, 8, 12, 4);
        var pane = new DockPanel { IsVisible = false };
        DockPanel.SetDock(header, Dock.Top);
        pane.Children.Add(header);
        pane.Children.Add(EditorVisuals.Scroll(_postProcessingRows));
        _postProcessingInspector = pane;
        _postProcessingMode.Classes.Add("workspace-command");
        _postProcessingMode.Focusable = true;
        _postProcessingMode.MinHeight = 26;
        _postProcessingMode.Height = 26;
        _postProcessingMode.Padding = new Thickness(8, 2);
        _postProcessingMode.HorizontalAlignment = HorizontalAlignment.Right;
        _postProcessingMode.VerticalAlignment = VerticalAlignment.Top;
        _postProcessingMode.Margin = new Thickness(0, 5, 6, 0);
        _postProcessingMode.ZIndex = 2;
        UpdateRenderingTogglePresentation(compact: false);
        AutomationProperties.SetName(_postProcessingMode, "Post Processing");
        ToolTip.SetTip(_postProcessingMode, PostProcessingClosedTip);
        _postProcessingMode.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (CurrentSceneInput() is not null || _pendingInspectorBlur is not null ||
                _pendingSceneFieldEdits != 0 || _postProcessingPending is not null || _planarReflectionPending)
            {
                var notice = "Finish or cancel the current field edit before switching Inspector modes.";
                if (_postProcessingVisible) _postProcessingNotice.Text = notice;
                else _editLine.Text = notice;
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _postProcessingMode.Click += (_, _) => TogglePostProcessing();
        _entities.SelectionChanged += (_, _) => _refreshPlanarReflectionActions?.Invoke();
        _entities.PropertyChanged += (_, e) =>
        {
            if (e.Property == ItemsControl.ItemsSourceProperty) _refreshPlanarReflectionActions?.Invoke();
        };
        _assetsList.PropertyChanged += (_, e) =>
        {
            if (e.Property == ItemsControl.ItemsSourceProperty) _refreshPostProcessingAssetLabel?.Invoke();
        };
        _assetsState.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) _refreshPostProcessingAssetLabel?.Invoke();
        };
        var modes = new Grid { Children = { _selectionInspector, pane } };
        if (BuildGameplaySchemaInspectorControl() is Control schemaPane) modes.Children.Add(schemaPane);
        return modes;
    }

    private void OpenRenderingAndPostProcessing()
    {
        if (_leaveInProgress || _shuttingDown) return;
        if (CurrentSceneInput() is not null || _pendingInspectorBlur is not null || _pendingSceneFieldEdits != 0 ||
            _postProcessingPending is not null || _planarReflectionPending)
        {
            var notice = "Finish or cancel the current field edit before switching Inspector modes.";
            if (_postProcessingVisible) _postProcessingNotice.Text = notice;
            else _editLine.Text = notice;
            return;
        }
        if (_assetTabs.Items.OfType<TabItem>().FirstOrDefault(tab => Equals(tab.Tag, WorkspaceTab.Inspector)) is TabItem inspectorTab &&
            !ReferenceEquals(_assetTabs.SelectedItem, inspectorTab))
        {
            _assetTabs.SelectedItem = inspectorTab;
            CommitWorkspaceTab(inspectorTab);
        }
        if (!_postProcessingVisible) TogglePostProcessing();
        else if (_postProcessingDraft is null && _postProcessingPending is null && !_planarReflectionPending)
            _worker?.ShowPostProcessing(true);
    }

    private void TogglePostProcessing()
    {
        if (_leaveInProgress || _shuttingDown) return;
        if (CurrentSceneInput() is not null || _pendingInspectorBlur is not null || _pendingSceneFieldEdits != 0 ||
            _postProcessingPending is not null || _planarReflectionPending)
        {
            var notice = "Finish or cancel the current field edit before switching Inspector modes.";
            if (_postProcessingVisible) _postProcessingNotice.Text = notice;
            else _editLine.Text = notice;
            return;
        }
        CloseWorkspaceMenus();
        CloseGameplaySchemaIfOpen();
        _postProcessingVisible = !_postProcessingVisible;
        _selectionInspector!.IsVisible = !_postProcessingVisible;
        _postProcessingInspector!.IsVisible = _postProcessingVisible;
        string modeLabel = _postProcessingVisible ? "Selection Inspector" : "Post Processing";
        _postProcessingMode.Content = modeLabel;
        AutomationProperties.SetName(_postProcessingMode, modeLabel);
        ToolTip.SetTip(_postProcessingMode, _postProcessingVisible ? "Back to Selection Inspector" : PostProcessingClosedTip);
        _postProcessingMode.Classes.Set("workspace-toggle-active", _postProcessingVisible);
        UpdateRenderingTogglePresentation(_renderingToggleCompact);
        _worker?.ShowPostProcessing(_postProcessingVisible);
        ShowPostProcessing(null, _worker is null ? "No authoring session." : "Reading the active scene camera…");
    }

    private bool _renderingToggleCompact;

    internal void UpdateRenderingTogglePresentation(bool compact)
    {
        _renderingToggleCompact = compact;
        string visibleLabel = compact ? "" : (_postProcessingVisible ? "Inspector" : "Rendering");
        IBrush iconBrush = _postProcessingVisible ? EditorVisuals.Accent : EditorVisuals.Accent;
        _postProcessingMode.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Sparkles, visibleLabel, iconBrush, 13.5, 12));
        _postProcessingMode.Padding = compact ? new Thickness(5, 2) : new Thickness(8, 2);
        _postProcessingMode.MinWidth = compact ? 28 : 88;
    }

    private void ShowPostProcessing(PostProcessingView? view, string notice)
    {
        if (!ReferenceEquals(view, _postProcessingView)) RetirePostProcessingDraft();
        _postProcessingView = view;
        _postProcessingTarget.Text = view?.Label ?? "Camera unavailable";
        _postProcessingGuid.Text = view?.Camera.ToString() ?? "";
        _postProcessingGuid.IsVisible = view is not null;
        _postProcessingNotice.Text = notice;
        BuildPostProcessingFields();
        if (_postProcessingVisible) ShowDocumentState(_documentState);
    }

    private void RetirePostProcessingDraft()
    {
        if (_postProcessingDraft is not { } draft) return;
        _postProcessingStale = draft;
        if (_leaveInput?.Box == _postProcessingDraftBox)
        {
            _leaveInputStale = true;
            _leaveDialog?.ShowDraft(LeaveDraftSummary());
        }
        _postProcessingDraft = null;
        _postProcessingDraftBox = null;
    }

    private SceneInput? PostProcessingInput()
    {
        if (_postProcessingDraft is not { } draft || _postProcessingDraftBox is not { } box) return null;
        return new(box, draft.LeaveDraft, box.CaretIndex, box.SelectionStart, box.SelectionEnd);
    }

    private void ClearPostProcessingInput()
    {
        _postProcessingDraft = _postProcessingStale = _postProcessingPending = null;
        _planarReflectionPending = false;
        _postProcessingDraftBox = null;
        BuildPostProcessingFields();
    }

    private EntityGuid? SelectedPlanarReflectionCandidate()
    {
        if (_selection.Nodes.Count != 1 || _selection.Node is not EntityGuid selected) return null;
        HierarchyRow? row = _hierarchyRows.FirstOrDefault(item => item.Node == selected);
        if (row is null) return null;
        string kinds = WorkspacePresentation.ComponentKindsOf(row);
        return kinds.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("Renderable", StringComparer.Ordinal)
            ? selected : null;
    }

    private static Border BuildPostProcessingStatusPill(string text, bool active, string automationName)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = active ? EditorVisuals.Success : EditorVisuals.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pill = new Border
        {
            Background = active ? EditorVisuals.SuccessSoft : EditorVisuals.Raised,
            BorderBrush = active ? EditorVisuals.SuccessBorder : EditorVisuals.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        AutomationProperties.SetName(pill, automationName);
        AutomationProperties.SetName(label, automationName + " text");
        return pill;
    }

    private Control BuildSceneRenderingCard(PostProcessingView view)
    {
        string activeRenderPath = _runtime?.Launch.RenderPath ?? _options.RenderPath ?? "forward";
        string? activeGiQuality = _runtime?.Launch.GiQualityTier ?? _options.GiQualityTier;
        string activeDiffuseGi = activeGiQuality is not null
            ? GiQualityEffectiveDiffuseMode(activeGiQuality)
            : (_runtime?.Launch.DiffuseGiMode ?? _options.DiffuseGiMode ?? "legacy");
        string activeSpecularGi = activeGiQuality is not null
            ? GiQualityEffectiveSpecularMode(activeGiQuality)
            : (_runtime?.Launch.SpecularGiMode ?? _options.SpecularGiMode ?? "off");
        bool isDeferred = string.Equals(activeRenderPath, "deferred", StringComparison.OrdinalIgnoreCase);
        string pathText = isDeferred ? "Deferred" : "Forward";
        var pathLabel = new TextBlock
        {
            Text = pathText,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = isDeferred ? EditorVisuals.Accent : EditorVisuals.Ink,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pathPill = new Border
        {
            Background = isDeferred ? EditorVisuals.AccentSoft : EditorVisuals.Raised,
            BorderBrush = isDeferred ? EditorVisuals.AccentLine : EditorVisuals.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = pathLabel,
        };
        AutomationProperties.SetName(pathPill, "Scene Render Path");
        AutomationProperties.SetName(pathLabel, "Scene Render Path text");
        ToolTip.SetTip(pathPill,
            "Active render path (--render-path forward|deferred).\n" +
            "Selecting Probe Diffuse GI or Hybrid Specular GI restarts the owned Runtime in Deferred mode.\n" +
            "Reflections support IBL, Deferred Hybrid Specular GI (SSR + ROMA-2Z), and single-pane Planar Reflection.");

        bool canSwitchGi = _runtime is { HasExited: false } && _worker is not null && !_referenceSessionFailed &&
            !_leaveInProgress && !_recoveryDecision && !PlaytestActive && !_renderDocRestarting && !_renderDocBusy;

        bool isCustomGi = activeGiQuality is null &&
            (!string.Equals(activeDiffuseGi, "legacy", StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(activeSpecularGi, "off", StringComparison.OrdinalIgnoreCase));
        string[] giQualityTiers = isCustomGi
            ? ["off", "low", "medium", "high", "custom"]
            : ["off", "low", "medium", "high"];
        string effectiveGiQualityKey = isCustomGi ? "custom" : (activeGiQuality ?? "off");
        int activeGiQualityIndex = Array.FindIndex(giQualityTiers,
            t => string.Equals(t, effectiveGiQualityKey, StringComparison.OrdinalIgnoreCase));
        if (activeGiQualityIndex < 0) activeGiQualityIndex = 0;

        var giQualityLabel = EditorVisuals.Secondary("GI Quality");
        giQualityLabel.VerticalAlignment = VerticalAlignment.Center;
        var giQualityCombo = new ComboBox
        {
            ItemsSource = giQualityTiers.Select(FormatGiQualityLabel).ToArray(),
            SelectedIndex = activeGiQualityIndex,
            MinHeight = 24,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = canSwitchGi,
        };
        AutomationProperties.SetName(giQualityCombo, "Scene GI Quality");
        ToolTip.SetShowOnDisabled(giQualityCombo, true);
        ToolTip.SetTip(giQualityCombo, canSwitchGi
            ? "Unified GI quality tier (--gi-quality off|low|medium|high) controlling Surfel budget, Far Cascade, and Specular GI resolution/passes. Changing tier restarts the Editor's Runtime while preserving camera pose."
            : "GI quality switching requires an idle Editor-owned Runtime.");
        bool syncingGiQualityCombo = false;
        giQualityCombo.SelectionChanged += async (_, _) =>
        {
            if (syncingGiQualityCombo || giQualityCombo.SelectedIndex < 0 ||
                giQualityCombo.SelectedIndex >= giQualityTiers.Length)
                return;
            string targetTier = giQualityTiers[giQualityCombo.SelectedIndex];
            if (targetTier == "custom") return;
            string? currentTier = _runtime?.Launch.GiQualityTier ?? _options.GiQualityTier;
            if (string.Equals(targetTier, currentTier, StringComparison.OrdinalIgnoreCase)) return;
            bool ok = await SwitchGiQualityTierAsync(targetTier);
            if (!ok && !_shuttingDown)
            {
                syncingGiQualityCombo = true;
                string reverted = _runtime?.Launch.GiQualityTier ?? _options.GiQualityTier ?? (isCustomGi ? "custom" : "off");
                int revertIdx = Array.FindIndex(giQualityTiers,
                    t => string.Equals(t, reverted, StringComparison.OrdinalIgnoreCase));
                giQualityCombo.SelectedIndex = revertIdx >= 0 ? revertIdx : 0;
                syncingGiQualityCombo = false;
            }
        };
        var giQualityRow = EditorVisuals.Columns("Auto,*", giQualityLabel, giQualityCombo);

        string[] giModes = ["legacy", "probe-world", "probe-hybrid", "probe-surfel"];
        int activeGiIndex = Array.FindIndex(giModes, m => string.Equals(m, activeDiffuseGi, StringComparison.OrdinalIgnoreCase));
        if (activeGiIndex < 0) activeGiIndex = 0;

        var giLabel = EditorVisuals.Secondary("Diffuse GI");
        giLabel.VerticalAlignment = VerticalAlignment.Center;
        var giCombo = new ComboBox
        {
            ItemsSource = giModes.Select(FormatDiffuseGiLabel).ToArray(),
            SelectedIndex = activeGiIndex,
            MinHeight = 24,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = canSwitchGi,
        };
        AutomationProperties.SetName(giCombo, "Scene Diffuse GI");
        ToolTip.SetShowOnDisabled(giCombo, true);
        ToolTip.SetTip(giCombo, canSwitchGi
            ? "Real-time Diffuse GI mode (--diffuse-gi). Changing mode restarts the Editor's Runtime while preserving camera pose (Probe modes automatically enable Deferred)."
            : "Diffuse GI switching requires an idle Editor-owned Runtime.");
        bool syncingGiCombo = false;
        giCombo.SelectionChanged += async (_, _) =>
        {
            if (syncingGiCombo || giCombo.SelectedIndex < 0 || giCombo.SelectedIndex >= giModes.Length) return;
            string targetMode = giModes[giCombo.SelectedIndex];
            string? currentTier = _runtime?.Launch.GiQualityTier ?? _options.GiQualityTier;
            string currentMode = currentTier is not null
                ? GiQualityEffectiveDiffuseMode(currentTier)
                : (_runtime?.Launch.DiffuseGiMode ?? _options.DiffuseGiMode ?? "legacy");
            if (string.Equals(targetMode, currentMode, StringComparison.OrdinalIgnoreCase) && currentTier is null) return;
            bool ok = await SwitchDiffuseGiModeAsync(targetMode);
            if (!ok && !_shuttingDown)
            {
                syncingGiCombo = true;
                string? revertedTier = _runtime?.Launch.GiQualityTier ?? _options.GiQualityTier;
                string reverted = revertedTier is not null
                    ? GiQualityEffectiveDiffuseMode(revertedTier)
                    : (_runtime?.Launch.DiffuseGiMode ?? _options.DiffuseGiMode ?? "legacy");
                int revertIdx = Array.FindIndex(giModes, m => string.Equals(m, reverted, StringComparison.OrdinalIgnoreCase));
                giCombo.SelectedIndex = revertIdx >= 0 ? revertIdx : 0;
                syncingGiCombo = false;
            }
        };
        var giRow = EditorVisuals.Columns("Auto,*", giLabel, giCombo);

        string[] specGiModes = ["off", "hybrid"];
        int activeSpecGiIndex = Array.FindIndex(specGiModes, m => string.Equals(m, activeSpecularGi, StringComparison.OrdinalIgnoreCase));
        if (activeSpecGiIndex < 0) activeSpecGiIndex = 0;

        var specGiLabel = EditorVisuals.Secondary("Specular GI");
        specGiLabel.VerticalAlignment = VerticalAlignment.Center;
        var specGiCombo = new ComboBox
        {
            ItemsSource = specGiModes.Select(FormatSpecularGiLabel).ToArray(),
            SelectedIndex = activeSpecGiIndex,
            MinHeight = 24,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = canSwitchGi,
        };
        AutomationProperties.SetName(specGiCombo, "Scene Specular GI");
        ToolTip.SetShowOnDisabled(specGiCombo, true);
        ToolTip.SetTip(specGiCombo, canSwitchGi
            ? "Real-time Specular GI mode (--specular-gi). Changing mode restarts the Editor's Runtime while preserving camera pose (Hybrid automatically enables Deferred)."
            : "Specular GI switching requires an idle Editor-owned Runtime.");
        bool syncingSpecGiCombo = false;
        specGiCombo.SelectionChanged += async (_, _) =>
        {
            if (syncingSpecGiCombo || specGiCombo.SelectedIndex < 0 || specGiCombo.SelectedIndex >= specGiModes.Length) return;
            string targetMode = specGiModes[specGiCombo.SelectedIndex];
            string? currentTier = _runtime?.Launch.GiQualityTier ?? _options.GiQualityTier;
            string currentMode = currentTier is not null
                ? GiQualityEffectiveSpecularMode(currentTier)
                : (_runtime?.Launch.SpecularGiMode ?? _options.SpecularGiMode ?? "off");
            if (string.Equals(targetMode, currentMode, StringComparison.OrdinalIgnoreCase) && currentTier is null) return;
            bool ok = await SwitchSpecularGiModeAsync(targetMode);
            if (!ok && !_shuttingDown)
            {
                syncingSpecGiCombo = true;
                string? revertedTier = _runtime?.Launch.GiQualityTier ?? _options.GiQualityTier;
                string reverted = revertedTier is not null
                    ? GiQualityEffectiveSpecularMode(revertedTier)
                    : (_runtime?.Launch.SpecularGiMode ?? _options.SpecularGiMode ?? "off");
                int revertIdx = Array.FindIndex(specGiModes, m => string.Equals(m, reverted, StringComparison.OrdinalIgnoreCase));
                specGiCombo.SelectedIndex = revertIdx >= 0 ? revertIdx : 0;
                syncingSpecGiCombo = false;
            }
        };
        var specGiRow = EditorVisuals.Columns("Auto,*", specGiLabel, specGiCombo);

        var envLabel = EditorVisuals.Secondary("Environment (IBL)");
        envLabel.VerticalAlignment = VerticalAlignment.Center;
        var envButton = new Button
        {
            Content = "Scene Environment…",
            Focusable = false,
            MinHeight = 24,
            Padding = new Thickness(8, 2),
            IsEnabled = _worker is not null && !_referenceSessionFailed && !_leaveInProgress &&
                        !_recoveryDecision && !PlaytestActive,
        };
        AutomationProperties.SetName(envButton, "Open Scene Environment");
        envButton.Click += (_, _) => ShowSceneEnvironment();
        var envRow = EditorVisuals.Columns("*,Auto", envLabel, envButton);

        var reflStatus = EditorVisuals.Secondary(view.PlanarReflection is { } activeRefl
            ? "Planar reflection: " + activeRefl.Label
            : "Planar reflection: Off");
        reflStatus.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetName(reflStatus, "Planar Reflection Status");

        Control reflBlock;
        if (view.PlanarReflection is { } active)
        {
            var selectBtn = new Button
            {
                Content = "Select & Focus",
                Focusable = false,
                MinHeight = 24,
                Padding = new Thickness(8, 2),
            };
            AutomationProperties.SetName(selectBtn, "Select Planar Reflection");
            selectBtn.Click += (_, _) =>
            {
                SetSelection(active.Node, scroll: true);
                NavigateViewport([active.Node]);
            };

            var turnOffBtn = new Button
            {
                Content = "Turn Off",
                Focusable = false,
                MinHeight = 24,
                Padding = new Thickness(8, 2),
            };
            AutomationProperties.SetName(turnOffBtn, "Turn Off Planar Reflection");
            void SyncTurnOff() => turnOffBtn.IsEnabled = view.Writable && _postProcessingStale is null &&
                _postProcessingPending is null && !_planarReflectionPending;
            SyncTurnOff();
            _refreshPlanarReflectionActions = SyncTurnOff;
            turnOffBtn.Click += (_, _) => SubmitPlanarReflection(view, active.Node, enable: false);

            reflBlock = EditorVisuals.Stack(4, reflStatus, EditorVisuals.Actions(selectBtn, turnOffBtn));
        }
        else
        {
            var enableBtn = new Button
            {
                Content = "Enable on Selected",
                Focusable = false,
                MinHeight = 24,
                Padding = new Thickness(8, 2),
            };
            AutomationProperties.SetName(enableBtn, "Enable Planar Reflection on Selected");
            ToolTip.SetShowOnDisabled(enableBtn, true);
            void SyncEnable()
            {
                EntityGuid? candidate = SelectedPlanarReflectionCandidate();
                enableBtn.IsEnabled = view.Writable && _postProcessingStale is null &&
                    _postProcessingPending is null && !_planarReflectionPending && candidate is not null;
                ToolTip.SetTip(enableBtn, candidate is not null
                    ? "Enable single-pane planar reflection on the selected Renderable mesh."
                    : "Select a single Renderable mesh in Hierarchy or Viewport to enable planar reflection.");
            }
            SyncEnable();
            _refreshPlanarReflectionActions = SyncEnable;
            enableBtn.Click += (_, _) =>
            {
                if (SelectedPlanarReflectionCandidate() is EntityGuid target)
                    SubmitPlanarReflection(view, target, enable: true);
            };
            reflBlock = EditorVisuals.Stack(4, reflStatus, EditorVisuals.Actions(enableBtn));
        }

        var cardHeader = EditorVisuals.Columns("*,Auto", EditorVisuals.Heading("Scene Rendering", 14), pathPill);
        return EditorVisuals.Group(cardHeader, EditorVisuals.Stack(8, giQualityRow, giRow, specGiRow, envRow, new Separator(), reflBlock));
    }

    private void SubmitPlanarReflection(PostProcessingView view, EntityGuid targetNode, bool enable)
    {
        if (!ReferenceEquals(view, _postProcessingView) || !view.Writable || _leaveInProgress || _worker is not { } worker)
            return;
        if (_postProcessingDraft is not null)
        {
            _postProcessingNotice.Text = "Finish or cancel the other field edit first.";
            _postProcessingDraftBox?.Focus();
            return;
        }
        if (_postProcessingStale is not null)
        {
            _postProcessingNotice.Text = "Copy or discard stale input before editing.";
            return;
        }
        if (_postProcessingPending is not null || _planarReflectionPending) return;
        if (!worker.CommitPlanarReflection(view, targetNode, enable, result => SettlePlanarReflection(worker, view, result)))
        {
            _postProcessingNotice.Text = "The scene changed. Refresh before retrying.";
            return;
        }
        _planarReflectionPending = true;
        _postProcessingNotice.Text = enable ? "Enabling planar reflection…" : "Turning off planar reflection…";
        _refreshPlanarReflectionActions?.Invoke();
    }

    private void SettlePlanarReflection(EditorWorker worker, PostProcessingView view, BatchReplayResult result)
    {
        if (!ReferenceEquals(_worker, worker) || !_planarReflectionPending) return;
        _planarReflectionPending = false;
        bool current = ReferenceEquals(_postProcessingView, view);
        if (current)
        {
            _postProcessingNotice.Text = result.Notice;
            if (result.State != BatchReplayState.Committed) worker.ShowPostProcessing(true);
            else if (_postProcessingVisible && _postProcessingDraft is null) _editLine.Text = result.Notice;
        }
        _log.Write("planar reflection: " + result.Notice);
        _refreshPlanarReflectionActions?.Invoke();
        ShowDocumentState(_documentState);
    }

    private void BuildPostProcessingFields()
    {
        if (_activeInspectorFlyout?.IsOpen == true) _activeInspectorFlyout.Hide();
        _activeInspectorFlyout = null;
        _postProcessingRows.Children.Clear();
        _refreshPlanarReflectionActions = null;
        _refreshPostProcessingAssetLabel = null;
        if (_postProcessingStale is { } stale)
        {
            var copy = new Button { Content = "Copy and dismiss", Focusable = false };
            var discard = new Button { Content = "Discard stale input", Focusable = false };
            void Dismiss()
            {
                if (!ReferenceEquals(_postProcessingStale, stale)) return;
                _postProcessingStale = null;
                BuildPostProcessingFields();
                ShowDocumentState(_documentState);
            }
            copy.Click += async (_, _) =>
            {
                if (Clipboard is not { } clipboard) return;
                await clipboard.SetTextAsync(stale.Text);
                Dismiss();
            };
            discard.Click += (_, _) => Dismiss();
            var context = EditorVisuals.Secondary($"{stale.View.Label} · {stale.View.Camera}\n{stale.Input.Field.Path}");
            context.TextWrapping = TextWrapping.Wrap;
            _postProcessingRows.Children.Add(EditorVisuals.Group(EditorVisuals.Heading("Stale input", 13), EditorVisuals.Stack(4, context,
                new TextBox { Text = stale.Text, IsReadOnly = true }, EditorVisuals.Actions(copy, discard))));
        }
        if (_postProcessingView is not { } view) return;
        _postProcessingRows.Children.Add(BuildSceneRenderingCard(view));
        foreach (string groupName in PostProcessingPanel.GroupOrder)
        {
            var groupFields = view.Fields.Where(field => field.Group == groupName).ToArray();
            if (groupFields.Length == 0) continue;
            var fields = EditorVisuals.Stack(6);
            foreach (var input in groupFields) fields.Children.Add(BuildPostProcessingField(view, input));
            Control header = BuildGroupHeader(groupName, groupFields);
            _postProcessingRows.Children.Add(EditorVisuals.Group(header, fields));
        }
    }

    private static Control BuildGroupHeader(string groupName, PostProcessingField[] groupFields)
    {
        var (icon, tint) = groupName switch
        {
            "Rendering Effects" => (EditorVisuals.Sparkles, EditorVisuals.Accent),
            "Bloom" or "Fog" => (EditorVisuals.Light, EditorVisuals.TypeLight),
            "Depth of Field" => (EditorVisuals.Camera, EditorVisuals.TypeCamera),
            _ => (EditorVisuals.Sliders, EditorVisuals.TypeMaterial),
        };
        var heading = WorkspaceRow(EditorVisuals.WorkspaceIcon(icon, tint, 14),
            new TextBlock
            {
                Text = groupName,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        if (groupName == "Rendering Effects")
        {
            var switches = groupFields.Where(f => PostProcessingPanel.IsSwitchField(f.Field)).ToArray();
            if (switches.Length > 0)
            {
                int active = switches.Count(f => f.Field.Text == "On");
                var pill = BuildPostProcessingStatusPill($"{active}/{switches.Length} On", active > 0,
                    "Rendering Effects status");
                return EditorVisuals.Columns("*,Auto", heading, pill);
            }
        }
        else if (groupName is "Depth of Field" or "Shadow Grading")
        {
            var mode = groupFields.FirstOrDefault(f => PostProcessingPanel.IsSwitchField(f.Field));
            if (mode is not null)
            {
                bool on = mode.Field.Text == "On";
                var pill = BuildPostProcessingStatusPill(on ? "On" : "Off", on, groupName + " status");
                return EditorVisuals.Columns("*,Auto", heading, pill);
            }
        }
        return heading;
    }

    private bool CommitImmediatePostProcessing(PostProcessingView view, PostProcessingField input, string text,
        PropertyValue value, Action? onRefused = null)
    {
        if (!ReferenceEquals(view, _postProcessingView) || !view.Writable || _leaveInProgress || _worker is not { } worker)
        {
            onRefused?.Invoke();
            return false;
        }
        if (_postProcessingDraft is not null)
        {
            _postProcessingNotice.Text = "Finish or cancel the other field edit first.";
            _postProcessingDraftBox?.Focus();
            onRefused?.Invoke();
            return false;
        }
        if (_postProcessingStale is not null)
        {
            _postProcessingNotice.Text = "Copy or discard stale input before editing.";
            onRefused?.Invoke();
            return false;
        }
        if (_postProcessingPending is not null || _planarReflectionPending)
        {
            onRefused?.Invoke();
            return false;
        }
        PropertyValue? current = input.Target.Value ?? (input.Field.Optional ? PropertyValue.Absent : null);
        if (current is PropertyValue existing && existing == value)
        {
            onRefused?.Invoke();
            return false;
        }
        var draft = new PostProcessingDraft(view, input, text);
        if (!draft.CanSubmit(_postProcessingView) ||
            !worker.CommitPostProcessing(draft, value, result => SettlePostProcessing(worker, draft, result)))
        {
            _postProcessingNotice.Text = "The camera or edit changed. Refresh before retrying.";
            onRefused?.Invoke();
            return false;
        }
        _postProcessingPending = draft;
        _postProcessingNotice.Text = "Committing " + input.Field.Path + "…";
        return true;
    }

    private Control BuildPostProcessingField(PostProcessingView view, PostProcessingField input)
    {
        var field = input.Field;
        string label = PostProcessingPanel.DisplayLabel(field);
        if (PostProcessingPanel.IsSwitchField(field))
            return BuildPostProcessingSwitchRow(view, input, label);
        if (field.Path == "Camera.lookLutAsset")
            return BuildPostProcessingLutRow(view, input, label);
        return BuildPostProcessingTextRow(view, input, label);
    }

    private Control BuildPostProcessingSwitchRow(PostProcessingView view, PostProcessingField input, string label)
    {
        var field = input.Field;
        bool originalOn = field.Text == "On";
        var toggle = new CheckBox
        {
            IsChecked = originalOn,
            Content = originalOn ? "On" : "Off",
            IsEnabled = view.Writable && field.Editable && field.Present && _postProcessingStale is null &&
                        _postProcessingPending is null && !_planarReflectionPending,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 62,
        };
        toggle.Classes.Add("editor-switch");
        AutomationProperties.SetName(toggle, field.Path);
        void Revert()
        {
            toggle.IsChecked = originalOn;
            toggle.Content = originalOn ? "On" : "Off";
        }
        toggle.Click += (_, _) =>
        {
            bool desiredOn = toggle.IsChecked == true;
            string wantedText = desiredOn ? "On" : "Off";
            if (!InspectorModel.TryParse(field, wantedText, out PropertyValue value, out string error))
            {
                _postProcessingNotice.Text = error;
                Revert();
                return;
            }
            if (!CommitImmediatePostProcessing(view, input, wantedText, value, Revert)) return;
            toggle.Content = wantedText;
            toggle.IsEnabled = false;
        };
        var labelControl = EditorVisuals.Secondary(label);
        labelControl.VerticalAlignment = VerticalAlignment.Center;
        var row = EditorVisuals.Columns("*,Auto", labelControl, toggle);
        row.Tag = field.Path;
        return row;
    }

    private Control BuildPostProcessingLutRow(PostProcessingView view, PostProcessingField input, string label)
    {
        var field = input.Field;
        if (_assetBrowser.State is "Not loaded" or "Disconnected") LoadAssets();

        var valueText = EditorVisuals.Ellipsis("None");
        valueText.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(valueText, field.Path + " value");

        var valueWell = new Border
        {
            MinHeight = 26,
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 3),
            Child = valueText,
        };

        void SyncLutLabel()
        {
            if (field.Value is PropertyValue pv && pv.TryGetAsset(out AssetGuid guid))
            {
                AssetSummary? asset = _assetBrowser.Items.FirstOrDefault(a => a.Guid == guid);
                valueText.Text = asset is not null ? EditorVisuals.AssetName(asset) : "LUT " + guid.ToString()[..8];
                valueText.Foreground = EditorVisuals.Ink;
                ToolTip.SetTip(valueWell, asset is not null ? $"{asset.Source}\n{guid}" : guid.ToString());
            }
            else
            {
                valueText.Text = "None";
                valueText.Foreground = EditorVisuals.Subtle;
                ToolTip.SetTip(valueWell, "No 3D Look LUT assigned.");
            }
        }
        SyncLutLabel();
        _refreshPostProcessingAssetLabel = SyncLutLabel;

        bool canEdit = view.Writable && field.Editable && _postProcessingStale is null &&
                       _postProcessingPending is null && !_planarReflectionPending;
        var choose = new Button
        {
            Content = "Choose…",
            Focusable = false,
            MinHeight = 24,
            Padding = new Thickness(8, 2),
            IsEnabled = canEdit,
        };
        AutomationProperties.SetName(choose, "Choose " + field.Path);

        var clear = new Button
        {
            Content = "Clear",
            Focusable = false,
            MinHeight = 24,
            Padding = new Thickness(8, 2),
            IsEnabled = canEdit && field.Present,
        };
        AutomationProperties.SetName(clear, "Clear " + field.Path);
        clear.Click += (_, _) =>
        {
            if (CommitImmediatePostProcessing(view, input, "", PropertyValue.Absent))
            {
                choose.IsEnabled = false;
                clear.IsEnabled = false;
            }
        };

        // Native .cube LUT chooser Flyout reusing catalog textures.
        var searchBox = new TextBox { PlaceholderText = "Filter .cube LUTs", MinWidth = 0 };
        searchBox.Classes.Add("workspace-input");
        AutomationProperties.SetName(searchBox, "Filter " + field.Path);
        var status = EditorVisuals.Secondary("");
        status.TextWrapping = TextWrapping.Wrap;
        var list = new ListBox { Height = 156 };
        AutomationProperties.SetName(list, field.Path + " choices");
        list.ItemTemplate = new FuncDataTemplate<AssetSummary>((asset, _) =>
        {
            var title = EditorVisuals.Ellipsis(EditorVisuals.AssetName(asset));
            var path = EditorVisuals.Details(asset.Source);
            path.TextTrimming = TextTrimming.CharacterEllipsis;
            return EditorVisuals.Stack(1, title, path);
        });
        var cancelBtn = new Button { Content = "Cancel", MinHeight = 26 };
        cancelBtn.Classes.Add("workspace-command");
        var applyBtn = new Button { Content = "Apply", MinHeight = 26, IsEnabled = false };
        applyBtn.Classes.Add("workspace-command");
        applyBtn.Classes.Add("workspace-primary");
        AutomationProperties.SetName(applyBtn, "Apply " + field.Path);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 6,
            Children = { cancelBtn, applyBtn },
        };
        var body = EditorVisuals.Stack(6, EditorVisuals.Heading("Choose 3D Look LUT (.cube)", 13),
            searchBox, status, list, buttons);
        body.Width = 280;
        var lutFlyout = new Flyout { Content = body, Placement = PlacementMode.BottomEdgeAlignedRight };

        IReadOnlyList<AssetSummary> lutCatalog = [];
        void RefreshLutChoices()
        {
            string query = (searchBox.Text ?? "").Trim();
            var matches = lutCatalog
                .Where(a => a.Type == AssetType.Texture && a.Source.EndsWith(".cube", StringComparison.OrdinalIgnoreCase))
                .Where(a => query.Length == 0 ||
                            EditorVisuals.AssetName(a).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            a.Source.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            a.Guid.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(EditorVisuals.AssetName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.Source, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            list.ItemsSource = matches;
            if (field.Value is PropertyValue pv && pv.TryGetAsset(out AssetGuid currentGuid))
                list.SelectedItem = matches.FirstOrDefault(a => a.Guid == currentGuid);
            status.Text = matches.Length == 0
                ? (query.Length == 0 ? "No .cube LUT textures in catalog." : "No matching .cube LUTs.")
                : $"{matches.Length} .cube LUT{(matches.Length == 1 ? "" : "s")}";
            applyBtn.IsEnabled = list.SelectedItem is AssetSummary && view.Writable;
        }

        void ApplyChosenLut()
        {
            if (list.SelectedItem is not AssetSummary chosen) return;
            lutFlyout.Hide();
            if (CommitImmediatePostProcessing(view, input, chosen.Guid.ToString(), PropertyValue.FromAsset(chosen.Guid)))
            {
                choose.IsEnabled = false;
                clear.IsEnabled = false;
            }
        }

        searchBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) RefreshLutChoices(); };
        list.SelectionChanged += (_, _) => applyBtn.IsEnabled = list.SelectedItem is AssetSummary && view.Writable;
        list.DoubleTapped += (_, _) => ApplyChosenLut();
        cancelBtn.Click += (_, _) => lutFlyout.Hide();
        applyBtn.Click += (_, _) => ApplyChosenLut();

        lutFlyout.Opening += (_, _) =>
        {
            if (!view.Writable || !ReferenceEquals(view, _postProcessingView) || PlaytestActive ||
                _leaveInProgress || _recoveryDecision || _postProcessingStale is not null ||
                _postProcessingPending is not null || _planarReflectionPending)
            {
                Dispatcher.UIThread.Post(lutFlyout.Hide);
                return;
            }
            if (_postProcessingDraft is not null)
            {
                _postProcessingNotice.Text = "Finish or cancel the other field edit first.";
                _postProcessingDraftBox?.Focus();
                Dispatcher.UIThread.Post(lutFlyout.Hide);
                return;
            }
            _activeInspectorFlyout = lutFlyout;
            searchBox.Text = "";
            if (_assetBrowser.State == "Ready")
            {
                lutCatalog = _assetBrowser.Items;
                RefreshLutChoices();
            }
            else if (_worker is { } worker)
            {
                lutCatalog = [];
                list.ItemsSource = Array.Empty<AssetSummary>();
                status.Text = "Loading catalog…";
                applyBtn.IsEnabled = false;
                worker.LoadAssets(result =>
                {
                    if (!lutFlyout.IsOpen || !ReferenceEquals(_worker, worker)) return;
                    if (result.IsOk)
                    {
                        lutCatalog = result.Value!;
                        RefreshLutChoices();
                    }
                    else
                    {
                        status.Text = "Catalog unavailable.";
                    }
                });
            }
        };
        lutFlyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeInspectorFlyout, lutFlyout)) _activeInspectorFlyout = null;
        };
        choose.Flyout = lutFlyout;

        var labelControl = EditorVisuals.Secondary(label);
        labelControl.VerticalAlignment = VerticalAlignment.Center;
        var controls = EditorVisuals.Columns("*,Auto,Auto", valueWell, choose, clear);
        controls.ColumnSpacing = 4;
        var row = EditorVisuals.Stack(3, labelControl, controls);
        row.Tag = field.Path;
        return row;
    }

    private Control BuildPostProcessingTextRow(PostProcessingView view, PostProcessingField input, string label)
    {
        var field = input.Field;
        var box = new TextBox
        {
            Text = field.Text,
            MinWidth = 0,
            IsReadOnly = !view.Writable || !field.Editable || !field.Present || _postProcessingStale is not null,
            PlaceholderText = field.Present ? null : "Unavailable"
        };
        box.Classes.Add("workspace-input");
        box.Classes.Add("mono-input");
        AutomationProperties.SetName(box, field.Path);
        var set = new Button
        {
            Content = "Set",
            Focusable = false,
            IsEnabled = false,
            MinWidth = 26,
            MinHeight = 26,
            Width = 26,
            Height = 26,
            Padding = new Thickness(2),
        };
        EditorVisuals.WorkspaceGlyph(set, EditorVisuals.Check, "");
        AutomationProperties.SetName(set, "Set " + field.Path);
        ToolTip.SetTip(set, "Apply " + label + " (Enter)");
        void Reset()
        {
            if (_postProcessingDraftBox != box) return;
            _postProcessingDraft = null;
            _postProcessingDraftBox = null;
            box.Text = field.Text;
            ShowDocumentState(_documentState);
        }
        box.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty || box.IsReadOnly || !ReferenceEquals(view, _postProcessingView) ||
                _leaveInProgress || _postProcessingPending?.View == view) return;
            if (_postProcessingDraftBox is { } other && other != box)
            {
                if (box.Text != field.Text) box.Text = field.Text;
                _postProcessingNotice.Text = "Finish or cancel the other field edit first.";
                other.Focus();
                return;
            }
            string text = box.Text ?? "";
            _postProcessingDraft = text == field.Text ? null : new(view, input, text);
            _postProcessingDraftBox = _postProcessingDraft is not null ? box : null;
            set.IsEnabled = _postProcessingDraft is not null;
            ShowDocumentState(_documentState);
        };
        void Submit()
        {
            if (_postProcessingDraft is not { } draft || _postProcessingDraftBox != box ||
                !draft.CanSubmit(_postProcessingView) || _postProcessingPending is not null ||
                _planarReflectionPending || _leaveInProgress || _worker is not { } worker) return;
            if (!InspectorModel.TryParse(field, draft.Text, out PropertyValue value, out string error))
            {
                _postProcessingNotice.Text = error;
                return;
            }
            if (value == input.Target.Value) { Reset(); return; }
            if (!worker.CommitPostProcessing(draft, value, result => SettlePostProcessing(worker, draft, result)))
            {
                _postProcessingNotice.Text = "The camera or edit changed. Refresh before retrying.";
                return;
            }
            _postProcessingPending = draft;
            box.IsReadOnly = true;
            set.IsEnabled = false;
            _postProcessingNotice.Text = "Committing " + field.Path + "…";
        }
        set.Click += (_, _) => Submit();
        box.KeyDown += (_, e) =>
        {
            if (_postProcessingPending?.View == view || _postProcessingDraftBox != box) return;
            if (e.Key == Key.Escape) { Reset(); e.Handled = true; }
            else if (e.Key == Key.Enter) { Submit(); e.Handled = true; }
        };

        var labelControl = EditorVisuals.Secondary(label);
        labelControl.VerticalAlignment = VerticalAlignment.Center;
        if (InspectorColor.IsColorField(field))
        {
            Button swatch = BuildPostProcessingColorSwatch(view, field, label, box, () => Submit());
            var row = EditorVisuals.Columns("Auto,*,Auto,Auto", labelControl, box, swatch, set);
            row.ColumnSpacing = 6;
            row.Tag = field.Path;
            return row;
        }
        var standardRow = EditorVisuals.Columns("1.1*,1*,Auto", labelControl, box, set);
        standardRow.ColumnSpacing = 6;
        standardRow.Tag = field.Path;
        return standardRow;
    }

    private Button BuildPostProcessingColorSwatch(PostProcessingView view, InspectorField field, string label,
        TextBox box, Action submit)
    {
        Vector3 ReadColor() => InspectorModel.TryParse(field, box.Text ?? "", out PropertyValue pv, out _) &&
            pv.TryGetVec3(out Vector3 vec)
            ? vec
            : field.Value is PropertyValue fv && fv.TryGetVec3(out Vector3 fallback) ? fallback : Vector3.One;

        var swatch = new Button
        {
            MinWidth = 22, Width = 22, MinHeight = 22, Height = 22,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = EditorVisuals.LineStrong,
            IsEnabled = view.Writable && field.Editable && field.Present && _postProcessingStale is null &&
                        _postProcessingPending is null && !_planarReflectionPending,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
        };
        AutomationProperties.SetName(swatch, field.Path + " color swatch");
        void SyncSwatch()
        {
            Vector3 lin = ReadColor();
            var (r, g, b) = InspectorColor.ToPreviewSrgb(lin);
            swatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
            ToolTip.SetTip(swatch, $"{label}: {InspectorColor.ToHex(lin)} (click to edit)");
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
            [AutomationProperties.NameProperty] = $"{field.Path} {channel} slider",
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
        AutomationProperties.SetName(hexBox, field.Path + " hex");
        var hexError = EditorVisuals.Secondary("");
        hexError.Foreground = EditorVisuals.Error;
        hexError.FontSize = 11;
        hexError.IsVisible = false;

        var cancelBtn = new Button { Content = "Cancel" };
        cancelBtn.Classes.Add("workspace-command");
        var applyBtn = new Button { Content = "Apply" };
        applyBtn.Classes.Add("workspace-command");
        applyBtn.Classes.Add("workspace-primary");
        AutomationProperties.SetName(applyBtn, "Apply " + field.Path + " color");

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
            applyBtn.IsEnabled = view.Writable && field.Editable;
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

        sliderR.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnSliderChanged(); };
        sliderG.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnSliderChanged(); };
        sliderB.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnSliderChanged(); };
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
            if (!view.Writable || !field.Editable || !field.Present || !ReferenceEquals(view, _postProcessingView) ||
                _postProcessingStale is not null || _postProcessingPending is not null || _planarReflectionPending ||
                PlaytestActive || _leaveInProgress || _recoveryDecision)
            {
                Dispatcher.UIThread.Post(colorFlyout.Hide);
                return;
            }
            if (_postProcessingDraftBox is not null && _postProcessingDraftBox != box)
            {
                _postProcessingNotice.Text = "Finish or cancel the other field edit first.";
                _postProcessingDraftBox.Focus();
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
            string formatted = InspectorColor.FormatLinearVec3(draftColor);
            if (box.Text != formatted) box.Text = formatted;
            submit();
        };
        swatch.Flyout = colorFlyout;
        return swatch;
    }

    private void SettlePostProcessing(EditorWorker worker, PostProcessingDraft draft, BatchReplayResult result)
    {
        if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_postProcessingPending, draft)) return;
        _postProcessingPending = null;
        bool current = ReferenceEquals(_postProcessingView, draft.View);
        if (result.State == BatchReplayState.Committed)
        {
            if (ReferenceEquals(_postProcessingDraft, draft))
            {
                _postProcessingDraft = null;
                _postProcessingDraftBox = null;
            }
            if (ReferenceEquals(_postProcessingStale, draft))
            {
                _postProcessingStale = null;
                if (_postProcessingDraft is null) BuildPostProcessingFields();
            }
        }
        else if (ReferenceEquals(_postProcessingDraft, draft))
        {
            RetirePostProcessingDraft();
            BuildPostProcessingFields();
        }
        if (current)
        {
            _postProcessingNotice.Text = result.Notice;
            if (result.State != BatchReplayState.Committed) worker.ShowPostProcessing(true);
        }
        if (current && _postProcessingVisible && _postProcessingDraft is null) _editLine.Text = result.Notice;
        _log.Write("post processing: " + result.Notice);
        ShowDocumentState(_documentState);
    }
}
