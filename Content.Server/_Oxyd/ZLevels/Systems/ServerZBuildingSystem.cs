using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Movement;
using Content.Shared.Charges.Systems;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Maps;
using Content.Shared.Popups;
using Content.Shared.RCD.Components;
using Content.Shared.Stacks;
using Content.Shared.Tiles;
using Content.Shared.Verbs;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._Oxyd.ZLevels.Systems;

/// <summary>
/// Server-authoritative player Multi-Z grid expansion system.
/// Enables players using metal rods (Lattice) or an RCD to build new aligned above/below Z-levels
/// onto any grid, strictly enforcing the 6-level maximum per grid (at most 1 above + 5 below base depth).
/// </summary>
public sealed partial class ServerZBuildingSystem : EntitySystem
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private TurfSystem _turf = default!;
    [Dependency] private SharedStackSystem _stack = default!;
    [Dependency] private SharedChargesSystem _charges = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private ITileDefinitionManager _tileDefs = default!;

    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<MapComponent> _mapQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<StackComponent> _stackQuery;

    private static readonly ProtoId<ContentTileDefinition> LatticeTileId = "Lattice";

    public override void Initialize()
    {
        base.Initialize();

        _gridQuery = GetEntityQuery<MapGridComponent>();
        _mapQuery = GetEntityQuery<MapComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _stackQuery = GetEntityQuery<StackComponent>();
    }

    [SubscribeLocalEvent]
    private void OnFloorTileOffGridZExpand(ref FloorTileOffGridZExpandEvent args)
    {
        if (args.Cancelled || args.ResolvedGrid != null)
            return;

        var mapId = args.LocationMap.MapId;
        if (mapId == MapId.Nullspace || !_zLevels.TryGetZMap(mapId, out var currentZMap))
            return;

        // Check directly below (z - 1) first, then directly above (z + 1), for an anchor grid to expand.
        if (!TryFindAdjacentDepthGridAtWorldPos(currentZMap.Owner, args.LocationMap.Position, out var anchorGridUid))
            return;

        if (!_zLevels.TryExpandGridZLevel(
                anchorGridUid,
                currentZMap.Comp.Depth,
                out var expandedGridUid,
                out var reason,
                enforcePlayerLimits: true,
                preserveLegacyImplicitCeiling: true))
        {
            args.Cancelled = true;
            args.CancelReason = reason;
            return;
        }

        args.ResolvedGrid = expandedGridUid;
    }

    [SubscribeLocalEvent]
    private void OnFloorTileGetAltVerbs(Entity<FloorTileComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || ent.Comp.Outputs == null)
            return;

        if (!ent.Comp.Outputs.Contains(LatticeTileId))
            return;

        if (!_hands.IsHolding(args.User, ent.Owner, out _))
            return;

        AddVerticalBuildVerbs(args.User, ent.Owner, isRcd: false, args.Verbs);
    }

    [SubscribeLocalEvent]
    private void OnRcdGetAltVerbs(Entity<RCDComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract)
            return;

        if (!_hands.IsHolding(args.User, ent.Owner, out _))
            return;

        AddVerticalBuildVerbs(args.User, ent.Owner, isRcd: true, args.Verbs);
    }

    /// <summary>
    /// Allows a player holding rods/lattice or an RCD to expand the grid they are standing on
    /// upward (<c>+1</c>) or downward (<c>-1</c>), creating an aligned deck grid (within the 6-level limit)
    /// and stamping a starter <c>Lattice</c> tile at the aligned coordinates.
    /// </summary>
    public bool TryPlayerBuildZLevelTile(EntityUid user, EntityUid toolUid, int deltaZ, bool isRcd, out string? message)
    {
        message = null;
        if (deltaZ != 1 && deltaZ != -1)
            return false;

        if (!_xformQuery.TryComp(user, out var userXform) ||
            userXform.GridUid is not { Valid: true } anchorGridUid ||
            !_gridQuery.TryComp(anchorGridUid, out var anchorGrid))
        {
            message = "You must be standing on a grid to build an above/below Z-level.";
            _popup.PopupEntity(message, user, user);
            return false;
        }

        var currentDepth = userXform.MapUid is { } mapUid ? _zLevels.GetDepth(mapUid) : 0;
        var targetDepth = currentDepth + deltaZ;

        if (!_zLevels.CanPlayerExpandGridToDepth(anchorGridUid, targetDepth, out var limitReason))
        {
            message = limitReason;
            _popup.PopupEntity(limitReason ?? "Cannot expand grid further.", user, user);
            return false;
        }

        var anchorTile = _map.LocalToTile(anchorGridUid, anchorGrid, userXform.Coordinates);

        // If the target deck already exists and already has a non-open solid tile here, avoid wasting material.
        if (_zLevels.TryGetDeckGridOffset(anchorGridUid, deltaZ, out var existingTargetGridUid) &&
            _gridQuery.TryComp(existingTargetGridUid, out var existingTargetGrid) &&
            _map.TryGetTile(existingTargetGrid, anchorTile, out var existingTile) &&
            !existingTile.IsEmpty &&
            !_turf.IsTileOpenFloorZ(existingTile))
        {
            message = deltaZ > 0
                ? "There is already a floor/structure on the Z-level above this tile."
                : "There is already a floor/structure on the Z-level below this tile.";
            _popup.PopupEntity(message, user, user);
            return false;
        }

        if (isRcd)
        {
            if (!_charges.TryUseCharges(toolUid, 1))
            {
                message = "Not enough RCD charges.";
                _popup.PopupEntity(message, user, user);
                return false;
            }
        }
        else
        {
            if (!_stackQuery.TryComp(toolUid, out var stack) || !_stack.TryUse((toolUid, stack), 1))
            {
                message = "Not enough rods.";
                _popup.PopupEntity(message, user, user);
                return false;
            }
        }

        if (!_zLevels.TryExpandGridZLevel(
                anchorGridUid,
                targetDepth,
                out var targetGridUid,
                out var expandReason,
                enforcePlayerLimits: true,
                preserveLegacyImplicitCeiling: true) ||
            !_gridQuery.TryComp(targetGridUid, out var targetGrid))
        {
            message = expandReason ?? "Unable to expand grid Z-level.";
            _popup.PopupEntity(message, user, user);
            return false;
        }

        var latticeId = _tileDefs[LatticeTileId].TileId;
        _map.SetTile(targetGridUid, targetGrid, anchorTile, new Tile(latticeId));

        if (TryComp<FloorTileComponent>(toolUid, out var floorTile))
            _audio.PlayPvs(floorTile.PlaceTileSound, user);

        var dirLabel = deltaZ > 0 ? "above" : "below";
        var deckLabel = targetDepth > 0 ? $"Deck +{targetDepth}" : $"Deck {targetDepth}";
        message = $"Built lattice {dirLabel} on {deckLabel}.";
        _popup.PopupEntity(message, user, user);
        return true;
    }

    private void AddVerticalBuildVerbs(EntityUid user, EntityUid toolUid, bool isRcd, SortedSet<AlternativeVerb> verbs)
    {
        if (!_xformQuery.TryComp(user, out var userXform) || userXform.GridUid is not { Valid: true } gridUid)
            return;

        var currentDepth = userXform.MapUid is { } mapUid ? _zLevels.GetDepth(mapUid) : 0;

        if (_zLevels.CanPlayerExpandGridToDepth(gridUid, currentDepth + 1, out _))
        {
            verbs.Add(new AlternativeVerb
            {
                Text = "Build Lattice Above (Z+1)",
                Priority = 3,
                Icon = new SpriteSpecifier.Texture(new ResPath("/Textures/Interface/Changelog/up_arrow.svg.192dpi.png")),
                Act = () => TryPlayerBuildZLevelTile(user, toolUid, +1, isRcd, out _),
            });
        }

        if (_zLevels.CanPlayerExpandGridToDepth(gridUid, currentDepth - 1, out _))
        {
            verbs.Add(new AlternativeVerb
            {
                Text = "Build Lattice Below (Z-1)",
                Priority = 2,
                Icon = new SpriteSpecifier.Texture(new ResPath("/Textures/Interface/Nano/inverted_triangle.svg.png")),
                Act = () => TryPlayerBuildZLevelTile(user, toolUid, -1, isRcd, out _),
            });
        }
    }

    private bool TryFindAdjacentDepthGridAtWorldPos(EntityUid currentMapUid, Vector2 worldPos, out EntityUid anchorGridUid)
    {
        anchorGridUid = EntityUid.Invalid;

        foreach (var offset in new[] { -1, 1 })
        {
            if (!_zLevels.TryGetMapOffset(currentMapUid, offset, out var adjMapUid) ||
                !_mapQuery.TryComp(adjMapUid, out var adjMapComp))
            {
                continue;
            }

            if (_map.TryFindGridAt(adjMapComp.MapId, worldPos, out var foundGrid, out _))
            {
                anchorGridUid = foundGrid;
                return true;
            }
        }

        return false;
    }
}
