using System;
using System.IO;

namespace Atlantis.Ui.Tests;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: Atlantis.Ui.Tests <ui-codec-schema|ui-session-concurrency|ui-session-atomicity|ui-loopback-cli> [--fixtures <dir>] [--cli-dll <path>]");
            return 2;
        }

        string suite = args[0];
        string fixturesDir = GetOption(args, "--fixtures") ?? Path.Combine(AppContext.BaseDirectory, "Fixtures");
        string? cliDll = GetOption(args, "--cli-dll");
        try
        {
            switch (suite)
            {
                case "ui-codec-schema":
                    CodecAndSchemaTests.Run(fixturesDir);
                    break;
                case "ui-session-concurrency":
                    SessionConcurrencyTests.RunConcurrencyAndUndo(fixturesDir);
                    break;
                case "ui-session-atomicity":
                    SessionConcurrencyTests.RunAtomicityLocksAndSave(fixturesDir);
                    break;
                case "ui-loopback-cli":
                    LoopbackAndCliTests.Run(fixturesDir, cliDll);
                    break;
                case "ui-layout-cjk-input":
                    LayoutCjkInputTests.Run();
                    break;
                case "ui-components-themes-bindings":
                    ComponentsThemesBindingsTests.Run();
                    break;
                case "ui-ai-preview-repair":
                    AiPreviewRepairTests.Run(fixturesDir, cliDll);
                    break;
                case "ui-animations-virtual-list":
                    AnimationsAndVirtualListTests.Run();
                    break;
                case "ui-m7-stability":
                    M7ProductionStabilityTests.Run(fixturesDir, cliDll);
                    UiM81WidgetsTests.Run(fixturesDir);
                    UiM82ResponsiveLayoutTests.Run(fixturesDir);
                    UiM83ComponentsAndStatesTests.Run(fixturesDir);
                    UiM84OverlaysAndFocusTests.Run(fixturesDir);
                    UiM85TransitionsAndTimelinesTests.Run(fixturesDir);
                    UiM86ComplexInputTests.Run(fixturesDir);
                    UiM9RpgInventoryTests.Run(fixturesDir);
                    UiM10EfficiencyTests.Run(fixturesDir);
                    UiM10RBatchATests.Run(fixturesDir);
                    UiM10RBatchBTests.Run(fixturesDir, cliDll);
                    UiM10RBatchCTests.Run(fixturesDir);
                    break;
                case "ui-m81-widgets":
                    UiM81WidgetsTests.Run(fixturesDir);
                    break;
                case "ui-m82-layout":
                    UiM82ResponsiveLayoutTests.Run(fixturesDir);
                    break;
                case "ui-m83-components":
                    UiM83ComponentsAndStatesTests.Run(fixturesDir);
                    break;
                case "ui-m84-overlays":
                    UiM84OverlaysAndFocusTests.Run(fixturesDir);
                    break;
                case "ui-m85-transitions":
                    UiM85TransitionsAndTimelinesTests.Run(fixturesDir);
                    break;
                case "ui-m86-complex-input":
                    UiM86ComplexInputTests.Run(fixturesDir);
                    break;
                case "ui-m9-rpg-inventory":
                    UiM9RpgInventoryTests.Run(fixturesDir);
                    break;
                case "ui-m10-efficiency":
                    UiM10EfficiencyTests.Run(fixturesDir);
                    break;
                case "ui-m10r-batch-a":
                    UiM10RBatchATests.Run(fixturesDir);
                    break;
                case "ui-m10r-batch-b":
                    UiM10RBatchBTests.Run(fixturesDir, cliDll);
                    break;
                case "ui-m10r-batch-c":
                    UiM10RBatchCTests.Run(fixturesDir);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown suite '{suite}'.");
                    return 2;
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL {suite}: {ex}");
            return 1;
        }
    }

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 1; i + 1 < args.Length; ++i)
            if (args[i] == name) return args[i + 1];
        return null;
    }
}
