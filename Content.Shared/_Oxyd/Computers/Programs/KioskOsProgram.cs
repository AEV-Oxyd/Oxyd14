using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

[RegisterComponent, NetworkedComponent]
public sealed partial class KioskOsProgramComponent : Component
{
    [DataField]
    public string ConfiguredAppPath = string.Empty;

    [DataField]
    public string UnlockedOsPath = "/bin/embedded_os.ntos";

    [DataField]
    public bool DefaultAppLaunched;

    [DataField]
    public string StatusMessage = string.Empty;
}

[Serializable, NetSerializable]
public sealed class KioskOsUiState : BoundUserInterfaceState
{
    public string Title { get; }
    public string HostName { get; }
    public NetEntity? ActiveChildProgram { get; }
    public bool HasIdReader { get; }
    public string StatusMessage { get; }

    public KioskOsUiState(
        string title,
        string hostName,
        NetEntity? activeChildProgram,
        bool hasIdReader,
        string statusMessage = "")
    {
        Title = title;
        HostName = hostName;
        ActiveChildProgram = activeChildProgram;
        HasIdReader = hasIdReader;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public sealed class KioskOsSwipeAuthMessage : BoundUserInterfaceMessage
{
}
