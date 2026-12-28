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
    Machines = 1 << 3,
}

[Flags]
[Serializable, NetSerializable]
public enum MappingMachineCategoryFlags : byte
{
    None = 0,
    Power = 1 << 0,
    Atmos = 1 << 1,
    DoorLock = 1 << 2,
    Light = 1 << 3,
    Conveyor = 1 << 4,
    Other = 1 << 5,
}

[Serializable, NetSerializable]
public enum MappingMachineFieldKind : byte
{
    Float = 0,
    Bool = 1,
    String = 2,
    ColorHex = 3,
    Enum = 4,
}

[Serializable, NetSerializable]
public sealed class MappingMachineNodeData
{
    public NetEntity Entity;
    public string Name = string.Empty;
    public Vector2 WorldPosition;
    public MappingMachineCategoryFlags Categories;
}

[Serializable, NetSerializable]
public sealed class MappingMachineFieldEntry
{
    public string Section = string.Empty;
    public string Key = string.Empty;
    public string Label = string.Empty;
    public MappingMachineFieldKind Kind;
    public float FloatValue;
    public bool BoolValue;
    public string StringValue = string.Empty;
    public List<string>? EnumOptions;
}

[Serializable, NetSerializable]
public sealed class MappingMachineFieldUpdate
{
    public string Key = string.Empty;
    public MappingMachineFieldKind Kind;
    public float FloatValue;
    public bool BoolValue;
    public string StringValue = string.Empty;
}

[Serializable, NetSerializable]
public sealed class MappingInspectMachineEvent : EntityEventArgs
{
    public NetEntity Entity { get; }

    public MappingInspectMachineEvent(NetEntity entity)
    {
        Entity = entity;
    }
}

[Serializable, NetSerializable]
public sealed class MappingMachineInspectDataEvent : EntityEventArgs
{
    public NetEntity Entity;
    public string Name = string.Empty;
    public string PrototypeId = string.Empty;
    public List<MappingMachineFieldEntry> Fields = new();
}

[Serializable, NetSerializable]
public sealed class MappingUpdateMachineConfigEvent : EntityEventArgs
{
    public NetEntity Entity { get; }
    public List<MappingMachineFieldUpdate> Updates { get; }

    public MappingUpdateMachineConfigEvent(NetEntity entity, List<MappingMachineFieldUpdate> updates)
    {
        Entity = entity;
        Updates = updates;
    }
}

[Serializable, NetSerializable]
public sealed class MappingUpdateMachineConfigResultEvent : EntityEventArgs
{
    public NetEntity Entity { get; }
    public bool Success { get; }
    public string Message { get; }

    public MappingUpdateMachineConfigResultEvent(NetEntity entity, bool success, string message)
    {
        Entity = entity;
        Success = success;
        Message = message;
    }
}

[Serializable, NetSerializable]
public enum MappingPowerVoltage : byte
{
    HV,
    MV,
    LV,
}

[Serializable, NetSerializable]
public enum MappingPowerDeviceKind : byte
{
    Apc,
    Smes,
    Generator,
}

[Serializable, NetSerializable]
public sealed class MappingPowerDeviceData
{
    public MappingPowerDeviceKind Kind;
    public string Name = string.Empty;
    public Vector2 WorldPosition;
}

[Serializable, NetSerializable]
public sealed class MappingPowerConsumerData
{
    public string Name = string.Empty;
    public Vector2 WorldPosition;
    public float CurrentLoadW;
    public float PotentialLoadW;
    public bool IsEnabled;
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
public sealed class MappingColorAtmosNetEvent : EntityEventArgs
{
    public NetEntity AnchorEntity { get; }
    public string AnchorNodeName { get; }
    public Color Color { get; }

    public MappingColorAtmosNetEvent(NetEntity anchorEntity, string anchorNodeName, Color color)
    {
        AnchorEntity = anchorEntity;
        AnchorNodeName = anchorNodeName;
        Color = color;
    }
}

[Serializable, NetSerializable]
public sealed class MappingConfigureRouterEvent : EntityEventArgs
{
    public NetEntity RouterEntity { get; }
    public string DeviceGuid { get; }
    public string NetworkId { get; }
    public string NetworkPassword { get; }

    public MappingConfigureRouterEvent(
        NetEntity routerEntity,
        string deviceGuid,
        string networkId,
        string networkPassword)
    {
        RouterEntity = routerEntity;
        DeviceGuid = deviceGuid;
        NetworkId = networkId;
        NetworkPassword = networkPassword;
    }
}

[Serializable, NetSerializable]
public sealed class MappingConfigureRouterResultEvent : EntityEventArgs
{
    public NetEntity RouterEntity { get; }
    public bool Success { get; }
    public string Message { get; }

    public MappingConfigureRouterResultEvent(NetEntity routerEntity, bool success, string message)
    {
        RouterEntity = routerEntity;
        Success = success;
        Message = message;
    }
}

[Serializable, NetSerializable]
public sealed class MappingPowerNetData
{
    public int NetId;
    public NetEntity AnchorEntity;
    public MappingPowerVoltage Voltage;
    public float MaxSupplyW;
    public float CurrentSupplyW;
    public float ConsumptionW;
    public float PotentialConsumptionW;
    public Vector2 LabelWorldPosition;
    public List<Vector2> NodeWorldPositions = new();
    public List<MappingPowerDeviceData> HighlightDevices = new();
    public List<MappingPowerConsumerData> Consumers = new();
}

[Serializable, NetSerializable]
public sealed class MappingAtmosNetData
{
    public int NetId;
    public NetEntity AnchorEntity;
    public string AnchorNodeName = string.Empty;
    public Color? PipeColor;
    public int ColorablePipeCount;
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
    public NetEntity RouterEntity;
    public int NetworkId;
    public string Label = string.Empty;
    public string DeviceGuid = string.Empty;
    public string RouterSsid = string.Empty;
    public string RouterPassword = string.Empty;
    public Vector2 WorldPosition;
    public float Range;
    public bool Operational;
    public int CachedDeviceCount;
    public int PredictedDeviceCount;
}

[Serializable, NetSerializable]
public sealed class MappingRouterLinkData
{
    public int NetworkId;
    public Vector2 FromWorld;
    public Vector2 ToWorld;
}

[Serializable, NetSerializable]
public sealed class MappingRouterDeviceLinkData
{
    public NetEntity RouterEntity;
    public int NetworkId;
    public string DeviceName = string.Empty;
    public string DeviceKind = string.Empty;
    public Vector2 DeviceWorldPosition;
    public Vector2 RouterWorldPosition;
    public bool HasRouter;
}

[Serializable, NetSerializable]
public sealed class MappingNetworkOverlaySnapshotEvent : EntityEventArgs
{
    public MapId MapId;
    public MappingNetworkOverlayFlags ActiveFlags;

    public List<MappingPowerNetData> PowerNets = new();
    public float TotalPowerMaxSupplyW;
    public float TotalPowerConsumptionW;
    public float TotalPowerPotentialConsumptionW;

    public List<MappingAtmosNetData> AtmosNets = new();
    public int TotalAtmosScrubbers;
    public int TotalAtmosVents;

    public List<MappingRouterNodeData> Routers = new();
    public List<MappingRouterLinkData> RouterLinks = new();
    public List<MappingRouterDeviceLinkData> RouterDeviceLinks = new();
    public int TotalRouterNetworks;

    public List<MappingMachineNodeData> Machines = new();
}
