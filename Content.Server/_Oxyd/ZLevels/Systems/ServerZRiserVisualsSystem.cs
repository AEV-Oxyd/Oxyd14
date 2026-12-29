using Content.Server._Oxyd.ZLevels.Atmos;
using Content.Server._Oxyd.ZLevels.Power;
using Content.Server.NodeContainer.EntitySystems;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.NodeContainer;

namespace Content.Server._Oxyd.ZLevels.Systems;

/// <summary>
/// Updates <see cref="ZRiserVisuals.ConnectedDirections"/> on node-based vertical Z-level risers
/// (<see cref="VerticalCableNode"/> and <see cref="VerticalPipeNode"/>) whenever node groups rebuild
/// or anchor state changes.
/// </summary>
public sealed partial class ServerZRiserVisualsSystem : EntitySystem
{
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    private EntityQuery<AppearanceComponent> _appearanceQuery;
    private EntityQuery<NodeContainerComponent> _nodeQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _appearanceQuery = GetEntityQuery<AppearanceComponent>();
        _nodeQuery = GetEntityQuery<NodeContainerComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnNodeGroupsRebuilt(Entity<ZRiserVisualizerComponent> ent, ref NodeGroupsRebuilt args)
    {
        if (_nodeQuery.TryComp(ent.Owner, out var container))
            UpdateNodeRiserVisuals(ent.Owner, container);
    }

    [SubscribeLocalEvent]
    private void OnAnchorStateChanged(Entity<ZRiserVisualizerComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (args.Anchored || !_nodeQuery.TryComp(ent.Owner, out var container) || !HasVerticalNode(container))
            return;

        if (_appearanceQuery.TryComp(ent.Owner, out var appearance))
            _appearance.SetData(ent.Owner, ZRiserVisuals.ConnectedDirections, ZRiserConnectionFlags.None, appearance);
    }

    private void UpdateNodeRiserVisuals(EntityUid uid, NodeContainerComponent container)
    {
        if (!HasVerticalNode(container) || !_appearanceQuery.TryComp(uid, out var appearance))
            return;

        if (!_xformQuery.TryComp(uid, out var xform) || !xform.Anchored || xform.GridUid is not { } gridUid)
        {
            _appearance.SetData(uid, ZRiserVisuals.ConnectedDirections, ZRiserConnectionFlags.None, appearance);
            return;
        }

        var hasAbove = _zLevels.TryGetDeckGridOffset(gridUid, +1, out var aboveGridUid);
        var hasBelow = _zLevels.TryGetDeckGridOffset(gridUid, -1, out var belowGridUid);
        var flags = ZRiserConnectionFlags.None;

        foreach (var node in container.Nodes.Values)
        {
            var isCable = node is VerticalCableNode;
            var isPipe = node is VerticalPipeNode;
            if (!isCable && !isPipe)
                continue;

            foreach (var reachable in node.ReachableNodes)
            {
                if (isCable && reachable is not VerticalCableNode)
                    continue;
                if (isPipe && reachable is not VerticalPipeNode)
                    continue;

                if (!_xformQuery.TryComp(reachable.Owner, out var otherXform) || otherXform.GridUid is not { } otherGridUid)
                    continue;

                if (hasAbove && otherGridUid == aboveGridUid)
                    flags |= ZRiserConnectionFlags.Up;
                else if (hasBelow && otherGridUid == belowGridUid)
                    flags |= ZRiserConnectionFlags.Down;
            }
        }

        _appearance.SetData(uid, ZRiserVisuals.ConnectedDirections, flags, appearance);
    }

    private static bool HasVerticalNode(NodeContainerComponent container)
    {
        foreach (var node in container.Nodes.Values)
        {
            if (node is VerticalCableNode or VerticalPipeNode)
                return true;
        }

        return false;
    }
}
