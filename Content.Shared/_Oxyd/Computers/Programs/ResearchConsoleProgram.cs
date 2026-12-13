using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// NTOS Research & Development Console program (/bin/research_console.nte).
/// Connects over the network to an available R&D Server to view the tech tree,
/// spend research points, and unlock technologies (which generates .ntrsf files on the server).
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class ResearchConsoleProgramComponent : Component
{
    [DataField]
    public string SelectedServerGuid = string.Empty;

    [DataField]
    public bool ManuallyDisconnected;

    [DataField]
    public string StatusMessage = "Select an R&D Server on the network.";
}

[Serializable, NetSerializable]
public sealed class ResearchServerSummaryDto
{
    public string Guid { get; }
    public string Name { get; }
    public int Points { get; }
    public int UnlockedCount { get; }
    public bool Online { get; }

    public ResearchServerSummaryDto(
        string guid,
        string name,
        int points,
        int unlockedCount,
        bool online)
    {
        Guid = guid;
        Name = name;
        Points = points;
        UnlockedCount = unlockedCount;
        Online = online;
    }
}

[Serializable, NetSerializable]
public sealed class ResearchConsoleUiState : BoundUserInterfaceState
{
    public bool IsLocked { get; }
    public bool IsNetworkConnected { get; }
    public string ConnectedServerGuid { get; }
    public string ConnectedServerName { get; }
    public List<ResearchServerSummaryDto> AvailableServers { get; }
    public int Points { get; }
    public string? MainDiscipline { get; }
    public List<string> SupportedDisciplines { get; }
    public List<string> CurrentTechnologyCards { get; }
    public List<string> UnlockedTechnologies { get; }
    public string StatusMessage { get; }

    public ResearchConsoleUiState(
        bool isLocked,
        bool isNetworkConnected,
        string connectedServerGuid,
        string connectedServerName,
        List<ResearchServerSummaryDto> availableServers,
        int points,
        string? mainDiscipline,
        List<string> supportedDisciplines,
        List<string> currentTechnologyCards,
        List<string> unlockedTechnologies,
        string statusMessage)
    {
        IsLocked = isLocked;
        IsNetworkConnected = isNetworkConnected;
        ConnectedServerGuid = connectedServerGuid;
        ConnectedServerName = connectedServerName;
        AvailableServers = availableServers;
        Points = points;
        MainDiscipline = mainDiscipline;
        SupportedDisciplines = supportedDisciplines;
        CurrentTechnologyCards = currentTechnologyCards;
        UnlockedTechnologies = unlockedTechnologies;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum ResearchConsoleAction : byte
{
    Refresh,
    SelectServer,
    DisconnectServer,
    UnlockTechnology
}

[Serializable, NetSerializable]
public sealed class ResearchConsoleActionMessage : BoundUserInterfaceMessage
{
    public ResearchConsoleAction Action { get; }
    public string Argument { get; }

    public ResearchConsoleActionMessage(ResearchConsoleAction action, string argument = "")
    {
        Action = action;
        Argument = argument;
    }
}
