using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Movement.Pulling.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Events;

namespace Content.Shared._Oxyd.ZLevels.Stairs;

/// <summary>
/// Viewer-oriented perspective cone / convex-trapezoid frustum for looking through a staircase
/// onto the adjacent Z-level (before per-ray target-deck wall clipping).
/// </summary>
public readonly record struct StairPortalFrustum(
    Vector2 OriginWorld,
    Vector2 RightWorld,
    Vector2 ForwardWorld,
    float HalfWidth,
    float LeftAngle,
    float RightAngle,
    float MaxRange,
    float VisibilityAlpha,
    MapId TargetMapId,
    EntityUid TargetGridUid);

/// <summary>
/// Auto-links complementary lower/upper <see cref="ZStairComponent"/> pairs across Z-levels,
/// enforces directional back-wall collision blocking (keeping entrance and sides open),
/// computes viewer-oriented wall-clipped stair portal cones, and resolves cross-stair cursor picking onto Deck <c>+1</c>.
/// </summary>
public sealed partial class SharedZStairSystem : EntitySystem
{
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;
    [Dependency] private PullingSystem _pulling = default!;

    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<ZLevelHighGroundComponent> _highGroundQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public const float MaxPortalHalfFovRad = 44f * MathF.PI / 180f;
    public const float MaxPortalEdgeAngleRad = 80f * MathF.PI / 180f;

    private const float BackWallPassThreshold = 0.47f;
    private const float BackPortalCutoff = -0.62f;
    private const float WallBackFaceEpsilon = 0.005f;
    private const float RayOriginTileHalfMargin = 0.495f;
    private const float CornerEpsilon = 1e-5f;

    public override void Initialize()
    {
        base.Initialize();

        _stairQuery = GetEntityQuery<ZStairComponent>();
        _highGroundQuery = GetEntityQuery<ZLevelHighGroundComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnStairPreventCollide(Entity<ZStairComponent> ent, ref PreventCollideEvent args)
    {
        if (args.Cancelled || !args.OurFixture.Hard || !args.OtherFixture.Hard)
            return;

        if (!_xformQuery.TryComp(ent.Owner, out var stairXform) || !stairXform.Anchored ||
            !_xformQuery.TryComp(args.OtherEntity, out var otherXform))
        {
            return;
        }

        // Entities already on the stair ramp / transitioning decks (or pulled by one) pass freely.
        if (_zPhysQuery.TryComp(args.OtherEntity, out var zPhys) &&
            (zPhys.DescendingStair || zPhys.CachedStickyGround || zPhys.LocalPosition > 0.25f))
        {
            args.Cancelled = true;
            return;
        }

        if (_pulling.GetPuller(args.OtherEntity) is { } puller &&
            _zPhysQuery.TryComp(puller, out var pullerZPhys) &&
            (pullerZPhys.DescendingStair || pullerZPhys.CachedStickyGround || pullerZPhys.LocalPosition > 0.25f))
        {
            args.Cancelled = true;
            return;
        }

        // The directional back-wall fixture sits on the edge in the direction the stairs point
        // (+Y on ZStairLower, -Y on ZStairUpper). Approaching from the entrance or either open side
        // puts the entity center at along < BackWallPassThreshold -> cancel collision so sides & front stay open;
        // approaching from behind (along >= BackWallPassThreshold) collides solidly like a wall.
        var stairWorldPos = _transform.GetWorldPosition(stairXform);
        var otherWorldPos = _transform.GetWorldPosition(otherXform);
        var blockDir = GetStairPointingWorldDir(ent);
        var along = Vector2.Dot(otherWorldPos - stairWorldPos, blockDir);

        if (along < BackWallPassThreshold)
            args.Cancelled = true;
    }

    [SubscribeLocalEvent]
    private void OnStairStartup(Entity<ZStairComponent> ent, ref ComponentStartup args)
    {
        TryAutoLink(ent);
        var ev = new ZStairStateChangedEvent(ent.Owner, Removed: false);
        RaiseLocalEvent(ref ev);
    }

    [SubscribeLocalEvent]
    private void OnStairShutdown(Entity<ZStairComponent> ent, ref ComponentShutdown args)
    {
        Unlink(ent);
        var ev = new ZStairStateChangedEvent(ent.Owner, Removed: true);
        RaiseLocalEvent(ref ev);
    }

    [SubscribeLocalEvent]
    private void OnStairTerminating(Entity<ZStairComponent> ent, ref EntityTerminatingEvent args)
    {
        var ev = new ZStairStateChangedEvent(ent.Owner, Removed: true);
        RaiseLocalEvent(ref ev);
    }

    [SubscribeLocalEvent]
    private void OnStairAnchorChanged(Entity<ZStairComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (args.Anchored)
            TryAutoLink(ent);
        else
            Unlink(ent);

        var ev = new ZStairStateChangedEvent(ent.Owner, Removed: !args.Anchored);
        RaiseLocalEvent(ref ev);
    }

    [SubscribeLocalEvent]
    private void OnStairParentChanged(Entity<ZStairComponent> ent, ref EntParentChangedMessage args)
    {
        var ev = new ZStairStateChangedEvent(ent.Owner, Removed: false);
        RaiseLocalEvent(ref ev);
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
    /// Computes the world-space direction the stair points toward its destination deck:
    /// <c>+ascentDir</c> for <c>ZStairLower</c> (upward) and <c>-ascentDir</c> for <c>ZStairUpper</c> (downward).
    /// Also corresponds to the edge where the stair's directional back-wall blocks entry from behind.
    /// </summary>
    public Vector2 GetStairPointingWorldDir(Entity<ZStairComponent> stair)
    {
        if (!stair.Comp.IsUpper)
            return GetStairAscentWorldDir(stair.Owner);

        var ascentRefUid = stair.Comp.PairedStair is { } paired &&
                           !TerminatingOrDeleted(paired) &&
                           _xformQuery.HasComp(paired)
            ? paired
            : stair.Owner;
        return -GetStairAscentWorldDir(ascentRefUid);
    }

    /// <summary>
    /// Pure viewer-angle optical frustum computation for looking through a staircase mouth onto the adjacent deck.
    /// Standing straight in front yields a wide symmetric cone; moving to either side narrows the cone and shifts
    /// it toward the opposite side of the stairs; moving behind the stairs closes the portal cleanly.
    /// </summary>
    public static bool TryComputeViewerPortalAngles(
        Vector2 eyeWorldPos,
        Vector2 apertureCenterWorld,
        Vector2 forwardDirWorld,
        Vector2 rightDirWorld,
        float maxPeekDepth,
        out float leftAngle,
        out float rightAngle,
        out float effectiveReach,
        out float visibilityAlpha)
    {
        leftAngle = 0f;
        rightAngle = 0f;
        effectiveReach = 0f;
        visibilityAlpha = 0f;

        var toEye = eyeWorldPos - apertureCenterWorld;
        var frontDist = -Vector2.Dot(toEye, forwardDirWorld);
        var sideOffset = Vector2.Dot(toEye, rightDirWorld);

        // Viewer is behind the stair's back wall -> cannot see through the solid back of the staircase.
        if (frontDist <= BackPortalCutoff)
            return false;

        // Smooth blend = 1 while standing on the stair tile itself (all the way up to the back-wall rim
        // before deck transition) so crossing apertureCenter never snaps or narrows prematurely.
        var sideProx = 1f - SmoothStep(0.45f, 0.85f, MathF.Abs(sideOffset));
        var frontProx = SmoothStep(BackPortalCutoff, -0.46f, frontDist) * (1f - SmoothStep(0.35f, 0.95f, frontDist));
        var onStairBlend = sideProx * frontProx;

        float rawCosTheta;
        float rawCenterAngle;
        float eyeDist;

        if (frontDist <= 0.01f)
        {
            rawCosTheta = 0f;
            rawCenterAngle = sideOffset >= 0f ? -MaxPortalEdgeAngleRad : MaxPortalEdgeAngleRad;
            eyeDist = MathF.Abs(sideOffset);
        }
        else
        {
            eyeDist = MathF.Sqrt(frontDist * frontDist + sideOffset * sideOffset);
            rawCosTheta = Math.Clamp(frontDist / MathF.Max(eyeDist, 1e-4f), 0f, 1f);
            // Moving toward +right (sideOffset > 0) aims the cone toward -right (opposite/left side).
            rawCenterAngle = MathF.Atan2(-sideOffset, frontDist);
        }

        var alignment = MathHelper.Lerp(rawCosTheta, 1f, onStairBlend);
        visibilityAlpha = SmoothStep(0.08f, 0.28f, alignment);
        if (visibilityAlpha <= 0.001f)
            return false;

        var centerAngle = MathHelper.Lerp(rawCenterAngle, 0f, onStairBlend);
        var distFactor = MathHelper.Lerp(1.0f, 0.62f, SmoothStep(1.5f, 8.0f, eyeDist));
        var halfFov = MaxPortalHalfFovRad * MathF.Pow(alignment, 0.85f) * distFactor;

        leftAngle = Math.Clamp(centerAngle - halfFov, -MaxPortalEdgeAngleRad, MaxPortalEdgeAngleRad);
        rightAngle = Math.Clamp(centerAngle + halfFov, -MaxPortalEdgeAngleRad, MaxPortalEdgeAngleRad);
        if (rightAngle - leftAngle < 0.02f)
            return false;

        var baseDepth = MathF.Max(0.5f, maxPeekDepth);
        effectiveReach = baseDepth * (0.35f + 0.65f * alignment);
        return effectiveReach > 0.25f;
    }

    /// <summary>
    /// Computes the viewer-oriented perspective cone / convex-trapezoid frustum for either an upward
    /// (<c>!IsUpper</c> -> Deck <c>+1</c>) or downward (<c>IsUpper</c> -> Deck <c>-1</c>) stair entity.
    /// </summary>
    public bool TryComputeStairPortalFrustum(
        Entity<ZStairComponent> stair,
        Vector2 eyeWorldPos,
        out StairPortalFrustum frustum)
    {
        frustum = default;
        if (!_xformQuery.TryComp(stair.Owner, out var xform) || !xform.Anchored)
            return false;

        var deltaZ = stair.Comp.IsUpper ? -1 : 1;
        if (xform.MapUid is not { } sourceMapUid ||
            !_zLevels.TryGetMapOffset(sourceMapUid, deltaZ, out var targetMapUid) ||
            !TryComp<MapComponent>(targetMapUid, out var targetMapComp))
        {
            return false;
        }

        var stairWorldPos = _transform.GetWorldPosition(xform);
        var forwardDir = GetStairPointingWorldDir(stair);
        var rightDir = new Vector2(forwardDir.Y, -forwardDir.X);
        var halfWidth = MathF.Max(0.25f, stair.Comp.PortalHalfWidth);
        var startOffset = stair.Comp.IsUpper
            ? MathF.Max(0f, stair.Comp.PortalStartOffset)
            : stair.Comp.PortalStartOffset;
        var originWorld = stairWorldPos + forwardDir * startOffset;

        if (!TryComputeViewerPortalAngles(
                eyeWorldPos,
                originWorld,
                forwardDir,
                rightDir,
                stair.Comp.PortalPeekDepth,
                out var leftAngle,
                out var rightAngle,
                out var effectiveReach,
                out var visibilityAlpha))
        {
            return false;
        }

        var targetGridUid = ResolveTargetDeckGrid(xform, stairWorldPos, deltaZ, targetMapComp.MapId);
        frustum = new StairPortalFrustum(
            originWorld,
            rightDir,
            forwardDir,
            halfWidth,
            leftAngle,
            rightAngle,
            effectiveReach,
            visibilityAlpha,
            targetMapComp.MapId,
            targetGridUid);
        return true;
    }

    /// <summary>
    /// Performs exact Amanatides-Woo DDA raycasting on the target deck's <see cref="ZOpeningCacheComponent"/>
    /// in grid-local coordinates, traversing continuously through adjacent wall tiles along the front wall layer
    /// (suppressing internal shared edges between neighboring occluder boxes) so entire walls render cleanly
    /// without tile-seam spikes while stopping at the wall's exact back face or doorway side edge.
    /// </summary>
    public static float RayCastTargetDeckWallLocal(
        ZOpeningCacheComponent cache,
        float tileSize,
        Vector2 originLocal,
        Vector2 dirLocal,
        float maxRange,
        out bool hitWall)
    {
        hitWall = false;
        if (tileSize <= 0f || maxRange <= 0f)
            return maxRange;

        var gx = originLocal.X / tileSize;
        var gy = originLocal.Y / tileSize;
        var tx = (int) MathF.Floor(gx);
        var ty = (int) MathF.Floor(gy);

        var stepX = dirLocal.X > 1e-6f ? 1 : (dirLocal.X < -1e-6f ? -1 : 0);
        var stepY = dirLocal.Y > 1e-6f ? 1 : (dirLocal.Y < -1e-6f ? -1 : 0);

        var tDeltaX = stepX != 0 ? MathF.Abs(tileSize / dirLocal.X) : float.PositiveInfinity;
        var tDeltaY = stepY != 0 ? MathF.Abs(tileSize / dirLocal.Y) : float.PositiveInfinity;

        var tMaxX = stepX > 0
            ? ((tx + 1) - gx) * tileSize / dirLocal.X
            : (stepX < 0 ? (gx - tx) * tileSize / (-dirLocal.X) : float.PositiveInfinity);
        var tMaxY = stepY > 0
            ? ((ty + 1) - gy) * tileSize / dirLocal.Y
            : (stepY < 0 ? (gy - ty) * tileSize / (-dirLocal.Y) : float.PositiveInfinity);

        var t = 0f;
        var backEps = tileSize * WallBackFaceEpsilon;
        const int maxSteps = 96;

        for (var step = 0; step < maxSteps; step++)
        {
            var tNext = MathF.Min(tMaxX, tMaxY);
            if (tNext >= maxRange)
                return maxRange;

            t = tNext;

            if (MathF.Abs(tMaxX - tMaxY) <= CornerEpsilon)
            {
                // Exact corner crossing between (tx, ty) and (tx + stepX, ty + stepY).
                var nextX = tx + stepX;
                var nextY = ty + stepY;
                var occSideX = ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(nextX, ty));
                var occSideY = ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(tx, nextY));
                var occDiag = ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(nextX, nextY));

                tx = nextX;
                ty = nextY;
                tMaxX += tDeltaX;
                tMaxY += tDeltaY;

                if (occSideX && occSideY)
                {
                    if (!occDiag)
                    {
                        // Diagonal pinch between two corner-touching walls with open space behind: stop at the corner.
                        hitWall = true;
                        return MathF.Min(maxRange, t);
                    }

                    // Inside L-corner: reveal the corner wall tile up to its exact outer back face.
                    var cornerExit = MathF.Max(t, MathF.Min(tMaxX, tMaxY) - backEps);
                    if (cornerExit <= maxRange)
                    {
                        hitWall = true;
                        return cornerExit;
                    }

                    return maxRange;
                }

                if (occDiag)
                {
                    return TraverseWallSkin(
                        cache,
                        tx,
                        ty,
                        stepX,
                        stepY,
                        t,
                        tMaxX,
                        tMaxY,
                        tDeltaX,
                        tDeltaY,
                        maxRange,
                        backEps,
                        out hitWall);
                }
            }
            else if (tMaxY < tMaxX)
            {
                ty += stepY;
                tMaxY += tDeltaY;

                if (ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(tx, ty)))
                {
                    return TraverseWallSkin(
                        cache,
                        tx,
                        ty,
                        stepX,
                        stepY,
                        t,
                        tMaxX,
                        tMaxY,
                        tDeltaX,
                        tDeltaY,
                        maxRange,
                        backEps,
                        out hitWall);
                }
            }
            else
            {
                tx += stepX;
                tMaxX += tDeltaX;

                if (ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(tx, ty)))
                {
                    return TraverseWallSkin(
                        cache,
                        tx,
                        ty,
                        stepX,
                        stepY,
                        t,
                        tMaxX,
                        tMaxY,
                        tDeltaX,
                        tDeltaY,
                        maxRange,
                        backEps,
                        out hitWall);
                }
            }
        }

        return maxRange;
    }

    /// <summary>
    /// Walks along the visible 1-tile-thick front skin of connected occluder tiles (suppressing internal shared edges
    /// between neighboring wall tiles) until hitting either an open doorway/room edge, a buried 2nd wall layer,
    /// or the outer back face of an inside L-corner.
    /// </summary>
    private static float TraverseWallSkin(
        ZOpeningCacheComponent cache,
        int tx,
        int ty,
        int stepX,
        int stepY,
        float tEnter,
        float tMaxX,
        float tMaxY,
        float tDeltaX,
        float tDeltaY,
        float maxRange,
        float backEps,
        out bool hitWall)
    {
        hitWall = false;
        var inCorner = false;
        const int maxWallSteps = 96;

        for (var wallStep = 0; wallStep < maxWallSteps; wallStep++)
        {
            var tNext = MathF.Min(tMaxX, tMaxY);
            if (tNext >= maxRange)
                return maxRange;

            if (inCorner || MathF.Abs(tMaxX - tMaxY) <= CornerEpsilon)
            {
                var cornerStop = MathF.Max(tEnter, tNext - backEps);
                hitWall = true;
                return MathF.Min(maxRange, cornerStop);
            }

            if (tMaxX < tMaxY)
            {
                var nextX = tx + stepX;
                if (stepX == 0 || !ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(nextX, ty)))
                {
                    var exitX = MathF.Max(tEnter, tMaxX - backEps);
                    hitWall = true;
                    return MathF.Min(maxRange, exitX);
                }

                if (stepY != 0 && !ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(nextX, ty - stepY)))
                {
                    // Next wall tile along X has an exposed front face facing the viewer: continue along wall skin.
                    tx = nextX;
                    tMaxX += tDeltaX;
                }
                else if (stepY != 0 && !ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(tx, ty - stepY)))
                {
                    // Entering an inside L-corner tile: finish revealing this corner tile, then stop on its outer face.
                    tx = nextX;
                    tMaxX += tDeltaX;
                    inCorner = true;
                }
                else
                {
                    // Next tile is a buried 2nd-layer wall behind the front wall skin: stop at the back face.
                    var exitX = MathF.Max(tEnter, tMaxX - backEps);
                    hitWall = true;
                    return MathF.Min(maxRange, exitX);
                }
            }
            else
            {
                var nextY = ty + stepY;
                if (stepY == 0 || !ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(tx, nextY)))
                {
                    var exitY = MathF.Max(tEnter, tMaxY - backEps);
                    hitWall = true;
                    return MathF.Min(maxRange, exitY);
                }

                if (stepX != 0 && !ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(tx - stepX, nextY)))
                {
                    // Next wall tile along Y has an exposed front face facing the viewer: continue along wall skin.
                    ty = nextY;
                    tMaxY += tDeltaY;
                }
                else if (stepX != 0 && !ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(tx - stepX, ty)))
                {
                    // Entering an inside L-corner tile: finish revealing this corner tile, then stop on its outer face.
                    ty = nextY;
                    tMaxY += tDeltaY;
                    inCorner = true;
                }
                else
                {
                    // Next tile is a buried 2nd-layer wall behind the front wall skin: stop at the back face.
                    var exitY = MathF.Max(tEnter, tMaxY - backEps);
                    hitWall = true;
                    return MathF.Min(maxRange, exitY);
                }
            }
        }

        var fallbackStop = MathF.Max(tEnter, MathF.Min(tMaxX, tMaxY) - backEps);
        if (fallbackStop <= maxRange)
        {
            hitWall = true;
            return fallbackStop;
        }

        return maxRange;
    }

    /// <summary>
    /// World-space convenience wrapper around <see cref="RayCastTargetDeckWallLocal"/>.
    /// </summary>
    public float RayCastTargetDeckWall(
        EntityUid targetGridUid,
        Vector2 rayOriginWorld,
        Vector2 rayDirWorld,
        float maxRange,
        out bool hitWall)
    {
        hitWall = false;
        if (!targetGridUid.IsValid() || !_gridQuery.TryComp(targetGridUid, out var targetGrid) || targetGrid.TileSize <= 0f)
            return maxRange;

        var invMatrix = _transform.GetInvWorldMatrix(targetGridUid);
        var originLocal = Vector2.Transform(rayOriginWorld, invMatrix);
        var dirLocal = Vector2.TransformNormal(rayDirWorld, invMatrix);
        var len = dirLocal.Length();
        if (len <= 1e-6f)
            return maxRange;

        dirLocal /= len;
        var cache = _openingCache.EnsureCache(targetGridUid, targetGrid);
        return RayCastTargetDeckWallLocal(cache, targetGrid.TileSize, originLocal, dirLocal, maxRange, out hitWall);
    }

    /// <summary>
    /// Computes the world-space upward stair portal center-axis parameters for a lower stair, clamping its peek depth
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
        effectiveDepth = ClampPeekDepthAgainstTargetWalls(
            xform,
            stairWorldPos,
            forwardDirWorld,
            lowerStair.Comp.PortalStartOffset,
            maxDepth,
            deltaZ: 1,
            upperMapId);

        portalOriginWorld = stairWorldPos + forwardDirWorld * lowerStair.Comp.PortalStartOffset;
        return effectiveDepth > 0.25f;
    }

    /// <summary>
    /// Computes the world-space downward stair portal center-axis parameters for an upper stairwell entry
    /// (<see cref="ZStairComponent.IsUpper"/>), extending in the descent direction (<c>-ascentDir</c>)
    /// and clamping its peek depth against solid occluders (walls) on Deck <c>-1</c>.
    /// </summary>
    public bool TryGetDownwardStairPortal(
        Entity<ZStairComponent> upperStair,
        out Vector2 portalOriginWorld,
        out Vector2 rightDirWorld,
        out Vector2 forwardDirWorld,
        out float halfWidth,
        out float effectiveDepth,
        out MapId lowerMapId)
    {
        portalOriginWorld = default;
        rightDirWorld = default;
        forwardDirWorld = default;
        halfWidth = 0f;
        effectiveDepth = 0f;
        lowerMapId = MapId.Nullspace;

        if (!upperStair.Comp.IsUpper || !_xformQuery.TryComp(upperStair.Owner, out var xform) || !xform.Anchored)
            return false;

        if (xform.MapUid is not { } upperMapUid ||
            !_zLevels.TryGetMapOffset(upperMapUid, -1, out var lowerMapUid) ||
            !TryComp<MapComponent>(lowerMapUid, out var lowerMapComp))
        {
            return false;
        }

        lowerMapId = lowerMapComp.MapId;
        var stairWorldPos = _transform.GetWorldPosition(xform);
        forwardDirWorld = GetStairPointingWorldDir(upperStair);
        rightDirWorld = new Vector2(forwardDirWorld.Y, -forwardDirWorld.X);
        halfWidth = MathF.Max(0.25f, upperStair.Comp.PortalHalfWidth);

        var startOffset = MathF.Max(0f, upperStair.Comp.PortalStartOffset);
        var maxDepth = MathF.Max(0.5f, upperStair.Comp.PortalPeekDepth);
        effectiveDepth = ClampPeekDepthAgainstTargetWalls(
            xform,
            stairWorldPos,
            forwardDirWorld,
            startOffset,
            maxDepth,
            deltaZ: -1,
            lowerMapId);

        portalOriginWorld = stairWorldPos + forwardDirWorld * startOffset;
        return effectiveDepth > 0.25f;
    }

    private EntityUid ResolveTargetDeckGrid(
        TransformComponent sourceXform,
        Vector2 stairWorldPos,
        int deltaZ,
        MapId targetMapId)
    {
        if (sourceXform.GridUid is { } sourceGrid &&
            _zLevels.TryGetDeckGridOffset(sourceGrid, deltaZ, out var siblingTarget) &&
            _gridQuery.HasComp(siblingTarget))
        {
            return siblingTarget;
        }

        if (_map.TryFindGridAt(targetMapId, stairWorldPos, out var foundUid, out _))
            return foundUid;

        return EntityUid.Invalid;
    }

    private float ClampPeekDepthAgainstTargetWalls(
        TransformComponent sourceXform,
        Vector2 stairWorldPos,
        Vector2 forwardDirWorld,
        float startOffset,
        float maxDepth,
        int deltaZ,
        MapId targetMapId)
    {
        var targetGridUid = ResolveTargetDeckGrid(sourceXform, stairWorldPos, deltaZ, targetMapId);
        if (!targetGridUid.IsValid() || !_gridQuery.TryComp(targetGridUid, out var targetGrid))
            return maxDepth;

        // Walk in 0.35m steps along forwardDirWorld onto the target deck and clamp right before the first wall occluder
        const float step = 0.35f;
        var startPos = stairWorldPos + forwardDirWorld * startOffset;
        var lastClear = 0.6f;

        for (var d = 0.6f; d <= maxDepth; d += step)
        {
            var probeWorld = startPos + forwardDirWorld * d;
            var targetTile = _map.WorldToTile(targetGridUid, targetGrid, probeWorld);
            if (_openingCache.IsTileOccluded(targetGridUid, targetTile))
                return lastClear;

            lastClear = d;
        }

        return maxDepth;
    }

    /// <summary>
    /// Resolves a world-space cursor click on Deck <c>0</c> onto Deck <c>+1</c> if it falls inside an
    /// active upward <see cref="ZStairComponent"/> portal cone (assuming a straight-on viewer if no eye is supplied).
    /// </summary>
    public bool TryResolveCursorThroughUpwardStairPortal(MapCoordinates cursorPos, out MapCoordinates upperCursorPos)
    {
        return TryResolveCursorThroughUpwardStairPortal(cursorPos, viewerEyeWorldPos: null, out upperCursorPos);
    }

    /// <summary>
    /// Resolves a world-space cursor click on Deck <c>0</c> onto Deck <c>+1</c> if it falls inside an
    /// active viewer-oriented upward <see cref="ZStairComponent"/> portal cone (respecting target-deck walls),
    /// enabling seamless cross-stair aiming matching the rendered perspective portal.
    /// </summary>
    public bool TryResolveCursorThroughUpwardStairPortal(
        MapCoordinates cursorPos,
        Vector2? viewerEyeWorldPos,
        out MapCoordinates upperCursorPos)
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

            var forwardGuess = GetStairAscentWorldDir(uid);
            var eyePos = viewerEyeWorldPos ?? (stairWorldPos - forwardGuess * 1.5f);

            if (!TryComputeStairPortalFrustum((uid, stair), eyePos, out var frustum))
                continue;

            var rel = cursorPos.Position - frustum.OriginWorld;
            var along = Vector2.Dot(rel, frustum.ForwardWorld);
            var across = Vector2.Dot(rel, frustum.RightWorld);

            // Only remap onto Deck +1 past the near half of the stair ramp (along >= 0.45m)
            if (along < 0.45f)
                continue;

            var effectiveHalfWidth = frustum.HalfWidth;
            if (frustum.TargetGridUid.IsValid() &&
                _gridQuery.TryComp(frustum.TargetGridUid, out var targetGrid) &&
                targetGrid.TileSize > 0f)
            {
                effectiveHalfWidth = MathF.Min(effectiveHalfWidth, RayOriginTileHalfMargin * targetGrid.TileSize);
            }

            // Check cursor against the exact perspective cone/trapezoid bounded by [L, R] and [LeftAngle, RightAngle]
            var leftEdgeAcross = -effectiveHalfWidth + along * MathF.Tan(frustum.LeftAngle);
            var rightEdgeAcross = effectiveHalfWidth + along * MathF.Tan(frustum.RightAngle);
            if (across < leftEdgeAcross || across > rightEdgeAcross)
                continue;

            var tWidth = Math.Clamp((across - leftEdgeAcross) / MathF.Max(rightEdgeAcross - leftEdgeAcross, 1e-4f), 0f, 1f);
            var nearAnchor = frustum.OriginWorld + frustum.RightWorld * ((2f * tWidth - 1f) * effectiveHalfWidth);
            var rayVec = cursorPos.Position - nearAnchor;
            var rayDist = rayVec.Length();
            if (rayDist > frustum.MaxRange || rayDist <= 1e-4f)
                continue;

            var rayDir = rayVec / rayDist;
            var wallDist = RayCastTargetDeckWall(frustum.TargetGridUid, nearAnchor, rayDir, frustum.MaxRange, out _);
            if (rayDist <= wallDist)
            {
                upperCursorPos = new MapCoordinates(cursorPos.Position, frustum.TargetMapId);
                return true;
            }
        }

        return false;
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        if (MathF.Abs(edge1 - edge0) <= 1e-6f)
            return x >= edge1 ? 1f : 0f;

        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
