using System;
using BlankProject.GameLogic;

namespace BlankProject.Launcher;

// Thin managed host entrypoint; Spec 0204 wires local Atlantis.Engine loop here.
public static class Program
{
    public static int Main(string[] args)
    {
        Console.WriteLine(GameModule.Describe());
        return 0;
    }
}
