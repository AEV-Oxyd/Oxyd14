using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// Generic always-run service provider program for simple on/off server services
/// (such as <c>GpsService</c> and <c>NewsService</c>).
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class SimpleServiceProgramComponent : Component
{
    [DataField(required: true)]
    public string ServiceId = string.Empty;

    [DataField]
    public string StatusMessage = "Ready";
}

[Serializable, NetSerializable]
public sealed class SimpleServiceUiState : BoundUserInterfaceState
{
    public string ServiceId { get; }
    public string ServiceName { get; }
    public string Description { get; }
    public bool IsSupportedServer { get; }
    public bool IsEnabled { get; }
    public bool HasRequiredHardware { get; }
    public string StatusMessage { get; }

    public SimpleServiceUiState(
        string serviceId,
        string serviceName,
        string description,
        bool isSupportedServer,
        bool isEnabled,
        bool hasRequiredHardware,
        string statusMessage)
    {
        ServiceId = serviceId;
        ServiceName = serviceName;
        Description = description;
        IsSupportedServer = isSupportedServer;
        IsEnabled = isEnabled;
        HasRequiredHardware = hasRequiredHardware;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum SimpleServiceAction : byte
{
    Refresh,
    ToggleEnabled
}

[Serializable, NetSerializable]
public sealed class SimpleServiceActionMessage : BoundUserInterfaceMessage
{
    public SimpleServiceAction Action { get; }

    public SimpleServiceActionMessage(SimpleServiceAction action)
    {
        Action = action;
    }
}
