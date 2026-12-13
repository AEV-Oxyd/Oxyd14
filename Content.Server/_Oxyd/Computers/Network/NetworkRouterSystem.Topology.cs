using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.Framework;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;

namespace Content.Server._Oxyd.Computers.Network;

public sealed partial class NetworkRouterSystem
{
    public List<Entity<NetworkRouterComponent>> GetRoutersCoveringEntity(
        EntityUid origin,
        float maxRange = RouterLookupRange,
        bool requireOperational = true)
    {
        var results = new List<Entity<NetworkRouterComponent>>();
        var carrier = GetCarrierEntity(origin);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
            return results;

        var originCoords = _transform.GetMapCoordinates(carrier);
        if (originCoords.MapId == MapId.Nullspace)
            return results;

        var seen = new HashSet<EntityUid>();
        _xformQuery.TryComp(carrier, out var xform);

        void TryAddRouter(EntityUid rUid)
        {
            if (!seen.Add(rUid) || !_routerQuery.TryComp(rUid, out var rComp))
                return;

            if (requireOperational && !IsRouterOperational(rUid))
                return;

            if (rComp.IsMobileRouter && ResolveMobileRouterUplink((rUid, rComp)) == null)
                return;

            if (!rComp.AllowCrossGridAndSpace)
            {
                if (xform?.GridUid is not { Valid: true } originGridUid ||
                    !_xformQuery.TryComp(rUid, out var rXform) ||
                    rXform.GridUid != originGridUid)
                {
                    return;
                }
            }

            var rCoords = _transform.GetMapCoordinates(rUid);
            if (rCoords.MapId != originCoords.MapId)
                return;

            var effectiveRange = MathF.Min(maxRange, GetRouterRange(rUid, rComp));
            if ((rCoords.Position - originCoords.Position).LengthSquared() <= effectiveRange * effectiveRange)
                results.Add((rUid, rComp));
        }

        if (xform != null && xform.GridUid is { Valid: true } gridUid)
        {
            var localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gridUid));
            var chunkIdx = ChunkEntitySystem.GetChunkIndices(localPos);
            if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) &&
                _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
            {
                foreach (var rUid in netChunk.StaticRouters)
                    TryAddRouter(rUid);
            }
        }

        if (TryGetRegistry(out var reg))
        {
            foreach (var rUid in reg!.UnindexedRouters)
                TryAddRouter(rUid);

            // Include anchored cross-grid/space routers on other grids on the same map.
            if (reg.AnchoredRoutersByMap.TryGetValue(originCoords.MapId, out var mapRouters))
            {
                foreach (var rUid in mapRouters)
                    TryAddRouter(rUid);
            }
        }

        var mobileRouterQuery = EntityQueryEnumerator<ActiveMobileRouterComponent>();
        while (mobileRouterQuery.MoveNext(out var mrUid, out _))
            TryAddRouter(mrUid);

        return results;
    }

    public Entity<NetworkRouterComponent>? FindClosestRouterForDevice(EntityUid deviceUid, float maxRange = RouterLookupRange)
    {
        var carrier = GetCarrierEntity(deviceUid);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
            return null;

        var coords = _transform.GetMapCoordinates(carrier);
        if (coords.MapId == MapId.Nullspace)
            return null;

        Entity<NetworkRouterComponent>? best = null;
        var bestDist = float.MaxValue;

        foreach (var rEnt in GetRoutersCoveringEntity(deviceUid, maxRange))
        {
            if (!CanConnect(rEnt, deviceUid))
                continue;

            var dist = (_transform.GetMapCoordinates(rEnt.Owner).Position - coords.Position).LengthSquared();
            if (dist < bestDist)
            {
                bestDist = dist;
                best = rEnt;
            }
        }

        return best;
    }

    public bool CanConnect(Entity<NetworkRouterComponent> router, EntityUid deviceUid)
    {
        if (!Exists(router.Owner) || TerminatingOrDeleted(router.Owner) || !IsRouterOperational(router.Owner))
            return false;

        if (!Exists(deviceUid) || TerminatingOrDeleted(deviceUid))
            return false;

        var guid = _guid.GetGuid(deviceUid);
        if (!string.IsNullOrEmpty(guid) && router.Comp.BlacklistedGuids.Contains(guid))
            return false;

        var compUid = UnwrapComputerEntity(deviceUid);
        if (compUid != deviceUid)
        {
            var compGuid = _guid.GetGuid(compUid);
            if (!string.IsNullOrEmpty(compGuid) && router.Comp.BlacklistedGuids.Contains(compGuid))
                return false;
        }

        if (_computerQuery.TryComp(compUid, out var oxyd))
        {
            if (!oxyd.IsBooted || oxyd.NetworkWireCut || oxyd.PowerWireCut || oxyd.NetworkDisconnected ||
                (oxyd.RequirePowerToBoot && !oxyd.IsPowered))
                return false;
            if (!HasActiveNetworkCard(compUid))
                return false;
            if (!CanRouterAcceptCredentials(router, oxyd))
                return false;
        }

        return true;
    }

    private static bool CanRouterAcceptCredentials(Entity<NetworkRouterComponent> router, OxydComputerComponent oxyd)
    {
        if (oxyd.HostMachine == router.Owner)
            return true;

        var routerId = router.Comp.NetworkId;
        var routerPw = router.Comp.NetworkPassword;
        var compSsid = oxyd.NetworkSsid;

        if (!string.IsNullOrEmpty(compSsid))
        {
            if (!string.Equals(routerId, compSsid, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrEmpty(routerPw) &&
                !string.Equals(routerPw, oxyd.NetworkPassword, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        // Unconfigured computers cannot auto-connect to password-protected routers.
        return string.IsNullOrEmpty(routerPw);
    }

    public List<(string NetworkId, bool RequiresPassword, bool IsConnected)> GetAvailableNetworksForComputer(EntityUid compUid)
    {
        var unwrapped = UnwrapComputerEntity(compUid);
        var currentRouter = FindNearestRouter(unwrapped);
        var seen = new Dictionary<string, (string NetworkId, bool RequiresPassword, bool IsConnected)>(StringComparer.OrdinalIgnoreCase);

        foreach (var rEnt in GetRoutersCoveringEntity(unwrapped))
        {
            if (IsDeviceBlacklistedOnRouter(rEnt.Owner, unwrapped))
                continue;

            var netId = string.IsNullOrEmpty(rEnt.Comp.NetworkId) ? "(Default Open)" : rEnt.Comp.NetworkId;
            var reqPw = !string.IsNullOrEmpty(rEnt.Comp.NetworkPassword);
            var isConnected = currentRouter != null && currentRouter.Value.Owner == rEnt.Owner;

            if (seen.TryGetValue(netId, out var existing))
            {
                seen[netId] = (netId, existing.RequiresPassword || reqPw, existing.IsConnected || isConnected);
            }
            else
            {
                seen[netId] = (netId, reqPw, isConnected);
            }
        }

        return seen.Values.OrderBy(v => v.NetworkId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public float GetRouterRange(EntityUid routerUid, NetworkRouterComponent? comp = null)
    {
        if (_routerQuery.Resolve(routerUid, ref comp, false) && comp.LookupRange > 0f)
            return comp.LookupRange;
        return RouterLookupRange;
    }

    public void SetRouterLookupRange(EntityUid routerUid, float range)
    {
        if (!_routerQuery.TryComp(routerUid, out var router))
            return;

        router.LookupRange = MathF.Max(0.5f, range);
        RefreshRouterChunkIndex(routerUid);
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    public void SetRouterWirelessPeerRange(EntityUid routerUid, float peerRange)
    {
        if (!_routerQuery.TryComp(routerUid, out var router))
            return;

        router.WirelessPeerRange = MathF.Max(0f, peerRange);
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    public bool LinkRouters(EntityUid routerA, EntityUid routerB)
    {
        if (routerA == routerB ||
            !Exists(routerA) || TerminatingOrDeleted(routerA) ||
            !Exists(routerB) || TerminatingOrDeleted(routerB))
        {
            return false;
        }

        if (!_routerQuery.TryComp(routerA, out var compA) || !_routerQuery.TryComp(routerB, out var compB))
            return false;

        var added = compA.ExplicitPeerRouters.Add(routerB);
        added |= compB.ExplicitPeerRouters.Add(routerA);
        if (added)
            MarkRouterNetworkTopologyDirty();

        return true;
    }

    public bool UnlinkRouters(EntityUid routerA, EntityUid routerB)
    {
        var removed = false;
        if (_routerQuery.TryComp(routerA, out var compA))
            removed |= compA.ExplicitPeerRouters.Remove(routerB);
        if (_routerQuery.TryComp(routerB, out var compB))
            removed |= compB.ExplicitPeerRouters.Remove(routerA);

        if (removed)
            MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);

        return removed;
    }

    private void CleanupRouterPeerLinks(EntityUid routerUid, NetworkRouterComponent router)
    {
        if (router.ExplicitPeerRouters.Count == 0)
            return;

        foreach (var peerUid in router.ExplicitPeerRouters)
        {
            if (_routerQuery.TryComp(peerUid, out var peerComp))
                peerComp.ExplicitPeerRouters.Remove(routerUid);
        }

        router.ExplicitPeerRouters.Clear();
    }

    private bool IsEntityWithinRouterRange(EntityUid routerUid, EntityUid deviceUid)
    {
        var rCoords = _transform.GetMapCoordinates(routerUid);
        if (rCoords.MapId == MapId.Nullspace)
            return true;

        var carrier = GetCarrierEntity(deviceUid);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
            return false;

        var dCoords = _transform.GetMapCoordinates(carrier);
        if (dCoords.MapId != rCoords.MapId)
            return false;

        if (_routerQuery.TryComp(routerUid, out var rComp) && !rComp.AllowCrossGridAndSpace)
        {
            var rGrid = Transform(routerUid).GridUid;
            var dGrid = Transform(carrier).GridUid;
            if (rGrid != null && dGrid != rGrid)
                return false;
        }

        var range = GetRouterRange(routerUid);
        return (rCoords.Position - dCoords.Position).LengthSquared() <= range * range;
    }

    public void MarkRouterNetworkTopologyDirty(bool validateActiveRoutes = false)
    {
        if (!TryGetRegistry(out var reg))
            return;

        reg!.TopologyDirty = true;
        if (validateActiveRoutes && HasAnyActiveTransitConnections())
        {
            EnsureRouterNetworksBuilt();
            ValidateActiveCrossRouterConnections();
        }

        var ev = new NetworkResearchServiceChangedEvent(null, true);
        RaiseLocalEvent(ref ev);
    }

    private bool HasAnyActiveTransitConnections()
    {
        var query = EntityQueryEnumerator<ActiveRouterTransitConnectionsComponent>();
        return query.MoveNext(out _, out _);
    }

    private void EnsureRouterNetworksBuilt()
    {
        var reg = GetOrCreateRegistry();
        if (reg == null || !reg.TopologyDirty)
            return;

        RebuildRouterNetworks(reg);
    }

    private void RebuildRouterNetworks(NetworkRouterRegistrySingletonComponent reg)
    {
        reg.Networks.Clear();
        reg.RouterToNetwork.Clear();
        reg.TopologyDirty = false;

        var activeRouters = new List<(EntityUid Uid, NetworkRouterComponent Comp, MapCoordinates Coords, EntityUid? GridUid, float PeerRange)>();
        var activeSet = new HashSet<EntityUid>();

        var query = EntityQueryEnumerator<NetworkRouterComponent>();
        while (query.MoveNext(out var rUid, out var rComp))
        {
            if (rComp.IsMobileRouter || TerminatingOrDeleted(rUid) || !IsRouterOperational(rUid))
                continue;

            var cache = EnsureComp<RouterDeviceCacheComponent>(rUid);
            if (!cache.CacheInitialized)
                RebuildRouterDeviceCache(rUid);
            else
                EnsureTypedCacheBuckets(cache);

            var coords = _transform.GetMapCoordinates(rUid);
            var gridUid = _xformQuery.TryComp(rUid, out var rXform) && rXform.GridUid is { Valid: true } g ? g : (EntityUid?) null;
            var peerRange = MathF.Max(0f, rComp.WirelessPeerRange);
            activeRouters.Add((rUid, rComp, coords, gridUid, peerRange));
            activeSet.Add(rUid);
        }

        if (activeRouters.Count == 0)
            return;

        var adj = new Dictionary<EntityUid, HashSet<EntityUid>>(activeRouters.Count);
        foreach (var (rUid, _, _, _, _) in activeRouters)
            adj[rUid] = new HashSet<EntityUid>();

        void Connect(EntityUid a, EntityUid b)
        {
            if (a == b || !activeSet.Contains(a) || !activeSet.Contains(b))
                return;

            adj[a].Add(b);
            adj[b].Add(a);
        }

        // 1) Opt-in wireless router-to-router peering when both routers have WirelessPeerRange > 0
        // and know each other's network password (when password-protected).
        for (var i = 0; i < activeRouters.Count; i++)
        {
            var (aUid, aComp, aCoords, aGrid, aPeerRange) = activeRouters[i];
            if (aPeerRange <= 0f || aCoords.MapId == MapId.Nullspace)
                continue;

            for (var j = i + 1; j < activeRouters.Count; j++)
            {
                var (bUid, bComp, bCoords, bGrid, bPeerRange) = activeRouters[j];
                if (bPeerRange <= 0f || bCoords.MapId != aCoords.MapId)
                    continue;

                if (!aComp.AllowCrossGridAndSpace && !bComp.AllowCrossGridAndSpace &&
                    (aGrid == null || aGrid != bGrid))
                {
                    continue;
                }

                if (!CanRoutersAutoLink(aComp, bComp))
                    continue;

                var minRange = MathF.Min(aPeerRange, bPeerRange);
                if ((aCoords.Position - bCoords.Position).LengthSquared() <= minRange * minRange)
                    Connect(aUid, bUid);
            }
        }

        // 2) Explicit peer links & 3) DeviceLink peer links between routers.
        foreach (var (rUid, rComp, _, _, _) in activeRouters)
        {
            foreach (var peerUid in rComp.ExplicitPeerRouters)
                Connect(rUid, peerUid);

            if (_sourceQuery.TryComp(rUid, out var srcComp))
            {
                foreach (var portId in _deviceLink.GetSourcePortIds((rUid, srcComp)))
                {
                    foreach (var sinkEnt in _deviceLink.GetLinkedSinks((rUid, srcComp), portId))
                    {
                        if (sinkEnt != rUid && activeSet.Contains(sinkEnt))
                            Connect(rUid, sinkEnt);
                    }
                }
            }
        }

        // Partition operational routers into connected components (one RouterNetwork each).
        var visited = new HashSet<EntityUid>(activeRouters.Count);
        var bfs = new Queue<EntityUid>();

        foreach (var (seedUid, _, _, _, _) in activeRouters)
        {
            if (!visited.Add(seedUid))
                continue;

            var network = new RouterNetwork(reg.NextNetworkId++);
            var members = new List<EntityUid>();
            bfs.Enqueue(seedUid);

            while (bfs.Count > 0)
            {
                var cur = bfs.Dequeue();
                members.Add(cur);

                var cache = EnsureComp<RouterDeviceCacheComponent>(cur);
                network.AddRouter(cur, cache);
                reg.RouterToNetwork[cur] = network;

                foreach (var neighbor in adj[cur])
                {
                    if (visited.Add(neighbor))
                        bfs.Enqueue(neighbor);
                }
            }

            foreach (var member in members)
            {
                foreach (var neighbor in adj[member])
                    network.AddLink(member, neighbor);
            }

            SyncMergedDnsRecordsOnNetwork(network);
            reg.Networks[network.NetworkId] = network;
        }
    }

    public RouterNetwork? GetRouterNetwork(EntityUid routerUid)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return null;

        if (_routerQuery.TryComp(routerUid, out var rComp) && rComp.IsMobileRouter)
        {
            var uplink = ResolveMobileRouterUplink((routerUid, rComp));
            return uplink != null ? GetRouterNetwork(uplink.Value.Owner) : null;
        }

        EnsureRouterNetworksBuilt();
        if (!TryGetRegistry(out var reg))
            return null;

        return reg!.RouterToNetwork.TryGetValue(routerUid, out var net) ? net : null;
    }

    private Entity<NetworkRouterComponent>? ResolveMobileRouterUplink(Entity<NetworkRouterComponent> mobileRouter)
    {
        if (!mobileRouter.Comp.IsMobileRouter || !IsRouterOperational(mobileRouter.Owner))
        {
            mobileRouter.Comp.UplinkStaticRouter = null;
            return null;
        }

        if (mobileRouter.Comp.UplinkStaticRouter is { Valid: true } existingUid &&
            _routerQuery.TryComp(existingUid, out var existingComp) &&
            !existingComp.IsMobileRouter &&
            IsRouterOperational(existingUid) &&
            IsMobileRouterInRangeOfStatic(mobileRouter, (existingUid, existingComp)))
        {
            return (existingUid, existingComp);
        }

        return RefreshMobileRouterUplink(mobileRouter);
    }

    private Entity<NetworkRouterComponent>? RefreshMobileRouterUplink(Entity<NetworkRouterComponent> mobileRouter)
    {
        if (!mobileRouter.Comp.IsMobileRouter || !IsRouterOperational(mobileRouter.Owner))
        {
            mobileRouter.Comp.UplinkStaticRouter = null;
            return null;
        }

        var carrier = GetCarrierEntity(mobileRouter.Owner);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
        {
            mobileRouter.Comp.UplinkStaticRouter = null;
            return null;
        }

        var mCoords = _transform.GetMapCoordinates(carrier);
        if (mCoords.MapId == MapId.Nullspace)
        {
            mobileRouter.Comp.UplinkStaticRouter = null;
            return null;
        }

        Entity<NetworkRouterComponent>? best = null;
        var bestDist = float.MaxValue;

        var routerQuery = EntityQueryEnumerator<NetworkRouterComponent>();
        while (routerQuery.MoveNext(out var rUid, out var rComp))
        {
            if (rUid == mobileRouter.Owner || rComp.IsMobileRouter || !IsRouterOperational(rUid))
                continue;

            if (!IsMobileRouterInRangeOfStatic(mobileRouter, (rUid, rComp), out var distSq))
                continue;

            if (distSq < bestDist)
            {
                bestDist = distSq;
                best = (rUid, rComp);
            }
        }

        mobileRouter.Comp.UplinkStaticRouter = best?.Owner;
        return best;
    }

    private bool IsMobileRouterInRangeOfStatic(
        Entity<NetworkRouterComponent> mobileRouter,
        Entity<NetworkRouterComponent> staticRouter)
    {
        return IsMobileRouterInRangeOfStatic(mobileRouter, staticRouter, out _);
    }

    private bool IsMobileRouterInRangeOfStatic(
        Entity<NetworkRouterComponent> mobileRouter,
        Entity<NetworkRouterComponent> staticRouter,
        out float distSq)
    {
        distSq = float.MaxValue;
        var mCarrier = GetCarrierEntity(mobileRouter.Owner);
        if (!_xformQuery.TryComp(mCarrier, out var mXform) || !_xformQuery.TryComp(staticRouter.Owner, out var sXform))
            return false;

        if (!mobileRouter.Comp.AllowCrossGridAndSpace && !staticRouter.Comp.AllowCrossGridAndSpace)
        {
            if (mXform.GridUid is not { Valid: true } mg || sXform.GridUid != mg)
                return false;
        }

        var mCoords = _transform.GetMapCoordinates(mCarrier, mXform);
        var sCoords = _transform.GetMapCoordinates(staticRouter.Owner, sXform);
        if (mCoords.MapId == MapId.Nullspace || mCoords.MapId != sCoords.MapId)
            return false;

        if (!CanRoutersAutoLink(mobileRouter.Comp, staticRouter.Comp))
            return false;

        var range = MathF.Max(GetRouterRange(mobileRouter.Owner, mobileRouter.Comp), GetRouterRange(staticRouter.Owner, staticRouter.Comp));
        distSq = (mCoords.Position - sCoords.Position).LengthSquared();
        return distSq <= range * range;
    }

    public RouterNetwork? GetNetworkForDevice(EntityUid deviceUid)
    {
        var router = FindNearestRouter(deviceUid);
        return router != null ? GetRouterNetwork(router.Value.Owner) : null;
    }

    public IReadOnlyCollection<RouterNetwork> GetAllRouterNetworks()
    {
        EnsureRouterNetworksBuilt();
        if (!TryGetRegistry(out var reg))
            return Array.Empty<RouterNetwork>();

        return reg!.Networks.Values;
    }

    public IReadOnlyCollection<RouterTransitConnectionRef> GetTransitConnections(EntityUid routerUid)
    {
        if (!_transitConnQuery.TryComp(routerUid, out var transit))
            return Array.Empty<RouterTransitConnectionRef>();

        return transit.Connections.Values;
    }

    private bool IsGuidBlacklistedOnRouter(EntityUid routerUid, string? guid)
    {
        if (string.IsNullOrEmpty(guid))
            return false;

        return _routerQuery.TryComp(routerUid, out var router) && router.BlacklistedGuids.Contains(guid);
    }

    private bool IsDeviceBlacklistedOnRouter(EntityUid routerUid, EntityUid deviceUid)
    {
        if (!_routerQuery.TryComp(routerUid, out var router) || router.BlacklistedGuids.Count == 0)
            return false;

        var guid = _guid.GetGuid(deviceUid);
        if (!string.IsNullOrEmpty(guid) && router.BlacklistedGuids.Contains(guid))
            return true;

        var compUid = UnwrapComputerEntity(deviceUid);
        if (compUid != deviceUid)
        {
            var compGuid = _guid.GetGuid(compUid);
            if (!string.IsNullOrEmpty(compGuid) && router.BlacklistedGuids.Contains(compGuid))
                return true;
        }

        return false;
    }

    private bool NetworkHasAnyBlacklist(RouterNetwork network)
    {
        foreach (var rUid in network.Routers)
        {
            if (_routerQuery.TryComp(rUid, out var rComp) && rComp.BlacklistedGuids.Count > 0)
                return true;
        }

        return false;
    }

    public bool TryFindRouteBetweenRouters(
        EntityUid sourceRouter,
        EntityUid targetRouter,
        out RouterRoute? route,
        Func<EntityUid, bool>? routerFilter = null)
    {
        route = null;
        var network = GetRouterNetwork(sourceRouter);
        if (network == null || !network.Routers.Contains(targetRouter))
            return false;

        return network.TryFindRoute(sourceRouter, targetRouter, out route, routerFilter);
    }

    public bool TryFindRouteToDevice(
        EntityUid sourceRouter,
        EntityUid targetDevice,
        out RouterRoute? route,
        Func<EntityUid, bool>? routerFilter = null)
    {
        route = null;
        var network = GetRouterNetwork(sourceRouter);
        if (network == null)
            return false;

        var unwrapped = UnwrapComputerEntity(targetDevice);
        var ownerRouter = _computerQuery.HasComp(unwrapped)
            ? FindNearestRouter(unwrapped)
            : FindClosestRouterForDevice(targetDevice);
        if (ownerRouter != null && network.Routers.Contains(ownerRouter.Value.Owner))
            return network.TryFindRoute(sourceRouter, ownerRouter.Value.Owner, out route, routerFilter);

        if (network.TryFindRouteToDevice(sourceRouter, targetDevice, out route, routerFilter, (rUid, dev) => _routerQuery.TryComp(rUid, out var r) && CanConnect((rUid, r), dev)))
            return true;

        if (unwrapped != targetDevice &&
            network.TryFindRouteToDevice(sourceRouter, unwrapped, out route, routerFilter, (rUid, dev) => _routerQuery.TryComp(rUid, out var r) && CanConnect((rUid, r), dev)))
        {
            return true;
        }

        return false;
    }

    public bool TryFindRoute(
        EntityUid sourceUid,
        EntityUid targetUid,
        out RouterRoute? route,
        out string error)
    {
        route = null;
        error = string.Empty;

        var sComp = UnwrapComputerEntity(sourceUid);
        var tComp = UnwrapComputerEntity(targetUid);

        var sRouter = FindNearestRouter(sComp);
        if (sRouter == null)
        {
            error = "No operational station network router reachable from this computer.";
            return false;
        }

        var targetIsComputer = _computerQuery.HasComp(tComp);
        var tRouter = targetIsComputer
            ? FindNearestRouter(tComp)
            : FindClosestRouterForDevice(targetUid);

        if (tRouter == null)
        {
            error = "Target device is not connected to an operational station network router.";
            return false;
        }

        if (sRouter.Value.Owner == tRouter.Value.Owner)
        {
            if (IsDeviceBlacklistedOnRouter(sRouter.Value.Owner, sComp) ||
                IsDeviceBlacklistedOnRouter(sRouter.Value.Owner, targetUid))
            {
                error = "Device GUID is blacklisted on the station network router.";
                return false;
            }

            var singleNet = GetRouterNetwork(sRouter.Value.Owner);
            route = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { sRouter.Value.Owner });
            return true;
        }

        var sHop = sRouter.Value.Comp.IsMobileRouter
            ? ResolveMobileRouterUplink(sRouter.Value)
            : sRouter;
        var tHop = tRouter.Value.Comp.IsMobileRouter
            ? ResolveMobileRouterUplink(tRouter.Value)
            : tRouter;

        if (sHop == null || tHop == null)
        {
            error = "Mobile router has no active static router uplink.";
            return false;
        }

        var sNet = GetRouterNetwork(sHop.Value.Owner);
        if (sNet == null || !sNet.Routers.Contains(tHop.Value.Owner))
        {
            error = "Target device is on a different network router.";
            return false;
        }

        if (!sNet.TryFindRoute(
                sHop.Value.Owner,
                tHop.Value.Owner,
                out var coreRoute,
                hop => IsRouterOperational(hop) &&
                       !IsDeviceBlacklistedOnRouter(hop, sComp) &&
                       !IsDeviceBlacklistedOnRouter(hop, targetUid)) ||
            coreRoute == null)
        {
            error = "Connection blocked by an intermediate network router firewall.";
            return false;
        }

        if (sHop.Value.Owner == sRouter.Value.Owner && tHop.Value.Owner == tRouter.Value.Owner)
        {
            route = coreRoute;
            return true;
        }

        var fullHops = new List<EntityUid>(coreRoute.Hops.Count + 2);
        if (sHop.Value.Owner != sRouter.Value.Owner)
            fullHops.Add(sRouter.Value.Owner);
        fullHops.AddRange(coreRoute.Hops);
        if (tHop.Value.Owner != tRouter.Value.Owner)
            fullHops.Add(tRouter.Value.Owner);

        route = new RouterRoute(coreRoute.NetworkId, fullHops);
        return true;
    }

    public IReadOnlyList<EntityUid> GetRouteRouters(EntityUid sourceUid, EntityUid targetUid)
    {
        return TryFindRoute(sourceUid, targetUid, out var route, out _) && route != null
            ? route.Hops
            : Array.Empty<EntityUid>();
    }

    public bool IsRouteValid(
        IReadOnlyList<EntityUid> hops,
        string? sourceGuid = null,
        string? targetGuid = null)
    {
        if (hops.Count == 0)
            return false;

        var network = GetRouterNetwork(hops[0]);
        if (network == null)
            return false;

        return network.IsRouteValid(
            hops,
            hop => Exists(hop) &&
                   !TerminatingOrDeleted(hop) &&
                   IsRouterOperational(hop) &&
                   !IsGuidBlacklistedOnRouter(hop, sourceGuid) &&
                   !IsGuidBlacklistedOnRouter(hop, targetGuid));
    }

    private void ValidateActiveCrossRouterConnections()
    {
        var toBreak = new List<(EntityUid RouterUid, string ConnectionId, string Reason)>();
        var checkedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var transitQuery = EntityQueryEnumerator<ActiveRouterTransitConnectionsComponent>();
        while (transitQuery.MoveNext(out var routerUid, out var transit))
        {
            foreach (var (connId, routeRef) in transit.Connections)
            {
                if (!checkedIds.Add(connId))
                    continue;

                if (!IsRouteValid(routeRef.RouteHops, routeRef.SourceGuid, routeRef.TargetGuid))
                    toBreak.Add((routerUid, connId, "Cross-router network route lost."));
            }
        }

        foreach (var (rUid, connId, reason) in toBreak)
            CloseConnection(rUid, connId, reason);
    }

    public bool CanConnect(
        EntityUid sourceUid,
        EntityUid targetUid,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out string error)
    {
        return CanConnect(sourceUid, targetUid, out sharedRouter, out _, out error);
    }

    public bool CanConnect(
        EntityUid sourceUid,
        EntityUid targetUid,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out RouterRoute? route,
        out string error)
    {
        sharedRouter = null;
        route = null;
        error = string.Empty;

        var sComp = UnwrapComputerEntity(sourceUid);
        var tComp = UnwrapComputerEntity(targetUid);

        if (!Exists(sComp) || TerminatingOrDeleted(sComp))
        {
            error = "Source device offline.";
            return false;
        }

        if (!Exists(targetUid) || TerminatingOrDeleted(targetUid))
        {
            error = "Target device offline.";
            return false;
        }

        if (_computerQuery.HasComp(sComp) && !HasActiveNetworkCard(sComp))
        {
            error = "No active network card installed on this computer.";
            return false;
        }

        var targetIsComputer = _computerQuery.TryComp(tComp, out var tOxyd);
        if (targetIsComputer)
        {
            if (!HasActiveNetworkCard(tComp))
            {
                error = "Target device has no active network connection.";
                return false;
            }

            if (!tOxyd!.IsBooted || tOxyd.PowerWireCut || tOxyd.NetworkWireCut || (tOxyd.RequirePowerToBoot && !tOxyd.IsPowered))
            {
                error = "Target device is powered off or disconnected.";
                return false;
            }
        }

        var sRouter = FindNearestRouter(sComp);
        if (sRouter == null)
        {
            error = "No operational station network router reachable from this computer.";
            return false;
        }

        var tRouter = targetIsComputer
            ? FindNearestRouter(tComp)
            : FindClosestRouterForDevice(targetUid);

        if (tRouter == null)
        {
            error = "Target device is not connected to an operational station network router.";
            return false;
        }

        if (!CanConnect(sRouter.Value, sComp) || !CanConnect(tRouter.Value, targetUid))
        {
            error = "Device GUID is blacklisted or cannot connect to the station network router.";
            return false;
        }

        if (sRouter.Value.Owner == tRouter.Value.Owner)
        {
            if (!CanConnect(sRouter.Value, targetUid))
            {
                error = "Device GUID is blacklisted or cannot connect to the station network router.";
                return false;
            }

            var singleNet = GetRouterNetwork(sRouter.Value.Owner);
            route = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { sRouter.Value.Owner });
            sharedRouter = sRouter;
            return true;
        }

        var network = GetRouterNetwork(sRouter.Value.Owner);
        if (network == null || !network.Routers.Contains(tRouter.Value.Owner))
        {
            error = "Target device is on a different network router.";
            return false;
        }

        if (!network.TryFindRoute(
                sRouter.Value.Owner,
                tRouter.Value.Owner,
                out route,
                hop => IsRouterOperational(hop) &&
                       !IsDeviceBlacklistedOnRouter(hop, sComp) &&
                       !IsDeviceBlacklistedOnRouter(hop, targetUid)))
        {
            error = "Device GUID is blacklisted or blocked along the network route.";
            return false;
        }

        sharedRouter = sRouter;
        return true;
    }
}
