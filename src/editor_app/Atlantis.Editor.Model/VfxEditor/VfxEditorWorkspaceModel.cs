using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.Model.VfxEditor;

public enum VfxPreviewMode
{
    DraftA = 0,
    SideBySideAB = 1,
    ProposalB = 2,
}

public sealed record VfxBudgetSummary(
    int PeakLiveParticles,
    double EstimatedPeakOverdraw,
    int GpuComputeEmitterCount,
    int CustomMeshEmitterCount,
    bool DesktopBudgetPass,
    bool MobileBudgetPass);

// Headless Avalonia-free VFX co-editing workspace model (Spec 0278 R5 / ADR 0315 D5).
// Mirrors Atlantis_VFX_Coediting_Demo.html and Plan Section 5 over real VfxAuthoringSession + VfxCpuSimulator.
public sealed class VfxEditorWorkspaceModel : IDisposable
{
    public const int MaxTimelineTick = 72;

    private readonly VfxAuthoringSession _session = new();
    private VfxAuthoringServer? _loopbackServer;
    private int _humanEditSeq;
    private int _trialSeq;

    public VfxAuthoringSession Session => _session;
    public VfxAuthoringServer? LoopbackServer => _loopbackServer;

    public VfxPreviewMode PreviewMode { get; set; } = VfxPreviewMode.SideBySideAB;
    public int CurrentTick { get; private set; } = 10;
    public float OrbitYaw { get; set; }
    public float OrbitPitch { get; set; } = 0.256f;
    public float PlaybackSpeed { get; set; } = 0.5f;
    public bool IsPlaying { get; set; }
    public string SelectedEmitterId { get; private set; } = "smoke";
    public string StatusMessage { get; private set; } = "Loaded Impact_Metal with staged AI mobile budget proposal.";
    public bool StatusIsWarning { get; private set; }

    public event Action? StateChanged;

    public VfxEditorWorkspaceModel()
    {
        LoadTemplate("impact_metal", stageDefaultMobileProposal: true);
    }

    public VfxEffectDocument ActiveDocument
    {
        get
        {
            _session.TryGetDocument(null, out VfxEffectDocument doc, out _, out _, out _);
            return doc;
        }
    }

    public int CurrentRevision
    {
        get
        {
            _session.TryGetDocument(null, out _, out int rev, out _, out _);
            return rev;
        }
    }

    public VfxProposalRecord? StagedProposal
    {
        get
        {
            _session.TryGetDocument(null, out _, out _, out _, out VfxProposalRecord? staged);
            return staged;
        }
    }

    public IReadOnlyList<VfxHistoryTransaction> History => _session.GetHistory();

    public void StartLoopbackServer(string projectRoot, string discoveryPath)
    {
        _loopbackServer?.Dispose();
        _loopbackServer = new VfxAuthoringServer(_session, projectRoot, discoveryPath);
        _loopbackServer.SessionMutated += () =>
        {
            SyncSelection();
            StateChanged?.Invoke();
        };
    }

    public void LoadTemplate(string templateName, bool stageDefaultMobileProposal = false)
    {
        VfxEffectDocument doc = _session.CreateFromTemplate(templateName);
        SelectedEmitterId = doc.FindEmitter("smoke") is not null ? "smoke" : doc.Emitters[0].Id;
        CurrentTick = 10;
        OrbitYaw = 0.0f;
        OrbitPitch = 0.256f;
        IsPlaying = false;
        PreviewMode = VfxPreviewMode.DraftA;

        if (stageDefaultMobileProposal && doc.FindEmitter("smoke") is not null)
        {
            VfxOperationResult prop = _session.GenerateMobileBudgetProposal(doc.Id, $"impact-{++_trialSeq:000}");
            if (prop.Ok)
            {
                PreviewMode = VfxPreviewMode.SideBySideAB;
                SetStatus("Loaded template with validated AI mobile proposal ready for A/B review.", warning: false);
            }
        }
        else
        {
            SetStatus($"Created VFX draft '{doc.Id}' from template '{templateName}'.", warning: false);
        }
        StateChanged?.Invoke();
    }

    public void SelectEmitter(string emitterId)
    {
        if (ActiveDocument.FindEmitter(emitterId) is null) return;
        SelectedEmitterId = emitterId;
        StateChanged?.Invoke();
    }

    public void SetPreviewMode(VfxPreviewMode mode)
    {
        if (mode != VfxPreviewMode.DraftA && StagedProposal is null) mode = VfxPreviewMode.DraftA;
        PreviewMode = mode;
        StateChanged?.Invoke();
    }

    public void SeekTick(int tick)
    {
        CurrentTick = Math.Clamp(tick, 0, MaxTimelineTick);
        StateChanged?.Invoke();
    }

    public void ResetCamera()
    {
        OrbitYaw = 0.0f;
        OrbitPitch = 0.256f;
        StateChanged?.Invoke();
    }

    public VfxOperationResult CommitHumanFieldEdit(string emitterId, string field, double value)
    {
        int rev = CurrentRevision;
        string reqId = $"human-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitDirectEdit(
            null, rev, reqId, [new VfxEditOp("set", emitterId, field, value)],
            VfxActorKind.Human, summary: $"Human edit {emitterId}.{field} = {value:0.###}");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Updated {emitterId}.{field} -> {value:0.###} (rev {res.CurrentRevision}). Stale proposal cleared.", warning: false);
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult CommitSizeCurve(string emitterId, float[] lut16)
    {
        int rev = CurrentRevision;
        string reqId = $"curve-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitSizeCurveEdit(
            null, rev, reqId, emitterId, lut16, VfxActorKind.Human,
            summary: $"Edited {emitterId} Size-Over-Life curve");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Committed {emitterId} Size-Over-Life curve (rev {res.CurrentRevision}, undoable).", warning: false);
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult CommitColorGradient(string emitterId, float[] lut64)
    {
        int rev = CurrentRevision;
        string reqId = $"grad-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitColorGradientEdit(
            null, rev, reqId, emitterId, lut64, VfxActorKind.Human,
            summary: $"Edited {emitterId} Color-Over-Life gradient");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Committed {emitterId} Color-Over-Life gradient (rev {res.CurrentRevision}, undoable).", warning: false);
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult ToggleEmitterLock(string emitterId)
    {
        VfxEmitterModel? em = ActiveDocument.FindEmitter(emitterId);
        if (em is null) return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", CurrentRevision);
        VfxOperationResult res = _session.SetEmitterAiLock(null, emitterId, !em.AiLocked);
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult GenerateMobileProposal()
    {
        VfxOperationResult res = _session.GenerateMobileBudgetProposal(null, $"impact-{++_trialSeq:000}");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.SideBySideAB;
            SetStatus("Validated AI mobile budget proposal on isolated copy; scrub timeline to compare A vs B.", warning: false);
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    // Validates and stages an arbitrary proposal JSON string (mirrors Demo HTML's JSON trial modal!).
    public VfxOperationResult TryStageProposalJson(string json)
    {
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(json);
            JsonElement root = parsed.RootElement;
            string? docId = root.TryGetProperty("documentId", out JsonElement dEl) ? dEl.GetString() : null;
            int expectedRev = root.TryGetProperty("expectedRevision", out JsonElement rEl) ? rEl.GetInt32() : -1;
            string reqId = root.TryGetProperty("requestId", out JsonElement qEl) ? qEl.GetString() ?? "" : "";
            if (!root.TryGetProperty("ops", out JsonElement opsEl) || opsEl.ValueKind != JsonValueKind.Array)
            {
                SetStatus("InvalidOps: JSON must contain an 'ops' array.", warning: true);
                StateChanged?.Invoke();
                return new(false, "InvalidOps", "JSON must contain an 'ops' array.", CurrentRevision);
            }

            var ops = new List<VfxEditOp>();
            foreach (JsonElement item in opsEl.EnumerateArray())
            {
                string op = item.TryGetProperty("op", out JsonElement oEl) ? oEl.GetString() ?? "" : "";
                string em = item.TryGetProperty("emitterId", out JsonElement eEl) ? eEl.GetString() ?? "" : "";
                string fld = item.TryGetProperty("field", out JsonElement fEl) ? fEl.GetString() ?? "" : "";
                double val = item.TryGetProperty("value", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Number
                    ? vEl.GetDouble()
                    : double.NaN;
                ops.Add(new VfxEditOp(op, em, fld, val));
            }

            var scope = new VfxScope(
                AllowedEmitters: ActiveDocument.Emitters.Where(e => !e.AiLocked).Select(e => e.Id).ToHashSet(StringComparer.Ordinal),
                RequireSmokeBudgetReduction: ops.Any(o => o.EmitterId == "smoke"));
            VfxOperationResult res = _session.Propose(docId, expectedRev, reqId, ops, VfxActorKind.Agent, scope, "JSON trial proposal");
            if (res.Ok)
            {
                PreviewMode = VfxPreviewMode.SideBySideAB;
                SetStatus("JSON proposal passed scope & budget validation; staged for A/B review.", warning: false);
            }
            else
            {
                SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
            }
            StateChanged?.Invoke();
            return res;
        }
        catch (Exception ex)
        {
            SetStatus($"JsonParseError: {ex.Message}", warning: true);
            StateChanged?.Invoke();
            return new(false, "JsonParseError", ex.Message, CurrentRevision);
        }
    }

    public string BuildDefaultProposalJson()
    {
        VfxProposalRecord? staged = StagedProposal;
        var payload = new
        {
            documentId = ActiveDocument.Id,
            expectedRevision = CurrentRevision,
            requestId = $"impact-{++_trialSeq:000}",
            ops = staged?.Ops.Select(o => new { op = o.Op, emitterId = o.EmitterId, field = o.Field, value = o.Value }).ToArray()
                  ??
                  [
                      new { op = "set", emitterId = "smoke", field = "count", value = 12.0 },
                      new { op = "set", emitterId = "smoke", field = "lifeTicks", value = 36.0 },
                  ],
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    public VfxOperationResult AcceptStagedProposal()
    {
        VfxProposalRecord? staged = StagedProposal;
        if (staged is null) return GenerateMobileProposal();
        VfxOperationResult res = _session.Review(null, staged.ProposalId, accept: true, VfxActorKind.Human);
        PreviewMode = VfxPreviewMode.DraftA;
        SetStatus(res.Ok ? $"Accepted AI proposal as rev {res.CurrentRevision} (undoable)." : $"{res.ErrorCode}: {res.Message}", warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult RejectStagedProposal()
    {
        VfxProposalRecord? staged = StagedProposal;
        if (staged is null) return new(false, "NoPendingProposal", "No pending proposal.", CurrentRevision);
        VfxOperationResult res = _session.Review(null, staged.ProposalId, accept: false, VfxActorKind.Human);
        PreviewMode = VfxPreviewMode.DraftA;
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult Undo()
    {
        VfxOperationResult res = _session.UndoLast();
        PreviewMode = VfxPreviewMode.DraftA;
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult Redo()
    {
        VfxOperationResult res = _session.Redo();
        PreviewMode = VfxPreviewMode.DraftA;
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult SelectiveUndoLastAiTransaction(VfxSelectiveUndoPolicy policy = VfxSelectiveUndoPolicy.PreserveHumanOverlap)
    {
        VfxHistoryTransaction? lastAi = History.LastOrDefault(t => t.Actor == VfxActorKind.Agent && !t.Undone);
        if (lastAi is null)
        {
            SetStatus("No active AI transaction in history to selectively undo.", warning: true);
            StateChanged?.Invoke();
            return new(false, "TransactionNotFound", "No active AI transaction to selectively undo.", CurrentRevision);
        }
        VfxOperationResult res = _session.SelectiveUndo(null, lastAi.TransactionId, policy);
        PreviewMode = VfxPreviewMode.DraftA;
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public VfxCompileResult CompileActiveToAvfx()
    {
        VfxCompileResult res = VfxBinaryCompiler.Compile(ActiveDocument, _session.Policy.MobileSmokeTickBudget);
        SetStatus(res.IsOk
            ? $"Compiled '{ActiveDocument.Id}' -> {res.AvfxBytes?.Length ?? 0} B .avfx (sha {res.SemanticHash?[..10]})."
            : $"Compile failed with {res.Diagnostics.Count} diagnostic(s).", warning: !res.IsOk);
        StateChanged?.Invoke();
        return res;
    }

    public (bool Ok, string? AvfxPath, string Message) PrepareVulkanPreviewAvfx(string? outputDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(outputDir)
            ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atlantis_vfx_preview")
            : outputDir;
        (bool ok, string? path, string msg) = VfxRuntimePreviewLauncher.WritePreviewAvfx(ActiveDocument, dir);
        SetStatus(msg, warning: !ok);
        StateChanged?.Invoke();
        return (ok, path, msg);
    }

    public VfxVulkanPreviewLaunchResult LaunchLiveVulkanPreview(string? runtimeExecutable = null, string? outputDir = null)
    {
        VfxVulkanPreviewLaunchResult res = VfxRuntimePreviewLauncher.LaunchPreview(
            ActiveDocument,
            runtimeExecutable: runtimeExecutable,
            tempDir: outputDir);
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public (bool Ok, string? AvfxPath, string Message) ExportHotReloadAvfx(string? outputDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(outputDir)
            ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atlantis_vfx_preview")
            : outputDir;
        (bool ok, string? path, string msg) = VfxRuntimePreviewLauncher.WriteHotReloadAvfx(ActiveDocument, dir);
        SetStatus(msg, warning: !ok);
        StateChanged?.Invoke();
        return (ok, path, msg);
    }

    public VfxBudgetSummary ComputeCurrentBudgetSummary()
    {
        VfxEffectDocument doc = ActiveDocument;
        VfxSimulationSummary sim = VfxCpuSimulator.Simulate(doc, MaxTimelineTick);
        (double overdraw, int gpuCount, int customMeshCount, bool desktopPass, bool mobilePass) =
            VfxBatchVerifier.EvaluateBudget(doc, sim);
        return new VfxBudgetSummary(
            sim.PeakLiveParticles, overdraw, gpuCount, customMeshCount, desktopPass, mobilePass);
    }

    public (VfxTickSnapshot Draft, VfxTickSnapshot? Candidate) EvaluateCurrentTick()
    {
        VfxTickSnapshot draft = VfxCpuSimulator.EvaluateAtTick(ActiveDocument, (uint)CurrentTick);
        VfxTickSnapshot? cand = StagedProposal is not null
            ? VfxCpuSimulator.EvaluateAtTick(StagedProposal.CandidateDocument, (uint)CurrentTick)
            : null;
        return (draft, cand);
    }

    public (VfxSimulationSummary Draft, VfxSimulationSummary? Candidate) SimulateSummaries()
    {
        VfxSimulationSummary draft = VfxCpuSimulator.Simulate(ActiveDocument, MaxTimelineTick);
        VfxSimulationSummary? cand = StagedProposal is not null
            ? VfxCpuSimulator.Simulate(StagedProposal.CandidateDocument, MaxTimelineTick)
            : null;
        return (draft, cand);
    }

    private void SyncSelection()
    {
        if (ActiveDocument.FindEmitter(SelectedEmitterId) is null && ActiveDocument.Emitters.Count > 0)
        {
            SelectedEmitterId = ActiveDocument.Emitters[0].Id;
        }
    }

    private void SetStatus(string message, bool warning)
    {
        StatusMessage = message;
        StatusIsWarning = warning;
    }

    public void Dispose()
    {
        _loopbackServer?.Dispose();
        _loopbackServer = null;
    }
}
