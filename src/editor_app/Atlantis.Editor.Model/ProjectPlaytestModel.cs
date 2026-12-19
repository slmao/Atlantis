using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public enum ProjectPlaytestPhase { Idle, Starting, Running, Stopping }

// Structured C# compiler, runtime exception, component, or tool diagnostic (Spec 0223 R2/R3).
public sealed record ScriptDiagnostic(
    string Kind,
    string Severity,
    string Code,
    string Message,
    string? FilePath,
    int? Line,
    int? Column,
    string RawLine)
{
    public bool IsWarning => string.Equals(Severity, "warning", StringComparison.OrdinalIgnoreCase);

    public string LocationText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(FilePath)) return "";
            string name = Path.GetFileName(FilePath);
            if (Line is int l && l > 0)
            {
                return Column is int c && c > 0 ? $"{name}({l},{c})" : $"{name}:{l}";
            }
            return name;
        }
    }

    public string ClipboardFileLine
    {
        get
        {
            if (string.IsNullOrWhiteSpace(FilePath)) return RawLine;
            if (Line is int l && l > 0)
            {
                return Column is int c && c > 0 ? $"{FilePath}:{l}:{c}" : $"{FilePath}:{l}";
            }
            return FilePath;
        }
    }

    public string DisplayLabel
    {
        get
        {
            string tag = !string.IsNullOrWhiteSpace(Code) ? Code : Kind;
            string loc = LocationText;
            return loc.Length > 0 ? $"[{tag}] {loc}: {Message}" : $"[{tag}] {Message}";
        }
    }
}

// Per-stage iteration timing and diagnostics report parsed from atlantis.iteration_report/1 (Spec 0223 R2/R3).
public sealed record ProjectIterationReport(
    string Schema,
    string Command,
    bool Ok,
    string Project,
    string Config,
    double CookMs,
    double BuildMs,
    double ComponentsMs,
    double LaunchMs,
    double TotalMs,
    bool CookCached,
    bool BuildCached,
    bool NoRestoreUsed,
    bool ComponentsCached,
    IReadOnlyList<ScriptDiagnostic> Diagnostics)
{
    public const string ExpectedSchemaId = "atlantis.iteration_report/1";

    public string FormatTimingSummary()
    {
        string verb = string.Equals(Command, "run", StringComparison.OrdinalIgnoreCase) ? "Playtest prep"
            : string.Equals(Command, "test", StringComparison.OrdinalIgnoreCase) ? "Test"
            : "Build";
        double prepMs = string.Equals(Command, "run", StringComparison.OrdinalIgnoreCase)
            ? CookMs + BuildMs + ComponentsMs
            : TotalMs;
        string secs = (prepMs / 1000.0).ToString("0.00", CultureInfo.InvariantCulture);
        var tags = new List<string>();
        if (CookCached) tags.Add("cook cached");
        if (BuildCached) tags.Add("csharp cached");
        else if (NoRestoreUsed) tags.Add("--no-restore");
        if (ComponentsCached) tags.Add("components cached");
        return tags.Count > 0 ? $"{verb} {secs}s ({string.Join(", ", tags)})" : $"{verb} {secs}s";
    }
}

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
    private static readonly Regex MsBuildDiagRegex = new(
        @"^(?<file>.+?)\((?<line>\d+)(?:,(?<col>\d+))?\):\s*(?<sev>error|warning)\s+(?<code>[A-Za-z0-9_]+):\s*(?<msg>.+?)(?:\s+\[[^\]]+\])?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex StackFrameRegex = new(
        @"\s+in\s+(?<file>.+?):line\s+(?<line>\d+)\b",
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

    // Parses MSBuild C# errors/warnings and Atlantis.Engine runtime exception frames (Spec 0223 R3).
    public static IReadOnlyList<ScriptDiagnostic> ParseScriptDiagnostics(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return Array.Empty<ScriptDiagnostic>();
        string[] lines = rawOutput.Split('\n').Select(l => l.Trim()).ToArray();
        var results = new List<ScriptDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddUnique(ScriptDiagnostic diag)
        {
            if (results.Count >= 32) return;
            string key = $"{diag.Kind}|{diag.Severity}|{diag.Code}|{diag.FilePath}|{diag.Line}|{diag.Column}|{diag.Message}";
            if (seen.Add(key)) results.Add(diag);
        }

        for (int i = 0; i < lines.Length; ++i)
        {
            string line = lines[i];
            if (line.Length == 0) continue;

            Match msb = MsBuildDiagRegex.Match(line);
            if (msb.Success)
            {
                int? lineNum = int.TryParse(msb.Groups["line"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int l) && l > 0 ? l : null;
                int? colNum = int.TryParse(msb.Groups["col"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) && c > 0 ? c : null;
                AddUnique(new ScriptDiagnostic(
                    "compiler",
                    msb.Groups["sev"].Value.ToLowerInvariant(),
                    msb.Groups["code"].Value.Trim(),
                    msb.Groups["msg"].Value.Trim(),
                    msb.Groups["file"].Value.Trim(),
                    lineNum,
                    colNum,
                    line));
                continue;
            }

            bool isRuntimeExc =
                line.Contains("[Atlantis] Unhandled exception", StringComparison.Ordinal) ||
                line.Contains("Unhandled exception.", StringComparison.Ordinal) ||
                (line.Contains("Exception:", StringComparison.Ordinal) && !line.StartsWith("at ", StringComparison.Ordinal));
            if (!isRuntimeExc) continue;

            string code = "RuntimeException";
            string msg = line;
            int excIdx = line.IndexOf("Exception:", StringComparison.Ordinal);
            if (excIdx >= 0)
            {
                int start = excIdx;
                while (start > 0 && (char.IsLetterOrDigit(line[start - 1]) || line[start - 1] is '.' or '_')) --start;
                string fullType = line[start..(excIdx + "Exception".Length)];
                int dot = fullType.LastIndexOf('.');
                code = dot >= 0 && dot + 1 < fullType.Length ? fullType[(dot + 1)..] : fullType;
                msg = line[(excIdx + "Exception:".Length)..].Trim();
                if (msg.Length == 0) msg = fullType;
            }

            string? frameFile = null;
            int? frameLine = null;
            for (int j = i + 1; j < lines.Length && j <= i + 14; ++j)
            {
                Match fm = StackFrameRegex.Match(lines[j]);
                if (!fm.Success) continue;
                string candidate = fm.Groups["file"].Value.Trim();
                int? fline = int.TryParse(fm.Groups["line"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fl) && fl > 0 ? fl : null;
                bool isEngine = candidate.Contains("Atlantis.Engine", StringComparison.OrdinalIgnoreCase);
                if (frameFile is null || !isEngine)
                {
                    frameFile = candidate;
                    frameLine = fline;
                    if (!isEngine) break;
                }
            }
            AddUnique(new ScriptDiagnostic("runtime", "error", code, msg, frameFile, frameLine, null, line));
        }
        return results;
    }

    public static ProjectIterationReport ParseIterationReportJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        string schema = root.TryGetProperty("schema", out var sc) ? sc.GetString() ?? "" : "";
        if (!string.Equals(schema, ProjectIterationReport.ExpectedSchemaId, StringComparison.Ordinal))
            throw new FormatException($"Unexpected iteration report schema '{schema}'.");

        static double GetDouble(JsonElement el, string name) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0.0;
        static bool GetBool(JsonElement el, string name) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
        static string GetString(JsonElement el, string name) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "") : "";

        var diags = new List<ScriptDiagnostic>();
        if (root.TryGetProperty("diagnostics", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement d in arr.EnumerateArray())
            {
                int? line = d.TryGetProperty("line", out var lp) && lp.TryGetInt32(out int lv) && lv > 0 ? lv : null;
                int? col = d.TryGetProperty("column", out var cp) && cp.TryGetInt32(out int cv) && cv > 0 ? cv : null;
                string file = GetString(d, "file");
                diags.Add(new ScriptDiagnostic(
                    GetString(d, "kind"),
                    GetString(d, "severity"),
                    GetString(d, "code"),
                    GetString(d, "message"),
                    file.Length > 0 ? file : null,
                    line,
                    col,
                    GetString(d, "raw")));
            }
        }

        return new ProjectIterationReport(
            schema,
            GetString(root, "command"),
            GetBool(root, "ok"),
            GetString(root, "project"),
            GetString(root, "config"),
            GetDouble(root, "cookMs"),
            GetDouble(root, "buildMs"),
            GetDouble(root, "componentsMs"),
            GetDouble(root, "launchMs"),
            GetDouble(root, "totalMs"),
            GetBool(root, "cookCached"),
            GetBool(root, "buildCached"),
            GetBool(root, "noRestoreUsed"),
            GetBool(root, "componentsCached"),
            diags);
    }

    // Resolves a diagnostic file path strictly inside projectRoot so Open File cannot escape the project tree.
    public static bool TryResolveProjectSourcePath(string? filePath, string? projectRoot, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(projectRoot)) return false;
        try
        {
            string root = Path.GetFullPath(projectRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string candidate = Path.IsPathRooted(filePath)
                ? Path.GetFullPath(filePath)
                : Path.GetFullPath(Path.Combine(projectRoot, filePath));
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            if (!File.Exists(candidate)) return false;
            fullPath = candidate;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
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
