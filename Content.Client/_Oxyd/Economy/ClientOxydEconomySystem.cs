using Content.Client.CharacterInfo;
using Content.Shared._Oxyd.Economy;
using Content.Shared.Inventory;
using Content.Shared.PDA;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._Oxyd.Economy;

/// <summary>Shows the account number linked on the character's worn ID card or PDA.</summary>
public sealed partial class ClientOxydEconomySystem : EntitySystem
{
    [Dependency] private InventorySystem _inventory = default!;

    [SubscribeLocalEvent]
    private void OnGetCharacterInfoControls(ref CharacterInfoSystem.GetCharacterInfoControlsEvent ev)
    {
        if (!_inventory.TryGetSlotEntity(ev.Entity, "id", out var slot))
            return;

        var card = slot.Value;
        if (TryComp<PdaComponent>(card, out var pda) && pda.ContainedId is { } contained)
            card = contained;

        if (!TryComp<OxydBankIdComponent>(card, out var bank) ||
            bank.AccountNumber == OxydEconomyConfigPrototype.InvalidAccount)
        {
            return;
        }

        var box = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 4,
        };
        box.AddChild(new Label { Text = $"ID Card Account #{bank.AccountNumber}" });
        ev.PanelControls["Bank"] = box;
    }
}
