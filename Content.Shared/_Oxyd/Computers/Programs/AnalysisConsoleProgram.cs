using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// NTOS Xenoarchaeology Analysis Console program (/bin/analysis_console.nte).
/// Interfaces with a DeviceLink-connected Artifact Analyzer pad to inspect artifact node graphs
/// and extracts research points to the console's selected R&D Server on the network.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class AnalysisConsoleProgramComponent : Component
{
    [DataField]
    public string SelectedServerGuid = string.Empty;

    [DataField]
    public bool ManuallyDisconnected;

    [DataField]
    public string StatusMessage = "Ready.";

    [ViewVariables]
    public int ExtractionSequence;

    [ViewVariables]
    public int LastExtractionSum;

    [ViewVariables]
    public List<AnalysisExtractionEntryDto> LastExtractionEntries = new();

    [DataField]
    public SoundSpecifier? ScanFinishedSound = new SoundPathSpecifier("/Audio/Machines/scan_finish.ogg");

    [DataField]
    public SoundSpecifier? ExtractSound = new SoundPathSpecifier("/Audio/Effects/radpulse11.ogg")
    {
        Params = new AudioParams
        {
            Volume = 4,
        }
    };
}

[Serializable, NetSerializable]
public sealed class AnalysisServerSummaryDto
{
    public string Guid { get; }
    public string Name { get; }
    public int Points { get; }
    public bool Online { get; }

    public AnalysisServerSummaryDto(string guid, string name, int points, bool online)
    {
        Guid = guid;
        Name = name;
        Points = points;
        Online = online;
    }
}

[Serializable, NetSerializable]
public sealed class AnalysisExtractionEntryDto
{
    public string NodeId { get; }
    public int Points { get; }

    public AnalysisExtractionEntryDto(string nodeId, int points)
    {
        NodeId = nodeId;
        Points = points;
    }
}

[Serializable, NetSerializable]
public sealed class AnalysisConsoleUiState : BoundUserInterfaceState
{
    public bool IsLocked { get; }
    public bool IsNetworkConnected { get; }
    public string ConnectedServerGuid { get; }
    public string ConnectedServerName { get; }
    public int ServerPoints { get; }
    public List<AnalysisServerSummaryDto> AvailableServers { get; }
    public bool HasAnalyzer { get; }
    public bool IsAnalyzerPowered { get; }
    public NetEntity? ArtifactNetEntity { get; }
    public string StatusMessage { get; }
    public int ExtractionSequence { get; }
    public int LastExtractionSum { get; }
    public List<AnalysisExtractionEntryDto> LastExtractionEntries { get; }

    public AnalysisConsoleUiState(
        bool isLocked,
        bool isNetworkConnected,
        string connectedServerGuid,
        string connectedServerName,
        int serverPoints,
        List<AnalysisServerSummaryDto> availableServers,
        bool hasAnalyzer,
        bool isAnalyzerPowered,
        NetEntity? artifactNetEntity,
        string statusMessage,
        int extractionSequence,
        int lastExtractionSum,
        List<AnalysisExtractionEntryDto> lastExtractionEntries)
    {
        IsLocked = isLocked;
        IsNetworkConnected = isNetworkConnected;
        ConnectedServerGuid = connectedServerGuid;
        ConnectedServerName = connectedServerName;
        ServerPoints = serverPoints;
        AvailableServers = availableServers;
        HasAnalyzer = hasAnalyzer;
        IsAnalyzerPowered = isAnalyzerPowered;
        ArtifactNetEntity = artifactNetEntity;
        StatusMessage = statusMessage;
        ExtractionSequence = extractionSequence;
        LastExtractionSum = lastExtractionSum;
        LastExtractionEntries = lastExtractionEntries;
    }
}

[Serializable, NetSerializable]
public enum AnalysisConsoleAction : byte
{
    Refresh,
    SelectServer,
    DisconnectServer,
    ExtractPoints
}

[Serializable, NetSerializable]
public sealed class AnalysisConsoleActionMessage : BoundUserInterfaceMessage
{
    public AnalysisConsoleAction Action { get; }
    public string Argument { get; }

    public AnalysisConsoleActionMessage(AnalysisConsoleAction action, string argument = "")
    {
        Action = action;
        Argument = argument;
    }
}
