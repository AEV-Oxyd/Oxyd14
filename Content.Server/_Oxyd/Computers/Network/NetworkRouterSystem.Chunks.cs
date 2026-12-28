using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.Framework;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.SurveillanceCamera.Components;
using Robust.Shared.EntitySerialization;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Enumerators;
using Robust.Shared.Map.Events;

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

        // While deserializing a map YAML that contains saved ChunkEntities (e.g. decal or Z-level chunks),
        // grid child entities start up before saved ChunkEntities finish OnChunkStartup().
        // Calling GetOrCreateChunk before SavedChunkCount <= ChunkCount creates duplicate ChunkEntities.
        if (!_chunkContainerQuery.TryComp(gridUid, out var container) ||
            container.SavedChunkCount > container.ChunkCount)
        {
            return true;
        }

        return LifeStage(gridUid) < EntityLifeStage.MapInitialized &&
               !_mapSystem.IsInitialized(xform.MapID);
    }

    [SubscribeLocalEvent]
    private void OnChunkEntityAdded(ref ChunkEntityAddedEvent args)
    {
        if (!_chunkContainerQuery.TryComp(args.Root, out var container) ||
            container.SavedChunkCount > container.ChunkCount)
        {
            return;
        }

        ProcessPendingChunkIndexes();
    }

    private void OnBeforeSerialization(BeforeSerializationEvent ev)
    {
        if (ev.Category is not (FileCategory.Map or FileCategory.Grid))
            return;

        // Prune transient NetworkChunkComponent entries before ChunkEntitySystem collects ChunkEntities
        // for YAML serialization so router-only ChunkEntities are not baked into saved maps.
        // Affected routers and endpoints are queued for re-indexing on the next Update tick.
        HashSet<EntityUid>? affectedRouters = null;
        HashSet<EntityUid>? affectedEndpoints = null;

        foreach (var ent in ev.Entities)
        {
            if (!_chunkContainerQuery.TryComp(ent, out var container) || container.Chunks.Count == 0)
                continue;

            List<EntityUid>? chunksToPrune = null;
            foreach (var chunkUid in container.Chunks.Values)
            {
                if (_netChunkQuery.HasComp(chunkUid))
                {
                    chunksToPrune ??= new List<EntityUid>();
                    chunksToPrune.Add(chunkUid);
                }
            }

            if (chunksToPrune == null)
                continue;

            foreach (var chunkUid in chunksToPrune)
            {
                if (!_netChunkQuery.TryComp(chunkUid, out var netChunk))
                    continue;

                foreach (var routerUid in netChunk.StaticRouters)
                {
                    affectedRouters ??= new HashSet<EntityUid>();
                    affectedRouters.Add(routerUid);
                }

                foreach (var devUid in netChunk.StaticDevices)
                {
                    affectedEndpoints ??= new HashSet<EntityUid>();
                    affectedEndpoints.Add(devUid);
                }

                netChunk.StaticRouters.Clear();
                netChunk.StaticDevices.Clear();
                RemComp<NetworkChunkComponent>(chunkUid);

                if (_chunkEntityQuery.TryComp(chunkUid, out var ce))
                    _chunkEntities.TryRemoveChunk((chunkUid, ce, MetaData(chunkUid)));
            }
        }

        if (affectedRouters != null)
        {
            foreach (var routerUid in affectedRouters)
            {
                if (TerminatingOrDeleted(routerUid))
                    continue;

                if (_regRouterQuery.TryComp(routerUid, out var regRouter))
                    regRouter.Chunks.Clear();

                var pending = EnsureComp<PendingNetworkChunkIndexComponent>(routerUid);
                pending.IsRouter = true;
            }
        }

        if (affectedEndpoints != null)
        {
            foreach (var devUid in affectedEndpoints)
            {
                if (TerminatingOrDeleted(devUid))
                    continue;

                if (_regEndpointQuery.TryComp(devUid, out var regEndpoint))
                    regEndpoint.GridUid = EntityUid.Invalid;

                var pending = EnsureComp<PendingNetworkChunkIndexComponent>(devUid);
                pending.IsEndpoint = true;
            }
        }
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

    private static void RegisterStaticRouterOnGrid(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid, EntityUid gridUid)
    {
        UnregisterStaticRouterFromGrid(reg, routerUid);
        if (!gridUid.Valid)
            return;

        if (!reg.StaticRoutersByGrid.TryGetValue(gridUid, out var set))
        {
            set = new HashSet<EntityUid>();
            reg.StaticRoutersByGrid[gridUid] = set;
        }

        set.Add(routerUid);
        reg.StaticRouterGrid[routerUid] = gridUid;
    }

    private static void UnregisterStaticRouterFromGrid(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid)
    {
        if (!reg.StaticRouterGrid.Remove(routerUid, out var oldGridUid))
            return;

        if (reg.StaticRoutersByGrid.TryGetValue(oldGridUid, out var set))
        {
            set.Remove(routerUid);
            if (set.Count == 0)
                reg.StaticRoutersByGrid.Remove(oldGridUid);
        }
    }

    private static void RegisterCrossGridRouterOnMap(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid, MapId mapId)
    {
        UnregisterCrossGridRouterFromMap(reg, routerUid);
        if (mapId == MapId.Nullspace)
            return;

        if (!reg.CrossGridRoutersByMap.TryGetValue(mapId, out var set))
        {
            set = new HashSet<EntityUid>();
            reg.CrossGridRoutersByMap[mapId] = set;
        }

        set.Add(routerUid);
        reg.CrossGridRouterMap[routerUid] = mapId;
    }

    private static void UnregisterCrossGridRouterFromMap(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid)
    {
        if (!reg.CrossGridRouterMap.Remove(routerUid, out var oldMapId))
            return;

        if (reg.CrossGridRoutersByMap.TryGetValue(oldMapId, out var set))
        {
            set.Remove(routerUid);
            if (set.Count == 0)
                reg.CrossGridRoutersByMap.Remove(oldMapId);
        }
    }

    private void RegisterRouterSsid(EntityUid routerUid, string? ssid)
    {
        var reg = GetOrCreateRegistry();
        if (reg == null)
            return;

        UnregisterRouterSsid(reg, routerUid);
        if (string.IsNullOrWhiteSpace(ssid))
            return;

        var trimmed = ssid.Trim();
        reg.RoutersBySsid[trimmed] = routerUid;
        reg.RouterSsid[routerUid] = trimmed;
    }

    private static void UnregisterRouterSsid(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid)
    {
        if (!reg.RouterSsid.Remove(routerUid, out var oldSsid))
            return;

        if (reg.RoutersBySsid.TryGetValue(oldSsid, out var owner) && owner == routerUid)
            reg.RoutersBySsid.Remove(oldSsid);
    }

    public void RefreshRouterChunkIndex(EntityUid routerUid)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid) || !_routerQuery.TryComp(routerUid, out var router))
        {
            UnregisterRouterFromChunks(routerUid);
            if (TryGetRegistry(out var existingReg))
            {
                existingReg!.UnindexedCrossGridRouters.Remove(routerUid);
                UnregisterStaticRouterFromGrid(existingReg, routerUid);
                UnregisterCrossGridRouterFromMap(existingReg, routerUid);
            }
            return;
        }

        if (_crossGridRouterQuery.TryComp(routerUid, out var crossGrid))
        {
            RefreshRouterChunkIndex((routerUid, crossGrid, router));
            return;
        }

        if (_staticRouterQuery.TryComp(routerUid, out var staticRouter))
        {
            RefreshRouterChunkIndex((routerUid, staticRouter, router));
        }
    }

    public void RefreshRouterChunkIndex(Entity<StaticRouterComponent, NetworkRouterComponent> ent)
    {
        var routerUid = ent.Owner;
        UnregisterRouterFromChunks(routerUid);
        if (TryGetRegistry(out var existingReg))
            UnregisterStaticRouterFromGrid(existingReg!, routerUid);

        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return;

        if (!_xformQuery.TryComp(routerUid, out var xform))
            return;

        if (!xform.Anchored || xform.GridUid is not { Valid: true } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
        {
            RebuildRouterDeviceCache(routerUid);
            return;
        }

        if (ShouldDeferGridChunkIndexing(gridUid, xform))
        {
            var pending = EnsureComp<PendingNetworkChunkIndexComponent>(routerUid);
            pending.IsRouter = true;
            return;
        }

        if (GetOrCreateRegistry() is { } regSingleton)
            RegisterStaticRouterOnGrid(regSingleton, routerUid, gridUid);

        var rCoords = _transform.GetMapCoordinates(routerUid, xform);
        var worldPos = rCoords.Position;
        var range = GetRouterRange(routerUid, ent.Comp2);
        var rangeSq = range * range;
        var reg = EnsureComp<RegisteredRouterChunksComponent>(routerUid);

        IndexRouterGridChunks(routerUid, reg, gridUid, grid, worldPos, range, rangeSq);
        RebuildRouterDeviceCache(routerUid);
    }

    public void RefreshRouterChunkIndex(Entity<CrossGridRouterComponent, NetworkRouterComponent> ent)
    {
        var routerUid = ent.Owner;
        UnregisterRouterFromChunks(routerUid);
        if (TryGetRegistry(out var existingReg))
        {
            existingReg!.UnindexedCrossGridRouters.Remove(routerUid);
            UnregisterCrossGridRouterFromMap(existingReg, routerUid);
        }

        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return;

        if (!_xformQuery.TryComp(routerUid, out var xform))
            return;

        var rCoords = _transform.GetMapCoordinates(routerUid, xform);
        if (!xform.Anchored || xform.GridUid is not { Valid: true } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
        {
            if (GetOrCreateRegistry() is { } unindexedReg)
            {
                unindexedReg.UnindexedCrossGridRouters.Add(routerUid);
                if (rCoords.MapId != MapId.Nullspace)
                    RegisterCrossGridRouterOnMap(unindexedReg, routerUid, rCoords.MapId);
            }

            RebuildRouterDeviceCache(routerUid);
            return;
        }

        if (ShouldDeferGridChunkIndexing(gridUid, xform))
        {
            var pending = EnsureComp<PendingNetworkChunkIndexComponent>(routerUid);
            pending.IsRouter = true;
            return;
        }

        if (rCoords.MapId != MapId.Nullspace && GetOrCreateRegistry() is { } regSingleton)
            RegisterCrossGridRouterOnMap(regSingleton, routerUid, rCoords.MapId);

        var worldPos = rCoords.Position;
        var range = GetRouterRange(routerUid, ent.Comp2);
        var rangeSq = range * range;
        var reg = EnsureComp<RegisteredRouterChunksComponent>(routerUid);

        IndexRouterGridChunks(routerUid, reg, gridUid, grid, worldPos, range, rangeSq);

        if (rCoords.MapId != MapId.Nullspace)
        {
            var rangeVec = new Vector2(range, range);
            var worldAabb = new Box2(worldPos - rangeVec, worldPos + rangeVec);
            var nearbyGrids = new List<Entity<MapGridComponent>>();
            _mapSystem.FindGridsIntersecting(rCoords.MapId, worldAabb, ref nearbyGrids);
            foreach (var nearbyGrid in nearbyGrids)
            {
                if (nearbyGrid.Owner == gridUid)
                    continue;

                IndexRouterGridChunks(routerUid, reg, nearbyGrid.Owner, nearbyGrid.Comp, worldPos, range, rangeSq);
            }
        }

        RebuildRouterDeviceCache(routerUid);
    }

    private void IndexRouterGridChunks(
        EntityUid routerUid,
        RegisteredRouterChunksComponent reg,
        EntityUid targetGridUid,
        MapGridComponent targetGrid,
        Vector2 worldPos,
        float range,
        float rangeSq)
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
                var oldRouter = mobile.LastRouter;
                var nr = FindNearestRouter(deviceUid);
                if (oldRouter is { Valid: true } prevR && prevR != nr?.Owner && _routerCacheQuery.TryComp(prevR, out var prevCache))
                    prevCache.MobileEndpoints.Remove(deviceUid);

                mobile.LastRouter = nr?.Owner;
                if (nr != null)
                {
                    EnsureComp<RouterDeviceCacheComponent>(nr.Value.Owner).MobileEndpoints.Add(deviceUid);
                    AddDeviceToRouterCache(nr.Value.Owner, deviceUid);
                }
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

        if (!TryGetRegistry(out var reg))
            return;

        var gridMapId = gridXform.MapID;
        var invGridMatrix = _transform.GetInvWorldMatrix(gridUid);
        var chunkMin = new Vector2(chunkIdx.X * ChunkEntitySystem.ChunkSize, chunkIdx.Y * ChunkEntitySystem.ChunkSize);
        var chunkMax = chunkMin + new Vector2(ChunkEntitySystem.ChunkSize, ChunkEntitySystem.ChunkSize);

        void TryRegisterCandidate(EntityUid rUid)
        {
            if (netChunk.StaticRouters.Contains(rUid))
                return;

            if (!Exists(rUid) || TerminatingOrDeleted(rUid) ||
                !_routerQuery.TryComp(rUid, out var rComp) ||
                !_xformQuery.TryComp(rUid, out var rXform) ||
                !rXform.Anchored ||
                rXform.MapID != gridMapId)
            {
                return;
            }

            var range = GetRouterRange(rUid, rComp);
            var rLocal = Vector2.Transform(_transform.GetWorldPosition(rXform), invGridMatrix);
            var clamped = Vector2.Clamp(rLocal, chunkMin, chunkMax);
            if ((clamped - rLocal).LengthSquared() <= range * range)
            {
                netChunk.StaticRouters.Add(rUid);
                EnsureComp<RegisteredRouterChunksComponent>(rUid).Chunks.Add((gridUid, chunkIdx));
            }
        }

        if (reg!.StaticRoutersByGrid.TryGetValue(gridUid, out var gridRouters))
        {
            foreach (var rUid in gridRouters)
                TryRegisterCandidate(rUid);
        }

        if (reg.CrossGridRoutersByMap.TryGetValue(gridMapId, out var mapCrossRouters))
        {
            foreach (var rUid in mapCrossRouters)
                TryRegisterCandidate(rUid);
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

        if (cache.MobileEndpoints.Count > 0)
        {
            List<EntityUid>? staleMobile = null;
            foreach (var mobileUid in cache.MobileEndpoints)
            {
                if (!Exists(mobileUid) || TerminatingOrDeleted(mobileUid) ||
                    !_mobileEndpointQuery.TryComp(mobileUid, out var mobile) ||
                    mobile.LastRouter != routerUid)
                {
                    staleMobile ??= new List<EntityUid>();
                    staleMobile.Add(mobileUid);
                    continue;
                }

                AddDeviceToRouterCache(routerUid, mobileUid, cache);
            }

            if (staleMobile != null)
            {
                foreach (var staleUid in staleMobile)
                    cache.MobileEndpoints.Remove(staleUid);
            }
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
        var wasPendingRemoval = cache.PendingRemovalDevices.Remove(deviceUid);
        var newlyAdded = cache.CachedDevices.Add(deviceUid);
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

        if (newlyAdded || wasPendingRemoval)
            ReconcileServiceSubscribersOnDeviceAdded(routerUid, deviceUid);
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
            foreach (var rUid in registry!.UnindexedCrossGridRouters)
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
        List<EntityUid>? appliedRouters = null;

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
                appliedRouters ??= new List<EntityUid>();
                appliedRouters.Add(routerUid);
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
            foreach (var rUid in registry!.UnindexedCrossGridRouters)
                ApplyToRouter(rUid);
        }

        if (added && appliedRouters != null && TryGetServiceTypeForComponent(compType, out var serviceType))
        {
            foreach (var rUid in appliedRouters)
            {
                ReconcileServiceSubscribersForNewServer(rUid, uid, serviceType);
                if (serviceType == NetworkConnectionType.RecordSubscription)
                    ReconcileServiceSubscribersForNewServer(rUid, uid, NetworkConnectionType.GpsSubscription);
            }
        }
    }

    private void ReconcileServiceSubscribersOnDeviceAdded(EntityUid routerUid, EntityUid deviceUid)
    {
        if (HasComp<Content.Shared.Research.Components.ResearchServerComponent>(deviceUid))
            ReconcileServiceSubscribersForNewServer(routerUid, deviceUid, NetworkConnectionType.ResearchSubscription);

        if (HasComp<DataServerComponent>(deviceUid))
        {
            ReconcileServiceSubscribersForNewServer(routerUid, deviceUid, NetworkConnectionType.RecordSubscription);
            ReconcileServiceSubscribersForNewServer(routerUid, deviceUid, NetworkConnectionType.GpsSubscription);
        }

        var compUid = UnwrapComputerEntity(deviceUid);
        if (_serviceSubQuery.HasComp(compUid))
            ReconcileServiceSubscriptionsForComputer(compUid, "Computer connected to router.");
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
