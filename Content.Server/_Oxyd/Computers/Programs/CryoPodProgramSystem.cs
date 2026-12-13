using Content.Server._Oxyd.Computers.Network;
using Content.Server.Medical;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.FixedPoint;
using Content.Shared.Interaction;
using Content.Shared.Medical.Cryogenics;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for /bin/cryopod.nte (Embedded CryoPod OS with network access).
/// </summary>
public sealed partial class CryoPodProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private CryoPodSystem _cryoPod = default!;
    [Dependency] private PowerReceiverSystem _power = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<CryoPodComponent> _cryoQuery = default!;

    private static readonly FixedPoint2 MaxInjectQuantity = FixedPoint2.New(100);

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<CryoPodProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<CryoPodProgramActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<CryoPodProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (IsTargetingLocalHost(args.ComputerUid, ent.Comp))
            RequestLocalStatus(args.ComputerUid, ent.Comp);
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<CryoPodProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        if (IsTargetingLocalHost(args.ComputerUid, ent.Comp))
            RequestLocalStatus(args.ComputerUid, ent.Comp);
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCryoDeviceLink(Entity<CryoPodProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!CryoPodStatusPacket.TryMatch(args.Packet, out _))
            return;

        if (IsTargetingLocalHost(args.ComputerUid, ent.Comp))
            UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCryoPodUpdated(CryoPodUpdatedEvent ev)
    {
        _computer.ForEachRunningProgramOnHost<CryoPodProgramComponent>(
            ev.CryoPodUid,
            (progUid, compUid, comp) =>
            {
                if (_computerQuery.TryComp(compUid, out var cComp) &&
                    (cComp.HostMachine == ev.CryoPodUid ||
                     (TryResolveTarget(compUid, cComp, comp, out var targetUid, out _) && targetUid == ev.CryoPodUid)))
                {
                    UpdateUi(progUid, compUid, comp);
                }
            });

        var reachableComputers = _router.GetReachableDevicesWithComp<OxydComputerComponent>(ev.CryoPodUid);
        if (reachableComputers.Count == 0)
            return;

        _computer.ForEachRunningProgramOnComputers<CryoPodProgramComponent>(
            reachableComputers,
            (progUid, compUid, comp) =>
            {
                if (_computerQuery.TryComp(compUid, out var cComp) &&
                    cComp.HostMachine != ev.CryoPodUid &&
                    TryResolveTarget(compUid, cComp, comp, out var targetUid, out _) &&
                    targetUid == ev.CryoPodUid)
                {
                    UpdateUi(progUid, compUid, comp);
                }
            });
    }

    private void OnBuiOpened(Entity<CryoPodProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (IsTargetingLocalHost(compUid, ent.Comp))
            RequestLocalStatus(compUid, ent.Comp);

        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnUiAction(Entity<CryoPodProgramComponent> ent, ref CryoPodProgramActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!_computerQuery.TryComp(compUid, out var cComp))
            return;

        if (args.Action == CryoPodProgramAction.SelectTarget)
        {
            ent.Comp.TargetGuid = string.IsNullOrWhiteSpace(args.TargetGuid) ? null : args.TargetGuid.Trim();
            ent.Comp.StatusMessage = string.Empty;
            Dirty(ent);
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (args.Action == CryoPodProgramAction.Refresh)
        {
            ent.Comp.StatusMessage = string.Empty;
            if (IsTargetingLocalHost(compUid, ent.Comp))
                RequestLocalStatus(compUid, ent.Comp, args.Actor);
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!TryResolveTarget(compUid, cComp, ent.Comp, out var targetUid, out var cryoPod))
        {
            ent.Comp.StatusMessage = "No CryoPod target connected.";
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!_power.IsPowered(targetUid))
        {
            ent.Comp.StatusMessage = "CryoPod is unpowered.";
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        var isLocalHostTarget = cComp.HostMachine is { Valid: true } host && targetUid == host;
        if (isLocalHostTarget)
        {
            switch (args.Action)
            {
                case CryoPodProgramAction.EjectPatient:
                {
                    var pkt = new ComputerPacket("eject_patient");
                    pkt.SetReference("ActorUid", args.Actor);
                    SendLocalCryoDeviceLink(compUid, ent.Comp, "eject_patient", string.Empty, args.Actor, pkt);
                    if (string.IsNullOrEmpty(ent.Comp.StatusMessage) && cryoPod.Locked)
                        ent.Comp.StatusMessage = "CryoPod is locked!";
                    break;
                }
                case CryoPodProgramAction.EjectBeaker:
                {
                    var pkt = new ComputerPacket("eject_beaker");
                    if (_interaction.InRangeUnobstructed(args.Actor, targetUid))
                        pkt.SetReference("ActorUid", args.Actor);
                    SendLocalCryoDeviceLink(compUid, ent.Comp, "eject_beaker", string.Empty, args.Actor, pkt);
                    break;
                }
                case CryoPodProgramAction.Inject:
                {
                    var qty = FixedPoint2.Clamp(args.Quantity, FixedPoint2.Zero, MaxInjectQuantity);
                    if (qty > FixedPoint2.Zero)
                    {
                        var pkt = new ComputerPacket("inject");
                        pkt.Set("Quantity", qty.Float());
                        SendLocalCryoDeviceLink(compUid, ent.Comp, "inject", qty.ToString(), args.Actor, pkt);
                    }
                    break;
                }
            }

            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (args.Action)
        {
            case CryoPodProgramAction.EjectPatient:
                _cryoPod.TryEjectBody(targetUid, args.Actor, cryoPod);
                ent.Comp.StatusMessage = cryoPod.Locked ? "CryoPod is locked!" : string.Empty;
                break;

            case CryoPodProgramAction.EjectBeaker:
                var ejectUser = _interaction.InRangeUnobstructed(args.Actor, targetUid) ? args.Actor : (EntityUid?) null;
                _cryoPod.TryEjectBeaker((targetUid, cryoPod), ejectUser);
                ent.Comp.StatusMessage = string.Empty;
                break;

            case CryoPodProgramAction.Inject:
                var qty = FixedPoint2.Clamp(args.Quantity, FixedPoint2.Zero, MaxInjectQuantity);
                if (qty > FixedPoint2.Zero)
                    _cryoPod.TryInject((targetUid, cryoPod), qty);
                ent.Comp.StatusMessage = string.Empty;
                break;
        }

        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private bool IsTargetingLocalHost(EntityUid compUid, CryoPodProgramComponent comp)
    {
        if (!_computerQuery.TryComp(compUid, out var cComp))
            return false;

        return TryResolveTarget(compUid, cComp, comp, out var targetUid, out _) &&
               cComp.HostMachine is { Valid: true } hostUid &&
               targetUid == hostUid;
    }

    private void RequestLocalStatus(EntityUid compUid, CryoPodProgramComponent comp, EntityUid? actor = null)
    {
        var pkt = new ComputerPacket("status_request");
        SendLocalCryoDeviceLink(compUid, comp, "status_request", string.Empty, actor, pkt);
    }

    private void SendLocalCryoDeviceLink(
        EntityUid compUid,
        CryoPodProgramComponent comp,
        string cmd,
        string arg,
        EntityUid? actor,
        ComputerPacket pkt)
    {
        var sent = _computer.TryInvokeDeviceLinkPort(compUid, ComputerDevicePorts.CryoPodCommandSink, isHostPort: true, cmd, arg, out var err, actor, pkt);
        if (!sent)
            sent = _computer.TryInvokeDeviceLinkPort(compUid, ComputerDevicePorts.MachineCommandReceiver, isHostPort: true, cmd, arg, out err, actor, pkt);

        comp.StatusMessage = sent ? string.Empty : $"DeviceLink error: {err}";
    }

    private bool TryResolveTarget(
        EntityUid compUid,
        OxydComputerComponent cComp,
        CryoPodProgramComponent comp,
        out EntityUid targetUid,
        out CryoPodComponent cryoPod)
    {
        targetUid = EntityUid.Invalid;
        cryoPod = null!;

        if (string.IsNullOrWhiteSpace(comp.TargetGuid) &&
            cComp.HostMachine is { Valid: true } hostUid &&
            _cryoQuery.TryComp(hostUid, out var localCryo))
        {
            targetUid = hostUid;
            cryoPod = localCryo;
            return true;
        }

        var reachable = _router.GetReachableDevicesWithComp<CryoPodComponent>(compUid);
        if (!string.IsNullOrWhiteSpace(comp.TargetGuid))
        {
            foreach (var dev in reachable)
            {
                if (string.Equals(_router.EnsureDeviceGuid(dev.Owner), comp.TargetGuid, StringComparison.OrdinalIgnoreCase))
                {
                    targetUid = dev.Owner;
                    cryoPod = dev.Comp;
                    return true;
                }
            }
        }

        if (cComp.HostMachine is { Valid: true } fallbackHost &&
            _cryoQuery.TryComp(fallbackHost, out var fallbackCryo))
        {
            targetUid = fallbackHost;
            cryoPod = fallbackCryo;
            return true;
        }

        if (reachable.Count > 0)
        {
            var compCoords = Transform(compUid).Coordinates;
            Entity<CryoPodComponent>? closest = null;
            var bestDist = float.MaxValue;

            foreach (var dev in reachable)
            {
                var dist = compCoords.TryDistance(EntityManager, Transform(dev.Owner).Coordinates, out var d)
                    ? d
                    : float.MaxValue;
                if (closest == null || dist < bestDist)
                {
                    bestDist = dist;
                    closest = dev;
                }
            }

            if (closest != null)
            {
                targetUid = closest.Value.Owner;
                cryoPod = closest.Value.Comp;
                return true;
            }
        }

        return false;
    }

    private void UpdateUi(EntityUid progUid, EntityUid compUid, CryoPodProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!_computerQuery.TryComp(compUid, out var cComp))
            return;

        var isRemoteHost = cComp.HostMachine is not { Valid: true } hostUid || !_cryoQuery.HasComp(hostUid);
        var targets = new List<CryoPodTargetDto>();

        if (!isRemoteHost && cComp.HostMachine is { Valid: true } localHost && _cryoQuery.TryComp(localHost, out var localCryo))
        {
            var localGuid = _router.EnsureDeviceGuid(localHost);
            var patient = localCryo.BodyContainer.ContainedEntity;
            targets.Add(new CryoPodTargetDto(
                localGuid,
                Name(localHost),
                _power.IsPowered(localHost),
                patient != null,
                patient != null ? Name(patient.Value) : string.Empty));
        }

        var compCoords = Transform(compUid).Coordinates;
        var remoteDevs = _router.GetReachableDevicesWithComp<CryoPodComponent>(compUid);
        remoteDevs.Sort((a, b) =>
        {
            var da = compCoords.TryDistance(EntityManager, Transform(a.Owner).Coordinates, out var distA) ? distA : float.MaxValue;
            var db = compCoords.TryDistance(EntityManager, Transform(b.Owner).Coordinates, out var distB) ? distB : float.MaxValue;
            return da.CompareTo(db);
        });

        foreach (var dev in remoteDevs)
        {
            var guid = _router.EnsureDeviceGuid(dev.Owner);
            if (targets.Exists(t => string.Equals(t.Guid, guid, StringComparison.OrdinalIgnoreCase)))
                continue;

            var patient = dev.Comp.BodyContainer.ContainedEntity;
            targets.Add(new CryoPodTargetDto(
                guid,
                Name(dev.Owner),
                _power.IsPowered(dev.Owner),
                patient != null,
                patient != null ? Name(patient.Value) : string.Empty));
        }

        if (!TryResolveTarget(compUid, cComp, comp, out var targetUid, out var cryoPod) ||
            _cryoPod.BuildCryoPodUiData((targetUid, cryoPod)) is not { } msg)
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new CryoPodProgramUiState(
                hasTarget: false,
                isRemoteHost: isRemoteHost,
                targetGuid: string.Empty,
                targetName: string.Empty,
                availableTargets: targets,
                powered: false,
                locked: false,
                gasMix: null,
                health: null,
                beakerCapacity: null,
                beaker: null,
                injecting: null,
                hasDamage: false,
                statusMessage: string.IsNullOrEmpty(comp.StatusMessage)
                    ? (isRemoteHost ? "No networked CryoPods found in range." : "No CryoPod host connected.")
                    : comp.StatusMessage));
            return;
        }

        var targetGuid = _router.EnsureDeviceGuid(targetUid);
        var state = new CryoPodProgramUiState(
            hasTarget: true,
            isRemoteHost: isRemoteHost,
            targetGuid: targetGuid,
            targetName: Name(targetUid),
            availableTargets: targets,
            powered: _power.IsPowered(targetUid),
            locked: cryoPod.Locked,
            gasMix: msg.GasMix,
            health: msg.Health,
            beakerCapacity: msg.BeakerCapacity,
            beaker: msg.Beaker,
            injecting: msg.Injecting,
            hasDamage: msg.HasDamage,
            statusMessage: comp.StatusMessage);

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
