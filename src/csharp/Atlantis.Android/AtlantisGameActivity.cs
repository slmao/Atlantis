using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Android.App;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Atlantis.Engine;
using Atlantis.Engine.Native;
using Atlantis.Gameplay;

namespace Atlantis.Android;

// Managed .NET for Android Activity hosting GameHost + unmodified GameLogic.dll over C ABI v1.8 with path-contained Intent automation (Specs 0235 R3 / 0388 R1).
public abstract class AtlantisGameActivity : Activity, ISurfaceHolderCallback
{
    private const string LogTag = "AtlantisAndroidHost";
    private SurfaceView? _surfaceView;
    private Thread? _gameThread;
    private volatile bool _destroyed;
    private volatile bool _headlessMode;

    private Type? _resolvedModuleType;

    protected virtual Assembly? LogicAssembly => null;

    protected virtual IGameModule CreateGameModule()
    {
        Type? modType = ResolveModuleType();
        if (modType is null)
            throw new InvalidOperationException("No public concrete IGameModule with parameterless or optional-parameter constructor found.");
        ConstructorInfo? ctor = FindDefaultConstructor(modType)
            ?? throw new InvalidOperationException($"No default-callable constructor found on {modType.FullName}.");
        ParameterInfo[] ps = ctor.GetParameters();
        object?[] args = ps.Length == 0 ? Array.Empty<object?>() : new object?[ps.Length];
        for (int i = 0; i < ps.Length; ++i) args[i] = ps[i].DefaultValue;
        return (IGameModule)(ctor.Invoke(args)
            ?? throw new InvalidOperationException($"Failed to instantiate {modType.FullName}."));
    }

    protected virtual void ConfigureHostOptions(GameHostOptions options)
    {
        Assembly? asm = LogicAssembly;
        if (asm is null) return;
        Type? modType = ResolveModuleType();
        MethodInfo? actionsMethod = modType?.GetMethod("CreateDefaultInputActions", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
        if (actionsMethod?.Invoke(null, null) is InputActionMap map)
        {
            options.InputActions = map;
        }
        Type? genType = asm.GetType("Atlantis.Generated.AtlantisGeneratedComponents");
        MethodInfo? bindersMethod = genType?.GetMethod("CreateBinderRegistry", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
        if (bindersMethod?.Invoke(null, null) is SceneComponentBinderRegistry binders)
        {
            options.ComponentBinders = binders;
        }
    }

    private static ConstructorInfo? FindDefaultConstructor(Type t)
    {
        ConstructorInfo? zeroArg = t.GetConstructor(Type.EmptyTypes);
        if (zeroArg is not null) return zeroArg;
        foreach (ConstructorInfo c in t.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            ParameterInfo[] ps = c.GetParameters();
            bool allOptional = true;
            for (int i = 0; i < ps.Length; ++i)
            {
                if (!ps[i].HasDefaultValue) { allOptional = false; break; }
            }
            if (allOptional) return c;
        }
        return null;
    }

    private Type? ResolveModuleType()
    {
        if (_resolvedModuleType is not null) return _resolvedModuleType;
        Assembly? asm = LogicAssembly;
        if (asm is null) return null;
        foreach (Type t in asm.GetExportedTypes())
        {
            if (t.IsClass && !t.IsAbstract && typeof(IGameModule).IsAssignableFrom(t) && FindDefaultConstructor(t) is not null)
            {
                _resolvedModuleType = t;
                return t;
            }
        }
        return null;
    }

    protected virtual IGameModule CreateGameModule(string dataRoot, AndroidLaunchConfig launchConfig, GameHostOptions options)
    {
        if (launchConfig.HasModuleOverrides)
        {
            Type? modType = ResolveModuleType();
            MethodInfo? factory = modType?.GetMethod(
                "CreateFromLaunchArgs",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(string), typeof(IReadOnlyDictionary<string, string>) },
                modifiers: null);
            if (factory is not null)
            {
                object? created = factory.Invoke(null, new object[] { dataRoot, launchConfig.BuildModuleArgs(options) });
                if (created is IGameModule mod)
                    return mod;
                throw new InvalidOperationException($"CreateFromLaunchArgs on {modType!.FullName} returned null or non-IGameModule.");
            }
        }
        return CreateGameModule();
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestWindowFeature(WindowFeatures.NoTitle);

        string dataRoot = FilesDir?.AbsolutePath ?? throw new InvalidOperationException("Android FilesDir unavailable.");
        string? externalFilesDir = GetExternalFilesDir(null)?.AbsolutePath;
        ExtractPackagedAssets(Assets!, dataRoot);
        Directory.SetCurrentDirectory(dataRoot);

        AndroidLaunchConfig launchConfig;
        try
        {
            launchConfig = ParseIntentLaunchConfig(dataRoot, externalFilesDir);
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, $"Invalid Android launch config: {ex}");
            Finish();
            return;
        }

        var options = BuildHostOptions(dataRoot);
        ConfigureHostOptions(options);
        launchConfig.ApplyToHostOptions(options);
        _headlessMode = options.Headless;

        if (launchConfig.IsAutomated)
        {
            Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
            SetShowWhenLocked(true);
            SetTurnScreenOn(true);
        }

        if (!_headlessMode)
        {
            _surfaceView = new SurfaceView(this);
            _surfaceView.Holder?.AddCallback(this);
            SetContentView(_surfaceView);
        }
        else
        {
            SetContentView(new View(this));
        }

        _gameThread = new Thread(() =>
        {
            long startedTs = System.Diagnostics.Stopwatch.GetTimestamp();
            int rc = GameHost.ExitGameplayError;
            string? errMsg = null;
            try
            {
                if (string.Equals(launchConfig.Mode, "o1_bench", StringComparison.Ordinal))
                {
                    rc = InvokeLaunchUtility(dataRoot, launchConfig, options);
                    Log.Info(LogTag, $"Launch utility '{launchConfig.Mode}' exited with code {rc}");
                }
                else
                {
                    IGameModule mod = CreateGameModule(dataRoot, launchConfig, options);
                    rc = GameHost.Run(mod, options);
                    Log.Info(LogTag, $"GameHost exited with code {rc}");
                }
            }
            catch (Exception ex)
            {
                errMsg = ex.ToString();
                Log.Error(LogTag, $"Unhandled exception in GameHost thread: {ex}");
            }
            finally
            {
                double elapsedSec = (System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) / (double)System.Diagnostics.Stopwatch.Frequency;
                MakeAutomationOutputsPullable(launchConfig);
                WriteDoneMarker(launchConfig.DoneMarkerPath, rc, launchConfig.Mode, elapsedSec, errMsg);
                if (!_destroyed) RunOnUiThread(Finish);
            }
        })
        {
            Name = "AtlantisGameThread",
            IsBackground = false,
        };
        _gameThread.Start();
    }

    private AndroidLaunchConfig ParseIntentLaunchConfig(string dataRoot, string? externalFilesDir)
    {
        var extras = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (Intent is not null)
        {
            for (int i = 0; i < AndroidLaunchConfig.KnownExtraKeys.Length; ++i)
            {
                string key = AndroidLaunchConfig.KnownExtraKeys[i];
                string? val = Intent.GetStringExtra(key);
                if (!string.IsNullOrWhiteSpace(val))
                    extras[key] = val;
            }
        }
        return AndroidLaunchConfig.Parse(extras, dataRoot, externalFilesDir);
    }

    private int InvokeLaunchUtility(string dataRoot, AndroidLaunchConfig launchConfig, GameHostOptions options)
    {
        Type? modType = ResolveModuleType()
            ?? throw new InvalidOperationException("No IGameModule found for RunLaunchUtility.");
        MethodInfo? utility = modType.GetMethod(
            "RunLaunchUtility",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: new[] { typeof(string), typeof(IReadOnlyDictionary<string, string>) },
            modifiers: null)
            ?? throw new InvalidOperationException($"RunLaunchUtility not implemented on {modType.FullName}.");
        object? res = utility.Invoke(null, new object[] { dataRoot, launchConfig.BuildModuleArgs(options) });
        return res is int code ? code : GameHost.ExitGameplayError;
    }

    private static void WriteDoneMarker(string? markerPath, int exitCode, string mode, double elapsedSec, string? error)
    {
        if (string.IsNullOrWhiteSpace(markerPath)) return;
        try
        {
            string full = System.IO.Path.GetFullPath(markerPath);
            string? dir = System.IO.Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = full + ".tmp";
            using (var ms = new MemoryStream())
            {
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("schema", "atlantis.android_done_marker/1");
                    w.WriteNumber("exitCode", exitCode);
                    w.WriteNumber("pid", System.Environment.ProcessId);
                    w.WriteString("mode", mode);
                    w.WriteNumber("elapsedSec", Math.Round(elapsedSec, 4));
                    w.WriteString("deviceModel", Build.Model ?? "unknown");
                    if (error is null) w.WriteNull("error");
                    else w.WriteString("error", error);
                    w.WriteEndObject();
                }
                File.WriteAllBytes(tmp, ms.ToArray());
            }
            File.Move(tmp, full, overwrite: true);
            MakeFilePullable(full);
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, $"Failed writing done marker '{markerPath}': {ex}");
        }
    }

    // Grants group/world read on app-scoped external outputs so non-rooted adb pull can read them on Android 17+ (Spec 0388 R1).
    private static void MakeAutomationOutputsPullable(AndroidLaunchConfig cfg)
    {
        MakeFilePullable(cfg.TraceOutPath);
        MakeFilePullable(cfg.WorkloadReportPath);
        MakeFilePullable(cfg.TimingJsonPath);
        MakeFilePullable(cfg.SoakReportPath);
        MakeFilePullable(cfg.O1BenchOutPath);
        foreach (string capPath in cfg.Captures.Values)
            MakeFilePullable(capPath);
    }

    private static void MakeFilePullable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                UnixFileMode.OtherRead);
        }
        catch { }
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        if (_headlessMode) return;
        Surface? surface = holder.Surface;
        if (surface is not null && surface.IsValid)
        {
            AndroidRuntimeHostBridge.AttachSurface(JNIEnv.Handle, surface.Handle);
        }
    }

    public void SurfaceChanged(ISurfaceHolder holder, [GeneratedEnum] Format format, int width, int height)
    {
        if (_headlessMode) return;
        if (width > 0 && height > 0)
        {
            AndroidRuntimeHostBridge.NotifySurfaceChanged((uint)width, (uint)height);
        }
    }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        if (_headlessMode) return;
        AndroidRuntimeHostBridge.DetachSurface();
    }

    protected override void OnPause()
    {
        if (!_headlessMode) AndroidRuntimeHostBridge.NotifyLifecycle(HostLifecycleEvent.Pause);
        base.OnPause();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (!_headlessMode) AndroidRuntimeHostBridge.NotifyLifecycle(HostLifecycleEvent.Resume);
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (!_headlessMode)
            AndroidRuntimeHostBridge.NotifyLifecycle(hasFocus ? HostLifecycleEvent.FocusGained : HostLifecycleEvent.FocusLost);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return base.OnTouchEvent(e);
        MotionEventActions action = e.ActionMasked;
        int actionIndex = e.ActionIndex;
        int pointerCount = e.PointerCount;

        if (action == MotionEventActions.Move)
        {
            for (int i = 0; i < pointerCount; ++i)
            {
                AndroidRuntimeHostBridge.InjectTouch(e.GetPointerId(i), TouchPhase.Moved, e.GetX(i), e.GetY(i), e.GetPressure(i));
            }
            return true;
        }

        if (action == MotionEventActions.Cancel)
        {
            for (int i = 0; i < pointerCount; ++i)
            {
                AndroidRuntimeHostBridge.InjectTouch(e.GetPointerId(i), TouchPhase.Cancelled, e.GetX(i), e.GetY(i), 0.0f);
            }
            return true;
        }

        TouchPhase? singlePhase = action switch
        {
            MotionEventActions.Down or MotionEventActions.PointerDown => TouchPhase.Began,
            MotionEventActions.Up or MotionEventActions.PointerUp => TouchPhase.Ended,
            _ => null,
        };
        if (singlePhase.HasValue && actionIndex >= 0 && actionIndex < pointerCount)
        {
            AndroidRuntimeHostBridge.InjectTouch(
                e.GetPointerId(actionIndex),
                singlePhase.Value,
                e.GetX(actionIndex),
                e.GetY(actionIndex),
                e.GetPressure(actionIndex));
            return true;
        }

        return base.OnTouchEvent(e);
    }

    protected override void OnDestroy()
    {
        _destroyed = true;
        AndroidRuntimeHostBridge.NotifyLifecycle(HostLifecycleEvent.Quit);
        if (_gameThread is not null && _gameThread.IsAlive)
        {
            _gameThread.Join(millisecondsTimeout: 3000);
        }
        base.OnDestroy();
    }

    private static GameHostOptions BuildHostOptions(string dataRoot)
    {
        var options = new GameHostOptions
        {
            ApplicationName = "AtlantisGame",
            SdkRoot = dataRoot,
            SaveDirectory = System.IO.Path.Combine(dataRoot, "saves"),
            ShaderManifestPath = System.IO.Path.Combine(dataRoot, "shaders", "shader_manifest.json"),
            CatalogPath = System.IO.Path.Combine(dataRoot, "cooked", "asset_catalog.txt"),
            EnableValidationLayers = true,
        };

        string pkgManifest = System.IO.Path.Combine(dataRoot, "package_manifest.json");
        if (File.Exists(pkgManifest))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(pkgManifest));
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String)
                options.ApplicationName = nEl.GetString() ?? options.ApplicationName;
            if (root.TryGetProperty("entrySceneGuid", out JsonElement sEl) &&
                sEl.ValueKind == JsonValueKind.String &&
                AssetGuid.TryParse(sEl.GetString(), out AssetGuid guid))
            {
                options.SceneGuid = guid;
            }
            if (root.TryGetProperty("catalog", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String)
                options.CatalogPath = System.IO.Path.Combine(dataRoot, cEl.GetString()!);
            if (root.TryGetProperty("shaderManifest", out JsonElement shEl) && shEl.ValueKind == JsonValueKind.String)
                options.ShaderManifestPath = System.IO.Path.Combine(dataRoot, shEl.GetString()!);
            if (root.TryGetProperty("componentsManifest", out JsonElement cmEl) && cmEl.ValueKind == JsonValueKind.String)
            {
                string compPath = System.IO.Path.Combine(dataRoot, cmEl.GetString()!);
                if (File.Exists(compPath)) options.ComponentsManifestPath = compPath;
            }
            if (root.TryGetProperty("configuration", out JsonElement cfgEl) && cfgEl.ValueKind == JsonValueKind.String)
                options.EnableValidationLayers = string.Equals(cfgEl.GetString(), "Debug", StringComparison.OrdinalIgnoreCase);
        }

        string envArt = System.IO.Path.Combine(dataRoot, "assets", "default_environment.aenv");
        string envMeta = System.IO.Path.Combine(dataRoot, "assets", "default_environment.aenv.meta");
        if (File.Exists(envArt) && File.Exists(envMeta))
        {
            options.DefaultEnvironmentPath = envArt;
            options.DefaultEnvironmentMetaPath = envMeta;
        }
        return options;
    }

    private const string PackageStampFileName = ".atlantis_package_stamp";

    // Validates APK package_manifest.json content stamp so upgrades replace even same-length binaries while preserving saves (Spec 0373 R1 / ADR 0403 D1).
    private static void ExtractPackagedAssets(AssetManager assets, string dataRoot)
    {
        string expectedStamp = ComputeApkPackageStamp(assets);
        string stampPath = System.IO.Path.Combine(dataRoot, PackageStampFileName);
        string manifestPath = System.IO.Path.Combine(dataRoot, "package_manifest.json");
        if (!string.IsNullOrEmpty(expectedStamp) &&
            File.Exists(stampPath) &&
            File.Exists(manifestPath) &&
            string.Equals(File.ReadAllText(stampPath).Trim(), expectedStamp, StringComparison.Ordinal))
        {
            return;
        }

        CleanPreviouslyExtractedEntries(dataRoot, manifestPath);
        ExtractPathRecursive(assets, "atlantis", "", dataRoot);

        if (!string.IsNullOrEmpty(expectedStamp))
        {
            string tmpStamp = stampPath + ".tmp";
            File.WriteAllText(tmpStamp, expectedStamp + "\n", new UTF8Encoding(false));
            File.Move(tmpStamp, stampPath, overwrite: true);
        }
    }

    private static string ComputeApkPackageStamp(AssetManager assets)
    {
        try
        {
            using Stream src = assets.Open("atlantis/package_manifest.json");
            using var ms = new MemoryStream();
            src.CopyTo(ms);
            byte[] bytes = ms.ToArray();
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("contentSha256", out JsonElement shaEl) &&
                shaEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(shaEl.GetString()))
            {
                return shaEl.GetString()!.Trim().ToLowerInvariant();
            }
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static void CleanPreviouslyExtractedEntries(string dataRoot, string priorManifestPath)
    {
        // Delete previously extracted runtimeDataFiles outside standard roots without touching user saves/.
        if (File.Exists(priorManifestPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(priorManifestPath));
                if (doc.RootElement.TryGetProperty("runtimeDataFiles", out JsonElement rdEl) &&
                    rdEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in rdEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String) continue;
                        string? rel = item.GetString();
                        if (string.IsNullOrWhiteSpace(rel) || rel.Contains("..") || System.IO.Path.IsPathRooted(rel)) continue;
                        string full = System.IO.Path.Combine(dataRoot, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
                        if (File.Exists(full)) File.Delete(full);
                    }
                }
            }
            catch (Exception)
            {
                // Ignore corrupt prior manifest and proceed with standard managed root cleanup.
            }
        }

        foreach (string dirName in new[] { "cooked", "shaders", "assets", "gameplay" })
        {
            string dirPath = System.IO.Path.Combine(dataRoot, dirName);
            if (Directory.Exists(dirPath)) Directory.Delete(dirPath, recursive: true);
        }
        foreach (string fileName in new[] { "package_manifest.json", "atlantis.project.json" })
        {
            string filePath = System.IO.Path.Combine(dataRoot, fileName);
            if (File.Exists(filePath)) File.Delete(filePath);
        }
    }

    private static void ExtractPathRecursive(AssetManager assets, string apkPath, string targetRelativePath, string dataRoot)
    {
        string[]? children = assets.List(apkPath);
        if (children is { Length: > 0 })
        {
            if (!string.IsNullOrEmpty(targetRelativePath))
            {
                Directory.CreateDirectory(System.IO.Path.Combine(dataRoot, targetRelativePath));
            }
            for (int i = 0; i < children.Length; ++i)
            {
                string childApk = $"{apkPath}/{children[i]}";
                string childTarget = string.IsNullOrEmpty(targetRelativePath) ? children[i] : $"{targetRelativePath}/{children[i]}";
                ExtractPathRecursive(assets, childApk, childTarget, dataRoot);
            }
            return;
        }
        if (string.IsNullOrEmpty(targetRelativePath)) return;

        try
        {
            using Stream src = assets.Open(apkPath);
            string dstPath = System.IO.Path.Combine(dataRoot, targetRelativePath);
            string? dstDir = System.IO.Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);
            using var dst = File.Create(dstPath);
            src.CopyTo(dst);
        }
        catch (Exception ex) when (ex is IOException or Java.IO.IOException)
        {
            // Skip empty directories or optional entries.
        }
    }
}
