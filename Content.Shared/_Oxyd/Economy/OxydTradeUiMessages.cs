using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Economy;

[Serializable, NetSerializable]
public enum OxydTradeBeaconUiKey : byte
{
    Key,
}

[Serializable, NetSerializable]
public sealed class OxydTradeBeaconUiState : BoundUserInterfaceState
{
    public bool Sending;
    public int LinkedAccount = OxydEconomyConfigPrototype.InvalidAccount;
    public string Status = string.Empty;
    public string? Error;
    public bool Ready;
}

[Serializable, NetSerializable]
public sealed class OxydTradeBeaconLinkMessage : BoundUserInterfaceMessage
{
    public int AccountNumber;
    public int Pin;
}

[Serializable, NetSerializable]
public sealed class OxydTradeBeaconExportMessage : BoundUserInterfaceMessage;

[Serializable, NetSerializable]
public sealed class OxydTradeBeaconPurchaseMessage : BoundUserInterfaceMessage
{
    public string OrderId = string.Empty;
}
