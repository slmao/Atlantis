using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace RuinsAdventure.GameLogic;

// Static catalog GUIDs, geometry bounds, and physics layout for Ruins Adventure (Spec 0216 R1).
public static class RuinsAdventureLevel
{
    public const string SaveSlotName = "ruins";
    public const int TotalCrystals = 10;
    public const float HiddenCrystalY = -1000.0f;
    public const float GateClosedY = 1.5f;
    public const float GateOpenY = 4.6f;
    public const float GateOpenDurationSeconds = 0.6f;

    public static readonly AssetGuid TitleSceneGuid = AssetGuid.Parse("21600000-0000-4000-8000-000000000001");
    public static readonly AssetGuid RuinsLevelSceneGuid = AssetGuid.Parse("21600000-0000-4000-8000-000000000002");

    public static readonly EntityGuid StartBridgeEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000101");
    public static readonly EntityGuid CrystalPlazaEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000102");
    public static readonly EntityGuid UpperRuinsEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000103");
    public static readonly EntityGuid SanctuaryExitEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000104");
    public static readonly EntityGuid CheckpointAEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000105");
    public static readonly EntityGuid CheckpointBEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000106");
    public static readonly EntityGuid ExitGateEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000107");
    public static readonly EntityGuid PlayerEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000108");
    public static readonly EntityGuid CameraEntity = EntityGuid.Parse("21600000-0000-4000-8000-00000000010a");

    public static readonly EntityGuid HazardTriggerEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000301");
    public static readonly EntityGuid ExitTriggerEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000302");

    public static readonly Vector3 CheckpointAPosition = new(-2.5f, 0.0f, 0.0f);
    public static readonly Vector3 CheckpointBPosition = new(12.8f, 0.0f, 0.0f);

    public static readonly EntityGuid[] CrystalEntities =
    {
        EntityGuid.Parse("21600000-0000-4000-8000-000000000201"),
        EntityGuid.Parse("21600000-0000-4000-8000-000000000202"),
        EntityGuid.Parse("21600000-0000-4000-8000-000000000203"),
        EntityGuid.Parse("21600000-0000-4000-8000-000000000204"),
        EntityGuid.Parse("21600000-0000-4000-8000-000000000205"),
        EntityGuid.Parse("21600000-0000-4000-8000-000000000206"),
        EntityGuid.Parse("21600000-0000-4000-8000-000000000207"),
        EntityGuid.Parse("21600000-0000-4000-8000-000000000208"),
        EntityGuid.Parse("21600000-0000-4000-8000-000000000209"),
        EntityGuid.Parse("21600000-0000-4000-8000-00000000020a"),
    };

    public static readonly float[] CrystalX =
    {
        3.8f, 6.2f, 8.6f, 11.0f,
        18.0f, 20.4f, 22.8f, 25.2f,
        32.0f, 34.4f,
    };

    public static void BuildPhysics(PhysicsWorld physics)
    {
        physics.Clear();
        // Four platforms along +X separated by 2.2 m, 2.2 m, and 2.0 m jump gaps; top at y = 0.0.
        physics.AddStaticBox(StartBridgeEntity, new Aabb(new Vector3(-4.0f, -0.5f, -1.5f), new Vector3(0.0f, 0.0f, 1.5f)));
        physics.AddStaticBox(CrystalPlazaEntity, new Aabb(new Vector3(2.2f, -0.5f, -1.5f), new Vector3(14.2f, 0.0f, 1.5f)));
        physics.AddStaticBox(UpperRuinsEntity, new Aabb(new Vector3(16.4f, -0.5f, -1.5f), new Vector3(28.4f, 0.0f, 1.5f)));
        physics.AddStaticBox(SanctuaryExitEntity, new Aabb(new Vector3(30.4f, -0.5f, -1.5f), new Vector3(40.4f, 0.0f, 1.5f)));

        physics.AddTriggerBox(CheckpointAEntity, new Aabb(new Vector3(-3.1f, 0.0f, -0.9f), new Vector3(-1.9f, 2.0f, 0.9f)), tag: "Checkpoint");
        physics.AddTriggerBox(CheckpointBEntity, new Aabb(new Vector3(12.2f, 0.0f, -0.9f), new Vector3(13.4f, 2.0f, 0.9f)), tag: "Checkpoint");
        physics.AddTriggerBox(HazardTriggerEntity, new Aabb(new Vector3(-20.0f, -20.0f, -20.0f), new Vector3(60.0f, -2.5f, 20.0f)), tag: "Hazard");
        physics.AddTriggerBox(ExitTriggerEntity, new Aabb(new Vector3(37.0f, 0.0f, -1.2f), new Vector3(39.2f, 2.4f, 1.2f)), tag: "Exit");

        for (int i = 0; i < TotalCrystals; ++i)
        {
            float cx = CrystalX[i];
            physics.AddTriggerBox(CrystalEntities[i], new Aabb(new Vector3(cx - 0.55f, 0.0f, -0.7f), new Vector3(cx + 0.55f, 1.8f, 0.7f)), tag: "Crystal");
        }
    }
}
