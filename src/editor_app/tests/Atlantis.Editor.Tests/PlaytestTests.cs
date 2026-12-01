using System;
using System.Numerics;
using Atlantis.Editor.Model;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void PlaytestNavigationChecks()
    {
        CameraLens lens = new(1.1f, 0.2f, 300f);
        float[] rolledAndScaled = [0, 2, 0, 0, -2, 0, 0, 0, 0, 0, 3, 0, 3, 2, 4, 1];
        CameraPose source = new(rolledAndScaled, lens);
        PlaytestNavigation navigation = PlaytestNavigation.Start(source)!;
        CameraPose start = navigation.Pose();
        Check(start.Lens == lens && start.WorldMatrix[0] == 1 && start.WorldMatrix[5] == 1 &&
              start.WorldMatrix[10] == 1 && Eye(start) == new Vector3(3, 2, 4),
            "playtest starts at the camera eye with its lens and a roll-free unit basis");
        Check(!navigation.Advance(0.05f) && !navigation.Look(0, 0), "playtest idles without a pose change");

        navigation.SetMovement(PlaytestNavigation.Movement.Forward, true);
        navigation.SetMovement(PlaytestNavigation.Movement.Forward, true);
        Check(!navigation.Advance(float.PositiveInfinity) && !navigation.Advance(-1),
            "playtest ignores invalid elapsed samples");
        Check(navigation.Advance(1) && Vector3.Distance(Eye(navigation.Pose()), new(3, 2, 3.9f)) < 1e-5f,
            "playtest caps a stalled or repeated key sample to 50 ms");
        navigation.SetMovement(PlaytestNavigation.Movement.Backward, true);
        Check(!navigation.Advance(0.05f), "playtest opposing keys cancel");
        navigation.SetMovement(PlaytestNavigation.Movement.Backward, false);
        navigation.SetMovement(PlaytestNavigation.Movement.Right, true);
        Vector3 before = Eye(navigation.Pose());
        Check(navigation.Advance(0.05f) && MathF.Abs(Vector3.Distance(before, Eye(navigation.Pose())) - 0.1f) < 1e-5f,
            "playtest diagonal motion has the same speed");
        navigation.Look(360, -4000);
        CameraPose aimed = navigation.Pose();
        Check(MathF.Abs(-aimed.WorldMatrix[9] - MathF.Sin(EditorCamera.MaxPitchRadians)) < 1e-5f,
            "playtest uses the shared pitch limit");
        Check(navigation.Advance(0.05f) && Eye(navigation.Pose()).Y == 2,
            "playtest keeps the start eye height while looking up");
        navigation.ReleaseInput();
        Check(!navigation.Advance(0.05f), "playtest capture release clears held keys");
        Check(Eye(PlaytestNavigation.Start(source)!.Pose()) == Eye(start) && rolledAndScaled[1] == 2,
            "a later Play starts from the source and the walk leaves the source untouched");
        float[] invalid = (float[])rolledAndScaled.Clone();
        invalid[9] = 1;
        invalid[10] = 0;
        Check(PlaytestNavigation.Start(new(invalid, lens)) is null, "playtest refuses an indeterminate horizontal heading");
        Check(PlaytestNavigation.Start(new(rolledAndScaled, lens with { FarZ = float.NaN })) is null,
            "playtest refuses a nonfinite lens");

        static Vector3 Eye(CameraPose pose) => new(pose.WorldMatrix[12], pose.WorldMatrix[13], pose.WorldMatrix[14]);
    }
}
