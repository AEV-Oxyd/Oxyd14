using Content.Server.Atmos.Monitor.Components;
using Content.Server.Atmos.Piping.Unary.Components;
using Content.Server.Atmos.Piping.Unary.EntitySystems;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Piping.Unary.Components;
using Content.Shared.DeviceConfigurator;
using Content.Shared.DeviceConfigurator.Components;
using Content.Shared.DeviceConfigurator.Systems;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.Mapping;
using Content.Shared.NodeContainer;
using Content.Shared.NodeContainer.NodeGroups;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server.Mapping;

public sealed partial class ServerMappingNetworkOverlaySystem
{
    // 1. EntitySystem dependencies
    [Dependency] private DeviceListSystem _deviceList = default!;
    [Dependency] private GasVentPumpSystem _ventPump = default!;
    [Dependency] private GasVentScrubberSystem _ventScrubber = default!;

    // 2. EntityQuery dependencies
    [Dependency] private EntityQuery<AirAlarmComponent> _airAlarmQuery = default!;
    [Dependency] private EntityQuery<DeviceListComponent> _deviceListQuery = default!;
    [Dependency] private EntityQuery<LinkedDeviceNetworkComponent> _linkedDeviceQuery = default!;

    // 7. Methods
    private void PopulateAtmosDevices(
        MapId mapId,
        MappingNetworkOverlaySnapshotEvent snapshot,
        Dictionary<EntityUid, List<int>> devicePipeNets)
    {
        var zStackMaps = CollectZNetworkMapIds(mapId);

        var ventQuery = AllEntityQuery<GasVentPumpComponent, TransformComponent>();
        while (ventQuery.MoveNext(out var uid, out var vent, out var xform))
        {
            if (TerminatingOrDeleted(uid))
                continue;

            var onCurrentMap = xform.MapID == mapId;
            if (!onCurrentMap && !zStackMaps.Contains(xform.MapID))
                continue;

            var netIds = devicePipeNets.TryGetValue(uid, out var linkedNets)
                ? new List<int>(linkedNets)
                : new List<int>();

            snapshot.AtmosDevices.Add(new MappingAtmosDeviceData
            {
                Entity = GetNetEntity(uid),
                Kind = MappingAtmosDeviceKind.Vent,
                Name = GetEntityDisplayName(uid),
                WorldPosition = onCurrentMap ? _transform.GetWorldPosition(xform) : System.Numerics.Vector2.Zero,
                PipeNetId = netIds.Count > 0 ? netIds[0] : 0,
                PipeNetIds = netIds,
                IsOnCurrentMap = onCurrentMap,
                ZDepth = _zLevels.GetDepth(xform.MapID),
                Vent = new MappingAtmosVentSettings
                {
                    Enabled = vent.Enabled,
                    PumpDirection = vent.PumpDirection,
                    PressureChecks = vent.PressureChecks,
                    ExternalPressureBound = vent.ExternalPressureBound,
                    InternalPressureBound = vent.InternalPressureBound,
                    PressureLockoutOverride = vent.PressureLockoutOverride,
                    MaxPressure = vent.MaxPressure,
                },
            });
            snapshot.TotalAtmosVents++;
        }

        var scrubberQuery = AllEntityQuery<GasVentScrubberComponent, TransformComponent>();
        while (scrubberQuery.MoveNext(out var uid, out var scrubber, out var xform))
        {
            if (TerminatingOrDeleted(uid))
                continue;

            var onCurrentMap = xform.MapID == mapId;
            if (!onCurrentMap && !zStackMaps.Contains(xform.MapID))
                continue;

            var netIds = devicePipeNets.TryGetValue(uid, out var linkedNets)
                ? new List<int>(linkedNets)
                : new List<int>();

            var gases = new List<Gas>(scrubber.FilterGases);
            gases.Sort();

            snapshot.AtmosDevices.Add(new MappingAtmosDeviceData
            {
                Entity = GetNetEntity(uid),
                Kind = MappingAtmosDeviceKind.Scrubber,
                Name = GetEntityDisplayName(uid),
                WorldPosition = onCurrentMap ? _transform.GetWorldPosition(xform) : System.Numerics.Vector2.Zero,
                PipeNetId = netIds.Count > 0 ? netIds[0] : 0,
                PipeNetIds = netIds,
                IsOnCurrentMap = onCurrentMap,
                ZDepth = _zLevels.GetDepth(xform.MapID),
                Scrubber = new MappingAtmosScrubberSettings
                {
                    Enabled = scrubber.Enabled,
                    PumpDirection = scrubber.PumpDirection,
                    WideNet = scrubber.WideNet,
                    TransferRate = scrubber.TransferRate,
                    MaxTransferRate = scrubber.MaxTransferRate,
                    FilterGases = gases,
                },
            });
            snapshot.TotalAtmosScrubbers++;
        }

        snapshot.AtmosDevices.Sort(static (a, b) => a.Entity.Id.CompareTo(b.Entity.Id));
    }

    private HashSet<MapId> CollectZNetworkMapIds(MapId mapId)
    {
        var maps = new HashSet<MapId> { mapId };
        if (_zLevels.TryGetZMap(mapId, out var zMap) &&
            _zLevels.TryGetZNetwork(zMap.Owner, out var zNet))
        {
            foreach (var otherMapUid in zNet.Comp.ZLevels.Values)
            {
                if (TryComp<MapComponent>(otherMapUid, out var mapComp) && mapComp.MapId != MapId.Nullspace)
                    maps.Add(mapComp.MapId);
            }
        }

        return maps;
    }

    private void PopulateAirAlarms(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var query = AllEntityQuery<AirAlarmComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.MapID != mapId || TerminatingOrDeleted(uid))
                continue;

            var linkedCount = _deviceListQuery.TryComp(uid, out var deviceList) ? deviceList.Devices.Count : 0;
            var locked = _lockQuery.TryComp(uid, out var lockComp) && lockComp.Locked;
            var powered = !_apcReceiverQuery.TryComp(uid, out var apcRec) || apcRec.Powered;

            snapshot.AirAlarms.Add(new MappingAirAlarmData
            {
                Entity = GetNetEntity(uid),
                Name = GetEntityDisplayName(uid),
                WorldPosition = _transform.GetWorldPosition(xform),
                LinkedDeviceCount = linkedCount,
                Locked = locked,
                Powered = powered,
            });
        }

        snapshot.AirAlarms.Sort(static (a, b) => a.Entity.Id.CompareTo(b.Entity.Id));
    }

    [SubscribeNetworkEvent]
    private void OnLinkAtmosDevicesToAlarm(MappingLinkAtmosDevicesToAlarmEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!IsAuthorized(session))
            return;

        if (!TryGetEntity(ev.AlarmEntity, out var alarmUidNullable) ||
            TerminatingOrDeleted(alarmUidNullable.Value) ||
            !_airAlarmQuery.HasComp(alarmUidNullable.Value))
        {
            RaiseNetworkEvent(
                new MappingLinkAtmosDevicesToAlarmResultEvent(ev.AlarmEntity, false, 0, "Air alarm not found."),
                session);
            return;
        }

        var alarmUid = alarmUidNullable.Value;
        if (!_deviceListQuery.TryComp(alarmUid, out var deviceList))
        {
            RaiseNetworkEvent(
                new MappingLinkAtmosDevicesToAlarmResultEvent(ev.AlarmEntity, false, 0, "Air alarm has no DeviceListComponent."),
                session);
            return;
        }

        var alarmMapId = _xformQuery.TryComp(alarmUid, out var alarmXform) ? alarmXform.MapID : MapId.Nullspace;
        var candidateDevices = new HashSet<EntityUid>();

        if (ev.DeviceEntities is { Count: > 0 })
        {
            for (var i = 0; i < ev.DeviceEntities.Count; i++)
            {
                if (TryGetEntity(ev.DeviceEntities[i], out var devUid) && !TerminatingOrDeleted(devUid.Value))
                    candidateDevices.Add(devUid.Value);
            }
        }
        else if (ev.PipeNetAnchor is { } anchorNet &&
                 TryGetEntity(anchorNet, out var anchorUid) &&
                 _nodeContainerQuery.TryComp(anchorUid.Value, out var container))
        {
            Node? targetNode = null;
            if (!string.IsNullOrEmpty(ev.PipeNetAnchorNodeName) &&
                container.Nodes.TryGetValue(ev.PipeNetAnchorNodeName, out var namedNode) &&
                (namedNode.NodeGroupID == NodeGroupID.Pipe || namedNode.NodeGroup is IPipeNet))
            {
                targetNode = namedNode;
            }
            else
            {
                foreach (var node in container.Nodes.Values)
                {
                    if (node.NodeGroupID == NodeGroupID.Pipe || node.NodeGroup is IPipeNet)
                    {
                        targetNode = node;
                        break;
                    }
                }
            }

            if (targetNode?.NodeGroup is IPipeNet pipeNet)
            {
                foreach (var memberNode in pipeNet.Nodes)
                {
                    var memberUid = memberNode.Owner;
                    if (TerminatingOrDeleted(memberUid))
                        continue;

                    if (_ventQuery.HasComp(memberUid) || _scrubberQuery.HasComp(memberUid))
                        candidateDevices.Add(memberUid);
                }
            }
            else if (_ventQuery.HasComp(anchorUid.Value) || _scrubberQuery.HasComp(anchorUid.Value))
            {
                candidateDevices.Add(anchorUid.Value);
            }
        }

        if (candidateDevices.Count == 0)
        {
            RaiseNetworkEvent(
                new MappingLinkAtmosDevicesToAlarmResultEvent(ev.AlarmEntity, false, 0, "No vents or scrubbers found to link."),
                session);
            return;
        }

        var toLink = new List<EntityUid>(candidateDevices.Count);
        var skippedOtherMap = 0;

        foreach (var devUid in candidateDevices)
        {
            if (!HasComp<DeviceNetworkComponent>(devUid))
                continue;

            if (_xformQuery.TryComp(devUid, out var devXform) && devXform.MapID != alarmMapId)
            {
                skippedOtherMap++;
                continue;
            }

            EnsureComp<LinkedDeviceNetworkComponent>(devUid);
            toLink.Add(devUid);
        }

        if (toLink.Count == 0)
        {
            var reason = skippedOtherMap > 0
                ? $"Skipped {skippedOtherMap} device(s) on other Z-levels (DeviceList only supports same-level links)."
                : "No linkable vents or scrubbers found.";
            RaiseNetworkEvent(
                new MappingLinkAtmosDevicesToAlarmResultEvent(ev.AlarmEntity, false, 0, reason),
                session);
            return;
        }

        // Ensure device limit doesn't block mapper bulk-linking a large pipe net
        var projectedTotal = ev.ReplaceExisting ? toLink.Count : deviceList.Devices.Count + toLink.Count;
        _deviceList.EnsureDeviceLimit((alarmUid, deviceList), projectedTotal);

        var result = _deviceList.UpdateDeviceList((alarmUid, deviceList), toLink.ToArray(), merge: !ev.ReplaceExisting);
        if (result != DeviceListUpdateResult.UpdateOk)
        {
            RaiseNetworkEvent(
                new MappingLinkAtmosDevicesToAlarmResultEvent(ev.AlarmEntity, false, 0, $"Failed to link devices: {result}"),
                session);
            return;
        }

        _airAlarm.UpdateUI(alarmUid);

        if (_subscriptions.TryGetValue(session, out var flags) && flags != MappingNetworkOverlayFlags.None)
            SendSnapshot(session, flags);

        var extra = skippedOtherMap > 0 ? $" ({skippedOtherMap} on other Z-levels skipped)" : string.Empty;
        RaiseNetworkEvent(
            new MappingLinkAtmosDevicesToAlarmResultEvent(
                ev.AlarmEntity,
                true,
                toLink.Count,
                $"Linked {toLink.Count} device(s) to {GetEntityDisplayName(alarmUid)}{extra}."),
            session);
    }

    [SubscribeNetworkEvent]
    private void OnConfigureAtmosDevices(MappingConfigureAtmosDevicesEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!IsAuthorized(session))
            return;

        if (ev.Entities == null || ev.Entities.Count == 0)
        {
            RaiseNetworkEvent(
                new MappingConfigureAtmosDevicesResultEvent(false, 0, 0, "No vents or scrubbers selected."),
                session);
            return;
        }

        var hasVentPatch = ev.VentPatch is { HasAnyField: true };
        var hasScrubberPatch = ev.ScrubberPatch is { HasAnyField: true };
        if (!hasVentPatch && !hasScrubberPatch)
        {
            RaiseNetworkEvent(
                new MappingConfigureAtmosDevicesResultEvent(false, 0, 0, "No settings specified to update."),
                session);
            return;
        }

        var seen = new HashSet<EntityUid>(ev.Entities.Count);
        var updatedVents = 0;
        var updatedScrubbers = 0;

        for (var i = 0; i < ev.Entities.Count; i++)
        {
            if (!TryGetEntity(ev.Entities[i], out var uidNullable) || TerminatingOrDeleted(uidNullable.Value))
                continue;

            var uid = uidNullable.Value;
            if (!seen.Add(uid))
                continue;

            if (hasVentPatch && _ventQuery.TryComp(uid, out var vent))
            {
                ApplyVentPatch(uid, vent, ev.VentPatch!);
                updatedVents++;
            }

            if (hasScrubberPatch && _scrubberQuery.TryComp(uid, out var scrubber))
            {
                ApplyScrubberPatch(uid, scrubber, ev.ScrubberPatch!);
                updatedScrubbers++;
            }
        }

        if (updatedVents == 0 && updatedScrubbers == 0)
        {
            RaiseNetworkEvent(
                new MappingConfigureAtmosDevicesResultEvent(false, 0, 0, "No matching vents or scrubbers found."),
                session);
            return;
        }

        // Push updated snapshot before the result event so the client immediately sees fresh device state.
        if (_subscriptions.TryGetValue(session, out var flags) && flags != MappingNetworkOverlayFlags.None)
            SendSnapshot(session, flags);

        var message = (updatedVents, updatedScrubbers) switch
        {
            (> 0, > 0) => $"Updated {updatedVents} vent(s) and {updatedScrubbers} scrubber(s).",
            (> 0, 0) => updatedVents == 1 ? "Updated 1 vent." : $"Updated {updatedVents} vents.",
            (0, > 0) => updatedScrubbers == 1 ? "Updated 1 scrubber." : $"Updated {updatedScrubbers} scrubbers.",
            _ => "No devices updated.",
        };

        RaiseNetworkEvent(
            new MappingConfigureAtmosDevicesResultEvent(true, updatedVents, updatedScrubbers, message),
            session);
    }

    private void ApplyVentPatch(EntityUid uid, GasVentPumpComponent vent, MappingAtmosVentPatch patch)
    {
        if (patch.Enabled.HasValue)
            vent.Enabled = patch.Enabled.Value;

        if (patch.PumpDirection is { } direction && Enum.IsDefined(direction))
            vent.PumpDirection = direction;

        if (patch.ExternalBoundEnabled.HasValue)
        {
            vent.PressureChecks = patch.ExternalBoundEnabled.Value
                ? vent.PressureChecks | VentPressureBound.ExternalBound
                : vent.PressureChecks & ~VentPressureBound.ExternalBound;
        }

        if (patch.InternalBoundEnabled.HasValue)
        {
            vent.PressureChecks = patch.InternalBoundEnabled.Value
                ? vent.PressureChecks | VentPressureBound.InternalBound
                : vent.PressureChecks & ~VentPressureBound.InternalBound;
        }

        if (patch.ExternalPressureBound is { } extBound && float.IsFinite(extBound))
            vent.ExternalPressureBound = Math.Clamp(extBound, 0f, vent.MaxPressure);

        if (patch.InternalPressureBound is { } intBound && float.IsFinite(intBound))
            vent.InternalPressureBound = Math.Clamp(intBound, 0f, vent.MaxPressure);

        if (patch.PressureLockoutOverride.HasValue)
            vent.PressureLockoutOverride = patch.PressureLockoutOverride.Value;

        vent.IsDirty = true;
        _ventPump.UpdateState(uid, vent);
    }

    private void ApplyScrubberPatch(EntityUid uid, GasVentScrubberComponent scrubber, MappingAtmosScrubberPatch patch)
    {
        if (patch.Enabled.HasValue)
            scrubber.Enabled = patch.Enabled.Value;

        if (patch.PumpDirection is { } direction && Enum.IsDefined(direction))
            scrubber.PumpDirection = direction;

        if (patch.WideNet.HasValue)
            scrubber.WideNet = patch.WideNet.Value;

        if (patch.TransferRate is { } rate && float.IsFinite(rate))
            scrubber.TransferRate = Math.Clamp(rate, 0f, scrubber.MaxTransferRate);

        if (patch.FilterGases != null)
        {
            scrubber.FilterGases.Clear();
            foreach (var gas in patch.FilterGases)
            {
                if (Enum.IsDefined(gas))
                    scrubber.FilterGases.Add(gas);
            }
        }
        else
        {
            if (patch.AddFilterGases != null)
            {
                foreach (var gas in patch.AddFilterGases)
                {
                    if (Enum.IsDefined(gas))
                        scrubber.FilterGases.Add(gas);
                }
            }

            if (patch.RemoveFilterGases != null)
            {
                foreach (var gas in patch.RemoveFilterGases)
                    scrubber.FilterGases.Remove(gas);
            }
        }

        scrubber.IsDirty = true;
        _ventScrubber.UpdateState(uid, scrubber);
    }
}
