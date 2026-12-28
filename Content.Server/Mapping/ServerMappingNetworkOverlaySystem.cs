using System.Numerics;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Administration.Managers;
using Content.Server.Atmos.Piping.Components;
using Content.Server.Atmos.Piping.EntitySystems;
using Content.Server.Atmos.Piping.Unary.Components;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Power.NodeGroups;
using Content.Server.Power.SMES;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared.Administration;
using Content.Shared.APC;
using Content.Shared.Mapping;
using Content.Shared.NodeContainer;
using Content.Shared.NodeContainer.NodeGroups;
using Content.Shared.Power;
using Content.Shared.Power.Components;
using Robust.Server.Player;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server.Mapping;

/// <summary>
/// Streams colored Power, Atmos, and Router network overlay snapshots to authorized mappers
/// while one or more mapping overlays are toggled on.
/// Uses <c>AllEntityQuery</c> so paused/uninitialized mapping grids are always included.
/// </summary>
public sealed partial class ServerMappingNetworkOverlaySystem : EntitySystem
{
    [Dependency] private IAdminManager _admin = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private AtmosPipeColorSystem _pipeColor = default!;
    [Dependency] private DeviceGuidSystem _deviceGuid = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private PowerNetSystem _powerNet = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    [Dependency] private EntityQuery<ApcComponent> _apcQuery = default!;
    [Dependency] private EntityQuery<ApcPowerProviderComponent> _apcProviderQuery = default!;
    [Dependency] private EntityQuery<AtmosPipeColorComponent> _pipeColorQuery = default!;
    [Dependency] private EntityQuery<BatteryChargerComponent> _chargerQuery = default!;
    [Dependency] private EntityQuery<BatteryDischargerComponent> _dischargerQuery = default!;
    [Dependency] private EntityQuery<GasVentPumpComponent> _ventQuery = default!;
    [Dependency] private EntityQuery<GasVentScrubberComponent> _scrubberQuery = default!;
    [Dependency] private EntityQuery<MetaDataComponent> _metaQuery = default!;
    [Dependency] private EntityQuery<NetworkRouterComponent> _routerQuery = default!;
    [Dependency] private EntityQuery<NodeContainerComponent> _nodeContainerQuery = default!;
    [Dependency] private EntityQuery<PowerChargeComponent> _powerChargeQuery = default!;
    [Dependency] private EntityQuery<PowerConsumerComponent> _consumerQuery = default!;
    [Dependency] private EntityQuery<PowerMonitoringDeviceComponent> _powerMonitorQuery = default!;
    [Dependency] private EntityQuery<PowerNetworkBatteryComponent> _netBatteryQuery = default!;
    [Dependency] private EntityQuery<PowerStateComponent> _powerStateQuery = default!;
    [Dependency] private EntityQuery<PowerSupplierComponent> _supplierQuery = default!;
    [Dependency] private EntityQuery<SmesComponent> _smesQuery = default!;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;

    private const float RefreshIntervalSeconds = 0.75f;

    private readonly Dictionary<ICommonSession, MappingNetworkOverlayFlags> _subscriptions = new();
    private TimeSpan _nextRefresh = TimeSpan.Zero;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeNetworkEvent<MappingNetworkOverlayToggleEvent>(OnToggleOverlay);
        SubscribeNetworkEvent<MappingColorAtmosNetEvent>(OnColorAtmosNet);
        SubscribeNetworkEvent<MappingConfigureRouterEvent>(OnConfigureRouter);
        SubscribeNetworkEvent<MappingInspectMachineEvent>(OnInspectMachine);
        SubscribeNetworkEvent<MappingUpdateMachineConfigEvent>(OnUpdateMachineConfig);
        _players.PlayerStatusChanged += OnPlayerStatusChanged;
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _players.PlayerStatusChanged -= OnPlayerStatusChanged;
        _subscriptions.Clear();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (_subscriptions.Count == 0)
            return;

        if (_timing.CurTime < _nextRefresh)
            return;

        _nextRefresh = _timing.CurTime + TimeSpan.FromSeconds(RefreshIntervalSeconds);

        List<ICommonSession>? toRemove = null;
        foreach (var (session, flags) in _subscriptions)
        {
            if (session.Status != SessionStatus.InGame ||
                flags == MappingNetworkOverlayFlags.None ||
                !IsAuthorized(session))
            {
                toRemove ??= new List<ICommonSession>();
                toRemove.Add(session);
                continue;
            }

            SendSnapshot(session, flags);
        }

        if (toRemove != null)
        {
            foreach (var session in toRemove)
                _subscriptions.Remove(session);
        }
    }

    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        if (args.NewStatus == SessionStatus.Disconnected)
            _subscriptions.Remove(args.Session);
    }

    private void OnToggleOverlay(MappingNetworkOverlayToggleEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (ev.Flags == MappingNetworkOverlayFlags.None)
        {
            _subscriptions.Remove(session);
            return;
        }

        if (!IsAuthorized(session))
            return;

        _subscriptions[session] = ev.Flags;
        SendSnapshot(session, ev.Flags);
    }

    private void OnColorAtmosNet(MappingColorAtmosNetEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!IsAuthorized(session))
            return;

        if (!TryGetEntity(ev.AnchorEntity, out var anchorUid) ||
            !_nodeContainerQuery.TryComp(anchorUid.Value, out var container))
        {
            return;
        }

        Node? targetNode = null;
        if (!string.IsNullOrEmpty(ev.AnchorNodeName) &&
            container.Nodes.TryGetValue(ev.AnchorNodeName, out var namedNode) &&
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

        if (targetNode == null)
            return;

        var color = ev.Color.WithAlpha(1f);

        if (targetNode.NodeGroup is IPipeNet pipeNet)
        {
            var visited = new HashSet<EntityUid>();
            foreach (var memberNode in pipeNet.Nodes)
            {
                if (!visited.Add(memberNode.Owner))
                    continue;

                if (_pipeColorQuery.TryComp(memberNode.Owner, out var pipeColorComp))
                    _pipeColor.SetColor(memberNode.Owner, pipeColorComp, color);
            }
        }
        else if (_pipeColorQuery.TryComp(anchorUid.Value, out var singlePipeColor))
        {
            _pipeColor.SetColor(anchorUid.Value, singlePipeColor, color);
        }

        if (_subscriptions.TryGetValue(session, out var flags) && flags != MappingNetworkOverlayFlags.None)
            SendSnapshot(session, flags);
    }

    private void OnConfigureRouter(MappingConfigureRouterEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!IsAuthorized(session))
            return;

        if (!TryGetEntity(ev.RouterEntity, out var routerUid) ||
            !_routerQuery.TryComp(routerUid.Value, out var rComp))
        {
            RaiseNetworkEvent(
                new MappingConfigureRouterResultEvent(ev.RouterEntity, false, "ERROR: Router entity not found."),
                session);
            return;
        }

        var desiredGuid = ev.DeviceGuid.Trim();
        var currentGuid = _router.EnsureDeviceGuid(routerUid.Value);
        if (!string.IsNullOrEmpty(desiredGuid) &&
            !string.Equals(desiredGuid, currentGuid, StringComparison.OrdinalIgnoreCase))
        {
            if (!_deviceGuid.TrySetGuid(routerUid.Value, desiredGuid, out var guidError))
            {
                RaiseNetworkEvent(
                    new MappingConfigureRouterResultEvent(ev.RouterEntity, false, guidError),
                    session);
                return;
            }
        }

        if (!_router.TrySetNetworkConfig((routerUid.Value, rComp), ev.NetworkId, ev.NetworkPassword, out var netMsg))
        {
            RaiseNetworkEvent(
                new MappingConfigureRouterResultEvent(ev.RouterEntity, false, netMsg),
                session);
            return;
        }

        var updatedGuid = _router.EnsureDeviceGuid(routerUid.Value);
        RaiseNetworkEvent(
            new MappingConfigureRouterResultEvent(
                ev.RouterEntity,
                true,
                $"Saved [{updatedGuid}]: {netMsg}"),
            session);

        if (_subscriptions.TryGetValue(session, out var flags) && flags != MappingNetworkOverlayFlags.None)
            SendSnapshot(session, flags);
    }

    private bool IsAuthorized(ICommonSession session)
    {
        return _admin.IsAdmin(session, true) &&
               (_admin.HasAdminFlag(session, AdminFlags.Mapping) ||
                _admin.HasAdminFlag(session, AdminFlags.Debug) ||
                _admin.HasAdminFlag(session, AdminFlags.Host));
    }

    private void SendSnapshot(ICommonSession session, MappingNetworkOverlayFlags flags)
    {
        if (session.AttachedEntity is not { Valid: true } attached ||
            !_xformQuery.TryComp(attached, out var xform) ||
            xform.MapID == MapId.Nullspace)
        {
            return;
        }

        var mapId = xform.MapID;
        var snapshot = new MappingNetworkOverlaySnapshotEvent
        {
            MapId = mapId,
            ActiveFlags = flags,
        };

        if ((flags & MappingNetworkOverlayFlags.Power) != 0)
            PopulatePowerData(mapId, snapshot);

        if ((flags & MappingNetworkOverlayFlags.Atmos) != 0)
            PopulateAtmosData(mapId, snapshot);

        if ((flags & MappingNetworkOverlayFlags.Router) != 0)
            PopulateRouterData(mapId, snapshot);

        if ((flags & MappingNetworkOverlayFlags.Machines) != 0)
            PopulateMachineData(mapId, snapshot);

        RaiseNetworkEvent(snapshot, session);
    }

    private void PopulatePowerData(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var powerGroups = new Dictionary<IBasePowerNet, MappingPowerNetData>();
        var directMaxSupplyPerNet = new Dictionary<IBasePowerNet, float>();
        var directLoadPerNet = new Dictionary<IBasePowerNet, float>();
        var seenEntitiesPerNet = new Dictionary<IBasePowerNet, HashSet<EntityUid>>();
        var seenConsumersPerNet = new Dictionary<IBasePowerNet, HashSet<EntityUid>>();
        var anchorPerNet = new Dictionary<IBasePowerNet, EntityUid>();

        // Fallback groups for power nodes that don't yet have a NodeGroup (e.g. freshly placed on paused mapping grids)
        var ungroupedByVoltage = new Dictionary<MappingPowerVoltage, MappingPowerNetData>();
        var seenUngroupedByVoltage = new Dictionary<MappingPowerVoltage, HashSet<EntityUid>>();
        var seenUngroupedConsumersByVoltage = new Dictionary<MappingPowerVoltage, HashSet<EntityUid>>();
        var anchorUngroupedByVoltage = new Dictionary<MappingPowerVoltage, EntityUid>();

        var nextNetId = 1;

        var query = AllEntityQuery<NodeContainerComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var container, out var xform))
        {
            if (xform.MapID != mapId)
                continue;

            foreach (var node in container.Nodes.Values)
            {
                var isPowerGroupId = node.NodeGroupID is NodeGroupID.HVPower or NodeGroupID.MVPower or NodeGroupID.Apc;
                if (!isPowerGroupId && node.NodeGroup is not IBasePowerNet)
                    continue;

                var voltage = node.NodeGroupID switch
                {
                    NodeGroupID.HVPower => MappingPowerVoltage.HV,
                    NodeGroupID.MVPower => MappingPowerVoltage.MV,
                    _ => MappingPowerVoltage.LV,
                };

                if (node.NodeGroup is IBasePowerNet powerNet)
                {
                    if (!powerGroups.TryGetValue(powerNet, out var data))
                    {
                        var stats = _powerNet.GetNetworkStatistics(powerNet.NetworkNode);
                        data = new MappingPowerNetData
                        {
                            NetId = nextNetId++,
                            Voltage = voltage,
                            MaxSupplyW = stats.SupplyTheoretical,
                            CurrentSupplyW = stats.SupplyCurrent,
                            ConsumptionW = stats.Consumption,
                        };

                        powerGroups[powerNet] = data;
                        directMaxSupplyPerNet[powerNet] = 0f;
                        directLoadPerNet[powerNet] = 0f;
                        seenEntitiesPerNet[powerNet] = new HashSet<EntityUid>();
                        seenConsumersPerNet[powerNet] = new HashSet<EntityUid>();
                        anchorPerNet[powerNet] = uid;
                    }
                    else if (uid.Id < anchorPerNet[powerNet].Id)
                    {
                        anchorPerNet[powerNet] = uid;
                    }

                    if (seenEntitiesPerNet[powerNet].Add(uid))
                    {
                        var worldPos = _transform.GetWorldPosition(xform);
                        data.NodeWorldPositions.Add(worldPos);
                        AccumulatePowerNodeMetrics(
                            uid,
                            worldPos,
                            voltage,
                            powerNet,
                            data,
                            seenConsumersPerNet[powerNet],
                            out var entMaxSupply,
                            out var entLoad);
                        directMaxSupplyPerNet[powerNet] += entMaxSupply;
                        directLoadPerNet[powerNet] += entLoad;
                        TryAddPowerHighlightDevice(uid, worldPos, data.HighlightDevices);
                    }
                }
                else
                {
                    if (!ungroupedByVoltage.TryGetValue(voltage, out var fallbackData))
                    {
                        fallbackData = new MappingPowerNetData
                        {
                            NetId = nextNetId++,
                            Voltage = voltage,
                        };
                        ungroupedByVoltage[voltage] = fallbackData;
                        seenUngroupedByVoltage[voltage] = new HashSet<EntityUid>();
                        seenUngroupedConsumersByVoltage[voltage] = new HashSet<EntityUid>();
                        anchorUngroupedByVoltage[voltage] = uid;
                    }
                    else if (uid.Id < anchorUngroupedByVoltage[voltage].Id)
                    {
                        anchorUngroupedByVoltage[voltage] = uid;
                    }

                    if (seenUngroupedByVoltage[voltage].Add(uid))
                    {
                        var worldPos = _transform.GetWorldPosition(xform);
                        fallbackData.NodeWorldPositions.Add(worldPos);
                        AccumulatePowerNodeMetrics(
                            uid,
                            worldPos,
                            voltage,
                            powerNet: null,
                            fallbackData,
                            seenUngroupedConsumersByVoltage[voltage],
                            out var entMaxSupply,
                            out var entLoad);
                        fallbackData.MaxSupplyW += entMaxSupply;
                        fallbackData.ConsumptionW += entLoad;
                        TryAddPowerHighlightDevice(uid, worldPos, fallbackData.HighlightDevices);
                    }
                }
            }
        }

        foreach (var (powerNet, data) in powerGroups)
        {
            if (data.NodeWorldPositions.Count == 0)
                continue;

            // On paused mapping maps, Pow3r statistics can be 0 until unpaused; fall back to direct component totals
            data.AnchorEntity = GetNetEntity(anchorPerNet[powerNet]);
            data.MaxSupplyW = MathF.Max(data.MaxSupplyW, directMaxSupplyPerNet[powerNet]);
            data.ConsumptionW = MathF.Max(data.ConsumptionW, directLoadPerNet[powerNet]);
            data.PotentialConsumptionW = MathF.Max(data.PotentialConsumptionW, data.ConsumptionW);
            SortConsumers(data.Consumers);
            data.LabelWorldPosition = ComputeCentroid(data.NodeWorldPositions);

            snapshot.PowerNets.Add(data);
            snapshot.TotalPowerMaxSupplyW += data.MaxSupplyW;
            snapshot.TotalPowerConsumptionW += data.ConsumptionW;
            snapshot.TotalPowerPotentialConsumptionW += data.PotentialConsumptionW;
        }

        foreach (var (voltage, data) in ungroupedByVoltage)
        {
            if (data.NodeWorldPositions.Count == 0)
                continue;

            data.AnchorEntity = GetNetEntity(anchorUngroupedByVoltage[voltage]);
            data.PotentialConsumptionW = MathF.Max(data.PotentialConsumptionW, data.ConsumptionW);
            SortConsumers(data.Consumers);
            data.LabelWorldPosition = ComputeCentroid(data.NodeWorldPositions);
            snapshot.PowerNets.Add(data);
            snapshot.TotalPowerMaxSupplyW += data.MaxSupplyW;
            snapshot.TotalPowerConsumptionW += data.ConsumptionW;
            snapshot.TotalPowerPotentialConsumptionW += data.PotentialConsumptionW;
        }
    }

    private void TryAddPowerHighlightDevice(
        EntityUid uid,
        Vector2 worldPos,
        List<MappingPowerDeviceData> devices)
    {
        if (!TryClassifyPowerDevice(uid, out var kind))
            return;

        var name = _metaQuery.TryComp(uid, out var meta) ? meta.EntityName : kind.ToString();
        devices.Add(new MappingPowerDeviceData
        {
            Kind = kind,
            Name = name,
            WorldPosition = worldPos,
        });
    }

    private bool TryClassifyPowerDevice(EntityUid uid, out MappingPowerDeviceKind kind)
    {
        if (_apcQuery.HasComp(uid))
        {
            kind = MappingPowerDeviceKind.Apc;
            return true;
        }

        if (_smesQuery.HasComp(uid))
        {
            kind = MappingPowerDeviceKind.Smes;
            return true;
        }

        if (_powerMonitorQuery.TryComp(uid, out var mon))
        {
            switch (mon.Group)
            {
                case PowerMonitoringConsoleGroup.APC:
                    kind = MappingPowerDeviceKind.Apc;
                    return true;
                case PowerMonitoringConsoleGroup.SMES:
                    kind = MappingPowerDeviceKind.Smes;
                    return true;
                case PowerMonitoringConsoleGroup.Generator:
                    kind = MappingPowerDeviceKind.Generator;
                    return true;
                case PowerMonitoringConsoleGroup.Substation:
                    kind = default;
                    return false;
            }
        }

        if (_supplierQuery.HasComp(uid))
        {
            kind = MappingPowerDeviceKind.Generator;
            return true;
        }

        kind = default;
        return false;
    }

    private void AccumulatePowerNodeMetrics(
        EntityUid uid,
        Vector2 worldPos,
        MappingPowerVoltage voltage,
        IBasePowerNet? powerNet,
        MappingPowerNetData data,
        HashSet<EntityUid> seenConsumers,
        out float maxSupplyW,
        out float loadW)
    {
        maxSupplyW = 0f;
        loadW = 0f;

        if (_supplierQuery.TryComp(uid, out var supplier) &&
            supplier.Enabled &&
            (powerNet == null || ReferenceEquals(supplier.Net, powerNet)))
        {
            maxSupplyW += supplier.MaxSupply;
        }

        if (_dischargerQuery.TryComp(uid, out var discharger) &&
            _netBatteryQuery.TryComp(uid, out var dischargeBattery) &&
            (powerNet == null || ReferenceEquals(discharger.Net, powerNet)))
        {
            maxSupplyW += dischargeBattery.MaxSupply;
        }

        // Direct HV/MV/LV wire consumers (e.g. thrusters, gravity gen, emitters)
        if (_consumerQuery.TryComp(uid, out var consumer) &&
            (powerNet == null || ReferenceEquals(consumer.Net, powerNet)))
        {
            var current = consumer.NetworkLoad.Enabled ? consumer.DrawRate : 0f;
            var potential = GetPotentialPowerDraw(uid, consumer.DrawRate);
            loadW += current;
            if (potential > 0f && seenConsumers.Add(uid))
            {
                data.PotentialConsumptionW += potential;
                data.Consumers.Add(new MappingPowerConsumerData
                {
                    Name = GetEntityDisplayName(uid),
                    WorldPosition = worldPos,
                    CurrentLoadW = current,
                    PotentialLoadW = potential,
                    IsEnabled = consumer.NetworkLoad.Enabled,
                });
            }
        }

        // Battery chargers on HV/MV nets (SMES, Substations, APCs charging from upstream grid)
        if (_chargerQuery.TryComp(uid, out var charger) &&
            _netBatteryQuery.TryComp(uid, out var chargeBattery) &&
            (powerNet != null ? ReferenceEquals(charger.Net, powerNet) : voltage != MappingPowerVoltage.LV))
        {
            var potential = chargeBattery.MaxChargeRate;
            var current = chargeBattery.CurrentReceiving;
            loadW += current;
            if (potential > 0f && seenConsumers.Add(uid))
            {
                data.PotentialConsumptionW += potential;
                data.Consumers.Add(new MappingPowerConsumerData
                {
                    Name = GetEntityDisplayName(uid),
                    WorldPosition = worldPos,
                    CurrentLoadW = current,
                    PotentialLoadW = potential,
                    IsEnabled = chargeBattery.Enabled && chargeBattery.CanCharge,
                });
            }
        }

        // LV APC power receivers linked to this provider
        if (_apcProviderQuery.TryComp(uid, out var provider) &&
            (powerNet != null ? ReferenceEquals(provider.Net, powerNet) : voltage == MappingPowerVoltage.LV))
        {
            foreach (var receiver in provider.LinkedReceivers)
            {
                var rUid = receiver.Owner;
                if (!Exists(rUid) || TerminatingOrDeleted(rUid) || !receiver.NeedsPower)
                    continue;

                if (!seenConsumers.Add(rUid))
                    continue;

                var current = !receiver.PowerDisabled ? receiver.Load : 0f;
                var potential = GetPotentialPowerDraw(rUid, receiver.Load);
                loadW += current;
                data.PotentialConsumptionW += potential;

                var rPos = _xformQuery.TryComp(rUid, out var rxform)
                    ? _transform.GetWorldPosition(rxform)
                    : worldPos;

                data.Consumers.Add(new MappingPowerConsumerData
                {
                    Name = GetEntityDisplayName(rUid),
                    WorldPosition = rPos,
                    CurrentLoadW = current,
                    PotentialLoadW = potential,
                    IsEnabled = !receiver.PowerDisabled,
                });
            }
        }
    }

    private float GetPotentialPowerDraw(EntityUid uid, float baseLoadW)
    {
        var potential = MathF.Max(0f, baseLoadW);

        if (_powerStateQuery.TryComp(uid, out var powerState))
            potential = MathF.Max(potential, powerState.WorkingPowerDraw);

        if (_powerChargeQuery.TryComp(uid, out var powerCharge))
            potential = MathF.Max(potential, powerCharge.ActivePowerUse);

        return potential;
    }

    private string GetEntityDisplayName(EntityUid uid)
    {
        return _metaQuery.TryComp(uid, out var meta) && !string.IsNullOrWhiteSpace(meta.EntityName)
            ? meta.EntityName
            : uid.ToString();
    }

    private static void SortConsumers(List<MappingPowerConsumerData> consumers)
    {
        consumers.Sort(static (a, b) =>
        {
            var cmp = b.PotentialLoadW.CompareTo(a.PotentialLoadW);
            return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    private void PopulateAtmosData(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var atmosGroups = new Dictionary<IPipeNet, MappingAtmosNetData>();
        var seenEntitiesPerNet = new Dictionary<IPipeNet, HashSet<EntityUid>>();
        var anchorPerNet = new Dictionary<IPipeNet, (EntityUid Uid, string NodeName)>();
        MappingAtmosNetData? ungroupedPipes = null;
        HashSet<EntityUid>? seenUngrouped = null;
        (EntityUid Uid, string NodeName)? ungroupedAnchor = null;
        var nextNetId = 1;

        var query = AllEntityQuery<NodeContainerComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var container, out var xform))
        {
            if (xform.MapID != mapId)
                continue;

            foreach (var (nodeName, node) in container.Nodes)
            {
                if (node.NodeGroupID != NodeGroupID.Pipe && node.NodeGroup is not IPipeNet)
                    continue;

                MappingAtmosNetData data;
                HashSet<EntityUid> seenSet;

                if (node.NodeGroup is IPipeNet pipeNet)
                {
                    if (!atmosGroups.TryGetValue(pipeNet, out data!))
                    {
                        data = new MappingAtmosNetData { NetId = nextNetId++ };
                        atmosGroups[pipeNet] = data;
                        seenSet = new HashSet<EntityUid>();
                        seenEntitiesPerNet[pipeNet] = seenSet;
                        anchorPerNet[pipeNet] = (uid, nodeName);
                    }
                    else
                    {
                        seenSet = seenEntitiesPerNet[pipeNet];
                        if (uid.Id < anchorPerNet[pipeNet].Uid.Id)
                            anchorPerNet[pipeNet] = (uid, nodeName);
                    }
                }
                else
                {
                    ungroupedPipes ??= new MappingAtmosNetData { NetId = nextNetId++ };
                    seenUngrouped ??= new HashSet<EntityUid>();
                    if (ungroupedAnchor == null || uid.Id < ungroupedAnchor.Value.Uid.Id)
                        ungroupedAnchor = (uid, nodeName);
                    data = ungroupedPipes;
                    seenSet = seenUngrouped;
                }

                if (!seenSet.Add(uid))
                    continue;

                var worldPos = _transform.GetWorldPosition(xform);
                data.PipeWorldPositions.Add(worldPos);

                if (_pipeColorQuery.TryComp(uid, out var pipeColorComp))
                {
                    data.ColorablePipeCount++;
                    data.PipeColor ??= pipeColorComp.Color;
                }

                if (_ventQuery.HasComp(uid))
                {
                    data.VentCount++;
                    data.VentWorldPositions.Add(worldPos);
                    snapshot.TotalAtmosVents++;
                }

                if (_scrubberQuery.HasComp(uid))
                {
                    data.ScrubberCount++;
                    data.ScrubberWorldPositions.Add(worldPos);
                    snapshot.TotalAtmosScrubbers++;
                }
            }
        }

        foreach (var (pipeNet, data) in atmosGroups)
        {
            if (data.PipeWorldPositions.Count == 0)
                continue;

            var anchor = anchorPerNet[pipeNet];
            data.AnchorEntity = GetNetEntity(anchor.Uid);
            data.AnchorNodeName = anchor.NodeName;
            data.LabelWorldPosition = ComputeCentroid(data.PipeWorldPositions);
            snapshot.AtmosNets.Add(data);
        }

        if (ungroupedPipes is { PipeWorldPositions.Count: > 0 } && ungroupedAnchor != null)
        {
            ungroupedPipes.AnchorEntity = GetNetEntity(ungroupedAnchor.Value.Uid);
            ungroupedPipes.AnchorNodeName = ungroupedAnchor.Value.NodeName;
            ungroupedPipes.LabelWorldPosition = ComputeCentroid(ungroupedPipes.PipeWorldPositions);
            snapshot.AtmosNets.Add(ungroupedPipes);
        }
    }

    private void PopulateRouterData(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        _router.PopulateMappingRouterOverlayData(mapId, snapshot);
    }

    private static Vector2 ComputeCentroid(List<Vector2> points)
    {
        if (points.Count == 0)
            return Vector2.Zero;

        var sum = Vector2.Zero;
        for (var i = 0; i < points.Count; i++)
            sum += points[i];

        var avg = sum / points.Count;

        // Snap label position to the nearest actual node so labels never float in empty space
        var best = points[0];
        var bestDistSq = (best - avg).LengthSquared();
        for (var i = 1; i < points.Count; i++)
        {
            var distSq = (points[i] - avg).LengthSquared();
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = points[i];
            }
        }

        return best;
    }
}
