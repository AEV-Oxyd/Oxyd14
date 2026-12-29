using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.Framework;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.ZLevels.Events;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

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

        void TryAddStaticRouter(EntityUid rUid)
        {
            if (!seen.Add(rUid) || !_routerQuery.TryComp(rUid, out var rComp))
                return;

            if (requireOperational && !IsRouterOperational(rUid))
                return;

            if (!_crossGridRouterQuery.HasComp(rUid))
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

        void TryAddMobileRouter(Entity<MobileRouterComponent, NetworkRouterComponent> mrEnt)
        {
            if (!seen.Add(mrEnt.Owner))
                return;

            if (requireOperational && !IsRouterOperational(mrEnt))
                return;

            if (ResolveMobileRouterUplink(mrEnt) == null)
                return;

            var rCoords = _transform.GetMapCoordinates(mrEnt.Owner);
            if (rCoords.MapId != originCoords.MapId)
                return;

            var effectiveRange = MathF.Min(maxRange, GetRouterRange(mrEnt.Owner, mrEnt.Comp2));
            if ((rCoords.Position - originCoords.Position).LengthSquared() <= effectiveRange * effectiveRange)
                results.Add((mrEnt.Owner, mrEnt.Comp2));
        }

        if (xform != null && xform.GridUid is { Valid: true } gridUid)
        {
            var localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gridUid));
            var chunkIdx = ChunkEntitySystem.GetChunkIndices(localPos);
            if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) &&
                _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
            {
                foreach (var rUid in netChunk.StaticRouters)
                    TryAddStaticRouter(rUid);
            }
        }

        if (TryGetRegistry(out var reg))
        {
            foreach (var rUid in reg!.UnindexedCrossGridRouters)
                TryAddStaticRouter(rUid);

            if (reg.CrossGridRoutersByMap.TryGetValue(originCoords.MapId, out var mapRouters))
            {
                foreach (var rUid in mapRouters)
                    TryAddStaticRouter(rUid);
            }
        }

        var mobileRouterQuery = EntityQueryEnumerator<ActiveMobileRouterComponent, MobileRouterComponent, NetworkRouterComponent>();
        while (mobileRouterQuery.MoveNext(out var mrUid, out _, out var mrMobile, out var mrComp))
            TryAddMobileRouter((mrUid, mrMobile, mrComp));

        return results;
    }

    /// <summary>
    /// Fast, allocation-free check that returns the first operational covering router
    /// reachable by <paramref name="origin"/> without scanning all covering routers or comparing distances.
    /// </summary>
    public bool TryGetAnyReachableRouter(
        EntityUid origin,
        out Entity<NetworkRouterComponent> router,
        float maxRange = RouterLookupRange,
        bool checkCanConnect = false)
    {
        router = default;
        var carrier = GetCarrierEntity(origin);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
            return false;

        var originCoords = _transform.GetMapCoordinates(carrier);
        if (originCoords.MapId == MapId.Nullspace)
            return false;

        _xformQuery.TryComp(carrier, out var xform);
        var compUid = UnwrapComputerEntity(origin);
        _computerQuery.TryComp(compUid, out var oxyd);

        bool AcceptsRouter(Entity<NetworkRouterComponent> rEnt)
        {
            if (checkCanConnect)
                return CanConnect(rEnt, origin);

            if (IsDeviceBlacklistedOnRouter(rEnt.Owner, origin))
                return false;

            if (oxyd != null && !CanRouterAcceptCredentials(rEnt, oxyd))
                return false;

            return true;
        }

        bool TryMatchStaticRouter(EntityUid rUid, out Entity<NetworkRouterComponent> matched)
        {
            matched = default;
            if (!_routerQuery.TryComp(rUid, out var rComp))
                return false;

            if (!IsRouterOperational(rUid))
                return false;

            if (!_crossGridRouterQuery.HasComp(rUid))
            {
                if (xform?.GridUid is not { Valid: true } originGridUid ||
                    !_xformQuery.TryComp(rUid, out var rXform) ||
                    rXform.GridUid != originGridUid)
                {
                    return false;
                }
            }

            var rCoords = _transform.GetMapCoordinates(rUid);
            if (rCoords.MapId != originCoords.MapId)
                return false;

            var effectiveRange = MathF.Min(maxRange, GetRouterRange(rUid, rComp));
            if ((rCoords.Position - originCoords.Position).LengthSquared() > effectiveRange * effectiveRange)
                return false;

            var rEnt = (rUid, rComp);
            if (!AcceptsRouter(rEnt))
                return false;

            matched = rEnt;
            return true;
        }

        if (xform != null && xform.GridUid is { Valid: true } gridUid)
        {
            var localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gridUid));
            var chunkIdx = ChunkEntitySystem.GetChunkIndices(localPos);
            if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) &&
                _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
            {
                foreach (var rUid in netChunk.StaticRouters)
                {
                    if (TryMatchStaticRouter(rUid, out router))
                        return true;
                }
            }
        }

        if (TryGetRegistry(out var reg))
        {
            foreach (var rUid in reg!.UnindexedCrossGridRouters)
            {
                if (TryMatchStaticRouter(rUid, out router))
                    return true;
            }

            if (reg.CrossGridRoutersByMap.TryGetValue(originCoords.MapId, out var mapRouters))
            {
                foreach (var rUid in mapRouters)
                {
                    if (TryMatchStaticRouter(rUid, out router))
                        return true;
                }
            }
        }

        var mobileRouterQuery = EntityQueryEnumerator<ActiveMobileRouterComponent, MobileRouterComponent, NetworkRouterComponent>();
        while (mobileRouterQuery.MoveNext(out var mrUid, out _, out var mrMobile, out var mrComp))
        {
            var mrEnt = (mrUid, mrMobile, mrComp);
            if (!IsRouterOperational(mrEnt))
                continue;

            if (ResolveMobileRouterUplink(mrEnt) == null)
                continue;

            var rCoords = _transform.GetMapCoordinates(mrUid);
            if (rCoords.MapId != originCoords.MapId)
                continue;

            var effectiveRange = MathF.Min(maxRange, GetRouterRange(mrUid, mrComp));
            if ((rCoords.Position - originCoords.Position).LengthSquared() > effectiveRange * effectiveRange)
                continue;

            var rEnt = (mrUid, mrComp);
            if (!AcceptsRouter(rEnt))
                continue;

            router = rEnt;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Fast check for whether at least one operational covering router accepts <paramref name="origin"/>.
    /// </summary>
    public bool HasReachableRouter(EntityUid origin, float maxRange = RouterLookupRange)
    {
        return TryGetAnyReachableRouter(origin, out _, maxRange);
    }

    /// <summary>
    /// Returns all operational covering routers that accept <paramref name="entity"/>
    /// (honoring blacklists, credentials, and optionally full <see cref="CanConnect(Entity{NetworkRouterComponent}, EntityUid)"/>).
    /// </summary>
    public List<Entity<NetworkRouterComponent>> GetConnectableRoutersForEntity(
        EntityUid entity,
        float maxRange = RouterLookupRange,
        bool requireFullCanConnect = false)
    {
        var covering = GetRoutersCoveringEntity(entity, maxRange);
        if (covering.Count == 0)
            return covering;

        var compUid = UnwrapComputerEntity(entity);
        _computerQuery.TryComp(compUid, out var oxyd);

        var writeIdx = 0;
        for (var i = 0; i < covering.Count; i++)
        {
            var rEnt = covering[i];
            if (requireFullCanConnect)
            {
                if (!CanConnect(rEnt, entity))
                    continue;
            }
            else
            {
                if (IsDeviceBlacklistedOnRouter(rEnt.Owner, entity))
                    continue;

                if (oxyd != null && !CanRouterAcceptCredentials(rEnt, oxyd))
                    continue;
            }

            covering[writeIdx++] = rEnt;
        }

        if (writeIdx < covering.Count)
            covering.RemoveRange(writeIdx, covering.Count - writeIdx);

        return covering;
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
        MarkRouterTopologyDirty(routerUid, validateActiveRoutes: true);
    }

    public void SetRouterWirelessPeerRange(EntityUid routerUid, float peerRange)
    {
        if (!_routerQuery.TryComp(routerUid, out var router))
            return;

        router.WirelessPeerRange = MathF.Max(0f, peerRange);
        MarkRouterTopologyDirty(routerUid, validateActiveRoutes: true);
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
        {
            MarkRouterTopologyDirty(routerA);
            MarkRouterTopologyDirty(routerB);
        }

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
        {
            MarkRouterTopologyDirty(routerA, validateActiveRoutes: true);
            MarkRouterTopologyDirty(routerB, validateActiveRoutes: true);
        }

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
        if (!_routerQuery.TryComp(routerUid, out var router))
            return false;

        if (_crossGridRouterQuery.TryComp(routerUid, out var crossGrid))
            return IsEntityWithinRouterRange((routerUid, crossGrid, router), deviceUid);

        if (_mobileRouterQuery.TryComp(routerUid, out var mobile))
            return IsEntityWithinRouterRange((routerUid, mobile, router), deviceUid);

        if (_staticRouterQuery.TryComp(routerUid, out var staticRouter))
            return IsEntityWithinRouterRange((routerUid, staticRouter, router), deviceUid);

        return IsEntityWithinGridBoundRange(routerUid, router, deviceUid);
    }

    private bool IsEntityWithinRouterRange(Entity<StaticRouterComponent, NetworkRouterComponent> router, EntityUid deviceUid)
    {
        return IsEntityWithinGridBoundRange(router.Owner, router.Comp2, deviceUid);
    }

    private bool IsEntityWithinRouterRange(Entity<CrossGridRouterComponent, NetworkRouterComponent> router, EntityUid deviceUid)
    {
        return IsEntityWithinMapRange(router.Owner, router.Comp2, deviceUid);
    }

    private bool IsEntityWithinRouterRange(Entity<MobileRouterComponent, NetworkRouterComponent> router, EntityUid deviceUid)
    {
        return IsEntityWithinMapRange(router.Owner, router.Comp2, deviceUid);
    }

    private bool IsEntityWithinGridBoundRange(EntityUid routerUid, NetworkRouterComponent router, EntityUid deviceUid)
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

        var rGrid = _xformQuery.TryComp(routerUid, out var rXform) ? rXform.GridUid : null;
        var dGrid = _xformQuery.TryComp(carrier, out var dXform) ? dXform.GridUid : null;
        if (rGrid != null && dGrid != rGrid)
            return false;

        var range = GetRouterRange(routerUid, router);
        return (rCoords.Position - dCoords.Position).LengthSquared() <= range * range;
    }

    private bool IsEntityWithinMapRange(EntityUid routerUid, NetworkRouterComponent router, EntityUid deviceUid)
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

        var range = GetRouterRange(routerUid, router);
        return (rCoords.Position - dCoords.Position).LengthSquared() <= range * range;
    }

    public void MarkRouterTopologyDirty(EntityUid routerUid, bool validateActiveRoutes = false)
    {
        if (!routerUid.Valid || _mobileRouterQuery.HasComp(routerUid))
            return;

        var reg = GetOrCreateRegistry();
        if (reg == null)
            return;

        reg.DirtyRouters.Add(routerUid);

        if (validateActiveRoutes &&
            reg.RouterToNetwork.TryGetValue(routerUid, out var existingNet) &&
            NetworkHasActiveTransitConnections(existingNet))
        {
            var routersToValidate = new HashSet<EntityUid>(existingNet.Routers);
            ReconcileDirtyRouters(reg, routersToValidate);
            ValidateActiveCrossRouterConnections(routersToValidate);
        }
    }

    public void MarkRoutersTopologyDirty(IEnumerable<EntityUid> routerUids, bool validateActiveRoutes = false)
    {
        var reg = GetOrCreateRegistry();
        if (reg == null)
            return;

        HashSet<EntityUid>? routersToValidate = null;
        var anyAdded = false;
        foreach (var routerUid in routerUids)
        {
            if (!routerUid.Valid || _mobileRouterQuery.HasComp(routerUid))
                continue;

            reg.DirtyRouters.Add(routerUid);
            anyAdded = true;

            if (validateActiveRoutes &&
                reg.RouterToNetwork.TryGetValue(routerUid, out var existingNet) &&
                NetworkHasActiveTransitConnections(existingNet))
            {
                routersToValidate ??= new HashSet<EntityUid>();
                foreach (var member in existingNet.Routers)
                    routersToValidate.Add(member);
            }
        }

        if (anyAdded && routersToValidate != null && routersToValidate.Count > 0)
        {
            ReconcileDirtyRouters(reg, routersToValidate);
            ValidateActiveCrossRouterConnections(routersToValidate);
        }
    }

    private bool NetworkHasActiveTransitConnections(RouterNetwork network)
    {
        foreach (var rUid in network.Routers)
        {
            if (_transitConnQuery.TryComp(rUid, out var transit) && transit.Connections.Count > 0)
                return true;
        }

        return false;
    }

    private void EnsureRouterNetworksBuilt()
    {
        var reg = GetOrCreateRegistry();
        if (reg == null || reg.DirtyRouters.Count == 0)
            return;

        ReconcileDirtyRouters(reg, null);
    }

    private void ReconcileDirtyRouters(
        NetworkRouterRegistrySingletonComponent reg,
        HashSet<EntityUid>? routersToValidate)
    {
        if (reg.DirtyRouters.Count == 0)
            return;

        var dirtyBatch = reg.DirtyRouters.ToList();
        reg.DirtyRouters.Clear();

        var modifiedNetworks = new HashSet<RouterNetwork>();

        foreach (var routerUid in dirtyBatch)
        {
            if (!Exists(routerUid) ||
                TerminatingOrDeleted(routerUid) ||
                _mobileRouterQuery.HasComp(routerUid) ||
                !_routerQuery.TryComp(routerUid, out var routerComp) ||
                !IsRouterOperational(routerUid))
            {
                RemoveRouterFromTopology(reg, routerUid, modifiedNetworks, routersToValidate);
                continue;
            }

            ReconcileOperationalRouter(reg, routerUid, routerComp, modifiedNetworks, routersToValidate);
        }

        foreach (var net in modifiedNetworks)
        {
            if (net.Routers.Count > 0 && reg.Networks.ContainsKey(net.NetworkId))
            {
                SyncMergedDnsRecordsOnNetwork(net);
                ReconcileUnboundServiceSubscribersInNetwork(net);
            }
        }
    }

    private void RemoveRouterFromTopology(
        NetworkRouterRegistrySingletonComponent reg,
        EntityUid routerUid,
        HashSet<RouterNetwork> modifiedNetworks,
        HashSet<EntityUid>? routersToValidate)
    {
        if (!reg.RouterToNetwork.Remove(routerUid, out var network))
            return;

        var oldNeighborCount = network.Adjacency.TryGetValue(routerUid, out var oldAdj) ? oldAdj.Count : 0;
        network.RemoveRouter(routerUid);

        if (network.Routers.Count == 0)
        {
            reg.Networks.Remove(network.NetworkId);
            modifiedNetworks.Remove(network);
            return;
        }

        modifiedNetworks.Add(network);
        if (routersToValidate != null)
        {
            foreach (var r in network.Routers)
                routersToValidate.Add(r);
        }

        if (oldNeighborCount >= 2)
            SplitNetworkIfDisconnected(reg, network, modifiedNetworks, routersToValidate);
    }

    private void ReconcileOperationalRouter(
        NetworkRouterRegistrySingletonComponent reg,
        EntityUid routerUid,
        NetworkRouterComponent routerComp,
        HashSet<RouterNetwork> modifiedNetworks,
        HashSet<EntityUid>? routersToValidate)
    {
        var cache = EnsureComp<RouterDeviceCacheComponent>(routerUid);
        if (!cache.CacheInitialized)
            RebuildRouterDeviceCache(routerUid);
        else
            EnsureTypedCacheBuckets(cache);

        var desiredNeighbors = ComputeValidNeighbors(reg, routerUid, routerComp);

        if (!reg.RouterToNetwork.TryGetValue(routerUid, out var currentNet))
        {
            currentNet = new RouterNetwork(reg.NextNetworkId++);
            currentNet.AddRouter(routerUid, cache);
            reg.Networks[currentNet.NetworkId] = currentNet;
            reg.RouterToNetwork[routerUid] = currentNet;
            modifiedNetworks.Add(currentNet);
        }

        // 1) Remove dropped edges from routerUid.
        List<EntityUid>? dropped = null;
        if (currentNet.Adjacency.TryGetValue(routerUid, out var existingNeighbors))
        {
            foreach (var oldNeighbor in existingNeighbors)
            {
                if (!desiredNeighbors.Contains(oldNeighbor))
                {
                    dropped ??= new List<EntityUid>();
                    dropped.Add(oldNeighbor);
                }
            }
        }

        if (dropped != null)
        {
            foreach (var oldNeighbor in dropped)
                currentNet.RemoveLink(routerUid, oldNeighbor);

            modifiedNetworks.Add(currentNet);
            if (routersToValidate != null)
            {
                foreach (var r in currentNet.Routers)
                    routersToValidate.Add(r);
            }

            SplitNetworkIfDisconnected(reg, currentNet, modifiedNetworks, routersToValidate);
            currentNet = reg.RouterToNetwork[routerUid];
        }

        // 2) Add new edges and merge networks if needed.
        foreach (var neighborUid in desiredNeighbors)
        {
            if (!reg.RouterToNetwork.TryGetValue(neighborUid, out var neighborNet))
            {
                var neighborCache = EnsureComp<RouterDeviceCacheComponent>(neighborUid);
                if (!neighborCache.CacheInitialized)
                    RebuildRouterDeviceCache(neighborUid);
                else
                    EnsureTypedCacheBuckets(neighborCache);

                currentNet.AddRouter(neighborUid, neighborCache);
                reg.RouterToNetwork[neighborUid] = currentNet;
                currentNet.AddLink(routerUid, neighborUid);
                modifiedNetworks.Add(currentNet);
                continue;
            }

            if (neighborNet == currentNet)
            {
                if (!currentNet.AreDirectlyLinked(routerUid, neighborUid))
                {
                    currentNet.AddLink(routerUid, neighborUid);
                    modifiedNetworks.Add(currentNet);
                }
                continue;
            }

            // Merge the smaller network into the larger one.
            var targetNet = currentNet.Routers.Count >= neighborNet.Routers.Count ? currentNet : neighborNet;
            var absorbedNet = ReferenceEquals(targetNet, currentNet) ? neighborNet : currentNet;

            targetNet.MergeFrom(absorbedNet);
            foreach (var movedUid in absorbedNet.Routers)
                reg.RouterToNetwork[movedUid] = targetNet;

            reg.Networks.Remove(absorbedNet.NetworkId);
            modifiedNetworks.Remove(absorbedNet);

            targetNet.AddLink(routerUid, neighborUid);
            modifiedNetworks.Add(targetNet);
            currentNet = targetNet;
        }
    }

    private void SplitNetworkIfDisconnected(
        NetworkRouterRegistrySingletonComponent reg,
        RouterNetwork network,
        HashSet<RouterNetwork> modifiedNetworks,
        HashSet<EntityUid>? routersToValidate)
    {
        var components = network.FindConnectedComponents();
        if (components.Count <= 1)
            return;

        // Keep the largest connected component in the existing RouterNetwork instance.
        var largestIdx = 0;
        for (var i = 1; i < components.Count; i++)
        {
            if (components[i].Count > components[largestIdx].Count)
                largestIdx = i;
        }

        for (var i = 0; i < components.Count; i++)
        {
            if (i == largestIdx)
                continue;

            var subset = components[i];
            var splitNet = network.SplitOff(subset, reg.NextNetworkId++);
            reg.Networks[splitNet.NetworkId] = splitNet;

            foreach (var rUid in splitNet.Routers)
            {
                reg.RouterToNetwork[rUid] = splitNet;
                routersToValidate?.Add(rUid);
            }

            modifiedNetworks.Add(splitNet);
        }

        modifiedNetworks.Add(network);
    }

    private HashSet<EntityUid> ComputeValidNeighbors(
        NetworkRouterRegistrySingletonComponent reg,
        EntityUid routerUid,
        NetworkRouterComponent routerComp)
    {
        var neighbors = new HashSet<EntityUid>();

        bool IsOperationalTopologyPeer(EntityUid candidateUid, out NetworkRouterComponent? candidateComp)
        {
            candidateComp = null;
            if (candidateUid == routerUid ||
                !Exists(candidateUid) ||
                TerminatingOrDeleted(candidateUid) ||
                _mobileRouterQuery.HasComp(candidateUid) ||
                !_routerQuery.TryComp(candidateUid, out candidateComp) ||
                !IsRouterOperational(candidateUid))
            {
                return false;
            }

            return true;
        }

        // 1) Opt-in wireless peering using spatial grid/map indices (no global scan).
        var peerRange = MathF.Max(0f, routerComp.WirelessPeerRange);
        if (peerRange > 0f && _xformQuery.TryComp(routerUid, out var xform))
        {
            var coords = _transform.GetMapCoordinates(routerUid, xform);
            if (coords.MapId != MapId.Nullspace)
            {
                var isCrossGrid = _crossGridRouterQuery.HasComp(routerUid);
                var gridUid = xform.GridUid is { Valid: true } g ? g : (EntityUid?) null;

                void TryWirelessPeer(EntityUid candidateUid)
                {
                    if (neighbors.Contains(candidateUid) || !IsOperationalTopologyPeer(candidateUid, out var candComp))
                        return;

                    var candPeerRange = MathF.Max(0f, candComp!.WirelessPeerRange);
                    if (candPeerRange <= 0f)
                        return;

                    var candCoords = _transform.GetMapCoordinates(candidateUid);
                    if (candCoords.MapId != coords.MapId)
                        return;

                    if (!isCrossGrid && !_crossGridRouterQuery.HasComp(candidateUid))
                    {
                        var candGrid = _xformQuery.TryComp(candidateUid, out var cXform) && cXform.GridUid is { Valid: true } cg
                            ? cg
                            : (EntityUid?) null;
                        if (gridUid == null || gridUid != candGrid)
                            return;
                    }

                    if (!CanRoutersAutoLink(routerComp, candComp))
                        return;

                    var minRange = MathF.Min(peerRange, candPeerRange);
                    if ((coords.Position - candCoords.Position).LengthSquared() <= minRange * minRange)
                        neighbors.Add(candidateUid);
                }

                if (gridUid != null && reg.StaticRoutersByGrid.TryGetValue(gridUid.Value, out var sameGridRouters))
                {
                    foreach (var candUid in sameGridRouters)
                        TryWirelessPeer(candUid);
                }

                if (reg.CrossGridRoutersByMap.TryGetValue(coords.MapId, out var mapCrossRouters))
                {
                    foreach (var candUid in mapCrossRouters)
                        TryWirelessPeer(candUid);
                }

                if (isCrossGrid)
                {
                    var rangeVec = new Vector2(peerRange, peerRange);
                    var worldAabb = new Box2(coords.Position - rangeVec, coords.Position + rangeVec);
                    var nearbyGrids = new List<Entity<MapGridComponent>>();
                    _mapSystem.FindGridsIntersecting(coords.MapId, worldAabb, ref nearbyGrids);
                    foreach (var nearbyGrid in nearbyGrids)
                    {
                        if (nearbyGrid.Owner == gridUid)
                            continue;

                        if (reg.StaticRoutersByGrid.TryGetValue(nearbyGrid.Owner, out var otherGridRouters))
                        {
                            foreach (var candUid in otherGridRouters)
                                TryWirelessPeer(candUid);
                        }
                    }
                }
            }
        }

        // 2) Explicit peer links.
        foreach (var peerUid in routerComp.ExplicitPeerRouters)
        {
            if (IsOperationalTopologyPeer(peerUid, out _))
                neighbors.Add(peerUid);
        }

        // 3) DeviceLink peer links (both outgoing sinks and incoming sources for undirected symmetry).
        if (_sourceQuery.TryComp(routerUid, out var srcComp))
        {
            foreach (var portId in _deviceLink.GetSourcePortIds((routerUid, srcComp)))
            {
                foreach (var sinkEnt in _deviceLink.GetLinkedSinks((routerUid, srcComp), portId))
                {
                    if (IsOperationalTopologyPeer(sinkEnt, out _))
                        neighbors.Add(sinkEnt);
                }
            }
        }

        if (_sinkQuery.TryComp(routerUid, out var sinkComp))
        {
            foreach (var srcEnt in sinkComp.LinkedSources)
            {
                if (IsOperationalTopologyPeer(srcEnt, out _))
                    neighbors.Add(srcEnt);
            }
        }

        // 4) Physical Cross-Z Fiber Backbone (ZNetworkRiserComponent) — decks remain isolated until connected by intact fiber risers.
        if (_xformQuery.TryComp(routerUid, out var fiberXform) && fiberXform.GridUid is { Valid: true } routerGridUid)
        {
            var fiberDecks = new HashSet<EntityUid>();
            _zRisers.GetFiberReachableDecks(
                routerGridUid,
                fiberDecks,
                deckUid => reg.StaticRoutersByGrid.TryGetValue(deckUid, out var deckRouters) && deckRouters.Count > 0);

            foreach (var deckUid in fiberDecks)
            {
                if (!reg.StaticRoutersByGrid.TryGetValue(deckUid, out var deckRouters))
                    continue;

                foreach (var candUid in deckRouters)
                {
                    if (neighbors.Contains(candUid) || !IsOperationalTopologyPeer(candUid, out var candComp))
                        continue;

                    if (CanRoutersAutoLink(routerComp, candComp!))
                        neighbors.Add(candUid);
                }
            }
        }

        return neighbors;
    }

    [SubscribeLocalEvent]
    private void OnZNetworkRiserTopologyChanged(ref ZNetworkRiserTopologyChangedEvent args)
    {
        if (!TryGetRegistry(out var reg))
            return;

        var affectedRouters = new HashSet<EntityUid>();

        void CollectGridRouters(EntityUid gridUid)
        {
            if (gridUid.Valid && reg!.StaticRoutersByGrid.TryGetValue(gridUid, out var routers))
            {
                foreach (var r in routers)
                    affectedRouters.Add(r);
            }
        }

        if (args.AssemblyUid is { Valid: true } asmUid &&
            _zLevels.TryGetMultiZAssembly(asmUid, out var assembly))
        {
            foreach (var (_, deckUid) in assembly.Comp.Decks)
                CollectGridRouters(deckUid);
        }
        else if (args.GridUid.Valid)
        {
            CollectGridRouters(args.GridUid);
            if (_xformQuery.TryComp(args.GridUid, out var gXform) && gXform.MapUid is { } mapUid)
            {
                EntityUid? mapAbove = _zLevels.TryGetMapOffset(mapUid, 1, out var up) ? up : null;
                EntityUid? mapBelow = _zLevels.TryGetMapOffset(mapUid, -1, out var down) ? down : null;
                foreach (var (otherGrid, routers) in reg!.StaticRoutersByGrid)
                {
                    if (!_xformQuery.TryComp(otherGrid, out var oXform))
                        continue;

                    if (oXform.MapUid == mapAbove || oXform.MapUid == mapBelow)
                    {
                        foreach (var r in routers)
                            affectedRouters.Add(r);
                    }
                }
            }
        }

        if (affectedRouters.Count > 0)
            MarkRoutersTopologyDirty(affectedRouters, validateActiveRoutes: true);
    }

    public RouterNetwork? GetRouterNetwork(EntityUid routerUid)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return null;

        if (_mobileRouterQuery.TryComp(routerUid, out var mobileComp) &&
            _routerQuery.TryComp(routerUid, out var rComp))
        {
            return GetRouterNetwork((routerUid, mobileComp, rComp));
        }

        EnsureRouterNetworksBuilt();
        if (!TryGetRegistry(out var reg))
            return null;

        return reg!.RouterToNetwork.TryGetValue(routerUid, out var net) ? net : null;
    }

    public RouterNetwork? GetRouterNetwork(Entity<MobileRouterComponent, NetworkRouterComponent> mobileRouter)
    {
        var uplink = ResolveMobileRouterUplink(mobileRouter);
        return uplink != null ? GetRouterNetwork(uplink.Value.Owner) : null;
    }

    private Entity<NetworkRouterComponent>? ResolveMobileRouterUplink(Entity<MobileRouterComponent, NetworkRouterComponent> mobileRouter)
    {
        if (!IsRouterOperational(mobileRouter))
        {
            mobileRouter.Comp1.UplinkStaticRouter = null;
            return null;
        }

        if (mobileRouter.Comp1.UplinkStaticRouter is { Valid: true } existingUid &&
            _routerQuery.TryComp(existingUid, out var existingComp))
        {
            if (_staticRouterQuery.TryComp(existingUid, out var existingStatic) &&
                IsRouterOperational((existingUid, existingStatic, existingComp)) &&
                IsMobileRouterInRangeOf(mobileRouter, (existingUid, existingStatic, existingComp), out _))
            {
                return (existingUid, existingComp);
            }

            if (_crossGridRouterQuery.TryComp(existingUid, out var existingCross) &&
                IsRouterOperational((existingUid, existingCross, existingComp)) &&
                IsMobileRouterInRangeOf(mobileRouter, (existingUid, existingCross, existingComp), out _))
            {
                return (existingUid, existingComp);
            }
        }

        return RefreshMobileRouterUplink(mobileRouter);
    }

    private Entity<NetworkRouterComponent>? RefreshMobileRouterUplink(Entity<MobileRouterComponent, NetworkRouterComponent> mobileRouter)
    {
        if (!IsRouterOperational(mobileRouter))
        {
            mobileRouter.Comp1.UplinkStaticRouter = null;
            return null;
        }

        var carrier = GetCarrierEntity(mobileRouter.Owner);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier) || !_xformQuery.TryComp(carrier, out var mXform))
        {
            mobileRouter.Comp1.UplinkStaticRouter = null;
            return null;
        }

        var mCoords = _transform.GetMapCoordinates(carrier, mXform);
        if (mCoords.MapId == MapId.Nullspace)
        {
            mobileRouter.Comp1.UplinkStaticRouter = null;
            return null;
        }

        Entity<NetworkRouterComponent>? best = null;
        var bestDist = float.MaxValue;
        var seen = new HashSet<EntityUid>();

        void ConsiderCandidate(EntityUid rUid)
        {
            if (rUid == mobileRouter.Owner || !seen.Add(rUid) || !_routerQuery.TryComp(rUid, out var rComp))
                return;

            float distSq;
            if (_staticRouterQuery.TryComp(rUid, out var staticComp))
            {
                if (!IsRouterOperational((rUid, staticComp, rComp)) ||
                    !IsMobileRouterInRangeOf(mobileRouter, (rUid, staticComp, rComp), out distSq))
                {
                    return;
                }
            }
            else if (_crossGridRouterQuery.TryComp(rUid, out var crossComp))
            {
                if (!IsRouterOperational((rUid, crossComp, rComp)) ||
                    !IsMobileRouterInRangeOf(mobileRouter, (rUid, crossComp, rComp), out distSq))
                {
                    return;
                }
            }
            else
            {
                return;
            }

            if (distSq < bestDist)
            {
                bestDist = distSq;
                best = (rUid, rComp);
            }
        }

        // 1) Static routers covering the mobile router's current chunk (uses static router range).
        if (mXform.GridUid is { Valid: true } gridUid)
        {
            var localPos = Vector2.Transform(_transform.GetWorldPosition(mXform), _transform.GetInvWorldMatrix(gridUid));
            var chunkIdx = ChunkEntitySystem.GetChunkIndices(localPos);
            if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) &&
                _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
            {
                foreach (var rUid in netChunk.StaticRouters)
                    ConsiderCandidate(rUid);
            }
        }

        // 2) Cross-grid routers on the same map.
        if (TryGetRegistry(out var reg))
        {
            foreach (var rUid in reg!.UnindexedCrossGridRouters)
                ConsiderCandidate(rUid);

            if (reg.CrossGridRoutersByMap.TryGetValue(mCoords.MapId, out var mapCrossRouters))
            {
                foreach (var rUid in mapCrossRouters)
                    ConsiderCandidate(rUid);
            }
        }

        mobileRouter.Comp1.UplinkStaticRouter = best?.Owner;
        return best;
    }

    private bool IsMobileRouterInRangeOf(
        Entity<MobileRouterComponent, NetworkRouterComponent> mobileRouter,
        Entity<StaticRouterComponent, NetworkRouterComponent> staticRouter,
        out float distSq)
    {
        distSq = float.MaxValue;
        var mCarrier = GetCarrierEntity(mobileRouter.Owner);
        if (!_xformQuery.TryComp(mCarrier, out var mXform) || !_xformQuery.TryComp(staticRouter.Owner, out var sXform))
            return false;

        if (mXform.GridUid is not { Valid: true } mg || sXform.GridUid != mg)
            return false;

        var mCoords = _transform.GetMapCoordinates(mCarrier, mXform);
        var sCoords = _transform.GetMapCoordinates(staticRouter.Owner, sXform);
        if (mCoords.MapId == MapId.Nullspace || mCoords.MapId != sCoords.MapId)
            return false;

        if (!CanRoutersAutoLink(mobileRouter.Comp2, staticRouter.Comp2))
            return false;

        var range = GetRouterRange(staticRouter.Owner, staticRouter.Comp2);
        distSq = (mCoords.Position - sCoords.Position).LengthSquared();
        return distSq <= range * range;
    }

    private bool IsMobileRouterInRangeOf(
        Entity<MobileRouterComponent, NetworkRouterComponent> mobileRouter,
        Entity<CrossGridRouterComponent, NetworkRouterComponent> crossGridRouter,
        out float distSq)
    {
        distSq = float.MaxValue;
        var mCarrier = GetCarrierEntity(mobileRouter.Owner);
        if (!_xformQuery.TryComp(mCarrier, out var mXform) || !_xformQuery.TryComp(crossGridRouter.Owner, out var cXform))
            return false;

        var mCoords = _transform.GetMapCoordinates(mCarrier, mXform);
        var cCoords = _transform.GetMapCoordinates(crossGridRouter.Owner, cXform);
        if (mCoords.MapId == MapId.Nullspace || mCoords.MapId != cCoords.MapId)
            return false;

        if (!CanRoutersAutoLink(mobileRouter.Comp2, crossGridRouter.Comp2))
            return false;

        var range = GetRouterRange(crossGridRouter.Owner, crossGridRouter.Comp2);
        distSq = (mCoords.Position - cCoords.Position).LengthSquared();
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

        // Fast path: if sourceRouter itself covers and can connect to targetDevice, return a 1-hop route.
        if ((routerFilter == null || routerFilter(sourceRouter)) &&
            _routerQuery.TryComp(sourceRouter, out var sourceComp) &&
            IsEntityWithinRouterRange(sourceRouter, targetDevice) &&
            (CanConnect((sourceRouter, sourceComp), targetDevice) ||
             (unwrapped != targetDevice && CanConnect((sourceRouter, sourceComp), unwrapped))))
        {
            route = new RouterRoute(network.NetworkId, new[] { sourceRouter });
            return true;
        }

        if (network.TryFindRouteToDevice(sourceRouter, targetDevice, out route, routerFilter, (rUid, dev) => _routerQuery.TryComp(rUid, out var r) && CanConnect((rUid, r), dev)))
            return true;

        if (unwrapped != targetDevice &&
            network.TryFindRouteToDevice(sourceRouter, unwrapped, out route, routerFilter, (rUid, dev) => _routerQuery.TryComp(rUid, out var r) && CanConnect((rUid, r), dev)))
        {
            return true;
        }

        return false;
    }

    private bool TryFindBestRouteBetweenCoveringRouters(
        EntityUid sComp,
        EntityUid targetUid,
        List<Entity<NetworkRouterComponent>> sourceRouters,
        List<Entity<NetworkRouterComponent>> targetRouters,
        out Entity<NetworkRouterComponent>? startRouter,
        out RouterRoute? route,
        out string error)
    {
        startRouter = null;
        route = null;
        error = string.Empty;

        var sawBlacklist = false;

        // 1) Fast path: direct shared covering router (1-hop).
        for (var i = 0; i < sourceRouters.Count; i++)
        {
            var sRouter = sourceRouters[i];
            for (var j = 0; j < targetRouters.Count; j++)
            {
                if (sRouter.Owner != targetRouters[j].Owner)
                    continue;

                if (IsDeviceBlacklistedOnRouter(sRouter.Owner, sComp) ||
                    IsDeviceBlacklistedOnRouter(sRouter.Owner, targetUid))
                {
                    sawBlacklist = true;
                    continue;
                }

                var singleNet = GetRouterNetwork(sRouter.Owner);
                startRouter = sRouter;
                route = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { sRouter.Owner });
                return true;
            }
        }

        // 2) Cross-router path across any shared RouterNetwork (shortest valid route wins).
        RouterRoute? bestRoute = null;
        Entity<NetworkRouterComponent>? bestStart = null;
        var sawSameNetwork = false;
        var sawMissingUplink = false;

        for (var i = 0; i < sourceRouters.Count; i++)
        {
            var sRouter = sourceRouters[i];
            var sHop = _mobileRouterQuery.TryComp(sRouter.Owner, out var sMobile)
                ? ResolveMobileRouterUplink((sRouter.Owner, sMobile, sRouter.Comp))
                : sRouter;

            if (sHop == null)
            {
                sawMissingUplink = true;
                continue;
            }

            var sNet = GetRouterNetwork(sHop.Value.Owner);
            if (sNet == null)
                continue;

            for (var j = 0; j < targetRouters.Count; j++)
            {
                var tRouter = targetRouters[j];
                var tHop = _mobileRouterQuery.TryComp(tRouter.Owner, out var tMobile)
                    ? ResolveMobileRouterUplink((tRouter.Owner, tMobile, tRouter.Comp))
                    : tRouter;

                if (tHop == null)
                {
                    sawMissingUplink = true;
                    continue;
                }

                if (!sNet.Routers.Contains(tHop.Value.Owner))
                    continue;

                sawSameNetwork = true;

                if (!sNet.TryFindRoute(
                        sHop.Value.Owner,
                        tHop.Value.Owner,
                        out var coreRoute,
                        hop => IsRouterOperational(hop) &&
                               !IsDeviceBlacklistedOnRouter(hop, sComp) &&
                               !IsDeviceBlacklistedOnRouter(hop, targetUid)) ||
                    coreRoute == null)
                {
                    sawBlacklist = true;
                    continue;
                }

                RouterRoute candidateRoute;
                if (sHop.Value.Owner == sRouter.Owner && tHop.Value.Owner == tRouter.Owner)
                {
                    candidateRoute = coreRoute;
                }
                else
                {
                    var fullHops = new List<EntityUid>(coreRoute.Hops.Count + 2);
                    if (sHop.Value.Owner != sRouter.Owner)
                        fullHops.Add(sRouter.Owner);
                    fullHops.AddRange(coreRoute.Hops);
                    if (tHop.Value.Owner != tRouter.Owner)
                        fullHops.Add(tRouter.Owner);
                    candidateRoute = new RouterRoute(coreRoute.NetworkId, fullHops);
                }

                if (bestRoute == null || candidateRoute.HopCount < bestRoute.HopCount)
                {
                    bestRoute = candidateRoute;
                    bestStart = sRouter;
                    if (bestRoute.HopCount <= 2)
                        break;
                }
            }

            if (bestRoute is { HopCount: <= 2 })
                break;
        }

        if (bestRoute != null && bestStart != null)
        {
            startRouter = bestStart;
            route = bestRoute;
            return true;
        }

        if (sawBlacklist)
            error = "Connection blocked by an intermediate network router firewall.";
        else if (sawMissingUplink && !sawSameNetwork)
            error = "Mobile router has no active static router uplink.";
        else
            error = "Target device is on a different network router.";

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

        var sourceRouters = GetConnectableRoutersForEntity(sComp);
        if (sourceRouters.Count == 0)
        {
            error = "No operational station network router reachable from this computer.";
            return false;
        }

        var targetIsComputer = _computerQuery.HasComp(tComp);
        var targetRouters = targetIsComputer
            ? GetConnectableRoutersForEntity(tComp)
            : GetConnectableRoutersForEntity(targetUid, requireFullCanConnect: true);

        if (targetRouters.Count == 0)
        {
            error = "Target device is not connected to an operational station network router.";
            return false;
        }

        return TryFindBestRouteBetweenCoveringRouters(sComp, targetUid, sourceRouters, targetRouters, out _, out route, out error);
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

    private void ValidateActiveCrossRouterConnections(IEnumerable<EntityUid> affectedRouters)
    {
        var toBreak = new List<(EntityUid RouterUid, string ConnectionId, string Reason)>();
        var checkedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var routerUid in affectedRouters)
        {
            if (!_transitConnQuery.TryComp(routerUid, out var transit))
                continue;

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

        var sourceRouters = GetConnectableRoutersForEntity(sComp, requireFullCanConnect: true);
        if (sourceRouters.Count == 0)
        {
            error = GetRoutersCoveringEntity(sComp).Count > 0
                ? "Device GUID is blacklisted or cannot connect to the station network router."
                : "No operational station network router reachable from this computer.";
            return false;
        }

        var targetRouters = targetIsComputer
            ? GetConnectableRoutersForEntity(tComp, requireFullCanConnect: true)
            : GetConnectableRoutersForEntity(targetUid, requireFullCanConnect: true);

        if (targetRouters.Count == 0)
        {
            error = GetRoutersCoveringEntity(targetIsComputer ? tComp : targetUid).Count > 0
                ? "Device GUID is blacklisted or cannot connect to the station network router."
                : "Target device is not connected to an operational station network router.";
            return false;
        }

        return TryFindBestRouteBetweenCoveringRouters(sComp, targetUid, sourceRouters, targetRouters, out sharedRouter, out route, out error);
    }
}
