using System.Numerics;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Administration.Managers;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared.Administration;
using Content.Shared.Popups;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._Oxyd.ZLevels.Systems;

/// <summary>
/// Server coordinator for Mapping Mode Z-level navigation (moving up/down between Z-levels)
/// and expanding grids upward/downward with aligned sibling decks.
/// </summary>
public sealed partial class ServerMappingZLevelsSystem : EntitySystem
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private ZVisibilityPvsSystem _zPvs = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private IAdminManager _admin = default!;
    [Dependency] private ITileDefinitionManager _tileDefs = default!;

    private EntityQuery<MapComponent> _mapQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _mapQuery = GetEntityQuery<MapComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeNetworkEvent]
    private void OnMoveZLevelRequest(MappingMoveZLevelRequestEvent ev, EntitySessionEventArgs args)
    {
        if (!_admin.HasAdminFlag(args.SenderSession, AdminFlags.Mapping))
            return;

        if (args.SenderSession.AttachedEntity is not { Valid: true } entity)
            return;

        var deltaZ = Math.Clamp(ev.DeltaZ, -1, 1);
        if (deltaZ == 0)
            return;

        TryMoveMapperZLevel(entity, deltaZ, out _);
    }

    [SubscribeNetworkEvent]
    private void OnExpandGridRequest(MappingExpandGridZLevelRequestEvent ev, EntitySessionEventArgs args)
    {
        if (!_admin.HasAdminFlag(args.SenderSession, AdminFlags.Mapping))
            return;

        if (args.SenderSession.AttachedEntity is not { Valid: true } entity)
            return;

        var deltaZ = Math.Clamp(ev.DeltaZ, -1, 1);
        if (deltaZ == 0)
            return;

        EntityUid? explicitGrid = null;
        if (ev.TargetGrid != null && TryGetEntity(ev.TargetGrid.Value, out var parsed))
            explicitGrid = parsed;

        TryExpandGridForMapper(entity, deltaZ, explicitGrid, out _, out _);
    }

    /// <summary>
    /// Moves a mapper observer vertically to <c>currentDepth + deltaZ</c>, preserving exact aligned grid-local
    /// or world coordinates.
    /// </summary>
    public bool TryMoveMapperZLevel(EntityUid mapper, int deltaZ, out string message)
    {
        if (!_xformQuery.TryComp(mapper, out var xform) || xform.MapUid is not { } currentMapUid)
        {
            message = "No valid current map.";
            return false;
        }

        if (!_zLevels.TryGetMapOffset(currentMapUid, deltaZ, out var targetMapUid) ||
            !_mapQuery.TryComp(targetMapUid, out var targetMap))
        {
            message = deltaZ > 0
                ? "No Z-level above. Use Expand Up (+Deck) to create one."
                : "No Z-level below. Use Expand Down (-Deck) to create one.";
            _popup.PopupEntity(message, mapper, mapper);
            return false;
        }

        if (xform.GridUid is { } srcGridUid &&
            xform.ParentUid == srcGridUid &&
            _zLevels.TryGetDeckGridOffset(srcGridUid, deltaZ, out var dstGridUid))
        {
            _transform.SetCoordinates(mapper, xform, new EntityCoordinates(dstGridUid, xform.LocalPosition), xform.LocalRotation);
        }
        else
        {
            var worldPos = _transform.GetWorldPosition(xform);
            _transform.SetMapCoordinates(mapper, new MapCoordinates(worldPos, targetMap.MapId));
        }

        if (TryComp<ActorComponent>(mapper, out var actor))
            _zPvs.ForceEvaluateSession(actor.PlayerSession);

        message = $"Moved to {_zLevels.GetDeckLabel(targetMapUid)} (Map {targetMap.MapId}).";
        _popup.PopupEntity(message, mapper, mapper);
        return true;
    }

    /// <summary>
    /// Expands the grid beneath <paramref name="mapper"/> (or <paramref name="explicitGrid"/>) upward or downward
    /// by 1 Z-level, ensuring an aligned sibling deck exists, stamping a reference tile if the new deck is empty,
    /// and moving the mapper onto the expanded Z-level.
    /// </summary>
    public bool TryExpandGridForMapper(
        EntityUid mapper,
        int deltaZ,
        EntityUid? explicitGrid,
        out EntityUid targetGridUid,
        out string message)
    {
        targetGridUid = EntityUid.Invalid;

        if (!_xformQuery.TryComp(mapper, out var xform) || xform.MapUid is not { } currentMapUid)
        {
            message = "No valid current map.";
            return false;
        }

        var worldPos = _transform.GetWorldPosition(xform);
        var anchorGridUid = ResolveTargetGridForMapper(mapper, xform, explicitGrid, worldPos);
        if (!anchorGridUid.IsValid())
        {
            // No grid on current map yet: create a starter grid on the current map first.
            var curMapComp = Comp<MapComponent>(currentMapUid);
            var created = _map.CreateGridEntity(curMapComp.MapId);
            _transform.SetWorldPositionRotation(created.Owner, Vector2.Zero, Angle.Zero);
            var starterTile = _map.WorldToTile(created.Owner, created.Comp, worldPos);
            _map.SetTile(created.Owner, created.Comp, starterTile, new Tile(_tileDefs["Plating"].TileId));
            anchorGridUid = created.Owner;
        }

        var currentDepth = _zLevels.GetDepth(currentMapUid);
        var targetDepth = currentDepth + deltaZ;
        var directionLabel = deltaZ > 0 ? "above" : "below";
        var navHint = deltaZ > 0 ? "Z+" : "Z-";

        // Safety check: refuse to create a new deck if this grid already has a sibling deck at targetDepth.
        if (_zLevels.TryGetDeckGridOffset(anchorGridUid, deltaZ, out _))
        {
            var existingLabel = _zLevels.TryGetMapOffset(currentMapUid, deltaZ, out var existingMapUid)
                ? _zLevels.GetDeckLabel(existingMapUid)
                : $"Deck {targetDepth}";
            message = $"A Z-level deck already exists {directionLabel} ({existingLabel}). Use {navHint} to move to it.";
            _popup.PopupEntity(message, mapper, mapper);
            return false;
        }

        // Safety check: refuse to expand if a sibling Z-map already exists at targetDepth and has a grid at this position.
        if (_zLevels.TryGetMapOffset(currentMapUid, deltaZ, out var targetExistingMapUid) &&
            _mapQuery.TryComp(targetExistingMapUid, out var targetExistingMap) &&
            _map.TryFindGridAt(targetExistingMap.MapId, worldPos, out _, out _))
        {
            var existingLabel = _zLevels.GetDeckLabel(targetExistingMapUid);
            message = $"Cannot expand {directionLabel}: an existing grid already occupies {existingLabel} at this position. Use {navHint} to inspect it.";
            _popup.PopupEntity(message, mapper, mapper);
            return false;
        }

        if (!_zLevels.TryExpandGridZLevel(
                anchorGridUid,
                targetDepth,
                out targetGridUid,
                out var failReason,
                enforcePlayerLimits: false,
                preserveLegacyImplicitCeiling: false,
                failIfDeckExists: true))
        {
            message = failReason ?? "Failed to expand grid Z-level.";
            _popup.PopupEntity(message, mapper, mapper);
            return false;
        }

        var targetXform = Transform(targetGridUid);
        var targetMapUid = targetXform.MapUid;
        var targetMapId = targetXform.MapID;

        // Stamp a single Plating reference tile under the mapper if the newly created deck grid has zero tiles
        // and no other grid/tile occupies that position, so placement tools (AlignTileAny) snap cleanly.
        if (_gridQuery.TryComp(targetGridUid, out var targetGrid))
        {
            var hasAnyTile = false;
            var tileEnum = _map.GetAllTiles(targetGridUid, targetGrid, ignoreEmpty: true);
            if (tileEnum.MoveNext(out _))
                hasAnyTile = true;

            if (!hasAnyTile &&
                (!_map.TryFindGridAt(targetMapId, worldPos, out var occupyingGrid, out _) || occupyingGrid == targetGridUid))
            {
                var tileIdx = _map.WorldToTile(targetGridUid, targetGrid, worldPos);
                if (!_map.TryGetTile(targetGrid, tileIdx, out var existingTile) || existingTile.IsEmpty)
                    _map.SetTile(targetGridUid, targetGrid, tileIdx, new Tile(_tileDefs["Plating"].TileId));
            }
        }

        // Move mapper onto the newly expanded deck at the exact same world position.
        _transform.SetMapCoordinates(mapper, new MapCoordinates(worldPos, targetMapId));

        if (TryComp<ActorComponent>(mapper, out var actor))
            _zPvs.ForceEvaluateSession(actor.PlayerSession);

        var label = targetMapUid != null ? _zLevels.GetDeckLabel(targetMapUid.Value) : $"Deck {targetDepth}";
        message = $"Expanded grid to {label} (Map {targetMapId}, Grid {GetNetEntity(targetGridUid)}).";
        _popup.PopupEntity(message, mapper, mapper);
        return true;
    }

    private EntityUid ResolveTargetGridForMapper(
        EntityUid mapper,
        TransformComponent xform,
        EntityUid? explicitGrid,
        Vector2 worldPos)
    {
        if (explicitGrid is { Valid: true } g && _gridQuery.HasComp(g))
            return g;

        if (xform.GridUid is { Valid: true } directGrid && _gridQuery.HasComp(directGrid))
            return directGrid;

        if (_map.TryFindGridAt(xform.MapID, worldPos, out var foundGrid, out _))
            return foundGrid;

        // Fall back to nearest grid on the mapper's current map.
        var bestGrid = EntityUid.Invalid;
        var bestDistSq = float.PositiveInfinity;
        var query = EntityQueryEnumerator<MapGridComponent, TransformComponent>();
        while (query.MoveNext(out var gridUid, out _, out var gridXform))
        {
            if (gridXform.MapID != xform.MapID || _mapQuery.HasComp(gridUid))
                continue;

            var distSq = Vector2.DistanceSquared(_transform.GetWorldPosition(gridXform), worldPos);
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestGrid = gridUid;
            }
        }

        return bestGrid;
    }
}
