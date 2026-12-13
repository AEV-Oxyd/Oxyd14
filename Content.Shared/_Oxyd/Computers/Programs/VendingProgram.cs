using Content.Shared.VendingMachines;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

[RegisterComponent, NetworkedComponent]
public sealed partial class VendingProgramComponent : Component
{
    [DataField]
    public bool HasTelemetry;

    [DataField]
    public bool Powered = true;

    [DataField]
    public bool Broken;

    [DataField]
    public bool Contraband;

    [DataField]
    public bool Ejecting;

    [DataField]
    public List<VendingInventoryItemDto> Items = new();

    [DataField]
    public string StatusMessage = "Awaiting telemetry from vending unit...";
}

[Serializable, NetSerializable, DataDefinition]
public sealed partial class VendingInventoryItemDto
{
    [DataField]
    public InventoryType Type = InventoryType.Regular;

    [DataField]
    public string ProtoId = string.Empty;

    [DataField]
    public uint Amount;

    [DataField]
    public int Price;

    [DataField]
    public string Label = string.Empty;

    public VendingInventoryItemDto()
    {
    }

    public VendingInventoryItemDto(InventoryType type, string protoId, uint amount, int price = 0, string label = "")
    {
        Type = type;
        ProtoId = protoId;
        Amount = amount;
        Price = price;
        Label = label;
    }
}

[Serializable, NetSerializable]
public sealed class VendingProgramUiState : BoundUserInterfaceState
{
    public bool HasTelemetry { get; }
    public bool Powered { get; }
    public bool Broken { get; }
    public bool Contraband { get; }
    public bool Ejecting { get; }
    public bool IsKioskLocked { get; }
    public bool IsOsAuthed { get; }
    public List<VendingInventoryItemDto> Items { get; }
    public string StatusMessage { get; }

    public VendingProgramUiState(
        bool hasTelemetry,
        bool powered,
        bool broken,
        bool contraband,
        bool ejecting,
        bool isKioskLocked,
        bool isOsAuthed,
        List<VendingInventoryItemDto> items,
        string statusMessage = "")
    {
        HasTelemetry = hasTelemetry;
        Powered = powered;
        Broken = broken;
        Contraband = contraband;
        Ejecting = ejecting;
        IsKioskLocked = isKioskLocked;
        IsOsAuthed = isOsAuthed;
        Items = items;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum VendingProgramAction : byte
{
    Refresh,
    Auth,
    Vend,
    ConfigureItem
}

[Serializable, NetSerializable]
public sealed class VendingProgramActionMessage : BoundUserInterfaceMessage
{
    public VendingProgramAction Action { get; }
    public InventoryType ItemType { get; }
    public string ItemId { get; }
    public string ItemLabel { get; }
    public int ItemPrice { get; }

    public VendingProgramActionMessage(
        VendingProgramAction action,
        InventoryType itemType = InventoryType.Regular,
        string itemId = "",
        string itemLabel = "",
        int itemPrice = 0)
    {
        Action = action;
        ItemType = itemType;
        ItemId = itemId;
        ItemLabel = itemLabel;
        ItemPrice = itemPrice;
    }
}
