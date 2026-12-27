// Plan 0070 M1–M3 (Spec 0070 R1–R7; ADR-0138 D1): the MCP host.
// One process, one Runtime session: the session file is found exactly as
// the CLI finds it (--session, else ATLANTIS_SESSION, else the default
// path), the connection is the C# SDK's, and the MCP server speaks stdio
// through the official SDK (pinned, J1) used directly -- McpServer.Create
// over StdioServerTransport, with the tools wired by the host's own
// registry (no Hosting/DI packages; the allow-listed set stays one
// package). The host exits when its stdin closes (the agent host went
// away) or the Runtime session dies; it opens no listening socket of its
// own. ToolRegistry declares the exact/composed tiers, holds the two event
// subscriptions, and returns captures as PNG content (Plan 0070 M3).
using System;
using System.Threading.Tasks;
using Atlantis.Animation.Authoring;
using Atlantis.Experiment.Authoring;
using Atlantis.Gameplay.Remote;
using Atlantis.Ui.Authoring;
using Atlantis.Vfx.Authoring;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Atlantis.Mcp;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string? path = null;
        string? uiSessionPath = null;
        string? uiDirPath = null;
        bool uiAllowWrites = false;
        bool uiAllowSave = false;
        string? animSessionPath = null;
        string? animDirPath = null;
        bool animAllowWrites = false;
        bool animAllowSave = false;
        string? vfxSessionPath = null;
        string? vfxDirPath = null;
        string? vfxCatalogPath = null;
        bool vfxAllowWrites = false;
        bool vfxAllowSave = false;
        string? experimentWorkspacePath = null;
        for (int i = 0; i < args.Length; ++i)
        {
            if (args[i] == "--session" && i + 1 < args.Length) path = args[++i];
            else if (args[i] == "--ui-session" && i + 1 < args.Length) uiSessionPath = args[++i];
            else if (args[i] == "--ui-dir" && i + 1 < args.Length) uiDirPath = args[++i];
            else if (args[i] == "--ui-allow-writes") uiAllowWrites = true;
            else if (args[i] == "--ui-allow-save") uiAllowSave = true;
            else if (args[i] == "--anim-session" && i + 1 < args.Length) animSessionPath = args[++i];
            else if (args[i] == "--anim-dir" && i + 1 < args.Length) animDirPath = args[++i];
            else if (args[i] == "--anim-allow-writes") animAllowWrites = true;
            else if (args[i] == "--anim-allow-save") animAllowSave = true;
            else if (args[i] == "--vfx-session" && i + 1 < args.Length) vfxSessionPath = args[++i];
            else if (args[i] == "--vfx-dir" && i + 1 < args.Length) vfxDirPath = args[++i];
            else if (args[i] == "--vfx-catalog" && i + 1 < args.Length) vfxCatalogPath = args[++i];
            else if (args[i] == "--vfx-allow-writes") vfxAllowWrites = true;
            else if (args[i] == "--vfx-allow-save") vfxAllowSave = true;
            else if (args[i] == "--experiment-workspace" && i + 1 < args.Length) experimentWorkspacePath = args[++i];
        }

        bool hasUiMode = !string.IsNullOrWhiteSpace(uiSessionPath) || !string.IsNullOrWhiteSpace(uiDirPath);
        bool hasAnimMode = !string.IsNullOrWhiteSpace(animSessionPath) || !string.IsNullOrWhiteSpace(animDirPath);
        bool hasVfxMode = !string.IsNullOrWhiteSpace(vfxSessionPath) || !string.IsNullOrWhiteSpace(vfxDirPath);
        bool hasExperimentMode = !string.IsNullOrWhiteSpace(experimentWorkspacePath);
        bool hasRuntimeMode = !string.IsNullOrWhiteSpace(path) || (!hasUiMode && !hasAnimMode && !hasVfxMode && !hasExperimentMode);

        IUiMcpBackend? uiBackend = null;
        UiToolRegistry? uiRegistry = null;
        if (hasUiMode)
        {
            try
            {
                var uiPolicy = new UiSessionPolicy(AllowAiDraftWrites: uiAllowWrites, AllowAiDiskSave: uiAllowSave);
                uiBackend = !string.IsNullOrWhiteSpace(uiSessionPath)
                    ? new LoopbackUiMcpBackend(UiAuthoringServer.LoadDiscoveryFile(uiSessionPath))
                    : new LocalDirectoryUiMcpBackend(uiDirPath!, uiPolicy);
                uiRegistry = new UiToolRegistry(uiBackend);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("atlantis-mcp: UI session failed: " + e.Message);
                return 3;
            }
        }
        using IUiMcpBackend? ownedUiBackend = uiBackend;

        IAnimMcpBackend? animBackend = null;
        AnimToolRegistry? animRegistry = null;
        if (hasAnimMode)
        {
            try
            {
                var animPolicy = new AnimSessionPolicy
                {
                    Mode = animAllowWrites ? AnimPolicyMode.ScopedAutoApply : AnimPolicyMode.ProposeOnly,
                    AllowAiDiskSave = animAllowSave,
                };
                animBackend = !string.IsNullOrWhiteSpace(animSessionPath)
                    ? new LoopbackAnimMcpBackend(AnimationAuthoringServer.LoadDiscoveryFile(animSessionPath))
                    : new LocalDirectoryAnimMcpBackend(animDirPath!, animPolicy);
                animRegistry = new AnimToolRegistry(animBackend);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("atlantis-mcp: Animation session failed: " + e.Message);
                return 3;
            }
        }
        using IAnimMcpBackend? ownedAnimBackend = animBackend;

        IVfxMcpBackend? vfxBackend = null;
        VfxToolRegistry? vfxRegistry = null;
        if (hasVfxMode)
        {
            try
            {
                var vfxPolicy = new VfxSessionPolicy
                {
                    AllowAiDraftWrites = vfxAllowWrites,
                    AllowAiDiskSave = vfxAllowSave,
                };
                vfxBackend = !string.IsNullOrWhiteSpace(vfxSessionPath)
                    ? new LoopbackVfxMcpBackend(VfxAuthoringServer.LoadDiscoveryFile(vfxSessionPath))
                    : new LocalDirectoryVfxMcpBackend(vfxDirPath!, vfxPolicy, vfxCatalogPath);
                vfxRegistry = new VfxToolRegistry(vfxBackend);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("atlantis-mcp: VFX session failed: " + e.Message);
                return 3;
            }
        }
        using IVfxMcpBackend? ownedVfxBackend = vfxBackend;

        ExperimentToolRegistry? experimentRegistry = null;
        if (hasExperimentMode)
        {
            try
            {
                var ws = new ExperimentWorkspace(experimentWorkspacePath!);
                var st = ws.GetStatus();
                if (!st.Ok)
                {
                    Console.Error.WriteLine("atlantis-mcp: Experiment workspace failed: " + st.Message);
                    return 3;
                }
                experimentRegistry = new ExperimentToolRegistry(ws);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("atlantis-mcp: Experiment workspace failed: " + e.Message);
                return 3;
            }
        }

        RemoteSession? connection = null;
        ToolRegistry? registry = null;
        if (hasRuntimeMode)
        {
            SessionInfo info;
            try
            {
                info = SessionFile.Read(SessionFile.Resolve(path));
            }
            catch (SessionFileException e)
            {
                Console.Error.WriteLine("atlantis-mcp: no Runtime session: " + e.Message);
                return 3;
            }

            try
            {
                connection = RemoteSession.Connect(info);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("atlantis-mcp: connect failed: " + e.Message);
                return 3;
            }
            IAtlantisSession atlantis = new AtlantisSession(connection);
            registry = new ToolRegistry(atlantis);
            try
            {
                registry.InitializeSubscriptions();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("atlantis-mcp: subscriptions failed: " + e.Message);
                return 3;
            }

            // The session watcher: a Runtime that goes away ends the host (Spec R1). The wire's calls
            // are answered at frame boundaries, so a status unanswered after seconds is a dead session.
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    try
                    {
                        _ = atlantis.Request("control.status", JsonValue.NewObject());
                    }
                    catch (Exception)
                    {
                        Environment.Exit(0);
                    }
                }
            });
        }
        using RemoteSession? ownedConnection = connection;

        using StderrLoggerFactory logs = new();

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "atlantis-mcp", Version = "0.1.0" },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
        };
        if (uiRegistry is not null)
            uiRegistry.Wire(options, registry);
        else if (registry is not null)
            registry.Wire(options);

        if (animRegistry is not null)
            animRegistry.Wire(options);

        if (vfxRegistry is not null)
            vfxRegistry.Wire(options);

        if (experimentRegistry is not null)
            experimentRegistry.Wire(options);

        await using McpServer server = McpServer.Create(new StdioServerTransport("atlantis-mcp", logs), options, logs);
        await server.RunAsync();
        return 0;
    }
}

/// <summary>Logging to stderr only -- stdout carries MCP and must stay clean. The minimal factory
/// hand-rolled because Microsoft.Extensions.Logging's concrete package is not a dependency (J1's set
/// stays one package).</summary>
internal sealed class StderrLoggerFactory : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => new StderrLogger(categoryName);

    public void Dispose()
    {
    }

    public void AddProvider(ILoggerProvider provider)
    {
    }

    private sealed class StderrLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            Console.Error.WriteLine("atlantis-mcp: " + category + ": " + formatter(state, exception) +
                                     (exception is null ? "" : " (" + exception.Message + ")"));
        }
    }
}
