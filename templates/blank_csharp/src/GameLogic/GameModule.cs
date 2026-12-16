using Atlantis.Gameplay;

namespace BlankProject.GameLogic;

// Pure managed gameplay assembly (zero P/Invoke, preserving ADR 0243 iOS hot-update readiness).
public static class GameModule
{
    public static readonly EntityGuid CubeEntity =
        EntityGuid.Parse("20300000-0000-4000-8000-000000000102");

    public static string Describe() =>
        $"BlankProject GameLogic targeting entity {CubeEntity}";
}
