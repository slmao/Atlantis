using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public enum UndoLane : byte
{
    None = 0,
    Scene = 1,
    GameplayComponents = 2,
    Ui = 3,
}

public interface IUiUndoTarget
{
    bool CanUndo { get; }
    bool CanRedo { get; }
    int UndoDepth { get; }
    int RedoDepth { get; }
    string UndoLabel { get; }
    string RedoLabel { get; }
    bool Undo(out string label);
    bool Redo(out string label);
}

public readonly record struct CombinedUndoState(
    bool CanUndo,
    bool CanRedo,
    string UndoLabel,
    string RedoLabel,
    UndoLane NextUndoLane,
    UndoLane NextRedoLane);

// Per-scene mutable editing session for atlantis.scene_components/1 with bounded Undo/Redo and atomic save (Spec 0222 R3).
public sealed class GameplayComponentsSession
{
    public const int MaxUndoDepth = 128;

    private sealed record UndoStep(string Label, GameplayComponentsDocument Before, GameplayComponentsDocument After);

    private readonly List<UndoStep> _undo = new();
    private readonly List<UndoStep> _redo = new();
    private Dictionary<string, GameplayComponentSchema> _schemaByName = new(StringComparer.Ordinal);
    private string _baselineCanonicalJson;

    private GameplayComponentsSession(
        AssetGuid sceneGuid,
        string filePath,
        GameplayComponentsDocument document,
        bool fileExisted,
        bool readOnlyError,
        string? readOnlyErrorSummary,
        IReadOnlyList<GameplayComponentValidationDiagnostic> loadDiagnostics,
        GameplaySchemaSnapshot mergedSchema)
    {
        SceneGuid = sceneGuid;
        FilePath = filePath;
        CurrentDocument = document;
        FileExistedOnLoad = fileExisted;
        ReadOnlyError = readOnlyError;
        ReadOnlyErrorSummary = readOnlyErrorSummary;
        LoadDiagnostics = loadDiagnostics;
        EffectiveSchema = mergedSchema;
        RebuildSchemaMap(mergedSchema);
        _baselineCanonicalJson = GameplayComponentsCodec.WriteCanonicalJson(document);
    }

    public AssetGuid SceneGuid { get; }
    public string FilePath { get; }
    public bool FileExistedOnLoad { get; private set; }
    public bool ReadOnlyError { get; }
    public string? ReadOnlyErrorSummary { get; }
    public IReadOnlyList<GameplayComponentValidationDiagnostic> LoadDiagnostics { get; }
    public GameplaySchemaSnapshot EffectiveSchema { get; private set; }
    public GameplayComponentsDocument CurrentDocument { get; private set; }
    public IReadOnlyDictionary<string, GameplayComponentSchema> SchemaByName => _schemaByName;

    public bool CanUndo => !ReadOnlyError && _undo.Count > 0;
    public bool CanRedo => !ReadOnlyError && _redo.Count > 0;
    public int UndoDepth => _undo.Count;
    public int RedoDepth => _redo.Count;
    public string UndoLabel => _undo.Count == 0 ? "" : _undo[^1].Label;
    public string RedoLabel => _redo.Count == 0 ? "" : _redo[^1].Label;

    public bool IsDirty =>
        !ReadOnlyError &&
        !string.Equals(GameplayComponentsCodec.WriteCanonicalJson(CurrentDocument), _baselineCanonicalJson, StringComparison.Ordinal);

    public static GameplayComponentsSession Load(AssetGuid sceneGuid, string filePath, GameplaySchemaSnapshot rawSchema)
    {
        GameplaySchemaSnapshot merged = GameplaySchemaInspectorModel.MergeWithBuiltIns(rawSchema);
        var schemaMap = merged.Components.ToDictionary(c => c.Name, StringComparer.Ordinal);
        GameplayComponentsLoadResult res = GameplayComponentsCodec.LoadFromFile(filePath, sceneGuid, schemaMap);
        GameplayComponentsDocument doc = res.Document ?? GameplayComponentsDocument.Empty(sceneGuid);
        return new GameplayComponentsSession(
            sceneGuid,
            filePath,
            doc,
            res.FileExisted,
            res.ReadOnlyError,
            res.ErrorSummary,
            res.Diagnostics,
            merged);
    }

    public void UpdateSchema(GameplaySchemaSnapshot rawSchema)
    {
        GameplaySchemaSnapshot merged = GameplaySchemaInspectorModel.MergeWithBuiltIns(rawSchema);
        EffectiveSchema = merged;
        RebuildSchemaMap(merged);
    }

    public IReadOnlyList<GameplayComponentData> GetComponents(EntityGuid entity) =>
        CurrentDocument.GetComponents(entity);

    public IReadOnlyList<GameplayComponentSchema> GetAttachableSchemas(EntityGuid entity)
    {
        if (ReadOnlyError) return Array.Empty<GameplayComponentSchema>();
        return EffectiveSchema.Components
            .Where(s => GameplaySchemaInspectorModel.IsComponentPersistable(s) && !CurrentDocument.HasComponent(entity, s.Name))
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .ToArray();
    }

    public bool TryAddComponent(EntityGuid entity, string componentTypeName, out string? error)
    {
        error = null;
        if (ReadOnlyError) { error = ReadOnlyErrorSummary ?? "Component sidecar is read-only."; return false; }
        if (entity.IsNil) { error = "Cannot attach component to a nil entity."; return false; }
        if (!_schemaByName.TryGetValue(componentTypeName, out GameplayComponentSchema? schema))
        { error = $"Unknown component type '{componentTypeName}'."; return false; }
        if (!GameplaySchemaInspectorModel.IsComponentPersistable(schema))
        { error = $"Component '{componentTypeName}' is runtime-only and cannot be persisted in v1."; return false; }
        if (CurrentDocument.HasComponent(entity, componentTypeName))
        { error = $"Entity already has component '{componentTypeName}'."; return false; }

        GameplayComponentData created = GameplayComponentsCodec.CreateDefaultComponent(schema, entity);
        var nextEntities = CloneEntities(CurrentDocument);
        List<GameplayComponentData> list = GetOrCreateList(nextEntities, entity);
        list.Add(created);
        CommitStep($"Add {ShortName(componentTypeName)}", BuildDocument(SceneGuid, nextEntities));
        return true;
    }

    public bool TryRemoveComponent(EntityGuid entity, string componentTypeName, out string? error)
    {
        error = null;
        if (ReadOnlyError) { error = ReadOnlyErrorSummary ?? "Component sidecar is read-only."; return false; }
        if (!CurrentDocument.HasComponent(entity, componentTypeName))
        { error = $"Entity does not have component '{componentTypeName}'."; return false; }

        var nextEntities = CloneEntities(CurrentDocument);
        if (nextEntities.TryGetValue(entity, out List<GameplayComponentData>? list))
        {
            list.RemoveAll(c => string.Equals(c.TypeName, componentTypeName, StringComparison.Ordinal));
            if (list.Count == 0) nextEntities.Remove(entity);
        }
        CommitStep($"Remove {ShortName(componentTypeName)}", BuildDocument(SceneGuid, nextEntities));
        return true;
    }

    public bool TrySetField(EntityGuid entity, string componentTypeName, string fieldName, GameplayFieldValue value, out string? error)
    {
        error = null;
        if (ReadOnlyError) { error = ReadOnlyErrorSummary ?? "Component sidecar is read-only."; return false; }
        IReadOnlyList<GameplayComponentData> existing = CurrentDocument.GetComponents(entity);
        int idx = -1;
        for (int i = 0; i < existing.Count; ++i)
        {
            if (string.Equals(existing[i].TypeName, componentTypeName, StringComparison.Ordinal)) { idx = i; break; }
        }
        if (idx < 0) { error = $"Entity does not have component '{componentTypeName}'."; return false; }

        GameplayComponentData oldComp = existing[idx];
        if (oldComp.Fields.TryGetValue(fieldName, out GameplayFieldValue oldVal) && oldVal.Equals(value))
            return true;

        var nextEntities = CloneEntities(CurrentDocument);
        List<GameplayComponentData> list = nextEntities[entity];
        int listIdx = list.FindIndex(c => string.Equals(c.TypeName, componentTypeName, StringComparison.Ordinal));
        list[listIdx] = oldComp.WithField(fieldName, value);
        CommitStep($"Set {ShortName(componentTypeName)}.{fieldName}", BuildDocument(SceneGuid, nextEntities));
        return true;
    }

    public int RemoveOrphanEntities(IReadOnlySet<EntityGuid> liveSceneEntities)
    {
        if (ReadOnlyError || liveSceneEntities is null) return 0;
        List<EntityGuid> orphans = CurrentDocument.Entities.Keys.Where(g => !liveSceneEntities.Contains(g)).ToList();
        if (orphans.Count == 0) return 0;

        var nextEntities = CloneEntities(CurrentDocument);
        foreach (EntityGuid g in orphans) nextEntities.Remove(g);
        CommitStep($"Remove {orphans.Count} orphan component {(orphans.Count == 1 ? "entity" : "entities")}",
            BuildDocument(SceneGuid, nextEntities));
        return orphans.Count;
    }

    public bool Undo(out string label)
    {
        label = "";
        if (!CanUndo) return false;
        UndoStep step = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        CurrentDocument = step.Before;
        PushBounded(_redo, step);
        label = step.Label;
        return true;
    }

    public bool Redo(out string label)
    {
        label = "";
        if (!CanRedo) return false;
        UndoStep step = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        CurrentDocument = step.After;
        PushBounded(_undo, step);
        label = step.Label;
        return true;
    }

    public IReadOnlyList<GameplayComponentValidationDiagnostic> Validate(IReadOnlySet<EntityGuid>? liveSceneEntities) =>
        ReadOnlyError
            ? LoadDiagnostics
            : GameplayComponentsCodec.Validate(CurrentDocument, _schemaByName, liveSceneEntities);

    public bool TrySave(
        IReadOnlySet<EntityGuid>? liveSceneEntities,
        out IReadOnlyList<GameplayComponentValidationDiagnostic> diagnostics,
        out string? ioError)
    {
        ioError = null;
        if (ReadOnlyError)
        {
            diagnostics = LoadDiagnostics;
            ioError = ReadOnlyErrorSummary ?? "Component sidecar is read-only due to load error; fix the file externally.";
            return false;
        }
        if (!IsDirty)
        {
            diagnostics = Validate(liveSceneEntities);
            return diagnostics.Count == 0;
        }
        bool saved = GameplayComponentsCodec.SaveAtomically(FilePath, CurrentDocument, _schemaByName, liveSceneEntities, out diagnostics, out ioError);
        if (saved)
        {
            _baselineCanonicalJson = GameplayComponentsCodec.WriteCanonicalJson(CurrentDocument);
            FileExistedOnLoad = true;
        }
        return saved;
    }

    public static string ShortName(string fullTypeName)
    {
        int dot = fullTypeName.LastIndexOf('.');
        return dot >= 0 && dot + 1 < fullTypeName.Length ? fullTypeName[(dot + 1)..] : fullTypeName;
    }

    private void CommitStep(string label, GameplayComponentsDocument next)
    {
        PushBounded(_undo, new UndoStep(label, CurrentDocument, next));
        _redo.Clear();
        CurrentDocument = next;
    }

    private void RebuildSchemaMap(GameplaySchemaSnapshot snapshot)
    {
        _schemaByName = new Dictionary<string, GameplayComponentSchema>(StringComparer.Ordinal);
        foreach (GameplayComponentSchema comp in snapshot.Components)
            _schemaByName[comp.Name] = comp;
    }

    private static void PushBounded(List<UndoStep> stack, UndoStep step)
    {
        stack.Add(step);
        while (stack.Count > MaxUndoDepth) stack.RemoveAt(0);
    }

    private static Dictionary<EntityGuid, List<GameplayComponentData>> CloneEntities(GameplayComponentsDocument doc)
    {
        var copy = new Dictionary<EntityGuid, List<GameplayComponentData>>(doc.Entities.Count);
        foreach (var kv in doc.Entities) copy[kv.Key] = new List<GameplayComponentData>(kv.Value);
        return copy;
    }

    private static List<GameplayComponentData> GetOrCreateList(Dictionary<EntityGuid, List<GameplayComponentData>> map, EntityGuid entity)
    {
        if (!map.TryGetValue(entity, out List<GameplayComponentData>? list))
        {
            list = new List<GameplayComponentData>();
            map[entity] = list;
        }
        return list;
    }

    private static GameplayComponentsDocument BuildDocument(AssetGuid sceneGuid, Dictionary<EntityGuid, List<GameplayComponentData>> map)
    {
        var ro = new Dictionary<EntityGuid, IReadOnlyList<GameplayComponentData>>(map.Count);
        foreach (var kv in map)
        {
            if (kv.Value.Count > 0) ro[kv.Key] = kv.Value;
        }
        return new GameplayComponentsDocument(sceneGuid, ro);
    }
}

// Chronological Undo/Redo router coordinating remote EditHistory and local GameplayComponentsSession (Spec 0222 R3, ADR 0263 D2).
public sealed class CombinedUndoRouter
{
    public const int MaxTimelineDepth = 256;

    private readonly List<UndoLane> _undoTimeline = new();
    private readonly List<UndoLane> _redoTimeline = new();

    private bool _sceneCanUndo;
    private bool _sceneCanRedo;
    private int _sceneUndoDepth;
    private int _sceneRedoDepth;
    private string _sceneUndoLabel = "";
    private string _sceneRedoLabel = "";
    private ulong? _lastSceneRevision;
    private int _pendingSceneHistoryDirection; // -1 = undo in flight, +1 = redo in flight, 0 = normal

    public void Reset()
    {
        _undoTimeline.Clear();
        _redoTimeline.Clear();
        _sceneCanUndo = _sceneCanRedo = false;
        _sceneUndoDepth = _sceneRedoDepth = 0;
        _sceneUndoLabel = _sceneRedoLabel = "";
        _lastSceneRevision = null;
        _pendingSceneHistoryDirection = 0;
    }

    // Overload for remote HistorySnapshot events without explicit depth counts (MainWindow).
    public void ObserveSceneHistory(bool canUndo, bool canRedo, string undoLabel, string redoLabel, ulong? documentRevision = null)
    {
        bool prevCanUndo = _sceneCanUndo;
        string prevUndoLabel = _sceneUndoLabel;
        string prevRedoLabel = _sceneRedoLabel;
        ulong? prevRevision = _lastSceneRevision;

        _sceneCanUndo = canUndo;
        _sceneCanRedo = canRedo;
        _sceneUndoLabel = undoLabel ?? "";
        _sceneRedoLabel = redoLabel ?? "";
        _lastSceneRevision = documentRevision;

        bool revChanged = documentRevision.HasValue && prevRevision.HasValue && documentRevision.Value != prevRevision.Value;
        if (!canUndo) _undoTimeline.RemoveAll(l => l == UndoLane.Scene);
        if (!canRedo) _redoTimeline.RemoveAll(l => l == UndoLane.Scene);

        if (_pendingSceneHistoryDirection == -1 && (canRedo || _sceneUndoLabel != prevUndoLabel || revChanged || !canUndo))
        {
            _pendingSceneHistoryDirection = 0;
        }
        else if (_pendingSceneHistoryDirection == 1 && (canUndo || _sceneRedoLabel != prevRedoLabel || revChanged || !canRedo))
        {
            _pendingSceneHistoryDirection = 0;
        }
        else if (canUndo && _pendingSceneHistoryDirection == 0 &&
                 (revChanged || (!prevCanUndo && canUndo) || (_sceneUndoLabel != prevUndoLabel && !canRedo)))
        {
            PushBounded(_undoTimeline, UndoLane.Scene);
            if (!canRedo) _redoTimeline.Clear();
        }
    }

    public void ObserveSceneHistory(bool canUndo, bool canRedo, int undoDepth, int redoDepth, string undoLabel, string redoLabel)
    {
        int prevUndo = _sceneUndoDepth;
        int prevRedo = _sceneRedoDepth;
        _sceneCanUndo = canUndo;
        _sceneCanRedo = canRedo;
        _sceneUndoDepth = Math.Max(0, undoDepth);
        _sceneRedoDepth = Math.Max(0, redoDepth);
        _sceneUndoLabel = undoLabel ?? "";
        _sceneRedoLabel = redoLabel ?? "";

        if (_pendingSceneHistoryDirection == -1 && _sceneUndoDepth < prevUndo)
        {
            _pendingSceneHistoryDirection = 0;
        }
        else if (_pendingSceneHistoryDirection == 1 && _sceneUndoDepth > prevUndo)
        {
            _pendingSceneHistoryDirection = 0;
        }
        else if (_sceneUndoDepth > prevUndo)
        {
            int added = _sceneUndoDepth - prevUndo;
            for (int i = 0; i < added; ++i) PushBounded(_undoTimeline, UndoLane.Scene);
            if (_sceneRedoDepth == 0) _redoTimeline.Clear();
            _pendingSceneHistoryDirection = 0;
        }
        else if (_sceneUndoDepth == 0 && prevUndo > 0)
        {
            _undoTimeline.RemoveAll(l => l == UndoLane.Scene);
            _redoTimeline.RemoveAll(l => l == UndoLane.Scene);
            _pendingSceneHistoryDirection = 0;
        }
        else if (_sceneRedoDepth < prevRedo && _sceneUndoDepth == prevUndo)
        {
            _pendingSceneHistoryDirection = 0;
        }

        TrimLaneToCount(_undoTimeline, UndoLane.Scene, _sceneUndoDepth);
        TrimLaneToCount(_redoTimeline, UndoLane.Scene, _sceneRedoDepth);
    }

    public void RecordGameplayEdit()
    {
        PushBounded(_undoTimeline, UndoLane.GameplayComponents);
        _redoTimeline.Clear();
    }

    public void RecordUiEdit()
    {
        PushBounded(_undoTimeline, UndoLane.Ui);
        _redoTimeline.Clear();
    }

    public CombinedUndoState GetState(GameplayComponentsSession? gameplay, IUiUndoTarget? ui = null)
    {
        SyncGameplayCounts(gameplay);
        SyncUiCounts(ui);
        UndoLane undoLane = PeekLane(_undoTimeline, gameplay?.CanUndo == true, _sceneCanUndo, ui?.CanUndo == true);
        UndoLane redoLane = PeekLane(_redoTimeline, gameplay?.CanRedo == true, _sceneCanRedo, ui?.CanRedo == true);

        string undoLabel = undoLane switch
        {
            UndoLane.GameplayComponents => gameplay?.UndoLabel ?? "",
            UndoLane.Scene => _sceneUndoLabel,
            UndoLane.Ui => ui?.UndoLabel ?? "",
            _ => "",
        };
        string redoLabel = redoLane switch
        {
            UndoLane.GameplayComponents => gameplay?.RedoLabel ?? "",
            UndoLane.Scene => _sceneRedoLabel,
            UndoLane.Ui => ui?.RedoLabel ?? "",
            _ => "",
        };

        return new CombinedUndoState(
            CanUndo: undoLane != UndoLane.None,
            CanRedo: redoLane != UndoLane.None,
            UndoLabel: undoLabel,
            RedoLabel: redoLabel,
            NextUndoLane: undoLane,
            NextRedoLane: redoLane);
    }

    public UndoLane ExecuteUndo(GameplayComponentsSession? gameplay, Action triggerSceneUndo, out string label, IUiUndoTarget? ui = null)
    {
        label = "";
        CombinedUndoState state = GetState(gameplay, ui);
        if (!state.CanUndo) return UndoLane.None;

        RemoveLastLane(_undoTimeline, state.NextUndoLane);
        PushBounded(_redoTimeline, state.NextUndoLane);

        if (state.NextUndoLane == UndoLane.Ui && ui is not null)
        {
            ui.Undo(out label);
            return UndoLane.Ui;
        }
        if (state.NextUndoLane == UndoLane.GameplayComponents && gameplay is not null)
        {
            gameplay.Undo(out label);
            return UndoLane.GameplayComponents;
        }

        label = _sceneUndoLabel;
        _pendingSceneHistoryDirection = -1;
        triggerSceneUndo();
        return UndoLane.Scene;
    }

    public UndoLane ExecuteRedo(GameplayComponentsSession? gameplay, Action triggerSceneRedo, out string label, IUiUndoTarget? ui = null)
    {
        label = "";
        CombinedUndoState state = GetState(gameplay, ui);
        if (!state.CanRedo) return UndoLane.None;

        RemoveLastLane(_redoTimeline, state.NextRedoLane);
        PushBounded(_undoTimeline, state.NextRedoLane);

        if (state.NextRedoLane == UndoLane.Ui && ui is not null)
        {
            ui.Redo(out label);
            return UndoLane.Ui;
        }
        if (state.NextRedoLane == UndoLane.GameplayComponents && gameplay is not null)
        {
            gameplay.Redo(out label);
            return UndoLane.GameplayComponents;
        }

        label = _sceneRedoLabel;
        _pendingSceneHistoryDirection = 1;
        triggerSceneRedo();
        return UndoLane.Scene;
    }

    private void SyncGameplayCounts(GameplayComponentsSession? gameplay)
    {
        int gpUndo = gameplay?.UndoDepth ?? 0;
        int gpRedo = gameplay?.RedoDepth ?? 0;
        TrimLaneToCount(_undoTimeline, UndoLane.GameplayComponents, gpUndo);
        TrimLaneToCount(_redoTimeline, UndoLane.GameplayComponents, gpRedo);
    }

    private void SyncUiCounts(IUiUndoTarget? ui)
    {
        int uiUndo = ui?.UndoDepth ?? 0;
        int uiRedo = ui?.RedoDepth ?? 0;
        TrimLaneToCount(_undoTimeline, UndoLane.Ui, uiUndo);
        TrimLaneToCount(_redoTimeline, UndoLane.Ui, uiRedo);
    }

    private static UndoLane PeekLane(List<UndoLane> timeline, bool gameplayReady, bool sceneReady, bool uiReady)
    {
        for (int i = timeline.Count - 1; i >= 0; --i)
        {
            UndoLane lane = timeline[i];
            if (lane == UndoLane.Ui && uiReady) return lane;
            if (lane == UndoLane.GameplayComponents && gameplayReady) return lane;
            if (lane == UndoLane.Scene && sceneReady) return lane;
        }
        if (uiReady) return UndoLane.Ui;
        if (gameplayReady) return UndoLane.GameplayComponents;
        if (sceneReady) return UndoLane.Scene;
        return UndoLane.None;
    }

    private static void RemoveLastLane(List<UndoLane> timeline, UndoLane target)
    {
        for (int i = timeline.Count - 1; i >= 0; --i)
        {
            if (timeline[i] == target)
            {
                timeline.RemoveAt(i);
                return;
            }
        }
    }

    private static void TrimLaneToCount(List<UndoLane> timeline, UndoLane lane, int maxAllowed)
    {
        int count = 0;
        for (int i = 0; i < timeline.Count; ++i)
            if (timeline[i] == lane) count++;
        int excess = count - Math.Max(0, maxAllowed);
        for (int i = 0; i < timeline.Count && excess > 0;)
        {
            if (timeline[i] == lane) { timeline.RemoveAt(i); excess--; }
            else i++;
        }
    }

    private static void PushBounded(List<UndoLane> list, UndoLane lane)
    {
        list.Add(lane);
        while (list.Count > MaxTimelineDepth) list.RemoveAt(0);
    }
}
