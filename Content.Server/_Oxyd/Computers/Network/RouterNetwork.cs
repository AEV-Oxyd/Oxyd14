namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Direct reference to a single router's device set inside <see cref="RouterDeviceCacheComponent"/>,
/// allowing <see cref="RouterNetwork"/> to consolidate multiple routers' caches without copying sets.
/// </summary>
public readonly record struct RouterDeviceBucketRef(
    EntityUid RouterUid,
    RouterDeviceCacheComponent Cache,
    HashSet<EntityUid> Devices);

/// <summary>
/// Direct reference to a single router's tag-indexed device dictionary inside
/// <see cref="RouterDeviceCacheComponent"/>.
/// </summary>
public readonly record struct RouterTagBucketRef(
    EntityUid RouterUid,
    RouterDeviceCacheComponent Cache,
    Dictionary<string, HashSet<EntityUid>> DevicesByTag);

/// <summary>
/// Ordered router path traversed by a network connection from <see cref="StartRouter"/>
/// through zero or more intermediate middle-man <see cref="TransitRouters"/> to <see cref="EndRouter"/>.
/// </summary>
public sealed class RouterRoute
{
    public int NetworkId { get; }

    /// <summary>
    /// Ordered list of routers traversed from source router to target router (inclusive).
    /// </summary>
    public IReadOnlyList<EntityUid> Hops { get; }

    public EntityUid StartRouter => Hops[0];
    public EntityUid EndRouter => Hops[^1];
    public int HopCount => Hops.Count;
    public bool IsCrossRouter => Hops.Count > 1;
    public bool HasTransitRouters => Hops.Count > 2;

    public RouterRoute(int networkId, IReadOnlyList<EntityUid> hops)
    {
        if (hops.Count == 0)
            throw new ArgumentException("Router route must contain at least one hop.", nameof(hops));

        NetworkId = networkId;
        Hops = hops;
    }

    /// <summary>
    /// Intermediate middle-man routers strictly between <see cref="StartRouter"/> and <see cref="EndRouter"/>.
    /// </summary>
    public IEnumerable<EntityUid> TransitRouters
    {
        get
        {
            for (var i = 1; i < Hops.Count - 1; i++)
                yield return Hops[i];
        }
    }

    public bool PassesThrough(EntityUid routerUid)
    {
        for (var i = 0; i < Hops.Count; i++)
        {
            if (Hops[i] == routerUid)
                return true;
        }

        return false;
    }

    public bool IsTransitRouter(EntityUid routerUid)
    {
        for (var i = 1; i < Hops.Count - 1; i++)
        {
            if (Hops[i] == routerUid)
                return true;
        }

        return false;
    }
}

/// <summary>
/// Consolidated multi-router network formed by a connected component of operational
/// <see cref="Content.Shared._Oxyd.Computers.Network.NetworkRouterComponent"/> entities.
/// Consolidates member routers' <see cref="RouterDeviceCacheComponent"/> caches by storing
/// direct references to their device sets and provides shortest-path route queries across routers.
/// </summary>
public sealed class RouterNetwork
{
    public int NetworkId { get; }

    /// <summary>
    /// All operational routers belonging to this connected network.
    /// </summary>
    public HashSet<EntityUid> Routers { get; } = new();

    /// <summary>
    /// Undirected peer adjacency between directly connected routers in this network.
    /// </summary>
    public Dictionary<EntityUid, HashSet<EntityUid>> Adjacency { get; } = new();

    /// <summary>
    /// Direct references to each member router's <see cref="RouterDeviceCacheComponent"/>.
    /// </summary>
    public Dictionary<EntityUid, RouterDeviceCacheComponent> RouterCaches { get; } = new();

    /// <summary>
    /// Consolidated list of direct references to each member router's
    /// <see cref="RouterDeviceCacheComponent.CachedDevices"/> set.
    /// </summary>
    public List<RouterDeviceBucketRef> DeviceBuckets { get; } = new();

    /// <summary>
    /// Consolidated per-component-type lists of direct references to each member router's
    /// <see cref="RouterDeviceCacheComponent.CachedDevicesByCompType"/> sets.
    /// </summary>
    public Dictionary<Type, List<RouterDeviceBucketRef>> CompTypeBuckets { get; } = new();

    /// <summary>
    /// Consolidated list of direct references to each member router's
    /// <see cref="RouterDeviceCacheComponent.CachedDevicesByTag"/> dictionary.
    /// </summary>
    public List<RouterTagBucketRef> TagBuckets { get; } = new();

    public RouterNetwork(int networkId)
    {
        NetworkId = networkId;
    }

    public void AddRouter(EntityUid routerUid, RouterDeviceCacheComponent cache)
    {
        if (!Routers.Add(routerUid))
            return;

        Adjacency[routerUid] = new HashSet<EntityUid>();
        RouterCaches[routerUid] = cache;
        DeviceBuckets.Add(new RouterDeviceBucketRef(routerUid, cache, cache.CachedDevices));
        TagBuckets.Add(new RouterTagBucketRef(routerUid, cache, cache.CachedDevicesByTag));

        foreach (var (compType, bucket) in cache.CachedDevicesByCompType)
        {
            if (!CompTypeBuckets.TryGetValue(compType, out var list))
            {
                list = new List<RouterDeviceBucketRef>();
                CompTypeBuckets[compType] = list;
            }

            list.Add(new RouterDeviceBucketRef(routerUid, cache, bucket));
        }
    }

    public void AddLink(EntityUid routerA, EntityUid routerB)
    {
        if (routerA == routerB)
            return;

        if (!Adjacency.TryGetValue(routerA, out var adjA) || !Adjacency.TryGetValue(routerB, out var adjB))
            return;

        adjA.Add(routerB);
        adjB.Add(routerA);
    }

    public bool RemoveLink(EntityUid routerA, EntityUid routerB)
    {
        var removed = false;
        if (Adjacency.TryGetValue(routerA, out var adjA))
            removed |= adjA.Remove(routerB);
        if (Adjacency.TryGetValue(routerB, out var adjB))
            removed |= adjB.Remove(routerA);
        return removed;
    }

    public bool RemoveRouter(EntityUid routerUid)
    {
        if (!Routers.Remove(routerUid))
            return false;

        if (Adjacency.Remove(routerUid, out var neighbors))
        {
            foreach (var neighbor in neighbors)
            {
                if (Adjacency.TryGetValue(neighbor, out var neighborAdj))
                    neighborAdj.Remove(routerUid);
            }
        }

        RouterCaches.Remove(routerUid);

        for (var i = DeviceBuckets.Count - 1; i >= 0; i--)
        {
            if (DeviceBuckets[i].RouterUid == routerUid)
                DeviceBuckets.RemoveAt(i);
        }

        for (var i = TagBuckets.Count - 1; i >= 0; i--)
        {
            if (TagBuckets[i].RouterUid == routerUid)
                TagBuckets.RemoveAt(i);
        }

        foreach (var list in CompTypeBuckets.Values)
        {
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].RouterUid == routerUid)
                    list.RemoveAt(i);
            }
        }

        return true;
    }

    public void MergeFrom(RouterNetwork other)
    {
        if (ReferenceEquals(this, other))
            return;

        foreach (var routerUid in other.Routers)
        {
            if (other.RouterCaches.TryGetValue(routerUid, out var cache))
                AddRouter(routerUid, cache);
        }

        foreach (var (routerUid, neighbors) in other.Adjacency)
        {
            foreach (var neighbor in neighbors)
                AddLink(routerUid, neighbor);
        }
    }

    public RouterNetwork SplitOff(HashSet<EntityUid> subset, int newNetworkId)
    {
        var splitNet = new RouterNetwork(newNetworkId);

        foreach (var routerUid in subset)
        {
            if (RouterCaches.TryGetValue(routerUid, out var cache))
                splitNet.AddRouter(routerUid, cache);
        }

        foreach (var routerUid in subset)
        {
            if (!Adjacency.TryGetValue(routerUid, out var neighbors))
                continue;

            foreach (var neighbor in neighbors)
            {
                if (subset.Contains(neighbor))
                    splitNet.AddLink(routerUid, neighbor);
            }
        }

        foreach (var routerUid in subset)
            RemoveRouter(routerUid);

        return splitNet;
    }

    public List<HashSet<EntityUid>> FindConnectedComponents()
    {
        var components = new List<HashSet<EntityUid>>();
        if (Routers.Count == 0)
            return components;

        var visited = new HashSet<EntityUid>(Routers.Count);
        var bfs = new Queue<EntityUid>();

        foreach (var seed in Routers)
        {
            if (!visited.Add(seed))
                continue;

            var component = new HashSet<EntityUid>();
            bfs.Enqueue(seed);

            while (bfs.Count > 0)
            {
                var cur = bfs.Dequeue();
                component.Add(cur);

                if (!Adjacency.TryGetValue(cur, out var neighbors))
                    continue;

                foreach (var next in neighbors)
                {
                    if (visited.Add(next))
                        bfs.Enqueue(next);
                }
            }

            components.Add(component);
        }

        return components;
    }

    public bool AreDirectlyLinked(EntityUid routerA, EntityUid routerB)
    {
        return Adjacency.TryGetValue(routerA, out var neighbors) && neighbors.Contains(routerB);
    }

    /// <summary>
    /// Returns the consolidated list of router device bucket references for <paramref name="compType"/>,
    /// falling back to <see cref="DeviceBuckets"/> if <paramref name="compType"/> is not an indexed component type.
    /// </summary>
    public IReadOnlyList<RouterDeviceBucketRef> GetBucketsForCompType(Type compType)
    {
        return CompTypeBuckets.TryGetValue(compType, out var buckets)
            ? buckets
            : DeviceBuckets;
    }

    public bool ContainsDevice(EntityUid deviceUid)
    {
        for (var i = 0; i < DeviceBuckets.Count; i++)
        {
            var bucket = DeviceBuckets[i];
            if (!bucket.Cache.PendingRemovalDevices.Contains(deviceUid) &&
                bucket.Devices.Contains(deviceUid))
            {
                return true;
            }
        }

        return false;
    }

    public List<EntityUid> GetExposingRouters(EntityUid deviceUid)
    {
        var result = new List<EntityUid>();
        for (var i = 0; i < DeviceBuckets.Count; i++)
        {
            var bucket = DeviceBuckets[i];
            if (!bucket.Cache.PendingRemovalDevices.Contains(deviceUid) &&
                bucket.Devices.Contains(deviceUid))
            {
                result.Add(bucket.RouterUid);
            }
        }

        return result;
    }

    public IEnumerable<(EntityUid DeviceUid, EntityUid RouterUid)> EnumerateUniqueDevices()
    {
        return EnumerateUniqueFromBuckets(DeviceBuckets);
    }

    public IEnumerable<(EntityUid DeviceUid, EntityUid RouterUid)> EnumerateUniqueDevicesByCompType(Type compType)
    {
        return EnumerateUniqueFromBuckets(GetBucketsForCompType(compType));
    }

    public IEnumerable<(EntityUid DeviceUid, EntityUid RouterUid)> EnumerateUniqueDevicesByTag(string groupingTag)
    {
        var seen = new HashSet<EntityUid>();
        for (var i = 0; i < TagBuckets.Count; i++)
        {
            var bucket = TagBuckets[i];
            if (!bucket.DevicesByTag.TryGetValue(groupingTag, out var tagged))
                continue;

            foreach (var devUid in tagged)
            {
                if (bucket.Cache.PendingRemovalDevices.Contains(devUid))
                    continue;

                if (seen.Add(devUid))
                    yield return (devUid, bucket.RouterUid);
            }
        }
    }

    /// <summary>
    /// Computes the shortest router path (fewest hops) from <paramref name="sourceRouter"/>
    /// to <paramref name="targetRouter"/> within this network, optionally filtering allowed routers.
    /// </summary>
    public bool TryFindRoute(
        EntityUid sourceRouter,
        EntityUid targetRouter,
        out RouterRoute? route,
        Func<EntityUid, bool>? routerFilter = null)
    {
        route = null;
        if (!Routers.Contains(sourceRouter) || !Routers.Contains(targetRouter))
            return false;

        if (routerFilter != null && (!routerFilter(sourceRouter) || !routerFilter(targetRouter)))
            return false;

        if (sourceRouter == targetRouter)
        {
            route = new RouterRoute(NetworkId, new[] { sourceRouter });
            return true;
        }

        var parent = new Dictionary<EntityUid, EntityUid> { [sourceRouter] = EntityUid.Invalid };
        var queue = new Queue<EntityUid>();
        queue.Enqueue(sourceRouter);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!Adjacency.TryGetValue(current, out var neighbors))
                continue;

            foreach (var next in neighbors)
            {
                if (parent.ContainsKey(next))
                    continue;

                if (routerFilter != null && !routerFilter(next))
                    continue;

                parent[next] = current;
                if (next == targetRouter)
                {
                    route = new RouterRoute(NetworkId, ReconstructPath(parent, targetRouter));
                    return true;
                }

                queue.Enqueue(next);
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the shortest router path from <paramref name="sourceRouter"/> to any router in this
    /// network that exposes <paramref name="targetDevice"/> in its consolidated cache.
    /// </summary>
    public bool TryFindRouteToDevice(
        EntityUid sourceRouter,
        EntityUid targetDevice,
        out RouterRoute? route,
        Func<EntityUid, bool>? routerFilter = null,
        Func<EntityUid, EntityUid, bool>? canExposeDevice = null)
    {
        route = null;
        if (!Routers.Contains(sourceRouter))
            return false;

        if (routerFilter != null && !routerFilter(sourceRouter))
            return false;

        HashSet<EntityUid>? targetRouters = null;
        for (var i = 0; i < DeviceBuckets.Count; i++)
        {
            var bucket = DeviceBuckets[i];
            if (bucket.Cache.PendingRemovalDevices.Contains(targetDevice) ||
                !bucket.Devices.Contains(targetDevice))
            {
                continue;
            }

            if (routerFilter != null && !routerFilter(bucket.RouterUid))
                continue;

            if (canExposeDevice != null && !canExposeDevice(bucket.RouterUid, targetDevice))
                continue;

            if (bucket.RouterUid == sourceRouter)
            {
                route = new RouterRoute(NetworkId, new[] { sourceRouter });
                return true;
            }

            targetRouters ??= new HashSet<EntityUid>();
            targetRouters.Add(bucket.RouterUid);
        }

        if (targetRouters == null || targetRouters.Count == 0)
            return false;

        var parent = new Dictionary<EntityUid, EntityUid> { [sourceRouter] = EntityUid.Invalid };
        var queue = new Queue<EntityUid>();
        queue.Enqueue(sourceRouter);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!Adjacency.TryGetValue(current, out var neighbors))
                continue;

            foreach (var next in neighbors)
            {
                if (parent.ContainsKey(next))
                    continue;

                if (routerFilter != null && !routerFilter(next))
                    continue;

                parent[next] = current;
                if (targetRouters.Contains(next))
                {
                    route = new RouterRoute(NetworkId, ReconstructPath(parent, next));
                    return true;
                }

                queue.Enqueue(next);
            }
        }

        return false;
    }

    /// <summary>
    /// Validates that every hop in <paramref name="hops"/> belongs to this network,
    /// passes <paramref name="routerFilter"/>, and that every consecutive hop pair is directly linked.
    /// </summary>
    public bool IsRouteValid(IReadOnlyList<EntityUid> hops, Func<EntityUid, bool>? routerFilter = null)
    {
        if (hops.Count == 0)
            return false;

        for (var i = 0; i < hops.Count; i++)
        {
            var hop = hops[i];
            if (!Routers.Contains(hop))
                return false;

            if (routerFilter != null && !routerFilter(hop))
                return false;

            if (i > 0 && !AreDirectlyLinked(hops[i - 1], hop))
                return false;
        }

        return true;
    }

    private static IEnumerable<(EntityUid DeviceUid, EntityUid RouterUid)> EnumerateUniqueFromBuckets(
        IReadOnlyList<RouterDeviceBucketRef> buckets)
    {
        var seen = new HashSet<EntityUid>();
        for (var i = 0; i < buckets.Count; i++)
        {
            var bucket = buckets[i];
            foreach (var devUid in bucket.Devices)
            {
                if (bucket.Cache.PendingRemovalDevices.Contains(devUid))
                    continue;

                if (seen.Add(devUid))
                    yield return (devUid, bucket.RouterUid);
            }
        }
    }

    private static List<EntityUid> ReconstructPath(Dictionary<EntityUid, EntityUid> parent, EntityUid endRouter)
    {
        var path = new List<EntityUid>();
        var cursor = endRouter;
        while (cursor.Valid)
        {
            path.Add(cursor);
            if (!parent.TryGetValue(cursor, out cursor))
                break;
        }

        path.Reverse();
        return path;
    }
}
