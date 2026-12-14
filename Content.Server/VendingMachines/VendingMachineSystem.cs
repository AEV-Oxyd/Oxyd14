using System.Linq;
using System.Numerics;
using Content.Server.Cargo.Systems;
using Content.Server.VendingMachines.Components;
using Content.Server.Vocalization.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Cargo;
using Content.Shared.Damage.Systems;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.Emag.Systems;
using Content.Shared.Emp;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Content.Shared.PDA;
using Content.Shared.Power;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Throwing;
using Content.Shared.VendingMachines;
using Content.Shared.VendingMachines.Components;
using Content.Shared.Wall;
using Content.Shared.Wires;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server.VendingMachines;

public sealed partial class VendingMachineSystem : SharedVendingMachineSystem
{
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private PricingSystem _pricing = default!;
    [Dependency] private ThrowingSystem _throwingSystem = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private SharedPowerReceiverSystem _powerReceiver = default!;
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private AccessReaderSystem _access = default!;

    private static readonly ProtoId<SourcePortPrototype> PortVendingStatusSource = "VendingMachineStatusSource";
    private static readonly ProtoId<SourcePortPrototype> PortMachineStatusSender = "MachineStatusSender";
    private static readonly ProtoId<SinkPortPrototype> PortVendingCommandSink = "VendingMachineCommandSink";
    private static readonly ProtoId<SinkPortPrototype> PortMachineCommandReceiver = "MachineCommandReceiver";

    private const float WallVendEjectDistanceFromWall = 1f;

    protected override bool ShouldThrowVendItem(Entity<VendingMachineEjectComponent> entity)
    {
        return HasComp<VendingMachineShootComponent>(entity.Owner);
    }

    protected override void EjectItem(Entity<VendingMachineComponent?, VendingMachineEjectComponent?> entity, bool forceEject = false)
    {
        if (!Resolve(entity.Owner, ref entity.Comp1, ref entity.Comp2))
            return;

        var uid = entity.Owner;
        var ejectComponent = entity.Comp2;

        if (ejectComponent.NextItemToEject is not { } item)
        {
            ejectComponent.ThrowNextItem = false;
            return;
        }

        // Default spawn coordinates
        var xform = Transform(uid);
        var spawnCoordinates = xform.Coordinates;

        //Make sure the wallvends spawn outside of the wall.
        if (TryComp<WallMountComponent>(uid, out var wallMountComponent))
        {
            var offset = (wallMountComponent.Direction + xform.LocalRotation - Math.PI / 2).ToVec() * WallVendEjectDistanceFromWall;
            spawnCoordinates = spawnCoordinates.Offset(offset);
        }

        EntityUid ent;
        if (_container.TryGetContainer(uid, VendingMachineComponent.StorageContainerId, out var storageContainer) &&
            TryTakeStoredEntity(storageContainer, item, out var storedEnt))
        {
            _transform.SetCoordinates(storedEnt, spawnCoordinates);
            ent = storedEnt;
        }
        else
        {
            ent = Spawn(item, spawnCoordinates);
        }

        if (ejectComponent.ThrowNextItem)
        {
            var range = ejectComponent.NonLimitedEjectRange;
            var direction = new Vector2(_random.NextFloat(-range, range), _random.NextFloat(-range, range));
            _throwingSystem.TryThrow(ent, direction, ejectComponent.NonLimitedEjectForce);
        }

        ejectComponent.NextItemToEject = null;
        ejectComponent.ThrowNextItem = false;
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var curTime = Timing.CurTime;
        var dispenseOnHitQuery = EntityQueryEnumerator<VendingMachineDispenseOnHitComponent>();
        while (dispenseOnHitQuery.MoveNext(out _, out var dispenseOnHit))
        {
            if (dispenseOnHit.NextDispenseTime is not { } nextDispenseTime || curTime <= nextDispenseTime)
                continue;

            dispenseOnHit.NextDispenseTime = null;
        }

        var disabled = EntityQueryEnumerator<EmpDisabledComponent, VendingMachineComponent, VendingMachineEjectComponent>();
        while (disabled.MoveNext(out var uid, out _, out var comp, out var eject))
        {
            if (eject.NextEmpEject >= curTime) continue;

            EjectRandom((uid, comp, eject), true, false);
            eject.NextEmpEject += (5 * eject.EjectDelay);
        }
    }

    [SubscribeLocalEvent]
    private void OnVendingPrice(Entity<VendingMachineComponent> entity, ref PriceCalculationEvent args)
    {
        var price = 0.0;

        foreach (var entry in entity.Comp.Inventory.Values)
        {
            if (!ProtoMan.TryIndex<EntityPrototype>(entry.ID, out var proto))
            {
                Log.Error($"Unable to find entity prototype {entry.ID} on {ToPrettyString(entity)} vending.");
                continue;
            }

            price += entry.Amount * _pricing.GetEstimatedPrice(proto);
        }

        args.Price += price;
    }

    /// <remarks>
    /// NOTE: Repairing only raises DamageChangedEvent, not DamageDealt.
    /// </remarks>
    [SubscribeLocalEvent]
    private void OnDamageChanged(Entity<VendingMachineComponent> entity, ref DamageChangedEvent args)
    {
        if (!args.DamageIncreased && entity.Comp.Broken)
        {
            entity.Comp.Broken = false;
            Dirty(entity);
            return;
        }

        if (!TryComp<VendingMachineDispenseOnHitComponent>(entity.Owner, out var dispenseOnHit))
            return;

        if (entity.Comp.Broken || dispenseOnHit.CoolingDown || args.DamageDelta == null)
            return;

        if (!(args.DamageIncreased && args.DamageDelta.GetTotal() >= dispenseOnHit.Threshold) ||
            !_random.Prob(dispenseOnHit.Chance)) return;

        if (dispenseOnHit.NextDispenseDelay != null)
        {
            dispenseOnHit.NextDispenseTime = Timing.CurTime + dispenseOnHit.NextDispenseDelay.Value;
        }

        EjectRandom((entity.Owner, entity.Comp), throwItem: true, forceEject: true);
    }

    [SubscribeLocalEvent]
    private void OnSelfDispense(Entity<VendingMachineComponent> entity, ref VendingMachineSelfDispenseEvent args)
    {
        if (args.Handled)
            return;

        args.Handled = true;
        EjectRandom((entity.Owner, entity.Comp), throwItem: true, forceEject: false);
    }

    [SubscribeLocalEvent]
    private void OnPriceCalculation(Entity<VendingMachineRestockComponent> entity, ref PriceCalculationEvent args)
    {
        List<double> priceSets = new();

        // Find the most expensive inventory and use that as the highest price.
        foreach (var vendingInventory in entity.Comp.CanRestock)
        {
            double total = 0;

            if (ProtoMan.TryIndex(vendingInventory, out VendingMachineInventoryPrototype? inventoryPrototype))
            {
                foreach (var (item, amount) in inventoryPrototype.EnumerateInventory(InventoryType.Regular))
                {
                    if (ProtoMan.TryIndex(item, out EntityPrototype? prototype))
                        total += _pricing.GetEstimatedPrice(prototype) * amount;
                }
            }

            priceSets.Add(total);
        }

        args.Price += priceSets.Max();
    }

    [SubscribeLocalEvent]
    private void OnTryVocalize(Entity<VendingMachineComponent> ent, ref TryVocalizeEvent args)
    {
        args.Cancelled |= ent.Comp.Broken;
    }

    public void SetShooting(Entity<VendingMachineEjectComponent?> entity, bool canShoot)
    {
        if (!Resolve(entity.Owner, ref entity.Comp))
            return;

        if (canShoot)
            EnsureComp<VendingMachineShootComponent>(entity.Owner);
        else
            RemComp<VendingMachineShootComponent>(entity.Owner);
    }

    /// <summary>
    /// Sets the <see cref="VendingMachineComponent.Contraband"/> property of the vending machine.
    /// </summary>
    public void SetContraband(Entity<VendingMachineComponent> entity, bool contraband)
    {
        entity.Comp.Contraband = contraband;
        Dirty(entity);
        UpdateUI((entity.Owner, entity.Comp));
    }

    protected override void UpdateUI(Entity<VendingMachineComponent?> entity)
    {
        base.UpdateUI(entity);
        if (Resolve(entity.Owner, ref entity.Comp, false))
            EmitVendingStatus((entity.Owner, entity.Comp));
    }

    [SubscribeLocalEvent]
    private void OnPowerChanged(Entity<VendingMachineComponent> ent, ref PowerChangedEvent args)
    {
        EmitVendingStatus(ent);
    }

    [SubscribeLocalEvent]
    private void OnVendingComputerPacket(Entity<VendingMachineComponent> ent, ref SignalReceivedEvent<ComputerPacket> args)
    {
        if (args.Port != PortVendingCommandSink && args.Port != PortMachineCommandReceiver)
            return;

        var packet = args.Data;
        var cmd = packet.PacketType.ToLowerInvariant();
        if (cmd is "status" or "status_request")
        {
            EmitVendingStatus(ent);
            return;
        }

        if (cmd is "vend" or "eject")
        {
            if (!_powerReceiver.IsPowered(ent.Owner) || Deleted(ent))
                return;

            var itemId = packet.GetString("ItemId", string.Empty);
            if (string.IsNullOrEmpty(itemId))
                return;

            var typeVal = packet.GetInt("ItemType", (int) InventoryType.Regular);
            var itemType = Enum.IsDefined((InventoryType) typeVal)
                ? (InventoryType) typeVal
                : InventoryType.Regular;

            if (packet.GetReference("ActorUid") is { Valid: true } actorUid && Exists(actorUid))
                AuthorizedVend(ent.Owner, actorUid, itemType, itemId, ent.Comp, predicted: false);
            else
                TryEjectVendorItem(ent.Owner, itemType, itemId, false, vendComponent: ent.Comp, predicted: false);

            EmitVendingStatus(ent);
            return;
        }

        if (cmd is "configure" or "set_item_config")
        {
            var itemId = packet.GetString("ItemId", string.Empty);
            if (string.IsNullOrEmpty(itemId))
                return;

            var label = packet.GetString("Label", string.Empty)?.Trim();
            var price = Math.Max(0, packet.GetInt("Price", 0));

            if (string.IsNullOrEmpty(label))
                ent.Comp.CustomLabels.Remove(itemId);
            else
                ent.Comp.CustomLabels[itemId] = label;

            if (price <= 0)
                ent.Comp.ItemPrices.Remove(itemId);
            else
                ent.Comp.ItemPrices[itemId] = price;

            Dirty(ent);
            EmitVendingStatus(ent);
            return;
        }

        if (cmd is "toggle_access_tag")
        {
            var rawTag = packet.GetString("TagId", string.Empty)?.Trim();
            if (string.IsNullOrWhiteSpace(rawTag) || !ProtoMan.HasIndex<AccessLevelPrototype>(rawTag))
                return;

            var tag = new ProtoId<AccessLevelPrototype>(rawTag);
            var reader = EnsureComp<AccessReaderComponent>(ent.Owner);
            var updated = new HashSet<ProtoId<AccessLevelPrototype>>();
            if (reader.AccessLists.Count > 0)
            {
                foreach (var existing in reader.AccessLists[0])
                    updated.Add(existing);
            }

            if (!updated.Remove(tag))
                updated.Add(tag);

            var nextLists = updated.Count > 0
                ? new List<HashSet<ProtoId<AccessLevelPrototype>>> { updated }
                : new List<HashSet<ProtoId<AccessLevelPrototype>>>();
            _access.TrySetAccesses((ent.Owner, reader), nextLists);
            EmitVendingStatus(ent);
            return;
        }

        if (cmd is "clear_access")
        {
            if (TryComp<AccessReaderComponent>(ent.Owner, out var reader))
                _access.TrySetAccesses((ent.Owner, reader), new List<HashSet<ProtoId<AccessLevelPrototype>>>());

            EmitVendingStatus(ent);
            return;
        }

        if (cmd is "toggle_storage_mode")
        {
            ent.Comp.StorageMode = !ent.Comp.StorageMode;
            Dirty(ent);
            EmitVendingStatus(ent);
        }
    }

    [SubscribeLocalEvent]
    private void OnInteractUsing(Entity<VendingMachineComponent> ent, ref InteractUsingEvent args)
    {
        if (args.Handled || !ent.Comp.StorageMode || ent.Comp.Broken || !_powerReceiver.IsPowered(ent.Owner))
            return;

        // Don't swallow maintenance panel interactions, restock packs, or ID/PDA swipes.
        if (TryComp<WiresPanelComponent>(ent.Owner, out var panel) && panel.Open)
            return;

        if (!HasComp<ItemComponent>(args.Used) ||
            HasComp<VendingMachineRestockComponent>(args.Used) ||
            HasComp<IdCardComponent>(args.Used) ||
            HasComp<PdaComponent>(args.Used))
        {
            return;
        }

        if (MetaData(args.Used).EntityPrototype is not { } proto)
            return;

        var storageContainer = _container.EnsureContainer<Container>(ent.Owner, VendingMachineComponent.StorageContainerId);
        if (!_hands.TryDropIntoContainer(args.User, args.Used, storageContainer))
            return;

        if (ent.Comp.Inventory.TryGetValue(proto.ID, out var entry))
            entry.Amount++;
        else
            ent.Comp.Inventory[proto.ID] = new VendingMachineInventoryEntry(InventoryType.Regular, proto.ID, 1);

        Popup.PopupEntity($"Deposited {Name(args.Used)}.", ent.Owner, args.User);
        Dirty(ent);
        UpdateUI((ent.Owner, ent.Comp));
        args.Handled = true;
    }

    private bool TryTakeStoredEntity(BaseContainer container, string protoId, out EntityUid taken)
    {
        foreach (var contained in container.ContainedEntities)
        {
            if (MetaData(contained).EntityPrototype?.ID == protoId)
            {
                if (_container.Remove(contained, container))
                {
                    taken = contained;
                    return true;
                }
            }
        }

        taken = default;
        return false;
    }

    [SubscribeLocalEvent]
    private void OnVendingDeviceLinkSignal(Entity<VendingMachineComponent> ent, ref SignalReceivedEvent<ComputerDeviceLinkPayload> args)
    {
        if (args.Port != PortVendingCommandSink && args.Port != PortMachineCommandReceiver)
            return;

        var cmd = args.Data.Command?.Trim().ToLowerInvariant() ?? string.Empty;
        if (cmd is "status" or "status_request")
            EmitVendingStatus(ent);
    }

    private void EmitVendingStatus(Entity<VendingMachineComponent> ent)
    {
        if (!TryComp<DeviceLinkSourceComponent>(ent.Owner, out var srcComp))
            return;

        var pkt = VendingMachineStatusPacket.Create();
        pkt.Set("Powered", _powerReceiver.IsPowered(ent.Owner));
        pkt.Set("Broken", ent.Comp.Broken);
        pkt.Set("Contraband", ent.Comp.Contraband);
        pkt.Set("Ejecting", TryComp<VendingMachineEjectComponent>(ent.Owner, out var eject) && eject.Ejecting);
        pkt.Set("StorageMode", ent.Comp.StorageMode);

        var reqTags = new List<string>();
        if (TryComp<AccessReaderComponent>(ent.Owner, out var accessReader))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var list in accessReader.AccessLists)
            {
                foreach (var tag in list)
                {
                    if (seen.Add(tag.Id))
                        reqTags.Add(tag.Id);
                }
            }
        }
        pkt.Set("RequiredAccessRaw", string.Join(";", reqTags));

        var items = GetAvailableInventory(ent.Owner, ent.Comp);
        pkt.Set("ItemsRaw", string.Join(";", items.Select(i =>
        {
            var price = ent.Comp.ItemPrices.GetValueOrDefault(i.ID, 0);
            var label = ent.Comp.CustomLabels.GetValueOrDefault(i.ID, string.Empty);
            return $"{(int) i.Type}|{i.ID}|{i.Amount}|{price}|{Uri.EscapeDataString(label)}";
        })));

        if (_deviceLink.GetLinkedSinks((ent.Owner, srcComp), PortVendingStatusSource).Any())
            _deviceLink.InvokePort((ent.Owner, srcComp), PortVendingStatusSource, ref pkt);
        else
            _deviceLink.InvokePort((ent.Owner, srcComp), PortMachineStatusSender, ref pkt);
    }

    /// <summary>
    /// Ejects a random item from the available stock. Will do nothing if the vending machine is empty.
    /// </summary>
    /// <param name="entity"></param>
    /// <param name="throwItem">Whether to throw the item in a random direction after dispensing it.</param>
    /// <param name="forceEject">Whether to skip the regular ejection checks and immediately dispense the item without animation.</param>
    public void EjectRandom(
        Entity<VendingMachineComponent?, VendingMachineEjectComponent?> entity,
        bool throwItem,
        bool forceEject = false)
    {
        if (!Resolve(entity.Owner, ref entity.Comp1, ref entity.Comp2))
            return;

        var uid = entity.Owner;
        var vendComponent = entity.Comp1;
        var ejectComponent = entity.Comp2;
        var availableItems = GetAvailableInventory(uid, vendComponent);
        if (availableItems.Count <= 0)
            return;

        var item = _random.Pick(availableItems);

        if (forceEject)
        {
            ejectComponent.NextItemToEject = item.ID;
            ejectComponent.ThrowNextItem = throwItem;
            var entry = GetEntry(uid, item.ID, item.Type, vendComponent);
            if (entry != null)
            {
                entry.Amount--;
                Dirty(uid, vendComponent);
                UpdateUI((uid, vendComponent));
            }

            EjectItem((uid, vendComponent, ejectComponent), forceEject);
        }
        else
        {
            TryEjectVendorItem(uid, item.Type, item.ID, throwItem, user: null, vendComponent: vendComponent, ejectComponent: ejectComponent);
        }
    }
}
