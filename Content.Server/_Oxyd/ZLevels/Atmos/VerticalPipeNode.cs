using Content.Server.NodeContainer.EntitySystems;
using Content.Server.NodeContainer.Nodes;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.NodeContainer;
using Robust.Shared.Map.Components;

namespace Content.Server._Oxyd.ZLevels.Atmos;

/// <summary>
/// Atmospheric pipe node that connects both horizontally (like <see cref="PipeNode"/>) and vertically
/// to complementary <see cref="VerticalPipeNode"/>s on aligned tiles of adjacent Z-levels,
/// forming unified multi-deck <c>PipeNet</c>s simulated natively on the MasterDeck.
/// </summary>
[DataDefinition]
public sealed partial class VerticalPipeNode : PipeNode
{
    [DataField]
    public bool Up = true;

    [DataField]
    public bool Down = true;

    public override void OnAnchorStateChanged(IEntityManager entityManager, bool anchored)
    {
        base.OnAnchorStateChanged(entityManager, anchored);
        entityManager.System<VerticalPipeSystem>().RefloodVerticalPipeNeighbors(Owner);
    }

    public override IEnumerable<Node> GetReachableNodes(
        Entity<TransformComponent> xform,
        EntityQuery<NodeContainerComponent> nodeQuery,
        EntityQuery<TransformComponent> xformQuery,
        Entity<MapGridComponent>? grid,
        IEntityManager entMan)
    {
        foreach (var horizontal in base.GetReachableNodes(xform, nodeQuery, xformQuery, grid, entMan))
        {
            yield return horizontal;
        }

        if (!xform.Comp.Anchored || grid is not { } gridEnt)
            yield break;

        var mapSystem = entMan.System<SharedMapSystem>();
        var zLevels = entMan.System<SharedZLevelsSystem>();
        var tileIdx = mapSystem.TileIndicesFor(gridEnt, xform.Comp.Coordinates);

        if (Up)
        {
            foreach (var node in GetVerticalNeighbors(gridEnt.Owner, gridEnt.Comp, tileIdx, +1, nodeQuery, mapSystem, zLevels))
                yield return node;
        }

        if (Down)
        {
            foreach (var node in GetVerticalNeighbors(gridEnt.Owner, gridEnt.Comp, tileIdx, -1, nodeQuery, mapSystem, zLevels))
                yield return node;
        }
    }

    private IEnumerable<VerticalPipeNode> GetVerticalNeighbors(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i tileIdx,
        int deltaZ,
        EntityQuery<NodeContainerComponent> nodeQuery,
        SharedMapSystem mapSystem,
        SharedZLevelsSystem zLevels)
    {
        if (!zLevels.IsVerticalPassageOpen(gridUid, grid, tileIdx, deltaZ))
            yield break;

        if (!zLevels.TryResolveAlignedTile(gridUid, tileIdx, deltaZ, out var targetGridUid, out var targetGrid, out var targetTile))
            yield break;

        foreach (var entity in mapSystem.GetAnchoredEntities(targetGridUid, targetGrid, targetTile))
        {
            if (entity == Owner || !nodeQuery.TryGetComponent(entity, out var container))
                continue;

            foreach (var node in container.Nodes.Values)
            {
                if (node is not VerticalPipeNode other)
                    continue;

                if (other.NodeGroupID != NodeGroupID || other.CurrentPipeLayer != CurrentPipeLayer)
                    continue;

                var complementary = deltaZ > 0 ? other.Down : other.Up;
                if (complementary)
                    yield return other;
            }
        }
    }
}
