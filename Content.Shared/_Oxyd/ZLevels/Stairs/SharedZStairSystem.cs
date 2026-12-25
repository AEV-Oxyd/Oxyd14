using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Shared._Oxyd.ZLevels.Stairs;

/// <summary>
/// Auto-links complementary lower/upper <see cref="ZStairComponent"/> pairs across Z-levels,
/// computes wall-clamped upward stair portal apertures for continuous rendering, and resolves
/// cross-stair cursor picking onto Deck <c>+1</c>.
/// </summary>
public sealed partial class SharedZStairSystem : EntitySystem
{
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;

    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<ZLevelHighGroundComponent> _highGroundQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _stairQuery = GetEntityQuery<ZStairComponent>();
        _highGroundQuery = GetEntityQuery<ZLevelHighGroundComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnStairStartup(Entity<ZStairComponent> ent, ref ComponentStartup args)
    {
        TryAutoLink(ent);
    }

    [SubscribeLocalEvent]
    private void OnStairShutdown(Entity<ZStairComponent> ent, ref ComponentShutdown args)
    {
        Unlink(ent);
    }

    [SubscribeLocalEvent]
    private void OnStairAnchorChanged(Entity<ZStairComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (args.Anchored)
            TryAutoLink(ent);
        else
            Unlink(ent);
    }

    [SubscribeLocalEvent]
    private void OnMultiZDeckChanged(ref MultiZGridDeckChangedEvent args)
    {
        var query = EntityQueryEnumerator<ZStairComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var stair, out var xform))
        {
            if (xform.GridUid == args.DeckGridUid && xform.Anchored)
                TryAutoLink((uid, stair));
        }
    }

    /// <summary>
    /// Attempts to pair <paramref name="ent"/> with its complementary stair on <c>z ± 1</c>.
    /// </summary>
    public bool TryAutoLink(Entity<ZStairComponent> ent)
    {
        if (TerminatingOrDeleted(ent.Owner) || !_xformQuery.TryComp(ent.Owner, out var xform) || !xform.Anchored)
            return false;

        if (xform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
            return false;

        var deltaZ = ent.Comp.IsUpper ? -1 : 1;
        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);

        if (!_zLevels.TryResolveAlignedTile(gridUid, tile, deltaZ, out var targetGridUid, out var targetGrid, out var targetTile))
            return false;

        foreach (var candidate in _map.GetAnchoredEntities(targetGridUid, targetGrid, targetTile))
        {
            if (candidate == ent.Owner || TerminatingOrDeleted(candidate))
                continue;

            if (!_stairQuery.TryComp(candidate, out var other) || other.IsUpper == ent.Comp.IsUpper)
                continue;

            if (ent.Comp.PairedStair == candidate && other.PairedStair == ent.Owner)
                return true;

            Unlink(ent);
            Unlink((candidate, other));

            ent.Comp.PairedStair = candidate;
            other.PairedStair = ent.Owner;
            Dirty(ent);
            Dirty(candidate, other);

            var lower = ent.Comp.IsUpper ? candidate : ent.Owner;
            var upper = ent.Comp.IsUpper ? ent.Owner : candidate;
            var ev = new ZStairLinkChangedEvent(lower, upper, Linked: true);
            RaiseLocalEvent(ref ev);
            return true;
        }

        return false;
    }

    public void Unlink(Entity<ZStairComponent> ent)
    {
        if (ent.Comp.PairedStair is not { } partner)
            return;

        var lower = ent.Comp.IsUpper ? partner : ent.Owner;
        var upper = ent.Comp.IsUpper ? ent.Owner : partner;

        ent.Comp.PairedStair = null;
        if (!TerminatingOrDeleted(ent.Owner))
            Dirty(ent);

        if (!TerminatingOrDeleted(partner) && _stairQuery.TryComp(partner, out var partnerComp))
        {
            partnerComp.PairedStair = null;
            Dirty(partner, partnerComp);
        }

        var ev = new ZStairLinkChangedEvent(lower, upper, Linked: false);
        RaiseLocalEvent(ref ev);
    }

    /// <summary>
    /// Computes the world-space ascent direction for a lower stair entity from its <see cref="ZLevelHighGroundComponent"/>
    /// slope and world rotation.
    /// </summary>
    public Vector2 GetStairAscentWorldDir(EntityUid stairUid)
    {
        var worldRot = _transform.GetWorldRotation(stairUid);
        var localAscent = new Vector2(0f, 1f);
        if (_highGroundQuery.TryComp(stairUid, out var hg) &&
            hg.HeightCurve.Count >= 2 &&
            hg.HeightCurve[^1] < hg.HeightCurve[0])
        {
            localAscent = new Vector2(0f, -1f);
        }

        var dir = worldRot.RotateVec(localAscent);
        return dir.LengthSquared() > 1e-6f ? Vector2.Normalize(dir) : Vector2.UnitY;
    }

    /// <summary>
    /// Computes the world-space upward stair portal rectangle for a lower stair, clamping its peek depth
    /// against solid occluders (walls) on Deck <c>+1</c> so the portal never floats past an upper wall.
    /// </summary>
    public bool TryGetUpwardStairPortal(
        Entity<ZStairComponent> lowerStair,
        out Vector2 portalOriginWorld,
        out Vector2 rightDirWorld,
        out Vector2 forwardDirWorld,
        out float halfWidth,
        out float effectiveDepth,
        out MapId upperMapId)
    {
        portalOriginWorld = default;
        rightDirWorld = default;
        forwardDirWorld = default;
        halfWidth = 0f;
        effectiveDepth = 0f;
        upperMapId = MapId.Nullspace;

        if (lowerStair.Comp.IsUpper || !_xformQuery.TryComp(lowerStair.Owner, out var xform) || !xform.Anchored)
            return false;

        if (xform.MapUid is not { } lowerMapUid ||
            !_zLevels.TryGetMapOffset(lowerMapUid, 1, out var upperMapUid) ||
            !TryComp<MapComponent>(upperMapUid, out var upperMapComp))
        {
            return false;
        }

        upperMapId = upperMapComp.MapId;
        var stairWorldPos = _transform.GetWorldPosition(xform);
        forwardDirWorld = GetStairAscentWorldDir(lowerStair.Owner);
        rightDirWorld = new Vector2(forwardDirWorld.Y, -forwardDirWorld.X);
        halfWidth = MathF.Max(0.25f, lowerStair.Comp.PortalHalfWidth);

        var maxDepth = MathF.Max(0.5f, lowerStair.Comp.PortalPeekDepth);
        effectiveDepth = ClampPeekDepthAgainstUpperWalls(
            lowerStair.Owner,
            xform,
            stairWorldPos,
            forwardDirWorld,
            lowerStair.Comp.PortalStartOffset,
            maxDepth,
            upperMapId);

        portalOriginWorld = stairWorldPos + forwardDirWorld * lowerStair.Comp.PortalStartOffset;
        return effectiveDepth > 0.25f;
    }

    private float ClampPeekDepthAgainstUpperWalls(
        EntityUid lowerStairUid,
        TransformComponent lowerXform,
        Vector2 stairWorldPos,
        Vector2 forwardDirWorld,
        float startOffset,
        float maxDepth,
        MapId upperMapId)
    {
        EntityUid upperGridUid = EntityUid.Invalid;
        MapGridComponent? upperGrid = null;

        if (lowerXform.GridUid is { } lowerGrid &&
            _zLevels.TryGetDeckGridOffset(lowerGrid, 1, out var siblingUpper) &&
            _gridQuery.TryComp(siblingUpper, out var sibGrid))
        {
            upperGridUid = siblingUpper;
            upperGrid = sibGrid;
        }
        else if (_map.TryFindGridAt(upperMapId, stairWorldPos, out var foundUid, out var foundGrid))
        {
            upperGridUid = foundUid;
            upperGrid = foundGrid;
        }

        if (!upperGridUid.IsValid() || upperGrid == null)
            return maxDepth;

        // Walk in 0.35m steps along forwardDirWorld onto Deck +1 and clamp right before the first wall occluder
        const float step = 0.35f;
        var startPos = stairWorldPos + forwardDirWorld * startOffset;
        var lastClear = 0.6f;

        for (var d = 0.6f; d <= maxDepth; d += step)
        {
            var probeWorld = startPos + forwardDirWorld * d;
            var upperTile = _map.WorldToTile(upperGridUid, upperGrid, probeWorld);
            if (_openingCache.IsTileOccluded(upperGridUid, upperTile))
                return lastClear;

            lastClear = d;
        }

        return maxDepth;
    }

    /// <summary>
    /// Resolves a world-space cursor click on Deck <c>0</c> onto Deck <c>+1</c> if it falls inside an
    /// active upward <see cref="ZStairComponent"/> portal aperture, enabling seamless cross-stair aiming.
    /// </summary>
    public bool TryResolveCursorThroughUpwardStairPortal(MapCoordinates cursorPos, out MapCoordinates upperCursorPos)
    {
        upperCursorPos = cursorPos;
        if (cursorPos.MapId == MapId.Nullspace)
            return false;

        var query = EntityQueryEnumerator<ZStairComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var stair, out var xform))
        {
            if (stair.IsUpper || !xform.Anchored || xform.MapID != cursorPos.MapId)
                continue;

            var stairWorldPos = _transform.GetWorldPosition(xform);
            var maxRange = MathF.Max(0.5f, stair.PortalPeekDepth) +
                           MathF.Abs(stair.PortalStartOffset) +
                           MathF.Max(0.25f, stair.PortalHalfWidth) + 0.5f;
            if (MathF.Abs(cursorPos.Position.X - stairWorldPos.X) > maxRange ||
                MathF.Abs(cursorPos.Position.Y - stairWorldPos.Y) > maxRange)
            {
                continue;
            }

            if (!TryGetUpwardStairPortal(
                    (uid, stair),
                    out var origin,
                    out var right,
                    out var forward,
                    out var halfW,
                    out var depth,
                    out var upperMapId))
            {
                continue;
            }

            var rel = cursorPos.Position - origin;
            var along = Vector2.Dot(rel, forward);
            var across = Vector2.Dot(rel, right);

            // Only remap onto Deck +1 past the upper half of the stair ramp (along >= 0.45m)
            if (along >= 0.45f && along <= depth && MathF.Abs(across) <= halfW)
            {
                upperCursorPos = new MapCoordinates(cursorPos.Position, upperMapId);
                return true;
            }
        }

        return false;
    }
}
