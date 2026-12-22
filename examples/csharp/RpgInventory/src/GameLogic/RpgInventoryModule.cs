using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace RpgInventory.GameLogic;

// Official M9 RPG Inventory & Equipment game module consuming Atlantis.Ui.Core + IGameContext.Ui at 0 B/frame (Spec 0267 R2/R4).
public sealed class RpgInventoryModule : IGameModule
{
    public static readonly AssetGuid StageSceneGuid = AssetGuid.Parse("26700000-0000-4000-8000-000000000001");

    private readonly string? _uiRootOverride;
    private readonly RpgDatasetPreset _initialPreset;
    private readonly UiInputAdapter _uiInput = new();
    private readonly UiFontRegistry _uiFonts = new();
    private readonly UiDataContext _uiData = new();
    private readonly RpgInventoryState _state = new();
    private readonly List<string> _actionHistory = new(32);

    private UiProjectCatalog? _uiCatalog;
    private UiAssetTextureResolver? _uiTextures;
    private UiDocument? _screenDoc;
    private UiInstance? _activeUi;
    private ulong _uiFrame;
    private ulong _syncedStateVersion = ulong.MaxValue;
    private bool _hadPendingReplace;
    private bool _recordActionHistory;

    private UiPortId _pGold = UiPortId.Invalid;
    private UiPortId _pGems = UiPortId.Invalid;
    private UiPortId _pSummary = UiPortId.Invalid;
    private UiPortId _pItems = UiPortId.Invalid;
    private UiPortId _pEqWeaponLabel = UiPortId.Invalid;
    private UiPortId _pEqWeaponState = UiPortId.Invalid;
    private UiPortId _pEqArmorLabel = UiPortId.Invalid;
    private UiPortId _pEqArmorState = UiPortId.Invalid;
    private UiPortId _pEqAccLabel = UiPortId.Invalid;
    private UiPortId _pEqAccState = UiPortId.Invalid;
    private UiPortId _pDetailTitle = UiPortId.Invalid;
    private UiPortId _pDetailRarity = UiPortId.Invalid;
    private UiPortId _pDetailStats = UiPortId.Invalid;
    private UiPortId _pDetailCompare = UiPortId.Invalid;
    private UiPortId _pDetailDesc = UiPortId.Invalid;
    private UiPortId _pDetailActionDisabled = UiPortId.Invalid;
    private UiPortId _pTooltip = UiPortId.Invalid;
    private UiPortId _pConfirmMsg = UiPortId.Invalid;
    private UiPortId _pStatus = UiPortId.Invalid;

    public RpgInventoryModule(string? uiRootDirectory = null, RpgDatasetPreset initialPreset = RpgDatasetPreset.Full1000, bool recordActionHistory = false)
    {
        _uiRootOverride = uiRootDirectory;
        _initialPreset = initialPreset;
        _recordActionHistory = recordActionHistory;
    }

    public RpgInventoryState State => _state;
    public UiInstance? ActiveUiInstance => _activeUi;
    public UiProjectCatalog? Catalog => _uiCatalog;
    public bool LoadedFromPackage { get; private set; }
    public int ActiveUiTextureCount => _uiTextures?.ActiveTextureCount ?? 0;
    public int UiReloadCount { get; private set; }
    public IReadOnlyList<string> ActionHistory => _actionHistory;

    public static InputActionMap CreateDefaultInputActions() =>
        new InputActionMap()
            .BindAction("Cancel", KeyCode.Escape)
            .BindAction("Submit", KeyCode.Enter, KeyCode.Space);

    public void OnStart(IGameContext context)
    {
        _state.LoadPreset(_initialPreset);
        LoadUiAssets(context);
        MountInventoryScreen(context);
    }

    public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) => MountInventoryScreen(context);

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (_activeUi is null) return;
        _activeUi.AttachViewport(context.Ui.ViewportWidth, context.Ui.ViewportHeight, context.Ui.SafeArea);
        SyncStateToUiIfDirty();
        UiInputSnapshot snap = _uiInput.Capture(context.Input, deltaTimeSeconds: fixedDeltaTime);
        _activeUi.ProcessInput(in snap, ++_uiFrame);
        DrainUiActions();
        _activeUi.AdvanceAnimations(fixedDeltaTime);
        SyncStateToUiIfDirty();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
        if (_activeUi is null) return;
        context.Ui.Submit(_activeUi.BuildBatches());
    }

    public void OnShutdown(IGameContext context)
    {
        DisposeActiveUi(context);
        _uiTextures?.Dispose();
        _uiTextures = null;
    }

    // Drives one deterministic multi-device input snapshot (MouseKeyboard/Touch/Gamepad) and settles GameLogic intents.
    public UiInputResult ProcessReplayInput(in UiInputSnapshot snapshot, float dtSeconds = 1f / 60f)
    {
        if (_activeUi is null) throw new InvalidOperationException("RpgInventoryModule UI is not mounted.");
        SyncStateToUiIfDirty();
        UiInputResult res = _activeUi.ProcessInput(in snapshot, ++_uiFrame);
        DrainUiActions();
        _activeUi.AdvanceAnimations(dtSeconds);
        SyncStateToUiIfDirty();
        _activeUi.UpdateLayout();
        return res;
    }

    public void SwitchDatasetPreset(RpgDatasetPreset preset)
    {
        _state.LoadPreset(preset);
        SyncStateToUiIfDirty();
        _activeUi?.UpdateLayout();
    }

    public void ReloadUi(IGameContext context)
    {
        DisposeActiveUi(context);
        MountInventoryScreen(context);
        UiReloadCount++;
    }

    private void LoadUiAssets(IGameContext context)
    {
        string? uiDir = ResolveUiDirectory(out bool fromPackage);
        if (uiDir is null) return;
        LoadedFromPackage = fromPackage;

        var (cat, _) = UiProjectCatalog.LoadFromDirectory(uiDir);
        if (cat is null) return;
        _uiCatalog = cat;
        _uiTextures?.Dispose();
        _uiTextures = new UiAssetTextureResolver(context.Ui, cat, uiDir);

        string screenPath = Path.Combine(uiDir, "inventory_screen.ui.json");
        if (File.Exists(screenPath))
        {
            var (doc, _) = UiDocumentCodec.Parse(File.ReadAllText(screenPath, Encoding.UTF8));
            _screenDoc = doc;
        }

        _pGold = _uiData.RegisterPort("currency.goldText", UiPropKind.String);
        _pGems = _uiData.RegisterPort("currency.gemsText", UiPropKind.String);
        _pSummary = _uiData.RegisterPort("inventory.summaryText", UiPropKind.String);
        _pItems = _uiData.RegisterPort("inventory.items", UiPropKind.StringList);
        _pEqWeaponLabel = _uiData.RegisterPort("equip.weapon.label", UiPropKind.String);
        _pEqWeaponState = _uiData.RegisterPort("equip.weapon.state", UiPropKind.String);
        _pEqArmorLabel = _uiData.RegisterPort("equip.armor.label", UiPropKind.String);
        _pEqArmorState = _uiData.RegisterPort("equip.armor.state", UiPropKind.String);
        _pEqAccLabel = _uiData.RegisterPort("equip.accessory.label", UiPropKind.String);
        _pEqAccState = _uiData.RegisterPort("equip.accessory.state", UiPropKind.String);
        _pDetailTitle = _uiData.RegisterPort("detail.title", UiPropKind.String);
        _pDetailRarity = _uiData.RegisterPort("detail.rarity", UiPropKind.String);
        _pDetailStats = _uiData.RegisterPort("detail.stats", UiPropKind.String);
        _pDetailCompare = _uiData.RegisterPort("detail.compare", UiPropKind.String);
        _pDetailDesc = _uiData.RegisterPort("detail.description", UiPropKind.String);
        _pDetailActionDisabled = _uiData.RegisterPort("detail.actionDisabled", UiPropKind.Bool);
        _pTooltip = _uiData.RegisterPort("tooltip.text", UiPropKind.String);
        _pConfirmMsg = _uiData.RegisterPort("confirm.message", UiPropKind.String);
        _pStatus = _uiData.RegisterPort("status.feedback", UiPropKind.String);
    }

    private void MountInventoryScreen(IGameContext context)
    {
        DisposeActiveUi(context);
        if (_screenDoc is null) return;
        _syncedStateVersion = ulong.MaxValue;
        UiFontRegistry fonts = _uiCatalog is { HasBakedFonts: true } ? _uiCatalog.Fonts : _uiFonts;
        _activeUi = new UiInstance(_screenDoc, fonts, _uiTextures, _uiCatalog, _uiData, "en");
        _activeUi.AttachViewport(context.Ui.ViewportWidth, context.Ui.ViewportHeight, context.Ui.SafeArea);
        SyncStateToUiIfDirty();
        _activeUi.UpdateLayout();
        // Establish cold-start default focus so keyboard/gamepad navigation works without injected focus (Spec 0272 R7).
        if (_state.SelectedItemId is null || !(_activeUi.GetVirtualCollection("InventoryGrid")?.FocusKey(_state.SelectedItemId) ?? false))
            _activeUi.EnsureInitialFocus();
        context.Ui.Submit(_activeUi.BuildBatches());
    }

    private void DisposeActiveUi(IGameContext context)
    {
        if (_activeUi is null) return;
        _activeUi.Dispose();
        _activeUi = null;
        context.Ui.Clear();
    }

    private void DrainUiActions()
    {
        if (_activeUi is null) return;
        while (_activeUi.Actions.TryDequeue(out UiActionEvent ev))
        {
            if (_recordActionHistory) _actionHistory.Add($"{ev.ActionId}:{ev.ItemKey ?? ""}");
            switch (ev.ActionId)
            {
                case "category.all":
                    _state.SetCategory(RpgItemCategory.All);
                    _activeUi.SetControllerPage("category", "all");
                    break;
                case "category.weapon":
                    _state.SetCategory(RpgItemCategory.Weapon);
                    _activeUi.SetControllerPage("category", "weapon");
                    break;
                case "category.armor":
                    _state.SetCategory(RpgItemCategory.Armor);
                    _activeUi.SetControllerPage("category", "armor");
                    break;
                case "category.consumable":
                    _state.SetCategory(RpgItemCategory.Consumable);
                    _activeUi.SetControllerPage("category", "consumable");
                    break;
                case "inventory.select":
                    if (_state.SelectItem(ev.ItemKey) && _state.TryGetItem(ev.ItemKey, out RpgItemRecord? sel) && sel is not null)
                        _activeUi.ShowTooltip("ItemTooltip", text: $"{sel.Name} ({sel.Rarity})");
                    break;
                case "equipment.dropWeapon":
                    HandleEquipIntent(ev.ItemKey, RpgEquipSlot.Weapon);
                    break;
                case "equipment.dropArmor":
                    HandleEquipIntent(ev.ItemKey, RpgEquipSlot.Armor);
                    break;
                case "equipment.dropAccessory":
                    HandleEquipIntent(ev.ItemKey, RpgEquipSlot.Accessory);
                    break;
                case "equipment.selectWeapon":
                    _state.SelectItem(_state.GetEquippedItemId(RpgEquipSlot.Weapon));
                    break;
                case "equipment.selectArmor":
                    _state.SelectItem(_state.GetEquippedItemId(RpgEquipSlot.Armor));
                    break;
                case "equipment.selectAccessory":
                    _state.SelectItem(_state.GetEquippedItemId(RpgEquipSlot.Accessory));
                    break;
                case "detail.equipOrUse":
                    if (_state.ActivateSelectedItem(out bool needConfirm) && needConfirm)
                        _activeUi.OpenOverlay("ConfirmDialog");
                    break;
                case "confirm.accept":
                    _state.ConfirmPendingReplace();
                    _activeUi.CloseOverlay("ConfirmDialog", cancelled: false);
                    break;
                case "confirm.cancel":
                    _state.CancelPendingReplace();
                    _activeUi.CloseOverlay("ConfirmDialog", cancelled: true);
                    break;
            }
        }
    }

    private void HandleEquipIntent(string? itemKey, RpgEquipSlot slot)
    {
        if (_activeUi is null) return;
        if (_state.RequestEquip(itemKey, slot, out bool requiresConfirm) && requiresConfirm)
            _activeUi.OpenOverlay("ConfirmDialog");
    }

    // Version-gated UiDataContext sync guarantees 0 B/frame steady state when authoritative inventory state has not changed.
    private void SyncStateToUiIfDirty()
    {
        if (_syncedStateVersion == _state.Version) return;
        _syncedStateVersion = _state.Version;

        _uiData.SetString(_pGold, string.Create(CultureInfo.InvariantCulture, $"Gold: {_state.Gold:N0}"));
        _uiData.SetString(_pGems, string.Create(CultureInfo.InvariantCulture, $"Gems: {_state.Gems:N0}"));
        _uiData.SetString(_pSummary, string.Create(CultureInfo.InvariantCulture, $"Bag {_state.FilteredUiItems.Count} / {_state.AllItems.Count}"));
        _uiData.SetItems(_pItems, _state.FilteredUiItems);

        _uiData.SetString(_pEqWeaponLabel, _state.FormatSlotLabel(RpgEquipSlot.Weapon));
        _uiData.SetString(_pEqWeaponState, _state.FormatSlotState(RpgEquipSlot.Weapon));
        _uiData.SetString(_pEqArmorLabel, _state.FormatSlotLabel(RpgEquipSlot.Armor));
        _uiData.SetString(_pEqArmorState, _state.FormatSlotState(RpgEquipSlot.Armor));
        _uiData.SetString(_pEqAccLabel, _state.FormatSlotLabel(RpgEquipSlot.Accessory));
        _uiData.SetString(_pEqAccState, _state.FormatSlotState(RpgEquipSlot.Accessory));

        if (_state.TryGetItem(_state.SelectedItemId, out RpgItemRecord? sel) && sel is not null)
        {
            _uiData.SetString(_pDetailTitle, sel.Name);
            _uiData.SetString(_pDetailRarity, sel.Rarity.ToString());
            _uiData.SetString(_pDetailStats, string.Create(CultureInfo.InvariantCulture, $"ATK +{sel.Attack} | DEF +{sel.Defense}"));
            _uiData.SetString(_pDetailCompare, _state.FormatSelectedCompare());
            _uiData.SetString(_pDetailDesc, sel.Description);
            _uiData.SetBool(_pDetailActionDisabled, sel.Disabled);
            _uiData.SetString(_pTooltip, $"{sel.Name} ({sel.Rarity})");
        }
        else
        {
            _uiData.SetString(_pDetailTitle, "Bag Empty");
            _uiData.SetString(_pDetailRarity, "-");
            _uiData.SetString(_pDetailStats, "ATK +0 | DEF +0");
            _uiData.SetString(_pDetailCompare, "Equipped delta: +0");
            _uiData.SetString(_pDetailDesc, "No items available in this category.");
            _uiData.SetBool(_pDetailActionDisabled, true);
            _uiData.SetString(_pTooltip, string.Empty);
        }

        if (_state.PendingReplace is { } pr && _state.TryGetItem(pr.ItemId, out RpgItemRecord? next) && next is not null)
        {
            _hadPendingReplace = true;
            _uiData.SetString(_pConfirmMsg, $"Replace {pr.TargetSlot} ({pr.ReplacedItemId}) with {next.Name}?");
        }
        else
        {
            _uiData.SetString(_pConfirmMsg, "Replace equipped item?");
            if (_hadPendingReplace && _activeUi is not null && _activeUi.IsOverlayOpen("ConfirmDialog"))
                _activeUi.CloseOverlay("ConfirmDialog", cancelled: true);
            _hadPendingReplace = false;
        }
        _uiData.SetString(_pStatus, _state.LastFeedback);
        _activeUi?.SyncBindings();
    }

    private string? ResolveUiDirectory(out bool fromPackage)
    {
        fromPackage = false;
        if (!string.IsNullOrWhiteSpace(_uiRootOverride) && Directory.Exists(_uiRootOverride))
        {
            fromPackage = File.Exists(Path.Combine(_uiRootOverride, "ui_package_manifest.json"));
            return _uiRootOverride;
        }
        string packagedBase = Path.Combine(AppContext.BaseDirectory, "cooked", "ui_package");
        if (Directory.Exists(packagedBase)) { fromPackage = true; return packagedBase; }
        string baseSrc = Path.Combine(AppContext.BaseDirectory, "assets", "ui");
        if (Directory.Exists(baseSrc)) return baseSrc;
        string cwdPkg = Path.Combine(Directory.GetCurrentDirectory(), "cooked", "ui_package");
        if (Directory.Exists(cwdPkg)) { fromPackage = true; return cwdPkg; }
        string cwdSrc = Path.Combine(Directory.GetCurrentDirectory(), "assets", "ui");
        if (Directory.Exists(cwdSrc)) return cwdSrc;
        return null;
    }
}
