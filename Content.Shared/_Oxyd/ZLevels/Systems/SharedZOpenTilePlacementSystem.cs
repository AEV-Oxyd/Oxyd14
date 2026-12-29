using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Conveyors;
using Content.Shared.Construction.Components;
using Content.Shared.Conveyor;
using Content.Shared.Disposal.Tube;
using Content.Shared.Popups;
using Robust.Shared.Map.Components;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Allows conveyor belts and multi-Z infrastructure risers (power, atmos, fiber network, disposals,
/// vertical conveyors) to be anchored on open tiles (<c>OpenSpace</c>, <c>StairwellOpen</c>, empty)
/// as long as the tile is cardinally adjacent to at least one solid floor tile, while rejecting
/// anchoring on unsupported open tiles floating in void.
/// </summary>
public sealed partial class SharedZOpenTilePlacementSystem : EntitySystem
{
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnConveyorAnchorAttempt(Entity<ConveyorComponent> ent, ref AnchorAttemptEvent args)
    {
        CheckOpenTileAnchor(ent.Owner, ref args);
    }

    [SubscribeLocalEvent]
    private void OnVerticalConveyorAnchorAttempt(Entity<VerticalConveyorComponent> ent, ref AnchorAttemptEvent args)
    {
        CheckOpenTileAnchor(ent.Owner, ref args);
    }

    [SubscribeLocalEvent]
    private void OnRiserVisualizerAnchorAttempt(Entity<ZRiserVisualizerComponent> ent, ref AnchorAttemptEvent args)
    {
        CheckOpenTileAnchor(ent.Owner, ref args);
    }

    [SubscribeLocalEvent]
    private void OnNetworkRiserAnchorAttempt(Entity<ZNetworkRiserComponent> ent, ref AnchorAttemptEvent args)
    {
        CheckOpenTileAnchor(ent.Owner, ref args);
    }

    [SubscribeLocalEvent]
    private void OnDisposalVerticalAnchorAttempt(Entity<DisposalVerticalTubeComponent> ent, ref AnchorAttemptEvent args)
    {
        CheckOpenTileAnchor(ent.Owner, ref args);
    }

    private void CheckOpenTileAnchor(EntityUid uid, ref AnchorAttemptEvent args)
    {
        if (args.Cancelled)
            return;

        if (!_xformQuery.TryComp(uid, out var xform) ||
            xform.GridUid is not { Valid: true } gridUid ||
            !_gridQuery.TryComp(gridUid, out var grid))
        {
            return;
        }

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        if (_zLevels.CanPlaceOnOpenOrSolidTile(gridUid, grid, tile))
            return;

        _popup.PopupEntity("Must be placed adjacent to a solid tile.", uid, args.User);
        args.Cancel();
    }
}
