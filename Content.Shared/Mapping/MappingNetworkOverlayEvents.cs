using System.Numerics;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Piping.Unary.Components;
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
    AtmosGas = 1 << 4,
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
    public NetEntity Entity;
    public MappingPowerDeviceKind Kind;
    public string Name = string.Empty;
    public Vector2 WorldPosition;
    public bool IsOnCurrentMap = true;
    public int ZDepth;
}

[Serializable, NetSerializable]
public sealed class MappingPowerConsumerData
{
    public string Name = string.Empty;
    public Vector2 WorldPosition;
    public float CurrentLoadW;
    public float PotentialLoadW;
    public bool IsEnabled;
    public bool IsOnCurrentMap = true;
    public int ZDepth;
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
    public string AnchorNodeName = string.Empty;
    public MappingPowerVoltage Voltage;
    public float MaxSupplyW;
    public float CurrentSupplyW;
    public float ConsumptionW;
    public float PotentialConsumptionW;
    public Vector2 LabelWorldPosition;
    public List<Vector2> NodeWorldPositions = new();
    public List<Vector2> DeviceWorldPositions = new();
    public List<Vector2> ConnectionSegments = new();
    public List<MappingPowerDeviceData> HighlightDevices = new();
    public List<MappingPowerConsumerData> Consumers = new();
}

[Serializable, NetSerializable]
public enum MappingAtmosDeviceKind : byte
{
    Vent = 0,
    Scrubber = 1,
}

[Serializable, NetSerializable]
public sealed class MappingAtmosVentSettings
{
    public bool Enabled = true;
    public VentPumpDirection PumpDirection = VentPumpDirection.Releasing;
    public VentPressureBound PressureChecks = VentPressureBound.ExternalBound;
    public float ExternalPressureBound = Atmospherics.OneAtmosphere;
    public float InternalPressureBound = 0f;
    public bool PressureLockoutOverride = false;
    public float MaxPressure = Atmospherics.MaxOutputPressure;
}

[Serializable, NetSerializable]
public sealed class MappingAtmosScrubberSettings
{
    public bool Enabled = true;
    public ScrubberPumpDirection PumpDirection = ScrubberPumpDirection.Scrubbing;
    public bool WideNet = false;
    public float TransferRate = Atmospherics.MaxTransferRate;
    public float MaxTransferRate = Atmospherics.MaxTransferRate;
    public List<Gas> FilterGases = new();
}

[Serializable, NetSerializable]
public sealed class MappingAtmosDeviceData
{
    public NetEntity Entity;
    public MappingAtmosDeviceKind Kind;
    public string Name = string.Empty;
    public Vector2 WorldPosition;
    public int PipeNetId;
    public List<int> PipeNetIds = new();
    public bool IsOnCurrentMap = true;
    public int ZDepth;
    public MappingAtmosVentSettings? Vent;
    public MappingAtmosScrubberSettings? Scrubber;
}

[Serializable, NetSerializable]
public sealed class MappingAtmosVentPatch
{
    public bool? Enabled;
    public VentPumpDirection? PumpDirection;
    public bool? ExternalBoundEnabled;
    public bool? InternalBoundEnabled;
    public float? ExternalPressureBound;
    public float? InternalPressureBound;
    public bool? PressureLockoutOverride;

    public bool HasAnyField =>
        Enabled.HasValue ||
        PumpDirection.HasValue ||
        ExternalBoundEnabled.HasValue ||
        InternalBoundEnabled.HasValue ||
        ExternalPressureBound.HasValue ||
        InternalPressureBound.HasValue ||
        PressureLockoutOverride.HasValue;
}

[Serializable, NetSerializable]
public sealed class MappingAtmosScrubberPatch
{
    public bool? Enabled;
    public ScrubberPumpDirection? PumpDirection;
    public bool? WideNet;
    public float? TransferRate;
    public List<Gas>? FilterGases;
    public List<Gas>? AddFilterGases;
    public List<Gas>? RemoveFilterGases;

    public bool HasAnyField =>
        Enabled.HasValue ||
        PumpDirection.HasValue ||
        WideNet.HasValue ||
        TransferRate.HasValue ||
        FilterGases != null ||
        (AddFilterGases != null && AddFilterGases.Count > 0) ||
        (RemoveFilterGases != null && RemoveFilterGases.Count > 0);
}

[Serializable, NetSerializable]
public sealed class MappingConfigureAtmosDevicesEvent : EntityEventArgs
{
    public List<NetEntity> Entities { get; }
    public MappingAtmosVentPatch? VentPatch { get; }
    public MappingAtmosScrubberPatch? ScrubberPatch { get; }

    public MappingConfigureAtmosDevicesEvent(
        List<NetEntity> entities,
        MappingAtmosVentPatch? ventPatch = null,
        MappingAtmosScrubberPatch? scrubberPatch = null)
    {
        Entities = entities;
        VentPatch = ventPatch;
        ScrubberPatch = scrubberPatch;
    }
}

[Serializable, NetSerializable]
public sealed class MappingConfigureAtmosDevicesResultEvent : EntityEventArgs
{
    public bool Success { get; }
    public int UpdatedVents { get; }
    public int UpdatedScrubbers { get; }
    public string Message { get; }

    public MappingConfigureAtmosDevicesResultEvent(
        bool success,
        int updatedVents,
        int updatedScrubbers,
        string message)
    {
        Success = success;
        UpdatedVents = updatedVents;
        UpdatedScrubbers = updatedScrubbers;
        Message = message;
    }
}

[Serializable, NetSerializable]
public sealed class MappingAtmosNetData
{
    public int NetId;
    public NetEntity AnchorEntity;
    public string AnchorNodeName = string.Empty;
    public Color? PipeColor;
    public int ColorablePipeCount;
    public int TotalPipeCount;
    public int ScrubberCount;
    public int VentCount;
    public int CurrentMapScrubberCount;
    public int CurrentMapVentCount;
    public Vector2 LabelWorldPosition;
    public List<Vector2> PipeWorldPositions = new();
    public List<Vector2> DeviceWorldPositions = new();
    public List<Vector2> ConnectionSegments = new();
    public List<Vector2> VentWorldPositions = new();
    public List<Vector2> ScrubberWorldPositions = new();
}

[Serializable, NetSerializable]
public sealed class MappingAirAlarmData
{
    public NetEntity Entity;
    public string Name = string.Empty;
    public Vector2 WorldPosition;
    public int LinkedDeviceCount;
    public bool Locked;
    public bool Powered;
}

[Serializable, NetSerializable]
public sealed class MappingGasTileData
{
    public NetEntity GridEntity;
    public Vector2i TileIndices;
    public Vector2 WorldCenter;
    public Color Color;
    public float PressureKpa;
    public float TemperatureK;
    public float TotalMoles;
    public float[]? Moles;
    public bool IsVacuum;
}

[Serializable, NetSerializable]
public sealed class MappingLinkAtmosDevicesToAlarmEvent : EntityEventArgs
{
    public NetEntity AlarmEntity { get; }
    public List<NetEntity>? DeviceEntities { get; }
    public NetEntity? PipeNetAnchor { get; }
    public string? PipeNetAnchorNodeName { get; }
    public bool ReplaceExisting { get; }

    public MappingLinkAtmosDevicesToAlarmEvent(
        NetEntity alarmEntity,
        List<NetEntity>? deviceEntities = null,
        NetEntity? pipeNetAnchor = null,
        string? pipeNetAnchorNodeName = null,
        bool replaceExisting = false)
    {
        AlarmEntity = alarmEntity;
        DeviceEntities = deviceEntities;
        PipeNetAnchor = pipeNetAnchor;
        PipeNetAnchorNodeName = pipeNetAnchorNodeName;
        ReplaceExisting = replaceExisting;
    }
}

[Serializable, NetSerializable]
public sealed class MappingLinkAtmosDevicesToAlarmResultEvent : EntityEventArgs
{
    public NetEntity AlarmEntity { get; }
    public bool Success { get; }
    public int LinkedCount { get; }
    public string Message { get; }

    public MappingLinkAtmosDevicesToAlarmResultEvent(
        NetEntity alarmEntity,
        bool success,
        int linkedCount,
        string message)
    {
        AlarmEntity = alarmEntity;
        Success = success;
        LinkedCount = linkedCount;
        Message = message;
    }
}

[Serializable, NetSerializable]
public readonly record struct MappingGasTileTarget(NetEntity GridEntity, Vector2i TileIndices);

[Serializable, NetSerializable]
public sealed class MappingSetTileGasEvent : EntityEventArgs
{
    public MapId MapId { get; }
    public List<MappingGasTileTarget> Tiles { get; }
    public float TemperatureK { get; }
    public float[] Moles { get; }
    public bool Replace { get; }

    public MappingSetTileGasEvent(
        MapId mapId,
        List<MappingGasTileTarget> tiles,
        float temperatureK,
        float[] moles,
        bool replace)
    {
        MapId = mapId;
        Tiles = tiles;
        TemperatureK = temperatureK;
        Moles = moles;
        Replace = replace;
    }
}

[Serializable, NetSerializable]
public sealed class MappingSetTileGasResultEvent : EntityEventArgs
{
    public bool Success { get; }
    public int UpdatedTiles { get; }
    public string Message { get; }

    public MappingSetTileGasResultEvent(bool success, int updatedTiles, string message)
    {
        Success = success;
        UpdatedTiles = updatedTiles;
        Message = message;
    }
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
    public List<MappingAtmosDeviceData> AtmosDevices = new();
    public List<MappingAirAlarmData> AirAlarms = new();
    public List<MappingGasTileData> GasTiles = new();
    public int TotalAtmosScrubbers;
    public int TotalAtmosVents;

    public List<MappingRouterNodeData> Routers = new();
    public List<MappingRouterLinkData> RouterLinks = new();
    public List<MappingRouterDeviceLinkData> RouterDeviceLinks = new();
    public int TotalRouterNetworks;

    public List<MappingMachineNodeData> Machines = new();
}
