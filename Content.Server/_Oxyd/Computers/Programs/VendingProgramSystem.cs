using System.Globalization;
using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.VendingMachines;
using Robust.Shared.Prototypes;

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
    [Dependency] private IPrototypeManager _proto = default!;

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

        ent.Comp.LastActor = args.Actor;
        RequestStatus(compUid);
        UpdateUi(ent.Owner, ent.Comp, args.Actor);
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
        ent.Comp.StorageMode = pkt.GetBool("StorageMode", false);
        ent.Comp.StatusMessage = string.Empty;

        var reqRaw = pkt.GetString("RequiredAccessRaw", string.Empty) ?? string.Empty;
        ent.Comp.RequiredAccessTags = reqRaw
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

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

        ent.Comp.LastActor = args.Actor;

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
            return;
        }

        if (args.Action == VendingProgramAction.ToggleAccessTag)
        {
            if (IsKioskLocked(compUid))
                return;

            var rawTag = ComputerRateLimitSystem.Clamp(args.ItemId.Trim(), 64);
            if (string.IsNullOrWhiteSpace(rawTag))
                return;

            var authedTags = _computer.GetEffectiveAccessTags(compUid, args.Actor);
            var matchedAuthed = authedTags.FirstOrDefault(t => string.Equals(t.Id, rawTag, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(matchedAuthed.Id))
            {
                _computer.SendProgramActionToast(ent.Owner, $"Access denied: '{rawTag}' is not in your currently authenticated access.", args.Actor, ComputerToastSeverity.Warning);
                return;
            }

            var pkt = new ComputerPacket("toggle_access_tag");
            pkt.Set("TagId", matchedAuthed.Id);
            pkt.SetReference("ActorUid", args.Actor);

            if (!_computer.TryInvokeDeviceLinkPort(compUid, "VendingMachineCommandSink", isHostPort: true, "toggle_access_tag", matchedAuthed.Id, out _, args.Actor, pkt))
                _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, "toggle_access_tag", matchedAuthed.Id, out _, args.Actor, pkt);
            return;
        }

        if (args.Action == VendingProgramAction.ClearAccess)
        {
            if (IsKioskLocked(compUid))
                return;

            var pkt = new ComputerPacket("clear_access");
            pkt.SetReference("ActorUid", args.Actor);

            if (!_computer.TryInvokeDeviceLinkPort(compUid, "VendingMachineCommandSink", isHostPort: true, "clear_access", string.Empty, out _, args.Actor, pkt))
                _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, "clear_access", string.Empty, out _, args.Actor, pkt);
            _computer.SendProgramActionToast(ent.Owner, "Cleared vending machine access requirements (Public).", args.Actor, ComputerToastSeverity.Info);
            return;
        }

        if (args.Action == VendingProgramAction.ToggleStorageMode)
        {
            if (IsKioskLocked(compUid))
                return;

            var pkt = new ComputerPacket("toggle_storage_mode");
            pkt.SetReference("ActorUid", args.Actor);

            if (!_computer.TryInvokeDeviceLinkPort(compUid, "VendingMachineCommandSink", isHostPort: true, "toggle_storage_mode", string.Empty, out _, args.Actor, pkt))
                _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, "toggle_storage_mode", string.Empty, out _, args.Actor, pkt);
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

    private void UpdateUi(EntityUid progUid, VendingProgramComponent comp, EntityUid? actor = null)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;
        if (!_programQuery.TryComp(progUid, out var prog))
            return;
        if (TerminatingOrDeleted(prog.Computer))
            return;
        if (!_computerQuery.TryComp(prog.Computer, out var compComp))
            return;

        var compUid = prog.Computer.Value;
        var effectiveActor = actor ?? comp.LastActor;
        if (effectiveActor != null && !Exists(effectiveActor.Value))
            effectiveActor = null;

        var isKioskLocked = IsKioskLocked(compUid);
        var isOsAuthed = !string.IsNullOrWhiteSpace(compComp.OsAuthUserName);

        var authedTagDtos = new List<VendingAccessTagDto>();
        foreach (var tag in _computer.GetEffectiveAccessTags(compUid, effectiveActor))
        {
            var label = _proto.TryIndex(tag, out var accProto)
                ? accProto.GetAccessLevelName()
                : tag.Id;
            authedTagDtos.Add(new VendingAccessTagDto(tag.Id, label));
        }
        authedTagDtos.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));

        var reqLabels = new List<string>(comp.RequiredAccessTags.Count);
        foreach (var reqId in comp.RequiredAccessTags)
        {
            var reqLabel = _proto.TryIndex<AccessLevelPrototype>(reqId, out var reqProto)
                ? reqProto.GetAccessLevelName()
                : reqId;
            reqLabels.Add(reqLabel);
        }

        var state = new VendingProgramUiState(
            comp.HasTelemetry,
            comp.Powered,
            comp.Broken,
            comp.Contraband,
            comp.Ejecting,
            comp.StorageMode,
            isKioskLocked,
            isOsAuthed,
            comp.RequiredAccessTags,
            reqLabels,
            authedTagDtos,
            comp.Items,
            comp.StatusMessage);
        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
