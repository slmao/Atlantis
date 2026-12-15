// Spec 0064 Phase 1 (Plan 0064 P4, P5): what the editor reads from the World
// and asks of the Runtime, over the Atlantis C# SDK only (ADR-0125 D1/D2):
// the entity list, the scene camera, SetViewportCamera, Raycast, the
// frame-time and latency measurements of the Phase 1 investigation, and Plan
// 0066 M1's measurement drag (WorldMatrix.column3 writes, timed), and Plan
// 0066 M5's pick overlay (SetViewportOverlay: an outline and a Gizmo) and M6's
// overlay measurement (OverlayMeasurement.cs). Plan 0068 M2: the authoring
// document -- opened through the session's AuthoringSession, its events
// drained every ~50 ms into the Hierarchy's tree, the local-Transform cache
// and the apply controller; the Hierarchy's edits as one transaction each,
// then an apply (ADR-0135 D2, D3); the selection's overlay. One
// worker thread owns the RemoteSession (the SDK is not thread-safe), so the
// UI thread never waits on the Runtime's frame. UI-free.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Assets;
using Atlantis.Gameplay.Remote;
using W = Atlantis.Gameplay.World;
using Command = Atlantis.Gameplay.Authoring.Command;
using CommandFailure = Atlantis.Gameplay.Authoring.CommandFailure;
using Event = Atlantis.Gameplay.Authoring.Event;
using EventFilter = Atlantis.Gameplay.Authoring.EventFilter;
using SetProperty = Atlantis.Gameplay.Authoring.SetProperty;
using AddComponent = Atlantis.Gameplay.Authoring.AddComponent;
using RemoveComponent = Atlantis.Gameplay.Authoring.RemoveComponent;
using PropertyChanged = Atlantis.Gameplay.Authoring.PropertyChanged;
using ComponentAdded = Atlantis.Gameplay.Authoring.ComponentAdded;
using ComponentRemoved = Atlantis.Gameplay.Authoring.ComponentRemoved;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;

internal enum TextureImportKind { Color, Normal, MetallicRoughness, Occlusion }

public sealed record EntityRow(EntityGuid Guid, string Label)
{
    public override string ToString() => Label;
}

/// <summary>The entities (sorted by GUID), the scene camera's pose, and the first Renderable's position.</summary>
public sealed record SceneSnapshot(IReadOnlyList<EntityRow> Entities, CameraPose? ScenePose, EntityGuid? FirstRenderable,
                                   Vector3? FirstRenderablePosition);

public static class SceneReader
{
    public static SceneSnapshot Read(GameplayWorld world)
    {
        IReadOnlyList<EntityGuid> entities = world.Entities();
        IReadOnlyList<Outcome<IReadOnlyList<TypeId>, AccessError>> components = world.Session.ListComponents(entities);
        var names = world.Schema.ToDictionary(type => type.Id, type => type.ShortName);
        var rows = new List<EntityRow>(entities.Count);
        EntityGuid? camera = null;
        EntityGuid? renderable = null;
        for (int i = 0; i < entities.Count; ++i)
        {
            var kinds = new List<string>();
            if (components[i].IsOk)
            {
                foreach (TypeId type in components[i].Value)
                {
                    string name = names.TryGetValue(type, out string? n) ? n : type.ToString();
                    if (name is "Transform" or "WorldMatrix") continue;
                    kinds.Add(name);
                    if (name == "Camera") camera ??= entities[i];
                    if (name == "Renderable") renderable ??= entities[i];
                }
            }
            string guid = entities[i].ToString();
            rows.Add(new EntityRow(entities[i], guid[..8] + "  " + (kinds.Count == 0 ? "(node)" : string.Join(", ", kinds))));
        }
        CameraPose? pose = null;
        if (camera is EntityGuid c)
        {
            W.Camera lens = world.Get<W.Camera>(c);
            pose = new CameraPose(Columns(world.Get<W.WorldMatrix>(c)), new CameraLens(lens.FovYRadians, lens.NearZ, lens.FarZ));
        }
        Vector3? position = null;
        if (renderable is EntityGuid r)
        {
            Vector4 column3 = world.Get<W.WorldMatrix>(r).Column3;
            position = new Vector3(column3.X, column3.Y, column3.Z);
        }
        return new SceneSnapshot(rows, pose, renderable, position);
    }

    private static float[] Columns(W.WorldMatrix m) => new[]
    {
        m.Column0.X, m.Column0.Y, m.Column0.Z, m.Column0.W, m.Column1.X, m.Column1.Y, m.Column1.Z, m.Column1.W,
        m.Column2.X, m.Column2.Y, m.Column2.Z, m.Column2.W, m.Column3.X, m.Column3.Y, m.Column3.Z, m.Column3.W,
    };

    public static ViewportCamera ToViewportCamera(CameraPose pose) =>
        new(pose.WorldMatrix, pose.Lens.FovYRadians, pose.Lens.NearZ, pose.Lens.FarZ);
}

/// <summary>
/// Per-frame times from back-to-back control.status calls (one is answered per Runtime frame), and the frame's
/// size in pixels (from one captured frame after the samples; 0 when not captured).
/// </summary>
public sealed record FrameTimes(int Frames, double MedianMs, double P95Ms, double MeanMs, double MaxMs, int MultiFrameGaps,
                                uint Width = 0, uint Height = 0)
{
    public string ToJson() => string.Format(CultureInfo.InvariantCulture,
        "{{\"frames\":{0},\"medianMs\":{1:F2},\"p95Ms\":{2:F2},\"meanMs\":{3:F2},\"maxMs\":{4:F2},\"multiFrameGaps\":{5},\"width\":{6},\"height\":{7}}}",
        Frames, MedianMs, P95Ms, MeanMs, MaxMs, MultiFrameGaps, Width, Height);

    public override string ToString() => string.Format(CultureInfo.InvariantCulture,
        "{0} frames at {5}x{6}: median {1:F2} ms, p95 {2:F2} ms, mean {3:F2} ms, max {4:F2} ms", Frames, MedianMs, P95Ms,
        MeanMs, MaxMs, Width, Height);
}

public static class FrameSampler
{
    /// <summary>
    /// Samples <paramref name="frames"/> frame intervals: the time between consecutive status answers whose frame
    /// number advanced, divided by how far it advanced.
    /// </summary>
    public static FrameTimes Measure(RemoteControl control, int frames, string? capturePath = null)
    {
        var samples = new List<double>(frames);
        int gaps = 0;
        ulong lastFrame = control.Status().Frame;
        long lastTicks = Stopwatch.GetTimestamp();
        // Align to a frame boundary first.
        while (control.Status().Frame == lastFrame) { }
        lastFrame = control.Status().Frame;
        lastTicks = Stopwatch.GetTimestamp();
        while (samples.Count < frames)
        {
            ulong frame = control.Status().Frame;
            long now = Stopwatch.GetTimestamp();
            if (frame == lastFrame) continue;
            ulong advanced = frame - lastFrame;
            double ms = Stopwatch.GetElapsedTime(lastTicks, now).TotalMilliseconds / advanced;
            if (advanced > 1) ++gaps;
            for (ulong i = 0; i < advanced && samples.Count < frames; ++i) samples.Add(ms);
            lastFrame = frame;
            lastTicks = now;
        }
        FrameTimes times = Summarize(samples, gaps);
        if (capturePath is null) return times;
        // The size the frames were drawn at: one more frame, captured.
        StepResult captured = control.Step(new StepRequest(1, capturePath));
        return captured.Report?.Image is CapturedImage image ? times with { Width = image.Width, Height = image.Height } : times;
    }

    public static FrameTimes Summarize(List<double> samples, int gaps)
    {
        var sorted = samples.OrderBy(x => x).ToList();
        double Percentile(double p) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];
        return new FrameTimes(sorted.Count, Percentile(0.5), Percentile(0.95), sorted.Average(), sorted[^1], gaps);
    }
}

/// <summary>A pick's answer, with when its input arrived and when the answer did.</summary>
public sealed record SavedSceneReceipt(string Name, AssetGuid Scene, string Source);

public sealed record PickResult(RaycastResult Result, PickRay Ray, double InputToAnswerMs)
{
    public ulong Request { get; init; }
    public bool Toggle { get; init; }
    public ulong SelectionGeneration { get; init; }
}

/// <summary>
/// A camera update's timing: input arrival to the Runtime's acknowledgement, and (when latency is measured) to the
/// end of the first frame drawn from it.
/// </summary>
public sealed record CameraAck(double InputToAckMs, double? InputToFrameMs, int Coalesced);
public sealed record ViewportNavigationState(long Intent, bool Supported, EditorCamera? EditorCamera,
    CameraPose? SceneCamera, bool ProjectionReady, string? Message);

/// <summary>One line per event, with milliseconds since the editor started, to editor.log.</summary>
public sealed class EditorLog : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _lock = new();
    private readonly long _start = Stopwatch.GetTimestamp();

    public EditorLog(string path)
    {
        Path = path;
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public string Path { get; }

    public void Write(string line)
    {
        string stamp = Stopwatch.GetElapsedTime(_start).TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);
        lock (_lock)
        {
            try
            {
                _writer.WriteLine(stamp + " " + line);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        lock (_lock) _writer.Dispose();
    }
}

/// <summary>
/// Owns the RemoteSession on its own thread. Camera updates are coalesced (only the newest is sent); ray-casts and
/// measurements are queued. Results are posted back through <c>post</c> (the UI thread's dispatcher).
/// </summary>
/// <summary>The selected node's world matrix and what its Gizmo can edit, as the worker last computed them.</summary>
/// <summary>Plan 0068 M5 (Spec 0068 R8): what the toolbar shows of the history.</summary>
public sealed record HistorySnapshot(bool CanUndo, bool CanRedo, string UndoLabel, string RedoLabel, string Notice);

public sealed record GroupGizmoSnapshot(long Lifetime, ulong Selection, GizmoMode Mode, bool Snap, GroupGizmo Placement);
public sealed record GizmoSnapshot(EntityGuid? Node, float[]? World, GizmoAvailability? Availability,
    GroupGizmoSnapshot? Group = null);

/// <summary>Previews: the Runtime World's WorldMatrix of each node, one transaction per batch (ADR-0135 D1). Public for
/// the tests project's live integration test, which drives real drags as EditMeasurement does.</summary>
public sealed class RuntimeWorldPreview : IWorldPreview
{
    private static readonly Field<W.WorldMatrix, Vector4>[] Columns =
    {
        W.Fields.WorldMatrix.Column0, W.Fields.WorldMatrix.Column1, W.Fields.WorldMatrix.Column2, W.Fields.WorldMatrix.Column3,
    };

    private readonly Func<RemoteSession?> _session;

    public RuntimeWorldPreview(Func<RemoteSession?> session) => _session = session;

    public void Write(IReadOnlyList<(EntityGuid Node, float[] World)> matrices)
    {
        RemoteSession? session = _session();
        if (session is null) return;
        var commands = new List<Atlantis.Gameplay.Command>(matrices.Count * 4);
        foreach (var (node, m) in matrices)
        {
            for (int k = 0; k < 4; ++k)
            {
                commands.Add(new Atlantis.Gameplay.SetProperty(new PropertyAddress(node, Columns[k].Component, Columns[k].Id),
                                                               new Vector4(m[k * 4], m[k * 4 + 1], m[k * 4 + 2], m[k * 4 + 3])));
            }
        }
        session.SubmitTransaction(commands);
    }
}

/// <summary>The Inspector as the worker last read it: the subject's fields, its components and the ones it could add.</summary>
public sealed record InspectorSnapshot(EntityGuid? Subject, IReadOnlyList<InspectorField> Fields,
                                       IReadOnlyList<(TypeId Id, string Name)> Components, IReadOnlyList<(TypeId Id, string Name)> Addable,
                                       string Name = "")
{
    public IReadOnlyList<AssetDropField> AssetDropFields { get; init; } = Array.Empty<AssetDropField>();
}

public sealed class ReparentSource
{
    internal ReparentSource(HierarchyRow row, object incarnation, long lifetime, HierarchyFilter filter)
    {
        Node = row.Node;
        Parent = row.Parent;
        Incarnation = incarnation;
        Lifetime = lifetime;
        Filter = filter;
    }

    public EntityGuid Node { get; }
    public EntityGuid? Parent { get; }
    public long Lifetime { get; }
    internal object Incarnation { get; }
    internal HierarchyFilter Filter { get; }
}

internal sealed record BistroProjection(DocumentToken Document, EntityGuid Camera, ApplyId Apply, ViewportStamp Viewport)
{
    internal bool Follows(BistroProjection before) =>
        Document.DocumentId == before.Document.DocumentId && Camera == before.Camera &&
        Document.DocumentRevision > before.Document.DocumentRevision && Viewport.SceneGeneration > before.Viewport.SceneGeneration;

    internal static BistroProjection? Confirm(DocumentToken document, EntityGuid camera,
        ApplySnapshot? state, ViewportStamp viewport)
    {
        if (state is not { Projection: { } projected } ||
            state.CurrentDocumentRevision != document.DocumentRevision ||
            projected.Receipt.DocumentRevision != document.DocumentRevision ||
            projected.Generation != viewport.SceneGeneration ||
            state.Request?.State is ApplyState.Pending or ApplyState.Failed or ApplyState.Superseded)
            return null;
        return new(document, camera, projected.Receipt.Id, viewport);
    }
}

internal sealed record BookmarkFrame(ViewportObservation View, RuntimeStatus Status, FrameReport Report,
    bool PreviousProjection);

internal sealed record BistroCapture(BistroReferenceView View, RuntimeStatus Status, FrameReport Report,
    bool PreviousProjection, BistroProjection? Projection = null);

internal sealed record LocatedMaterialBinding(MaterialBindingPickRequest Request, MaterialBindingPick Hit,
    AssetGuid Scene, DocumentToken Document, ApplyId Apply, long Lifetime, long Camera, ulong Extent, long Observation,
    BatchPropertyTarget Target, string Name, IReadOnlyList<string> KnownUses, bool Complete);

internal sealed record MarqueeIntent(ViewportRectangleRequest View, long Lifetime, ulong Selection,
    long Observation, long Camera, ulong Extent, ulong Visibility);
