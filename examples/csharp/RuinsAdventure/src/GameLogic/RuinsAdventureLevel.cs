using Atlantis.Gameplay;

namespace RuinsAdventure.GameLogic;

// Static catalog GUIDs and trigger tag mapping for Ruins Adventure (Spec 0216 R1, Spec 0221 R4).
public static class RuinsAdventureLevel
{
    public const string SaveSlotName = "ruins";
    public const string HeroAnimationBindingId = "ruins_hero_visual";
    public const string GuardianAnimationBindingId = "ruins_guardian_visual";
    public const string HeroRightHandSocket = "RightHandSocket";
    public const string VfxCrystalPickupId = "fx.ruins.crystal_pickup";
    public const string VfxCheckpointActivateId = "fx.ruins.checkpoint_activate";
    public const string VfxPlayerTrailId = "fx.ruins.player_trail";
    public const string VfxHazardRespawnId = "fx.ruins.hazard_respawn";
    public const string VfxVictoryFireworksId = "fx.ruins.victory_fireworks";
    public const string VfxFootstepDustId = "fx.ruins.footstep_dust";
    public const int FootstepEventId = 1001;
    public const int TotalCrystals = 10;
    public const float CrystalY = 0.85f;
    public const float GateClosedY = 1.5f;
    public const float GateOpenY = 4.6f;
    public const float GateOpenDurationSeconds = 0.6f;

    public const uint TriggerTagCheckpoint = 1u;
    public const uint TriggerTagCrystal = 2u;
    public const uint TriggerTagHazard = 3u;
    public const uint TriggerTagExit = 4u;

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
    public static readonly EntityGuid PlayerVisualEntity = EntityGuid.Parse("21600000-0000-4000-8000-00000000010b");
    public static readonly EntityGuid PlayerPropEntity = EntityGuid.Parse("21600000-0000-4000-8000-00000000010c");
    public static readonly EntityGuid GuardianVisualEntity = EntityGuid.Parse("21600000-0000-4000-8000-00000000010d");
    public static readonly EntityGuid CameraEntity = EntityGuid.Parse("21600000-0000-4000-8000-00000000010a");

    public static readonly EntityGuid HazardTriggerEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000301");
    public static readonly EntityGuid ExitTriggerEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000302");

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

    public static string ResolveTriggerTag(uint tagId) => tagId switch
    {
        TriggerTagCheckpoint => "Checkpoint",
        TriggerTagCrystal => "Crystal",
        TriggerTagHazard => "Hazard",
        TriggerTagExit => "Exit",
        _ => string.Empty,
    };
}
