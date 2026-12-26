using Content.Server.NPC.Pathfinding;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Robust.Shared.Map;

namespace Content.Server._Oxyd.ZLevels.Stairs;

/// <summary>
/// Server staircase coordinator registering bidirectional NPC <see cref="PathPortal"/> links
/// whenever complementary lower/upper <see cref="ZStairComponent"/> pairs link across Z-levels.
/// </summary>
public sealed partial class ServerZStairSystem : EntitySystem
{
    [Dependency] private PathfindingSystem _pathfinding = default!;
    [Dependency] private SharedZStairSystem _stairs = default!;

    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _stairQuery = GetEntityQuery<ZStairComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnStairLinkChanged(ref ZStairLinkChangedEvent args)
    {
        if (!_stairQuery.TryComp(args.LowerStair, out var lowerComp))
            return;

        // Clean up any previous portal handle
        if (lowerComp.PathPortalHandle >= 0)
        {
            _pathfinding.RemovePortal(lowerComp.PathPortalHandle);
            lowerComp.PathPortalHandle = -1;
        }

        if (!args.Linked || args.UpperStair is not { } upperUid || TerminatingOrDeleted(upperUid))
            return;

        if (!_xformQuery.TryComp(args.LowerStair, out var lowerXform) ||
            !_xformQuery.TryComp(upperUid, out var upperXform))
        {
            return;
        }

        // Link lower stair tile to upper landing tile right ahead of the stairwell cutout
        var ascentDir = _stairs.GetStairAscentWorldDir(args.LowerStair);
        var upperLandingCoords = upperXform.Coordinates.Offset(ascentDir * 0.9f);

        if (_pathfinding.TryCreatePortal(lowerXform.Coordinates, upperLandingCoords, out var handle))
        {
            lowerComp.PathPortalHandle = handle;
        }
    }
}
