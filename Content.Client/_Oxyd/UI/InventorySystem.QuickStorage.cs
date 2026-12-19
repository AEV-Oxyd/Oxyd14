using Content.Client._Oxyd.UI;
using Content.Shared.Inventory;
using Content.Shared.Inventory.Events;
using Content.Shared.Storage;
using Robust.Client.UserInterface;

namespace Content.Client.Inventory;

public sealed partial class ClientInventorySystem
{
    private OxTagController _tagger = default!;
    private readonly Dictionary<EntityUid, QuickInventoryStorage> _quickStorage = new();

    private void OxydInitQuickStorage()
    {
        _tagger = _ui.GetUIController<OxTagController>();
    }

    public void ClearQuickStorage()
    {
        foreach (var quick in _quickStorage.Values)
        {
            quick.Orphan();
        }

        _quickStorage.Clear();
    }

    public void UpdateUI(Entity<StorageComponent> entity)
    {
        if (_quickStorage.TryGetValue(entity.Owner, out var quick))
            quick.UpdateContained();
    }

    public void OnItemInsert(InventoryComponent component, DidEquipEvent args)
    {
        if (!TryComp<StorageComponent>(args.Equipment, out var storage))
            return;

        if (_quickStorage.TryGetValue(args.Equipment, out var quick))
        {
            quick.UpdateContained();
            return;
        }

        var control = new QuickInventoryStorage
        {
            HorizontalAlignment = Control.HAlignment.Right,
        };
        control.UpdateContainer((args.Equipment, storage));
        _quickStorage[args.Equipment] = control;

        if (_tagger.TryGetControl(OxTags.QuickStorage, out var container))
            container.AddChild(control);
    }

    public void OnItemRemove(InventoryComponent component, DidUnequipEvent args)
    {
        if (!TryComp<StorageComponent>(args.Equipment, out _))
            return;

        if (_quickStorage.Remove(args.Equipment, out var quick))
            quick.Orphan();
    }
}
