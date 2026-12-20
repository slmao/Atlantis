using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RpgInventory.GameLogic;

public enum RpgItemCategory : byte
{
    All = 0,
    Weapon = 1,
    Armor = 2,
    Accessory = 3,
    Consumable = 4,
}

public enum RpgEquipSlot : byte
{
    Weapon = 0,
    Armor = 1,
    Accessory = 2,
}

public enum RpgItemRarity : byte
{
    Common = 0,
    Uncommon = 1,
    Rare = 2,
    Epic = 3,
    Legendary = 4,
}

public enum RpgDatasetPreset : byte
{
    Empty = 0,
    Single = 1,
    Full1000 = 2,
}

public sealed record RpgItemRecord(
    string Id,
    string Name,
    RpgItemCategory Category,
    RpgItemRarity Rarity,
    int Attack,
    int Defense,
    int Quantity,
    bool Disabled,
    string Description);

public sealed record RpgInventorySnapshot(
    RpgDatasetPreset Preset,
    int Seed,
    string Digest,
    int Gold,
    int Gems,
    string? InitialWeaponId,
    IReadOnlyList<RpgItemRecord> Items);

// Deterministic seeded 0/1/1,000 RPG inventory dataset generator with SHA-256 digests (Spec 0267 R2, ADR 0304).
public static class RpgInventoryDataset
{
    public const int DefaultSeed = 20261221;

    private static readonly string[] WeaponNames = { "Iron Longsword", "Mythril Saber", "Frostfang Halberd", "Stormcaller Bow" };
    private static readonly string[] ArmorNames = { "Vanguard Plate", "Shadowweave Tunic", "Aegis Greaves", "Runic Helm" };
    private static readonly string[] AccessoryNames = { "Ring of Focus", "Ember Amulet", "Windstrider Charm", "Astral Signet" };
    private static readonly string[] ConsumableNames = { "Crimson Elixir", "Mana Draught", "Antidote Vial", "Phoenix Tonic" };

    public static RpgInventorySnapshot CreateSnapshot(RpgDatasetPreset preset, int seed = DefaultSeed)
    {
        var items = new List<RpgItemRecord>(preset == RpgDatasetPreset.Full1000 ? 1000 : 1);
        string? initialWeapon = null;

        if (preset == RpgDatasetPreset.Single)
        {
            items.Add(new RpgItemRecord(
                "rpg_0000", "Sunforged Greatsword / 炎阳大剑", RpgItemCategory.Weapon, RpgItemRarity.Epic,
                Attack: 42, Defense: 4, Quantity: 1, Disabled: false,
                Description: "A balanced greatsword forged for single-item inventory verification."));
        }
        else if (preset == RpgDatasetPreset.Full1000)
        {
            var rng = new Random(seed);
            // Fixed edge-case prefix: starter weapon, duplicate names with distinct IDs, disabled relic, ultra-long bilingual name, consumable, armor, accessory.
            items.Add(new RpgItemRecord("rpg_0000", "Traveler's Blade", RpgItemCategory.Weapon, RpgItemRarity.Common, 12, 1, 1, false, "Standard issue starter blade equipped at launch."));
            items.Add(new RpgItemRecord("rpg_0001", "Iron Longsword", RpgItemCategory.Weapon, RpgItemRarity.Uncommon, 22, 2, 1, false, "Duplicate-name weapon instance A (ID rpg_0001)."));
            items.Add(new RpgItemRecord("rpg_0002", "Iron Longsword", RpgItemCategory.Weapon, RpgItemRarity.Rare, 31, 3, 1, false, "Duplicate-name weapon instance B with higher attack (ID rpg_0002)."));
            items.Add(new RpgItemRecord("rpg_0003", "Cursed Relic Blade", RpgItemCategory.Weapon, RpgItemRarity.Legendary, 99, 0, 1, true, "Disabled quest-locked weapon that cannot be equipped."));
            items.Add(new RpgItemRecord("rpg_0004", "Ancient Dragonscale Greatblade of Eternal Dawn / 永恒黎明远古龙鳞大剑 +9", RpgItemCategory.Weapon, RpgItemRarity.Legendary, 68, 8, 1, false, "Ultra-long bilingual EN/zh-CN item name verifying wrap & detail layout."));
            items.Add(new RpgItemRecord("rpg_0005", "Crimson Elixir", RpgItemCategory.Consumable, RpgItemRarity.Common, 0, 0, 5, false, "Restores 250 HP immediately when consumed."));
            items.Add(new RpgItemRecord("rpg_0006", "Vanguard Plate", RpgItemCategory.Armor, RpgItemRarity.Rare, 0, 34, 1, false, "Heavy steel armor suitable for Equipment Armor slot."));
            items.Add(new RpgItemRecord("rpg_0007", "Ring of Focus", RpgItemCategory.Accessory, RpgItemRarity.Epic, 6, 6, 1, false, "Boosts precision and mana regeneration."));
            initialWeapon = "rpg_0000";

            for (int i = 8; i < 1000; ++i)
            {
                RpgItemCategory cat = (i % 4) switch
                {
                    0 => RpgItemCategory.Weapon,
                    1 => RpgItemCategory.Armor,
                    2 => RpgItemCategory.Accessory,
                    _ => RpgItemCategory.Consumable,
                };
                RpgItemRarity rarity = (RpgItemRarity)(rng.Next(100) switch { < 45 => 0, < 72 => 1, < 89 => 2, < 97 => 3, _ => 4 });
                string baseName = cat switch
                {
                    RpgItemCategory.Weapon => WeaponNames[i % WeaponNames.Length],
                    RpgItemCategory.Armor => ArmorNames[i % ArmorNames.Length],
                    RpgItemCategory.Accessory => AccessoryNames[i % AccessoryNames.Length],
                    _ => ConsumableNames[i % ConsumableNames.Length],
                };
                string name = (i % 40 == 0) ? $"{baseName} #{i} / 远古锻造长名测试装备" : $"{baseName} #{i}";
                bool disabled = (i % 37 == 0);
                int atk = cat == RpgItemCategory.Weapon ? 14 + (int)rarity * 12 + (i % 9) : (cat == RpgItemCategory.Accessory ? 2 + (int)rarity * 3 : 0);
                int def = cat == RpgItemCategory.Armor ? 10 + (int)rarity * 10 + (i % 7) : (cat == RpgItemCategory.Accessory ? 2 + (int)rarity * 2 : 0);
                int qty = cat == RpgItemCategory.Consumable ? 1 + (i % 9) : 1;
                string desc = disabled
                    ? $"Level-locked {rarity} {cat} ({name}) awaiting class unlock."
                    : $"{rarity} {cat} (ID rpg_{i:D4}) with ATK +{atk}, DEF +{def}.";
                items.Add(new RpgItemRecord($"rpg_{i:D4}", name, cat, rarity, atk, def, qty, disabled, desc));
            }
        }

        string digest = ComputeDigest(preset, seed, items);
        return new RpgInventorySnapshot(preset, seed, digest, Gold: 12500, Gems: 240, initialWeapon, items);
    }

    public static string ComputeDigest(RpgDatasetPreset preset, int seed, IReadOnlyList<RpgItemRecord> items)
    {
        var sb = new StringBuilder(items.Count * 48 + 32);
        sb.Append(preset).Append('|').Append(seed.ToString(CultureInfo.InvariantCulture)).Append('|').Append(items.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        for (int i = 0; i < items.Count; ++i)
        {
            RpgItemRecord it = items[i];
            sb.Append(it.Id).Append('|').Append(it.Name).Append('|').Append((int)it.Category).Append('|').Append((int)it.Rarity)
              .Append('|').Append(it.Attack).Append('|').Append(it.Defense).Append('|').Append(it.Quantity).Append('|').Append(it.Disabled ? '1' : '0').Append('\n');
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }
}
