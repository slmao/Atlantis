using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;

namespace Atlantis.Experiment.Cli;

// Unified CLI over Atlantis.Experiment.Authoring with uniform exit codes (0 ok, 1 domain fail, 2 usage error).
public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        string cmd = args[0];
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; ++i)
        {
            string a = args[i];
            if (a is "--json" or "--skip-replay")
            {
                flags.Add(a);
            }
            else if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length) return UsageError($"Option '{a}' requires a value.");
                opts[a] = args[++i];
            }
            else
            {
                return UsageError($"Unexpected positional argument '{a}'.");
            }
        }

        bool asJson = flags.Contains("--json");
        try
        {
            return cmd switch
            {
                "init" => Emit(ExperimentWorkspace.Init(Req(opts, "--source"), Req(opts, "--workspace")), asJson),
                "status" => Emit(Open(opts).GetStatus(), asJson),
                "describe" => Emit(Open(opts).DescribeScope(), asJson),
                "propose-wave" => RunProposeWave(opts, asJson),
                "propose-scene" => RunProposeScene(opts, asJson),
                "propose-combined" => RunProposeCombined(opts, asJson),
                "verify" => Emit(Open(opts).VerifyCandidateWithOracle(Req(opts, "--candidate"), Req(opts, "--oracle")), asJson),
                "accept" => Emit(Open(opts).AcceptCandidate(Req(opts, "--candidate"), ReqInt(opts, "--expected-version"), Req(opts, "--request-key")), asJson),
                "human-edit" => RunHumanEdit(opts, asJson),
                "rollback" => Emit(Open(opts).RollbackTo(ReqInt(opts, "--to"), ReqInt(opts, "--expected-version"), Req(opts, "--request-key")), asJson),
                "publish-active" => Emit(Open(opts).PublishActiveWindows(Req(opts, "--out"), Req(opts, "--sdk"), !flags.Contains("--skip-replay")), asJson),
                _ => UsageError($"Unknown command '{cmd}'."),
            };
        }
        catch (UsageException ex)
        {
            return UsageError(ex.Message);
        }
        catch (Exception ex)
        {
            return Emit(WorkspaceResult<object>.Fail("EX_INTERNAL_ERROR", ex.Message), asJson);
        }
    }

    private static int RunProposeWave(Dictionary<string, string> opts, bool asJson)
    {
        using JsonDocument doc = LoadPatchJson(opts);
        var parsed = ExperimentPatchCodec.ParseWavePatch(doc.RootElement);
        if (!parsed.Ok) return Emit(parsed, asJson);
        return Emit(Open(opts).ProposeWavePatch(parsed.Data!), asJson);
    }

    private static int RunProposeScene(Dictionary<string, string> opts, bool asJson)
    {
        using JsonDocument doc = LoadPatchJson(opts);
        var parsed = ExperimentPatchCodec.ParseScenePatch(doc.RootElement);
        if (!parsed.Ok) return Emit(parsed, asJson);
        return Emit(Open(opts).ProposeScenePatch(parsed.Data!), asJson);
    }

    private static int RunProposeCombined(Dictionary<string, string> opts, bool asJson)
    {
        using JsonDocument doc = LoadPatchJson(opts);
        var parsed = ExperimentPatchCodec.ParseCombinedPatch(doc.RootElement);
        if (!parsed.Ok) return Emit(parsed, asJson);
        var (baseVer, wave, scene) = parsed.Data;
        return Emit(Open(opts).ProposeCombinedPatch(baseVer, wave, scene), asJson);
    }

    private static int RunHumanEdit(Dictionary<string, string> opts, bool asJson)
    {
        int expectedVer = ReqInt(opts, "--expected-version");
        string reqKey = Req(opts, "--request-key");
        using JsonDocument doc = LoadPatchJson(opts);
        var parsed = ExperimentPatchCodec.ParseCombinedPatch(doc.RootElement, fallbackBaseVersion: expectedVer);
        if (!parsed.Ok) return Emit(parsed, asJson);
        var (_, wave, scene) = parsed.Data;
        return Emit(Open(opts).ApplyHumanEdit(expectedVer, reqKey, scene, wave), asJson);
    }

    private static ExperimentWorkspace Open(Dictionary<string, string> opts) => new(Req(opts, "--workspace"));

    private static JsonDocument LoadPatchJson(Dictionary<string, string> opts)
    {
        string raw;
        if (opts.TryGetValue("--patch-json", out string? inline))
            raw = inline;
        else if (opts.TryGetValue("--patch", out string? filePath))
            raw = File.ReadAllText(filePath, Encoding.UTF8);
        else
            throw new UsageException("Missing required '--patch <file>' or '--patch-json <json>'.");

        try
        {
            return JsonDocument.Parse(raw, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid patch JSON: {ex.Message}", ex);
        }
    }

    private static int Emit<T>(WorkspaceResult<T> result, bool asJson)
    {
        if (asJson)
            Console.WriteLine(ExperimentPatchCodec.SerializeResult(result, indented: false));
        else if (result.Ok)
            Console.WriteLine($"[OK] {result.Message}");
        else
            Console.Error.WriteLine($"[{result.Code}] {result.Message}");
        return result.Ok ? 0 : 1;
    }

    private static string Req(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new UsageException($"Missing required option '{key}'.");

    private static int ReqInt(Dictionary<string, string> opts, string key)
    {
        string s = Req(opts, key);
        if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            throw new UsageException($"Option '{key}' must be an integer, got '{s}'.");
        return v;
    }

    private static int UsageError(string msg)
    {
        Console.Error.WriteLine("usage error: " + msg);
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("usage: Atlantis.Experiment.Cli <command> [options] [--json]");
        Console.WriteLine("commands: init | status | describe | propose-wave | propose-scene | propose-combined | verify | accept | human-edit | rollback | publish-active");
    }

    private sealed class UsageException(string message) : Exception(message);
}
