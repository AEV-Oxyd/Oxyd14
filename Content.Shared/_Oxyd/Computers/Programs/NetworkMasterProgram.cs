using System.Numerics;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// A router or networked device plotted on the Network Master topology map.
/// </summary>
[Serializable, NetSerializable]
public sealed class NetworkMasterDeviceNodeDto
{
    public string Guid { get; }
    public string Name { get; }
    public string DeviceType { get; }
    public bool IsRouter { get; }
    public string? ConnectedRouterGuid { get; }
    public NetEntity? Entity { get; }
    public NetEntity? GridEntity { get; }
    public Vector2 LocalPosition { get; }
    public bool HasCoords { get; }
    public bool IsLocal { get; }
    public bool IsOnline { get; }

    public NetworkMasterDeviceNodeDto(
        string guid,
        string name,
        string deviceType,
        bool isRouter,
        string? connectedRouterGuid,
        NetEntity? entity,
        NetEntity? gridEntity,
        Vector2 localPosition,
        bool hasCoords,
        bool isLocal = false,
        bool isOnline = true)
    {
        Guid = guid;
        Name = name;
        DeviceType = deviceType;
        IsRouter = isRouter;
        ConnectedRouterGuid = connectedRouterGuid;
        Entity = entity;
        GridEntity = gridEntity;
        LocalPosition = localPosition;
        HasCoords = hasCoords;
        IsLocal = isLocal;
        IsOnline = isOnline;
    }
}

/// <summary>
/// An undirected router-to-router link within the active router network.
/// </summary>
[Serializable, NetSerializable]
public sealed class NetworkMasterRouterLinkDto
{
    public string RouterAGuid { get; }
    public string RouterBGuid { get; }

    public NetworkMasterRouterLinkDto(string routerAGuid, string routerBGuid)
    {
        RouterAGuid = routerAGuid;
        RouterBGuid = routerBGuid;
    }
}

[RegisterComponent, NetworkedComponent]
public sealed partial class NetworkMasterProgramComponent : Component
{
    public static readonly TimeSpan ScanCooldown = TimeSpan.FromSeconds(20);

    [DataField]
    public string StatusMessage = "Ready — click Scan Topology to map network devices.";

    [DataField]
    public TimeSpan? LastScanTime;

    public NetworkMasterUiState? LastScanState;
}

[Serializable, NetSerializable]
public sealed class NetworkMasterUiState : BoundUserInterfaceState
{
    public string LocalGuid { get; }
    public string ConnectedRouterGuid { get; }
    public bool HasNetworkCard { get; }
    public bool IsOnline { get; }
    public bool HasGpsService { get; }
    public string StatusMessage { get; }
    public NetEntity? StationGrid { get; }
    public List<NetworkMasterDeviceNodeDto> Devices { get; }
    public List<NetworkMasterRouterLinkDto> RouterLinks { get; }
    public TimeSpan? LastScanTime { get; }

    public NetworkMasterUiState(
        string localGuid,
        string connectedRouterGuid,
        bool hasNetworkCard,
        bool isOnline,
        bool hasGpsService,
        string statusMessage,
        NetEntity? stationGrid,
        List<NetworkMasterDeviceNodeDto> devices,
        List<NetworkMasterRouterLinkDto> routerLinks,
        TimeSpan? lastScanTime = null)
    {
        LocalGuid = localGuid;
        ConnectedRouterGuid = connectedRouterGuid;
        HasNetworkCard = hasNetworkCard;
        IsOnline = isOnline;
        HasGpsService = hasGpsService;
        StatusMessage = statusMessage;
        StationGrid = stationGrid;
        Devices = devices;
        RouterLinks = routerLinks;
        LastScanTime = lastScanTime;
    }
}

[Serializable, NetSerializable]
public enum NetworkMasterAction : byte
{
    Refresh
}

[Serializable, NetSerializable]
public sealed class NetworkMasterActionMessage : BoundUserInterfaceMessage
{
    public NetworkMasterAction Action { get; }

    public NetworkMasterActionMessage(NetworkMasterAction action)
    {
        Action = action;
    }
}
