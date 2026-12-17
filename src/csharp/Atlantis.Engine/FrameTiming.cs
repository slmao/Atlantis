using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Atlantis.Engine;

// Three-way frame timing attribution summary (managed / C ABI boundary / native Vulkan, Spec 0207 R5).
public readonly record struct FrameTimingSummary(
    ulong Frames,
    ulong FixedTicks,
    double ManagedTickMs,
    double ManagedUpdateMs,
    double BoundaryMs,
    long BoundaryCrossings,
    double NativeFrameMs,
    long TotalAllocatedBytes)
{
    public const string SchemaId = "atlantis.game_timing/1";

    public string ToJson()
    {
        static string F(double v) => v.ToString("F4", CultureInfo.InvariantCulture);
        return $"{{\"schema\":\"{SchemaId}\",\"frames\":{Frames},\"fixedTicks\":{FixedTicks}," +
               $"\"managedTickMs\":{F(ManagedTickMs)},\"managedUpdateMs\":{F(ManagedUpdateMs)}," +
               $"\"boundaryMs\":{F(BoundaryMs)},\"boundaryCrossings\":{BoundaryCrossings}," +
               $"\"nativeFrameMs\":{F(NativeFrameMs)},\"totalAllocatedBytes\":{TotalAllocatedBytes}}}\n";
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.tmp.{Environment.ProcessId}";
        File.WriteAllText(tmp, ToJson(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }
}
