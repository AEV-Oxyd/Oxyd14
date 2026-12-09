using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

[RegisterComponent, NetworkedComponent]
public sealed partial class RecordSyncProgramComponent : Component
{
    [DataField]
    public string StatusMessage = "Ready";
}

[Serializable, NetSerializable]
public sealed class RecordSyncUiState : BoundUserInterfaceState
{
    public bool IsSupportedServer { get; }
    public bool AutoSyncRecords { get; }
    public List<string> ServerProtocols { get; }
    public string StatusMessage { get; }

    public RecordSyncUiState(
        bool isSupportedServer,
        bool autoSyncRecords,
        List<string> serverProtocols,
        string statusMessage)
    {
        IsSupportedServer = isSupportedServer;
        AutoSyncRecords = autoSyncRecords;
        ServerProtocols = serverProtocols;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum RecordSyncAction : byte
{
    Refresh,
    ToggleAutoSync,
    ResyncRecords
}

[Serializable, NetSerializable]
public sealed class RecordSyncActionMessage : BoundUserInterfaceMessage
{
    public RecordSyncAction Action { get; }

    public RecordSyncActionMessage(RecordSyncAction action)
    {
        Action = action;
    }
}
