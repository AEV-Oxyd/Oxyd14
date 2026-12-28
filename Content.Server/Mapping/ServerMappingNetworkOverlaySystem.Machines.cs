using Content.Server.Atmos.Piping.Unary.Components;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared.APC;
using Content.Shared.Atmos.Components;
using Content.Shared.Conveyor;
using Content.Shared.Doors.Components;
using Content.Shared.Doors.Systems;
using Content.Shared.Labels.Components;
using Content.Shared.Labels.EntitySystems;
using Content.Shared.Lock;
using Content.Shared.Mapping;
using Content.Shared.Power.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Player;

namespace Content.Server.Mapping;

public sealed partial class ServerMappingNetworkOverlaySystem
{
    [Dependency] private SharedAirlockSystem _airlocks = default!;
    [Dependency] private BatterySystem _battery = default!;
    [Dependency] private SharedDoorSystem _doors = default!;
    [Dependency] private LabelSystem _labels = default!;
    [Dependency] private LockSystem _locks = default!;
    [Dependency] private PointLightSystem _lights = default!;

    [Dependency] private EntityQuery<ApcPowerReceiverComponent> _apcReceiverQuery = default!;
    [Dependency] private EntityQuery<BatteryComponent> _batteryQuery = default!;
    [Dependency] private EntityQuery<AirlockComponent> _airlockQuery = default!;
    [Dependency] private EntityQuery<DoorBoltComponent> _doorBoltQuery = default!;
    [Dependency] private EntityQuery<LockComponent> _lockQuery = default!;
    [Dependency] private EntityQuery<PointLightComponent> _pointLightQuery = default!;
    [Dependency] private EntityQuery<ConveyorComponent> _conveyorQuery = default!;
    [Dependency] private EntityQuery<GasPressurePumpComponent> _pressurePumpQuery = default!;
    [Dependency] private EntityQuery<LabelComponent> _labelQuery = default!;

    private static readonly List<string> ConveyorStateOptions =
    [
        nameof(ConveyorState.Off),
        nameof(ConveyorState.Forward),
        nameof(ConveyorState.Reverse),
    ];

    private void PopulateMachineData(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var candidates = new Dictionary<EntityUid, MappingMachineCategoryFlags>();

        void AddCandidate(EntityUid uid, TransformComponent xform, MappingMachineCategoryFlags cat)
        {
            if (xform.MapID != mapId || TerminatingOrDeleted(uid))
                return;

            if (candidates.TryGetValue(uid, out var existing))
                candidates[uid] = existing | cat;
            else
                candidates[uid] = cat;
        }

        var apcRecQuery = AllEntityQuery<ApcPowerReceiverComponent, TransformComponent>();
        while (apcRecQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.Power);

        var supQuery = AllEntityQuery<PowerSupplierComponent, TransformComponent>();
        while (supQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.Power);

        var consQuery = AllEntityQuery<PowerConsumerComponent, TransformComponent>();
        while (consQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.Power);

        var batQuery = AllEntityQuery<BatteryComponent, TransformComponent>();
        while (batQuery.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.Anchored)
                AddCandidate(uid, xform, MappingMachineCategoryFlags.Power);
        }

        var apcQuery = AllEntityQuery<ApcComponent, TransformComponent>();
        while (apcQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.Power);

        var airlockQuery = AllEntityQuery<AirlockComponent, TransformComponent>();
        while (airlockQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.DoorLock);

        var boltQuery = AllEntityQuery<DoorBoltComponent, TransformComponent>();
        while (boltQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.DoorLock);

        var lockQuery = AllEntityQuery<LockComponent, TransformComponent>();
        while (lockQuery.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.Anchored)
                AddCandidate(uid, xform, MappingMachineCategoryFlags.DoorLock);
        }

        var convQuery = AllEntityQuery<ConveyorComponent, TransformComponent>();
        while (convQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.Conveyor);

        var pumpQuery = AllEntityQuery<GasPressurePumpComponent, TransformComponent>();
        while (pumpQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.Atmos);

        var ventQuery = AllEntityQuery<GasVentPumpComponent, TransformComponent>();
        while (ventQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.Atmos);

        var scrubQuery = AllEntityQuery<GasVentScrubberComponent, TransformComponent>();
        while (scrubQuery.MoveNext(out var uid, out _, out var xform))
            AddCandidate(uid, xform, MappingMachineCategoryFlags.Atmos);

        var lightQuery = AllEntityQuery<PointLightComponent, TransformComponent>();
        while (lightQuery.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.Anchored)
                AddCandidate(uid, xform, MappingMachineCategoryFlags.Light);
        }

        foreach (var (uid, categories) in candidates)
        {
            if (!_xformQuery.TryComp(uid, out var xform))
                continue;

            var name = _metaQuery.TryComp(uid, out var meta) ? meta.EntityName : uid.ToString();
            snapshot.Machines.Add(new MappingMachineNodeData
            {
                Entity = GetNetEntity(uid),
                Name = name,
                WorldPosition = _transform.GetWorldPosition(xform),
                Categories = categories,
            });
        }
    }

    private void OnInspectMachine(MappingInspectMachineEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!IsAuthorized(session))
            return;

        if (!TryGetEntity(ev.Entity, out var uid) || TerminatingOrDeleted(uid.Value))
            return;

        SendMachineInspectData(session, uid.Value);
    }

    private void SendMachineInspectData(ICommonSession session, EntityUid uid)
    {
        var meta = _metaQuery.TryComp(uid, out var m) ? m : null;
        var inspect = new MappingMachineInspectDataEvent
        {
            Entity = GetNetEntity(uid),
            Name = meta?.EntityName ?? uid.ToString(),
            PrototypeId = meta?.EntityPrototype?.ID ?? string.Empty,
        };

        if (_apcReceiverQuery.TryComp(uid, out var apcRec))
        {
            inspect.Fields.Add(FloatField("Power Receiver", "apc_rec.load", "Power Draw (W)", apcRec.Load));
            inspect.Fields.Add(BoolField("Power Receiver", "apc_rec.disabled", "Power Disabled", apcRec.PowerDisabled));
        }

        if (_supplierQuery.TryComp(uid, out var supplier))
        {
            inspect.Fields.Add(FloatField("Power Supplier", "power_sup.max_supply", "Max Supply (W)", supplier.MaxSupply));
            inspect.Fields.Add(BoolField("Power Supplier", "power_sup.enabled", "Enabled", supplier.Enabled));
        }

        if (_consumerQuery.TryComp(uid, out var consumer))
        {
            inspect.Fields.Add(FloatField("Power Consumer", "power_cons.draw_rate", "Draw Rate (W)", consumer.DrawRate));
        }

        if (_batteryQuery.TryComp(uid, out var battery))
        {
            inspect.Fields.Add(FloatField("Battery", "battery.max_charge", "Max Charge (J)", battery.MaxCharge));
            inspect.Fields.Add(FloatField("Battery", "battery.current_charge", "Current Charge (J)", _battery.GetCharge((uid, battery))));
        }

        if (_apcQuery.TryComp(uid, out var apc))
        {
            inspect.Fields.Add(BoolField("APC", "apc.breaker", "Main Breaker", apc.MainBreakerEnabled));
            inspect.Fields.Add(FloatField("APC", "apc.max_load", "Max Load (W)", apc.MaxLoad));
        }

        if (_airlockQuery.TryComp(uid, out var airlock))
        {
            inspect.Fields.Add(BoolField("Airlock", "airlock.safety", "Safety", airlock.Safety));
            inspect.Fields.Add(BoolField("Airlock", "airlock.emergency", "Emergency Access", airlock.EmergencyAccess));
            inspect.Fields.Add(FloatField("Airlock", "airlock.autoclose_mod", "Auto-Close Delay Mult", airlock.AutoCloseDelayModifier));
        }

        if (_doorBoltQuery.TryComp(uid, out var bolts))
        {
            inspect.Fields.Add(BoolField("Door Bolts", "bolts.down", "Bolts Down", bolts.BoltsDown));
        }

        if (_lockQuery.TryComp(uid, out var lockComp))
        {
            inspect.Fields.Add(BoolField("Lock", "lock.locked", "Locked", lockComp.Locked));
        }

        if (_pointLightQuery.TryComp(uid, out var light))
        {
            var lightColor = light.Color;
            inspect.Fields.Add(BoolField("Point Light", "light.enabled", "Enabled", light.Enabled));
            inspect.Fields.Add(FloatField("Point Light", "light.radius", "Radius", light.Radius));
            inspect.Fields.Add(FloatField("Point Light", "light.energy", "Energy", light.Energy));
            inspect.Fields.Add(new MappingMachineFieldEntry
            {
                Section = "Point Light",
                Key = "light.color",
                Label = "Color (#RRGGBB)",
                Kind = MappingMachineFieldKind.ColorHex,
                StringValue = lightColor.ToHexNoAlpha(),
            });
        }

        if (_conveyorQuery.TryComp(uid, out var conv))
        {
            inspect.Fields.Add(FloatField("Conveyor", "conveyor.speed", "Speed", conv.Speed));
            inspect.Fields.Add(new MappingMachineFieldEntry
            {
                Section = "Conveyor",
                Key = "conveyor.state",
                Label = "State",
                Kind = MappingMachineFieldKind.Enum,
                StringValue = conv.State.ToString(),
                EnumOptions = ConveyorStateOptions,
            });
        }

        if (_pressurePumpQuery.TryComp(uid, out var pump))
        {
            inspect.Fields.Add(BoolField("Pressure Pump", "pump.enabled", "Enabled", pump.Enabled));
            inspect.Fields.Add(FloatField("Pressure Pump", "pump.target_pressure", "Target Pressure (kPa)", pump.TargetPressure));
        }

        if (_ventQuery.TryComp(uid, out var vent))
        {
            inspect.Fields.Add(BoolField("Air Vent", "vent.enabled", "Enabled", vent.Enabled));
            inspect.Fields.Add(FloatField("Air Vent", "vent.ext_bound", "External Bound (kPa)", vent.ExternalPressureBound));
        }

        if (_scrubberQuery.TryComp(uid, out var scrubber))
        {
            inspect.Fields.Add(BoolField("Air Scrubber", "scrubber.enabled", "Enabled", scrubber.Enabled));
            inspect.Fields.Add(BoolField("Air Scrubber", "scrubber.widenet", "Wide Net", scrubber.WideNet));
            inspect.Fields.Add(FloatField("Air Scrubber", "scrubber.transfer_rate", "Transfer Rate (L/s)", scrubber.TransferRate));
        }

        if (_labelQuery.TryComp(uid, out var label))
        {
            inspect.Fields.Add(new MappingMachineFieldEntry
            {
                Section = "Label",
                Key = "label.text",
                Label = "Label Text",
                Kind = MappingMachineFieldKind.String,
                StringValue = label.CurrentLabel ?? string.Empty,
            });
        }

        RaiseNetworkEvent(inspect, session);
    }

    private void OnUpdateMachineConfig(MappingUpdateMachineConfigEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!IsAuthorized(session))
            return;

        if (!TryGetEntity(ev.Entity, out var uidNullable) || TerminatingOrDeleted(uidNullable.Value))
        {
            RaiseNetworkEvent(
                new MappingUpdateMachineConfigResultEvent(ev.Entity, false, "ERROR: Machine entity no longer exists."),
                session);
            return;
        }

        var uid = uidNullable.Value;
        var applied = 0;

        foreach (var upd in ev.Updates)
        {
            switch (upd.Key)
            {
                case "apc_rec.load" when _apcReceiverQuery.TryComp(uid, out var apcRec):
                    apcRec.Load = MathF.Max(0f, upd.FloatValue);
                    Dirty(uid, apcRec);
                    applied++;
                    break;

                case "apc_rec.disabled" when _apcReceiverQuery.TryComp(uid, out var apcRec):
                    apcRec.PowerDisabled = upd.BoolValue;
                    Dirty(uid, apcRec);
                    applied++;
                    break;

                case "power_sup.max_supply" when _supplierQuery.TryComp(uid, out var supplier):
                    supplier.MaxSupply = MathF.Max(0f, upd.FloatValue);
                    applied++;
                    break;

                case "power_sup.enabled" when _supplierQuery.TryComp(uid, out var supplier):
                    supplier.Enabled = upd.BoolValue;
                    applied++;
                    break;

                case "power_cons.draw_rate" when _consumerQuery.TryComp(uid, out var consumer):
                    consumer.DrawRate = MathF.Max(0f, upd.FloatValue);
                    applied++;
                    break;

                case "battery.max_charge" when _batteryQuery.TryComp(uid, out var battery):
                    _battery.SetMaxCharge((uid, battery), MathF.Max(0f, upd.FloatValue));
                    applied++;
                    break;

                case "battery.current_charge" when _batteryQuery.TryComp(uid, out var battery):
                    var clamped = Math.Clamp(upd.FloatValue, 0f, battery.MaxCharge);
                    _battery.SetCharge((uid, battery), clamped);
                    applied++;
                    break;

                case "apc.breaker" when _apcQuery.TryComp(uid, out var apc):
                    apc.MainBreakerEnabled = upd.BoolValue;
                    apc.NeedStateUpdate = true;
                    Dirty(uid, apc);
                    applied++;
                    break;

                case "apc.max_load" when _apcQuery.TryComp(uid, out var apc):
                    apc.MaxLoad = MathF.Max(0f, upd.FloatValue);
                    apc.NeedStateUpdate = true;
                    Dirty(uid, apc);
                    applied++;
                    break;

                case "airlock.safety" when _airlockQuery.TryComp(uid, out var airlock):
                    _airlocks.SetSafety(airlock, upd.BoolValue);
                    Dirty(uid, airlock);
                    applied++;
                    break;

                case "airlock.emergency" when _airlockQuery.TryComp(uid, out var airlock):
                    _airlocks.SetEmergencyAccess((uid, airlock), upd.BoolValue, predicted: false);
                    applied++;
                    break;

                case "airlock.autoclose_mod" when _airlockQuery.TryComp(uid, out var airlock):
                    _airlocks.SetAutoCloseDelayModifier(airlock, Math.Clamp(upd.FloatValue, 0.1f, 20f));
                    Dirty(uid, airlock);
                    applied++;
                    break;

                case "bolts.down" when _doorBoltQuery.TryComp(uid, out var bolts):
                    _doors.SetBoltsDown((uid, bolts), upd.BoolValue, predicted: false);
                    applied++;
                    break;

                case "lock.locked" when _lockQuery.TryComp(uid, out var lockComp):
                    if (upd.BoolValue)
                        _locks.Lock(uid, null, lockComp);
                    else
                        _locks.Unlock(uid, null, lockComp);
                    applied++;
                    break;

                case "light.enabled" when _pointLightQuery.TryComp(uid, out var light):
                    _lights.SetEnabled(uid, upd.BoolValue, light);
                    applied++;
                    break;

                case "light.radius" when _pointLightQuery.TryComp(uid, out var light):
                    _lights.SetRadius(uid, Math.Clamp(upd.FloatValue, 0.5f, 32f), light);
                    applied++;
                    break;

                case "light.energy" when _pointLightQuery.TryComp(uid, out var light):
                    _lights.SetEnergy(uid, Math.Clamp(upd.FloatValue, 0f, 32f), light);
                    applied++;
                    break;

                case "light.color" when _pointLightQuery.TryComp(uid, out var light):
                    var hex = upd.StringValue.Trim();
                    if (!hex.StartsWith('#'))
                        hex = "#" + hex;
                    if (Color.TryFromHex(hex, out var parsedColor))
                    {
                        _lights.SetColor(uid, parsedColor, light);
                        applied++;
                    }
                    break;

                case "conveyor.speed" when _conveyorQuery.TryComp(uid, out var conv):
                    conv.Speed = Math.Clamp(upd.FloatValue, 0f, 20f);
                    Dirty(uid, conv);
                    applied++;
                    break;

                case "conveyor.state" when _conveyorQuery.TryComp(uid, out var conv):
                    if (Enum.TryParse<ConveyorState>(upd.StringValue, true, out var parsedState))
                    {
                        conv.State = parsedState;
                        Dirty(uid, conv);
                        applied++;
                    }
                    break;

                case "pump.enabled" when _pressurePumpQuery.TryComp(uid, out var pump):
                    pump.Enabled = upd.BoolValue;
                    Dirty(uid, pump);
                    applied++;
                    break;

                case "pump.target_pressure" when _pressurePumpQuery.TryComp(uid, out var pump):
                    pump.TargetPressure = Math.Clamp(upd.FloatValue, 0f, pump.MaxTargetPressure);
                    Dirty(uid, pump);
                    applied++;
                    break;

                case "vent.enabled" when _ventQuery.TryComp(uid, out var vent):
                    vent.Enabled = upd.BoolValue;
                    vent.IsDirty = true;
                    applied++;
                    break;

                case "vent.ext_bound" when _ventQuery.TryComp(uid, out var vent):
                    vent.ExternalPressureBound = Math.Clamp(upd.FloatValue, 0f, vent.MaxPressure);
                    vent.IsDirty = true;
                    applied++;
                    break;

                case "scrubber.enabled" when _scrubberQuery.TryComp(uid, out var scrubber):
                    scrubber.Enabled = upd.BoolValue;
                    scrubber.IsDirty = true;
                    applied++;
                    break;

                case "scrubber.widenet" when _scrubberQuery.TryComp(uid, out var scrubber):
                    scrubber.WideNet = upd.BoolValue;
                    scrubber.IsDirty = true;
                    applied++;
                    break;

                case "scrubber.transfer_rate" when _scrubberQuery.TryComp(uid, out var scrubber):
                    scrubber.TransferRate = Math.Clamp(upd.FloatValue, 0f, scrubber.MaxTransferRate);
                    scrubber.IsDirty = true;
                    applied++;
                    break;

                case "label.text" when _labelQuery.TryComp(uid, out _):
                    var text = string.IsNullOrWhiteSpace(upd.StringValue) ? null : upd.StringValue.Trim();
                    _labels.Label(uid, text);
                    applied++;
                    break;
            }
        }

        RaiseNetworkEvent(
            new MappingUpdateMachineConfigResultEvent(ev.Entity, true, $"Updated {applied} field(s)."),
            session);

        SendMachineInspectData(session, uid);

        if (_subscriptions.TryGetValue(session, out var flags) && flags != MappingNetworkOverlayFlags.None)
            SendSnapshot(session, flags);
    }

    private static MappingMachineFieldEntry FloatField(string section, string key, string label, float value)
    {
        return new MappingMachineFieldEntry
        {
            Section = section,
            Key = key,
            Label = label,
            Kind = MappingMachineFieldKind.Float,
            FloatValue = value,
        };
    }

    private static MappingMachineFieldEntry BoolField(string section, string key, string label, bool value)
    {
        return new MappingMachineFieldEntry
        {
            Section = section,
            Key = key,
            Label = label,
            Kind = MappingMachineFieldKind.Bool,
            BoolValue = value,
        };
    }
}
