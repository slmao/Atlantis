using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;

public sealed record ProjectCliResult(int ExitCode, string StdOut, string StdErr, ProjectIterationReport? IterationReport = null)
{
    public bool Succeeded => ExitCode == 0;
    public string CombinedOutput => string.IsNullOrWhiteSpace(StdErr) ? StdOut : (string.IsNullOrWhiteSpace(StdOut) ? StdErr : StdOut + "\n" + StdErr);
}

public sealed record ProjectCheckOutcome(
    int ExitCode,
    ProjectDiagnosticsReport? Report,
    string StdOut,
    string StdErr,
    string? Error);

public sealed record ProjectImportOutcome(
    int ExitCode,
    GltfImportReport? Report,
    string StdOut,
    string StdErr,
    string? Error);

// Tracked isolated OS child process tree for standalone C# Playtest (Spec 0210 R4, ADR 0251 D3).
public sealed class IsolatedPlaytestProcess : IDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _output = new();
    private readonly object _lock = new();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stoppedByUser;
    private bool _disposed;

    internal IsolatedPlaytestProcess(Process process, Action<string>? onLine, Action<int, bool, string>? onExited)
    {
        _process = process;
        _process.EnableRaisingEvents = true;
        _process.OutputDataReceived += (_, e) => AppendLine(e.Data, onLine);
        _process.ErrorDataReceived += (_, e) => AppendLine(e.Data, onLine);
        _process.Exited += (_, _) =>
        {
            int code = -1;
            try { code = _process.ExitCode; } catch (InvalidOperationException) { }
            string captured = CapturedOutput;
            bool stopped = Volatile.Read(ref _stoppedByUser);
            _exited.TrySetResult(code);
            onExited?.Invoke(code, stopped, captured);
        };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public int Pid => _process.Id;
    public bool HasExited { get { try { return _process.HasExited; } catch (InvalidOperationException) { return true; } } }
    public Task<int> ExitedTask => _exited.Task;

    public string CapturedOutput
    {
        get { lock (_lock) return _output.ToString(); }
    }

    // Attempts clean close first, then kills the entire child process tree so no orphan game survives.
    public int? StopAndWait(TimeSpan grace)
    {
        Volatile.Write(ref _stoppedByUser, true);
        if (!HasExited)
        {
            try { _process.CloseMainWindow(); } catch (InvalidOperationException) { }
            if (!_process.WaitForExit((int)Math.Max(50, grace.TotalMilliseconds)))
            {
                try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        try { _process.WaitForExit(3000); } catch (InvalidOperationException) { }
        try { return _process.HasExited ? _process.ExitCode : null; } catch (InvalidOperationException) { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!HasExited) StopAndWait(TimeSpan.FromMilliseconds(250));
        _process.Dispose();
    }

    private void AppendLine(string? line, Action<string>? onLine)
    {
        if (line is null) return;
        lock (_lock)
        {
            if (_output.Length < 65536) _output.AppendLine(line);
        }
        onLine?.Invoke(line);
    }
}

// Off-UI-thread process runner delegating build, check, import-gltf, and isolated run to atlantis_project.exe (Spec 0210 R1/R3/R4).
public static class ProjectWorkflowRunner
{
    public static async Task<ProjectCliResult> RunBuildAsync(
        StandaloneProjectManifest manifest,
        string projectCliPath,
        string config = "Debug",
        CancellationToken ct = default)
    {
        var args = new List<string> { "build", "--project", manifest.ProjectRoot, "--config", config, "--json" };
        AppendSdkArgIfFound(args, projectCliPath);
        ProjectCliResult res = await RunCliAsync(projectCliPath, manifest.ProjectRoot, args, ct).ConfigureAwait(false);
        string payload = ExtractJsonLine(res.StdOut);
        if (!string.IsNullOrWhiteSpace(payload))
        {
            try
            {
                return res with { IterationReport = ProjectPlaytestModel.ParseIterationReportJson(payload) };
            }
            catch (Exception) { }
        }
        return res;
    }

    public static async Task<ProjectCheckOutcome> RunCheckAsync(
        StandaloneProjectManifest manifest,
        string projectCliPath,
        string? impactQuery = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "check", "--project", manifest.ProjectRoot, "--json" };
        if (!string.IsNullOrWhiteSpace(impactQuery))
        {
            args.Add("--impact");
            args.Add(impactQuery.Trim());
        }
        AppendSdkArgIfFound(args, projectCliPath);
        ProjectCliResult res = await RunCliAsync(projectCliPath, manifest.ProjectRoot, args, ct).ConfigureAwait(false);
        string payload = ExtractJsonLine(res.StdOut);
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new ProjectCheckOutcome(res.ExitCode, null, res.StdOut, res.StdErr,
                string.IsNullOrWhiteSpace(res.StdErr) ? $"atlantis_project check exited {res.ExitCode} with no JSON output." : res.StdErr.Trim());
        }
        try
        {
            ProjectDiagnosticsReport report = ProjectDiagnosticsModel.ParseDiagnosticsJson(payload);
            return new ProjectCheckOutcome(res.ExitCode, report, res.StdOut, res.StdErr, null);
        }
        catch (Exception e)
        {
            return new ProjectCheckOutcome(res.ExitCode, null, res.StdOut, res.StdErr, "invalid check JSON: " + e.Message);
        }
    }

    public static async Task<ProjectImportOutcome> RunImportGltfAsync(
        StandaloneProjectManifest manifest,
        string projectCliPath,
        string sourceGltfPath,
        string? slug = null,
        bool reimport = false,
        CancellationToken ct = default)
    {
        var args = new List<string> { "import-gltf", Path.GetFullPath(sourceGltfPath), "--project", manifest.ProjectRoot, "--json" };
        if (!string.IsNullOrWhiteSpace(slug))
        {
            args.Add("--name");
            args.Add(slug.Trim());
        }
        if (reimport) args.Add("--reimport");
        AppendSdkArgIfFound(args, projectCliPath);
        ProjectCliResult res = await RunCliAsync(projectCliPath, manifest.ProjectRoot, args, ct).ConfigureAwait(false);
        string payload = ExtractJsonLine(res.StdOut);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(payload))
        {
            return new ProjectImportOutcome(res.ExitCode, null, res.StdOut, res.StdErr,
                string.IsNullOrWhiteSpace(res.StdErr) ? $"import-gltf failed (exit {res.ExitCode})." : res.StdErr.Trim());
        }
        try
        {
            GltfImportReport report = ProjectDiagnosticsModel.ParseImportGltfJson(payload);
            return new ProjectImportOutcome(res.ExitCode, report, res.StdOut, res.StdErr, null);
        }
        catch (Exception e)
        {
            return new ProjectImportOutcome(res.ExitCode, null, res.StdOut, res.StdErr, "invalid import-gltf JSON: " + e.Message);
        }
    }

    public static IsolatedPlaytestProcess StartIsolatedPlaytest(
        StandaloneProjectManifest manifest,
        string projectCliPath,
        int? maxFrames = null,
        bool skipBuild = false,
        string config = "Debug",
        Action<string>? onOutput = null,
        Action<int, bool, string>? onExited = null,
        string? iterationTimingJsonPath = null)
    {
        if (!File.Exists(projectCliPath))
            throw new FileNotFoundException("atlantis_project not found", projectCliPath);

        var start = new ProcessStartInfo(projectCliPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = manifest.ProjectRoot,
        };
        var args = new List<string> { "run", "--project", manifest.ProjectRoot, "--config", config };
        if (skipBuild) args.Add("--skip-build");
        if (maxFrames is int frames && frames > 0)
        {
            args.Add("--max-frames");
            args.Add(frames.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (!string.IsNullOrWhiteSpace(iterationTimingJsonPath))
        {
            args.Add("--iteration-timing-json");
            args.Add(iterationTimingJsonPath);
        }
        AppendSdkArgIfFound(args, projectCliPath);
        foreach (string arg in args) start.ArgumentList.Add(arg);

        Process proc = Process.Start(start) ?? throw new InvalidOperationException("failed to start atlantis_project run");
        return new IsolatedPlaytestProcess(proc, onOutput, onExited);
    }

    private static async Task<ProjectCliResult> RunCliAsync(
        string projectCliPath,
        string workingDir,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        if (!File.Exists(projectCliPath))
            return new ProjectCliResult(-1, "", "atlantis_project not found: " + projectCliPath);

        var start = new ProcessStartInfo(projectCliPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);

        using Process proc = Process.Start(start) ?? throw new InvalidOperationException("failed to launch atlantis_project");
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        string stdOut = await outTask.ConfigureAwait(false);
        string stdErr = await errTask.ConfigureAwait(false);
        return new ProjectCliResult(proc.ExitCode, stdOut, stdErr);
    }

    private static void AppendSdkArgIfFound(List<string> args, string projectCliPath)
    {
        string? cliDir = Path.GetDirectoryName(Path.GetFullPath(projectCliPath));
        if (string.IsNullOrEmpty(cliDir)) return;
        string candidateSdk = Path.GetFullPath(Path.Combine(cliDir, ".."));
        if (File.Exists(Path.Combine(candidateSdk, "sdk_manifest.json")))
        {
            args.Add("--sdk");
            args.Add(candidateSdk);
        }
    }

    private static string ExtractJsonLine(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return "";
        string trimmed = stdout.Trim();
        if (trimmed.StartsWith("{", StringComparison.Ordinal)) return trimmed;
        foreach (string line in stdout.Split('\n'))
        {
            string s = line.Trim();
            if (s.StartsWith("{", StringComparison.Ordinal) && s.EndsWith("}", StringComparison.Ordinal))
                return s;
        }
        return "";
    }
}
