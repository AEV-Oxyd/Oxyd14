using Content.Shared.Robotics;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// NTOS Robotics Control Console program (/bin/robotics_console.nte).
/// Interfaces with the host machine's <c>RoboticsConsoleComponent</c> to monitor and manage station cyborgs.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class RoboticsControlProgramComponent : Component
{
    [DataField]
    public string StatusMessage = "Robotics telemetry ready.";
}

[Serializable, NetSerializable]
public sealed class RoboticsCyborgEntryDto
{
    public string Address { get; }
    public CyborgControlData Data { get; }

    public RoboticsCyborgEntryDto(string address, CyborgControlData data)
    {
        Address = address;
        Data = data;
    }
}

[Serializable, NetSerializable]
public sealed class RoboticsControlUiState : BoundUserInterfaceState
{
    public bool HasHostConsole { get; }
    public bool AllowBorgControl { get; }
    public bool CanControlDangerous { get; }
    public List<RoboticsCyborgEntryDto> Cyborgs { get; }
    public string StatusMessage { get; }

    public RoboticsControlUiState(
        bool hasHostConsole,
        bool allowBorgControl,
        bool canControlDangerous,
        List<RoboticsCyborgEntryDto> cyborgs,
        string statusMessage)
    {
        HasHostConsole = hasHostConsole;
        AllowBorgControl = allowBorgControl;
        CanControlDangerous = canControlDangerous;
        Cyborgs = cyborgs;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum RoboticsControlAction : byte
{
    Refresh,
    Disable,
    Destroy
}

[Serializable, NetSerializable]
public sealed class RoboticsControlActionMessage : BoundUserInterfaceMessage
{
    public RoboticsControlAction Action { get; }
    public string Address { get; }

    public RoboticsControlActionMessage(RoboticsControlAction action, string address = "")
    {
        Action = action;
        Address = address;
    }
}
