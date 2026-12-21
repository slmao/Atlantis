using System;
using System.Collections.Generic;
using System.Globalization;
using Atlantis.Ui.Core.Bindings;

namespace RpgInventory.GameLogic;

public readonly record struct RpgPendingEquip(string ItemId, RpgEquipSlot TargetSlot, string ReplacedItemId, ulong ConfirmToken = 0);

// Authoritative RPG inventory & equipment state machine; UI widgets never mutate items directly (Spec 0267 R2, ADR 0304, Spec 0272 R2).
public sealed class RpgInventoryState
{
    private readonly List<RpgItemRecord> _items = new(1024);
    private readonly Dictionary<string, int> _indexById = new(StringComparer.Ordinal);
    private readonly List<UiCollectionItem> _filteredView = new(1024);
    private readonly string?[] _equippedIds = new string?[3];
    private ulong _equipStateVersion;

    public RpgDatasetPreset Preset { get; private set; }
    public int Seed { get; private set; } = RpgInventoryDataset.DefaultSeed;
    public string DatasetDigest { get; private set; } = string.Empty;
    public int Gold { get; private set; } = 12500;
    public int Gems { get; private set; } = 240;
    public RpgItemCategory ActiveCategory { get; private set; } = RpgItemCategory.All;
    public string? SelectedItemId { get; private set; }
    public RpgPendingEquip? PendingReplace { get; private set; }
    public string LastFeedback { get; private set; } = "Ready";
    public int EquipMutationCount { get; private set; }
    public int ConsumeMutationCount { get; private set; }
    public int RejectedRequestCount { get; private set; }
    public ulong Version { get; private set; }

    public IReadOnlyList<RpgItemRecord> AllItems => _items;
    public IReadOnlyList<UiCollectionItem> FilteredUiItems => _filteredView;
    public string? GetEquippedItemId(RpgEquipSlot slot) => _equippedIds[(int)slot];

    public void LoadPreset(RpgDatasetPreset preset, int seed = RpgInventoryDataset.DefaultSeed)
    {
        RpgInventorySnapshot snap = RpgInventoryDataset.CreateSnapshot(preset, seed);
        Preset = snap.Preset;
        Seed = snap.Seed;
        DatasetDigest = snap.Digest;
        Gold = snap.Gold;
        Gems = snap.Gems;
        ActiveCategory = RpgItemCategory.All;
        PendingReplace = null;
        _equippedIds[0] = null;
        _equippedIds[1] = null;
        _equippedIds[2] = null;
        _equipStateVersion++;
        _items.Clear();
        _indexById.Clear();
        for (int i = 0; i < snap.Items.Count; ++i)
        {
            _indexById[snap.Items[i].Id] = i;
            _items.Add(snap.Items[i]);
        }
        if (snap.InitialWeaponId is not null && _indexById.ContainsKey(snap.InitialWeaponId))
            _equippedIds[(int)RpgEquipSlot.Weapon] = snap.InitialWeaponId;
        SelectedItemId = _items.Count > 0 ? _items[0].Id : null;
        LastFeedback = $"Loaded {preset} ({_items.Count} items)";
        RebuildFilteredView();
        Version++;
    }

    public bool TryGetItem(string? itemId, out RpgItemRecord? item)
    {
        if (!string.IsNullOrEmpty(itemId) && _indexById.TryGetValue(itemId, out int idx))
        {
            item = _items[idx];
            return true;
        }
        item = null;
        return false;
    }

    public bool IsVisibleInCurrentCategory(RpgItemRecord item) =>
        ActiveCategory == RpgItemCategory.All || item.Category == ActiveCategory;

    public bool IsItemVisibleInActiveFilter(string? itemId) =>
        TryGetItem(itemId, out RpgItemRecord? item) && item is not null && IsVisibleInCurrentCategory(item);

    public void SetCategory(RpgItemCategory category)
    {
        if (ActiveCategory == category) return;
        ActiveCategory = category;
        LastFeedback = $"Filter: {category}";
        RebuildFilteredView();
        ReconcileSelectionToFilteredView();
        Version++;
    }

    public bool SelectItem(string? itemId)
    {
        if (string.IsNullOrEmpty(itemId) || !IsItemVisibleInActiveFilter(itemId)) return false;
        if (string.Equals(SelectedItemId, itemId, StringComparison.Ordinal)) return true;
        SelectedItemId = itemId;
        Version++;
        return true;
    }

    // Removes an item from live bag data (e.g. trade/expiry mid-drag or mid-confirm) and reconciles slots/selection.
    public bool RemoveItemLive(string itemId)
    {
        if (!_indexById.TryGetValue(itemId, out int idx)) return false;
        _items.RemoveAt(idx);
        RebuildIndex();
        for (int s = 0; s < _equippedIds.Length; ++s)
        {
            if (string.Equals(_equippedIds[s], itemId, StringComparison.Ordinal))
            {
                _equippedIds[s] = null;
                _equipStateVersion++;
            }
        }
        if (PendingReplace is { } pr &&
            (string.Equals(pr.ItemId, itemId, StringComparison.Ordinal) ||
             string.Equals(pr.ReplacedItemId, itemId, StringComparison.Ordinal)))
            PendingReplace = null;
        LastFeedback = $"Item removed: {itemId}";
        RebuildFilteredView();
        ReconcileSelectionToFilteredView();
        Version++;
        return true;
    }

    // Swaps an existing item slot to a new business ID in-place and clears stale equipped/pending references (Spec 0272 R2).
    public bool ReplaceItemKeyLive(string oldItemId, RpgItemRecord replacement)
    {
        if (!_indexById.TryGetValue(oldItemId, out int idx)) return false;
        _items[idx] = replacement;
        RebuildIndex();
        for (int s = 0; s < _equippedIds.Length; ++s)
        {
            if (string.Equals(_equippedIds[s], oldItemId, StringComparison.Ordinal))
            {
                _equippedIds[s] = null;
                _equipStateVersion++;
            }
        }
        if (string.Equals(SelectedItemId, oldItemId, StringComparison.Ordinal)) SelectedItemId = replacement.Id;
        if (PendingReplace is { } pr &&
            (string.Equals(pr.ItemId, oldItemId, StringComparison.Ordinal) ||
             string.Equals(pr.ReplacedItemId, oldItemId, StringComparison.Ordinal)))
            PendingReplace = null;
        LastFeedback = $"Item key swapped: {oldItemId} -> {replacement.Id}";
        RebuildFilteredView();
        ReconcileSelectionToFilteredView();
        Version++;
        return true;
    }

    public bool RequestEquip(string? itemId, RpgEquipSlot targetSlot, out bool requiresConfirm)
    {
        requiresConfirm = false;
        if (!TryGetItem(itemId, out RpgItemRecord? item) || item is null)
        {
            RejectedRequestCount++;
            LastFeedback = "Equip rejected: item missing.";
            Version++;
            return false;
        }
        if (item.Disabled)
        {
            RejectedRequestCount++;
            LastFeedback = $"Equip rejected: {item.Name} is disabled.";
            Version++;
            return false;
        }
        if (!MatchesSlot(item.Category, targetSlot))
        {
            RejectedRequestCount++;
            LastFeedback = $"Equip rejected: {item.Category} does not fit {targetSlot}.";
            Version++;
            return false;
        }

        string? current = _equippedIds[(int)targetSlot];
        if (string.Equals(current, item.Id, StringComparison.Ordinal))
        {
            LastFeedback = $"{item.Name} is already equipped.";
            Version++;
            return false;
        }

        if (!string.IsNullOrEmpty(current))
        {
            PendingReplace = new RpgPendingEquip(item.Id, targetSlot, current, _equipStateVersion);
            requiresConfirm = true;
            LastFeedback = $"Confirm replacing {current} with {item.Id}?";
            Version++;
            return true;
        }

        _equippedIds[(int)targetSlot] = item.Id;
        _equipStateVersion++;
        EquipMutationCount++;
        LastFeedback = $"Equipped {item.Name} -> {targetSlot}.";
        RebuildFilteredView();
        Version++;
        return true;
    }

    public bool ConfirmPendingReplace()
    {
        if (PendingReplace is not { } pending)
        {
            RejectedRequestCount++;
            return false;
        }
        PendingReplace = null;
        if (!TryGetItem(pending.ItemId, out RpgItemRecord? item) || item is null || item.Disabled || !MatchesSlot(item.Category, pending.TargetSlot))
        {
            RejectedRequestCount++;
            LastFeedback = "Replace aborted: item no longer valid.";
            Version++;
            return false;
        }
        string? liveEquipped = _equippedIds[(int)pending.TargetSlot];
        if (pending.ConfirmToken != _equipStateVersion || !string.Equals(liveEquipped, pending.ReplacedItemId, StringComparison.Ordinal))
        {
            RejectedRequestCount++;
            LastFeedback = "Replace aborted: target slot changed while confirmation was open.";
            Version++;
            return false;
        }
        _equippedIds[(int)pending.TargetSlot] = item.Id;
        _equipStateVersion++;
        EquipMutationCount++;
        LastFeedback = $"Replaced {pending.TargetSlot} with {item.Name}.";
        RebuildFilteredView();
        Version++;
        return true;
    }

    public void CancelPendingReplace()
    {
        if (PendingReplace is null) return;
        PendingReplace = null;
        LastFeedback = "Equipment replacement cancelled.";
        Version++;
    }

    public bool ActivateSelectedItem(out bool requiresConfirm)
    {
        requiresConfirm = false;
        if (!TryGetItem(SelectedItemId, out RpgItemRecord? item) || item is null || item.Disabled || !IsVisibleInCurrentCategory(item))
        {
            RejectedRequestCount++;
            LastFeedback = "Cannot activate disabled, missing, or filtered-out item.";
            Version++;
            return false;
        }
        if (item.Category == RpgItemCategory.Consumable)
        {
            int idx = _indexById[item.Id];
            if (item.Quantity <= 1)
            {
                _items.RemoveAt(idx);
                RebuildIndex();
                RebuildFilteredView();
                SelectedItemId = _filteredView.Count > 0 ? _filteredView[0].Key : null;
            }
            else
            {
                _items[idx] = item with { Quantity = item.Quantity - 1 };
                RebuildFilteredView();
            }
            ConsumeMutationCount++;
            LastFeedback = $"Consumed {item.Name}.";
            Version++;
            return true;
        }
        RpgEquipSlot slot = item.Category switch
        {
            RpgItemCategory.Weapon => RpgEquipSlot.Weapon,
            RpgItemCategory.Armor => RpgEquipSlot.Armor,
            _ => RpgEquipSlot.Accessory,
        };
        return RequestEquip(item.Id, slot, out requiresConfirm);
    }

    public string FormatSlotLabel(RpgEquipSlot slot)
    {
        string? eqId = _equippedIds[(int)slot];
        if (TryGetItem(eqId, out RpgItemRecord? it) && it is not null)
            return $"{slot}: {it.Name}";
        return $"{slot}: Empty";
    }

    public string FormatSlotState(RpgEquipSlot slot) =>
        !string.IsNullOrEmpty(_equippedIds[(int)slot]) ? "equipped" : "empty";

    public string FormatSelectedCompare()
    {
        if (!TryGetItem(SelectedItemId, out RpgItemRecord? sel) || sel is null) return "Equipped delta: +0";
        if (sel.Category == RpgItemCategory.Consumable) return $"Stack qty: x{sel.Quantity}";
        RpgEquipSlot slot = sel.Category == RpgItemCategory.Weapon ? RpgEquipSlot.Weapon : (sel.Category == RpgItemCategory.Armor ? RpgEquipSlot.Armor : RpgEquipSlot.Accessory);
        TryGetItem(_equippedIds[(int)slot], out RpgItemRecord? cur);
        int dAtk = sel.Attack - (cur?.Attack ?? 0);
        int dDef = sel.Defense - (cur?.Defense ?? 0);
        return string.Create(CultureInfo.InvariantCulture, $"vs {slot}: ATK {dAtk:+#;-#;0} | DEF {dDef:+#;-#;0}");
    }

    private static bool MatchesSlot(RpgItemCategory cat, RpgEquipSlot slot) => (cat, slot) switch
    {
        (RpgItemCategory.Weapon, RpgEquipSlot.Weapon) => true,
        (RpgItemCategory.Armor, RpgEquipSlot.Armor) => true,
        (RpgItemCategory.Accessory, RpgEquipSlot.Accessory) => true,
        _ => false,
    };

    private void RebuildIndex()
    {
        _indexById.Clear();
        for (int i = 0; i < _items.Count; ++i) _indexById[_items[i].Id] = i;
    }

    private void ReconcileSelectionToFilteredView()
    {
        if (!string.IsNullOrEmpty(SelectedItemId) && IsItemVisibleInActiveFilter(SelectedItemId))
            return;
        SelectedItemId = _filteredView.Count > 0 ? _filteredView[0].Key : null;
    }

    private void RebuildFilteredView()
    {
        _filteredView.Clear();
        for (int i = 0; i < _items.Count; ++i)
        {
            RpgItemRecord it = _items[i];
            if (ActiveCategory != RpgItemCategory.All && it.Category != ActiveCategory) continue;
            bool isEq = string.Equals(_equippedIds[0], it.Id, StringComparison.Ordinal) ||
                        string.Equals(_equippedIds[1], it.Id, StringComparison.Ordinal) ||
                        string.Equals(_equippedIds[2], it.Id, StringComparison.Ordinal);
            string? badge = isEq ? "EQP" : (it.Disabled ? "LCK" : (it.Quantity > 1 ? $"x{it.Quantity}" : null));
            _filteredView.Add(new UiCollectionItem(it.Id, it.Name, Badge: badge, Disabled: it.Disabled));
        }
    }
}
