using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Serialization;

namespace Content.Shared.Mapping;

[Flags]
[Serializable, NetSerializable]
public enum MappingNetworkOverlayFlags : byte
{
    None = 0,
    Power = 1 << 0,
    Atmos = 1 << 1,
    Router = 1 << 2,
}

[Serializable, NetSerializable]
public enum MappingPowerVoltage : byte
{
    HV,
    MV,
    LV,
}

[Serializable, NetSerializable]
public sealed class MappingNetworkOverlayToggleEvent : EntityEventArgs
{
    public MappingNetworkOverlayFlags Flags { get; }

    public MappingNetworkOverlayToggleEvent(MappingNetworkOverlayFlags flags)
    {
        Flags = flags;
    }
}

[Serializable, NetSerializable]
public sealed class MappingPowerNetData
{
    public int NetId;
    public MappingPowerVoltage Voltage;
    public float MaxSupplyW;
    public float CurrentSupplyW;
    public float ConsumptionW;
    public Vector2 LabelWorldPosition;
    public List<Vector2> NodeWorldPositions = new();
}

[Serializable, NetSerializable]
public sealed class MappingAtmosNetData
{
    public int NetId;
    public int ScrubberCount;
    public int VentCount;
    public Vector2 LabelWorldPosition;
    public List<Vector2> PipeWorldPositions = new();
    public List<Vector2> VentWorldPositions = new();
    public List<Vector2> ScrubberWorldPositions = new();
}

[Serializable, NetSerializable]
public sealed class MappingRouterNodeData
{
    public int NetworkId;
    public string Label = string.Empty;
    public Vector2 WorldPosition;
    public float Range;
    public bool Operational;
    public int CachedDeviceCount;
}

[Serializable, NetSerializable]
public sealed class MappingRouterLinkData
{
    public int NetworkId;
    public Vector2 FromWorld;
    public Vector2 ToWorld;
}

[Serializable, NetSerializable]
public sealed class MappingNetworkOverlaySnapshotEvent : EntityEventArgs
{
    public MapId MapId;
    public MappingNetworkOverlayFlags ActiveFlags;

    public List<MappingPowerNetData> PowerNets = new();
    public float TotalPowerMaxSupplyW;
    public float TotalPowerConsumptionW;

    public List<MappingAtmosNetData> AtmosNets = new();
    public int TotalAtmosScrubbers;
    public int TotalAtmosVents;

    public List<MappingRouterNodeData> Routers = new();
    public List<MappingRouterLinkData> RouterLinks = new();
    public int TotalRouterNetworks;
}
