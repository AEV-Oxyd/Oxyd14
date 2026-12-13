using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

[RegisterComponent, NetworkedComponent]
public sealed partial class EmbeddedOsProgramComponent : Component
{
}

[Serializable, NetSerializable]
public sealed class EmbeddedOsUiState : BoundUserInterfaceState
{
    public string Title { get; }
    public string Subtitle { get; }
    public string HostName { get; }
    public string DeviceGuid { get; }
    public OsShellView CurrentView { get; }
    public NetEntity? ActiveChildProgram { get; }
    public List<OsProgramEntryDto> InstalledExecutables { get; }
    public List<OsProgramEntryDto> RunningPrograms { get; }
    public List<MirroredDevicePortInfo> MirroredPorts { get; }
    public OsHardwareSummaryDto Hardware { get; }
    public bool HasLock { get; }
    public bool IsHostLocked { get; }
    public string? DefaultAppPath { get; }
    public string? OsAuthLabel { get; }

    public EmbeddedOsUiState(
        string title,
        string subtitle,
        string hostName,
        string deviceGuid,
        OsShellView currentView,
        NetEntity? activeChildProgram,
        List<OsProgramEntryDto> installedExecutables,
        List<OsProgramEntryDto> runningPrograms,
        List<MirroredDevicePortInfo> mirroredPorts,
        OsHardwareSummaryDto hardware,
        bool hasLock = false,
        bool isHostLocked = false,
        string? defaultAppPath = null,
        string? osAuthLabel = null)
    {
        Title = title;
        Subtitle = subtitle;
        HostName = hostName;
        DeviceGuid = deviceGuid;
        CurrentView = currentView;
        ActiveChildProgram = activeChildProgram;
        InstalledExecutables = installedExecutables;
        RunningPrograms = runningPrograms;
        MirroredPorts = mirroredPorts;
        Hardware = hardware;
        HasLock = hasLock;
        IsHostLocked = isHostLocked;
        DefaultAppPath = defaultAppPath;
        OsAuthLabel = osAuthLabel;
    }
}
