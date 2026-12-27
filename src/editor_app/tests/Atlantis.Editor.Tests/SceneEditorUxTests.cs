using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void SceneEditorUxChecks()
    {
        // 1. HierarchyFoldState: collapse/expand, filter bypass, ancestor reveal, prune.
        var rootA = new EntityGuid(Guid.NewGuid());
        var childA1 = new EntityGuid(Guid.NewGuid());
        var grandA1 = new EntityGuid(Guid.NewGuid());
        var rootB = new EntityGuid(Guid.NewGuid());
        var rows = new HierarchyRow[]
        {
            new(rootA, null, 0, "RootA"),
            new(childA1, rootA, 1, "ChildA1"),
            new(grandA1, childA1, 2, "GrandA1"),
            new(rootB, null, 0, "RootB"),
        };
        var byId = rows.ToDictionary(r => r.Node);
        var fold = new HierarchyFoldState();

        Check(fold.Apply(rows, filterActive: false).Count == 4, "HierarchyFold: expanded shows all rows");
        fold.Toggle(rootA);
        var folded = fold.Apply(rows, filterActive: false);
        Check(folded.Count == 2 && folded[0].Node == rootA && folded[1].Node == rootB,
            "HierarchyFold: collapsing parent hides descendants");
        Check(fold.Apply(rows, filterActive: true).Count == 4,
            "HierarchyFold: active search/filter bypasses fold state");

        fold.CollapseAll(rows);
        Check(fold.CollapsedCount == 2, "HierarchyFold: CollapseAll collapses all branch nodes");
        Check(fold.ExpandAncestors(grandA1, byId), "HierarchyFold: ExpandAncestors returns true when expanding");
        Check(fold.Apply(rows, filterActive: false).Count == 4,
            "HierarchyFold: ExpandAncestors makes deep descendant visible");

        fold.Collapse(rootA);
        fold.Prune([rows[3]]);
        Check(fold.CollapsedCount == 0, "HierarchyFold: Prune removes deleted nodes");

        // 2. ScalarFieldScrub: activation threshold, Shift fine, Ctrl snap, clamping.
        var fovScrub = new ScalarFieldScrub("Camera.fovYDegrees", 60f, 100.0);
        var tiny = fovScrub.Update(101.5, fine: false, snap: false);
        Check(!fovScrub.IsDragging && !tiny.Activated && tiny.Value == 60f,
            "ScalarFieldScrub: movement below threshold does not activate");
        var drag = fovScrub.Update(140.0, fine: false, snap: false);
        Check(fovScrub.IsDragging && drag.Activated && MathF.Abs(drag.Value - 70f) < 1e-3f,
            "ScalarFieldScrub: drags with profile sensitivity");
        var fineDrag = fovScrub.Update(140.0, fine: true, snap: false);
        Check(MathF.Abs(fineDrag.Value - 61f) < 1e-3f,
            "ScalarFieldScrub: Shift applies 0.1x fine precision");
        var snapDrag = fovScrub.Update(115.0, fine: false, snap: true);
        Check(MathF.Abs(snapDrag.Value - 65f) < 1e-3f,
            "ScalarFieldScrub: Ctrl snaps to profile increment");
        var clamped = fovScrub.Update(10000.0, fine: false, snap: false);
        Check(clamped.Value == 150f, "ScalarFieldScrub: respects profile max bound");

        // 3. EditorCommandPalette: ranking, multi-token search, enabled preference.
        var items = new CommandPaletteItem[]
        {
            new("a", "Open Material Studio", "Material", null, true, () => { }, "shader pbr"),
            new("b", "New Material", "Material", null, false, () => { }, "create"),
            new("c", "Scene Environment…", "Scene", null, true, () => { }, "ibl sky"),
            new("d", "Save Scene", "File", "Ctrl+S", true, () => { }),
        };
        var all = EditorCommandPalette.Filter(items, "");
        Check(all.Count == 4 && all[^1].Id == "b", "CommandPalette: empty query puts disabled items last");
        var matMatches = EditorCommandPalette.Filter(items, "material");
        Check(matMatches.Count == 2 && matMatches[0].Id == "a", "CommandPalette: enabled match ranks above disabled");
        var kwMatches = EditorCommandPalette.Filter(items, "ibl sky");
        Check(kwMatches.Count == 1 && kwMatches[0].Id == "c", "CommandPalette: multi-token keyword search matches");
        Check(EditorCommandPalette.Filter(items, "nonexistent_xyz").Count == 0, "CommandPalette: no match returns empty");

        // 4. Ctrl+K shortcut routing (Avalonia & Win32 VK_K).
        var idleCtx = new EditorShortcutContext(false, false, false, false, false, false);
        Check(EditorShortcuts.FromWin32VirtualKey(0x4B) == EditorShortcutKey.K, "Shortcuts: VK_K maps to K");
        Check(EditorShortcuts.Resolve(EditorShortcutKey.K, EditorShortcutModifiers.Control, idleCtx) == EditorShortcutCommand.CommandPalette,
            "Shortcuts: Ctrl+K resolves to CommandPalette");
        var modalCtx = idleCtx with { ModalOrLeaveActive = true };
        Check(EditorShortcuts.Resolve(EditorShortcutKey.K, EditorShortcutModifiers.Control, modalCtx) == EditorShortcutCommand.None,
            "Shortcuts: Ctrl+K blocked while modal active");
    }
}
