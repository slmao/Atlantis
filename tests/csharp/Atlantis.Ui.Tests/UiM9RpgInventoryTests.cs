using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0267 (UI-M9): Official RPG Inventory & Equipment project schema, packaging (T09/T10), responsive layout & 3-device parity tests.
internal static class UiM9RpgInventoryTests
{
    public static void Run(string fixturesDir)
    {
        string uiDir = Path.GetFullPath(Path.Combine(fixturesDir, "..", "..", "..", "..", "examples", "csharp", "RpgInventory", "assets", "ui"));
        Assert(Directory.Exists(uiDir), $"Official M9 RpgInventory UI dir not found: {uiDir}");

        TestProjectValidationHierarchyAndComponentDigest(uiDir);
        TestResponsiveFourViewportsAndBilingualLayout(uiDir);
        TestStandalonePackageBuildManifestAndReloadParity(uiDir);
        Console.WriteLine("PASS: ui-m9-rpg-inventory");
    }

    private static void TestProjectValidationHierarchyAndComponentDigest(string uiDir)
    {
        string cliDll = FindUiCliDll(uiDir);
        var (checkCode, checkOut) = RunDotnet(cliDll, $"check-project --ui-dir \"{uiDir}\"");
        Assert(checkCode == 0, $"M9 RpgInventory check-project failed (exit={checkCode}): {checkOut}");

        var (cat, catDiags) = UiProjectCatalog.LoadFromDirectory(uiDir);
        Assert(cat is not null && !catDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "M9 catalog must load cleanly.");
        Assert(cat!.Components.TryGet("ItemSlot@1.0.0", out UiComponentDefinition? slotDef) && slotDef is not null &&
               slotDef.Digest.StartsWith("sha256:", StringComparison.Ordinal) &&
               slotDef.Digest == slotDef.ComputeCanonicalDigest(),
            "M9 must register ItemSlot@1.0.0 with deterministic sha256 digest.");
        Console.WriteLine($"  ItemSlot@1.0.0 digest = {slotDef!.Digest}");

        string screenPath = Path.Combine(uiDir, "inventory_screen.ui.json");
        string raw = File.ReadAllText(screenPath, Encoding.UTF8);
        var (doc, parseDiags) = UiDocumentCodec.Parse(raw);
        Assert(doc is not null && parseDiags.Count == 0, "M9 inventory_screen.ui.json must parse cleanly.");

        // Blueprint Ch. 22 required InventoryScreen page structure.
        foreach (string id in new[] { "CurrencyBar", "CategoryTabs", "InventoryGrid", "EquipmentPanel", "equipWeaponSlot", "equipArmorSlot", "equipAccessorySlot", "ItemDetailPanel", "ItemTooltip", "DragPreview", "ConfirmDialog" })
            Assert(doc!.Root.FindNode(id) is not null, $"InventoryScreen must contain '{id}'.");

        UiWidgetCatalog widgets = UiWidgetCatalog.Default.CloneWithExtensions();
        cat.Components.RegisterAllInto(widgets);
        IReadOnlyList<UiDiagnostic> diags = UiDocumentValidator.Validate(doc!, widgets, cat);
        Assert(!diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error),
            $"M9 InventoryScreen must validate with 0 errors (got {string.Join("; ", diags.Select(static d => d.Message))}).");

        // T01 lossless round-trip.
        string s1 = UiDocumentCodec.Serialize(doc!);
        var (doc2, _) = UiDocumentCodec.Parse(s1);
        Assert(doc2 is not null && string.Equals(s1, UiDocumentCodec.Serialize(doc2), StringComparison.Ordinal), "M9 T01 serialize round-trip must be byte-identical.");
    }

    private static void TestResponsiveFourViewportsAndBilingualLayout(string uiDir)
    {
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(uiDir);
        UiDocument doc = UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(uiDir, "inventory_screen.ui.json"), Encoding.UTF8)).Document!;
        var data = new UiDataContext();
        var items = new List<UiCollectionItem>(1000);
        for (int i = 0; i < 1000; ++i)
            items.Add(new UiCollectionItem($"rpg_{i:D4}", i == 4 ? "Ancient Dragonscale Greatblade / 永恒黎明远古龙鳞大剑 +9" : $"Iron Longsword #{i}", Badge: i == 0 ? "EQP" : null, Disabled: i == 3));
        data.SetItems("inventory.items", items);
        data.SetString("equip.weapon.label", "Weapon: Traveler's Blade");
        data.SetString("equip.weapon.state", "equipped");

        using var ui = new UiInstance(doc, cat!.Fonts, catalog: cat, data: data, locale: "en");
        foreach (var (w, h, sa) in new[]
        {
            (800f, 600f, SafeAreaInsets.Zero),
            (1280f, 720f, SafeAreaInsets.Zero),
            (1920f, 1080f, SafeAreaInsets.Zero),
            (2340f, 1080f, new SafeAreaInsets(96f, 24f, 96f, 24f)),
        })
        {
            ui.AttachViewport(w, h, sa);
            ui.UpdateLayout();
            UiVirtualGrid grid = ui.GetVirtualCollection("InventoryGrid")!;
            Assert(grid.ItemCount == 1000 && grid.PoolCapacity < 64, $"InventoryGrid pool must stay O(visible) on {w}x{h} (pool={grid.PoolCapacity}).");
            Assert(ui.FindNode("equipWeaponSlot/frame") is { IsVisible: true, IsInteractable: true }, $"Expanded equipWeaponSlot/frame must be visible & interactable on {w}x{h}.");
        }

        // Bilingual EN -> zh-CN switch verifies SIL OFL 1.1 CJK font & localization without MissingGlyph errors.
        ui.SetLocale("zh-CN");
        ui.UpdateLayout();
        Assert(ui.FindNode("screenTitle")!.GetEffectiveText() == "冒险者背包与装备", "zh-CN title must resolve via localization.");
        Assert(ui.BuildBatches().VertexCount > 0, "zh-CN InventoryScreen must emit vertices cleanly.");
    }

    private static void TestStandalonePackageBuildManifestAndReloadParity(string uiDir)
    {
        string outDir = Path.Combine(Path.GetTempPath(), $"atlantis_m9_pkg_{Guid.NewGuid():N}");
        try
        {
            string cliDll = FindUiCliDll(uiDir);
            var (pkgCode, pkgJson) = RunDotnet(cliDll, $"build-package --ui-dir \"{uiDir}\" --out \"{outDir}\"");
            Assert(pkgCode == 0, $"M9 build-package failed (exit={pkgCode}): {pkgJson}");

            string manifestPath = Path.Combine(outDir, "ui_package_manifest.json");
            Assert(File.Exists(manifestPath), "M9 standalone UI package must emit ui_package_manifest.json.");
            using JsonDocument mdoc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            Assert(mdoc.RootElement.GetProperty("schema").GetString() == "atlantis.ui_package/1", "Manifest schema must be atlantis.ui_package/1.");

            // T09/T10: zero authoring/MCP assemblies or temp files inside packaged UI directory.
            foreach (string f in Directory.GetFiles(outDir, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(f);
                Assert(!name.Contains("Authoring", StringComparison.OrdinalIgnoreCase) &&
                       !name.Contains("Mcp", StringComparison.OrdinalIgnoreCase) &&
                       !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase),
                    $"Packaged UI directory must contain zero authoring/MCP binaries (found '{name}').");
            }

            // Reload from packaged directory and verify full drag-equip + ConfirmDialog focus return parity!
            var (pkgCat, pkgDiags) = UiProjectCatalog.LoadFromDirectory(outDir);
            Assert(pkgCat is not null && !pkgDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "Packaged M9 catalog must load cleanly.");
            UiDocument pkgDoc = UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(outDir, "inventory_screen.ui.json"), Encoding.UTF8)).Document!;
            var data = new UiDataContext();
            data.SetItems("inventory.items", new[]
            {
                new UiCollectionItem("rpg_0000", "Traveler's Blade", Badge: "EQP"),
                new UiCollectionItem("rpg_0004", "Ancient Dragonscale Greatblade"),
            });
            using var rt = new UiInstance(pkgDoc, pkgCat!.Fonts, catalog: pkgCat, data: data);
            rt.AttachViewport(1280f, 720f);
            rt.UpdateLayout();

            UiVirtualGrid grid = rt.GetVirtualCollection("InventoryGrid")!;
            UiRuntimeNode cell4 = grid.FindVisibleItemByKey("rpg_0004")!;
            UiRuntimeNode weaponFrame = rt.FindNode("equipWeaponSlot/frame")!;
            float cx = cell4.ScreenRect.X + 24f, cy = cell4.ScreenRect.Y + 24f;
            float wx = weaponFrame.ScreenRect.X + 24f, wy = weaponFrame.ScreenRect.Y + 24f;

            // Mouse drag rpg_0004 -> equipWeaponSlot/frame emits exactly 1 equipment.dropWeapon!
            rt.ProcessInput(new UiInputSnapshot(cx, cy, true, true), 1);
            rt.ProcessInput(new UiInputSnapshot(wx, wy, true, true), 2);
            rt.ProcessInput(new UiInputSnapshot(wx, wy, false, true), 3);
            var drops = new List<UiActionEvent>();
            while (rt.Actions.TryDequeue(out UiActionEvent ev))
                if (ev.ActionId == "equipment.dropWeapon") drops.Add(ev);
            Assert(drops.Count == 1 && drops[0].ItemKey == "rpg_0004", "Packaged InventoryScreen drag-drop must emit exactly 1 equipment.dropWeapon for rpg_0004.");

            // Open ConfirmDialog -> focus traps inside modal -> CloseOverlay restores focus to rpg_0004 cell!
            Assert(grid.FocusKey("rpg_0004"), "Focus rpg_0004 before opening ConfirmDialog.");
            Assert(rt.OpenOverlay("ConfirmDialog"), "Open ConfirmDialog.");
            Assert(rt.ActiveFocusScopeRootId == "ConfirmDialog", "ConfirmDialog traps active focus scope.");
            Assert(rt.CloseOverlay("ConfirmDialog", cancelled: true), "Cancel ConfirmDialog.");
            Assert(grid.FocusedItemKey == "rpg_0004", $"Closing ConfirmDialog must restore focus to rpg_0004 (got {grid.FocusedItemKey}).");
        }
        finally
        {
            try { Directory.Delete(outDir, true); } catch { }
        }
    }

    private static string FindUiCliDll(string uiDir)
    {
        string? parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
        if (parent is not null)
        {
            string sibling = Path.Combine(parent, "Atlantis.Ui.Cli", "Atlantis.Ui.Cli.dll");
            if (File.Exists(sibling)) return sibling;
        }
        string repoRoot = Path.GetFullPath(Path.Combine(uiDir, "..", "..", "..", "..", ".."));
        string dbg = Path.Combine(repoRoot, "build", "csharp", "Debug", "Atlantis.Ui.Cli", "Atlantis.Ui.Cli.dll");
        Assert(File.Exists(dbg), $"Atlantis.Ui.Cli.dll not found next to test binary or at {dbg}");
        return dbg;
    }

    private static (int ExitCode, string Stdout) RunDotnet(string dll, string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return (p.ExitCode, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("M9 assertion failed: " + msg);
    }
}
