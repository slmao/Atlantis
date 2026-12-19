using Atlantis.Gameplay;

namespace TimedRacing.GameLogic;

// Catalog GUIDs and trigger tag mapping for Timed Racing (Spec 0226 R1).
public static class TimedRacingLevel
{
    public const string SaveSlotName = "best_lap";
    public const int TotalCheckpoints = 4;

    public const uint TriggerTagCheckpoint = 1u;
    public const uint TriggerTagFinish = 2u;
    public const uint TriggerTagBoost = 3u;

    public static readonly AssetGuid TitleSceneGuid = AssetGuid.Parse("22600000-0000-4000-8000-000000000001");
    public static readonly AssetGuid CircuitSceneGuid = AssetGuid.Parse("22600000-0000-4000-8000-000000000002");

    public static readonly EntityGuid StartPadEntity = EntityGuid.Parse("22600000-0000-4000-8000-00000000010a");
    public static readonly EntityGuid RacerEntity = EntityGuid.Parse("22600000-0000-4000-8000-00000000010b");
    public static readonly EntityGuid CameraEntity = EntityGuid.Parse("22600000-0000-4000-8000-00000000010d");

    public static string ResolveTriggerTag(uint tagId) => tagId switch
    {
        TriggerTagCheckpoint => "Checkpoint",
        TriggerTagFinish => "Finish",
        TriggerTagBoost => "Boost",
        _ => string.Empty,
    };
}
