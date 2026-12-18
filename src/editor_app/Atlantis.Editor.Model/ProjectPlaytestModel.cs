using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public enum ProjectPlaytestPhase { Idle, Starting, Running, Stopping }

public sealed record EditStateSnapshot(
    ulong? DocumentRevision,
    bool DocumentDirty,
    string EntryScenePath,
    string EntrySceneSha256,
    IReadOnlyList<EntityGuid> SelectedNodes,
    EntityGuid? PrimarySelection,
    CameraPose CameraPose,
    int GizmoModeIndex,
    int GizmoSpaceIndex,
    bool GizmoSnap,
    bool TransportWasRunning);

public sealed record EditStatePostCheck(
    ulong? DocumentRevision,
    bool DocumentDirty,
    string EntrySceneSha256,
    IReadOnlyList<EntityGuid> SelectedNodes,
    EntityGuid? PrimarySelection,
    CameraPose CameraPose,
    int GizmoModeIndex,
    int GizmoSpaceIndex,
    bool GizmoSnap,
    bool TransportRestored);

public sealed record PlaytestRestoreReceipt(
    int? ChildExitCode,
    bool StoppedByUser,
    bool SceneSourceUnchanged,
    bool DocumentRevisionUnchanged,
    bool SelectionRestored,
    bool CameraRestored,
    bool GizmoRestored,
    bool TransportRestored,
    IReadOnlyList<string> ScriptDiagnostics)
{
    public bool AllRestored =>
        SceneSourceUnchanged && DocumentRevisionUnchanged && SelectionRestored &&
        CameraRestored && GizmoRestored && TransportRestored;

    public string Summary
    {
        get
        {
            string exitText = StoppedByUser ? "stopped" : (ChildExitCode is int code ? $"exited ({code})" : "ended");
            if (AllRestored && ScriptDiagnostics.Count == 0)
                return $"Standalone Playtest {exitText} · Edit state verified & restored.";
            if (AllRestored)
                return $"Standalone Playtest {exitText} ({ScriptDiagnostics.Count} script diagnostic(s)) · Edit state verified & restored.";
            var diffs = new List<string>();
            if (!SceneSourceUnchanged) diffs.Add("scene file hash changed");
            if (!DocumentRevisionUnchanged) diffs.Add("document revision changed");
            if (!SelectionRestored) diffs.Add("selection mismatch");
            if (!CameraRestored) diffs.Add("camera mismatch");
            if (!GizmoRestored) diffs.Add("gizmo mismatch");
            if (!TransportRestored) diffs.Add("transport mismatch");
            return $"Standalone Playtest {exitText} · Edit-state mismatch: {string.Join(", ", diffs)}.";
        }
    }
}

// Edit-state snapshot verification and C# file:line diagnostic extraction for isolated standalone Playtest (Spec 0210 R4).
public static class ProjectPlaytestModel
{
    private const float CameraTolerance = 1e-4f;
    private static readonly Regex FileLineRegex = new(
        @"(in\s+.+?:line\s+\d+|\.(cs)\(\d+(,\d+)?\):)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string ComputeFileSha256Hex(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return "";
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static PlaytestRestoreReceipt VerifyEditStateRestoration(
        EditStateSnapshot before,
        EditStatePostCheck after,
        int? childExitCode,
        bool stoppedByUser,
        string? rawOutput)
    {
        bool sceneUnchanged = string.Equals(before.EntrySceneSha256, after.EntrySceneSha256, StringComparison.Ordinal);
        bool revisionUnchanged = before.DocumentRevision == after.DocumentRevision && before.DocumentDirty == after.DocumentDirty;
        bool selectionRestored = before.PrimarySelection == after.PrimarySelection &&
            before.SelectedNodes.SequenceEqual(after.SelectedNodes);
        bool cameraRestored = CameraPosesMatch(before.CameraPose, after.CameraPose);
        bool gizmoRestored = before.GizmoModeIndex == after.GizmoModeIndex &&
            before.GizmoSpaceIndex == after.GizmoSpaceIndex &&
            before.GizmoSnap == after.GizmoSnap;

        IReadOnlyList<string> diagnostics = ExtractScriptDiagnostics(rawOutput);
        return new PlaytestRestoreReceipt(
            childExitCode,
            stoppedByUser,
            sceneUnchanged,
            revisionUnchanged,
            selectionRestored,
            cameraRestored,
            gizmoRestored,
            after.TransportRestored,
            diagnostics);
    }

    public static IReadOnlyList<string> ExtractScriptDiagnostics(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return Array.Empty<string>();
        var lines = new List<string>();
        foreach (string raw in rawOutput.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Contains("Exception:", StringComparison.Ordinal) ||
                line.Contains("Unhandled", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("error CS", StringComparison.Ordinal) ||
                FileLineRegex.IsMatch(line))
            {
                lines.Add(line);
                if (lines.Count >= 16) break;
            }
        }
        return lines;
    }

    private static bool CameraPosesMatch(CameraPose a, CameraPose b)
    {
        if (a.WorldMatrix.Length != b.WorldMatrix.Length) return false;
        for (int i = 0; i < a.WorldMatrix.Length; ++i)
        {
            if (MathF.Abs(a.WorldMatrix[i] - b.WorldMatrix[i]) > CameraTolerance) return false;
        }
        return MathF.Abs(a.Lens.FovYRadians - b.Lens.FovYRadians) <= CameraTolerance &&
               MathF.Abs(a.Lens.NearZ - b.Lens.NearZ) <= CameraTolerance &&
               MathF.Abs(a.Lens.FarZ - b.Lens.FarZ) <= CameraTolerance;
    }
}
