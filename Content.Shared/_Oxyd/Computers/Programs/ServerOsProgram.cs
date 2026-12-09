using Content.Shared._Oxyd.Computers.Servers;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// Universal Server OS (<c>/bin/server_os.ntos</c>) for all Data Servers.
/// Declares the <see cref="ServerServicePrototype"/> services fulfilled by the server
/// and keeps each service's always-running applications active.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class DataServerOsProgramComponent : Component
{
    [DataField]
    public OsShellView CurrentView = OsShellView.Home;

    [DataField]
    public bool DefaultAppsLaunched;

    /// <summary>
    /// Additional services declared directly on the OS component (merged with the host's DataServer protocols).
    /// </summary>
    [DataField]
    public List<ProtoId<ServerServicePrototype>> DeclaredServices = new();
}

[Serializable, NetSerializable]
public sealed class ServerServiceEntryDto
{
    public string ServiceId { get; }
    public string Name { get; }
    public string Description { get; }
    public List<string> AlwaysRunApps { get; }

    public ServerServiceEntryDto(
        string serviceId,
        string name,
        string description,
        List<string> alwaysRunApps)
    {
        ServiceId = serviceId;
        Name = name;
        Description = description;
        AlwaysRunApps = alwaysRunApps;
    }
}

[Serializable, NetSerializable]
public sealed class ServerOsUiState : BoundUserInterfaceState
{
    public string HostTitle { get; }
    public string HostSubtitle { get; }
    public string BorderColor { get; }
    public string? InsertedDiskName { get; }
    public OsShellView CurrentView { get; }
    public NetEntity? ActiveChildProgram { get; }
    public List<ServerServiceEntryDto> Services { get; }
    public List<OsProgramEntryDto> InstalledExecutables { get; }
    public List<OsProgramEntryDto> RunningPrograms { get; }
    public List<MirroredDevicePortInfo> DevicePorts { get; }
    public OsHardwareSummaryDto Hardware { get; }
    public string? OsAuthLabel { get; }

    public ServerOsUiState(
        string hostTitle,
        string hostSubtitle,
        string borderColor,
        string? insertedDiskName,
        OsShellView currentView,
        NetEntity? activeChildProgram,
        List<ServerServiceEntryDto> services,
        List<OsProgramEntryDto> installedExecutables,
        List<OsProgramEntryDto> runningPrograms,
        List<MirroredDevicePortInfo> devicePorts,
        OsHardwareSummaryDto hardware,
        string? osAuthLabel = null)
    {
        HostTitle = hostTitle;
        HostSubtitle = hostSubtitle;
        BorderColor = borderColor;
        InsertedDiskName = insertedDiskName;
        CurrentView = currentView;
        ActiveChildProgram = activeChildProgram;
        Services = services;
        InstalledExecutables = installedExecutables;
        RunningPrograms = runningPrograms;
        DevicePorts = devicePorts;
        Hardware = hardware;
        OsAuthLabel = osAuthLabel;
    }
}
