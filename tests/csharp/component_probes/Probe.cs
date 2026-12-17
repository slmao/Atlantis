using System.Numerics;
using System.Runtime.InteropServices;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace ComponentProbes;

#if PROBE_NON_PARTIAL
[AtlantisComponent]
public struct BadNonPartial // probe: PROBE_NON_PARTIAL
{
    public int Value;
}
#endif

#if PROBE_STRING_FIELD
[AtlantisComponent]
public partial struct BadStringField
{
    public string Name; // probe: PROBE_STRING_FIELD
}
#endif

#if PROBE_BOOL_FIELD
[AtlantisComponent]
public partial struct BadBoolField
{
    public bool Active; // probe: PROBE_BOOL_FIELD
}
#endif

#if PROBE_EMPTY_STRUCT
[AtlantisComponent]
public partial struct BadEmptyStruct // probe: PROBE_EMPTY_STRUCT
{
}
#endif

#if PROBE_AUTO_LAYOUT
[AtlantisComponent]
[StructLayout(LayoutKind.Auto)]
public partial struct BadAutoLayout // probe: PROBE_AUTO_LAYOUT
{
    public int Value;
}
#endif

#if PROBE_VALID_TWIN
[AtlantisComponent]
public partial struct ValidComponentTwin // probe: PROBE_VALID_TWIN
{
    public Vector3 Position;
    public EntityGuid Owner;
    public int Health;
    public byte Alive;
}

public static class ValidTwinHarness
{
    public static string Check()
    {
        Atlantis.Generated.AtlantisGeneratedComponents.VerifyAllLayouts();
        return Atlantis.Generated.AtlantisGeneratedComponents.ExportSchemaJson();
    }
}
#endif
