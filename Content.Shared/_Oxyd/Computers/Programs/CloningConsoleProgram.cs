using Content.Shared.Cloning.CloningConsole;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// NTOS Cloning Console program (/bin/cloning_console.nte).
/// Interfaces with the host machine's <c>CloningConsoleComponent</c> to scan and clone crew.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class CloningConsoleProgramComponent : Component
{
    [DataField]
    public string StatusMessage = string.Empty;
}

[Serializable, NetSerializable]
public sealed class CloningConsoleProgramUiState : BoundUserInterfaceState
{
    public bool HasHostConsole { get; }
    public bool Powered { get; }
    public string? ScannerBodyInfo { get; }
    public string? ClonerBodyInfo { get; }
    public bool MindPresent { get; }
    public ClonerStatus CloningStatus { get; }
    public bool ScannerConnected { get; }
    public bool ScannerInRange { get; }
    public bool ClonerConnected { get; }
    public bool ClonerInRange { get; }
    public string StatusMessage { get; }

    public CloningConsoleProgramUiState(
        bool hasHostConsole,
        bool powered,
        string? scannerBodyInfo,
        string? clonerBodyInfo,
        bool mindPresent,
        ClonerStatus cloningStatus,
        bool scannerConnected,
        bool scannerInRange,
        bool clonerConnected,
        bool clonerInRange,
        string statusMessage = "")
    {
        HasHostConsole = hasHostConsole;
        Powered = powered;
        ScannerBodyInfo = scannerBodyInfo;
        ClonerBodyInfo = clonerBodyInfo;
        MindPresent = mindPresent;
        CloningStatus = cloningStatus;
        ScannerConnected = scannerConnected;
        ScannerInRange = scannerInRange;
        ClonerConnected = clonerConnected;
        ClonerInRange = clonerInRange;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum CloningConsoleProgramAction : byte
{
    Refresh,
    Clone
}

[Serializable, NetSerializable]
public sealed class CloningConsoleProgramActionMessage : BoundUserInterfaceMessage
{
    public CloningConsoleProgramAction Action { get; }

    public CloningConsoleProgramActionMessage(CloningConsoleProgramAction action)
    {
        Action = action;
    }
}
