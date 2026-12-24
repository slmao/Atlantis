using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Runtime binding loaded from a standalone anim_package.manifest.json without Authoring assembly references (Spec 0277 A3 R2 / ADR 0314).
public sealed class LoadedAnimationPackageBinding
{
    public string BindingId { get; init; } = string.Empty;
    public EntityGuid EntityGuid { get; init; }
    public string ControllerId { get; init; } = string.Empty;
    public string OverrideMapId { get; init; } = string.Empty;
    public string SkeletonSignature { get; init; } = string.Empty;
    public AnimationGraph Graph { get; init; } = null!;
    public IReadOnlyDictionary<string, bool> DefaultBoolOverrides { get; init; } = new Dictionary<string, bool>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, int> DefaultIntOverrides { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, float> DefaultFloatOverrides { get; init; } = new Dictionary<string, float>(StringComparer.Ordinal);

    public void AttachAndApplyDefaults(AnimatorHost host, EntityGuid? entityOverride = null)
    {
        EntityGuid target = entityOverride ?? EntityGuid;
        host.Attach(target, Graph);
        foreach ((string name, bool val) in DefaultBoolOverrides)
            if (Graph.TryGetParameter(name, out AnimationParamId pid)) host.SetBool(target, pid, val);
        foreach ((string name, int val) in DefaultIntOverrides)
            if (Graph.TryGetParameter(name, out AnimationParamId pid)) host.SetInt(target, pid, val);
        foreach ((string name, float val) in DefaultFloatOverrides)
            if (Graph.TryGetParameter(name, out AnimationParamId pid)) host.SetFloat(target, pid, val);
    }
}

// Pure runtime loader deserializing atlantis.anim_compiled/1 and atlantis.anim_package/1 directly into AnimationGraphBuilder (ADR 0308 / ADR 0314).
public static class AnimationGraphLoader
{
    public const string CompiledSchemaVersion = "atlantis.anim_compiled/1";
    public const string PackageSchemaVersion = "atlantis.anim_package/1";

    public static AnimationGraph LoadCompiledFile(string filePath) =>
        LoadCompiledJson(File.ReadAllText(filePath, Encoding.UTF8));

    public static AnimationGraph LoadCompiledJson(string compiledJson)
    {
        using JsonDocument doc = JsonDocument.Parse(compiledJson);
        JsonElement root = doc.RootElement;
        string? schema = root.TryGetProperty("schemaVersion", out JsonElement sv) ? sv.GetString() : null;
        if (!string.Equals(schema, CompiledSchemaVersion, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported compiled animation controller schema '{schema}'.");

        var gb = new AnimationGraphBuilder();
        var paramIds = new List<AnimationParamId>();
        if (root.TryGetProperty("parameters", out JsonElement paramsEl) && paramsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement p in paramsEl.EnumerateArray())
            {
                string name = p.GetProperty("name").GetString() ?? throw new InvalidOperationException("Parameter name missing.");
                string kind = p.GetProperty("kind").GetString() ?? "float";
                AnimationParamId pid = kind switch
                {
                    "bool" => gb.AddBool(name, p.TryGetProperty("defaultBool", out JsonElement db) && db.GetBoolean()),
                    "int" => gb.AddInt(name, p.TryGetProperty("defaultInt", out JsonElement di) ? di.GetInt32() : 0),
                    "float" => gb.AddFloat(name, p.TryGetProperty("defaultFloat", out JsonElement df) ? df.GetSingle() : 0.0f),
                    "trigger" => gb.AddTrigger(name),
                    _ => throw new InvalidOperationException($"Unsupported animation parameter kind '{kind}'."),
                };
                paramIds.Add(pid);
            }
        }

        var sourceGuidByClipId = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("clipBindings", out JsonElement cbEl) && cbEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement cb in cbEl.EnumerateArray())
            {
                string cid = cb.TryGetProperty("clipId", out JsonElement c) ? (c.GetString() ?? string.Empty) : string.Empty;
                string sg = cb.TryGetProperty("sourceGuid", out JsonElement s) ? (s.GetString() ?? string.Empty) : string.Empty;
                if (!string.IsNullOrEmpty(cid) && !string.IsNullOrEmpty(sg))
                    sourceGuidByClipId.TryAdd(cid, sg);
            }
        }

        int defaultStateIdx = root.TryGetProperty("defaultStateIndex", out JsonElement dsi) ? dsi.GetInt32() : 0;
        var stateIds = new List<AnimationStateId>();
        if (root.TryGetProperty("states", out JsonElement statesEl) && statesEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement s in statesEl.EnumerateArray())
            {
                string name = s.GetProperty("name").GetString() ?? throw new InvalidOperationException("State name missing.");
                string clipName = s.TryGetProperty("clipName", out JsonElement cnEl) ? (cnEl.GetString() ?? string.Empty) : string.Empty;
                string clipId = s.TryGetProperty("clipId", out JsonElement cidEl) ? (cidEl.GetString() ?? string.Empty) : string.Empty;
                string sourceGuid = s.TryGetProperty("sourceGuid", out JsonElement sgEl) ? (sgEl.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrEmpty(sourceGuid) && !string.IsNullOrEmpty(clipId) && sourceGuidByClipId.TryGetValue(clipId, out string? boundSg))
                    sourceGuid = boundSg;
                bool loop = !s.TryGetProperty("loop", out JsonElement lp) || lp.GetBoolean();
                float speed = s.TryGetProperty("speed", out JsonElement sp) ? sp.GetSingle() : 1.0f;
                bool cancelsOverlay = s.TryGetProperty("cancelsOverlay", out JsonElement co) && co.GetBoolean();

                var evList = new List<AnimationTimelineEventDef>();
                if (s.TryGetProperty("events", out JsonElement evsEl) && evsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement ev in evsEl.EnumerateArray())
                    {
                        float nt = ev.GetProperty("normalizedTime").GetSingle();
                        int eid = ev.GetProperty("eventId").GetInt32();
                        int payload = ev.TryGetProperty("payload", out JsonElement pl) ? pl.GetInt32() : 0;
                        evList.Add(new AnimationTimelineEventDef(nt, eid, payload));
                    }
                }

                string motionKind = s.TryGetProperty("motionKind", out JsonElement mk) ? (mk.GetString() ?? "singleClip") : "singleClip";
                if (string.Equals(motionKind, "blend1D", StringComparison.OrdinalIgnoreCase))
                {
                    int paramIdx = s.GetProperty("blendParamIndex").GetInt32();
                    bool syncPhase = !s.TryGetProperty("syncNormalizedPhase", out JsonElement spEl) || spEl.GetBoolean();
                    string evSrcStr = s.TryGetProperty("eventSourceMode", out JsonElement esEl) ? (esEl.GetString() ?? "sharedPhaseTrack") : "sharedPhaseTrack";
                    AnimationEventSourceMode evSrc = string.Equals(evSrcStr, "dominantChildOnly", StringComparison.OrdinalIgnoreCase)
                        ? AnimationEventSourceMode.DominantChildOnly : AnimationEventSourceMode.SharedPhaseTrack;
                    var children = new List<AnimationBlend1DChild>();
                    foreach (JsonElement ch in s.GetProperty("blendChildren").EnumerateArray())
                    {
                        string chClip = ch.TryGetProperty("clipName", out JsonElement chCnEl) ? (chCnEl.GetString() ?? string.Empty) : string.Empty;
                        string chClipId = ch.TryGetProperty("clipId", out JsonElement chCidEl) ? (chCidEl.GetString() ?? string.Empty) : string.Empty;
                        string chSourceGuid = ch.TryGetProperty("sourceGuid", out JsonElement chSgEl) ? (chSgEl.GetString() ?? string.Empty) : string.Empty;
                        if (string.IsNullOrEmpty(chSourceGuid) && !string.IsNullOrEmpty(chClipId) && sourceGuidByClipId.TryGetValue(chClipId, out string? chBoundSg))
                            chSourceGuid = chBoundSg;
                        float thr = ch.GetProperty("threshold").GetSingle();
                        float ts = ch.TryGetProperty("timeScale", out JsonElement tsEl) ? tsEl.GetSingle() : 1.0f;
                        float po = ch.TryGetProperty("phaseOffset", out JsonElement poEl) ? poEl.GetSingle() : 0.0f;
                        var chEvs = new List<AnimationTimelineEventDef>();
                        if (ch.TryGetProperty("events", out JsonElement ceEl) && ceEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement ev in ceEl.EnumerateArray())
                                chEvs.Add(new AnimationTimelineEventDef(ev.GetProperty("normalizedTime").GetSingle(), ev.GetProperty("eventId").GetInt32(), ev.TryGetProperty("payload", out JsonElement pl) ? pl.GetInt32() : 0));
                        }
                        children.Add(new AnimationBlend1DChild(chClip, thr, ts, po, chEvs.Count > 0 ? chEvs : null, chClipId, chSourceGuid));
                    }
                    stateIds.Add(gb.AddBlend1DState(name, paramIds[paramIdx], children, loop, speed, syncPhase, evSrc, evList.ToArray(), isDefault: idx == defaultStateIdx, cancelsOverlay: cancelsOverlay));
                }
                else
                {
                    stateIds.Add(gb.AddState(name, clipName, loop, speed, evList.ToArray(), isDefault: idx == defaultStateIdx, cancelsOverlay: cancelsOverlay, clipId: clipId, sourceGuid: sourceGuid));
                }
                ++idx;
            }
        }

        if (root.TryGetProperty("transitions", out JsonElement transEl) && transEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement t in transEl.EnumerateArray())
            {
                int fromIdx = t.GetProperty("fromStateIndex").GetInt32();
                int toIdx = t.GetProperty("toStateIndex").GetInt32();
                float blend = t.TryGetProperty("blendDurationSeconds", out JsonElement bd) ? bd.GetSingle() : 0.0f;
                bool hasExit = t.TryGetProperty("hasExitTime", out JsonElement he) && he.GetBoolean();
                float exitNorm = t.TryGetProperty("exitTimeNormalized", out JsonElement en) ? en.GetSingle() : 1.0f;
                int prio = t.TryGetProperty("priority", out JsonElement pr) ? pr.GetInt32() : 0;
                bool canSelf = t.TryGetProperty("canTransitionToSelf", out JsonElement cs) && cs.GetBoolean();

                var conds = new List<AnimationCondition>();
                if (t.TryGetProperty("conditions", out JsonElement condsEl) && condsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement c in condsEl.EnumerateArray())
                    {
                        int pIdx = c.GetProperty("paramIndex").GetInt32();
                        AnimationConditionOp op = ParseOp(c.GetProperty("op").GetString() ?? "isTrue");
                        float tf = c.TryGetProperty("thresholdFloat", out JsonElement tfe) ? tfe.GetSingle() : 0.0f;
                        int ti = c.TryGetProperty("thresholdInt", out JsonElement tie) ? tie.GetInt32() : 0;
                        conds.Add(new AnimationCondition(paramIds[pIdx], op, tf, ti));
                    }
                }

                if (fromIdx < 0)
                    gb.AddAnyStateTransition(stateIds[toIdx], blend, prio, canSelf, conds.ToArray());
                else
                    gb.AddTransition(stateIds[fromIdx], stateIds[toIdx], blend, hasExit, exitNorm, prio, canSelf, conds.ToArray());
            }
        }

        if (root.TryGetProperty("boneMasks", out JsonElement masksEl) && masksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement m in masksEl.EnumerateArray())
            {
                string mName = m.GetProperty("name").GetString() ?? string.Empty;
                string rootBone = m.TryGetProperty("rootBone", out JsonElement rb) ? (rb.GetString() ?? string.Empty) : string.Empty;
                bool includeSubtree = !m.TryGetProperty("includeSubtree", out JsonElement isEl) || isEl.GetBoolean();
                float weight = m.TryGetProperty("defaultWeight", out JsonElement dw) ? dw.GetSingle() : 1.0f;
                var excludes = new List<string>();
                if (m.TryGetProperty("excludeBones", out JsonElement exEl) && exEl.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement ex in exEl.EnumerateArray())
                        if (ex.GetString() is { Length: > 0 } s) excludes.Add(s);
                Dictionary<string, float>? overrides = null;
                if (m.TryGetProperty("boneWeightOverrides", out JsonElement ovEl) && ovEl.ValueKind == JsonValueKind.Object)
                {
                    overrides = new Dictionary<string, float>(StringComparer.Ordinal);
                    foreach (JsonProperty prop in ovEl.EnumerateObject())
                        overrides[prop.Name] = prop.Value.GetSingle();
                }
                float[]? precomp = null;
                if (m.TryGetProperty("jointWeights", out JsonElement jwEl) && jwEl.ValueKind == JsonValueKind.Array && jwEl.GetArrayLength() > 0)
                {
                    precomp = new float[jwEl.GetArrayLength()];
                    int wi = 0;
                    foreach (JsonElement wv in jwEl.EnumerateArray()) precomp[wi++] = wv.GetSingle();
                }
                if (!string.IsNullOrWhiteSpace(mName))
                    gb.AddBoneMask(new AnimationBoneMaskDef(mName, rootBone, excludes, weight, overrides, precomp, includeSubtree));
            }
        }

        if (root.TryGetProperty("sockets", out JsonElement socksEl) && socksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement s in socksEl.EnumerateArray())
            {
                string sName = s.GetProperty("name").GetString() ?? string.Empty;
                string bName = s.TryGetProperty("boneName", out JsonElement bn) ? (bn.GetString() ?? string.Empty) : string.Empty;
                int jIdx = s.TryGetProperty("jointIndex", out JsonElement ji) ? ji.GetInt32() : -1;
                float[] lp = ReadFloatArray(s, "localPosition", 3, 0f, 0f, 0f);
                float[] lr = ReadFloatArray(s, "localRotationXyzw", 4, 0f, 0f, 0f, 1f);
                float[] ls = ReadFloatArray(s, "localScale", 3, 1f, 1f, 1f);
                if (!string.IsNullOrWhiteSpace(sName))
                    gb.AddSocket(new AnimationSocketDef(sName, bName, jIdx, lp[0], lp[1], lp[2], lr[0], lr[1], lr[2], lr[3], ls[0], ls[1], ls[2]));
            }
        }

        if (root.TryGetProperty("overlaySlot", out JsonElement slotEl) && slotEl.ValueKind == JsonValueKind.Object)
        {
            string slotName = slotEl.TryGetProperty("name", out JsonElement sn) ? (sn.GetString() ?? "UpperBody") : "UpperBody";
            string maskName = slotEl.TryGetProperty("maskName", out JsonElement mn) ? (mn.GetString() ?? string.Empty) : string.Empty;
            float defIn = slotEl.TryGetProperty("defaultBlendInSeconds", out JsonElement bi) ? bi.GetSingle() : 0.08f;
            float defOut = slotEl.TryGetProperty("defaultBlendOutSeconds", out JsonElement bo) ? bo.GetSingle() : 0.12f;
            int defPrio = slotEl.TryGetProperty("defaultPriority", out JsonElement dp) ? dp.GetInt32() : 0;
            gb.SetOverlaySlot(new AnimationOverlaySlotDef(slotName, maskName, defIn, defOut, defPrio));
        }

        return gb.Build();
    }

    private static float[] ReadFloatArray(JsonElement obj, string prop, int len, params float[] defaults)
    {
        var arr = new float[len];
        Array.Copy(defaults, arr, Math.Min(defaults.Length, len));
        if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (JsonElement item in el.EnumerateArray())
            {
                if (i >= len) break;
                arr[i++] = item.GetSingle();
            }
        }
        return arr;
    }

    public static AnimationGraph LoadPackageController(string packageDirectory, string controllerId, string? overrideId = null)
    {
        string manifestPath = Path.Combine(packageDirectory, "anim_package.manifest.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        JsonElement root = doc.RootElement;
        if (!string.Equals(root.GetProperty("schemaVersion").GetString(), PackageSchemaVersion, StringComparison.Ordinal))
            throw new InvalidOperationException("Unsupported animation package manifest schema.");

        string targetOv = overrideId ?? string.Empty;
        foreach (JsonElement entry in root.GetProperty("controllers").EnumerateArray())
        {
            string cid = entry.GetProperty("controllerId").GetString() ?? string.Empty;
            string ov = entry.TryGetProperty("overrideId", out JsonElement oe) ? (oe.GetString() ?? string.Empty) : string.Empty;
            if (string.Equals(cid, controllerId, StringComparison.Ordinal) && string.Equals(ov, targetOv, StringComparison.Ordinal))
            {
                string rel = entry.GetProperty("artifactRelativePath").GetString() ?? string.Empty;
                return LoadCompiledFileVerified(ResolvePackageArtifactPath(packageDirectory, rel), cid, ov);
            }
        }
        throw new KeyNotFoundException($"Controller '{controllerId}' (override='{targetOv}') not found in package '{packageDirectory}'.");
    }

    public static LoadedAnimationPackageBinding LoadPackageBinding(string packageDirectory, string bindingOrEntityId)
    {
        string manifestPath = Path.Combine(packageDirectory, "anim_package.manifest.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        JsonElement root = doc.RootElement;
        if (!string.Equals(root.GetProperty("schemaVersion").GetString(), PackageSchemaVersion, StringComparison.Ordinal))
            throw new InvalidOperationException("Unsupported animation package manifest schema.");

        var controllerPaths = new Dictionary<(string ControllerId, string OverrideId), string>();
        if (root.TryGetProperty("controllers", out JsonElement ctrlsEl) && ctrlsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement ce in ctrlsEl.EnumerateArray())
            {
                string cid = ce.GetProperty("controllerId").GetString() ?? string.Empty;
                string ov = ce.TryGetProperty("overrideId", out JsonElement coe) ? (coe.GetString() ?? string.Empty) : string.Empty;
                string path = ce.GetProperty("artifactRelativePath").GetString() ?? string.Empty;
                controllerPaths[(cid, ov)] = path;
            }
        }

        foreach (JsonElement b in root.GetProperty("bindings").EnumerateArray())
        {
            string bid = b.GetProperty("bindingId").GetString() ?? string.Empty;
            string eguid = b.GetProperty("entityGuid").GetString() ?? string.Empty;
            if (!string.Equals(bid, bindingOrEntityId, StringComparison.Ordinal) &&
                !string.Equals(eguid, bindingOrEntityId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string cid = b.GetProperty("controllerId").GetString() ?? string.Empty;
            string ovId = b.TryGetProperty("overrideMapId", out JsonElement ov) ? (ov.GetString() ?? string.Empty) : string.Empty;
            string rel = b.GetProperty("artifactRelativePath").GetString() ?? string.Empty;
            if (controllerPaths.Count > 0 &&
                (!controllerPaths.TryGetValue((cid, ovId), out string? manifestRel) || !string.Equals(manifestRel, rel, StringComparison.Ordinal)))
            {
                throw new InvalidDataException(
                    $"Binding '{bid}' artifact path '{rel}' does not match manifest controller entry for ('{cid}', '{ovId}').");
            }
            AnimationGraph graph = LoadCompiledFileVerified(ResolvePackageArtifactPath(packageDirectory, rel), cid, ovId);
            var bools = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (b.TryGetProperty("defaultBoolOverrides", out JsonElement bo) && bo.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty p in bo.EnumerateObject()) bools[p.Name] = p.Value.GetBoolean();
            var ints = new Dictionary<string, int>(StringComparer.Ordinal);
            if (b.TryGetProperty("defaultIntOverrides", out JsonElement io) && io.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty p in io.EnumerateObject()) ints[p.Name] = p.Value.GetInt32();
            var floats = new Dictionary<string, float>(StringComparer.Ordinal);
            if (b.TryGetProperty("defaultFloatOverrides", out JsonElement fo) && fo.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty p in fo.EnumerateObject()) floats[p.Name] = p.Value.GetSingle();

            return new LoadedAnimationPackageBinding
            {
                BindingId = bid,
                EntityGuid = EntityGuid.Parse(eguid),
                ControllerId = cid,
                OverrideMapId = ovId,
                SkeletonSignature = b.TryGetProperty("skeletonSignature", out JsonElement sk) ? (sk.GetString() ?? string.Empty) : string.Empty,
                Graph = graph,
                DefaultBoolOverrides = bools,
                DefaultIntOverrides = ints,
                DefaultFloatOverrides = floats,
            };
        }
        throw new KeyNotFoundException($"Binding '{bindingOrEntityId}' not found in package '{packageDirectory}'.");
    }

    private static string ResolvePackageArtifactPath(string packageDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"Invalid package artifact relative path '{relativePath}'.");
        string rootFull = Path.GetFullPath(packageDirectory);
        string rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        string targetFull = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!targetFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Package artifact path '{relativePath}' escapes package directory.");
        return targetFull;
    }

    private static AnimationGraph LoadCompiledFileVerified(string filePath, string expectedControllerId, string expectedOverrideId)
    {
        string json = File.ReadAllText(filePath, Encoding.UTF8);
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            JsonElement root = doc.RootElement;
            string actualCid = root.TryGetProperty("controllerId", out JsonElement cidEl) ? (cidEl.GetString() ?? string.Empty) : string.Empty;
            string actualOv = root.TryGetProperty("overrideId", out JsonElement ovEl) ? (ovEl.GetString() ?? string.Empty) : string.Empty;
            if (!string.Equals(actualCid, expectedControllerId, StringComparison.Ordinal) ||
                !string.Equals(actualOv, expectedOverrideId, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Compiled animation artifact '{filePath}' identity mismatch: expected ('{expectedControllerId}', '{expectedOverrideId}'), actual ('{actualCid}', '{actualOv}').");
            }
        }
        return LoadCompiledJson(json);
    }

    private static AnimationConditionOp ParseOp(string op) => op switch
    {
        "isTrue" => AnimationConditionOp.IsTrue,
        "isFalse" => AnimationConditionOp.IsFalse,
        "equals" => AnimationConditionOp.Equals,
        "notEquals" => AnimationConditionOp.NotEquals,
        "greater" => AnimationConditionOp.Greater,
        "less" => AnimationConditionOp.Less,
        "greaterOrEqual" => AnimationConditionOp.GreaterOrEqual,
        "lessOrEqual" => AnimationConditionOp.LessOrEqual,
        "triggered" => AnimationConditionOp.Triggered,
        _ => throw new InvalidOperationException($"Unsupported animation condition op '{op}'."),
    };
}
