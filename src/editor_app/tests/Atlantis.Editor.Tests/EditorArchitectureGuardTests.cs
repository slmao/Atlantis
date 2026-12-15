using System;
using System.IO;
using System.Linq;
using Atlantis.Editor.Model;
using Atlantis.Editor.Panes;
using Avalonia.Controls;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void EditorArchitectureGuardChecks(string repo)
    {
        const int maxMainWindowOrPaneLines = 1500;
        const int maxSessionLines = 1600;

        // R4: Atlantis.Editor.Model must remain strictly Avalonia-free (ADR-0137, ADR 0240 D4).
        var modelRefs = typeof(EditorOperationCoordinator).Assembly.GetReferencedAssemblies();
        Check(!modelRefs.Any(a => a.Name is not null && a.Name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)),
            "Atlantis.Editor.Model has zero Avalonia assembly references");

        string editorDir = Path.Combine(repo, "src", "editor_app", "Atlantis.Editor");
        string panesDir = Path.Combine(editorDir, "Panes");
        string sessionDir = Path.Combine(editorDir, "Session");

        // R3: Legacy monolithic EditorSession.cs must stay retired.
        Check(!File.Exists(Path.Combine(editorDir, "EditorSession.cs")),
            "monolithic EditorSession.cs is retired");

        // R2: All 6 reusable Avalonia pane UserControls must exist and derive from UserControl.
        foreach (var paneType in new[]
                 {
                     typeof(WorkspaceChromeControl),
                     typeof(ViewportCommandBarControl),
                     typeof(HierarchyPaneControl),
                     typeof(InspectorPaneControl),
                     typeof(AssetsPaneControl),
                     typeof(SavedScenesPaneControl),
                 })
        {
            Check(typeof(UserControl).IsAssignableFrom(paneType), $"{paneType.Name} derives from Avalonia UserControl");
            Check(File.Exists(Path.Combine(panesDir, paneType.Name + ".cs")), $"{paneType.Name}.cs exists under Panes/");
        }

        // R2: Every MainWindow*.cs and Panes/*.cs file must be <= 1,500 lines.
        var mainWindowFiles = Directory.GetFiles(editorDir, "MainWindow*.cs", SearchOption.TopDirectoryOnly);
        Check(mainWindowFiles.Length >= 8, "MainWindow is decomposed into domain partials");
        foreach (string file in mainWindowFiles.Concat(Directory.GetFiles(panesDir, "*.cs", SearchOption.TopDirectoryOnly)))
        {
            int count = File.ReadLines(file).Count();
            string rel = Path.GetRelativePath(editorDir, file);
            Check(count <= maxMainWindowOrPaneLines,
                $"{rel} line count ({count}) <= {maxMainWindowOrPaneLines}");
        }

        // R3: Session/*.cs must contain EditorSessionTypes + EditorWorker partials, each <= 1,600 lines.
        var sessionFiles = Directory.GetFiles(sessionDir, "*.cs", SearchOption.TopDirectoryOnly);
        Check(File.Exists(Path.Combine(sessionDir, "EditorSessionTypes.cs")), "Session/EditorSessionTypes.cs exists");
        Check(File.Exists(Path.Combine(sessionDir, "EditorWorker.cs")), "Session/EditorWorker.cs exists");
        Check(sessionFiles.Length >= 5, "EditorSession is decomposed into Session/ domain modules");
        foreach (string file in sessionFiles)
        {
            int count = File.ReadLines(file).Count();
            string rel = Path.GetRelativePath(editorDir, file);
            Check(count <= maxSessionLines,
                $"{rel} line count ({count}) <= {maxSessionLines}");
        }
    }
}
