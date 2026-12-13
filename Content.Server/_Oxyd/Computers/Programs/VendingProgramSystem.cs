using System.Globalization;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.VendingMachines;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server logic for <see cref="VendingProgramComponent"/>, bridging vending machine
/// inventory and dispensing over DeviceLink.
/// </summary>
public sealed partial class VendingProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private KioskOsSystem _kiosk = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<KioskOsProgramComponent> _kioskQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<VendingProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnVendingBuiOpened);
            subs.Event<VendingProgramActionMessage>(OnVendingAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnVendingStartup(Entity<VendingProgramComponent> ent, ref ProgramStartupEvent args)
    {
        RequestStatus(args.ComputerUid);
        UpdateUi(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnVendingActivated(Entity<VendingProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        RequestStatus(args.ComputerUid);
        UpdateUi(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<VendingProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        UpdateUi(ent.Owner, ent.Comp);
    }

    private void OnVendingBuiOpened(Entity<VendingProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        RequestStatus(compUid);
        UpdateUi(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnVendingDeviceLink(Entity<VendingProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!VendingMachineStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ent.Comp.HasTelemetry = true;
        ent.Comp.Powered = pkt.GetBool("Powered", true);
        ent.Comp.Broken = pkt.GetBool("Broken", false);
        ent.Comp.Contraband = pkt.GetBool("Contraband", false);
        ent.Comp.Ejecting = pkt.GetBool("Ejecting", false);
        ent.Comp.StatusMessage = string.Empty;

        var items = new List<VendingInventoryItemDto>();
        var raw = pkt.GetString("ItemsRaw", string.Empty) ?? string.Empty;
        foreach (var entry in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split('|');
            if (parts.Length < 3)
                continue;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var typeInt) ||
                !Enum.IsDefined((InventoryType) typeInt))
            {
                continue;
            }

            var protoId = parts[1].Trim();
            if (string.IsNullOrEmpty(protoId))
                continue;

            if (!uint.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount))
                continue;

            var price = 0;
            if (parts.Length >= 4)
                int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out price);

            var label = parts.Length >= 5 ? Uri.UnescapeDataString(parts[4]) : string.Empty;

            items.Add(new VendingInventoryItemDto((InventoryType) typeInt, protoId, amount, Math.Max(0, price), label));
        }

        ent.Comp.Items = items;
        Dirty(ent);
        UpdateUi(ent.Owner, ent.Comp);
    }

    private void OnVendingAction(Entity<VendingProgramComponent> ent, ref VendingProgramActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _, checkHostLock: false))
            return;

        if (args.Action == VendingProgramAction.Refresh)
        {
            RequestStatus(compUid, args.Actor);
            return;
        }

        if (args.Action == VendingProgramAction.Auth)
        {
            if (_computerQuery.TryComp(compUid, out var comp) &&
                comp.BootProgram is { Valid: true } bootUid &&
                _kioskQuery.TryComp(bootUid, out var kioskComp))
            {
                _kiosk.TrySwipeAuthFromActor((bootUid, kioskComp), args.Actor);
            }
            else
            {
                _computer.TryAuthenticateOsSessionFromActor(compUid, args.Actor, out _);
            }
            return;
        }

        if (args.Action == VendingProgramAction.Vend)
        {
            var itemId = ComputerRateLimitSystem.Clamp(args.ItemId, 128);
            if (string.IsNullOrWhiteSpace(itemId))
                return;

            var pkt = new ComputerPacket("vend");
            pkt.Set("ItemType", (int) args.ItemType);
            pkt.Set("ItemId", itemId);
            pkt.SetReference("ActorUid", args.Actor);

            if (!_computer.TryInvokeDeviceLinkPort(compUid, "VendingMachineCommandSink", isHostPort: true, "vend", itemId, out _, args.Actor, pkt))
                _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, "vend", itemId, out _, args.Actor, pkt);
            return;
        }

        if (args.Action == VendingProgramAction.ConfigureItem)
        {
            if (IsKioskLocked(compUid))
                return;

            var itemId = ComputerRateLimitSystem.Clamp(args.ItemId, 128);
            if (string.IsNullOrWhiteSpace(itemId))
                return;

            var label = ComputerRateLimitSystem.Clamp(args.ItemLabel ?? string.Empty, 64);
            var price = Math.Max(0, args.ItemPrice);

            var pkt = new ComputerPacket("configure");
            pkt.Set("ItemId", itemId);
            pkt.Set("Label", label);
            pkt.Set("Price", price);
            pkt.SetReference("ActorUid", args.Actor);

            if (!_computer.TryInvokeDeviceLinkPort(compUid, "VendingMachineCommandSink", isHostPort: true, "configure", itemId, out _, args.Actor, pkt))
                _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, "configure", itemId, out _, args.Actor, pkt);
        }
    }

    private bool IsKioskLocked(EntityUid compUid)
    {
        return _computerQuery.TryComp(compUid, out var comp) &&
               comp.BootProgram is { Valid: true } bootUid &&
               Exists(bootUid) &&
               _kioskQuery.HasComp(bootUid);
    }

    private void RequestStatus(EntityUid compUid, EntityUid? actor = null)
    {
        var pkt = new ComputerPacket("status_request");
        if (!_computer.TryInvokeDeviceLinkPort(compUid, "VendingMachineCommandSink", isHostPort: true, "status_request", string.Empty, out _, actor, pkt))
            _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, "status_request", string.Empty, out _, actor, pkt);
    }

    private void UpdateUi(EntityUid progUid, VendingProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;
        if(!_programQuery.TryComp(progUid, out var prog))
            return;
        if (TerminatingOrDeleted(prog.Computer))
            return;
        if (!_computerQuery.TryComp(prog.Computer, out var compComp))
            return;
        var isKioskLocked = IsKioskLocked(prog.Computer.Value);
        var isOsAuthed = !string.IsNullOrWhiteSpace(compComp.OsAuthUserName);

        var state = new VendingProgramUiState(
            comp.HasTelemetry,
            comp.Powered,
            comp.Broken,
            comp.Contraband,
            comp.Ejecting,
            isKioskLocked,
            isOsAuthed,
            comp.Items,
            comp.StatusMessage);
        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
