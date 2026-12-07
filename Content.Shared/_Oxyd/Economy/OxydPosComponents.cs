using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Economy;

/// <summary>Vendor sales credit department/personal account on paid eject.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydVendorEarningsComponent : Component
{
    [DataField, AutoNetworkedField]
    public string DepartmentId = "Service";

    [DataField, AutoNetworkedField]
    public int LinkedAccountNumber = OxydEconomyConfigPrototype.InvalidAccount;

    /// <summary>Credits charged per vend when item has no price override.</summary>
    [DataField, AutoNetworkedField]
    public int DefaultPrice = 50;

    /// <summary>Eris vending product.price: per-item overrides keyed by entity prototype id.
    /// Missing or non-positive entries fall back to <see cref="DefaultPrice"/>.</summary>
    [DataField, AutoNetworkedField]
    public Dictionary<string, int> ItemPrices = new();

    /// <summary>If true, unpaid ejects are blocked.</summary>
    [DataField, AutoNetworkedField]
    public bool RequirePayment = true;

    /// <summary>Eris product.price resolution.</summary>
    public int GetPrice(string itemId)
        => ItemPrices.TryGetValue(itemId, out var price) && price > 0 ? price : DefaultPrice;
}

[Serializable, NetSerializable]
public enum OxydAtmUiKey : byte
{
    Key,
}

[Serializable, NetSerializable]
public sealed class OxydAtmUiState : BoundUserInterfaceState
{
    public bool LoggedIn;
    public int AccountNumber;
    public string OwnerName = string.Empty;
    public int Balance;
    public string? Error;
    public List<OxydAtmAccountEntry> Accounts = new();
}

[Serializable, NetSerializable]
public sealed class OxydAtmAccountEntry
{
    public int Number;
    public string Name = string.Empty;
}

[Serializable, NetSerializable]
public sealed class OxydAtmLoginMessage : BoundUserInterfaceMessage
{
    public int AccountNumber;
    public int Pin;
}

[Serializable, NetSerializable]
public sealed class OxydAtmLogoutMessage : BoundUserInterfaceMessage;

[Serializable, NetSerializable]
public sealed class OxydAtmWithdrawMessage : BoundUserInterfaceMessage
{
    public int Amount;
}

[Serializable, NetSerializable]
public sealed class OxydAtmTransferMessage : BoundUserInterfaceMessage
{
    public int TargetAccount;
    public int Amount;
}
