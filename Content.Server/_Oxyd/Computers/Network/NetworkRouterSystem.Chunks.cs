using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.Framework;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.SurveillanceCamera.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Enumerators;

namespace Content.Server._Oxyd.Computers.Network;

public sealed partial class NetworkRouterSystem
{
    private EntityUid GetCarrierEntity(EntityUid uid)
    {
        if (_computerQuery.TryComp(uid, out var comp) && comp.HostMachine is { Valid: true } hm && Exists(hm))
            return hm;
        return uid;
    }

    private bool ShouldDeferGridChunkIndexing(EntityUid gridUid, TransformComponent xform)
    {
        if (LifeStage(gridUid) < EntityLifeStage.Initialized)
            return true;

        return LifeStage(gridUid) < EntityLifeStage.MapInitialized &&
               !_mapSystem.IsInitialized(xform.MapID);
    }

    private void ProcessPendingChunkIndexes()
    {
        var query = EntityQueryEnumerator<PendingNetworkChunkIndexComponent>();
        while (query.MoveNext(out var uid, out var pending))
            TryProcessPendingChunkIndex((uid, pending));
    }

    private bool TryProcessPendingChunkIndex(Entity<PendingNetworkChunkIndexComponent> ent)
    {
        if (TerminatingOrDeleted(ent.Owner))
        {
            RemCompDeferred<PendingNetworkChunkIndexComponent>(ent.Owner);
            return true;
        }

        if (!ent.Comp.IsRouter && !ent.Comp.IsEndpoint)
        {
            RemCompDeferred<PendingNetworkChunkIndexComponent>(ent.Owner);
            return true;
        }

        var carrier = GetCarrierEntity(ent.Owner);
        if (_xformQuery.TryComp(carrier, out var xform) &&
            xform.Anchored &&
            xform.GridUid is { Valid: true } gridUid &&
            ShouldDeferGridChunkIndexing(gridUid, xform))
        {
            return false;
        }

        var isRouter = ent.Comp.IsRouter;
        var isEndpoint = ent.Comp.IsEndpoint;
        ent.Comp.IsRouter = false;
        ent.Comp.IsEndpoint = false;
        RemCompDeferred<PendingNetworkChunkIndexComponent>(ent.Owner);

        if (isRouter)
            RefreshRouterChunkIndex(ent.Owner);

        if (isEndpoint)
            RefreshEndpointChunkIndex(ent.Owner);

        return true;
    }

    private static void RegisterAnchoredRouterOnMap(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid, MapId mapId)
    {
        UnregisterAnchoredRouterFromMap(reg, routerUid);
        if (mapId == MapId.Nullspace)
            return;

        if (!reg.AnchoredRoutersByMap.TryGetValue(mapId, out var set))
        {
            set = new HashSet<EntityUid>();
            reg.AnchoredRoutersByMap[mapId] = set;
        }

        set.Add(routerUid);
        reg.AnchoredRouterMap[routerUid] = mapId;
    }

    private static void UnregisterAnchoredRouterFromMap(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid)
    {
        if (!reg.AnchoredRouterMap.Remove(routerUid, out var oldMapId))
            return;

        if (reg.AnchoredRoutersByMap.TryGetValue(oldMapId, out var set))
        {
            set.Remove(routerUid);
            if (set.Count == 0)
                reg.AnchoredRoutersByMap.Remove(oldMapId);
        }
    }

    public void RefreshRouterChunkIndex(EntityUid routerUid)
    {
        UnregisterRouterFromChunks(routerUid);
        if (TryGetRegistry(out var existingReg))
        {
            existingReg!.UnindexedRouters.Remove(routerUid);
            UnregisterAnchoredRouterFromMap(existingReg, routerUid);
        }

        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return;

        if (!_routerQuery.TryComp(routerUid, out var rComp) || rComp.IsMobileRouter)
            return;

        if (!_xformQuery.TryComp(routerUid, out var xform))
            return;

        if (!xform.Anchored || xform.GridUid is not { Valid: true } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
        {
            if (rComp.AllowCrossGridAndSpace)
                GetOrCreateRegistry()?.UnindexedRouters.Add(routerUid);
            RebuildRouterDeviceCache(routerUid);
            return;
        }

        if (ShouldDeferGridChunkIndexing(gridUid, xform))
        {
            var pending = EnsureComp<PendingNetworkChunkIndexComponent>(routerUid);
            pending.IsRouter = true;
            return;
        }

        var rCoords = _transform.GetMapCoordinates(routerUid, xform);
        if (rComp.AllowCrossGridAndSpace && rCoords.MapId != MapId.Nullspace && GetOrCreateRegistry() is { } regSingleton)
            RegisterAnchoredRouterOnMap(regSingleton, routerUid, rCoords.MapId);

        var worldPos = rCoords.Position;
        var range = GetRouterRange(routerUid);
        var rangeSq = range * range;
        var reg = EnsureComp<RegisteredRouterChunksComponent>(routerUid);

        void IndexGridChunks(EntityUid targetGridUid, MapGridComponent targetGrid)
        {
            if (!_xformQuery.TryComp(targetGridUid, out var targetGridXform) ||
                ShouldDeferGridChunkIndexing(targetGridUid, targetGridXform))
            {
                return;
            }

            var localPos = Vector2.Transform(worldPos, _transform.GetInvWorldMatrix(targetGridUid));
            var enumerator = new ChunkIndicesEnumerator(localPos, range, ChunkEntitySystem.ChunkSize);

            while (enumerator.MoveNext(out var chunkIdxNullable))
            {
                var chunkIdx = chunkIdxNullable.Value;
                if (!_mapSystem.HasChunk(targetGridUid, targetGrid, chunkIdx))
                    continue;

                var chunkMin = new Vector2(chunkIdx.X * ChunkEntitySystem.ChunkSize, chunkIdx.Y * ChunkEntitySystem.ChunkSize);
                var chunkMax = chunkMin + new Vector2(ChunkEntitySystem.ChunkSize, ChunkEntitySystem.ChunkSize);
                var clamped = Vector2.Clamp(localPos, chunkMin, chunkMax);
                if ((clamped - localPos).LengthSquared() > rangeSq)
                    continue;

                var chunkEnt = _chunkEntities.GetOrCreateChunk(targetGridUid, chunkIdx);
                EnsureComp<NetworkChunkComponent>(chunkEnt.Owner).StaticRouters.Add(routerUid);
                reg.Chunks.Add((targetGridUid, chunkIdx));
            }
        }

        IndexGridChunks(gridUid, grid);

        // Also index chunks on any other grids on the same map within range only for special cross-grid routers.
        if (rComp.AllowCrossGridAndSpace && rCoords.MapId != MapId.Nullspace)
        {
            var rangeVec = new Vector2(range, range);
            var worldAabb = new Box2(worldPos - rangeVec, worldPos + rangeVec);
            var nearbyGrids = new List<Entity<MapGridComponent>>();
            _mapSystem.FindGridsIntersecting(rCoords.MapId, worldAabb, ref nearbyGrids);
            foreach (var nearbyGrid in nearbyGrids)
            {
                if (nearbyGrid.Owner == gridUid)
                    continue;

                IndexGridChunks(nearbyGrid.Owner, nearbyGrid.Comp);
            }
        }

        RebuildRouterDeviceCache(routerUid);
    }

    private void UnregisterRouterFromChunks(EntityUid routerUid)
    {
        if (!_regRouterQuery.TryComp(routerUid, out var reg))
            return;

        foreach (var (gridUid, chunkIdx) in reg.Chunks)
        {
            if (!_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt))
                continue;

            if (_netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
            {
                netChunk.StaticRouters.Remove(routerUid);
                CleanupEmptyNetworkChunk(chunkEnt.Value.Owner, netChunk);
            }
        }

        reg.Chunks.Clear();
    }

    public void RefreshEndpointChunkIndex(EntityUid deviceUid)
    {
        UnregisterEndpointFromChunk(deviceUid);
        if (TryGetRegistry(out var existingReg))
            existingReg!.UnindexedDevices.Remove(deviceUid);

        if (!Exists(deviceUid) || TerminatingOrDeleted(deviceUid))
            return;

        var isComputer = _computerQuery.HasComp(deviceUid);
        var carrier = GetCarrierEntity(deviceUid);
        if (!_xformQuery.TryComp(carrier, out var xform))
            return;

        if (xform.Anchored && xform.GridUid is { Valid: true } gridUid && _gridQuery.TryComp(gridUid, out var grid))
        {
            if (isComputer)
                RemCompDeferred<ActiveMobileNetworkEndpointComponent>(deviceUid);

            if (ShouldDeferGridChunkIndexing(gridUid, xform))
            {
                var pending = EnsureComp<PendingNetworkChunkIndexComponent>(deviceUid);
                pending.IsEndpoint = true;
                return;
            }

            var localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gridUid));
            var chunkIdx = ChunkEntitySystem.GetChunkIndices(localPos);
            if (_mapSystem.HasChunk(gridUid, grid, chunkIdx))
            {
                var chunkEnt = _chunkEntities.GetOrCreateChunk(gridUid, chunkIdx);
                var netChunk = EnsureComp<NetworkChunkComponent>(chunkEnt.Owner);
                netChunk.StaticDevices.Add(deviceUid);

                var regEp = EnsureComp<RegisteredEndpointChunkComponent>(deviceUid);
                regEp.GridUid = gridUid;
                regEp.Chunk = chunkIdx;

                EnsureCoveringRoutersRegisteredOnChunk(gridUid, chunkIdx, netChunk);

                foreach (var routerUid in netChunk.StaticRouters)
                    AddDeviceToRouterCache(routerUid, deviceUid);
            }
            else
            {
                GetOrCreateRegistry()?.UnindexedDevices.Add(deviceUid);
                NotifyUnindexedDeviceAdded(deviceUid);
            }
            return;
        }

        if (isComputer)
        {
            if (HasActiveNetworkCard(deviceUid))
            {
                var mobile = EnsureComp<ActiveMobileNetworkEndpointComponent>(deviceUid);
                var nr = FindNearestRouter(deviceUid);
                mobile.LastRouter = nr?.Owner;
                if (nr != null)
                    AddDeviceToRouterCache(nr.Value.Owner, deviceUid);
            }
            else
            {
                RemCompDeferred<ActiveMobileNetworkEndpointComponent>(deviceUid);
            }
        }
        else
        {
            GetOrCreateRegistry()?.UnindexedDevices.Add(deviceUid);
            NotifyUnindexedDeviceAdded(deviceUid);
        }
    }

    private void UnregisterEndpointFromChunk(EntityUid entityUid)
    {
        if (!_regEndpointQuery.TryComp(entityUid, out var reg))
            return;

        if (_chunkEntities.TryGetChunk(reg.GridUid, reg.Chunk, out var chunkEnt) &&
            _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
        {
            netChunk.StaticDevices.Remove(entityUid);

            foreach (var routerUid in netChunk.StaticRouters)
                MarkDeviceForRouterRemovalOn(routerUid, entityUid, "Device moved or unregistered from chunk.");

            CleanupEmptyNetworkChunk(chunkEnt.Value.Owner, netChunk);
        }

        RemCompDeferred<RegisteredEndpointChunkComponent>(entityUid);
    }

    private void EnsureCoveringRoutersRegisteredOnChunk(EntityUid gridUid, Vector2i chunkIdx, NetworkChunkComponent netChunk)
    {
        if (!_xformQuery.TryComp(gridUid, out var gridXform) || gridXform.MapID == MapId.Nullspace)
            return;

        var gridMapId = gridXform.MapID;
        var invGridMatrix = _transform.GetInvWorldMatrix(gridUid);
        var chunkMin = new Vector2(chunkIdx.X * ChunkEntitySystem.ChunkSize, chunkIdx.Y * ChunkEntitySystem.ChunkSize);
        var chunkMax = chunkMin + new Vector2(ChunkEntitySystem.ChunkSize, ChunkEntitySystem.ChunkSize);

        var routerQuery = EntityQueryEnumerator<NetworkRouterComponent, TransformComponent>();
        while (routerQuery.MoveNext(out var rUid, out var rComp, out var rXform))
        {
            if (rComp.IsMobileRouter || !rXform.Anchored || rXform.MapID != gridMapId)
                continue;

            if (!rComp.AllowCrossGridAndSpace && rXform.GridUid != gridUid)
                continue;

            if (netChunk.StaticRouters.Contains(rUid))
                continue;

            var range = GetRouterRange(rUid, rComp);
            var rLocal = Vector2.Transform(_transform.GetWorldPosition(rXform), invGridMatrix);
            var clamped = Vector2.Clamp(rLocal, chunkMin, chunkMax);
            if ((clamped - rLocal).LengthSquared() <= range * range)
            {
                netChunk.StaticRouters.Add(rUid);
                EnsureComp<RegisteredRouterChunksComponent>(rUid).Chunks.Add((gridUid, chunkIdx));
            }
        }
    }

    private void CleanupEmptyNetworkChunk(EntityUid chunkUid, NetworkChunkComponent netChunk)
    {
        if (netChunk.StaticRouters.Count > 0 || netChunk.StaticDevices.Count > 0)
            return;

        RemComp<NetworkChunkComponent>(chunkUid);
        if (TryComp<ChunkEntityComponent>(chunkUid, out var ce))
            _chunkEntities.TryRemoveChunk((chunkUid, ce, MetaData(chunkUid)));
    }

    private void RebuildRouterDeviceCache(EntityUid routerUid)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return;

        var cache = EnsureComp<RouterDeviceCacheComponent>(routerUid);
        cache.CachedDevices.Clear();
        cache.CachedDevicesByTag.Clear();
        EnsureTypedCacheBuckets(cache);
        ComponentTypeSubscriptionHelper.ClearBuckets(cache.CachedDevicesByCompType);
        cache.PendingRemovalDevices.Clear();
        cache.CacheInitialized = true;

        if (_regRouterQuery.TryComp(routerUid, out var reg))
        {
            foreach (var (gridUid, chunkIdx) in reg.Chunks)
            {
                if (!_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) ||
                    !_netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
                {
                    continue;
                }

                foreach (var devUid in netChunk.StaticDevices)
                    AddDeviceToRouterCache(routerUid, devUid, cache);
            }
        }

        if (TryGetRegistry(out var registry))
        {
            foreach (var devUid in registry!.UnindexedDevices)
                AddDeviceToRouterCache(routerUid, devUid, cache);
        }

        var mobileQuery = EntityQueryEnumerator<ActiveMobileNetworkEndpointComponent>();
        while (mobileQuery.MoveNext(out var mobileUid, out var mobile))
        {
            if (mobile.LastRouter == routerUid)
                AddDeviceToRouterCache(routerUid, mobileUid, cache);
        }
    }

    private void NotifyUnindexedDeviceAdded(EntityUid deviceUid)
    {
        foreach (var rEnt in GetRoutersCoveringEntity(deviceUid, RouterLookupRange, requireOperational: false))
            AddDeviceToRouterCache(rEnt.Owner, deviceUid);
    }

    private void AddDeviceToRouterCache(EntityUid routerUid, EntityUid deviceUid, RouterDeviceCacheComponent? cache = null)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid) ||
            !Exists(deviceUid) || TerminatingOrDeleted(deviceUid))
        {
            return;
        }

        if (!IsEntityWithinRouterRange(routerUid, deviceUid))
            return;

        cache ??= EnsureComp<RouterDeviceCacheComponent>(routerUid);
        cache.PendingRemovalDevices.Remove(deviceUid);
        cache.CachedDevices.Add(deviceUid);
        EnsureTypedCacheBuckets(cache);
        ComponentTypeSubscriptionHelper.IndexEntity(EntityManager, cache.CachedDevicesByCompType, deviceUid);

        foreach (var tag in GetDeviceGroupingTags(deviceUid))
        {
            if (string.IsNullOrWhiteSpace(tag))
                continue;

            if (!cache.CachedDevicesByTag.TryGetValue(tag, out var set))
            {
                set = new HashSet<EntityUid>();
                cache.CachedDevicesByTag[tag] = set;
            }

            set.Add(deviceUid);
        }
    }

    public void MarkDeviceForRouterRemoval(EntityUid deviceUid, string reason = "Device disconnected.", bool immediateClose = false)
    {
        if (immediateClose)
            CloseAllConnectionsForEntity(deviceUid, reason);

        if (_regEndpointQuery.TryComp(deviceUid, out var reg) &&
            _chunkEntities.TryGetChunk(reg.GridUid, reg.Chunk, out var chunkEnt) &&
            _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
        {
            foreach (var rUid in netChunk.StaticRouters)
                MarkDeviceForRouterRemovalOn(rUid, deviceUid, reason);
        }

        if (_activeConnQuery.TryComp(deviceUid, out var activeConns))
        {
            foreach (var rec in activeConns.Connections)
                MarkDeviceForRouterRemovalOn(rec.RouterUid, deviceUid, reason);
        }

        if (TryGetRegistry(out var registry))
        {
            foreach (var rUid in registry!.UnindexedRouters)
                MarkDeviceForRouterRemovalOn(rUid, deviceUid, reason);
        }
    }

    private void MarkDeviceForRouterRemovalOn(EntityUid routerUid, EntityUid deviceUid, string reason)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return;

        if (!_routerCacheQuery.TryComp(routerUid, out var cache))
            return;

        if (!cache.CachedDevices.Contains(deviceUid) &&
            !(_activeConnQuery.TryComp(deviceUid, out var conns) && conns.Connections.Any(c => c.RouterUid == routerUid)))
        {
            return;
        }

        cache.PendingRemovalDevices.Add(deviceUid);
        EnsureComp<ActiveRouterCacheCleanupComponent>(routerUid);
    }

    private void ProcessPendingRouterCacheCleanups()
    {
        var query = EntityQueryEnumerator<ActiveRouterCacheCleanupComponent, RouterDeviceCacheComponent, NetworkRouterComponent>();
        while (query.MoveNext(out var routerUid, out _, out var cache, out var router))
        {
            if (cache.PendingRemovalDevices.Count > 0)
            {
                var toRemove = cache.PendingRemovalDevices.ToList();
                cache.PendingRemovalDevices.Clear();

                foreach (var devUid in toRemove)
                {
                    RemoveDeviceFromRouterCache(cache, devUid);
                    CloseConnectionsForDeviceOnRouter((routerUid, router), devUid, "Device disconnected from router.");
                }
            }

            RemCompDeferred<ActiveRouterCacheCleanupComponent>(routerUid);
        }
    }

    private static void RemoveDeviceFromRouterCache(RouterDeviceCacheComponent cache, EntityUid devUid)
    {
        cache.CachedDevices.Remove(devUid);
        ComponentTypeSubscriptionHelper.RemoveEntity(cache.CachedDevicesByCompType, devUid);
        List<string>? emptyTags = null;
        foreach (var (tag, set) in cache.CachedDevicesByTag)
        {
            if (set.Remove(devUid) && set.Count == 0)
            {
                emptyTags ??= new List<string>();
                emptyTags.Add(tag);
            }
        }

        if (emptyTags != null)
        {
            foreach (var tag in emptyTags)
                cache.CachedDevicesByTag.Remove(tag);
        }
    }

    private void EnsureTypedCacheBuckets(RouterDeviceCacheComponent cache)
    {
        if (cache.CachedDevicesByCompType.Count == 0 && _indexedCompTypes.Count > 0)
            cache.CachedDevicesByCompType = ComponentTypeSubscriptionHelper.CreateBuckets(_indexedCompTypes);
    }

    private void OnIndexedComponentAdded(EntityUid uid, Type compType, IComponent _)
    {
        UpdateIndexedComponentInRouterCaches(uid, compType, added: true);
    }

    private void OnIndexedComponentRemoved(EntityUid uid, Type compType, IComponent _)
    {
        UpdateIndexedComponentInRouterCaches(uid, compType, added: false);
    }

    private void UpdateIndexedComponentInRouterCaches(EntityUid uid, Type compType, bool added)
    {
        void ApplyToRouter(EntityUid routerUid)
        {
            if (!_routerCacheQuery.TryComp(routerUid, out var cache) || !cache.CacheInitialized)
                return;

            if (added)
            {
                if (!cache.CachedDevices.Contains(uid))
                    return;

                EnsureTypedCacheBuckets(cache);
                ComponentTypeSubscriptionHelper.AddToBucket(cache.CachedDevicesByCompType, compType, uid);
            }
            else
            {
                ComponentTypeSubscriptionHelper.RemoveFromBucket(cache.CachedDevicesByCompType, compType, uid);
            }
        }

        if (_regEndpointQuery.TryComp(uid, out var reg) &&
            _chunkEntities.TryGetChunk(reg.GridUid, reg.Chunk, out var chunkEnt) &&
            _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
        {
            foreach (var rUid in netChunk.StaticRouters)
                ApplyToRouter(rUid);
        }

        if (_mobileEndpointQuery.TryComp(uid, out var mobile) && mobile.LastRouter is { Valid: true } lastRouter)
            ApplyToRouter(lastRouter);

        if (TryGetRegistry(out var registry))
        {
            foreach (var rUid in registry!.UnindexedRouters)
                ApplyToRouter(rUid);
        }

        if (compType == typeof(Content.Shared.Research.Components.ResearchServerComponent))
        {
            var ev = new NetworkResearchServiceChangedEvent(uid, added);
            RaiseLocalEvent(ref ev);
        }
    }

    private void SyncDeviceGroupingTagsFromCamera(EntityUid camUid, SurveillanceCameraComponent cam)
    {
        var netDev = EnsureComp<OxydNetworkDeviceComponent>(camUid);
        if (netDev.GroupingTags.Count > 0)
            return;

        if (_devNetQuery.TryComp(camUid, out var devNet) &&
            devNet.ReceiveFrequencyId is { } freqProto &&
            !string.IsNullOrWhiteSpace(freqProto.Id))
        {
            netDev.GroupingTags.Add(freqProto.Id);
            return;
        }

        if (cam.AvailableNetworks.Count > 0 && !string.IsNullOrWhiteSpace(cam.AvailableNetworks[0].Id))
        {
            netDev.GroupingTags.Add(cam.AvailableNetworks[0].Id);
        }
    }

    public List<string> GetDeviceGroupingTags(EntityUid deviceUid)
    {
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddTag(string? tag)
        {
            if (!string.IsNullOrWhiteSpace(tag) && seen.Add(tag))
                tags.Add(tag);
        }

        var compUid = UnwrapComputerEntity(deviceUid);
        if (_computerQuery.HasComp(compUid))
        {
            foreach (var nic in GetInstalledNetworkCards(compUid))
            {
                foreach (var tag in nic.Comp.GroupingTags)
                    AddTag(tag);
            }
        }

        if (_netDeviceQuery.TryComp(deviceUid, out var netDev))
        {
            foreach (var tag in netDev.GroupingTags)
                AddTag(tag);
        }
        else if (compUid != deviceUid && _netDeviceQuery.TryComp(compUid, out var compNetDev))
        {
            foreach (var tag in compNetDev.GroupingTags)
                AddTag(tag);
        }

        if (TryComp<DataServerComponent>(deviceUid, out var dataServer))
        {
            foreach (var proto in dataServer.ServerProtocols)
                AddTag(proto);
        }
        else if (compUid != deviceUid && TryComp<DataServerComponent>(compUid, out var compDataServer))
        {
            foreach (var proto in compDataServer.ServerProtocols)
                AddTag(proto);
        }

        if (tags.Count == 0)
        {
            if (_devNetQuery.TryComp(deviceUid, out var devNet) &&
                devNet.ReceiveFrequencyId is { } freqProto &&
                !string.IsNullOrWhiteSpace(freqProto.Id))
            {
                AddTag(freqProto.Id);
            }
            else if (_camQuery.TryComp(deviceUid, out var cam) && cam.AvailableNetworks.Count > 0)
            {
                AddTag(cam.AvailableNetworks[0].Id);
            }
        }

        return tags;
    }

    public string GetPrimaryGroupingTag(EntityUid deviceUid, string defaultTag = "General")
    {
        var tags = GetDeviceGroupingTags(deviceUid);
        return tags.Count > 0 ? tags[0] : defaultTag;
    }

    public void UpdateDeviceGroupingTags(EntityUid deviceUid)
    {
        if (_regEndpointQuery.TryComp(deviceUid, out var reg) &&
            _chunkEntities.TryGetChunk(reg.GridUid, reg.Chunk, out var chunkEnt) &&
            _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
        {
            foreach (var rUid in netChunk.StaticRouters)
            {
                if (_routerCacheQuery.TryComp(rUid, out var cache))
                {
                    RemoveDeviceFromRouterCache(cache, deviceUid);
                    AddDeviceToRouterCache(rUid, deviceUid, cache);
                }
            }
        }
    }
}
