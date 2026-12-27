using System;
using System.Collections.Generic;

namespace TidefrontOracle;

// Entry point for P0-A headless oracle, live Windows parity/timing, and zero-SDK publish proof.
public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: TidefrontOracle <headless|live|publish-proof|verify-candidate> [...]");
            return 2;
        }

        string mode = args[0];
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < args.Length; i += 2) opts[args[i]] = args[i + 1];

        try
        {
            switch (mode)
            {
                case "headless":
                    FaultInjectionTests.RunAllHeadless(Require(opts, "--sample-dir"));
                    return 0;
                case "verify-candidate":
                    return FaultInjectionTests.VerifyCandidateDirectories(
                        Require(opts, "--baseline-dir"),
                        Require(opts, "--candidate-dir"),
                        opts.TryGetValue("--request-key", out string? rk) ? rk : "verify-candidate");
                case "live":
                    LiveAndPublishVerification.RunLiveTierB1AndB2(
                        Require(opts, "--sample-dir"),
                        Require(opts, "--cooker"),
                        Require(opts, "--shader-manifest"),
                        Require(opts, "--env"),
                        Require(opts, "--env-meta"));
                    return 0;
                case "live-single":
                    LiveAndPublishVerification.RunLiveSingleChildEntry(opts);
                    return 0;
                case "publish-proof":
                    LiveAndPublishVerification.RunPublishedWindowsDeliveryProof(
                        Require(opts, "--sample-dir"),
                        Require(opts, "--sdk-root"));
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown TidefrontOracle mode '{mode}'.");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static string Require(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new ArgumentException($"Missing required option '{key}'.");
}
