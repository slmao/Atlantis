using System;
using System.Collections.Generic;

namespace TidefrontOracle;

// Entry point for P0-A headless oracle, candidate verification, live Windows parity/timing, and zero-SDK publish proof.
public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: TidefrontOracle <headless|live|publish-proof|verify-candidate|verify-round> [...]");
            return 2;
        }

        string mode = args[0];
        if (!TryParseOptions(args, out Dictionary<string, string> opts, out string? argErr))
        {
            Console.Error.WriteLine($"usage error: {argErr}");
            return 2;
        }

        try
        {
            switch (mode)
            {
                case "headless":
                    ValidateAllowedKeys(opts, "--sample-dir");
                    FaultInjectionTests.RunAllHeadless(Require(opts, "--sample-dir"));
                    return 0;
                case "verify-candidate":
                    ValidateAllowedKeys(opts, "--baseline-dir", "--candidate-dir", "--request-key");
                    return FaultInjectionTests.VerifyCandidateDirectories(
                        Require(opts, "--baseline-dir"),
                        Require(opts, "--candidate-dir"),
                        opts.TryGetValue("--request-key", out string? rk) ? rk : "verify-candidate");
                case "verify-round":
                    ValidateAllowedKeys(opts,
                        "--arm", "--initial-baseline-dir", "--prev-state-dir", "--candidate-dir",
                        "--task-spec", "--agent-decision", "--refusal-reason", "--rollback-target-dir", "--report-out", "--request-key");
                    return RoundAdjudicator.RunCli(opts);
                case "live":
                    ValidateAllowedKeys(opts, "--sample-dir", "--cooker", "--shader-manifest", "--env", "--env-meta");
                    LiveAndPublishVerification.RunLiveTierB1AndB2(
                        Require(opts, "--sample-dir"),
                        Require(opts, "--cooker"),
                        Require(opts, "--shader-manifest"),
                        Require(opts, "--env"),
                        Require(opts, "--env-meta"));
                    return 0;
                case "live-single":
                    ValidateAllowedKeys(opts,
                        "--catalog", "--components-manifest", "--shader-manifest", "--env", "--env-meta",
                        "--replay", "--save-dir", "--waves", "--protection", "--scene-source", "--components-source",
                        "--prov-out", "--trace-out", "--win-timing-out", "--summary-out", "--capture-dir", "--capture-ticks");
                    LiveAndPublishVerification.RunLiveSingleChildEntry(opts);
                    return 0;
                case "publish-proof":
                    ValidateAllowedKeys(opts, "--sample-dir", "--sdk-root");
                    LiveAndPublishVerification.RunPublishedWindowsDeliveryProof(
                        Require(opts, "--sample-dir"),
                        Require(opts, "--sdk-root"));
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown TidefrontOracle mode '{mode}'.");
                    return 2;
            }
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"usage error: {ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static bool TryParseOptions(string[] args, out Dictionary<string, string> opts, out string? error)
    {
        opts = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        for (int i = 1; i < args.Length; i += 2)
        {
            string key = args[i];
            if (!key.StartsWith("--", StringComparison.Ordinal))
            {
                error = $"Unexpected positional argument '{key}'.";
                return false;
            }
            if (i + 1 >= args.Length)
            {
                error = $"Option '{key}' requires a value.";
                return false;
            }
            if (!opts.TryAdd(key, args[i + 1]))
            {
                error = $"Duplicate option '{key}'.";
                return false;
            }
        }
        return true;
    }

    private static void ValidateAllowedKeys(Dictionary<string, string> opts, params string[] allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (string k in opts.Keys)
            if (!set.Contains(k)) throw new UsageException($"Unknown option '{k}'.");
    }

    private static string Require(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new UsageException($"Missing required option '{key}'.");

    private sealed class UsageException(string message) : Exception(message);
}
