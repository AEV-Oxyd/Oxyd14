using Content.Server.NodeContainer.EntitySystems;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.NodeContainer;
using Robust.Shared.Map.Components;

namespace Content.Server._Oxyd.ZLevels.Atmos;

/// <summary>
/// Refloods paired vertical pipe nodes on adjacent Z-levels whenever a <see cref="VerticalPipeNode"/>
/// changes anchor state, is destroyed, or when MultiZGrid deck alignment changes.
/// </summary>
public sealed partial class VerticalPipeSystem : EntitySystem
{
    [Dependency] private NodeGroupSystem _nodeGroup = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    private EntityQuery<NodeContainerComponent> _nodeQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _nodeQuery = GetEntityQuery<NodeContainerComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnTileChanged(ref TileChangedEvent args)
    {
        if (args.Changes.Length == 0)
            return;

        var gridUid = args.Entity.Owner;
        var grid = args.Entity.Comp;
        for (var i = 0; i < args.Changes.Length; i++)
        {
            var tile = args.Changes[i].GridIndices;
            RefloodTile(gridUid, grid, tile);
            RefloodDirection(gridUid, tile, -1);
        }
    }

    [SubscribeLocalEvent]
    private void OnMultiZDeckChanged(ref MultiZGridDeckChangedEvent args)
    {
        if (!_gridQuery.TryComp(args.DeckGridUid, out var grid))
            return;

        var query = EntityQueryEnumerator<NodeContainerComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var container, out var xform))
        {
            if (xform.GridUid != args.DeckGridUid || !xform.Anchored)
                continue;

            foreach (var node in container.Nodes.Values)
            {
                if (node is VerticalPipeNode)
                {
                    _nodeGroup.QueueReflood(node);
                    RefloodVerticalPipeNeighbors(uid);
                    break;
                }
            }
        }
    }

    public void RefloodVerticalPipeNeighbors(EntityUid uid)
    {
        if (!_xformQuery.TryComp(uid, out var xform) ||
            xform.GridUid is not { } gridUid ||
            !_gridQuery.TryComp(gridUid, out var grid))
        {
            return;
        }

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        RefloodDirection(gridUid, tile, +1);
        RefloodDirection(gridUid, tile, -1);
    }

    private void RefloodDirection(EntityUid gridUid, Vector2i tile, int deltaZ)
    {
        if (!_zLevels.TryResolveAlignedTile(gridUid, tile, deltaZ, out var targetGridUid, out var targetGrid, out var targetTile))
            return;

        RefloodTile(targetGridUid, targetGrid, targetTile);
    }

    private void RefloodTile(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        foreach (var neighbor in _map.GetAnchoredEntities(gridUid, grid, tile))
        {
            if (!_nodeQuery.TryComp(neighbor, out var container))
                continue;

            foreach (var node in container.Nodes.Values)
            {
                if (node is VerticalPipeNode)
                    _nodeGroup.QueueReflood(node);
            }
        }
    }
}
