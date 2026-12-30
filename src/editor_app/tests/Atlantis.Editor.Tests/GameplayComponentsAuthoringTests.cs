using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Tests;

// Headless conformance, editing, undo-router, read-only protection, and RuinsAdventure round-trip tests (Spec 0222 R1-R4).
public static partial class Program
{
    private static void GameplayComponentsAuthoringChecks(string repo)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "atl_0222_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            // R1: Built-in physics & VFX component schema descriptors, merge, collision rejection, and persistability.
            GameplayComponentSchema boxSchema = GameplaySchemaInspectorModel.BuiltInBoxColliderSchema;
            GameplayComponentSchema trigSchema = GameplaySchemaInspectorModel.BuiltInTriggerBoxSchema;
            GameplayComponentSchema vfxSchema = GameplaySchemaInspectorModel.BuiltInVfxEmitterSchema;
            Check(boxSchema.SizeBytes == 32 && boxSchema.AlignmentBytes == 4 && boxSchema.Fields.Count == 6,
                $"0222 R1: BoxCollider schema C11 parity (size={boxSchema.SizeBytes} align={boxSchema.AlignmentBytes})");
            Check(trigSchema.SizeBytes == 36 && trigSchema.AlignmentBytes == 4 && trigSchema.Fields.Count == 7,
                $"0222 R1: TriggerBox schema C11 parity (size={trigSchema.SizeBytes} align={trigSchema.AlignmentBytes})");
            Check(vfxSchema.SizeBytes == 40 && vfxSchema.AlignmentBytes == 4 && vfxSchema.Fields.Count == 8,
                $"0314 R2: VfxEmitter schema C11 parity (size={vfxSchema.SizeBytes} align={vfxSchema.AlignmentBytes})");
            Check(boxSchema.TypeId == GameplaySchemaInspectorModel.ComputeTypeId("Atlantis.Engine.BoxCollider") &&
                  trigSchema.TypeId == GameplaySchemaInspectorModel.ComputeTypeId("Atlantis.Engine.TriggerBox") &&
                  vfxSchema.TypeId == GameplaySchemaInspectorModel.ComputeTypeId("Atlantis.Engine.VfxEmitter"),
                "0222/0314 R1: built-in TypeId FNV-1a hashes match contract");

            var emptyPe = new GameplaySchemaSnapshot(GameplaySchemaStatus.NoSchemaMetadata, "GameLogic.dll", DateTime.UtcNow,
                null, Array.Empty<GameplayComponentSchema>(), "none");
            GameplaySchemaSnapshot mergedEmpty = GameplaySchemaInspectorModel.MergeWithBuiltIns(emptyPe);
            int expectedBuiltInCount = GameplaySchemaInspectorModel.BuiltInComponents.Count;
            var mergedNames = mergedEmpty.Components.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            Check(mergedEmpty.Status == GameplaySchemaStatus.Loaded && mergedEmpty.Components.Count == expectedBuiltInCount &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInTriggerBoxTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInVfxEmitterTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInFixedJoint3DTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName) &&
                  mergedNames.Contains(GameplaySchemaInspectorModel.BuiltInVehicleWheel3DTypeName),
                "0222/0314/0350/0356/0359 R1: MergeWithBuiltIns exposes all 16 built-in components when PE has zero user components");
            GameplaySchemaSnapshot mergedTwice = GameplaySchemaInspectorModel.MergeWithBuiltIns(mergedEmpty);
            Check(mergedTwice.Status == GameplaySchemaStatus.Loaded && mergedTwice.Components.Count == expectedBuiltInCount,
                "0222/0314/0350 R1: MergeWithBuiltIns is idempotent");

            var collidingComp = new GameplayComponentSchema(
                GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, "0x0000000000000001", 1UL, 4, 4,
                new[] { new GameplayFieldSchema("Bad", "Int32", 0, 4, 4) });
            var collidingSnap = new GameplaySchemaSnapshot(GameplaySchemaStatus.Loaded, "GameLogic.dll", DateTime.UtcNow,
                GameplaySchemaInspectorModel.ExpectedSchemaId, new[] { collidingComp }, null);
            Check(GameplaySchemaInspectorModel.MergeWithBuiltIns(collidingSnap).Status == GameplaySchemaStatus.Error,
                "0222 R1: MergeWithBuiltIns rejects colliding user schema for built-in name");

            var structComp = new GameplayComponentSchema("Game.Nested", "0x0000000000000002", 2UL, 16, 4,
                new[] { new GameplayFieldSchema("Inner", "Struct", 0, 16, 4) });
            Check(!GameplaySchemaInspectorModel.IsComponentPersistable(structComp) &&
                  GameplaySchemaInspectorModel.IsComponentPersistable(boxSchema),
                "0222 R1: IsComponentPersistable rejects Struct fields and accepts built-in physics");

            // Cross-assembly schema parity with compiled Atlantis.Engine.dll when staged in build tree.
            string engineDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Atlantis.Engine", "Atlantis.Engine.dll"));
            if (File.Exists(engineDll))
            {
                var asm = System.Reflection.Assembly.LoadFrom(engineDll);
                Type? builtInType = asm.GetType("Atlantis.Engine.BuiltInComponents");
                Check(builtInType is not null, "0222 R1: cross-assembly Atlantis.Engine.BuiltInComponents located");
                if (builtInType is not null)
                {
                    object? engBox = builtInType.GetProperty("BoxColliderLayout")?.GetValue(null);
                    object? engTrig = builtInType.GetProperty("TriggerBoxLayout")?.GetValue(null);
                    object? engVfx = builtInType.GetProperty("VfxEmitterLayout")?.GetValue(null);
                    object? engChar = builtInType.GetProperty("CharacterController3DLayout")?.GetValue(null);
                    object? engFix = builtInType.GetProperty("FixedJoint3DLayout")?.GetValue(null);
                    object? engHinge = builtInType.GetProperty("HingeJoint3DLayout")?.GetValue(null);
                    object? engDist = builtInType.GetProperty("DistanceJoint3DLayout")?.GetValue(null);
                    object? engVehChassis = builtInType.GetProperty("VehicleChassis3DLayout")?.GetValue(null);
                    object? engVehWheel = builtInType.GetProperty("VehicleWheel3DLayout")?.GetValue(null);
                    GameplayComponentSchema charSchema = GameplaySchemaInspectorModel.BuiltInCharacterController3DSchema;
                    GameplayComponentSchema fixSchema = GameplaySchemaInspectorModel.BuiltInFixedJoint3DSchema;
                    GameplayComponentSchema hingeSchema = GameplaySchemaInspectorModel.BuiltInHingeJoint3DSchema;
                    GameplayComponentSchema distSchema = GameplaySchemaInspectorModel.BuiltInDistanceJoint3DSchema;
                    GameplayComponentSchema vehChassisSchema = GameplaySchemaInspectorModel.BuiltInVehicleChassis3DSchema;
                    GameplayComponentSchema vehWheelSchema = GameplaySchemaInspectorModel.BuiltInVehicleWheel3DSchema;
                    Check(engBox is not null && engTrig is not null && engVfx is not null && engChar is not null &&
                          engFix is not null && engHinge is not null && engDist is not null &&
                          engVehChassis is not null && engVehWheel is not null &&
                          (ulong)engBox.GetType().GetProperty("TypeId")!.GetValue(engBox)! == boxSchema.TypeId &&
                          (int)engBox.GetType().GetProperty("SizeBytes")!.GetValue(engBox)! == boxSchema.SizeBytes &&
                          (ulong)engTrig.GetType().GetProperty("TypeId")!.GetValue(engTrig)! == trigSchema.TypeId &&
                          (int)engTrig.GetType().GetProperty("SizeBytes")!.GetValue(engTrig)! == trigSchema.SizeBytes &&
                          (ulong)engVfx.GetType().GetProperty("TypeId")!.GetValue(engVfx)! == vfxSchema.TypeId &&
                          (int)engVfx.GetType().GetProperty("SizeBytes")!.GetValue(engVfx)! == vfxSchema.SizeBytes &&
                          (ulong)engChar.GetType().GetProperty("TypeId")!.GetValue(engChar)! == charSchema.TypeId &&
                          (int)engChar.GetType().GetProperty("SizeBytes")!.GetValue(engChar)! == charSchema.SizeBytes &&
                          (ulong)engFix.GetType().GetProperty("TypeId")!.GetValue(engFix)! == fixSchema.TypeId &&
                          (int)engFix.GetType().GetProperty("SizeBytes")!.GetValue(engFix)! == fixSchema.SizeBytes &&
                          (ulong)engHinge.GetType().GetProperty("TypeId")!.GetValue(engHinge)! == hingeSchema.TypeId &&
                          (int)engHinge.GetType().GetProperty("SizeBytes")!.GetValue(engHinge)! == hingeSchema.SizeBytes &&
                          (ulong)engDist.GetType().GetProperty("TypeId")!.GetValue(engDist)! == distSchema.TypeId &&
                          (int)engDist.GetType().GetProperty("SizeBytes")!.GetValue(engDist)! == distSchema.SizeBytes &&
                          (ulong)engVehChassis.GetType().GetProperty("TypeId")!.GetValue(engVehChassis)! == vehChassisSchema.TypeId &&
                          (int)engVehChassis.GetType().GetProperty("SizeBytes")!.GetValue(engVehChassis)! == vehChassisSchema.SizeBytes &&
                          (ulong)engVehWheel.GetType().GetProperty("TypeId")!.GetValue(engVehWheel)! == vehWheelSchema.TypeId &&
                          (int)engVehWheel.GetType().GetProperty("SizeBytes")!.GetValue(engVehWheel)! == vehWheelSchema.SizeBytes,
                        "0222/0314/0354/0356/0359 R1: cross-assembly TypeId & SizeBytes match Atlantis.Engine.BuiltInComponents exactly (incl. VehicleChassis3D/VehicleWheel3D)");
                }
            }

            // R1: Scene GUID resolution on committed RuinsAdventure manifest.
            string ruinsDir = Path.Combine(repo, "examples", "csharp", "RuinsAdventure");
            Check(StandaloneProjectManifest.TryLoad(ruinsDir, out StandaloneProjectManifest? ruinsManifest, out string? rmErr) && ruinsManifest is not null,
                $"0222 R1: loads RuinsAdventure manifest ({rmErr ?? "ok"})");
            AssetGuid levelGuid = AssetGuid.Parse("21600000-0000-4000-8000-000000000002");
            AssetGuid titleGuid = AssetGuid.Parse("21600000-0000-4000-8000-000000000001");
            string ruinsLevelSrc = Path.Combine(ruinsDir, "assets", "scenes", "ruins_level.scene.txt");
            string ruinsTitleSrc = Path.Combine(ruinsDir, "assets", "scenes", "title.scene.txt");
            Check(ruinsManifest!.TryResolveSceneGuidForSource(ruinsLevelSrc) == levelGuid &&
                  ruinsManifest.TryResolveSceneGuidForSource(ruinsTitleSrc) == titleGuid,
                "0222 R1: TryResolveSceneGuidForSource maps RuinsAdventure title & level scenes accurately");

            // R2: Byte-for-byte canonical JSON parity against committed RuinsAdventure sidecar.
            var checkpointSchema = new GameplayComponentSchema(
                "RuinsAdventure.GameLogic.CheckpointConfig",
                $"0x{GameplaySchemaInspectorModel.ComputeTypeId("RuinsAdventure.GameLogic.CheckpointConfig"):x16}",
                GameplaySchemaInspectorModel.ComputeTypeId("RuinsAdventure.GameLogic.CheckpointConfig"),
                16, 4,
                new[]
                {
                    new GameplayFieldSchema("Index", "Int32", 0, 4, 4),
                    new GameplayFieldSchema("RespawnOffset", "Vector3", 4, 12, 4),
                });
            var ruinsRawSchema = new GameplaySchemaSnapshot(GameplaySchemaStatus.Loaded, "RuinsAdventure.GameLogic.dll",
                DateTime.UtcNow, GameplaySchemaInspectorModel.ExpectedSchemaId, new[] { checkpointSchema }, null);
            GameplaySchemaSnapshot ruinsMergedSchema = GameplaySchemaInspectorModel.MergeWithBuiltIns(ruinsRawSchema);
            var ruinsSchemaMap = ruinsMergedSchema.Components.ToDictionary(c => c.Name, StringComparer.Ordinal);

            string committedSidecarPath = ruinsManifest.ResolveSceneComponentsPath(levelGuid);
            string committedRaw = File.ReadAllText(committedSidecarPath, Encoding.UTF8).Replace("\r\n", "\n");
            GameplayComponentsLoadResult loadedRuins = GameplayComponentsCodec.LoadFromFile(committedSidecarPath, levelGuid, ruinsSchemaMap);
            Check(!loadedRuins.ReadOnlyError && loadedRuins.Document is not null && loadedRuins.Document.Entities.Count == 18,
                $"0222 R2: loaded committed RuinsAdventure sidecar (entities={loadedRuins.Document?.Entities.Count ?? -1})");
            string canonicalRuins = GameplayComponentsCodec.WriteCanonicalJson(loadedRuins.Document!);
            Check(string.Equals(canonicalRuins, committedRaw, StringComparison.Ordinal),
                "0222 R2: canonical sidecar JSON matches committed RuinsAdventure file byte-for-byte");

            // R2: All 16 persisted v1 field kinds round-trip + negative zero normalization.
            AssetGuid testScene = AssetGuid.Parse("22200000-0000-4000-8000-000000000001");
            EntityGuid e1 = EntityGuid.Parse("22200000-0000-4000-8000-000000000101");
            EntityGuid e2 = EntityGuid.Parse("22200000-0000-4000-8000-000000000102");
            AssetGuid asset1 = AssetGuid.Parse("22200000-0000-4000-8000-000000000501");
            var allKindsSchema = new GameplayComponentSchema("Test.AllKinds", "0x1111111111111111", 0x1111111111111111UL, 128, 8,
                new[]
                {
                    new GameplayFieldSchema("I8", "Int8", 0, 1, 1),
                    new GameplayFieldSchema("U8", "UInt8", 1, 1, 1),
                    new GameplayFieldSchema("I16", "Int16", 2, 2, 2),
                    new GameplayFieldSchema("U16", "UInt16", 4, 2, 2),
                    new GameplayFieldSchema("I32", "Int32", 8, 4, 4),
                    new GameplayFieldSchema("U32", "UInt32", 12, 4, 4),
                    new GameplayFieldSchema("I64", "Int64", 16, 8, 8),
                    new GameplayFieldSchema("U64", "UInt64", 24, 8, 8),
                    new GameplayFieldSchema("F32", "Float32", 32, 4, 4),
                    new GameplayFieldSchema("F64", "Float64", 40, 8, 8),
                    new GameplayFieldSchema("V2", "Vector2", 48, 8, 4),
                    new GameplayFieldSchema("V3", "Vector3", 56, 12, 4),
                    new GameplayFieldSchema("V4", "Vector4", 68, 16, 4),
                    new GameplayFieldSchema("Q", "Quaternion", 84, 16, 4),
                    new GameplayFieldSchema("RefE", "EntityGuid", 100, 16, 8),
                    new GameplayFieldSchema("RefA", "AssetGuid", 116, 16, 8),
                });
            var allSchemaSnap = new GameplaySchemaSnapshot(GameplaySchemaStatus.Loaded, "Test.dll", DateTime.UtcNow,
                GameplaySchemaInspectorModel.ExpectedSchemaId, new[] { allKindsSchema }, null);
            string allFile = Path.Combine(tmp, "all_kinds.components.json");
            var allSession = GameplayComponentsSession.Load(testScene, allFile, allSchemaSnap);
            Check(!allSession.FileExistedOnLoad && !allSession.IsDirty, "0222 R2: missing sidecar opens clean empty session");
            Check(allSession.TryAddComponent(e1, "Test.AllKinds", out _), "0222 R3: Add AllKinds succeeds");
            Check(allSession.TrySetField(e1, "Test.AllKinds", "I8", GameplayFieldValue.FromInt(GameplayFieldKind.Int8, -42), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "U8", GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 200), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "I16", GameplayFieldValue.FromInt(GameplayFieldKind.Int16, -1234), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "U16", GameplayFieldValue.FromUInt(GameplayFieldKind.UInt16, 54321), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "I32", GameplayFieldValue.FromInt(GameplayFieldKind.Int32, -987654), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "U32", GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 3000000000UL), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "I64", GameplayFieldValue.FromInt(GameplayFieldKind.Int64, -9000000000000L), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "U64", GameplayFieldValue.FromUInt(GameplayFieldKind.UInt64, 18000000000000000000UL), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "F32", GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, -0.0f), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "F64", GameplayFieldValue.FromFloat(GameplayFieldKind.Float64, 3.141592653589793), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "V2", GameplayFieldValue.FromVector(GameplayFieldKind.Vector2, new Vector4(1.5f, -2.5f, 0, 0)), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "V3", GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(-0.0f, 0.25f, -3.5f, 0)), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "V4", GameplayFieldValue.FromVector(GameplayFieldKind.Vector4, new Vector4(1, 2, 3, 4)), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "Q", GameplayFieldValue.FromVector(GameplayFieldKind.Quaternion, new Vector4(0, 0.70710677f, 0, 0.70710677f)), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "RefE", GameplayFieldValue.FromEntityGuid(e2), out _) &&
                  allSession.TrySetField(e1, "Test.AllKinds", "RefA", GameplayFieldValue.FromAssetGuid(asset1), out _),
                "0222 R2: setting all 16 persisted v1 field kinds succeeds");

            var liveTwo = new HashSet<EntityGuid> { e1, e2 };
            Check(allSession.TrySave(liveTwo, out var allSaveDiags, out string? allIoErr) && allSaveDiags.Count == 0 && allIoErr is null,
                $"0222 R2: atomic save of all 16 v1 kinds succeeds ({allIoErr ?? "ok"})");
            string writtenAll = File.ReadAllText(allFile, Encoding.UTF8);
            Check(writtenAll.Contains("\"F32\": 0,\n", StringComparison.Ordinal) &&
                  writtenAll.Contains("\"V3\": [0, 0.25, -3.5]", StringComparison.Ordinal),
                "0222 R2: -0 normalized to 0 in canonical JSON");
            var reloadedAll = GameplayComponentsSession.Load(testScene, allFile, allSchemaSnap);
            Check(!reloadedAll.ReadOnlyError && reloadedAll.GetComponents(e1)[0].ValueEquals(allSession.GetComponents(e1)[0]),
                "0222 R2: reload of all 16 v1 kinds preserves every field value losslessly");

            // R2 Negative: malformed JSON, duplicate key, and future schema open read-only and refuse overwrite.
            foreach (var (name, badContent) in new[]
            {
                ("malformed", "{ not valid json"),
                ("dupkey", $$"""{"schema":"atlantis.scene_components/1","schema":"atlantis.scene_components/1","scene":"{{testScene}}","entities":[]}"""),
                ("future", $$"""{"schema":"atlantis.scene_components/2","scene":"{{testScene}}","entities":[]}"""),
            })
            {
                string badPath = Path.Combine(tmp, $"bad_{name}.components.json");
                File.WriteAllText(badPath, badContent, new UTF8Encoding(false));
                var badSess = GameplayComponentsSession.Load(testScene, badPath, allSchemaSnap);
                Check(badSess.ReadOnlyError && !badSess.IsDirty && !badSess.TryAddComponent(e1, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, out _) &&
                      !badSess.TrySave(liveTwo, out _, out _),
                    $"0222 R2: {name} sidecar opens read-only and refuses mutation/save");
                Check(File.ReadAllText(badPath, Encoding.UTF8) == badContent,
                    $"0222 R2: {name} sidecar file bytes preserved untouched");
            }

            // R2/R3 Validation refusal: negative LocalHalfExtents, Enabled=2, orphan entity cleanup + Undo/Redo.
            string valPath = Path.Combine(tmp, "val.components.json");
            var valSess = GameplayComponentsSession.Load(testScene, valPath, emptyPe);
            Check(valSess.TryAddComponent(e1, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, out _) && valSess.IsDirty,
                "0222 R3: adding built-in BoxCollider marks session dirty");
            Check(valSess.TrySetField(e1, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, "LocalHalfExtents",
                GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(-0.5f, 0.5f, 0.5f, 0)), out _),
                "0222 R3: negative LocalHalfExtents recorded in session for inline diagnostic feedback");
            Check(!valSess.TrySave(liveTwo, out var negDiags, out _) && negDiags.Any(d => d.Code == "GSC005") && !File.Exists(valPath),
                "0222 R2: negative LocalHalfExtents fails GSC005 and refuses atomic save");

            Check(valSess.Undo(out string u1) && u1.Contains("LocalHalfExtents", StringComparison.Ordinal),
                "0222 R3: Undo reverts invalid LocalHalfExtents");
            Check(valSess.TrySetField(e1, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, "Enabled",
                GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 2UL), out _),
                "0222 R3: sets Enabled=2 for GSC005 test");
            Check(!valSess.TrySave(liveTwo, out var flagDiags, out _) && flagDiags.Any(d => d.Code == "GSC005"),
                "0222 R2: Enabled=2 fails GSC005 and refuses save");
            Check(valSess.Undo(out _), "0222 R3: Undo reverts Enabled=2");
            Check(valSess.Undo(out _) && !valSess.IsDirty && !valSess.CanUndo,
                "0222 R3: Undo back to initial state clears IsDirty cleanly");
            Check(valSess.Redo(out _) && valSess.IsDirty, "0222 R3: Redo restores BoxCollider and IsDirty");

            // Orphan entity detection + undoable cleanup.
            var onlyE2 = new HashSet<EntityGuid> { e2 };
            Check(!valSess.TrySave(onlyE2, out var orphanDiags, out _) && orphanDiags.Any(d => d.Code == "GSC002"),
                "0222 R2: destroyed entity in sidecar reports GSC002 orphan diagnostic");
            Check(valSess.RemoveOrphanEntities(onlyE2) == 1 && valSess.GetComponents(e1).Count == 0,
                "0222 R3: RemoveOrphanEntities removes orphan entry");
            Check(valSess.Undo(out _) && valSess.GetComponents(e1).Count == 1,
                "0222 R3: Undo restores removed orphan entry");

            // R3: CombinedUndoRouter chronological interleaving across Scene and GameplayComponents lanes.
            var router = new CombinedUndoRouter();
            var rSess = GameplayComponentsSession.Load(testScene, Path.Combine(tmp, "router.components.json"), emptyPe);
            int sceneUndoDepth = 0, sceneRedoDepth = 0;
            void SceneEdit(string label)
            {
                sceneUndoDepth++;
                sceneRedoDepth = 0;
                router.ObserveSceneHistory(sceneUndoDepth > 0, sceneRedoDepth > 0, sceneUndoDepth, sceneRedoDepth, label, "");
            }
            void SceneUndo()
            {
                sceneUndoDepth--;
                sceneRedoDepth++;
                router.ObserveSceneHistory(sceneUndoDepth > 0, sceneRedoDepth > 0, sceneUndoDepth, sceneRedoDepth,
                    sceneUndoDepth > 0 ? "Move" : "", "SceneRedo");
            }
            void SceneRedo()
            {
                sceneUndoDepth++;
                sceneRedoDepth--;
                router.ObserveSceneHistory(sceneUndoDepth > 0, sceneRedoDepth > 0, sceneUndoDepth, sceneRedoDepth,
                    "SceneUndo", sceneRedoDepth > 0 ? "Rotate" : "");
            }

            SceneEdit("Move");
            rSess.TryAddComponent(e1, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, out _);
            router.RecordGameplayEdit();
            SceneEdit("Rotate");
            rSess.TrySetField(e1, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, "Enabled",
                GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 0UL), out _);
            router.RecordGameplayEdit();

            var undoOrder = new List<UndoLane>();
            for (int i = 0; i < 4; ++i) undoOrder.Add(router.ExecuteUndo(rSess, SceneUndo, out _));
            Check(undoOrder.SequenceEqual(new[] { UndoLane.GameplayComponents, UndoLane.Scene, UndoLane.GameplayComponents, UndoLane.Scene }),
                $"0222 R3: CombinedUndoRouter undo order exact ({string.Join(",", undoOrder)})");

            var redoOrder = new List<UndoLane>();
            for (int i = 0; i < 4; ++i) redoOrder.Add(router.ExecuteRedo(rSess, SceneRedo, out _));
            Check(redoOrder.SequenceEqual(new[] { UndoLane.Scene, UndoLane.GameplayComponents, UndoLane.Scene, UndoLane.GameplayComponents }),
                $"0222 R3: CombinedUndoRouter redo order exact ({string.Join(",", redoOrder)})");

            // Also verify DocumentRevision overload used by MainWindow HistorySnapshot.
            var revRouter = new CombinedUndoRouter();
            revRouter.ObserveSceneHistory(true, false, "Transform", "", documentRevision: 10);
            rSess.TrySetField(e1, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, "LayerMask",
                GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 3UL), out _);
            revRouter.RecordGameplayEdit();
            revRouter.ObserveSceneHistory(true, false, "Transform", "", documentRevision: 11);
            Check(revRouter.GetState(rSess).NextUndoLane == UndoLane.Scene,
                "0222 R3: CombinedUndoRouter DocumentRevision overload promotes newer same-label scene edit");

            // R2/R4 End-to-End RuinsAdventure copy: edit Checkpoint B RespawnOffset & CrystalPlaza BoxCollider -> atomic save -> reopen -> verify persistence.
            string copyRuins = Path.Combine(tmp, "RuinsCopy");
            CopyDirectoryRecursive(ruinsDir, copyRuins);
            Check(StandaloneProjectManifest.TryLoad(copyRuins, out StandaloneProjectManifest? copyManifest, out _) && copyManifest is not null,
                "0222 E2E: loaded copied RuinsAdventure manifest");
            string copySidecar = copyManifest!.ResolveSceneComponentsPath(levelGuid);
            var copyEntities = ParseSceneEntityGuidsForTest(Path.Combine(copyRuins, "assets", "scenes", "ruins_level.scene.txt"));
            var editSess = GameplayComponentsSession.Load(levelGuid, copySidecar, ruinsRawSchema);

            EntityGuid cpB = EntityGuid.Parse("21600000-0000-4000-8000-000000000106");
            EntityGuid plaza = EntityGuid.Parse("21600000-0000-4000-8000-000000000102");
            Check(editSess.TrySetField(cpB, "RuinsAdventure.GameLogic.CheckpointConfig", "RespawnOffset",
                GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.0f, 0.2f, 0.0f, 0.0f)), out _) &&
                  editSess.TrySetField(plaza, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, "LocalHalfExtents",
                GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.5f, 0.75f, 0.5f, 0.0f)), out _),
                "0222 E2E: edited Checkpoint B RespawnOffset & CrystalPlaza BoxCollider in RuinsAdventure copy");
            Check(editSess.TrySave(copyEntities, out var copyDiags, out string? copyErr) && copyDiags.Count == 0 && copyErr is null && !editSess.IsDirty,
                $"0222 E2E: atomic save of edited RuinsAdventure sidecar succeeded ({copyErr ?? "ok"})");

            var reopenSess = GameplayComponentsSession.Load(levelGuid, copySidecar, ruinsRawSchema);
            GameplayComponentData cpBReloaded = reopenSess.GetComponents(cpB).First(c => c.TypeName == "RuinsAdventure.GameLogic.CheckpointConfig");
            GameplayComponentData plazaReloaded = reopenSess.GetComponents(plaza).First(c => c.TypeName == GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName);
            Check(MathF.Abs(cpBReloaded.Fields["RespawnOffset"].VectorValue.Y - 0.2f) < 1e-5f &&
                  MathF.Abs(plazaReloaded.Fields["LocalHalfExtents"].VectorValue.Y - 0.75f) < 1e-5f,
                "0222 E2E: reopening saved RuinsAdventure sidecar preserves exact edited values");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static HashSet<EntityGuid> ParseSceneEntityGuidsForTest(string scenePath)
    {
        var set = new HashSet<EntityGuid>();
        foreach (string raw in File.ReadLines(scenePath))
        {
            string line = raw.Trim();
            if (!line.StartsWith("node:", StringComparison.Ordinal)) continue;
            foreach (string tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (tok.StartsWith("guid=", StringComparison.Ordinal) && EntityGuid.TryParse(tok[5..], out EntityGuid g))
                    set.Add(g);
            }
        }
        return set;
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.GetDirectories(srcDir))
        {
            string name = Path.GetFileName(dir);
            if (name is "bin" or "obj" or ".atlantis") continue;
            CopyDirectoryRecursive(dir, Path.Combine(dstDir, name));
        }
    }

    // Full relocated-SDK E2E: build RuinsAdventure copy -> edit Checkpoint B in GameplayComponentsSession -> atomic save -> reopen -> atlantis_project check + live replay (Spec 0222).
    private static int RunGameplayComponents0222E2E(string repo, string sdkRoot)
    {
        string cli = Path.Combine(Path.GetFullPath(sdkRoot), "bin", "atlantis_project.exe");
        if (!File.Exists(cli)) { Console.Error.WriteLine($"atlantis_project.exe not found at {cli}"); return 2; }
        string tmp = Path.Combine(Path.GetTempPath(), "atl_0222_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string copyRuins = Path.Combine(tmp, "RuinsAdventure");
        try
        {
            CopyDirectoryRecursive(Path.Combine(repo, "examples", "csharp", "RuinsAdventure"), copyRuins);
            if (!StandaloneProjectManifest.TryLoad(copyRuins, out StandaloneProjectManifest? manifest, out string? err) || manifest is null)
            { Console.Error.WriteLine($"Manifest load failed: {err}"); return 1; }

            var buildRes = ProjectWorkflowRunner.RunBuildAsync(manifest, cli, "Release").GetAwaiter().GetResult();
            if (!buildRes.Succeeded) { Console.Error.WriteLine("Initial build failed:\n" + buildRes.CombinedOutput); return 1; }

            string? dllPath = manifest.ResolveGameplayLogicAssemblyPath();
            GameplaySchemaSnapshot peSnap = GameplaySchemaInspectorModel.InspectAssembly(dllPath);
            if (peSnap.Status != GameplaySchemaStatus.Loaded)
            { Console.Error.WriteLine($"PE schema inspection failed: {peSnap.Status} {peSnap.Diagnostic}"); return 1; }

            AssetGuid levelGuid = manifest.TryResolveSceneGuidForSource(Path.Combine(copyRuins, "assets", "scenes", "ruins_level.scene.txt"));
            string sidecarPath = manifest.ResolveSceneComponentsPath(levelGuid);
            var liveEntities = ParseSceneEntityGuidsForTest(Path.Combine(copyRuins, "assets", "scenes", "ruins_level.scene.txt"));

            var session = GameplayComponentsSession.Load(levelGuid, sidecarPath, peSnap);
            EntityGuid cpB = EntityGuid.Parse("21600000-0000-4000-8000-000000000106");
            if (!session.TrySetField(cpB, "RuinsAdventure.GameLogic.CheckpointConfig", "RespawnOffset",
                    GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.0f, 0.2f, 0.0f, 0.0f)), out string? setErr))
            { Console.Error.WriteLine($"TrySetField failed: {setErr}"); return 1; }
            if (!session.TrySave(liveEntities, out var saveDiags, out string? ioErr) || saveDiags.Count > 0 || ioErr is not null)
            { Console.Error.WriteLine($"TrySave failed: {ioErr} diags={saveDiags.Count}"); return 1; }

            // Reopen persistence check.
            var reopened = GameplayComponentsSession.Load(levelGuid, sidecarPath, peSnap);
            float savedY = reopened.GetComponents(cpB).First(c => c.TypeName == "RuinsAdventure.GameLogic.CheckpointConfig").Fields["RespawnOffset"].VectorValue.Y;
            if (MathF.Abs(savedY - 0.2f) > 1e-5f) { Console.Error.WriteLine($"Reopened RespawnOffset.Y={savedY}, expected 0.2"); return 1; }

            // Authoritative CLI check (Atlantis.ComponentsCli) + rebuild manifest + live Vulkan replay verifying shifted respawn target Y=0.25.
            var checkRes = ProjectWorkflowRunner.RunCheckAsync(manifest, cli).GetAwaiter().GetResult();
            if (checkRes.ExitCode != 0 || checkRes.Report is not { Ok: true, IssueCount: 0 })
            { Console.Error.WriteLine($"atlantis_project check failed rc={checkRes.ExitCode}: {checkRes.Error}\n{checkRes.StdOut}\n{checkRes.StdErr}"); return 1; }

            var rebuildRes = ProjectWorkflowRunner.RunBuildAsync(manifest, cli, "Release").GetAwaiter().GetResult();
            if (!rebuildRes.Succeeded) { Console.Error.WriteLine("Post-edit build failed:\n" + rebuildRes.CombinedOutput); return 1; }

            string replayPath = Path.Combine(copyRuins, "replays", "checkpoint_b_fall.atlantis-replay.jsonl");
            var psi = new System.Diagnostics.ProcessStartInfo(cli)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = copyRuins,
            };
            foreach (string a in new[] { "run", "--project", copyRuins, "--config", "Release", "--sdk", Path.GetFullPath(sdkRoot), "--skip-build", "--replay", replayPath, "--save-dir", Path.Combine(tmp, "saves") })
                psi.ArgumentList.Add(a);
            using var proc = System.Diagnostics.Process.Start(psi)!;
            string pOut = proc.StandardOutput.ReadToEnd();
            string pErr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(120_000);
            string combined = pOut + "\n" + pErr;
            if (proc.ExitCode != 0 || !combined.Contains("target=(12.8,0.25,0)", StringComparison.Ordinal) ||
                combined.Contains("VUID-", StringComparison.Ordinal) || combined.Contains("Validation Error", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"Live replay verification failed rc={proc.ExitCode}:\n{combined}");
                return 1;
            }
            Console.WriteLine("0222 E2E PASSED: build -> PE schema -> Editor session edit -> atomic save -> reopen -> atlantis_project check (ok=true, issues=0) -> live Vulkan replay target=(12.8,0.25,0) VVL_HITS=0");
            return 0;
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
