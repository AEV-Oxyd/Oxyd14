using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

[RegisterComponent, NetworkedComponent]
public sealed partial class EmbeddedOsProgramComponent : Component
{
    [DataField]
    public OsShellView CurrentView = OsShellView.ActiveApp;

    [DataField]
    public bool DefaultAppLaunched;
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

[Serializable, NetSerializable]
public sealed class EmbeddedOsSetViewMessage : BoundUserInterfaceMessage
{
    public OsShellView View { get; }

    public EmbeddedOsSetViewMessage(OsShellView view)
    {
        View = view;
    }
}

[Serializable, NetSerializable]
public sealed class EmbeddedOsLaunchProgramMessage : BoundUserInterfaceMessage
{
    public string ExecutablePath { get; }

    public EmbeddedOsLaunchProgramMessage(string executablePath)
    {
        ExecutablePath = executablePath;
    }
}

[Serializable, NetSerializable]
public sealed class EmbeddedOsSwitchProgramMessage : BoundUserInterfaceMessage
{
    public NetEntity ProgramEntity { get; }

    public EmbeddedOsSwitchProgramMessage(NetEntity programEntity)
    {
        ProgramEntity = programEntity;
    }
}

[Serializable, NetSerializable]
public sealed class EmbeddedOsCloseProgramMessage : BoundUserInterfaceMessage
{
    public NetEntity ProgramEntity { get; }

    public EmbeddedOsCloseProgramMessage(NetEntity programEntity)
    {
        ProgramEntity = programEntity;
    }
}

[Serializable, NetSerializable]
public sealed class EmbeddedOsInvokePortMessage : BoundUserInterfaceMessage
{
    public string PortId { get; }
    public bool IsHostPort { get; }
    public string Command { get; }
    public string Argument { get; }

    public EmbeddedOsInvokePortMessage(string portId, bool isHostPort, string command = "", string argument = "")
    {
        PortId = portId;
        IsHostPort = isHostPort;
        Command = command;
        Argument = argument;
    }
}

[Serializable, NetSerializable]
public sealed class EmbeddedOsShutDownMessage : BoundUserInterfaceMessage
{
}

[Serializable, NetSerializable]
public sealed class EmbeddedOsSwipeAuthMessage : BoundUserInterfaceMessage
{
}

[Serializable, NetSerializable]
public sealed class EmbeddedOsLogoutAuthMessage : BoundUserInterfaceMessage
{
}
