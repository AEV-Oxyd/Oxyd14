using Content.Server.NPC.Pathfinding;
using Content.Shared._Oxyd.ZLevels.Ladders;

namespace Content.Server._Oxyd.ZLevels.Ladders;

/// <summary>
/// Server ladder coordinator registering bidirectional NPC <see cref="PathPortal"/> links
/// whenever aligned <see cref="ZLadderComponent"/> pairs connect across adjacent Z-levels.
/// </summary>
public sealed partial class ServerZLadderSystem : EntitySystem
{
    [Dependency] private PathfindingSystem _pathfinding = default!;

    private EntityQuery<ZLadderComponent> _ladderQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _ladderQuery = GetEntityQuery<ZLadderComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnLadderLinkChanged(ref ZLadderLinkChangedEvent args)
    {
        if (!_ladderQuery.TryComp(args.LowerLadder, out var lowerComp))
            return;

        if (lowerComp.PathPortalUpHandle >= 0)
        {
            _pathfinding.RemovePortal(lowerComp.PathPortalUpHandle);
            lowerComp.PathPortalUpHandle = -1;
        }

        if (!args.Linked || args.UpperLadder is not { } upperUid || TerminatingOrDeleted(upperUid))
            return;

        if (!_xformQuery.TryComp(args.LowerLadder, out var lowerXform) ||
            !_xformQuery.TryComp(upperUid, out var upperXform))
        {
            return;
        }

        if (_pathfinding.TryCreatePortal(lowerXform.Coordinates, upperXform.Coordinates, out var handle))
        {
            lowerComp.PathPortalUpHandle = handle;
        }
    }
}
