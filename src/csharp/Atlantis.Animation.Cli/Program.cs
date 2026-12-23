using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Animation.Authoring;

namespace Atlantis.Animation.Cli;

// Zero-NuGet headless CLI sharing AnimationAuthoringSession / Compiler / Simulator / Loopback protocol (Spec 0277 A3 R3).
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        try
        {
            string cmd = args[0].ToLowerInvariant();
            return cmd switch
            {
                "describe" => RunDescribe(args),
                "validate" => RunValidate(args),
                "compile" => RunCompile(args),
                "package" => RunPackage(args),
                "simulate" => RunSimulate(args),
                "compare" => RunCompare(args),
                "commit" => RunCommit(args),
                "batch-verify" => RunBatchVerify(args),
                _ => UsageError($"Unknown command '{args[0]}'."),
            };
        }
        catch (Exception ex)
        {
            WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("ok", false);
                w.WriteString("error", ex.Message);
                w.WriteEndObject();
            });
            return 1;
        }
    }

    private static int RunDescribe(string[] args)
    {
        string? sessionPath = GetOpt(args, "--session");
        string? docFilter = GetOpt(args, "--doc");
        if (!string.IsNullOrWhiteSpace(sessionPath))
        {
            using var client = new AnimationAuthoringClient(AnimationAuthoringServer.LoadDiscoveryFile(sessionPath));
            string raw = client.CallRaw("anim.describe", w =>
            {
                if (!string.IsNullOrWhiteSpace(docFilter)) w.WriteString("document", docFilter);
            });
            Console.WriteLine(raw);
            return IsOkJson(raw) ? 0 : 2;
        }

        string dir = GetOpt(args, "--dir") ?? Directory.GetCurrentDirectory();
        var (controllers, libraries, overrides, bindings, _) = DiscoverDirectory(dir);
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("directory", Path.GetFullPath(dir));
            w.WriteNumber("controllerCount", controllers.Count);
            w.WriteNumber("libraryCount", libraries.Count);
            w.WriteNumber("overrideCount", overrides.Count);
            w.WriteNumber("bindingCount", bindings.Count);
            w.WritePropertyName("controllers");
            w.WriteStartArray();
            foreach (AnimationControllerDocument c in controllers)
            {
                w.WriteStartObject();
                w.WriteString("documentId", c.DocumentId);
                w.WriteString("skeletonSignature", c.SkeletonSignature);
                w.WriteNumber("stateCount", c.States.Count);
                w.WriteNumber("transitionCount", c.Transitions.Count);
                w.WriteString("semanticHash", c.ComputeSemanticHash());
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
        return 0;
    }

    private static int RunValidate(string[] args)
    {
        string? sessionPath = GetOpt(args, "--session");
        if (!string.IsNullOrWhiteSpace(sessionPath))
        {
            string? docId = GetOpt(args, "--doc");
            using var client = new AnimationAuthoringClient(AnimationAuthoringServer.LoadDiscoveryFile(sessionPath));
            string raw = client.CallRaw("anim.validate", w =>
            {
                if (!string.IsNullOrWhiteSpace(docId)) w.WriteString("document", docId);
            });
            Console.WriteLine(raw);
            return IsOkJson(raw) ? 0 : 2;
        }

        string? ctrlPath = GetPositional(args, 1) ?? GetOpt(args, "--controller");
        if (string.IsNullOrWhiteSpace(ctrlPath)) return UsageError("validate requires <controller.json> or --session <path>.");

        AnimationControllerDocument doc = AnimationControllerDocument.Deserialize(File.ReadAllText(ctrlPath, Encoding.UTF8));
        var libs = LoadLibraries(GetAllOpts(args, "--library"));
        AnimatorOverrideMapDocument? ov = LoadOptionalOverride(GetOpt(args, "--override"));
        AnimationCompileResult res = AnimationControllerCompiler.Compile(doc, libs.Count > 0 ? libs : null, ov);

        WriteCompileJson(doc.DocumentId, res, outPath: null);
        return res.Ok ? 0 : 2;
    }

    private static int RunCompile(string[] args)
    {
        string? ctrlPath = GetPositional(args, 1) ?? GetOpt(args, "--controller");
        string? outPath = GetOpt(args, "--out");
        if (string.IsNullOrWhiteSpace(ctrlPath) || string.IsNullOrWhiteSpace(outPath))
            return UsageError("compile requires <controller.json> --out <compiled.json>.");

        AnimationControllerDocument doc = AnimationControllerDocument.Deserialize(File.ReadAllText(ctrlPath, Encoding.UTF8));
        var libs = LoadLibraries(GetAllOpts(args, "--library"));
        AnimatorOverrideMapDocument? ov = LoadOptionalOverride(GetOpt(args, "--override"));
        AnimationCompileResult res = AnimationControllerCompiler.Compile(doc, libs.Count > 0 ? libs : null, ov);

        if (res.Ok && res.Compiled is not null)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = outPath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, res.Compiled.Serialize(), new UTF8Encoding(false));
            File.Move(tmp, outPath, overwrite: true);
        }

        WriteCompileJson(doc.DocumentId, res, res.Ok ? Path.GetFullPath(outPath) : null);
        return res.Ok ? 0 : 2;
    }

    private static int RunPackage(string[] args)
    {
        string? inDir = GetOpt(args, "--dir") ?? GetPositional(args, 1);
        string? outDir = GetOpt(args, "--out");
        if (string.IsNullOrWhiteSpace(inDir) || string.IsNullOrWhiteSpace(outDir))
            return UsageError("package requires --dir <input_dir> --out <package_dir>.");

        var (controllers, libraries, overrides, bindings, clipMeta) = DiscoverDirectory(inDir);
        AnimationPackageBuildResult pkg = AnimationControllerCompiler.BuildPackage(
            outDir, controllers, libraries, overrides, bindings, clipMeta);

        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", pkg.Ok);
            w.WriteString("outputDirectory", Path.GetFullPath(pkg.OutputDirectory));
            if (!string.IsNullOrEmpty(pkg.ManifestPath)) w.WriteString("manifestPath", Path.GetFullPath(pkg.ManifestPath));
            w.WriteNumber("compiledControllerCount", pkg.Manifest?.Controllers.Count ?? 0);
            w.WriteNumber("bindingCount", pkg.Manifest?.Bindings.Count ?? 0);
            WriteDiagArray(w, "errors", pkg.Errors);
            WriteDiagArray(w, "warnings", pkg.Warnings);
            w.WriteEndObject();
        });
        return pkg.Ok ? 0 : 2;
    }

    private static int RunSimulate(string[] args)
    {
        string? scriptPath = GetOpt(args, "--script");
        if (string.IsNullOrWhiteSpace(scriptPath)) return UsageError("simulate requires --script <input_script.json>.");
        string scriptJson = File.ReadAllText(scriptPath, Encoding.UTF8);

        string? sessionPath = GetOpt(args, "--session");
        if (!string.IsNullOrWhiteSpace(sessionPath))
        {
            string? docId = GetOpt(args, "--doc");
            using var client = new AnimationAuthoringClient(AnimationAuthoringServer.LoadDiscoveryFile(sessionPath));
            string raw = client.CallRaw("anim.simulate", w =>
            {
                if (!string.IsNullOrWhiteSpace(docId)) w.WriteString("document", docId);
                w.WriteString("scriptJson", scriptJson);
            });
            Console.WriteLine(raw);
            return IsOkJson(raw) ? 0 : 2;
        }

        string? ctrlPath = GetPositional(args, 1) ?? GetOpt(args, "--controller");
        if (string.IsNullOrWhiteSpace(ctrlPath)) return UsageError("simulate requires <controller.json> or --session <path>.");

        AnimationControllerDocument doc = AnimationControllerDocument.Deserialize(File.ReadAllText(ctrlPath, Encoding.UTF8));
        AnimationInputScript script = AnimationInputScript.Deserialize(scriptJson);
        var libs = LoadLibraries(GetAllOpts(args, "--library"));
        AnimatorOverrideMapDocument? ov = LoadOptionalOverride(GetOpt(args, "--override"));
        AnimSimResult res = AnimationControllerSimulator.Simulate(doc, script, null, libs.Count > 0 ? libs : null, ov);

        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", res.Ok);
            w.WriteString("document", doc.DocumentId);
            w.WriteNumber("tickCount", res.Ticks.Count);
            WriteDiagArray(w, "diagnostics", res.Diagnostics);
            w.WritePropertyName("ticks");
            w.WriteStartArray();
            foreach (AnimSimTickSnapshot s in res.Ticks)
            {
                w.WriteStartObject();
                w.WriteNumber("tick", s.Tick);
                w.WriteString("activeStateId", s.ActiveStateId);
                w.WriteString("activeStateName", s.ActiveStateName);
                w.WriteNumber("normalizedTime", s.NormalizedTime);
                if (s.TransitionTakenId is not null) w.WriteString("transitionTakenId", s.TransitionTakenId);
                w.WriteNumber("firedEventCount", s.FiredEvents.Count);
                if (s.OverlaySlot is { } ov) w.WriteNumber("overlayWeight", ov.Weight);
                if (s.OverlayEndedEvents is { Count: > 0 }) w.WriteString("overlayEndedReason", s.OverlayEndedEvents[0].Reason);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
        return res.Ok ? 0 : 2;
    }

    private static int RunCompare(string[] args)
    {
        string? docAPath = GetPositional(args, 1) ?? GetOpt(args, "--a");
        string? docBPath = GetPositional(args, 2) ?? GetOpt(args, "--b");
        string? scriptPath = GetOpt(args, "--script");
        if (string.IsNullOrWhiteSpace(docAPath) || string.IsNullOrWhiteSpace(docBPath) || string.IsNullOrWhiteSpace(scriptPath))
            return UsageError("compare requires <docA.json> <docB.json> --script <input_script.json>.");

        AnimationControllerDocument docA = AnimationControllerDocument.Deserialize(File.ReadAllText(docAPath, Encoding.UTF8));
        AnimationControllerDocument docB = AnimationControllerDocument.Deserialize(File.ReadAllText(docBPath, Encoding.UTF8));
        AnimationInputScript script = AnimationInputScript.Deserialize(File.ReadAllText(scriptPath, Encoding.UTF8));
        var libs = LoadLibraries(GetAllOpts(args, "--library"));
        AnimSimCompareReport cmp = AnimationControllerSimulator.Compare(docA, docB, script, null, libs.Count > 0 ? libs : null);

        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", cmp.Ok);
            w.WriteNumber("totalTicks", cmp.TotalTicks);
            w.WriteNumber("differingStateTicks", cmp.DifferingStateTicks);
            w.WriteNumber("maxWeightDelta", cmp.MaxWeightDelta);
            w.WriteNumber("maxPhaseDelta", cmp.MaxPhaseDelta);
            w.WriteNumber("overlayWeightMaxDelta", cmp.OverlayWeightMaxDelta);
            w.WriteNumber("overlayInterruptionDiffCount", cmp.OverlayInterruptionDiffCount);
            w.WriteNumber("tickDiffCount", cmp.TickDiffs.Count);
            w.WriteNumber("duplicateEventTicksA", cmp.DuplicateEventTicksA.Count);
            w.WriteNumber("duplicateEventTicksB", cmp.DuplicateEventTicksB.Count);
            WriteDiagArray(w, "diagnostics", cmp.Diagnostics);
            w.WriteEndObject();
        });
        return cmp.Ok ? 0 : 2;
    }

    private static int RunCommit(string[] args)
    {
        string? sessionPath = GetOpt(args, "--session");
        string? docId = GetOpt(args, "--doc");
        string? expectedStr = GetOpt(args, "--expected");
        string? reqId = GetOpt(args, "--request-id") ?? Guid.NewGuid().ToString("N");
        string? opsPath = GetOpt(args, "--ops");
        string actor = GetOpt(args, "--actor") ?? "Human";
        string summary = GetOpt(args, "--summary") ?? "cli commit";

        if (string.IsNullOrWhiteSpace(sessionPath) || string.IsNullOrWhiteSpace(opsPath) || !ulong.TryParse(expectedStr, out ulong expected))
            return UsageError("commit requires --session <path> --expected <rev> --ops <ops.json> [--doc <id>].");

        using JsonDocument opsDoc = JsonDocument.Parse(File.ReadAllText(opsPath, Encoding.UTF8));
        using var client = new AnimationAuthoringClient(AnimationAuthoringServer.LoadDiscoveryFile(sessionPath));
        string raw = client.CallRaw("anim.commit", w =>
        {
            if (!string.IsNullOrWhiteSpace(docId)) w.WriteString("document", docId);
            w.WriteNumber("expectedRevision", expected);
            w.WriteString("requestId", reqId);
            w.WriteString("actor", actor);
            w.WriteString("summary", summary);
            w.WritePropertyName("operations");
            opsDoc.RootElement.WriteTo(w);
        });
        Console.WriteLine(raw);
        return IsOkJson(raw) ? 0 : 2;
    }

    private static int RunBatchVerify(string[] args)
    {
        string? inDir = GetOpt(args, "--dir") ?? GetPositional(args, 1);
        string? scriptPath = GetOpt(args, "--script");
        if (string.IsNullOrWhiteSpace(inDir) || string.IsNullOrWhiteSpace(scriptPath))
            return UsageError("batch-verify requires --dir <input_dir> --script <input_script.json> [--out-package <dir>] [--out-report <file>] [--expect-final <state>] [--pose-assets <dir>] [--allow-unmeasured-pose].");

        AnimationInputScript script = AnimationInputScript.Deserialize(File.ReadAllText(scriptPath, Encoding.UTF8));
        string? poseDir = GetOpt(args, "--pose-assets");
        IAnimPoseEvaluator? poseEvaluator = null;
        if (!string.IsNullOrWhiteSpace(poseDir))
        {
            var (_, libs, _, _, _) = DiscoverDirectory(inDir);
            poseEvaluator = AnimationAssetPoseEvaluator.FromDirectory(poseDir, libs);
        }

        var opts = new AnimBatchVerifyOptions(
            OutputPackageDirectory: GetOpt(args, "--out-package"),
            ExpectedFinalState: GetOpt(args, "--expect-final"),
            RequireZeroOutOfMaskDelta: !HasFlag(args, "--allow-unmeasured-pose"),
            PackageReplayRunner: new EnginePackageReplayRunner(),
            PoseEvaluator: poseEvaluator,
            RequirePackageReplay: true);
        AnimVerificationReport report = AnimationBatchVerifier.RunOnDirectory(inDir, script, opts);
        string json = report.Serialize();

        string? outReport = GetOpt(args, "--out-report");
        if (!string.IsNullOrWhiteSpace(outReport))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outReport));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = outReport + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, outReport, overwrite: true);
        }

        Console.WriteLine(json);
        return report.Ok ? 0 : 2;
    }

    private static (
        List<AnimationControllerDocument> Controllers,
        List<AnimationLibraryDocument> Libraries,
        List<AnimatorOverrideMapDocument> Overrides,
        List<AnimatorBindingDocument> Bindings,
        List<AnimationClipMetadataDocument> ClipMeta) DiscoverDirectory(string dir)
    {
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"Directory not found: {dir}");
        var controllers = new List<AnimationControllerDocument>();
        var libraries = new List<AnimationLibraryDocument>();
        var overrides = new List<AnimatorOverrideMapDocument>();
        var bindings = new List<AnimatorBindingDocument>();
        var clipMeta = new List<AnimationClipMetadataDocument>();

        foreach (string file in Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories).OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".animcontroller.json", StringComparison.OrdinalIgnoreCase))
                controllers.Add(AnimationControllerDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
            else if (name.EndsWith(".animlib.json", StringComparison.OrdinalIgnoreCase))
                libraries.Add(AnimationLibraryDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
            else if (name.EndsWith(".animoverride.json", StringComparison.OrdinalIgnoreCase))
                overrides.Add(AnimatorOverrideMapDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
            else if (name.EndsWith(".animbinding.json", StringComparison.OrdinalIgnoreCase))
                bindings.Add(AnimatorBindingDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
            else if (name.EndsWith(".animclip.json", StringComparison.OrdinalIgnoreCase))
                clipMeta.Add(AnimationClipMetadataDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
        }
        return (controllers, libraries, overrides, bindings, clipMeta);
    }

    private static List<AnimationLibraryDocument> LoadLibraries(IReadOnlyList<string> paths)
    {
        var list = new List<AnimationLibraryDocument>(paths.Count);
        foreach (string p in paths) list.Add(AnimationLibraryDocument.Deserialize(File.ReadAllText(p, Encoding.UTF8)));
        return list;
    }

    private static AnimatorOverrideMapDocument? LoadOptionalOverride(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : AnimatorOverrideMapDocument.Deserialize(File.ReadAllText(path, Encoding.UTF8));

    private static void WriteCompileJson(string docId, AnimationCompileResult res, string? outPath) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", res.Ok);
        w.WriteString("document", docId);
        if (outPath is not null) w.WriteString("outputPath", outPath);
        if (res.Compiled is not null) w.WriteString("semanticHash", res.Compiled.SemanticHash);
        w.WritePropertyName("requiredClipIds");
        w.WriteStartArray();
        foreach (string cid in res.RequiredClipIds) w.WriteStringValue(cid);
        w.WriteEndArray();
        WriteDiagArray(w, "errors", res.Errors);
        WriteDiagArray(w, "warnings", res.Warnings);
        w.WriteEndObject();
    });

    private static void WriteDiagArray(Utf8JsonWriter w, string prop, IReadOnlyList<AnimDiagnostic> diags)
    {
        w.WritePropertyName(prop);
        w.WriteStartArray();
        foreach (AnimDiagnostic d in diags)
        {
            w.WriteStartObject();
            w.WriteString("code", d.Code.ToString());
            if (!string.IsNullOrEmpty(d.ObjectId)) w.WriteString("objectId", d.ObjectId);
            if (!string.IsNullOrEmpty(d.Field)) w.WriteString("field", d.Field);
            w.WriteString("message", d.Message);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static bool IsOkJson(string raw)
    {
        using JsonDocument d = JsonDocument.Parse(raw);
        return d.RootElement.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.True;
    }

    private static bool HasFlag(string[] args, string flag)
    {
        for (int i = 1; i < args.Length; ++i)
            if (string.Equals(args[i], flag, StringComparison.Ordinal)) return true;
        return false;
    }

    private static string? GetOpt(string[] args, string flag)
    {
        for (int i = 1; i < args.Length - 1; ++i)
            if (string.Equals(args[i], flag, StringComparison.Ordinal)) return args[i + 1];
        return null;
    }

    private static List<string> GetAllOpts(string[] args, string flag)
    {
        var list = new List<string>();
        for (int i = 1; i < args.Length - 1; ++i)
            if (string.Equals(args[i], flag, StringComparison.Ordinal)) list.Add(args[i + 1]);
        return list;
    }

    private static string? GetPositional(string[] args, int index)
    {
        if (index < args.Length && !args[index].StartsWith("--", StringComparison.Ordinal)) return args[index];
        return null;
    }

    private static void WriteJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) write(w);
        Console.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
    }

    private static int UsageError(string msg)
    {
        Console.Error.WriteLine("atlantis-anim-cli: " + msg);
        PrintUsage();
        return 1;
    }

    private static void PrintUsage() => Console.WriteLine(
        "Usage: Atlantis.Animation.Cli <describe|validate|compile|package|simulate|compare|commit|batch-verify> [options]");
}
