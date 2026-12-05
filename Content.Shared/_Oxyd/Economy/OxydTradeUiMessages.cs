using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Economy;

/// <summary>Eris sending trade beacon — export / fulfill offers from nearby items.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydTradeBeaconSendingComponent : Component
{
    [DataField, AutoNetworkedField]
    public float Range = 2.5f;

    [DataField, AutoNetworkedField]
    public int? LinkedAccountNumber;

    [DataField, AutoNetworkedField]
    public TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    [ViewVariables]
    public TimeSpan NextExportReady;
}

/// <summary>Eris receiving trade beacon — drop purchased order contents.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydTradeBeaconReceivingComponent : Component
{
    [DataField, AutoNetworkedField]
    public float DropRadius = 2f;

    [DataField, AutoNetworkedField]
    public int? LinkedAccountNumber;
}

[Serializable, NetSerializable]
public enum OxydTradeBeaconUiKey : byte
{
    Key,
}

[Serializable, NetSerializable]
public sealed class OxydTradeBeaconUiState : BoundUserInterfaceState
{
    public bool Sending;
    public int? LinkedAccount;
    public string Status = string.Empty;
    public string? Error;
    public bool Ready;
}

[Serializable, NetSerializable]
public sealed class OxydTradeBeaconLinkMessage : BoundUserInterfaceMessage
{
    public int AccountNumber;
}

[Serializable, NetSerializable]
public sealed class OxydTradeBeaconExportMessage : BoundUserInterfaceMessage;

[Serializable, NetSerializable]
public sealed class OxydTradeBeaconPurchaseMessage : BoundUserInterfaceMessage
{
    public string OrderId = string.Empty;
}
