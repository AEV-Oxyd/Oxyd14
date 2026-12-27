using System.Numerics;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Administration.Managers;
using Content.Server.Atmos.Piping.Unary.Components;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Power.NodeGroups;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared.Administration;
using Content.Shared.Mapping;
using Content.Shared.NodeContainer;
using Content.Shared.NodeContainer.NodeGroups;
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
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private PowerNetSystem _powerNet = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    [Dependency] private EntityQuery<BatteryDischargerComponent> _dischargerQuery = default!;
    [Dependency] private EntityQuery<GasVentPumpComponent> _ventQuery = default!;
    [Dependency] private EntityQuery<GasVentScrubberComponent> _scrubberQuery = default!;
    [Dependency] private EntityQuery<MetaDataComponent> _metaQuery = default!;
    [Dependency] private EntityQuery<PowerConsumerComponent> _consumerQuery = default!;
    [Dependency] private EntityQuery<PowerNetworkBatteryComponent> _netBatteryQuery = default!;
    [Dependency] private EntityQuery<PowerSupplierComponent> _supplierQuery = default!;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;

    private const float RefreshIntervalSeconds = 0.75f;

    private readonly Dictionary<ICommonSession, MappingNetworkOverlayFlags> _subscriptions = new();
    private TimeSpan _nextRefresh = TimeSpan.Zero;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeNetworkEvent<MappingNetworkOverlayToggleEvent>(OnToggleOverlay);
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

        RaiseNetworkEvent(snapshot, session);
    }

    private void PopulatePowerData(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var powerGroups = new Dictionary<IBasePowerNet, MappingPowerNetData>();
        var directMaxSupplyPerNet = new Dictionary<IBasePowerNet, float>();
        var directLoadPerNet = new Dictionary<IBasePowerNet, float>();
        var seenEntitiesPerNet = new Dictionary<IBasePowerNet, HashSet<EntityUid>>();

        // Fallback groups for power nodes that don't yet have a NodeGroup (e.g. freshly placed on paused mapping grids)
        var ungroupedByVoltage = new Dictionary<MappingPowerVoltage, MappingPowerNetData>();
        var seenUngroupedByVoltage = new Dictionary<MappingPowerVoltage, HashSet<EntityUid>>();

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
                    }

                    if (seenEntitiesPerNet[powerNet].Add(uid))
                    {
                        var worldPos = _transform.GetWorldPosition(xform);
                        data.NodeWorldPositions.Add(worldPos);
                        AccumulateDirectPowerMetrics(uid, out var entMaxSupply, out var entLoad);
                        directMaxSupplyPerNet[powerNet] += entMaxSupply;
                        directLoadPerNet[powerNet] += entLoad;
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
                    }

                    if (seenUngroupedByVoltage[voltage].Add(uid))
                    {
                        fallbackData.NodeWorldPositions.Add(_transform.GetWorldPosition(xform));
                        AccumulateDirectPowerMetrics(uid, out var entMaxSupply, out var entLoad);
                        fallbackData.MaxSupplyW += entMaxSupply;
                        fallbackData.ConsumptionW += entLoad;
                    }
                }
            }
        }

        foreach (var (powerNet, data) in powerGroups)
        {
            if (data.NodeWorldPositions.Count == 0)
                continue;

            // On paused mapping maps, Pow3r statistics can be 0 until unpaused; fall back to direct component totals
            data.MaxSupplyW = MathF.Max(data.MaxSupplyW, directMaxSupplyPerNet[powerNet]);
            data.ConsumptionW = MathF.Max(data.ConsumptionW, directLoadPerNet[powerNet]);
            data.LabelWorldPosition = ComputeCentroid(data.NodeWorldPositions);

            snapshot.PowerNets.Add(data);
            snapshot.TotalPowerMaxSupplyW += data.MaxSupplyW;
            snapshot.TotalPowerConsumptionW += data.ConsumptionW;
        }

        foreach (var data in ungroupedByVoltage.Values)
        {
            if (data.NodeWorldPositions.Count == 0)
                continue;

            data.LabelWorldPosition = ComputeCentroid(data.NodeWorldPositions);
            snapshot.PowerNets.Add(data);
            snapshot.TotalPowerMaxSupplyW += data.MaxSupplyW;
            snapshot.TotalPowerConsumptionW += data.ConsumptionW;
        }
    }

    private void AccumulateDirectPowerMetrics(EntityUid uid, out float maxSupplyW, out float loadW)
    {
        maxSupplyW = 0f;
        loadW = 0f;

        if (_supplierQuery.TryComp(uid, out var supplier) && supplier.Enabled)
            maxSupplyW += supplier.MaxSupply;

        if (_dischargerQuery.HasComp(uid) && _netBatteryQuery.TryComp(uid, out var netBattery))
            maxSupplyW += netBattery.MaxSupply;

        if (_consumerQuery.TryComp(uid, out var consumer))
            loadW += consumer.DrawRate;
    }

    private void PopulateAtmosData(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var atmosGroups = new Dictionary<IPipeNet, MappingAtmosNetData>();
        var seenEntitiesPerNet = new Dictionary<IPipeNet, HashSet<EntityUid>>();
        MappingAtmosNetData? ungroupedPipes = null;
        HashSet<EntityUid>? seenUngrouped = null;
        var nextNetId = 1;

        var query = AllEntityQuery<NodeContainerComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var container, out var xform))
        {
            if (xform.MapID != mapId)
                continue;

            foreach (var node in container.Nodes.Values)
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
                    }
                    else
                    {
                        seenSet = seenEntitiesPerNet[pipeNet];
                    }
                }
                else
                {
                    ungroupedPipes ??= new MappingAtmosNetData { NetId = nextNetId++ };
                    seenUngrouped ??= new HashSet<EntityUid>();
                    data = ungroupedPipes;
                    seenSet = seenUngrouped;
                }

                if (!seenSet.Add(uid))
                    continue;

                var worldPos = _transform.GetWorldPosition(xform);
                data.PipeWorldPositions.Add(worldPos);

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

        foreach (var data in atmosGroups.Values)
        {
            if (data.PipeWorldPositions.Count == 0)
                continue;

            data.LabelWorldPosition = ComputeCentroid(data.PipeWorldPositions);
            snapshot.AtmosNets.Add(data);
        }

        if (ungroupedPipes is { PipeWorldPositions.Count: > 0 })
        {
            ungroupedPipes.LabelWorldPosition = ComputeCentroid(ungroupedPipes.PipeWorldPositions);
            snapshot.AtmosNets.Add(ungroupedPipes);
        }
    }

    private void PopulateRouterData(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var seenNetworks = new HashSet<int>();
        var seenRouters = new HashSet<EntityUid>();
        var seenLinks = new HashSet<(EntityUid, EntityUid)>();

        // 1. Pull connected RouterNetwork topologies through NetworkRouterSystem
        foreach (var net in _router.GetAllRouterNetworks())
        {
            var hasRouterOnMap = false;

            foreach (var routerUid in net.Routers)
            {
                if (!_xformQuery.TryComp(routerUid, out var xform) || xform.MapID != mapId)
                    continue;

                hasRouterOnMap = true;
                seenRouters.Add(routerUid);

                var worldPos = _transform.GetWorldPosition(xform);
                var range = 0f;
                var label = _metaQuery.TryComp(routerUid, out var meta) ? meta.EntityName : "Router";

                if (TryComp<NetworkRouterComponent>(routerUid, out var rComp))
                {
                    range = rComp.LookupRange;
                    if (!string.IsNullOrWhiteSpace(rComp.NetworkId))
                        label = rComp.NetworkId;
                }

                var cachedDevices = net.RouterCaches.TryGetValue(routerUid, out var cache)
                    ? cache.CachedDevices.Count
                    : 0;

                snapshot.Routers.Add(new MappingRouterNodeData
                {
                    NetworkId = net.NetworkId,
                    Label = label,
                    WorldPosition = worldPos,
                    Range = range,
                    Operational = _router.IsRouterOperational(routerUid),
                    CachedDeviceCount = cachedDevices,
                });

                if (!net.Adjacency.TryGetValue(routerUid, out var peers))
                    continue;

                foreach (var peerUid in peers)
                {
                    if (!_xformQuery.TryComp(peerUid, out var peerXform) || peerXform.MapID != mapId)
                        continue;

                    var edge = routerUid.Id < peerUid.Id ? (routerUid, peerUid) : (peerUid, routerUid);
                    if (!seenLinks.Add(edge))
                        continue;

                    snapshot.RouterLinks.Add(new MappingRouterLinkData
                    {
                        NetworkId = net.NetworkId,
                        FromWorld = worldPos,
                        ToWorld = _transform.GetWorldPosition(peerXform),
                    });
                }
            }

            if (hasRouterOnMap)
                seenNetworks.Add(net.NetworkId);
        }

        // 2. Include paused / non-operational / standalone routers on this map via AllEntityQuery
        var routerQuery = AllEntityQuery<NetworkRouterComponent, TransformComponent>();
        while (routerQuery.MoveNext(out var routerUid, out var rComp, out var xform))
        {
            if (xform.MapID != mapId || !seenRouters.Add(routerUid))
                continue;

            var label = !string.IsNullOrWhiteSpace(rComp.NetworkId)
                ? rComp.NetworkId
                : (_metaQuery.TryComp(routerUid, out var meta) ? meta.EntityName : "Router");

            snapshot.Routers.Add(new MappingRouterNodeData
            {
                NetworkId = 0,
                Label = label,
                WorldPosition = _transform.GetWorldPosition(xform),
                Range = rComp.LookupRange,
                Operational = _router.IsRouterOperational(routerUid),
                CachedDeviceCount = 0,
            });
        }

        snapshot.TotalRouterNetworks = seenNetworks.Count;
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
