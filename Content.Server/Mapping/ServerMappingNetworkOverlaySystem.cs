using System.Numerics;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Administration.Managers;
using Content.Server.Atmos.Monitor.Systems;
using Content.Server.Atmos.Piping.Components;
using Content.Server.Atmos.Piping.EntitySystems;
using Content.Server.Atmos.Piping.Unary.Components;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Power.NodeGroups;
using Content.Server.Power.SMES;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Administration;
using Content.Shared.APC;
using Content.Shared.Atmos.Components;
using Content.Shared.Atmos.Piping.Binary.Components;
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
    [Dependency] private AirAlarmSystem _airAlarm = default!;
    [Dependency] private AtmosPipeColorSystem _pipeColor = default!;
    [Dependency] private DeviceGuidSystem _deviceGuid = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private PowerNetSystem _powerNet = default!;
    [Dependency] private SharedMapSystem _maps = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    [Dependency] private EntityQuery<ApcComponent> _apcQuery = default!;
    [Dependency] private EntityQuery<ApcPowerProviderComponent> _apcProviderQuery = default!;
    [Dependency] private EntityQuery<AtmosDeviceComponent> _atmosDeviceQuery = default!;
    [Dependency] private EntityQuery<AtmosPipeColorComponent> _pipeColorQuery = default!;
    [Dependency] private EntityQuery<BatteryChargerComponent> _chargerQuery = default!;
    [Dependency] private EntityQuery<BatteryDischargerComponent> _dischargerQuery = default!;
    [Dependency] private EntityQuery<CableComponent> _cableQuery = default!;
    [Dependency] private EntityQuery<GasPipeSensorComponent> _pipeSensorQuery = default!;
    [Dependency] private EntityQuery<GasValveComponent> _gasValveQuery = default!;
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

        if ((flags & MappingNetworkOverlayFlags.AtmosGas) != 0)
            PopulateAtmosGasTiles(mapId, attached, snapshot);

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
        var seenEdgesPerNet = new Dictionary<IBasePowerNet, HashSet<(int, int)>>();
        var anchorPerNet = new Dictionary<IBasePowerNet, (EntityUid Uid, string NodeName, bool IsCable)>();

        // Fallback groups for power nodes that don't yet have a NodeGroup (e.g. freshly placed on paused mapping grids)
        var ungroupedByVoltage = new Dictionary<MappingPowerVoltage, MappingPowerNetData>();
        var seenUngroupedByVoltage = new Dictionary<MappingPowerVoltage, HashSet<EntityUid>>();
        var seenUngroupedConsumersByVoltage = new Dictionary<MappingPowerVoltage, HashSet<EntityUid>>();
        var anchorUngroupedByVoltage = new Dictionary<MappingPowerVoltage, (EntityUid Uid, string NodeName, bool IsCable)>();

        var nextNetId = 1;

        var query = AllEntityQuery<NodeContainerComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var container, out var xform))
        {
            if (xform.MapID != mapId)
                continue;

            var worldPos = _transform.GetWorldPosition(xform);
            var isCable = _cableQuery.HasComp(uid);

            foreach (var (nodeName, node) in container.Nodes)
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
                        seenEdgesPerNet[powerNet] = new HashSet<(int, int)>();
                        anchorPerNet[powerNet] = (uid, nodeName, isCable);
                    }
                    else
                    {
                        var currentAnchor = anchorPerNet[powerNet];
                        if (ShouldReplacePowerAnchor(currentAnchor, uid, nodeName, isCable))
                            anchorPerNet[powerNet] = (uid, nodeName, isCable);
                    }

                    if (seenEntitiesPerNet[powerNet].Add(uid))
                    {
                        data.NodeWorldPositions.Add(worldPos);
                        if (!isCable)
                            data.DeviceWorldPositions.Add(worldPos);

                        AccumulatePowerNodeMetrics(
                            uid,
                            worldPos,
                            mapId,
                            isOnCurrentMap: true,
                            voltage,
                            powerNet,
                            data,
                            seenConsumersPerNet[powerNet],
                            out var entMaxSupply,
                            out var entLoad);
                        directMaxSupplyPerNet[powerNet] += entMaxSupply;
                        directLoadPerNet[powerNet] += entLoad;
                        TryAddPowerHighlightDevice(uid, worldPos, isOnCurrentMap: true, _zLevels.GetDepth(mapId), data.HighlightDevices);
                    }

                    CollectNodeConnectionSegments(
                        uid,
                        worldPos,
                        mapId,
                        node,
                        seenEdgesPerNet[powerNet],
                        data.ConnectionSegments);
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
                        anchorUngroupedByVoltage[voltage] = (uid, nodeName, isCable);
                    }
                    else
                    {
                        var currentAnchor = anchorUngroupedByVoltage[voltage];
                        if (ShouldReplacePowerAnchor(currentAnchor, uid, nodeName, isCable))
                            anchorUngroupedByVoltage[voltage] = (uid, nodeName, isCable);
                    }

                    if (seenUngroupedByVoltage[voltage].Add(uid))
                    {
                        fallbackData.NodeWorldPositions.Add(worldPos);
                        if (!isCable)
                            fallbackData.DeviceWorldPositions.Add(worldPos);

                        AccumulatePowerNodeMetrics(
                            uid,
                            worldPos,
                            mapId,
                            isOnCurrentMap: true,
                            voltage,
                            powerNet: null,
                            fallbackData,
                            seenUngroupedConsumersByVoltage[voltage],
                            out var entMaxSupply,
                            out var entLoad);
                        fallbackData.MaxSupplyW += entMaxSupply;
                        fallbackData.ConsumptionW += entLoad;
                        TryAddPowerHighlightDevice(uid, worldPos, isOnCurrentMap: true, _zLevels.GetDepth(mapId), fallbackData.HighlightDevices);
                    }
                }
            }
        }

        // Include cross-Z-level members of each discovered PowerNet in counts/totals/lists
        // while marking IsOnCurrentMap = false so the client never draws them on the wrong Z-level.
        foreach (var (powerNet, data) in powerGroups)
        {
            if (powerNet is not INodeGroup nodeGroup)
                continue;

            var seenEntities = seenEntitiesPerNet[powerNet];
            var seenConsumers = seenConsumersPerNet[powerNet];

            foreach (var memberNode in nodeGroup.Nodes)
            {
                var memberUid = memberNode.Owner;
                if (TerminatingOrDeleted(memberUid) || !seenEntities.Add(memberUid))
                    continue;

                if (!_xformQuery.TryComp(memberUid, out var memberXform))
                    continue;

                var onCurrentMap = memberXform.MapID == mapId;
                var memberPos = onCurrentMap ? _transform.GetWorldPosition(memberXform) : Vector2.Zero;
                var memberDepth = _zLevels.GetDepth(memberXform.MapID);

                AccumulatePowerNodeMetrics(
                    memberUid,
                    memberPos,
                    mapId,
                    onCurrentMap,
                    data.Voltage,
                    powerNet,
                    data,
                    seenConsumers,
                    out var entMaxSupply,
                    out var entLoad);
                directMaxSupplyPerNet[powerNet] += entMaxSupply;
                directLoadPerNet[powerNet] += entLoad;
                TryAddPowerHighlightDevice(memberUid, memberPos, onCurrentMap, memberDepth, data.HighlightDevices);
            }
        }

        foreach (var (powerNet, data) in powerGroups)
        {
            if (data.NodeWorldPositions.Count == 0)
                continue;

            // On paused mapping maps, Pow3r statistics can be 0 until unpaused; fall back to direct component totals
            var anchor = anchorPerNet[powerNet];
            data.AnchorEntity = GetNetEntity(anchor.Uid);
            data.AnchorNodeName = anchor.NodeName;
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

            var anchor = anchorUngroupedByVoltage[voltage];
            data.AnchorEntity = GetNetEntity(anchor.Uid);
            data.AnchorNodeName = anchor.NodeName;
            PopulateAdjacentFallbackSegments(data.NodeWorldPositions, data.ConnectionSegments);
            data.PotentialConsumptionW = MathF.Max(data.PotentialConsumptionW, data.ConsumptionW);
            SortConsumers(data.Consumers);
            data.LabelWorldPosition = ComputeCentroid(data.NodeWorldPositions);
            snapshot.PowerNets.Add(data);
            snapshot.TotalPowerMaxSupplyW += data.MaxSupplyW;
            snapshot.TotalPowerConsumptionW += data.ConsumptionW;
            snapshot.TotalPowerPotentialConsumptionW += data.PotentialConsumptionW;
        }
    }

    private static bool ShouldReplacePowerAnchor(
        (EntityUid Uid, string NodeName, bool IsCable) current,
        EntityUid candidateUid,
        string candidateNodeName,
        bool candidateIsCable)
    {
        // Prefer single-network cable nodes over multi-network devices (APCs, Substations, SMES)
        // so the anchor uniquely represents this network even before node-name disambiguation.
        if (candidateIsCable != current.IsCable)
            return candidateIsCable;

        if (candidateUid.Id != current.Uid.Id)
            return candidateUid.Id < current.Uid.Id;

        return string.CompareOrdinal(candidateNodeName, current.NodeName) < 0;
    }

    private void TryAddPowerHighlightDevice(
        EntityUid uid,
        Vector2 worldPos,
        bool isOnCurrentMap,
        int zDepth,
        List<MappingPowerDeviceData> devices)
    {
        if (!TryClassifyPowerDevice(uid, out var kind))
            return;

        var name = _metaQuery.TryComp(uid, out var meta) ? meta.EntityName : kind.ToString();
        devices.Add(new MappingPowerDeviceData
        {
            Entity = GetNetEntity(uid),
            Kind = kind,
            Name = name,
            WorldPosition = worldPos,
            IsOnCurrentMap = isOnCurrentMap,
            ZDepth = zDepth,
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
        MapId currentMapId,
        bool isOnCurrentMap,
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

        var zDepth = _xformQuery.TryComp(uid, out var selfXform) ? _zLevels.GetDepth(selfXform.MapID) : 0;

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
                    IsOnCurrentMap = isOnCurrentMap,
                    ZDepth = zDepth,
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
                    IsOnCurrentMap = isOnCurrentMap,
                    ZDepth = zDepth,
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

                var hasRxform = _xformQuery.TryComp(rUid, out var rxform);
                var rOnCurrentMap = hasRxform && rxform!.MapID == currentMapId;
                var rDepth = hasRxform ? _zLevels.GetDepth(rxform!.MapID) : zDepth;
                var rPos = rOnCurrentMap ? _transform.GetWorldPosition(rxform!) : Vector2.Zero;

                data.Consumers.Add(new MappingPowerConsumerData
                {
                    Name = GetEntityDisplayName(rUid),
                    WorldPosition = rPos,
                    CurrentLoadW = current,
                    PotentialLoadW = potential,
                    IsEnabled = !receiver.PowerDisabled,
                    IsOnCurrentMap = rOnCurrentMap,
                    ZDepth = rDepth,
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
        var seenEdgesPerNet = new Dictionary<IPipeNet, HashSet<(int, int)>>();
        var anchorPerNet = new Dictionary<IPipeNet, (EntityUid Uid, string NodeName)>();
        var devicePipeNets = new Dictionary<EntityUid, List<int>>();
        MappingAtmosNetData? ungroupedPipes = null;
        HashSet<EntityUid>? seenUngrouped = null;
        (EntityUid Uid, string NodeName)? ungroupedAnchor = null;
        var nextNetId = 1;

        void RecordDevicePipeNet(EntityUid deviceUid, int netId)
        {
            if (!devicePipeNets.TryGetValue(deviceUid, out var netIds))
            {
                netIds = new List<int>(2);
                devicePipeNets[deviceUid] = netIds;
            }

            if (!netIds.Contains(netId))
                netIds.Add(netId);
        }

        var query = AllEntityQuery<NodeContainerComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var container, out var xform))
        {
            if (xform.MapID != mapId)
                continue;

            var worldPos = _transform.GetWorldPosition(xform);
            var isVent = _ventQuery.HasComp(uid);
            var isScrubber = _scrubberQuery.HasComp(uid);
            var isAtmosBoxDevice = !isVent && !isScrubber &&
                                   (_atmosDeviceQuery.HasComp(uid) ||
                                    _gasValveQuery.HasComp(uid) ||
                                    _pipeSensorQuery.HasComp(uid));

            foreach (var (nodeName, node) in container.Nodes)
            {
                if (node.NodeGroupID != NodeGroupID.Pipe && node.NodeGroup is not IPipeNet)
                    continue;

                MappingAtmosNetData data;
                HashSet<EntityUid> seenSet;
                HashSet<(int, int)>? seenEdges = null;

                if (node.NodeGroup is IPipeNet pipeNet)
                {
                    if (!atmosGroups.TryGetValue(pipeNet, out data!))
                    {
                        data = new MappingAtmosNetData { NetId = nextNetId++ };
                        atmosGroups[pipeNet] = data;
                        seenSet = new HashSet<EntityUid>();
                        seenEntitiesPerNet[pipeNet] = seenSet;
                        seenEdges = new HashSet<(int, int)>();
                        seenEdgesPerNet[pipeNet] = seenEdges;
                        anchorPerNet[pipeNet] = (uid, nodeName);
                    }
                    else
                    {
                        seenSet = seenEntitiesPerNet[pipeNet];
                        seenEdges = seenEdgesPerNet[pipeNet];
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

                if (seenEdges != null)
                    CollectNodeConnectionSegments(uid, worldPos, mapId, node, seenEdges, data.ConnectionSegments);

                if (!seenSet.Add(uid))
                    continue;

                data.PipeWorldPositions.Add(worldPos);
                data.TotalPipeCount++;
                if (isAtmosBoxDevice)
                    data.DeviceWorldPositions.Add(worldPos);

                if (_pipeColorQuery.TryComp(uid, out var pipeColorComp))
                {
                    data.ColorablePipeCount++;
                    data.PipeColor ??= pipeColorComp.Color;
                }

                if (isVent)
                {
                    data.VentCount++;
                    data.CurrentMapVentCount++;
                    data.VentWorldPositions.Add(worldPos);
                    RecordDevicePipeNet(uid, data.NetId);
                }

                if (isScrubber)
                {
                    data.ScrubberCount++;
                    data.CurrentMapScrubberCount++;
                    data.ScrubberWorldPositions.Add(worldPos);
                    RecordDevicePipeNet(uid, data.NetId);
                }
            }
        }

        // Count cross-Z-level members of each discovered IPipeNet so totals (pipes, vents, scrubbers)
        // include all connected Z-levels without ever adding off-map positions to draw lists.
        foreach (var (pipeNet, data) in atmosGroups)
        {
            var seenSet = seenEntitiesPerNet[pipeNet];
            foreach (var memberNode in pipeNet.Nodes)
            {
                var memberUid = memberNode.Owner;
                if (TerminatingOrDeleted(memberUid) || !seenSet.Add(memberUid))
                    continue;

                data.TotalPipeCount++;
                if (_pipeColorQuery.TryComp(memberUid, out var pipeColorComp))
                {
                    data.ColorablePipeCount++;
                    data.PipeColor ??= pipeColorComp.Color;
                }

                if (_ventQuery.HasComp(memberUid))
                {
                    data.VentCount++;
                    RecordDevicePipeNet(memberUid, data.NetId);
                }

                if (_scrubberQuery.HasComp(memberUid))
                {
                    data.ScrubberCount++;
                    RecordDevicePipeNet(memberUid, data.NetId);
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
            PopulateAdjacentFallbackSegments(ungroupedPipes.PipeWorldPositions, ungroupedPipes.ConnectionSegments);
            ungroupedPipes.LabelWorldPosition = ComputeCentroid(ungroupedPipes.PipeWorldPositions);
            snapshot.AtmosNets.Add(ungroupedPipes);
        }

        PopulateAtmosDevices(mapId, snapshot, devicePipeNets);
        PopulateAirAlarms(mapId, snapshot);
    }

    private void CollectNodeConnectionSegments(
        EntityUid uid,
        Vector2 worldPos,
        MapId mapId,
        Node node,
        HashSet<(int, int)> seenEdges,
        List<Vector2> segments)
    {
        if (node.NodeGroup == null || node.ReachableNodes.Count == 0)
            return;

        foreach (var reachable in node.ReachableNodes)
        {
            if (!ReferenceEquals(reachable.NodeGroup, node.NodeGroup))
                continue;

            var otherUid = reachable.Owner;
            if (otherUid == uid || TerminatingOrDeleted(otherUid))
                continue;

            var edgeKey = uid.Id < otherUid.Id ? (uid.Id, otherUid.Id) : (otherUid.Id, uid.Id);
            if (!seenEdges.Add(edgeKey))
                continue;

            if (!_xformQuery.TryComp(otherUid, out var otherXform) || otherXform.MapID != mapId)
                continue;

            var otherPos = _transform.GetWorldPosition(otherXform);
            if ((otherPos - worldPos).LengthSquared() < 0.0001f)
                continue;

            segments.Add(worldPos);
            segments.Add(otherPos);
        }
    }

    private static void PopulateAdjacentFallbackSegments(List<Vector2> positions, List<Vector2> segments)
    {
        const float maxDistSq = 1.05f * 1.05f;
        for (var i = 0; i < positions.Count; i++)
        {
            var a = positions[i];
            for (var j = i + 1; j < positions.Count; j++)
            {
                var b = positions[j];
                var dx = MathF.Abs(a.X - b.X);
                var dy = MathF.Abs(a.Y - b.Y);
                var distSq = dx * dx + dy * dy;
                if (distSq < 0.01f || distSq > maxDistSq)
                    continue;

                if (MathF.Min(dx, dy) > 0.25f)
                    continue;

                segments.Add(a);
                segments.Add(b);
            }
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
