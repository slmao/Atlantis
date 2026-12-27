// Spec 0064 Phase 1 (Plan 0064 P4; ADR-0125 D1, ADR-0126 D2/D3): the editor
// starts atlantis_runtime as any user would -- `--listen 0 --session-file
// <tmp>`, with `--parent-window <h>` when it embeds the Viewport -- and reads
// the port, token and (embedded) child window from the session file. The
// Runtime's stdout and stderr go to runtime.log beside the session file.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using Atlantis.Gameplay.Remote;

namespace Atlantis.Editor;

public sealed record RuntimeLaunch(string RuntimePath, string? Scene, ulong? ParentWindow, string WorkDirectory)
{
    public string? CatalogPath { get; init; }
    public string? SceneGuid { get; init; }
    public string? CatalogSourcePath { get; init; }
    public string? AssetsRoot { get; init; }
    public string? RenderPath { get; init; }
    public string? DiffuseGiMode { get; init; }
    public string? SpecularGiMode { get; init; }
    public string? GiQualityTier { get; init; }
    public string? AssetBuildProfile { get; init; }
    public string? AssetGeneration { get; init; }
    public bool AllowSceneSaveAs { get; init; }
    public bool AllowPrefabRegistration { get; init; }
    public bool ProjectAssets { get; init; }
    public bool EnableRenderDoc { get; init; }
}

public sealed class RuntimeProcess : IDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _log;
    private readonly object _logLock = new();

    private RuntimeProcess(RuntimeLaunch launch, Process process, StreamWriter log, string sessionPath)
    {
        Launch = launch;
        _process = process;
        _log = log;
        SessionPath = sessionPath;
    }

    public RuntimeLaunch Launch { get; }
    public string SessionPath { get; }
    public string LogPath => Path.Combine(Launch.WorkDirectory, "runtime.log");
    public int Pid => _process.Id;
    public bool HasExited => _process.HasExited;
    public int ExitCode => _process.ExitCode;

    /// <summary>A fresh directory under %TEMP%\atlantis_editor for one run's session file and logs.</summary>
    public static string NewWorkDirectory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "atlantis_editor",
                                  DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                                  Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static string[] BuildArguments(RuntimeLaunch launch, string sessionPath)
    {
        if (launch.CatalogPath is not null && launch.SceneGuid is null)
            throw new ArgumentException("CatalogPath requires SceneGuid.", nameof(launch));
        if (launch.SceneGuid is not null && !string.IsNullOrEmpty(launch.Scene))
            throw new ArgumentException("Scene and SceneGuid may not be combined.", nameof(launch));
        if ((launch.CatalogSourcePath is not null) != (launch.AssetsRoot is not null))
            throw new ArgumentException("CatalogSourcePath and AssetsRoot must be supplied together.", nameof(launch));
        if (launch.CatalogSourcePath is not null && launch.CatalogPath is null)
            throw new ArgumentException("CatalogSourcePath and AssetsRoot require CatalogPath.", nameof(launch));
        if (launch.CatalogPath is not null && launch.CatalogSourcePath is null &&
            (launch.AllowSceneSaveAs || launch.AllowPrefabRegistration || launch.ProjectAssets))
            throw new ArgumentException("Write or project flags with CatalogPath require CatalogSourcePath and AssetsRoot.", nameof(launch));
        if (launch.DiffuseGiMode is string giCheck &&
            giCheck is not ("legacy" or "probe-world" or "probe-hybrid" or "probe-surfel"))
            throw new ArgumentException("DiffuseGiMode must be legacy, probe-world, probe-hybrid, or probe-surfel.", nameof(launch));
        if (launch.DiffuseGiMode is string giModeReq && giModeReq != "legacy" &&
            !string.Equals(launch.RenderPath, "deferred", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Non-legacy DiffuseGiMode requires RenderPath = deferred.", nameof(launch));
        if (launch.SpecularGiMode is string specCheck && specCheck is not ("off" or "hybrid"))
            throw new ArgumentException("SpecularGiMode must be off or hybrid.", nameof(launch));
        if (launch.SpecularGiMode is string specReq && specReq != "off" &&
            !string.Equals(launch.RenderPath, "deferred", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Non-off SpecularGiMode requires RenderPath = deferred.", nameof(launch));
        if (launch.GiQualityTier is string giTierCheck &&
            giTierCheck is not ("off" or "low" or "medium" or "high"))
            throw new ArgumentException("GiQualityTier must be off, low, medium, or high.", nameof(launch));
        if (launch.GiQualityTier is not null && (launch.DiffuseGiMode is not null || launch.SpecularGiMode is not null))
            throw new ArgumentException("GiQualityTier may not be combined with DiffuseGiMode or SpecularGiMode.", nameof(launch));
        if (launch.GiQualityTier is string giTierReq && giTierReq != "off" &&
            !string.Equals(launch.RenderPath, "deferred", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Non-off GiQualityTier requires RenderPath = deferred.", nameof(launch));

        var args = new System.Collections.Generic.List<string>(24);
        if (launch.SceneGuid is string sceneGuid)
        {
            if (launch.CatalogPath is string catalog)
            {
                args.Add("--catalog");
                args.Add(catalog);
            }
            args.Add("--scene-guid");
            args.Add(sceneGuid);
            if (launch.CatalogSourcePath is string catalogSource && launch.AssetsRoot is string assetsRoot)
            {
                args.Add("--catalog-source");
                args.Add(catalogSource);
                args.Add("--assets-root");
                args.Add(assetsRoot);
            }
        }
        else
        {
            args.Add("--scene");
            args.Add(string.IsNullOrEmpty(launch.Scene) ? "integrated_showcase_demo" : launch.Scene);
        }
        if (launch.RenderPath is string renderPath)
        {
            args.Add("--render-path");
            args.Add(renderPath);
        }
        if (launch.DiffuseGiMode is string diffuseGiMode)
        {
            args.Add("--diffuse-gi");
            args.Add(diffuseGiMode);
        }
        if (launch.SpecularGiMode is string specularGiMode)
        {
            args.Add("--specular-gi");
            args.Add(specularGiMode);
        }
        if (launch.GiQualityTier is string giQualityTier)
        {
            args.Add("--gi-quality");
            args.Add(giQualityTier);
        }
        args.Add("--listen");
        args.Add("0");
        args.Add("--session-file");
        args.Add(sessionPath);
        if (launch.AssetBuildProfile is string profile)
        {
            args.Add("--asset-build-profile");
            args.Add(profile);
        }
        if (launch.AssetGeneration is string generation)
        {
            args.Add("--asset-generation");
            args.Add(generation);
        }
        if (launch.AllowSceneSaveAs) args.Add("--allow-scene-save-as");
        if (launch.ProjectAssets) args.Add("--project-assets");
        if (launch.AllowPrefabRegistration) args.Add("--allow-prefab-registration");
        if (launch.ParentWindow is ulong parent)
        {
            args.Add("--parent-window");
            args.Add(parent.ToString(CultureInfo.InvariantCulture));
        }
        return args.ToArray();
    }

    public static RuntimeProcess Start(RuntimeLaunch launch)
    {
        if (!File.Exists(launch.RuntimePath)) throw new FileNotFoundException("atlantis_runtime not found", launch.RuntimePath);
        Directory.CreateDirectory(launch.WorkDirectory);
        string sessionPath = Path.Combine(launch.WorkDirectory, "runtime.session.json");
        var start = new ProcessStartInfo(launch.RuntimePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(launch.RuntimePath)!,
        };
        foreach (string arg in BuildArguments(launch, sessionPath)) start.ArgumentList.Add(arg);
        if (launch.EnableRenderDoc)
        {
            start.Environment["ENABLE_VULKAN_RENDERDOC_CAPTURE"] = "1";
        }
        var log = new StreamWriter(Path.Combine(launch.WorkDirectory, "runtime.log"), append: false) { AutoFlush = true };
        log.WriteLine("# " + launch.RuntimePath + " " + string.Join(' ', start.ArgumentList));
        Process process = Process.Start(start) ?? throw new InvalidOperationException("atlantis_runtime did not start");
        var runtime = new RuntimeProcess(launch, process, log, sessionPath);
        process.OutputDataReceived += (_, e) => runtime.Append("out", e.Data);
        process.ErrorDataReceived += (_, e) => runtime.Append("err", e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return runtime;
    }

    /// <summary>
    /// Waits for the session file (with its window field when embedded); throws if the Runtime exits first or the
    /// time runs out.
    /// </summary>
    public SessionInfo WaitForSession(TimeSpan timeout, System.Threading.CancellationToken canceled = default)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            canceled.ThrowIfCancellationRequested();
            if (_process.HasExited)
            {
                throw new InvalidOperationException("atlantis_runtime exited with " + _process.ExitCode + " before listening; see " +
                                                    LogPath);
            }
            if (File.Exists(SessionPath))
            {
                try
                {
                    SessionInfo session = SessionFile.Read(SessionPath);
                    if (Launch.ParentWindow is null || session.Window is not null) return session;
                }
                catch (SessionFileException)
                {
                    // Being written: try again.
                }
            }
            Thread.Sleep(50);
        }
        throw new TimeoutException("no session file at " + SessionPath + " after " + timeout.TotalSeconds + " s");
    }

    /// <summary>Waits for the Runtime to exit; kills it after <paramref name="timeout"/>. Returns its exit code, or null if killed.</summary>
    public int? WaitForExit(TimeSpan timeout)
    {
        if (_process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            _process.WaitForExit();  // drains the redirected streams
            return _process.ExitCode;
        }
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Exited meanwhile.
        }
        _process.WaitForExit();
        return null;
    }

    /// <summary>Asks a top-level (not embedded) Runtime to close, as its window's close button would.</summary>
    public bool CloseMainWindow() => _process.CloseMainWindow();

    public void Dispose()
    {
        if (!_process.HasExited) WaitForExit(TimeSpan.FromSeconds(1));
        _process.Dispose();
        lock (_logLock) _log.Dispose();
    }

    private void Append(string stream, string? line)
    {
        if (line is null) return;
        lock (_logLock)
        {
            try
            {
                _log.WriteLine(stream + " " + line);
            }
            catch (ObjectDisposedException)
            {
                // After Dispose.
            }
        }
    }
}
