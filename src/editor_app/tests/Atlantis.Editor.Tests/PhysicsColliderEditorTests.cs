using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    // Spec 0350 T7d: Zero-Jolt Editor authoring for all 7 built-in 3D physics components, Undo/Redo,
    // atomic Save/Reload, PhysicsColliderOverlay wireframe-to-model alignment + red invalid-transform highlight,
    // and automated zero-Jolt isolation verification.
    private static void PhysicsColliderEditorChecks(string repoRoot)
    {
        var sceneGuid = AssetGuid.Parse("35000000-0000-4000-8000-000000000001");
        var eBox = EntityGuid.Parse("35000000-0000-4000-8000-000000000010");
        var eSphere = EntityGuid.Parse("35000000-0000-4000-8000-000000000011");
        var eCapsule = EntityGuid.Parse("35000000-0000-4000-8000-000000000012");
        var eMesh = EntityGuid.Parse("35000000-0000-4000-8000-000000000013");
        var eHeightField = EntityGuid.Parse("35000000-0000-4000-8000-000000000014");
        var eTrigger = EntityGuid.Parse("35000000-0000-4000-8000-000000000015");
        var meshAsset = AssetGuid.Parse("35000000-0000-4000-8000-00000000a001");
        var heightMapAsset = AssetGuid.Parse("35000000-0000-4000-8000-00000000a002");

        // 1. Zero-DLL schema availability & exact C11 layout sizes for all 7 P2 3D physics built-in components.
        var noDllSnapshot = new GameplaySchemaSnapshot(
            GameplaySchemaStatus.AssemblyNotBuilt, null, null, null, Array.Empty<GameplayComponentSchema>(), null);
        GameplaySchemaSnapshot merged = GameplaySchemaInspectorModel.MergeWithBuiltIns(noDllSnapshot);
        var byName = merged.Components.ToDictionary(c => c.Name, StringComparer.Ordinal);

        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInPhysicsMaterial3DTypeName, out var sMat) && sMat.SizeBytes == 20,
            "physics3d editor: zero-DLL schema exposes PhysicsMaterial3D (20 B)");
        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, out var sRb) && sRb.SizeBytes == 28 &&
              sRb.Fields.Any(f => f.Name == "Friction" && f.OffsetBytes == 8),
            "physics3d editor: zero-DLL schema exposes flat Rigidbody3D (28 B, Friction@+8)");
        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, out var sBox) && sBox.SizeBytes == 44,
            "physics3d editor: zero-DLL schema exposes BoxCollider3D (44 B)");
        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInSphereCollider3DTypeName, out var sSph) && sSph.SizeBytes == 36,
            "physics3d editor: zero-DLL schema exposes SphereCollider3D (36 B)");
        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInCapsuleCollider3DTypeName, out var sCap) && sCap.SizeBytes == 40,
            "physics3d editor: zero-DLL schema exposes CapsuleCollider3D (40 B)");
        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, out var sMsh) && sMsh.SizeBytes == 56,
            "physics3d editor: zero-DLL schema exposes MeshCollider3D (56 B)");
        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, out var sHf) && sHf.SizeBytes == 68,
            "physics3d editor: zero-DLL schema exposes HeightFieldCollider3D (68 B)");
        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInCharacterController3DTypeName, out var sChar) &&
              sChar.SizeBytes == 72 && sChar.Fields.Any(f => f.Name == "Flags" && f.OffsetBytes == 68),
            "physics3d editor: zero-DLL schema exposes CharacterController3D (72 B, Flags@+68)");
        Check(byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInFixedJoint3DTypeName, out var sFix) && sFix.SizeBytes == 56 &&
              byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, out var sHinge) && sHinge.SizeBytes == 112 &&
              byName.TryGetValue(GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, out var sDist) && sDist.SizeBytes == 68,
            "physics3d p4a editor: zero-DLL schema exposes FixedJoint3D (56 B), HingeJoint3D (112 B), DistanceJoint3D (68 B)");

        Check(GameplayComponentsCodec.IsBuiltInPhysics3DFlag(GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, "AllowSleep") &&
              GameplayComponentsCodec.IsBuiltInPhysics3DFlag(GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, "IsTrigger") &&
              GameplayComponentsCodec.TryGetBuiltInPhysics3DEnumChoices(GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, "MotionType", out var mtChoices) &&
              mtChoices.Length == 3 &&
              GameplayComponentsCodec.TryGetBuiltInPhysics3DEnumChoices(GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, "ShapeMode", out var smChoices) &&
              smChoices.Length == 2 &&
              GameplayComponentsCodec.TryGetBuiltInPhysics3DEnumChoices(GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, "MotorMode", out var mmChoices) &&
              mmChoices.Length == 4 &&
              GameplayComponentsCodec.TryGetBuiltInPhysics3DEnumChoices(GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, "SpringMode", out var spChoices) &&
              spChoices.Length == 3,
            "physics3d editor: typed checkboxes & enum dropdown descriptors registered (incl. MotorMode & SpringMode)");

        // 2. Zero-DLL Inspector Add/Edit/Remove, CombinedUndoRouter Undo/Redo, validation & atomic Save/Reload.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p2_editor_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sidecarPath = Path.Combine(tmpDir, $"{sceneGuid.ToString().ToLowerInvariant()}.components.json");
            var liveEntities = new HashSet<EntityGuid> { eBox, eSphere, eCapsule, eMesh, eHeightField, eTrigger };
            var session = GameplayComponentsSession.Load(sceneGuid, sidecarPath, noDllSnapshot);
            var router = new CombinedUndoRouter();

            Check(session.TryAddComponent(eBox, GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, out _), "physics3d editor: add Rigidbody3D");
            router.RecordGameplayEdit();
            Check(session.TryAddComponent(eBox, GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, out _), "physics3d editor: add BoxCollider3D");
            router.RecordGameplayEdit();
            Check(session.TrySetField(eBox, GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, "LocalCenter",
                GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.0f, 1.0f, 0.0f, 0.0f)), out _),
                "physics3d editor: edit BoxCollider3D.LocalCenter");
            router.RecordGameplayEdit();

            // Undo & Redo via CombinedUndoRouter.
            UndoLane uLane = router.ExecuteUndo(session, () => { }, out string uLabel);
            Check(uLane == UndoLane.GameplayComponents && uLabel.Contains("LocalCenter", StringComparison.Ordinal) &&
                  session.GetComponents(eBox).First(c => c.TypeName == GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName)
                      .Fields["LocalCenter"].VectorValue == Vector4.Zero,
                "physics3d editor: CombinedUndoRouter undoes LocalCenter edit");
            UndoLane rLane = router.ExecuteRedo(session, () => { }, out _);
            Check(rLane == UndoLane.GameplayComponents &&
                  session.GetComponents(eBox).First(c => c.TypeName == GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName)
                      .Fields["LocalCenter"].VectorValue.Y == 1.0f,
                "physics3d editor: CombinedUndoRouter redoes LocalCenter edit");

            // Add remaining 5 built-in 3D physics components.
            Check(session.TryAddComponent(eSphere, GameplaySchemaInspectorModel.BuiltInSphereCollider3DTypeName, out _), "physics3d editor: add SphereCollider3D");
            Check(session.TryAddComponent(eSphere, GameplaySchemaInspectorModel.BuiltInPhysicsMaterial3DTypeName, out _), "physics3d editor: add PhysicsMaterial3D");
            Check(session.TryAddComponent(eCapsule, GameplaySchemaInspectorModel.BuiltInCapsuleCollider3DTypeName, out _), "physics3d editor: add CapsuleCollider3D");
            Check(session.TryAddComponent(eMesh, GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, out _), "physics3d editor: add MeshCollider3D");
            Check(session.TrySetField(eMesh, GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, "SourceMeshAsset",
                GameplayFieldValue.FromAssetGuid(meshAsset), out _), "physics3d editor: assign MeshCollider3D.SourceMeshAsset");
            Check(session.TryAddComponent(eHeightField, GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, out _), "physics3d editor: add HeightFieldCollider3D");
            Check(session.TrySetField(eHeightField, GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, "HeightMapAsset",
                GameplayFieldValue.FromAssetGuid(heightMapAsset), out _), "physics3d editor: assign HeightFieldCollider3D.HeightMapAsset");
            Check(session.TryAddComponent(eTrigger, GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, out _), "physics3d editor: add trigger BoxCollider3D");
            Check(session.TrySetField(eTrigger, GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, "IsTrigger",
                GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 1UL), out _), "physics3d editor: set IsTrigger=1");

            // Negative validation check (BlockSize=9 refused before Save).
            Check(session.TrySetField(eHeightField, GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, "BlockSize",
                GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 9UL), out _), "physics3d editor: set invalid BlockSize=9");
            Check(!session.TrySave(liveEntities, out var badDiags, out _) && badDiags.Any(d => d.Field == "BlockSize"),
                "physics3d editor: invalid BlockSize=9 refuses Save");
            Check(session.TrySetField(eHeightField, GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, "BlockSize",
                GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 2UL), out _), "physics3d editor: restore BlockSize=2");

            // Atomic Save & Reload round-trip.
            Check(session.TrySave(liveEntities, out var saveDiags, out string? ioErr) && saveDiags.Count == 0 && ioErr is null,
                "physics3d editor: atomic Save succeeds for all 7 built-in 3D physics components");
            string savedCanonical = File.ReadAllText(sidecarPath);
            var reloaded = GameplayComponentsSession.Load(sceneGuid, sidecarPath, noDllSnapshot);
            Check(!reloaded.ReadOnlyError && reloaded.Validate(liveEntities).Count == 0 &&
                  GameplayComponentsCodec.WriteCanonicalJson(reloaded.CurrentDocument) == savedCanonical,
                "physics3d editor: Reload matches saved canonical JSON byte-for-byte");

            // 3. Zero-Jolt PhysicsColliderOverlay wireframe alignment for Box/Sphere/Capsule/Mesh(.amesh v4 & v5)/HeightField + red invalid-transform highlight.
            string ameshV4Path = Path.Combine(tmpDir, "ramp_v4.amesh");
            WriteMinimalAmesh(ameshV4Path, schemaVersion: 4u);
            string ameshV5Path = Path.Combine(tmpDir, "ramp_v5.amesh");
            WriteMinimalAmesh(ameshV5Path, schemaVersion: 5u);
            Check(PhysicsColliderOverlay.TryReadAmeshGeometry(ameshV4Path, out var v4Pos, out var v4Idx) && v4Pos.Length == 3 && v4Idx.Length == 3,
                "physics3d editor: zero-Jolt .amesh v4 reader decodes vertices and u16 indices");
            Check(PhysicsColliderOverlay.TryReadAmeshGeometry(ameshV5Path, out var v5Pos, out var v5Idx) && v5Pos.Length == 3 && v5Idx.Length == 3,
                "physics3d editor: zero-Jolt .amesh v5 reader decodes vertices and u32 indices");

            float[] IdentityAt(float x, float y, float z, float sx = 1f, float sy = 1f, float sz = 1f) =>
                [sx, 0, 0, 0, 0, sy, 0, 0, 0, 0, sz, 0, x, y, z, 1];

            var overlayEntities = new List<(PhysicsColliderOverlayEntity, float[])>
            {
                (new(eBox, reloaded.GetComponents(eBox), Selected: true), IdentityAt(2f, 3f, 4f, 2f, 1f, 1f)),
                (new(eSphere, reloaded.GetComponents(eSphere), Selected: false), IdentityAt(-2f, 1f, 0f, 1.5f, 1.5f, 1.5f)),
                (new(eCapsule, reloaded.GetComponents(eCapsule), Selected: false), IdentityAt(0f, 2f, -3f)),
                (new(eMesh, reloaded.GetComponents(eMesh), Selected: false), IdentityAt(5f, 0f, 0f)),
                (new(eHeightField, reloaded.GetComponents(eHeightField), Selected: false), IdentityAt(0f, 0f, 10f)),
                (new(eTrigger, reloaded.GetComponents(eTrigger), Selected: false), IdentityAt(0f, 1f, 0f)),
            };
            PhysicsColliderOverlayBuildResult build = PhysicsColliderOverlay.Build(
                overlayEntities,
                guid => guid == meshAsset ? ameshV4Path : null);
            Check(build.Group is not null && build.ColliderCount == 6 && build.InvalidTransformCount == 0 &&
                  build.SegmentCount > 200 && build.SegmentCount <= PhysicsColliderOverlay.MaxTotalSegments,
                "physics3d editor: PhysicsColliderOverlay builds bounded wireframes for all 6 valid colliders");

            // Verify Box wireframe alignment: world origin (2,3,4), LocalCenter (0,1,0), HalfExtents (0.5,0.5,0.5), scale (2,1,1) -> center (2,4,4), X in [1,3], Y in [3.5,4.5].
            var boxSegs = build.Group!.Segments.Where(s => s.Color == PhysicsColliderOverlay.DynamicColor).ToList();
            Check(boxSegs.Count == 12 &&
                  MathF.Abs(boxSegs.Min(s => MathF.Min(s.A.X, s.B.X)) - 1.0f) < 1e-4f &&
                  MathF.Abs(boxSegs.Max(s => MathF.Max(s.A.X, s.B.X)) - 3.0f) < 1e-4f &&
                  MathF.Abs(boxSegs.Min(s => MathF.Min(s.A.Y, s.B.Y)) - 3.5f) < 1e-4f &&
                  MathF.Abs(boxSegs.Max(s => MathF.Max(s.A.Y, s.B.Y)) - 4.5f) < 1e-4f,
                "physics3d editor: Dynamic BoxCollider3D wireframe aligns with world origin + LocalCenter + non-uniform scale");

            // Verify MeshCollider3D wireframe decoded triangle at offset (5,0,0) -> vertex (5+2, 1, 0) = (7, 1, 0).
            bool meshVertexAligned = build.Group.Segments.Any(s =>
                s.Color == PhysicsColliderOverlay.StaticColor &&
                (Vector3.Distance(s.A, new Vector3(7f, 1f, 0f)) < 1e-4f || Vector3.Distance(s.B, new Vector3(7f, 1f, 0f)) < 1e-4f));
            Check(meshVertexAligned, "physics3d editor: MeshCollider3D wireframe aligns with .amesh vertex geometry");

            // Verify Trigger color-coding.
            Check(build.Group.Segments.Any(s => s.Color == PhysicsColliderOverlay.TriggerColor),
                "physics3d editor: Trigger collider uses distinct TriggerColor");

            // Verify red invalid-transform / non-uniform-sphere / sheared / concave-on-dynamic highlights.
            float[] sheared = [1, 0, 0, 0, 0.5f, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
            float[] nonUniform = IdentityAt(0, 0, 0, 1f, 2f, 1f);
            PhysicsColliderOverlayBuildResult invalidBuild = PhysicsColliderOverlay.Build(
                new (PhysicsColliderOverlayEntity, float[])[]
                {
                    (new(eBox, reloaded.GetComponents(eBox), Selected: false), sheared),
                    (new(eSphere, reloaded.GetComponents(eSphere), Selected: false), nonUniform),
                    (new(eMesh, reloaded.GetComponents(eMesh), Selected: false, AncestorMotionType: 1), IdentityAt(0, 0, 0)),
                });
            Check(invalidBuild.InvalidTransformCount == 3 &&
                  invalidBuild.Group is not null &&
                  invalidBuild.Group.Segments.All(s => s.Color == PhysicsColliderOverlay.InvalidColor),
                "physics3d editor: sheared matrix, non-uniform Sphere, and concave-under-Dynamic highlight in InvalidColor red");

            // 3b. Spec 0354 T8d: Zero-DLL CharacterController3D add/edit/Undo/Redo/Save/Reload & feet-anchored capsule wireframe alignment.
            var eChar = EntityGuid.Parse("35000000-0000-4000-8000-000000000016");
            string charSidecar = Path.Combine(tmpDir, "char_p3.components.json");
            var charSession = GameplayComponentsSession.Load(sceneGuid, charSidecar, noDllSnapshot);
            var charRouter = new CombinedUndoRouter();
            Check(charSession.TryAddComponent(eChar, GameplaySchemaInspectorModel.BuiltInCharacterController3DTypeName, out _),
                "physics3d p3 editor: add CharacterController3D zero-DLL");
            charRouter.RecordGameplayEdit();
            Check(charSession.TrySetField(eChar, GameplaySchemaInspectorModel.BuiltInCharacterController3DTypeName, "Height",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 2.0), out _),
                "physics3d p3 editor: edit CharacterController3D.Height");
            charRouter.RecordGameplayEdit();
            Check(charRouter.ExecuteUndo(charSession, () => { }, out _) == UndoLane.GameplayComponents &&
                  MathF.Abs((float)charSession.GetComponents(eChar)[0].Fields["Height"].FloatValue - 1.80f) < 1e-4f,
                "physics3d p3 editor: Undo restores CharacterController3D.Height=1.80");
            Check(charRouter.ExecuteRedo(charSession, () => { }, out _) == UndoLane.GameplayComponents &&
                  MathF.Abs((float)charSession.GetComponents(eChar)[0].Fields["Height"].FloatValue - 2.0f) < 1e-4f,
                "physics3d p3 editor: Redo restores CharacterController3D.Height=2.0");

            // Invalid Height < 2*(Radius+0.01) refuses Save cleanly.
            Check(charSession.TrySetField(eChar, GameplaySchemaInspectorModel.BuiltInCharacterController3DTypeName, "Height",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.5), out _),
                "physics3d p3 editor: set invalid CharacterController3D.Height=0.5");
            Check(!charSession.TrySave(new HashSet<EntityGuid> { eChar }, out var badCharDiags, out _) &&
                  badCharDiags.Any(d => d.Field == "Height"),
                "physics3d p3 editor: invalid CharacterController3D Height refuses Save");
            Check(charSession.TrySetField(eChar, GameplaySchemaInspectorModel.BuiltInCharacterController3DTypeName, "Height",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.80), out _),
                "physics3d p3 editor: restore CharacterController3D.Height=1.80");
            Check(charSession.TrySave(new HashSet<EntityGuid> { eChar }, out var okCharDiags, out string? charIoErr) &&
                  okCharDiags.Count == 0 && charIoErr is null,
                "physics3d p3 editor: atomic Save succeeds for CharacterController3D");
            var charReloaded = GameplayComponentsSession.Load(sceneGuid, charSidecar, noDllSnapshot);
            Check(!charReloaded.ReadOnlyError && charReloaded.GetComponents(eChar).Count == 1,
                "physics3d p3 editor: Reload preserves CharacterController3D cleanly");

            // Feet-anchored capsule at world (3, 1, -2): Y bounds must match [1.0, 2.80] and X bounds [3 - 0.35, 3 + 0.35].
            PhysicsColliderOverlayBuildResult charOverlay = PhysicsColliderOverlay.Build(
                new (PhysicsColliderOverlayEntity, float[])[]
                {
                    (new(eChar, charReloaded.GetComponents(eChar), Selected: true), IdentityAt(3f, 1f, -2f)),
                });
            Check(charOverlay.Group is not null && charOverlay.ColliderCount == 1 && charOverlay.InvalidTransformCount == 0 &&
                  charOverlay.Group.Segments.All(s => s.Color == PhysicsColliderOverlay.CharacterColor) &&
                  MathF.Abs(charOverlay.Group.Segments.Min(s => MathF.Min(s.A.Y, s.B.Y)) - 1.0f) < 1e-3f &&
                  MathF.Abs(charOverlay.Group.Segments.Max(s => MathF.Max(s.A.Y, s.B.Y)) - 2.80f) < 1e-3f &&
                  MathF.Abs(charOverlay.Group.Segments.Min(s => MathF.Min(s.A.X, s.B.X)) - 2.65f) < 1e-3f &&
                  MathF.Abs(charOverlay.Group.Segments.Max(s => MathF.Max(s.A.X, s.B.X)) - 3.35f) < 1e-3f,
                "physics3d p3 editor: CharacterController3D wireframe aligns feet-anchored capsule bounds [1.0, 2.80]");

            // Non-unit scale or CharacterController3D + Rigidbody3D highlights InvalidColor red.
            var combinedComps = charReloaded.GetComponents(eChar).Concat(reloaded.GetComponents(eBox).Where(c => c.TypeName == GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName)).ToArray();
            PhysicsColliderOverlayBuildResult badCharOverlay = PhysicsColliderOverlay.Build(
                new (PhysicsColliderOverlayEntity, float[])[]
                {
                    (new(eChar, charReloaded.GetComponents(eChar), Selected: false), IdentityAt(0f, 0f, 0f, 2f, 2f, 2f)),
                    (new(eChar, combinedComps, Selected: false), IdentityAt(0f, 0f, 0f)),
                });
            Check(badCharOverlay.InvalidTransformCount == 2 &&
                  badCharOverlay.Group is not null &&
                  badCharOverlay.Group.Segments.All(s => s.Color == PhysicsColliderOverlay.InvalidColor),
                "physics3d p3 editor: non-unit scale and CharacterController3D+Rigidbody3D highlight in InvalidColor red");

            // 3c. Spec 0356 T10d: Zero-DLL FixedJoint3D/HingeJoint3D/DistanceJoint3D add/edit/Undo/Redo/Save/Reload & joint wireframes.
            var eDoor = EntityGuid.Parse("35600000-0000-4000-8000-000000000020");
            var eCrate = EntityGuid.Parse("35600000-0000-4000-8000-000000000021");
            var ePendulum = EntityGuid.Parse("35600000-0000-4000-8000-000000000022");
            var eAnchor = EntityGuid.Parse("35600000-0000-4000-8000-000000000023");
            var jointLiveEntities = new HashSet<EntityGuid> { eDoor, eCrate, ePendulum, eAnchor };
            string jointSidecar = Path.Combine(tmpDir, "joints_p4a.components.json");
            var jointSession = GameplayComponentsSession.Load(sceneGuid, jointSidecar, noDllSnapshot);
            var jointRouter = new CombinedUndoRouter();

            // World-anchored HingeJoint3D door (nil ConnectedEntity allowed by scalar parser and codec).
            Check(GameplayComponentsCodec.TryParseScalarInput(GameplayFieldKind.EntityGuid, "", allowNilEntityGuid: true, out var nilEg, out _) &&
                  nilEg.EntityGuidValue.IsNil &&
                  GameplayComponentsCodec.TryParseScalarInput(GameplayFieldKind.EntityGuid, "00000000-0000-0000-0000-000000000000", allowNilEntityGuid: true, out var nilEg2, out _) &&
                  nilEg2.EntityGuidValue.IsNil,
                "physics3d p4a editor: optional ConnectedEntity accepts empty/nil EntityGuid for static world anchor");
            Check(jointSession.TryAddComponent(eDoor, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, out _),
                "physics3d p4a editor: add HingeJoint3D zero-DLL");
            jointRouter.RecordGameplayEdit();
            Check(jointSession.TrySetField(eDoor, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, "LimitsMinDegrees",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, -5.0), out _),
                "physics3d p4a editor: edit HingeJoint3D.LimitsMinDegrees");
            jointRouter.RecordGameplayEdit();
            Check(jointSession.TrySetField(eDoor, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, "LimitsMaxDegrees",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 95.0), out _),
                "physics3d p4a editor: edit HingeJoint3D.LimitsMaxDegrees");
            jointRouter.RecordGameplayEdit();
            Check(jointSession.TrySetField(eDoor, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, "Flags",
                GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 0x07UL), out _),
                "physics3d p4a editor: enable UseLimits on HingeJoint3D");
            jointRouter.RecordGameplayEdit();

            // Undo/Redo round-trip on HingeJoint3D.Flags.
            Check(jointRouter.ExecuteUndo(jointSession, () => { }, out _) == UndoLane.GameplayComponents &&
                  jointSession.GetComponents(eDoor)[0].Fields["Flags"].UIntValue == 0x03UL,
                "physics3d p4a editor: Undo restores HingeJoint3D.Flags=0x03");
            Check(jointRouter.ExecuteRedo(jointSession, () => { }, out _) == UndoLane.GameplayComponents &&
                  jointSession.GetComponents(eDoor)[0].Fields["Flags"].UIntValue == 0x07UL,
                "physics3d p4a editor: Redo restores HingeJoint3D.Flags=0x07");

            // Add FixedJoint3D (world-anchored breakable latch) & DistanceJoint3D (entity-to-entity damped spring).
            Check(jointSession.TryAddComponent(eCrate, GameplaySchemaInspectorModel.BuiltInFixedJoint3DTypeName, out _),
                "physics3d p4a editor: add FixedJoint3D zero-DLL");
            Check(jointSession.TrySetField(eCrate, GameplaySchemaInspectorModel.BuiltInFixedJoint3DTypeName, "BreakForce",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 80.0), out _),
                "physics3d p4a editor: set FixedJoint3D.BreakForce=80");
            Check(jointSession.TryAddComponent(ePendulum, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, out _),
                "physics3d p4a editor: add DistanceJoint3D zero-DLL");
            Check(jointSession.TrySetField(ePendulum, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, "ConnectedEntity",
                GameplayFieldValue.FromEntityGuid(eAnchor), out _),
                "physics3d p4a editor: set DistanceJoint3D.ConnectedEntity");
            Check(jointSession.TrySetField(ePendulum, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, "SpringFrequency",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 2.5), out _),
                "physics3d p4a editor: set DistanceJoint3D.SpringFrequency=2.5");

            // Negative validation refuses zero LocalAxis before Save.
            Check(jointSession.TrySetField(eDoor, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, "LocalAxis",
                GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, Vector4.Zero), out _),
                "physics3d p4a editor: set invalid zero LocalAxis");
            Check(!jointSession.TrySave(jointLiveEntities, out var badJointDiags, out _) &&
                  badJointDiags.Any(d => d.Field == "LocalAxis"),
                "physics3d p4a editor: zero HingeJoint3D.LocalAxis refuses Save");
            Check(jointSession.TrySetField(eDoor, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, "LocalAxis",
                GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0f, 1f, 0f, 0f)), out _),
                "physics3d p4a editor: restore valid LocalAxis=(0,1,0)");

            // Atomic Save & byte-identical Reload round-trip for all 3 joint types.
            Check(jointSession.TrySave(jointLiveEntities, out var okJointDiags, out string? jointIoErr) &&
                  okJointDiags.Count == 0 && jointIoErr is null,
                "physics3d p4a editor: atomic Save succeeds for Fixed/Hinge/DistanceJoint3D");
            string savedJointJson = File.ReadAllText(jointSidecar);
            var jointReloaded = GameplayComponentsSession.Load(sceneGuid, jointSidecar, noDllSnapshot);
            Check(!jointReloaded.ReadOnlyError && jointReloaded.Validate(jointLiveEntities).Count == 0 &&
                  GameplayComponentsCodec.WriteCanonicalJson(jointReloaded.CurrentDocument) == savedJointJson,
                "physics3d p4a editor: Reload matches saved joint canonical JSON byte-for-byte");

            // Joint wireframes: Hinge axis (JointAxisColor) + limit arc (JointColor), Fixed crosshair, Distance coil.
            PhysicsColliderOverlayBuildResult jointOverlay = PhysicsColliderOverlay.Build(
                new (PhysicsColliderOverlayEntity, float[])[]
                {
                    (new(eDoor, jointReloaded.GetComponents(eDoor), Selected: true), IdentityAt(0f, 1f, -2f)),
                    (new(eCrate, jointReloaded.GetComponents(eCrate), Selected: false), IdentityAt(2f, 2f, 0f)),
                    (new(ePendulum, jointReloaded.GetComponents(ePendulum), Selected: false), IdentityAt(-2f, 1f, 0f)),
                    (new(eAnchor, Array.Empty<GameplayComponentData>(), Selected: false), IdentityAt(-2f, 3f, 0f)),
                });
            Check(jointOverlay.Group is not null && jointOverlay.ColliderCount == 3 && jointOverlay.InvalidTransformCount == 0 &&
                  jointOverlay.Group.Segments.Any(s => s.Color == PhysicsColliderOverlay.JointColor) &&
                  jointOverlay.Group.Segments.Any(s => s.Color == PhysicsColliderOverlay.JointAxisColor) &&
                  jointOverlay.SegmentCount > 30,
                "physics3d p4a editor: PhysicsColliderOverlay renders Fixed/Hinge/Distance wireframes + Hinge axis & limit arc");

            // Invalid self-linked DistanceJoint3D highlights in InvalidColor red.
            Check(jointSession.TrySetField(ePendulum, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, "ConnectedEntity",
                GameplayFieldValue.FromEntityGuid(ePendulum), out _),
                "physics3d p4a editor: set self-linked ConnectedEntity for overlay check");
            PhysicsColliderOverlayBuildResult badJointOverlay = PhysicsColliderOverlay.Build(
                new (PhysicsColliderOverlayEntity, float[])[]
                {
                    (new(ePendulum, jointSession.GetComponents(ePendulum), Selected: false), IdentityAt(-2f, 1f, 0f)),
                });
            Check(badJointOverlay.InvalidTransformCount == 1 && badJointOverlay.Group is not null &&
                  badJointOverlay.Group.Segments.All(s => s.Color == PhysicsColliderOverlay.InvalidColor),
                "physics3d p4a editor: self-linked joint highlights in InvalidColor red");

            // 3d. P4-B T11d: Zero-DLL VehicleChassis3D & VehicleWheel3D Add/Edit/Undo/Redo/Save/Reload & vehicle overlay wireframes.
            EntityGuid eCar = EntityGuid.Parse("35900000-0000-4000-8000-000000000101");
            EntityGuid eWheelFL = EntityGuid.Parse("35900000-0000-4000-8000-000000000102");
            var vehLiveEntities = new HashSet<EntityGuid> { eCar, eWheelFL };
            string vehSidecar = Path.Combine(tmpDir, "vehicle_p4b.components.json");
            var vehSession = GameplayComponentsSession.Load(sceneGuid, vehSidecar, noDllSnapshot);

            Check(vehSession.TryAddComponent(eCar, GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, out _) &&
                  vehSession.TryAddComponent(eCar, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, out _) &&
                  vehSession.TryAddComponent(eWheelFL, GameplaySchemaInspectorModel.BuiltInVehicleWheel3DTypeName, out _),
                "physics3d p4b editor: zero-DLL Add VehicleChassis3D & VehicleWheel3D succeeds");

            Check(GameplayComponentsCodec.TryGetBuiltInPhysics3DEnumChoices(
                      GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, "DriveMode", out var dmChoices) && dmChoices.Length == 3 &&
                  GameplayComponentsCodec.TryGetBuiltInPhysics3DEnumChoices(
                      GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, "CollisionTesterKind", out var ctChoices) && ctChoices.Length == 3 &&
                  GameplayComponentsCodec.TryGetBuiltInPhysics3DEnumChoices(
                      GameplaySchemaInspectorModel.BuiltInVehicleWheel3DTypeName, "WheelSide", out var wsChoices) && wsChoices.Length == 2,
                "physics3d p4b editor: enum choices registered for DriveMode, CollisionTesterKind, WheelSide");

            // Undo/Redo field edit round-trip.
            Check(vehSession.TrySetField(eCar, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, "EngineMaxTorque",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 720.0), out _),
                "physics3d p4b editor: edit EngineMaxTorque to 720");
            Check(vehSession.Undo(out _) && vehSession.Redo(out _), "physics3d p4b editor: Undo/Redo on VehicleChassis3D succeeds");

            // Invalid EngineMaxRpm <= EngineMinRpm & invalid negative wheel radius refuse Save.
            Check(vehSession.TrySetField(eCar, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, "EngineMaxRpm",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 800.0), out _),
                "physics3d p4b editor: stage invalid EngineMaxRpm < EngineMinRpm");
            Check(!vehSession.TrySave(vehLiveEntities, out var badVehDiags, out _) &&
                  badVehDiags.Any(d => d.Field == "EngineMaxRpm"),
                "physics3d p4b editor: EngineMaxRpm <= EngineMinRpm refuses Save");
            Check(vehSession.TrySetField(eCar, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, "EngineMaxRpm",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 6500.0), out _),
                "physics3d p4b editor: restore valid EngineMaxRpm");

            Check(vehSession.TrySave(vehLiveEntities, out var okVehDiags, out string? vehIoErr) &&
                  okVehDiags.Count == 0 && vehIoErr is null,
                "physics3d p4b editor: atomic Save succeeds for VehicleChassis3D & VehicleWheel3D");
            string savedVehJson = File.ReadAllText(vehSidecar);
            var vehReloaded = GameplayComponentsSession.Load(sceneGuid, vehSidecar, noDllSnapshot);
            Check(!vehReloaded.ReadOnlyError && vehReloaded.Validate(vehLiveEntities).Count == 0 &&
                  GameplayComponentsCodec.WriteCanonicalJson(vehReloaded.CurrentDocument) == savedVehJson,
                "physics3d p4b editor: Reload matches saved vehicle canonical JSON byte-for-byte");

            PhysicsColliderOverlayBuildResult vehOverlay = PhysicsColliderOverlay.Build(
                new (PhysicsColliderOverlayEntity, float[])[]
                {
                    (new(eCar, vehReloaded.GetComponents(eCar), Selected: true), IdentityAt(0f, 1f, 0f)),
                    (new(eWheelFL, vehReloaded.GetComponents(eWheelFL), Selected: false), IdentityAt(-0.95f, 0.85f, 1.45f)),
                });
            Check(vehOverlay.Group is not null && vehOverlay.ColliderCount == 2 && vehOverlay.InvalidTransformCount == 0 &&
                  vehOverlay.Group.Segments.Any(s => s.Color == PhysicsColliderOverlay.VehicleColor) &&
                  vehOverlay.Group.Segments.Any(s => s.Color == PhysicsColliderOverlay.VehicleStrutColor) &&
                  vehOverlay.SegmentCount > 45,
                "physics3d p4b editor: PhysicsColliderOverlay renders chassis heading & wheel suspension/tire wireframes");

            // Invalid negative wheel radius highlights in InvalidColor red.
            Check(vehSession.TrySetField(eWheelFL, GameplaySchemaInspectorModel.BuiltInVehicleWheel3DTypeName, "Radius",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, -0.2f), out _),
                "physics3d p4b editor: set negative wheel Radius");
            PhysicsColliderOverlayBuildResult badVehOverlay = PhysicsColliderOverlay.Build(
                new (PhysicsColliderOverlayEntity, float[])[]
                {
                    (new(eWheelFL, vehSession.GetComponents(eWheelFL), Selected: false), IdentityAt(-0.95f, 0.85f, 1.45f)),
                });
            Check(badVehOverlay.InvalidTransformCount == 1 && badVehOverlay.Group is not null &&
                  badVehOverlay.Group.Segments.All(s => s.Color == PhysicsColliderOverlay.InvalidColor),
                "physics3d p4b editor: invalid wheel highlights in InvalidColor red");

            // 4. Zero-Jolt isolation scan on Editor assemblies & source directories.
            Assembly modelAsm = typeof(PhysicsColliderOverlay).Assembly;
            bool hasJoltRef = modelAsm.GetReferencedAssemblies().Any(a =>
                (a.Name ?? "").Contains("Jolt", StringComparison.OrdinalIgnoreCase) ||
                (a.Name ?? "").Contains("Physics", StringComparison.OrdinalIgnoreCase));
            Check(!hasJoltRef, "physics3d editor: Atlantis.Editor.Model references zero Jolt/Physics assemblies");

            string editorModelDir = Path.Combine(repoRoot, "src", "editor_app", "Atlantis.Editor.Model");
            string editorAppDir = Path.Combine(repoRoot, "src", "editor_app", "Atlantis.Editor");
            bool forbiddenNativeFound = false;
            foreach (string dir in new[] { editorModelDir, editorAppDir })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (string cs in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
                {
                    string text = File.ReadAllText(cs);
                    if (text.Contains("atlantis_physics_", StringComparison.Ordinal) ||
                        text.Contains("Jolt::", StringComparison.Ordinal))
                    {
                        forbiddenNativeFound = true;
                    }
                }
            }
            Check(!forbiddenNativeFound, "physics3d editor: zero atlantis_physics_* or Jolt references in Editor source tree");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void WriteMinimalAmesh(string path, uint schemaVersion)
    {
        // 40-byte header + 3 x 60-byte vertices + 3 indices (u16 for v4, u32 for v5).
        int idxBytes = schemaVersion == 5u ? 12 : 6;
        byte[] buf = new byte[40 + 3 * 60 + idxBytes];
        buf[0] = (byte)'A'; buf[1] = (byte)'T'; buf[2] = (byte)'L'; buf[3] = (byte)'M';
        buf[4] = (byte)'E'; buf[5] = (byte)'S'; buf[6] = (byte)'H'; buf[7] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), schemaVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 60u);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), 40u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), 40u + 3u * 60u);

        Vector3[] verts = [new(0f, 0f, 0f), new(2f, 1f, 0f), new(0f, 0f, 2f)];
        for (int i = 0; i < 3; ++i)
        {
            int off = 40 + i * 60;
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off, 4), verts[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off + 4, 4), verts[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off + 8, 4), verts[i].Z);
        }
        int idxOff = 40 + 3 * 60;
        if (schemaVersion == 5u)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(idxOff, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(idxOff + 4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(idxOff + 8, 4), 2u);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(idxOff, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(idxOff + 2, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(idxOff + 4, 2), 2);
        }
        File.WriteAllBytes(path, buf);
    }
}
