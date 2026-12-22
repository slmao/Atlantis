using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public enum AnimationClipBindingStatus : byte
{
    Unbound = 0,
    Bound = 1,
    Missing = 2,
    Ambiguous = 3,
}

public sealed record AnimationBindingDiagnostic(
    EntityGuid Entity,
    int StateIndex,
    string StateName,
    string ClipName,
    AnimationClipBindingStatus Status,
    int MatchCount,
    IReadOnlyList<float>? CandidateDurations = null);

public enum AnimationStepDiagnosticKind : byte
{
    None = 0,
    DuplicateStepInTick = 1,
    MultipleAutoStepSchedulers = 2,
}

public sealed record AnimationStepDiagnostic(
    AnimationStepDiagnosticKind Kind,
    ulong Tick,
    int DuplicateCount,
    float SuppressedDeltaSeconds,
    string Message);

public enum AnimationTransitionRejectReason : byte
{
    None = 0,
    SelfTransitionDisabled = 1,
    ExitTimeNotReached = 2,
    ConditionFailed = 3,
    PreemptedByHigherPriority = 4,
}

public readonly record struct AnimationConditionEval(
    int ParamIndex,
    AnimationParamKind Kind,
    AnimationConditionOp Op,
    float ActualFloat,
    int ActualInt,
    float ThresholdFloat,
    int ThresholdInt,
    bool Passed);

public sealed record AnimationCandidateEval(
    int TransitionIndex,
    bool IsAnyState,
    int FromStateIndex,
    int ToStateIndex,
    int Priority,
    int DefinitionOrder,
    bool HasExitTime,
    float ExitTimeNormalized,
    float ActualTotalNormalized,
    AnimationTransitionRejectReason RejectReason,
    IReadOnlyList<AnimationConditionEval> Conditions);

public sealed record AnimatorTickTraceEntry(
    ulong Tick,
    EntityGuid Entity,
    bool Active,
    AnimationClipBindingStatus BindingStatus,
    int FromStateIndex,
    int ToStateIndex,
    bool Transitioned,
    int WinningTransitionIndex,
    float StateTimeSeconds,
    float NormalizedTime,
    int CompletedLoops,
    float ClipDurationSeconds,
    float BlendDurationSeconds,
    IReadOnlyList<AnimationEvent> EmittedEvents,
    IReadOnlyList<AnimationCandidateEval> Candidates,
    bool OverlayActive = false,
    float OverlayWeight = 0.0f,
    string? OverlayClipName = null,
    AnimationSlotCompletionReason LastOverlayReason = AnimationSlotCompletionReason.None);

// Spec 0285 A6 R1 / ADR 0322: on-demand human+AI playtest condition explanations & versioned diagnostic export.
public sealed record AnimationConditionExplanation(
    string ParamName,
    string Op,
    string Expected,
    string Actual,
    bool Passed);

public sealed record AnimationEdgeExplanation(
    int TransitionIndex,
    bool IsAnyState,
    string FromStateName,
    string ToStateName,
    int Priority,
    bool HasExitTime,
    float ExitTimeNormalized,
    float ActualTotalNormalized,
    string RejectReason,
    IReadOnlyList<AnimationConditionExplanation> Conditions);

public sealed record AnimationPlaytestSocketSnapshot(
    string SocketName,
    float PosX,
    float PosY,
    float PosZ);

public sealed record AnimationPlaytestTickRecord(
    ulong Tick,
    string EntityGuid,
    bool Active,
    string FromStateName,
    string ToStateName,
    bool Transitioned,
    int WinningTransitionIndex,
    float StateTimeSeconds,
    float NormalizedTime,
    int CompletedLoops,
    float ClipDurationSeconds,
    float BlendDurationSeconds,
    bool OverlayActive,
    float OverlayWeight,
    string? OverlayClipName,
    string LastOverlayReason,
    int EmittedEventCount,
    IReadOnlyList<AnimationEdgeExplanation> EvaluatedEdges);

public sealed record AnimationPlaytestDiagnosticReport(
    string Schema,
    string EngineAbiVersion,
    string ControllerId,
    int Capacity,
    int RecordedTicks,
    IReadOnlyList<AnimationPlaytestTickRecord> Ticks,
    IReadOnlyList<AnimationPlaytestSocketSnapshot> Sockets)
{
    public const string SchemaId = "atlantis.anim_playtest_diag/1";

    public string ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", Schema);
            w.WriteString("engineAbiVersion", EngineAbiVersion);
            w.WriteString("controllerId", ControllerId);
            w.WriteNumber("capacity", Capacity);
            w.WriteNumber("recordedTicks", RecordedTicks);
            w.WritePropertyName("sockets");
            w.WriteStartArray();
            for (int i = 0; i < Sockets.Count; ++i)
            {
                AnimationPlaytestSocketSnapshot s = Sockets[i];
                w.WriteStartObject();
                w.WriteString("socketName", s.SocketName);
                w.WritePropertyName("worldPosition");
                w.WriteStartArray();
                w.WriteNumberValue(s.PosX);
                w.WriteNumberValue(s.PosY);
                w.WriteNumberValue(s.PosZ);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WritePropertyName("ticks");
            w.WriteStartArray();
            for (int i = 0; i < Ticks.Count; ++i)
            {
                AnimationPlaytestTickRecord t = Ticks[i];
                w.WriteStartObject();
                w.WriteNumber("tick", t.Tick);
                w.WriteString("entityGuid", t.EntityGuid);
                w.WriteBoolean("active", t.Active);
                w.WriteString("fromStateName", t.FromStateName);
                w.WriteString("toStateName", t.ToStateName);
                w.WriteBoolean("transitioned", t.Transitioned);
                w.WriteNumber("winningTransitionIndex", t.WinningTransitionIndex);
                w.WriteNumber("stateTimeSeconds", t.StateTimeSeconds);
                w.WriteNumber("normalizedTime", t.NormalizedTime);
                w.WriteNumber("completedLoops", t.CompletedLoops);
                w.WriteNumber("clipDurationSeconds", t.ClipDurationSeconds);
                w.WriteNumber("blendDurationSeconds", t.BlendDurationSeconds);
                w.WriteBoolean("overlayActive", t.OverlayActive);
                w.WriteNumber("overlayWeight", t.OverlayWeight);
                if (!string.IsNullOrEmpty(t.OverlayClipName)) w.WriteString("overlayClipName", t.OverlayClipName);
                w.WriteString("lastOverlayReason", t.LastOverlayReason);
                w.WriteNumber("emittedEventCount", t.EmittedEventCount);
                w.WritePropertyName("evaluatedEdges");
                w.WriteStartArray();
                for (int e = 0; e < t.EvaluatedEdges.Count; ++e)
                {
                    AnimationEdgeExplanation edge = t.EvaluatedEdges[e];
                    w.WriteStartObject();
                    w.WriteNumber("transitionIndex", edge.TransitionIndex);
                    w.WriteBoolean("isAnyState", edge.IsAnyState);
                    w.WriteString("fromStateName", edge.FromStateName);
                    w.WriteString("toStateName", edge.ToStateName);
                    w.WriteNumber("priority", edge.Priority);
                    w.WriteBoolean("hasExitTime", edge.HasExitTime);
                    w.WriteNumber("exitTimeNormalized", edge.ExitTimeNormalized);
                    w.WriteNumber("actualTotalNormalized", edge.ActualTotalNormalized);
                    w.WriteString("rejectReason", edge.RejectReason);
                    w.WritePropertyName("conditions");
                    w.WriteStartArray();
                    for (int c = 0; c < edge.Conditions.Count; ++c)
                    {
                        AnimationConditionExplanation ce = edge.Conditions[c];
                        w.WriteStartObject();
                        w.WriteString("paramName", ce.ParamName);
                        w.WriteString("op", ce.Op);
                        w.WriteString("expected", ce.Expected);
                        w.WriteString("actual", ce.Actual);
                        w.WriteBoolean("passed", ce.Passed);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static AnimationPlaytestDiagnosticReport FromJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement r = doc.RootElement;
        string schema = r.TryGetProperty("schema", out JsonElement sc) ? sc.GetString() ?? SchemaId : SchemaId;
        if (!string.Equals(schema, SchemaId, StringComparison.Ordinal))
            throw new FormatException($"Unsupported playtest diagnostic schema '{schema}'.");
        string abi = r.TryGetProperty("engineAbiVersion", out JsonElement ab) ? ab.GetString() ?? string.Empty : string.Empty;
        string ctrl = r.TryGetProperty("controllerId", out JsonElement ci) ? ci.GetString() ?? string.Empty : string.Empty;
        int cap = r.TryGetProperty("capacity", out JsonElement cp) ? cp.GetInt32() : AnimatorTraceRecorder.DefaultCapacity;

        var sockets = new List<AnimationPlaytestSocketSnapshot>();
        if (r.TryGetProperty("sockets", out JsonElement sArr) && sArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement sEl in sArr.EnumerateArray())
            {
                string name = sEl.GetProperty("socketName").GetString() ?? string.Empty;
                JsonElement wp = sEl.GetProperty("worldPosition");
                sockets.Add(new AnimationPlaytestSocketSnapshot(name, wp[0].GetSingle(), wp[1].GetSingle(), wp[2].GetSingle()));
            }
        }

        var ticks = new List<AnimationPlaytestTickRecord>();
        if (r.TryGetProperty("ticks", out JsonElement tArr) && tArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement tEl in tArr.EnumerateArray())
            {
                var edges = new List<AnimationEdgeExplanation>();
                if (tEl.TryGetProperty("evaluatedEdges", out JsonElement eArr) && eArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement eEl in eArr.EnumerateArray())
                    {
                        var conds = new List<AnimationConditionExplanation>();
                        if (eEl.TryGetProperty("conditions", out JsonElement cArr) && cArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement cEl in cArr.EnumerateArray())
                            {
                                conds.Add(new AnimationConditionExplanation(
                                    cEl.GetProperty("paramName").GetString() ?? string.Empty,
                                    cEl.GetProperty("op").GetString() ?? string.Empty,
                                    cEl.GetProperty("expected").GetString() ?? string.Empty,
                                    cEl.GetProperty("actual").GetString() ?? string.Empty,
                                    cEl.GetProperty("passed").GetBoolean()));
                            }
                        }
                        edges.Add(new AnimationEdgeExplanation(
                            eEl.GetProperty("transitionIndex").GetInt32(),
                            eEl.GetProperty("isAnyState").GetBoolean(),
                            eEl.GetProperty("fromStateName").GetString() ?? string.Empty,
                            eEl.GetProperty("toStateName").GetString() ?? string.Empty,
                            eEl.GetProperty("priority").GetInt32(),
                            eEl.GetProperty("hasExitTime").GetBoolean(),
                            eEl.GetProperty("exitTimeNormalized").GetSingle(),
                            eEl.GetProperty("actualTotalNormalized").GetSingle(),
                            eEl.GetProperty("rejectReason").GetString() ?? string.Empty,
                            conds));
                    }
                }
                ticks.Add(new AnimationPlaytestTickRecord(
                    tEl.GetProperty("tick").GetUInt64(),
                    tEl.GetProperty("entityGuid").GetString() ?? string.Empty,
                    tEl.GetProperty("active").GetBoolean(),
                    tEl.GetProperty("fromStateName").GetString() ?? string.Empty,
                    tEl.GetProperty("toStateName").GetString() ?? string.Empty,
                    tEl.GetProperty("transitioned").GetBoolean(),
                    tEl.GetProperty("winningTransitionIndex").GetInt32(),
                    tEl.GetProperty("stateTimeSeconds").GetSingle(),
                    tEl.GetProperty("normalizedTime").GetSingle(),
                    tEl.GetProperty("completedLoops").GetInt32(),
                    tEl.GetProperty("clipDurationSeconds").GetSingle(),
                    tEl.GetProperty("blendDurationSeconds").GetSingle(),
                    tEl.TryGetProperty("overlayActive", out JsonElement oa) && oa.GetBoolean(),
                    tEl.TryGetProperty("overlayWeight", out JsonElement ow) ? ow.GetSingle() : 0.0f,
                    tEl.TryGetProperty("overlayClipName", out JsonElement oc) ? oc.GetString() : null,
                    tEl.TryGetProperty("lastOverlayReason", out JsonElement lr) ? lr.GetString() ?? "None" : "None",
                    tEl.GetProperty("emittedEventCount").GetInt32(),
                    edges));
            }
        }
        return new AnimationPlaytestDiagnosticReport(schema, abi, ctrl, cap, ticks.Count, ticks, sockets);
    }
}

// Opt-in bounded ring buffer for per-tick animator decisions and events (Spec 0271 R6 / Spec 0285 R1, 0 B/tick when not attached).
public sealed class AnimatorTraceRecorder
{
    public const int DefaultCapacity = 300;

    private readonly AnimatorTickTraceEntry[] _ring;
    private int _head;
    private int _count;

    public AnimatorTraceRecorder(int capacity = DefaultCapacity, EntityGuid? entityFilter = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _ring = new AnimatorTickTraceEntry[capacity];
        EntityFilter = entityFilter;
    }

    public int Capacity => _ring.Length;
    public int Count => _count;
    public EntityGuid? EntityFilter { get; set; }

    public bool Accepts(EntityGuid entity) => !EntityFilter.HasValue || EntityFilter.Value == entity;

    public void Record(AnimatorTickTraceEntry entry)
    {
        if (!Accepts(entry.Entity)) return;
        int slot = (_head + _count) % _ring.Length;
        _ring[slot] = entry;
        if (_count < _ring.Length)
            _count++;
        else
            _head = (_head + 1) % _ring.Length;
    }

    public AnimatorTickTraceEntry this[int chronologicalIndex]
    {
        get
        {
            if ((uint)chronologicalIndex >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(chronologicalIndex));
            return _ring[(_head + chronologicalIndex) % _ring.Length];
        }
    }

    public AnimatorTickTraceEntry[] Snapshot()
    {
        var result = new AnimatorTickTraceEntry[_count];
        for (int i = 0; i < _count; ++i) result[i] = _ring[(_head + i) % _ring.Length];
        return result;
    }

    public void Clear()
    {
        Array.Clear(_ring, 0, _ring.Length);
        _head = 0;
        _count = 0;
    }

    public IReadOnlyList<AnimationEdgeExplanation> ExplainTransitionAtTick(
        AnimationGraph graph, ulong tick, int fromStateIndex = -2, int toStateIndex = -2)
    {
        if (graph is null) throw new ArgumentNullException(nameof(graph));
        var list = new List<AnimationEdgeExplanation>();
        for (int i = 0; i < _count; ++i)
        {
            AnimatorTickTraceEntry entry = this[i];
            if (entry.Tick != tick) continue;
            for (int c = 0; c < entry.Candidates.Count; ++c)
            {
                AnimationCandidateEval cand = entry.Candidates[c];
                if (fromStateIndex != -2 && cand.FromStateIndex != fromStateIndex) continue;
                if (toStateIndex != -2 && cand.ToStateIndex != toStateIndex) continue;
                list.Add(BuildEdgeExplanation(graph, cand));
            }
        }
        return list;
    }

    public AnimationPlaytestDiagnosticReport ExportDiagnosticReport(
        AnimationGraph graph,
        string controllerId = "",
        string engineAbiVersion = "1.16",
        IReadOnlyDictionary<string, AnimationSocketPose>? socketPoses = null)
    {
        if (graph is null) throw new ArgumentNullException(nameof(graph));
        var ticks = new AnimationPlaytestTickRecord[_count];
        for (int i = 0; i < _count; ++i)
        {
            AnimatorTickTraceEntry e = this[i];
            var edges = new AnimationEdgeExplanation[e.Candidates.Count];
            for (int c = 0; c < e.Candidates.Count; ++c)
                edges[c] = BuildEdgeExplanation(graph, e.Candidates[c]);
            ticks[i] = new AnimationPlaytestTickRecord(
                e.Tick,
                e.Entity.ToString(),
                e.Active,
                StateName(graph, e.FromStateIndex),
                StateName(graph, e.ToStateIndex),
                e.Transitioned,
                e.WinningTransitionIndex,
                e.StateTimeSeconds,
                e.NormalizedTime,
                e.CompletedLoops,
                e.ClipDurationSeconds,
                e.BlendDurationSeconds,
                e.OverlayActive,
                e.OverlayWeight,
                e.OverlayClipName,
                e.LastOverlayReason.ToString(),
                e.EmittedEvents.Count,
                edges);
        }

        var sockets = new List<AnimationPlaytestSocketSnapshot>();
        if (socketPoses is not null)
        {
            foreach (var kv in socketPoses)
            {
                if (!kv.Value.Valid) continue;
                var p = kv.Value.Transform.Position;
                sockets.Add(new AnimationPlaytestSocketSnapshot(kv.Key, p.X, p.Y, p.Z));
            }
        }

        return new AnimationPlaytestDiagnosticReport(
            AnimationPlaytestDiagnosticReport.SchemaId,
            engineAbiVersion ?? "1.16",
            controllerId ?? string.Empty,
            Capacity,
            ticks.Length,
            ticks,
            sockets);
    }

    // Correlates concise tick+entity animation summary into IPlaytestTrace without per-frame bone string spam (Spec 0285 R1).
    public void EmitPlaytestTraceSummary(IPlaytestTrace trace, AnimationGraph graph, string controllerId = "")
    {
        if (trace is null || !trace.IsEnabled || graph is null) return;
        int transitions = 0;
        int events = 0;
        for (int i = 0; i < _count; ++i)
        {
            AnimatorTickTraceEntry e = this[i];
            events += e.EmittedEvents.Count;
            if (e.Transitioned)
            {
                transitions++;
                trace.RecordEvent(
                    "anim.transition",
                    string.Create(CultureInfo.InvariantCulture,
                        $"tick={e.Tick} entity={e.Entity} {StateName(graph, e.FromStateIndex)}->{StateName(graph, e.ToStateIndex)} blend={e.BlendDurationSeconds:F3}s"));
            }
        }
        trace.RecordMetric("anim.playtest.ticks", _count, controllerId);
        trace.RecordMetric("anim.playtest.transitions", transitions, controllerId);
        trace.RecordMetric("anim.playtest.events", events, controllerId);
    }

    private static AnimationEdgeExplanation BuildEdgeExplanation(AnimationGraph graph, AnimationCandidateEval cand)
    {
        var conds = new AnimationConditionExplanation[cand.Conditions.Count];
        for (int i = 0; i < cand.Conditions.Count; ++i)
        {
            AnimationConditionEval ce = cand.Conditions[i];
            string pName = (uint)ce.ParamIndex < (uint)graph.ParamNames.Length ? graph.ParamNames[ce.ParamIndex] : $"param#{ce.ParamIndex}";
            string expected = ce.Kind switch
            {
                AnimationParamKind.Bool => ce.Op == AnimationConditionOp.IsTrue ? "true" : "false",
                AnimationParamKind.Trigger => "triggered",
                AnimationParamKind.Int => ce.ThresholdInt.ToString(CultureInfo.InvariantCulture),
                AnimationParamKind.Float => ce.ThresholdFloat.ToString("G", CultureInfo.InvariantCulture),
                _ => string.Empty,
            };
            string actual = ce.Kind switch
            {
                AnimationParamKind.Bool or AnimationParamKind.Trigger => ce.ActualInt != 0 ? "true" : "false",
                AnimationParamKind.Int => ce.ActualInt.ToString(CultureInfo.InvariantCulture),
                AnimationParamKind.Float => ce.ActualFloat.ToString("G", CultureInfo.InvariantCulture),
                _ => string.Empty,
            };
            conds[i] = new AnimationConditionExplanation(pName, ce.Op.ToString(), expected, actual, ce.Passed);
        }
        return new AnimationEdgeExplanation(
            cand.TransitionIndex,
            cand.IsAnyState,
            cand.IsAnyState ? "*" : StateName(graph, cand.FromStateIndex),
            StateName(graph, cand.ToStateIndex),
            cand.Priority,
            cand.HasExitTime,
            cand.ExitTimeNormalized,
            cand.ActualTotalNormalized,
            cand.RejectReason.ToString(),
            conds);
    }

    private static string StateName(AnimationGraph graph, int index) =>
        (uint)index < (uint)graph.StateArray.Length ? graph.StateArray[index].Name : (index == AnimationGraph.AnyStateIndex ? "*" : "None");
}
