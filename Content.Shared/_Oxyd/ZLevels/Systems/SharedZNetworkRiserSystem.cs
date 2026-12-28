using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Tracks intact anchored vertical fiber risers (<see cref="ZNetworkRiserComponent"/>) and caches
/// deck-to-deck undirected fiber adjacency for both Oxyd <c>NetworkRouterSystem</c> and <c>WiredNetworkSystem</c>.
/// </summary>
public sealed partial class SharedZNetworkRiserSystem : EntitySystem
{
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    private EntityQuery<ZNetworkRiserComponent> _riserQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    // Cache of direct deck-to-deck fiber links (gridA <-> gridB) rebuilt lazily when dirty.
    private readonly Dictionary<EntityUid, HashSet<EntityUid>> _directDeckLinks = new();
    private bool _cacheDirty = true;

    public override void Initialize()
    {
        base.Initialize();

        _riserQuery = GetEntityQuery<ZNetworkRiserComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnRiserStartup(Entity<ZNetworkRiserComponent> ent, ref ComponentStartup args)
    {
        InvalidateRiserTopology(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRiserShutdown(Entity<ZNetworkRiserComponent> ent, ref ComponentShutdown args)
    {
        InvalidateRiserTopology(ent.Owner, excludedUid: ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRiserAnchorChanged(Entity<ZNetworkRiserComponent> ent, ref AnchorStateChangedEvent args)
    {
        InvalidateRiserTopology(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRiserParentChanged(Entity<ZNetworkRiserComponent> ent, ref EntParentChangedMessage args)
    {
        InvalidateRiserTopology(ent.Owner, args.OldParent);
    }

    [SubscribeLocalEvent]
    private void OnTileChanged(ref TileChangedEvent args)
    {
        if (args.Changes.Length == 0 || Count<ZNetworkRiserComponent>() == 0)
            return;

        var gridUid = args.Entity.Owner;
        var grid = args.Entity.Comp;
        var affected = false;

        for (var i = 0; i < args.Changes.Length; i++)
        {
            var tile = args.Changes[i].GridIndices;
            if (HasRiserOnTile(gridUid, grid, tile) ||
                (_zLevels.TryResolveAlignedTile(gridUid, tile, -1, out var belowGridUid, out var belowGrid, out var belowTile) &&
                 HasRiserOnTile(belowGridUid, belowGrid, belowTile)))
            {
                affected = true;
                break;
            }
        }

        if (!affected)
            return;

        _cacheDirty = true;
        UpdateAllRiserVisuals();
        EntityUid? assemblyUid = _zLevels.TryGetMultiZAssembly(gridUid, out var assembly) ? assembly.Owner : null;
        var ev = new ZNetworkRiserTopologyChangedEvent(gridUid, assemblyUid);
        RaiseLocalEvent(ref ev);
    }

    private bool HasRiserOnTile(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var candidate))
        {
            if (_riserQuery.HasComp(candidate.Value))
                return true;
        }

        return false;
    }

    [SubscribeLocalEvent]
    private void OnMultiZDeckChanged(ref MultiZGridDeckChangedEvent args)
    {
        _cacheDirty = true;
        UpdateAllRiserVisuals();
        var ev = new ZNetworkRiserTopologyChangedEvent(args.DeckGridUid, args.AssemblyUid);
        RaiseLocalEvent(ref ev);
    }

    /// <summary>
    /// Cuts or repairs a fiber riser, immediately invalidating cross-deck network topology.
    /// </summary>
    public void SetRiserIntact(EntityUid uid, bool intact, ZNetworkRiserComponent? comp = null)
    {
        if (!Resolve(uid, ref comp, false) || comp.Intact == intact)
            return;

        comp.Intact = intact;
        Dirty(uid, comp);
        InvalidateRiserTopology(uid);
    }

    /// <summary>
    /// Returns true if <paramref name="gridA"/> and <paramref name="gridB"/> are identical or connected
    /// by an unbroken chain of intact anchored complementary <see cref="ZNetworkRiserComponent"/> pairs.
    /// </summary>
    public bool AreDecksFiberConnected(EntityUid gridA, EntityUid gridB)
    {
        if (gridA == gridB)
            return true;

        EnsureCacheBuilt();
        if (!_directDeckLinks.ContainsKey(gridA) || !_directDeckLinks.ContainsKey(gridB))
            return false;

        var visited = new HashSet<EntityUid> { gridA };
        var queue = new Queue<EntityUid>();
        queue.Enqueue(gridA);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!_directDeckLinks.TryGetValue(cur, out var neighbors))
                continue;

            foreach (var next in neighbors)
            {
                if (next == gridB)
                    return true;

                if (visited.Add(next))
                    queue.Enqueue(next);
            }
        }

        return false;
    }

    /// <summary>
    /// Populates <paramref name="directlyLinked"/> with every deck grid directly connected to
    /// <paramref name="gridUid"/> by at least one intact anchored complementary vertical fiber riser pair.
    /// </summary>
    public void GetDirectlyLinkedFiberDecks(EntityUid gridUid, HashSet<EntityUid> directlyLinked)
    {
        EnsureCacheBuilt();
        if (_directDeckLinks.TryGetValue(gridUid, out var neighbors))
        {
            foreach (var n in neighbors)
                directlyLinked.Add(n);
        }
    }

    /// <summary>
    /// Populates <paramref name="reachable"/> with all other decks reachable from <paramref name="gridUid"/>
    /// over intact fiber risers (stopping traversal past intermediate decks if <paramref name="stopPredicate"/> returns true).
    /// </summary>
    public void GetFiberReachableDecks(
        EntityUid originGrid,
        HashSet<EntityUid> reachable,
        Func<EntityUid, bool>? stopAtDeckWithRouters = null)
    {
        EnsureCacheBuilt();
        if (!_directDeckLinks.ContainsKey(originGrid))
            return;

        var visited = new HashSet<EntityUid> { originGrid };
        var queue = new Queue<EntityUid>();
        queue.Enqueue(originGrid);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!_directDeckLinks.TryGetValue(cur, out var neighbors))
                continue;

            foreach (var next in neighbors)
            {
                if (!visited.Add(next))
                    continue;

                reachable.Add(next);
                if (stopAtDeckWithRouters == null || !stopAtDeckWithRouters(next))
                    queue.Enqueue(next);
            }
        }
    }

    private void InvalidateRiserTopology(EntityUid riserUid, EntityUid? fallbackGridUid = null, EntityUid? excludedUid = null)
    {
        _cacheDirty = true;
        UpdateAllRiserVisuals(excludedUid);

        EntityUid gridUid = EntityUid.Invalid;
        if (_xformQuery.TryComp(riserUid, out var xform) && xform.GridUid is { Valid: true } g)
            gridUid = g;
        else if (fallbackGridUid is { Valid: true } oldP && _gridQuery.HasComp(oldP))
            gridUid = oldP;

        EntityUid? assemblyUid = null;
        if (gridUid.Valid && _zLevels.TryGetMultiZAssembly(gridUid, out var assembly))
            assemblyUid = assembly.Owner;

        var ev = new ZNetworkRiserTopologyChangedEvent(gridUid, assemblyUid);
        RaiseLocalEvent(ref ev);
    }

    private void UpdateAllRiserVisuals(EntityUid? excludedUid = null)
    {
        if (_net.IsClient)
            return;

        var query = EntityQueryEnumerator<ZNetworkRiserComponent, TransformComponent, AppearanceComponent>();
        while (query.MoveNext(out var uid, out var riser, out var xform, out var appearance))
        {
            if (uid == excludedUid || TerminatingOrDeleted(uid))
                continue;

            var flags = ComputeRiserConnections(uid, riser, xform, excludedUid);
            _appearance.SetData(uid, ZRiserVisuals.ConnectedDirections, flags, appearance);
        }
    }

    private ZRiserConnectionFlags ComputeRiserConnections(
        EntityUid uid,
        ZNetworkRiserComponent riser,
        TransformComponent xform,
        EntityUid? excludedUid)
    {
        if (!riser.Intact || !xform.Anchored)
            return ZRiserConnectionFlags.None;

        if (xform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
            return ZRiserConnectionFlags.None;

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        var flags = ZRiserConnectionFlags.None;

        if (riser.Up && HasComplementaryRiser(uid, gridUid, grid, tile, +1, excludedUid))
            flags |= ZRiserConnectionFlags.Up;

        if (riser.Down && HasComplementaryRiser(uid, gridUid, grid, tile, -1, excludedUid))
            flags |= ZRiserConnectionFlags.Down;

        return flags;
    }

    private bool HasComplementaryRiser(
        EntityUid sourceUid,
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i tile,
        int deltaZ,
        EntityUid? excludedUid)
    {
        if (!_zLevels.IsVerticalPassageOpen(gridUid, grid, tile, deltaZ))
            return false;

        if (!_zLevels.TryResolveAlignedTile(gridUid, tile, deltaZ, out var targetGridUid, out var targetGrid, out var targetTile))
            return false;

        foreach (var candidate in _map.GetAnchoredEntities(targetGridUid, targetGrid, targetTile))
        {
            if (candidate == sourceUid || candidate == excludedUid || TerminatingOrDeleted(candidate))
                continue;

            if (!_riserQuery.TryComp(candidate, out var other) || !other.Intact)
                continue;

            var complementary = deltaZ > 0 ? other.Down : other.Up;
            if (complementary)
                return true;
        }

        return false;
    }

    private void EnsureCacheBuilt()
    {
        if (!_cacheDirty)
            return;

        _cacheDirty = false;
        _directDeckLinks.Clear();

        var query = EntityQueryEnumerator<ZNetworkRiserComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var riser, out var xform))
        {
            if (TerminatingOrDeleted(uid) || !riser.Intact || !xform.Anchored)
                continue;

            if (xform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
                continue;

            var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);

            if (riser.Up)
                TryRegisterPair(uid, gridUid, grid, tile, +1);
            if (riser.Down)
                TryRegisterPair(uid, gridUid, grid, tile, -1);
        }
    }

    private void TryRegisterPair(EntityUid sourceUid, EntityUid gridUid, MapGridComponent grid, Vector2i tile, int deltaZ)
    {
        if (!_zLevels.IsVerticalPassageOpen(gridUid, grid, tile, deltaZ))
            return;

        if (!_zLevels.TryResolveAlignedTile(gridUid, tile, deltaZ, out var targetGridUid, out var targetGrid, out var targetTile))
            return;

        foreach (var candidate in _map.GetAnchoredEntities(targetGridUid, targetGrid, targetTile))
        {
            if (candidate == sourceUid || TerminatingOrDeleted(candidate))
                continue;

            if (!_riserQuery.TryComp(candidate, out var other) || !other.Intact)
                continue;

            var complementary = deltaZ > 0 ? other.Down : other.Up;
            if (!complementary)
                continue;

            AddUndirectedEdge(gridUid, targetGridUid);
            return;
        }
    }

    private void AddUndirectedEdge(EntityUid a, EntityUid b)
    {
        if (a == b)
            return;

        if (!_directDeckLinks.TryGetValue(a, out var setA))
        {
            setA = new HashSet<EntityUid>();
            _directDeckLinks[a] = setA;
        }
        setA.Add(b);

        if (!_directDeckLinks.TryGetValue(b, out var setB))
        {
            setB = new HashSet<EntityUid>();
            _directDeckLinks[b] = setB;
        }
        setB.Add(a);
    }
}
