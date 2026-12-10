using System.Linq;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Atmos.Piping.Unary.EntitySystems;
using Content.Server.Medical.Components;
using Content.Server.NodeContainer.EntitySystems;
using Content.Server.NodeContainer.NodeGroups;
using Content.Server.NodeContainer.Nodes;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.Medical.Cryogenics;
using Content.Shared.Medical.HealthAnalyzer;
using Robust.Shared.Prototypes;

namespace Content.Server.Medical;

public sealed partial class CryoPodSystem : SharedCryoPodSystem
{
    [Dependency] private AtmosphereSystem _atmosphereSystem = default!;
    [Dependency] private GasCanisterSystem _gasCanisterSystem = default!;
    [Dependency] private GasAnalyzerSystem _gasAnalyzerSystem = default!;
    [Dependency] private HealthAnalyzerSystem _healthAnalyzerSystem = default!;
    [Dependency] private NodeContainerSystem _nodeContainer = default!;
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private PowerReceiverSystem _powerReceiver = default!;

    private static readonly ProtoId<SinkPortPrototype> PortCryoCommandSink = "CryoPodCommandSink";
    private static readonly ProtoId<SinkPortPrototype> PortMachineCommandReceiver = "MachineCommandReceiver";
    private static readonly ProtoId<SourcePortPrototype> PortCryoStatusSource = "CryoPodStatusSource";
    private static readonly ProtoId<SourcePortPrototype> PortMachineStatusSender = "MachineStatusSender";


    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<CryoPodComponent, AtmosDeviceUpdateEvent>(OnCryoPodUpdateAtmosphere);
        SubscribeLocalEvent<CryoPodComponent, GasAnalyzerScanEvent>(OnGasAnalyzed);
        SubscribeLocalEvent<CryoPodComponent, SignalReceivedEvent<ComputerPacket>>(OnCryoComputerPacket);
        SubscribeLocalEvent<CryoPodComponent, SignalReceivedEvent<ComputerDeviceLinkPayload>>(OnCryoDeviceLinkSignal);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var query = EntityQueryEnumerator<ActiveCryoPodComponent, CryoPodComponent>();

        while (query.MoveNext(out var uid, out _, out var cryoPod))
        {
            if (Timing.CurTime < cryoPod.NextUiUpdateTime)
                continue;

            cryoPod.NextUiUpdateTime += cryoPod.UiUpdateInterval;
            Dirty(uid, cryoPod);
            UpdateUi((uid, cryoPod));
        }
    }

    protected override void UpdateUi(Entity<CryoPodComponent> entity)
    {
        RaiseLocalEvent(new CryoPodUpdatedEvent(entity.Owner));
        EmitCryoPodStatus(entity);

        if (!UI.IsUiOpen(entity.Owner, CryoPodUiKey.Key))
            return;

        if (BuildCryoPodUiData(entity) is not { } msg)
            return;

        UI.ServerSendUiMessage(
            entity.Owner,
            CryoPodUiKey.Key,
            msg
        );
    }

    public CryoPodUserMessage? BuildCryoPodUiData(Entity<CryoPodComponent> entity)
    {
        if (!TryComp(entity, out CryoPodAirComponent? air))
            return null;

        var patient = entity.Comp.BodyContainer.ContainedEntity;
        var gasMix = _gasAnalyzerSystem.GenerateGasMixEntry("Cryo pod", air.Air);
        var (beakerCapacity, beaker) = GetBeakerInfo(entity);
        var injecting = GetInjectingReagents(entity);
        var health = _healthAnalyzerSystem.GetHealthAnalyzerUiState(patient, true);
        health.ScanMode = true;
        var hasDamage = patient is not null && _damageable.GetTotalDamage(patient.Value) > 0;

        return new CryoPodUserMessage(gasMix, health, beakerCapacity, beaker, injecting, hasDamage);
    }

    private void OnCryoPodUpdateAtmosphere(Entity<CryoPodComponent> entity, ref AtmosDeviceUpdateEvent args)
    {
        if (!_nodeContainer.TryGetNode(entity.Owner, entity.Comp.PortName, out PortablePipeNode? portNode))
            return;

        if (!TryComp(entity, out CryoPodAirComponent? cryoPodAir))
            return;

        _atmosphereSystem.React(cryoPodAir.Air, portNode);

        if (portNode.NodeGroup is PipeNet { NodeCount: > 1 } net)
        {
            _gasCanisterSystem.MixContainerWithPipeNet(cryoPodAir.Air, net.Air);
        }
    }

    private void OnGasAnalyzed(Entity<CryoPodComponent> entity, ref GasAnalyzerScanEvent args)
    {
        if (!TryComp(entity, out CryoPodAirComponent? cryoPodAir))
            return;

        args.GasMixtures ??= new List<(string, GasMixture?)>();
        args.GasMixtures.Add((Name(entity.Owner), cryoPodAir.Air));
        // If it's connected to a port, include the port side
        // multiply by volume fraction to make sure to send only the gas inside the analyzed pipe element, not the whole pipe system
        if (_nodeContainer.TryGetNode(entity.Owner, entity.Comp.PortName, out PipeNode? port) && port.Air.Volume != 0f)
        {
            var portAirLocal = port.Air.Clone();
            portAirLocal.Multiply(port.Volume / port.Air.Volume);
            portAirLocal.Volume = port.Volume;
            args.GasMixtures.Add((entity.Comp.PortName, portAirLocal));
        }
    }

    private void OnCryoDeviceLinkSignal(Entity<CryoPodComponent> ent, ref SignalReceivedEvent<ComputerDeviceLinkPayload> args)
    {
        if (args.Port != PortCryoCommandSink && args.Port != PortMachineCommandReceiver)
            return;

        var cmd = args.Data.Command?.Trim().ToLowerInvariant() ?? string.Empty;
        if (cmd is "status" or "status_request")
            EmitCryoPodStatus(ent);
    }

    private void OnCryoComputerPacket(Entity<CryoPodComponent> ent, ref SignalReceivedEvent<ComputerPacket> args)
    {
        if (args.Port != PortCryoCommandSink && args.Port != PortMachineCommandReceiver)
            return;

        var packet = args.Data;
        var cmd = packet.PacketType.ToLowerInvariant();
        if (cmd is "status" or "status_request")
        {
            EmitCryoPodStatus(ent);
            return;
        }

        if (!_powerReceiver.IsPowered(ent.Owner) || Deleted(ent))
            return;

        var actorUid = packet.GetReference("ActorUid") ?? packet.GetReference("Actor");

        switch (cmd)
        {
            case "eject":
            case "eject_patient":
                TryEjectBody(ent.Owner, actorUid is { Valid: true } a && Exists(a) ? a : ent.Owner, ent.Comp);
                EmitCryoPodStatus(ent);
                return;

            case "eject_beaker":
                var ejectUser = actorUid is { Valid: true } u && Exists(u) ? u : (EntityUid?) null;
                TryEjectBeaker(ent, ejectUser);
                EmitCryoPodStatus(ent);
                return;

            case "inject":
            {
                var qtyFloat = packet.GetFloat("Amount", -1f);
                if (qtyFloat < 0f)
                    qtyFloat = packet.GetFloat("Quantity", -1f);
                if (qtyFloat < 0f)
                    qtyFloat = packet.GetFloat("Argument", 5f);

                var qty = FixedPoint2.Clamp(FixedPoint2.New(qtyFloat), FixedPoint2.Zero, FixedPoint2.New(100));
                if (qty > FixedPoint2.Zero)
                    TryInject(ent, qty);
                EmitCryoPodStatus(ent);
                return;
            }
        }
    }

    private void EmitCryoPodStatus(Entity<CryoPodComponent> ent)
    {
        if (!TryComp<DeviceLinkSourceComponent>(ent.Owner, out var srcComp))
            return;

        var pkt = CryoPodStatusPacket.Create();
        var patient = ent.Comp.BodyContainer.ContainedEntity;
        pkt.Set("Powered", _powerReceiver.IsPowered(ent.Owner));
        pkt.Set("Locked", ent.Comp.Locked);
        pkt.Set("HasPatient", patient != null);
        pkt.Set("PatientName", patient != null ? Name(patient.Value) : string.Empty);
        pkt.Set("HasDamage", patient != null && _damageable.GetTotalDamage(patient.Value) > 0);

        if (TryComp<CryoPodAirComponent>(ent.Owner, out var air))
        {
            pkt.Set("Pressure", air.Air.Pressure.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            pkt.Set("Temperature", air.Air.Temperature.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (_deviceLink.GetLinkedSinks((ent.Owner, srcComp), PortCryoStatusSource).Any())
            _deviceLink.InvokePort((ent.Owner, srcComp), PortCryoStatusSource, ref pkt);
        else
            _deviceLink.InvokePort((ent.Owner, srcComp), PortMachineStatusSender, ref pkt);
    }
}

public readonly record struct CryoPodUpdatedEvent(EntityUid CryoPodUid);
